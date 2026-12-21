package com.genymobile.scrcpy.redcast;

import com.genymobile.scrcpy.util.Ln;
import com.genymobile.scrcpy.util.Settings;

import java.io.File;
import java.io.FileOutputStream;
import java.util.LinkedHashSet;
import java.util.Map;
import java.util.Set;

/**
 * Restore from the journal /data/local/tmp/redcast.restore.
 * <p>
 * The first line of the journal names its owner: {@code owner=<server pid>;<boot id>}. Who may restore it is decided by
 * {@link Logic#ownerDecision}: RedCast.stop() and the key-off paths only a journal of this process; the upstream CleanUp process only the
 * journal of the server it was started by; RedCast.start() (and Probe --restore) only a stale journal (owner from an earlier boot or no
 * longer a live scrcpy server). Everything here is idempotent. Never throws from {@link #run}.
 * <p>
 * Restore order: fan flag, game scene, performance mode ({@link #restorePerf}), cooler originals ({@link Cooler#restoreBounded}, on its own thread, bounded), pad associations.
 */
public final class Restore {

    public static final String JOURNAL_PATH = "/data/local/tmp/redcast.restore";
    static final String BOOT_ID_PATH = "/proc/sys/kernel/random/boot_id";

    static final String KEY_KEYGUARD = "keyguard_is_showing"; // Settings.System
    static final String KEY_GAME_SCENE = "nubia_game_scene"; // Settings.Global

    private static final String P = "[redcast] ";
    private static final long RECHECK_DELAY_MS = 150;

    private static String bootId;

    private Restore() {
    }

    /** Outcome of {@link #run}. */
    public static final class Result {
        /** null: there was no journal */
        public final Logic.OwnerAction action;
        /** true if nothing of this run's concern is left to restore */
        public final boolean clean;
        /** the journal as read (null if none or unreadable) */
        public final Logic.Journal journal;

        Result(Logic.OwnerAction action, boolean clean, Logic.Journal journal) {
            this.action = action;
            this.clean = clean;
            this.journal = journal;
        }
    }

    /** State of the journal file. */
    static final class Disk {
        final boolean exists;
        /** parsed content, null if the file exists but is unreadable */
        final Logic.Journal journal;
        final String text;

        Disk(boolean exists, Logic.Journal journal, String text) {
            this.exists = exists;
            this.journal = journal;
            this.text = text;
        }
    }

    public static boolean journalExists() {
        return new File(JOURNAL_PATH).exists();
    }

    static Disk readDisk() {
        File f = new File(JOURNAL_PATH);
        if (!f.exists()) {
            return new Disk(false, null, null);
        }
        String text = Logic.readText(f);
        return new Disk(true, text == null ? null : Logic.Journal.parse(text), text);
    }

    // ---- identity ----

    public static int myPid() {
        try {
            return android.system.Os.getpid();
        } catch (Throwable t) {
            return android.os.Process.myPid();
        }
    }

    /** Trimmed /proc/sys/kernel/random/boot_id, or {@link Logic#BOOT_UNKNOWN}. */
    public static synchronized String bootId() {
        if (bootId == null) {
            String b;
            try {
                b = Logic.normBootId(Logic.readText(new File(BOOT_ID_PATH)));
            } catch (Throwable t) {
                b = Logic.BOOT_UNKNOWN;
            }
            bootId = b;
        }
        return bootId;
    }

    /** /proc/&lt;pid&gt; exists and its cmdline is a scrcpy server. */
    public static boolean ownerAlive(int pid) {
        if (pid <= 0) {
            return false;
        }
        try {
            if (!new File("/proc/" + pid).exists()) {
                return false;
            }
            return Logic.isServerCmdline(Logic.readText(new File("/proc/" + pid + "/cmdline")));
        } catch (Throwable t) {
            return false;
        }
    }

    /** Copy of j owned by this process. */
    static Logic.Journal mine(Logic.Journal j) {
        Logic.Journal c = j.copy();
        c.ownerPid = myPid();
        c.ownerBoot = bootId();
        return c;
    }

    static boolean isMine(Logic.Journal j) {
        return j != null && j.ownedBy(myPid(), bootId());
    }

    static String ownerDesc(Logic.Journal j) {
        if (j == null || !j.hasOwner()) {
            return "no owner (old journal)";
        }
        return "pid " + j.ownerPid + " boot " + j.ownerBoot + (j.ownerBoot != null && j.ownerBoot.equals(bootId()) ? " (this boot)"
                : " (other boot)");
    }

