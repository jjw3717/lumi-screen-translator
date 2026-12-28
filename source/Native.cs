using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace Lumi
{
    internal static class Native
    {
        internal const uint WDA_EXCLUDEFROMCAPTURE = 0x11;
        internal const uint PW_RENDERFULLCONTENT = 0x00000002;
        private const uint GW_HWNDPREV = 3;
        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

        [StructLayout(LayoutKind.Sequential)]
        private struct WindowRect { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint { public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct LastInputInfo
        {
            public uint cbSize;
            public uint dwTime;
        }

        private delegate bool EnumChildProc(IntPtr hwnd, IntPtr lParam);

        [DllImport("user32.dll")] internal static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] internal static extern IntPtr GetShellWindow();
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int processId);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] internal static extern bool IsWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumChildProc callback, IntPtr lParam);
        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint command);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out WindowRect rect);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out WindowRect rect, int size);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder className, int maxCount);
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromRect(ref WindowRect lprc, uint dwFlags);
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(NativePoint pt, uint dwFlags);
        [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);
        [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
        [DllImport("user32.dll")] internal static extern bool SetWindowDisplayAffinity(IntPtr window, uint affinity);
        [DllImport("user32.dll")] internal static extern bool GetWindowDisplayAffinity(IntPtr window, out uint affinity);
        [DllImport("user32.dll")] internal static extern bool GetLayeredWindowAttributes(IntPtr window, out uint key, out byte alpha, out uint flags);
        [DllImport("user32.dll", SetLastError = true)] internal static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
        [DllImport("user32.dll")] internal static extern bool UnregisterHotKey(IntPtr window, int id);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string className, string windowName);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern int RegisterWindowMessage(string name);
        [DllImport("user32.dll")] internal static extern bool PostMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] internal static extern bool AllowSetForegroundWindow(int processId);
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr window);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")] private static extern IntPtr GetWindowLongPtr64(IntPtr window, int index);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")] private static extern IntPtr SetWindowLongPtr64(IntPtr window, int index, IntPtr newLong);
        [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")] internal static extern bool PrintWindow(IntPtr window, IntPtr hdc, uint flags);
        [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(NativePoint point);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
        [DllImport("user32.dll")] private static extern bool GetCursorPos(out NativePoint point);
        [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LastInputInfo info);
        [DllImport("user32.dll")] internal static extern bool DestroyIcon(IntPtr handle);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder buffer, ref int size);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool CloseHandle(IntPtr handle);

        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumChildProc callback, IntPtr lParam);
        [DllImport("user32.dll")] internal static extern bool IsHungAppWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern IntPtr HungWindowFromGhostWindow(IntPtr window);

        // 창 하나의 프로그램 이름 기억. v6.0.4 화면을 찍는 스레드에서도 부르므로 셋을 한 묶음으로 바꿔 끼운다(따로 바꾸면 이름이 섞인다)
        private sealed class ProcessNameEntry
        {
            internal IntPtr Window;
            internal int Id;
            internal string Name;
        }
        private static volatile ProcessNameEntry cachedProcess;
        private static readonly int OwnProcessId = Process.GetCurrentProcess().Id;

        internal static void KeepTopMostNoActivate(IntPtr window)
        {
            if (window == IntPtr.Zero) return;
            // HWND_TOPMOST (-1), SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE | SWP_SHOWWINDOW
            SetWindowPos(window, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 | 0x0040);
        }

        internal static void ShowTopMostNoActivate(IntPtr window, Rectangle bounds)
        {
            if (window == IntPtr.Zero) return;
            // HWND_TOPMOST (-1), SWP_NOACTIVATE | SWP_SHOWWINDOW
            SetWindowPos(window, new IntPtr(-1), bounds.X, bounds.Y, bounds.Width, bounds.Height, 0x0010 | 0x0040);
        }

        internal static int WindowProcessId(IntPtr window)
        {
            int processId;
            GetWindowThreadProcessId(window, out processId);
            return processId;
        }

        // v6.0.4 프로그램이 5초 넘게 응답하지 않으면 Windows 가 그 창 위에 대신 보여 주는 창(마지막 모습 그대로, 프로그램 이름은 dwm)을 덮는다.
        //  그 창이면 뒤의 진짜 창을 돌려준다. 예전에는 번역 제외 앱이 멈춘 동안 제외 앱인 줄 몰랐다.
        private static IntPtr BehindGhost(IntPtr window)
        {
            var name = new StringBuilder(8);
            if (GetClassName(window, name, name.Capacity) != 5 || name.ToString() != "Ghost") return window;
            try
            {
                IntPtr real = HungWindowFromGhostWindow(window);
                return real != IntPtr.Zero ? real : window;
            }
            catch (EntryPointNotFoundException) { return window; }
        }

        internal static string WindowProcessName(IntPtr window)
        {
            if (window == IntPtr.Zero) return "";
            window = BehindGhost(window);
            int pid = WindowProcessId(window);
            if (pid <= 0) return "";
            ProcessNameEntry known = cachedProcess;
            if (known != null && window == known.Window && pid == known.Id) return known.Name;

            string resolved = ProcessName(pid);
            // v6.0.4 스토어 앱의 창은 Windows 가 만든 껍데기(ApplicationFrameHost)다. 안쪽 창의 프로그램이 진짜 앱이다.
            if (string.Equals(resolved, StoreFrameName, StringComparison.OrdinalIgnoreCase))
            {
                string inner = InnerProcessName(window, pid);
                if (string.IsNullOrEmpty(inner)) return resolved; // 아직 안쪽 창이 없다 → 기억하지 않고 다음에 다시 본다
                resolved = inner;
            }
            if (!string.IsNullOrEmpty(resolved))
                cachedProcess = new ProcessNameEntry { Window = window, Id = pid, Name = resolved };
            return resolved;
        }

        internal const string StoreFrameName = "ApplicationFrameHost";

        internal static bool IsStoreFrame(IntPtr window)
        {
            int pid = window == IntPtr.Zero ? 0 : WindowProcessId(BehindGhost(window));
            return pid > 0 && string.Equals(ProcessName(pid), StoreFrameName, StringComparison.OrdinalIgnoreCase);
        }

        private static string InnerProcessName(IntPtr window, int shellPid)
        {
            string name = "";
            EnumChildWindows(window, delegate(IntPtr child, IntPtr lParam)
            {
                int pid = WindowProcessId(child);
                if (pid <= 0 || pid == shellPid) return true;
                name = ProcessName(pid);
                return string.IsNullOrEmpty(name);
            }, IntPtr.Zero);
            return name;
        }

        private static string ProcessName(int pid)
        {
            string resolved = "";
            IntPtr handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (handle != IntPtr.Zero)
            {
                try
                {
                    var buffer = new StringBuilder(512);
                    int size = buffer.Capacity;
                    if (QueryFullProcessImageName(handle, 0, buffer, ref size) && size > 0)
                        resolved = Path.GetFileNameWithoutExtension(buffer.ToString());
                }
                finally { CloseHandle(handle); }
            }
            if (string.IsNullOrEmpty(resolved))
            {
                try
                {
                    using (Process process = Process.GetProcessById(pid))
                        resolved = process.ProcessName ?? "";
                }
                catch { resolved = ""; }
            }
            return resolved;
        }

        // v6.0.4 화면 area 안에서, matches 에 맞는 창이 실제로 보이는 자리(화면 좌표).
        //  위에 있는 다른 창에 가려진 부분은 뺀다. 번역 제외 앱의 글을 찍은 그림에서 지우는 데 쓴다.
        internal static List<Rectangle> VisibleAreasOf(Rectangle area, Func<IntPtr, bool> matches)
        {
            var found = new List<Rectangle>();
            if (area.Width <= 0 || area.Height <= 0 || matches == null) return found;
            const int GWL_EXSTYLE = -20;
            const long WS_EX_TRANSPARENT = 0x00000020L;
            const long WS_EX_LAYERED = 0x00080000L;
            const int DWMWA_CLOAKED = 14;
            var open = new List<Rectangle> { area }; // 아직 위 창에 가려지지 않은 자리
            EnumWindows(delegate(IntPtr window, IntPtr lParam) // 맨 위 창부터 차례로 온다
            {
                if (!IsWindowVisible(window) || IsIconic(window)) return true;
                WindowRect raw;
                if (!GetWindowRect(window, out raw) || raw.Right - raw.Left < 8 || raw.Bottom - raw.Top < 8 ||
                    raw.Right <= area.Left || raw.Left >= area.Right || raw.Bottom <= area.Top || raw.Top >= area.Bottom) return true;
                int cloaked;
                if (DwmGetWindowAttribute(window, DWMWA_CLOAKED, out cloaked, sizeof(int)) == 0 && cloaked != 0) return true;
                uint affinity;
                if (GetWindowDisplayAffinity(window, out affinity) && affinity == WDA_EXCLUDEFROMCAPTURE) return true; // 찍은 그림에 아예 안 나오는 창(루미의 번역 글자·도구 막대 등)
                long style = GetWindowLongPtr64(window, GWL_EXSTYLE).ToInt64();
                // 클릭이 통과하는 꾸밈 창(그림자·표시기)은 건너뛴다. 제외 앱의 작은 풍선 도움말에는 그 앱의 글이 있으므로 지운다
                if ((style & WS_EX_TRANSPARENT) != 0 && ((raw.Right - raw.Left) * (raw.Bottom - raw.Top) > 120000 ||
                    WindowProcessId(window) == OwnProcessId || !matches(window))) return true;
                bool seeThrough = false;
                if ((style & WS_EX_LAYERED) != 0)
                {
                    uint key, flags;
                    byte alpha;
                    bool known = GetLayeredWindowAttributes(window, out key, out alpha, out flags);
                    if (known && (flags & 2u) != 0 && alpha == 0) return true;
                    seeThrough = !known || (flags & 1u) != 0 || ((flags & 2u) != 0 && alpha < 255);
                }
                Rectangle place = Rectangle.Intersect(VisibleBounds(window), area);
                if (place.Width <= 0 || place.Height <= 0) return true;
                if (!seeThrough)
                {
                    // v6.0.4 클립보드 기록·이모지 창은 화면 전체를 차지하지만 비쳐 보인다
                    var cls = new StringBuilder(64);
                    GetClassName(window, cls, cls.Capacity);
                    seeThrough = cls.ToString() == "Windows.UI.Core.CoreWindow";
                }

                // 루미 자신의 창(시작 화면·연습 창)은 지울 대상이 아니지만, 뒤에 있는 창은 가린다
                bool wanted = WindowProcessId(window) != OwnProcessId && matches(window);
                if (wanted)
                {
                    for (int i = 0; i < open.Count; i++)
                    {
                        Rectangle seen = Rectangle.Intersect(open[i], place);
                        if (seen.Width > 0 && seen.Height > 0) found.Add(seen);
                    }
                }
                // 비치는 창은 아래를 가린 것으로 치지 않는다
                if (wanted || !seeThrough) open = Uncovered(open, place);
                return open.Count > 0;
            }, IntPtr.Zero);
            return found;
        }

        // areas 에서 cut 이 덮은 부분을 뺀 나머지
        internal static List<Rectangle> Uncovered(List<Rectangle> areas, Rectangle cut)
        {
            var left = new List<Rectangle>(areas.Count + 3);
            for (int i = 0; i < areas.Count; i++)
            {
                Rectangle a = areas[i];
                Rectangle c = Rectangle.Intersect(a, cut);
                if (c.Width <= 0 || c.Height <= 0) { left.Add(a); continue; }
                if (c.Top > a.Top) left.Add(Rectangle.FromLTRB(a.Left, a.Top, a.Right, c.Top));
                if (c.Bottom < a.Bottom) left.Add(Rectangle.FromLTRB(a.Left, c.Bottom, a.Right, a.Bottom));
                if (c.Left > a.Left) left.Add(Rectangle.FromLTRB(a.Left, c.Top, c.Left, c.Bottom));
                if (c.Right < a.Right) left.Add(Rectangle.FromLTRB(c.Right, c.Top, a.Right, c.Bottom));
            }
            return left;
        }

        internal static Rectangle VisibleBounds(IntPtr window)
        {
            if (window == IntPtr.Zero || IsIconic(window)) return Rectangle.Empty;
            WindowRect rect;
            if (DwmGetWindowAttribute(window, 9, out rect, Marshal.SizeOf(typeof(WindowRect))) != 0 &&
                !GetWindowRect(window, out rect)) return Rectangle.Empty;
            return Rectangle.Intersect(SystemInformation.VirtualScreen,
                Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom));
        }

        internal static Rectangle RawWindowBounds(IntPtr window)
        {
            WindowRect rect;
            if (window == IntPtr.Zero || !GetWindowRect(window, out rect)) return Rectangle.Empty;
            return Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
        }

        internal static void SetClickThrough(IntPtr window, bool clickThrough)
        {
            if (window == IntPtr.Zero) return;
            const int GWL_EXSTYLE = -20;
            const long WS_EX_TRANSPARENT = 0x00000020L;
            const long WS_EX_NOACTIVATE = 0x08000000L;
            const uint SWP_FLAGS = 0x0001 | 0x0002 | 0x0004 | 0x0010 | 0x0020; // NOSIZE|NOMOVE|NOZORDER|NOACTIVATE|FRAMECHANGED

            long style = GetWindowLongPtr64(window, GWL_EXSTYLE).ToInt64();
            if (clickThrough) style |= (WS_EX_TRANSPARENT | WS_EX_NOACTIVATE);
            else style &= ~WS_EX_TRANSPARENT;
            SetWindowLongPtr64(window, GWL_EXSTYLE, new IntPtr(style));
            SetWindowPos(window, IntPtr.Zero, 0, 0, 0, 0, SWP_FLAGS);
        }

        internal static bool IsClickThrough(IntPtr window)
        {
            if (window == IntPtr.Zero) return false;
            const int GWL_EXSTYLE = -20;
            const long WS_EX_TRANSPARENT = 0x00000020L;
            return (GetWindowLongPtr64(window, GWL_EXSTYLE).ToInt64() & WS_EX_TRANSPARENT) != 0;
        }

        internal static void ForceTopMostForeground(IntPtr window, Rectangle bounds)
        {
            if (window == IntPtr.Zero) return;
            IntPtr hwndTopMost = new IntPtr(-1);
            const uint SWP_SHOWWINDOW = 0x0040;
            SetWindowPos(window, hwndTopMost, bounds.X, bounds.Y, bounds.Width, bounds.Height, SWP_SHOWWINDOW);

            IntPtr fg = GetForegroundWindow();
            uint currentThread = GetCurrentThreadId();
            int dummyPid;
            uint fgThread = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out dummyPid) : 0;
            bool attached = false;
            try
            {
                if (fgThread != 0 && fgThread != currentThread)
                    attached = AttachThreadInput(currentThread, fgThread, true);
                BringWindowToTop(window);
                SetForegroundWindow(window);
            }
            finally
            {
                if (attached) AttachThreadInput(currentThread, fgThread, false);
            }
        }

        // v6.0.4 같은 창이거나 그 창에 딸린 창(대화 상자, 펼침 목록)인가
        internal static bool BelongTogether(IntPtr first, IntPtr second)
        {
            return first != IntPtr.Zero && second != IntPtr.Zero &&
                (first == second || GetAncestor(first, 3) == GetAncestor(second, 3)); // GA_ROOTOWNER
        }

        internal static IntPtr RootWindowAt(Point screenPoint)
        {
            IntPtr hwnd = WindowFromPoint(new NativePoint { X = screenPoint.X, Y = screenPoint.Y });
            if (hwnd == IntPtr.Zero) return IntPtr.Zero;
            IntPtr root = GetAncestor(hwnd, 2); // GA_ROOT
            return root != IntPtr.Zero ? root : hwnd;
        }

        internal static Point CursorPosition()
        {
            NativePoint pt;
            return GetCursorPos(out pt) ? new Point(pt.X, pt.Y) : Point.Empty;
        }

        // Returns the exact physical DPI scale (e.g. 1.0 = 96 DPI, 1.5 = 144 DPI, 2.0 = 192 DPI)
        // for the monitor containing 'bounds', supporting mixed FHD + 4K multi-monitor setups.
        internal static float GetMonitorDpiScale(Rectangle bounds)
        {
            try
            {
                const uint MONITOR_DEFAULTTONEAREST = 2;
                IntPtr hMon;
                if (bounds.Width > 0 && bounds.Height > 0)
                {
                    var r = new WindowRect { Left = bounds.Left, Top = bounds.Top, Right = bounds.Right, Bottom = bounds.Bottom };
                    hMon = MonitorFromRect(ref r, MONITOR_DEFAULTTONEAREST);
                }
                else
                {
                    Point cur = CursorPosition();
                    var pt = new NativePoint { X = cur.X, Y = cur.Y };
                    hMon = MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);
                }
                if (hMon != IntPtr.Zero)
                {
                    uint dx, dy;
                    if (GetDpiForMonitor(hMon, 0, out dx, out dy) == 0 && dx >= 96 && dx <= 480)
                        return ClampScale(dx / 96.0f);
                }
            }
            catch { }
            return 1.0f;
        }

        internal static float GetWindowDpiScale(IntPtr hwnd)
        {
            if (hwnd != IntPtr.Zero)
            {
                try
                {
                    uint dpi = GetDpiForWindow(hwnd);
                    if (dpi >= 96 && dpi <= 480) return ClampScale(dpi / 96.0f);
                }
                catch { }
            }
            return GetMonitorDpiScale(Rectangle.Empty);
        }

        // Computes the effective UI scale for dialogs & floating cards: honors per-monitor Windows DPI
        // AND applies a comfortable 1.4x minimum floor on 4K/UHD monitors even when Windows scaling is 100%.
        internal static float GetUiScaleForRect(Rectangle bounds)
        {
            float dpiScale = GetMonitorDpiScale(bounds);
            Rectangle monBounds = bounds.Width > 0 && bounds.Height > 0
                ? Screen.FromRectangle(bounds).Bounds
                : Screen.FromPoint(CursorPosition()).Bounds;
            return ComputeUiScale(monBounds, dpiScale);
        }

        internal static float ComputeUiScale(Rectangle monitorBounds, float dpiScale)
        {
            float scale = dpiScale;
            if (monitorBounds.Width >= 3000 || monitorBounds.Height >= 1800)
                scale = Math.Max(scale, 1.40f);
            else if (monitorBounds.Width >= 2400 || monitorBounds.Height >= 1400)
                scale = Math.Max(scale, 1.15f);
            return ClampScale(scale);
        }

        private static float ClampScale(float scale)
        {
            if (scale < 1.0f) return 1.0f;
            if (scale > 2.5f) return 2.5f;
            return scale;
        }

        internal static uint IdleMilliseconds()
        {
            var info = new LastInputInfo { cbSize = (uint)Marshal.SizeOf(typeof(LastInputInfo)) };
            if (!GetLastInputInfo(ref info)) return 0;
            uint now = unchecked((uint)Environment.TickCount);
            return unchecked(now - info.dwTime);
        }

        internal static System.Collections.Generic.List<IntPtr> EnumVisibleChildWindows(IntPtr parent, int maxCount)
        {
            var list = new System.Collections.Generic.List<IntPtr>();
            if (parent == IntPtr.Zero) return list;
            EnumChildWindows(parent, delegate(IntPtr child, IntPtr lParam)
            {
                if (IsWindowVisible(child))
                {
                    list.Add(child);
                    if (list.Count >= maxCount) return false;
                }
                return true;
            }, IntPtr.Zero);
            return list;
        }

        // Checks whether another genuine user application window sits above the target window and significantly
        // overlaps its bounds (>= 5% area). Skips Windows taskbar, cloaked UWP shells, IME, tooltips, and
        // click-through overlays so full-screen browsers never get forced into slow/flickering PrintWindow capture.
        internal static bool HasOccludingWindow(IntPtr target, Rectangle targetBounds, IntPtr overlayHandle)
        {
            if (target == IntPtr.Zero || targetBounds.IsEmpty) return false;
            long targetArea = Math.Max(1L, (long)targetBounds.Width * targetBounds.Height);
            const int GWL_EXSTYLE = -20;
            const long WS_EX_TRANSPARENT = 0x00000020L;
            const long WS_EX_NOACTIVATE = 0x08000000L;
            const int DWMWA_CLOAKED = 14;
            var clsBuf = new StringBuilder(64);

            IntPtr above = GetWindow(target, GW_HWNDPREV);
            int guard = 0;
            while (above != IntPtr.Zero && guard++ < 48)
            {
                if (above != overlayHandle && IsWindowVisible(above) && !IsIconic(above) &&
                    WindowProcessId(above) != OwnProcessId)
                {
                    int cloaked = 0;
                    if (DwmGetWindowAttribute(above, DWMWA_CLOAKED, out cloaked, sizeof(int)) == 0 && cloaked != 0)
                    {
                        above = GetWindow(above, GW_HWNDPREV);
                        continue;
                    }
                    long exStyle = GetWindowLongPtr64(above, GWL_EXSTYLE).ToInt64();
                    if ((exStyle & (WS_EX_TRANSPARENT | WS_EX_NOACTIVATE)) != 0)
                    {
                        above = GetWindow(above, GW_HWNDPREV);
                        continue;
                    }

                    WindowRect raw;
                    if (GetWindowRect(above, out raw))
                    {
                        int rw = raw.Right - raw.Left;
                        int rh = raw.Bottom - raw.Top;
                        if (rw >= 48 && rh >= 48 &&
                            raw.Right > targetBounds.Left && raw.Left < targetBounds.Right &&
                            raw.Bottom > targetBounds.Top && raw.Top < targetBounds.Bottom)
                        {
                            clsBuf.Clear();
                            GetClassName(above, clsBuf, clsBuf.Capacity);
                            string cls = clsBuf.ToString();
                            if (IsIgnoredSystemOverlayClass(cls))
                            {
                                above = GetWindow(above, GW_HWNDPREV);
                                continue;
                            }

                            Rectangle other = VisibleBounds(above);
                            if (other.Width >= 48 && other.Height >= 48)
                            {
                                Rectangle overlap = Rectangle.Intersect(targetBounds, other);
                                long ovArea = (long)overlap.Width * overlap.Height;
                                if (ovArea >= 4000 && ovArea * 100L >= targetArea * 5L) return true;
                            }
                        }
                    }
                }
                above = GetWindow(above, GW_HWNDPREV);
            }
            return false;
        }

        private static bool IsIgnoredSystemOverlayClass(string cls)
        {
            if (string.IsNullOrEmpty(cls)) return false;
            return string.Equals(cls, "Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(cls, "Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(cls, "NotifyIconOverflowWindow", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(cls, "Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(cls, "EdgeUiInputTopWndClass", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(cls, "Progman", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(cls, "WorkerW", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(cls, "IME", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(cls, "MSCTFIME UI", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(cls, "tooltips_class32", StringComparison.OrdinalIgnoreCase);
        }
    }

    // Ensures child processes (such as node.exe) terminate automatically if the host exits or crashes.
    internal sealed class ProcessJob : IDisposable
    {
        private const int JobObjectExtendedLimitInformation = 9;
        private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectBasicLimitInformation
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectExtendedLimitInformationStruct
        {
            public JobObjectBasicLimitInformation BasicLimitInformation;
            public IoCounters IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateJobObject(IntPtr attributes, string name);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        private IntPtr handle;

        internal ProcessJob()
        {
            handle = CreateJobObject(IntPtr.Zero, null);
            if (handle == IntPtr.Zero) return;
            var info = new JobObjectExtendedLimitInformationStruct();
            info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
            int length = Marshal.SizeOf(typeof(JobObjectExtendedLimitInformationStruct));
            IntPtr buffer = Marshal.AllocHGlobal(length);
            try
            {
                Marshal.StructureToPtr(info, buffer, false);
                if (!SetInformationJobObject(handle, JobObjectExtendedLimitInformation, buffer, (uint)length))
                {
                    Native.CloseHandle(handle);
                    handle = IntPtr.Zero;
                }
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        internal bool Active { get { return handle != IntPtr.Zero; } }

        internal bool Add(Process process)
        {
            if (handle == IntPtr.Zero || process == null) return false;
            try { return AssignProcessToJobObject(handle, process.Handle); }
            catch { return false; }
        }

        // 묶음을 닫으면 그 안의 프로그램과 그것이 띄운 프로그램이 모두 끝난다
        public void Dispose()
        {
            if (handle == IntPtr.Zero) return;
            Native.CloseHandle(handle);
            handle = IntPtr.Zero;
        }
    }

    // Subscribes to Windows shell/window events so overlay hides or repositions with 0ms latency.
    internal sealed class WindowTracker : IDisposable
    {
        private delegate void WinEventProc(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

        private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
        private const uint EVENT_SYSTEM_MENUSTART = 0x0004;
        private const uint EVENT_SYSTEM_MENUEND = 0x0005;
        private const uint EVENT_SYSTEM_MOVESIZESTART = 0x000A;
        private const uint EVENT_SYSTEM_MOVESIZEEND = 0x000B;
        private const uint EVENT_SYSTEM_MINIMIZESTART = 0x0016;
        private const uint EVENT_SYSTEM_MINIMIZEEND = 0x0017;
        private const uint EVENT_OBJECT_LOCATIONCHANGE = 0x800B;
        private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
        private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;
        private const int OBJID_WINDOW = 0;

        [DllImport("user32.dll")]
        private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr module, WinEventProc callback,
            uint processId, uint threadId, uint flags);

        [DllImport("user32.dll")]
        private static extern bool UnhookWinEvent(IntPtr hook);

        private readonly WinEventProc callback;
        private IntPtr systemHook;
        private IntPtr locationHook;
        private IntPtr trackedWindow;
        private uint trackedProcessId;

        internal event Action ForegroundChanged;
        internal event Action TargetMovedOrResized;
        internal event Action MenuOpened;
        internal event Action MenuClosed;
        internal IntPtr MenuWindow; // 메뉴를 연 창

        internal WindowTracker()
        {
            callback = OnWinEvent;
            uint flags = WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS;
            systemHook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_MINIMIZEEND, IntPtr.Zero, callback, 0, 0, flags);
        }

        // Scopes EVENT_OBJECT_LOCATIONCHANGE strictly to the active target window's process ID (and unhooks when idle/off).
        internal void SetTrackedWindow(IntPtr hwnd)
        {
            if (trackedWindow == hwnd) return;
            trackedWindow = hwnd;
            uint newPid = hwnd != IntPtr.Zero ? (uint)Native.WindowProcessId(hwnd) : 0u;
            if (newPid == trackedProcessId && (newPid == 0u || locationHook != IntPtr.Zero))
                return;

            if (locationHook != IntPtr.Zero)
            {
                UnhookWinEvent(locationHook);
                locationHook = IntPtr.Zero;
            }
            trackedProcessId = newPid;
            if (newPid != 0u)
            {
                uint flags = WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS;
                locationHook = SetWinEventHook(EVENT_OBJECT_LOCATIONCHANGE, EVENT_OBJECT_LOCATIONCHANGE,
                    IntPtr.Zero, callback, newPid, 0, flags);
            }
        }

        private void OnWinEvent(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
        {
            if (eventType == EVENT_SYSTEM_FOREGROUND)
            {
                Action handler = ForegroundChanged;
                if (handler != null) handler();
            }
            else if (eventType == EVENT_SYSTEM_MENUSTART)
            {
                MenuWindow = hwnd;
                Action handler = MenuOpened;
                if (handler != null) handler();
            }
            else if (eventType == EVENT_SYSTEM_MENUEND)
            {
                Action handler = MenuClosed;
                if (handler != null) handler();
            }
            else if (eventType == EVENT_SYSTEM_MOVESIZESTART || eventType == EVENT_SYSTEM_MOVESIZEEND ||
                eventType == EVENT_SYSTEM_MINIMIZESTART || eventType == EVENT_SYSTEM_MINIMIZEEND)
            {
                if (hwnd == trackedWindow || trackedWindow == IntPtr.Zero)
                {
                    Action handler = TargetMovedOrResized;
                    if (handler != null) handler();
                }
            }
            else if (eventType == EVENT_OBJECT_LOCATIONCHANGE && idObject == OBJID_WINDOW && idChild == 0 && hwnd == trackedWindow)
            {
                Action handler = TargetMovedOrResized;
                if (handler != null) handler();
            }
        }

        public void Dispose()
        {
            if (systemHook != IntPtr.Zero) { UnhookWinEvent(systemHook); systemHook = IntPtr.Zero; }
            if (locationHook != IntPtr.Zero) { UnhookWinEvent(locationHook); locationHook = IntPtr.Zero; }
        }
    }
}
