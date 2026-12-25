package com.genymobile.scrcpy.redcast;

import com.genymobile.scrcpy.display.DisplayInfo;
import com.genymobile.scrcpy.util.Ln;
import com.genymobile.scrcpy.util.Settings;
import com.genymobile.scrcpy.wrappers.ServiceManager;

import android.view.InputDevice;

import java.io.File;
import java.io.FileOutputStream;
import java.text.SimpleDateFormat;
import java.util.ArrayList;
import java.util.Date;
import java.util.HashSet;
import java.util.LinkedHashMap;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.Set;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.locks.ReentrantLock;

/**
 * RedCast add-on module: keepers driven by /data/local/tmp/redcast.conf.
 * <p>
 * Every entry point catches Throwable: a broken module must leave scrcpy working like stock. Every change of system state is recorded in the
 * restore journal (see {@link Restore}) BEFORE it is made.
 */
public final class RedCast {

    public static final String VERSION = "redcast-1e.2";
    public static final String CONF_PATH = "/data/local/tmp/redcast.conf";
    public static final String STATUS_PATH = "/data/local/tmp/redcast.status";

    static final String KEY_KEYGUARD = Restore.KEY_KEYGUARD; // Settings.System
    static final String KEY_GAME_SCENE = Restore.KEY_GAME_SCENE; // Settings.Global

    private static final String P = "[redcast] ";
    private static final long STATUS_MIN_INTERVAL_MS = 1000;
    private static final long STOP_WAIT_MS = 200;
    /** Upper bound of the display-release hook (F2). */
    private static final long RELEASE_WAIT_MS = 300;
    /** Upper bound of the wait for the virtual pad's threads on stop (they poll with 100 ms / 200 ms timeouts). */
    private static final long VPAD_STOP_WAIT_MS = 150;
    /** Upper bound of the wait for the cooler keeper thread on stop (a binder call cannot be interrupted; its writes are blocked anyway). */
    private static final long COOLER_STOP_WAIT_MS = 150;

    private static final Object STATIC_LOCK = new Object();
    private static RedCast instance;
    private static boolean stopped;

    /** Id of scrcpy's new virtual display (set by the NewDisplayCapture hook), -1 while unknown. */
    private static volatile int newDisplayId = -1;
    /** The session creates a new display (--new-display); false: it mirrors an existing display, phone pads does nothing. */
    private static volatile boolean newDisplayExpected;

    private final File confFile = new File(CONF_PATH);
    private final File statusFile = new File(STATUS_PATH);
    private final ReentrantLock lock = new ReentrantLock();
    private final boolean staleAtStart;
    private final boolean confAtStart;
    private Thread thread;

    /** Set by stop(); checked immediately before every write of system state. */
    private volatile boolean stopping;
    /** Another live scrcpy server owns the journal: all features off for the rest of this session (F1). */
    private volatile boolean disabled;
    private boolean mergeLogged;
    /** Time of the last re-check while disabled (T4). */
    private long lastRecheck;

    // config state
    private Logic.ConfigWatch watch;
    private Logic.Config config = Logic.Config.OFF;
    /** vpad keys (PadLogic); vpad=1 implies the game-scene keeper */
    private PadLogic.VpadConfig vconfig = PadLogic.VpadConfig.OFF;
    /** created on the first tick with vpad=1; null = nothing of the feature exists */
    private volatile VirtualPad vpad;
    /** cooler keys (CoolerLogic) */
    private CoolerLogic.Config cconfig = CoolerLogic.Config.OFF;
    /** created on the first tick with cooler=1 (or with cooler originals left in the journal); null = nothing of the feature exists */
    private volatile Cooler cooler;
    private String coolerStatusLast = "";
    /** perf keys (PerfLogic) */
    private PerfLogic.Config pconfig = PerfLogic.Config.OFF;
    private boolean confPresent;
    private final Set<String> warnedKeys = new HashSet<>();

    // journal (mirror of the file; every change is persisted before the system change it covers)
    private Logic.Journal journal = new Logic.Journal();

    // per-keeper back-off
    private final Logic.Backoff fanBackoff = new Logic.Backoff();
    private final Logic.Backoff sceneBackoff = new Logic.Backoff();
    private final Logic.Backoff padBackoff = new Logic.Backoff();
    private final Logic.Backoff perfBackoff = new Logic.Backoff();

    // performance mode
    private long perfLastCheck;
    private String perfState = "off";
    private String perfGame = "-";
    private String perfValueSeen;
    private String perfPkgSeen;
    private boolean perfRealCast;
    /** consecutive checks with app_mirror_status zero since a real cast was seen; MAX_VALUE = none seen */
    private int perfQuiet = Integer.MAX_VALUE;
    /** package and mode whose list edits are applied (override modes); null = none */
    private String perfAppliedPkg;
    private PerfLogic.Mode perfAppliedMode;
    private String perfError = "";
    /** take-overs of the cast keys by someone else in this session (reset by a perf config change) */
    private int perfLost;
    /** the phone's other cast key found non-zero at the last check ("key=value"), null = none (F1) */
    private String perfCastSeen;
    /** F3 debounce of release / game switch */
    private final PerfLogic.Settle perfSettle = new PerfLogic.Settle();

    // keeper A
    private int fanCorrections;
    private String fanLastSeen;

    // keeper B
    private boolean sceneSeen;
    private int sceneWrites;
    private String sceneLastSeen;

    // phone pads
    private final Map<String, Logic.PadInfo> attached = new LinkedHashMap<>();
    private int padDisplayId = -1;
    private String padUniqueId;
    private final Set<String> loggedOnce = new HashSet<>();

    // status / errors
    private String lastError = "";
    private boolean statusDirty = true;
    private long lastStatusWrite;
    private volatile String state = "starting";

    private RedCast(boolean staleAtStart, boolean confAtStart) {
        this.staleAtStart = staleAtStart;
        this.confAtStart = confAtStart;
    }

    /** Called by the NewDisplayCapture hook once scrcpy's new virtual display exists. Never throws. */
    public static void onNewDisplay(int displayId) {
        newDisplayId = displayId;
    }

    /**
     * Called by the NewDisplayCapture hook immediately BEFORE scrcpy releases its virtual display (F2): removes this session's pad
     * associations (a pad associated with a display that no longer exists is disabled), clears the attached set and updates the journal.
     * Waits at most {@value #RELEASE_WAIT_MS} ms; whatever is not done by then stays in the journal for stop() / CleanUp. Never throws.
     */
    public static void onDisplayReleasing() {
        try {
            newDisplayId = -1; // the keeper must not attach to the display going away
            final RedCast rc;
            synchronized (STATIC_LOCK) {
                rc = instance;
            }
            VirtualPad vp = rc == null ? null : rc.vpad;
            if (vp != null) {
                vp.displayGone(); // destroy the virtual pad before the display goes (never throws)
            }
            if (rc == null || rc.stopping || rc.disabled) {
                return;
            }
            final long deadline = System.nanoTime() + TimeUnit.MILLISECONDS.toNanos(RELEASE_WAIT_MS);
            final java.util.concurrent.CountDownLatch done = new java.util.concurrent.CountDownLatch(1);
            Thread t = new Thread(new Runnable() {
                @Override
                public void run() {
                    try {
                        rc.releaseDisplay(deadline);
                    } catch (Throwable e) {
                        safeLog("display release hook failed", e);
                    } finally {
                        done.countDown();
                    }
                }
            }, "redcast-detach");
            t.setDaemon(true);
            t.start();
            boolean finished;
            try {
                finished = done.await(RELEASE_WAIT_MS, TimeUnit.MILLISECONDS);
            } catch (InterruptedException e) {
                Thread.currentThread().interrupt();
                finished = false;
            }
            if (!finished) {
                Ln.w(P + "phone_pads: display release: pad detach not finished within " + RELEASE_WAIT_MS
                        + " ms, journal kept for stop / cleanup");
            }
        } catch (Throwable t) {
            safeLog("display release hook failed", t);
        }
    }