    // ---- restore ----

    /** The CleanUp process, after the server died. Never throws. */
    public static void runCleanup(int serverPid) {
        run(Logic.Asker.CLEANUP, serverPid, "cleanup", false, false);
    }

    /**
     * Restore what the journal lists, if the ownership rule allows it, and delete it if all of it was restored.
     *
     * @param who         who asks
     * @param serverPid   CLEANUP: server pid captured at the CleanUp start (&lt;= 1 unknown); otherwise ignored
     * @param keepJournal true: restore but keep the whole journal file so that a later pass (CleanUp process, next session) repeats it
     * @param force       Probe --restore --force: treat the owner as not alive
     */
    public static Result run(Logic.Asker who, int serverPid, String reason, boolean keepJournal, boolean force) {
        FileLockHandle fl = null;
        try {
            fl = lockJournal();
            if (fl == null) {
                log("journal lock " + LOCK_PATH + " not obtained within " + LOCK_WAIT_MS + " ms (" + reason + "), restoring without it");
            }
        } catch (Throwable t) {
            fl = null;
        }
        try {
            synchronized (Restore.class) {
                try {
                    return runLocked(who, serverPid, reason, keepJournal, force);
                } catch (Throwable t) {
                    log("restore failed (" + reason + "): " + SystemState.describe(t));
                    return new Result(null, false, null);
                }
            }
        } finally {
            unlockJournal(fl);
        }
    }

    // ---- cross-process lock (T3) ----

    static final String LOCK_PATH = "/data/local/tmp/redcast.lock";
    /** Total bound for obtaining the lock. */
    static final long LOCK_WAIT_MS = 500;
    private static final long LOCK_RETRY_MS = 20;

    /** In-process part of the lock: one thread at a time uses the shared channel (POSIX record locks are per process). */
    private static final java.util.concurrent.locks.ReentrantLock LOCAL_LOCK = new java.util.concurrent.locks.ReentrantLock();
    /** One channel per process, never closed on purpose: closing any channel of the file would drop the process's lock. */
    private static java.nio.channels.FileChannel lockChannel;

    /** A held lock; release with {@link #unlockJournal}. */
    static final class FileLockHandle {
        final java.nio.channels.FileLock lock;

        FileLockHandle(java.nio.channels.FileLock lock) {
            this.lock = lock;
        }
    }

    private static java.nio.channels.FileChannel lockChannel() throws java.io.IOException {
        // only called with LOCAL_LOCK held
        if (lockChannel == null || !lockChannel.isOpen()) {
            File f = new File(LOCK_PATH);
            lockChannel = new java.io.RandomAccessFile(f, "rw").getChannel();
            try {
                android.system.Os.chmod(LOCK_PATH, 0666); // the probe and later sessions of the same uid use it too
            } catch (Throwable t) {
                try {
                    f.setReadable(true, false);
                    f.setWritable(true, false);
                } catch (Throwable ignored) {
                    // not the file's owner: it was created by an earlier process with the right mode
                }
            }
        }
        return lockChannel;
    }

    /**
     * Exclusive lock on {@value #LOCK_PATH} (in-process lock first, then the file lock), tried for at most {@value #LOCK_WAIT_MS} ms in
     * total. Nothing is held while waiting between tries. Never throws.
     *
     * @return the held lock, or null if it could not be obtained in time (or the thread was interrupted)
     */
    static FileLockHandle lockJournal() {
        long deadline = System.nanoTime() + java.util.concurrent.TimeUnit.MILLISECONDS.toNanos(LOCK_WAIT_MS);
        boolean local = false;
        try {
            local = LOCAL_LOCK.tryLock(LOCK_WAIT_MS, java.util.concurrent.TimeUnit.MILLISECONDS);
            if (!local) {
                return null;
            }
            while (true) {
                java.nio.channels.FileLock l = null;
                try {
                    l = lockChannel().tryLock();
                } catch (java.nio.channels.OverlappingFileLockException e) {
                    l = null;
                }
                if (l != null) {
                    FileLockHandle h = new FileLockHandle(l);
                    local = false; // handed over to the handle
                    return h;
                }
                long left = deadline - System.nanoTime();
                if (left <= 0) {
                    return null;
                }
                Thread.sleep(Math.min(LOCK_RETRY_MS, java.util.concurrent.TimeUnit.NANOSECONDS.toMillis(left) + 1));
            }
        } catch (InterruptedException e) {
            Thread.currentThread().interrupt();
            return null;
        } catch (Throwable t) {
            return null;
        } finally {
            if (local) {
                LOCAL_LOCK.unlock();
            }
        }
    }

