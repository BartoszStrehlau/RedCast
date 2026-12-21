package com.genymobile.scrcpy.redcast;

import com.genymobile.scrcpy.AndroidVersions;
import com.genymobile.scrcpy.display.DisplayInfo;
import com.genymobile.scrcpy.util.Ln;
import com.genymobile.scrcpy.wrappers.ServiceManager;

import android.os.Build;
import android.system.Os;
import android.system.OsConstants;
import android.system.StructPollfd;

import java.io.ByteArrayOutputStream;
import java.io.Closeable;
import java.io.File;
import java.io.FileDescriptor;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.ServerSocket;
import java.net.Socket;
import java.net.SocketTimeoutException;
import java.nio.ByteOrder;
import java.nio.charset.Charset;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.HashSet;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicBoolean;
import java.util.concurrent.atomic.AtomicReference;
import java.util.concurrent.locks.ReentrantLock;

/**
 * Virtual pad ({@code vpad=1}): one UHID gamepad on scrcpy's new virtual display, fed by the two shoulder-trigger sensors (evdev nodes read
 * directly) and by a pad app over TCP loopback. Wire format and report layout: VPAD.md; pure logic: {@link PadLogic}.
 * <p>
 * Own minimal /dev/uhid writer instead of upstream's UhidManager (see VPAD.md "Why not upstream UhidManager"): the device uses the input
 * port {@code redcast:<pid>}, so its display association can never touch the one upstream makes for {@code --gamepad=uhid}
 * ({@code scrcpy:<pid>}), and its fd is its own, so UHID ids of the client cannot collide with it.
 * <p>
 * Threads (all daemon, all named redcast-vpad-*): one reader per trigger node, the TCP listener, the current TCP client. Each evdev fd is
 * opened, polled (100 ms timeout) and closed by its own reader thread only, so stopping = setting a flag; no fd is ever closed while
 * another thread may still use its number. Sockets are closed from outside (java.net sockets support that) and also use 200 ms timeouts.
 * The UHID fd is written and closed only under {@link #io}.
 */
final class VirtualPad {

    private static final String P = "[redcast] vpad: ";
    static final int POLL_TIMEOUT_MS = 100;
    private static final int SOCKET_TIMEOUT_MS = 200;
    /** read timeout of the client loop: the idle check (500 ms) fires at most this late */
    private static final int IDLE_CHECK_MS = 50;

    private static long nowMs() {
        return TimeUnit.NANOSECONDS.toMillis(System.nanoTime());
    }
    /** Must differ from upstream UhidManager's "scrcpy:" + pid (the association is keyed by this string). */
    static final String PHYS = "redcast:" + Os.getpid();

    private final ReentrantLock ctl = new ReentrantLock();
    /** Guards the pad state, the report sent last and every write / close of the UHID fd. */
    private final Object io = new Object();
    private volatile boolean stopping;

    private final Logic.Backoff devBackoff = new Logic.Backoff();
    private final Logic.Backoff trigBackoff = new Logic.Backoff();
    private final Logic.Backoff netBackoff = new Logic.Backoff();

    // ---- guarded by io ----
    private PadLogic.PadState app = PadLogic.PadState.NEUTRAL;
    private int clientGen;
    /** listener whose client holds clientGen, null if none */
    private Object clientOwner;
    private boolean leftDown;
    private boolean rightDown;
    private PadLogic.Control mapLeft = PadLogic.Control.LT;
    private PadLogic.Control mapRight = PadLogic.Control.RT;
    private byte[] lastReport;
    private boolean writeErrorLogged;

    // ---- lifecycle (written under ctl, read anywhere) ----
    private volatile Device device;
    private volatile TriggerReader left;
    private volatile TriggerReader right;
    private volatile Listener listener;
    private volatile PadLogic.VpadConfig cfg = PadLogic.VpadConfig.OFF;
    private String lookupLogged;
    /** trigger nodes found for this session (null: look up again); dropped when a reader fails */
    private Lookup cachedNodes;
    /** getevent lookup in flight, null if none */
    private volatile LookupJob job;
    /** display for which the association was found impossible (no device for it), -1 none */
    private int noAssocDisplay = -1;
    private final Set<String> loggedOnce = new HashSet<>();

    // ---- status ----
    private volatile String nodesStatus = "-";
    private volatile boolean clientConnected;
    private volatile long packets;
    private volatile long rejected;
    private volatile long idleCount;
    private volatile long writeErrors;
    private volatile String lastError = "";

    // ================= keeper side (keeper thread, under RedCast's lock) =================

    /**
     * One keeper step. Never throws.
     *
     * @param displayId scrcpy's new display, -1 while unknown / released
     */
    void tick(PadLogic.VpadConfig c, boolean newDisplayExpected, int displayId, long now) {
        if (!ctl.tryLock()) {
            return; // shutdown in progress
        }
        try {
            if (stopping) {
                return;
            }
            applyConfig(c);
            if (!newDisplayExpected) {
                once("mirror", "this session mirrors an existing display (no new display), the virtual pad does nothing");
                return;
            }
            keepDevice(displayId, now);
            if (device == null) {
                // no display (released / not yet) or no association possible: readers and listener do not run either
                if (left != null || right != null || listener != null) {
                    stopAll(displayId <= 0 ? "display released" : "no device");
                    Ln.i(P + "trigger readers and listener stopped (no device); they restart with the next display");
                }
                return;
            }
            keepTriggers(now);
            keepListener(now);
        } catch (Throwable t) {
            error("tick", t);
        } finally {
            ctl.unlock();
        }
    }

