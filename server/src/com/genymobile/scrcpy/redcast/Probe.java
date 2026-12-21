package com.genymobile.scrcpy.redcast;

import com.genymobile.scrcpy.FakeContext;
import com.genymobile.scrcpy.Workarounds;
import com.genymobile.scrcpy.util.Settings;
import com.genymobile.scrcpy.wrappers.ServiceManager;

import android.content.ComponentName;
import android.content.Intent;
import android.os.Binder;
import android.os.Bundle;
import android.os.IBinder;
import android.os.Looper;
import android.os.Parcel;
import android.view.InputDevice;

import java.io.File;
import java.lang.reflect.InvocationHandler;
import java.lang.reflect.Method;
import java.lang.reflect.Proxy;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.List;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.TimeUnit;

/**
 * Standalone probe:
 * <pre>
 * CLASSPATH=/data/local/tmp/scrcpy-server-redcast app_process / com.genymobile.scrcpy.redcast.Probe [--cooler-read] [--cooler-bind]
 *     [--restore [--force]] [--detach-all-pads [--force]]
 * </pre>
 * Default run is read-only: config dump, settings values, real keyguard state, peekService and, only if a binder came back, getSdkVersion
 * (code 3); input devices and the association methods available. Never writes a setting, never starts an activity, never adds or removes
 * an input association, never calls setDeviceProperty unless --cooler-set is given. Listing the input devices registers this process's
 * input-device listener with the input manager (gone when the probe exits).
 * <ul>
 * <li>--cooler-read: registerCallback + getConnectedDevices (4) + hasDeviceConnected (5) + getDeviceProperty (7) + unregisterCallback.
 * WARNING: this can make the cooler app connect to the cooler and apply its saved scenario (fan, light, on/off).</li>
 * <li>--cooler-bind: one bind attempt with the game assistant's intent (action + package, BIND_AUTO_CREATE), then unbind. The bind creates
 * the SDK service if it is not running.</li>
 * <li>--restore: the same restore as a stale-journal start of the server; refused while the journal's owner is a live scrcpy server unless
 * --force is also given.</li>
 * <li>--detach-all-pads: removes the by-descriptor display association of every external gamepad/joystick whose associated display is not
 * the default display or cannot be read (rescue for a controller that stopped working); refused while a live scrcpy server owns the
 * journal unless --force is also given.</li>
 * <li>--cooler-set power=1|0 | smart=1|0 | level=N: ONE setDeviceProperty (code 6) on the first connected cooler, binder from peekService
 * only; prints the value before, the call's return (informational) and the value read back after 300 ms. Refuses level while smart
 * temperature control or destroyer mode reads on, or above maxCoolingLevel; refuses while a live scrcpy server has cooler entries in the
 * journal or runs with cooler=1 (status file), unless --force. Writes no journal: the change stays until changed back. Exit status 1 on
 * refusal or failure.</li>
 * </ul>
 */
public final class Probe {

    private static final int USER_CURRENT = -2;
    private static final int BIND_AUTO_CREATE = 1;

    private Probe() {
    }

    private static void out(String s) {
        System.out.println(s);
        System.out.flush();
    }

    private static void fail(String step, Throwable t) {
        out("  FAIL " + step + ": " + SystemState.describe(t));
    }

    /** A requested action (--restore, --detach-all-pads) was refused or failed: exit status 1. */
    private static boolean actionFailed;

