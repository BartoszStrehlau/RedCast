// RedCast Play - small control panel: starts a game through scrcpy and switches the phone's cooling over adb.
// Compiled in memory by RedCastPlay.bat (PowerShell Add-Type, old C# 5 compiler): keep to C# 5 syntax.
// All adb calls go through Adb(), all scrcpy starts through LaunchScrcpy(); both run with no console window.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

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

    static class Native
    {
        public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr hWnd, StringBuilder sb, int max);
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
        [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr w, IntPtr l);
        public const uint WM_CLOSE = 0x0010;

        // Visible top-level windows: (handle, owning process id, title).
        public static List<KeyValuePair<IntPtr, KeyValuePair<uint, string>>> Windows()
        {
            List<KeyValuePair<IntPtr, KeyValuePair<uint, string>>> list = new List<KeyValuePair<IntPtr, KeyValuePair<uint, string>>>();
            EnumWindowsProc cb = delegate(IntPtr h, IntPtr l)
            {
                if (!IsWindowVisible(h)) return true;
                StringBuilder sb = new StringBuilder(256);
                GetWindowText(h, sb, sb.Capacity);
                uint pid;
                GetWindowThreadProcessId(h, out pid);
                list.Add(new KeyValuePair<IntPtr, KeyValuePair<uint, string>>(h, new KeyValuePair<uint, string>(pid, sb.ToString())));
                return true;
            };
            EnumWindows(cb, IntPtr.Zero);
            GC.KeepAlive(cb);
            return list;
        }
    }

    public class PlayForm : Form
    {
        readonly string dir, adbPath, scrcpyPath, settingsPath, restorePath, serverPath;
        readonly object adbLock = new object();
        readonly object procLock = new object();
        readonly BlockingCollection<Action> work = new BlockingCollection<Action>();
        volatile Process scrcpy;            // the one scrcpy this panel started, or null
        string[] remembered;                // originals of the cooling keys Start changed, null = not changed (worker thread only)
        string rememberedId;                // PhoneId() of the phone "remembered" belongs to, null = file from an older version (worker thread only)
        volatile string serial;             // adb's name for the connection this panel uses, null = let adb decide (written by the worker thread only)
        string phoneId;                     // the own serial number of the phone behind "serial", null = not read (worker thread only)
        volatile PhoneKind kind = PhoneKind.Unknown;   // of the phone in "serial" (written by the worker thread only)
        string confId;                      // PhoneId() of the phone redcast.conf was written to (worker thread only)
        string[] startValues;               // phone values read at the last Start (worker thread only)
        bool confOnPhone;                   // redcast.conf may exist on the phone and must be removed (worker thread only)
        volatile bool closing, statusPending, srvStatusPending, keepGameRun;
        volatile bool picking;              // the panel's own "scrcpy --list-apps" is running or queued: counts as panel-owned scrcpy
        bool closeReady, starting, updatingUi, coolingRead, coolingFailed;
        List<AppEntry> appCache;            // last fetched user apps (UI thread only)
        DateTime appCacheTime = DateTime.MinValue;
        string appCacheSerial;              // the phone appCache came from (UI thread only)
        readonly int uiThreadId = Thread.CurrentThread.ManagedThreadId;
        readonly List<string> logLines = new List<string>();

        TextBox txtApp, txtExtra, logBox;
        Button btnStart, btnStop, btnPick;
        ComboBox cmbRes, cmbPump;
        CheckBox chkVsync, chkMouse, chkKeyboard, chkFull, chkPad, chkScreenOff, chkKeep, chkFan, chkFanMax, chkLiquid, chkAuto, chkStatus, chkFanLocked, chkPhonePads, chkBypass, chkVpad;
        ComboBox cmbTrigLeft, cmbTrigRight;
        Label lblTrigLeft, lblTrigRight;
        Button btnSrvStatus;
        CheckBox chkPerf;
        ComboBox cmbPerfMode;
        NumericUpDown numFps, numBitrate;
        GroupBox grpDisplay, grpCool, grpServer, grpCooler;
        CheckBox chkCooler, chkCoolerPower;
        RadioButton radCoolerSmart, radCoolerFixed;
        NumericUpDown numCoolerLevel;
        bool coolerTicked;                  // last seen state of chkCooler (UI thread only)
        Label lblStatus, lblPump, lblNote;
        ToolTip tip;
        Control tipShownFor;
        System.Windows.Forms.Timer statusTimer;

        const string NotAvailable = "not available on this phone";
        const string CouldNotRead = "could not read the phone (check the USB connection; it is read again on Start)";
        const string NotReadYet ="phone not read yet (connect it; it is read again on Start)";

        public PlayForm(string dir, List<string> unknownArgs)
        {
            this.dir = dir;
            adbPath = Path.Combine(dir, "adb.exe");
            scrcpyPath = Path.Combine(dir, "scrcpy.exe");
            string settingsDir = SettingsDir();
            settingsPath = Path.Combine(settingsDir, "settings.txt");
            restorePath = Path.Combine(settingsDir, "restore.txt");
            serverPath = Path.Combine(dir, "scrcpy-server-redcast");
            BuildUi();
            PlayOptions o = new PlayOptions();
            try { if (File.Exists(settingsPath)) o = Logic.TextToOptions(File.ReadAllText(settingsPath)); }
            catch (Exception ex) { Log("could not read " + settingsPath + ": " + ex.Message); }
            ShowOptions(o);
            ApplyCooling(new string[] { "", "", "", "", "" }, false);
            foreach (string a in unknownArgs) Log("ignored argument: " + a);
            try
            {
                if (File.Exists(restorePath))
                {
                    string restoreText = File.ReadAllText(restorePath);
                    remembered = Logic.TextToRestore(restoreText);
                    rememberedId = Logic.RestoreSerial(restoreText);
                    if (remembered != null) Log("found cooling values from an unfinished session, restoring");
                    else File.Delete(restorePath);
                }
            }
            catch (Exception ex) { Log("could not read " + restorePath + ": " + ex.Message); }

            Thread worker = new Thread(WorkerLoop);
            worker.IsBackground = true; worker.Name = "adb worker";
            worker.Start();

            Shown += delegate
            {
                Log("scrcpy folder: " + dir);
                work.Add(delegate
                {
                    bool scrcpyUp = ProcessRunning("scrcpy");   // detect only, never touched
                    SelectPhone(false);
                    string st = FirstLine(Adb("get-state"));
                    bool ready = st == "device", bad = false;
                    string[] v = ready ? ReadCooling(out bad) : null;
                    if (remembered != null)
                    {
                        if (scrcpyUp) Log("a scrcpy is still running: cooling restore postponed");
                        else if (RestoreCooling() && ready) v = ReadCooling(out bad);
                    }
                    if (ready)
                    {
                        // Leftover server config from an earlier session (crash): remove it once when no scrcpy is using it.
                        if (!scrcpyUp && Logic.UseRedCastServer(ServerInstalled(), kind))
                        {
                            string rm = Adb(Logic.ConfRemoveCommand).Trim();
                            if (rm.Length > 0) Log("server options file NOT removed (adb: " + FirstLine(rm) + ")");
                        }
                        UI(delegate { ApplyCooling(v, true, bad); });
                        if (!bad) Log(kind == PhoneKind.Other ? "phone found; not a RedMagic, so the RedMagic-only options are off" : "phone found, cooling settings read");
                    }
                    else if (st.IndexOf("more than one", StringComparison.Ordinal) < 0) Log("no phone ready (adb: " + st + "); cooling controls stay off until a game starts");
                });
            };
            FormClosing += OnFormClosing;
        }

        // ---------------- UI ----------------
        void BuildUi()
        {
            Text = "RedCast Play";
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(420, 1008);
            tip = new ToolTip();

            GroupBox grpGame = Group("Game", 8, 72);
            Lbl(grpGame, "App name (start of the name is enough)", 10, 18);
            txtApp = new TextBox(); txtApp.SetBounds(10, 38, 158, 22); grpGame.Controls.Add(txtApp);
            btnPick = new Button(); btnPick.Text = "Pick..."; btnPick.SetBounds(172, 36, 68, 25); grpGame.Controls.Add(btnPick);
            tip.SetToolTip(btnPick, "Choose the game from the apps installed on the phone.");
            btnPick.Click += delegate { OnPick(); };
            btnStart = new Button(); btnStart.Text = "Start"; btnStart.SetBounds(246, 36, 70, 25); grpGame.Controls.Add(btnStart);
            btnStop = new Button(); btnStop.Text = "Stop"; btnStop.SetBounds(322, 36, 70, 25); btnStop.Enabled = false; grpGame.Controls.Add(btnStop);
            btnStart.Click += delegate { OnStart(); };
            btnStop.Click += delegate { OnStop(); };

            grpDisplay = Group("Display", 86, 266);
            Lbl(grpDisplay, "Resolution", 10, 23);
            cmbRes = new ComboBox(); cmbRes.DropDownStyle = ComboBoxStyle.DropDownList;
            cmbRes.Items.AddRange(Logic.Resolutions); cmbRes.SetBounds(84, 20, 100, 22); grpDisplay.Controls.Add(cmbRes);
            chkFull = Chk(grpDisplay, "Fullscreen", 200, 21);
            chkPad = Chk(grpDisplay, "PC gamepad (DualSense, Xbox...)", 10, 48);
            chkScreenOff = Chk(grpDisplay, "Phone screen off while playing", 10, 72);
            chkKeep = Chk(grpDisplay, "Keep the game open on the phone after Stop", 10, 96);
            tip.SetToolTip(chkKeep, "Off: scrcpy closes the game when the stream stops.");
            chkMouse = Chk(grpDisplay, "Lock the mouse to the game window (Left Alt releases it)", 10, 120);
            tip.SetToolTip(chkMouse, "The game gets a real mouse, like RedCast v1. Click into the game window to grab the mouse; press Left Alt to let go.");
            chkKeyboard = Chk(grpDisplay, "Real keyboard for the game (key presses can't land on the phone)", 10, 144);
            tip.SetToolTip(chkKeyboard, "The game gets its own virtual keyboard tied to the game screen. Off: scrcpy types like the system, and if the phone's own screen grabs focus, keys can land there.");
            chkVsync = Chk(grpDisplay, "Sync the picture to the monitor (no tearing, adds up to one frame of delay)", 10, 168);
            chkVsync.MaximumSize = new Size(380, 0);   // wraps to two lines
            tip.SetToolTip(chkVsync, "Off: lowest delay, but a horizontal tear line can appear while the picture moves.");
            Lbl(grpDisplay, "Max fps", 10, 211);
            numFps = Num(grpDisplay, 62, 208, 0, 240);
            tip.SetToolTip(numFps, "0 = no limit");
            Lbl(grpDisplay, "Bitrate Mbit/s", 150, 211);
            numBitrate = Num(grpDisplay, 232, 208, 1, 200);
            Lbl(grpDisplay, "Extra scrcpy options", 10, 237);
            txtExtra = new TextBox(); txtExtra.SetBounds(130, 234, 262, 22); grpDisplay.Controls.Add(txtExtra);

            grpCool = Group("Cooling", 358, 128);
            chkFan = Chk(grpCool, "Fan", 10, 20);
            chkFanMax = Chk(grpCool, "Fan at maximum", 130, 20);
            chkLiquid = Chk(grpCool, "Liquid cooling", 10, 46);
            lblPump = Lbl(grpCool, "Pump speed", 130, 49);
            cmbPump = new ComboBox(); cmbPump.DropDownStyle = ComboBoxStyle.DropDownList;
            cmbPump.Items.AddRange(Logic.PumpSpeeds); cmbPump.SetBounds(206, 46, 80, 22); grpCool.Controls.Add(cmbPump);
            chkAuto = Chk(grpCool, "Cooling on while a game runs, restore after", 10, 74);
            chkBypass = Chk(grpCool, "Charge bypass (power the phone directly, battery rests)", 10, 100);
            tip.SetToolTip(chkBypass, "Works only while a charger is connected and the battery is above 20 %.");
            chkBypass.CheckedChanged += delegate
            {
                if (updatingUi) return;
                try
                {
                    SaveSettings();     // saved preference, applied at Start; also written to the phone right away
                    bool on = chkBypass.Checked;
                    work.Add(delegate { ToggleBypass(on); });
                }
                catch (Exception ex) { Log("charge bypass: " + ex.Message); }
            };
            chkFan.CheckedChanged += delegate { if (!updatingUi) { bool on = chkFan.Checked; work.Add(delegate { Put(0, on ? "1" : "0", "fan " + (on ? "on" : "off")); }); } };
            chkFanMax.CheckedChanged += delegate
            {
                if (updatingUi) return;
                SaveSettings();     // always a saved preference; the phone is only written while a game from this panel runs
                if (!IsRunning() && !starting) return;   // while starting the item is queued behind StartSequence and re-checks
                bool on = chkFanMax.Checked;
                work.Add(delegate { FanModeDuringGame(on); });
            };
            chkLiquid.CheckedChanged += delegate { if (!updatingUi) { bool on = chkLiquid.Checked; work.Add(delegate { Put(2, on ? "1" : "0", "liquid cooling " + (on ? "on" : "off")); }); } };
            cmbPump.SelectedIndexChanged += delegate
            {
                if (updatingUi || cmbPump.SelectedIndex < 0) return;
                string sp = (string)cmbPump.SelectedItem;
                work.Add(delegate { Put(3, sp, "pump speed " + sp); });
            };
            // Disabled controls get no mouse messages, so their tooltip is shown from the group box.
            grpCool.MouseMove += delegate(object s, MouseEventArgs e)
            {
                Control c = grpCool.GetChildAtPoint(e.Location);
                if (c != null && !c.Enabled && c.Tag is string)
                {
                    if (tipShownFor != c) { tip.Show((string)c.Tag, grpCool, e.X + 12, e.Y + 18, 4000); tipShownFor = c; }
                }
                else if (tipShownFor != null) { tip.Hide(grpCool); tipShownFor = null; }
            };
            grpCool.MouseLeave += delegate { if (tipShownFor != null) { tip.Hide(grpCool); tipShownFor = null; } };

            // RedCast server options. These stay enabled while a game runs (grpDisplay is the one that locks).
            grpServer = Group("RedCast server", 490, 150);
            chkFanLocked = Chk(grpServer, "Keep the fan running while the phone is locked", 10, 20);
            chkPhonePads = Chk(grpServer, "Controllers connected to the phone play the game", 10, 44);
            chkVpad = Chk(grpServer, "Shoulder triggers act as gamepad buttons", 10, 68);
            tip.SetToolTip(chkVpad, "Creates a gamepad on the game screen. The triggers only react while a game session runs.");
            lblTrigLeft = Lbl(grpServer, "Left", 28, 97);
            cmbTrigLeft = new ComboBox(); cmbTrigLeft.DropDownStyle = ComboBoxStyle.DropDownList;
            cmbTrigLeft.Items.AddRange(Logic.Triggers); cmbTrigLeft.SetBounds(60, 93, 70, 22); grpServer.Controls.Add(cmbTrigLeft);
            lblTrigRight = Lbl(grpServer, "Right", 140, 97);
            cmbTrigRight = new ComboBox(); cmbTrigRight.DropDownStyle = ComboBoxStyle.DropDownList;
            cmbTrigRight.Items.AddRange(Logic.Triggers); cmbTrigRight.SetBounds(180, 93, 70, 22); grpServer.Controls.Add(cmbTrigRight);
            btnSrvStatus = new Button(); btnSrvStatus.Text = "Server status"; btnSrvStatus.SetBounds(290, 92, 100, 24); grpServer.Controls.Add(btnSrvStatus);
            chkPerf = Chk(grpServer, "Performance mode for the game", 10, 124);
            tip.SetToolTip(chkPerf, "Makes the phone treat the game on the game screen like a cast game, so its performance mode applies. A RedMagic cast that is already running is left alone.");
            cmbPerfMode = new ComboBox(); cmbPerfMode.DropDownStyle = ComboBoxStyle.DropDownList;
            cmbPerfMode.Items.AddRange(new object[] { "Game's own setting", "Eco", "Balance", "Rise", "Diablo (not supported yet)" });   // same order as Logic.PerfModes; the server treats diablo as "game" for now
            cmbPerfMode.SetBounds(230, 121, 160, 22); grpServer.Controls.Add(cmbPerfMode);
            Label lblNoServer = Lbl(grpServer, "Needs bin\\scrcpy-server-redcast (not installed)", 10, 22);
            lblNoServer.ForeColor = SystemColors.GrayText;
            bool serverThere = ServerInstalled();
            chkFanLocked.Visible = serverThere; chkPhonePads.Visible = serverThere; btnSrvStatus.Visible = serverThere;
            chkVpad.Visible = serverThere; cmbTrigLeft.Visible = serverThere; cmbTrigRight.Visible = serverThere;
            lblTrigLeft.Visible = serverThere; lblTrigRight.Visible = serverThere;
            chkPerf.Visible = serverThere; cmbPerfMode.Visible = serverThere;
            lblNoServer.Visible = !serverThere;
            EventHandler serverChanged = delegate
            {
                if (updatingUi) return;
                try
                {
                    UpdateTrigEnabled();
                    UpdatePerfEnabled();
                    SaveSettings();     // always a saved preference; the phone is only written while a game from this panel runs
                    UpdateNote();
                    if (!IsRunning() && !starting) return;   // while starting the item is queued behind StartSequence and re-checks
                    PlayOptions so = ReadOptions();
                    work.Add(delegate { if (IsRunning()) WriteServerConf(so); });
                }
                catch (Exception ex) { Log("server options: " + ex.Message); }
            };
            chkFanLocked.CheckedChanged += serverChanged;
            chkPhonePads.CheckedChanged += serverChanged;
            chkVpad.CheckedChanged += serverChanged;
            cmbTrigLeft.SelectedIndexChanged += serverChanged;
            cmbTrigRight.SelectedIndexChanged += serverChanged;
            chkPerf.CheckedChanged += serverChanged;
            cmbPerfMode.SelectedIndexChanged += serverChanged;
            btnSrvStatus.Click += delegate
            {
                if (srvStatusPending || closing) return;
                srvStatusPending = true;
                work.Add(delegate
                {
                    try { ReadServerStatus(); }
                    finally { srvStatusPending = false; }
                });
            };

            // Clip-on cooler options: same enable/hide rules as the RedCast server group (it needs the same server file).
            grpCooler = Group("Clip-on cooler", 644, 126);
            chkCooler = Chk(grpCooler, "Control the clip-on cooler", 10, 20);
            chkCoolerPower = Chk(grpCooler, "Cooler on", 220, 20);
            radCoolerSmart = new RadioButton(); radCoolerSmart.Text = "Smart (follows phone temperature)"; radCoolerSmart.AutoSize = true;
            radCoolerSmart.Location = new Point(10, 44); grpCooler.Controls.Add(radCoolerSmart);
            radCoolerFixed = new RadioButton(); radCoolerFixed.Text = "Fixed level"; radCoolerFixed.AutoSize = true;
            radCoolerFixed.Location = new Point(10, 68); grpCooler.Controls.Add(radCoolerFixed);
            numCoolerLevel = Num(grpCooler, 110, 66, 0, Logic.CoolerMaxLevel);
            numCoolerLevel.Value = Logic.CoolerMaxLevel;
            Label lblCoolerNote = new Label(); lblCoolerNote.AutoSize = false; lblCoolerNote.SetBounds(10, 94, 380, 28);
            lblCoolerNote.Text = "Pair and connect the cooler in its own app first. After a phone restart, open any game on the phone screen once.";
            lblCoolerNote.ForeColor = SystemColors.GrayText; lblCoolerNote.Font = new Font(Font.FontFamily, 7.5f);
            grpCooler.Controls.Add(lblCoolerNote);
            Label lblNoCooler = Lbl(grpCooler, "Needs bin\\scrcpy-server-redcast (not installed)", 10, 22);
            lblNoCooler.ForeColor = SystemColors.GrayText;
            chkCooler.Visible = serverThere; chkCoolerPower.Visible = serverThere; radCoolerSmart.Visible = serverThere;
            radCoolerFixed.Visible = serverThere; numCoolerLevel.Visible = serverThere; lblCoolerNote.Visible = serverThere;
            lblNoCooler.Visible = !serverThere;
            radCoolerSmart.Checked = true;
            UpdateCoolerEnabled();
            EventHandler coolerChanged = delegate(object sender, EventArgs ev)
            {
                if (updatingUi) return;
                try
                {
                    RadioButton rb = sender as RadioButton;
                    if (rb != null && !rb.Checked) return;      // a radio pair fires twice: react to the one that became checked
                    UpdateCoolerEnabled();
                    SaveSettings();
                    bool justTicked = chkCooler.Checked && !coolerTicked;
                    coolerTicked = chkCooler.Checked;
                    if (!IsRunning() && !starting) return;      // while starting the item is queued behind StartSequence and re-checks
                    PlayOptions co = ReadOptions();
                    work.Add(delegate
                    {
                        if (!IsRunning()) return;
                        if (justTicked) StartCoolerService();
                        WriteServerConf(co);
                    });
                }
                catch (Exception ex) { Log("cooler options: " + ex.Message); }
            };
            chkCooler.CheckedChanged += coolerChanged;
            chkCoolerPower.CheckedChanged += coolerChanged;
            radCoolerSmart.CheckedChanged += coolerChanged;
            radCoolerFixed.CheckedChanged += coolerChanged;
            numCoolerLevel.ValueChanged += coolerChanged;

            lblNote = new Label(); lblNote.AutoSize = false; lblNote.SetBounds(14, 774, 396, 16);
            lblNote.Text = "Note: the phone's fan stops while the phone is locked.";
            lblNote.ForeColor = SystemColors.GrayText; lblNote.Font = new Font(Font.FontFamily, 7.5f);
            Controls.Add(lblNote);

            chkStatus = new CheckBox(); chkStatus.Text = "Show phone status"; chkStatus.AutoSize = true; chkStatus.Location = new Point(14, 794); Controls.Add(chkStatus);
            lblStatus = new Label(); lblStatus.AutoSize = false; lblStatus.SetBounds(14, 818, 396, 18); lblStatus.Text = "Phone status: off"; Controls.Add(lblStatus);
            statusTimer = new System.Windows.Forms.Timer(); statusTimer.Interval = 5000;
            statusTimer.Tick += delegate { PollStatus(); };
            chkStatus.CheckedChanged += delegate
            {
                if (chkStatus.Checked) { lblStatus.Text = "Phone status: reading..."; statusTimer.Start(); PollStatus(); }
                else { statusTimer.Stop(); lblStatus.Text = "Phone status: off"; }
            };

            logBox = new TextBox(); logBox.Multiline = true; logBox.ReadOnly = true; logBox.ScrollBars = ScrollBars.Vertical;
            logBox.WordWrap = true; logBox.BackColor = SystemColors.Window;
            logBox.SetBounds(10, 842, 400, 160); Controls.Add(logBox);
        }

        bool ServerInstalled()
        {
            try { return File.Exists(serverPath); } catch { return false; }
        }

        // The RedMagic-only groups. Only whether they can be used follows the phone, never their ticks: SaveSettings() stores the ticks.
        void UpdatePhoneKindUi()
        {
            bool other = kind == PhoneKind.Other;
            string suffix = other ? " (RedMagic phones only)" : "";
            grpCool.Text = "Cooling" + suffix;
            grpServer.Text = "RedCast server" + suffix;
            grpCooler.Text = "Clip-on cooler" + suffix;
            SetAvailable(chkFanMax, !other);
            SetAvailable(chkAuto, !other);
            bool serverUsable = Logic.UseRedCastServer(ServerInstalled(), kind) && !closing;
            grpServer.Enabled = serverUsable;
            grpCooler.Enabled = serverUsable;
            grpCool.Enabled = !closing;
            UpdateNote();
        }

        // The fan note is shown only when the fan will stop on lock: no RedCast server, or "keep the fan running" unticked.
        // The two trigger lists are usable only while the trigger checkbox is ticked.
        void UpdateTrigEnabled()
        {
            bool on = chkVpad.Checked;
            cmbTrigLeft.Enabled = on; cmbTrigRight.Enabled = on;
            lblTrigLeft.Enabled = on; lblTrigRight.Enabled = on;
        }

        // The performance-mode list is usable only while its checkbox is ticked.
        void UpdatePerfEnabled()
        {
            cmbPerfMode.Enabled = chkPerf.Checked;
        }

        // The other cooler controls work only while cooler control is ticked; the level box only in fixed mode.
        void UpdateCoolerEnabled()
        {
            bool on = chkCooler.Checked;
            chkCoolerPower.Enabled = on;
            radCoolerSmart.Enabled = on;
            radCoolerFixed.Enabled = on;
            numCoolerLevel.Enabled = on && radCoolerFixed.Checked;
        }

        void UpdateNote()
        {
            lblNote.Visible = kind != PhoneKind.Other && (!ServerInstalled() || !chkFanLocked.Checked);
        }

        static string SettingsDir()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RedCastPlay");
        }

        GroupBox Group(string text, int y, int h)
        {
            GroupBox g = new GroupBox(); g.Text = text; g.SetBounds(10, y, 400, h); Controls.Add(g); return g;
        }
        Label Lbl(Control parent, string text, int x, int y)
        {
            Label l = new Label(); l.Text = text; l.AutoSize = true; l.Location = new Point(x, y); parent.Controls.Add(l); return l;
        }
        CheckBox Chk(Control parent, string text, int x, int y)
        {
            CheckBox c = new CheckBox(); c.Text = text; c.AutoSize = true; c.Location = new Point(x, y); parent.Controls.Add(c); return c;
        }
        NumericUpDown Num(Control parent, int x, int y, int min, int max)
        {
            NumericUpDown n = new NumericUpDown(); n.Minimum = min; n.Maximum = max; n.SetBounds(x, y, 60, 22); parent.Controls.Add(n); return n;
        }

        void ShowOptions(PlayOptions o)
        {
            txtApp.Text = o.AppName;
            int i = Array.IndexOf(Logic.Resolutions, o.Resolution);
            cmbRes.SelectedIndex = i < 0 ? 0 : i;
            chkFull.Checked = o.Fullscreen;
            chkPad.Checked = o.Gamepad;
            chkScreenOff.Checked = o.ScreenOff;
            numFps.Value = Math.Max(numFps.Minimum, Math.Min(numFps.Maximum, o.MaxFps));
            numBitrate.Value = Math.Max(numBitrate.Minimum, Math.Min(numBitrate.Maximum, o.BitrateMbit));
            txtExtra.Text = o.Extra;
            chkAuto.Checked = o.AutoCooling;
            chkKeep.Checked = o.KeepGame;
            chkMouse.Checked = o.MouseLock;
            chkKeyboard.Checked = o.KeyboardUhid;
            chkVsync.Checked = o.Vsync;
            bool was = updatingUi;
            updatingUi = true;
            try { chkFanMax.Checked = o.FanMax; chkFanLocked.Checked = o.FanLocked; chkPhonePads.Checked = o.PhonePads; chkBypass.Checked = o.ChargeBypass;
                chkVpad.Checked = o.Vpad;
                int tl = Array.IndexOf(Logic.Triggers, o.TrigLeft), tr = Array.IndexOf(Logic.Triggers, o.TrigRight);
                cmbTrigLeft.SelectedIndex = tl < 0 ? Array.IndexOf(Logic.Triggers, "LT") : tl;
                cmbTrigRight.SelectedIndex = tr < 0 ? Array.IndexOf(Logic.Triggers, "RT") : tr;
                chkPerf.Checked = o.Perf;
                int pm = Array.IndexOf(Logic.PerfModes, Logic.SafePerfMode(o.PerfMode));
                cmbPerfMode.SelectedIndex = pm < 0 ? 0 : pm;
                chkCooler.Checked = o.Cooler;
                chkCoolerPower.Checked = o.CoolerPower;
                if (o.CoolerMode == "fixed") radCoolerFixed.Checked = true; else radCoolerSmart.Checked = true;
                numCoolerLevel.Value = Math.Max(numCoolerLevel.Minimum, Math.Min(numCoolerLevel.Maximum, Logic.ClampCoolerLevel(o.CoolerLevel)));
            }
            finally { updatingUi = was; }
            coolerTicked = chkCooler.Checked;
            UpdateCoolerEnabled();
            UpdateTrigEnabled();
            UpdatePerfEnabled();
            UpdateNote();
        }

        PlayOptions ReadOptions()
        {
            PlayOptions o = new PlayOptions();
            o.AppName = txtApp.Text.Trim();
            o.Resolution = cmbRes.SelectedItem == null ? Logic.Resolutions[0] : (string)cmbRes.SelectedItem;
            o.Fullscreen = chkFull.Checked;
            o.Gamepad = chkPad.Checked;
            o.ScreenOff = chkScreenOff.Checked;
            o.MaxFps = (int)numFps.Value;
            o.BitrateMbit = (int)numBitrate.Value;
            o.Extra = txtExtra.Text.Trim();
            o.AutoCooling = chkAuto.Checked;
            o.KeepGame = chkKeep.Checked;
            o.MouseLock = chkMouse.Checked;
            o.KeyboardUhid = chkKeyboard.Checked;
            o.Vsync = chkVsync.Checked;
            o.FanMax = chkFanMax.Checked;
            o.FanLocked = chkFanLocked.Checked;
            o.PhonePads = chkPhonePads.Checked;
            o.ChargeBypass = chkBypass.Checked;
            o.Vpad = chkVpad.Checked;
            o.TrigLeft = cmbTrigLeft.SelectedItem == null ? "LT" : Logic.SafeTrigger((string)cmbTrigLeft.SelectedItem);
            o.TrigRight = cmbTrigRight.SelectedItem == null ? "RT" : Logic.SafeTrigger((string)cmbTrigRight.SelectedItem);
            o.Perf = chkPerf.Checked;
            o.PerfMode = cmbPerfMode.SelectedIndex < 0 ? "game" : Logic.PerfModes[cmbPerfMode.SelectedIndex];
            o.Cooler = chkCooler.Checked;
            o.CoolerPower = chkCoolerPower.Checked;
            o.CoolerMode = radCoolerFixed.Checked ? "fixed" : "smart";
            o.CoolerLevel = Logic.ClampCoolerLevel((int)numCoolerLevel.Value);
            return o;
        }

        void SaveSettings()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(settingsPath));
                File.WriteAllText(settingsPath, Logic.OptionsToText(ReadOptions()), new UTF8Encoding(false));
            }
            catch (Exception ex) { Log("could not save settings: " + ex.Message); }
        }

        // v = values of Logic.CoolKeys; read = false before the phone was ever read.
        void ApplyCooling(string[] v, bool read) { ApplyCooling(v, read, false); }

        // failed = the read itself failed (adb error or timeout), as opposed to a read that returned nothing for a key.
        void ApplyCooling(string[] v, bool read, bool failed)
        {
            if (read) { coolingRead = true; coolingFailed = failed; }
            updatingUi = true;
            try
            {
                SetAvailable(chkFan, Logic.Has(v[0]));
                chkFan.Checked = Logic.IsOn(v[0]);
                SetAvailable(chkLiquid, Logic.Has(v[2]));
                chkLiquid.Checked = Logic.IsOn(v[2]);
                SetAvailable(cmbPump, Logic.Has(v[3]));
                lblPump.Enabled = cmbPump.Enabled;
                cmbPump.SelectedIndex = Array.IndexOf(Logic.PumpSpeeds, v[3].Trim());
                // The box is the saved preference: only its availability follows the phone, never its tick.
                SetAvailable(chkBypass, v.Length > Logic.BypassIndex && Logic.Has(v[Logic.BypassIndex]));
                UpdatePhoneKindUi();
            }
            finally { updatingUi = false; }
        }

        void SetAvailable(Control c, bool available)
        {
            c.Enabled = available;
            c.Tag = available ? null : (coolingFailed ? CouldNotRead : (coolingRead ? NotAvailable : NotReadYet));
        }

        void SetRunningUi()
        {
            bool running = IsRunning();
            btnStart.Enabled = !running && !starting && !closing && !picking;
            btnStop.Enabled = running && !closing;
            btnPick.Enabled = !running && !starting && !closing && !picking;
            grpDisplay.Enabled = !running && !starting;
            txtApp.Enabled = !running && !starting;
            if (closing)
            {
                UpdatePhoneKindUi();
                btnSrvStatus.Enabled = false;
            }
        }

        void Log(string line)
        {
            string text = DateTime.Now.ToString("HH:mm:ss") + "  " + line;
            if (Thread.CurrentThread.ManagedThreadId != uiThreadId)
            {
                // Off the UI thread: when the window is gone the line is dropped instead of touching controls.
                if (!IsHandleCreated || IsDisposed || Disposing) return;
                UI(delegate { AppendLog(text); });
                return;
            }
            AppendLog(text);
        }

        void AppendLog(string text)
        {
            if (logBox == null || logBox.IsDisposed) return;
            logLines.Add(text);
            if (logLines.Count > 250)
            {
                logLines.RemoveRange(0, logLines.Count - 200);
                logBox.Text = string.Join("\r\n", logLines.ToArray()) + "\r\n";
                logBox.SelectionStart = logBox.TextLength;
                logBox.ScrollToCaret();
            }
            else logBox.AppendText(text + "\r\n");
        }

        void UI(MethodInvoker a)
        {
            try { if (IsHandleCreated && !IsDisposed) BeginInvoke(a); }
            catch (InvalidOperationException) { }
        }

        void Warn(string message)
        {
            Log(message);
            UI(delegate { MessageBox.Show(this, message, "RedCast Play", MessageBoxButtons.OK, MessageBoxIcon.Warning); });
        }

        // ---------------- Start / Stop / Close ----------------
        void OnStart()
        {
            if (starting || IsRunning() || picking)
            {
                MessageBox.Show(this, "scrcpy is already running from this panel.", "RedCast Play", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            PlayOptions o = ReadOptions();
            string why = Logic.CheckAppName(o.AppName);
            if (why != null) { MessageBox.Show(this, why, "RedCast Play", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            string badExtra = Logic.CheckExtra(o.Extra);
            if (badExtra != null) { MessageBox.Show(this, badExtra, "RedCast Play", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            SaveSettings();
            keepGameRun = o.KeepGame;
            starting = true;
            SetRunningUi();
            work.Add(delegate
            {
                try { StartSequence(o); }
                finally { UI(delegate { starting = false; SetRunningUi(); }); }
            });
        }

        // Worker thread.
        void StartSequence(PlayOptions o)
        {
            string other = OtherCastRunning();
            if (other != null) { Warn(other + " Only one cast program at a time: close it first."); return; }
            if (!SelectPhone(true)) { Log("start cancelled: no phone chosen"); return; }
            string st = FirstLine(Adb("get-state"));
            if (st != "device") { Warn("No phone ready over adb (adb says: " + st + "). Connect the phone by USB and allow USB debugging."); return; }

            bool badRead;
            string[] v = ReadCooling(out badRead);
            // Retry an earlier restore that did not complete; the values it wrote are the ones to remember now.
            if (remembered != null && RestoreCooling()) v = ReadCooling(out badRead);
            startValues = (string[])v.Clone();
            UI(delegate { ApplyCooling(v, true, badRead); });
            if (kind == PhoneKind.Other) Log("not a RedMagic phone: cooling, charge bypass and the RedCast server are skipped");
            else if ((o.AutoCooling || o.ChargeBypass) && !CanRemember()) Log("cooling left alone: another phone's cooling values still wait to be restored");
            else if (o.AutoCooling || o.ChargeBypass)
            {
                // Keys Start will change: fan on, liquid cooling on, the fan mode only when "Fan at maximum" is ticked
                // (all three only with auto cooling), and charge bypass whenever it is ticked.
                bool[] change = new bool[Logic.CoolKeys.Length];
                change[0] = o.AutoCooling && CanChange(v[0]);
                change[2] = o.AutoCooling && CanChange(v[2]);
                change[1] = o.AutoCooling && o.FanMax && CanChange(v[1]);
                change[Logic.BypassIndex] = o.ChargeBypass && CanChange(v[Logic.BypassIndex]);
                if (o.ChargeBypass && !change[Logic.BypassIndex]) Log("charge bypass not available on this phone");
                StartRemembering();
                bool any = false;
                for (int i = 0; i < change.Length; i++)
                {
                    // Values that are already remembered (failed earlier restore) are never overwritten with the current phone values.
                    if (change[i] && remembered[i] == null) remembered[i] = v[i].Trim();
                    if (remembered[i] != null) any = true;
                }
                if (!any) remembered = null;
                SaveRestoreFile();      // on disk before the first change
                if (remembered != null) Log("cooling remembered: " + Describe(remembered));
                if (change[0]) Put(0, "1", "fan on (game)");
                if (change[1]) Put(1, "0", "fan at maximum (game)");
                if (change[2]) Put(2, "1", "liquid cooling on (game)");
                if (change[Logic.BypassIndex]) WriteBypass(true);
                bool badNow;
                string[] now = ReadCooling(out badNow);
                UI(delegate { ApplyCooling(now, true, badNow); });
            }
            if (closing) { RestoreCooling(); return; }

            if (Logic.UseRedCastServer(ServerInstalled(), kind))
            {
                if (o.Cooler) StartCoolerService();     // before the config, so the phone side can reach the cooler service
                WriteServerConf(o);                     // a failure is logged, the launch goes on
            }

            // The window may have been closed while the steps above ran: do not launch, undo what was done.
            if (closing) { RestoreCooling(); RemoveServerConf(); return; }

            string args = Logic.BuildScrcpyArgs(o);
            if (o.MouseLock && Logic.ExtraHasMouse(o.Extra)) Log("mouse mode taken from Extra options");
            if (o.KeyboardUhid && Logic.ExtraHasKeyboard(o.Extra)) Log("keyboard mode taken from Extra options");
            Log("picture sync to monitor: " + (Logic.VsyncEnv(o) != null ? "on" : "off"));
            Log("starting scrcpy " + args);
            try { LaunchScrcpy(args, Logic.VsyncEnv(o)); }
            catch (Exception ex)
            {
                lock (procLock) scrcpy = null;
                Warn("scrcpy could not be started: " + ex.Message);
                RestoreCooling();
                RemoveServerConf();
                RefreshCooling();
            }
        }

        const string StopWarning = "Stopping closes the game on the phone. Unsaved progress is lost. Stop?";

        void OnStop()
        {
            if (IsRunning() && !keepGameRun
                && MessageBox.Show(this, StopWarning, "RedCast Play", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            btnStop.Enabled = false;
            work.Add(delegate
            {
                StopScrcpy();
                RestoreCooling();
                RemoveServerConf();
                RefreshCooling();
                UI(SetRunningUi);
            });
        }

        void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            if (closeReady) return;
            if (e.CloseReason == CloseReason.WindowsShutDown || e.CloseReason == CloseReason.TaskManagerClosing)
            {
                // No dialog, no cancel. Unrestored cooling values stay in restore.txt and are restored at the next panel start.
                closing = true; closeReady = true;
                try { SaveSettings(); statusTimer.Stop(); } catch { }
                return;
            }
            e.Cancel = true;
            if (closing) return;
            if ((IsRunning() || starting) && !keepGameRun
                && MessageBox.Show(this, StopWarning, "RedCast Play", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            closing = true;
            SaveSettings();
            statusTimer.Stop();
            SetRunningUi();
            Log("closing: stopping scrcpy and restoring cooling first...");
            work.Add(delegate
            {
                try { StopScrcpy(); RestoreCooling(); RemoveServerConf(); }
                catch (Exception ex) { Log("while closing: " + ex.Message); }
                UI(delegate { closeReady = true; Close(); });
            });
        }

        bool IsRunning()
        {
            Process p = scrcpy;
            if (p == null) return false;
            try { return !p.HasExited; } catch { return false; }
        }

        // Worker thread. Graceful first (window close), Kill only as the last resort.
        void StopScrcpy()
        {
            Process p = scrcpy;
            if (p == null || !IsRunning()) return;
            Log("asking scrcpy to close its window");
            bool asked = false;
            try { p.Refresh(); asked = p.CloseMainWindow(); } catch { }
            if (!asked)
            {
                foreach (KeyValuePair<IntPtr, KeyValuePair<uint, string>> w in Native.Windows())
                    if (w.Value.Key == (uint)p.Id) { Native.PostMessage(w.Key, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero); asked = true; }
            }
            if (!asked) Log("scrcpy has no window yet");
            if (!p.WaitForExit(5000))
            {
                Log("scrcpy did not close within 5 s; it had to be ended (Kill)");
                try { p.Kill(); p.WaitForExit(3000); }
                catch (Exception ex) { Log("could not end scrcpy: " + ex.Message); }
            }
        }

        // ---------------- the one scrcpy helper ----------------
        void LaunchScrcpy(string args, string vsyncEnv)
        {
            ProcessStartInfo psi = new ProcessStartInfo(scrcpyPath, args);
            psi.UseShellExecute = false; psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.UTF8; psi.StandardErrorEncoding = Encoding.UTF8;
            psi.WorkingDirectory = dir;
            psi.EnvironmentVariables["ADB"] = adbPath;
            if (vsyncEnv != null) psi.EnvironmentVariables["SDL_RENDER_VSYNC"] = vsyncEnv;
            else psi.EnvironmentVariables.Remove("SDL_RENDER_VSYNC");   // do not inherit it from the panel's own environment
            SetPhone(psi, serial);
            if (kind == PhoneKind.Other) psi.EnvironmentVariables.Remove("SCRCPY_SERVER_PATH");   // scrcpy's own server
            else if (ServerInstalled())
            {
                psi.EnvironmentVariables["SCRCPY_SERVER_PATH"] = serverPath;
                Log("using the RedCast server");
            }
            Process p = new Process();
            p.StartInfo = psi;
            p.EnableRaisingEvents = true;
            DataReceivedEventHandler line = delegate(object s, DataReceivedEventArgs e) { if (!string.IsNullOrEmpty(e.Data)) Log("scrcpy: " + e.Data); };
            p.OutputDataReceived += line;
            p.ErrorDataReceived += line;
            p.Exited += OnScrcpyExited;
            lock (procLock) scrcpy = p;
            p.Start();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            UI(SetRunningUi);
        }

        void OnScrcpyExited(object sender, EventArgs e)
        {
            Process p = (Process)sender;
            string code = "?";
            try { code = p.ExitCode.ToString(CultureInfo.InvariantCulture); } catch { }
            Log("scrcpy ended (exit code " + code + ")");
            if (!closing)
                work.Add(delegate { RestoreCooling(); RemoveServerConf(); RefreshCooling(); });
            UI(delegate
            {
                lock (procLock) { if (scrcpy == p) scrcpy = null; }
                SetRunningUi();
            });
        }

        // ---------------- cooling (worker thread) ----------------
        // failed = true when adb itself failed (an "error:" result, including a timeout); the values are then all "".
        string[] ReadCooling(out bool failed)
        {
            string cmd = "shell \"";
            for (int i = 0; i < Logic.CoolKeys.Length; i++)
                cmd += "echo @" + i + "@$(settings get " + Logic.CoolTables[i] + " " + Logic.CoolKeys[i] + " 2>/dev/null); ";
            string outp = Adb(cmd + Logic.KindQuery + "\"");
            failed = outp.TrimStart().StartsWith("error:", StringComparison.Ordinal);
            if (failed)
            {
                Log("could not read the phone (adb: " + FirstLine(outp) + ")");
                return Logic.ParseMarked("", Logic.CoolKeys.Length);
            }
            string[] all = Logic.ParseMarked(outp, Logic.CoolKeys.Length + 3);
            PhoneKind k = Logic.Classify(all[0], all[5], all[6]);
            if (k != PhoneKind.Unknown) kind = k;       // an unclear answer keeps what is already known about this phone
            if (Logic.IsSafeSerial(all[7])) phoneId = all[7];
            Array.Resize(ref all, Logic.CoolKeys.Length);
            return all;
        }

        // Worker thread. Decides which phone the panel talks to; never called while a game from this panel runs.
        // One ready phone is taken as it is. With several, ask = true shows the list (false = the user cancelled it).
        bool SelectPhone(bool ask)
        {
            List<PhoneEntry> ready = ReadyPhones();
            if (ready.Count > 1)
            {
                foreach (PhoneEntry e in ready) ReadId(e);
                ready = Logic.OnePerPhone(ready);
            }
            string chosen = ready.Count == 1 ? ready[0].Serial : null;
            if (ready.Count > 1)
            {
                if (ask)
                {
                    chosen = AskPhone(ready);
                    if (chosen == null) return false;
                }
                else Log(ready.Count.ToString(CultureInfo.InvariantCulture) + " phones connected: Start and Pick ask which one to use");
            }
            if (chosen != serial) { serial = chosen; phoneId = null; kind = PhoneKind.Unknown; }
            return true;
        }

        List<PhoneEntry> ReadyPhones()
        {
            return Logic.ParseDevices(Adb("devices -l")).FindAll(delegate(PhoneEntry e) { return e.State == "device"; });
        }

        void ReadId(PhoneEntry e)
        {
            string id = FirstLine(Adb(Logic.IdCommand, e.Serial));
            if (Logic.IsSafeSerial(id)) e.Id = id;
        }

        // Worker thread. The phone in use, the same on cable and Wi-Fi. A phone that does not tell its serial number goes by its connection.
        string PhoneId()
        {
            return phoneId ?? serial;
        }

        // Worker thread. The connection that reaches this phone now, null = not connected.
        string FindConnection(string id)
        {
            if (id == PhoneId() && FirstLine(Adb("get-state")) == "device") return serial;
            foreach (PhoneEntry e in ReadyPhones())
            {
                if (e.Serial == id) return e.Serial;
                ReadId(e);
                if (e.Id == id) return e.Serial;
            }
            return null;
        }

        // Worker thread; the list itself runs on the UI thread. null = cancelled.
        string AskPhone(List<PhoneEntry> phones)
        {
            string chosen = null;
            try { Invoke((MethodInvoker)delegate { chosen = ShowPhoneDialog(phones); }); }
            catch (InvalidOperationException) { }       // the window is gone
            return chosen;
        }

        // UI thread.
        string ShowPhoneDialog(List<PhoneEntry> phones)
        {
            if (closing || IsDisposed) return null;
            using (Form dlg = new Form())
            {
                dlg.Text = "Which phone?";
                dlg.FormBorderStyle = FormBorderStyle.FixedDialog;
                dlg.MaximizeBox = false; dlg.MinimizeBox = false; dlg.ShowInTaskbar = false;
                dlg.StartPosition = FormStartPosition.CenterParent;
                dlg.ClientSize = new Size(300, 170);
                ListBox lb = new ListBox(); lb.SetBounds(10, 10, 280, 110); lb.IntegralHeight = false; dlg.Controls.Add(lb);
                foreach (PhoneEntry e in phones) lb.Items.Add((e.Model.Length > 0 ? e.Model : "phone") + "  (" + e.Serial + ")");
                lb.SelectedIndex = Math.Max(0, phones.FindIndex(delegate(PhoneEntry e) { return e.Serial == serial; }));
                Button ok = new Button(); ok.Text = "OK"; ok.SetBounds(134, 132, 75, 27); ok.DialogResult = DialogResult.OK; dlg.Controls.Add(ok);
                Button cancel = new Button(); cancel.Text = "Cancel"; cancel.SetBounds(215, 132, 75, 27); cancel.DialogResult = DialogResult.Cancel; dlg.Controls.Add(cancel);
                dlg.AcceptButton = ok; dlg.CancelButton = cancel;
                lb.DoubleClick += delegate { if (lb.SelectedIndex >= 0) dlg.DialogResult = DialogResult.OK; };
                return dlg.ShowDialog(this) == DialogResult.OK && lb.SelectedIndex >= 0 ? phones[lb.SelectedIndex].Serial : null;
            }
        }

        // remembered holds one phone's values at a time: false while another phone's values still wait to be restored.
        bool CanRemember()
        {
            return remembered == null || rememberedId == PhoneId();
        }

        void StartRemembering()
        {
            if (remembered != null) return;
            remembered = new string[Logic.CoolKeys.Length];
            rememberedId = PhoneId();
        }

        void RefreshCooling()
        {
            if (closing) return;
            string st = FirstLine(Adb("get-state"));
            if (st != "device") return;
            bool bad;
            string[] v = ReadCooling(out bad);
            UI(delegate { ApplyCooling(v, true, bad); });
        }

        // True when the write went through: settings put prints nothing on success, any output (including "error: ...") is a failure.
        bool Put(int index, string value, string what)
        {
            if (!Logic.IsSafeValue(value)) { Log("not written (odd value): " + Logic.CoolKeys[index] + " = " + value); return false; }
            string outp = Adb("shell settings put " + Logic.CoolTables[index] + " " + Logic.CoolKeys[index] + " " + value).Trim();
            Log("phone: " + what + (outp.Length > 0 ? "  (adb: " + FirstLine(outp) + ")" : ""));
            return outp.Length == 0;
        }

        // Worker thread. Writes charge bypass; after writing "1" reads it back once and unticks the box when the phone refused.
        bool WriteBypass(bool on)
        {
            int idx = Logic.BypassIndex;
            bool ok = Put(idx, on ? "1" : "0", "charge bypass " + (on ? "on" : "off"));
            if (!on) return ok;
            if (ok)
            {
                string back = FirstLine(Adb("shell settings get " + Logic.CoolTables[idx] + " " + Logic.CoolKeys[idx]));
                if (back == "1") return true;
                Log("the phone refused charge bypass (charger connected? battery above 20 %?)");
            }
            UI(delegate
            {
                bool was = updatingUi;
                updatingUi = true;
                try { chkBypass.Checked = false; }
                finally { updatingUi = was; }
                SaveSettings();
            });
            return false;
        }

        // Worker thread. The box was toggled: written at once. While a game from this panel runs the original value is
        // remembered (and restored after); with no game it is a plain phone switch and is not restored.
        void ToggleBypass(bool on)
        {
            int idx = Logic.BypassIndex;
            if (IsRunning() && startValues != null && CanChange(startValues[idx]))
            {
                if (!CanRemember()) { Log("charge bypass left alone: another phone's values still wait to be restored"); return; }
                StartRemembering();
                if (remembered[idx] == null) remembered[idx] = startValues[idx].Trim();
                SaveRestoreFile();
            }
            WriteBypass(on);
        }

        // ---------------- app list (Pick...) ----------------
        // UI thread.
        void OnPick()
        {
            try
            {
                if (picking || starting || closing || IsRunning()) return;
                StartFetch(true, delegate(List<AppEntry> r) { if (r != null) ShowPickDialog(r); });
            }
            catch (Exception ex) { Log("pick: " + ex.Message); }
        }

        // UI thread. Queues one fetch on the worker; done(list or null) runs on the UI thread afterwards.
        // choosePhone = from the Pick button: asks which phone when several are connected, and may answer from the last list.
        void StartFetch(bool choosePhone, Action<List<AppEntry>> done)
        {
            List<AppEntry> cached = choosePhone && (DateTime.UtcNow - appCacheTime).TotalMinutes < 5 ? appCache : null;
            string cachedSerial = appCacheSerial;
            picking = true;
            SetRunningUi();
            Log("reading the app list from the phone...");
            work.Add(delegate
            {
                List<AppEntry> r = null;
                bool fromCache = false;
                try
                {
                    if (choosePhone && !SelectPhone(true)) Log("app list not read: no phone chosen");
                    else
                    {
                        fromCache = cached != null && serial != null && serial == cachedSerial;
                        r = fromCache ? cached : FetchApps();
                    }
                }
                catch (Exception ex) { Log("app list: " + ex.Message); }
                string from = serial;
                UI(delegate
                {
                    picking = false;
                    SetRunningUi();
                    try
                    {
                        if (r != null && !fromCache) { appCache = r; appCacheTime = DateTime.UtcNow; appCacheSerial = from; }
                        if (done != null && !closing) done(r);
                    }
                    catch (Exception ex) { Log("pick: " + ex.Message); }
                });
            });
        }

        // Worker thread. User apps sorted by label, or null (reason logged) when nothing usable came back.
        List<AppEntry> FetchApps()
        {
            string st = FirstLine(Adb("get-state"));
            if (st != "device") { Log("app list not read: no phone ready over adb (adb says: " + st + ")"); return null; }
            string other = OtherCastRunning();
            if (other != null) { Log("app list not read: " + other); return null; }
            string failure;
            string text = RunListApps(out failure);
            if (failure != null) { Log("app list not read: " + failure); return null; }
            List<AppEntry> users = new List<AppEntry>();
            foreach (AppEntry e in Logic.ParseAppList(text)) if (!e.IsSystem) users.Add(e);
            users.Sort(delegate(AppEntry x, AppEntry y) { return string.Compare(x.Label, y.Label, StringComparison.CurrentCultureIgnoreCase); });
            if (users.Count == 0) { Log("no apps found"); return null; }
            Log("app list: " + users.Count.ToString(CultureInfo.InvariantCulture) + " apps");
            return users;
        }

        // Worker thread. The small helper for the one-off "scrcpy --list-apps" (stock server, own child only, 40 s limit).
        string RunListApps(out string failure)
        {
            failure = null;
            lock (adbLock)
            {
                Process p = null;
                try
                {
                    ProcessStartInfo psi = new ProcessStartInfo(scrcpyPath, "--list-apps");
                    psi.UseShellExecute = false; psi.CreateNoWindow = true;
                    psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
                    psi.StandardOutputEncoding = Encoding.UTF8; psi.StandardErrorEncoding = Encoding.UTF8;
                    psi.WorkingDirectory = dir;
                    psi.EnvironmentVariables["ADB"] = adbPath;
                    SetPhone(psi, serial);
                    psi.EnvironmentVariables.Remove("SCRCPY_SERVER_PATH");   // the stock server is used for this call
                    StringBuilder sb = new StringBuilder();
                    object sbLock = new object();
                    DataReceivedEventHandler line = delegate(object s, DataReceivedEventArgs e)
                    {
                        if (e.Data != null) lock (sbLock) sb.Append(e.Data).Append('\n');
                    };
                    p = new Process();
                    p.StartInfo = psi;
                    p.OutputDataReceived += line;
                    p.ErrorDataReceived += line;
                    p.Start();
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    DateTime t0 = DateTime.UtcNow;
                    while (!p.WaitForExit(200))
                    {
                        bool timedOut = (DateTime.UtcNow - t0).TotalMilliseconds > 40000;
                        if (timedOut || closing)
                        {
                            try { p.Kill(); p.WaitForExit(3000); } catch { }
                            failure = timedOut ? "scrcpy --list-apps did not answer within 40 s (it was ended)" : "cancelled (closing)";
                            return "";
                        }
                    }
                    p.WaitForExit();    // lets the asynchronous output readers finish
                    string result;
                    lock (sbLock) result = sb.ToString();
                    if (p.ExitCode != 0 && Logic.ParseAppList(result).Count == 0)
                        failure = "scrcpy --list-apps failed (exit code " + p.ExitCode.ToString(CultureInfo.InvariantCulture) + "): " + FirstLine(result);
                    return result;
                }
                catch (Exception ex) { failure = "scrcpy --list-apps could not run: " + ex.Message; return ""; }
                finally { if (p != null) p.Dispose(); }
            }
        }

        // UI thread. Modal list of the user apps; OK puts the chosen label into the app-name box.
        void ShowPickDialog(List<AppEntry> apps)
        {
            if (closing || IsDisposed) return;
            using (Form dlg = new Form())
            {
                dlg.Text = "Pick the game";
                dlg.FormBorderStyle = FormBorderStyle.FixedDialog;
                dlg.MaximizeBox = false; dlg.MinimizeBox = false; dlg.ShowInTaskbar = false;
                dlg.StartPosition = FormStartPosition.CenterParent;
                dlg.ClientSize = new Size(360, 390);
                ListBox lb = new ListBox(); lb.SetBounds(10, 10, 340, 330); lb.IntegralHeight = false; dlg.Controls.Add(lb);
                Button ok = new Button(); ok.Text = "OK"; ok.SetBounds(194, 352, 75, 27); ok.DialogResult = DialogResult.OK; dlg.Controls.Add(ok);
                Button cancel = new Button(); cancel.Text = "Cancel"; cancel.SetBounds(275, 352, 75, 27); cancel.DialogResult = DialogResult.Cancel; dlg.Controls.Add(cancel);
                Button refresh = new Button(); refresh.Text = "Refresh"; refresh.SetBounds(10, 352, 75, 27); dlg.Controls.Add(refresh);
                dlg.AcceptButton = ok; dlg.CancelButton = cancel;
                Action<List<AppEntry>> fill = delegate(List<AppEntry> list)
                {
                    lb.Items.Clear();
                    foreach (AppEntry e in list) lb.Items.Add(e.Label);
                    if (lb.Items.Count > 0) lb.SelectedIndex = 0;
                };
                fill(apps);
                lb.DoubleClick += delegate { if (lb.SelectedItem != null) dlg.DialogResult = DialogResult.OK; };
                refresh.Click += delegate
                {
                    try
                    {
                        if (picking || closing) return;
                        refresh.Enabled = false;
                        StartFetch(false, delegate(List<AppEntry> r)
                        {
                            if (dlg.IsDisposed) return;
                            refresh.Enabled = true;
                            if (r != null) fill(r);
                        });
                    }
                    catch (Exception ex) { Log("pick: " + ex.Message); }
                };
                if (dlg.ShowDialog(this) == DialogResult.OK && lb.SelectedItem != null)
                {
                    txtApp.Text = (string)lb.SelectedItem;
                    SaveSettings();
                }
            }
        }

        // A key Start may change: the phone has it and its current value can be written back later.
        static bool CanChange(string v)
        {
            return Logic.Has(v) && Logic.IsSafeValue(v.Trim());
        }

        // restore.txt mirrors "remembered": written before Start changes anything, removed after a full restore.
        void SaveRestoreFile()
        {
            try
            {
                if (remembered == null) { if (File.Exists(restorePath)) File.Delete(restorePath); return; }
                Directory.CreateDirectory(Path.GetDirectoryName(restorePath));
                File.WriteAllText(restorePath, (rememberedId == null ? "" : "serial=" + rememberedId + "\r\n") + Logic.RestoreToText(remembered), new UTF8Encoding(false));
            }
            catch (Exception ex) { Log("could not save " + restorePath + ": " + ex.Message); }
        }

        // Worker thread. The remembered values are cleared only when every write went through; true = done.
        // They go back only to the phone they came from, whichever phone the panel is using now.
        bool RestoreCooling()
        {
            if (remembered == null) return false;
            if (rememberedId == null)
            {
                // A file from before the serial was saved: it can only have come from a RedMagic.
                if (kind != PhoneKind.RedMagic) { Log("cooling NOT restored yet: connect the RedMagic (kept for a later attempt)"); return false; }
                rememberedId = PhoneId();
            }
            string connection = FindConnection(rememberedId);
            if (connection == null)
            {
                Log("cooling NOT restored: the phone it belongs to is not connected (kept for a later attempt)");
                return false;
            }
            string current = serial;
            serial = connection;
            try { return RestoreRemembered(); }
            finally { serial = current; }
        }

        bool RestoreRemembered()
        {
            string[] r = remembered;
            List<string> failed = new List<string>();
            for (int i = 0; i < r.Length; i++)
            {
                if (r[i] == null) continue;
                string v = Logic.RestoreValueFor(Logic.CoolKeys[i], r[i]);
                if (!Put(i, v, "restore " + Logic.CoolKeys[i] + " = " + v)) failed.Add(Logic.CoolKeys[i]);
            }
            if (failed.Count == 0)
            {
                remembered = null;
                SaveRestoreFile();
                Log("cooling restored");
                return true;
            }
            Log("cooling NOT restored, failed: " + string.Join(", ", failed.ToArray()) + " (kept for a later attempt)");
            return false;
        }

        // Worker thread. "Fan at maximum" changed while a game from this panel runs: write it and remember the original once.
        void FanModeDuringGame(bool on)
        {
            if (!IsRunning() || startValues == null) return;
            if (!CanChange(startValues[1])) { Log("fan mode not available on this phone"); return; }
            if (!CanRemember()) { Log("fan mode left alone: another phone's values still wait to be restored"); return; }
            StartRemembering();
            if (remembered[1] == null) remembered[1] = startValues[1].Trim();
            SaveRestoreFile();
            Put(1, on ? "0" : "1", on ? "fan at maximum" : "fan smart");
        }

        // ---------------- RedCast server config (worker thread) ----------------
        // True when the write went through (the command prints nothing on success; any output, including "error: ...", is a failure).
        bool WriteServerConf(PlayOptions o)
        {
            if (kind == PhoneKind.Other) return false;
            bool smart = o.CoolerMode != "fixed";
            Log("server options: fan while locked " + (o.FanLocked ? "ON" : "OFF") + ", phone controllers " + (o.PhonePads ? "ON" : "OFF")
                + ", triggers " + (o.Vpad ? "ON (left " + Logic.SafeTrigger(o.TrigLeft) + ", right " + Logic.SafeTrigger(o.TrigRight) + ")" : "OFF")
                + ", " + Logic.PerfSummary(o.Perf, o.PerfMode)
                + ", " + Logic.CoolerSummary(o.Cooler, o.CoolerPower, smart, o.CoolerLevel));
            string cmd = Logic.BuildConfCommand(Logic.BuildServerConf(o.FanLocked, o.PhonePads, o.Vpad, o.TrigLeft, o.TrigRight,
                o.Cooler, o.CoolerPower, smart, o.CoolerLevel, o.Perf, o.PerfMode));
            if (cmd == null) { Log("server options NOT written (config text refused)"); return false; }
            confId = PhoneId();
            confOnPhone = true;     // even a failed write may have left the tmp file
            string outp = Adb(cmd).Trim();
            if (outp.Length > 0) { Log("server options NOT written (adb: " + FirstLine(outp) + ")"); return false; }
            return true;
        }

        // Worker thread. Fixed command, no user text. Errors are logged and never stop the caller.
        void StartCoolerService()
        {
            if (kind == PhoneKind.Other) return;
            Log("cooler: asked the cooler app to keep its control service running");
            string outp = Adb(Logic.CoolerServiceCommand).Trim();
            if (outp.StartsWith("error", StringComparison.OrdinalIgnoreCase))
                Log("cooler: the cooler app did not accept the request (adb: " + FirstLine(outp) + ")");
        }

        // After scrcpy has ended and the cooling restore. Only when this panel wrote a config and the phone is connected; never fatal.
        void RemoveServerConf()
        {
            if (!confOnPhone) return;
            string connection = FindConnection(confId);
            if (connection == null) { Log("server options file NOT removed: phone not connected"); return; }
            string outp = Adb(Logic.ConfRemoveCommand, connection).Trim();
            if (outp.Length > 0) { Log("server options file NOT removed (adb: " + FirstLine(outp) + ")"); return; }
            confOnPhone = false;
        }

        // One-off read of the server's status file into the log.
        void ReadServerStatus()
        {
            string outp = Adb(Logic.StatusCommand).Trim();
            if (outp.IndexOf("No such file", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                Log("no status file (the RedCast server is not running)");
                return;
            }
            if (outp.StartsWith("error:")) { Log("server status not read (adb: " + FirstLine(outp) + ")"); return; }
            if (outp.Length == 0) { Log("server status: the status file is empty"); return; }
            Log("server status:");
            foreach (string l in outp.Split('\n'))
            {
                string t = l.Trim();
                if (t.Length > 0) Log("  " + t);
            }
        }

        static string Describe(string[] v)
        {
            List<string> parts = new List<string>();
            for (int i = 0; i < v.Length; i++)
                if (v[i] != null) parts.Add(Logic.CoolKeys[i] + "=" + (v[i].Length == 0 ? "(none)" : v[i]));
            return string.Join(", ", parts.ToArray());
        }

        // ---------------- status line ----------------
        void PollStatus()
        {
            if (!chkStatus.Checked || statusPending || closing) return;
            statusPending = true;
            work.Add(delegate
            {
                try
                {
                    string outp = Adb("shell \"echo @0@$(settings get global game_fan_off_on 2>/dev/null); dumpsys thermalservice\"");
                    string text;
                    if (outp.TrimStart().StartsWith("error: adb timed out")) text = "adb did not answer in time";
                    else if (outp.IndexOf("@0@") < 0) text = "phone not connected";
                    else text = Logic.FormatStatus(Logic.ParseMarked(outp, 1)[0], Logic.ParseThermal(outp));
                    UI(delegate { if (chkStatus.Checked) lblStatus.Text = text; });
                }
                finally { statusPending = false; }
            });
        }

        // ---------------- other cast programs ----------------
        // Detection only: true when a process with this name exists (never touched).
        static bool ProcessRunning(string name)
        {
            try
            {
                Process[] ps = Process.GetProcessesByName(name);
                bool any = ps.Length > 0;
                foreach (Process x in ps) x.Dispose();
                return any;
            }
            catch { return false; }
        }

        string OtherCastRunning()
        {
            Process[] ps = Process.GetProcessesByName("SmartCastStudio");
            bool smart = ps.Length > 0;
            foreach (Process x in ps) x.Dispose();
            if (smart) return "SmartCastStudio is running.";

            if (ProcessRunning("scrcpy")) return "Another scrcpy is running (not started by this panel).";

            int own = Process.GetCurrentProcess().Id;
            foreach (KeyValuePair<IntPtr, KeyValuePair<uint, string>> w in Native.Windows())
            {
                if (!w.Value.Value.StartsWith("RedCast ") || w.Value.Key == (uint)own) continue;
                string name = "";
                try { using (Process x = Process.GetProcessById((int)w.Value.Key)) name = x.ProcessName.ToLowerInvariant(); }
                catch { }
                if (name == "powershell" || name == "pwsh") return "RedCast is running (window \"" + w.Value.Value + "\").";
            }
            return null;
        }

        // ---------------- plumbing ----------------
        void WorkerLoop()
        {
            foreach (Action a in work.GetConsumingEnumerable())
            {
                try { a(); }
                catch (Exception ex)
                {
                    try { Log("error: " + ex.Message); } catch { }
                }
            }
        }

        // adb and scrcpy both take the phone from ANDROID_SERIAL. null leaves the choice to them.
        static void SetPhone(ProcessStartInfo psi, string phoneSerial)
        {
            if (phoneSerial != null) psi.EnvironmentVariables["ANDROID_SERIAL"] = phoneSerial;
        }

        string Adb(string arguments) { return Adb(arguments, serial); }

        // The one adb helper: no console window, output captured, never two at once.
        string Adb(string arguments, string phoneSerial)
        {
            lock (adbLock)
            {
                // Never waits forever: 15 s (30 s for dumpsys), then only this adb client is killed (never the adb server).
                int limitMs = arguments.IndexOf("dumpsys", StringComparison.OrdinalIgnoreCase) >= 0 ? 30000 : 15000;
                Process p = null;
                try
                {
                    ProcessStartInfo psi = new ProcessStartInfo(adbPath, arguments);
                    psi.UseShellExecute = false; psi.CreateNoWindow = true;
                    psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
                    psi.RedirectStandardInput = true;
                    SetPhone(psi, phoneSerial);
                    psi.WorkingDirectory = dir;
                    p = Process.Start(psi);
                    try { p.StandardInput.Close(); } catch { }
                    Task<string> outT = p.StandardOutput.ReadToEndAsync();
                    Task<string> errT = p.StandardError.ReadToEndAsync();
                    if (!p.WaitForExit(limitMs))
                    {
                        try { p.Kill(); p.WaitForExit(2000); } catch { }
                        return "error: adb timed out after " + (limitMs / 1000).ToString(CultureInfo.InvariantCulture) + " s";
                    }
                    string output = outT.Wait(3000) ? outT.Result : "";
                    string err = errT.Wait(3000) ? errT.Result : "";
                    return output + err;
                }
                catch (Exception ex) { return "error: adb failed: " + ex.Message; }
                finally { if (p != null) p.Dispose(); }
            }
        }

        static string FirstLine(string s)
        {
            foreach (string l in (s ?? "").Split('\n')) { string t = l.Trim(); if (t.Length > 0) return t; }
            return "";
        }
    }

    public static class Program
    {
        public static int Main(string[] args)
        {
            string dir = null;
            List<string> unknown = new List<string>();
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--dir" && i + 1 < args.Length) dir = args[++i];
                else if (!string.IsNullOrEmpty(args[i])) unknown.Add(args[i]);
            }
            if (dir == null) { Console.WriteLine("RedCast Play: start it with RedCastPlay.bat (missing --dir <scrcpy folder>)."); return 1; }
            try { dir = Path.GetFullPath(dir.Trim().Trim('"')); }
            catch (Exception ex) { Console.WriteLine("RedCast Play: bad folder " + dir + ": " + ex.Message); return 1; }
            foreach (string f in new string[] { "scrcpy.exe", "adb.exe" })
                if (!File.Exists(Path.Combine(dir, f))) { Console.WriteLine("RedCast Play: " + f + " not found in " + dir); return 1; }

            int rc = 0;
            ThreadStart body = delegate
            {
                try
                {
                    try { Application.EnableVisualStyles(); } catch { }
                    Console.WriteLine("RedCast Play: window open. Close the window (not this console) to stop cleanly.");
                    Application.Run(new PlayForm(dir, unknown));
                }
                catch (Exception ex) { Console.WriteLine("RedCast Play failed: " + ex); rc = 1; }
            };
            if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA) body();
            else
            {
                Thread t = new Thread(body);
                t.SetApartmentState(ApartmentState.STA);
                t.Start();
                t.Join();
            }
            return rc;
        }

        // Server config without its performance-mode lines (the older checks below cover the rest of the text).
        static string BSC(bool fanLocked, bool phonePads, bool vpad, string trigLeft, string trigRight,
            bool coolerOn, bool coolerPower, bool coolerSmart, int coolerLevel)
        {
            string s = Logic.BuildServerConf(fanLocked, phonePads, vpad, trigLeft, trigRight, coolerOn, coolerPower, coolerSmart, coolerLevel, false, "game");
            return s.Substring(0, s.Length - "perf=0\n".Length);
        }

        public static int SelfTest()
        {
            int fails = 0, checks = 0;
            Func<string, string, int> CountOf = delegate(string hay, string needle)
            {
                int c = 0, p = 0;
                while ((p = hay.IndexOf(needle, p, StringComparison.Ordinal)) >= 0) { c++; p += needle.Length; }
                return c;
            };
            Action<bool, string> check = delegate(bool ok, string what)
            {
                checks++;
                if (!ok) { fails++; Console.WriteLine("SelfTest FAILED: " + what); }
            };

            // scrcpy arguments
            PlayOptions o = new PlayOptions(); o.AppName = "Genshin";
            string a = Logic.BuildScrcpyArgs(o);
            check(a == "--new-display=1920x1200 \"--start-app=?Genshin\" --mouse-bind=++++:bhsn --mouse=uhid --keyboard=uhid --fullscreen --gamepad=uhid --video-bit-rate=8M --no-vd-destroy-content", "default args: " + a);
            check(CountOf(a, "--mouse=uhid") == 1, "mouse_lock on: --mouse=uhid once");
            o.MouseLock = false; a = Logic.BuildScrcpyArgs(o);
            check(a.IndexOf("--mouse=") < 0 && a.Contains("--mouse-bind=++++:bhsn"), "mouse_lock off: no --mouse=");
            o.MouseLock = true; o.Extra = "--mouse=sdk"; a = Logic.BuildScrcpyArgs(o);
            check(CountOf(a, "--mouse=") == 1 && a.Contains(" --mouse=sdk") && a.IndexOf("--mouse=uhid") < 0, "extra --mouse=sdk wins: " + a);
            o.Extra = "";
            PlayOptions mo = new PlayOptions(); mo.MouseLock = false;
            check(!Logic.TextToOptions(Logic.OptionsToText(mo)).MouseLock && Logic.TextToOptions(Logic.OptionsToText(new PlayOptions())).MouseLock, "mouse_lock round trip");
            check(Logic.TextToOptions("").MouseLock && Logic.TextToOptions("mouse_lock=maybe\n").MouseLock && Logic.TextToOptions("mouse_lock=\n").MouseLock
                && !Logic.TextToOptions("mouse_lock=0\n").MouseLock, "mouse_lock default on, garbled = default");
            check(CountOf(a, "--keyboard=uhid") == 1 && a.IndexOf("--keyboard=uhid") > a.IndexOf("--mouse-bind"), "keyboard_uhid on: --keyboard=uhid once");
            o.KeyboardUhid = false; a = Logic.BuildScrcpyArgs(o);
            check(a.IndexOf("--keyboard") < 0, "keyboard_uhid off: no --keyboard");
            o.KeyboardUhid = true; o.Extra = "--keyboard=sdk"; a = Logic.BuildScrcpyArgs(o);
            check(CountOf(a, "--keyboard") == 1 && a.Contains(" --keyboard=sdk") && a.IndexOf("--keyboard=uhid") < 0, "extra --keyboard=sdk wins: " + a);
            o.Extra = "--keyboard"; check(Logic.ExtraHasKeyboard(o.Extra) && !Logic.UseKeyboardUhid(o), "bare --keyboard in extra wins");
            o.Extra = "--keyboardx"; check(!Logic.ExtraHasKeyboard(o.Extra) && Logic.UseKeyboardUhid(o), "--keyboardx is not --keyboard");
            o.Extra = "";
            PlayOptions ko = new PlayOptions(); ko.KeyboardUhid = false;
            check(!Logic.TextToOptions(Logic.OptionsToText(ko)).KeyboardUhid && Logic.TextToOptions(Logic.OptionsToText(new PlayOptions())).KeyboardUhid, "keyboard_uhid round trip");
            check(Logic.TextToOptions("").KeyboardUhid && Logic.TextToOptions("keyboard_uhid=maybe\n").KeyboardUhid && Logic.TextToOptions("keyboard_uhid=\n").KeyboardUhid
                && !Logic.TextToOptions("keyboard_uhid=0\n").KeyboardUhid, "keyboard_uhid default on, garbled = default");
            PlayOptions vo = new PlayOptions();
            check(Logic.VsyncEnv(vo) == "1", "vsync env: ticked gives 1");
            vo.Vsync = false;
            check(Logic.VsyncEnv(vo) == null, "vsync env: unticked gives null");
            check(!Logic.TextToOptions(Logic.OptionsToText(vo)).Vsync && Logic.TextToOptions(Logic.OptionsToText(new PlayOptions())).Vsync, "vsync round trip");
            check(Logic.TextToOptions("").Vsync && Logic.TextToOptions("vsync=maybe\n").Vsync && Logic.TextToOptions("vsync=\n").Vsync
                && !Logic.TextToOptions("vsync=0\n").Vsync, "vsync default on, garbled = default");
            o.KeepGame = false; a = Logic.BuildScrcpyArgs(o);
            check(a.IndexOf("--no-vd-destroy-content") < 0 && a.EndsWith("--video-bit-rate=8M"), "keep game off: no flag");
            o.KeepGame = true;
            o.Fullscreen = false; a = Logic.BuildScrcpyArgs(o);
            check(a.IndexOf("--fullscreen") < 0, "fullscreen off");
            o.Gamepad = false; a = Logic.BuildScrcpyArgs(o);
            check(a.IndexOf("--gamepad") < 0, "gamepad off");
            check(a.IndexOf("--turn-screen-off") < 0 && a.IndexOf("--stay-awake") < 0, "screen off default");
            o.ScreenOff = true; a = Logic.BuildScrcpyArgs(o);
            check(a.Contains(" --turn-screen-off --stay-awake"), "screen off on");
            check(a.IndexOf("--max-fps") < 0, "max fps 0 = no flag");
            o.MaxFps = 120; a = Logic.BuildScrcpyArgs(o);
            check(a.Contains(" --max-fps=120"), "max fps 120");
            o.BitrateMbit = 20; a = Logic.BuildScrcpyArgs(o);
            check(a.Contains(" --video-bit-rate=20M"), "bitrate 20");
            o.Resolution = "2560x1440"; a = Logic.BuildScrcpyArgs(o);
            check(a.StartsWith("--new-display=2560x1440 "), "resolution");
            o.Resolution = "1920x1200; x"; a = Logic.BuildScrcpyArgs(o);
            check(a.StartsWith("--new-display=1920x1200 "), "bad resolution falls back");
            o.Extra = "  --no-audio  "; a = Logic.BuildScrcpyArgs(o);
            check(a.EndsWith(" --no-audio"), "extra options");
            o.AppName = " Genshin Impact "; a = Logic.BuildScrcpyArgs(o);
            check(a.Contains(" \"--start-app=?Genshin Impact\" "), "name with space quoted");

            // app name check
            check(Logic.CheckAppName("") != null && Logic.CheckAppName("   ") != null, "empty name refused");
            check(Logic.CheckAppName("Gen\"shin") != null, "quote refused");
            check(Logic.CheckAppName("+Genshin") != null, "leading + refused");
            check(Logic.CheckAppName("Genshin\\") != null, "trailing backslash refused");
            check(Logic.CheckAppName("Genshin Impact") == null, "normal name accepted");

            // extra options filter
            string[] badExtra = { "--kill-adb", "--kill-adb-on", "--power-off", "--seri=X", "--start-a=x", "--new-disp=1x1", "--tcp=1", "-d", "-e", "-Ks", "-s",
                                  "--START-APP=x", "--serial=1", "--no-audio --serial=1", "--max-size 1080", "\"--no-audio\"",
                                  "--kill-adb-on-close", "--start-app=foo", "--new-display=1x1", "-sABC123", "--tcpip=1.2.3.4", "--no-audio --serial abc", "--NO-AUDIO", "--" };
            foreach (string s in badExtra) check(Logic.CheckExtra(s) != null, "extra refused: " + s);
            string[] okExtra = { "", "  ", "--no-audio", "--max-size=1080 --print-fps", "--video-codec=h265", "--video-buffer=10 --no-audio" };
            foreach (string s in okExtra) check(Logic.CheckExtra(s) == null, "extra accepted: " + s);
            check(Logic.CheckExtra(null) == null, "extra null accepted");
            string hint = Logic.CheckExtra("--max-size 1080");
            check(hint != null && hint.Contains("write --max-size=1080"), "bare value token gets a hint: " + hint);
            string msg = Logic.CheckExtra("--no-audio --Kill-Adb-On-Close");
            check(msg != null && msg.Contains("--Kill-Adb-On-Close"), "extra message names the token: " + msg);

            // on/off
            string[] onCases = { "1", "3", "100" }, offCases = { "0", "-3", "-100", "null", "", " 0\r" };
            foreach (string s in onCases) check(Logic.IsOn(s), "IsOn(" + s + ")");
            foreach (string s in offCases) check(!Logic.IsOn(s), "!IsOn(" + s + ")");
            check(!Logic.Has("null") && !Logic.Has("") && !Logic.Has(null) && Logic.Has("0") && Logic.Has("fast"), "Has");

            // restore rule
            check(Logic.RestoreValue("100") == "0" && Logic.RestoreValue("-100") == "0", "restore 100/-100 -> 0");
            check(Logic.RestoreValue("1") == "1" && Logic.RestoreValue("0") == "0" && Logic.RestoreValue("-2") == "-2" && Logic.RestoreValue("fast") == "fast", "restore keeps other values");
            check(Logic.RestoreValueFor("fan_state_of_manual", "100") == "0" && Logic.RestoreValueFor("fan_state_of_manual", "-100") == "0"
                && Logic.RestoreValueFor("liquid_cooling_main_switch", "100") == "0" && Logic.RestoreValueFor("liquid_cooling_main_switch", "-100") == "0", "100/-100 -> 0 for fan and liquid switch");
            check(Logic.RestoreValueFor("fan_state_of_mode", "100") == "100" && Logic.RestoreValueFor("fan_state_of_mode", "-100") == "-100"
                && Logic.RestoreValueFor("liquid_cooling_flow_speed_mode", "100") == "100" && Logic.RestoreValueFor("fan_state_of_mode", " 1 ") == "1", "100/-100 kept for fan mode and pump");
            string[] rem = new string[] { "100", null, "1", null };
            string[] rem2 = Logic.TextToRestore(Logic.RestoreToText(rem));
            check(rem2 != null && rem2[0] == "100" && rem2[1] == null && rem2[2] == "1" && rem2[3] == null, "restore file round trip");
            check(Logic.RestoreToText(rem).IndexOf("fan_state_of_mode") < 0, "restore file lists only changed keys");
            check(Logic.TextToRestore("") == null && Logic.TextToRestore("junk\nfan_state_of_mode=1; reboot\nother=1") == null, "restore file junk ignored");
            string[] rem3 = Logic.TextToRestore("fan_state_of_manual=1\nfan_state_of_mode=Null\nliquid_cooling_main_switch=NULL\nliquid_cooling_flow_speed_mode=\n");
            check(rem3 != null && rem3[0] == "1" && rem3[1] == null && rem3[2] == null && rem3[3] == null, "restore file drops null and empty values");
            check(Logic.TextToRestore("fan_state_of_mode=null\nliquid_cooling_main_switch=\n") == null, "restore file with only null/empty entries is empty");
            check(Logic.IsSafeValue("fast") && Logic.IsSafeValue("-2") && !Logic.IsSafeValue("1; reboot") && !Logic.IsSafeValue(""), "safe values");

            // which phone the restore file belongs to (made-up serials)
            string serialText = "serial=TEST123\r\n" + Logic.RestoreToText(rem);
            check(Logic.RestoreSerial(serialText) == "TEST123" && Logic.TextToRestore(serialText)[0] == "100", "restore file with a serial");
            check(Logic.RestoreSerial(Logic.RestoreToText(rem)) == null && Logic.RestoreSerial("") == null && Logic.RestoreSerial("serial=a b\n") == null, "restore file without a usable serial");

            // phone kind: Other only on a clear "no" to everything
            check(Logic.Classify("null", "rc0", "realme") == PhoneKind.Other, "ordinary phone");
            check(Logic.Classify("0", "rc0", "nubia") == PhoneKind.RedMagic && Logic.Classify("null", "package:cn.nubia.touping rc0", "nubia") == PhoneKind.RedMagic, "RedMagic by fan key or cast app");
            check(Logic.Classify("null", "rc0", "nubia") == PhoneKind.Unknown && Logic.Classify("null", "rc0", "ZTE") == PhoneKind.Unknown, "nubia without either stays unknown");
            check(Logic.Classify("", "", "") == PhoneKind.Unknown && Logic.Classify(null, null, null) == PhoneKind.Unknown && Logic.Classify("", "rc0", "realme") == PhoneKind.Unknown
                && Logic.Classify("null", "rc1", "realme") == PhoneKind.Unknown && Logic.Classify("null", "", "realme") == PhoneKind.Unknown && Logic.Classify("null", "rc0", "") == PhoneKind.Unknown, "missing answers stay unknown");
            check(Logic.UseRedCastServer(true, PhoneKind.RedMagic) && Logic.UseRedCastServer(true, PhoneKind.Unknown) && !Logic.UseRedCastServer(true, PhoneKind.Other)
                && !Logic.UseRedCastServer(false, PhoneKind.RedMagic), "RedCast server choice");

            // adb devices -l
            List<PhoneEntry> ph = Logic.ParseDevices("* daemon not running; starting now at tcp:5037\r\n* daemon started successfully\r\nList of devices attached\r\n"
                + "TEST123                device product:P1 model:Phone_One device:D1 transport_id:1\r\nTEST456  unauthorized transport_id:2\r\n192.168.1.5:5555 offline\r\nerror: something else\r\n\r\n");
            check(ph.Count == 3, "device count " + ph.Count);
            check(ph.Count == 3 && ph[0].Serial == "TEST123" && ph[0].State == "device" && ph[0].Model == "Phone One" && ph[1].State == "unauthorized" && ph[1].Model == ""
                && ph[2].Serial == "192.168.1.5:5555" && ph[2].State == "offline", "device lines");
            List<PhoneEntry> wifi = Logic.ParseDevices("adb-TEST123-AbCdEf._adb-tls-connect._tcp device model:Phone_One transport_id:3\nadb-TEST123-AbCdEf (2)._adb-tls-connect._tcp device model:Phone_One transport_id:4\n");
            check(wifi.Count == 2 && wifi[1].Serial == "adb-TEST123-AbCdEf (2)._adb-tls-connect._tcp" && wifi[1].State == "device", "Wi-Fi names, one with a space");
            wifi[0].Id = "TEST123"; wifi[1].Id = "TEST123"; ph[0].Id = "TEST123";
            PhoneEntry noId = new PhoneEntry(); noId.Serial = "X1"; PhoneEntry noId2 = new PhoneEntry(); noId2.Serial = "X2";
            List<PhoneEntry> one = Logic.OnePerPhone(new List<PhoneEntry> { wifi[0], noId, wifi[1], ph[0], noId2 });
            check(one.Count == 3 && one[0].Serial == "TEST123" && one[1] == noId && one[2] == noId2, "one entry per phone, the cable wins, unknown phones stay");
            check(Logic.OnePerPhone(new List<PhoneEntry> { wifi[0], wifi[1] }).Count == 1, "one phone, two Wi-Fi connections");
            check(Logic.ParseDevices(null).Count == 0 && Logic.ParseDevices("error: adb timed out after 15 s").Count == 0, "no devices");

            // marked output
            string[] m = Logic.ParseMarked("@0@1\r\n@1@null\r\n@3@fast\r\njunk\n", 4);
            check(m[0] == "1" && m[1] == "null" && m[2] == "" && m[3] == "fast", "ParseMarked");

            // thermal
            string dump =
                "IsStatusOverride: false\n" +
                "Cached temperatures:\n" +
                "\tTemperature{mValue=99.0, mType=0, mName=CPU0, mStatus=0}\n" +
                "HAL Ready: true\n" +
                "HAL connection:\n" +
                "\tThermalHAL AIDL 1  connected: yes\n" +
                "Current temperatures from HAL:\n" +
                "\tTemperature{mValue=45.1, mType=0, mName=cpu-0-0, mStatus=0}\n" +
                "\tTemperature{mValue=52.3, mType=0, mName=CPU7, mStatus=0}\n" +
                "\tTemperature{mValue=38.0, mType=1, mName=GPU0, mStatus=0}\n" +
                "\tTemperature{mValue=40.4, mType=3, mName=skin, mStatus=0}\n" +
                "Current cooling devices from HAL:\n" +
                "\tCoolingDevice{mValue=0, mType=2, mName=cpu-cluster0}\n" +
                "\tTemperature{mValue=77.7, mType=0, mName=CPU9, mStatus=0}\n";
            ThermalInfo t = Logic.ParseThermal(dump);
            check(Math.Abs(t.Skin - 40.4) < 1e-9, "thermal skin " + t.Skin);
            check(Math.Abs(t.Cpu - 52.3) < 1e-9 && t.CpuName == "CPU7", "thermal cpu " + t.Cpu + " " + t.CpuName);
            string nanDump =
                "Current temperatures from HAL:\n" +
                "\tTemperature{mValue=NaN, mType=0, mName=cpu-0-1, mStatus=0}\n" +
                "\tgarbage line\n" +
                "\tTemperature{mValue=41.5, mType=3, mName=skin, mStatus=0}\n" +
                "\tTemperature{mValue=60.2, mType=0, mName=cpu-1-0, mStatus=0}\n" +
                "Current cooling devices from HAL:\n" +
                "\tTemperature{mValue=99.0, mType=0, mName=cpu-9, mStatus=0}\n";
            ThermalInfo tn = Logic.ParseThermal(nanDump);
            check(Math.Abs(tn.Skin - 41.5) < 1e-9 && Math.Abs(tn.Cpu - 60.2) < 1e-9 && tn.CpuName == "cpu-1-0", "thermal after NaN line: " + tn.Skin + " " + tn.Cpu + " " + tn.CpuName);
            ThermalInfo none = Logic.ParseThermal("");
            check(double.IsNaN(none.Skin) && double.IsNaN(none.Cpu), "thermal empty");
            string st = Logic.FormatStatus("1", t);
            check(st.StartsWith("Fan running") && st.Contains("skin 40.4") && st.Contains("CPU 52.3"), "status text: " + st);
            check(Logic.FormatStatus("0", none).StartsWith("Fan off"), "status fan off");

            // settings file round trip
            PlayOptions s1 = new PlayOptions();
            s1.AppName = "Genshin Impact"; s1.Resolution = "2560x1600"; s1.Fullscreen = false; s1.Gamepad = false;
            s1.ScreenOff = true; s1.MaxFps = 90; s1.BitrateMbit = 24; s1.Extra = "--no-audio --video-buffer=10"; s1.AutoCooling = false;
            s1.KeepGame = false; s1.FanMax = false; s1.FanLocked = false; s1.PhonePads = false;
            PlayOptions s2 = Logic.TextToOptions(Logic.OptionsToText(s1));
            check(s2.AppName == s1.AppName && s2.Resolution == s1.Resolution && s2.Fullscreen == s1.Fullscreen && s2.Gamepad == s1.Gamepad
                && s2.ScreenOff == s1.ScreenOff && s2.MaxFps == s1.MaxFps && s2.BitrateMbit == s1.BitrateMbit && s2.Extra == s1.Extra
                && s2.AutoCooling == s1.AutoCooling && s2.KeepGame == s1.KeepGame && s2.FanMax == s1.FanMax
                && s2.FanLocked == s1.FanLocked && s2.PhonePads == s1.PhonePads && !s2.Vpad && s2.TrigLeft == "LT" && s2.TrigRight == "RT", "settings round trip");
            PlayOptions s5 = new PlayOptions(); s5.Vpad = true; s5.TrigLeft = "START"; s5.TrigRight = "NONE";
            PlayOptions s6 = Logic.TextToOptions(Logic.OptionsToText(s5));
            check(s6.Vpad && s6.TrigLeft == "START" && s6.TrigRight == "NONE", "trigger settings round trip");
            PlayOptions s7 = Logic.TextToOptions("vpad=1\ntrig_left=lt\ntrig_right=bad value\n");
            check(s7.Vpad && s7.TrigLeft == "LT" && s7.TrigRight == "RT", "unknown saved trigger loads as default");
            check(!Logic.TextToOptions("").Vpad && Logic.TextToOptions("").TrigLeft == "LT" && Logic.TextToOptions("").TrigRight == "RT", "trigger defaults");
            PlayOptions s3 = Logic.TextToOptions("");
            check(s3.Resolution == "1920x1200" && s3.Fullscreen && s3.Gamepad && !s3.ScreenOff && s3.MaxFps == 0 && s3.BitrateMbit == 8 && s3.AutoCooling
                && s3.KeepGame && s3.FanMax && s3.FanLocked && s3.PhonePads, "defaults from empty file");
            PlayOptions s4 = Logic.TextToOptions("resolution=999x999\nbitrate=abc\nmax_fps=-5\n");
            check(s4.Resolution == "1920x1200" && s4.BitrateMbit == 8 && s4.MaxFps == 0, "bad values ignored");
            check(!Logic.TextToOptions("keep_game=0\n").KeepGame, "keep_game=0 is off");
            check(Logic.TextToOptions("keep_game=1\n").KeepGame && Logic.TextToOptions("keep_game=\n").KeepGame
                && Logic.TextToOptions("keep_game=off\n").KeepGame && Logic.TextToOptions("keep_game=00\n").KeepGame, "keep_game anything but 0 is on");

            // RedCast server config
            string T = "'", P = "/data/local/tmp/redcast.conf";
            for (int mask = 0; mask < 4; mask++)
            {
                bool fl = (mask & 1) != 0, pp = (mask & 2) != 0;
                string conf = BSC(fl, pp, false, "LB", "RB", false, true, true, 8);
                string expConf = "# written by RedCast Play\nfan_when_locked=" + (fl ? "1" : "0") + "\nphone_pads=" + (pp ? "1" : "0") + "\nvpad=0\n";
                check(conf == expConf && conf.IndexOf('\r') < 0, "server conf " + mask);
                string expCmd = "shell \"umask 077; printf '%s\\n' " + T + "# written by RedCast Play" + T + " " + T + "fan_when_locked=" + (fl ? "1" : "0") + T
                    + " " + T + "phone_pads=" + (pp ? "1" : "0") + T + " " + T + "vpad=0" + T + " > " + P + ".tmp && mv " + P + ".tmp " + P + "\"";
                string cmd = Logic.BuildConfCommand(conf);
                check(cmd == expCmd, "server conf command " + mask + ": " + cmd);
                check(cmd.StartsWith("shell \"umask 077; printf "), "server conf command is private " + mask);
            }
            // triggers
            foreach (string trigName in Logic.Triggers) check(Logic.SafeTrigger(trigName) == trigName, "SafeTrigger keeps " + trigName);
            check(Logic.Triggers.Length == 13, "13 trigger names");
            string[] badTrig = { "lt", "Lt", "", null, "L'T", "LT ", "A B", "LT\n", "a\"b", "$(x)" };
            foreach (string badTrigName in badTrig) check(Logic.SafeTrigger(badTrigName) == "NONE", "SafeTrigger rejects " + (badTrigName ?? "(null)"));
            check(BSC(true, true, true, "LB", "bad value", false, true, true, 8) == "# written by RedCast Play\nfan_when_locked=1\nphone_pads=1\nvpad=1\ntrigger_left=LB\ntrigger_right=NONE\n", "server conf vpad on");
            check(BSC(true, true, true, "x'y", null, false, true, true, 8) == "# written by RedCast Play\nfan_when_locked=1\nphone_pads=1\nvpad=1\ntrigger_left=NONE\ntrigger_right=NONE\n", "server conf vpad on sanitised");
            check(BSC(false, false, false, "LB", "RB", false, true, true, 8).IndexOf("trigger_") < 0, "no trigger lines when vpad off");
            check(Logic.BuildConfCommand(BSC(true, true, true, "LB", "bad value", false, true, true, 8)) != null, "vpad conf command builds");

            // clip-on cooler
            string baseConf = "# written by RedCast Play\nfan_when_locked=1\nphone_pads=1\nvpad=0\n";
            string cOff = BSC(true, true, false, "LT", "RT", false, true, false, 5);
            check(cOff == baseConf && cOff.IndexOf("cooler") < 0, "cooler unticked: no cooler lines");
            check(BSC(true, true, false, "LT", "RT", true, true, true, 5) == baseConf + "cooler=1\ncooler_power=1\ncooler_smart=1\n", "cooler smart");
            check(BSC(true, true, false, "LT", "RT", true, true, false, 0) == baseConf + "cooler=1\ncooler_power=1\ncooler_smart=0\ncooler_level=0\n", "cooler fixed 0");
            check(BSC(true, true, false, "LT", "RT", true, true, false, 5) == baseConf + "cooler=1\ncooler_power=1\ncooler_smart=0\ncooler_level=5\n", "cooler fixed 5");
            check(BSC(true, true, false, "LT", "RT", true, true, false, 8) == baseConf + "cooler=1\ncooler_power=1\ncooler_smart=0\ncooler_level=8\n", "cooler fixed 8");
            check(BSC(true, true, false, "LT", "RT", true, true, false, -1) == baseConf + "cooler=1\ncooler_power=1\ncooler_smart=0\ncooler_level=0\n", "cooler fixed -1 -> 0");
            check(BSC(true, true, false, "LT", "RT", true, true, false, 99) == baseConf + "cooler=1\ncooler_power=1\ncooler_smart=0\ncooler_level=8\n", "cooler fixed 99 -> 8");
            check(BSC(true, true, false, "LT", "RT", true, false, true, 5) == baseConf + "cooler=1\ncooler_power=0\ncooler_smart=1\n", "cooler power off");
            foreach (string cc in new string[] { cOff,
                BSC(true, true, true, "LB", "RB", true, true, true, 5),
                BSC(true, true, false, "LT", "RT", true, true, false, 0),
                BSC(true, true, false, "LT", "RT", true, true, false, 5),
                BSC(true, true, false, "LT", "RT", true, true, false, 8),
                BSC(true, true, false, "LT", "RT", true, true, false, -1),
                BSC(true, true, false, "LT", "RT", true, true, false, 99),
                BSC(true, true, false, "LT", "RT", true, false, true, 5) })
                check(Logic.BuildConfCommand(cc) != null, "cooler conf command builds: " + cc.Replace("\n", "|"));
            // performance mode
            foreach (string pmName in new string[] { "game", "eco", "balance", "rise", "diablo" }) check(Logic.SafePerfMode(pmName) == pmName, "SafePerfMode keeps " + pmName);
            check(Logic.PerfModes.Length == 5, "5 perf modes");
            foreach (string badPm in new string[] { "GAME", "Diablo", "ECO", "", null, "turbo", "eco ", "rise\n", "a'b", "$(x)", "game;eco" })
                check(Logic.SafePerfMode(badPm) == "game", "SafePerfMode rejects " + (badPm ?? "(null)"));
            string pfBase = "# written by RedCast Play\nfan_when_locked=1\nphone_pads=1\nvpad=0\n";
            string pfOff = Logic.BuildServerConf(true, true, false, "LT", "RT", false, true, true, 8, false, "diablo");
            check(pfOff == pfBase + "perf=0\n" && pfOff.IndexOf("perf_mode") < 0, "perf off: only perf=0");
            check(Logic.BuildServerConf(true, true, false, "LT", "RT", false, true, true, 8, true, "game") == pfBase + "perf=1\nperf_mode=game\n", "perf on, game");
            check(Logic.BuildServerConf(true, true, false, "LT", "RT", false, true, true, 8, true, "diablo") == pfBase + "perf=1\nperf_mode=diablo\n", "perf on, diablo");
            check(Logic.BuildServerConf(true, true, false, "LT", "RT", false, true, true, 8, true, "bad'x") == pfBase + "perf=1\nperf_mode=game\n", "perf on, garbage mode -> game");
            check(Logic.BuildServerConf(true, true, false, "LT", "RT", true, true, true, 5, true, "rise") == pfBase + "cooler=1\ncooler_power=1\ncooler_smart=1\nperf=1\nperf_mode=rise\n", "perf after cooler lines");
            foreach (string pc in new string[] { pfOff,
                Logic.BuildServerConf(true, true, false, "LT", "RT", false, true, true, 8, true, "game"),
                Logic.BuildServerConf(true, true, false, "LT", "RT", false, true, true, 8, true, "diablo"),
                Logic.BuildServerConf(true, true, true, "LB", "RB", true, true, false, 3, true, "eco") })
                check(Logic.BuildConfCommand(pc) != null, "perf conf command builds: " + pc.Replace("\n", "|"));
            check(Logic.PerfSummary(false, "rise") == "performance mode: off" && Logic.PerfSummary(true, "game") == "performance mode: game's own"
                && Logic.PerfSummary(true, "rise") == "performance mode: rise" && Logic.PerfSummary(true, "junk") == "performance mode: game's own", "perf summary texts");
            PlayOptions pd = Logic.TextToOptions("");
            check(pd.Perf && pd.PerfMode == "game", "perf defaults: on, game");
            PlayOptions pg = Logic.TextToOptions("perf=maybe\nperf_mode=DIABLO\n");
            check(pg.Perf && pg.PerfMode == "game", "garbled perf values fall back to defaults");
            check(Logic.TextToOptions("perf=\nperf_mode=\n").Perf && Logic.TextToOptions("perf_mode=turbo\n").PerfMode == "game" && !Logic.TextToOptions("perf=0\n").Perf, "perf parsing");
            PlayOptions pr = new PlayOptions(); pr.Perf = false; pr.PerfMode = "balance";
            PlayOptions pr2 = Logic.TextToOptions(Logic.OptionsToText(pr));
            check(!pr2.Perf && pr2.PerfMode == "balance", "perf settings round trip");
            foreach (string pmName in Logic.PerfModes) { PlayOptions px = new PlayOptions(); px.PerfMode = pmName; check(Logic.TextToOptions(Logic.OptionsToText(px)).PerfMode == pmName, "perf_mode round trip " + pmName); }
            check(Logic.CoolerSummary(false, true, true, 8) == "cooler: off (left alone)" && Logic.CoolerSummary(true, true, true, 8) == "cooler: on, smart"
                && Logic.CoolerSummary(true, true, false, 5) == "cooler: on, fixed level 5" && Logic.CoolerSummary(true, false, true, 5) == "cooler: switched off", "cooler summary texts");
            check(Logic.CoolerServiceCommand == "shell am startservice -a cn.nubia.neodevice.sdk.ACTION_SDK_SERVICE -p cn.nubia.externdevice", "cooler service command");
            PlayOptions co1 = new PlayOptions(); co1.Cooler = true; co1.CoolerPower = false; co1.CoolerMode = "fixed"; co1.CoolerLevel = 3;
            PlayOptions co2 = Logic.TextToOptions(Logic.OptionsToText(co1));
            check(co2.Cooler && !co2.CoolerPower && co2.CoolerMode == "fixed" && co2.CoolerLevel == 3, "cooler settings round trip");
            PlayOptions co3 = Logic.TextToOptions("");
            check(!co3.Cooler && co3.CoolerPower && co3.CoolerMode == "smart" && co3.CoolerLevel == 8, "cooler defaults");
            PlayOptions co4 = Logic.TextToOptions("cooler=yes\ncooler_power=maybe\ncooler_mode=xyz\ncooler_level=abc\n");
            check(!co4.Cooler && co4.CoolerPower && co4.CoolerMode == "smart" && co4.CoolerLevel == 8, "garbled cooler values fall back to defaults");
            check(Logic.TextToOptions("cooler_level=99\n").CoolerLevel == 8 && Logic.TextToOptions("cooler_level=-1\n").CoolerLevel == 8, "out-of-range saved level falls back");
            string[] badConf = { "a'b\n", "a\\b\n", "a$b\n", "a`b\n", "a\"b\n", "café\n", "a\tb\n", "a\r\n", "a\u0001b\n", "", null, "\n" };
            foreach (string s in badConf) check(Logic.BuildConfCommand(s) == null, "server conf refused: " + (s ?? "(null)").Replace("\n", "\\n"));
            check(Logic.BuildConfCommand("k=1") != null && Logic.BuildConfCommand("k=1").Contains(" 'k=1' > "), "server conf without trailing newline");
            check(Logic.ConfRemoveCommand == "shell rm -f /data/local/tmp/redcast.conf /data/local/tmp/redcast.conf.tmp", "remove command");

            // charge bypass: global table, restore file with tables, option round trip
            check(Logic.CoolKeys.Length == 5 && Logic.CoolTables.Length == 5 && Logic.CoolKeys[4] == "charge_separation_switch" && Logic.CoolTables[4] == "global", "bypass key is global");
            check(Logic.KeyIndex("system", "fan_state_of_manual") == 0 && Logic.KeyIndex("global", "charge_separation_switch") == 4
                && Logic.KeyIndex("system", "charge_separation_switch") < 0 && Logic.KeyIndex("global", "fan_state_of_manual") < 0, "KeyIndex honours the table");
            string[] rb = new string[] { null, null, "1", null, "0" };
            string rbText = Logic.RestoreToText(rb);
            string[] rb2 = Logic.TextToRestore(rbText);
            check(rbText.Contains("global:charge_separation_switch=0") && rbText.Contains("liquid_cooling_main_switch=1") && !rbText.Contains("system:"), "restore text carries the table: " + rbText);
            check(rb2 != null && rb2.Length == 5 && rb2[2] == "1" && rb2[4] == "0" && rb2[0] == null, "restore round trip with bypass");
            string[] rb3 = Logic.TextToRestore("fan_state_of_manual=1\r\nfan_state_of_mode=0\r\n");
            check(rb3 != null && rb3.Length == 5 && rb3[0] == "1" && rb3[1] == "0" && rb3[4] == null, "old restore.txt without tables loads as system keys");
            check(Logic.TextToRestore("charge_separation_switch=1\n") == null && Logic.TextToRestore("global:fan_state_of_manual=1\n") == null
                && Logic.TextToRestore("system:charge_separation_switch=1\n") == null, "wrong table for a key is dropped");
            check(Logic.RestoreValueFor("charge_separation_switch", "100") == "100" && Logic.RestoreValueFor("charge_separation_switch", " 1 ") == "1", "no 100 rule for bypass");
            PlayOptions bo = new PlayOptions();
            check(!bo.ChargeBypass && !Logic.TextToOptions("").ChargeBypass, "bypass default off");
            bo.ChargeBypass = true;
            check(Logic.TextToOptions(Logic.OptionsToText(bo)).ChargeBypass && !Logic.TextToOptions("charge_bypass=0\n").ChargeBypass, "bypass option round trip");

            // app list parser
            string appText = " - Hades II                         com.teampacheworks.hades2\n"
                + " * Settings                         com.android.settings\n"
                + " - My Cool Game   com.example.cool_game2\r\n"
                + " - Pokémon Zähler Ж   com.example.unicode\r\n"
                + " - com.only.package\n"
                + "com.bare.package\n"
                + "[server] INFO: List of apps:\n"
                + "\n"
                + " ? Weird marker   com.example.weird\n"
                + " - No dot   nodot\n"
                + "random garbage here\n";
            List<AppEntry> apps = Logic.ParseAppList(appText);
            check(apps.Count == 4, "app list count " + apps.Count);
            if (apps.Count == 4)
            {
                check(apps[0].Label == "Hades II" && apps[0].Package == "com.teampacheworks.hades2" && !apps[0].IsSystem, "app user sample");
                check(apps[1].Label == "Settings" && apps[1].Package == "com.android.settings" && apps[1].IsSystem, "app system sample");
                check(apps[2].Label == "My Cool Game" && apps[2].Package == "com.example.cool_game2" && !apps[2].IsSystem, "app label with single spaces, CRLF");
                check(apps[3].Label == "Pokémon Zähler Ж" && apps[3].Package == "com.example.unicode", "app non-ASCII label");
            }
            check(Logic.ParseAppList(null).Count == 0 && Logic.ParseAppList("").Count == 0 && Logic.ParseAppList(" - com.only.package\r\n").Count == 0, "app list: empty and package-only");

            if (fails > 0) Console.WriteLine("SelfTest: " + fails + " of " + checks + " checks failed");
            return fails;
        }
    }
}