    private void applyConfig(PadLogic.VpadConfig c) {
        PadLogic.VpadConfig prev = cfg;
        cfg = c;
        if (prev.left != c.left || prev.right != c.right) {
            synchronized (io) {
                mapLeft = c.left;
                mapRight = c.right;
                pushLocked();
            }
        }
        Listener li = listener;
        if (li != null && (prev.port != c.port || !eq(prev.token, c.token))) {
            li.stop();
            listener = null;
            Ln.i(P + "listener restarted (port or token changed)");
        }
        Device d = device;
        if (d != null && (prev.vendor != c.vendor || prev.product != c.product)) {
            d.close("vpad_id changed");
            device = null;
        }
    }

    /** Key off or session disabled: everything stops (threads end within ~200 ms by themselves). */
    void off(String why) {
        ctl.lock();
        try {
            boolean any = device != null || left != null || right != null || listener != null;
            stopAll(why);
            if (any) {
                Ln.i(P + "off (" + why + ")");
            }
            loggedOnce.clear();
            lookupLogged = null;
            nodesStatus = "-";
        } finally {
            ctl.unlock();
        }
    }

    /**
     * Display-release hook (scrcpy's thread): destroy the device right away; stop readers and listener too if the keeper is not busy (else
     * the keeper's next tick does it, since it sees no display). Never throws.
     */
    void displayGone() {
        try {
            Device d = device;
            if (d != null) {
                d.close("display released");
            }
            if (ctl.tryLock(100, TimeUnit.MILLISECONDS)) {
                try {
                    if (left != null || right != null || listener != null) {
                        stopAll("display released");
                        Ln.i(P + "trigger readers and listener stopped (display released); they restart with the next display");
                    }
                } finally {
                    ctl.unlock();
                }
            }
        } catch (InterruptedException e) {
            Thread.currentThread().interrupt();
        } catch (Throwable t) {
            error("display release", t);
        }
    }

    /** Server stop: flags, close everything, wait at most waitMs for the threads. Never throws, never needs ctl. */
    void shutdown(long waitMs) {
        try {
            stopping = true;
            Thread[] threads = {threadOf(left), threadOf(right), listener == null ? null : listener.thread};
            stopAll("stop");
            long deadline = System.nanoTime() + TimeUnit.MILLISECONDS.toNanos(waitMs);
            for (Thread t : threads) {
                long rem = deadline - System.nanoTime();
                if (t != null && rem > 0) {
                    t.join(Math.max(1, TimeUnit.NANOSECONDS.toMillis(rem)));
                }
            }
        } catch (InterruptedException e) {
            Thread.currentThread().interrupt();
        } catch (Throwable t) {
            error("shutdown", t);
        }
    }

    private static Thread threadOf(TriggerReader r) {
        return r == null ? null : r.thread;
    }

    private void stopAll(String why) {
        TriggerReader l = left;
        TriggerReader r = right;
        Listener li = listener;
        Device d = device;
        LookupJob j = job;
        job = null;
        if (j != null) {
            j.cancel(); // flag + destroy the child; nobody waits for that thread
        }
        if (l != null) {
            l.stop = true;
        }
        if (r != null) {
            r.stop = true;
        }
        if (li != null) {
            li.stop();
        }
        if (d != null) {
            d.close(why);
        }
        synchronized (io) {
            // one block: readers being stopped are no longer current, so they cannot set these again
            leftDown = false;
            rightDown = false;
            left = null;
            right = null;
        }
        listener = null;
        device = null;
    }

    // ---- device ----

    private void keepDevice(int displayId, long now) {
        Device d = device;
        if (d != null && (d.isClosed() || d.displayId != displayId)) {
            d.close(displayId < 0 ? "display released" : "display changed");
            device = null;
            d = null;
        }
        if (displayId <= 0) {
            once("wait-display", "waiting for scrcpy's new display");
            return;
        }
        if (d != null || displayId == noAssocDisplay || !devBackoff.allowed(now)) {
            return;
        }
        if (Build.VERSION.SDK_INT < AndroidVersions.API_35_ANDROID_15) {
            noAssocDisplay = displayId;
            once("sdk", "no device: the display association needs Android 15+ (SDK " + Build.VERSION.SDK_INT + ")");
            return;
        }
        String uid;
        try {
            // same source as upstream's Controller.getUhidManager()
            DisplayInfo info = ServiceManager.getDisplayManager().getDisplayInfo(displayId);
            uid = info == null ? null : info.getUniqueId();
        } catch (Throwable t) {
            fail(devBackoff, "display info of display " + displayId, t, now);
            return;
        }
        if (uid == null || uid.isEmpty()) {
            noAssocDisplay = displayId; // re-checked only for another display
            Ln.i(P + "no device: display " + displayId + " has no uniqueId, the pad could not be associated with it");
            return;
        }
        Device nd;
        try {
            nd = new Device(displayId, uid, cfg.vendor, cfg.product);
        } catch (Throwable t) {
            fail(devBackoff, "create UHID device", t, now);
            return;
        }
        device = nd;
        if (stopping) {
            nd.close("stop");
            return;
        }
        devBackoff.success();
        Ln.i(P + "device '" + PadLogic.DEVICE_NAME + "' " + Logic.hex4(cfg.vendor) + ":" + Logic.hex4(cfg.product) + " bus virtual created for display "
                + displayId + ", associated by port " + PHYS + " with uniqueId " + uid);
        synchronized (io) {
            lastReport = null;
            pushLocked(); // current state (neutral unless something is held)
        }
    }