    public static void main(String[] args) {
        Logic.ProbeArgs pa = Logic.parseProbeArgs(args);
        if (pa.unknown != null) {
            // before doing anything
            out("unknown argument: " + pa.unknown);
            out(Logic.PROBE_USAGE);
            System.exit(2);
            return;
        }
        boolean coolerRead = pa.coolerRead;
        boolean coolerBind = pa.coolerBind;
        boolean restore = pa.restore;
        boolean detachAllPads = pa.detachAllPads;
        boolean force = pa.force;
        CoolerLogic.SetRequest coolerSet = pa.coolerSet;
        if (force && !restore && !detachAllPads && coolerSet == null) {
            out("--force alone does nothing (only with --restore, --detach-all-pads or --cooler-set)");
        }
        out("RedCast probe " + RedCast.VERSION + (coolerRead ? " --cooler-read" : "") + (coolerBind ? " --cooler-bind" : "")
                + (restore ? " --restore" : "") + (detachAllPads ? " --detach-all-pads" : "") + (force ? " --force" : "")
                + (coolerSet != null ? " --cooler-set " + coolerSet : ""));
        // 0. environment like the server (ActivityThread needs a Looper; FakeContext needs Workarounds)
        try {
            Looper.prepareMainLooper();
            Workarounds.apply();
            out("env: looper + workarounds ok");
        } catch (Throwable t) {
            fail("env", t);
        }

        // a. config + settings
        out("== a. config and settings");
        try {
            File f = new File(RedCast.CONF_PATH);
            out("  " + RedCast.CONF_PATH + " present=" + f.isFile() + (f.isFile() ? " len=" + f.length() + " mtime=" + f.lastModified() : ""));
            out("  parsed: " + Logic.readFile(f));
            File j = new File(Restore.JOURNAL_PATH);
            out("  " + Restore.JOURNAL_PATH + " present=" + j.exists() + (j.exists() ? " content: " + Logic.Journal.parse(Logic.readText(j)) : ""));
        } catch (Throwable t) {
            fail("config", t);
        }
        printSetting(Settings.TABLE_SYSTEM, "keyguard_is_showing");
        printSetting(Settings.TABLE_SYSTEM, "fan_state_of_manual");
        printSetting(Settings.TABLE_SYSTEM, "fan_state_of_mode");
        printSetting(Settings.TABLE_GLOBAL, "nubia_game_scene");
        printSetting(Settings.TABLE_GLOBAL, "game_fan_off_on");

        // b. real keyguard state
        out("== b. real keyguard state");
        try {
            StringBuilder err = new StringBuilder();
            Boolean locked = SystemState.isKeyguardLocked(err);
            out("  keyguardLocked=" + locked + " via " + SystemState.keyguardMethod() + (err.length() > 0 ? " err=" + err : ""));
        } catch (Throwable t) {
            fail("keyguard", t);
        }
        try {
            StringBuilder err = new StringBuilder();
            Boolean interactive = SystemState.isInteractive(err);
            out("  interactive=" + interactive + " via " + SystemState.interactiveMethod() + (err.length() > 0 ? " err=" + err : ""));
        } catch (Throwable t) {
            fail("interactive", t);
        }

        // c. cooler binder
        out("== c. cooler binder");
        try {
            cooler(coolerRead, coolerBind);
        } catch (Throwable t) {
            fail("cooler", t);
        }

        // d. input devices and association methods (read-only)
        out("== d. input devices");
        try {
            inputDevices();
        } catch (Throwable t) {
            fail("input devices", t);
        }
        out("== e. input association methods (listed" + (detachAllPads ? "" : ", never called") + ")");
        try {
            associationMethods();
        } catch (Throwable t) {
            fail("association methods", t);
        }

        out("== h. virtual pad (read-only: opens and closes, writes nothing, binds and closes)");
        try {
            vpadProbe();
        } catch (Throwable t) {
            fail("vpad", t);
        }

        if (restore) {
            out("== f. --restore");
            try {
                restoreJournal(force);
            } catch (Throwable t) {
                actionFailed = true;
                fail("restore", t);
            }
        }
        if (detachAllPads) {
            out("== g. --detach-all-pads");
            try {
                detachAllPads(force);
            } catch (Throwable t) {
                actionFailed = true;
                fail("detach-all-pads", t);
            }
        }

        if (coolerSet != null) {
            out("== i. --cooler-set " + coolerSet);
            try {
                coolerSet(coolerSet, force);
            } catch (Throwable t) {
                actionFailed = true;
                fail("cooler-set", t);
            }
        }

        if (!restore && !detachAllPads && coolerSet == null) {
            out("summary: read-only run: no setting written, no input association added or removed, no activity started"
                    + (coolerBind ? "" : ", no bind") + (coolerRead ? "; --cooler-read registered and unregistered a cooler callback" : "")
                    + "; listing the input devices registered this process's input-device listener with the input manager (gone at exit)"
                    + "; vpad checks only opened+closed /dev/uhid and the trigger nodes and bound+closed the loopback port; getevent -pl ran exactly once (lookup method 3; the module itself never runs it)");
        }
        out("probe done" + (actionFailed ? " (a requested action was refused or failed: exit status 1)" : ""));
        System.exit(actionFailed ? 1 : 0);
    }