    /** Release a lock from {@link #lockJournal}; null is ignored. Never throws, never deletes the lock file. */
    static void unlockJournal(FileLockHandle h) {
        if (h == null) {
            return;
        }
        try {
            h.lock.release();
        } catch (Throwable t) {
            // channel closed (interrupt): the record lock is gone with it
        } finally {
            if (LOCAL_LOCK.isHeldByCurrentThread()) {
                LOCAL_LOCK.unlock();
            }
        }
    }

    private static Result runLocked(Logic.Asker who, int serverPid, String reason, boolean keepJournal, boolean force) {
        File f = new File(JOURNAL_PATH);
        if (!f.exists()) {
            return new Result(null, true, null);
        }
        String text = Logic.readText(f);
        if (text == null) {
            log("journal " + JOURNAL_PATH + " present but unreadable (" + reason + "), left in place");
            return new Result(Logic.OwnerAction.LEAVE, false, null);
        }
        Logic.Journal j = Logic.Journal.parse(text);
        int me = myPid();
        String boot = bootId();
        boolean alive = !force && j.hasOwner() && (j.ownerPid == me || ownerAlive(j.ownerPid));
        Logic.OwnerAction a = Logic.ownerDecision(j.ownerPid, j.ownerBoot, me, boot, alive, who, serverPid);
        String asker = who + (who == Logic.Asker.CLEANUP ? " for server pid " + serverPid : "") + " (pid " + me + ")";
        if (a == Logic.OwnerAction.LEAVE) {
            log("journal owned by " + ownerDesc(j) + (alive ? ", a live scrcpy server" : "") + ", not restored by " + asker + " (" + reason
                    + "), left in place");
            return new Result(a, true, j);
        }
        if (a == Logic.OwnerAction.LEAVE_AND_DISABLE) {
            log("journal owned by " + ownerDesc(j) + ", a live scrcpy server: left in place (" + reason + ")");
            return new Result(a, false, j);
        }
        if (j.isEmpty()) {
            if (keepJournal) {
                log("journal has nothing to restore (" + reason + "), journal kept");
            } else {
                log("journal has nothing to restore (" + reason + "), deleting it");
                deleteIfUnchanged(f, text, reason);
            }
            return new Result(a, true, j);
        }
        log("restoring from journal (" + reason + ", " + a + ", owner " + ownerDesc(j) + ", by " + asker + "): " + j);
        Logic.Journal left = new Logic.Journal();
        if (who == Logic.Asker.START) {
            left = mine(left); // leftovers become ours: this session's stop / CleanUp retries them
        } else {
            left.ownerPid = j.ownerPid;
            left.ownerBoot = j.ownerBoot;
        }
        left.display = j.display; // leftover pads still belong to that display (T7)
        if (j.fanCorrected && !restoreFan(reason)) {
            left.fanCorrected = true;
        }
        if (j.sceneHave && !restoreScene(j.sceneValue, reason)) {
            left.sceneHave = true;
            left.sceneValue = j.sceneValue;
        }
        if (j.hasPerf()) {
            // C2 rule per key (PerfLogic): also for a journal of another boot (the phone resets the mirror keys at boot, so they no longer
            // hold our values and are left alone; our per-game list edits survive a reboot and are undone)
            left.perf = restorePerf(j.perf, reason);
        }
        if (j.hasCooler()) {
            if (a == Logic.OwnerAction.RESTORE_WITHOUT_PADS) {
                // C2: entries from another boot (both boot ids known and different) are dropped without writing
                log("cooler: entries from an earlier boot dropped without writing (" + reason + "): " + j.cooler.size() + " cooler group(s)");
            } else {
                // binder calls on a thread of the module's own, bounded (CleanUp: 3 s total); whatever is not done stays in the journal
                long bound = who == Logic.Asker.STOP ? CoolerLogic.STOP_RESTORE_BOUND_MS : CoolerLogic.RESTORE_BOUND_MS;
                Logic.Journal c = Cooler.restoreBounded(j, reason, bound);
                for (Map.Entry<String, Map<CoolerLogic.Prop, CoolerLogic.Entry>> g : c.cooler.entrySet()) {
                    for (Map.Entry<CoolerLogic.Prop, CoolerLogic.Entry> e : g.getValue().entrySet()) {
                        left.putCooler(g.getKey(), e.getKey(), e.getValue());
                    }
                }
            }
        }
        if (!j.pads.isEmpty()) {
            if (a == Logic.OwnerAction.RESTORE) {
                // the CleanUp process must not hold up upstream's own restores: pad removals bounded there (T6)
                long deadline = who == Logic.Asker.CLEANUP ? padDeadline(CLEANUP_PAD_BOUND_MS) : 0;
                if (who == Logic.Asker.STOP) {
                    left.pads.addAll(removePads(j.pads, reason, deadline));
                } else {
                    left.pads.addAll(removeStalePads(j.pads, j.display, reason, deadline));
                }
            } else {
                log("phone_pads: " + j.pads.size() + " association(s) not removed: journal from an earlier boot (associations do not survive"
                        + " a reboot); if a controller does not work, run the probe with --detach-all-pads");
            }
        }
        if (keepJournal) {
            log("restore " + (left.isEmpty() ? "done" : "incomplete, left: " + left) + " (" + reason + "), journal kept for a later pass");
            return new Result(a, left.isEmpty(), j);
        }
        if (left.isEmpty()) {
            if (deleteIfUnchanged(f, text, reason)) {
                log("restore complete (" + reason + "), journal deleted");
            }
            return new Result(a, true, j);
        }
        if (unchanged(f, text, reason)) {
            writeJournal(left);
        }
        log("restore incomplete (" + reason + "), kept in journal: " + left);
        return new Result(a, false, j);
    }

