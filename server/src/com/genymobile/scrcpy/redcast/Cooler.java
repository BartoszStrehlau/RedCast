package com.genymobile.scrcpy.redcast;

import com.genymobile.scrcpy.redcast.CoolerLogic.Entry;
import com.genymobile.scrcpy.redcast.CoolerLogic.Prop;
import com.genymobile.scrcpy.util.Ln;

import android.os.IBinder;

import java.util.ArrayList;
import java.util.HashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.locks.ReentrantLock;

/**
 * Clip-on cooler keeper (config keys cooler / cooler_power / cooler_smart / cooler_level) and its restore.
 * <p>
 * Every binder call to the cooler service runs on this class's own threads ("redcast-cooler" for the keeper, "redcast-cooler-restore" for
 * the restores from stop / CleanUp / stale start), never on an upstream thread. Every write to the accessory goes through {@link #write},
 * which holds {@link #WRITE_LOCK} around [guard check, setDeviceProperty]. The binder comes from peekService only.
 * <p>
 * When the keeper talks to the cooler service (C1): the device list (code 4, callback registered only around it) ONLY when a binder is first
 * obtained or a new binder object appears, when the cooler config keys change, immediately before a restore pass, and as the bounded retry
 * after "no cooler" / "chosen cooler gone" / "restore kept" (30 s, then 2 min, then none until one of the other triggers). Otherwise nothing
 * is sent to the service, unless a write is pending (rate limit, C4 retry): its verification reads with getDeviceProperty (code 7) only.
 * The periodic wake-up only calls peekService on the activity manager, to see whether a new binder appeared.
 */
final class Cooler {

    private static final String P = "[redcast] cooler: ";
    /** Wait for onConnectedDevicesResult in the keeper. */
    private static final long DEVICES_WAIT_MS = 2000;
    /** Wait for onConnectedDevicesResult in a bounded restore (bounded by the restore's deadline too). */
    private static final long RESTORE_DEVICES_WAIT_MS = 1000;

    /**
     * Held around [guard check, setDeviceProperty] of every keeper write, and for a whole restore pass of stop / CleanUp / start, so no keeper
     * write that passed its guard can land between a restore's read and its decision.
     */
    static final ReentrantLock WRITE_LOCK = new ReentrantLock();

    /** The module side the keeper needs (implemented by RedCast; the journal methods take RedCast's lock, never with WRITE_LOCK held). */
    interface Host {
        /** stopping || disabled */
        boolean blocked();

        /** Journal copy (taken under RedCast's lock). */
        Logic.Journal journalSnapshot();

        /**
         * Journal p of mac before a write: a new entry gets origIfNew (must not be null), an existing entry keeps its original; ours and ts
         * are the value about to be written and now. Persists the journal.
         *
         * @return true if the journal on disk now covers the write
         */
        boolean journalWrite(String mac, Prop p, Integer origIfNew, int ours, long ts, Logic.Backoff backoff);

        /** Remove the given entries of mac and persist the journal (an empty set only re-syncs: the journal on disk becomes ours). */
        boolean journalRemove(String mac, Set<Prop> props, Logic.Backoff backoff);
    }

    /** Guard of a write: checked with {@link #WRITE_LOCK} held, immediately before the binder call. */
    interface Guard {
        /** true: do not write */
        boolean blocked();
    }

    private final Host host;
    final Logic.Backoff backoff = new Logic.Backoff();
    private final CoolerLogic.RateLimiter limiter = new CoolerLogic.RateLimiter();
    private final Object mon = new Object();
    private Thread thread;
    private volatile boolean stopped;

    // config handed over by the main loop
    private CoolerLogic.Config config = CoolerLogic.Config.OFF;
    private int configGen;

    // keeper thread state
    private IBinder lastBinder;
    /** config generation the last device list was fetched for */
    private int listGen = -1;
    /** C6: the cooler of this session, chosen once, never switched */
    private String chosenMac;
    private Integer chosenListLevel;
    private boolean chosenGone;
    private int genOf = -1;
    private CoolerLogic.Gen gen = new CoolerLogic.Gen();
    private long retryAt;
    private int retryCount;
    private long pendingAt;
    private final Set<String> logged = new HashSet<>();