    /** Section h: name -> node lookup methods, trigger nodes, /dev/uhid and node open checks, loopback bind check. */
    private static void vpadProbe() {
        PadLogic.VpadConfig vc = PadLogic.parseVpad(Logic.readText(new File(RedCast.CONF_PATH)));
        out("  config: " + vc);
        String left = null;
        String right = null;
        for (String m : new String[]{"sysfs", "proc", "getevent"}) {
            try {
                java.util.Map<String, String> map = VirtualPad.Lookup.byMethod(m);
                String l = map.get(PadLogic.NAME_LEFT);
                String r = map.get(PadLogic.NAME_RIGHT);
                out("  lookup " + m + ": " + map.size() + " devices, left=" + l + " right=" + r + (l != null && r != null ? "  WORKS" : ""));
                if ("sysfs".equals(m)) {
                    out("    sysfs detail: " + VirtualPad.sysfsDiag);
                }
                if (left == null && l != null) {
                    left = l;
                }
                if (right == null && r != null) {
                    right = r;
                }
            } catch (Throwable t) {
                fail("lookup " + m, t);
            }
        }
        VirtualPad.Lookup chosen = VirtualPad.Lookup.findQuick();
        out("  module quick chain (sysfs, then /proc): left=" + chosen.left + " right=" + chosen.right + " via " + chosen.method
                + (chosen.complete() ? "" : "; the module then runs getevent -pl once on thread redcast-lookup (see the getevent line above)"));
        out("  config file mode: " + vpadConfMode() + " (the listener starts only with mode 600)");
        openCheck("/dev/uhid", android.system.OsConstants.O_RDWR, "read+write");
        for (String node : new String[]{left, right}) {
            if (node == null) {
                continue;
            }
            openCheck(node, android.system.OsConstants.O_RDONLY, "read");
            openCheck(node, android.system.OsConstants.O_WRONLY, "write");
        }
        java.net.ServerSocket ss = null;
        try {
            ss = new java.net.ServerSocket();
            ss.bind(new java.net.InetSocketAddress(java.net.InetAddress.getByAddress(new byte[]{127, 0, 0, 1}), vc.port), 1);
            out("  bind 127.0.0.1:" + vc.port + ": ok (closed again)");
        } catch (Throwable t) {
            fail("bind 127.0.0.1:" + vc.port + " (in use by a running session?)", t);
        } finally {
            if (ss != null) {
                try {
                    ss.close();
                } catch (Throwable ignored) {
                    // nothing
                }
            }
        }
    }

    private static String vpadConfMode() {
        try {
            return Integer.toOctalString(android.system.Os.stat(RedCast.CONF_PATH).st_mode & 07777);
        } catch (Throwable t) {
            return "<" + SystemState.describe(t) + ">";
        }
    }

    /** Open, then close at once; nothing is read or written. */
    private static void openCheck(String path, int flags, String what) {
        try {
            java.io.FileDescriptor fd = android.system.Os.open(path, flags | android.system.OsConstants.O_CLOEXEC, 0);
            android.system.Os.close(fd);
            out("  open " + path + " for " + what + ": ok (closed, nothing written)");
        } catch (Throwable t) {
            fail("open " + path + " for " + what, t);
        }
    }

    /** --restore: the stale-journal restore of RedCast.start(), with the same ownership rule. */
    private static void restoreJournal(boolean force) {
        Restore.Disk d = Restore.readDisk();
        if (!d.exists) {
            out("  no journal " + Restore.JOURNAL_PATH + ": nothing to restore");
            return;
        }
        if (d.journal == null) {
            actionFailed = true;
            out("  journal present but unreadable: nothing done");
            return;
        }
        out("  journal: " + d.journal + " (owner " + Restore.ownerDesc(d.journal) + ")");
        if (liveOwner(d.journal) && !force) {
            actionFailed = true;
            out("  REFUSED: the journal's owner pid " + d.journal.ownerPid + " is a live scrcpy server (its session is running);"
                    + " stop that session, or add --force to restore anyway");
            return;
        }
        Restore.Result r = Restore.run(Logic.Asker.START, -1, "probe --restore" + (force ? " --force" : ""), false, force);
        if (!r.clean || r.action == Logic.OwnerAction.LEAVE_AND_DISABLE || r.action == Logic.OwnerAction.LEAVE) {
            actionFailed = true;
        }
        Restore.Disk after = Restore.readDisk();
        out("  action: " + r.action + ", " + (r.clean ? "nothing left to restore" : "something could not be restored")
                + "; journal now " + (after.exists ? (after.journal == null ? "unreadable" : after.journal.toString()) : "deleted"));
        out("  (details of each restored value are in logcat, tag scrcpy, lines starting with [redcast])");
    }