    /** One UHID device; the fd is written and closed only under {@link #io}. */
    private final class Device {
        final int displayId;
        private final FileDescriptor fd;
        private final boolean associated = true;
        private boolean closed; // io

        /** Association first (so the device is on the display from its first event), then UHID_CREATE2; undone if the create fails. */
        Device(int displayId, String uid, int vendor, int product) throws Exception {
            this.displayId = displayId;
            // upstream wrapper (logs and swallows reflection errors itself)
            ServiceManager.getInputManager().addUniqueIdAssociationByPort(PHYS, uid);
            FileDescriptor f = null;
            try {
                f = Os.open("/dev/uhid", OsConstants.O_RDWR | OsConstants.O_CLOEXEC, 0);
                byte[] req = PadLogic.uhidCreate2(PadLogic.DEVICE_NAME, PHYS, vendor, product, PadLogic.reportDescriptor(), ByteOrder.nativeOrder());
                int n = Os.write(f, req, 0, req.length);
                if (n != req.length) {
                    throw new IOException("UHID_CREATE2 write returned " + n + " of " + req.length);
                }
            } catch (Exception e) {
                if (f != null) {
                    closeFd(f);
                }
                try {
                    ServiceManager.getInputManager().removeUniqueIdAssociationByPort(PHYS);
                } catch (Throwable ignored) {
                    // logged by the wrapper
                }
                throw e;
            }
            this.fd = f;
        }

        boolean isClosed() {
            synchronized (io) {
                return closed;
            }
        }

        /** Caller holds io. */
        void writeLocked(byte[] report) throws Exception {
            if (closed) {
                return;
            }
            byte[] req = PadLogic.uhidInput2(report, ByteOrder.nativeOrder());
            int n = Os.write(fd, req, 0, req.length);
            if (n != req.length) {
                throw new IOException("UHID_INPUT2 write returned " + n);
            }
        }

        /** Idempotent, any thread. Closing the fd destroys the device (Documentation/hid/uhid.rst). */
        void close(String why) {
            synchronized (io) {
                if (closed) {
                    return;
                }
                try {
                    writeLocked(PadLogic.hidReport(PadLogic.PadState.NEUTRAL)); // nothing stays held in the game
                } catch (Throwable ignored) {
                    // the device goes away anyway
                }
                closed = true;
                closeFd(fd);
                if (associated) {
                    try {
                        ServiceManager.getInputManager().removeUniqueIdAssociationByPort(PHYS);
                    } catch (Throwable t) {
                        error("remove association " + PHYS, t);
                    }
                }
                lastReport = null;
            }
            Ln.i(P + "device destroyed (" + why + ")");
        }
    }

    private static void closeFd(FileDescriptor f) {
        try {
            Os.close(f);
        } catch (Throwable ignored) {
            // nothing to do
        }
    }

    // ---- merged state -> UHID (input threads) ----

    /** Only the current reader of a side may change it (an old reader ending after a restart must not release the new one's press). */
    private void setTrigger(TriggerReader who, boolean down) {
        synchronized (io) {
            if (who != (who.isLeft ? left : right)) {
                return;
            }
            if (who.isLeft) {
                leftDown = down;
            } else {
                rightDown = down;
            }
            pushLocked();
        }
    }

    /** @return false if gen is no longer the current client */
    private boolean setApp(int gen, PadLogic.PadState s, boolean isPacket) {
        synchronized (io) {
            if (gen != clientGen) {
                return false;
            }
            app = s;
            if (isPacket) {
                packets++;
            }
            pushLocked();
            return true;
        }
    }

    /** Caller holds io: send the merged report if it differs from the last one sent. */
    private void pushLocked() {
        Device d = device;
        if (d == null || d.closed) {
            lastReport = null;
            return;
        }
        byte[] r = PadLogic.hidReport(PadLogic.merge(app, leftDown, mapLeft, rightDown, mapRight));
        if (Arrays.equals(r, lastReport)) {
            return;
        }
        try {
            d.writeLocked(r);
            lastReport = r;
            writeErrorLogged = false;
        } catch (Throwable t) {
            writeErrors++;
            lastError = "UHID write: " + SystemState.describe(t);
            if (!writeErrorLogged) {
                writeErrorLogged = true; // once per error streak, never per event
                Ln.w(P + lastError);
            }
        }
    }

    // ---- triggers ----

