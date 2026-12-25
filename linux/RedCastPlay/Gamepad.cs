// RedCast Play (Linux) - game controllers for the panel itself, so it can be used from the couch.
// Reads the controllers straight from the kernel (/dev/input/event*): only devices that have a gamepad's face
// button are opened, so keyboards, mice and touchpads are never read. Works the same with and without Steam.
// This file only collects presses; PlayWindow decides what they do and when they count.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace RedCastPlay
{
    public sealed class PadReader
    {
        const string SysInput = "/sys/class/input";
        const uint EVIOCGABS = 0x80184540;      // _IOR('E', 0x40 + axis, struct input_absinfo): six 32-bit numbers

        [DllImport("libc", SetLastError = true)]
        static extern int ioctl(int fd, UIntPtr request, byte[] data);

        readonly Action<string> log;
        readonly ConcurrentQueue<int> presses = new ConcurrentQueue<int>();
        readonly object gate = new object();
        readonly HashSet<string> open = new HashSet<string>();      // event nodes being read (guarded by gate)
        string heldBy;                          // the node that holds a direction (guarded by gate)
        int heldDir = Logic.PadNone;            // (guarded by gate)
        long heldSince;                         // Environment.TickCount64 when it started (guarded by gate)
        string chordBy;                         // the node whose Create and Options buttons are both down (guarded by gate)
        long chordSince;                        // (guarded by gate)
        volatile bool stopped;

        public PadReader(Action<string> log) { this.log = log; }

        public void Start()
        {
            Thread t = new Thread(ScanLoop);
            t.IsBackground = true; t.Name = "gamepad scan";
            t.Start();
        }

        public void Stop() { stopped = true; }

        // The next press (Logic.PadUp ... Logic.PadBack), oldest first.
        public bool TryNext(out int press) { return presses.TryDequeue(out press); }

        // The direction held right now and for how many milliseconds, Logic.PadNone when none.
        public int Held(out long forMs)
        {
            lock (gate)
            {
                forMs = heldDir == Logic.PadNone ? 0 : Environment.TickCount64 - heldSince;
                return heldDir;
            }
        }

        // For how many milliseconds Create + Options (View + Menu) have both been held on one controller, 0 = not held.
        public long ChordHeldMs()
        {
            lock (gate) { return chordBy == null ? 0 : Math.Max(1, Environment.TickCount64 - chordSince); }
        }

        // Controllers come and go (Bluetooth pads fall asleep), so look again every few seconds.
        void ScanLoop()
        {
            while (!stopped)
            {
                try
                {
                    foreach (string sys in Directory.GetDirectories(SysInput, "event*"))
                    {
                        string node = Path.GetFileName(sys);
                        lock (gate) { if (open.Contains(node)) continue; }
                        if (!Logic.IsGamepadKeyBits(ReadText(sys + "/device/capabilities/key"))) continue;
                        if (Logic.IsSteamVirtualPad(ReadText(sys + "/device/id/vendor"))) continue;
                        string name = ReadText(sys + "/device/name").Trim();
                        lock (gate) { open.Add(node); }
                        Thread t = new Thread(delegate() { ReadLoop(node, name.Length > 0 ? name : node); });
                        t.IsBackground = true; t.Name = "gamepad " + node;
                        t.Start();
                    }
                }
                catch { }
                for (int i = 0; i < 30 && !stopped; i++) Thread.Sleep(100);
            }
        }

        static string ReadText(string path)
        {
            try { return File.ReadAllText(path); } catch { return ""; }
        }

        void ReadLoop(string node, string name)
        {
            bool said = false;
            try
            {
                using (FileStream fs = new FileStream("/dev/input/" + node, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, FileOptions.None))
                {
                    int fd = fs.SafeFileHandle.DangerousGetHandle().ToInt32();
                    int minX, maxX, minY, maxY;
                    bool stick = AxisRange(fd, Logic.PadAbsX, out minX, out maxX) & AxisRange(fd, Logic.PadAbsY, out minY, out maxY);
                    log("gamepad found: " + name);
                    said = true;
                    byte[] buf = new byte[Logic.PadRecordSize * 16];
                    int hatX = 0, hatY = 0, dir = Logic.PadNone;
                    bool select = false, start = false;
                    double sx = 0, sy = 0;
                    while (!stopped)
                    {
                        int n = fs.Read(buf, 0, buf.Length);
                        if (n <= 0) break;
                        for (int off = 0; off + Logic.PadRecordSize <= n; off += Logic.PadRecordSize)
                        {
                            int type, code, value;
                            if (!Logic.ParsePadRecord(buf, off, out type, out code, out value)) break;
                            if (type == Logic.PadEvKey)
                            {
                                if (value == 1 && code == Logic.PadBtnSouth) presses.Enqueue(Logic.PadActivate);
                                else if (value == 1 && code == Logic.PadBtnEast) presses.Enqueue(Logic.PadBack);
                                else if (code == Logic.PadBtnSelect || code == Logic.PadBtnStart)
                                {
                                    if (value == 2) continue;       // key repeat
                                    if (code == Logic.PadBtnSelect) select = value != 0; else start = value != 0;
                                    lock (gate)
                                    {
                                        if (select && start) { if (chordBy != node) { chordBy = node; chordSince = Environment.TickCount64; } }
                                        else if (chordBy == node) chordBy = null;
                                    }
                                }
                                continue;
                            }
                            if (type != Logic.PadEvAbs) continue;
                            if (code == Logic.PadHatX) hatX = value;
                            else if (code == Logic.PadHatY) hatY = value;
                            else if (stick && code == Logic.PadAbsX) sx = Logic.NormalizePadAxis(value, minX, maxX);
                            else if (stick && code == Logic.PadAbsY) sy = Logic.NormalizePadAxis(value, minY, maxY);
                            else continue;
                            int now = Logic.PadDirection(hatX, hatY, sx, sy, dir);
                            if (now == dir) continue;
                            dir = now;
                            lock (gate)
                            {
                                if (now != Logic.PadNone) { heldBy = node; heldDir = now; heldSince = Environment.TickCount64; }
                                else if (heldBy == node) { heldBy = null; heldDir = Logic.PadNone; }
                            }
                            if (now != Logic.PadNone) presses.Enqueue(now);
                        }
                    }
                }
            }
            catch { }
            lock (gate)
            {
                open.Remove(node);
                if (heldBy == node) { heldBy = null; heldDir = Logic.PadNone; }
                if (chordBy == node) chordBy = null;
            }
            if (said && !stopped) log("gamepad gone: " + name);
        }

        // The range an axis reports, from the kernel. False when it cannot be read: the stick is then left out.
        static bool AxisRange(int fd, int axis, out int min, out int max)
        {
            min = 0; max = 0;
            try
            {
                byte[] info = new byte[24];
                if (ioctl(fd, new UIntPtr(EVIOCGABS + (uint)axis), info) < 0) return false;
                min = BitConverter.ToInt32(info, 4);
                max = BitConverter.ToInt32(info, 8);
                return max > min;
            }
            catch { return false; }
        }
    }
}