    // status (built on the keeper thread, read by the status writer)
    private volatile String status = "";
    private String reachable = "-";
    private String device = "-";
    private final Map<Prop, Integer> actual = new java.util.EnumMap<>(Prop.class);
    private String note = "";
    private String lastError = "";
    private boolean deferLogged;

    Cooler(Host host) {
        this.host = host;
    }

    // ---- main-loop side ----

    /** Hand a (changed) config to the keeper; starts its thread on first use. Never makes a binder call. */
    void offer(CoolerLogic.Config c) {
        synchronized (mon) {
            if (stopped) {
                return;
            }
            if (!c.sameAs(config)) {
                config = c;
                configGen++;
                mon.notifyAll();
            }
            if (thread == null) {
                configGen++;
                Thread t = new Thread(new Runnable() {
                    @Override
                    public void run() {
                        loop();
                    }
                }, "redcast-cooler");
                t.setDaemon(true);
                thread = t;
                t.start();
            }
        }
    }

    /** Stop the keeper thread; waits at most waitMs. Never throws. */
    void shutdown(long waitMs) {
        Thread t;
        synchronized (mon) {
            stopped = true;
            t = thread;
            mon.notifyAll();
        }
        if (t == null) {
            return;
        }
        t.interrupt();
        try {
            t.join(waitMs);
        } catch (InterruptedException e) {
            Thread.currentThread().interrupt();
        }
        if (t.isAlive()) {
            Ln.w(P + "keeper thread still inside a binder call after " + waitMs + " ms; its writes are blocked (stopping)");
        }
    }

    String status() {
        return status;
    }

    int writes() {
        return limiter.total();
    }

    // ---- keeper thread ----

    private void loop() {
        int seen = -1;
        long next = 0;
        try {
            while (true) {
                CoolerLogic.Config c;
                int g;
                synchronized (mon) {
                    while (!stopped && configGen == seen && System.currentTimeMillis() < next) {
                        mon.wait(Math.max(1, next - System.currentTimeMillis()));
                    }
                    if (stopped) {
                        return;
                    }
                    c = config;
                    g = configGen;
                }
                seen = g;
                long now = System.currentTimeMillis();
                long wait = CoolerLogic.CHECK_INTERVAL_MS;
                if (host.blocked()) {
                    setStatus(c, "session disabled or stopping, nothing done");
                } else if (backoff.paused(now)) {
                    setStatus(c, "paused after " + Logic.Backoff.MAX_FAILURES + " failures");
                } else {
                    try {
                        wait = step(c, g);
                    } catch (InterruptedException e) {
                        return;
                    } catch (Throwable t) {
                        fail("check", t);
                    }
                }
                next = System.currentTimeMillis() + Math.max(200, Math.min(wait, CoolerLogic.CHECK_INTERVAL_MS));
            }
        } catch (InterruptedException e) {
            // stop
        } catch (Throwable t) {
            safeLog("keeper thread died", t);
        }
    }

    private long nextWait(long now) {
        long w = CoolerLogic.CHECK_INTERVAL_MS;
        if (retryAt > 0) {
            w = Math.min(w, retryAt - now);
        }
        if (pendingAt > 0) {
            w = Math.min(w, pendingAt - now);
        }
        return Math.max(0, w);
    }

    /** Schedule the next device-list retry (30 s, then 2 min, then none until a trigger). */
    private void scheduleRetry(long now) {
        long d = CoolerLogic.listRetryDelay(retryCount);
        if (d < 0) {
            retryAt = 0;
            once("retry-end-" + listGen, "no further device-list retries until the config changes or a new cooler binder appears");
            return;
        }
        retryCount++;
        retryAt = now + d;
    }