    /** The journal still has the text we restored from (another process may have rewritten it meanwhile). */
    private static boolean unchanged(File f, String text, String reason) {
        String now = Logic.readText(f);
        if (now != null && now.equals(text)) {
            return true;
        }
        log("journal changed while restoring (" + reason + "), " + (now == null ? "now gone or unreadable"
                : "now owned by " + ownerDesc(Logic.Journal.parse(now))) + ": left as it is");
        return false;
    }

    private static boolean deleteIfUnchanged(File f, String text, String reason) {
        if (!unchanged(f, text, reason)) {
            return false;
        }
        if (!f.delete() && f.exists()) {
            log("journal could not be deleted (" + reason + ")");
            return false;
        }
        return true;
    }

    /**
     * Write the journal atomically (temp file named with the pid + rename); an empty journal deletes the file. The caller sets the owner.
     * Synchronized on Restore.class: threads of one process never write at the same time.
     */
    static boolean writeJournal(Logic.Journal j) {
        synchronized (Restore.class) {
            File f = new File(JOURNAL_PATH);
            try {
                if (j.isEmpty()) {
                    return !f.exists() || f.delete();
                }
                File tmp = new File(JOURNAL_PATH + "." + myPid() + ".tmp");
                FileOutputStream out = new FileOutputStream(tmp);
                try {
                    out.write(j.format().getBytes("UTF-8"));
                    out.getFD().sync();
                } finally {
                    out.close();
                }
                if (!tmp.renameTo(f)) {
                    tmp.delete();
                    return false;
                }
                return true;
            } catch (Throwable t) {
                log("journal write failed: " + SystemState.describe(t));
                return false;
            }
        }
    }

    /**
     * Keeper A restore (S2): write "1" only if the phone is really locked, then re-check once and undo when it is not.
     *
     * @return true when a decision could be made (and any write succeeded)
     */
    static boolean restoreFan(String why) {
        try {
            StringBuilder err = new StringBuilder();
            Boolean locked = SystemState.isKeyguardLocked(err);
            Boolean interactive = null;
            if (locked == null) {
                interactive = SystemState.isInteractive(err);
            }
            Logic.Restore r = Logic.keeperARestore(true, locked, interactive);
            String desc = r.fallback ? "keyguard unknown (" + err + "), fallback interactive=" + interactive
                    : "keyguard locked=" + locked + " via " + SystemState.keyguardMethod();
            if (r.fallback && interactive == null) {
                log("fan_when_locked restore (" + why + "): keyguard and interactive state both unknown (" + err + "), wrote nothing, kept");
                return false;
            }
            String wrote = "nothing";
            if (r.write != null) {
                Settings.putValue(Settings.TABLE_SYSTEM, KEY_KEYGUARD, r.write);
                wrote = r.write;
                String undo;
                if (r.fallback) {
                    sleep(RECHECK_DELAY_MS);
                    undo = Logic.keeperARecheck(true, null, SystemState.isInteractive(null));
                } else {
                    undo = Logic.keeperARecheck(false, SystemState.isKeyguardLocked(null), null);
                }
                if (undo != null) {
                    Settings.putValue(Settings.TABLE_SYSTEM, KEY_KEYGUARD, undo);
                    wrote += " then " + undo + " (re-check: no longer locked)";
                }
            }
            log("fan_when_locked restore (" + why + "): " + desc + ", wrote " + wrote);
            return true;
        } catch (Throwable t) {
            log("fan_when_locked restore (" + why + ") failed: " + SystemState.describe(t));
            return false;
        }
    }

