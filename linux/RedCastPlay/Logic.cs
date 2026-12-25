// RedCast Play (Linux) - pure logic, copied from the Windows RedCastPlay.cs (no adb, no UI).
// One difference: BuildScrcpyArgs adds --shortcut-mod=lsuper (see the comment there).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace RedCastPlay
{
    public class PlayOptions
    {
        public string AppName = "";
        public string Resolution = "1920x1200";
        public bool Fullscreen = true;
        public bool Gamepad = true;
        public bool ScreenOff = false;
        public int MaxFps = 0;
        public int BitrateMbit = 8;
        public string Extra = "";
        public bool AutoCooling = true;
        public bool MouseLock = true;   // scrcpy gets a real (uhid) mouse that grabs the pointer
        public bool KeyboardUhid = true;   // scrcpy gets its own virtual (uhid) keyboard tied to the game screen
        public bool Vsync = true;       // scrcpy child gets SDL_RENDER_VSYNC=1 (picture synced to the monitor)
        public bool KeepGame = true;   // scrcpy keeps the game running on the phone after the stream stops
        public bool FanMax = true;      // preference: fan mode "maximum" while a game runs
        public bool FanLocked = true;   // RedCast server: keep the fan running while the phone is locked
        public bool PhonePads = true;   // RedCast server: controllers connected to the phone play the game
        public bool ChargeBypass = false;   // preference: power the phone directly (global charge_separation_switch) while a game runs
        public bool Vpad = false;           // RedCast server: the shoulder triggers feed a virtual gamepad on the game screen
        public string TrigLeft = "LT";      // RedCast server: what the left trigger does (one of Logic.Triggers)
        public string TrigRight = "RT";     // RedCast server: what the right trigger does (one of Logic.Triggers)
        public bool Perf = true;            // RedCast server: apply the phone's performance mode to the game
        public string PerfMode = "game";    // one of Logic.PerfModes ("game" = the game's own Game Cube setting)
        public bool Cooler = false;         // RedCast server: control the clip-on Bluetooth cooler while a game runs
        public bool CoolerPower = true;     // cooler switched on (only used while Cooler is ticked)
        public string CoolerMode = "smart"; // "smart" (follows the phone temperature) or "fixed"
        public int CoolerLevel = 8;         // fixed cooling level 0..8
    }

    public class AppEntry
    {
        public string Label = "";
        public string Package = "";
        public bool IsSystem;
    }

    // Unknown (nothing read yet, or an unclear answer) is treated like a RedMagic, so a failed read never switches its extras off.
    public enum PhoneKind { Unknown, RedMagic, Other }

    public class PhoneEntry
    {
        public string Serial = "";      // adb's name for the connection: differs between cable and Wi-Fi
        public string State = "";       // "device" = ready
        public string Id = "";          // the phone's own serial number: the same on every connection ("" = not read)
        public string Model = "";
    }

    public class ThermalInfo
    {
        public double Skin = double.NaN;
        public double Cpu = double.NaN;
        public string CpuName = "";
    }

    // Pure logic, no adb and no UI: everything here is exercised by Program.SelfTest().
    public static class Logic
    {
        public static readonly string[] Resolutions = { "1920x1200", "1920x1080", "2560x1600", "2560x1440" };
        public static readonly string[] PumpSpeeds = { "low", "mid", "fast" };
        // Order matters: index 0 fan, 1 fan mode, 2 liquid switch, 3 pump speed, 4 charge bypass.
        public static readonly string[] CoolKeys = { "fan_state_of_manual", "fan_state_of_mode", "liquid_cooling_main_switch", "liquid_cooling_flow_speed_mode", "charge_separation_switch" };
        // The settings table of each key (same order): "settings get/put <table> <key>".
        public static readonly string[] CoolTables = { "system", "system", "system", "system", "global" };
        public const int BypassIndex = 4;

        // Index of (table, key) in CoolKeys, -1 when unknown.
        public static int KeyIndex(string table, string key)
        {
            for (int i = 0; i < CoolKeys.Length; i++)
                if (CoolKeys[i] == key && CoolTables[i] == table) return i;
            return -1;
        }

        // Three extra marked answers read together with CoolKeys: the nubia cast app ("rc0" alone = asked and not installed), the maker
        // and the phone's own serial number.
        public const string KindQuery = "echo @5@$(pm list packages cn.nubia.touping 2>/dev/null; echo rc$?); echo @6@$(getprop ro.product.manufacturer); echo @7@$(getprop ro.serialno); ";
        public const string IdCommand = "shell getprop ro.serialno";

        // Other only when the phone clearly answered "no" to everything: fan key "null", cast app not installed, a maker that is not nubia.
        public static PhoneKind Classify(string fanValue, string castApp, string maker)
        {
            string cast = (castApp ?? "").Trim(), m = (maker ?? "").Trim().ToLowerInvariant();
            if (Has(fanValue) || cast.Contains("package:cn.nubia.touping")) return PhoneKind.RedMagic;
            bool nubia = m.Contains("nubia") || m.Contains("zte") || m.Contains("redmagic");
            if ((fanValue ?? "").Trim() == "null" && cast == "rc0" && m.Length > 0 && !nubia) return PhoneKind.Other;
            return PhoneKind.Unknown;
        }

        // The RedCast server is built on RedMagic settings: every other phone gets scrcpy's own server.
        public static bool UseRedCastServer(bool installed, PhoneKind kind)
        {
            return installed && kind != PhoneKind.Other;
        }

        // Pure parser of "adb devices -l": one entry per phone, headers and daemon messages are ignored.
        static readonly Regex DeviceLine = new Regex(@"^(\S+(?: \(\d+\)\S*)?)\s+(device|offline|unauthorized|authorizing|connecting|recovery|sideload|no permissions)\b(.*)$", RegexOptions.CultureInvariant);
        public static List<PhoneEntry> ParseDevices(string text)
        {
            List<PhoneEntry> list = new List<PhoneEntry>();
            foreach (string raw in (text ?? "").Split('\n'))
            {
                Match m = DeviceLine.Match(raw.Trim());
                if (!m.Success) continue;
                PhoneEntry e = new PhoneEntry();
                e.Serial = m.Groups[1].Value; e.State = m.Groups[2].Value;
                Match model = Regex.Match(m.Groups[3].Value, @"\bmodel:(\S+)");
                if (model.Success) e.Model = model.Groups[1].Value.Replace('_', ' ');
                list.Add(e);
            }
            return list;
        }

        // One connection per phone: a phone on cable and Wi-Fi at once is listed twice by adb. The cable wins (its name is the phone's own serial).
        public static List<PhoneEntry> OnePerPhone(List<PhoneEntry> list)
        {
            List<PhoneEntry> result = new List<PhoneEntry>();
            foreach (PhoneEntry e in list)
            {
                int i = e.Id.Length == 0 ? -1 : result.FindIndex(delegate(PhoneEntry x) { return x.Id == e.Id; });
                if (i < 0) result.Add(e);
                else if (e.Serial == e.Id) result[i] = e;
            }
            return result;
        }

        public static bool IsSafeSerial(string s)
        {
            return s != null && Regex.IsMatch(s, "^[A-Za-z0-9._:-]{1,128}$");
        }

        // The phone restore.txt belongs to, null for a file from before the serial was saved.
        public static string RestoreSerial(string text)
        {
            foreach (string raw in (text ?? "").Split('\n'))
            {
                string line = raw.Trim();
                if (line.StartsWith("serial=", StringComparison.Ordinal) && IsSafeSerial(line.Substring(7))) return line.Substring(7);
            }
            return null;
        }

        // Pure parser of "scrcpy --list-apps": ` - Label   com.pkg` (user app) or ` * Label   com.pkg` (system app).
        // Only well-formed lines are returned (in output order); log lines, headers and junk are ignored.
        static readonly Regex AppLine = new Regex(@"^\s*([-*])\s+(\S.*?)\s{2,}(\S+)\s*$", RegexOptions.CultureInvariant);
        static readonly Regex PackageName = new Regex(@"^[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z0-9_]+)+$", RegexOptions.CultureInvariant);
        public static List<AppEntry> ParseAppList(string text)
        {
            List<AppEntry> list = new List<AppEntry>();
            foreach (string raw in (text ?? "").Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                Match m = AppLine.Match(line);
                if (!m.Success) continue;
                string pkg = m.Groups[3].Value;
                string label = m.Groups[2].Value.Trim();
                if (label.Length == 0 || !PackageName.IsMatch(pkg)) continue;
                AppEntry e = new AppEntry();
                e.Label = label; e.Package = pkg; e.IsSystem = m.Groups[1].Value == "*";
                list.Add(e);
            }
            return list;
        }

        // null when the name is usable, otherwise the reason.
        public static string CheckAppName(string name)
        {
            string n = name == null ? "" : name.Trim();
            if (n.Length == 0) return "Enter the app name first.";
            if (n.IndexOf('"') >= 0) return "The app name must not contain a double quote (\").";
            if (n.StartsWith("+")) return "The app name must not start with +.";
            if (n.EndsWith("\\")) return "The app name must not end with a backslash.";
            foreach (char c in n) if (char.IsControl(c)) return "The app name contains a control character.";
            return null;
        }

        // True when the Extra options already choose the mouse mode (--mouse or --mouse=...); then they win.
        public static bool ExtraHasMouse(string extra)
        {
            foreach (string tok in (extra ?? "").Split(new char[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                if (tok == "--mouse" || tok.StartsWith("--mouse=", StringComparison.Ordinal)) return true;
            return false;
        }

        // True when "--mouse=uhid" is added by the checkbox: ticked, and the Extra options do not set the mouse mode themselves.
        public static bool UseMouseUhid(PlayOptions o)
        {
            return o.MouseLock && !ExtraHasMouse(o.Extra);
        }

        // True when the Extra options already choose the keyboard mode (--keyboard or --keyboard=...); then they win.
        public static bool ExtraHasKeyboard(string extra)
        {
            foreach (string tok in (extra ?? "").Split(new char[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                if (tok == "--keyboard" || tok.StartsWith("--keyboard=", StringComparison.Ordinal)) return true;
            return false;
        }

        // True when "--keyboard=uhid" is added by the checkbox: ticked, and the Extra options do not set the keyboard mode themselves.
        public static bool UseKeyboardUhid(PlayOptions o)
        {
            return o.KeyboardUhid && !ExtraHasKeyboard(o.Extra);
        }

        // Value of the environment variable SDL_RENDER_VSYNC for the game's scrcpy child: "1" when ticked, null = variable removed.
        public static string VsyncEnv(PlayOptions o)
        {
            return o.Vsync ? "1" : null;
        }

        public static string BuildScrcpyArgs(PlayOptions o)
        {
            string res = o.Resolution;
            if (res == null || !Regex.IsMatch(res, "^[0-9]{3,4}x[0-9]{3,4}$")) res = Resolutions[0];
            int bitrate = o.BitrateMbit < 1 ? 1 : o.BitrateMbit;
            StringBuilder sb = new StringBuilder();
            sb.Append("--new-display=").Append(res);
            sb.Append(" \"--start-app=?").Append((o.AppName ?? "").Trim()).Append('"');
            sb.Append(" --mouse-bind=++++:bhsn");
            if (UseMouseUhid(o)) sb.Append(" --mouse=uhid");
            if (UseKeyboardUhid(o)) sb.Append(" --keyboard=uhid");
            if (o.Fullscreen) sb.Append(" --fullscreen");
            if (o.Gamepad) sb.Append(" --gamepad=uhid");
            if (o.ScreenOff) sb.Append(" --turn-screen-off --stay-awake");
            if (o.MaxFps > 0) sb.Append(" --max-fps=").Append(o.MaxFps.ToString(CultureInfo.InvariantCulture));
            sb.Append(" --video-bit-rate=").Append(bitrate.ToString(CultureInfo.InvariantCulture)).Append('M');
            if (o.KeepGame) sb.Append(" --no-vd-destroy-content");
            string extra = (o.Extra ?? "").Trim();
            // scrcpy's own shortcuts (MOD+q = quit, MOD+h = home, MOD+p = power...) default to Left Alt and the Windows key.
            // In a game those are playing keys: Left Alt + Q closed the picture mid-mission. Only the Windows key is kept
            // (many laptops have no Right Ctrl); tapping it alone frees the captured mouse.
            // An explicit --shortcut-mod in the extra options wins.
            if (extra.IndexOf("--shortcut-mod", StringComparison.Ordinal) < 0) sb.Append(" --shortcut-mod=lsuper");
            if (extra.Length > 0) sb.Append(' ').Append(extra);
            return sb.ToString();
        }

        // Allowlist of long scrcpy options (names without the leading --) that may be typed into "Extra scrcpy options".
        static readonly string[] AllowedExtra = {
            "no-audio", "audio-codec", "audio-bit-rate", "audio-buffer", "audio-source", "audio-dup",
            "video-codec", "video-encoder", "video-codec-options", "video-buffer", "max-size",
            "keyboard", "mouse", "no-mouse-hover", "no-key-repeat", "prefer-text", "raw-key-events",
            "render-driver", "print-fps", "no-mipmaps", "always-on-top", "window-borderless",
            "window-x", "window-y", "window-width", "window-height", "window-title",
            "disable-screensaver", "shortcut-mod", "verbosity", "display-ime-policy",
            "no-clipboard-autosync", "legacy-paste", "capture-orientation", "display-orientation",
            "no-vd-system-decorations", "angle", "crop" };

        // null when the extra options are acceptable, otherwise the reason (names the offending token).
        // Allowlist: every whitespace-separated token must be --name or --name=value with an allowed, lower-case name.
        // Values must be attached with = (a bare token is refused); any double quote is refused.
        public static string CheckExtra(string extra)
        {
            foreach (string tok in (extra ?? "").Split(new char[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (tok.IndexOf('"') >= 0)
                    return "The extra option " + tok + " is not allowed: no double quotes.";
                if (!tok.StartsWith("--", StringComparison.Ordinal) || tok.Length == 2)
                    return "The extra option \"" + tok + "\" is not allowed: write options as --name or --name=value (write --max-size=1080, not --max-size 1080).";
                string name = tok.Substring(2);
                int eq = name.IndexOf('=');
                if (eq >= 0) name = name.Substring(0, eq);
                if (Array.IndexOf(AllowedExtra, name) < 0)
                    return "The extra option \"" + tok + "\" is not allowed here (only a fixed list of display, audio and input options; the panel sets the display, app and phone itself).";
            }
            return null;
        }

        // ---- RedCast server config on the phone ----
        public const string ConfPath = "/data/local/tmp/redcast.conf";
        public const string ConfTmpPath = "/data/local/tmp/redcast.conf.tmp";
        public const string StatusPath = "/data/local/tmp/redcast.status";
        public const string ConfRemoveCommand = "shell rm -f " + ConfPath + " " + ConfTmpPath;
        public const string StatusCommand = "shell cat " + StatusPath;

        // The only values a trigger may have (case-sensitive).
        public static readonly string[] Triggers = { "LT", "RT", "LB", "RB", "A", "B", "X", "Y", "LS", "RS", "START", "BACK", "NONE" };

        // Exactly one of the allowed names, anything else (lower case, empty, null, quotes, spaces ...) becomes NONE.
        public static string SafeTrigger(string t)
        {
            if (t != null && Array.IndexOf(Triggers, t) >= 0) return t;
            return "NONE";
        }

        // The only values perf_mode may have (case-sensitive); the list in the panel shows them in this order.
        public static readonly string[] PerfModes = { "game", "eco", "balance", "rise", "diablo" };

        // Exactly one of the five words, anything else (upper case, empty, null, quotes, spaces ...) becomes game.
        public static string SafePerfMode(string m)
        {
            if (m != null && Array.IndexOf(PerfModes, m) >= 0) return m;
            return "game";
        }

        // Short text for the log: what the performance-mode part of the server options does.
        public static string PerfSummary(bool perf, string perfMode)
        {
            if (!perf) return "performance mode: off";
            string m = SafePerfMode(perfMode);
            return m == "game" ? "performance mode: game's own" : "performance mode: " + m;
        }

        // The fixed adb command that asks the cooler app to keep its control service running (no user text in it).
        public const string CoolerServiceCommand = "shell am startservice -a cn.nubia.neodevice.sdk.ACTION_SDK_SERVICE -p cn.nubia.externdevice";
        public const int CoolerMaxLevel = 8;

        public static int ClampCoolerLevel(int level)
        {
            return level < 0 ? 0 : (level > CoolerMaxLevel ? CoolerMaxLevel : level);
        }

        // Short text for the log: what the cooler part of the server options does.
        public static string CoolerSummary(bool coolerOn, bool coolerPower, bool coolerSmart, int coolerLevel)
        {
            if (!coolerOn) return "cooler: off (left alone)";
            if (!coolerPower) return "cooler: switched off";
            if (coolerSmart) return "cooler: on, smart";
            return "cooler: on, fixed level " + ClampCoolerLevel(coolerLevel).ToString(CultureInfo.InvariantCulture);
        }

        // Cooler lines are appended only when cooler control is ticked (absent keys = the phone side leaves the cooler as it is).
        public static string BuildServerConf(bool fanLocked, bool phonePads, bool vpad, string trigLeft, string trigRight,
            bool coolerOn, bool coolerPower, bool coolerSmart, int coolerLevel, bool perf, string perfMode)
        {
            string s = "# written by RedCast Play\n"
                + "fan_when_locked=" + (fanLocked ? "1" : "0") + "\n"
                + "phone_pads=" + (phonePads ? "1" : "0") + "\n"
                + "vpad=" + (vpad ? "1" : "0") + "\n";
            if (vpad)
                s += "trigger_left=" + SafeTrigger(trigLeft) + "\n"
                   + "trigger_right=" + SafeTrigger(trigRight) + "\n";
            if (coolerOn)
            {
                s += "cooler=1\n"
                   + "cooler_power=" + (coolerPower ? "1" : "0") + "\n";
                if (coolerSmart) s += "cooler_smart=1\n";
                else s += "cooler_smart=0\n"
                        + "cooler_level=" + ClampCoolerLevel(coolerLevel).ToString(CultureInfo.InvariantCulture) + "\n";
            }
            s += "perf=" + (perf ? "1" : "0") + "\n";
            if (perf) s += "perf_mode=" + SafePerfMode(perfMode) + "\n";
            return s;
        }

        // One adb argument string ("shell ...") that writes the text atomically (tmp file, then mv). Only the fixed characters of the
        // text are embedded, each line single-quoted. null (nothing is built) for a single quote, backslash, $, backtick, double quote
        // (it would break the outer quoting), or any character outside printable ASCII and \n.
        public static string BuildConfCommand(string confText)
        {
            if (string.IsNullOrEmpty(confText) || confText.Trim('\n').Length == 0) return null;
            foreach (char c in confText)
            {
                if (c == '\n') continue;
                if (c < ' ' || c > '~' || c == '\'' || c == '\\' || c == '$' || c == '`' || c == '"') return null;
            }
            string[] lines = confText.Split('\n');
            int count = confText.EndsWith("\n") ? lines.Length - 1 : lines.Length;
            if (count < 1) return null;
            StringBuilder sb = new StringBuilder("shell \"umask 077; printf '%s\\n'");
            for (int i = 0; i < count; i++) sb.Append(" '").Append(lines[i]).Append('\'');
            sb.Append(" > ").Append(ConfTmpPath).Append(" && mv ").Append(ConfTmpPath).Append(' ').Append(ConfPath).Append('"');
            return sb.ToString();
        }

        // A setting exists on this phone ("null" or nothing = the phone lacks it).
        public static bool Has(string v)
        {
            if (v == null) return false;
            string t = v.Trim();
            return t.Length > 0 && t != "null";
        }

        // Fan / liquid cooling: any integer above 0 counts as on (the phone's own screens do the same).
        public static bool IsOn(string v)
        {
            int n;
            return v != null && int.TryParse(v.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out n) && n > 0;
        }

        // The phone's own service writes 100 / -100; putting that back would pretend the service set it, so restore 0.
        public static string RestoreValue(string remembered)
        {
            string t = (remembered ?? "").Trim();
            if (t == "100" || t == "-100") return "0";
            return t;
        }

        // The 100 / -100 rule applies to the fan switch and the liquid switch only; every other key goes back as it was.
        public static string RestoreValueFor(string key, string remembered)
        {
            if (key == CoolKeys[0] || key == CoolKeys[2]) return RestoreValue(remembered);
            return (remembered ?? "").Trim();
        }

        // A RedMagic fault seen after cast and game sessions: the phone leaves its overlay layer group hidden, so the power
        // menu and the Game Cube open invisibly and the phone seems frozen. The group's line in "dumpsys SurfaceFlinger"
        // then says isHiddenByPolicy = true. A phone without that layer (any other brand) is never reported as hidden.
        public const string OverlayLayer = "OneHanded:26:31";

        public static bool OverlaysHidden(string surfaceFlingerDump)
        {
            string o = surfaceFlingerDump ?? "";
            int i = o.IndexOf(OverlayLayer, StringComparison.Ordinal);
            if (i < 0) return false;
            int e = o.IndexOf('\n', i);
            string line = e > i ? o.Substring(i, e - i) : o.Substring(i);
            return line.IndexOf("isHiddenByPolicy = true", StringComparison.Ordinal) >= 0;
        }

        // restore.txt: key=value lines, only for keys the panel changed (null entries are skipped).
        public static string RestoreToText(string[] r)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < CoolKeys.Length && r != null && i < r.Length; i++)
                if (r[i] != null) sb.Append(CoolTables[i] == "system" ? "" : CoolTables[i] + ":").Append(CoolKeys[i]).Append('=').Append(r[i]).Append("\r\n");
            return sb.ToString();
        }

        // Inverse of RestoreToText; unknown keys and unsafe values are dropped. null when nothing usable is in the text.
        public static string[] TextToRestore(string text)
        {
            string[] r = new string[CoolKeys.Length];
            bool any = false;
            foreach (string raw in (text ?? "").Split('\n'))
            {
                string line = raw.Trim();
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                // "key=value" = system table (old files); "global:key=value" = global table.
                string k = line.Substring(0, eq).Trim(), tbl = "system";
                int colon = k.IndexOf(':');
                if (colon > 0) { tbl = k.Substring(0, colon); k = k.Substring(colon + 1); }
                int i = KeyIndex(tbl, k);
                string v = line.Substring(eq + 1).Trim();
                if (i < 0 || v.Length == 0 || string.Equals(v, "null", StringComparison.OrdinalIgnoreCase) || !IsSafeValue(v)) continue;
                r[i] = v; any = true;
            }
            return any ? r : null;
        }

        // Only plain values go back into "settings put" (no spaces, no shell characters).
        public static bool IsSafeValue(string v)
        {
            return v != null && Regex.IsMatch(v, "^[-A-Za-z0-9_.]{1,32}$");
        }

        // Output of: echo @0@...; echo @1@...  ->  values by index ("" when missing).
        public static string[] ParseMarked(string output, int count)
        {
            string[] v = new string[count];
            foreach (string raw in (output ?? "").Split('\n'))
            {
                string line = raw.Trim();
                int a = line.IndexOf('@'), b = a < 0 ? -1 : line.IndexOf('@', a + 1);
                int n;
                if (a == 0 && b > 0 && int.TryParse(line.Substring(1, b - 1), out n) && n >= 0 && n < count)
                    v[n] = line.Substring(b + 1).Trim();
            }
            for (int i = 0; i < count; i++) if (v[i] == null) v[i] = "";
            return v;
        }

        // dumpsys thermalservice: only the block under "Current temperatures from HAL".
        public static ThermalInfo ParseThermal(string dump)
        {
            ThermalInfo ti = new ThermalInfo();
            Regex re = new Regex(@"Temperature\{mValue=([-+0-9.eE]+),.*?mName=([^,}]*)");
            bool inHal = false;
            foreach (string raw in (dump ?? "").Split('\n'))
            {
                string line = raw.Trim();
                if (line.StartsWith("Current temperatures from HAL")) { inHal = true; continue; }
                if (!inHal || line.Length == 0) continue;
                // The section ends only at the next header line; lines that do not match (for example mValue=NaN) are skipped.
                if (line.EndsWith(":") && !line.StartsWith("Temperature")) { inHal = false; continue; }
                Match m = re.Match(line);
                if (!m.Success) continue;
                double val;
                if (!double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out val)) continue;
                string name = m.Groups[2].Value.Trim();
                if (string.Equals(name, "skin", StringComparison.OrdinalIgnoreCase))
                {
                    if (double.IsNaN(ti.Skin)) ti.Skin = val;
                }
                else if (name.StartsWith("cpu", StringComparison.OrdinalIgnoreCase))
                {
                    if (double.IsNaN(ti.Cpu) || val > ti.Cpu) { ti.Cpu = val; ti.CpuName = name; }
                }
            }
            return ti;
        }

        public static string FormatStatus(string fanValue, ThermalInfo t)
        {
            string fan = !Has(fanValue) ? "Fan ?" : (IsOn(fanValue) ? "Fan running" : "Fan off");
            string deg = " " + (char)176 + "C";   // degree sign, kept out of the source so the file stays ASCII
            string skin = double.IsNaN(t.Skin) ? "skin ?" : "skin " + t.Skin.ToString("0.0", CultureInfo.InvariantCulture) + deg;
            string cpu = double.IsNaN(t.Cpu) ? "CPU ?" : "CPU " + t.Cpu.ToString("0.0", CultureInfo.InvariantCulture) + deg + " (" + t.CpuName + ")";
            return fan + "  |  " + skin + "  |  " + cpu;
        }

        // ---- settings file: key=value lines ----
        public static string OptionsToText(PlayOptions o)
        {
            StringBuilder sb = new StringBuilder();
            Action<string, string> put = delegate(string k, string v)
            {
                sb.Append(k).Append('=').Append((v ?? "").Replace("\r", " ").Replace("\n", " ")).Append("\r\n");
            };
            put("app", o.AppName);
            put("resolution", o.Resolution);
            put("fullscreen", o.Fullscreen ? "1" : "0");
            put("gamepad", o.Gamepad ? "1" : "0");
            put("screen_off", o.ScreenOff ? "1" : "0");
            put("max_fps", o.MaxFps.ToString(CultureInfo.InvariantCulture));
            put("bitrate", o.BitrateMbit.ToString(CultureInfo.InvariantCulture));
            put("extra", o.Extra);
            put("auto_cooling", o.AutoCooling ? "1" : "0");
            put("keep_game", o.KeepGame ? "1" : "0");
            put("mouse_lock", o.MouseLock ? "1" : "0");
            put("keyboard_uhid", o.KeyboardUhid ? "1" : "0");
            put("vsync", o.Vsync ? "1" : "0");
            put("fan_max", o.FanMax ? "1" : "0");
            put("fan_locked", o.FanLocked ? "1" : "0");
            put("phone_pads", o.PhonePads ? "1" : "0");
            put("charge_bypass", o.ChargeBypass ? "1" : "0");
            put("vpad", o.Vpad ? "1" : "0");
            put("trig_left", SafeTrigger(o.TrigLeft));
            put("trig_right", SafeTrigger(o.TrigRight));
            put("perf", o.Perf ? "1" : "0");
            put("perf_mode", SafePerfMode(o.PerfMode));
            put("cooler", o.Cooler ? "1" : "0");
            put("cooler_power", o.CoolerPower ? "1" : "0");
            put("cooler_mode", o.CoolerMode == "fixed" ? "fixed" : "smart");
            put("cooler_level", ClampCoolerLevel(o.CoolerLevel).ToString(CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        public static PlayOptions TextToOptions(string text)
        {
            PlayOptions o = new PlayOptions();
            Dictionary<string, string> d = new Dictionary<string, string>();
            foreach (string raw in (text ?? "").Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                int eq = line.IndexOf('=');
                if (eq <= 0 || line.StartsWith("#")) continue;
                d[line.Substring(0, eq).Trim()] = line.Substring(eq + 1);
            }
            string v; int n;
            if (d.TryGetValue("app", out v)) o.AppName = v.Trim();
            if (d.TryGetValue("resolution", out v) && Array.IndexOf(Resolutions, v.Trim()) >= 0) o.Resolution = v.Trim();
            if (d.TryGetValue("fullscreen", out v)) o.Fullscreen = v.Trim() == "1";
            if (d.TryGetValue("gamepad", out v)) o.Gamepad = v.Trim() == "1";
            if (d.TryGetValue("screen_off", out v)) o.ScreenOff = v.Trim() == "1";
            if (d.TryGetValue("max_fps", out v) && int.TryParse(v.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out n) && n >= 0 && n <= 240) o.MaxFps = n;
            if (d.TryGetValue("bitrate", out v) && int.TryParse(v.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out n) && n >= 1 && n <= 200) o.BitrateMbit = n;
            if (d.TryGetValue("extra", out v)) o.Extra = v.Trim();
            if (d.TryGetValue("auto_cooling", out v)) o.AutoCooling = v.Trim() == "1";
            if (d.TryGetValue("keep_game", out v)) o.KeepGame = v.Trim() != "0";   // safer default: anything but exactly 0 means ON
            if (d.TryGetValue("mouse_lock", out v) && (v.Trim() == "1" || v.Trim() == "0")) o.MouseLock = v.Trim() == "1";   // garbled = default (on)
            if (d.TryGetValue("keyboard_uhid", out v) && (v.Trim() == "1" || v.Trim() == "0")) o.KeyboardUhid = v.Trim() == "1";   // garbled = default (on)
            if (d.TryGetValue("vsync", out v) && (v.Trim() == "1" || v.Trim() == "0")) o.Vsync = v.Trim() == "1";   // garbled = default (on)
            if (d.TryGetValue("fan_max", out v)) o.FanMax = v.Trim() == "1";
            if (d.TryGetValue("fan_locked", out v)) o.FanLocked = v.Trim() == "1";
            if (d.TryGetValue("phone_pads", out v)) o.PhonePads = v.Trim() == "1";
            if (d.TryGetValue("charge_bypass", out v)) o.ChargeBypass = v.Trim() == "1";
            if (d.TryGetValue("vpad", out v)) o.Vpad = v.Trim() == "1";
            // An unknown saved value (including NONE-by-sanitising of junk) keeps the default.
            if (d.TryGetValue("trig_left", out v) && Array.IndexOf(Triggers, v.Trim()) >= 0) o.TrigLeft = v.Trim();
            if (d.TryGetValue("trig_right", out v) && Array.IndexOf(Triggers, v.Trim()) >= 0) o.TrigRight = v.Trim();
            // Performance mode: only exact known values count, anything else keeps the default.
            if (d.TryGetValue("perf", out v) && (v.Trim() == "1" || v.Trim() == "0")) o.Perf = v.Trim() == "1";
            if (d.TryGetValue("perf_mode", out v) && Array.IndexOf(PerfModes, v.Trim()) >= 0) o.PerfMode = v.Trim();
            // Cooler: only exact known values count, anything else keeps the default.
            if (d.TryGetValue("cooler", out v) && (v.Trim() == "1" || v.Trim() == "0")) o.Cooler = v.Trim() == "1";
            if (d.TryGetValue("cooler_power", out v) && (v.Trim() == "1" || v.Trim() == "0")) o.CoolerPower = v.Trim() == "1";
            if (d.TryGetValue("cooler_mode", out v) && (v.Trim() == "smart" || v.Trim() == "fixed")) o.CoolerMode = v.Trim();
            if (d.TryGetValue("cooler_level", out v) && int.TryParse(v.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out n) && n >= 0 && n <= CoolerMaxLevel) o.CoolerLevel = n;
            return o;
        }
    }
}