    private void releaseDisplay(long deadline) throws InterruptedException {
        long wait = deadline - System.nanoTime();
        if (wait <= 0 || !lock.tryLock(wait, TimeUnit.NANOSECONDS)) {
            Ln.w(P + "phone_pads: display release: module busy, pad associations left in the journal for stop / cleanup");
            return;
        }
        try {
            if (stopping || disabled) {
                return;
            }
            if (!attached.isEmpty() || !journal.pads.isEmpty()) {
                detachAll("display releasing", deadline);
            }
            attached.clear(); // a new display gets fresh attachments; failed removals stay in the journal
            padDisplayId = -1;
            padUniqueId = null;
            statusDirty = true;
        } finally {
            try {
                padSnapshot();
            } catch (Throwable ignored) {
                // status only
            }
            lock.unlock();
        }
    }

    /**
     * Called once the scrcpy session is up (main thread). Only file-exists tests here; all work runs on the module's daemon thread. Never
     * throws.
     *
     * @param newDisplay the session creates a new virtual display
     */
    public static void start(boolean newDisplay) {
        try {
            synchronized (STATIC_LOCK) {
                if (instance != null || stopped) {
                    return;
                }
                newDisplayExpected = newDisplay;
                boolean stale = Restore.journalExists();
                boolean conf = new File(CONF_PATH).isFile();
                if (!conf && !stale) {
                    Ln.i(P + "no " + CONF_PATH + ", module idle");
                    return;
                }
                RedCast rc = new RedCast(stale, conf);
                Thread t = new Thread(rc::run, "redcast");
                t.setDaemon(true);
                rc.thread = t;
                instance = rc;
                t.start();
                if (conf) {
                    StopHold.start(); // a controller connected to the phone can stop the session (Create + Options held)
                }
            }
        } catch (Throwable t) {
            safeLog("start failed", t);
        }
    }

    /** Called on the server's shutdown path. Idempotent, never throws. */
    public static void stop() {
        StopHold.stop();
        try {
            RedCast rc;
            synchronized (STATIC_LOCK) {
                if (stopped) {
                    return;
                }
                stopped = true;
                rc = instance;
                instance = null;
            }
            if (rc != null) {
                rc.shutdown();
            }
        } catch (Throwable t) {
            safeLog("stop failed", t);
        }
    }

    private void shutdown() {
        stopping = true;
        boolean interrupted = false;
        boolean locked = false;
        try {
            Cooler co = cooler;
            if (co != null) {
                co.shutdown(COOLER_STOP_WAIT_MS); // no further keeper write can pass its guard (stopping); never throws
            }
            VirtualPad vp = vpad;
            if (vp != null) {
                vp.shutdown(VPAD_STOP_WAIT_MS); // own lock only; never throws
            }
            thread.interrupt();
            try {
                thread.join(STOP_WAIT_MS);
            } catch (InterruptedException e) {
                interrupted = true;
            }
            if (thread.isAlive()) {
                Ln.w(P + "thread did not end within " + STOP_WAIT_MS + " ms, restoring anyway");
            }
            try {
                locked = lock.tryLock(STOP_WAIT_MS, TimeUnit.MILLISECONDS);
            } catch (InterruptedException e) {
                interrupted = true;
            }
        } finally {
            try {
                finishStop(locked);
            } finally {
                if (locked) {
                    lock.unlock();
                }
                if (interrupted) {
                    Thread.currentThread().interrupt();
                }
            }
        }
    }

    private void finishStop(boolean locked) {
        // pads attached BEFORE the restore (T6): read under the lock, else the last snapshot taken under it
        int padsBefore = locked ? attached.size() : padSnapshot.count;
        if (locked && !disabled && !journal.isEmpty()) {
            // do not trust the in-memory state: make sure the journal on disk is ours before the owner-only restore
            syncJournal(journal);
        }
        // without the lock the thread may still be inside a binder call: keep the journal so that the CleanUp process repeats the
        // restore after the server is gone
        Restore.Result r = Restore.run(Logic.Asker.STOP, -1, "stop", !locked, false);
        state = disabled ? "disabled" : "stopped";
        if (confAtStart) {
            writeStatus(true);
        }
        String how;
        if (r.action == null) {
            how = "nothing to restore";
        } else if (r.action == Logic.OwnerAction.LEAVE) {
            how = "journal not ours, left in place";
        } else if (!locked) {
            how = r.clean ? "done, journal kept for cleanup" : "incomplete, journal kept";
        } else {
            how = r.clean ? "complete" : "incomplete, journal kept";
        }
        VirtualPad vp = vpad;
        Cooler co = cooler;
        Ln.i(P + "stopped (fan corrections " + fanCorrections + ", scene writes " + sceneWrites + ", pads attached " + padsBefore
                + (vp != null ? ", vpad " + vp.summary() : "") + (co != null ? ", cooler writes " + co.writes() : "")
                + (pconfig.on ? ", perf " + perfState : "") + ", restore " + how + ")");
    }

    private void run() {
        try {
            if (staleAtStart) {
                Restore.log("restore journal found at start, checking whether it is stale");
                Restore.Result r = Restore.run(Logic.Asker.START, -1, "stale journal", false, false);
                if (r.action == Logic.OwnerAction.LEAVE_AND_DISABLE) {
                    disabled = true;
                    state = "disabled";
                    lastRecheck = System.currentTimeMillis();
                    Ln.w(P + "another scrcpy server (pid " + r.journal.ownerPid + ") is running and owns " + Restore.JOURNAL_PATH
                            + ": this session runs with ALL redcast features off" + (confAtStart ? ", re-checking every "
                            + (Logic.DISABLED_RECHECK_MS / 1000) + " s" : ""));
                    if (!confAtStart) {
                        return; // no features to enable later
                    }
                }
            }
            if (!confAtStart || stopping) {
                state = "idle";
                return;
            }
            lock.lock();
            try {
                // anything the stale restore could not undo stays in the journal, now owned by this process
                Restore.Disk d = Restore.readDisk();
                journal = d.journal != null && Restore.isMine(d.journal) ? d.journal : Restore.mine(new Logic.Journal());
                String text = Logic.readText(confFile);
                confPresent = confFile.isFile();
                watch = new Logic.ConfigWatch(text);
                config = Logic.parse(watch.active());
                vconfig = PadLogic.parseVpad(watch.active());
                cconfig = CoolerLogic.parseConfig(watch.active());
                pconfig = PerfLogic.parseConfig(watch.active());
                warnValues(config);
                warnVpad(vconfig);
                warnMap(cconfig.warnings);
                warnMap(pconfig.warnings);
                if (disabled) {
                    writeStatus(true);
                } else {
                    state = "running";
                    Ln.i(P + VERSION + " started: " + config + (vconfig.on ? " " + vconfig : "") + (cconfig.on ? " " + cconfig : "")
                            + (pconfig.on ? " " + pconfig : ""));
                }
            } finally {
                lock.unlock();
            }
            while (!Thread.currentThread().isInterrupted() && !stopping) {
                lock.lock();
                try {
                    if (!stopping) {
                        tick();
                    }
                } catch (Throwable t) {
                    error("loop", t);
                } finally {
                    try {
                        padSnapshot(); // keep the snapshot used without the lock (stop log, status) current
                    } catch (Throwable ignored) {
                        // status only
                    }
                    lock.unlock();
                }
                Thread.sleep(config.pollMs);
            }
        } catch (InterruptedException e) {
            // stop requested
        } catch (Throwable t) {
            safeLog("thread died", t);
        }
    }