    /** One wake-up. @return ms until the next one */
    private long step(CoolerLogic.Config c, int g) throws InterruptedException {
        long now = System.currentTimeMillis();
        if (g != genOf) {
            genOf = g; // new config generation: each property may be applied once more (C2, C4)
            gen = new CoolerLogic.Gen();
            pendingAt = 0;
            retryAt = 0;
            retryCount = 0;
        }
        Logic.Journal j = host.journalSnapshot();
        if (!c.on && !j.hasCooler()) {
            setStatus(c, "off, nothing to restore");
            return CoolerLogic.CHECK_INTERVAL_MS; // nothing at all, not even peekService
        }
        IBinder b;
        try {
            b = CoolerClient.peekBinder(lastBinder); // activity manager only; the descriptor is checked only for a new binder object
        } catch (Throwable t) {
            reachable = "no";
            lastBinder = null;
            fail("peekService", t);
            return CoolerLogic.CHECK_INTERVAL_MS;
        }
        if (b == null) {
            reachable = "no";
            lastBinder = null;
            failMsg(CoolerLogic.MSG_UNREACHABLE);
            setStatus(c, CoolerLogic.MSG_UNREACHABLE);
            return CoolerLogic.CHECK_INTERVAL_MS;
        }
        reachable = "yes";
        boolean newBinder = b != lastBinder;
        lastBinder = b;
        CoolerClient cl = new CoolerClient(b);
        if (CoolerLogic.listDue(newBinder, listGen, g, retryAt, now)) {
            return pass(cl, c, g, j);
        }
        if (c.on && pendingAt > 0 && now >= pendingAt && chosenMac != null && !chosenGone) {
            return applyRounds(cl, c, g); // a pending write: code 7 reads (+ the write)
        }
        return nextWait(now); // nothing sent to the cooler service
    }

    private static CoolerClient.DeviceInfo find(List<CoolerClient.DeviceInfo> devs, String mac) {
        if (devs != null && mac != null) {
            for (CoolerClient.DeviceInfo d : devs) {
                if (d != null && mac.equalsIgnoreCase(d.mac)) {
                    return d;
                }
            }
        }
        return null;
    }

    /** One pass: device list (code 4), restores of every group that is not this session's active cooler, then the apply. */
    private long pass(CoolerClient cl, CoolerLogic.Config c, int g, Logic.Journal j) throws InterruptedException {
        long now = System.currentTimeMillis();
        listGen = g;
        retryAt = 0;
        List<CoolerClient.DeviceInfo> devs;
        try {
            devs = cl.connectedDevices(DEVICES_WAIT_MS);
        } catch (InterruptedException e) {
            throw e;
        } catch (Throwable t) {
            fail("getConnectedDevices", t);
            scheduleRetry(now);
            return nextWait(now);
        }
        boolean anyDevice = false;
        if (devs != null) {
            for (CoolerClient.DeviceInfo d : devs) {
                anyDevice |= d != null && CoolerLogic.validMac(d.mac);
            }
        }
        // C6: the session's cooler, chosen once: a journaled cooler that is connected, else the first connected one
        if (c.on && chosenMac == null && anyDevice) {
            List<String> macs = new ArrayList<>();
            for (CoolerClient.DeviceInfo d : devs) {
                if (d != null) {
                    macs.add(d.mac);
                }
            }
            chosenMac = CoolerLogic.chooseMac(null, j.cooler.keySet(), macs);
            if (devs.size() > 1) {
                Ln.i(P + devs.size() + " coolers connected, this session uses " + CoolerLogic.maskMac(chosenMac) + " (never switched)");
            }
        }
        // restores (C7 groups of other coolers; all groups when the key is off), right after the device list
        String active = c.on ? chosenMac : null;
        boolean kept = false;
        for (String m : new ArrayList<>(j.cooler.keySet())) {
            if (m.equals(active)) {
                continue;
            }
            if (!restoreInSession(cl, m, devs, c.on ? "other cooler" : "key off", g)) {
                kept = true;
            }
        }
        if (!c.on) {
            if (kept) {
                scheduleRetry(now);
            } else {
                retryCount = 0;
            }
            Logic.Journal after = host.journalSnapshot();
            setStatus(c, after.hasCooler() ? "restore incomplete, entries kept" : "off, originals restored or dropped");
            return nextWait(now);
        }
        if (!anyDevice) {
            device = "-";
            if (CoolerLogic.listRetryWanted(devs != null)) {
                setStatus(c, "no answer to getConnectedDevices within " + DEVICES_WAIT_MS + " ms, nothing done");
                scheduleRetry(now); // no answer is a failure: 30 s, then 2 min
            } else {
                // S3: an empty list is an answer: no code-4 retries; only a config edit or a new binder fetches the list again
                once("not-connected-" + g, "no cooler connected; the device list is fetched again only after a config edit or when a new"
                        + " cooler binder appears");
                setStatus(c, "no cooler connected, nothing done (waiting for a config edit or a new cooler binder)");
            }
            return nextWait(now);
        }
        CoolerClient.DeviceInfo d = find(devs, chosenMac);
        if (d == null) {
            chosenGone = true;
            device = "chosen cooler " + CoolerLogic.maskMac(chosenMac) + " not connected";
            once("gone-" + g, "chosen cooler " + CoolerLogic.maskMac(chosenMac) + " not connected: writes stopped (never switched to another"
                    + " one); the list is fetched again only after a config edit or when a new cooler binder appears");
            setStatus(c, "chosen cooler " + CoolerLogic.maskMac(chosenMac) + " not connected: writes stopped (never switched to another one)");
            return nextWait(now);
        }
        chosenGone = false;
        chosenListLevel = d.extrasLevel;
        gen.listFetched(); // S1: the level is compared against this list from now on
        device = d.type + " '" + d.name + "' mac=" + CoolerLogic.maskMac(d.mac) + " (" + devs.size() + " connected)";
        if (kept) {
            scheduleRetry(now);
        } else {
            retryCount = 0;
        }
        return applyRounds(cl, c, g);
    }