    /** --cooler-set: one property write on the first connected cooler, with the value before, the return and the value after. */
    private static void coolerSet(CoolerLogic.SetRequest req, boolean force) throws Exception {
        CoolerLogic.Prop p = req.prop;
        Restore.Disk disk = Restore.readDisk();
        if (disk.journal != null && disk.journal.hasCooler() && liveOwner(disk.journal) && !force) {
            actionFailed = true;
            out("  REFUSED: a live scrcpy server (pid " + disk.journal.ownerPid + ") has cooler entries in " + Restore.JOURNAL_PATH
                    + " and will restore them; stop that session first, or add --force");
            return;
        }
        int statusPid = CoolerLogic.statusCoolerPid(Logic.readText(new File(RedCast.STATUS_PATH)));
        if (statusPid > 0 && Restore.ownerAlive(statusPid) && !force) {
            actionFailed = true;
            out("  REFUSED: a live scrcpy server (pid " + statusPid + ") runs with cooler=1 (" + RedCast.STATUS_PATH
                    + "); stop that session first, or add --force");
            return;
        }
        IBinder b = CoolerClient.peekBinder();
        if (b == null) {
            actionFailed = true;
            out("  FAIL: " + CoolerLogic.MSG_UNREACHABLE);
            return;
        }
        CoolerClient cl = new CoolerClient(b);
        List<CoolerClient.DeviceInfo> devs = cl.connectedDevices(3000); // callback unregistered inside, also on failure
        CoolerClient.DeviceInfo dev = null;
        if (devs != null) {
            for (CoolerClient.DeviceInfo d : devs) {
                if (dev == null && d != null && CoolerLogic.validMac(d.mac)) {
                    dev = d;
                }
            }
        }
        if (dev == null) {
            actionFailed = true;
            out("  FAIL: " + (devs == null ? "no answer to getConnectedDevices within 3 s" : "no cooler connected"));
            return;
        }
        out("  device: " + dev.type + " '" + dev.name + "' mac=" + CoolerLogic.maskMac(dev.mac) + (devs.size() > 1 ? " (first of " + devs.size()
                + ")" : ""));
        StringBuilder err = new StringBuilder();
        CoolerLogic.State s = Cooler.readStateOnce(cl, dev.mac, dev.extrasLevel, err);
        out("  before: " + s + (err.length() > 0 ? " (read errors: " + err + ")" : ""));
        Integer before = s.raw(p); // as read (nothing is journaled here)
        if (before == null) {
            actionFailed = true;
            out("  REFUSED: " + p.sdkName + " is not readable, nothing written");
            return;
        }
        if (p == CoolerLogic.Prop.LEVEL) {
            if (!Integer.valueOf(0).equals(s.smart)) {
                actionFailed = true;
                out("  REFUSED: smart temperature control is " + (s.smart == null ? "not readable" : "on")
                        + "; the level is refused while it is on (switch it off first: --cooler-set smart=0)");
                return;
            }
            if (!Integer.valueOf(0).equals(s.destroyer)) {
                actionFailed = true;
                out("  REFUSED: destroyer mode is " + (s.destroyer == null ? "not readable" : "on") + " (this tool never changes it)");
                return;
            }
            if (Integer.valueOf(0).equals(s.max)) {
                actionFailed = true;
                out("  REFUSED: maxCoolingLevel reads 0");
                return;
            }
            if (req.value > CoolerLogic.levelMax(s.max)) {
                actionFailed = true;
                out("  REFUSED: level " + req.value + " is above maxCoolingLevel " + CoolerLogic.levelMax(s.max));
                return;
            }
        }
        if (before == req.value) {
            out("  " + p.sdkName + " is already " + before + ", nothing written");
            return;
        }
        Boolean ret = Cooler.write(cl, dev.mac, p, req.value, null, 0);
        out("  setDeviceProperty(" + p.sdkName + "=" + req.value + ") returned " + ret + " (informational only)");
        sleepQuietly(CoolerLogic.READBACK_DELAY_MS);
        Integer after = cl.readProperty(dev.mac, p.sdkName);
        boolean ok = Integer.valueOf(req.value).equals(after);
        if (!ok) {
            actionFailed = true;
        }
        out("  after: " + p.sdkName + "=" + p.show(after) + (ok ? " (as requested)" : " (NOT as requested)") + "; nothing journaled: the"
                + " cooler stays like this until changed back (was " + before + ")");
    }

