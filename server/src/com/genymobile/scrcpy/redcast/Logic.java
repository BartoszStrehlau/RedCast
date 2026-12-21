package com.genymobile.scrcpy.redcast;

import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.FileInputStream;
import java.io.IOException;
import java.io.InputStream;
import java.nio.charset.Charset;
import java.util.ArrayList;
import java.util.Collection;
import java.util.Collections;
import java.util.LinkedHashMap;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;

/**
 * Pure logic of the RedCast module: config parsing, reload rule, back-off, keeper decisions, restore journal, pad selection.
 * <p>
 * NO android.* imports here: this class is unit-tested on the PC JVM.
 */
public final class Logic {

    public static final String KEY_FAN_WHEN_LOCKED = "fan_when_locked";
    public static final String KEY_GAME_SCENE = "game_scene";
    public static final String KEY_PHONE_PADS = "phone_pads";
    public static final String KEY_POLL_MS = "poll_ms";

    public static final int POLL_MIN = 200;
    public static final int POLL_MAX = 5000;
    public static final int POLL_DEFAULT = 500;

    /** Config file larger than this is not read (protects the loop against a wrong file). */
    private static final int MAX_CONFIG_BYTES = 64 * 1024;

    private Logic() {
        // not instantiable
    }

    public static final class Config {
        public static final Config OFF = new Config(false, false, false, POLL_DEFAULT, Collections.<String, String>emptyMap());

        public final boolean fanWhenLocked;
        public final boolean gameScene;
        public final boolean phonePads;
        public final int pollMs;
        /** key -> warning for boolean keys whose value is neither "0" nor "1" (treated as off) */
        public final Map<String, String> warnings;

        public Config(boolean fanWhenLocked, boolean gameScene, int pollMs) {
            this(fanWhenLocked, gameScene, false, pollMs, Collections.<String, String>emptyMap());
        }

        public Config(boolean fanWhenLocked, boolean gameScene, boolean phonePads, int pollMs, Map<String, String> warnings) {
            this.fanWhenLocked = fanWhenLocked;
            this.gameScene = gameScene;
            this.phonePads = phonePads;
            this.pollMs = pollMs;
            this.warnings = warnings;
        }

        public boolean anyKeeper() {
            return fanWhenLocked || gameScene || phonePads;
        }

        public boolean sameAs(Config o) {
            return o != null && fanWhenLocked == o.fanWhenLocked && gameScene == o.gameScene && phonePads == o.phonePads && pollMs == o.pollMs;
        }

        @Override
        public String toString() {
            return KEY_FAN_WHEN_LOCKED + "=" + (fanWhenLocked ? 1 : 0) + " " + KEY_GAME_SCENE + "=" + (gameScene ? 1 : 0) + " " + KEY_PHONE_PADS + "="
                    + (phonePads ? 1 : 0) + " " + KEY_POLL_MS + "=" + pollMs;
        }
    }