    private long applyRounds(CoolerClient cl, final CoolerLogic.Config c, final int g) throws InterruptedException {
        final String mac = chosenMac;
        pendingAt = 0;
        String lastNotes = "";
        for (int round = 0; round < 8; round++) {
            if (host.blocked() || genChanged(g)) {
                return 0;
            }
            StringBuilder err = new StringBuilder();
            CoolerLogic.State s = readStateOnce(cl, mac, chosenListLevel, err);
            actual.put(Prop.POWER, s.power);
            actual.put(Prop.SMART, s.smart);
            actual.put(Prop.LEVEL, s.levelRaw);
            if (err.length() > 0) {
                failMsg(err.toString()); // a binder failure of a read is a counted failure; nothing is written on partial reads
                return nextWait(System.currentTimeMillis());
            }
            if (s.power == null && s.smart == null && s.levelRaw == null) {
                chosenGone = true;
                setStatus(c, "chosen cooler " + CoolerLogic.maskMac(mac) + " answers nothing (gone?): writes stopped");
                scheduleRetry(System.currentTimeMillis());
                return nextWait(System.currentTimeMillis());
            }
            CoolerLogic.settle(c, s, gen);
            for (Prop p : Prop.values()) {
                if (gen.status(p) == CoolerLogic.PStatus.UNCONFIRMED) {
                    once("unconfirmed-" + g + "-" + p, p.sdkName + " unconfirmed after " + CoolerLogic.MAX_WRITES_PER_GEN + " writes (desired "
                            + p.show(CoolerLogic.target(c, p, s)) + ", last read " + p.show(gen.lastRead(p)) + "); not retried until the config"
                            + " changes. Note: " + CoolerLogic.MSG_LAG);
                } else if (gen.status(p) == CoolerLogic.PStatus.USER_CHANGED) {
                    once("userchanged-" + g + "-" + p, p.sdkName + " reads " + p.show(gen.lastRead(p)) + " after our write: changed by someone"
                            + " else, not written again until the config changes");
                }
            }
            CoolerLogic.Plan plan = CoolerLogic.plan(c, s, gen);
            lastNotes = joinNotes(plan.notes);
            for (String n : plan.notes) {
                once("note-" + g + "-" + n, n);
            }
            for (String w : plan.warnings) {
                if (logged.add("warn-" + g + "-" + w)) {
                    Ln.w(P + w);
                }
            }
            CoolerLogic.Step st = plan.first();
            if (st == null) {
                break;
            }
            long now = System.currentTimeMillis();
            long wait = limiter.waitMs(st.prop, now);
            if (wait > 0) {
                pendingAt = now + wait;
                if (!deferLogged) {
                    deferLogged = true;
                    Ln.i(P + "rate limit (one write per property per " + (CoolerLogic.PER_PROP_MIN_MS / 1000) + " s, "
                            + CoolerLogic.MAX_WRITES_PER_WINDOW + " per minute): write of " + st + " deferred by " + wait + " ms");
                }
                setStatus(c, (lastNotes.isEmpty() ? "" : lastNotes + "; ") + "write of " + st + " pending (rate limit)");
                return wait;
            }
            // journal first (C2: original and the value about to be written, with the time), then the write
            if (!host.journalWrite(mac, st.prop, s.get(st.prop), st.value, now, backoff)) {
                setStatus(c, "journal could not be written (or the original of " + st.prop.sdkName + " is not readable), " + st
                        + " not written");
                return nextWait(now);
            }
            Boolean ret;
            try {
                ret = write(cl, mac, st.prop, st.value, new Guard() {
                    @Override
                    public boolean blocked() {
                        return host.blocked() || genChanged(g);
                    }
                }, 0);
            } catch (InterruptedException e) {
                throw e;
            } catch (Throwable t) {
                fail("setDeviceProperty " + st, t);
                return nextWait(System.currentTimeMillis());
            }
            if (ret == null) {
                return 0; // guard: stopping, disabled or config changed
            }
            limiter.record(st.prop, System.currentTimeMillis());
            gen.wrote(st.prop);
            deferLogged = false;
            Thread.sleep(CoolerLogic.READBACK_DELAY_MS);
            Integer after = read(cl, mac, st.prop.sdkName, null);
            actual.put(st.prop, after);
            Ln.i(P + "wrote " + st.prop.sdkName + "=" + st.value + " (write " + gen.writes(st.prop) + " of at most "
                    + CoolerLogic.MAX_WRITES_PER_GEN + ", call returned " + ret + ", informational), read back " + st.prop.show(after)
                    + (Integer.valueOf(st.value).equals(after) ? "" : " (not yet matching)"));
        }
        backoff.success();
        if (CoolerLogic.refetchWanted(c, gen)) {
            // S1: smart control was switched (confirmed): fetch the device list once more, then one more apply round for the level
            gen.markRefetched();
            retryAt = System.currentTimeMillis() + CoolerLogic.REFETCH_AFTER_SMART_MS;
            lastNotes = "level waits for a device list fetched after the smart temperature control change (in "
                    + CoolerLogic.REFETCH_AFTER_SMART_MS + " ms)";
        }
        setStatus(c, lastNotes);
        return nextWait(System.currentTimeMillis());
    }

