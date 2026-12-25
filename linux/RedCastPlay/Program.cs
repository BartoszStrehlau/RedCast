// RedCast Play (Linux) - small control panel: starts a game through scrcpy and switches the phone's cooling over adb.
// Port of the Windows RedCastPlay.cs. Logic.cs and SelfTests.cs are copies of its logic and tests; PlayWindow.cs is the panel.
using System;
using System.Collections.Generic;
using System.IO;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

namespace RedCastPlay
{
    public class App : Application
    {
        internal static string Dir, AdbPath, ScrcpyPath;
        internal static string AppFromArg;      // --app <name>: the game for this run, null = the saved one
        internal static bool AutoStart;         // --start: press Start by itself and close when the game ends
        internal static List<string> Unknown = new List<string>();

        public override void Initialize()
        {
            Styles.Add(new FluentTheme());
            RequestedThemeVariant = ThemeVariant.Default;   // follows the desktop's light or dark setting
        }

        public override void OnFrameworkInitializationCompleted()
        {
            IClassicDesktopStyleApplicationLifetime desktop = ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
            if (desktop != null) desktop.MainWindow = new PlayWindow(Dir, AdbPath, ScrcpyPath, Unknown);
            base.OnFrameworkInitializationCompleted();
        }
    }

    public static class Program
    {
        [STAThread]
        public static int Main(string[] args)
        {
            string dir = AppContext.BaseDirectory;   // folder with scrcpy-server-redcast (and optionally adb and scrcpy); RedCastPlay.sh passes --dir <repo>/bin
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--self-test")
                {
                    int fails = SelfTests.SelfTest();
                    Console.WriteLine(fails == 0 ? "SelfTest: all checks passed" : "SelfTest: " + fails + " failed");
                    return fails == 0 ? 0 : 1;
                }
                if (args[i] == "--dir" && i + 1 < args.Length) dir = args[++i];
                else if (args[i] == "--app" && i + 1 < args.Length) App.AppFromArg = args[++i];
                else if (args[i] == "--start") App.AutoStart = true;
                else if (!string.IsNullOrEmpty(args[i])) App.Unknown.Add(args[i]);
            }
            try { dir = Path.GetFullPath(dir.Trim().Trim('"')); }
            catch (Exception ex) { Console.WriteLine("RedCast Play: bad folder " + dir + ": " + ex.Message); return 1; }
            string adb = FindProgram(dir, "adb"), scrcpy = FindProgram(dir, "scrcpy");
            if (adb == null) { Console.WriteLine("RedCast Play: adb not found (next to RedCast Play or on PATH)."); return 1; }
            if (scrcpy == null) { Console.WriteLine("RedCast Play: scrcpy not found (next to RedCast Play or on PATH)."); return 1; }
            App.Dir = dir; App.AdbPath = adb; App.ScrcpyPath = scrcpy;
            Console.WriteLine("RedCast Play: window open. Close the window (not this terminal) to stop cleanly.");
            try
            {
                return AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace().StartWithClassicDesktopLifetime(args);
            }
            catch (Exception ex) { Console.WriteLine("RedCast Play failed: " + ex); return 1; }
        }

        // A program next to RedCast Play, else the first one of that name on PATH. Null if neither exists.
        static string FindProgram(string dir, string name)
        {
            string local = Path.Combine(dir, name);
            if (File.Exists(local)) return local;
            foreach (string p in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':'))
            {
                if (p.Length == 0) continue;
                string f = Path.Combine(p, name);
                if (File.Exists(f)) return f;
            }
            return null;
        }
    }
}
