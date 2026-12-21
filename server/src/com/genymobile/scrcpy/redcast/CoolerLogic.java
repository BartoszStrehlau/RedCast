package com.genymobile.scrcpy.redcast;

import java.util.ArrayDeque;
import java.util.ArrayList;
import java.util.Collections;
import java.util.EnumMap;
import java.util.EnumSet;
import java.util.Iterator;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;

/**
 * Pure logic of the clip-on cooler feature (config keys cooler / cooler_power / cooler_smart / cooler_level): parsing, the per-generation
 * apply decisions, level clamping and readability, rate limiting, the restore decisions and the journal entries. See EXTERNDEVICE.md
 * section 2 for the service rules.
 * <p>
 * NO android.* imports here: this class is unit-tested on the PC JVM.
 */
public final class CoolerLogic {

    public static final String KEY_COOLER = "cooler";
    public static final String KEY_POWER = "cooler_power";
    public static final String KEY_SMART = "cooler_smart";
    public static final String KEY_LEVEL = "cooler_level";

    /** Read-only property names (never written by this module). */
    public static final String PROP_DESTROYER = "destroyerMode";
    public static final String PROP_MAX_LEVEL = "maxCoolingLevel";

    public static final int LEVEL_MIN = 0;
    /** Upper end of the level range (Jacket8ProManagerV2.C0); also the max used when the device's maxCoolingLevel cannot be read. */
    public static final int LEVEL_MAX_DEFAULT = 8;

    /** Wake-up interval of the keeper (peekService only: a call to the activity manager, nothing to the cooler service). */
    public static final long CHECK_INTERVAL_MS = 10000;
    /** Retries of the device list after "no cooler" / "chosen cooler gone" / "restore kept": 30 s, then 2 min, then none until a trigger. */
    public static final long[] LIST_RETRY_MS = {30000, 120000};
    /** Delay between a write and its read-back. */
    public static final long READBACK_DELAY_MS = 300;
    /** At most one write per property per this many ms. */
    public static final long PER_PROP_MIN_MS = 2000;
    /** At most this many accessory writes per {@link #WINDOW_MS} in total. */
    public static final int MAX_WRITES_PER_WINDOW = 10;
    public static final long WINDOW_MS = 60000;
    /** C4: at most this many writes per property per config generation. */
    public static final int MAX_WRITES_PER_GEN = 2;
    /** Journal entries older (or newer, clock jump) than this are dropped without writing. */
    public static final long ENTRY_MAX_AGE_MS = 12L * 60 * 60 * 1000;
    /** Total bound of the cooler part of the restore in the CleanUp process (and at a stale start / probe --restore). */
    public static final long RESTORE_BOUND_MS = 3000;
    /** Total bound of the cooler part of the restore on the server's stop path; what is not done stays in the journal for CleanUp. */
    public static final long STOP_RESTORE_BOUND_MS = 2000;

    public static final String MSG_UNREACHABLE = "cooler service not reachable: start RedCast Play with cooler control on (it asks the cooler app to"
            + " keep its service running), then open any game on the phone screen once";
    /** S1: delay of the one device-list re-fetch after a confirmed smart write (lets the cooler app's state settle). */
    public static final long REFETCH_AFTER_SMART_MS = 1000;
    public static final String MSG_LEVEL_SMART_ON = "level not applied: smart temperature control is on (set cooler_smart=0 to set a fixed level)";
    public static final String MSG_LAG = "on this cooler type power and level read-backs may lag until the cooler sends its own notification,"
            + " and the smart read-back comes from the cooler app's cache";

    private CoolerLogic() {
        // not instantiable
    }

    /** The three writable properties, in apply order. The SDK property name is also the Bundle key. */
    public enum Prop {
        POWER("power", KEY_POWER, "power"),
        SMART("smartTemperatureControl", KEY_SMART, "smart"),
        LEVEL("coolingLevel", KEY_LEVEL, "level");

        /** property name of the SDK (= Bundle key) */
        public final String sdkName;
        /** config key */
        public final String key;
        /** short name (probe --cooler-set, journal, status) */
        public final String shortName;

        Prop(String sdkName, String key, String shortName) {
            this.sdkName = sdkName;
            this.key = key;
            this.shortName = shortName;
        }

        public boolean isInt() {
            return this == LEVEL;
        }

        public String show(Integer v) {
            return v == null ? "-" : String.valueOf(v);
        }

        public static Prop byShortName(String n) {
            for (Prop p : values()) {
                if (p.shortName.equals(n)) {
                    return p;
                }
            }
            return null;
        }
    }

