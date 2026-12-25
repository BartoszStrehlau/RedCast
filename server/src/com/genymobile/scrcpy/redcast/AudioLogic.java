package com.genymobile.scrcpy.redcast;

/**
 * "Only the game's sound": the audio_uid key of redcast.conf.
 * <p>
 * RedCast Play looks up the game's uid on the PC and writes it here. With the key present (and scrcpy started
 * with --audio-source=playback), only that app's sound is captured and sent to the PC; every other sound keeps
 * playing on the phone. Key absent = scrcpy's normal capture.
 * <p>
 * NO android.* imports here: this class can be tested on the PC JVM.
 */
public final class AudioLogic {

    public static final String KEY_AUDIO_UID = "audio_uid";

    /** Android gives installed apps the ids 10000 to 19999, per user (user * 100000 + id). */
    private static final int FIRST_APP_ID = 10000;
    private static final int LAST_APP_ID = 19999;
    private static final int PER_USER = 100000;
    private static final int MAX_USER = 999;

    private AudioLogic() {
        // not instantiable
    }

    /** True for the uid of an installed app (never a system uid such as 0, 1000 or 2000). */
    public static boolean isAppUid(int uid) {
        if (uid < 0 || uid / PER_USER > MAX_USER) {
            return false;
        }
        int appId = uid % PER_USER;
        return appId >= FIRST_APP_ID && appId <= LAST_APP_ID;
    }

    /**
     * The uid of the one app to capture, or -1: no text, key absent, or a value that is not an installed app's uid.
     * The last audio_uid line wins, like the other keys of redcast.conf.
     */
    public static int parseAudioUid(String text) {
        if (text == null) {
            return -1;
        }
        int found = -1;
        for (String raw : text.split("\r\n|\r|\n")) {
            String line = raw.trim();
            if (line.isEmpty() || line.startsWith("#")) {
                continue;
            }
            int eq = line.indexOf('=');
            if (eq <= 0 || !KEY_AUDIO_UID.equals(line.substring(0, eq).trim())) {
                continue;
            }
            String value = line.substring(eq + 1).trim();
            found = -1;
            if (value.matches("[0-9]{5,9}")) {
                int uid = Integer.parseInt(value);
                if (isAppUid(uid)) {
                    found = uid;
                }
            }
        }
        return found;
    }
}
