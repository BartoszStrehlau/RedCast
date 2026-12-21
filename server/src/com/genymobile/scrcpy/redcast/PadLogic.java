package com.genymobile.scrcpy.redcast;

import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.charset.Charset;
import java.util.Collections;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;

/**
 * Pure logic of the virtual pad ({@code vpad=1}): config keys, TCP handshake and state packets, merging of app and trigger state, HID
 * report packing (same descriptor and layout as upstream scrcpy's {@code app/src/hid/hid_gamepad.c}), UHID request packing, Linux
 * {@code struct input_event} decoding and the input-device name -> event node parsers.
 * <p>
 * NO android.* imports here: this class is unit-tested on the PC JVM (LogicTest). The wire format is documented in VPAD.md.
 */
public final class PadLogic {

    private PadLogic() {
        // not instantiable
    }

    // ---- config ----

    public static final String KEY_VPAD = "vpad";
    public static final String KEY_TRIGGER_LEFT = "trigger_left";
    public static final String KEY_TRIGGER_RIGHT = "trigger_right";
    public static final String KEY_VPAD_PORT = "vpad_port";
    public static final String KEY_VPAD_TOKEN = "vpad_token";
    public static final String KEY_VPAD_ID = "vpad_id";

    public static final int PORT_DEFAULT = 27186;
    public static final int PORT_MIN = 1024;
    public static final int PORT_MAX = 65535;
    public static final int TOKEN_MIN = 16;
    public static final int TOKEN_MAX = 64;

    /**
     * Default USB-style ids of the pad: 045e:028e, as upstream's --gamepad=uhid (the bus stays virtual). Android picks the key layout by
     * vendor/product; Vendor_045e_Product_028e.kl maps HID Z/Rz to the triggers. With ids that have no layout, the triggers land on
     * AXIS_Z/RZ, which Android treats as centred sticks (a resting trigger reads -1). See VPAD.md "Axis mapping".
     */
    public static final int VENDOR_DEFAULT = 0x045e;
    public static final int PRODUCT_DEFAULT = 0x028e;

    public static final String DEVICE_NAME = "RedCast Pad";

    /** What a shoulder trigger drives. */
    public enum Control {
        LT(0), RT(0), LB(BTN_LB), RB(BTN_RB), A(BTN_A), B(BTN_B), X(BTN_X), Y(BTN_Y), LS(BTN_LS), RS(BTN_RS), START(BTN_START), BACK(BTN_BACK),
        NONE(0);

        /** app-protocol button bit, 0 for LT / RT / NONE */
        public final int bit;

        Control(int bit) {
            this.bit = bit;
        }

        /** Case-insensitive name, or null if unknown. */
        public static Control parse(String s) {
            if (s == null) {
                return null;
            }
            String u = s.trim().toUpperCase(java.util.Locale.ROOT);
            for (Control c : values()) {
                if (c.name().equals(u)) {
                    return c;
                }
            }
            return null;
        }
    }

    /** The vpad keys of redcast.conf. */
    public static final class VpadConfig {
        public static final VpadConfig OFF = new VpadConfig(false, Control.LT, Control.RT, PORT_DEFAULT, null, VENDOR_DEFAULT, PRODUCT_DEFAULT,
                Collections.<String, String>emptyMap());

        public final boolean on;
        public final Control left;
        public final Control right;
        public final int port;
        /** valid token, or null: TCP listener not started */
        public final String token;
        public final int vendor;
        public final int product;
        /** key -> warning text (never contains the token) */
        public final Map<String, String> warnings;

        public VpadConfig(boolean on, Control left, Control right, int port, String token, int vendor, int product, Map<String, String> warnings) {
            this.on = on;
            this.left = left;
            this.right = right;
            this.port = port;
            this.token = token;
            this.vendor = vendor;
            this.product = product;
            this.warnings = warnings;
        }

        public boolean listenerWanted() {
            return on && token != null;
        }

        public boolean sameAs(VpadConfig o) {
            return o != null && on == o.on && left == o.left && right == o.right && port == o.port && eq(token, o.token) && vendor == o.vendor
                    && product == o.product;
        }