    private void keepTriggers(long now) {
        left = reap(left, "left");
        right = reap(right, "right");
        TriggerReader l = left;
        TriggerReader r = right;
        if (l != null && r != null) {
            if (l.opened && r.opened) {
                trigBackoff.success();
            }
            return;
        }
        if (!trigBackoff.allowed(now)) {
            return;
        }
        if (!is64BitProcess()) {
            once("abi", "trigger readers not started: this process is not 64-bit, so struct input_event is not the 24-byte layout read here");
            return;
        }
        Lookup res;
        LookupJob j = job;
        if (j != null) {
            if (!j.done) {
                return; // getevent lookup in flight: never a second one
            }
            job = null;
            res = j.result;
        } else if (cachedNodes != null) {
            res = cachedNodes;
        } else {
            res = Lookup.findQuick();
            if (!res.complete()) {
                if (loggedOnce.add("sysfs-diag")) {
                    Ln.d(P + "sysfs lookup: " + sysfsDiag + "; " + res.detail + "; trying getevent -pl on thread redcast-lookup");
                }
                LookupJob nj = new LookupJob(res);
                job = nj;
                nj.thread.start(); // getevent -pl on its own thread; result picked up by a later tick
                if (stopping) {
                    nj.cancel();
                }
                return;
            }
        }
        if (res.complete()) {
            cachedNodes = res; // for the session; dropped when a reader fails
        }
        String desc = "left=" + res.left + " right=" + res.right + " via " + res.method;
        nodesStatus = desc;
        if (!desc.equals(lookupLogged)) {
            lookupLogged = desc;
            Ln.i(P + "trigger nodes: " + desc + (res.detail.isEmpty() ? "" : " (" + res.detail + ")"));
        }
        if (l == null && res.left != null) {
            TriggerReader t = new TriggerReader(res.left, PadLogic.KEY_F7, true);
            left = t; // current before its first event
            start(t);
        }
        if (r == null && res.right != null) {
            TriggerReader t = new TriggerReader(res.right, PadLogic.KEY_F8, false);
            right = t;
            start(t);
        }
        if (res.left == null || res.right == null) {
            once("lookup-hint", "trigger device(s) not found via sysfs, /proc or getevent -pl; the Probe (section h) shows each method");
            fail(trigBackoff, "trigger device(s) not found: " + desc, null, now);
        }
    }

    /** android.os.Process.is64Bit() (API 23); unknown counts as 64-bit (the record check in the reader still guards). */
    private static boolean is64BitProcess() {
        try {
            return android.os.Process.is64Bit();
        } catch (Throwable t) {
            return true;
        }
    }

    private void start(TriggerReader t) {
        t.thread.start();
        if (stopping) {
            t.stop = true;
        }
    }

    /** A dead reader is removed; a failure counts for the back-off. */
    private TriggerReader reap(TriggerReader t, String which) {
        if (t == null || t.thread.isAlive()) {
            return t;
        }
        if (t.failed) {
            cachedNodes = null; // node may have moved: look it up again (under the back-off)
            // logged once per distinct error by fail(), retried under the back-off
            fail(trigBackoff, which + " trigger reader " + t.path + " ended: " + t.error, null, System.currentTimeMillis());
        } else {
            Ln.i(P + which + " trigger reader ended");
        }
        return null;
    }

    private final class TriggerReader implements Runnable {
        final String path;
        final int code;
        final boolean isLeft;
        final Thread thread;
        volatile boolean stop;
        volatile boolean opened;
        volatile boolean failed;
        volatile String error;

        TriggerReader(String path, int code, boolean isLeft) {
            this.path = path;
            this.code = code;
            this.isLeft = isLeft;
            thread = new Thread(this, "redcast-vpad-" + (isLeft ? "left" : "right"));
            thread.setDaemon(true);
        }

        @Override
        public void run() {
            FileDescriptor fd = null;
            try {
                fd = Os.open(path, OsConstants.O_RDONLY | OsConstants.O_CLOEXEC, 0);
                opened = true;
                byte[] buf = new byte[PadLogic.INPUT_EVENT_SIZE * 16];
                StructPollfd p = new StructPollfd();
                p.fd = fd;
                p.events = (short) OsConstants.POLLIN;
                StructPollfd[] ps = {p};
                boolean down = false;
                int bad = OsConstants.POLLERR | OsConstants.POLLHUP | OsConstants.POLLNVAL;
                while (!stop && !stopping) {
                    p.revents = 0;
                    if (Os.poll(ps, POLL_TIMEOUT_MS) <= 0) {
                        continue; // timeout: re-check the stop flags
                    }
                    if ((p.revents & bad) != 0) {
                        throw new IOException("poll revents 0x" + Integer.toHexString(p.revents));
                    }
                    if ((p.revents & OsConstants.POLLIN) == 0) {
                        continue;
                    }
                    int n = Os.read(fd, buf, 0, buf.length);
                    if (n <= 0) {
                        throw new IOException("read returned " + n);
                    }
                    if (n % PadLogic.INPUT_EVENT_SIZE != 0) {
                        throw new IOException("read " + n + " bytes, not a multiple of " + PadLogic.INPUT_EVENT_SIZE + " (32-bit input_event?)");
                    }
                    for (int off = 0; off < n; off += PadLogic.INPUT_EVENT_SIZE) {
                        if (!PadLogic.plausibleEvent(buf, off)) {
                            // stops this reader (one log line via reap); records do not look like 24-byte input_event
                            throw new IOException("record at " + off + " does not look like a 24-byte input_event (32-bit layout?), reader stopped");
                        }
                        int v = PadLogic.keyValue(buf, off, code);
                        if (v == PadLogic.NOT_THE_KEY) {
                            continue;
                        }
                        boolean nd = PadLogic.triggerDown(down, v);
                        if (nd != down) {
                            down = nd;
                            setTrigger(this, down);
                        }
                    }
                }
            } catch (Throwable t) {
                error = SystemState.describe(t);
                failed = !stop && !stopping;
            } finally {
                try {
                    setTrigger(this, false); // a held trigger is released
                } catch (Throwable ignored) {
                    // status only
                }
                if (fd != null) {
                    closeFd(fd); // only this thread ever used fd
                }
            }
        }
    }