    private static boolean liveOwner(Logic.Journal j) {
        if (j == null || !j.hasOwner()) {
            return false;
        }
        boolean alive = Restore.ownerAlive(j.ownerPid);
        return Logic.ownerDecision(j.ownerPid, j.ownerBoot, Restore.myPid(), Restore.bootId(), alive, Logic.Asker.START, -1)
                == Logic.OwnerAction.LEAVE_AND_DISABLE;
    }

    /** --detach-all-pads: manual rescue for a controller left associated with a display that is gone. */
    private static void detachAllPads(boolean force) {
        Restore.Disk d = Restore.readDisk();
        if (d.exists && d.journal == null && !force) {
            actionFailed = true;
            out("  REFUSED: " + Restore.JOURNAL_PATH + " exists but cannot be read, so a live session may own the pads;"
                    + " stop every scrcpy session, or add --force");
            return;
        }
        if (d.journal != null && liveOwner(d.journal) && !force) {
            actionFailed = true;
            out("  REFUSED: a live scrcpy server (pid " + d.journal.ownerPid + ") owns the journal and may be using the pads;"
                    + " stop that session, or add --force");
            return;
        }
        List<Logic.PadInfo> devices = RedCast.listInputDevices();
        int n = 0;
        for (Logic.PadInfo p : devices) {
            if (!Logic.rescueDetach(p)) {
                continue;
            }
            n++;
            String assoc = p.assocDisplay == null ? "unknown" : String.valueOf(p.assocDisplay);
            try {
                PadLink.remove(p.descriptor);
                out("  removed association of id=" + p.id + " " + p + " (associated display was " + assoc + ") via " + PadLink.route());
            } catch (Throwable t) {
                actionFailed = true;
                fail("remove association of id=" + p.id + " " + p + " (associated display " + assoc + ")", t);
            }
        }
        out("  " + n + " pad(s) handled" + (n == 0 ? " (no external gamepad/joystick with a non-default or unknown display)" : ""));
    }

    private static void cooler(boolean coolerRead, boolean coolerBind) {
        IBinder binder = null;
        Object am = null;
        try {
            am = activityManagerBinder();
            out("  IActivityManager: " + am.getClass().getName());
        } catch (Throwable t) {
            fail("IActivityManager", t);
            return;
        }

        // c.i peekService: first the intent gameassist uses (action + package), then action + explicit component
        Intent byPackage = gameAssistIntent();
        Intent byComponent = new Intent(CoolerClient.ACTION_SDK_SERVICE).setComponent(new ComponentName(CoolerClient.PACKAGE, CoolerClient.SERVICE_CLASS));
        binder = peek(am, byPackage, "action+package");
        if (binder == null) {
            binder = peek(am, byComponent, "action+component");
        }

        BindAttempt bind = null;
        if (binder == null) {
            if (coolerBind) {
                // c.ii one real bind attempt, exactly the game assistant's intent form
                bind = new BindAttempt();
                binder = bind.attempt(am, gameAssistIntent());
            } else {
                out("  no binder from peekService; no bind attempted (use --cooler-bind for one bind attempt)");
            }
        } else if (coolerBind) {
            out("  --cooler-bind: binder already available from peekService, no bind needed");
        }

        try {
            if (binder != null) {
                readCooler(binder, coolerRead);
            } else {
                out("  no cooler binder obtained; skipping read calls");
            }
        } finally {
            if (bind != null) {
                bind.unbindIfNeeded(am);
            }
        }
    }

