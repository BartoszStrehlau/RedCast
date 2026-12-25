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
        public bool OwnScreen = false; // show the phone's own screen instead of a separate game screen: Stop never moves or closes the game
        public bool FanMax = true;      // preference: fan mode "maximum" while a game runs
        public bool FanLocked = true;   // RedCast server: keep the fan running while the phone is locked
        public bool PhonePads = true;   // RedCast server: controllers connected to the phone play the game
        public bool ChargeBypass = false;   // preference: power the phone directly (global charge_separation_switch) while a game runs
        public bool Vpad = false;           // RedCast server: the shoulder triggers feed a virtual gamepad on the game screen
        public bool GameAudio = false;      // RedCast server: only the game's sound comes to the PC, other phone sounds stay on the phone
        public int AudioUid = -1;           // the game's uid on the phone, found at Start when GameAudio is on (-1 = not found; never saved)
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

        // ---- phone over Wi-Fi: every value is checked before it goes on an adb command line ----
        public const string WlanAddressCommand = "shell ip -f inet addr show wlan0";
        public const int TcpipPort = 5555;

        // "192.168.1.5:5555": an IPv4 address and a port, nothing else.
        public static bool IsSafeEndpoint(string s)
        {
            Match m = Regex.Match(s ?? "", @"^(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3}):(\d{1,5})$", RegexOptions.CultureInvariant);
            if (!m.Success) return false;
            for (int i = 1; i <= 4; i++) if (int.Parse(m.Groups[i].Value, CultureInfo.InvariantCulture) > 255) return false;
            int port = int.Parse(m.Groups[5].Value, CultureInfo.InvariantCulture);
            return port >= 1 && port <= 65535;
        }

        // The six digits the phone shows under "Pair device with pairing code".
        public static bool IsPairCode(string s)
        {
            return Regex.IsMatch(s ?? "", "^[0-9]{6}$", RegexOptions.CultureInvariant);
        }

        // The phone's own Wi-Fi address from "ip -f inet addr show wlan0", null when it is not on Wi-Fi.
        public static string ParseWlanAddress(string output)
        {
            Match m = Regex.Match(output ?? "", @"\binet (\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3})/", RegexOptions.CultureInvariant);
            if (!m.Success) return null;
            return IsSafeEndpoint(m.Groups[1].Value + ":1") ? m.Groups[1].Value : null;
        }

        // "adb mdns services": the phones on this network that have Wireless debugging switched on. Only the line a PC
        // connects to counts (the pairing line is another port). Serial = address:port, Model = the name the phone announces.
        public static List<PhoneEntry> ParseMdnsServices(string output)
        {
            List<PhoneEntry> list = new List<PhoneEntry>();
            foreach (string raw in (output ?? "").Split('\n'))
            {
                string[] parts = raw.Trim().Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length != 3 || !parts[1].StartsWith("_adb-tls-connect", StringComparison.Ordinal) || !IsSafeEndpoint(parts[2])) continue;
                if (list.Exists(delegate(PhoneEntry x) { return x.Serial == parts[2]; })) continue;
                PhoneEntry e = new PhoneEntry();
                e.Serial = parts[2]; e.State = "wifi";
                e.Model = Regex.IsMatch(parts[0], "^[A-Za-z0-9._-]{1,64}$", RegexOptions.CultureInvariant) ? parts[0] : "phone";
                list.Add(e);
            }
            return list;
        }

        // The address without its port, "" when it is not an address:port.
        public static string EndpointHost(string endpoint)
        {
            return IsSafeEndpoint(endpoint) ? endpoint.Substring(0, endpoint.IndexOf(':')) : "";
        }

        // adb prints "connected to ..." or "already connected to ..." and still exits with 0 on a failure, so the text decides.
        public static bool ConnectSucceeded(string output)
        {
            string o = (output ?? "").Trim();
            return o.StartsWith("connected to ", StringComparison.Ordinal) || o.StartsWith("already connected to ", StringComparison.Ordinal);
        }

        public static bool PairSucceeded(string output)
        {
            return (output ?? "").IndexOf("Successfully paired", StringComparison.Ordinal) >= 0;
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
        // True when the Extra options choose the sound themselves: "only the game's sound" then stays out of the way.
        public static bool ExtraHasAudio(string extra)
        {
            foreach (string tok in (extra ?? "").Split(new char[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                if (tok == "--no-audio" || tok == "--audio-dup" || tok == "--audio-source" || tok.StartsWith("--audio-source=", StringComparison.Ordinal)) return true;
            return false;
        }

        // ---- "only the game's sound": finding the game's uid on the phone ----

        // An installed app's uid on Android: 10000 to 19999, per user (user * 100000 + id). Never a system uid.
        public static bool IsAppUid(int uid)
        {
            if (uid < 0 || uid / 100000 > 999) return false;
            int app = uid % 100000;
            return app >= 10000 && app <= 19999;
        }

        public static bool IsSafePackage(string s)
        {
            return Regex.IsMatch(s ?? "", @"^[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z0-9_]+)+$", RegexOptions.CultureInvariant) && s.Length <= 200;
        }

        // The package of the game called "name" in the app list: the app with exactly that name (upper / lower case ignored),
        // otherwise the only app whose name begins with it (how scrcpy's --start-app=?name finds it). null = none, or not clear.
        public static string FindPackage(List<AppEntry> apps, string name)
        {
            string n = (name ?? "").Trim();
            if (apps == null || n.Length == 0) return null;
            List<AppEntry> exact = apps.FindAll(delegate(AppEntry e) { return string.Equals(e.Label.Trim(), n, StringComparison.OrdinalIgnoreCase); });
            if (exact.Count == 1) return IsSafePackage(exact[0].Package) ? exact[0].Package : null;
            if (exact.Count > 1) return null;
            List<AppEntry> begins = apps.FindAll(delegate(AppEntry e) { return e.Label.Trim().StartsWith(n, StringComparison.OrdinalIgnoreCase); });
            return begins.Count == 1 && IsSafePackage(begins[0].Package) ? begins[0].Package : null;
        }

        // adb argument string that asks the phone for one package's uid. null for a package name that is not plain.
        public static string PackageUidCommand(string package)
        {
            return IsSafePackage(package) ? "shell cmd package list packages -U " + package : null;
        }

        // The uid from "package:com.example.game uid:10234" lines: the line of exactly this package. -1 = not there.
        public static int ParsePackageUid(string output, string package)
        {
            foreach (string raw in (output ?? "").Split('\n'))
            {
                Match m = Regex.Match(raw.Trim(), @"^package:(\S+)\s+uid:(\d{1,9})(?:,\d+)*$", RegexOptions.CultureInvariant);
                if (!m.Success || m.Groups[1].Value != package) continue;
                int uid = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                return IsAppUid(uid) ? uid : -1;
            }
            return -1;
        }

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
            // Own screen: no separate game screen, so the game is never moved between screens (some games quit when moved).
            if (!o.OwnScreen) sb.Append("--new-display=").Append(res).Append(' ');
            sb.Append("\"--start-app=?").Append((o.AppName ?? "").Trim()).Append('"');
            sb.Append(" --mouse-bind=++++:bhsn");
            if (UseMouseUhid(o)) sb.Append(" --mouse=uhid");
            if (UseKeyboardUhid(o)) sb.Append(" --keyboard=uhid");
            if (o.Fullscreen) sb.Append(" --fullscreen");
            if (o.Gamepad) sb.Append(" --gamepad=uhid");
            if (o.ScreenOff) sb.Append(" --turn-screen-off --stay-awake");
            if (o.MaxFps > 0) sb.Append(" --max-fps=").Append(o.MaxFps.ToString(CultureInfo.InvariantCulture));
            sb.Append(" --video-bit-rate=").Append(bitrate.ToString(CultureInfo.InvariantCulture)).Append('M');
            if (o.KeepGame && !o.OwnScreen) sb.Append(" --no-vd-destroy-content");
            string extra = (o.Extra ?? "").Trim();
            // Only the game's sound: the RedCast server narrows scrcpy's "playback" capture to the game (see audio_uid in the server options).
            if (IsAppUid(o.AudioUid) && !ExtraHasAudio(extra)) sb.Append(" --audio-source=playback");
            // scrcpy's own shortcuts (MOD+q = quit, MOD+h = home, MOD+p = power...) default to Left Alt and the Windows key.
            // In a game those are playing keys: Left Alt + Q closed the picture mid-mission. Only the Windows key is kept
            // (many laptops have no Right Ctrl); tapping it alone frees the captured mouse.
            // An explicit --shortcut-mod in the extra options wins.
            if (extra.IndexOf("--shortcut-mod", StringComparison.Ordinal) < 0) sb.Append(" --shortcut-mod=lsuper");
            // Playing with a controller is no keyboard or mouse activity for the PC, so its screen would lock mid-game.
            if (extra.IndexOf("--disable-screensaver", StringComparison.Ordinal) < 0) sb.Append(" --disable-screensaver");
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
            return BuildServerConf(fanLocked, phonePads, vpad, trigLeft, trigRight, coolerOn, coolerPower, coolerSmart, coolerLevel, perf, perfMode, -1);
        }

        // audioUid: the one app whose sound goes to the PC (-1 = all sound, the line is then left out).
        public static string BuildServerConf(bool fanLocked, bool phonePads, bool vpad, string trigLeft, string trigRight,
            bool coolerOn, bool coolerPower, bool coolerSmart, int coolerLevel, bool perf, string perfMode, int audioUid)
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
            if (IsAppUid(audioUid)) s += "audio_uid=" + audioUid.ToString(CultureInfo.InvariantCulture) + "\n";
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
            put("own_screen", o.OwnScreen ? "1" : "0");
            put("mouse_lock", o.MouseLock ? "1" : "0");
            put("keyboard_uhid", o.KeyboardUhid ? "1" : "0");
            put("vsync", o.Vsync ? "1" : "0");
            put("fan_max", o.FanMax ? "1" : "0");
            put("fan_locked", o.FanLocked ? "1" : "0");
            put("phone_pads", o.PhonePads ? "1" : "0");
            put("charge_bypass", o.ChargeBypass ? "1" : "0");
            put("vpad", o.Vpad ? "1" : "0");
            put("game_audio", o.GameAudio ? "1" : "0");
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
            if (d.TryGetValue("own_screen", out v)) o.OwnScreen = v.Trim() == "1";
            if (d.TryGetValue("keep_game", out v)) o.KeepGame = v.Trim() != "0";   // safer default: anything but exactly 0 means ON
            if (d.TryGetValue("mouse_lock", out v) && (v.Trim() == "1" || v.Trim() == "0")) o.MouseLock = v.Trim() == "1";   // garbled = default (on)
            if (d.TryGetValue("keyboard_uhid", out v) && (v.Trim() == "1" || v.Trim() == "0")) o.KeyboardUhid = v.Trim() == "1";   // garbled = default (on)
            if (d.TryGetValue("vsync", out v) && (v.Trim() == "1" || v.Trim() == "0")) o.Vsync = v.Trim() == "1";   // garbled = default (on)
            if (d.TryGetValue("fan_max", out v)) o.FanMax = v.Trim() == "1";
            if (d.TryGetValue("fan_locked", out v)) o.FanLocked = v.Trim() == "1";
            if (d.TryGetValue("phone_pads", out v)) o.PhonePads = v.Trim() == "1";
            if (d.TryGetValue("charge_bypass", out v)) o.ChargeBypass = v.Trim() == "1";
            if (d.TryGetValue("vpad", out v)) o.Vpad = v.Trim() == "1";
            if (d.TryGetValue("game_audio", out v)) o.GameAudio = v.Trim() == "1";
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
    

        // ---- Game controller for the panel itself (Linux): the pure parts. The reading is in Gamepad.cs. ----

        public const int PadRecordSize = 24;      // one kernel input event on 64-bit Linux: 16 bytes of time, type, code, value
        public const int PadEvKey = 1, PadEvAbs = 3;
        public const int PadBtnSouth = 0x130, PadBtnEast = 0x131;      // Cross / A, Circle / B
        public const int PadBtnSelect = 0x13a, PadBtnStart = 0x13b;    // Create / View, Options / Menu
        public const int PadStopHoldMs = 2000;                         // both held this long = Stop
        // The line the RedCast server prints when the same hold was made on a controller connected to the phone.
        public const string PadStopMarker = "[redcast] stop requested";
        public static bool IsStopRequest(string scrcpyLine)
        {
            return (scrcpyLine ?? "").IndexOf(PadStopMarker, StringComparison.Ordinal) >= 0;
        }
        public const int PadAbsX = 0, PadAbsY = 1, PadHatX = 0x10, PadHatY = 0x11;
        public const int PadNone = 0, PadUp = 1, PadDown = 2, PadLeft = 3, PadRight = 4, PadActivate = 5, PadBack = 6;
        // What a press turns into: move the focus, or a key for the control that has the focus.
        public const int PadKeyNone = 0, PadKeyNext = 1, PadKeyPrevious = 2, PadKeyUp = 3, PadKeyDown = 4, PadKeyLeft = 5, PadKeyRight = 6, PadKeyEnter = 7, PadKeyEscape = 8;
        // What has the focus.
        public const int PadOnOther = 0, PadOnList = 1, PadOnComboClosed = 2, PadOnComboOpen = 3, PadOnSpinner = 4;

        // Reads one event record. False when the buffer is too short.
        public static bool ParsePadRecord(byte[] buf, int offset, out int type, out int code, out int value)
        {
            type = 0; code = 0; value = 0;
            if (buf == null || offset < 0 || offset + PadRecordSize > buf.Length) return false;
            type = buf[offset + 16] | (buf[offset + 17] << 8);
            code = buf[offset + 18] | (buf[offset + 19] << 8);
            value = buf[offset + 20] | (buf[offset + 21] << 8) | (buf[offset + 22] << 16) | (buf[offset + 23] << 24);
            return true;
        }

        // True when the kernel's key list of a device ("capabilities/key": hex words, highest first) has the
        // gamepad's bottom face button. Keyboards, touchpads and motion sensors do not have it.
        public static bool IsGamepadKeyBits(string keyCaps)
        {
            if (string.IsNullOrWhiteSpace(keyCaps)) return false;
            string[] words = keyCaps.Trim().Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            int word = PadBtnSouth / 64, bit = PadBtnSouth % 64;
            int index = words.Length - 1 - word;
            if (index < 0) return false;
            ulong w;
            if (!ulong.TryParse(words[index], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out w)) return false;
            return ((w >> bit) & 1UL) == 1UL;
        }

        // Steam shows every controller a second time as a made-up "X-Box 360 pad" (maker id 28de, Valve).
        // Reading that copy too would count every press twice.
        public static bool IsSteamVirtualPad(string vendor)
        {
            return (vendor ?? "").Trim().ToLowerInvariant() == "28de";
        }

        // A stick position as -1 .. 1, from the range the controller reports. 0 when the range is unusable.
        public static double NormalizePadAxis(int value, int min, int max)
        {
            if (max <= min) return 0;
            double mid = (min + (double)max) / 2.0, half = (max - (double)min) / 2.0;
            double r = (value - mid) / half;
            return r < -1 ? -1 : (r > 1 ? 1 : r);
        }

        // The direction a controller points at: the d-pad wins, then the left stick. The stick has to be pushed
        // far (0.65) to start a direction and eased well back (0.4) to end it, so a resting stick never moves the focus.
        public static int PadDirection(int hatX, int hatY, double stickX, double stickY, int previous)
        {
            if (hatY < 0) return PadUp;
            if (hatY > 0) return PadDown;
            if (hatX < 0) return PadLeft;
            if (hatX > 0) return PadRight;
            double ax = Math.Abs(stickX), ay = Math.Abs(stickY);
            double big = Math.Max(ax, ay);
            if (big < 0.4) return PadNone;
            int d = ay >= ax ? (stickY < 0 ? PadUp : PadDown) : (stickX < 0 ? PadLeft : PadRight);
            if (big >= 0.65) return d;
            return previous == d ? d : PadNone;     // between the two limits: keep what was held, start nothing new
        }

        // What a press does, given what has the focus.
        public static int PadKeyFor(int press, int focus)
        {
            if (press == PadActivate) return PadKeyEnter;
            if (press == PadBack) return PadKeyEscape;
            if (press < PadUp || press > PadRight) return PadKeyNone;
            bool up = press == PadUp, down = press == PadDown, left = press == PadLeft;
            if (focus == PadOnComboOpen)                            // an open drop-down: up / down walk it, nothing else moves
                return up ? PadKeyUp : (down ? PadKeyDown : PadKeyNone);
            if (focus == PadOnList)                                 // up / down walk the list, left / right leave it
                return up ? PadKeyUp : (down ? PadKeyDown : (left ? PadKeyPrevious : PadKeyNext));
            if (focus == PadOnComboClosed)                          // left / right change the choice
                return up ? PadKeyPrevious : (down ? PadKeyNext : (left ? PadKeyUp : PadKeyDown));
            if (focus == PadOnSpinner)                              // left / right change the number
                return up ? PadKeyPrevious : (down ? PadKeyNext : (left ? PadKeyDown : PadKeyUp));
            return (up || left) ? PadKeyPrevious : PadKeyNext;
        }
    }
}