    // ---- TCP listener ----

    private void keepListener(long now) {
        Listener li = listener;
        if (!cfg.listenerWanted()) {
            if (li != null) {
                li.stop();
                listener = null;
            }
            once("no-token", "no valid " + PadLogic.KEY_VPAD_TOKEN + ": pad app listener not started (triggers still work)");
            return;
        }
        if (li != null && !li.thread.isAlive()) {
            if (li.failed) {
                fail(netBackoff, "listener 127.0.0.1:" + li.port + ": " + li.error, null, now);
            }
            listener = null;
            li = null;
        }
        if (li != null) {
            if (li.bound) {
                netBackoff.success();
            }
            return;
        }
        if (!netBackoff.allowed(now)) {
            return;
        }
        String modeProblem = confModeProblem();
        if (modeProblem != null) {
            once("conf-mode", "pad app listener not started: " + modeProblem + "; the config holds the token and must be mode 600"
                    + " (chmod 600 " + RedCast.CONF_PATH + "); triggers still work");
            return;
        }
        li = new Listener(cfg.port, cfg.token);
        listener = li;
        li.thread.start();
        if (stopping) {
            li.stop();
        }
    }

    /** null if the config file is accessible by its owner only (no group/other bits), else what is wrong. */
    private static String confModeProblem() {
        try {
            int mode = Os.stat(RedCast.CONF_PATH).st_mode & 07777;
            if ((mode & 077) != 0) {
                return RedCast.CONF_PATH + " has mode " + Integer.toOctalString(mode) + " (group/other may access it)";
            }
            return null;
        } catch (Throwable t) {
            return "cannot stat " + RedCast.CONF_PATH + ": " + SystemState.describe(t);
        }
    }

    private static final java.security.SecureRandom RANDOM = new java.security.SecureRandom();

    private final class Listener implements Runnable {
        final int port;
        private final String token;
        final Thread thread;
        volatile boolean stop;
        volatile boolean bound;
        volatile boolean failed;
        volatile String error;
        private volatile ServerSocket server;
        private volatile Socket client;
        private boolean rejectLogged;

        Listener(int port, String token) {
            this.port = port;
            this.token = token;
            thread = new Thread(this, "redcast-vpad-listen");
            thread.setDaemon(true);
        }

        void stop() {
            stop = true;
            closeQuietly(server);
            closeQuietly(client);
        }

        @Override
        public void run() {
            ServerSocket ss = null;
            try {
                ss = new ServerSocket();
                server = ss;
                if (stop || stopping) {
                    return;
                }
                ss.setReuseAddress(true);
                // loopback only, never the wildcard address
                ss.bind(new InetSocketAddress(InetAddress.getByAddress(new byte[]{127, 0, 0, 1}), port), 1);
                ss.setSoTimeout(SOCKET_TIMEOUT_MS);
                bound = true;
                Ln.i(P + "listening on 127.0.0.1:" + port);
                while (!stop && !stopping) {
                    Socket s;
                    try {
                        s = ss.accept();
                    } catch (SocketTimeoutException e) {
                        continue;
                    }
                    accept(s);
                }
            } catch (Throwable t) {
                if (!stop && !stopping) {
                    failed = true;
                    error = SystemState.describe(t);
                }
            } finally {
                closeQuietly(ss);
                dropClient();
                if (bound) {
                    Ln.i(P + "listener on 127.0.0.1:" + port + " closed");
                }
            }
        }

        /** Handshake on this thread (a pending connection never disturbs the connected client); replace the client only on success. */
        private void accept(Socket s) {
            boolean ok = false;
            try {
                if (s.getInetAddress() != null && s.getInetAddress().isLoopbackAddress()) {
                    s.setTcpNoDelay(true);
                    ok = handshake(s);
                }
            } catch (Throwable t) {
                ok = false;
            }
            if (!ok || stop || stopping) {
                closeQuietly(s);
                rejected++;
                if (!rejectLogged) {
                    rejectLogged = true; // first one only; the count is in the status file
                    Ln.w(P + "rejected a connection (wrong or missing handshake)");
                }
                return;
            }
            final int gen;
            synchronized (io) {
                clientGen++;
                gen = clientGen;
                clientOwner = this;
                app = PadLogic.PadState.NEUTRAL; // the new client starts neutral
                pushLocked();
            }
            Socket old = client;
            client = s;
            clientConnected = true;
            closeQuietly(old);
            Ln.i(P + (old != null ? "pad app connection replaced by a new one" : "pad app connected"));
            Thread t = new Thread(new Runnable() {
                @Override
                public void run() {
                    clientLoop(s, gen);
                }
            }, "redcast-vpad-client");
            t.setDaemon(true);
            t.start();
        }