    private void tick() {
        if (disabled) {
            vpadOff("session disabled");
            recheckDisabled(System.currentTimeMillis());
            if (disabled) {
                writeStatus(false);
                return;
            }
        }
        long now = System.currentTimeMillis();
        readConfig();
        if (config.fanWhenLocked) {
            keepFan(now);
        }
        if (sceneWanted(config, vconfig)) {
            keepScene(now);
        }
        if (config.phonePads) {
            keepPads(now);
        }
        if (vconfig.on) {
            keepVpad(now);
        }
        keepCooler();
        keepPerf(now);
        writeStatus(false);
    }

    // ---- cooler ----

    /**
     * Hands the cooler keys to the keeper thread (all its binder calls run there). Nothing of the feature runs while cooler is not 1 and the
     * journal holds no cooler originals of ours.
     */
    private void keepCooler() {
        if (stopping || disabled) {
            return;
        }
        Cooler c = cooler;
        if (c == null) {
            if (!cconfig.on && !journal.hasCooler()) {
                return;
            }
            c = new Cooler(coolerHost); // no thread, no binder lookup yet
            cooler = c;
            if (stopping) {
                c.shutdown(0); // raced with stop()
                return;
            }
        }
        c.offer(cconfig);
        String s = c.status();
        if (!s.equals(coolerStatusLast)) {
            coolerStatusLast = s;
            statusDirty = true;
        }
    }

    /** Journal access for the cooler keeper thread (takes {@link #lock}; never called with Cooler.WRITE_LOCK held). */
    private final Cooler.Host coolerHost = new Cooler.Host() {
        @Override
        public boolean blocked() {
            return stopping || disabled;
        }

        @Override
        public Logic.Journal journalSnapshot() {
            lock.lock();
            try {
                return journal.copy();
            } finally {
                lock.unlock();
            }
        }

        @Override
        public boolean journalWrite(String mac, CoolerLogic.Prop p, Integer origIfNew, int ours, long ts, Logic.Backoff backoff) {
            lock.lock();
            try {
                if (stopping || disabled) {
                    return false;
                }
                Logic.Journal j = journal.copy();
                CoolerLogic.Entry old = j.coolerEntry(mac, p);
                if (old == null && origIfNew == null) {
                    return false; // C3: an unreadable value is never journaled
                }
                CoolerLogic.Entry e = new CoolerLogic.Entry(old == null ? origIfNew : old.orig, ours, ts);
                j.putCooler(mac, p, e);
                boolean ok = persist(j, backoff, System.currentTimeMillis());
                if (ok && old == null) {
                    Ln.i(P + "cooler: " + p.sdkName + " of " + CoolerLogic.maskMac(mac) + " journaled: original " + e.orig + ", writing " + ours);
                }
                return ok;
            } finally {
                lock.unlock();
            }
        }

        @Override
        public boolean journalRemove(String mac, java.util.Set<CoolerLogic.Prop> props, Logic.Backoff backoff) {
            lock.lock();
            try {
                if (stopping || disabled) {
                    return false;
                }
                Logic.Journal j = journal.copy();
                for (CoolerLogic.Prop p : props) {
                    j.removeCooler(mac, p);
                }
                return persist(j, backoff, System.currentTimeMillis());
            } finally {
                lock.unlock();
            }
        }
    };

    // ---- performance mode (perf=1) ----

    /**
     * One check about every {@link PerfLogic#CHECK_MS} ms: find the game on scrcpy's new display, read the cast keys, act
     * ({@link PerfLogic#decide}). Every write is covered by the journal first; every restore follows the C2 rule (Restore.restorePerf).
     * Nothing of the feature runs while perf is not 1 and the journal holds no perf entries.
     */
    private void keepPerf(long now) {
        if (stopping || disabled) {
            return;
        }
        if (!pconfig.on) {
            if (journal.hasPerf() && perfBackoff.allowed(now) && now - perfLastCheck >= PerfLogic.CHECK_MS) {
                perfLastCheck = now;
                releasePerf("key off (retry)", now); // leftovers of a failed restore
            }
            perfState("off", null, "off");
            return;
        }
        if (now - perfLastCheck < PerfLogic.CHECK_MS || !perfBackoff.allowed(now)) {
            return;
        }
        perfLastCheck = now;

        // the game
        PerfLogic.TaskRec game = null;
        String noGame;
        int displayId = newDisplayId;
        if (!newDisplayExpected) {
            noGame = "mirror_session";
        } else if (displayId < 0) {
            noGame = "waiting_display";
        } else {
            try {
                game = PerfLogic.pickGame(PerfTasks.tasksOnDisplay(displayId), PerfTasks.homeComponents(now));
            } catch (Throwable t) {
                perfFail("tasks of display " + displayId + " via " + PerfTasks.route(), t, now);
                return;
            }
            noGame = "no_game";
        }
        String want = PerfLogic.mirrorList(game);

        // the keys
        String st;
        String li;
        String cast;
        try {
            st = Settings.getValue(Settings.TABLE_GLOBAL, PerfLogic.S_STATUS);
            li = Settings.getValue(Settings.TABLE_GLOBAL, PerfLogic.S_LIST);
            cast = Restore.readCastKey(); // F1: the phone's other cast keys
            if (!eq(cast, perfCastSeen)) {
                perfCastSeen = cast;
                statusDirty = true;
            }
            String pv = Settings.getValue(Settings.TABLE_GLOBAL, PerfLogic.S_VALUE);
            String pp = Settings.getValue(Settings.TABLE_GLOBAL, PerfLogic.S_PKG);
            if (!eq(pv, perfValueSeen) || !eq(pp, perfPkgSeen)) {
                perfValueSeen = pv;
                perfPkgSeen = pp;
                statusDirty = true;
            }
        } catch (Throwable t) {
            perfFail("read the cast keys", t, now);
            return;
        }
        boolean owned = journal.perf.mirrorHave;
        if (!owned) {
            if (cast != null || !PerfLogic.isZero(st)) {
                perfQuiet = 0;
            } else if (perfQuiet < Integer.MAX_VALUE) {
                perfQuiet++;
            }
        }
        PerfLogic.Act a = perfSettle.apply(PerfLogic.decide(owned, journal.perf.listOurs, want, st, li, perfQuiet, cast), want);
        boolean ok = true;
        switch (a) {
            case HOLD:
                break; // F3: no game / another game on one check only: keep everything until the next check confirms it
            case REAL_CAST:
                perfState("real_cast", want, "a RedMagic cast is active (" + PerfLogic.S_STATUS + "=" + st + (cast != null ? ", " + cast : "")
                        + "); performance mode left to it" + (cast == null && PerfLogic.isZero(st) ? ", cast ended, waiting "
                        + PerfLogic.QUIET_CHECKS + " checks" : ""));
                break;
            case ACQUIRE:
                if (perfLost >= PerfLogic.MAX_LOST) {
                    perfState("gave_up", want, "the cast keys were taken over " + perfLost + " times in this session, not taking them again"
                            + " (change perf/perf_mode in the config to retry)");
                    break;
                }
                ok = perfAcquire(game, st, li, now);
                perfSettle.reset();
                break;
            case UPDATE_LIST:
                ok = perfUpdate(game, now);
                break;
            case RELEASE:
                releasePerf("no game on the display", now);
                perfState(noGame, null, noGame.replace('_', ' '));
                break;
            case LOST:
                Ln.i(P + "perf: " + PerfLogic.S_STATUS + "/" + PerfLogic.S_LIST + " changed by someone else or a cast started (now " + st
                        + " / " + PerfLogic.brief(li) + (cast != null ? ", " + cast : "")
                        + "): no longer touching them, restoring only what still holds our values");
                releasePerf("cast keys taken over", now);
                perfQuiet = 0;
                perfLost++;
                perfState("real_cast", want, "a RedMagic cast took over the cast keys; performance mode left to it");
                break;
            case NONE:
            default:
                if (owned) {
                    ok = perfLists(game, now);
                    if (ok) {
                        perfState("active", want, "performance mode active for " + want + " (" + pconfig.mode.key + ")");
                    }
                } else if (cast != null || !PerfLogic.isZero(st)) {
                    perfState("real_cast", null, "a RedMagic cast is active (" + PerfLogic.S_STATUS + "=" + st + (cast != null ? ", " + cast : "")
                            + "), no game on scrcpy's display");
                } else {
                    perfState(noGame, null, noGame.replace('_', ' '));
                }
                break;
        }
        if (ok) {
            perfBackoff.success();
        }
    }