        /** Never prints the token itself. */
        @Override
        public String toString() {
            return KEY_VPAD + "=" + (on ? 1 : 0) + " " + KEY_TRIGGER_LEFT + "=" + left + " " + KEY_TRIGGER_RIGHT + "=" + right + " " + KEY_VPAD_PORT
                    + "=" + port + " " + KEY_VPAD_TOKEN + "=" + (token == null ? "none" : "set") + " " + KEY_VPAD_ID + "=" + Logic.hex4(vendor) + ":"
                    + Logic.hex4(product);
        }
    }

    /** Parse the vpad keys from the config text (same line rules as {@link Logic#parse}; a later line wins). Never throws. */
    public static VpadConfig parseVpad(String text) {
        if (text == null) {
            return VpadConfig.OFF;
        }
        boolean on = false;
        Control left = Control.LT;
        Control right = Control.RT;
        int port = PORT_DEFAULT;
        String token = null;
        int vendor = VENDOR_DEFAULT;
        int product = PRODUCT_DEFAULT;
        Map<String, String> w = new LinkedHashMap<>();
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
            if (KEY_VPAD.equals(key)) {
                on = Logic.isOn(value);
                put(w, key, Logic.valueWarning(key, value));
            } else if (KEY_TRIGGER_LEFT.equals(key) || KEY_TRIGGER_RIGHT.equals(key)) {
                Control c = Control.parse(value);
                Control def = KEY_TRIGGER_LEFT.equals(key) ? Control.LT : Control.RT;
                put(w, key, c == null ? key + "=" + value + " is not one of LT RT LB RB A B X Y LS RS START BACK NONE, using " + def : null);
                if (KEY_TRIGGER_LEFT.equals(key)) {
                    left = c == null ? def : c;
                } else {
                    right = c == null ? def : c;
                }
            } else if (KEY_VPAD_PORT.equals(key)) {
                int p = parsePort(value);
                put(w, key, p < 0 ? key + "=" + value + " is not a port " + PORT_MIN + ".." + PORT_MAX + ", using " + PORT_DEFAULT : null);
                port = p < 0 ? PORT_DEFAULT : p;
            } else if (KEY_VPAD_TOKEN.equals(key)) {
                boolean ok = validToken(value);
                // the warning never contains the value
                put(w, key, ok ? null : key + " is malformed (" + TOKEN_MIN + "-" + TOKEN_MAX + " characters A-Z a-z 0-9), pad app listener not started");
                token = ok ? value : null;
            } else if (KEY_VPAD_ID.equals(key)) {
                int[] id = parseId(value);
                put(w, key, id == null ? key + "=" + value + " is not VVVV:PPPP (hex), using " + Logic.hex4(VENDOR_DEFAULT) + ":"
                        + Logic.hex4(PRODUCT_DEFAULT) : null);
                vendor = id == null ? VENDOR_DEFAULT : id[0];
                product = id == null ? PRODUCT_DEFAULT : id[1];
            }
        }
        return new VpadConfig(on, left, right, port, token, vendor, product, Collections.unmodifiableMap(w));
    }

    private static void put(Map<String, String> w, String key, String warning) {
        if (warning == null) {
            w.remove(key);
        } else {
            w.put(key, warning);
        }
    }

    /** Port 1024..65535 in decimal, else -1. */
    public static int parsePort(String s) {
        if (s == null || s.isEmpty() || s.length() > 5) {
            return -1;
        }
        for (int i = 0; i < s.length(); i++) {
            if (s.charAt(i) < '0' || s.charAt(i) > '9') {
                return -1;
            }
        }
        int p = Integer.parseInt(s);
        return p >= PORT_MIN && p <= PORT_MAX ? p : -1;
    }

    /** "VVVV:PPPP" (1-4 hex digits each) -> {vendor, product}, else null. */
    public static int[] parseId(String s) {
        if (s == null) {
            return null;
        }
        int c = s.indexOf(':');
        if (c <= 0 || c != s.lastIndexOf(':')) {
            return null;
        }
        int v = hex(s.substring(0, c));
        int p = hex(s.substring(c + 1));
        return v < 0 || p < 0 ? null : new int[]{v, p};
    }

    private static int hex(String s) {
        if (s.isEmpty() || s.length() > 4) {
            return -1;
        }
        int v = 0;
        for (int i = 0; i < s.length(); i++) {
            int d = Character.digit(s.charAt(i), 16);
            if (d < 0) {
                return -1;
            }
            v = v * 16 + d;
        }
        return v;
    }

    /** 16..64 characters [A-Za-z0-9]. */
    public static boolean validToken(String t) {
        if (t == null || t.length() < TOKEN_MIN || t.length() > TOKEN_MAX) {
            return false;
        }
        for (int i = 0; i < t.length(); i++) {
            char c = t.charAt(i);
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z'))) {
                return false;
            }
        }
        return true;
    }

    // ---- TCP protocol ----

    // Mutual challenge-response (VPAD.md "Handshake"); the token itself never crosses the socket.
    //   server -> client: "RCPAD2 " + serverNonce + "\n"         serverNonce = 32 lowercase hex chars (16 random bytes)
    //   client -> server: clientNonce + " " + mac + "\n"          clientNonce = 32 lowercase hex, mac = HMAC-SHA256(token, "C" + sN + cN)
    //   server -> client: "OK " + mac2 + "\n"                     mac2 = HMAC-SHA256(token, "S" + cN + sN); the client checks it

    public static final String SERVER_HELLO_PREFIX = "RCPAD2 ";
    public static final int NONCE_BYTES = 16;
    public static final int NONCE_HEX = NONCE_BYTES * 2;
    public static final int MAC_HEX = 64;
    /** Max bytes of the client's reply line before its '\n': nonce, space, mac, one optional '\r' (= 98). */
    public static final int HANDSHAKE_MAX = NONCE_HEX + 1 + MAC_HEX + 1;
    /** Whole handshake (hello sent .. reply line complete). */
    public static final long HANDSHAKE_TIMEOUT_MS = 2000;

    private static final Charset ASCII = Charset.forName("US-ASCII");

    public static String hex(byte[] b) {
        char[] d = "0123456789abcdef".toCharArray();
        StringBuilder sb = new StringBuilder(b.length * 2);
        for (byte x : b) {
            sb.append(d[(x >> 4) & 0xF]).append(d[x & 0xF]);
        }
        return sb.toString();
    }

    /** n lowercase hex chars. */
    public static boolean isLowerHex(String s, int n) {
        if (s == null || s.length() != n) {
            return false;
        }
        for (int i = 0; i < n; i++) {
            char c = s.charAt(i);
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) {
                return false;
            }
        }
        return true;
    }

    /** Lowercase hex HMAC-SHA256(key = token as ASCII bytes, msg as ASCII). */
    public static String hmacHex(String token, String msg) {
        try {
            javax.crypto.Mac mac = javax.crypto.Mac.getInstance("HmacSHA256");
            mac.init(new javax.crypto.spec.SecretKeySpec(token.getBytes(ASCII), "HmacSHA256"));
            return hex(mac.doFinal(msg.getBytes(ASCII)));
        } catch (java.security.GeneralSecurityException e) {
            throw new IllegalStateException(e);
        }
    }

    public static byte[] serverHello(String serverNonce) {
        return (SERVER_HELLO_PREFIX + serverNonce + "\n").getBytes(ASCII);
    }

    public static String clientMac(String token, String serverNonce, String clientNonce) {
        return hmacHex(token, "C" + serverNonce + clientNonce);
    }

    public static String serverMac(String token, String clientNonce, String serverNonce) {
        return hmacHex(token, "S" + clientNonce + serverNonce);
    }

    /** The server's final line "OK " + mac2 + "\n". */
    public static byte[] serverOk(String token, String clientNonce, String serverNonce) {
        return ("OK " + serverMac(token, clientNonce, serverNonce) + "\n").getBytes(ASCII);
    }

    /**
     * Check the client's reply line (bytes before the '\n'; one trailing '\r' tolerated).
     *
     * @return the client nonce if the mac is right, else null (the mac is compared in constant time)
     */
    public static String checkClientReply(byte[] line, int len, String token, String serverNonce) {
        if (line == null || !validToken(token) || !isLowerHex(serverNonce, NONCE_HEX) || len < 0 || len > line.length) {
            return null;
        }
        if (len > 0 && line[len - 1] == '\r') {
            len--;
        }
        if (len != NONCE_HEX + 1 + MAC_HEX || line[NONCE_HEX] != ' ') {
            return null;
        }
        String cn = new String(line, 0, NONCE_HEX, ASCII);
        if (!isLowerHex(cn, NONCE_HEX)) {
            return null;
        }
        byte[] expected = clientMac(token, serverNonce, cn).getBytes(ASCII);
        int diff = 0;
        for (int i = 0; i < MAC_HEX; i++) {
            diff |= line[NONCE_HEX + 1 + i] ^ expected[i];
        }
        return diff == 0 ? cn : null;
    }

    /** What a pad app must do with the server's last line (without its '\n'): true only for "OK " + the right mac2. */
    public static boolean clientAcceptsServer(String line, String token, String clientNonce, String serverNonce) {
        if (line == null || !line.startsWith("OK ") || line.length() != 3 + MAC_HEX) {
            return false;
        }
        byte[] got = line.substring(3).getBytes(ASCII);
        byte[] exp = serverMac(token, clientNonce, serverNonce).getBytes(ASCII);
        int diff = 0;
        for (int i = 0; i < MAC_HEX; i++) {
            diff |= got[i] ^ exp[i];
        }
        return diff == 0;
    }

    /** An authenticated client that sent no packet for this long is set to neutral (the connection stays open). */
    public static final long IDLE_TIMEOUT_MS = 500;

    /** True when the app state must go neutral now. */
    public static boolean idleExpired(long lastPacketMs, long nowMs) {
        return nowMs - lastPacketMs >= IDLE_TIMEOUT_MS;
    }

    /** First byte of every state packet. */
    public static final int PACKET_MAGIC = 0xA5;
    /** Fixed size of a state packet. */
    public static final int PACKET_SIZE = 16;

    // app-protocol button bits (u32 LE in the packet); bits 15..31 are reserved and ignored
    public static final int BTN_A = 1;
    public static final int BTN_B = 1 << 1;
    public static final int BTN_X = 1 << 2;
    public static final int BTN_Y = 1 << 3;
    public static final int BTN_LB = 1 << 4;
    public static final int BTN_RB = 1 << 5;
    public static final int BTN_BACK = 1 << 6;
    public static final int BTN_START = 1 << 7;
    public static final int BTN_GUIDE = 1 << 8;
    public static final int BTN_LS = 1 << 9;
    public static final int BTN_RS = 1 << 10;
    public static final int BTN_DPAD_UP = 1 << 11;
    public static final int BTN_DPAD_DOWN = 1 << 12;
    public static final int BTN_DPAD_LEFT = 1 << 13;
    public static final int BTN_DPAD_RIGHT = 1 << 14;
    public static final int BTN_MASK = 0x7FFF;

    /** Pad state (from the app, or merged). Immutable. Sticks s16 (negative = left/up), triggers 0..255. */
    public static final class PadState {
        public static final PadState NEUTRAL = new PadState(0, 0, 0, 0, 0, 0, 0, 0);

        public final int seq;
        public final int buttons;
        public final int lx;
        public final int ly;
        public final int rx;
        public final int ry;
        public final int lt;
        public final int rt;

        public PadState(int seq, int buttons, int lx, int ly, int rx, int ry, int lt, int rt) {
            this.seq = seq & 0xFF;
            this.buttons = buttons & BTN_MASK;
            this.lx = clamp(lx, -32768, 32767);
            this.ly = clamp(ly, -32768, 32767);
            this.rx = clamp(rx, -32768, 32767);
            this.ry = clamp(ry, -32768, 32767);
            this.lt = clamp(lt, 0, 255);
            this.rt = clamp(rt, 0, 255);
        }

        @Override
        public String toString() {
            return "seq=" + seq + " buttons=0x" + Integer.toHexString(buttons) + " l=" + lx + "," + ly + " r=" + rx + "," + ry + " lt=" + lt + " rt="
                    + rt;
        }
    }

    private static int clamp(int v, int lo, int hi) {
        return v < lo ? lo : (v > hi ? hi : v);
    }

    /** Decode one packet at b[off..off+16), or null if the magic byte is wrong (garbage: the connection is closed). */
    public static PadState parsePacket(byte[] b, int off) {
        if (b == null || off < 0 || off + PACKET_SIZE > b.length || (b[off] & 0xFF) != PACKET_MAGIC) {
            return null;
        }
        int seq = b[off + 1] & 0xFF;
        int buttons = (b[off + 2] & 0xFF) | (b[off + 3] & 0xFF) << 8 | (b[off + 4] & 0xFF) << 16 | (b[off + 5] & 0xFF) << 24;
        return new PadState(seq, buttons, s16(b, off + 6), s16(b, off + 8), s16(b, off + 10), s16(b, off + 12), b[off + 14] & 0xFF,
                b[off + 15] & 0xFF);
    }

    private static int s16(byte[] b, int off) {
        return (short) ((b[off] & 0xFF) | (b[off + 1] & 0xFF) << 8);
    }

    /** Encode a packet (the format a pad app sends; used by the tests and as reference for VPAD.md). */
    public static byte[] encodePacket(int seq, int buttons, int lx, int ly, int rx, int ry, int lt, int rt) {
        ByteBuffer bb = ByteBuffer.allocate(PACKET_SIZE).order(ByteOrder.LITTLE_ENDIAN);
        bb.put((byte) PACKET_MAGIC).put((byte) seq).putInt(buttons).putShort((short) lx).putShort((short) ly).putShort((short) rx)
                .putShort((short) ry).put((byte) lt).put((byte) rt);
        return bb.array();
    }

    /** Reassembles fixed-size packets from a TCP byte stream (reads may split or join packets). */
    public static final class PacketBuffer {
        private final byte[] buf = new byte[PACKET_SIZE];
        private int fill;

        /**
         * Feed bytes; every complete packet is appended to out.
         *
         * @return false on garbage (wrong magic byte): the caller closes the connection
         */
        public boolean offer(byte[] data, int off, int len, List<PadState> out) {
            for (int i = 0; i < len; i++) {
                buf[fill++] = data[off + i];
                if (fill == 1 && (buf[0] & 0xFF) != PACKET_MAGIC) {
                    fill = 0;
                    return false;
                }
                if (fill == PACKET_SIZE) {
                    fill = 0;
                    out.add(parsePacket(buf, 0));
                }
            }
            return true;
        }

        /** Bytes of an incomplete packet held. */
        public int pending() {
            return fill;
        }
    }

    // ---- merging ----

    /**
     * State sent to UHID = app state OR trigger state: buttons OR-ed, LT/RT the max of app value and trigger value (a trigger mapped to LT/RT
     * is full = 255 while pressed), sticks from the app.
     */
    public static PadState merge(PadState app, boolean leftDown, Control left, boolean rightDown, Control right) {
        PadState a = app == null ? PadState.NEUTRAL : app;
        int buttons = a.buttons;
        int lt = a.lt;
        int rt = a.rt;
        Control[] cs = {leftDown ? left : null, rightDown ? right : null};
        for (Control c : cs) {
            if (c == null) {
                continue;
            }
            if (c == Control.LT) {
                lt = 255;
            } else if (c == Control.RT) {
                rt = 255;
            } else {
                buttons |= c.bit;
            }
        }
        return new PadState(a.seq, buttons, a.lx, a.ly, a.rx, a.ry, lt, rt);
    }

    // ---- HID report (port of scrcpy 5.0.1 app/src/hid/hid_gamepad.c) ----

    /** Copy of SC_HID_GAMEPAD_REPORT_DESC, hid_gamepad.c lines 39-127 (scrcpy 5.0.1). */
    private static final byte[] REPORT_DESC = bytes(
            0x05, 0x01, // Usage Page (Generic Desktop)
            0x09, 0x05, // Usage (Gamepad)
            0xA1, 0x01, // Collection (Application)
            0xA1, 0x00, // Collection (Physical)
            0x05, 0x01, // Usage Page (Generic Desktop)
            0x09, 0x30, // Usage (X)   Left stick x
            0x09, 0x31, // Usage (Y)   Left stick y
            0x09, 0x33, // Usage (Rx)  Right stick x
            0x09, 0x34, // Usage (Ry)  Right stick y
            0x15, 0x00, // Logical Minimum (0)
            0x27, 0xFF, 0xFF, 0x00, 0x00, // Logical Maximum (65535)
            0x75, 0x10, // Report Size (16)
            0x95, 0x04, // Report Count (4)
            0x81, 0x02, // Input (Data, Variable, Absolute)
            0x05, 0x01, // Usage Page (Generic Desktop)
            0x09, 0x32, // Usage (Z)
            0x09, 0x35, // Usage (Rz)
            0x15, 0x00, // Logical Minimum (0)
            0x26, 0xFF, 0x7F, // Logical Maximum (32767)
            0x75, 0x10, // Report Size (16)
            0x95, 0x02, // Report Count (2)
            0x81, 0x02, // Input (Data, Variable, Absolute): L2, R2
            0x05, 0x09, // Usage Page (Buttons)
            0x19, 0x01, // Usage Minimum (1)
            0x29, 0x10, // Usage Maximum (16)
            0x15, 0x00, // Logical Minimum (0)
            0x25, 0x01, // Logical Maximum (1)
            0x95, 0x10, // Report Count (16)
            0x75, 0x01, // Report Size (1)
            0x81, 0x02, // Input (Data, Variable, Absolute): 16 buttons bits
            0x05, 0x01, // Usage Page (Generic Desktop)
            0x09, 0x39, // Usage (Hat switch)
            0x15, 0x01, // Logical Minimum (1)
            0x25, 0x08, // Logical Maximum (8)
            0x75, 0x04, // Report Size (4)
            0x95, 0x01, // Report Count (1)
            0x81, 0x42, // Input (Data, Variable, Null State): 4-bit value
            0xC0, // End Collection
            0xC0 // End Collection
    );

    /** SC_HID_GAMEPAD_EVENT_SIZE (hid_gamepad.c line 16) */
    public static final int REPORT_SIZE = 15;

    public static byte[] reportDescriptor() {
        return REPORT_DESC.clone();
    }

    private static byte[] bytes(int... v) {
        byte[] b = new byte[v.length];
        for (int i = 0; i < v.length; i++) {
            b[i] = (byte) v[i];
        }
        return b;
    }

    /** AXIS_RESCALE (hid_gamepad.c line 197): [-32768, 32767] -> [0, 65535]. */
    public static int axis16(int v) {
        return (clamp(v, -32768, 32767) + 0x8000) & 0xFFFF;
    }

    /** Trigger 0..255 -> 0..32767 (the HID logical range), rounded: 0 -> 0, 255 -> 32767. */
    public static int trigger16(int v) {
        int c = clamp(v, 0, 255);
        return (c * 32767 + 127) / 255;
    }

    /** App button bits -> the 16 HID button bits, as sc_hid_gamepad_get_button_id (hid_gamepad.c lines 331-368). */
    public static int hidButtons(int app) {
        int h = 0;
        if ((app & BTN_A) != 0) {
            h |= 0x0001; // SOUTH
        }
        if ((app & BTN_B) != 0) {
            h |= 0x0002; // EAST
        }
        if ((app & BTN_X) != 0) {
            h |= 0x0008; // WEST
        }
        if ((app & BTN_Y) != 0) {
            h |= 0x0010; // NORTH
        }
        if ((app & BTN_LB) != 0) {
            h |= 0x0040; // LEFT_SHOULDER
        }
        if ((app & BTN_RB) != 0) {
            h |= 0x0080; // RIGHT_SHOULDER
        }
        if ((app & BTN_BACK) != 0) {
            h |= 0x0400;
        }
        if ((app & BTN_START) != 0) {
            h |= 0x0800;
        }
        if ((app & BTN_GUIDE) != 0) {
            h |= 0x1000;
        }
        if ((app & BTN_LS) != 0) {
            h |= 0x2000;
        }
        if ((app & BTN_RS) != 0) {
            h |= 0x4000;
        }
        return h;
    }

    /** sc_hid_gamepad_get_dpad_value (hid_gamepad.c lines 278-310): 0 = centred, 1 = up, clockwise to 8 = up-left. */
    public static int hat(int app) {
        boolean up = (app & BTN_DPAD_UP) != 0;
        boolean down = (app & BTN_DPAD_DOWN) != 0;
        boolean left = (app & BTN_DPAD_LEFT) != 0;
        boolean right = (app & BTN_DPAD_RIGHT) != 0;
        if (up) {
            return left ? 8 : (right ? 2 : 1);
        }
        if (down) {
            return left ? 6 : (right ? 4 : 5);
        }
        if (left) {
            return 7;
        }
        return right ? 3 : 0;
    }

    /** The 15-byte input report, as sc_hid_gamepad_event_from_slot (hid_gamepad.c lines 312-329). */
    public static byte[] hidReport(PadState s) {
        byte[] d = new byte[REPORT_SIZE];
        put16(d, 0, axis16(s.lx));
        put16(d, 2, axis16(s.ly));
        put16(d, 4, axis16(s.rx));
        put16(d, 6, axis16(s.ry));
        put16(d, 8, trigger16(s.lt));
        put16(d, 10, trigger16(s.rt));
        put16(d, 12, hidButtons(s.buttons));
        d[14] = (byte) hat(s.buttons);
        return d;
    }

    private static void put16(byte[] d, int off, int v) {
        d[off] = (byte) v;
        d[off + 1] = (byte) (v >> 8);
    }

    // ---- UHID requests (struct layout as upstream server UhidManager.buildUhidCreate2Req / buildUhidInput2Req) ----

    public static final int UHID_CREATE2 = 11;
    public static final int UHID_INPUT2 = 12;
    public static final short BUS_VIRTUAL = 0x06;

    /** UHID_CREATE2 request: type, name[128], phys[64], uniq[64], rd_size u16, bus u16, vendor, product, version, country u32, rd_data. */
    public static byte[] uhidCreate2(String name, String phys, int vendor, int product, byte[] desc, ByteOrder order) {
        ByteBuffer buf = ByteBuffer.allocate(280 + desc.length).order(order);
        buf.putInt(UHID_CREATE2);
        byte[] n = name.getBytes(Charset.forName("US-ASCII"));
        buf.put(n, 0, Math.min(n.length, 127));
        if (phys != null) {
            byte[] p = phys.getBytes(Charset.forName("US-ASCII"));
            buf.position(4 + 128);
            buf.put(p, 0, Math.min(p.length, 63));
        }
        buf.position(4 + 256);
        buf.putShort((short) desc.length);
        buf.putShort(BUS_VIRTUAL);
        buf.putInt(vendor);
        buf.putInt(product);
        buf.putInt(0); // version
        buf.putInt(0); // country
        buf.put(desc);
        return buf.array();
    }

    /** UHID_INPUT2 request: type u32, size u16, data. */
    public static byte[] uhidInput2(byte[] data, ByteOrder order) {
        ByteBuffer buf = ByteBuffer.allocate(6 + data.length).order(order);
        buf.putInt(UHID_INPUT2);
        buf.putShort((short) data.length);
        buf.put(data);
        return buf.array();
    }

    // ---- evdev ----

    /** sizeof(struct input_event) for 64-bit userspace: 16 bytes time, u16 type, u16 code, s32 value (little-endian). */
    public static final int INPUT_EVENT_SIZE = 24;
    public static final int EV_KEY = 1;
    public static final int KEY_F7 = 65;
    public static final int KEY_F8 = 66;
    public static final String NAME_LEFT = "nubia_tgk_aw_sar0_ch0";
    public static final String NAME_RIGHT = "nubia_tgk_aw_sar1_ch0";
    /** returned by {@link #keyValue} for an event that is not the wanted key */
    public static final int NOT_THE_KEY = Integer.MIN_VALUE;

    /** Value of the event at b[off..off+24) if it is EV_KEY with the given code (0 up, 1 down, 2 repeat), else {@link #NOT_THE_KEY}. */
    public static int keyValue(byte[] b, int off, int code) {
        if (b == null || off < 0 || off + INPUT_EVENT_SIZE > b.length) {
            return NOT_THE_KEY;
        }
        int type = (b[off + 16] & 0xFF) | (b[off + 17] & 0xFF) << 8;
        int c = (b[off + 18] & 0xFF) | (b[off + 19] & 0xFF) << 8;
        if (type != EV_KEY || c != code) {
            return NOT_THE_KEY;
        }
        return (b[off + 20] & 0xFF) | (b[off + 21] & 0xFF) << 8 | (b[off + 22] & 0xFF) << 16 | (b[off + 23] & 0xFF) << 24;
    }

    /**
     * Does b[off..off+24) look like a 64-bit struct input_event? tv_sec &gt;= 0, 0 &lt;= tv_usec &lt; 1000000, type &lt;= EV_MAX (0x1f), code
     * &lt;= KEY_MAX (0x2ff). 16-byte (32-bit) records read as 24-byte ones fail this almost at once (time fields land in type/code/usec).
     */
    public static boolean plausibleEvent(byte[] b, int off) {
        if (b == null || off < 0 || off + INPUT_EVENT_SIZE > b.length) {
            return false;
        }
        long sec = le64(b, off);
        long usec = le64(b, off + 8);
        int type = (b[off + 16] & 0xFF) | (b[off + 17] & 0xFF) << 8;
        int code = (b[off + 18] & 0xFF) | (b[off + 19] & 0xFF) << 8;
        return sec >= 0 && usec >= 0 && usec < 1000000 && type <= 0x1f && code <= 0x2ff;
    }

    private static long le64(byte[] b, int off) {
        long v = 0;
        for (int i = 7; i >= 0; i--) {
            v = (v << 8) | (b[off + i] & 0xFF);
        }
        return v;
    }

    /** Trigger state after an event value: 1 or 2 (repeat) = down, 0 = up, anything else = unchanged (returns current). */
    public static boolean triggerDown(boolean current, int value) {
        if (value == 0) {
            return false;
        }
        if (value == 1 || value == 2) {
            return true;
        }
        return current;
    }

    /** "/dev/input/eventN" with N of 1..4 digits. */
    public static boolean validNode(String path) {
        if (path == null || !path.startsWith("/dev/input/event")) {
            return false;
        }
        String n = path.substring("/dev/input/event".length());
        if (n.isEmpty() || n.length() > 4) {
            return false;
        }
        for (int i = 0; i < n.length(); i++) {
            if (n.charAt(i) < '0' || n.charAt(i) > '9') {
                return false;
            }
        }
        return true;
    }

    /** sysfs entry name "eventN" -> "/dev/input/eventN", or null. */
    public static String nodeOfSysEntry(String entry) {
        String p = entry == null ? null : "/dev/input/" + entry;
        return validNode(p) ? p : null;
    }

    /**
     * Parse /proc/bus/input/devices: name -> first event node of that block (first block wins for a repeated name). Junk is skipped.
     */
    public static Map<String, String> parseProcDevices(String text) {
        Map<String, String> m = new LinkedHashMap<>();
        if (text == null) {
            return m;
        }
        String name = null;
        String node = null;
        for (String raw : (text + "\n\n").split("\r\n|\r|\n", -1)) { // -1: keep the trailing blank line that ends the last block
            String line = raw.trim();
            if (line.isEmpty()) {
                if (name != null && node != null && !m.containsKey(name)) {
                    m.put(name, node);
                }
                name = null;
                node = null;
            } else if (line.startsWith("N: Name=")) {
                name = unquote(line.substring("N: Name=".length()));
            } else if (line.startsWith("H: Handlers=")) {
                for (String h : line.substring("H: Handlers=".length()).trim().split("\\s+")) {
                    String p = nodeOfSysEntry(h);
                    if (p != null && node == null) {
                        node = p;
                    }
                }
            }
        }
        return m;
    }

    /** Parse the output of {@code getevent -pl}: name -> node ("add device N: /dev/input/eventX" followed by {@code name: "..."}). */
    public static Map<String, String> parseGetevent(String text) {
        Map<String, String> m = new LinkedHashMap<>();
        if (text == null) {
            return m;
        }
        String node = null;
        for (String raw : text.split("\r\n|\r|\n")) {
            String line = raw.trim();
            if (line.startsWith("add device ")) {
                int c = line.indexOf(": ");
                String p = c < 0 ? null : line.substring(c + 2).trim();
                node = validNode(p) ? p : null;
            } else if (line.startsWith("name:") && node != null) {
                String n = unquote(line.substring("name:".length()).trim());
                if (n != null && !m.containsKey(n)) {
                    m.put(n, node);
                }
                node = null;
            }
        }
        return m;
    }

    private static String unquote(String s) {
        String t = s.trim();
        if (t.length() >= 2 && t.charAt(0) == '"' && t.charAt(t.length() - 1) == '"') {
            return t.substring(1, t.length() - 1);
        }
        return t.isEmpty() ? null : t;
    }

    private static boolean eq(String a, String b) {
        return a == null ? b == null : a.equals(b);
    }
}