    /** Parse the text of the config file. Never throws; null text = all off. */
    public static Config parse(String text) {
        if (text == null) {
            return Config.OFF;
        }
        boolean fan = false;
        boolean scene = false;
        boolean pads = false;
        int poll = POLL_DEFAULT;
        Map<String, String> warnings = new LinkedHashMap<>();
        // handles LF, CRLF and CR
        String[] lines = text.split("\r\n|\r|\n");
        for (String raw : lines) {
            String line = raw;
            if (line.length() > 0 && line.charAt(0) == '﻿') {
                line = line.substring(1); // UTF-8 BOM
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
            if (KEY_FAN_WHEN_LOCKED.equals(key)) {
                fan = isOn(value);
                putWarning(warnings, key, value);
            } else if (KEY_GAME_SCENE.equals(key)) {
                scene = isOn(value);
                putWarning(warnings, key, value);
            } else if (KEY_PHONE_PADS.equals(key)) {
                pads = isOn(value);
                putWarning(warnings, key, value);
            } else if (KEY_POLL_MS.equals(key)) {
                poll = clampPoll(value);
            }
            // unknown keys ignored
        }
        return new Config(fan, scene, pads, poll, Collections.unmodifiableMap(warnings));
    }

    private static void putWarning(Map<String, String> warnings, String key, String value) {
        String w = valueWarning(key, value);
        if (w == null) {
            warnings.remove(key); // a later valid line for the same key wins
        } else {
            warnings.put(key, w);
        }
    }

    /** Warning text for a boolean key whose value is neither "0" nor "1" (it is treated as off), or null if the value is fine. */
    public static String valueWarning(String key, String value) {
        if ("0".equals(value) || "1".equals(value)) {
            return null;
        }
        return key + "=" + value + " is neither 0 nor 1, treated as off";
    }

    /** Only "1" switches a keeper on. */
    public static boolean isOn(String value) {
        return "1".equals(value);
    }

    /** Parse and clamp poll_ms; bad or missing numbers give the default. */
    public static int clampPoll(String value) {
        if (value == null) {
            return POLL_DEFAULT;
        }
        long v;
        try {
            v = Long.parseLong(value.trim());
        } catch (NumberFormatException e) {
            return POLL_DEFAULT;
        }
        if (v < POLL_MIN) {
            return POLL_MIN;
        }
        if (v > POLL_MAX) {
            return POLL_MAX;
        }
        return (int) v;
    }

    /** Read and parse a config file; a missing or unreadable file means all keys off. */
    public static Config readFile(File file) {
        String text = readText(file);
        return text == null ? Config.OFF : parse(text);
    }

    /** Read a small UTF-8 text file, or null if missing/unreadable/too big. */
    public static String readText(File file) {
        if (file == null || !file.isFile() || file.length() > MAX_CONFIG_BYTES) {
            return null;
        }
        InputStream in = null;
        try {
            in = new FileInputStream(file);
            ByteArrayOutputStream out = new ByteArrayOutputStream();
            byte[] buf = new byte[4096];
            int n;
            while ((n = in.read(buf)) != -1) {
                out.write(buf, 0, n);
                if (out.size() > MAX_CONFIG_BYTES) {
                    return null;
                }
            }
            return new String(out.toByteArray(), Charset.forName("UTF-8"));
        } catch (IOException e) {
            return null;
        } finally {
            if (in != null) {
                try {
                    in.close();
                } catch (IOException e) {
                    // ignore
                }
            }
        }
    }

    // ---- config reload rule (S3) ----

    /**
     * Decides when a changed config file is applied. Compares the file TEXT. A changed text is applied only after two identical
     * consecutive reads. An empty/missing/unreadable file while a non-empty text is active is "no change yet" for up to
     * {@link #EMPTY_GRACE_READS} consecutive reads; the next one applies "all off" (empty text).
     */
    public static final class ConfigWatch {
        public static final int EMPTY_GRACE_READS = 3;

        private String active;
        private String candidate;
        private int emptyReads;

        /** @param initialText text applied at start (null = missing/unreadable, treated as empty) */
        public ConfigWatch(String initialText) {
            active = norm(initialText);
        }

        public String active() {
            return active;
        }

        /**
         * Feed one read.
         *
         * @param text file text, null if missing/unreadable
         * @return the text to apply now (possibly "" = all off), or null for "no change"
         */
        public String offer(String text) {
            String t = norm(text);
            if (t.isEmpty() && !active.isEmpty()) {
                candidate = null;
                emptyReads++;
                if (emptyReads <= EMPTY_GRACE_READS) {
                    return null;
                }
                emptyReads = 0;
                active = "";
                return active;
            }
            emptyReads = 0;
            if (t.equals(active)) {
                candidate = null;
                return null;
            }
            if (t.equals(candidate)) {
                candidate = null;
                active = t;
                return active;
            }
            candidate = t;
            return null;
        }

        private static String norm(String s) {
            return s == null ? "" : s;
        }
    }

    // ---- failure back-off (S4) ----

    /** Per-keeper failure back-off and error-log dedupe. */
    public static final class Backoff {
        public static final int MAX_FAILURES = 5;
        public static final long PAUSE_MS = 30000;

        private int failures;
        private long pausedUntil;
        private boolean pauseLogged;
        private String lastError;

        /** May the keeper touch its system API now? */
        public boolean allowed(long now) {
            return now >= pausedUntil;
        }

        /**
         * Record one failure.
         *
         * @return true exactly when a pause starts that must be logged (first pause of a failure streak)
         */
        public boolean failure(long now) {
            failures++;
            if (failures >= MAX_FAILURES) {
                pausedUntil = now + PAUSE_MS;
                if (!pauseLogged) {
                    pauseLogged = true;
                    return true;
                }
            }
            return false;
        }

        public void success() {
            failures = 0;
            pausedUntil = 0;
            pauseLogged = false;
        }

        /** @return true if this error text differs from the last one logged for this keeper (log it), false if it is a repeat */
        public boolean newError(String msg) {
            if (msg == null || msg.equals(lastError)) {
                return false;
            }
            lastError = msg;
            return true;
        }

        public int failures() {
            return failures;
        }

        public boolean paused(long now) {
            return now < pausedUntil;
        }
    }

    // ---- Keeper A: system keyguard_is_showing ----

    /** Value to write for keyguard_is_showing given the current value, or null for "no write". */
    public static String keeperAWrite(String current) {
        return "1".equals(current) ? "0" : null;
    }

    /** Result of the keeper A restore decision. */
    public static final class Restore {
        /** value to write, or null for no write */
        public final String write;
        /** true if the decision used the "not interactive" fallback */
        public final boolean fallback;

        Restore(String write, boolean fallback) {
            this.write = write;
            this.fallback = fallback;
        }
    }

    /**
     * Keeper A restore when the key is switched off or the module stops.
     *
     * @param corrected      the module wrote "0" at least once
     * @param keyguardLocked real keyguard state, null if unknown
     * @param interactive    device interactive, null if unknown (only used when keyguardLocked is null)
     */
    public static Restore keeperARestore(boolean corrected, Boolean keyguardLocked, Boolean interactive) {
        if (!corrected) {
            return new Restore(null, false);
        }
        if (keyguardLocked != null) {
            return new Restore(keyguardLocked ? "1" : null, false);
        }
        // fallback: keyguard state unknown
        return new Restore(Boolean.FALSE.equals(interactive) ? "1" : null, true);
    }

    /**
     * Keeper A re-check after a restore wrote "1" (S2): undo when the phone turned out not to be locked.
     *
     * @param fallback       the restore used the interactive fallback
     * @param keyguardLocked re-queried keyguard state (normal path), null if unknown
     * @param interactive    re-checked interactive state (fallback path), null if unknown
     * @return "0" to write, or null
     */
    public static String keeperARecheck(boolean fallback, Boolean keyguardLocked, Boolean interactive) {
        if (fallback) {
            return Boolean.TRUE.equals(interactive) ? "0" : null;
        }
        return Boolean.FALSE.equals(keyguardLocked) ? "0" : null;
    }

    // ---- Keeper B: global nubia_game_scene ----

    /** Value to write for nubia_game_scene given the current value, or null for "no write". */
    public static String keeperBWrite(String current) {
        return "1".equals(current) ? null : "1";
    }

    /**
     * The "last foreign value" of nubia_game_scene (S5): the value at first use, then updated whenever a read returns something other than
     * "1" (which the module is about to overwrite).
     *
     * @param have    a foreign value is already recorded
     * @param foreign the recorded foreign value (null = key missing)
     * @param current the value just read
     */
    public static String sceneForeign(boolean have, String foreign, String current) {
        if (!have || !"1".equals(current)) {
            return current;
        }
        return foreign;
    }

    /**
     * Value to write back when keeper B ends.
     * <p>
     * A missing original (null: the key did not exist) is restored as "0" (the "no game scene" value): the upstream settings helper has no
     * delete. Returns null when the current value already equals what would be written.
     */
    public static String keeperBRestore(String original, String current) {
        String target = original == null ? "0" : original;
        return target.equals(current) ? null : target;
    }

    // ---- restore journal (M1) ----

    /** Boot id written when /proc/sys/kernel/random/boot_id cannot be read. */
    public static final String BOOT_UNKNOWN = "unknown";
    /** Marker in /proc/&lt;pid&gt;/cmdline of a scrcpy server process. */
    public static final String SERVER_CLASS = "com.genymobile.scrcpy.Server";

    /** Normalise a raw boot id (trimmed; anything empty, too long or with odd characters becomes {@link #BOOT_UNKNOWN}). */
    public static String normBootId(String raw) {
        if (raw == null) {
            return BOOT_UNKNOWN;
        }
        String s = raw.trim();
        if (s.isEmpty() || s.length() > 64) {
            return BOOT_UNKNOWN;
        }
        for (int i = 0; i < s.length(); i++) {
            char c = s.charAt(i);
            boolean ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '-';
            if (!ok) {
                return BOOT_UNKNOWN;
            }
        }
        return s;
    }

    /** True if a /proc/&lt;pid&gt;/cmdline (NUL separators allowed) belongs to a scrcpy server process. */
    public static boolean isServerCmdline(String cmdline) {
        return cmdline != null && cmdline.replace('\0', ' ').contains(SERVER_CLASS);
    }

    // ---- journal ownership (F1) ----

    /** Who asks to restore the journal. */
    public enum Asker {
        /** RedCast.stop() and the module's own key-off paths of the server process */
        STOP,
        /** the upstream CleanUp process after the server died (with the server pid captured at its start) */
        CLEANUP,
        /** RedCast.start() stale-journal check (also Probe --restore) */
        START
    }

    /** What to do with the journal. */
    public enum OwnerAction {
        /** restore everything (lock flag, game scene, pad associations) */
        RESTORE,
        /** restore lock flag and game scene; skip pad removals (journal from another boot: both boot ids known and different) */
        RESTORE_WITHOUT_PADS,
        /** another live scrcpy server owns it: leave it, and this session runs with all features off */
        LEAVE_AND_DISABLE,
        /** not ours to restore: leave it */
        LEAVE
    }

    private static boolean bootKnown(String b) {
        return b != null && !b.isEmpty() && !BOOT_UNKNOWN.equals(b);
    }

    /**
     * Ownership decision for the restore journal. Pure function.
     *
     * @param ownerPid   pid in the journal's owner line, &lt;= 0 if the journal has no owner line (old format)
     * @param ownerBoot  boot id in the owner line, null if none
     * @param myPid      pid of the asking process
     * @param myBoot     current boot id ({@link #BOOT_UNKNOWN} if unreadable)
     * @param ownerAlive /proc/&lt;ownerPid&gt; exists and its cmdline is a scrcpy server (ignored when ownerPid &lt;= 0)
     * @param who        who asks
     * @param serverPid  CLEANUP only: the server pid captured at the start of the CleanUp process; &lt;= 1 if unknown (getppid failed or
     *                   was already 1)
     */
    public static OwnerAction ownerDecision(int ownerPid, String ownerBoot, int myPid, String myBoot, boolean ownerAlive, Asker who,
            int serverPid) {
        boolean hasOwner = ownerPid > 0;
        boolean sameBoot = ownerBoot != null && ownerBoot.equals(myBoot);
        boolean bootDiffers = bootDiffers(ownerBoot, myBoot);
        boolean alive = hasOwner && ownerAlive;

        if (who == Asker.STOP) {
            return hasOwner && ownerPid == myPid && sameBoot ? OwnerAction.RESTORE : OwnerAction.LEAVE;
        }
        if (who == Asker.CLEANUP && serverPid > 1) {
            return hasOwner && ownerPid == serverPid && sameBoot ? OwnerAction.RESTORE : OwnerAction.LEAVE;
        }
        if (who == Asker.START && hasOwner && ownerPid == myPid && sameBoot) {
            return OwnerAction.RESTORE; // our own journal
        }
        // stale rule (START, and CLEANUP with an unknown server pid)
        if (bootDiffers) {
            return OwnerAction.RESTORE_WITHOUT_PADS; // owner died with the earlier boot; associations did not survive it
        }
        if (alive) {
            return who == Asker.START ? OwnerAction.LEAVE_AND_DISABLE : OwnerAction.LEAVE;
        }
        // no owner line, or a boot id unknown on either side: full restore (removing an association that does not exist is a no-op)
        return OwnerAction.RESTORE;
    }

    /** Both boot ids are known and they differ (the only case in which pad removals are skipped, T1). */
    public static boolean bootDiffers(String ownerBoot, String myBoot) {
        return bootKnown(ownerBoot) && bootKnown(myBoot) && !ownerBoot.equals(myBoot);
    }

    // ---- stale pad removal on behalf of a dead session (T2) ----

    /** Display.DEFAULT_DISPLAY */
    public static final int DEFAULT_DISPLAY = 0;

    /**
     * Whether a restore on behalf of a dead session (CLEANUP or START) removes a journaled pad's association. It is kept only when the
     * device is associated with a display that currently EXISTS, is not the default display and is not the display recorded in the
     * journal being restored: then another live session owns the association now. Everything else (device not connected, association
     * unreadable, none, default display, the journal's own display, display gone, display existence unknown, journal without a display
     * line) removes it (safe side).
     *
     * @param assocDisplay   associated display id of the connected device with that descriptor; null if not connected or unreadable
     * @param displayExists  whether that display id currently exists; null if unknown
     * @param journalDisplay display id recorded in the journal being restored, &lt; 0 if none
     */
    public static boolean removeStalePad(Integer assocDisplay, Boolean displayExists, int journalDisplay) {
        if (assocDisplay == null || journalDisplay < 0) {
            return true; // not connected / unreadable, or the journal does not name its own display (T7)
        }
        int a = assocDisplay;
        if (a < 0 || a == DEFAULT_DISPLAY || a == journalDisplay) {
            return true; // none, default, or the dead session's own display (may still be listed for a moment)
        }
        return !Boolean.TRUE.equals(displayExists);
    }

    /** True if id is in ids (null ids: unknown, returns null). */
    public static Boolean displayListed(int[] ids, int id) {
        if (ids == null) {
            return null;
        }
        for (int i : ids) {
            if (i == id) {
                return true;
            }
        }
        return false;
    }

    // ---- re-check of a disabled session (T4) ----

    /** Re-check interval of a session disabled because another live scrcpy server owned the journal. */
    public static final long DISABLED_RECHECK_MS = 5000;

    /**
     * A session disabled because another live scrcpy server owned the journal: may it run the stale-journal handling and enable its features?
     *
     * @param journalExists   the journal file exists
     * @param journalReadable it could be read (ignored when it does not exist)
     * @param startDecision   {@link #ownerDecision} with {@link Asker#START} for the journal read (ignored when it does not exist or is
     *                        unreadable)
     */
    public static boolean reenable(boolean journalExists, boolean journalReadable, OwnerAction startDecision) {
        if (!journalExists) {
            return true;
        }
        if (!journalReadable) {
            return false; // unknown owner: stay off
        }
        return startDecision != null && startDecision != OwnerAction.LEAVE_AND_DISABLE;
    }

    // ---- probe arguments (T5) ----

    /** Parsed probe command line. */
    public static final class ProbeArgs {
        public boolean coolerRead;
        public boolean coolerBind;
        public boolean restore;
        public boolean detachAllPads;
        public boolean force;
        /** --cooler-set: the one property write requested, null if none */
        public CoolerLogic.SetRequest coolerSet;
        /** first unknown argument, null if all are known */
        public String unknown;
    }

    public static final String PROBE_USAGE = "usage: CLASSPATH=/data/local/tmp/scrcpy-server-redcast app_process / com.genymobile.scrcpy.redcast.Probe"
            + " [--cooler-read] [--cooler-bind] [--restore [--force]] [--detach-all-pads [--force]] [--cooler-set power=1|0 | smart=1|0 | level=N]";

    /** Parse the probe arguments. Never throws. */
    public static ProbeArgs parseProbeArgs(String[] args) {
        ProbeArgs p = new ProbeArgs();
        if (args == null) {
            return p;
        }
        for (int i = 0; i < args.length; i++) {
            String s = args[i];
            if ("--cooler-set".equals(s)) {
                // one property per run: a second --cooler-set, a missing or an invalid value is an unknown argument
                CoolerLogic.SetRequest r = i + 1 < args.length ? CoolerLogic.parseSet(args[i + 1]) : null;
                if (r == null || p.coolerSet != null) {
                    if (p.unknown == null) {
                        p.unknown = "--cooler-set " + (i + 1 < args.length ? String.valueOf(args[i + 1]) : "<missing>") + " (one of: "
                                + CoolerLogic.SET_USAGE + ")";
                    }
                } else {
                    p.coolerSet = r;
                }
                i++;
            } else if ("--cooler-read".equals(s)) {
                p.coolerRead = true;
            } else if ("--cooler-bind".equals(s)) {
                p.coolerBind = true;
            } else if ("--restore".equals(s)) {
                p.restore = true;
            } else if ("--detach-all-pads".equals(s)) {
                p.detachAllPads = true;
            } else if ("--force".equals(s)) {
                p.force = true;
            } else if (p.unknown == null) {
                p.unknown = String.valueOf(s);
            }
        }
        return p;
    }

    /** Content of /data/local/tmp/redcast.restore. */
    public static final class Journal {
        public static final int MAX_VALUE_LEN = 256;
        public static final int MAX_DESCRIPTOR_LEN = 128;

        /** owner process (first line "owner=&lt;pid&gt;;&lt;boot id&gt;"); &lt;= 0 = no owner line (old journal) */
        public int ownerPid = -1;
        /** owner's boot id, null = no owner line */
        public String ownerBoot;

        /** keeper A has written keyguard_is_showing=0 at least once and not restored yet */
        public boolean fanCorrected;
        /** keeper B has written nubia_game_scene and must restore sceneValue */
        public boolean sceneHave;
        /** value keeper B restores (null = key was missing, restored as "0") */
        public String sceneValue;
        /** input device descriptors associated with the scrcpy display by phone_pads */
        public final Set<String> pads = new LinkedHashSet<>();
        /** id of the owner session's own virtual display (line "display=&lt;id&gt;"), -1 = none recorded (T7) */
        public int display = -1;

        /**
         * Cooler entries, one group per cooler (upper-case MAC), per property the original, the value written and when (lines
         * "cooler=MAC,prop,orig,ours,ts"). Groups of other coolers (a dead session's) are kept and restored separately (C7).
         */
        public final Map<String, Map<CoolerLogic.Prop, CoolerLogic.Entry>> cooler = new LinkedHashMap<>();

        /** Performance-mode entries (lines "perf_*"), see {@link PerfLogic.Part}. */
        public PerfLogic.Part perf = new PerfLogic.Part();

        public boolean hasPerf() {
            return !perf.isEmpty();
        }

        public boolean hasCooler() {
            for (Map<CoolerLogic.Prop, CoolerLogic.Entry> g : cooler.values()) {
                if (!g.isEmpty()) {
                    return true;
                }
            }
            return false;
        }

        /** Copy of the group of mac (empty if none). */
        public Map<CoolerLogic.Prop, CoolerLogic.Entry> coolerGroup(String mac) {
            Map<CoolerLogic.Prop, CoolerLogic.Entry> g = new java.util.EnumMap<>(CoolerLogic.Prop.class);
            Map<CoolerLogic.Prop, CoolerLogic.Entry> src = mac == null ? null : cooler.get(CoolerLogic.normMac(mac));
            if (src != null) {
                g.putAll(src);
            }
            return g;
        }

        public CoolerLogic.Entry coolerEntry(String mac, CoolerLogic.Prop p) {
            Map<CoolerLogic.Prop, CoolerLogic.Entry> g = mac == null ? null : cooler.get(CoolerLogic.normMac(mac));
            return g == null ? null : g.get(p);
        }

        public void putCooler(String mac, CoolerLogic.Prop p, CoolerLogic.Entry e) {
            String m = CoolerLogic.normMac(mac);
            if (m == null) {
                return;
            }
            Map<CoolerLogic.Prop, CoolerLogic.Entry> g = cooler.get(m);
            if (g == null) {
                g = new java.util.EnumMap<>(CoolerLogic.Prop.class);
                cooler.put(m, g);
            }
            g.put(p, e);
        }

        public void removeCooler(String mac, CoolerLogic.Prop p) {
            String m = CoolerLogic.normMac(mac);
            Map<CoolerLogic.Prop, CoolerLogic.Entry> g = m == null ? null : cooler.get(m);
            if (g != null) {
                g.remove(p);
                if (g.isEmpty()) {
                    cooler.remove(m);
                }
            }
        }

        /** Drop all cooler entries. */
        public void clearCooler() {
            cooler.clear();
        }

        private void copyCoolerInto(Journal j) {
            for (Map.Entry<String, Map<CoolerLogic.Prop, CoolerLogic.Entry>> g : cooler.entrySet()) {
                for (Map.Entry<CoolerLogic.Prop, CoolerLogic.Entry> e : g.getValue().entrySet()) {
                    j.putCooler(g.getKey(), e.getKey(), e.getValue());
                }
            }
        }

        public boolean isEmpty() {
            return !fanCorrected && !sceneHave && pads.isEmpty() && !hasCooler() && !hasPerf();
        }

        public Journal copy() {
            Journal j = new Journal();
            j.ownerPid = ownerPid;
            j.ownerBoot = ownerBoot;
            j.fanCorrected = fanCorrected;
            j.sceneHave = sceneHave;
            j.sceneValue = sceneValue;
            j.pads.addAll(pads);
            j.display = display;
            copyCoolerInto(j);
            j.perf = perf.copy();
            return j;
        }

        public boolean hasOwner() {
            return ownerPid > 0;
        }

        public boolean ownedBy(int pid, String boot) {
            return ownerPid > 0 && ownerPid == pid && ownerBoot != null && ownerBoot.equals(boot);
        }

        /** Same restore entries (the owner is not compared). */
        public boolean sameContent(Journal o) {
            if (o == null || fanCorrected != o.fanCorrected || sceneHave != o.sceneHave || !pads.equals(o.pads) || display != o.display) {
                return false;
            }
            if (!cooler.equals(o.cooler) || !perf.sameContent(o.perf)) {
                return false;
            }
            return !sceneHave || (sceneValue == null ? o.sceneValue == null : sceneValue.equals(o.sceneValue));
        }

        /**
         * Union of this journal's entries with an OLDER journal's (owner of this one kept). The older journal's scene value wins: it was
         * recorded before the older session overwrote the key, so it is the value from before any redcast write.
         */
        public Journal union(Journal o) {
            Journal j = copy();
            if (o == null) {
                return j;
            }
            j.fanCorrected |= o.fanCorrected;
            if (o.sceneHave) {
                j.sceneHave = true;
                j.sceneValue = o.sceneValue;
            }
            j.pads.addAll(o.pads);
            if (j.display < 0) {
                j.display = o.display; // our own display wins
            }
            // cooler (C7): every group of the older journal is kept; for the same cooler and property the older original wins (recorded
            // before any redcast write) while the value written and its time are ours (the newer write)
            for (Map.Entry<String, Map<CoolerLogic.Prop, CoolerLogic.Entry>> g : o.cooler.entrySet()) {
                for (Map.Entry<CoolerLogic.Prop, CoolerLogic.Entry> e : g.getValue().entrySet()) {
                    CoolerLogic.Entry mine = j.coolerEntry(g.getKey(), e.getKey());
                    CoolerLogic.Entry old = e.getValue();
                    j.putCooler(g.getKey(), e.getKey(), mine == null ? old : new CoolerLogic.Entry(old.orig, mine.ours, mine.ts));
                }
            }
            // perf: the older originals win, our values written win (PerfLogic.Part.union)
            j.perf = j.perf.union(o.perf);
            return j;
        }

        public String format() {
            StringBuilder sb = new StringBuilder();
            if (ownerPid > 0) {
                sb.append("owner=").append(ownerPid).append(';').append(ownerBoot == null ? BOOT_UNKNOWN : ownerBoot).append('\n');
            }
            sb.append("# redcast restore journal\n");
            if (fanCorrected) {
                sb.append("fan_corrected=1\n");
            }
            if (sceneHave) {
                sb.append("scene_restore=").append(sceneValue == null ? "null" : "v:" + sceneValue).append('\n');
            }
            if (display >= 0) {
                sb.append("display=").append(display).append('\n');
            }
            for (String p : pads) {
                sb.append("pad=").append(p).append('\n');
            }
            for (Map.Entry<String, Map<CoolerLogic.Prop, CoolerLogic.Entry>> g : cooler.entrySet()) {
                for (Map.Entry<CoolerLogic.Prop, CoolerLogic.Entry> e : g.getValue().entrySet()) {
                    sb.append(CoolerLogic.J_KEY).append('=').append(CoolerLogic.formatEntry(g.getKey(), e.getKey(), e.getValue())).append('\n');
                }
            }
            perf.format(sb);
            return sb.toString();
        }

        @Override
        public String toString() {
            StringBuilder c = new StringBuilder();
            for (Map.Entry<String, Map<CoolerLogic.Prop, CoolerLogic.Entry>> g : cooler.entrySet()) {
                c.append(" cooler=").append(CoolerLogic.maskMac(g.getKey()));
                for (Map.Entry<CoolerLogic.Prop, CoolerLogic.Entry> e : g.getValue().entrySet()) {
                    c.append(' ').append(e.getKey().shortName).append(':').append(e.getValue());
                }
            }
            return "owner=" + (ownerPid > 0 ? ownerPid + ";" + ownerBoot : "none") + " fan_corrected=" + fanCorrected + " scene="
                    + (sceneHave ? String.valueOf(sceneValue) : "-") + " pads=" + pads.size() + " display=" + (display >= 0 ? display : "-") + c
                    + (hasPerf() ? " perf=" + perf : "");
        }

        /** Parse journal text; junk lines are ignored; null text gives an empty journal. Never throws. */
        public static Journal parse(String text) {
            Journal j = new Journal();
            if (text == null) {
                return j;
            }
            for (String raw : text.split("\r\n|\r|\n")) {
                String line = raw.trim();
                if (line.isEmpty() || line.startsWith("#")) {
                    continue;
                }
                int eq = line.indexOf('=');
                if (eq <= 0) {
                    continue;
                }
                String key = line.substring(0, eq);
                String value = line.substring(eq + 1);
                if ("owner".equals(key)) {
                    int semi = value.indexOf(';');
                    if (semi > 0) {
                        try {
                            int pid = Integer.parseInt(value.substring(0, semi));
                            if (pid > 0) {
                                j.ownerPid = pid;
                                j.ownerBoot = normBootId(value.substring(semi + 1));
                            }
                        } catch (NumberFormatException e) {
                            // junk owner line: treated as no owner
                        }
                    }
                } else if ("fan_corrected".equals(key)) {
                    j.fanCorrected = "1".equals(value);
                } else if ("scene_restore".equals(key)) {
                    if ("null".equals(value)) {
                        j.sceneHave = true;
                        j.sceneValue = null;
                    } else if (value.startsWith("v:") && value.length() - 2 <= MAX_VALUE_LEN) {
                        j.sceneHave = true;
                        j.sceneValue = value.substring(2);
                    }
                } else if ("display".equals(key)) {
                    try {
                        int id = Integer.parseInt(value);
                        j.display = id >= 0 ? id : -1;
                    } catch (NumberFormatException e) {
                        // junk display line: treated as none
                    }
                } else if ("pad".equals(key)) {
                    if (validDescriptor(value)) {
                        j.pads.add(value);
                    }
                } else if (j.perf.parseLine(key, value)) {
                    // perf_* line consumed (junk values dropped)
                } else if (CoolerLogic.J_KEY.equals(key)) {
                    CoolerLogic.EntryLine e = CoolerLogic.parseEntry(value);
                    if (e != null) {
                        j.putCooler(e.mac, e.prop, e.entry);
                    }
                }
            }
            return j;
        }

        /** A settings value that can be stored in the journal (no line breaks, bounded). */
        public static boolean storableValue(String v) {
            return v == null || (v.length() <= MAX_VALUE_LEN && v.indexOf('\n') < 0 && v.indexOf('\r') < 0 && v.trim().equals(v));
        }
    }

    /** Input device descriptors are hex hashes; accept a conservative character set only. */
    public static boolean validDescriptor(String d) {
        if (d == null || d.isEmpty() || d.length() > Journal.MAX_DESCRIPTOR_LEN) {
            return false;
        }
        for (int i = 0; i < d.length(); i++) {
            char c = d.charAt(i);
            boolean ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '_' || c == '-' || c == '.' || c == ':';
            if (!ok) {
                return false;
            }
        }
        return true;
    }

    // ---- phone pads (Part 2) ----

    /** android.view.InputDevice.SOURCE_GAMEPAD (class button | 0x400) */
    public static final int SOURCE_GAMEPAD = 0x00000401;
    /** android.view.InputDevice.SOURCE_JOYSTICK (class joystick | 0x01000000) */
    public static final int SOURCE_JOYSTICK = 0x01000010;

    /** Plain record of one input device (filled from android.view.InputDevice on the phone). */
    public static final class PadInfo {
        public final int id;
        public final String name;
        public final int vendor;
        public final int product;
        public final int sources;
        public final boolean external;
        public final boolean virtual;
        public final String descriptor;
        /** InputDevice.getAssociatedDisplayId(): -1 = none, null = could not be read */
        public final Integer assocDisplay;

        public PadInfo(int id, String name, int vendor, int product, int sources, boolean external, boolean virtual, String descriptor) {
            this(id, name, vendor, product, sources, external, virtual, descriptor, null);
        }

        public PadInfo(int id, String name, int vendor, int product, int sources, boolean external, boolean virtual, String descriptor,
                Integer assocDisplay) {
            this.assocDisplay = assocDisplay;
            this.id = id;
            this.name = name;
            this.vendor = vendor;
            this.product = product;
            this.sources = sources;
            this.external = external;
            this.virtual = virtual;
            this.descriptor = descriptor;
        }

        public String shortDescriptor() {
            return shortDesc(descriptor);
        }

        @Override
        public String toString() {
            return "'" + name + "' " + hex4(vendor) + ":" + hex4(product) + " desc=" + shortDescriptor();
        }
    }

    public static String shortDesc(String d) {
        if (d == null) {
            return "null";
        }
        return d.length() <= 8 ? d : d.substring(0, 8);
    }

    public static String hex4(int v) {
        String s = Integer.toHexString(v & 0xFFFF);
        while (s.length() < 4) {
            s = "0" + s;
        }
        return s;
    }

    /** A device is a candidate pad: external (scrcpy's own UHID devices sit on BUS_VIRTUAL, which Android classes as internal), not virtual, gamepad or joystick source, valid descriptor. */
    public static boolean isPhonePad(PadInfo d) {
        if (d == null || !d.external || d.virtual || !validDescriptor(d.descriptor)) {
            return false;
        }
        return (d.sources & SOURCE_GAMEPAD) == SOURCE_GAMEPAD || (d.sources & SOURCE_JOYSTICK) == SOURCE_JOYSTICK;
    }

    /**
     * Probe --detach-all-pads: an external gamepad/joystick whose associated display is not the default display (0) or cannot be read.
     */
    public static boolean rescueDetach(PadInfo d) {
        return isPhonePad(d) && (d.assocDisplay == null || d.assocDisplay != 0);
    }

    /** Devices to attach now: pads not attached yet, one per descriptor, in input order. */
    public static List<PadInfo> padsToAttach(Collection<PadInfo> devices, Set<String> attached) {
        return padsToAttach(devices, attached, -1, null);
    }

    /**
     * A pad already associated with a display that is neither none (-1), the default display (0), nor ours, and that is not in our
     * journal: someone else's association, leave the device alone (F7). Unknown association (null) is not foreign.
     */
    public static boolean foreignAssociation(PadInfo d, int ourDisplay, Set<String> ourJournalPads) {
        if (d == null || d.assocDisplay == null) {
            return false;
        }
        int a = d.assocDisplay;
        if (a == -1 || a == 0 || (ourDisplay >= 0 && a == ourDisplay)) {
            return false;
        }
        return ourJournalPads == null || !ourJournalPads.contains(d.descriptor);
    }

    /**
     * Devices to attach now: pads not attached yet and not associated with someone else's display, one per descriptor, in input order.
     *
     * @param ourDisplay     id of our display, -1 if unknown
     * @param ourJournalPads descriptors in our journal (their association is ours even if it points elsewhere), may be null
     */
    public static List<PadInfo> padsToAttach(Collection<PadInfo> devices, Set<String> attached, int ourDisplay, Set<String> ourJournalPads) {
        List<PadInfo> out = new ArrayList<>();
        Set<String> seen = new LinkedHashSet<>();
        if (devices == null) {
            return out;
        }
        for (PadInfo d : devices) {
            if (!isPhonePad(d)) {
                continue;
            }
            if (attached != null && attached.contains(d.descriptor)) {
                continue;
            }
            if (foreignAssociation(d, ourDisplay, ourJournalPads)) {
                continue;
            }
            if (seen.add(d.descriptor)) {
                out.add(d);
            }
        }
        return out;
    }
}