    /** Take the cast keys for the game: journal the originals (and the lists' for an override mode), then write. */
    private boolean perfAcquire(PerfLogic.TaskRec game, String st, String li, long now) {
        String want = PerfLogic.mirrorList(game);
        PerfLogic.Part p = journal.perf.copy();
        p.mirrorHave = true;
        p.statusOrig = st;
        p.statusOurs = PerfLogic.STATUS_ON;
        p.listOrig = li;
        p.listOurs = want;
        PerfLogic.ListPlan lp = null;
        if (pconfig.mode.override()) {
            try {
                lp = PerfLogic.planLists(p, game.pkg, pconfig.mode, Settings.getValue(Settings.TABLE_GLOBAL, PerfLogic.S_NMODE));
            } catch (Throwable t) {
                perfFail("read " + PerfLogic.S_NMODE, t, now);
                return false;
            }
            if (lp.noEntry) {
                perfNoEntry(game.pkg);
                lp = null; // F2: like perf_mode=game for this app
            } else {
                p = lp.part;
            }
        }
        if (!p.storable()) {
            perfFail("a current value cannot be stored for restore (line break, outer spaces or longer than " + PerfLogic.MAX_LONG_VALUE_LEN
                    + " chars), not touching anything", null, now);
            return false;
        }
        Logic.Journal j = journal.copy();
        j.perf = p;
        if (!persist(j, perfBackoff, now)) {
            return false;
        }
        // F6: re-read the cast keys right before the first write; a cast that started meanwhile wins and nothing is written
        String reason;
        try {
            String st2 = Settings.getValue(Settings.TABLE_GLOBAL, PerfLogic.S_STATUS);
            String li2 = Settings.getValue(Settings.TABLE_GLOBAL, PerfLogic.S_LIST);
            String cast2 = Restore.readCastKey();
            reason = cast2 != null ? cast2 : !eq(st2, st) ? PerfLogic.S_STATUS + "=" + st2 : !eq(li2, li) ? PerfLogic.S_LIST + "="
                    + PerfLogic.brief(li2) : null;
        } catch (Throwable t) {
            reason = "cast keys unreadable (" + SystemState.describe(t) + ")";
        }
        if (reason != null) {
            Ln.i(P + "perf: cast keys changed right before the write (" + reason + "), nothing written; performance mode left to the cast");
            releasePerf("cast keys changed before the write", now); // drops the journal entries; writes nothing over a cast (C2/F1)
            perfQuiet = 0;
            perfState("real_cast", want, null);
            return true;
        }
        Ln.i(P + "perf: journaled " + PerfLogic.S_STATUS + "=" + st + " " + PerfLogic.S_LIST + "=" + PerfLogic.brief(li)
                + (lp != null ? " and the original " + PerfLogic.S_NMODE : "") + "; writing " + PerfLogic.S_STATUS + "=1 " + PerfLogic.S_LIST
                + "=" + want);
        try {
            if (lp != null && !putPerf(PerfLogic.S_NMODE, lp.nmode)) {
                return false;
            }
            if (!PerfLogic.STATUS_ON.equals(st) && !putPerf(PerfLogic.S_STATUS, PerfLogic.STATUS_ON)) {
                return false;
            }
            if (!putPerf(PerfLogic.S_LIST, want)) {
                return false;
            }
        } catch (Throwable t) {
            perfFail("write", t, now);
            releasePerf("write failed", now);
            return false;
        }
        if (pconfig.mode.override()) {
            perfAppliedPkg = game.pkg; // also after F2 "no entry": not re-planned until the game or the mode changes
            perfAppliedMode = pconfig.mode;
        }
        perfRealCast = false;
        perfQuiet = Integer.MAX_VALUE;
        perfState("active", want, "performance mode active for " + want + " (" + pconfig.mode.key + ")");
        return true;
    }

    /** The game on the display changed: list edits for the new package (override mode), then the new app_mirror_list. */
    private boolean perfUpdate(PerfLogic.TaskRec game, long now) {
        String want = PerfLogic.mirrorList(game);
        String old = journal.perf.listOurs;
        if (!perfLists(game, now)) {
            return false;
        }
        Logic.Journal j = journal.copy();
        j.perf.listOurs = want;
        if (!j.perf.storable()) {
            perfFail("game name cannot be stored for restore", null, now);
            return false;
        }
        if (!persist(j, perfBackoff, now)) {
            return false;
        }
        try {
            if (!putPerf(PerfLogic.S_LIST, want)) {
                return false;
            }
        } catch (Throwable t) {
            perfFail("write " + PerfLogic.S_LIST, t, now);
            reconcileList(old);
            releasePerf("write failed", now);
            return false;
        }
        Ln.i(P + "perf: game changed " + old + " -> " + want);
        perfState("active", want, "performance mode active for " + want + " (" + pconfig.mode.key + ")");
        return true;
    }

    /** After a failed app_mirror_list write: make the journal name the value the key really holds (old or new), so the restore finds it. */
    private void reconcileList(String old) {
        try {
            String cur = Settings.getValue(Settings.TABLE_GLOBAL, PerfLogic.S_LIST);
            if (cur != null && cur.equals(old) && !cur.equals(journal.perf.listOurs)) {
                Logic.Journal j = journal.copy();
                j.perf.listOurs = old;
                persist(j, perfBackoff, System.currentTimeMillis());
            }
        } catch (Throwable ignored) {
            // the journal keeps the new value; the restore then leaves the list alone
        }
    }

    /**
     * Keep the list edits in line with perf_mode for the game (only when the package or the mode changed since the last apply: no
     * re-assert). Mode "game": our edits are restored.
     */
    private boolean perfLists(PerfLogic.TaskRec game, long now) {
        if (!pconfig.mode.override()) {
            if (journal.perf.listsHave()) {
                releasePerfLists("perf_mode=game", now);
            }
            perfAppliedPkg = null;
            perfAppliedMode = null;
            return true;
        }
        if (game == null || (game.pkg.equals(perfAppliedPkg) && pconfig.mode == perfAppliedMode)) {
            return true;
        }
        PerfLogic.ListPlan lp;
        try {
            lp = PerfLogic.planLists(journal.perf, game.pkg, pconfig.mode, Settings.getValue(Settings.TABLE_GLOBAL, PerfLogic.S_NMODE));
        } catch (Throwable t) {
            perfFail("read " + PerfLogic.S_NMODE, t, now);
            return false;
        }
        if (lp.noEntry) {
            perfNoEntry(game.pkg);
            perfAppliedPkg = game.pkg;
            perfAppliedMode = pconfig.mode;
            return true;
        }
        if (!lp.part.storable()) {
            perfFail(PerfLogic.S_NMODE + " cannot be stored for restore, list left alone", null, now);
            return false;
        }
        Logic.Journal j = journal.copy();
        j.perf = lp.part;
        if (!persist(j, perfBackoff, now)) {
            return false;
        }
        try {
            if (!putPerf(PerfLogic.S_NMODE, lp.nmode)) {
                return false;
            }
        } catch (Throwable t) {
            perfFail("write " + PerfLogic.S_NMODE, t, now);
            return false; // the journal covers whatever was written; the restore follows the C2 rule
        }
        if (lp.nmode != null) {
            Ln.i(P + "perf: stored mode of " + game.pkg + " set for perf_mode=" + pconfig.mode.key + " (" + lp.part.pkgs.get(game.pkg) + ")");
        }
        perfAppliedPkg = game.pkg;
        perfAppliedMode = pconfig.mode;
        return true;
    }