    // ---- config ----

    public static final class Config {
        public static final Config OFF = new Config(false, null, null, null, Collections.<String, String>emptyMap());

        public final boolean on;
        /** 0/1, null = key absent (leave as it is) */
        public final Integer power;
        public final Integer smart;
        /** 0..8, null = key absent */
        public final Integer level;
        public final Map<String, String> warnings;

        public Config(boolean on, Integer power, Integer smart, Integer level, Map<String, String> warnings) {
            this.on = on;
            this.power = power;
            this.smart = smart;
            this.level = level;
            this.warnings = warnings;
        }

        public Integer desired(Prop p) {
            switch (p) {
                case POWER:
                    return power;
                case SMART:
                    return smart;
                default:
                    return level;
            }
        }

        public boolean sameAs(Config o) {
            return o != null && on == o.on && eq(power, o.power) && eq(smart, o.smart) && eq(level, o.level);
        }

        @Override
        public String toString() {
            return KEY_COOLER + "=" + (on ? 1 : 0) + (on ? " " + KEY_POWER + "=" + Prop.POWER.show(power) + " " + KEY_SMART + "=" + Prop.SMART.show(smart)
                    + " " + KEY_LEVEL + "=" + Prop.LEVEL.show(level) : "");
        }
    }

    /** Parse the cooler keys of the config text. Never throws; null text = off. */
    public static Config parseConfig(String text) {
        if (text == null) {
            return Config.OFF;
        }
        boolean on = false;
        Integer power = null;
        Integer smart = null;
        Integer level = null;
        Map<String, String> warnings = new LinkedHashMap<>();
        for (String raw : text.split("\r\n|\r|\n")) {
            String line = raw;
            if (line.length() > 0 && line.charAt(0) == '﻿') {
                line = line.substring(1);
            }
            line = line.trim();
            if (line.isEmpty() || line.startsWith("#")) {
                continue;
            }
            int eq = line.indexOf('=');
            if (eq <= 0) {
                continue;
            }
            String key = line.substring(0, eq).trim();
            String value = line.substring(eq + 1).trim();
            if (KEY_COOLER.equals(key)) {
                on = "1".equals(value);
                warn(warnings, key, Logic.valueWarning(key, value));
            } else if (KEY_POWER.equals(key) || KEY_SMART.equals(key)) {
                Integer v = "1".equals(value) ? Integer.valueOf(1) : "0".equals(value) ? Integer.valueOf(0) : null;
                warn(warnings, key, v == null ? key + "=" + value + " is neither 0 nor 1, ignored (left as it is)" : null);
                if (KEY_POWER.equals(key)) {
                    power = v;
                } else {
                    smart = v;
                }
            } else if (KEY_LEVEL.equals(key)) {
                Integer v = parseLevel(value);
                if (v == null) {
                    warn(warnings, key, key + "=" + value + " is not a number 0.." + LEVEL_MAX_DEFAULT + ", ignored (left as it is)");
                } else if (v > LEVEL_MAX_DEFAULT) {
                    warn(warnings, key, key + "=" + value + " is above " + LEVEL_MAX_DEFAULT + ", clamped to " + LEVEL_MAX_DEFAULT);
                    v = LEVEL_MAX_DEFAULT;
                } else {
                    warn(warnings, key, null);
                }
                level = v;
            }
        }
        return new Config(on, power, smart, level, Collections.unmodifiableMap(warnings));
    }

    private static void warn(Map<String, String> warnings, String key, String w) {
        if (w == null) {
            warnings.remove(key); // a later valid line for the same key wins
        } else {
            warnings.put(key, w);
        }
    }

    /** Decimal digits only (no sign), at most 3 digits; null otherwise. */
    public static Integer parseLevel(String s) {
        if (s == null || s.isEmpty() || s.length() > 3) {
            return null;
        }
        for (int i = 0; i < s.length(); i++) {
            char c = s.charAt(i);
            if (c < '0' || c > '9') {
                return null;
            }
        }
        return Integer.parseInt(s);
    }

    // ---- device state ----

    /** Values read from the device (null = not readable). Booleans as 0/1. */
    public static final class State {
        public Integer power;
        public Integer smart;
        /** coolingLevel as usable for decisions (C3, {@link #usableLevel}); null = unreadable */
        public Integer level;
        /** coolingLevel as read (only for verifying a write and for the status) */
        public Integer levelRaw;
        public Integer destroyer;
        public Integer max;

        public State() {
        }