    private boolean genChanged(int g) {
        synchronized (mon) {
            return g != configGen || stopped;
        }
    }

    /** Read the five values; a failing read leaves its value null (and is appended to err). The level is C3-filtered with listLevel. */
    static CoolerLogic.State readStateOnce(CoolerClient cl, String mac, Integer listLevel, StringBuilder err) {
        CoolerLogic.State s = new CoolerLogic.State();
        s.power = read(cl, mac, Prop.POWER.sdkName, err);
        s.smart = read(cl, mac, Prop.SMART.sdkName, err);
        s.levelRaw = read(cl, mac, Prop.LEVEL.sdkName, err);
        s.destroyer = read(cl, mac, CoolerLogic.PROP_DESTROYER, err);
        s.max = read(cl, mac, CoolerLogic.PROP_MAX_LEVEL, err);
        s.level = CoolerLogic.usableLevel(s.levelRaw, listLevel, s.smart);
        return s;
    }

    static Integer read(CoolerClient cl, String mac, String prop, StringBuilder err) {
        try {
            return cl.readProperty(mac, prop);
        } catch (Throwable t) {
            if (err != null) {
                err.append(err.length() > 0 ? "; " : "").append("read ").append(prop).append(": ").append(SystemState.describe(t));
            }
            return null;
        }
    }

    /**
     * The single place where the module writes to the accessory. Holds {@link #WRITE_LOCK}; checks the guard with it held, right before
     * the binder call.
     *
     * @param lockWaitMs 0: wait for the lock (interruptibly); &gt; 0: give up after that many ms
     * @return the call's return value (informational), or null when the guard blocked or the lock was not obtained
     */
    static Boolean write(CoolerClient cl, String mac, Prop p, int value, Guard guard, long lockWaitMs) throws Exception {
        if (lockWaitMs > 0) {
            if (!WRITE_LOCK.tryLock(lockWaitMs, TimeUnit.MILLISECONDS)) {
                return null;
            }
        } else {
            WRITE_LOCK.lockInterruptibly();
        }
        try {
            if (guard != null && guard.blocked()) {
                return null;
            }
            return cl.set(p, mac, value);
        } finally {
            WRITE_LOCK.unlock();
        }
    }