    /** F2: log once per package that an override mode needs the phone to know the app as a game. */
    private void perfNoEntry(String pkg) {
        once("perf-noentry-" + pkg, "perf: " + pkg + " has no entry in " + PerfLogic.S_NMODE + " (not known to the phone as a game): perf_mode="
                + pconfig.mode.key + " not applied, the app runs as with perf_mode=game");
    }

    /** One perf write, guarded like every keeper write; null value = nothing to write. @return false if stopping (nothing written) */
    private boolean putPerf(String key, String value) throws Exception {
        if (value == null) {
            return true;
        }
        if (stopping || disabled) {
            return false;
        }
        Settings.putValue(Settings.TABLE_GLOBAL, key, value);
        return true;
    }

    /** Restore everything of perf in the journal (C2 rule), keep what could not be restored. */
    private void releasePerf(String why, long now) {
        perfAppliedPkg = null;
        perfAppliedMode = null;
        if (!journal.hasPerf() || stopping || disabled) {
            return;
        }
        // restore only a journal owned by this process: re-write it first if it is missing or a dead owner's
        if (!persist(journal, perfBackoff, now)) {
            return;
        }
        PerfLogic.Part left = Restore.restorePerf(journal.perf, why);
        Logic.Journal j = journal.copy();
        j.perf = left;
        persist(j, perfBackoff, System.currentTimeMillis());
        if (!left.isEmpty()) {
            perfFail("restore incomplete (" + why + "), kept in the journal: " + left, null, now);
        }
        statusDirty = true;
    }

    /** Restore only the list edits (perf_mode back to game), the cast keys stay ours. */
    private void releasePerfLists(String why, long now) {
        if (!journal.perf.listsHave() || stopping || disabled) {
            return;
        }
        if (!persist(journal, perfBackoff, now)) {
            return;
        }
        PerfLogic.Part only = journal.perf.copy();
        only.clearMirror();
        PerfLogic.Part left = Restore.restorePerf(only, why);
        Logic.Journal j = journal.copy();
        j.perf = PerfLogic.withLists(journal.perf, left);
        persist(j, perfBackoff, System.currentTimeMillis());
        statusDirty = true;
    }

    private void perfFail(String what, Throwable t, long now) {
        fail(perfBackoff, "perf", what, t, now);
        perfError = lastError;
        perfState("error", perfGame.equals("-") ? null : perfGame, null);
    }

    /** Record the feature state; one log line per change of state or game (msg null = no log line). */
    private void perfState(String s, String game, String msg) {
        String g = game == null ? "-" : game;
        boolean cast = "real_cast".equals(s);
        if (!s.equals(perfState) || !g.equals(perfGame) || cast != perfRealCast) {
            perfState = s;
            perfGame = g;
            perfRealCast = cast;
            statusDirty = true;
            if (msg != null) {
                Ln.i(P + "perf: " + msg);
            }
        }
    }

    private void warnMap(Map<String, String> warnings) {
        for (Map.Entry<String, String> e : warnings.entrySet()) {
            if (warnedKeys.add(e.getKey())) {
                Ln.w(P + e.getValue());
            }
        }
    }

    /**
     * The game-scene keeper runs for game_scene=1, and for vpad=1 only when the session has (or expects) a new virtual display (the
     * triggers only report while nubia_game_scene is 1; a mirror session has no virtual pad, S7).
     */
    private static boolean sceneWanted(Logic.Config c, PadLogic.VpadConfig v) {
        return c.gameScene || (v.on && newDisplayExpected);
    }

    // ---- virtual pad ----

    private void keepVpad(long now) {
        if (stopping || disabled) {
            return;
        }
        VirtualPad v = vpad;
        if (v == null) {
            v = new VirtualPad(); // no thread, socket or device yet
            vpad = v;
            if (stopping) {
                v.shutdown(0); // raced with stop(): shutdown() may have read vpad before this write
                return;
            }
        }
        v.tick(vconfig, newDisplayExpected, newDisplayId, now);
        String s = v.status();
        if (!s.equals(vpadStatusLast)) {
            vpadStatusLast = s; // status file rewritten on change only (at most once per second)
            statusDirty = true;
        }
    }

    private String vpadStatusLast = "";

    private void vpadOff(String why) {
        VirtualPad v = vpad;
        if (v != null) {
            v.off(why);
            statusDirty = true;
        }
    }

    private void warnVpad(PadLogic.VpadConfig c) {
        for (Map.Entry<String, String> e : c.warnings.entrySet()) {
            if (warnedKeys.add(e.getKey())) {
                Ln.w(P + e.getValue());
            }
        }
    }

    /**
     * T4: a session disabled because another live scrcpy server owned the journal re-checks every {@link Logic#DISABLED_RECHECK_MS} ms.
     * When the journal is gone or its owner is no longer a live scrcpy server, it runs the stale-journal handling (under the journal lock)
     * and enables its features. Called with {@link #lock} held; the file lock is only held inside Restore.run / syncJournal.
     */
    private void recheckDisabled(long now) {
        if (stopping || now - lastRecheck < Logic.DISABLED_RECHECK_MS) {
            return;
        }
        lastRecheck = now;
        Restore.Disk d = Restore.readDisk();
        Logic.OwnerAction startDecision = null;
        if (d.exists && d.journal != null) {
            Logic.Journal j = d.journal;
            int me = Restore.myPid();
            boolean alive = j.hasOwner() && (j.ownerPid == me || Restore.ownerAlive(j.ownerPid));
            startDecision = Logic.ownerDecision(j.ownerPid, j.ownerBoot, me, Restore.bootId(), alive, Logic.Asker.START, -1);
        }
        if (!Logic.reenable(d.exists, d.journal != null, startDecision)) {
            return;
        }
        Restore.Result r = Restore.run(Logic.Asker.START, -1, "re-check after the other session", false, false);
        boolean ok = r.action == null ? r.clean : r.action != Logic.OwnerAction.LEAVE_AND_DISABLE && r.action != Logic.OwnerAction.LEAVE;
        if (!ok || stopping) {
            return; // raced with another session, or the restore failed: stay off, re-check later
        }
        // the journal now holds only what the stale restore could not undo (owned by us) or is gone; keep our own entries too
        Restore.Disk after = Restore.readDisk();
        Logic.Journal base = after.journal != null && Restore.isMine(after.journal) ? after.journal : Restore.mine(new Logic.Journal());
        Logic.Journal mineNow = Restore.mine(base.union(journal));
        mineNow.pads.addAll(attached.keySet());
        journal = mineNow;
        disabled = false;
        state = "running";
        statusDirty = true;
        if (!mineNow.isEmpty()) {
            persist(mineNow, padBackoff, now);
        }
        Ln.i(P + "journal no longer owned by a live scrcpy server: features enabled (" + config + ")");
    }

    // ---- config (S3) ----