        /** level and levelRaw both set to level (the level is taken as usable). */
        public State(Integer power, Integer smart, Integer level, Integer destroyer, Integer max) {
            this(power, smart, level, level, destroyer, max);
        }

        public State(Integer power, Integer smart, Integer level, Integer levelRaw, Integer destroyer, Integer max) {
            this.power = power;
            this.smart = smart;
            this.level = level;
            this.levelRaw = levelRaw;
            this.destroyer = destroyer;
            this.max = max;
        }

        /** Usable value (level: C3-filtered). */
        public Integer get(Prop p) {
            switch (p) {
                case POWER:
                    return power;
                case SMART:
                    return smart;
                default:
                    return level;
            }
        }

        /** Value as read (level: unfiltered), for verifying a write. */
        public Integer raw(Prop p) {
            return p == Prop.LEVEL ? levelRaw : get(p);
        }

        @Override
        public String toString() {
            return "power=" + Prop.POWER.show(power) + " smart=" + Prop.SMART.show(smart) + " level=" + Prop.LEVEL.show(levelRaw)
                    + (level == null && levelRaw != null ? "(unusable)" : "") + " destroyer=" + Prop.POWER.show(destroyer) + " max="
                    + Prop.LEVEL.show(max);
        }
    }

    /**
     * C3: a coolingLevel read is usable only when smart control reads off AND it agrees with the coolingLevel of the device-list extras
     * fetched for this pass. Otherwise it is unreadable (with smart control on the level is not used for anything).
     */
    public static Integer usableLevel(Integer read, Integer listLevel, Integer smart) {
        if (smart == null || smart != 0) {
            return null;
        }
        return read != null && read.equals(listLevel) ? read : null;
    }

    /** Upper bound of the level: the device's maxCoolingLevel, or {@link #LEVEL_MAX_DEFAULT} if unreadable (or negative). */
    public static int levelMax(Integer deviceMax) {
        return deviceMax == null || deviceMax < 0 ? LEVEL_MAX_DEFAULT : deviceMax;
    }

    public static int clampLevel(int level, Integer deviceMax) {
        int hi = levelMax(deviceMax);
        if (level < LEVEL_MIN) {
            return LEVEL_MIN;
        }
        return level > hi ? hi : level;
    }

    /** Desired value of p for this device (level clamped), null if the key is absent. */
    public static Integer target(Config want, Prop p, State cur) {
        Integer d = want.desired(p);
        if (d == null || p != Prop.LEVEL) {
            return d;
        }
        return clampLevel(d, cur == null ? null : cur.max);
    }

    // ---- one config generation (C2: no re-assert, C4: bounded retry) ----

    public enum PStatus {
        /** not settled yet in this generation */
        PENDING,
        /** read equal to the desired value before any write: nothing written */
        EQUAL,
        /** written, read-back matched */
        CONFIRMED,
        /** written {@link #MAX_WRITES_PER_GEN} times, read-back never matched: no further write until the config changes */
        UNCONFIRMED,
        /** after our write it reads neither our value nor the value before it: changed by someone else, no further write */
        USER_CHANGED
    }

    /** Per-property progress of one config generation. A settled property is never written again in that generation. */
    public static final class Gen {
        private final Map<Prop, Integer> writes = new EnumMap<>(Prop.class);
        private final Map<Prop, PStatus> status = new EnumMap<>(Prop.class);
        private final Map<Prop, Integer> lastRead = new EnumMap<>(Prop.class);
        /** value read (unfiltered) before the first write of this generation */
        private final Map<Prop, Integer> before = new EnumMap<>(Prop.class);
        /** S1: a smart write happened; the level needs a device list fetched after it */
        private boolean needList;
        /** S1: the one re-fetch of this generation was scheduled */
        private boolean refetched;

        public int writes(Prop p) {
            Integer w = writes.get(p);
            return w == null ? 0 : w;
        }

        public void wrote(Prop p) {
            writes.put(p, writes(p) + 1);
            if (p == Prop.SMART) {
                needList = true;
            }
        }

        /** A device list was fetched (after any smart write so far). */
        public void listFetched() {
            needList = false;
        }

        public boolean needList() {
            return needList;
        }

        public void markRefetched() {
            refetched = true;
        }

        public boolean refetched() {
            return refetched;
        }

        public PStatus status(Prop p) {
            PStatus s = status.get(p);
            return s == null ? PStatus.PENDING : s;
        }

        public boolean settled(Prop p) {
            return status(p) != PStatus.PENDING;
        }

        public Integer lastRead(Prop p) {
            return lastRead.get(p);
        }

        void set(Prop p, PStatus s) {
            status.put(p, s);
        }
    }