    /** Restore one journal group within this session (key off, or another cooler's group). @return true if nothing is left of it */
    private boolean restoreInSession(CoolerClient cl, String mac, List<CoolerClient.DeviceInfo> devs, String why, final int g)
            throws InterruptedException {
        // restore only a journal owned by this process: re-write it first (nothing removed)
        if (!host.journalRemove(mac, CoolerLogic.props(), backoff)) {
            return false;
        }
        Map<Prop, Entry> group = host.journalSnapshot().coolerGroup(mac);
        if (group.isEmpty()) {
            return true;
        }
        Guard guard = new Guard() {
            @Override
            public boolean blocked() {
                return host.blocked() || genChanged(g); // a config edit meanwhile: re-decide on the next pass
            }
        };
        Outcome o = restoreGroup(cl, mac, group, devs, why, Long.MAX_VALUE, guard, limiter);
        if (!o.done.isEmpty()) {
            host.journalRemove(mac, o.done, backoff);
        }
        if (o.error != null) {
            failMsg(o.error);
        }
        return o.kept.isEmpty();
    }

    // ---- restore (any process) ----

    /** Result of a restore pass of one group. */
    static final class Outcome {
        /** entries finished: restored, read the original already, or dropped without a write */
        final Set<Prop> done = CoolerLogic.props();
        final Set<Prop> kept = CoolerLogic.props();
        String summary = "";
        /** null, or why the pass could not finish */
        String error;
    }

    /**
     * Restore every cooler group of j (Restore.runLocked: stop, CleanUp, stale start, probe --restore) on a thread of its own, bounded by
     * boundMs in total. Stale entries (older than 12 h) are dropped first, without writing and even when the service is not reachable.
     * Never throws.
     *
     * @return the cooler entries still to restore (a journal holding only them; empty if all done)
     */
    static Logic.Journal restoreBounded(final Logic.Journal j, final String why, long boundMs) {
        final Logic.Journal left = new Logic.Journal();
        if (j == null || !j.hasCooler()) {
            return left;
        }
        for (Map.Entry<String, Map<Prop, Entry>> g : j.cooler.entrySet()) {
            for (Map.Entry<Prop, Entry> e : g.getValue().entrySet()) {
                left.putCooler(g.getKey(), e.getKey(), e.getValue());
            }
        }
        for (String s : CoolerLogic.dropStale(left.cooler, System.currentTimeMillis())) {
            Restore.log("cooler restore (" + why + "): entry " + s + " older than 12 h, dropped without writing");
        }
        if (!left.hasCooler()) {
            return left;
        }
        final Logic.Journal work = left.copy();
        final long deadline = System.nanoTime() + TimeUnit.MILLISECONDS.toNanos(boundMs);
        final List<Object[]> results = new ArrayList<>(); // {mac, Outcome}
        final String[] fatal = new String[1];
        final java.util.concurrent.CountDownLatch done = new java.util.concurrent.CountDownLatch(1);
        Thread t = new Thread(new Runnable() {
            @Override
            public void run() {
                boolean held = false;
                try {
                    // hold the write lock for the whole pass: a keeper write already past its guard cannot land between a read here and
                    // the decision taken on it (the keeper's guard blocks every later write: stopping)
                    held = WRITE_LOCK.tryLock(Math.max(1, remainingMs(deadline)), TimeUnit.MILLISECONDS);
                    if (!held) {
                        fatal[0] = "write lock busy (a keeper write is still in its binder call)";
                        return;
                    }
                    IBinder b = CoolerClient.peekBinder();
                    if (b == null) {
                        fatal[0] = CoolerLogic.MSG_UNREACHABLE;
                        return;
                    }
                    CoolerClient cl = new CoolerClient(b);
                    List<CoolerClient.DeviceInfo> devs = cl.connectedDevices(Math.max(1, Math.min(RESTORE_DEVICES_WAIT_MS,
                            remainingMs(deadline))));
                    for (String mac : work.cooler.keySet()) {
                        Outcome o = restoreGroup(cl, mac, work.coolerGroup(mac), devs, why, deadline, null, null);
                        synchronized (results) {
                            results.add(new Object[]{mac, o});
                        }
                    }
                } catch (Throwable e) {
                    fatal[0] = SystemState.describe(e);
                } finally {
                    if (held) {
                        WRITE_LOCK.unlock();
                    }
                    done.countDown();
                }
            }
        }, "redcast-cooler-restore");
        t.setDaemon(true);
        t.start();
        boolean finished;
        try {
            finished = done.await(boundMs, TimeUnit.MILLISECONDS);
        } catch (InterruptedException e) {
            Thread.currentThread().interrupt();
            finished = false;
        }
        synchronized (results) {
            for (Object[] r : results) {
                for (Prop p : ((Outcome) r[1]).done) {
                    left.removeCooler((String) r[0], p);
                }
            }
        }
        if (!finished) {
            Restore.log("cooler restore (" + why + "): not finished within " + boundMs + " ms, what is left stays in the journal: " + left);
        } else if (left.hasCooler()) {
            Restore.log("cooler restore (" + why + "): incomplete" + (fatal[0] != null ? ": " + fatal[0] : "")
                    + ", kept in the journal so that a later pass retries (within 12 h): " + left);
        } else {
            Restore.log("cooler restore (" + why + "): complete");
        }
        return left;
    }