    private void readConfig() {
        String text = Logic.readText(confFile);
        boolean present = confFile.isFile();
        if (present != confPresent) {
            confPresent = present;
            statusDirty = true;
        }
        String apply = watch.offer(text);
        if (apply == null || stopping) {
            return;
        }
        Logic.Config next = Logic.parse(apply);
        Logic.Config prev = config;
        PadLogic.VpadConfig vnext = PadLogic.parseVpad(apply);
        PadLogic.VpadConfig vprev = vconfig;
        CoolerLogic.Config cnext = CoolerLogic.parseConfig(apply);
        CoolerLogic.Config cprev = cconfig;
        PerfLogic.Config pnext = PerfLogic.parseConfig(apply);
        PerfLogic.Config pprev = pconfig;
        config = next;
        vconfig = vnext;
        cconfig = cnext; // the keeper thread gets it on this tick (keepCooler); key off there restores the originals
        pconfig = pnext; // a mode change is applied by keepPerf at its next check
        warnValues(next);
        warnVpad(vnext);
        warnMap(cnext.warnings);
        warnMap(pnext.warnings);
        if (apply.isEmpty()) {
            Ln.i(P + "config file empty, missing or unreadable for " + (Logic.ConfigWatch.EMPTY_GRACE_READS + 1) + " reads, all keys off");
        } else if (!next.sameAs(prev) || !vnext.sameAs(vprev) || !cnext.sameAs(cprev) || !pnext.sameAs(pprev)) {
            Ln.i(P + "config changed: " + next + (vnext.on || vprev.on ? " " + vnext : "") + (cnext.on || cprev.on ? " " + cnext : "")
                    + (pnext.on || pprev.on ? " " + pnext : ""));
        }
        if (pprev.on && !pnext.on) {
            releasePerf("key off", System.currentTimeMillis());
            perfLastCheck = System.currentTimeMillis();
        }
        if (!pnext.sameAs(pprev)) {
            perfLost = 0;
        }
        if (prev.fanWhenLocked && !next.fanWhenLocked) {
            restoreFanKeyOff();
        }
        if (vprev.on && !vnext.on) {
            vpadOff("key off"); // before the scene restore: the pad stops first
        }
        if (sceneWanted(prev, vprev) && !sceneWanted(next, vnext)) {
            restoreSceneKeyOff();
        }
        if (prev.phonePads && !next.phonePads) {
            detachAll("key off", 0);
        }
        statusDirty = true;
    }

    private void warnValues(Logic.Config c) {
        for (Map.Entry<String, String> e : c.warnings.entrySet()) {
            if (warnedKeys.add(e.getKey())) {
                Ln.w(P + e.getValue());
            }
        }
    }

    // ---- journal ----

    /**
     * Make the journal on disk hold {@code next}, owned by this process. Called before EVERY change of system state, even when the in-memory
     * state says the change is already journaled.
     *
     * @return true if the journal on disk now covers next (the change may be made)
     */
    private boolean persist(Logic.Journal next, Logic.Backoff backoff, long now) {
        if (stopping || disabled) {
            return false;
        }
        String err = syncJournal(next);
        if (err == null) {
            return true;
        }
        if (!disabled) {
            fail(backoff, "journal", err + ", change skipped", null, now);
        }
        return false;
    }

    /**
     * Disk side of {@link #persist}: if the file is missing or not ours, (re-)write it; a stale journal of a dead owner is merged into ours;
     * a journal of another LIVE scrcpy server stops all changes of this session.
     *
     * @return null on success, else the reason
     */
    private String syncJournal(Logic.Journal next) {
        // cross-process lock around read-decide-write (T3); not obtained in time: skip this change (counted as a failure by persist)
        Restore.FileLockHandle fl = Restore.lockJournal();
        if (fl == null) {
            return "journal lock " + Restore.LOCK_PATH + " busy for " + Restore.LOCK_WAIT_MS + " ms";
        }
        try {
            return syncJournalLocked(next);
        } finally {
            Restore.unlockJournal(fl);
        }
    }

    private String syncJournalLocked(Logic.Journal next) {
        Logic.Journal target = Restore.mine(next);
        Restore.Disk disk = Restore.readDisk();
        if (disk.exists) {
            if (disk.journal == null) {
                return Restore.JOURNAL_PATH + " is unreadable";
            }
            if (Restore.isMine(disk.journal)) {
                if (disk.journal.sameContent(target)) {
                    journal = target;
                    return null;
                }
            } else {
                Logic.Journal other = disk.journal;
                boolean alive = other.hasOwner() && Restore.ownerAlive(other.ownerPid);
                Logic.OwnerAction a = Logic.ownerDecision(other.ownerPid, other.ownerBoot, Restore.myPid(), Restore.bootId(), alive,
                        Logic.Asker.START, -1);
                if (a == Logic.OwnerAction.LEAVE_AND_DISABLE) {
                    disabled = true;
                    state = "disabled";
                    statusDirty = true;
                    lastRecheck = System.currentTimeMillis();
                    Ln.w(P + Restore.JOURNAL_PATH + " is now owned by another live scrcpy server (pid " + other.ownerPid
                            + "): this session makes no further changes, re-checking every " + (Logic.DISABLED_RECHECK_MS / 1000) + " s");
                    return "journal owned by another live scrcpy server";
                }
                Logic.Journal adopt = other.copy();
                if (a == Logic.OwnerAction.RESTORE_WITHOUT_PADS) {
                    adopt.pads.clear(); // associations of another boot are gone
                    adopt.clearCooler(); // cooler entries of another boot are dropped without writing (as in Restore.runLocked)
                }
                target = target.union(adopt);
                if (!mergeLogged) {
                    mergeLogged = true;
                    Ln.i(P + "journal of " + Restore.ownerDesc(other) + " (owner gone) found, merged into ours: " + target);
                }
            }
        }
        if (Restore.writeJournal(target)) {
            journal = target;
            statusDirty = true;
            return null;
        }
        return "could not write " + Restore.JOURNAL_PATH;
    }

    // ---- keeper A ----

    private void keepFan(long now) {
        if (!fanBackoff.allowed(now)) {
            return;
        }
        String cur;
        try {
            cur = Settings.getValue(Settings.TABLE_SYSTEM, KEY_KEYGUARD);
        } catch (Throwable t) {
            fail(fanBackoff, "fan_when_locked", "get system " + KEY_KEYGUARD, t, now);
            return;
        }
        if (!eq(cur, fanLastSeen)) {
            fanLastSeen = cur;
            statusDirty = true;
        }
        String w = Logic.keeperAWrite(cur);
        if (w == null) {
            fanBackoff.success();
            return;
        }
        Logic.Journal jf = journal.copy();
        jf.fanCorrected = true;
        if (!persist(jf, fanBackoff, now)) {
            return;
        }
        if (stopping) {
            return;
        }
        try {
            Settings.putValue(Settings.TABLE_SYSTEM, KEY_KEYGUARD, w);
        } catch (Throwable t) {
            fail(fanBackoff, "fan_when_locked", "put system " + KEY_KEYGUARD, t, now);
            return;
        }
        fanBackoff.success();
        if (fanCorrections == 0) {
            Ln.i(P + "fan_when_locked: " + KEY_KEYGUARD + " was " + cur + ", writing " + w + " (first correction)");
        }
        fanCorrections++;
        fanLastSeen = w;
        statusDirty = true;
    }

    private void restoreFanKeyOff() {
        if (!journal.fanCorrected || stopping || disabled) {
            return;
        }
        // restore only a journal owned by this process: re-write it first if it is missing or a dead owner's
        if (!persist(journal, fanBackoff, System.currentTimeMillis())) {
            return;
        }
        if (Restore.restoreFan("key off")) {
            Logic.Journal j = journal.copy();
            j.fanCorrected = false;
            persist(j, fanBackoff, System.currentTimeMillis());
        }
        statusDirty = true;
    }

    // ---- keeper B ----