    /**
     * Update the generation from fresh reads: before any write a property already at its desired value is EQUAL; after a write a matching
     * read (as read, level unfiltered) makes it CONFIRMED; after {@link #MAX_WRITES_PER_GEN} writes without a match it is UNCONFIRMED.
     */
    public static void settle(Config want, State cur, Gen g) {
        if (want == null || !want.on || cur == null) {
            return;
        }
        for (Prop p : Prop.values()) {
            Integer t = target(want, p, cur);
            if (t == null || g.settled(p)) {
                continue;
            }
            int w = g.writes(p);
            Integer v = w == 0 ? cur.get(p) : cur.raw(p);
            g.lastRead.put(p, cur.raw(p));
            if (w == 0) {
                g.before.put(p, cur.raw(p));
                if (t.equals(v)) {
                    g.set(p, PStatus.EQUAL);
                }
            } else if (t.equals(v)) {
                g.set(p, PStatus.CONFIRMED);
            } else if (v != null && g.before.get(p) != null && !v.equals(g.before.get(p))) {
                g.set(p, PStatus.USER_CHANGED); // neither ours nor the value before: someone changed it, no second write
            } else if (w >= MAX_WRITES_PER_GEN) {
                g.set(p, PStatus.UNCONFIRMED);
            }
        }
    }

    /**
     * S1: after a confirmed smart write the level waits for a device list fetched after it; the keeper re-fetches it once per generation
     * (then one more apply round, still bounded by the per-generation write cap).
     */
    public static boolean refetchWanted(Config want, Gen g) {
        return want != null && want.on && want.level != null && !g.settled(Prop.LEVEL) && g.needList() && !g.refetched()
                && g.status(Prop.SMART) == PStatus.CONFIRMED;
    }

    /** One write. */
    public static final class Step {
        public final Prop prop;
        public final int value;

        public Step(Prop prop, int value) {
            this.prop = prop;
            this.value = value;
        }

        @Override
        public String toString() {
            return prop.shortName + "=" + value;
        }
    }

    /** The next write (at most one), plus notes (refusals, unreadable values) and warnings (clamping). */
    public static final class Plan {
        public final List<Step> writes = new ArrayList<>();
        public final List<String> notes = new ArrayList<>();
        public final List<String> warnings = new ArrayList<>();

        public Step first() {
            return writes.isEmpty() ? null : writes.get(0);
        }

        @Override
        public String toString() {
            return writes + (notes.isEmpty() ? "" : " " + notes);
        }
    }

    public static Plan plan(Config want, State cur) {
        Gen g = new Gen();
        settle(want, cur, g);
        return plan(want, cur, g);
    }

    /**
     * The next write in apply order power, smartTemperatureControl, coolingLevel; call {@link #settle} first. Only keys present, only
     * properties not settled in this generation. A first write needs a readable current value (it becomes the journaled original); a retry
     * (after a write whose read-back did not match) does not. C5: while power is or is about to be off (cooler_power=0, or power reads off
     * or unreadable) smart control and level are not written. Smart control is never changed while destroyer mode reads on or unreadable
     * (the service refuses smart=on then, so smart=off could not be undone). The level is written only while smart control and destroyer
     * mode read off, clamped to 0..maxCoolingLevel. Never plans destroyerMode.
     */
    public static Plan plan(Config want, State cur, Gen g) {
        Plan p = new Plan();
        if (want == null || !want.on || cur == null) {
            return p;
        }
        // power
        Integer tp = want.power;
        if (tp != null && !g.settled(Prop.POWER)) {
            if (g.writes(Prop.POWER) == 0 && cur.power == null) {
                p.notes.add("power not applied: current value not readable");
            } else {
                p.writes.add(new Step(Prop.POWER, tp));
                return p;
            }
        }
        boolean powerOff = Integer.valueOf(0).equals(want.power) || !Integer.valueOf(1).equals(cur.power);
        String offWhy = Integer.valueOf(0).equals(want.power) ? "cooler_power=0" : cur.power == null ? "power not readable" : "power is off";
        // smart temperature control
        Integer ts = want.smart;
        if (ts != null && !g.settled(Prop.SMART)) {
            if (powerOff) {
                p.notes.add("smart temperature control not applied: " + offWhy);
            } else if (!Integer.valueOf(0).equals(cur.destroyer)) {
                p.notes.add("smart temperature control not changed: destroyer mode is " + (cur.destroyer == null ? "not readable" : "on")
                        + " (this module never changes it)");
            } else if (g.writes(Prop.SMART) == 0 && cur.smart == null) {
                p.notes.add("smart temperature control not applied: current value not readable");
            } else {
                p.writes.add(new Step(Prop.SMART, ts));
                return p;
            }
        }
        // cooling level
        if (want.level != null && !g.settled(Prop.LEVEL)) {
            int target = clampLevel(want.level, cur.max);
            if (target != want.level) {
                p.warnings.add("level " + want.level + " clamped to " + target + " (maxCoolingLevel " + (cur.max == null ? "unreadable, using "
                        + LEVEL_MAX_DEFAULT : String.valueOf(cur.max)) + ")");
            }
            if (powerOff) {
                p.notes.add("level not applied: " + offWhy);
            } else if (cur.smart == null) {
                p.notes.add("level not applied: smart temperature control state not readable");
            } else if (cur.smart != 0) {
                p.notes.add(MSG_LEVEL_SMART_ON);
            } else if (cur.destroyer == null || cur.destroyer != 0) {
                p.notes.add("level not applied: destroyer mode is " + (cur.destroyer == null ? "not readable" : "on")
                        + " (this module never changes it)");
            } else if (Integer.valueOf(0).equals(cur.max)) {
                p.notes.add("level not applied: maxCoolingLevel reads 0");
            } else if (g.writes(Prop.LEVEL) == 0 && g.needList()) {
                p.notes.add("level waits for a device list fetched after the smart temperature control change");
            } else if (g.writes(Prop.LEVEL) == 0 && cur.level == null) {
                p.notes.add("level not applied: current level not readable (does not agree with the device list)");
            } else {
                p.writes.add(new Step(Prop.LEVEL, target));
            }
        }
        return p;
    }

