package com.genymobile.scrcpy.redcast;

import com.genymobile.scrcpy.util.Ln;

import android.system.Os;
import android.system.OsConstants;
import android.system.StructPollfd;
import android.view.InputDevice;

import java.io.FileDescriptor;
import java.io.IOException;
import java.util.Arrays;
import java.util.Collections;
import java.util.HashSet;
import java.util.Set;
import java.util.concurrent.atomic.AtomicBoolean;
import java.util.concurrent.atomic.AtomicReference;

/**
 * "Hold Create + Options (View + Menu) for two seconds = Stop" for game controllers connected to the phone.
 * <p>
 * A game on scrcpy's display has no exit, and the Stop button is on the PC. This watches the controllers the phone
 * sees (only devices that have both buttons; never the touchscreen or a keyboard) and prints one line when both
 * buttons were held long enough. RedCast Play reads that line from scrcpy's output and stops the session the normal way.
 * Nothing on the phone is changed.
 */
final class StopHold {

    private static final String P = "[redcast] ";
    private static final int POLL_TIMEOUT_MS = 100;
    private static final long RESCAN_MS = 3000;

    private static final Set<String> OPEN = Collections.synchronizedSet(new HashSet<String>());
    private static volatile boolean stop;
    private static Thread scanner;

    private StopHold() {
    }

    static synchronized void start() {
        if (scanner != null) {
            return;
        }
        stop = false;
        Thread t = new Thread(new Runnable() {
            @Override
            public void run() {
                scan();
            }
        }, "redcast-stophold");
        t.setDaemon(true);
        scanner = t;
        t.start();
    }

    static void stop() {
        stop = true;
    }

    /** Looks for controllers again whenever the phone's list of input devices changes (a controller connects or wakes up). */
    private static void scan() {
        try {
            if (!android.os.Process.is64Bit()) {
                Ln.i(P + "stop hold not started: this process is not 64-bit");
                return;
            }
        } catch (Throwable ignored) {
            // unknown counts as 64-bit: the record check in the reader still guards
        }
        int[] seen = null;
        boolean saidError = false;
        while (!stop) {
            try {
                int[] ids = InputDevice.getDeviceIds();
                if (!Arrays.equals(ids, seen)) {
                    seen = ids;
                    String text = VirtualPad.runGetevent(new AtomicReference<Process>(), new AtomicBoolean(false));
                    for (String node : StopLogic.gamepadNodes(text)) {
                        if (OPEN.add(node)) {
                            Thread t = new Thread(new Reader(node), "redcast-stophold-" + node.substring(node.lastIndexOf('/') + 1));
                            t.setDaemon(true);
                            t.start();
                        }
                    }
                }
            } catch (Throwable t) {
                seen = null; // try again at the next round
                if (!saidError) {
                    saidError = true;
                    Ln.w(P + "stop hold: could not list the controllers: " + SystemState.describe(t));
                }
            }
            try {
                Thread.sleep(RESCAN_MS);
            } catch (InterruptedException e) {
                return;
            }
        }
    }

    private static final class Reader implements Runnable {
        private final String node;

        Reader(String node) {
            this.node = node;
        }

        @Override
        public void run() {
            FileDescriptor fd = null;
            try {
                fd = Os.open(node, OsConstants.O_RDONLY | OsConstants.O_CLOEXEC, 0);
                Ln.i(P + "stop hold: watching the controller on " + node + " (hold Create + Options for two seconds to stop)");
                byte[] buf = new byte[PadLogic.INPUT_EVENT_SIZE * 16];
                StructPollfd p = new StructPollfd();
                p.fd = fd;
                p.events = (short) OsConstants.POLLIN;
                StructPollfd[] ps = {p};
                int bad = OsConstants.POLLERR | OsConstants.POLLHUP | OsConstants.POLLNVAL;
                boolean select = false;
                boolean start = false;
                boolean fired = false;
                long since = 0;
                while (!stop) {
                    p.revents = 0;
                    int ready = Os.poll(ps, POLL_TIMEOUT_MS);
                    if (ready > 0) {
                        if ((p.revents & bad) != 0) {
                            throw new IOException("poll revents 0x" + Integer.toHexString(p.revents));
                        }
                        if ((p.revents & OsConstants.POLLIN) != 0) {
                            int n = Os.read(fd, buf, 0, buf.length);
                            if (n <= 0 || n % PadLogic.INPUT_EVENT_SIZE != 0) {
                                throw new IOException("read returned " + n);
                            }
                            for (int off = 0; off < n; off += PadLogic.INPUT_EVENT_SIZE) {
                                if (!PadLogic.plausibleEvent(buf, off)) {
                                    throw new IOException("record does not look like a 24-byte input_event");
                                }
                                boolean was = select && start;
                                int v = PadLogic.keyValue(buf, off, StopLogic.BTN_SELECT);
                                if (v == 0 || v == 1) {
                                    select = v == 1;
                                }
                                v = PadLogic.keyValue(buf, off, StopLogic.BTN_START);
                                if (v == 0 || v == 1) {
                                    start = v == 1;
                                }
                                boolean both = select && start;
                                if (both && !was) {
                                    since = android.os.SystemClock.uptimeMillis();
                                }
                                if (!both) {
                                    fired = false;
                                }
                            }
                        }
                    }
                    if (StopLogic.holdComplete(select, start, since, android.os.SystemClock.uptimeMillis(), fired)) {
                        fired = true;
                        Ln.i(StopLogic.MARKER);
                    }
                }
            } catch (Throwable t) {
                // a controller that disconnected ends here; it is opened again when it comes back
            } finally {
                OPEN.remove(node);
                if (fd != null) {
                    try {
                        Os.close(fd);
                    } catch (Throwable ignored) {
                        // nothing to do
                    }
                }
            }
        }
    }
}