    private void keepScene(long now) {
        if (!sceneBackoff.allowed(now)) {
            return;
        }
        String cur;
        try {
            cur = Settings.getValue(Settings.TABLE_GLOBAL, KEY_GAME_SCENE);
        } catch (Throwable t) {
            fail(sceneBackoff, "game_scene", "get global " + KEY_GAME_SCENE, t, now);
            return;
        }
        if (!sceneSeen) {
            sceneSeen = true;
            Ln.i(P + "game_scene: value at first use " + KEY_GAME_SCENE + "=" + cur);
        }
        if (!eq(cur, sceneLastSeen)) {
            sceneLastSeen = cur;
            statusDirty = true;
        }
        String w = Logic.keeperBWrite(cur);
        if (w == null) {
            sceneBackoff.success();
            return;
        }
        // S5: remember the last value we did not write ourselves, before overwriting it
        String foreign = Logic.sceneForeign(journal.sceneHave, journal.sceneValue, cur);
        Logic.Journal js = journal.copy();
        if (!journal.sceneHave || !eq(foreign, journal.sceneValue)) {
            if (!Logic.Journal.storableValue(foreign)) {
                fail(sceneBackoff, "game_scene", "value " + cur + " cannot be stored for restore, not overwriting it", null, now);
                return;
            }
            js.sceneHave = true;
            js.sceneValue = foreign;
        }
        if (!persist(js, sceneBackoff, now)) {
            return;
        }
        // a merged stale journal may already hold an older restore value: that one stays the value to restore
        foreign = journal.sceneValue;
        if (stopping) {
            return;
        }
        try {
            Settings.putValue(Settings.TABLE_GLOBAL, KEY_GAME_SCENE, w);
        } catch (Throwable t) {
            fail(sceneBackoff, "game_scene", "put global " + KEY_GAME_SCENE, t, now);
            return;
        }
        sceneBackoff.success();
        if (sceneWrites == 0) {
            Ln.i(P + "game_scene: " + KEY_GAME_SCENE + " was " + cur + ", writing " + w + " (restore value " + foreign + ")");
        }
        sceneWrites++;
        sceneLastSeen = w;
        statusDirty = true;
    }

    private void restoreSceneKeyOff() {
        if (!journal.sceneHave || stopping || disabled) {
            return;
        }
        // restore only a journal owned by this process: re-write it first if it is missing or a dead owner's
        if (!persist(journal, sceneBackoff, System.currentTimeMillis())) {
            return;
        }
        if (Restore.restoreScene(journal.sceneValue, "key off")) {
            Logic.Journal j = journal.copy();
            j.sceneHave = false;
            j.sceneValue = null;
            persist(j, sceneBackoff, System.currentTimeMillis());
        }
        statusDirty = true;
    }

    // ---- phone pads ----

    private void keepPads(long now) {
        if (!newDisplayExpected) {
            once("pads-mirror", "phone_pads: this session mirrors an existing display (no new display), phone pads does nothing");
            return;
        }
        int displayId = newDisplayId;
        if (displayId < 0) {
            if (padDisplayId >= 0) {
                // the display went away and the release hook could not finish in time: finish the detach here
                if (!attached.isEmpty() || !journal.pads.isEmpty()) {
                    detachAll("display gone", 0);
                }
                attached.clear();
                padDisplayId = -1;
                padUniqueId = null;
                statusDirty = true;
            }
            once("pads-wait", "phone_pads: waiting for scrcpy's new display");
            return;
        }
        if (!padBackoff.allowed(now)) {
            return;
        }
        if (displayId != padDisplayId) {
            if (!journal.pads.isEmpty()) {
                detachAll("display changed", 0);
            }
            // T7: record our own display in the journal before any pad is attached to it (an otherwise empty journal stays unwritten;
            // the display line is then written together with the first pad)
            Logic.Journal jd = journal.copy();
            jd.display = displayId;
            if (jd.isEmpty()) {
                journal = jd;
            } else if (!persist(jd, padBackoff, now)) {
                return; // retried on the next tick
            }
            padDisplayId = displayId;
            padUniqueId = null;
        }
        if (padUniqueId == null) {
            String uid;
            try {
                // same source as upstream's Controller.getUhidManager()
                DisplayInfo info = ServiceManager.getDisplayManager().getDisplayInfo(displayId);
                uid = info == null ? null : info.getUniqueId();
            } catch (Throwable t) {
                fail(padBackoff, "phone_pads", "display info of display " + displayId, t, now);
                return;
            }
            if (uid == null) {
                fail(padBackoff, "phone_pads", "display " + displayId + " has no uniqueId", null, now);
                return;
            }
            padUniqueId = uid;
            Ln.i(P + "phone_pads: display " + displayId + " uniqueId=" + uid);
            statusDirty = true;
        }
        List<Logic.PadInfo> devices;
        try {
            devices = listInputDevices();
        } catch (Throwable t) {
            fail(padBackoff, "phone_pads", "list input devices", t, now);
            return;
        }
        for (Logic.PadInfo d : devices) {
            if (Logic.isPhonePad(d) && !attached.containsKey(d.descriptor) && Logic.foreignAssociation(d, displayId, journal.pads)) {
                once("foreign-" + d.descriptor, "phone_pads: " + d + " is already associated with display " + d.assocDisplay
                        + " (not ours), left alone");
            }
        }
        boolean failed = false;
        for (Logic.PadInfo d : Logic.padsToAttach(devices, attached.keySet(), displayId, journal.pads)) {
            Logic.Journal j = journal.copy();
            j.pads.add(d.descriptor);
            j.display = displayId; // T7
            if (!persist(j, padBackoff, now)) {
                return;
            }
            if (stopping || newDisplayId != displayId) {
                return;
            }
            try {
                PadLink.add(d.descriptor, padUniqueId);
            } catch (Throwable t) {
                failed = true;
                fail(padBackoff, "phone_pads", "attach failed " + d, t, now);
                continue;
            }
            attached.put(d.descriptor, d);
            Ln.i(P + "phone_pads: attached " + d + " to display " + displayId + " via " + PadLink.route());
            statusDirty = true;
        }
        if (!failed) {
            padBackoff.success();
        }
    }

    /**
     * Remove the associations of this session's pads. Only the successfully removed ones leave the attached set and the journal (F7).
     *
     * @param deadlineNanos System.nanoTime() after which no further removal starts; 0 = none
     */
    private void detachAll(String why, long deadlineNanos) {
        if (stopping || disabled) {
            return;
        }
        Set<String> all = new LinkedHashSet<>(journal.pads);
        all.addAll(attached.keySet());
        if (all.isEmpty()) {
            return;
        }
        // restore only a journal owned by this process (a journal write failure does not stop the removal: removing is the safe side)
        persist(journal, padBackoff, System.currentTimeMillis());
        if (disabled) {
            return;
        }
        Set<String> failed = Restore.removePads(all, why, deadlineNanos);
        Logic.Journal j = journal.copy();
        for (String d : all) {
            if (!failed.contains(d)) {
                j.pads.remove(d);
                attached.remove(d);
            }
        }
        persist(j, padBackoff, System.currentTimeMillis());
        statusDirty = true;
    }

    static List<Logic.PadInfo> listInputDevices() {
        List<Logic.PadInfo> list = new ArrayList<>();
        for (int id : InputDevice.getDeviceIds()) {
            InputDevice d = InputDevice.getDevice(id);
            if (d == null) {
                continue; // disconnected meanwhile
            }
            list.add(new Logic.PadInfo(id, d.getName(), d.getVendorId(), d.getProductId(), d.getSources(), d.isExternal(), d.isVirtual(),
                    d.getDescriptor(), associatedDisplayId(d)));
        }
        return list;
    }

    private static volatile java.lang.reflect.Method assocMethod;
    private static volatile boolean assocLookupFailed;