    // ---- rate limit ----

    /** At most one write per property per {@link #PER_PROP_MIN_MS} and {@link #MAX_WRITES_PER_WINDOW} writes per {@link #WINDOW_MS}. */
    public static final class RateLimiter {
        private final Map<Prop, Long> last = new EnumMap<>(Prop.class);
        private final ArrayDeque<Long> window = new ArrayDeque<>();
        private int total;

        /** @return 0 if a write of p may happen now, else the ms until it may */
        public synchronized long waitMs(Prop p, long now) {
            while (!window.isEmpty() && now - window.peekFirst() >= WINDOW_MS) {
                window.pollFirst();
            }
            long w = 0;
            Long l = last.get(p);
            if (l != null && now - l < PER_PROP_MIN_MS) {
                w = PER_PROP_MIN_MS - (now - l);
            }
            if (window.size() >= MAX_WRITES_PER_WINDOW) {
                w = Math.max(w, WINDOW_MS - (now - window.peekFirst()));
            }
            return w;
        }

        public synchronized void record(Prop p, long now) {
            last.put(p, now);
            window.addLast(now);
            total++;
        }

        public synchronized int total() {
            return total;
        }
    }

    // ---- C1: when the device list (code 4) is fetched; C6: which cooler ----

    /**
     * The keeper fetches the device list only when a binder is first obtained or a new binder object appears, when the cooler config keys
     * changed since the last list, or when a scheduled retry is due. Never otherwise.
     *
     * @param retryAt 0 = no retry scheduled
     */
    public static boolean listDue(boolean newBinder, int listGen, int configGen, long retryAt, long now) {
        return newBinder || listGen != configGen || (retryAt > 0 && now >= retryAt);
    }

    /**
     * C6: the session's cooler. Once chosen it is kept (never switched, also when it disappears). Otherwise a journaled cooler that is
     * connected (journal order), else the first connected one; null if none is connected.
     */
    public static String chooseMac(String chosen, java.util.Collection<String> journalMacs, List<String> connected) {
        if (chosen != null) {
            return chosen;
        }
        if (connected == null) {
            return null;
        }
        List<String> conn = new ArrayList<>();
        for (String c : connected) {
            String m = normMac(c);
            if (m != null) {
                conn.add(m);
            }
        }
        if (journalMacs != null) {
            for (String j : journalMacs) {
                String m = normMac(j);
                if (m != null && conn.contains(m)) {
                    return m;
                }
            }
        }
        return conn.isEmpty() ? null : conn.get(0);
    }

    /**
     * S3: whether a device-list fetch that found no usable cooler schedules the 30 s / 2 min retries. Only when the service gave no answer
     * in time; an empty list, or a list without the chosen cooler, is an answer: the list is fetched again only after a config edit or when
     * a new binder appears.
     */
    public static boolean listRetryWanted(boolean answered) {
        return !answered;
    }