    /** The game assistant's form: action + package, no component (EXTERNDEVICE.md). */
    private static Intent gameAssistIntent() {
        return new Intent(CoolerClient.ACTION_SDK_SERVICE).setPackage(CoolerClient.PACKAGE);
    }

    private static void printSetting(String table, String key) {
        try {
            out("  " + table + " " + key + " = " + Settings.getValue(table, key));
        } catch (Throwable t) {
            fail("get " + table + " " + key, t);
        }
    }

    private static Object activityManagerBinder() throws Exception {
        Class<?> amn = Class.forName("android.app.ActivityManager");
        Method getService = amn.getDeclaredMethod("getService");
        getService.setAccessible(true);
        Object am = getService.invoke(null);
        if (am != null) {
            return am;
        }
        // fallback like the scrcpy wrapper
        Class<?> cls = Class.forName("android.app.ActivityManagerNative");
        return cls.getDeclaredMethod("getDefault").invoke(null);
    }

    private static void listCandidates(Object am, String prefix) {
        for (Method m : am.getClass().getMethods()) {
            if (m.getName().startsWith(prefix)) {
                out("    candidate: " + signature(m));
            }
        }
    }

    private static String signature(Method m) {
        StringBuilder sb = new StringBuilder(m.getName()).append('(');
        Class<?>[] p = m.getParameterTypes();
        for (int i = 0; i < p.length; i++) {
            if (i > 0) {
                sb.append(", ");
            }
            sb.append(p[i].getSimpleName());
        }
        return sb.append(")").toString();
    }

    private static IBinder peek(Object am, Intent intent, String label) {
        out("  c.i peekService [" + label + "] " + intent);
        try {
            listCandidates(am, "peekService");
            Method m = null;
            for (Method c : am.getClass().getMethods()) {
                Class<?>[] p = c.getParameterTypes();
                if ("peekService".equals(c.getName()) && p.length == 3 && p[0] == Intent.class && p[1] == String.class && p[2] == String.class) {
                    m = c;
                }
            }
            if (m == null) {
                out("  peekService(Intent, String, String) not found");
                return null;
            }
            out("    using " + signature(m));
            IBinder b = (IBinder) m.invoke(am, intent, null, FakeContext.PACKAGE_NAME);
            if (b == null) {
                out("    result: null (nobody bound right now?)");
                return null;
            }
            out("    result: binder " + b + " descriptor=" + safeDescriptor(b));
            return b;
        } catch (Throwable t) {
            fail("peekService [" + label + "]", t);
            return null;
        }
    }

    private static String safeDescriptor(IBinder b) {
        try {
            return b.getInterfaceDescriptor();
        } catch (Throwable t) {
            return "<" + SystemState.describe(t) + ">";
        }
    }

