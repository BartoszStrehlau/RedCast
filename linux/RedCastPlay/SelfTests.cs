// RedCast Play (Linux) - the logic checks, copied unchanged from the Windows RedCastPlay.cs (Program.SelfTest).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace RedCastPlay
{
    public static class SelfTests
    {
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
            check(a == "--new-display=1920x1200 \"--start-app=?Genshin\" --mouse-bind=++++:bhsn --mouse=uhid --keyboard=uhid --fullscreen --gamepad=uhid --video-bit-rate=8M --no-vd-destroy-content --shortcut-mod=lsuper --disable-screensaver", "default args: " + a);
            check(CountOf(a, "--mouse=uhid") == 1, "mouse_lock on: --mouse=uhid once");
            o.OwnScreen = true; a = Logic.BuildScrcpyArgs(o);
            check(a == "\"--start-app=?Genshin\" --mouse-bind=++++:bhsn --mouse=uhid --keyboard=uhid --fullscreen --gamepad=uhid --video-bit-rate=8M --shortcut-mod=lsuper --disable-screensaver", "own screen: no separate screen, nothing to keep: " + a);
            o.OwnScreen = false;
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
            check(a.IndexOf("--no-vd-destroy-content") < 0 && a.EndsWith("--video-bit-rate=8M --shortcut-mod=lsuper --disable-screensaver"), "keep game off: no flag");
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
            check(Logic.OverlaysHidden("x\n  Layer OneHanded:26:31#74 isHiddenByPolicy = true flags=1\nDisplay 0\n"), "overlay layer hidden is found");
            check(!Logic.OverlaysHidden("x\n  Layer OneHanded:26:31#74 isHiddenByPolicy = false\n  Layer Other#1 isHiddenByPolicy = true\n"), "overlay layer visible: another hidden layer does not count");
            check(!Logic.OverlaysHidden("Layer Other#1 isHiddenByPolicy = true\n") && !Logic.OverlaysHidden("") && !Logic.OverlaysHidden(null), "no overlay layer (another phone, empty answer): not hidden");
            check(Logic.OverlaysHidden("Layer OneHanded:26:31 isHiddenByPolicy = true"), "overlay layer on the last line without a line end");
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
            string serialText = "serial=TEST123\n" + Logic.RestoreToText(rem);
            check(Logic.RestoreSerial(serialText) == "TEST123" && Logic.TextToRestore(serialText)[0] == "100", "restore file with a serial");
            check(Logic.RestoreSerial("serial=TEST123\r\n" + Logic.RestoreToText(rem)) == "TEST123", "restore file with a serial, Windows line ends");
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

            // phone over Wi-Fi (made-up addresses)
            check(Logic.IsSafeEndpoint("192.168.1.5:5555") && Logic.IsSafeEndpoint("10.0.0.2:37123") && !Logic.IsSafeEndpoint("192.168.1.5") && !Logic.IsSafeEndpoint("192.168.1.256:5555")
                && !Logic.IsSafeEndpoint("192.168.1.5:0") && !Logic.IsSafeEndpoint("192.168.1.5:70000") && !Logic.IsSafeEndpoint("host:5555") && !Logic.IsSafeEndpoint("192.168.1.5:5555; reboot")
                && !Logic.IsSafeEndpoint(" 192.168.1.5:5555") && !Logic.IsSafeEndpoint(null), "Wi-Fi address check");
            check(Logic.IsPairCode("012345") && !Logic.IsPairCode("12345") && !Logic.IsPairCode("1234567") && !Logic.IsPairCode("12a456") && !Logic.IsPairCode(null), "pairing code check");
            check(Logic.ParseWlanAddress("31: wlan0: <BROADCAST,MULTICAST,UP,LOWER_UP> mtu 1500 qdisc mq state UP group default qlen 3000\n    inet 192.168.1.5/24 brd 192.168.1.255 scope global wlan0\n       valid_lft forever preferred_lft forever\n") == "192.168.1.5", "phone Wi-Fi address");
            check(Logic.ParseWlanAddress("") == null && Logic.ParseWlanAddress(null) == null && Logic.ParseWlanAddress("Device \"wlan0\" does not exist.") == null && Logic.ParseWlanAddress("inet 999.1.1.1/24") == null, "no Wi-Fi address");
            check(Logic.ConnectSucceeded("connected to 192.168.1.5:5555\n") && Logic.ConnectSucceeded("already connected to 192.168.1.5:5555") && !Logic.ConnectSucceeded("failed to connect to '192.168.1.5:5555': Connection refused")
                && !Logic.ConnectSucceeded("error: adb timed out after 15 s") && !Logic.ConnectSucceeded(""), "adb connect result");
            check(Logic.PairSucceeded("Successfully paired to 192.168.1.5:37123 [guid=adb-TEST123-AbCdEf]") && !Logic.PairSucceeded("Failed: Wrong password or connection was dropped.") && !Logic.PairSucceeded(null), "adb pair result");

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
                + "[server] List of apps:\n"   // scrcpy 5.1 prints the list header without "INFO:"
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

            // Linux: scrcpy's shortcut key is moved off Left Alt / Windows key (Left Alt + Q quit the picture mid-game)
            PlayOptions so = new PlayOptions(); so.AppName = "Genshin";
            check(CountOf(Logic.BuildScrcpyArgs(so), "--shortcut-mod=lsuper --disable-screensaver") == 1, "shortcut key defaults to the Windows key");
            so.Extra = "--shortcut-mod=lalt";
            check(CountOf(Logic.BuildScrcpyArgs(so), "--shortcut-mod") == 1 && Logic.BuildScrcpyArgs(so).IndexOf("--shortcut-mod=lalt") > 0,
                "an explicit --shortcut-mod in the extra options wins");

            // Linux: phones found over Wi-Fi when nothing is on the cable
            List<PhoneEntry> md = Logic.ParseMdnsServices("List of discovered mdns services\n"
                + "adb-ABC123-xYz9\t_adb-tls-connect._tcp\t192.168.1.5:41234\n"
                + "adb-ABC123-xYz9\t_adb-tls-pairing._tcp\t192.168.1.5:37123\r\n"
                + "adb-DEF456-q\t_adb-tls-connect._tcp.\t192.168.1.6:40001\n"
                + "adb-DEF456-q\t_adb-tls-connect._tcp.\t192.168.1.6:40001\n"
                + "evil;name\t_adb-tls-connect._tcp\t192.168.1.7:40002\n"
                + "adb-X\t_adb-tls-connect._tcp\t192.168.1.999:5\n"
                + "adb-Y\t_adb-tls-connect._tcp\t192.168.1.8:1;reboot\n");
            check(md.Count == 3 && md[0].Serial == "192.168.1.5:41234" && md[0].Model == "adb-ABC123-xYz9" && md[1].Serial == "192.168.1.6:40001"
                && md[2].Serial == "192.168.1.7:40002" && md[2].Model == "phone", "mdns list: connect lines only, once each, bad addresses dropped (" + md.Count + ")");
            check(Logic.ParseMdnsServices(null).Count == 0 && Logic.ParseMdnsServices("List of discovered mdns services\n").Count == 0, "mdns list: empty");
            check(Logic.EndpointHost("192.168.1.5:5555") == "192.168.1.5" && Logic.EndpointHost("nonsense") == "" && Logic.EndpointHost(null) == "", "endpoint host");

            // Linux: a game controller drives the panel itself
            byte[] rec = new byte[48];
            rec[24 + 16] = 1; rec[24 + 18] = 0x30; rec[24 + 19] = 0x01; rec[24 + 20] = 1;                    // second record: key 0x130 down
            rec[16] = 3; rec[18] = 0x11; rec[20] = 0xFF; rec[21] = 0xFF; rec[22] = 0xFF; rec[23] = 0xFF;      // first record: hat Y = -1
            int padT, padC, padV;
            check(Logic.ParsePadRecord(rec, 0, out padT, out padC, out padV) && padT == Logic.PadEvAbs && padC == Logic.PadHatY && padV == -1, "pad record: hat up");
            check(Logic.ParsePadRecord(rec, 24, out padT, out padC, out padV) && padT == Logic.PadEvKey && padC == Logic.PadBtnSouth && padV == 1, "pad record: bottom button down");
            check(!Logic.ParsePadRecord(rec, 25, out padT, out padC, out padV) && !Logic.ParsePadRecord(null, 0, out padT, out padC, out padV), "pad record: too short");
            check(Logic.IsGamepadKeyBits("7fdb000000000000 0 0 0 0") && Logic.IsGamepadKeyBits("7cdb000000000000 0 0 0 0\n"), "pad: a controller's key list");
            check(!Logic.IsGamepadKeyBits("2420 10000 0 0 0 0") && !Logic.IsGamepadKeyBits("0") && !Logic.IsGamepadKeyBits("") && !Logic.IsGamepadKeyBits(null)
                && !Logic.IsGamepadKeyBits("zz 0 0 0 0") && !Logic.IsGamepadKeyBits("402000000 3803078f800d001 feffffdfffefffff fffffffffffffffe"), "pad: touchpad, sensors, keyboard, junk are not controllers");
            check(Logic.IsSteamVirtualPad("28de\n") && Logic.IsSteamVirtualPad("28DE") && !Logic.IsSteamVirtualPad("054c") && !Logic.IsSteamVirtualPad(null), "pad: Steam's copy is skipped");
            check(Logic.NormalizePadAxis(0, 0, 255) == -1 && Logic.NormalizePadAxis(255, 0, 255) == 1 && Math.Abs(Logic.NormalizePadAxis(128, 0, 255)) < 0.01
                && Logic.NormalizePadAxis(-32768, -32768, 32767) == -1 && Logic.NormalizePadAxis(5, 3, 3) == 0, "pad: stick range");
            check(Logic.PadDirection(0, -1, 1, 1, Logic.PadNone) == Logic.PadUp && Logic.PadDirection(1, 0, 0, 0, Logic.PadNone) == Logic.PadRight, "pad: d-pad wins over the stick");
            check(Logic.PadDirection(0, 0, 0.1, 0.2, Logic.PadDown) == Logic.PadNone && Logic.PadDirection(0, 0, 0, 0.9, Logic.PadNone) == Logic.PadDown
                && Logic.PadDirection(0, 0, -0.8, 0.1, Logic.PadNone) == Logic.PadLeft, "pad: stick rest and full push");
            check(Logic.PadDirection(0, 0, 0, 0.5, Logic.PadNone) == Logic.PadNone && Logic.PadDirection(0, 0, 0, 0.5, Logic.PadDown) == Logic.PadDown
                && Logic.PadDirection(0, 0, 0, 0.5, Logic.PadUp) == Logic.PadNone, "pad: a half-pushed stick starts nothing, keeps what was held");
            check(Logic.PadKeyFor(Logic.PadDown, Logic.PadOnOther) == Logic.PadKeyNext && Logic.PadKeyFor(Logic.PadUp, Logic.PadOnOther) == Logic.PadKeyPrevious
                && Logic.PadKeyFor(Logic.PadRight, Logic.PadOnOther) == Logic.PadKeyNext && Logic.PadKeyFor(Logic.PadLeft, Logic.PadOnOther) == Logic.PadKeyPrevious, "pad: directions move the focus");
            check(Logic.PadKeyFor(Logic.PadActivate, Logic.PadOnList) == Logic.PadKeyEnter && Logic.PadKeyFor(Logic.PadBack, Logic.PadOnOther) == Logic.PadKeyEscape
                && Logic.PadKeyFor(Logic.PadNone, Logic.PadOnOther) == Logic.PadKeyNone && Logic.PadKeyFor(99, Logic.PadOnOther) == Logic.PadKeyNone, "pad: press, back, nothing");
            check(Logic.PadKeyFor(Logic.PadDown, Logic.PadOnList) == Logic.PadKeyDown && Logic.PadKeyFor(Logic.PadRight, Logic.PadOnList) == Logic.PadKeyNext
                && Logic.PadKeyFor(Logic.PadUp, Logic.PadOnComboOpen) == Logic.PadKeyUp && Logic.PadKeyFor(Logic.PadLeft, Logic.PadOnComboOpen) == Logic.PadKeyNone, "pad: lists and open drop-downs");
            check(Logic.PadKeyFor(Logic.PadDown, Logic.PadOnComboClosed) == Logic.PadKeyNext && Logic.PadKeyFor(Logic.PadRight, Logic.PadOnComboClosed) == Logic.PadKeyDown
                && Logic.PadKeyFor(Logic.PadRight, Logic.PadOnSpinner) == Logic.PadKeyUp && Logic.PadKeyFor(Logic.PadLeft, Logic.PadOnSpinner) == Logic.PadKeyDown, "pad: left / right change a choice or a number");

            // Only the game's sound (RedCast server)
            PlayOptions ga = new PlayOptions(); ga.AppName = "Genshin";
            check(Logic.BuildScrcpyArgs(ga).IndexOf("--audio-source") < 0, "game sound: no uid, sound as before");
            ga.AudioUid = 10234;
            check(CountOf(Logic.BuildScrcpyArgs(ga), "--audio-source=playback") == 1 && Logic.BuildScrcpyArgs(ga).IndexOf("--audio-dup") < 0, "game sound: playback capture, not doubled on the phone");
            ga.Extra = "--no-audio";
            check(Logic.BuildScrcpyArgs(ga).IndexOf("--audio-source") < 0, "game sound: --no-audio in the extra options wins");
            ga.Extra = "--audio-source=mic";
            check(CountOf(Logic.BuildScrcpyArgs(ga), "--audio-source") == 1 && Logic.BuildScrcpyArgs(ga).IndexOf("--audio-source=mic") > 0, "game sound: an own --audio-source wins");
            ga.Extra = ""; ga.AudioUid = 1000;
            check(Logic.BuildScrcpyArgs(ga).IndexOf("--audio-source") < 0, "game sound: a system uid is refused");
            check(Logic.IsAppUid(10000) && Logic.IsAppUid(19999) && Logic.IsAppUid(1010234) && !Logic.IsAppUid(0) && !Logic.IsAppUid(1000) && !Logic.IsAppUid(2000)
                && !Logic.IsAppUid(9999) && !Logic.IsAppUid(20000) && !Logic.IsAppUid(-1) && !Logic.IsAppUid(99910000 + 100000 * 999), "app uid range");
            string confA = Logic.BuildServerConf(false, false, false, "NONE", "NONE", false, false, true, 0, false, "", 10234);
            string confB = Logic.BuildServerConf(false, false, false, "NONE", "NONE", false, false, true, 0, false, "");
            check(confA.EndsWith("audio_uid=10234\n") && confB.IndexOf("audio_uid") < 0 && confA.StartsWith(confB)
                && Logic.BuildServerConf(false, false, false, "NONE", "NONE", false, false, true, 0, false, "", 1000).IndexOf("audio_uid") < 0
                && Logic.BuildConfCommand(confA) != null, "server options: audio_uid only for an app uid, absent = off");
            List<AppEntry> ga1 = Logic.ParseAppList(" - Warframe   com.digitalextremes.warframemobile\n - Warframe Companion   com.digitalextremes.companion\n - Hades II   com.example.hades2\n - Twin   a.b\n - twin   c.d\n");
            check(Logic.FindPackage(ga1, "warframe") == "com.digitalextremes.warframemobile" && Logic.FindPackage(ga1, " Hades ") == "com.example.hades2"
                && Logic.FindPackage(ga1, "War") == null && Logic.FindPackage(ga1, "Twin") == null && Logic.FindPackage(ga1, "Nope") == null
                && Logic.FindPackage(ga1, "") == null && Logic.FindPackage(null, "x") == null, "game package: exact name, else the only one beginning with it");
            check(Logic.IsSafePackage("com.example.game_2") && !Logic.IsSafePackage("com.example;rm") && !Logic.IsSafePackage("nodots") && !Logic.IsSafePackage(null)
                && Logic.PackageUidCommand("com.a.b") == "shell cmd package list packages -U com.a.b" && Logic.PackageUidCommand("a b") == null, "package name check");
            check(Logic.ParsePackageUid("package:com.a.bc uid:10300\npackage:com.a.b uid:10234\r\n", "com.a.b") == 10234
                && Logic.ParsePackageUid("package:com.a.b uid:10234,1010234\n", "com.a.b") == 10234
                && Logic.ParsePackageUid("package:com.a.b uid:1000\n", "com.a.b") == -1 && Logic.ParsePackageUid("", "com.a.b") == -1
                && Logic.ParsePackageUid("package:com.a.bc uid:10300\n", "com.a.b") == -1 && Logic.ParsePackageUid(null, "com.a.b") == -1, "package uid line");
            check(Logic.ExtraHasAudio("--audio-dup") && Logic.ExtraHasAudio("--audio-source=output") && !Logic.ExtraHasAudio("--audio-codec=opus") && !Logic.ExtraHasAudio(null), "extra options that choose the sound");
            PlayOptions gs = new PlayOptions(); gs.GameAudio = true; gs.AudioUid = 10234;
            check(Logic.TextToOptions(Logic.OptionsToText(gs)).GameAudio && Logic.TextToOptions(Logic.OptionsToText(gs)).AudioUid == -1 && !Logic.TextToOptions("").GameAudio, "game sound setting is saved, the uid is not");

            check(Logic.IsStopRequest("[server] INFO: [redcast] stop requested: Create + Options held on a controller") && !Logic.IsStopRequest("[server] INFO: [redcast] stop hold: watching the controller on /dev/input/event10")
                && !Logic.IsStopRequest(null) && !Logic.IsStopRequest(""), "stop request line from the phone side");

            // Linux: the PC's screen lock is held off while the game runs
            PlayOptions ss = new PlayOptions(); ss.AppName = "Genshin";
            check(CountOf(Logic.BuildScrcpyArgs(ss), "--disable-screensaver") == 1, "screen lock held off by default");
            ss.Extra = "--disable-screensaver";
            check(CountOf(Logic.BuildScrcpyArgs(ss), "--disable-screensaver") == 1, "--disable-screensaver in the extra options is not doubled");

            if (fails > 0) Console.WriteLine("SelfTest: " + fails + " of " + checks + " checks failed");
            return fails;
        }
    }
}