        /** Challenge-response (PadLogic / VPAD.md): hello with a fresh nonce, check the client's mac, answer "OK mac2". */
        private boolean handshake(Socket s) throws IOException {
            long deadline = System.nanoTime() + TimeUnit.MILLISECONDS.toNanos(PadLogic.HANDSHAKE_TIMEOUT_MS);
            byte[] nonce = new byte[PadLogic.NONCE_BYTES];
            RANDOM.nextBytes(nonce);
            String serverNonce = PadLogic.hex(nonce);
            OutputStream o = s.getOutputStream();
            o.write(PadLogic.serverHello(serverNonce));
            o.flush();
            InputStream in = s.getInputStream();
            byte[] line = new byte[PadLogic.HANDSHAKE_MAX];
            int len = 0;
            while (!stop && !stopping) {
                long remaining = TimeUnit.NANOSECONDS.toMillis(deadline - System.nanoTime());
                if (remaining <= 0) {
                    return false;
                }
                s.setSoTimeout((int) Math.min(remaining, SOCKET_TIMEOUT_MS));
                int b;
                try {
                    b = in.read(); // one byte at a time: nothing after the '\n' is consumed here
                } catch (SocketTimeoutException e) {
                    continue;
                }
                if (b < 0) {
                    return false;
                }
                if (b == '\n') {
                    String clientNonce = PadLogic.checkClientReply(line, len, token, serverNonce);
                    if (clientNonce == null) {
                        return false;
                    }
                    o.write(PadLogic.serverOk(token, clientNonce, serverNonce));
                    o.flush();
                    return true;
                }
                if (len == line.length) {
                    return false;
                }
                line[len++] = (byte) b;
            }
            return false;
        }

        private void clientLoop(Socket s, int gen) {
            long n = 0;
            String why = "disconnected";
            try {
                s.setSoTimeout(IDLE_CHECK_MS);
                InputStream in = s.getInputStream();
                byte[] buf = new byte[PadLogic.PACKET_SIZE * 8];
                PadLogic.PacketBuffer pb = new PadLogic.PacketBuffer();
                List<PadLogic.PadState> out = new ArrayList<>();
                long lastPacket = nowMs();
                boolean idle = false;
                boolean idleLogged = false;
                loop:
                while (!stop && !stopping) {
                    int r;
                    try {
                        r = in.read(buf);
                    } catch (SocketTimeoutException e) {
                        r = 0;
                    }
                    if (r < 0) {
                        break;
                    }
                    out.clear();
                    boolean ok = pb.offer(buf, 0, r, out);
                    for (PadLogic.PadState st : out) {
                        if (!setApp(gen, st, true)) {
                            break loop; // replaced
                        }
                        n++;
                        lastPacket = nowMs();
                        idle = false;
                    }
                    if (!idle && PadLogic.idleExpired(lastPacket, nowMs())) {
                        // S2: no packet for 500 ms: neutral, connection stays open; the next packet resumes
                        if (!setApp(gen, PadLogic.PadState.NEUTRAL, false)) {
                            break;
                        }
                        idle = true;
                        idleCount++;
                        if (!idleLogged) {
                            idleLogged = true; // first time per connection only; the count is in the status file
                            Ln.i(P + "pad app sent nothing for " + PadLogic.IDLE_TIMEOUT_MS + " ms: state set to neutral until its next packet");
                        }
                    } else if (out.isEmpty()) {
                        synchronized (io) {
                            if (gen != clientGen) {
                                break;
                            }
                        }
                    }
                    if (!ok) {
                        why = "sent garbage (wrong magic byte), closed";
                        break;
                    }
                }
            } catch (Throwable t) {
                why = "connection error: " + SystemState.describe(t);
            } finally {
                closeQuietly(s);
                boolean current;
                synchronized (io) {
                    current = gen == clientGen;
                    if (current) {
                        clientGen++;
                        clientOwner = null;
                        app = PadLogic.PadState.NEUTRAL; // app-held buttons/axes back to neutral
                        pushLocked();
                    }
                }
                if (current) {
                    clientConnected = false;
                    if (client == s) {
                        client = null;
                    }
                    Ln.i(P + "pad app " + why + " (" + n + " packets)");
                }
            }
        }

        private void dropClient() {
            Socket c = client;
            client = null;
            closeQuietly(c);
            boolean mine;
            synchronized (io) {
                mine = clientOwner == this; // a newer listener's client is left alone
                if (mine) {
                    clientGen++;
                    clientOwner = null;
                    app = PadLogic.PadState.NEUTRAL;
                    pushLocked();
                }
            }
            if (mine) {
                clientConnected = false;
                Ln.i(P + "pad app disconnected (listener stopped)");
            }
        }
    }

    private static void closeQuietly(Closeable c) {
        if (c != null) {
            try {
                c.close();
            } catch (Throwable ignored) {
                // nothing to do
            }
        }
    }

    private static void closeQuietly(ServerSocket s) {
        if (s != null) {
            try {
                s.close();
            } catch (Throwable ignored) {
                // nothing to do
            }
        }
    }

    private static void closeQuietly(Socket s) {
        if (s != null) {
            try {
                s.close();
            } catch (Throwable ignored) {
                // nothing to do
            }
        }
    }

    // ---- name -> event node ----

    /** Result of the trigger node lookup. */
    static final class Lookup {
        String left;
        String right;
        String method = "none";
        String detail = "";

        boolean complete() {
            return left != null && right != null;
        }

        /**
         * The quick part of the chain, safe on the keeper thread: sysfs, then /proc/bus/input/devices (file reads only). The first that finds
         * both names wins. getevent -pl is NOT run here (see {@link LookupJob}).
         */
        static Lookup findQuick() {
            Lookup best = new Lookup();
            StringBuilder err = new StringBuilder();
            for (String m : new String[]{"sysfs", "proc"}) {
                Map<String, String> map;
                try {
                    map = byMethod(m);
                } catch (Throwable t) {
                    append(err, m + ": " + SystemState.describe(t));
                    continue;
                }
                if (best.offer(map, m, err)) {
                    return best;
                }
            }
            best.detail = err.toString();
            return best;
        }