    private static void readCooler(IBinder binder, boolean coolerRead) {
        CoolerClient client = new CoolerClient(binder);
        try {
            String d = client.getInterfaceDescriptor();
            out("  descriptor=" + d + (CoolerClient.DESCRIPTOR.equals(d) ? " (expected)" : " (UNEXPECTED, read calls skipped)"));
            if (!CoolerClient.DESCRIPTOR.equals(d)) {
                return;
            }
        } catch (Throwable t) {
            fail("descriptor", t);
            return;
        }
        try {
            out("  getSdkVersion=" + client.getSdkVersion());
        } catch (Throwable t) {
            fail("getSdkVersion", t);
        }
        if (!coolerRead) {
            out("  device reads skipped (use --cooler-read; this can make the cooler app connect to the cooler and apply its saved scenario"
                    + " (fan, light, on/off))");
            return;
        }
        out("  WARNING: --cooler-read: this can make the cooler app connect to the cooler and apply its saved scenario (fan, light, on/off)");
        try {
            out("  hasDeviceConnected('')=" + client.hasDeviceConnected(""));
        } catch (Throwable t) {
            fail("hasDeviceConnected", t);
        }

        CoolerClient.Callback cb = new CoolerClient.Callback();
        boolean registered = false;
        try {
            client.registerCallback(cb);
            registered = true;
            out("  registerCallback ok (listener only, no device change)");
        } catch (Throwable t) {
            fail("registerCallback", t);
        }
        List<CoolerClient.DeviceInfo> devices = new ArrayList<>();
        if (registered) {
            try {
                client.getConnectedDevices("");
                boolean got = CoolerClient.await(cb.devicesResult, 3000);
                out("  getConnectedDevices('') result " + (got ? "received" : "NOT received within 3 s"));
                synchronized (cb) {
                    devices.addAll(cb.devices);
                }
                for (CoolerClient.DeviceInfo d : devices) {
                    out("    device: " + d);
                }
            } catch (Throwable t) {
                fail("getConnectedDevices", t);
            }
        }
        String[] props = {"power", "coolingLevel", "smartTemperatureControl", "destroyerMode", "maxCoolingLevel"};
        for (CoolerClient.DeviceInfo d : devices) {
            for (String prop : props) {
                try {
                    Bundle b = client.getDeviceProperty(d.mac, prop);
                    out("    getDeviceProperty(" + d.mac + ", " + prop + ") = " + CoolerClient.bundleToString(b));
                } catch (Throwable t) {
                    fail("getDeviceProperty " + prop, t);
                }
            }
        }
        if (registered) {
            sleepQuietly(500); // collect late callbacks
            synchronized (cb) {
                for (String e : cb.events) {
                    out("    callback: " + e);
                }
            }
            try {
                client.unregisterCallback(cb);
                out("  unregisterCallback ok");
            } catch (Throwable t) {
                fail("unregisterCallback", t);
            }
        }
    }

    // ---- input devices (read-only) ----

    private static void inputDevices() {
        int[] ids = InputDevice.getDeviceIds();
        out("  " + ids.length + " devices");
        Method assoc = null;
        try {
            assoc = InputDevice.class.getMethod("getAssociatedDisplayId");
        } catch (Throwable t) {
            out("  InputDevice.getAssociatedDisplayId() not available: " + SystemState.describe(t));
        }
        for (int id : ids) {
            try {
                InputDevice d = InputDevice.getDevice(id);
                if (d == null) {
                    out("  id=" + id + " gone");
                    continue;
                }
                String display = "?";
                if (assoc != null) {
                    try {
                        display = String.valueOf(assoc.invoke(d));
                    } catch (Throwable t) {
                        display = "<" + SystemState.describe(t) + ">";
                    }
                }
                Logic.PadInfo p = new Logic.PadInfo(id, d.getName(), d.getVendorId(), d.getProductId(), d.getSources(), d.isExternal(), d.isVirtual(),
                        d.getDescriptor());
                out("  id=" + id + " name='" + d.getName() + "' " + Logic.hex4(p.vendor) + ":" + Logic.hex4(p.product) + " sources=0x"
                        + Integer.toHexString(p.sources) + " external=" + p.external + " virtual=" + p.virtual + " desc=" + p.shortDescriptor()
                        + " assocDisplay=" + display + (Logic.isPhonePad(p) ? "  <- phone_pads candidate" : ""));
            } catch (Throwable t) {
                fail("device " + id, t);
            }
        }
    }

    private static void associationMethods() {
        try {
            Object im = SystemState.binderOf(ServiceManager.getInputManager());
            out("  " + im.getClass().getName() + ":");
            listMatching(im.getClass(), "Association");
        } catch (Throwable t) {
            fail("InputManager", t);
        }
        try {
            Object iim = PadLink.inputManagerInterface();
            out("  " + iim.getClass().getName() + ":");
            listMatching(iim.getClass(), "Association");
        } catch (Throwable t) {
            fail("IInputManager", t);
        }
    }

    private static void listMatching(Class<?> cls, String part) {
        int n = 0;
        for (Method m : cls.getMethods()) {
            if (m.getName().contains(part)) {
                out("    " + signature(m));
                n++;
            }
        }
        if (n == 0) {
            out("    (none)");
        }
    }

    private static void sleepQuietly(long ms) {
        try {
            Thread.sleep(ms);
        } catch (InterruptedException e) {
            // ignore
        }
    }