    /**
     * One restore pass of one group (C2 rule: {@link CoolerLogic#restoreDecision}, order {@link CoolerLogic#restoreOrder}), each write
     * followed by a read-back. The cooler must be in the device list fetched immediately before.
     *
     * @param deadlineNanos System.nanoTime() after which nothing new starts; Long.MAX_VALUE = none
     * @param guard         keeper guard for the in-session restore (writes take the lock themselves); null for the restores of stop /
     *                      CleanUp / start (the caller holds {@link #WRITE_LOCK})
     * @param limiter       rate limit (in-session restore only), null = none
     */
    static Outcome restoreGroup(CoolerClient cl, String mac, Map<Prop, Entry> group, List<CoolerClient.DeviceInfo> devs, String why,
            long deadlineNanos, Guard guard, CoolerLogic.RateLimiter limiter) throws InterruptedException {
        Outcome o = new Outcome();
        String m = CoolerLogic.maskMac(mac);
        List<String> parts = new ArrayList<>();
        java.util.Map<Prop, Entry> g = new java.util.EnumMap<>(Prop.class);
        g.putAll(group);
        CoolerClient.DeviceInfo dev = find(devs, mac);
        if (dev == null) {
            o.kept.addAll(g.keySet());
            o.error = "cooler " + m + " not connected" + (devs == null ? " (no device list in time)" : "") + ", " + g.size()
                    + " entr" + (g.size() == 1 ? "y" : "ies") + " kept";
            Restore.log("cooler restore (" + why + ") " + m + ": " + o.error);
            return o;
        }
        StringBuilder err = new StringBuilder();
        long now = System.currentTimeMillis();
        CoolerLogic.State s = readStateOnce(cl, mac, dev.extrasLevel, err);
        for (Prop p : CoolerLogic.restoreOrder(g, s, now)) {
            Entry e = g.get(p);
            if (e == null) {
                continue;
            }
            if (remainingMs(deadlineNanos) <= 0) {
                o.kept.add(p);
                parts.add(p.shortName + ": no time left, kept");
                continue;
            }
            if (limiter != null && limiter.waitMs(p, System.currentTimeMillis()) > 0) {
                o.kept.add(p);
                parts.add(p.shortName + ": deferred by the rate limit, kept");
                continue;
            }
            s = readStateOnce(cl, mac, dev.extrasLevel, err); // fresh values right before the decision
            now = System.currentTimeMillis();
            CoolerLogic.RDecision d = CoolerLogic.restoreDecision(p, g, s, now);
            if (d.action == CoolerLogic.RAction.DONE || d.action == CoolerLogic.RAction.DROP) {
                o.done.add(p);
                g.remove(p);
                parts.add(p.shortName + ": " + d);
                continue;
            }
            if (d.action == CoolerLogic.RAction.KEEP) {
                o.kept.add(p);
                parts.add(p.shortName + ": " + d);
                continue;
            }
            Boolean ret;
            try {
                // guard == null: the caller holds WRITE_LOCK (re-entrant), so the bounded tryLock succeeds at once
                ret = write(cl, mac, p, e.orig, guard, guard == null ? 1 : 0);
            } catch (InterruptedException ie) {
                throw ie;
            } catch (Throwable t) {
                o.kept.add(p);
                o.error = "setDeviceProperty " + p.sdkName + ": " + SystemState.describe(t);
                parts.add(p.shortName + ": write failed, kept");
                continue;
            }
            if (ret == null) {
                o.kept.add(p);
                parts.add(p.shortName + ": " + (guard != null ? "stopping/disabled" : "write lock not held") + ", kept");
                continue;
            }
            if (limiter != null) {
                limiter.record(p, System.currentTimeMillis());
            }
            Thread.sleep(CoolerLogic.READBACK_DELAY_MS);
            Integer after = read(cl, mac, p.sdkName, err);
            boolean ok = Integer.valueOf(e.orig).equals(after);
            if (ok) {
                o.done.add(p);
                g.remove(p);
            } else {
                o.kept.add(p);
            }
            parts.add(p.shortName + ": wrote the original " + e.orig + " (read " + e.ours + ", returned " + ret + "), read back "
                    + p.show(after) + (ok ? "" : ", kept"));
        }
        if (err.length() > 0 && o.error == null) {
            o.error = err.toString();
        }
        o.summary = joinNotes(parts);
        Restore.log("cooler restore (" + why + ") " + m + ": " + o.summary + (o.error != null ? " (" + o.error + ")" : ""));
        return o;
    }