        /** Take the names from one method's map; true if both are now known. */
        boolean offer(Map<String, String> map, String m, StringBuilder err) {
            String l = map.get(PadLogic.NAME_LEFT);
            String r = map.get(PadLogic.NAME_RIGHT);
            if (l != null && r != null) {
                left = l;
                right = r;
                method = m;
                detail = err.toString();
                return true;
            }
            append(err, m + ": " + (l == null && r == null ? "names not found (" + map.size() + " devices)" : "only " + (l != null ? "left" : "right")
                    + " found"));
            if (left == null && right == null && (l != null || r != null)) {
                left = l;
                right = r;
                method = m + " (partial)";
            }
            detail = err.toString();
            return false;
        }

        /** One method by name (the Probe runs all three; the module runs "getevent" only on a {@link LookupJob} thread). */
        static Map<String, String> byMethod(String m) throws Exception {
            if ("sysfs".equals(m)) {
                return viaSysfs();
            }
            if ("proc".equals(m)) {
                String text = Logic.readText(new File("/proc/bus/input/devices"));
                if (text == null) {
                    throw new IOException("/proc/bus/input/devices not readable");
                }
                return PadLogic.parseProcDevices(text);
            }
            return PadLogic.parseGetevent(runGetevent(new AtomicReference<Process>(), new AtomicBoolean()));
        }

        static void append(StringBuilder sb, String s) {
            if (sb.length() > 0) {
                sb.append("; ");
            }
            sb.append(s);
        }
    }

    /**
     * One run of {@code getevent -pl} on its own short-lived daemon thread "redcast-lookup": never on the keeper thread, never with
     * RedCast's lock, {@link #ctl} or {@link #io} held. The child is killed after 1.5 s; output capped at 256 KB. {@link #cancel} (stop)
     * sets a flag and destroys the child; nobody waits for this thread.
     */
    private static final class LookupJob implements Runnable {
        final Thread thread = new Thread(this, "redcast-lookup");
        private final Lookup quick;
        private final AtomicReference<Process> proc = new AtomicReference<>();
        private final AtomicBoolean cancelled = new AtomicBoolean();
        volatile Lookup result;
        volatile boolean done;

        LookupJob(Lookup quick) {
            this.quick = quick;
            thread.setDaemon(true);
        }

        @Override
        public void run() {
            Lookup res = new Lookup();
            res.left = quick.left;
            res.right = quick.right;
            res.method = quick.method;
            StringBuilder err = new StringBuilder(quick.detail);
            try {
                Map<String, String> map = PadLogic.parseGetevent(runGetevent(proc, cancelled));
                Lookup ge = new Lookup();
                if (ge.offer(map, "getevent", new StringBuilder())) {
                    res.left = ge.left;
                    res.right = ge.right;
                    res.method = "getevent";
                } else {
                    Lookup.append(err, "getevent: " + ge.detail);
                    if (res.left == null && res.right == null && (ge.left != null || ge.right != null)) {
                        res.left = ge.left;
                        res.right = ge.right;
                        res.method = "getevent (partial)";
                    }
                }
            } catch (Throwable t) {
                Lookup.append(err, "getevent: " + SystemState.describe(t));
            } finally {
                res.detail = err.toString();
                result = res;
                done = true;
            }
        }

        void cancel() {
            cancelled.set(true);
            Process p = proc.get();
            if (p != null) {
                p.destroy();
            }
        }
    }

    /** Last sysfs diagnosis (what was listed / read and what failed), for the debug log and the Probe. */
    static volatile String sysfsDiag = "-";

    /** /sys/class/input/eventN/device/name for every eventN. Records in {@link #sysfsDiag} why nothing may be found. */
    static Map<String, String> viaSysfs() throws IOException {
        File dir = new File("/sys/class/input");
        String[] entries = dir.list();
        if (entries == null) {
            sysfsDiag = "list " + dir + " returned null (missing or denied, e.g. SELinux)";
            throw new IOException("cannot list " + dir);
        }
        Arrays.sort(entries);
        Map<String, String> m = new LinkedHashMap<>();
        int events = 0;
        int unreadable = 0;
        String firstErr = null;
        for (String e : entries) {
            String node = PadLogic.nodeOfSysEntry(e);
            if (node == null) {
                continue;
            }
            events++;
            File nf = new File(dir, e + "/device/name");
            String name;
            try {
                name = readSmall(nf);
            } catch (IOException x) {
                unreadable++;
                if (firstErr == null) {
                    firstErr = nf + ": " + x.getMessage();
                }
                continue;
            }
            if (!name.trim().isEmpty() && !m.containsKey(name.trim())) {
                m.put(name.trim(), node);
            }
        }
        sysfsDiag = "listed " + dir + ": " + entries.length + " entries, " + events + " eventN, " + m.size() + " names read, " + unreadable
                + " unreadable" + (firstErr == null ? "" : " (first: " + firstErr + ")");
        return m;
    }