    /** One bind attempt through the hidden IActivityManager.bindService*, with an IServiceConnection built at run time. */
    private static final class BindAttempt {
        private final CountDownLatch connected = new CountDownLatch(1);
        private volatile IBinder service;
        private volatile String connectedInfo;
        private Object connection; // IServiceConnection proxy
        private boolean bound;

        /** Binder side of IServiceConnection: receives connected(ComponentName, IBinder, boolean). */
        private final Binder connBinder = new Binder() {
            {
                attachInterface(null, "android.app.IServiceConnection");
            }

            @Override
            protected boolean onTransact(int code, Parcel data, Parcel reply, int flags) {
                if (code != FIRST_CALL_TRANSACTION) {
                    try {
                        return super.onTransact(code, data, reply, flags);
                    } catch (Throwable t) {
                        return false;
                    }
                }
                try {
                    data.enforceInterface("android.app.IServiceConnection");
                    ComponentName name = data.readInt() != 0 ? ComponentName.CREATOR.createFromParcel(data) : null;
                    IBinder b = data.readStrongBinder();
                    boolean dead = data.readInt() != 0;
                    connectedInfo = "name=" + name + " binder=" + b + " dead=" + dead;
                    service = b;
                } catch (Throwable t) {
                    connectedInfo = "parse error: " + SystemState.describe(t);
                }
                connected.countDown();
                return true;
            }
        };

        IBinder attempt(Object am, Intent intent) {
            out("  c.ii one bind attempt " + intent);
            try {
                listCandidates(am, "bindService");
                Class<?> iscClass = Class.forName("android.app.IServiceConnection");
                Class<?> iatClass = Class.forName("android.app.IApplicationThread");
                connection = Proxy.newProxyInstance(iscClass.getClassLoader(), new Class<?>[]{iscClass}, new InvocationHandler() {
                    @Override
                    public Object invoke(Object proxy, Method method, Object[] a) {
                        String n = method.getName();
                        if ("asBinder".equals(n)) {
                            return connBinder;
                        }
                        if ("hashCode".equals(n)) {
                            return System.identityHashCode(proxy);
                        }
                        if ("equals".equals(n)) {
                            return proxy == a[0];
                        }
                        if ("toString".equals(n)) {
                            return "RedCastServiceConnection";
                        }
                        return null; // connected(): delivered to connBinder over binder instead
                    }
                });

                // bindService(IApplicationThread, IBinder, Intent, String, IServiceConnection, long|int flags, String pkg, int user)
                Method chosen = null;
                for (Method m : am.getClass().getMethods()) {
                    Class<?>[] p = m.getParameterTypes();
                    if ("bindService".equals(m.getName()) && p.length == 8 && p[0] == iatClass && p[1] == IBinder.class && p[2] == Intent.class
                            && p[3] == String.class && p[4] == iscClass && (p[5] == long.class || p[5] == int.class) && p[6] == String.class
                            && p[7] == int.class) {
                        chosen = m;
                    }
                }
                if (chosen == null) {
                    out("    no bindService variant with the expected 8-parameter shape; not attempting");
                    return null;
                }
                out("    using " + signature(chosen));
                Object flags = chosen.getParameterTypes()[5] == long.class ? (Object) (long) BIND_AUTO_CREATE : (Object) BIND_AUTO_CREATE;
                Object res = chosen.invoke(am, null, null, intent, null, connection, flags, FakeContext.PACKAGE_NAME, USER_CURRENT);
                out("    bindService returned " + res);
                int r = res instanceof Integer ? (Integer) res : 0;
                bound = r != 0;
                if (!bound) {
                    return null;
                }
                boolean ok = connected.await(3, TimeUnit.SECONDS);
                out("    connected(): " + (ok ? connectedInfo : "not called within 3 s"));
                IBinder s = service;
                if (s != null) {
                    out("    service descriptor=" + safeDescriptor(s));
                }
                return s;
            } catch (Throwable t) {
                fail("bindService", t);
                return null;
            }
        }

        void unbindIfNeeded(Object am) {
            if (!bound || connection == null) {
                return;
            }
            try {
                Class<?> iscClass = Class.forName("android.app.IServiceConnection");
                Method m = am.getClass().getMethod("unbindService", iscClass);
                out("  unbindService -> " + m.invoke(am, connection));
            } catch (Throwable t) {
                fail("unbindService", t);
            }
        }
    }
}
