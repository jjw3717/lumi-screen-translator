using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Lumi
{
    // v6.0.3 지난 영역에서 바로 번역을 시작한 뒤, 정한 시간(기본 2초) 동안 마우스로 끌어 영역을 바꿀 수 있게 한다.
    internal enum RegionAdjustResult
    {
        Keep = 0,    // 지난 영역 그대로
        Changed = 1, // 새로 끌어 그린 영역
        Off = 2      // ESC: 영역 번역 끄기
    }

    // 시간·끌기 계산만 하는 부분 (자체 점검에서 그대로 시험한다)
    internal sealed class RegionAdjustState
    {
        internal const int DragThreshold = 8; // 이만큼 움직여야 '끌기'로 본다
        internal const int MinSize = 16;      // 이보다 작은 상자는 영역으로 쓰지 않는다

        private readonly Rectangle limits;
        private readonly int windowMs;
        private readonly int startTick;
        private Point down;
        private Point at;

        internal RegionAdjustState(Rectangle limits, int windowMs, int startTick)
        {
            this.limits = limits;
            this.windowMs = windowMs;
            this.startTick = startTick;
        }

        internal bool Pressed { get; private set; }
        internal bool Dragging { get; private set; }

        internal int RemainingMs(int now)
        {
            return Math.Max(0, windowMs - unchecked(now - startTick));
        }

        // 누르고 있는 동안에는 시간이 다 돼도 끝내지 않는다
        internal bool Expired(int now) { return !Pressed && RemainingMs(now) <= 0; }

        internal void Press(Point p)
        {
            Pressed = true;
            Dragging = false;
            down = Clamp(p);
            at = down;
        }

        // 이번 움직임으로 끌기가 막 시작됐으면 true
        internal bool Move(Point p)
        {
            if (!Pressed) return false;
            at = Clamp(p);
            if (Dragging) return false;
            if (Math.Abs(at.X - down.X) < DragThreshold && Math.Abs(at.Y - down.Y) < DragThreshold) return false;
            Dragging = true;
            return true;
        }

        // 손을 뗐을 때: 쓸 만한 상자면 그 상자, 그냥 누른 것이거나 너무 작으면 빈 상자
        internal Rectangle Release(Point p)
        {
            Move(p);
            Rectangle r = Dragging ? DragRect : Rectangle.Empty;
            Pressed = false;
            return r.Width >= MinSize && r.Height >= MinSize ? r : Rectangle.Empty;
        }

        internal Rectangle DragRect
        {
            get
            {
                return Rectangle.FromLTRB(Math.Min(down.X, at.X), Math.Min(down.Y, at.Y),
                    Math.Max(down.X, at.X), Math.Max(down.Y, at.Y));
            }
        }

        private Point Clamp(Point p)
        {
            return new Point(Math.Max(limits.Left, Math.Min(limits.Right, p.X)),
                Math.Max(limits.Top, Math.Min(limits.Bottom, p.Y)));
        }
    }

    // 마우스·키보드를 잠깐 지켜본다. 창을 덮지 않으므로 아래 프로그램을 읽는 일(자리로 묻기·제외 앱 확인)에 영향을 주지 않는다.
    internal sealed class RegionAdjuster : IDisposable
    {
        private delegate IntPtr HookCallback(int code, IntPtr message, IntPtr data);

        [StructLayout(LayoutKind.Sequential)]
        private struct MouseInfo { public int X, Y; public uint Data, Flags, Time; public IntPtr Extra; }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int type, HookCallback callback, IntPtr module, uint threadId);
        [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string module);

        private const int WM_KEYDOWN = 0x0100, WM_SYSKEYDOWN = 0x0104;
        private const int WM_MOUSEMOVE = 0x0200, WM_LBUTTONDOWN = 0x0201, WM_LBUTTONUP = 0x0202;
        private const int WM_RBUTTONDOWN = 0x0204, WM_RBUTTONUP = 0x0205;

        private readonly Rectangle region;
        private readonly Func<Rectangle> avoidBounds;
        private readonly Func<IntPtr, bool> isLumiButton;
        private readonly Action dragStarted;
        private readonly Action<RegionAdjustResult, Rectangle> finished;
        private readonly RegionAdjustState state;
        private readonly RegionAdjustHintWindow hint;
        private readonly Timer timer = new Timer { Interval = 50 };
        private readonly HookCallback mouseCallback;
        private readonly HookCallback keyCallback;
        private IntPtr mouseHook;
        private IntPtr keyHook;
        private bool rightDown;
        private bool done;

        // region: 지금 번역 중인 지난 영역. avoidBounds: 안내 글이 가리면 안 되는 자리(영역 도구 막대)
        // isLumiButton: 그 창이 눌려야 하는 루미 창(영역 도구 막대·시작 화면)인지
        internal RegionAdjuster(Rectangle region, int windowMs, Func<Rectangle> avoidBounds, Func<IntPtr, bool> isLumiButton,
            Action dragStarted, Action<RegionAdjustResult, Rectangle> finished)
        {
            this.region = region;
            this.avoidBounds = avoidBounds;
            this.isLumiButton = isLumiButton;
            this.dragStarted = dragStarted;
            this.finished = finished;
            Rectangle virt = SystemInformation.VirtualScreen;
            state = new RegionAdjustState(virt, windowMs, Environment.TickCount);
            hint = new RegionAdjustHintWindow(virt);
            mouseCallback = OnMouse;
            keyCallback = OnKey;
            timer.Tick += OnTimer;
        }

        // 마우스를 지켜볼 수 없으면 false (이때는 지난 영역 그대로 번역만 이어 간다)
        internal bool Start()
        {
            IntPtr module = GetModuleHandle(null);
            mouseHook = SetWindowsHookEx(14, mouseCallback, module, 0);
            if (mouseHook == IntPtr.Zero) return false;
            keyHook = SetWindowsHookEx(13, keyCallback, module, 0);
            hint.ShowRegion(region, Remaining(), avoidBounds());
            timer.Start();
            return true;
        }

        internal bool Dragging { get { return state.Dragging; } }

        private int Remaining() { return state.RemainingMs(Environment.TickCount); }

        private void OnTimer(object sender, EventArgs e)
        {
            if (done) return;
            if (state.Expired(Environment.TickCount)) { Finish(RegionAdjustResult.Keep, Rectangle.Empty); return; }
            if (!state.Pressed) hint.ShowRegion(region, Remaining(), avoidBounds());
        }

        private IntPtr OnMouse(int code, IntPtr message, IntPtr data)
        {
            if (code == 0 && !done)
            {
                int kind = message.ToInt32();
                var info = (MouseInfo)Marshal.PtrToStructure(data, typeof(MouseInfo));
                if (HandleMouse(kind, new Point(info.X, info.Y))) return new IntPtr(1);
            }
            return CallNextHookEx(IntPtr.Zero, code, message, data);
        }

        // true = 이 움직임을 아래 프로그램에 보내지 않는다
        private bool HandleMouse(int kind, Point p)
        {
            switch (kind)
            {
                case WM_LBUTTONDOWN:
                    // 루미의 단추(영역 도구 막대 등)를 누른 것이면 그대로 눌리게 두고 끝낸다
                    if (isLumiButton(Native.RootWindowAt(p)))
                    {
                        Finish(RegionAdjustResult.Keep, Rectangle.Empty);
                        return false;
                    }
                    state.Press(p);
                    return true;
                case WM_MOUSEMOVE:
                    if (state.Pressed)
                    {
                        if (state.Move(p)) Post(dragStarted);
                        if (state.Dragging) Post(delegate { if (!done) hint.ShowDrag(state.DragRect); });
                    }
                    return false;
                case WM_LBUTTONUP:
                    if (!state.Pressed) return false;
                    bool wasDragging = state.Dragging;
                    Rectangle picked = state.Release(p);
                    if (!wasDragging && state.Dragging) Post(dragStarted);
                    Finish(picked.IsEmpty ? RegionAdjustResult.Keep : RegionAdjustResult.Changed, picked);
                    return true;
                case WM_RBUTTONDOWN:
                    rightDown = true;
                    return true;
                case WM_RBUTTONUP:
                    if (!rightDown) return false;
                    Finish(RegionAdjustResult.Keep, Rectangle.Empty);
                    return true;
                default:
                    return false;
            }
        }

        private IntPtr OnKey(int code, IntPtr message, IntPtr data)
        {
            if (code == 0 && !done)
            {
                int kind = message.ToInt32();
                int vk = Marshal.ReadInt32(data);
                if ((kind == WM_KEYDOWN || kind == WM_SYSKEYDOWN) && (vk == 0x0D || vk == 0x1B))
                {
                    Finish(vk == 0x1B ? RegionAdjustResult.Off : RegionAdjustResult.Keep, Rectangle.Empty);
                    return new IntPtr(1);
                }
            }
            return CallNextHookEx(IntPtr.Zero, code, message, data);
        }

        // 마우스 처리 안에서 무거운 일을 하면 마우스가 버벅이므로, 화면 일은 바로 다음 차례로 넘긴다
        private void Post(Action action)
        {
            if (action == null || !hint.IsHandleCreated) return;
            try { hint.BeginInvoke(action); }
            catch (InvalidOperationException) { }
        }

        private void Finish(RegionAdjustResult result, Rectangle picked)
        {
            if (done) return;
            done = true;
            timer.Stop();
            Post(delegate
            {
                if (disposed) return; // 그사이 단축키 등으로 이미 정리됨
                Dispose();
                finished(result, picked);
            });
        }

        private bool disposed;

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            done = true;
            timer.Dispose();
            if (mouseHook != IntPtr.Zero) { UnhookWindowsHookEx(mouseHook); mouseHook = IntPtr.Zero; }
            if (keyHook != IntPtr.Zero) { UnhookWindowsHookEx(keyHook); keyHook = IntPtr.Zero; }
            hint.Dispose();
        }
    }

    // 노란 점선 상자와 남은 시간 안내. 마우스가 통과하고, 루미가 화면을 읽을 때 찍히지 않는다.
    internal sealed class RegionAdjustHintWindow : Form
    {
        private static readonly Color KeyColor = Color.FromArgb(1, 2, 3); // 이 색은 투명하게 보인다
        private static readonly Color Yellow = Color.FromArgb(251, 191, 36);
        private static readonly Color Green = Color.FromArgb(74, 222, 128);

        private readonly Rectangle virtualBounds;
        private Font font;
        private float fontScale;
        private Rectangle box;      // 화면 좌표
        private Rectangle labelBox; // 화면 좌표
        private string label = "";
        private bool drag;

        internal RegionAdjustHintWindow(Rectangle virtualBounds)
        {
            this.virtualBounds = virtualBounds;
            Text = "루미 영역 바꾸기";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            BackColor = KeyColor;
            TransparencyKey = KeyColor;
            DoubleBuffered = true;
            Bounds = virtualBounds;
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                // WS_EX_TOPMOST | WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
                cp.ExStyle |= 0x00000008 | 0x00080000 | 0x00000020 | 0x08000000 | 0x00000080;
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Native.SetClickThrough(Handle, true);
            Native.SetWindowDisplayAffinity(Handle, Native.WDA_EXCLUDEFROMCAPTURE);
        }

        internal static string RegionLabel(int remainingMs)
        {
            return "마우스로 끌면 영역 바꾸기 · " + StageClock.FormatLive(remainingMs + 99) + "   (클릭·Enter 그대로, ESC 끄기)";
        }

        internal void ShowRegion(Rectangle region, int remainingMs, Rectangle avoid)
        {
            Show(region, RegionLabel(remainingMs), false, avoid);
        }

        internal void ShowDrag(Rectangle rect)
        {
            Show(rect, rect.Width + " × " + rect.Height, true, Rectangle.Empty);
        }

        private void Show(Rectangle target, string text, bool dragging, Rectangle avoid)
        {
            Rectangle before = DirtyArea();
            float s = Native.GetUiScaleForRect(target);
            if (font == null || Math.Abs(s - fontScale) > 0.01f)
            {
                if (font != null) font.Dispose();
                fontScale = s;
                font = new Font("Malgun Gothic", 12f * s, FontStyle.Bold, GraphicsUnit.Pixel);
            }
            box = target;
            label = text;
            drag = dragging;
            Size t = TextRenderer.MeasureText(text, font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            var size = new Size(t.Width + (int)Math.Round(20 * s), t.Height + (int)Math.Round(10 * s));
            labelBox = PlaceLabel(target, size, Screen.FromRectangle(target).WorkingArea, avoid, (int)Math.Round(8 * s));
            if (!Visible)
            {
                Show();
                Native.ShowTopMostNoActivate(Handle, virtualBounds);
            }
            Rectangle dirty = Rectangle.Union(before, DirtyArea());
            dirty.Offset(-virtualBounds.X, -virtualBounds.Y);
            Invalidate(dirty);
        }

        private Rectangle DirtyArea()
        {
            if (box.IsEmpty) return labelBox;
            Rectangle r = Rectangle.Union(box, labelBox.IsEmpty ? box : labelBox);
            r.Inflate(8, 8);
            return r;
        }

        // 안내 글 자리: 영역 아래 → 위 → (자리가 없으면) 영역 안 왼쪽 위. 영역 도구 막대와 겹치면 그 바깥으로 민다
        internal static Rectangle PlaceLabel(Rectangle region, Size size, Rectangle work, Rectangle avoid, int gap)
        {
            int x = Math.Max(work.Left + 4, Math.Min(region.Left, work.Right - size.Width - 4));
            int extra = avoid.IsEmpty ? 0 : avoid.Height + gap;
            int[] ys =
            {
                region.Bottom + gap,
                region.Bottom + gap + extra,
                region.Top - gap - size.Height,
                region.Top - gap - size.Height - extra
            };
            foreach (int y in ys)
            {
                var r = new Rectangle(x, y, size.Width, size.Height);
                if (y < work.Top || r.Bottom > work.Bottom) continue;
                if (!avoid.IsEmpty && r.IntersectsWith(avoid)) continue;
                return r;
            }
            int insideY = Math.Max(work.Top + gap, region.Top + gap);
            int insideX = Math.Max(work.Left + 4, Math.Min(Math.Max(x, region.Left + gap), work.Right - size.Width - 4));
            var inside = new Rectangle(insideX, insideY, size.Width, size.Height);
            if (!avoid.IsEmpty && inside.IntersectsWith(avoid)) inside.Y = avoid.Bottom + gap;
            return inside;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (box.IsEmpty) return;
            Graphics g = e.Graphics;
            g.TranslateTransform(-virtualBounds.X, -virtualBounds.Y);
            Rectangle line = box;
            line.Inflate(3, 3); // 번역 영역의 초록 테두리 바로 바깥
            using (var pen = new Pen(drag ? Green : Yellow, Math.Max(2f, 2f * fontScale)))
            {
                if (!drag) pen.DashStyle = DashStyle.Dash;
                g.DrawRectangle(pen, line);
            }
            g.ResetTransform();
            Rectangle lb = labelBox;
            lb.Offset(-virtualBounds.X, -virtualBounds.Y);
            using (var bg = new SolidBrush(drag ? Color.FromArgb(17, 86, 69) : Color.FromArgb(104, 70, 8)))
                g.FillRectangle(bg, lb);
            using (var border = new Pen(drag ? Green : Yellow))
                g.DrawRectangle(border, lb.X, lb.Y, lb.Width - 1, lb.Height - 1);
            TextRenderer.DrawText(g, label, font, lb, Color.White,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && font != null) { font.Dispose(); font = null; }
            base.Dispose(disposing);
        }
    }
}