    /** Keeper B restore (S5): put back the last foreign value; null (missing) is restored as "0". */
    static boolean restoreScene(String value, String why) {
        try {
            String cur = Settings.getValue(Settings.TABLE_GLOBAL, KEY_GAME_SCENE);
            String w = Logic.keeperBRestore(value, cur);
            if (w != null) {
                Settings.putValue(Settings.TABLE_GLOBAL, KEY_GAME_SCENE, w);
            }
            log("game_scene restore (" + why + "): restore value " + value + ", current " + cur + ", wrote " + (w == null ? "nothing" : w));
            return true;
        } catch (Throwable t) {
            log("game_scene restore (" + why + ") failed: " + SystemState.describe(t));
            return false;
        }
    }

    /**
     * Performance-mode restore (perf=1): app_mirror_list then app_mirror_status ({@link PerfLogic#mirrorRestore}: only keys that still hold
     * our value, never over a real cast, list never deleted), then our packages' parts of NubiaperformanceMode and db_game_chicken_value
     * ({@link PerfLogic#nmodeRestore}, {@link PerfLogic#chickenRestore}). Idempotent.
     *
     * @return what is left to restore (empty part when done)
     */
    /** {@link PerfLogic#castKeyActive} of the phone's other cast keys, read now. Throws if a key cannot be read. */
    static String readCastKey() throws Exception {
        String[] v = new String[PerfLogic.CAST_KEYS.length];
        for (int i = 0; i < v.length; i++) {
            v[i] = Settings.getValue(Settings.TABLE_GLOBAL, PerfLogic.CAST_KEYS[i]);
        }
        return PerfLogic.castKeyActive(v);
    }

    static PerfLogic.Part restorePerf(PerfLogic.Part p, String why) {
        PerfLogic.Part left = p.copy();
        if (p.mirrorHave) {
            try {
                String st = Settings.getValue(Settings.TABLE_GLOBAL, PerfLogic.S_STATUS);
                String li = Settings.getValue(Settings.TABLE_GLOBAL, PerfLogic.S_LIST);
                String cast = readCastKey(); // F1: unreadable -> exception -> nothing written, kept for a later pass
                PerfLogic.MirrorPlan plan = PerfLogic.mirrorRestore(p, st, li, cast);
                if (plan.writeList != null) {
                    Settings.putValue(Settings.TABLE_GLOBAL, PerfLogic.S_LIST, plan.writeList);
                }
                if (plan.writeStatus != null) {
                    Settings.putValue(Settings.TABLE_GLOBAL, PerfLogic.S_STATUS, plan.writeStatus);
                }
                log("perf restore (" + why + "): " + PerfLogic.S_STATUS + "=" + st + " " + PerfLogic.S_LIST + "=" + PerfLogic.brief(li)
                        + (cast != null ? " " + cast : "") + " -> " + (plan.foreign ? "held by a RedMagic cast (not ours), left alone" : "wrote " + plan));
                left.clearMirror();
            } catch (Throwable t) {
                log("perf restore (" + why + ") of " + PerfLogic.S_LIST + "/" + PerfLogic.S_STATUS + " failed: " + SystemState.describe(t));
            }
        }
        if (p.listsHave()) {
            boolean ok = true;
            if (p.nmodeHave) {
                try {
                    String cur = Settings.getValue(Settings.TABLE_GLOBAL, PerfLogic.S_NMODE);
                    String w = PerfLogic.nmodeRestore(p, cur);
                    if (w != null) {
                        Settings.putValue(Settings.TABLE_GLOBAL, PerfLogic.S_NMODE, w);
                    }
                    log("perf restore (" + why + "): " + PerfLogic.S_NMODE + " " + (w == null ? "nothing to write" : "written back for "
                            + p.pkgs.keySet()));
                } catch (Throwable t) {
                    ok = false;
                    log("perf restore (" + why + ") of " + PerfLogic.S_NMODE + " failed: " + SystemState.describe(t));
                }
            }
            if (p.chickenHave) {
                try {
                    String cur = Settings.getValue(Settings.TABLE_GLOBAL, PerfLogic.S_CHICKEN);
                    String w = PerfLogic.chickenRestore(p, cur);
                    if (w != null) {
                        Settings.putValue(Settings.TABLE_GLOBAL, PerfLogic.S_CHICKEN, w);
                    }
                    log("perf restore (" + why + "): " + PerfLogic.S_CHICKEN + " " + (w == null ? "nothing to write" : "written back for "
                            + p.pkgs.keySet()));
                } catch (Throwable t) {
                    ok = false;
                    log("perf restore (" + why + ") of " + PerfLogic.S_CHICKEN + " failed: " + SystemState.describe(t));
                }
            }
            if (ok) {
                left.clearLists();
            }
        }
        return left;
    }