    /** Device-list retry delay after the n-th (0-based) retry was scheduled; -1 = no more retries until a trigger. */
    public static long listRetryDelay(int n) {
        return n >= 0 && n < LIST_RETRY_MS.length ? LIST_RETRY_MS[n] : -1;
    }

    // ---- journal entries ----

    /** One journaled property: the value before this module's first write, the value it wrote last, and when (wall clock ms). */
    public static final class Entry {
        public final int orig;
        public final int ours;
        public final long ts;

        public Entry(int orig, int ours, long ts) {
            this.orig = orig;
            this.ours = ours;
            this.ts = ts;
        }

        @Override
        public boolean equals(Object o) {
            if (!(o instanceof Entry)) {
                return false;
            }
            Entry e = (Entry) o;
            return orig == e.orig && ours == e.ours && ts == e.ts;
        }

        @Override
        public int hashCode() {
            return (orig * 31 + ours) * 31 + (int) (ts ^ (ts >>> 32));
        }

        @Override
        public String toString() {
            return orig + "->" + ours;
        }
    }

    /** Entry older than {@link #ENTRY_MAX_AGE_MS} (or that far in the future: clock change). */
    public static boolean stale(Entry e, long now) {
        return Math.abs(now - e.ts) > ENTRY_MAX_AGE_MS;
    }

    public static final String J_KEY = "cooler";

    /** Journal line value "MAC,short name,orig,ours,ts". */
    public static String formatEntry(String mac, Prop p, Entry e) {
        return mac + "," + p.shortName + "," + e.orig + "," + e.ours + "," + e.ts;
    }

    /** Parsed journal line; null if invalid. */
    public static final class EntryLine {
        public final String mac;
        public final Prop prop;
        public final Entry entry;

        EntryLine(String mac, Prop prop, Entry entry) {
            this.mac = mac;
            this.prop = prop;
            this.entry = entry;
        }
    }

    public static EntryLine parseEntry(String value) {
        if (value == null) {
            return null;
        }
        String[] f = value.split(",", -1);
        if (f.length != 5) {
            return null;
        }
        String mac = normMac(f[0]);
        Prop p = Prop.byShortName(f[1]);
        if (mac == null || p == null) {
            return null;
        }
        Integer o = parseOrig(p, f[2]);
        Integer u = parseOrig(p, f[3]);
        long ts;
        try {
            ts = Long.parseLong(f[4]);
        } catch (NumberFormatException e) {
            return null;
        }
        if (o == null || u == null || ts <= 0) {
            return null;
        }
        return new EntryLine(mac, p, new Entry(o, u, ts));
    }

