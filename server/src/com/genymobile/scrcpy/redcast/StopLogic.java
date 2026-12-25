package com.genymobile.scrcpy.redcast;

import java.util.ArrayList;
import java.util.Arrays;
import java.util.HashSet;
import java.util.List;
import java.util.Set;

/**
 * "Hold Create + Options (View + Menu) for two seconds = Stop", for a controller connected to the phone: the pure parts.
 * <p>
 * NO android.* imports here: this class can be tested on the PC JVM.
 */
public final class StopLogic {

    /** The line RedCast Play acts on (it arrives there through scrcpy's output). */
    public static final String MARKER = "[redcast] stop requested: Create + Options held on a controller";

    public static final int BTN_SELECT = 0x13a;
    public static final int BTN_START = 0x13b;
    public static final long HOLD_MS = 2000;

    private StopLogic() {
        // not instantiable
    }

    /**
     * The /dev/input/eventN nodes of game controllers in the output of {@code getevent -pl} (or {@code -p}): the devices
     * that list both BTN_SELECT and BTN_START. Touchpads, motion sensors, keyboards and the touchscreen do not.
     */
    public static List<String> gamepadNodes(String geteventText) {
        List<String> nodes = new ArrayList<>();
        if (geteventText == null) {
            return nodes;
        }
        String node = null;
        Set<String> tokens = new HashSet<>();
        for (String raw : geteventText.split("\r\n|\r|\n")) {
            String line = raw.trim();
            if (line.startsWith("add device ")) {
                addIfGamepad(nodes, node, tokens);
                tokens.clear();
                int colon = line.indexOf(':');
                String path = colon < 0 ? "" : line.substring(colon + 1).trim();
                node = PadLogic.validNode(path) ? path : null;
                continue;
            }
            if (line.startsWith("name:")) {
                continue; // a device may be named anything
            }
            tokens.addAll(Arrays.asList(line.split("\\s+")));
        }
        addIfGamepad(nodes, node, tokens);
        return nodes;
    }

    private static void addIfGamepad(List<String> nodes, String node, Set<String> tokens) {
        if (node == null || nodes.contains(node)) {
            return;
        }
        boolean select = tokens.contains("BTN_SELECT") || tokens.contains("013a");
        boolean start = tokens.contains("BTN_START") || tokens.contains("013b");
        if (select && start) {
            nodes.add(node);
        }
    }

    /** True when both buttons have been down long enough and the hold was not acted on yet. */
    public static boolean holdComplete(boolean select, boolean start, long bothSinceMs, long nowMs, boolean fired) {
        return select && start && !fired && nowMs - bothSinceMs >= HOLD_MS;
    }
}