    /** InputDevice.getAssociatedDisplayId() (hidden on some versions), null if it cannot be read. */
    static Integer associatedDisplayId(InputDevice d) {
        try {
            java.lang.reflect.Method m = assocMethod;
            if (m == null) {
                if (assocLookupFailed) {
                    return null;
                }
                try {
                    m = InputDevice.class.getMethod("getAssociatedDisplayId");
                } catch (NoSuchMethodException e) {
                    assocLookupFailed = true;
                    return null;
                }
                assocMethod = m;
            }
            Object v = m.invoke(d);
            return v instanceof Integer ? (Integer) v : null;
        } catch (Throwable t) {
            return null;
        }
    }

    private void once(String key, String msg) {
        if (loggedOnce.add(key)) {
            Ln.i(P + msg);
        }
    }

    // ---- status / errors ----

    /** Record one failure of a keeper: log deduped per keeper, count for the back-off (S4). */
    private void fail(Logic.Backoff b, String keeper, String what, Throwable t, long now) {
        String msg = keeper + ": " + what + (t == null ? "" : ": " + SystemState.describe(t));
        if (b.newError(msg)) {
            Ln.w(P + msg);
        }
        if (b.failure(now)) {
            Ln.w(P + keeper + ": " + Logic.Backoff.MAX_FAILURES + " consecutive failures, pausing for " + (Logic.Backoff.PAUSE_MS / 1000) + " s");
        }
        lastError = msg;
        statusDirty = true;
    }

    private void error(String what, Throwable t) {
        String msg = what + ": " + SystemState.describe(t);
        if (!msg.equals(lastError)) {
            lastError = msg;
            statusDirty = true;
            Ln.w(P + msg); // logged once per distinct error, not per loop
        }
    }

    /** The attached set as count + status lines, taken under {@link #lock} (T6). */
    private static final class PadSnapshot {
        static final PadSnapshot EMPTY = new PadSnapshot(0, "");
        final int count;
        final String lines;

        PadSnapshot(int count, String lines) {
            this.count = count;
            this.lines = lines;
        }
    }

    /** Last snapshot of the attached set taken under the lock. */
    private volatile PadSnapshot padSnapshot = PadSnapshot.EMPTY;

    /** Snapshot of the attached set under the lock (held by this thread, or free right now); else the last one taken under it. */
    private PadSnapshot padSnapshot() {
        boolean held = lock.isHeldByCurrentThread();
        if (!held && !lock.tryLock()) {
            return padSnapshot;
        }
        try {
            StringBuilder sb = new StringBuilder();
            for (Logic.PadInfo d : attached.values()) {
                sb.append("pad=").append(d.toString().replace('\n', ' ')).append('\n');
            }
            PadSnapshot s = new PadSnapshot(attached.size(), sb.toString());
            padSnapshot = s;
            return s;
        } finally {
            if (!held) {
                lock.unlock();
            }
        }
    }

    private void writeStatus(boolean force) {
        long now = System.currentTimeMillis();
        if (!force && (!statusDirty || now - lastStatusWrite < STATUS_MIN_INTERVAL_MS)) {
            return;
        }
        try {
            StringBuilder sb = new StringBuilder();
            sb.append("version=").append(VERSION).append('\n');
            sb.append("pid=").append(Restore.myPid()).append('\n');
            sb.append("state=").append(state).append('\n');
            sb.append("config_present=").append(confPresent ? 1 : 0).append('\n');
            sb.append("fan_when_locked=").append(config.fanWhenLocked ? 1 : 0).append('\n');
            sb.append("game_scene=").append(config.gameScene ? 1 : 0).append('\n');
            sb.append("phone_pads=").append(config.phonePads ? 1 : 0).append('\n');
            sb.append("poll_ms=").append(config.pollMs).append('\n');
            sb.append("fan_corrections=").append(fanCorrections).append('\n');
            sb.append("fan_corrected_pending_restore=").append(journal.fanCorrected ? 1 : 0).append('\n');
            sb.append("keyguard_is_showing_last=").append(fanLastSeen).append('\n');
            sb.append("game_scene_writes=").append(sceneWrites).append('\n');
            sb.append("game_scene_restore_value=").append(journal.sceneHave ? String.valueOf(journal.sceneValue) : "-").append('\n');
            sb.append("nubia_game_scene_last=").append(sceneLastSeen).append('\n');
            sb.append("pads_display=").append(padDisplayId).append(' ').append(padUniqueId == null ? "-" : padUniqueId).append('\n');
            PadSnapshot ps = padSnapshot();
            sb.append("pads_attached=").append(ps.count).append('\n');
            sb.append(ps.lines);
            if (vconfig.on) {
                sb.append("vpad=1 ").append(vconfig).append('\n');
                sb.append("game_scene_keeper=").append(sceneWanted(config, vconfig) ? 1 : 0).append('\n');
                VirtualPad vp = vpad;
                if (vp != null) {
                    sb.append(vp.status());
                }
            }
            if (cconfig.on || journal.hasCooler()) {
                sb.append(cconfig.on ? cconfig.toString() : CoolerLogic.KEY_COOLER + "=0").append('\n'); // "cooler=1 cooler_power=..."
                Cooler co = cooler;
                if (co != null) {
                    sb.append(co.status());
                }
            }
            if (pconfig.on || journal.hasPerf()) {
                sb.append(pconfig.on ? pconfig.toString() : PerfLogic.KEY_PERF + "=0").append('\n'); // "perf=1 perf_mode=rise"
                sb.append("perf_state=").append(perfState).append('\n');
                sb.append("perf_game=").append(perfGame).append('\n');
                sb.append("perf_real_cast=").append(perfRealCast ? 1 : 0).append('\n');
                sb.append("perf_cast_keys_ours=").append(journal.perf.mirrorHave ? 1 : 0).append('\n');
                sb.append("perf_other_cast_key=").append(perfCastSeen == null ? "-" : perfCastSeen).append('\n');
                if (pconfig.mode.override() || journal.perf.listsHave()) {
                    sb.append("perf_note=").append(PerfLogic.REBOOT_NOTE).append('\n'); // F4
                }
                sb.append(PerfLogic.S_VALUE).append('=').append(perfValueSeen).append('\n');
                sb.append(PerfLogic.S_PKG).append('=').append(perfPkgSeen).append('\n');
                sb.append("perf_task_route=").append(PerfTasks.route()).append(PerfTasks.homeOk() ? "" : " (home set unknown)").append('\n');
                sb.append("perf_error=").append(perfError.replace('\n', ' ')).append('\n');
            }
            sb.append("journal=").append(journal).append('\n');
            sb.append("last_error=").append(lastError.replace('\n', ' ')).append('\n');
            sb.append("updated=").append(new SimpleDateFormat("yyyy-MM-dd HH:mm:ss", Locale.US).format(new Date(now))).append('\n');

            File tmp = new File(STATUS_PATH + ".tmp");
            FileOutputStream out = new FileOutputStream(tmp);
            try {
                out.write(sb.toString().getBytes("UTF-8"));
            } finally {
                out.close();
            }
            tmp.setReadable(true, false);
            if (!tmp.renameTo(statusFile)) {
                tmp.delete();
            }
            statusFile.setReadable(true, false);
            statusDirty = false;
            lastStatusWrite = now;
        } catch (Throwable t) {
            // do not recurse into error(): a failing status write must not spam
            if (!lastError.startsWith("status")) {
                lastError = "status: " + SystemState.describe(t);
                Ln.w(P + lastError);
            }
        }
    }

    private static boolean eq(String a, String b) {
        return a == null ? b == null : a.equals(b);
    }

    private static void safeLog(String msg, Throwable t) {
        try {
            Ln.e(P + msg, t);
        } catch (Throwable ignored) {
            // nothing left to do
        }
    }
}
