// RedCast - a small low-latency viewer for the RedMagic / nubia wired cast (cn.nubia.touping).
//
// It replaces SmartCast Studio on the PC: it starts the phone's own cast session (so the phone's bubble and
// touchpad work), then decodes and shows the video the way scrcpy does: one decoder thread, no frame queues,
// every finished frame drawn at once, no VSync. Mouse and keyboard are sent to the phone with scrcpy-like
// controls.
//
// Protocol notes are in PROTOCOL.md (reverse-engineered from SmartCast Studio 2.2.8 and the phone app).
//
// LINUX VERSION. Built once with the .NET SDK (dotnet build) into a normal program. It uses the system's own
// FFmpeg and SDL3 libraries, adb from PATH (or next to the program), and scrcpy's server file for the real mouse
// and keyboard. The Windows menu bar is replaced by a KDE menu (F10 or Alt+M), Windows message boxes by kdialog.
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RedCast
{
static class Av
{
    const string C = "libavcodec.so.63";
    const string U = "libavutil.so.61";
    [DllImport(C)] public static extern IntPtr avcodec_find_decoder(int id);
    [DllImport(C)] public static extern IntPtr avcodec_alloc_context3(IntPtr codec);
    [DllImport(C)] public static extern void avcodec_free_context(ref IntPtr ctx);
    [DllImport(C)] public static extern int avcodec_open2(IntPtr ctx, IntPtr codec, ref IntPtr options);
    [DllImport(C)] public static extern int avcodec_send_packet(IntPtr ctx, IntPtr pkt);
    [DllImport(C)] public static extern int avcodec_receive_frame(IntPtr ctx, IntPtr frame);
    [DllImport(C)] public static extern IntPtr av_packet_alloc();
    [DllImport(C)] public static extern void av_packet_free(ref IntPtr pkt);
    [DllImport(C)] public static extern int av_new_packet(IntPtr pkt, int size);
    [DllImport(C)] public static extern void av_packet_unref(IntPtr pkt);
    [DllImport(U)] public static extern IntPtr av_frame_alloc();
    [DllImport(U)] public static extern void av_frame_free(ref IntPtr frame);
    [DllImport(U)] public static extern void av_frame_unref(IntPtr frame);
    [DllImport(U)] public static extern void av_frame_move_ref(IntPtr dst, IntPtr src);
    [DllImport(U)] public static extern int av_dict_set(ref IntPtr pm, string key, string value, int flags);
    [DllImport(U)] public static extern void av_dict_free(ref IntPtr pm);
    [DllImport(U)] public static extern void av_log_set_level(int level);
}

[StructLayout(LayoutKind.Sequential)]
struct FRect { public float x, y, w, h; }

[StructLayout(LayoutKind.Sequential)]
struct AudioSpec { public int format; public int channels; public int freq; }

static class SDL
{
    const string L = "libSDL3.so.0";
    [DllImport(L)] [return: MarshalAs(UnmanagedType.I1)] public static extern bool SDL_Init(uint flags);
    [DllImport(L)] public static extern void SDL_Quit();
    [DllImport(L)] public static extern IntPtr SDL_GetError();
    [DllImport(L)] [return: MarshalAs(UnmanagedType.I1)] public static extern bool SDL_SetHint(string name, string value);
    [DllImport(L)] public static extern IntPtr SDL_CreateWindow(byte[] titleUtf8, int w, int h, ulong flags);
    [DllImport(L)] [return: MarshalAs(UnmanagedType.I1)] public static extern bool SDL_SetWindowTitle(IntPtr window, byte[] titleUtf8);
    [DllImport(L)] [return: MarshalAs(UnmanagedType.I1)] public static extern bool SDL_SetWindowFullscreen(IntPtr window, [MarshalAs(UnmanagedType.I1)] bool fullscreen);
    [DllImport(L)] [return: MarshalAs(UnmanagedType.I1)] public static extern bool SDL_GetWindowSize(IntPtr window, out int w, out int h);
    [DllImport(L)] public static extern uint SDL_GetWindowProperties(IntPtr window);
    [DllImport(L)] public static extern IntPtr SDL_GetPointerProperty(uint props, string name, IntPtr defaultValue);
    [DllImport(L)] public static extern ushort SDL_GetModState();
    [DllImport(L)] [return: MarshalAs(UnmanagedType.I1)] public static extern bool SDL_SetWindowRelativeMouseMode(IntPtr window, [MarshalAs(UnmanagedType.I1)] bool enabled);
    [DllImport(L)] public static extern IntPtr SDL_CreateRenderer(IntPtr window, IntPtr name);
    [DllImport(L)] public static extern IntPtr SDL_CreateTexture(IntPtr renderer, uint format, int access, int w, int h);
    [DllImport(L)] public static extern void SDL_DestroyTexture(IntPtr texture);
    [DllImport(L)] [return: MarshalAs(UnmanagedType.I1)] public static extern bool SDL_UpdateYUVTexture(IntPtr texture, IntPtr rect, IntPtr y, int yPitch, IntPtr u, int uPitch, IntPtr v, int vPitch);
    [DllImport(L)] [return: MarshalAs(UnmanagedType.I1)] public static extern bool SDL_SetRenderDrawColor(IntPtr renderer, byte r, byte g, byte b, byte a);
    [DllImport(L)] [return: MarshalAs(UnmanagedType.I1)] public static extern bool SDL_RenderClear(IntPtr renderer);
    [DllImport(L)] [return: MarshalAs(UnmanagedType.I1)] public static extern bool SDL_RenderTexture(IntPtr renderer, IntPtr texture, IntPtr src, ref FRect dst);
    [DllImport(L)] [return: MarshalAs(UnmanagedType.I1)] public static extern bool SDL_RenderPresent(IntPtr renderer);
    [DllImport(L)] [return: MarshalAs(UnmanagedType.I1)] public static extern bool SDL_GetCurrentRenderOutputSize(IntPtr renderer, out int w, out int h);
    [DllImport(L)] [return: MarshalAs(UnmanagedType.I1)] public static extern bool SDL_WaitEventTimeout(byte[] ev, int timeoutMs);
    [DllImport(L)] [return: MarshalAs(UnmanagedType.I1)] public static extern bool SDL_PushEvent(byte[] ev);
    [DllImport(L)] public static extern IntPtr SDL_OpenAudioDeviceStream(uint devid, ref AudioSpec spec, IntPtr callback, IntPtr userdata);
    [DllImport(L)] [return: MarshalAs(UnmanagedType.I1)] public static extern bool SDL_ResumeAudioStreamDevice(IntPtr stream);
    [DllImport(L)] [return: MarshalAs(UnmanagedType.I1)] public static extern bool SDL_PutAudioStreamData(IntPtr stream, byte[] buf, int len);
    [DllImport(L)] public static extern int SDL_GetAudioStreamQueued(IntPtr stream);
    [DllImport(L)] [return: MarshalAs(UnmanagedType.I1)] public static extern bool SDL_ClearAudioStream(IntPtr stream);
    [DllImport(L)] [return: MarshalAs(UnmanagedType.I1)] public static extern bool SDL_SetAudioStreamGain(IntPtr stream, float gain);

    public static string Error() { return Marshal.PtrToStringAnsi(SDL_GetError()); }
    public static byte[] Utf8(string s) { return Encoding.UTF8.GetBytes(s + "\0"); }
}

public static class Program
{
    const string Package = "cn.nubia.touping";
    const string Activity = "cn.nubia.touping/.WiredTouPingMainActivity";
    const string SocketName = "scrcpy";   // abstract socket name hard-coded in the phone app

    // AVPacket / AVFrame field offsets (64-bit). These first fields have not moved in many FFmpeg versions;
    // the code still checks them at run time and stops with a clear message if they do not match.
    const int PKT_PTS = 8, PKT_DATA = 24, PKT_SIZE = 32;
    const int FRM_DATA = 0, FRM_LINESIZE = 64, FRM_WIDTH = 104, FRM_HEIGHT = 108, FRM_FORMAT = 116;

    // menu command ids
    const int CmdFullscreen = 100, CmdRestart = 101, CmdLaunch = 102, CmdToExternal = 103, CmdToPhone = 104, CmdGameCube = 105, CmdExit = 109;
    const int CmdFixOverlays = 630;
    // Screen-off casting: the phone keeps its own screen dark (a cover window over it) while casting. That cover also
    // catches mouse clicks meant for a game on the phone screen. The cast protocol's message 9 toggles it.
    const int CmdScreenOff = 640;
    static volatile bool screenOffCast;
    const int CmdBitrate0 = 200;                       // + index into BitrateChoices
    const int CmdFps0 = 300;                           // + index into FpsChoices
    const int CmdRes2400 = 310, CmdResNative = 311;
    const int CmdHome = 400, CmdBack = 401, CmdAppSwitch = 402, CmdNotifications = 403, CmdCloseNotifications = 404, CmdControl = 420;
    const int CmdInputTouch = 430, CmdInputReal = 431;
    const int CmdRefreshMenu = 1, CmdReattach = 2;
    const int CmdFan = 600, CmdFanMax = 601, CmdFanLight = 602, CmdLiquid = 603;
    // RedMagic cooling switches. These are ordinary Android settings (the phone's own fan screen writes the same ones).
    static readonly string[] PhoneKeys = { "fan_state_of_manual", "fan_state_of_mode", "fan_state_of_colorful_light_switch", "liquid_cooling_main_switch" };
    static bool fanOn, fanMax, fanLight, liquidOn;
    // The phone's game assistant has a small game panel for the external window (bottom-left corner), but it skips it
    // when it sees a PC cast (setting tp_type_for_games = 3, written by the cast app). While the switch is on the viewer
    // keeps that setting at 0 and puts the old value back when the switch goes off or the viewer closes.
    const int CmdGamePanel = 610;
    // The cast app's own "privacy mode" for USB casting (banner notifications, calls and similar are not shown in the
    // cast). The phone reports it as {"private_mode_switch":"1"} and takes the same key from the PC to change it.
    const int CmdPrivacy = 620;
    static volatile bool privateMode;
    static volatile bool gamePanel;
    static string savedTpType;              // value to put back (null = the viewer has not changed it)
    static readonly object tpLock = new object();
    const int CmdVol0 = 500;                           // + index into VolumeChoices
    const int CmdSound0 = 510;                         // + index into SoundSources
    const int CmdSplitAudio = 520, CmdPhoneVolUp = 530, CmdPhoneVolDown = 531;
    static readonly int[] VolumeChoices = { 100, 75, 50, 25, 0 };   // percent, this window only
    // What the phone sends as sound (the cast app's own numbering): 2 system, 1 system + microphone, 3 microphone, 0 nothing
    static readonly int[] SoundSources = { 2, 1, 3, 0 };
    static readonly string[] SoundSourceNames = { "Phone sound", "Phone sound + microphone", "Microphone only", "Nothing (sound stays on the phone)" };
    static readonly int[] BitrateChoices = { 4, 8, 16, 24, 48 };   // Mbit/s
    static readonly int[] FpsChoices = { 60, 90, 120, 144 };

    // settings (start options, changeable from the menu)
    static int port = 27183;
    static int maxFps = 120;          // 120: the phone then sends ~90 fps instead of ~70
    static int heightLevel = 1;       // 1 = 2400 on the long side, 0 = the phone's native resolution
    static int liveBitrate = 16;      // Mbit/s, 0 = leave the phone's default (48)
    static bool control = true;       // send mouse and keyboard to the phone
    static int volumePercent = 100;   // loudness of this window's sound
    static volatile int soundSource = 2;
    static bool splitAudio;           // phone setting: the cast app's sound to the PC, other apps stay on the phone

    // app state (lives across cast restarts)
    static string adbPath;
    static IntPtr window, renderer, texture;
    static readonly IntPtr hwnd = IntPtr.Zero;   // kept so the message-box calls read the same as on Windows
    static int texW, texH;
    static bool isFull;
    static volatile bool restartRequested;
    static IntPtr audioStream = IntPtr.Zero;
    static IntPtr pendingFrame, renderFrame;
    static readonly ConcurrentQueue<int> commands = new ConcurrentQueue<int>();
    static readonly byte[] ev = new byte[128];

    // cast session state
    static Socket sVideo, sAudio, sControl;
    static volatile bool quit;
    static volatile string endReason;
    static readonly object sendLock = new object();
    static readonly object frameLock = new object();
    static bool hasPending;
    static long pendingStamp;
    static int wakePosted;
    static volatile bool bitratePending;

    // input state
    static int touchButton;                 // mouse button that currently holds the touch down, 0 = none
    static volatile bool textFocus;         // phone says a text field has focus (then key repeats are useful)
    static int lastTouchX, lastTouchY;      // where the held touch currently is
    static bool forceSend;                  // lets the release messages through while the cast is closing
    static readonly System.Collections.Generic.HashSet<int> sentKeys = new System.Collections.Generic.HashSet<int>();   // keys held through the cast
    static FRect box;                       // where the picture sits inside the window
    static int outW, outH, frameW, frameH;
    static readonly int[] KeyMap = BuildKeyMap();

    // real mouse and keyboard (scrcpy helper)
    static string scrcpyDir;
    static bool realInput, captured, altAlone;
    static Socket sHid;
    static Process hidProc;
    static int hidPort;
    static volatile int helperDisplay;      // display the real mouse and keyboard are attached to (0 = phone screen)
    static byte hidButtons, hidMods;
    static int leftKey, rightKey;           // keyboard keys sent for the left / right mouse button (0 = real button)
    static float accX, accY;
    static readonly System.Collections.Generic.List<int> hidKeys = new System.Collections.Generic.List<int>();

    // statistics
    static long stBytes, stDecoded, stPresented, stDecodeTicks, stLatencyTicks, stLatencyMaxTicks, stSkipped, stAudioDrops;
    static long heartbeats, lastHeartbeatTicks;
    static bool heartbeatWarned;
    static long minClockDiff = long.MaxValue, stLateUs, stLateMaxUs;
    static long ttBytes, ttPresented, lastReport, lastTitle;

    public static int Main(string[] args)
    {
        bool fullscreen = false, noAudio = false, startReal = false, selfTest = false;
        string baseDir = AppContext.BaseDirectory;   // folder with scrcpy-server (and optionally adb); RedCast.sh passes --dir <repo>/bin
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i].ToLowerInvariant();
            if (a == "--fullscreen" || a == "-f") fullscreen = true;
            else if (a == "--no-audio") noAudio = true;
            else if (a == "--no-control") control = false;        // view only: do not send mouse or keyboard
            else if (a == "--native") heightLevel = 0;            // phone's native resolution instead of 2400 wide
            else if (a == "--bitrate" && i + 1 < args.Length) liveBitrate = int.Parse(args[++i]);   // Mbit/s, 0 = phone default (48)
            else if (a == "--fps" && i + 1 < args.Length) maxFps = int.Parse(args[++i]);
            else if (a == "--port" && i + 1 < args.Length) port = int.Parse(args[++i]);
            else if (a == "--dir" && i + 1 < args.Length) baseDir = args[++i];
            else if (a == "--ignore-smartcast") { }   // accepted for the Windows start lines; SmartCast does not exist here
            else if (a == "--real-input" || a == "--game") startReal = true;   // start with real mouse and keyboard
            else if (a == "--left-key" && i + 1 < args.Length) { leftKey = KeyNumber(args[++i]); startReal = true; }
            else if (a == "--right-key" && i + 1 < args.Length) { rightKey = KeyNumber(args[++i]); startReal = true; }
            else if (a == "--game-panel") gamePanel = true;
            else if (a == "--self-test") selfTest = true;   // checks the libraries and the window without a phone
            else { Console.WriteLine("Unknown option: " + args[i]); return 2; }
        }

        scrcpyDir = baseDir;
        if (selfTest) return SelfTest();
        // adb: next to the program if there, otherwise the one on PATH (Android platform-tools).
        adbPath = FindProgram(baseDir, "adb");
        if (adbPath == null) { Console.WriteLine("adb was not found (next to RedCast or on PATH). Install Android platform-tools."); return 2; }
        // Ctrl+C, closing the terminal and shut-down must end the cast cleanly: a viewer that vanishes while a game
        // sits in the phone's external window can leave the phone stuck (once it restarted by itself).
        foreach (PosixSignal sig in new PosixSignal[] { PosixSignal.SIGINT, PosixSignal.SIGTERM, PosixSignal.SIGHUP })
        {
            signalHandlers.Add(PosixSignalRegistration.Create(sig, delegate(PosixSignalContext ctx)
            {
                ctx.Cancel = true;   // do not die at once: let the cast close first
                // A closed terminal makes every later Console.WriteLine fail, and the first line of the cleanup is one:
                // the "close" message to the phone would then be skipped. Send the text nowhere from now on.
                if (ctx.Signal == PosixSignal.SIGHUP) { Console.SetOut(TextWriter.Null); Console.SetError(TextWriter.Null); }
                End(ctx.Signal == PosixSignal.SIGINT ? "stopped with Ctrl+C" : ctx.Signal == PosixSignal.SIGHUP ? "terminal closed" : "stopped by the system");
                restartRequested = false;
                if (ctx.Signal != PosixSignal.SIGINT)
                {
                    // The terminal or the system wants the process gone: no time for questions; wait for the cleanup.
                    consoleClosing = true;
                    shutdownDone.WaitOne(15000);   // the cleanup can take ~11 s (phone closing + external window check)
                    Environment.Exit(0);
                }
            }));
        }

        bool failed = false;
        try
        {
            Console.WriteLine("[1] Waiting for the phone (USB debugging on, cable plugged in)...");
            Adb("wait-for-usb-device");
            CheckPhone();

            SDL.SDL_SetHint("SDL_MOUSE_FOCUS_CLICKTHROUGH", "1");   // the click that activates the window also counts
            if (!SDL.SDL_Init(0x20 /*video*/ | (noAudio ? 0u : 0x10u /*audio*/)))
                throw new Exception("SDL_Init failed: " + SDL.Error());
            window = SDL.SDL_CreateWindow(SDL.Utf8("RedCast"), 1600, 744, 0x20 /*resizable*/ | 0x2000 /*high pixel density*/);
            if (window == IntPtr.Zero) throw new Exception("SDL_CreateWindow failed: " + SDL.Error());
            renderer = SDL.SDL_CreateRenderer(window, IntPtr.Zero);
            if (renderer == IntPtr.Zero) throw new Exception("SDL_CreateRenderer failed: " + SDL.Error());
            BuildMenu();
            Present();
            if (!noAudio)
            {
                // The phone sends raw PCM: 48 kHz, 16-bit, stereo.
                AudioSpec spec = new AudioSpec(); spec.format = 0x8010; spec.channels = 2; spec.freq = 48000;
                audioStream = SDL.SDL_OpenAudioDeviceStream(0xFFFFFFFFu, ref spec, IntPtr.Zero, IntPtr.Zero);
                if (audioStream == IntPtr.Zero) Console.WriteLine("    (no sound: " + SDL.Error() + ")");
                else { SDL.SDL_ResumeAudioStreamDevice(audioStream); ApplyVolume(); }
            }
            splitAudio = Adb("shell settings get global enable_split_audio").Trim() == "true";
            ReadPhoneSettings();
            UpdateMenuChecks();
            pendingFrame = Av.av_frame_alloc();
            renderFrame = Av.av_frame_alloc();
            if (fullscreen) ToggleFullscreen();
            if (startReal) { SetRealInput(true); UpdateMenuChecks(); }
            StartThread(WatchMirrorDisplay, "watch");
            StartThread(WatchGamePanel, "game panel");
            StartThread(WatchPhoneSettings, "phone settings");

            // One pass per cast session. A menu choice that needs a new session (frame rate, resolution) loops.
            do
            {
                restartRequested = false;
                RunSession();
                if (restartRequested) Console.WriteLine("    Restarting the cast with the new settings...");
            } while (restartRequested);
        }
        catch (Exception e)
        {
            failed = true;
            Console.WriteLine("Error: " + e.Message);
        }
        finally
        {
            try { StopHelper(); } catch { }
            try { gamePanel = false; RestoreTpType(); } catch { }
            try { CheckOverlaysOnExit(); } catch { }
            try { SDL.SDL_Quit(); } catch { }
        }
        shutdownDone.Set();
        return failed || (endReason != null && endReason.StartsWith("error")) ? 1 : 0;
    }

    // kept in a list so they stay registered (a collected registration stops working)
    static readonly System.Collections.Generic.List<PosixSignalRegistration> signalHandlers = new System.Collections.Generic.List<PosixSignalRegistration>();
    static readonly ManualResetEvent shutdownDone = new ManualResetEvent(false);
    static volatile bool consoleClosing;        // the terminal is closing or the system is shutting down

    // --self-test: everything the viewer needs on this PC, without a phone. Prints one line per part.
    static int SelfTest()
    {
        int bad = 0;
        Action<string, bool, string> line = delegate(string what, bool ok, string detail)
        {
            Console.WriteLine((ok ? "  OK    " : "  FAIL  ") + what + (detail.Length > 0 ? "   " + detail : ""));
            if (!ok) bad++;
        };
        string adb = FindProgram(scrcpyDir, "adb");
        line("adb", adb != null, adb ?? "not found (next to RedCast or on PATH)");
        string server = Path.Combine(scrcpyDir, "scrcpy-server");
        line("scrcpy-server " + ScrcpyServerVersion, File.Exists(server), server);
        line("kdialog (menu and questions)", DialogProgram() != null, DialogProgram() ?? "not found: no menu, shortcuts only");
        try
        {
            IntPtr codec = Av.avcodec_find_decoder(27);
            IntPtr ctx = codec == IntPtr.Zero ? IntPtr.Zero : Av.avcodec_alloc_context3(codec);
            IntPtr opts = IntPtr.Zero;
            bool opened = ctx != IntPtr.Zero && Av.avcodec_open2(ctx, codec, ref opts) == 0;
            line("FFmpeg H.264 decoder", opened, "libavcodec.so.63");
            if (ctx != IntPtr.Zero) Av.avcodec_free_context(ref ctx);
            IntPtr f = Av.av_frame_alloc();
            line("FFmpeg frames", f != IntPtr.Zero, "libavutil.so.61");
            if (f != IntPtr.Zero) Av.av_frame_free(ref f);
        }
        catch (Exception e) { line("FFmpeg", false, e.Message); }
        try
        {
            if (!SDL.SDL_Init(0x20 | 0x10)) { line("SDL3 video and audio", false, SDL.Error()); return 1; }
            line("SDL3 video and audio", true, "libSDL3.so.0");
            IntPtr w = SDL.SDL_CreateWindow(SDL.Utf8("RedCast self-test"), 480, 270, 0x20 | 0x2000);
            line("window", w != IntPtr.Zero, w == IntPtr.Zero ? SDL.Error() : "");
            IntPtr r = w == IntPtr.Zero ? IntPtr.Zero : SDL.SDL_CreateRenderer(w, IntPtr.Zero);
            line("renderer", r != IntPtr.Zero, r == IntPtr.Zero ? SDL.Error() : "");
            if (r != IntPtr.Zero)
            {
                IntPtr t = SDL.SDL_CreateTexture(r, 0x56555949 /*IYUV*/, 1 /*streaming*/, 1280, 720);
                line("video texture (YUV)", t != IntPtr.Zero, t == IntPtr.Zero ? SDL.Error() : "");
                byte[] e = new byte[128];
                for (int i = 0; i < 30; i++)
                {
                    SDL.SDL_SetRenderDrawColor(r, (byte)(150 + i * 3), 20, 30, 255);   // a red window for about a second
                    SDL.SDL_RenderClear(r); SDL.SDL_RenderPresent(r);
                    while (SDL.SDL_WaitEventTimeout(e, 33)) { }
                }
                if (t != IntPtr.Zero) SDL.SDL_DestroyTexture(t);
            }
            AudioSpec spec = new AudioSpec(); spec.format = 0x8010; spec.channels = 2; spec.freq = 48000;
            IntPtr a = SDL.SDL_OpenAudioDeviceStream(0xFFFFFFFFu, ref spec, IntPtr.Zero, IntPtr.Zero);
            line("sound output (48 kHz stereo)", a != IntPtr.Zero, a == IntPtr.Zero ? SDL.Error() : "");
            SDL.SDL_Quit();
        }
        catch (Exception e) { line("SDL3", false, e.Message); }
        Console.WriteLine(bad == 0 ? "All parts work. Plug in the phone and start RedCast." : bad + " part(s) failed.");
        return bad == 0 ? 0 : 1;
    }

    // A program next to RedCast, else the first one of that name on PATH. Null if neither exists.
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

    // ---- one cast session: connect, show, clean up ----
    static void RunSession()
    {
        quit = false; endReason = null; hasPending = false; wakePosted = 0; touchButton = 0;
        bitratePending = false; minClockDiff = long.MaxValue;
        sVideo = null; sAudio = null; sControl = null;
        TcpListener listener = null;
        bool phoneStarted = false;
        Thread[] threads = new Thread[0];
        try
        {
            // The phone connects to us: adb forwards its abstract socket "scrcpy" to this TCP port.
            int p = port;
            for (; ; p++)
            {
                try { listener = new TcpListener(IPAddress.Loopback, p); listener.Start(8); break; }
                catch (SocketException) { listener = null; if (p >= port + 10) throw new Exception("No free port near " + port); }
            }
            Console.WriteLine("[2] Starting the phone's cast (port " + p + ", " + (liveBitrate == 0 ? "48" : liveBitrate.ToString()) + " Mbit/s, " + maxFps + " fps, " + (heightLevel == 0 ? "native size" : "2400 wide") + ")");
            SetTitle("RedCast - waiting for the phone");
            // Never kill the phone's cast app while a game sits in its external window: the phone's system can
            // be left stuck in that mode (dead gestures, no power menu). Only clear a leftover idle instance.
            if (MirrorModeOn())
                throw new Exception("The phone still has a game in the external window from an earlier cast. Take it out on the phone first (three-finger swipe left on the touchpad, or the bubble), then start again.");
            Adb("shell am force-stop " + Package);
            Adb("reverse localabstract:" + SocketName + " tcp:" + p);
            phoneStarted = true;
            string am = Adb("shell am start -n " + Activity + " --ez is_quick_mode true --ez is_nowireless true --ei maxFps " + maxFps +
                            " --ei height_level " + heightLevel + " --ei bitrate " + liveBitrate + " --ei connet_port " + p);
            if (am.IndexOf("Error", StringComparison.OrdinalIgnoreCase) >= 0) throw new Exception("Could not start the cast app: " + am.Trim());

            Console.WriteLine("[3] Waiting for the phone to connect. If the phone shows a question, accept it.");
            sVideo = Accept(listener, "video");
            sAudio = Accept(listener, "audio");
            Socket c = Accept(listener, "control");
            sVideo.ReceiveBufferSize = 4 * 1024 * 1024;
            c.NoDelay = true;
            sControl = c;

            if (audioStream != IntPtr.Zero) SDL.SDL_ClearAudioStream(audioStream);
            lastHeartbeatTicks = Stopwatch.GetTimestamp();
            heartbeats = 0; heartbeatWarned = false;
            threads = new Thread[] { StartThread(VideoLoop, "video"), StartThread(AudioLoop, "audio"), StartThread(ControlLoop, "control") };
            Console.WriteLine("[4] Connected. F10 or Alt+M = menu. Alt+F or F11 = fullscreen. Close the window to stop.");
            if (control) Console.WriteLine("    Mouse = touch, wheel = scroll, keyboard = keys. Shift+right click = Back, Shift+middle click = Home. Alt+H/B/S/N like scrcpy.");

            lastReport = lastTitle = Stopwatch.GetTimestamp();
            while (!quit)
            {
                if (SDL.SDL_WaitEventTimeout(ev, 200)) HandleEvent();
                Report();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            End("error: " + e.Message);
            restartRequested = false;
        }
        finally
        {
            Console.WriteLine("[5] Stopping the cast (" + (endReason ?? "done") + ")");
            quit = true;
            ReleaseTouchInput();
            if (sControl != null)
            {
                // Same "close" message SmartCast sends: the phone ends its cast cleanly.
                // Then WAIT for the phone to finish: it closes the control connection itself when its own
                // shutdown (leaving the external window, telling the system) is done.
                try { byte[] m = TextMessage(12, "{\"set_mirrorclose_control\":\"1\"}"); lock (sendLock) { sControl.Send(m); } } catch { }
                try { if (threads.Length == 3) threads[2].Join(6000); else Thread.Sleep(1000); } catch { }
            }
            foreach (Socket s in new Socket[] { sControl, sAudio, sVideo })
            {
                if (s == null) continue;
                try { s.Shutdown(SocketShutdown.Both); } catch { }
                try { s.Close(); } catch { }
            }
            if (listener != null) { try { listener.Stop(); } catch { } }
            foreach (Thread t in threads) { try { t.Join(3000); } catch { } }
            sControl = null;
            if (phoneStarted)
            {
                try { Adb("reverse --remove localabstract:" + SocketName); } catch { }
                // No force-stop here any more. If the phone has not left the external window by itself, say so
                // and leave it alone; killing the app now is what can hang the phone.
                try
                {
                    for (int i = 0; i < 10 && MirrorModeOn(); i++) Thread.Sleep(500);
                    if (MirrorModeOn())
                    {
                        Console.WriteLine("    The phone still shows a game in the external window. Take it out on the phone");
                        Console.WriteLine("    (three-finger swipe left on the touchpad, or the bubble) before starting the cast again.");
                        restartRequested = false;
                    }
                }
                catch { }
            }
        }
    }

    // ---- window events ----
    static void HandleEvent()
    {
        uint type = BitConverter.ToUInt32(ev, 0);
        if (type == 0x100) End("window closed");                              // SDL_EVENT_QUIT
        else if (type == 0x8000) ShowNewFrame();                              // decoder: "new frame"
        else if (type == 0x8001) { int id; while (commands.TryDequeue(out id)) HandleCommand(id); }   // menu click
        else if (type >= 0x202 && type <= 0x20B) Present();                   // window shown / resized
        else if (type == 0x300 || type == 0x301)                              // key down / up
        {
            int scancode = BitConverter.ToInt32(ev, 24);
            int mod = BitConverter.ToUInt16(ev, 32);
            bool down = type == 0x300, repeat = ev[37] != 0;
            // Left Alt is the shortcut key, like in scrcpy, and is not sent to the phone itself.
            bool alt = (mod & 0x0100) != 0, shiftKey = (mod & 0x0003) != 0;
            if (down && scancode != 226) altAlone = false;
            if (scancode == 68 /*F11*/ || (alt && scancode == 9 /*F*/))
            {
                if (down && !repeat) ToggleFullscreen();
            }
            else if (scancode == 67 /*F10*/ || (alt && scancode == 16 /*M*/))   // the menu (Windows had a menu bar)
            {
                if (down && !repeat) OpenMenu();
            }
            else if (scancode == 226 /*left Alt*/)
            {
                // Pressed and released on its own, left Alt frees or grabs the mouse in real-mouse mode (like scrcpy).
                if (down) { if (!repeat) altAlone = true; }
                else if (altAlone && realInput) { altAlone = false; SetCapture(!captured); }
            }
            else if (alt && (scancode == 82 || scancode == 81))               // Alt+Up / Alt+Down = phone volume, like scrcpy
            {
                if (down && control) HandleCommand(scancode == 82 ? CmdPhoneVolUp : CmdPhoneVolDown);
            }
            else if (alt && (scancode == 11 || scancode == 5 || scancode == 22 || scancode == 17))
            {
                if (down && !repeat && control)
                    HandleCommand(scancode == 11 ? CmdHome : scancode == 5 ? CmdBack : scancode == 22 ? CmdAppSwitch
                                  : shiftKey ? CmdCloseNotifications : CmdNotifications);
            }
            else if (control && realInput) { if (!repeat) HidKey(scancode, down); }
            else if (control)
            {
                int keycode = scancode >= 0 && scancode < KeyMap.Length ? KeyMap[scancode] : 0;
                // Windows repeats a held key about 30 times a second. In a game that only floods the phone with
                // extra key presses, so repeats are passed on only while the phone says a text field has focus.
                if (keycode != 0 && (!repeat || textFocus))
                {
                    if (down) sentKeys.Add(keycode); else sentKeys.Remove(keycode);
                    SendKey(down ? 0 : 1, keycode, AndroidMeta(mod));
                }
            }
        }
        else if (type == 0x20F)                                               // window lost focus
        {
            if (captured) SetCapture(false);
            if (realInput) { hidKeys.Clear(); hidMods = 0; SendKeyboardReport(); }
            ReleaseTouchInput();
        }
        else if (control && realInput && type >= 0x400 && type <= 0x403) HandleRealMouse(type);
        else if (control && (type == 0x401 || type == 0x402))                // mouse button down / up
        {
            int button = ev[24];   // 1 left, 2 middle, 3 right, 4 and 5 side buttons
            float mx = BitConverter.ToSingle(ev, 28), my = BitConverter.ToSingle(ev, 32);
            int fx, fy;
            if (type == 0x401)
            {
                // Same as scrcpy with --mouse-bind=++++:bhsn: plain clicks go to the phone, Shift gives shortcuts.
                bool shift = (SDL.SDL_GetModState() & 0x0003) != 0;
                if (shift && button == 3) HandleCommand(CmdBack);
                else if (shift && button == 2) HandleCommand(CmdHome);
                else if (shift && button == 4) HandleCommand(CmdAppSwitch);
                else if (shift && button == 5) HandleCommand(CmdNotifications);
                else if (touchButton == 0 && button >= 1 && button <= 5 && MapPoint(mx, my, false, out fx, out fy))
                {
                    touchButton = button;
                    SendTouch(0, fx, fy, ButtonBit(button));
                }
            }
            else if (button == touchButton)
            {
                MapPoint(mx, my, true, out fx, out fy);
                SendTouch(1, fx, fy, 0);
                touchButton = 0;
            }
        }
        else if (control && type == 0x400 && touchButton != 0)               // mouse moved while pressed
        {
            int fx, fy;
            MapPoint(BitConverter.ToSingle(ev, 28), BitConverter.ToSingle(ev, 32), true, out fx, out fy);
            SendTouch(2, fx, fy, ButtonBit(touchButton));
        }
        else if (control && type == 0x403)                                    // mouse wheel
        {
            float wx = BitConverter.ToSingle(ev, 24), wy = BitConverter.ToSingle(ev, 28);
            int fx, fy;
            if (MapPoint(BitConverter.ToSingle(ev, 36), BitConverter.ToSingle(ev, 40), false, out fx, out fy))
                SendScroll(fx, fy, wx > 0 ? 1 : wx < 0 ? -1 : 0, wy > 0 ? 1 : wy < 0 ? -1 : 0);
        }
    }

    // Take the newest decoded frame and draw it at once.
    static void ShowNewFrame()
    {
        Interlocked.Exchange(ref wakePosted, 0);
        long stamp = 0; bool fresh = false;
        lock (frameLock)
        {
            if (hasPending)
            {
                Av.av_frame_unref(renderFrame);
                Av.av_frame_move_ref(renderFrame, pendingFrame);
                hasPending = false; stamp = pendingStamp; fresh = true;
            }
        }
        if (!fresh) return;
        int w = Marshal.ReadInt32(renderFrame, FRM_WIDTH), h = Marshal.ReadInt32(renderFrame, FRM_HEIGHT);
        int fmt = Marshal.ReadInt32(renderFrame, FRM_FORMAT);
        if (w < 16 || h < 16 || w > 8192 || h > 8192) throw new Exception("AVFrame layout mismatch (size " + w + "x" + h + ")");
        if (fmt != 0 && fmt != 12) throw new Exception("Unsupported pixel format " + fmt + " (need YUV 4:2:0)");
        if (texture == IntPtr.Zero || w != texW || h != texH)
        {
            if (texture != IntPtr.Zero) SDL.SDL_DestroyTexture(texture);
            texture = SDL.SDL_CreateTexture(renderer, 0x56555949 /*IYUV*/, 1 /*streaming*/, w, h);
            if (texture == IntPtr.Zero) throw new Exception("SDL_CreateTexture failed: " + SDL.Error());
            texW = w; texH = h;
            Console.WriteLine("    video size " + w + "x" + h);
        }
        SDL.SDL_UpdateYUVTexture(texture, IntPtr.Zero,
            Marshal.ReadIntPtr(renderFrame, FRM_DATA), Marshal.ReadInt32(renderFrame, FRM_LINESIZE),
            Marshal.ReadIntPtr(renderFrame, FRM_DATA + 8), Marshal.ReadInt32(renderFrame, FRM_LINESIZE + 4),
            Marshal.ReadIntPtr(renderFrame, FRM_DATA + 16), Marshal.ReadInt32(renderFrame, FRM_LINESIZE + 8));
        Present();
        long lat = Stopwatch.GetTimestamp() - stamp;
        stPresented++; ttPresented++; stLatencyTicks += lat; if (lat > stLatencyMaxTicks) stLatencyMaxTicks = lat;
    }

    // Draw the current texture letterboxed into the window (black bars, picture never stretched).
    static void Present()
    {
        SDL.SDL_SetRenderDrawColor(renderer, 0, 0, 0, 255);
        SDL.SDL_RenderClear(renderer);
        if (texture != IntPtr.Zero && texW > 0 && texH > 0)
        {
            int ow, oh;
            SDL.SDL_GetCurrentRenderOutputSize(renderer, out ow, out oh);
            float scale = Math.Min((float)ow / texW, (float)oh / texH);
            FRect dst = new FRect();
            dst.w = texW * scale; dst.h = texH * scale; dst.x = (ow - dst.w) / 2; dst.y = (oh - dst.h) / 2;
            box = dst; outW = ow; outH = oh; frameW = texW; frameH = texH;   // remembered for mapping the mouse
            SDL.SDL_RenderTexture(renderer, texture, IntPtr.Zero, ref dst);
        }
        SDL.SDL_RenderPresent(renderer);
    }

    static void SetTitle(string text) { SDL.SDL_SetWindowTitle(window, SDL.Utf8(text)); }

    // Title bar every second (size, fps, bitrate); a detailed line in the console every 5 seconds.
    static void Report()
    {
        long now = Stopwatch.GetTimestamp();
        if (now - lastTitle >= Stopwatch.Frequency)
        {
            double secs = (double)(now - lastTitle) / Stopwatch.Frequency;
            long bytes = Interlocked.Exchange(ref ttBytes, 0);
            if (texW > 0)
                SetTitle(string.Format("RedCast   {0}x{1}   {2:0} fps   {3:0.0} Mbit/s   F10 menu{4}",texW, texH, ttPresented / secs, bytes * 8 / secs / 1e6,
                    !realInput ? "" : captured ? "   [mouse grabbed - Left Alt frees it]" : "   [real mouse - click to grab]"));
            ttPresented = 0; lastTitle = now;
        }
        if (now - lastReport >= 5 * Stopwatch.Frequency)
        {
            double secs = (double)(now - lastReport) / Stopwatch.Frequency;
            long dec = Interlocked.Exchange(ref stDecoded, 0), bytes = Interlocked.Exchange(ref stBytes, 0);
            long decTicks = Interlocked.Exchange(ref stDecodeTicks, 0), skipped = Interlocked.Exchange(ref stSkipped, 0);
            long drops = Interlocked.Exchange(ref stAudioDrops, 0);
            long lateUs = Interlocked.Exchange(ref stLateUs, 0), lateMaxUs = Interlocked.Exchange(ref stLateMaxUs, 0);
            double hbAge = (double)(now - Interlocked.Read(ref lastHeartbeatTicks)) / Stopwatch.Frequency;
            // Protocol check on the control connection: the phone sends a heartbeat (type 2) every 2 seconds.
            if (hbAge > 10 && !heartbeatWarned)
            {
                heartbeatWarned = true;
                Console.WriteLine(Interlocked.Read(ref heartbeats) == 0
                    ? "    Warning: no heartbeat from the phone in 10 s. The cast app (version " + castAppVersion + ", tested " + TestedCastApp + ") may use a different control format; input and settings may not work. Please report this."
                    : "    Warning: the phone stopped sending heartbeats " + hbAge.ToString("0") + " s ago; the cast may be stuck.");
            }
            Console.WriteLine(string.Format(
                "    {0:0} fps shown ({1:0} decoded, {2} skipped), {3:0.0} Mbit/s, decode {4:0.0} ms, PC delay avg {5:0.0} ms max {6:0.0} ms, arrival lateness avg {9:0.0} ms max {10:0.0} ms, sound drops {7}, heartbeat {8:0} s ago",
                stPresented / secs, dec / secs, skipped, bytes * 8 / secs / 1e6,
                dec > 0 ? decTicks * 1000.0 / Stopwatch.Frequency / dec : 0,
                stPresented > 0 ? stLatencyTicks * 1000.0 / Stopwatch.Frequency / stPresented : 0,
                stLatencyMaxTicks * 1000.0 / Stopwatch.Frequency, drops, hbAge,
                dec > 0 ? lateUs / 1000.0 / dec : 0, lateMaxUs / 1000.0));
            stPresented = 0; stLatencyTicks = 0; stLatencyMaxTicks = 0; lastReport = now;
        }
    }

    // ---- menu (KDE dialogs, opened with F10 or Alt+M) ----
    // On Windows this was a plain Windows menu bar attached to the SDL window. An SDL window on Linux has no menu bar,
    // so the same entries open as KDE list dialogs: first the group (File, Video, ...), then the entry. A chosen
    // entry goes through the same command queue the Windows menu used, so HandleCommand is unchanged.
    static volatile bool menuOpen;
    static string Radio(bool on) { return on ? "(•)  " : "( )  "; }
    static string Tick(bool on) { return on ? "[x]  " : "[  ]  "; }

    static void BuildMenu()
    {
        if (DialogProgram() == null) Console.WriteLine("    (no menu: kdialog was not found; the keyboard shortcuts still work)");
    }

    static void UpdateMenuChecks() { }   // the KDE menu reads the current state each time it opens

    static void PostCommand(int id)
    {
        commands.Enqueue(id);
        byte[] e = new byte[128];
        e[0] = 0x01; e[1] = 0x80;   // our event type 0x8001 = "menu command waiting"
        SDL.SDL_PushEvent(e);
    }

    static void OpenMenu()
    {
        if (menuOpen || DialogProgram() == null) return;
        menuOpen = true;
        if (captured) SetCapture(false);   // free the mouse so the menu can be used
        StartThread(delegate
        {
            try
            {
                string[] groups = { "file", "File", "video", "Video", "sound", "Sound", "phone", "Phone", "keys", "Shortcuts" };
                while (true)
                {
                    System.Collections.Generic.List<string> top = new System.Collections.Generic.List<string> { "--menu", "RedCast menu" };
                    top.AddRange(groups);
                    string group = Dialog("RedCast", top.ToArray());
                    if (group == null) return;
                    System.Collections.Generic.List<string> items = new System.Collections.Generic.List<string> { "--menu", Array.IndexOf(groups, group) >= 0 ? groups[Array.IndexOf(groups, group) + 1] : "" };
                    items.AddRange(MenuEntries(group));
                    items.Add("back"); items.Add("«  Back");
                    string pick = Dialog("RedCast", items.ToArray());
                    if (pick == null) return;
                    if (pick == "back") continue;
                    int id;
                    if (int.TryParse(pick, out id)) PostCommand(id);
                    return;
                }
            }
            catch (Exception e) { Console.WriteLine("    menu failed: " + e.Message); }
            finally { menuOpen = false; }
        }, "menu");
    }

    // The entries of one group as (command id, text) pairs, with ticks for the current state. Entries this phone does
    // not have (found by CheckPhone at start) are left out; Windows showed them greyed.
    static System.Collections.Generic.List<string> MenuEntries(string group)
    {
        System.Collections.Generic.List<string> m = new System.Collections.Generic.List<string>();
        Action<int, string> add = delegate(int id, string text) { m.Add(id.ToString()); m.Add(text); };
        if (group == "file")
        {
            add(CmdFullscreen, Tick(isFull) + "Fullscreen    (Alt+F / F11)");
            add(CmdRestart, "Restart cast");
            if (hasExternalWindow)
            {
                add(CmdLaunch, "Launch app in the external window...");
                add(CmdToExternal, "Move the phone-screen app to the external window");
                add(CmdToPhone, "Take the app out of the external window");
            }
            if (hasGamePanel) add(CmdGameCube, "Game Cube: bring the game to the phone screen and open the Game Cube");
            add(CmdExit, "Exit");
        }
        else if (group == "video")
        {
            int bitrate = liveBitrate == 0 ? 48 : liveBitrate;
            for (int i = 0; i < BitrateChoices.Length; i++)
                add(CmdBitrate0 + i, Radio(BitrateChoices[i] == bitrate) + "Bitrate " + BitrateChoices[i] + " Mbit/s" + (BitrateChoices[i] == 48 ? " (phone default)" : ""));
            for (int i = 0; i < FpsChoices.Length; i++)
                add(CmdFps0 + i, Radio(FpsChoices[i] == maxFps) + "Frame rate " + FpsChoices[i] + " fps (restarts cast)");
            add(CmdRes2400, Radio(heightLevel != 0) + "Resolution 2400 wide (restarts cast)");
            add(CmdResNative, Radio(heightLevel == 0) + "Resolution: phone native (restarts cast)");
        }
        else if (group == "sound")
        {
            for (int i = 0; i < VolumeChoices.Length; i++)
                add(CmdVol0 + i, Radio(VolumeChoices[i] == volumePercent) + "Volume of this window: " + (VolumeChoices[i] == 0 ? "mute" : VolumeChoices[i] + " %"));
            for (int i = 0; i < SoundSources.Length; i++)
                add(CmdSound0 + i, Radio(SoundSources[i] == soundSource) + "Phone sends: " + SoundSourceNames[i]);
            if (hasSplitAudio) add(CmdSplitAudio, Tick(splitAudio) + "Separate sound: cast app on the PC, other apps on the phone (restarts cast)");
            add(CmdPhoneVolUp, "Phone volume up    (Alt+Up)");
            add(CmdPhoneVolDown, "Phone volume down    (Alt+Down)");
        }
        else if (group == "phone")
        {
            if (hasFan)
            {
                add(CmdFan, Tick(fanOn) + "Cooling fan");
                add(CmdFanMax, Tick(fanMax) + "Fan at maximum (unticked = smart)");
            }
            if (hasFanLight) add(CmdFanLight, Tick(fanLight) + "Fan light");
            if (hasLiquid) add(CmdLiquid, Tick(liquidOn) + "Liquid cooling");
            if (hasGamePanel) add(CmdGamePanel, Tick(gamePanel) + "Game panel in the external window (bottom-left corner, real mouse)");
            add(CmdPrivacy, Tick(privateMode) + "Privacy mode: hide notifications and calls from the cast");
            add(CmdScreenOff, Tick(screenOffCast) + "Screen-off casting (phone screen dark; blocks clicks on a game on the phone screen)");
            add(CmdFixOverlays, "Fix stuck power menu / invisible Game Cube (restart the phone's system UI)");
        }
        else if (group == "keys")
        {
            add(CmdHome, "Home    (Alt+H / Shift+middle click)");
            add(CmdBack, "Back    (Alt+B / Shift+right click)");
            add(CmdAppSwitch, "App switch    (Alt+S / Shift+4th button)");
            add(CmdNotifications, "Open notifications    (Alt+N / Shift+5th button)");
            add(CmdCloseNotifications, "Close notifications    (Alt+Shift+N)");
            add(CmdControl, Tick(control) + "Send mouse and keyboard to the phone");
            add(CmdInputTouch, Radio(!realInput) + "Input: touch (clicks are taps)");
            add(CmdInputReal, Radio(realInput) + "Input: real mouse and keyboard, for games    (Left Alt frees the mouse)");
        }
        return m;
    }

    // ---- KDE dialogs (stand-ins for the Windows message box and input box) ----
    static string dialogProgram;
    static bool dialogChecked;
    static string DialogProgram()
    {
        if (!dialogChecked) { dialogProgram = FindProgram(AppContext.BaseDirectory, "kdialog"); dialogChecked = true; }
        return dialogProgram;
    }

    // Runs kdialog and waits. Returns what it printed (trimmed) for OK / Yes, null for Cancel / No / closed.
    static string Dialog(string title, params string[] args)
    {
        string exe = DialogProgram();
        if (exe == null) return null;
        ProcessStartInfo psi = new ProcessStartInfo(exe);
        psi.ArgumentList.Add("--title"); psi.ArgumentList.Add(title);
        foreach (string a in args) psi.ArgumentList.Add(a);
        psi.UseShellExecute = false;
        psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
        psi.StandardOutputEncoding = Encoding.UTF8;
        using (Process p = Process.Start(psi))
        {
            Task<string> err = p.StandardError.ReadToEndAsync();
            string output = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            err.Wait();
            return p.ExitCode == 0 ? output.Trim() : null;
        }
    }

    // Same calls as the Windows MessageBoxW: type 0x4 = Yes/No question (returns 6 for Yes, 7 for No), 0x30 = warning.
    static int MessageBoxW(IntPtr owner, string text, string caption, uint type)
    {
        bool question = (type & 0xF) == 4;
        if (DialogProgram() == null)
        {
            Console.WriteLine("    " + caption + ": " + text.Replace("\n", " ") + (question ? " (no dialog program: answered No)" : ""));
            return question ? 7 : 1;
        }
        if (question) return Dialog(caption, "--yesno", text) != null ? 6 : 7;
        Dialog(caption, (type & 0xF0) == 0x30 ? "--sorry" : "--msgbox", text);
        return 1;
    }

    // Same call as Visual Basic's InputBox: "" when cancelled.
    static string InputBox(string prompt, string title, string defaultText)
    {
        return Dialog(title, "--inputbox", prompt, defaultText) ?? "";
    }

    static void HandleCommand(int id)
    {
        if (id == CmdFullscreen) ToggleFullscreen();
        else if (id == CmdRestart) Restart();
        else if (id == CmdExit) End("exit");
        else if (id == CmdLaunch)
        {
            if (captured) SetCapture(false);   // free the mouse so the name box can be used
            Thread t = new Thread(LaunchInExternalWindow);
            t.IsBackground = true; t.Start();
        }
        else if (id == CmdGameCube)
        {
            if (captured) SetCapture(false);   // the Game Cube is used with touch-style clicks on the phone screen
            StartThread(OpenGameCube, "game cube");
        }
        else if (id == CmdFixOverlays)
        {
            StartThread(delegate
            {
                if (MessageBoxW(hwnd, "Restart the phone's system UI?\n\nThis clears the fault where the power menu or the Game Cube opens invisibly and the phone seems frozen. The phone screen flickers once; the cast may need File > Restart cast.", "Fix stuck overlays", 0x24) != 6) return;
                Adb("shell am crash com.android.systemui");
                Console.WriteLine("    phone's system UI restarted");
            }, "fix overlays");
        }
        else if (id == CmdToExternal || id == CmdToPhone)
        {
            bool toExternal = id == CmdToExternal;
            StartThread(delegate
            {
                try
                {
                    if (toExternal)
                    {
                        if (ReadMirrorDisplay() > 0) { Console.WriteLine("    an app is already in the external window"); return; }
                        Console.WriteLine(EnterExternalWindow() ? "    phone-screen app moved to the external window" : "    could not open the external window");
                    }
                    else
                    {
                        if (ReadMirrorDisplay() == 0) { Console.WriteLine("    no app is in the external window"); return; }
                        LeaveExternalWindow();
                        Console.WriteLine("    app taken out of the external window");
                    }
                }
                catch (Exception e) { Console.WriteLine("    mode switch failed: " + e.Message); }
            }, "mode switch");
        }
        else if (id >= CmdBitrate0 && id < CmdBitrate0 + BitrateChoices.Length)
        {
            liveBitrate = BitrateChoices[id - CmdBitrate0];
            SendRaw(TextMessage(12, "{\"usb_frame_bit_control\":" + ((long)liveBitrate * 1000000) + "}"));   // applies at once
            Console.WriteLine("    bitrate set to " + liveBitrate + " Mbit/s");
        }
        else if (id >= CmdFps0 && id < CmdFps0 + FpsChoices.Length) { int f = FpsChoices[id - CmdFps0]; if (f != maxFps) { maxFps = f; Restart(); } }
        else if (id >= CmdVol0 && id < CmdVol0 + VolumeChoices.Length)
        {
            volumePercent = VolumeChoices[id - CmdVol0];
            ApplyVolume();
        }
        else if (id >= CmdSound0 && id < CmdSound0 + SoundSources.Length)
        {
            soundSource = SoundSources[id - CmdSound0];
            SendRaw(TextMessage(12, "{\"set_sound_control\":" + soundSource + "}"));
            Console.WriteLine("    phone sends: " + SoundSourceNames[id - CmdSound0] + (splitAudio ? " (ignored by the phone while separate sound is on)" : ""));
        }
        else if (id == CmdSplitAudio)
        {
            // Same switch as "audio separation" in the phone's cast settings (a phone-wide setting).
            splitAudio = !splitAudio;
            Adb("shell settings put global enable_split_audio " + (splitAudio ? "true" : "false"));
            Console.WriteLine("    separate sound " + (splitAudio ? "on" : "off"));
            Restart();
        }
        else if (id == CmdPhoneVolUp) { SendKey(0, 24, 0); SendKey(1, 24, 0); }
        else if (id == CmdPhoneVolDown) { SendKey(0, 25, 0); SendKey(1, 25, 0); }
        else if (id == CmdReattach) ReattachHelper();
        else if (id == CmdFan) { fanOn = !fanOn; PutPhoneSetting(PhoneKeys[0], fanOn ? 1 : 0, "cooling fan " + (fanOn ? "on" : "off")); }
        else if (id == CmdFanMax) { fanMax = !fanMax; PutPhoneSetting(PhoneKeys[1], fanMax ? 0 : 1, "fan mode " + (fanMax ? "maximum" : "smart")); }
        else if (id == CmdFanLight) { fanLight = !fanLight; PutPhoneSetting(PhoneKeys[2], fanLight ? 1 : 0, "fan light " + (fanLight ? "on" : "off")); }
        else if (id == CmdLiquid) { liquidOn = !liquidOn; PutPhoneSetting(PhoneKeys[3], liquidOn ? 1 : 0, "liquid cooling " + (liquidOn ? "on" : "off")); }
        else if (id == CmdGamePanel)
        {
            gamePanel = !gamePanel;
            if (gamePanel) SetTpTypeZero(); else RestoreTpType();
            // The game assistant only looks again when the external window's display id is written. Writing the same
            // id makes it set up (or remove) the panel at once instead of at the next app change or rotation.
            int d = ReadMirrorDisplay();
            if (d > 0) Adb("shell settings put global app_mirror_displayid " + d);
            Console.WriteLine("    game panel in the external window " + (gamePanel ? "on" : "off"));
        }
        else if (id == CmdScreenOff)
        {
            SendRaw(new byte[] { 9, 0 });   // the phone toggles it (the mode byte is ignored)
            screenOffCast = !screenOffCast;
            Console.WriteLine("    screen-off casting " + (screenOffCast ? "on" : "off"));
        }
        else if (id == CmdPrivacy)
        {
            privateMode = !privateMode;
            SendRaw(TextMessage(12, "{\"private_mode_switch\":" + (privateMode ? 1 : 0) + "}"));
            Console.WriteLine("    privacy mode " + (privateMode ? "on" : "off"));
        }
        else if (id == CmdInputTouch) SetRealInput(false);
        else if (id == CmdInputReal) SetRealInput(true);
        else if (id == CmdRes2400 || id == CmdResNative) { int hl = id == CmdResNative ? 0 : 1; if (hl != heightLevel) { heightLevel = hl; Restart(); } }
        else if (id == CmdHome) { SendKey(0, 3, 0); SendKey(1, 3, 0); }
        else if (id == CmdBack) SendRaw(new byte[] { 4 });
        else if (id == CmdAppSwitch) { SendKey(0, 187, 0); SendKey(1, 187, 0); }
        else if (id == CmdNotifications) SendRaw(new byte[] { 5 });
        else if (id == CmdCloseNotifications) SendRaw(new byte[] { 6 });
        else if (id == CmdControl) control = !control;
        UpdateMenuChecks();
    }

    static void Restart() { restartRequested = true; End("restart"); }

    static void PutPhoneSetting(string key, int value, string what)
    {
        Adb("shell settings put system " + key + " " + value);
        Console.WriteLine("    phone: " + what);
    }

    // Read the cooling switches once at start, so the Phone menu shows the phone's real state.
    static void ReadPhoneSettings()
    {
        string cmd = "shell \"";
        foreach (string k in PhoneKeys) cmd += "settings get system " + k + "; ";
        string[] v = Adb(cmd + "\"").Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        if (v.Length < PhoneKeys.Length) return;
        // The phone's own fan screen counts any value above 0 as "on" (it writes 1, the system also uses e.g. 100;
        // -2 / -100 mean idle).
        Func<string, bool> positive = delegate(string s) { int n; return int.TryParse(s.Trim(), out n) && n > 0; };
        fanOn = positive(v[0]);
        fanMax = v[1].Trim() == "0";
        fanLight = positive(v[2]);
        liquidOn = positive(v[3]);
    }

    // The phone's fan and cooling switches can change on the phone at any time (fan screen, Game Cube, games starting).
    // Read them again every 3 seconds and refresh the menu ticks when something changed.
    static void WatchPhoneSettings()
    {
        while (true)
        {
            Thread.Sleep(3000);
            try
            {
                bool f = fanOn, m = fanMax, l = fanLight, q = liquidOn, so = screenOffCast;
                ReadPhoneSettings();
                screenOffCast = Adb("shell settings get global nubia_screen_off_tp").Trim() == "1";
                if (f != fanOn || m != fanMax || l != fanLight || q != liquidOn || so != screenOffCast)
                {
                    commands.Enqueue(CmdRefreshMenu);
                    byte[] e = new byte[128]; e[0] = 0x01; e[1] = 0x80;
                    SDL.SDL_PushEvent(e);
                }
            }
            catch { }
        }
    }

    static void ApplyVolume()
    {
        if (audioStream == IntPtr.Zero) return;
        try { SDL.SDL_SetAudioStreamGain(audioStream, volumePercent / 100f); }
        catch (EntryPointNotFoundException) { Console.WriteLine("    (this SDL version has no volume control)"); }
    }

    static void ToggleFullscreen()
    {
        isFull = !isFull;
        SDL.SDL_SetWindowFullscreen(window, isFull);
    }

    // ---- input: PC mouse and keyboard -> phone (same messages SmartCast sends; all numbers big-endian) ----

    // Window position of the mouse -> position in the video picture. False if the pointer is outside the picture.
    static bool MapPoint(float mx, float my, bool clamp, out int fx, out int fy)
    {
        fx = 0; fy = 0;
        if (frameW == 0 || box.w <= 0 || box.h <= 0) return false;
        int ww, wh;
        SDL.SDL_GetWindowSize(window, out ww, out wh);
        float px = ww > 0 ? mx * outW / ww : mx, py = wh > 0 ? my * outH / wh : my;
        float rx = (px - box.x) / box.w, ry = (py - box.y) / box.h;
        if (!clamp && (rx < 0 || rx >= 1 || ry < 0 || ry >= 1)) return false;
        rx = Math.Max(0f, Math.Min(0.9999f, rx)); ry = Math.Max(0f, Math.Min(0.9999f, ry));
        fx = (int)(rx * frameW); fy = (int)(ry * frameH);
        return true;
    }

    // SDL mouse button -> Android button bit (primary, tertiary, secondary, back, forward)
    static int ButtonBit(int button) { return button == 1 ? 1 : button == 2 ? 4 : button == 3 ? 2 : button == 4 ? 8 : 16; }

    static void Put32(byte[] b, int o, int v) { b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v; }
    static void Put16(byte[] b, int o, int v) { b[o] = (byte)(v >> 8); b[o + 1] = (byte)v; }

    // Type 2: [action: 0 down, 1 up, 2 move][pointer id, 8 bytes][x][y][picture width][picture height][pressure][buttons]
    static void SendTouch(int action, int x, int y, int buttons)
    {
        byte[] m = new byte[28];
        m[0] = 2; m[1] = (byte)action;
        for (int i = 2; i < 10; i++) m[i] = 0xFF;   // pointer id -1 = "the mouse"
        Put32(m, 10, x); Put32(m, 14, y); Put16(m, 18, frameW); Put16(m, 20, frameH);
        Put16(m, 22, action == 1 ? 0 : 0xFFFF);
        Put32(m, 24, buttons);
        lastTouchX = x; lastTouchY = y;
        SendRaw(m);
    }

    // Type 3: [x][y][picture width][picture height][horizontal steps][vertical steps]
    static void SendScroll(int x, int y, int h, int v)
    {
        byte[] m = new byte[21];
        m[0] = 3;
        Put32(m, 1, x); Put32(m, 5, y); Put16(m, 9, frameW); Put16(m, 11, frameH); Put32(m, 13, h); Put32(m, 17, v);
        SendRaw(m);
    }

    // Type 0: [action: 0 down, 1 up][Android keycode][Android meta state]
    static void SendKey(int action, int keycode, int meta)
    {
        byte[] m = new byte[10];
        m[0] = 0; m[1] = (byte)action; Put32(m, 2, keycode); Put32(m, 6, meta);
        SendRaw(m);
    }

    // Text-style message: [type][uint16 length][UTF-8 text]. Type 12 = settings JSON.
    static byte[] TextMessage(byte type, string text)
    {
        byte[] body = Encoding.UTF8.GetBytes(text);
        byte[] msg = new byte[3 + body.Length];
        msg[0] = type; msg[1] = (byte)(body.Length >> 8); msg[2] = (byte)body.Length;
        Buffer.BlockCopy(body, 0, msg, 3, body.Length);
        return msg;
    }

    // A touch or key that was pressed through the cast must always be released again. If the phone is left
    // with a touch "still down" from the viewer, Android ignores real touches and gestures in that window
    // until the screen is locked. So everything held is released when the window loses focus, when the cast
    // restarts or ends, and when the input mode changes.
    static void ReleaseTouchInput()
    {
        forceSend = true;
        try
        {
            if (touchButton != 0) SendTouch(1, lastTouchX, lastTouchY, 0);
            foreach (int k in sentKeys) SendKey(1, k, 0);
        }
        catch { }
        finally { forceSend = false; }
        touchButton = 0;
        sentKeys.Clear();
    }

    static void SendRaw(byte[] msg)
    {
        Socket s = sControl;
        if (s == null || (quit && !forceSend)) return;
        try { lock (sendLock) { s.Send(msg, 0, msg.Length, SocketFlags.None); } }
        catch (Exception e) { if (!quit) End("control: " + e.Message); }
    }

    static int AndroidMeta(int sdlMod)
    {
        int meta = 0;
        if ((sdlMod & 0x0003) != 0) meta |= 0x1;       // Shift
        if ((sdlMod & 0x0200) != 0) meta |= 0x2;       // right Alt (left Alt is the shortcut key)
        if ((sdlMod & 0x00C0) != 0) meta |= 0x1000;    // Ctrl
        if ((sdlMod & 0x0C00) != 0) meta |= 0x10000;   // Windows key
        return meta;
    }

    // SDL scancode (key position, same on every keyboard layout) -> Android keycode.
    static int[] BuildKeyMap()
    {
        int[] k = new int[232];
        for (int i = 0; i < 26; i++) k[4 + i] = 29 + i;          // A-Z
        for (int i = 0; i < 9; i++) k[30 + i] = 8 + i;           // 1-9
        k[39] = 7;                                                // 0
        k[40] = 66; k[41] = 111; k[42] = 67; k[43] = 61; k[44] = 62;   // Enter, Esc, Backspace, Tab, Space
        k[45] = 69; k[46] = 70; k[47] = 71; k[48] = 72; k[49] = 73;    // - = [ ] \
        k[51] = 74; k[52] = 75; k[53] = 68; k[54] = 55; k[55] = 56; k[56] = 76;   // ; ' ` , . /
        k[57] = 115;                                              // Caps Lock
        for (int i = 0; i < 12; i++) k[58 + i] = 131 + i;        // F1-F12 (F11 is used for fullscreen)
        k[70] = 120; k[71] = 116; k[72] = 121;                    // Print Screen, Scroll Lock, Pause
        k[73] = 124; k[74] = 122; k[75] = 92; k[76] = 112; k[77] = 123; k[78] = 93;   // Ins, Home, PgUp, Del, End, PgDn
        k[79] = 22; k[80] = 21; k[81] = 20; k[82] = 19;          // Right, Left, Down, Up
        k[83] = 143; k[84] = 154; k[85] = 155; k[86] = 156; k[87] = 157; k[88] = 160;   // keypad: NumLock / * - + Enter
        for (int i = 0; i < 9; i++) k[89 + i] = 145 + i;         // keypad 1-9
        k[98] = 144; k[99] = 158;                                 // keypad 0 .
        k[224] = 113; k[225] = 59; k[227] = 117;                  // left Ctrl, Shift, Win (left Alt = shortcut key)
        k[228] = 114; k[229] = 60; k[230] = 58; k[231] = 118;    // right Ctrl, Shift, Alt, Win
        return k;
    }

    // ---- real mouse and keyboard ----
    // The phone's cast only knows touches. For games that need a real mouse (pointer, left/right buttons) this
    // starts scrcpy's own helper on the phone (scrcpy-server, control only, no video) and asks it to create a
    // USB-style mouse and keyboard there (UHID). The PC mouse is then captured by this window, like in
    // "scrcpy --mouse=uhid --keyboard=uhid". Message formats are those of the scrcpy-server in the folder.

    static readonly byte[] KeyboardDesc = {
        0x05, 0x01, 0x09, 0x06, 0xA1, 0x01,                                                              // keyboard
        0x05, 0x07, 0x19, 0xE0, 0x29, 0xE7, 0x15, 0x00, 0x25, 0x01, 0x75, 0x01, 0x95, 0x08, 0x81, 0x02,  // 8 modifier bits
        0x75, 0x08, 0x95, 0x01, 0x81, 0x01,                                                              // reserved byte
        0x05, 0x08, 0x19, 0x01, 0x29, 0x05, 0x75, 0x01, 0x95, 0x05, 0x91, 0x02,                          // 5 LEDs (output)
        0x75, 0x03, 0x95, 0x01, 0x91, 0x01,                                                              // LED padding
        0x05, 0x07, 0x19, 0x00, 0x29, 0x65, 0x15, 0x00, 0x25, 0x65, 0x75, 0x08, 0x95, 0x06, 0x81, 0x00,  // 6 keys
        0xC0 };
    static readonly byte[] MouseDesc = {
        0x05, 0x01, 0x09, 0x02, 0xA1, 0x01, 0x09, 0x01, 0xA1, 0x00,                                      // mouse, pointer
        0x05, 0x09, 0x19, 0x01, 0x29, 0x05, 0x15, 0x00, 0x25, 0x01, 0x95, 0x05, 0x75, 0x01, 0x81, 0x02,  // 5 buttons
        0x95, 0x01, 0x75, 0x03, 0x81, 0x01,                                                              // padding
        0x05, 0x01, 0x09, 0x30, 0x09, 0x31, 0x09, 0x38, 0x15, 0x81, 0x25, 0x7F, 0x75, 0x08, 0x95, 0x03, 0x81, 0x06,   // X, Y, wheel
        0x05, 0x0C, 0x0A, 0x38, 0x02, 0x15, 0x81, 0x25, 0x7F, 0x75, 0x08, 0x95, 0x01, 0x81, 0x06,        // horizontal wheel
        0xC0, 0xC0 };

    static void SetRealInput(bool on)
    {
        if (on == realInput) return;
        ReleaseTouchInput();
        if (on)
        {
            try
            {
                Console.WriteLine("    Starting real mouse and keyboard (scrcpy helper on the phone)...");
                StartHelper();
                realInput = true;
                Console.WriteLine("    Real mouse and keyboard ready, attached to " + (helperDisplay > 0 ? "the external window (display " + helperDisplay + ")" : "the phone's screen") + ". Click the picture to grab the mouse; Left Alt frees it.");
            }
            catch (Exception e)
            {
                Console.WriteLine("    Real mouse and keyboard could not start: " + e.Message);
                StopHelper();
            }
        }
        else
        {
            if (captured) SetCapture(false);
            realInput = false;
            StopHelper();
            Console.WriteLine("    Input back to touch.");
        }
        lastTitle = 0;
    }

    // The version scrcpy-server expects its client to name. Like on Windows it is read from the scrcpy program in the
    // same folder (scrcpy --version, e.g. "scrcpy 5.1 <...>"); without that program, the release the docs name.
    const string DefaultScrcpyVersion = "5.1";
    static string scrcpyServerVersion;
    static string ScrcpyServerVersion
    {
        get
        {
            if (scrcpyServerVersion != null) return scrcpyServerVersion;
            string version = DefaultScrcpyVersion;
            try
            {
                string exe = Path.Combine(scrcpyDir ?? AppContext.BaseDirectory, "scrcpy");
                if (File.Exists(exe))
                {
                    string[] words = Run(exe, "--version").Split(new char[] { ' ', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    if (words.Length >= 2 && words[0] == "scrcpy" && System.Text.RegularExpressions.Regex.IsMatch(words[1], "^[0-9]+(\\.[0-9]+){1,2}$")) version = words[1];
                }
            }
            catch { }
            scrcpyServerVersion = version;
            return version;
        }
    }

    // Push scrcpy's server to the phone (only when it is not there already in the same size).
    static void PushServer(string server)
    {
        long size = new FileInfo(server).Length;
        if (Adb("shell stat -c %s /data/local/tmp/scrcpy-server.jar").Trim() != size.ToString())
            Adb("push \"" + server + "\" /data/local/tmp/scrcpy-server.jar");
    }

    static void StartHelper()
    {
        string server = Path.Combine(scrcpyDir, "scrcpy-server");
        if (!File.Exists(server)) throw new Exception("scrcpy-server is missing next to RedCast: " + server);
        // The helper only accepts a client that names its own version (see ScrcpyServerVersion).
        string version = ScrcpyServerVersion;

        // With the game in the phone's "external window", the game lives on its own display. Tell the helper
        // which one, so the mouse pointer and the keyboard are attached to the game and not to the phone's screen.
        helperDisplay = ReadMirrorDisplay();
        PushServer(server);
        string scid = new Random().Next(0x10000000, 0x7FFFFFFF).ToString("x8");
        TcpListener probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start(); hidPort = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
        Adb("forward tcp:" + hidPort + " localabstract:scrcpy_" + scid);

        ProcessStartInfo psi = new ProcessStartInfo(adbPath,
            "shell CLASSPATH=/data/local/tmp/scrcpy-server.jar app_process / com.genymobile.scrcpy.Server " + version +
            " scid=" + scid + " log_level=warn video=false audio=false control=true tunnel_forward=true" +
            " clipboard_autosync=false power_on=false send_device_meta=false" +
            (helperDisplay > 0 ? " display_id=" + helperDisplay : ""));
        psi.UseShellExecute = false; psi.CreateNoWindow = true;
        psi.RedirectStandardInput = true; psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
        hidProc = Process.Start(psi);
        DataReceivedEventHandler print = delegate(object s, DataReceivedEventArgs e) { if (!string.IsNullOrEmpty(e.Data)) Console.WriteLine("    helper: " + e.Data); };
        hidProc.OutputDataReceived += print; hidProc.ErrorDataReceived += print;
        hidProc.BeginOutputReadLine(); hidProc.BeginErrorReadLine();

        // adb accepts the connection even before the helper listens, so wait for the helper's first byte.
        Socket sock = null;
        for (int i = 0; i < 60 && sock == null; i++)
        {
            if (hidProc.HasExited) throw new Exception("the helper stopped at once");
            Socket t = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                t.Connect(IPAddress.Loopback, hidPort);
                t.ReceiveTimeout = 500;
                byte[] b = new byte[1];
                if (t.Receive(b, 0, 1, SocketFlags.None) == 1) { t.ReceiveTimeout = 0; sock = t; }
            }
            catch { }
            if (sock == null) { try { t.Close(); } catch { } Thread.Sleep(100); }
        }
        if (sock == null) throw new Exception("no answer from the helper on the phone");
        sock.NoDelay = true;
        sHid = sock;
        StartThread(delegate
        {
            // The helper may send small notices (keyboard LEDs); read and drop them so it never blocks.
            byte[] buf = new byte[4096];
            try { while (sock.Receive(buf) > 0) { } } catch { }
        }, "hid");

        hidKeys.Clear(); hidMods = 0; hidButtons = 0;
        HidCreate(1, "RedCast keyboard", KeyboardDesc);
        HidCreate(2, "RedCast mouse", MouseDesc);
    }

    // True while the phone has an app in its "external window" (the phone keeps this in a setting).
    static bool MirrorModeOn() { return Adb("shell settings get global app_mirror_status").Trim() == "1"; }

    // Display id of the phone's "external window" (0 = that mode is off). The phone keeps it in a setting.
    static int ReadMirrorDisplay()
    {
        int v;
        return int.TryParse(Adb("shell settings get global app_mirror_displayid").Trim(), out v) && v > 0 ? v : 0;
    }

    // The external window gets a new display id whenever it is opened again or the game rotates.
    // While real input is on, look every 2 seconds and re-attach the mouse and keyboard when it changed.
    static void WatchMirrorDisplay()
    {
        while (true)
        {
            Thread.Sleep(2000);
            if (!realInput || sHid == null) continue;
            try
            {
                if (ReadMirrorDisplay() != helperDisplay)
                {
                    commands.Enqueue(CmdReattach);
                    byte[] e = new byte[128]; e[0] = 0x01; e[1] = 0x80;
                    SDL.SDL_PushEvent(e);
                    Thread.Sleep(4000);
                }
            }
            catch { }
        }
    }

    // While the game panel switch is on, keep tp_type_for_games at 0. The game assistant checks it again every time the
    // external window changes (another app, rotation) and removes the panel if it then sees 3, so it has to stay 0.
    // The cast app writes 3 when a cast starts; the next check here sets 0 again.
    static void WatchGamePanel()
    {
        while (true)
        {
            Thread.Sleep(700);
            if (!gamePanel) continue;
            try { SetTpTypeZero(); } catch { }
        }
    }

    // ---- start-up check: what this phone has ----
    // One adb call reads the model, Android version, the cast app and the RedMagic settings the menus use.
    // A setting the phone has never written reads "null"; then that menu item is greyed out.
    static bool hasFan = true, hasFanLight = true, hasLiquid = true, hasGamePanel = true, hasExternalWindow = true, hasSplitAudio = true;
    static int phoneSdk;
    // The cast app's protocol was worked out from this version; others may differ.
    const string TestedCastApp = "16.2.17";
    static string castAppVersion = "?";

    // Raised when the phone's data does not look like the protocol this viewer knows.
    static Exception ProtocolError(string detail)
    {
        return new Exception("the phone's cast app sends data this viewer does not understand (" + detail + "). Cast app version "
            + castAppVersion + ", tested with " + TestedCastApp + ". The app may have changed; please report this with the lines printed at start.");
    }

    static void CheckPhone()
    {
        string[] q = {
            "getprop ro.product.manufacturer", "getprop ro.product.model", "getprop ro.build.version.release", "getprop ro.build.version.sdk",
            "getprop ro.build.display.id",
            "dumpsys package cn.nubia.touping | grep -m1 versionName", "dumpsys package cn.nubia.gameassist | grep -m1 versionName",
            "pm path cn.nubia.keymapcenter",
            "settings get system fan_state_of_manual", "settings get system fan_state_of_colorful_light_switch",
            "settings get system liquid_cooling_main_switch", "settings get global app_mirror_status",
            "settings get global enable_split_audio", "settings get global tp_type_for_games" };
        string cmd = "shell \"";
        for (int i = 0; i < q.Length; i++) cmd += "echo @" + i + "@$(" + q[i] + " 2>/dev/null); ";
        string output = Adb(cmd + "\"");
        string[] v = new string[q.Length];
        foreach (string raw in output.Split('\n'))
        {
            string line = raw.Trim();
            int a = line.IndexOf('@'), b = a < 0 ? -1 : line.IndexOf('@', a + 1);
            int n;
            if (a == 0 && b > 0 && int.TryParse(line.Substring(1, b - 1), out n) && n < q.Length) v[n] = line.Substring(b + 1).Trim();
        }
        for (int i = 0; i < v.Length; i++) if (v[i] == null) v[i] = "";
        Func<string, bool> has = delegate(string s) { return s.Length > 0 && s != "null"; };
        Func<string, string> ver = delegate(string s) { int k = s.IndexOf('='); return k >= 0 ? s.Substring(k + 1) : "not installed"; };
        int.TryParse(v[3], out phoneSdk);

        Console.WriteLine("    Phone: " + v[0] + " " + v[1] + ", Android " + v[2] + " (API " + v[3] + "), build " + v[4]);
        Console.WriteLine("    Cast app " + ver(v[5]) + ", game assistant " + ver(v[6]) + ", touchpad app " + (has(v[7]) ? "yes" : "no"));
        if (!has(v[5]))
            throw new Exception("This phone has no nubia cast app (cn.nubia.touping). The viewer only works with RedMagic / nubia phones that have the wired PC cast. Use RedCast Play (RedCastPlay.sh) for this phone.");
        castAppVersion = ver(v[5]);
        if (!castAppVersion.StartsWith(TestedCastApp))
            Console.WriteLine("    Note: this cast app version was not tested (tested: " + TestedCastApp + "). If the picture or input fails, the viewer says so; please report it.");

        hasFan = has(v[8]); hasFanLight = has(v[9]); hasLiquid = has(v[10]);
        hasExternalWindow = has(v[11]) && has(v[7]);
        hasGamePanel = hasExternalWindow && has(v[6]);
        hasSplitAudio = has(v[12]);
        System.Collections.Generic.List<string> missing = new System.Collections.Generic.List<string>();
        if (!hasFan) missing.Add("cooling fan");
        if (!hasFanLight) missing.Add("fan light");
        if (!hasLiquid) missing.Add("liquid cooling");
        if (!hasExternalWindow) missing.Add("external window (launch app, game panel)");
        else if (!hasGamePanel) missing.Add("game panel");
        if (!hasSplitAudio) missing.Add("separate sound");
        Console.WriteLine("    Features: " + (missing.Count == 0 ? "all found" : "not found on this phone, greyed out in the menus: " + string.Join(", ", missing.ToArray())));
        if (hasExternalWindow && phoneSdk > 0 && phoneSdk < 35)
            Console.WriteLine("    Note: Android " + v[2] + " is older than 15; the real mouse and keyboard may land on the phone screen instead of the external window.");
        Console.WriteLine("    Tested on: REDMAGIC NX809J (RedMagic 11 Pro), Android 16. Other models: please report what works.");
    }

    // ---- File > Launch app in the external window ----
    // Asks for an app name, finds it in the phone's app list (names come from scrcpy --list-apps, as with scrcpy's
    // --start-app=?name) and starts it on the external window's display. Runs on its own thread so the picture goes on.
    static string[][] appList;              // { name, package } pairs, read once
    static string lastAppName = "";

    static void LaunchInExternalWindow()
    {
        try
        {
            int d;
            string name = InputBox("App name (part of the name is enough):", "Launch app in the external window", lastAppName).Trim();
            if (name.Length == 0) return;
            lastAppName = name;
            if (appList == null)
            {
                Console.WriteLine("    reading the phone's app list (once, a few seconds)...");
                appList = ReadAppList();
            }
            string[] app = FindApp(name);
            if (app == null) { MessageBoxW(hwnd, "No app on the phone matches \"" + name + "\".", "Launch app", 0x30); return; }
            string comp = "";
            foreach (string line in Adb("shell cmd package resolve-activity --brief -a android.intent.action.MAIN -c android.intent.category.LAUNCHER " + app[1]).Split('\n'))
                if (line.Contains("/")) comp = line.Trim();
            if (comp.Length == 0) { MessageBoxW(hwnd, app[0] + " (" + app[1] + ") has no start screen to open.", "Launch app", 0x30); return; }
            d = ReadMirrorDisplay();
            if (d > 0)
            {
                // An external window is open: start the app straight on its display.
                string r = Adb("shell am start --display " + d + " -n " + comp);
                Console.WriteLine("    launched " + app[0] + " (" + comp + ") in the external window");
                if (r.Contains("Error") || r.Contains("Exception")) MessageBoxW(hwnd, r.Trim(), "Launch app", 0x30);
                return;
            }
            // No external window yet: start the app on the phone screen, then move it there with the phone's own
            // mode switch (the same command the phone's floating bubble sends).
            string r0 = Adb("shell am start -n " + comp);
            if (r0.Contains("Error") || r0.Contains("Exception")) { MessageBoxW(hwnd, r0.Trim(), "Launch app", 0x30); return; }
            Thread.Sleep(2500);
            if (EnterExternalWindow()) Console.WriteLine("    launched " + app[0] + " (" + comp + ") and moved it to the external window");
            else MessageBoxW(hwnd, app[0] + " opened on the phone screen, but the external window could not be opened. Is the cast running?", "Launch app", 0x30);
        }
        catch (Exception e) { Console.WriteLine("    launch failed: " + e.Message); }
    }

    // ---- the phone's mode switch (external window <-> phone screen) ----
    // The phone's floating bubble calls the hidden DisplayManager.setCmdToDisplay(cmd, arg1, arg2, bundle). From adb it is
    // binder transaction 51 of the display service on this ROM (read from framework.jar; other ROMs may number it
    // differently). cmd 1 = move the phone screen's top app into the external window (arg1 = the cast display's id),
    // cmd 0 = take it out again.
    const int MirrorCmdTransaction = 51;

    // The cast's own display ("ScreenCastThread-display"); its id changes every time the external window closes.
    static int ReadCastDisplay()
    {
        string o = Adb("shell dumpsys display");
        string key = "DisplayInfo{\"ScreenCastThread-display\", displayId ";
        int i = o.IndexOf(key);
        if (i < 0) return 0;
        i += key.Length;
        int j = i;
        while (j < o.Length && char.IsDigit(o[j])) j++;
        int v;
        return int.TryParse(o.Substring(i, j - i), out v) ? v : 0;
    }

    static bool EnterExternalWindow()
    {
        int cast = ReadCastDisplay();
        if (cast <= 0) return false;
        Adb("shell service call display " + MirrorCmdTransaction + " i32 1 i32 " + cast + " i32 0 i32 0");
        bool entered = false;
        for (int i = 0; i < 24 && !entered; i++) { if (ReadMirrorDisplay() > 0) entered = true; else Thread.Sleep(250); }
        if (!entered) return false;
        // The phone's touchpad screen (cn.nubia.keymapcenter MirrorInputActivity) also sets up the pointer on the external
        // window. If its session was ended earlier, the mouse pointer stays stuck in the corner there.
        bool touchpad = false;
        for (int i = 0; i < 12 && !touchpad; i++)
        {
            touchpad = Adb("shell dumpsys activity activities").Contains("cn.nubia.keymapcenter/.mirror.MirrorInputActivity");
            if (!touchpad) Thread.Sleep(250);
        }
        if (!touchpad)
            Console.WriteLine("    Warning: the phone's touchpad did not start, so the mouse may stay stuck in the external window. " +
                              "Use File > Restart cast and put the game in with the phone's bubble.");
        return true;
    }

    static void LeaveExternalWindow()
    {
        Adb("shell service call display " + MirrorCmdTransaction + " i32 0 i32 0 i32 0 i32 0");
    }

    // On exit: the phone sometimes hides its overlay layer group when the cast ends (a RedMagic fault). Then the power
    // menu opens invisibly and freezes the phone. Check once and offer the fix while the viewer is still there.
    static void CheckOverlaysOnExit()
    {
        if (adbPath == null || hwnd == IntPtr.Zero) return;
        if (consoleClosing) return;   // no time for a question while Windows closes the console window
        Thread.Sleep(2000);   // the phone finishes its own screen change after the cast ends
        if (!OverlaysHidden()) { Console.WriteLine("    phone overlays OK (power menu and Game Cube will show)"); return; }
        Console.WriteLine("    The phone's overlays got hidden when the cast ended (power menu / Game Cube would open invisibly).");
        if (MessageBoxW(hwnd, "The phone hid its overlay windows when the cast ended (a phone fault). The power menu would now freeze the phone and the Game Cube would stay invisible.\n\nRestart the phone's system UI to fix it? The phone screen flickers once.", "RedCast: phone overlays hidden", 0x34) == 6)
        {
            Adb("shell am crash com.android.systemui");
            Thread.Sleep(6000);
            Console.WriteLine(OverlaysHidden() ? "    still hidden after the restart; restart the phone" : "    fixed: phone's system UI restarted");
        }
        else Console.WriteLine("    left as is; restart the phone before using the power menu");
    }

    // True when the phone's overlay layer group is stuck hidden (power menu and Game Cube then open invisibly).
    static bool OverlaysHidden()
    {
        string o = Adb("shell dumpsys SurfaceFlinger");
        int i = o.IndexOf("OneHanded:26:31");
        if (i < 0) return false;
        int e = o.IndexOf('\n', i);
        string line = e > i ? o.Substring(i, e - i) : o.Substring(i);
        return line.Contains("isHiddenByPolicy = true");
    }

    // File > Game Cube: the full Game Cube only exists for a game on the phone screen. Take the game out of the external
    // window, then swipe in from the left edge strip the game assistant listens to (read from its own dump).
    static void OpenGameCube()
    {
        try
        {
            if (ReadMirrorDisplay() > 0)
            {
                LeaveExternalWindow();
                for (int i = 0; i < 20 && ReadMirrorDisplay() > 0; i++) Thread.Sleep(250);
                Thread.Sleep(1500);   // the game needs a moment to settle on the phone screen
            }
            if (OverlaysHidden())
            {
                MessageBoxW(hwnd, "The phone's overlay layer is stuck hidden, so the Game Cube would open invisibly. Use Phone > Fix stuck power menu / invisible Game Cube first, then try again.", "Game Cube", 0x30);
                return;
            }
            // Already open? The Game Cube is a window titled "GameAssist"; a second swipe would be ignored ("forbidden: window added").
            if (Adb("shell dumpsys window windows").Contains("u0 GameAssist}"))
            {
                Console.WriteLine("    the Game Cube is already open on the phone screen");
                return;
            }
            // There is no command adb may send to open it (the phone opens it for its own gamepad's Home button only),
            // so swipe in like a finger. mLeftRect: Rect(0, 111 - 59, 405) in the game assistant's dump = the strip a
            // left-edge swipe must start in.
            int x = 15, y = 250;
            string dump = Adb("shell dumpsys activity service cn.nubia.gameassist");
            int k = dump.IndexOf("mLeftRect: Rect(");
            if (k >= 0)
            {
                string[] n = dump.Substring(k + 16, Math.Min(40, dump.Length - k - 16)).Split(new char[] { ',', ' ', '-', ')' }, StringSplitOptions.RemoveEmptyEntries);
                int l, t, r, b;
                if (n.Length >= 4 && int.TryParse(n[0], out l) && int.TryParse(n[1], out t) && int.TryParse(n[2], out r) && int.TryParse(n[3], out b) && r > l && b > t)
                { x = l + Math.Max(2, (r - l) / 4); y = (t + b) / 2; }
            }
            Adb("shell input swipe " + x + " " + y + " " + (x + 800) + " " + y + " 300");
            Console.WriteLine("    Game Cube opened on the phone screen. Click in the picture to use it; File > Move the phone-screen app to the external window puts the game back.");
        }
        catch (Exception e) { Console.WriteLine("    Game Cube failed: " + e.Message); }
    }

    static string[][] ReadAppList()
    {
        System.Collections.Generic.List<string[]> list = new System.Collections.Generic.List<string[]>();
        System.Collections.Generic.List<string[]> system = new System.Collections.Generic.List<string[]>();
        // Windows ran scrcpy.exe --list-apps. That only starts scrcpy's server on the phone with list_apps=true and
        // prints what the server prints, so do the same directly through adb (no scrcpy program needed).
        string server = Path.Combine(scrcpyDir, "scrcpy-server");
        if (!File.Exists(server)) throw new Exception("scrcpy-server is missing next to RedCast: " + server);
        PushServer(server);
        ProcessStartInfo psi = new ProcessStartInfo(adbPath,
            "shell CLASSPATH=/data/local/tmp/scrcpy-server.jar app_process / com.genymobile.scrcpy.Server " + ScrcpyServerVersion +
            " log_level=info list_apps=true video=false audio=false control=false");
        psi.UseShellExecute = false; psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
        psi.StandardOutputEncoding = Encoding.UTF8; psi.StandardErrorEncoding = Encoding.UTF8;
        string text;
        using (Process p = Process.Start(psi))
        {
            Task<string> err = p.StandardError.ReadToEndAsync();
            text = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            text += "\n" + err.Result;
        }
        // Lines look like " - Hades II                       com.teampacheworks.hades2" (" * " = system app).
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (!(line.StartsWith(" - ") || line.StartsWith(" * "))) continue;
            string body = line.Substring(3).Trim();
            int cut = body.LastIndexOf(' ');
            if (cut <= 0) continue;
            string[] entry = new string[] { body.Substring(0, cut).Trim(), body.Substring(cut + 1).Trim() };
            if (line.StartsWith(" - ")) list.Add(entry); else system.Add(entry);   // your own apps are matched first
        }
        list.AddRange(system);
        if (list.Count == 0) throw new Exception("could not read the app list from scrcpy");
        return list.ToArray();
    }

    // Best match: exact name, then name starting with it, then name or package containing it. User apps first.
    static string[] FindApp(string query)
    {
        string q = query.ToLowerInvariant();
        for (int pass = 0; pass < 3; pass++)
            foreach (string[] a in appList)
            {
                string n = a[0].ToLowerInvariant();
                if ((pass == 0 && n == q) || (pass == 1 && n.StartsWith(q)) || (pass == 2 && (n.Contains(q) || a[1].ToLowerInvariant().Contains(q))))
                    return a;
            }
        return null;
    }

    static void SetTpTypeZero()
    {
        lock (tpLock)
        {
            if (!gamePanel) return;   // switched off (or viewer closing) while this check was under way
            string cur = Adb("shell settings get global tp_type_for_games").Trim();
            if (cur == "0") return;
            if (cur.Length == 0 || cur.Contains(" ")) return;   // adb error text, not a value
            savedTpType = cur;
            Adb("shell settings put global tp_type_for_games 0");
        }
    }

    static void RestoreTpType()
    {
        lock (tpLock)
        {
            if (savedTpType == null) return;
            if (savedTpType == "null") Adb("shell settings delete global tp_type_for_games");
            else Adb("shell settings put global tp_type_for_games " + savedTpType);
            savedTpType = null;
        }
    }

    static void ReattachHelper()
    {
        if (!realInput) return;
        // Keep the mouse grabbed across the switch: before, the grab was dropped here, so the new pointer sat in the
        // top-left corner of the phone screen and did not move until the picture was clicked again.
        bool wasCaptured = captured;
        if (captured) SetCapture(false);
        StopHelper();
        try
        {
            StartHelper();
            Console.WriteLine("    Real mouse and keyboard now attached to " + (helperDisplay > 0 ? "the external window (display " + helperDisplay + ")" : "the phone's screen"));
            if (wasCaptured) SetCapture(true);
            if (helperDisplay > 0)
            {
                // Seen on 2026-11-28: right after the external window opens, the phone can accept the new mouse but keep
                // its pointer stuck in the corner; creating the devices again a few seconds later fixed it. Do that once.
                int d = helperDisplay;
                StartThread(delegate
                {
                    Thread.Sleep(3000);
                    if (sHid == null || helperDisplay != d) return;
                    HidSend(new byte[] { 14, 0, 1 }); HidSend(new byte[] { 14, 0, 2 });
                    Thread.Sleep(300);
                    hidKeys.Clear(); hidMods = 0; hidButtons = 0;
                    HidCreate(1, "RedCast keyboard", KeyboardDesc);
                    HidCreate(2, "RedCast mouse", MouseDesc);
                }, "hid refresh");
            }
        }
        catch (Exception e)
        {
            Console.WriteLine("    Real mouse and keyboard stopped: " + e.Message);
            StopHelper(); realInput = false;
        }
        lastTitle = 0;
    }

    static void StopHelper()
    {
        Socket s = sHid; sHid = null;
        if (s != null)
        {
            try { s.Send(new byte[] { 14, 0, 1 }); s.Send(new byte[] { 14, 0, 2 }); } catch { }   // remove both devices
            try { s.Shutdown(SocketShutdown.Both); } catch { }
            try { s.Close(); } catch { }
        }
        if (hidProc != null)
        {
            try { if (!hidProc.WaitForExit(1500)) hidProc.Kill(); } catch { }
            hidProc = null;
        }
        if (hidPort != 0) { try { Adb("forward --remove tcp:" + hidPort); } catch { } hidPort = 0; }
    }

    // Type 12: [id][vendor][product][name length, 1 byte][name][descriptor length, 2 bytes][descriptor]
    static void HidCreate(int id, string name, byte[] desc)
    {
        byte[] n = Encoding.ASCII.GetBytes(name);
        byte[] m = new byte[1 + 6 + 1 + n.Length + 2 + desc.Length];
        m[0] = 12; Put16(m, 1, id);
        m[7] = (byte)n.Length; Buffer.BlockCopy(n, 0, m, 8, n.Length);
        Put16(m, 8 + n.Length, desc.Length); Buffer.BlockCopy(desc, 0, m, 10 + n.Length, desc.Length);
        HidSend(m);
    }

    // Type 13: [id][report length, 2 bytes][report]
    static void HidInput(int id, byte[] report)
    {
        byte[] m = new byte[5 + report.Length];
        m[0] = 13; Put16(m, 1, id); Put16(m, 3, report.Length);
        Buffer.BlockCopy(report, 0, m, 5, report.Length);
        HidSend(m);
    }

    static readonly object hidSendLock = new object();

    static void HidSend(byte[] msg)
    {
        Socket s = sHid;
        if (s == null) return;
        try { lock (hidSendLock) s.Send(msg, 0, msg.Length, SocketFlags.None); }
        catch (Exception e)
        {
            Console.WriteLine("    Real mouse and keyboard stopped: " + e.Message);
            sHid = null; realInput = false;
            if (captured) SetCapture(false);
            UpdateMenuChecks();
        }
    }

    // Keyboard report: [modifier bits][0][up to 6 pressed keys]. SDL scancodes are the USB key numbers already.
    static void HidKey(int scancode, bool down)
    {
        if (scancode >= 224 && scancode <= 231)
        {
            byte bit = (byte)(1 << (scancode - 224));
            if (down) hidMods |= bit; else hidMods &= (byte)~bit;
        }
        else if (scancode >= 4 && scancode <= 0x65)
        {
            if (down) { if (!hidKeys.Contains(scancode)) hidKeys.Add(scancode); }
            else hidKeys.Remove(scancode);
        }
        else return;
        SendKeyboardReport();
    }

    static void SendKeyboardReport()
    {
        byte[] r = new byte[8];
        r[0] = hidMods;
        for (int i = 0; i < hidKeys.Count && i < 6; i++) r[2 + i] = (byte)hidKeys[i];
        HidInput(1, r);
    }

    // Mouse report: [button bits][dx][dy][wheel][horizontal wheel]
    static void SendMouseReport(int dx, int dy, int wheel, int hwheel)
    {
        HidInput(2, new byte[] { hidButtons, (byte)(sbyte)dx, (byte)(sbyte)dy, (byte)(sbyte)wheel, (byte)(sbyte)hwheel });
    }

    // For games that take the keyboard but not the mouse: --left-key / --right-key turn a mouse button into a key.
    static int MouseKey(int button) { return button == 1 ? leftKey : button == 3 ? rightKey : 0; }

    // "j" -> USB key number of J (letters and digits only); 0 if not usable
    static int KeyNumber(string name)
    {
        if (name == null || name.Length != 1) return 0;
        char c = char.ToLowerInvariant(name[0]);
        if (c >= 'a' && c <= 'z') return 4 + (c - 'a');
        if (c >= '1' && c <= '9') return 30 + (c - '1');
        return c == '0' ? 39 : 0;
    }

    static byte HidButtonBit(int button) { return (byte)(button == 1 ? 1 : button == 3 ? 2 : button == 2 ? 4 : button == 4 ? 8 : 16); }

    static void SetCapture(bool on)
    {
        captured = on;
        SDL.SDL_SetWindowRelativeMouseMode(window, on);
        if (!on) { hidButtons = 0; accX = 0; accY = 0; SendMouseReport(0, 0, 0, 0); }
        lastTitle = 0;
    }

    static void HandleRealMouse(uint type)
    {
        if (type == 0x401)                                                   // button down
        {
            altAlone = false;
            int button = ev[24];
            bool shift = (SDL.SDL_GetModState() & 0x0003) != 0;
            if (shift && button == 3) HandleCommand(CmdBack);
            else if (shift && button == 2) HandleCommand(CmdHome);
            else if (shift && button == 4) HandleCommand(CmdAppSwitch);
            else if (shift && button == 5) HandleCommand(CmdNotifications);
            else if (!captured) SetCapture(true);                            // first click only grabs the mouse
            else if (MouseKey(button) > 0) HidKey(MouseKey(button), true);   // button mapped to a keyboard key
            else { hidButtons |= HidButtonBit(button); SendMouseReport(0, 0, 0, 0); }
        }
        else if (type == 0x402)                                              // button up
        {
            byte bit = HidButtonBit(ev[24]);
            if (MouseKey(ev[24]) > 0) { if (hidKeys.Contains(MouseKey(ev[24]))) HidKey(MouseKey(ev[24]), false); }
            else if (captured && (hidButtons & bit) != 0) { hidButtons &= (byte)~bit; SendMouseReport(0, 0, 0, 0); }
        }
        else if (type == 0x400)                                              // moved
        {
            if (!captured) return;
            accX += BitConverter.ToSingle(ev, 36); accY += BitConverter.ToSingle(ev, 40);
            int dx = (int)accX, dy = (int)accY;
            accX -= dx; accY -= dy;
            while (dx != 0 || dy != 0)
            {
                int sx = Math.Max(-127, Math.Min(127, dx)), sy = Math.Max(-127, Math.Min(127, dy));
                SendMouseReport(sx, sy, 0, 0);
                dx -= sx; dy -= sy;
            }
        }
        else if (captured)                                                   // wheel
        {
            float wx = BitConverter.ToSingle(ev, 24), wy = BitConverter.ToSingle(ev, 28);
            SendMouseReport(0, 0, wy > 0 ? 1 : wy < 0 ? -1 : 0, wx > 0 ? 1 : wx < 0 ? -1 : 0);
        }
    }

    static string Run(string exe, string arguments)
    {
        ProcessStartInfo psi = new ProcessStartInfo(exe, arguments);
        psi.UseShellExecute = false; psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
        using (Process p = Process.Start(psi))
        {
            Task<string> err = p.StandardError.ReadToEndAsync();
            string output = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return output + err.Result;
        }
    }

    // ---- plumbing ----
    static void End(string reason)
    {
        if (endReason == null) endReason = reason;
        quit = true;
        Wake(true);
    }

    static void Wake(bool force)
    {
        if (Interlocked.Exchange(ref wakePosted, 1) == 0 || force)
        {
            byte[] e = new byte[128];
            e[1] = 0x80;   // type 0x8000 = SDL_EVENT_USER
            try { SDL.SDL_PushEvent(e); } catch { }
        }
    }

    static Thread StartThread(ThreadStart body, string name)
    {
        Thread t = new Thread(body);
        t.IsBackground = true; t.Name = name;
        if (name == "video") t.Priority = ThreadPriority.AboveNormal;
        t.Start();
        return t;
    }

    // Wait for the phone's next connection; the window stays alive (menu, close button) while waiting.
    static Socket Accept(TcpListener listener, string name)
    {
        IAsyncResult ar = listener.BeginAcceptSocket(null, null);
        for (int waited = 0; !ar.AsyncWaitHandle.WaitOne(0); waited += 100)
        {
            if (SDL.SDL_WaitEventTimeout(ev, 100)) HandleEvent();
            if (quit) throw new OperationCanceledException();
            if (waited >= 45000) throw new Exception("The phone did not open its " + name + " connection. Unlock the phone and accept any question it shows, then try again.");
        }
        Socket s = listener.EndAcceptSocket(ar);
        Console.WriteLine("    " + name + " connected");
        return s;
    }

    static string Adb(string arguments)
    {
        ProcessStartInfo psi = new ProcessStartInfo(adbPath, arguments);
        psi.UseShellExecute = false; psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
        using (Process p = Process.Start(psi))
        {
            Task<string> err = p.StandardError.ReadToEndAsync();
            string output = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return output + err.Result;
        }
    }

    static void ReadExact(Socket s, byte[] buf, int count)
    {
        int off = 0;
        while (off < count)
        {
            int n = s.Receive(buf, off, count - off, SocketFlags.None);
            if (n <= 0) throw new EndOfStreamException("the phone closed the connection");
            off += n;
        }
    }

    // Video socket: repeated [int64 pts, big-endian][int32 size, big-endian][size bytes of H.264].
    // pts = -1 marks the encoder's setup data (SPS/PPS); it is glued in front of the next picture.
    static void VideoLoop()
    {
        IntPtr ctx = IntPtr.Zero, pkt = IntPtr.Zero, frame = IntPtr.Zero;
        try
        {
            Av.av_log_set_level(16);   // errors only
            IntPtr codec = Av.avcodec_find_decoder(27);   // AV_CODEC_ID_H264
            if (codec == IntPtr.Zero) throw new Exception("no H.264 decoder in avcodec");
            ctx = Av.avcodec_alloc_context3(codec);
            IntPtr opts = IntPtr.Zero;
            Av.av_dict_set(ref opts, "flags", "low_delay", 0);
            Av.av_dict_set(ref opts, "flags2", "fast", 0);
            Av.av_dict_set(ref opts, "threads", "1", 0);   // more threads would hold frames back
            int r = Av.avcodec_open2(ctx, codec, ref opts);
            Av.av_dict_free(ref opts);
            if (r < 0) throw new Exception("could not open the H.264 decoder (" + r + ")");
            pkt = Av.av_packet_alloc(); frame = Av.av_frame_alloc();

            byte[] hdr = new byte[12], payload = new byte[1 << 20], config = null;
            bool first = true, decodedAny = false;
            int failStreak = 0;
            while (!quit)
            {
                ReadExact(sVideo, hdr, 12);
                long pts = 0; for (int i = 0; i < 8; i++) pts = (pts << 8) | hdr[i];
                int size = (hdr[8] << 24) | (hdr[9] << 16) | (hdr[10] << 8) | hdr[11];
                if (size <= 0 || size > 32 * 1024 * 1024) throw ProtocolError("video packet size " + size);
                if (payload.Length < size) payload = new byte[size];
                ReadExact(sVideo, payload, size);
                // Protocol check: [int64 pts][int32 size][H.264 in Annex B form]; the first packet (pts -1) holds the
                // encoder's setup (SPS/PPS). Anything else means the cast app changed its format.
                bool startCode = size >= 4 && payload[0] == 0 && payload[1] == 0 && (payload[2] == 1 || (payload[2] == 0 && payload[3] == 1));
                if (!startCode) throw ProtocolError("video packet without an H.264 start code");
                if (first)
                {
                    first = false;
                    if (pts != -1) throw ProtocolError("the first video packet is not the encoder setup");
                }
                long stamp = Stopwatch.GetTimestamp();
                Interlocked.Add(ref stBytes, 12 + size);
                Interlocked.Add(ref ttBytes, 12 + size);
                if (pts == -1)
                {
                    config = new byte[size];
                    Buffer.BlockCopy(payload, 0, config, 0, size);
                    bitratePending = true;   // the phone (re)started its encoder
                    minClockDiff = long.MaxValue;
                    continue;
                }
                // How late did this picture arrive, compared with the best case seen so far? The phone stamps
                // every picture with its own clock (microseconds); if pictures pile up in the phone or on the
                // cable, the gap between that stamp and our arrival time grows.
                long diff = stamp * 1000000 / Stopwatch.Frequency - pts;
                if (diff < minClockDiff) minClockDiff = diff;
                long late = diff - minClockDiff;
                Interlocked.Add(ref stLateUs, late);
                if (late > Interlocked.Read(ref stLateMaxUs)) Interlocked.Exchange(ref stLateMaxUs, late);

                int cl = config != null ? config.Length : 0, total = cl + size;
                if (Av.av_new_packet(pkt, total) < 0) throw new Exception("out of memory");
                IntPtr data = Marshal.ReadIntPtr(pkt, PKT_DATA);
                if (data == IntPtr.Zero || Marshal.ReadInt32(pkt, PKT_SIZE) != total) throw new Exception("AVPacket layout mismatch");
                if (cl > 0) { Marshal.Copy(config, 0, data, cl); config = null; }
                Marshal.Copy(payload, 0, IntPtr.Add(data, cl), size);
                Marshal.WriteInt64(pkt, PKT_PTS, pts);

                long t0 = Stopwatch.GetTimestamp();
                int sr = Av.avcodec_send_packet(ctx, pkt);
                Av.av_packet_unref(pkt);
                if (sr < 0)
                {
                    if (!decodedAny && ++failStreak >= 60) throw ProtocolError("the first 60 pictures could not be decoded");
                    continue;
                }
                while (Av.avcodec_receive_frame(ctx, frame) == 0)
                {
                    decodedAny = true; failStreak = 0;
                    Interlocked.Add(ref stDecodeTicks, Stopwatch.GetTimestamp() - t0);
                    Interlocked.Increment(ref stDecoded);
                    lock (frameLock)
                    {
                        if (hasPending) Interlocked.Increment(ref stSkipped);   // window was still busy: show only the newest
                        Av.av_frame_unref(pendingFrame);
                        Av.av_frame_move_ref(pendingFrame, frame);
                        hasPending = true; pendingStamp = stamp;
                    }
                    Wake(false);
                    if (bitratePending && liveBitrate > 0)
                    {
                        // The start option is ignored by this phone, so set the bitrate on the running encoder
                        // (same message SmartCast's quality setting sends; value in bit/s).
                        bitratePending = false;
                        SendRaw(TextMessage(12, "{\"usb_frame_bit_control\":" + ((long)liveBitrate * 1000000) + "}"));
                        // Tell the phone the PC can show more than 60 fps (the phone knows 60, 90 and 120+).
                        if (maxFps > 60) SendRaw(TextMessage(12, "{\"support_high_fps\":1,\"pc_rate\":" + maxFps + "}"));
                    }
                }
            }
        }
        catch (Exception e) { if (!quit) End("video: " + e.Message); }
        finally
        {
            if (pkt != IntPtr.Zero) Av.av_packet_free(ref pkt);
            if (frame != IntPtr.Zero) Av.av_frame_free(ref frame);
            if (ctx != IntPtr.Zero) Av.avcodec_free_context(ref ctx);
        }
    }

    // Audio socket: raw PCM. Played at once; if more than ~150 ms piles up, the backlog is dropped so sound stays in step.
    static void AudioLoop()
    {
        try
        {
            byte[] buf = new byte[16384];
            int carry = 0;
            const int maxQueued = 48000 * 4 * 150 / 1000;
            while (!quit)
            {
                int n = sAudio.Receive(buf, carry, buf.Length - carry, SocketFlags.None);
                if (n <= 0) throw new EndOfStreamException("the phone closed the connection");
                int total = carry + n, usable = total & ~3;   // whole stereo samples only
                if (audioStream != IntPtr.Zero && usable > 0)
                {
                    if (SDL.SDL_GetAudioStreamQueued(audioStream) > maxQueued) { SDL.SDL_ClearAudioStream(audioStream); Interlocked.Increment(ref stAudioDrops); }
                    SDL.SDL_PutAudioStreamData(audioStream, buf, usable);
                }
                carry = total - usable;
                if (carry > 0) Buffer.BlockCopy(buf, usable, buf, 0, carry);
            }
        }
        catch (Exception e) { if (!quit) End("audio: " + e.Message); }
    }

    // Control socket, phone -> PC: repeated [uint8 type][uint16 length, big-endian][text].
    // Type 2 is the phone's heartbeat (every 2 s). The PC does not have to answer.
    static void ControlLoop()
    {
        try
        {
            Socket s = sControl;
            byte[] hdr = new byte[3], buf = new byte[70000];
            while (!quit)
            {
                ReadExact(s, hdr, 3);
                int type = hdr[0], len = (hdr[1] << 8) | hdr[2];
                ReadExact(s, buf, len);
                if (type == 2)
                {
                    Interlocked.Increment(ref heartbeats);
                    Interlocked.Exchange(ref lastHeartbeatTicks, Stopwatch.GetTimestamp());
                    continue;
                }
                string text = Encoding.UTF8.GetString(buf, 0, len);
                if (type == 3) textFocus = text.Trim() == "1";   // the phone reports whether a text field has focus
                if (type == 0) text = "(" + len + " bytes)";   // clipboard content: do not print it
                int sp = type == 7 ? text.IndexOf("\"soundForCurrentMirrotType\":\"") : -1;
                if (sp >= 0 && sp + 30 < text.Length && char.IsDigit(text[sp + 29]))
                {
                    // The phone tells us which sound source it uses; show that in the menu.
                    soundSource = text[sp + 29] - '0';
                    commands.Enqueue(CmdRefreshMenu);
                    byte[] e = new byte[128]; e[0] = 0x01; e[1] = 0x80;
                    try { SDL.SDL_PushEvent(e); } catch { }
                }
                int pm = type == 7 ? text.IndexOf("\"private_mode_switch\":\"") : -1;
                if (pm >= 0 && pm + 23 < text.Length && char.IsDigit(text[pm + 23]))
                {
                    privateMode = text[pm + 23] == '1';
                    commands.Enqueue(CmdRefreshMenu);
                    byte[] e = new byte[128]; e[0] = 0x01; e[1] = 0x80;
                    try { SDL.SDL_PushEvent(e); } catch { }
                }
                string name = type == 0 ? "clipboard" : type == 1 ? "app" : type == 3 ? "input focus" : type == 4 ? "game space"
                            : type == 5 ? "phone size" : type == 6 ? "cast app version" : type == 7 ? "info" : "type " + type;
                if (text.Length > 300) text = text.Substring(0, 300) + "...";
                Console.WriteLine("    phone: [" + name + "] " + text);
            }
        }
        catch (Exception e) { if (!quit) End("control: " + e.Message); }
    }
}
}