    /** Bluetooth MAC "AA:BB:CC:DD:EE:FF" (hex, either case). */
    public static boolean validMac(String m) {
        if (m == null || m.length() != 17) {
            return false;
        }
        for (int i = 0; i < 17; i++) {
            char c = m.charAt(i);
            if (i % 3 == 2) {
                if (c != ':') {
                    return false;
                }
            } else if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'))) {
                return false;
            }
        }
        return true;
    }

    /** Upper-case MAC, or null if invalid (journal groups are keyed by it). */
    public static String normMac(String m) {
        return validMac(m) ? m.toUpperCase(java.util.Locale.ROOT) : null;
    }

    /** MAC masked to the last two bytes: "**:**:**:**:EE:FF". */
    public static String maskMac(String m) {
        if (m == null) {
            return "null";
        }
        if (!validMac(m)) {
            return "<invalid>";
        }
        return "**:**:**:**:" + m.substring(12).toUpperCase(java.util.Locale.ROOT);
    }

    /** A journaled value: booleans 0/1, level 0..{@value #LEVEL_MAX_DEFAULT}. */
    public static boolean validOrig(Prop p, int v) {
        return p.isInt() ? v >= LEVEL_MIN && v <= LEVEL_MAX_DEFAULT : v == 0 || v == 1;
    }

    public static Integer parseOrig(Prop p, String s) {
        Integer v = parseLevel(s);
        return v != null && validOrig(p, v) ? v : null;
    }

    /** Remove the stale entries (and then empty groups) from the groups; returns the removed ones as "mac prop" strings. */
    public static List<String> dropStale(Map<String, Map<Prop, Entry>> groups, long now) {
        List<String> out = new ArrayList<>();
        for (Iterator<Map.Entry<String, Map<Prop, Entry>>> gi = groups.entrySet().iterator(); gi.hasNext(); ) {
            Map.Entry<String, Map<Prop, Entry>> g = gi.next();
            for (Iterator<Map.Entry<Prop, Entry>> ei = g.getValue().entrySet().iterator(); ei.hasNext(); ) {
                Map.Entry<Prop, Entry> e = ei.next();
                if (stale(e.getValue(), now)) {
                    out.add(maskMac(g.getKey()) + " " + e.getKey().shortName);
                    ei.remove();
                }
            }
            if (g.getValue().isEmpty()) {
                gi.remove();
            }
        }
        return out;
    }

    // ---- restore (C2, C5) ----

    public enum RAction {
        /** write the original back */
        WRITE,
        /** reads the original already: entry done */
        DONE,
        /** entry dropped without a write: changed by someone else, stale, or level left to smart control */
        DROP,
        /** cannot be decided or done now: keep the entry */
        KEEP
    }

    public static final class RDecision {
        public final RAction action;
        public final String reason;

        RDecision(RAction action, String reason) {
            this.action = action;
            this.reason = reason;
        }

        @Override
        public String toString() {
            return action + (reason == null ? "" : " (" + reason + ")");
        }
    }

    /** The entry's property currently reads the value this module wrote, so restoring it would not overwrite someone else's change. */
    private static boolean holdsOurs(Entry e, Integer now) {
        return now != null && now == e.ours && e.ours != e.orig;
    }

    /** The group holds a (fresh) smart entry that still reads our value, i.e. that is to be written back. */
    static boolean smartPending(Map<Prop, Entry> group, State cur, long now) {
        Entry s = group == null ? null : group.get(Prop.SMART);
        return s != null && !stale(s, now) && holdsOurs(s, cur.smart);
    }

    /** Smart control value after the restore: the smart original if that entry will be written back, else as it reads now. */
    static Integer finalSmart(Map<Prop, Entry> group, State cur, long now) {
        Entry s = group == null ? null : group.get(Prop.SMART);
        if (s != null && !stale(s, now) && holdsOurs(s, cur.smart)) {
            return s.orig;
        }
        return cur.smart;
    }

    /**
     * Restore decision for one entry (C2), given fresh reads (level C3-filtered). The rule:
     * <ol>
     * <li>stale entry (older than 12 h, or from another boot, which the caller drops before) -&gt; DROP, no write</li>
     * <li>current value not readable -&gt; KEEP (decided by a later pass, until the entry is stale)</li>
     * <li>reads the original -&gt; DONE</li>
     * <li>reads anything other than the value we wrote -&gt; DROP: the user (or the cooler app) changed it after us; this also covers a write
     * whose read-back was never confirmed and that does not read our value now: we cannot confirm it holds our value, so it is left
     * alone</li>
     * <li>reads our value -&gt; WRITE the original, if the preconditions hold (else KEEP): smart and level only while power reads on (C5);
     * smart back on only while destroyer mode reads off; level only while smart control and destroyer mode read off, and only if smart
     * control ends up off (if it ends up on the level entry is DROPped: smart control sets the level)</li>
     * </ol>
     */
    public static RDecision restoreDecision(Prop p, Map<Prop, Entry> group, State cur, long now) {
        Entry e = group == null ? null : group.get(p);
        if (e == null) {
            return new RDecision(RAction.DONE, "no entry");
        }
        if (stale(e, now)) {
            return new RDecision(RAction.DROP, "older than 12 h, dropped without writing");
        }
        if (cur == null) {
            return new RDecision(RAction.KEEP, "device values not readable");
        }
        if (p == Prop.LEVEL) {
            Integer fs = finalSmart(group, cur, now);
            if (fs == null) {
                return new RDecision(RAction.KEEP, "smart temperature control state not readable");
            }
            if (fs != 0) {
                if (smartPending(group, cur, now)) {
                    // S2: the smart entry is not restored yet (it may stay so): keep the level until it is
                    return new RDecision(RAction.KEEP, "smart temperature control restore still pending");
                }
                return new RDecision(RAction.DROP, "smart temperature control ends up on, the level is left to it");
            }
        }
        Integer v = cur.get(p);
        if (v == null) {
            return new RDecision(RAction.KEEP, p.shortName + " not readable" + (p == Prop.LEVEL ? " (does not agree with the device list)" : ""));
        }
        if (v == e.orig) {
            return new RDecision(RAction.DONE, "reads the original " + e.orig);
        }
        if (v != e.ours) {
            return new RDecision(RAction.DROP, "reads " + v + ", not the " + e.ours + " we wrote: changed by someone else, left as it is");
        }
        if (p != Prop.POWER && !Integer.valueOf(1).equals(cur.power)) {
            return new RDecision(RAction.KEEP, "power is " + (cur.power == null ? "not readable" : "off"));
        }
        if (p == Prop.SMART && e.orig == 1 && !Integer.valueOf(0).equals(cur.destroyer)) {
            return new RDecision(RAction.KEEP, "destroyer mode " + (cur.destroyer == null ? "not readable" : "is on")
                    + ", smart temperature control cannot be switched back on");
        }
        if (p == Prop.LEVEL) {
            if (!Integer.valueOf(0).equals(cur.smart)) {
                return new RDecision(RAction.KEEP, "smart temperature control still on");
            }
            if (!Integer.valueOf(0).equals(cur.destroyer)) {
                return new RDecision(RAction.KEEP, "destroyer mode " + (cur.destroyer == null ? "not readable" : "is on"));
            }
            if (Integer.valueOf(0).equals(cur.max)) {
                return new RDecision(RAction.KEEP, "maxCoolingLevel reads 0");
            }
            if (e.orig > levelMax(cur.max)) {
                return new RDecision(RAction.DROP, "original " + e.orig + " is above maxCoolingLevel " + levelMax(cur.max) + ", no write");
            }
        }
        return new RDecision(RAction.WRITE, null);
    }

    /**
     * Restore order (C5): power first when it must come back on, else last; level after smart control while smart control reads on (it must
     * go off before a level can be written), else level before smart control (reverse apply order).
     */
    public static List<Prop> restoreOrder(Map<Prop, Entry> group, State cur, long now) {
        List<Prop> order = new ArrayList<>();
        Entry pe = group == null ? null : group.get(Prop.POWER);
        boolean powerFirst = pe != null && pe.orig == 1 && cur != null && restoreDecision(Prop.POWER, group, cur, now).action == RAction.WRITE;
        if (powerFirst) {
            order.add(Prop.POWER);
        }
        // smart before level while smart reads on (it must go off first) and when smart goes back on (then the level is left to it)
        Entry se = group == null ? null : group.get(Prop.SMART);
        boolean smartFirst = cur != null && (Integer.valueOf(1).equals(cur.smart) || (se != null && se.orig == 1 && smartPending(group, cur, now)));
        order.add(smartFirst ? Prop.SMART : Prop.LEVEL);
        order.add(smartFirst ? Prop.LEVEL : Prop.SMART);
        if (!powerFirst) {
            order.add(Prop.POWER);
        }
        return order;
    }

    // ---- status file of a running server (probe --cooler-set) ----

    /** pid of a running session with cooler=1 according to its status text ("pid=" and "cooler=1" lines, not stopped), else -1. */
    public static int statusCoolerPid(String status) {
        if (status == null) {
            return -1;
        }
        int pid = -1;
        boolean cooler = false;
        boolean stopped = false;
        for (String raw : status.split("\r\n|\r|\n")) {
            String l = raw.trim();
            if (l.startsWith("pid=")) {
                try {
                    pid = Integer.parseInt(l.substring(4).trim());
                } catch (NumberFormatException e) {
                    pid = -1;
                }
            } else if (l.equals("cooler=1") || l.startsWith("cooler=1 ")) {
                cooler = true;
            } else if (l.equals("state=stopped") || l.equals("state=idle")) {
                stopped = true;
            }
        }
        return cooler && !stopped && pid > 0 ? pid : -1;
    }

    // ---- probe --cooler-set ----

    public static final class SetRequest {
        public final Prop prop;
        public final int value;

        SetRequest(Prop prop, int value) {
            this.prop = prop;
            this.value = value;
        }

        @Override
        public String toString() {
            return prop.shortName + "=" + value;
        }
    }

    public static final String SET_USAGE = "--cooler-set power=1|0, --cooler-set smart=1|0 or --cooler-set level=0.." + LEVEL_MAX_DEFAULT;

    /** "power=1", "smart=0", "level=4": one property per run. Null if invalid. */
    public static SetRequest parseSet(String s) {
        if (s == null) {
            return null;
        }
        int eq = s.indexOf('=');
        if (eq <= 0) {
            return null;
        }
        Prop p = Prop.byShortName(s.substring(0, eq));
        if (p == null) {
            return null;
        }
        Integer n = parseLevel(s.substring(eq + 1));
        if (n == null || !validOrig(p, n)) {
            return null;
        }
        return new SetRequest(p, n);
    }

    public static Set<Prop> props() {
        return EnumSet.noneOf(Prop.class);
    }

    private static boolean eq(Integer a, Integer b) {
        return a == null ? b == null : a.equals(b);
    }
}
