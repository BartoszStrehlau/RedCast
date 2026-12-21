package com.genymobile.scrcpy.redcast;

import java.util.Collection;
import java.util.Collections;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;

/**
 * Pure logic of the performance-mode feature (perf=1): config keys, choice of the game on scrcpy's display, the edits of the phone's
 * per-game lists, the decide-what-to-do step, the restore rules and the journal part.
 * <p>
 * Route (PERFMODE.md section 5.1, PROVEN 2026-11-29): with the game on the virtual display, global {@code app_mirror_status=1} and
 * {@code app_mirror_list=<pkg>/<activity>} make system_server apply the game's stored mode. Those two keys are the phone's own wired-cast
 * state: a real cast must never be overwritten.
 * <p>
 * Limits (redcast-1e.2): override modes (eco/balance/rise) only for a package that already has a NubiaperformanceMode entry; Diablo is
 * not supported yet (perf_mode=diablo runs as game, db_game_chicken_value is never written). After a phone reboot during a session with
 * an override mode, the game's changed entry stays in NubiaperformanceMode until the next RedCast session starts: its stale-journal
 * restore puts it back ({@link #REBOOT_NOTE}, also in the status file).
 * <p>
 * NO android.* imports here: this class is unit-tested on the PC JVM.
 */
public final class PerfLogic {

    public static final String KEY_PERF = "perf";
    public static final String KEY_PERF_MODE = "perf_mode";

    /** Global settings keys. */
    public static final String S_STATUS = "app_mirror_status";
    public static final String S_LIST = "app_mirror_list";
    public static final String S_NMODE = "NubiaperformanceMode";
    public static final String S_CHICKEN = "db_game_chicken_value";
    public static final String S_VALUE = "performance_mode_value";
    public static final String S_PKG = "performance_mode_package";

    /**
     * Keys that show a RedMagic cast of the phone's own besides app_mirror_status / app_mirror_list (F1). Any non-zero value: a cast is
     * active, the cast keys are not ours. app_mirror_status alone is not enough: a mirror-mode cast keeps it 0, and DisplayMirrorCtrl writes
     * it (and app_mirror_list) only on change, so a cast started while we hold the keys may rewrite neither.
     * <ul>
     * <li>{@code app_mirror_displayid}: local id of the single mirror display, 0 = none (DisplayMirrorCtrl.noteMirrorDisplayChange :1068;
     * PERFMODE.md: we never write it)</li>
     * <li>{@code app_mirror_entering}: 1 while a cast is being entered (DisplayMirrorCtrl.noteEnterMirror :1079)</li>
     * <li>{@code gamebox_mirror_displayid}: display id of the game-box mirror, 0 = off (DisplayMirrorCtrl.noteGameBoxStatusChange :2092)</li>
     * <li>{@code nubia_systemui_wifidisplay_status}: 1 while the wireless (touping) cast runs (cn.nubia.touping, GameAppCtrl:99)</li>
     * </ul>
     */
    public static final String[] CAST_KEYS = {"app_mirror_displayid", "app_mirror_entering", "gamebox_mirror_displayid",
            "nubia_systemui_wifidisplay_status"};

    /** Note for the status file (F4). */
    public static final String REBOOT_NOTE = "after a phone reboot during a session with an override perf_mode, the game's changed entry stays in "
            + S_NMODE + " until the next RedCast session starts (its stale-journal restore puts it back)";

    /**
     * The first cast key (of {@link #CAST_KEYS}, in order) whose value is not zero, or null if none: values[i] belongs to CAST_KEYS[i].
     */
    public static String castKeyActive(String[] values) {
        if (values == null) {
            return null;
        }
        for (int i = 0; i < CAST_KEYS.length && i < values.length; i++) {
            if (!isZero(values[i])) {
                return CAST_KEYS[i] + "=" + values[i];
            }
        }
        return null;
    }

    /** The value written to app_mirror_status. */
    public static final String STATUS_ON = "1";
    /** Restore value of app_mirror_status when the key was absent. */
    public static final String STATUS_OFF = "0";

    /** One check about every 2 s. */
    public static final long CHECK_MS = 2000;
    /** After a real cast was seen: app_mirror_status must read 0 on this many consecutive checks before the feature takes the keys again. */
    public static final int QUIET_CHECKS = 2;

    /**
     * Journal values of the lists may be longer than the plain keys' values (whole per-game lists, about 25 chars per game). Eight such
     * values stay well below the 64 KiB read limit of the journal ({@link Logic#readText}).
     */
    public static final int MAX_LONG_VALUE_LEN = 4096;

