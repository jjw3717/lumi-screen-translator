using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Lumi
{
    // v5.3.43 앱마다 영역 기억
    //  영역 캡처 상자를 잡으면(또는 옮기거나 크기를 바꾸면) 그 아래 창의 '프로그램 이름 + 창 크기'와,
    //  창 왼쪽 위에서 상자까지의 거리·상자 크기를 region-memory.tsv 에 적어 둔다.
    //  다음에 같은 프로그램, 같은 크기 창에서 영역 캡처를 누르면 지난 상자에서 바로 번역을 시작한다(v6.0.3).
    //  창을 옮겨도 창 기준 거리로 저장하므로 상자가 창을 따라간다. 창 크기가 다르면 쓰지 않는다(칸이 어긋나므로).
    internal sealed class RegionMemory
    {
        internal const int MaxEntries = 20;   // 프로그램·창 크기 묶음 최대 개수 (오래된 것부터 지움)
        internal const int SizeTolerance = 2; // 창 크기 차이 허용(px)
        internal const string FileName = "region-memory.tsv";

        private sealed class Entry
        {
            internal string App;
            internal Size Window;
            internal Rectangle Region; // 창 왼쪽 위 기준
            internal long SavedTicks;
        }

        private readonly string path;
        private readonly object sync = new object();
        private readonly List<Entry> entries = new List<Entry>();

        internal RegionMemory(string path)
        {
            this.path = path;
            Load();
        }

        internal int Count { get { lock (sync) return entries.Count; } }

        // ---- 순수 계산 (자체 점검에서 씀) ----

        // 창 화면 위치와 상자 화면 위치로 기억해 둔다. 같은 프로그램·같은 크기 창이면 새것으로 바꾼다
        internal bool Put(string app, Rectangle windowBounds, Rectangle region)
        {
            if (string.IsNullOrWhiteSpace(app) || windowBounds.Width < 50 || windowBounds.Height < 50) return false;
            if (region.Width < 16 || region.Height < 16) return false;
            string key = app.Trim().ToLowerInvariant();
            var rel = new Rectangle(region.X - windowBounds.X, region.Y - windowBounds.Y, region.Width, region.Height);
            lock (sync)
            {
                Entry found = FindLocked(key, windowBounds.Size);
                if (found == null)
                {
                    found = new Entry { App = key, Window = windowBounds.Size };
                    entries.Add(found);
                }
                found.Window = windowBounds.Size;
                found.Region = rel;
                found.SavedTicks = DateTime.UtcNow.Ticks;
                // 가장 오래 안 쓴 것부터 지워 최대 개수를 지킨다
                while (entries.Count > MaxEntries)
                {
                    int oldest = 0;
                    for (int i = 1; i < entries.Count; i++)
                        if (entries[i].SavedTicks < entries[oldest].SavedTicks) oldest = i;
                    entries.RemoveAt(oldest);
                }
            }
            return true;
        }

        // 같은 프로그램·같은 크기 창이 기억돼 있으면 지금 창 위치 기준으로 상자 화면 위치를 돌려준다
        internal bool TryGet(string app, Rectangle windowBounds, out Rectangle region, out string reason)
        {
            region = Rectangle.Empty;
            reason = "";
            if (string.IsNullOrWhiteSpace(app) || windowBounds.IsEmpty) { reason = "창을 찾지 못함"; return false; }
            string key = app.Trim().ToLowerInvariant();
            lock (sync)
            {
                Entry found = FindLocked(key, windowBounds.Size);
                if (found == null)
                {
                    bool sameApp = false;
                    foreach (Entry e in entries) if (e.App == key) { sameApp = true; break; }
                    reason = sameApp ? "창 크기가 달라 지난 영역을 쓰지 않음" : "기억된 영역 없음";
                    return false;
                }
                region = new Rectangle(windowBounds.X + found.Region.X, windowBounds.Y + found.Region.Y,
                    found.Region.Width, found.Region.Height);
                found.SavedTicks = DateTime.UtcNow.Ticks;
                return true;
            }
        }

        internal void Clear()
        {
            lock (sync) { entries.Clear(); unread = false; }   // 지우라고 했으면 읽지 못했던 것도 지운다
            Save();
        }

        private Entry FindLocked(string key, Size window)
        {
            Entry best = null;
            int bestDiff = int.MaxValue;
            foreach (Entry e in entries)
            {
                if (e.App != key) continue;
                int dw = Math.Abs(e.Window.Width - window.Width), dh = Math.Abs(e.Window.Height - window.Height);
                if (dw > SizeTolerance || dh > SizeTolerance) continue;
                if (dw + dh < bestDiff) { best = e; bestDiff = dw + dh; }
            }
            return best;
        }

        // ---- 파일 ----

        private void Load()
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
                foreach (string raw in File.ReadAllLines(path, Encoding.UTF8))
                {
                    if (raw.Length == 0 || raw[0] == '#') continue;
                    string[] f = raw.Split('\t');
                    if (f.Length < 8) continue;
                    int ww, wh, x, y, w, h; long t;
                    if (!int.TryParse(f[1], out ww) || !int.TryParse(f[2], out wh) || !int.TryParse(f[3], out x) ||
                        !int.TryParse(f[4], out y) || !int.TryParse(f[5], out w) || !int.TryParse(f[6], out h) ||
                        !long.TryParse(f[7], NumberStyles.Integer, CultureInfo.InvariantCulture, out t)) continue;
                    if (w < 16 || h < 16 || ww < 50 || wh < 50) continue;
                    entries.Add(new Entry { App = f[0].Trim().ToLowerInvariant(), Window = new Size(ww, wh),
                        Region = new Rectangle(x, y, w, h), SavedTicks = t });
                }
                while (entries.Count > MaxEntries) entries.RemoveAt(0);
            }
            catch { unread = true; }
        }

        private bool unread; // 있는데 읽지 못함(다른 프로그램이 잡고 있음)

        internal void Save()
        {
            if (string.IsNullOrEmpty(path)) return;
            if (unread)
            {
                List<Entry> mine;
                lock (sync) { mine = new List<Entry>(entries); entries.Clear(); unread = false; Load(); }
                lock (sync) foreach (Entry e in mine) { entries.RemoveAll(o => o.App == e.App && o.Window == e.Window); entries.Add(e); }
                if (unread) return; // 아직도 읽을 수 없으면 덮어쓰지 않는다
            }
            try
            {
                var sb = new StringBuilder();
                sb.Append("# Lumi 앱마다 영역 기억 v1: 프로그램\t창너비\t창높이\t창기준X\t창기준Y\t너비\t높이\t저장시각\n");
                lock (sync)
                    foreach (Entry e in entries)
                        sb.Append(e.App.Replace('\t', ' ')).Append('\t')
                          .Append(e.Window.Width).Append('\t').Append(e.Window.Height).Append('\t')
                          .Append(e.Region.X).Append('\t').Append(e.Region.Y).Append('\t')
                          .Append(e.Region.Width).Append('\t').Append(e.Region.Height).Append('\t')
                          .Append(e.SavedTicks.ToString(CultureInfo.InvariantCulture)).Append('\n');
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
            }
            catch { }
        }

        // ---- 실제 창 찾기 ----

        // 상자 가운데 아래에 있는 창(루미 자신의 창은 건너뜀)으로 기억한다
        internal bool Remember(Rectangle region)
        {
            Point center = new Point(region.X + region.Width / 2, region.Y + region.Height / 2);
            IntPtr win = WindowAt(center);
            string app;
            Rectangle bounds;
            if (!Describe(win, out app, out bounds)) return false;
            if (!Put(app, bounds, region)) return false;
            Save();
            return true;
        }

        // 영역 캡처를 누를 때 쓸 창: 앞에 있는 창(루미 자신이면 커서 아래 창)
        internal static IntPtr PickTargetWindow()
        {
            IntPtr fg = Native.GetForegroundWindow();
            if (IsUsable(fg)) return fg;
            return WindowAt(Native.CursorPosition());
        }

        internal bool TryRecall(IntPtr window, out Rectangle region, out string app, out string reason)
        {
            region = Rectangle.Empty;
            Rectangle bounds;
            if (!Describe(window, out app, out bounds)) { reason = "창을 찾지 못함"; return false; }
            if (!TryGet(app, bounds, out region, out reason))
            {
                // v6.0.3 까지는 스토어 앱의 영역이 모두 ApplicationFrameHost 로 적혔다. 그때 적은 영역도 찾는다
                string oldReason;
                if (!Native.IsStoreFrame(window) || !TryGet(Native.StoreFrameName, bounds, out region, out oldReason)) return false;
                reason = "";
            }
            // 화면 밖으로 나간 부분은 잘라 쓴다. 너무 작아지면 쓰지 않음
            Rectangle clipped = Rectangle.Intersect(region, System.Windows.Forms.SystemInformation.VirtualScreen);
            if (clipped.Width < 16 || clipped.Height < 16) { reason = "지난 영역이 화면 밖에 있음"; region = Rectangle.Empty; return false; }
            region = clipped;
            return true;
        }

        internal static bool Describe(IntPtr window, out string app, out Rectangle bounds)
        {
            app = "";
            bounds = Rectangle.Empty;
            if (!IsUsable(window)) return false;
            app = Native.WindowProcessName(window);
            bounds = FrameBounds(window);
            return !string.IsNullOrEmpty(app) && bounds.Width >= 50 && bounds.Height >= 50;
        }

        private static bool IsUsable(IntPtr window)
        {
            if (window == IntPtr.Zero || !IsWindowVisible(window) || IsIconic(window)) return false;
            if (Native.WindowProcessId(window) == OwnPid) return false;
            int cloaked;
            if (DwmGetWindowAttribute(window, 14, out cloaked, 4) == 0 && cloaked != 0) return false; // DWMWA_CLOAKED
            return true;
        }

        // 그림자 테두리를 뺀 실제 창 테두리 (화면 밖으로 나간 부분도 자르지 않음 → 창 크기가 늘 같게 나옴)
        private static Rectangle FrameBounds(IntPtr window)
        {
            NativeRect r;
            if (DwmGetWindowAttribute(window, 9, out r, Marshal.SizeOf(typeof(NativeRect))) != 0 && !GetWindowRect(window, out r))
                return Rectangle.Empty;
            return Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
        }

        // 화면 위 한 점을 덮는 맨 위 창(루미 창·숨은 창은 건너뜀)
        internal static IntPtr WindowAt(Point p)
        {
            IntPtr hit = IntPtr.Zero;
            EnumWindows(delegate (IntPtr w, IntPtr l)
            {
                if (!IsUsable(w) || Native.IsClickThrough(w)) return true; // 클릭이 통과하는 표시 창(성능 표시 등)은 그 아래 창을 본다
                Rectangle b = FrameBounds(w);
                if (b.Width < 50 || b.Height < 50 || !b.Contains(p)) return true;
                hit = w;
                return false;
            }, IntPtr.Zero);
            return hit;
        }

        private static readonly int OwnPid = System.Diagnostics.Process.GetCurrentProcess().Id;

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect { public int Left, Top, Right, Bottom; }

        private delegate bool EnumWindowsProc(IntPtr window, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out NativeRect rect, int size);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);
    }
}