    /** Up to 4 KB of a small file (sysfs reports 4096 as size, so no isFile/length check; the real error message is kept). */
    private static String readSmall(File f) throws IOException {
        java.io.FileInputStream in = new java.io.FileInputStream(f);
        try {
            byte[] buf = new byte[4096];
            int len = 0;
            int n;
            while (len < buf.length && (n = in.read(buf, len, buf.length - len)) > 0) {
                len += n;
            }
            return new String(buf, 0, len, Charset.forName("UTF-8"));
        } finally {
            in.close();
        }
    }

    static final long GETEVENT_TIMEOUT_MS = 1500;
    static final int GETEVENT_MAX_BYTES = 256 * 1024;

    /**
     * Runs "getevent -pl" once on the CALLING thread (it exits after printing). No watchdog thread: the caller polls available() / exit,
     * and the child is destroyed after 1.5 s, on cancel, or once the 256 KB cap is reached.
     *
     * @param holder    receives the child (so another thread can destroy it)
     * @param cancelled checked every 20 ms
     */
    static String runGetevent(AtomicReference<Process> holder, AtomicBoolean cancelled) throws Exception {
        ProcessBuilder pb = new ProcessBuilder("/system/bin/getevent", "-pl");
        pb.redirectErrorStream(true);
        Process p = pb.start();
        holder.set(p);
        long deadline = System.nanoTime() + TimeUnit.MILLISECONDS.toNanos(GETEVENT_TIMEOUT_MS);
        ByteArrayOutputStream out = new ByteArrayOutputStream();
        try {
            if (cancelled.get()) {
                throw new IOException("cancelled");
            }
            InputStream in = p.getInputStream();
            byte[] buf = new byte[4096];
            while (true) {
                int av = in.available();
                if (av > 0) {
                    int n = in.read(buf, 0, Math.min(av, buf.length));
                    if (n < 0) {
                        break;
                    }
                    out.write(buf, 0, Math.min(n, GETEVENT_MAX_BYTES - out.size()));
                    if (out.size() >= GETEVENT_MAX_BYTES) {
                        break; // cap reached: child destroyed below
                    }
                    continue;
                }
                boolean exited;
                try {
                    p.exitValue();
                    exited = true;
                } catch (IllegalThreadStateException e) {
                    exited = false;
                }
                if (exited) {
                    // writer gone: the pipe ends with EOF; still capped
                    int n;
                    while (out.size() < GETEVENT_MAX_BYTES && (n = in.read(buf)) > 0) {
                        out.write(buf, 0, Math.min(n, GETEVENT_MAX_BYTES - out.size()));
                    }
                    break;
                }
                if (cancelled.get()) {
                    throw new IOException("cancelled");
                }
                if (System.nanoTime() - deadline > 0) {
                    throw new IOException("getevent -pl did not finish within " + GETEVENT_TIMEOUT_MS + " ms, killed");
                }
                Thread.sleep(20);
            }
            return new String(out.toByteArray(), Charset.forName("UTF-8"));
        } finally {
            p.destroy();
        }
    }
    // ---- status / errors ----

    private void fail(Logic.Backoff b, String what, Throwable t, long now) {
        String msg = what + (t == null ? "" : ": " + SystemState.describe(t));
        if (b.newError(msg)) {
            Ln.w(P + msg);
        }
        if (b.failure(now)) {
            Ln.w(P + Logic.Backoff.MAX_FAILURES + " consecutive failures (" + what + "), pausing for " + (Logic.Backoff.PAUSE_MS / 1000) + " s");
        }
        lastError = msg;
    }

    private void error(String what, Throwable t) {
        String msg = what + ": " + SystemState.describe(t);
        if (!msg.equals(lastError)) {
            lastError = msg;
            try {
                Ln.w(P + msg);
            } catch (Throwable ignored) {
                // nothing left
            }
        }
    }

    private void once(String key, String msg) {
        if (loggedOnce.add(key)) {
            Ln.i(P + msg);
        }
    }

    /** Status file lines (no lock needed: volatile fields only). */
    String status() {
        StringBuilder sb = new StringBuilder();
        Device d = device;
        boolean created = d != null && !d.isClosed();
        sb.append("vpad_device=").append(created ? "1 display=" + d.displayId + (d.associated ? " port=" + PHYS : " no-association") : "0").append('\n');
        TriggerReader l = left;
        TriggerReader r = right;
        sb.append("vpad_trigger_nodes=").append(nodesStatus).append('\n');
        sb.append("vpad_trigger_readers=left:").append(l != null && l.opened ? "open" : "-").append(" right:")
                .append(r != null && r.opened ? "open" : "-").append('\n');
        Listener li = listener;
        sb.append("vpad_listener=").append(li == null ? (cfg.listenerWanted() ? "down" : "off") : (li.bound ? "127.0.0.1:" + li.port : "starting"))
                .append('\n');
        sb.append("vpad_client_connected=").append(clientConnected ? 1 : 0).append('\n');
        sb.append("vpad_packets=").append(packets).append('\n');
        sb.append("vpad_rejected_connections=").append(rejected).append('\n');
        sb.append("vpad_idle_timeouts=").append(idleCount).append('\n');
        sb.append("vpad_write_errors=").append(writeErrors).append('\n');
        sb.append("vpad_last_error=").append(lastError.replace('\n', ' ')).append('\n');
        return sb.toString();
    }

    String summary() {
        return "packets " + packets + ", rejected " + rejected;
    }

    private static boolean eq(String a, String b) {
        return a == null ? b == null : a.equals(b);
    }
}