    /** android.app.WindowConfiguration.ACTIVITY_TYPE_HOME / ACTIVITY_TYPE_RECENTS */
    public static final int ACTIVITY_TYPE_HOME = 2;
    public static final int ACTIVITY_TYPE_RECENTS = 3;

    private PerfLogic() {
        // not instantiable
    }

    // ---- config ----

    /** perf_mode values. GAME = use the game's own stored mode, change nothing in the stored lists. */
    public enum Mode {
        GAME("game", '-'), ECO("eco", '1'), BALANCE("balance", '2'), RISE("rise", '3'), DIABLO("diablo", '-');

        public final String key;
        /** X digit of NubiaperformanceMode written for this mode, '-' = none */
        public final char x;

        Mode(String key, char x) {
            this.key = key;
            this.x = x;
        }

        public boolean override() {
            return this != GAME;
        }

        public static Mode of(String s) {
            if (s == null) {
                return null;
            }
            for (Mode m : values()) {
                if (m.key.equals(s)) {
                    return m;
                }
            }
            return null;
        }
    }

    public static final class Config {
        public static final Config OFF = new Config(false, Mode.GAME, Collections.<String, String>emptyMap());

        public final boolean on;
        public final Mode mode;
        public final Map<String, String> warnings;

        public Config(boolean on, Mode mode, Map<String, String> warnings) {
            this.on = on;
            this.mode = mode;
            this.warnings = warnings;
        }

        public boolean sameAs(Config o) {
            return o != null && on == o.on && mode == o.mode;
        }

        @Override
        public String toString() {
            return KEY_PERF + "=" + (on ? 1 : 0) + " " + KEY_PERF_MODE + "=" + mode.key;
        }
    }

    /** Warning key of perf_mode=diablo (logged once per session, separate from the bad-value warning). */
    public static final String WARN_DIABLO = "perf_mode.diablo";