    /**
     * Remove the display associations of the given descriptors. Removing an association of a device that is gone is fine (it is a map
     * removal in the input manager service).
     *
     * @param deadlineNanos System.nanoTime() after which no further removal is started; 0 = no deadline
     * @return descriptors whose removal failed or was not attempted before the deadline
     */
    static Set<String> removePads(Set<String> descriptors, String why, long deadlineNanos) {
        Set<String> failed = new LinkedHashSet<>();
        for (String d : descriptors) {
            if (deadlineNanos != 0 && System.nanoTime() - deadlineNanos >= 0) {
                failed.add(d);
                continue;
            }
            try {
                PadLink.remove(d);
                log("phone_pads: association removed for desc=" + Logic.shortDesc(d) + " (" + why + ")");
            } catch (Throwable t) {
                failed.add(d);
                log("phone_pads: removing association desc=" + Logic.shortDesc(d) + " failed (" + why + "): " + SystemState.describe(t));
            }
        }
        return failed;
    }

    /** Total bound of the pad-removal step in the CleanUp process. */
    static final long CLEANUP_PAD_BOUND_MS = 2000;

    private static long padDeadline(long ms) {
        long d = System.nanoTime() + java.util.concurrent.TimeUnit.MILLISECONDS.toNanos(ms);
        return d == 0 ? 1 : d; // 0 means "no deadline"
    }

    /**
     * Pad removal on behalf of a dead session (CLEANUP, START) (T2): a pad whose device is associated with a display that exists and is not
     * the default display is left alone (a newer live session owns that association now) and leaves the journal; every other pad's
     * association is removed ({@link Logic#removeStalePad}).
     *
     * @return descriptors whose removal failed or was not attempted before the deadline
     */
    static Set<String> removeStalePads(Set<String> descriptors, int journalDisplay, String why, long deadlineNanos) {
        java.util.Map<String, Integer> assoc = new java.util.HashMap<>();
        try {
            for (Logic.PadInfo p : RedCast.listInputDevices()) {
                if (p.descriptor != null && p.assocDisplay != null && descriptors.contains(p.descriptor) && !assoc.containsKey(p.descriptor)) {
                    assoc.put(p.descriptor, p.assocDisplay);
                }
            }
        } catch (Throwable t) {
            log("phone_pads: input devices not readable (" + why + "): " + SystemState.describe(t) + "; removing every journaled association");
            assoc.clear();
        }
        int[] ids = null;
        boolean needIds = false;
        for (Integer a : assoc.values()) {
            needIds |= journalDisplay >= 0 && a != null && a > Logic.DEFAULT_DISPLAY && a != journalDisplay;
        }
        if (needIds) {
            try {
                ids = com.genymobile.scrcpy.wrappers.ServiceManager.getDisplayManager().getDisplayIds();
            } catch (Throwable t) {
                log("phone_pads: display list not readable (" + why + "): " + SystemState.describe(t));
                ids = null;
            }
        }
        Set<String> remove = new LinkedHashSet<>();
        for (String d : descriptors) {
            Integer a = assoc.get(d);
            Boolean exists = a == null ? null : Logic.displayListed(ids, a);
            if (Logic.removeStalePad(a, exists, journalDisplay)) {
                remove.add(d);
            } else {
                log("phone_pads: desc=" + Logic.shortDesc(d) + " is associated with live display " + a
                        + " (another session's), association left alone (" + why + ")");
            }
        }
        return removePads(remove, why, deadlineNanos);
    }

    private static void sleep(long ms) {
        try {
            Thread.sleep(ms);
        } catch (InterruptedException e) {
            Thread.currentThread().interrupt();
        }
    }

    static void log(String msg) {
        try {
            Ln.i(P + msg);
        } catch (Throwable ignored) {
            // nothing left to do
        }
    }
}