    private static long remainingMs(long deadlineNanos) {
        if (deadlineNanos == Long.MAX_VALUE) {
            return Long.MAX_VALUE;
        }
        return TimeUnit.NANOSECONDS.toMillis(deadlineNanos - System.nanoTime());
    }

    // ---- status / errors ----

    private void once(String key, String msg) {
        if (logged.add(key)) {
            Ln.i(P + msg);
        }
    }

    private void fail(String what, Throwable t) {
        failMsg(what + ": " + SystemState.describe(t));
    }

    private void failMsg(String msg) {
        if (backoff.newError(msg)) {
            Ln.w(P + msg);
        }
        if (backoff.failure(System.currentTimeMillis())) {
            Ln.w(P + Logic.Backoff.MAX_FAILURES + " consecutive failures, pausing for " + (Logic.Backoff.PAUSE_MS / 1000) + " s");
        }
        lastError = msg;
        status = buildStatus(config(), note);
    }

    private CoolerLogic.Config config() {
        synchronized (mon) {
            return config;
        }
    }

    private void setStatus(CoolerLogic.Config c, String n) {
        note = n == null ? "" : n;
        status = buildStatus(c, note);
    }

    private String buildStatus(CoolerLogic.Config c, String n) {
        Logic.Journal j = host.journalSnapshot();
        StringBuilder sb = new StringBuilder();
        sb.append("cooler_reachable=").append(reachable).append('\n');
        sb.append("cooler_device=").append(device).append('\n');
        boolean unconfirmed = false;
        for (Prop p : Prop.values()) {
            Entry e = j.coolerEntry(chosenMac, p);
            CoolerLogic.PStatus ps = gen.status(p);
            unconfirmed |= ps == CoolerLogic.PStatus.UNCONFIRMED;
            sb.append("cooler_").append(p.shortName).append("=desired ").append(c.on ? p.show(c.desired(p)) : "-").append(" actual ")
                    .append(p.show(actual.get(p))).append(" original ").append(e == null ? "-" : String.valueOf(e.orig)).append(" state ")
                    .append(c.on && c.desired(p) != null ? ps.toString().toLowerCase(java.util.Locale.ROOT) : "-").append(" writes ")
                    .append(gen.writes(p));
            if (ps == CoolerLogic.PStatus.UNCONFIRMED) {
                sb.append(" (last read ").append(p.show(gen.lastRead(p))).append(')');
            }
            sb.append('\n');
        }
        if (unconfirmed) {
            sb.append("cooler_unconfirmed_note=").append(CoolerLogic.MSG_LAG).append('\n');
        }
        sb.append("cooler_writes=").append(limiter.total()).append('\n');
        sb.append("cooler_note=").append(n.replace('\n', ' ')).append('\n');
        sb.append("cooler_last_error=").append(lastError.replace('\n', ' ')).append('\n');
        return sb.toString();
    }

    private static String joinNotes(List<String> notes) {
        StringBuilder sb = new StringBuilder();
        for (String s : notes) {
            if (sb.length() > 0) {
                sb.append("; ");
            }
            sb.append(s);
        }
        return sb.toString();
    }

    private static void safeLog(String msg, Throwable t) {
        try {
            Ln.e(P + msg, t);
        } catch (Throwable ignored) {
            // nothing left to do
        }
    }
}