    /** Parse the perf keys of the config text (same line rules as {@link Logic#parse}). Never throws; null = off. */
    public static Config parseConfig(String text) {
        if (text == null) {
            return Config.OFF;
        }
        boolean on = false;
        Mode mode = Mode.GAME;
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
            if (KEY_PERF.equals(key)) {
                on = Logic.isOn(value);
                String w = Logic.valueWarning(key, value);
                if (w == null) {
                    warnings.remove(key);
                } else {
                    warnings.put(key, w);
                }
            } else if (KEY_PERF_MODE.equals(key)) {
                Mode m = Mode.of(value);
                if (m == Mode.DIABLO) {
                    // F5: not supported yet; the list functions stay for later but are unreachable from the config
                    mode = Mode.GAME;
                    warnings.remove(key);
                    warnings.put(WARN_DIABLO, "diablo mode is not supported yet: perf_mode=diablo treated as game");
                } else if (m == null) {
                    mode = Mode.GAME;
                    warnings.remove(WARN_DIABLO);
                    warnings.put(key, key + "=" + value + " is not one of game|eco|balance|rise, treated as game (stored lists left alone)");
                } else {
                    mode = m;
                    warnings.remove(key);
                    warnings.remove(WARN_DIABLO);
                }
            }
        }
        return new Config(on, mode, Collections.unmodifiableMap(warnings));
    }

    // ---- the game on the display ----

    /** One root task on scrcpy's display, top-most first (filled from ActivityTaskManager on the phone). */
    public static final class TaskRec {
        public final String pkg;
        public final String activity;
        /** null = unknown */
        public final Boolean visible;
        /** WindowConfiguration activity type, -1 = unknown */
        public final int activityType;

        public TaskRec(String pkg, String activity, Boolean visible, int activityType) {
            this.pkg = pkg;
            this.activity = activity;
            this.visible = visible;
            this.activityType = activityType;
        }

        public String component() {
            return pkg + "/" + activity;
        }

        @Override
        public String toString() {
            return component() + (Boolean.FALSE.equals(visible) ? " (hidden)" : "") + " type=" + activityType;
        }
    }

    /** A launcher: HOME/RECENTS activity type, the SecondaryDisplayLauncher, or a component in the HOME / SECONDARY_HOME intent set. */
    public static boolean isLauncher(TaskRec t, Set<String> homeComponents) {
        if (t == null) {
            return true;
        }
        if (t.activityType == ACTIVITY_TYPE_HOME || t.activityType == ACTIVITY_TYPE_RECENTS) {
            return true;
        }
        if (t.activity != null && t.activity.contains("SecondaryDisplayLauncher")) {
            return true;
        }
        return homeComponents != null && homeComponents.contains(t.component());
    }

    /** Package / activity names as they can appear in app_mirror_list (no separators, no spaces). */
    public static boolean validName(String s) {
        if (s == null || s.isEmpty() || s.length() > 200) {
            return false;
        }
        for (int i = 0; i < s.length(); i++) {
            char c = s.charAt(i);
            boolean ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '_' || c == '.' || c == '$';
            if (!ok) {
                return false;
            }
        }
        return true;
    }

    /**
     * The game: the top-most task on the display that is not known to be hidden. A launcher there (or nothing) means no game: the game
     * behind a launcher is not being played.
     */
    public static TaskRec pickGame(List<TaskRec> tasksTopFirst, Set<String> homeComponents) {
        if (tasksTopFirst == null) {
            return null;
        }
        for (TaskRec t : tasksTopFirst) {
            if (t == null || t.pkg == null || t.activity == null || Boolean.FALSE.equals(t.visible)) {
                continue;
            }
            if (isLauncher(t, homeComponents) || !validName(t.pkg) || !validName(t.activity)) {
                return null;
            }
            return t;
        }
        return null;
    }

    /** Value for app_mirror_list (format seen on the phone and in DisplayMirrorCtrl: {@code pkg/activity}). */
    public static String mirrorList(TaskRec game) {
        return game == null ? null : game.component();
    }

    /** app_mirror_status counts as "no cast": absent, empty or 0. */
    public static boolean isZero(String status) {
        return status == null || status.trim().isEmpty() || "0".equals(status.trim());
    }

    // ---- decision ----

    public enum Act {
        /** nothing to do */
        NONE,
        /** a RedMagic cast (not ours) holds the keys: do nothing */
        REAL_CAST,
        /** take the keys: journal originals, then write */
        ACQUIRE,
        /** the game changed: write the new app_mirror_list */
        UPDATE_LIST,
        /** no game any more: restore */
        RELEASE,
        /** someone else changed the keys while they were ours: stop touching them, restore by the C2 rule */
        LOST,
        /** no game / another game seen, but not yet on {@link #SETTLE_CHECKS} consecutive checks: keep everything as it is (F3) */
        HOLD
    }

    /** Consecutive checks with no game, or with the same other game, before a release or a switch (F3). */
    public static final int SETTLE_CHECKS = 2;

    /** Debounce of RELEASE / UPDATE_LIST (F3). */
    public static final class Settle {
        private String candidate;
        private int count;

        /**
         * @param a     the decision of {@link #decide}
         * @param want  the game seen now (null = none)
         * @return a, or {@link Act#HOLD} while a RELEASE / UPDATE_LIST has not been seen on enough consecutive checks
         */
        public Act apply(Act a, String want) {
            if (a != Act.RELEASE && a != Act.UPDATE_LIST) {
                reset();
                return a;
            }
            if (count > 0 && eq(candidate, want)) {
                count++;
            } else {
                candidate = want;
                count = 1;
            }
            if (count >= SETTLE_CHECKS) {
                reset();
                return a;
            }
            return Act.HOLD;
        }

        public void reset() {
            candidate = null;
            count = 0;
        }
    }

    /**
     * What to do on one check.
     *
     * @param owned      the journal holds our app_mirror keys
     * @param ourList    app_mirror_list value we wrote (owned only)
     * @param want       app_mirror_list value for the game on the display now, null = no game
     * @param curStatus  app_mirror_status as read
     * @param curList    app_mirror_list as read
     * @param quietCount consecutive checks with app_mirror_status zero after a real cast was seen (Integer.MAX_VALUE = no cast seen)
     * @param castKey    {@link #castKeyActive} of the other cast keys (null = all zero)
     */
    public static Act decide(boolean owned, String ourList, String want, String curStatus, String curList, int quietCount, String castKey) {
        if (!owned) {
            if (want == null) {
                return Act.NONE;
            }
            if (castKey != null || !isZero(curStatus) || quietCount < QUIET_CHECKS) {
                return Act.REAL_CAST;
            }
            return Act.ACQUIRE;
        }
        if (castKey != null || !STATUS_ON.equals(curStatus) || !eq(curList, ourList)) {
            return Act.LOST;
        }
        if (want == null) {
            return Act.RELEASE;
        }
        return want.equals(ourList) ? Act.NONE : Act.UPDATE_LIST;
    }

    // ---- NubiaperformanceMode: comma-terminated list of pkg+XYZ entries ----

    /** [start, end) of the first entry of pkg (exact package before the first '+'), or null. */
    static int[] findEntry(String s, String pkg) {
        if (s == null || pkg == null || pkg.isEmpty()) {
            return null;
        }
        int start = 0;
        int len = s.length();
        while (start <= len) {
            int end = s.indexOf(',', start);
            if (end < 0) {
                end = len;
            }
            int plus = s.indexOf('+', start);
            if (plus >= 0 && plus < end && s.substring(start, plus).equals(pkg)) {
                return new int[] {start, end};
            }
            if (end >= len) {
                break;
            }
            start = end + 1;
        }
        return null;
    }

    /** The entry of pkg ({@code pkg+XYZ}, as written, possibly malformed after the '+'), or null if none. */
    public static String entryOf(String s, String pkg) {
        int[] r = findEntry(s, pkg);
        return r == null ? null : s.substring(r[0], r[1]);
    }

    /** X of an entry (the first character after the '+'), or 0 if there is none. */
    public static char xOf(String entry) {
        if (entry == null) {
            return 0;
        }
        int plus = entry.indexOf('+');
        return plus >= 0 && plus + 1 < entry.length() ? entry.charAt(plus + 1) : 0;
    }

    /** Append one comma-terminated item to a comma-terminated list (a missing final comma of a malformed list is added first). */
    static String appendItem(String s, String item) {
        String base = s == null ? "" : s;
        if (base.isEmpty() || base.endsWith(",")) {
            return base + item + ",";
        }
        return base + "," + item + ",";
    }

    /** Set the X digit of pkg's entry (Y and Z kept); a missing entry is added as {@code pkg+X00,}; a malformed entry {@code pkg+} gets X00. */
    public static String setX(String s, String pkg, char x) {
        int[] r = findEntry(s, pkg);
        if (r == null) {
            return appendItem(s, pkg + "+" + x + "00");
        }
        String e = s.substring(r[0], r[1]);
        int plus = e.indexOf('+');
        String ne = plus + 1 < e.length() ? e.substring(0, plus + 1) + x + e.substring(plus + 2) : e + x + "00";
        return s.substring(0, r[0]) + ne + s.substring(r[1]);
    }

    /** Replace pkg's entry by the given text (pkg must have an entry). */
    static String replaceEntry(String s, String pkg, String entry) {
        int[] r = findEntry(s, pkg);
        if (r == null) {
            return s;
        }
        return s.substring(0, r[0]) + entry + s.substring(r[1]);
    }

    /** Remove pkg's first entry with its terminating comma (a last entry without one takes the comma before it). */
    public static String removeEntry(String s, String pkg) {
        int[] r = findEntry(s, pkg);
        if (r == null) {
            return s;
        }
        if (r[1] < s.length()) {
            return s.substring(0, r[0]) + s.substring(r[1] + 1);
        }
        return s.substring(0, r[0] > 0 ? r[0] - 1 : 0);
    }

    /**
     * NubiaperformanceMode for an override mode, or null if nothing changes. ECO/BALANCE/RISE set X; DIABLO leaves an existing entry alone
     * and adds {@code pkg+200,} when there is none (what the phone's own Diablo button does, PMC:834-853).
     */
    public static String nmodeApply(String cur, String pkg, Mode mode) {
        if (mode == null || !mode.override()) {
            return null;
        }
        String next;
        if (mode == Mode.DIABLO) {
            if (findEntry(cur, pkg) != null) {
                return null;
            }
            next = setX(cur, pkg, '2');
        } else {
            next = setX(cur, pkg, mode.x);
        }
        return next.equals(cur) ? null : next;
    }

    // ---- db_game_chicken_value: comma-terminated list of packages (exact match) ----

    public static boolean member(String s, String pkg) {
        if (s == null || pkg == null || pkg.isEmpty()) {
            return false;
        }
        for (String t : s.split(",", -1)) {
            if (t.equals(pkg)) {
                return true;
            }
        }
        return false;
    }

    public static String addMember(String s, String pkg) {
        return member(s, pkg) ? s : appendItem(s, pkg);
    }

    /** Remove every exact occurrence of pkg with its comma (a last item without one takes the comma before it). */
    public static String removeMember(String s, String pkg) {
        if (!member(s, pkg)) {
            return s;
        }
        StringBuilder out = new StringBuilder();
        int start = 0;
        int len = s.length();
        while (start <= len) {
            int end = s.indexOf(',', start);
            boolean last = end < 0;
            if (last) {
                end = len;
            }
            String t = s.substring(start, end);
            if (!t.equals(pkg)) {
                out.append(t);
                if (!last) {
                    out.append(',');
                }
            } else if (last && out.length() > 0 && out.charAt(out.length() - 1) == ',' && start > 0) {
                out.setLength(out.length() - 1);
            }
            if (last) {
                break;
            }
            start = end + 1;
        }
        return out.toString();
    }

    /** db_game_chicken_value for an override mode, or null if nothing changes: DIABLO adds pkg, other override modes remove it. */
    public static String chickenApply(String cur, String pkg, Mode mode) {
        if (mode == null || !mode.override()) {
            return null;
        }
        String next = mode == Mode.DIABLO ? addMember(cur, pkg) : removeMember(cur, pkg);
        return eq(next, cur) ? null : next;
    }

    // ---- journal part ----

    /** What this feature changed for one package: X written ('-' none), Diablo membership set ('1'/'0', '-' none). */
    public static final class PkgRec {
        public final char x;
        public final char member;

        public PkgRec(char x, char member) {
            this.x = x;
            this.member = member;
        }

        @Override
        public boolean equals(Object o) {
            return o instanceof PkgRec && ((PkgRec) o).x == x && ((PkgRec) o).member == member;
        }

        @Override
        public int hashCode() {
            return x * 31 + member;
        }

        @Override
        public String toString() {
            return "x:" + x + ",m:" + member;
        }
    }

    /**
     * The perf part of the restore journal. A key group is ours while its "have" flag is set; originals (null = key absent) are recorded
     * before the first write; "ours" is the value last written (null = not written).
     */
    public static final class Part {
        public boolean mirrorHave;
        public String statusOrig;
        public String statusOurs;
        public String listOrig;
        public String listOurs;

        public boolean nmodeHave;
        public String nmodeOrig;
        public String nmodeOurs;

        public boolean chickenHave;
        public String chickenOrig;
        public String chickenOurs;

        public final Map<String, PkgRec> pkgs = new LinkedHashMap<>();

        public boolean isEmpty() {
            return !mirrorHave && !nmodeHave && !chickenHave;
        }

        public boolean listsHave() {
            return nmodeHave || chickenHave;
        }

        public Part copy() {
            Part p = new Part();
            p.mirrorHave = mirrorHave;
            p.statusOrig = statusOrig;
            p.statusOurs = statusOurs;
            p.listOrig = listOrig;
            p.listOurs = listOurs;
            p.nmodeHave = nmodeHave;
            p.nmodeOrig = nmodeOrig;
            p.nmodeOurs = nmodeOurs;
            p.chickenHave = chickenHave;
            p.chickenOrig = chickenOrig;
            p.chickenOurs = chickenOurs;
            p.pkgs.putAll(pkgs);
            return p;
        }

        public void clearMirror() {
            mirrorHave = false;
            statusOrig = statusOurs = listOrig = listOurs = null;
        }

        public void clearLists() {
            nmodeHave = chickenHave = false;
            nmodeOrig = nmodeOurs = chickenOrig = chickenOurs = null;
            pkgs.clear();
        }

        public boolean sameContent(Part o) {
            return o != null && mirrorHave == o.mirrorHave && eq(statusOrig, o.statusOrig) && eq(statusOurs, o.statusOurs)
                    && eq(listOrig, o.listOrig) && eq(listOurs, o.listOurs) && nmodeHave == o.nmodeHave && eq(nmodeOrig, o.nmodeOrig)
                    && eq(nmodeOurs, o.nmodeOurs) && chickenHave == o.chickenHave && eq(chickenOrig, o.chickenOrig)
                    && eq(chickenOurs, o.chickenOurs) && pkgs.equals(o.pkgs);
        }

        /** Union with an OLDER part: the older originals win (recorded before any redcast write), the newer "ours" wins when set. */
        public Part union(Part o) {
            Part p = copy();
            if (o == null) {
                return p;
            }
            if (o.mirrorHave) {
                p.statusOrig = o.statusOrig;
                p.listOrig = o.listOrig;
                if (!p.mirrorHave) {
                    p.statusOurs = o.statusOurs;
                    p.listOurs = o.listOurs;
                }
                p.mirrorHave = true;
            }
            if (o.nmodeHave) {
                p.nmodeOrig = o.nmodeOrig;
                if (!p.nmodeHave || p.nmodeOurs == null) {
                    p.nmodeOurs = o.nmodeOurs;
                }
                p.nmodeHave = true;
            }
            if (o.chickenHave) {
                p.chickenOrig = o.chickenOrig;
                if (!p.chickenHave || p.chickenOurs == null) {
                    p.chickenOurs = o.chickenOurs;
                }
                p.chickenHave = true;
            }
            for (Map.Entry<String, PkgRec> e : o.pkgs.entrySet()) {
                if (!p.pkgs.containsKey(e.getKey())) {
                    p.pkgs.put(e.getKey(), e.getValue());
                }
            }
            return p;
        }

        /** Every value can be written to the journal (single line, bounded, no outer spaces). */
        public boolean storable() {
            return storableLong(statusOrig) && storableLong(statusOurs) && storableLong(listOrig) && storableLong(listOurs)
                    && storableLong(nmodeOrig) && storableLong(nmodeOurs) && storableLong(chickenOrig) && storableLong(chickenOurs);
        }

        void format(StringBuilder sb) {
            if (mirrorHave) {
                sb.append("perf_status_orig=").append(enc(statusOrig)).append('\n');
                sb.append("perf_status_ours=").append(enc(statusOurs)).append('\n');
                sb.append("perf_list_orig=").append(enc(listOrig)).append('\n');
                sb.append("perf_list_ours=").append(enc(listOurs)).append('\n');
            }
            if (nmodeHave) {
                sb.append("perf_nmode_orig=").append(enc(nmodeOrig)).append('\n');
                sb.append("perf_nmode_ours=").append(enc(nmodeOurs)).append('\n');
            }
            if (chickenHave) {
                sb.append("perf_chicken_orig=").append(enc(chickenOrig)).append('\n');
                sb.append("perf_chicken_ours=").append(enc(chickenOurs)).append('\n');
            }
            if (listsHave()) {
                for (Map.Entry<String, PkgRec> e : pkgs.entrySet()) {
                    sb.append("perf_pkg=").append(e.getKey()).append(',').append(e.getValue().x).append(',').append(e.getValue().member)
                            .append('\n');
                }
            }
        }

        /**
         * One journal line; returns false if the key is not a perf key. The "_orig" line sets the group's flag; a malformed value drops
         * the line (and with it the group, if it was the original).
         */
        boolean parseLine(String key, String value) {
            if (!key.startsWith("perf_")) {
                return false;
            }
            if ("perf_pkg".equals(key)) {
                String[] f = value.split(",", -1);
                if (f.length == 3 && validName(f[0]) && f[1].length() == 1 && f[2].length() == 1 && validX(f[1].charAt(0))
                        && "-01".indexOf(f[2].charAt(0)) >= 0) {
                    pkgs.put(f[0], new PkgRec(f[1].charAt(0), f[2].charAt(0)));
                }
                return true;
            }
            Dec d = dec(value);
            if (d == null) {
                return true;
            }
            if ("perf_status_orig".equals(key)) {
                mirrorHave = true;
                statusOrig = d.v;
            } else if ("perf_status_ours".equals(key)) {
                statusOurs = d.v;
            } else if ("perf_list_orig".equals(key)) {
                listOrig = d.v;
            } else if ("perf_list_ours".equals(key)) {
                listOurs = d.v;
            } else if ("perf_nmode_orig".equals(key)) {
                nmodeHave = true;
                nmodeOrig = d.v;
            } else if ("perf_nmode_ours".equals(key)) {
                nmodeOurs = d.v;
            } else if ("perf_chicken_orig".equals(key)) {
                chickenHave = true;
                chickenOrig = d.v;
            } else if ("perf_chicken_ours".equals(key)) {
                chickenOurs = d.v;
            }
            return true;
        }

        @Override
        public String toString() {
            if (isEmpty()) {
                return "-";
            }
            StringBuilder sb = new StringBuilder();
            if (mirrorHave) {
                sb.append("mirror(status ").append(statusOrig).append("->").append(statusOurs).append(", list ").append(q(listOrig)).append("->")
                        .append(q(listOurs)).append(')');
            }
            if (listsHave()) {
                sb.append(sb.length() > 0 ? " " : "").append("lists(").append(nmodeHave ? "nmode" : "").append(chickenHave ? " chicken" : "")
                        .append(' ').append(pkgs).append(')');
            }
            return sb.toString();
        }
    }

    private static String q(String s) {
        return s == null ? "null" : "'" + s + "'";
    }

    static boolean validX(char c) {
        return c == '-' || (c >= '0' && c <= '9');
    }

    public static boolean storableLong(String v) {
        return v == null || (v.length() <= MAX_LONG_VALUE_LEN && v.indexOf('\n') < 0 && v.indexOf('\r') < 0 && v.trim().equals(v));
    }

    static String enc(String v) {
        return v == null ? "null" : "v:" + v;
    }

    private static final class Dec {
        final String v;

        Dec(String v) {
            this.v = v;
        }
    }

    private static Dec dec(String value) {
        if ("null".equals(value)) {
            return new Dec(null);
        }
        if (value.startsWith("v:") && value.length() - 2 <= MAX_LONG_VALUE_LEN) {
            return new Dec(value.substring(2));
        }
        return null;
    }

    /** A part with the cast keys of mirrorSrc and the list entries of listsSrc. */
    public static Part withLists(Part mirrorSrc, Part listsSrc) {
        Part p = listsSrc == null ? new Part() : listsSrc.copy();
        p.clearMirror();
        if (mirrorSrc != null && mirrorSrc.mirrorHave) {
            p.mirrorHave = true;
            p.statusOrig = mirrorSrc.statusOrig;
            p.statusOurs = mirrorSrc.statusOurs;
            p.listOrig = mirrorSrc.listOrig;
            p.listOurs = mirrorSrc.listOurs;
        }
        return p;
    }

    /** After this many take-overs of the cast keys by someone else in one session, the feature stops taking them (no flapping). */
    public static final int MAX_LOST = 3;

    // ---- restore rules ----

    /** Writes of a mirror-key restore, in this order: app_mirror_list, then app_mirror_status (null = leave the key). */
    public static final class MirrorPlan {
        public final String writeList;
        public final String writeStatus;
        /** a real cast (not ours) holds the keys now: nothing written */
        public final boolean foreign;

        MirrorPlan(String writeList, String writeStatus, boolean foreign) {
            this.writeList = writeList;
            this.writeStatus = writeStatus;
            this.foreign = foreign;
        }

        @Override
        public String toString() {
            return "list=" + (writeList == null ? "-" : q(writeList)) + " status=" + (writeStatus == null ? "-" : writeStatus)
                    + (foreign ? " (foreign)" : "");
        }
    }

    /**
     * Restore of app_mirror_list / app_mirror_status (C2 rule: a key is written back only while it still holds the value we wrote).
     * The two keys are a pair: if app_mirror_list holds neither our value nor its original, or app_mirror_status holds a non-zero value
     * that is not ours, a real cast owns them and nothing is written. A list never written by us (still its original) does not block the
     * status restore. Absent originals are written as "" (list, never deleted: PERFMODE.md) and "0" (status).
     */
    public static MirrorPlan mirrorRestore(Part p, String curStatus, String curList, String castKey) {
        if (p == null || !p.mirrorHave) {
            return new MirrorPlan(null, null, false);
        }
        if (castKey != null) {
            return new MirrorPlan(null, null, true); // F1: a cast of the phone's own is active, its keys are not ours
        }
        boolean listMine = p.listOurs != null && p.listOurs.equals(curList);
        boolean listUntouched = norm(curList, "").equals(norm(p.listOrig, ""));
        boolean statusMine = p.statusOurs != null && p.statusOurs.equals(curStatus);
        if (!listMine && !listUntouched) {
            return new MirrorPlan(null, null, true);
        }
        if (!statusMine && !isZero(curStatus) && !eq(curStatus, p.statusOrig)) {
            return new MirrorPlan(null, null, true);
        }
        String wl = null;
        if (listMine) {
            String t = norm(p.listOrig, "");
            wl = t.equals(curList) ? null : t;
        }
        String ws = null;
        if (statusMine) {
            String t = norm(p.statusOrig, STATUS_OFF);
            ws = t.equals(curStatus) ? null : t;
        }
        return new MirrorPlan(wl, ws, false);
    }

    /**
     * Value to write back to NubiaperformanceMode, or null for none. If the whole value is still what we wrote, the original comes back
     * byte for byte (absent original: ""). Otherwise only our packages' entries are edited, each only while its X is still the one we
     * wrote: back to the original X (Y, Z as they are now), back to the original entry text if that had no X, or removed if there was
     * none. Other packages' changes made meanwhile stay.
     */
    public static String nmodeRestore(Part p, String cur) {
        if (p == null || !p.nmodeHave) {
            return null;
        }
        if (p.nmodeOurs != null && p.nmodeOurs.equals(cur)) {
            String t = norm(p.nmodeOrig, "");
            return t.equals(cur) ? null : t;
        }
        if (cur == null) {
            return null; // the key is gone: nothing of ours is left in it
        }
        String s = cur;
        for (Map.Entry<String, PkgRec> e : p.pkgs.entrySet()) {
            char x = e.getValue().x;
            if (x == '-') {
                continue;
            }
            String pkg = e.getKey();
            String ce = entryOf(s, pkg);
            if (ce == null || xOf(ce) != x) {
                continue; // removed or changed by someone else: theirs now
            }
            String oe = entryOf(p.nmodeOrig, pkg);
            if (oe == null) {
                s = removeEntry(s, pkg);
            } else if (xOf(oe) == 0) {
                s = replaceEntry(s, pkg, oe);
            } else {
                s = setX(s, pkg, xOf(oe));
            }
        }
        return s.equals(cur) ? null : s;
    }

    /** Same rule as {@link #nmodeRestore} for db_game_chicken_value: our packages' membership back to the original, while still ours. */
    public static String chickenRestore(Part p, String cur) {
        if (p == null || !p.chickenHave) {
            return null;
        }
        if (p.chickenOurs != null && p.chickenOurs.equals(cur)) {
            String t = norm(p.chickenOrig, "");
            return t.equals(cur) ? null : t;
        }
        String s = cur == null ? "" : cur;
        for (Map.Entry<String, PkgRec> e : p.pkgs.entrySet()) {
            char m = e.getValue().member;
            if (m == '-') {
                continue;
            }
            String pkg = e.getKey();
            boolean now = member(s, pkg);
            if (now != (m == '1')) {
                continue; // changed by someone else
            }
            boolean orig = member(p.chickenOrig, pkg);
            if (orig != now) {
                s = orig ? addMember(s, pkg) : removeMember(s, pkg);
            }
        }
        return s.equals(cur == null ? "" : cur) ? null : s;
    }

    // ---- planning of one override ----

    /** The list edits for one package and mode, with the journal part that must be persisted before the writes. */
    public static final class ListPlan {
        /** new NubiaperformanceMode, null = no write */
        public final String nmode;
        /** new db_game_chicken_value, null = no write */
        public final String chicken;
        /** journal part covering the writes */
        public final Part part;
        /** F2: the package has no entry in NubiaperformanceMode (not known to the phone as a game): nothing planned */
        public final boolean noEntry;

        ListPlan(String nmode, String chicken, Part part, boolean noEntry) {
            this.nmode = nmode;
            this.chicken = chicken;
            this.part = part;
            this.noEntry = noEntry;
        }
    }

    /**
     * The module's plan: override modes only for a package that already has an entry in NubiaperformanceMode (F2), and never a write of
     * db_game_chicken_value (F5: Diablo not supported yet; curChicken is ignored and not journaled).
     */
    public static ListPlan planLists(Part base, String pkg, Mode mode, String curNmode) {
        return planLists(base, pkg, mode, curNmode, null, true, false);
    }

    /**
     * Plan the list edits of an override mode for pkg. The originals of the lists are recorded on the first override of the session (a
     * part that already has them keeps them). A package's record keeps what was changed earlier and adds what changes now.
     *
     * @param requireEntry  plan nothing (noEntry) when pkg has no NubiaperformanceMode entry
     * @param chickenWrites db_game_chicken_value may be edited (Diablo membership)
     */
    static ListPlan planLists(Part base, String pkg, Mode mode, String curNmode, String curChicken, boolean requireEntry, boolean chickenWrites) {
        Part p = base == null ? new Part() : base.copy();
        if (mode == null || !mode.override() || pkg == null) {
            return new ListPlan(null, null, p, false);
        }
        if (requireEntry && findEntry(curNmode, pkg) == null) {
            return new ListPlan(null, null, p, true);
        }
        String nm = nmodeApply(curNmode, pkg, mode);
        String ch = chickenWrites ? chickenApply(curChicken, pkg, mode) : null;
        if (!p.nmodeHave) {
            p.nmodeHave = true;
            p.nmodeOrig = curNmode;
        }
        if (chickenWrites && !p.chickenHave) {
            p.chickenHave = true;
            p.chickenOrig = curChicken;
        }
        PkgRec old = p.pkgs.get(pkg);
        char x = old == null ? '-' : old.x;
        char m = old == null ? '-' : old.member;
        if (nm != null) {
            x = xOf(entryOf(nm, pkg));
            p.nmodeOurs = nm;
        }
        if (ch != null) {
            m = member(ch, pkg) ? '1' : '0';
            p.chickenOurs = ch;
        }
        p.pkgs.put(pkg, new PkgRec(x, m));
        return new ListPlan(nm, ch, p, false);
    }

    // ---- helpers ----

    static String norm(String v, String dflt) {
        return v == null ? dflt : v;
    }

    static boolean eq(String a, String b) {
        return a == null ? b == null : a.equals(b);
    }

    /** Short form of a value for logs. */
    public static String brief(String v) {
        if (v == null) {
            return "null";
        }
        return v.length() <= 80 ? "'" + v + "'" : "'" + v.substring(0, 77) + "...' (" + v.length() + " chars)";
    }

    /** Packages in a collection, for logs. */
    static String names(Collection<String> c) {
        return c == null ? "[]" : c.toString();
    }
}
