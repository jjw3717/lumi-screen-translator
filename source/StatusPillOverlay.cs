using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;

namespace Lumi
{
    internal enum StatusPillKind
    {
        Hidden = 0,
        Translating = 1,
        Refining = 2,
        Done = 3,
        Notice = 4,
        Waiting = 5 // v6.0.3 1차가 끝나고 2차를 기다리는 중
    }

    // Click-through, capture-excluded floating status pill anchored in the bottom-right corner
    // of the translated window. Calmly communicates active OCR/translation/AI refinement progress
    // and smoothly fades out after completion so reading is never obstructed.
    internal sealed class TranslationStatusPillWindow : Form
    {
        // v6.0.3 단계마다 색을 다르게: 1차 = 파랑, 2차 = 보라, 완료 = 초록
        internal static readonly Color TranslatingBg = Color.FromArgb(14, 34, 62);
        private static readonly Color TranslatingBorder = Color.FromArgb(58, 130, 226);
        private static readonly Color TranslatingAccent = Color.FromArgb(112, 182, 255);

        internal static readonly Color RefiningBg = Color.FromArgb(42, 24, 70);
        private static readonly Color RefiningBorder = Color.FromArgb(142, 92, 230);
        private static readonly Color RefiningAccent = Color.FromArgb(194, 158, 255);

        internal static readonly Color DoneBg = Color.FromArgb(12, 48, 34);
        private static readonly Color DoneBorder = Color.FromArgb(48, 166, 122);
        private static readonly Color DoneAccent = Color.FromArgb(110, 236, 184);

        private static readonly Color NoticeBg = Color.FromArgb(42, 32, 18);
        private static readonly Color NoticeBorder = Color.FromArgb(196, 132, 42);
        private static readonly Color NoticeAccent = Color.FromArgb(250, 204, 112);

        private static readonly Color PrimaryInk = Color.FromArgb(244, 248, 247);
        private static readonly Color TagBg = Color.FromArgb(34, 52, 56);
        private static readonly Color TagInk = Color.FromArgb(194, 218, 214);

        private readonly Timer animTimer = new Timer { Interval = 30 };
        private readonly Timer autoHideTimer = new Timer();

        private Font primaryFont = new Font("Malgun Gothic", 12.0f, FontStyle.Bold, GraphicsUnit.Pixel);
        private Font tagFont = new Font("Malgun Gothic", 10.5f, FontStyle.Regular, GraphicsUnit.Pixel);
        private float fontScale = 1.0f;

        private StatusPillKind currentKind = StatusPillKind.Hidden;
        private string primaryText = "";
        private string subTag = "";
        private string secondLine = ""; // v6.0.3 둘째 줄(완료 아래 '최종 1.6초')
        private bool live;              // v6.0.3 글 뒤에 올라가는 시간을 붙일지
        private int liveStartTick;
        private bool peekHidden;
        private bool excludedFromCapture;
        private int pulseStep;

        private bool fadingOut;
        private int fadeStartTick;
        private int fadeDurationMs;
        private double fadeStartOpacity;
        private double fadeTargetOpacity;
        private const double MaxPillOpacity = 0.90;

        internal TranslationStatusPillWindow()
        {
            Text = "루미 번역 상태";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            BackColor = TranslatingBg;
            DoubleBuffered = true;

            animTimer.Tick += OnAnimTick;
            autoHideTimer.Tick += OnAutoHideTick;
        }

        internal bool ExcludedFromCapture { get { return excludedFromCapture; } }
        internal StatusPillKind CurrentKind { get { return currentKind; } }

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

        protected override void WndProc(ref Message m)
        {
            const int WM_MOUSEACTIVATE = 0x0021;
            const int MA_NOACTIVATE = 3;
            if (m.Msg == WM_MOUSEACTIVATE)
            {
                m.Result = new IntPtr(MA_NOACTIVATE);
                return;
            }
            base.WndProc(ref m);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Native.SetClickThrough(Handle, true);
            excludedFromCapture = Native.SetWindowDisplayAffinity(Handle, Native.WDA_EXCLUDEFROMCAPTURE);
        }

        internal static Rectangle ComputeAnchorBounds(Rectangle targetBounds, Rectangle workingArea, Size pillSize, int margin)
        {
            int x = targetBounds.Right - pillSize.Width - margin;
            int y = targetBounds.Bottom - pillSize.Height - margin;
            if (workingArea.Width > 0 && workingArea.Height > 0)
            {
                int minX = workingArea.Left + Math.Max(8, margin / 2);
                int maxX = workingArea.Right - pillSize.Width - Math.Max(8, margin / 2);
                int minY = workingArea.Top + Math.Max(8, margin / 2);
                int maxY = workingArea.Bottom - pillSize.Height - Math.Max(8, margin / 2);
                if (maxX >= minX) x = Math.Max(minX, Math.Min(maxX, x));
                if (maxY >= minY) y = Math.Max(minY, Math.Min(maxY, y));
            }
            return new Rectangle(x, y, pillSize.Width, pillSize.Height);
        }

        private void EnsureScaledFonts(float scale)
        {
            float clamped = scale < 1.0f ? 1.0f : (scale > 2.5f ? 2.5f : scale);
            if (Math.Abs(clamped - fontScale) < 0.05f) return;
            fontScale = clamped;
            Font oldPrimary = primaryFont;
            Font oldTag = tagFont;
            primaryFont = new Font("Malgun Gothic", 12.0f * clamped, FontStyle.Bold, GraphicsUnit.Pixel);
            tagFont = new Font("Malgun Gothic", 10.5f * clamped, FontStyle.Regular, GraphicsUnit.Pixel);
            if (oldPrimary != null) oldPrimary.Dispose();
            if (oldTag != null) oldTag.Dispose();
        }

        // v6.0.3 글 뒤에 시작한 때부터 지난 시간을 0.1초씩 올려 보여 준다
        internal void ShowLive(Rectangle targetBounds, StatusPillKind kind, string prefix, int startTick, string tag)
        {
            live = true;
            liveStartTick = startTick;
            secondLine = "";
            ShowCore(targetBounds, kind, prefix, tag, 0);
        }

        // v6.0.3 윗줄에 '완료', 아랫줄에 '최종 1.6초'
        internal void ShowDone(Rectangle targetBounds, string title, string below, int autoHideMs)
        {
            live = false;
            secondLine = below ?? "";
            ShowCore(targetBounds, StatusPillKind.Done, title, "", autoHideMs);
        }

        internal void ShowState(Rectangle targetBounds, StatusPillKind kind, string text, string tag, int autoHideMs = 0)
        {
            live = false;
            secondLine = "";
            ShowCore(targetBounds, kind, text, tag, autoHideMs);
        }

        // 지금 보이는 글 (자체 점검에서도 씀)
        internal string CurrentText
        {
            get { return live ? primaryText + StageClock.FormatLive(unchecked(Environment.TickCount - liveStartTick)) : primaryText; }
        }
        internal string CurrentSecondLine { get { return secondLine; } }

        private void ShowCore(Rectangle targetBounds, StatusPillKind kind, string text, string tag, int autoHideMs)
        {
            if (kind == StatusPillKind.Hidden || targetBounds.Width < 40 || targetBounds.Height < 40)
            {
                HideImmediately();
                return;
            }

            float dpi = Native.GetMonitorDpiScale(targetBounds);
            EnsureScaledFonts(dpi);

            currentKind = kind;
            primaryText = text ?? "";
            subTag = tag ?? "";
            fadingOut = false;
            autoHideTimer.Stop();

            int padX = (int)Math.Round(13 * dpi);
            int iconW = (int)Math.Round(18 * dpi);
            int gap = (int)Math.Round(7 * dpi);
            bool twoLines = secondLine.Length > 0;
            int height = twoLines ? (int)Math.Round(48 * dpi) : Math.Max(30, (int)Math.Round(34 * dpi));

            // 올라가는 숫자는 '88.8초' 폭으로 자리를 잡아 글이 흔들리지 않게 한다
            Size primarySz = TextRenderer.MeasureText(live ? primaryText + "88.8초" : primaryText, primaryFont, new Size(400, height),
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            int tagW = 0;
            if (!string.IsNullOrEmpty(subTag))
            {
                Size tagSz = TextRenderer.MeasureText(subTag, tagFont, new Size(200, height),
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
                tagW = tagSz.Width + (int)Math.Round(14 * dpi) + gap;
            }
            int textW = primarySz.Width;
            if (twoLines)
                textW = Math.Max(textW, TextRenderer.MeasureText(secondLine, primaryFont, new Size(400, height),
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width);
            textW += (int)Math.Round(4 * dpi);

            // 영역이 좁아도 시간 글은 잘리지 않게 한다. 자리가 모자라면 단계 꼬리표만 뺀다
            int bare = padX + iconW + gap + textW + padX;
            int minW = Math.Max((int)Math.Round((twoLines ? 104 : 132) * dpi), bare);
            if (bare + tagW > Math.Min(Math.Max(minW, targetBounds.Width - 24), (int)Math.Round(360 * dpi)))
            {
                subTag = "";
                tagW = 0;
            }
            int width = Math.Max(minW, bare + tagW);

            Screen scr = Screen.FromRectangle(targetBounds);
            Rectangle work = scr != null ? scr.WorkingArea : Screen.PrimaryScreen.WorkingArea;
            int margin = (int)Math.Round(18 * dpi);
            Rectangle pillBounds = ComputeAnchorBounds(targetBounds, work, new Size(width, height), margin);

            bool sizeChanged = Size != pillBounds.Size;
            Bounds = pillBounds;
            if (sizeChanged || Region == null)
                ApplyRoundedRegion(pillBounds.Width, pillBounds.Height);

            // v6.0.4 원문 보기·메뉴로 숨긴 동안에도 '잠깐 보였다 사라지기' 시간은 흐른다(전에는 숨긴 동안 온 알림이 끝까지 남았다)
            if (autoHideMs > 0)
            {
                autoHideTimer.Interval = Math.Max(300, autoHideMs);
                autoHideTimer.Start();
            }

            if (peekHidden)
            {
                if (Visible) Hide();
                return;
            }

            if (!Visible)
            {
                Opacity = 0.0;
                Show();
                if (IsHandleCreated)
                {
                    Native.ShowTopMostNoActivate(Handle, pillBounds);
                    excludedFromCapture = Native.SetWindowDisplayAffinity(Handle, Native.WDA_EXCLUDEFROMCAPTURE);
                }
                StartFade(0.0, MaxPillOpacity, 150, false);
            }
            else
            {
                if (IsHandleCreated) Native.KeepTopMostNoActivate(Handle);
                if (Opacity < MaxPillOpacity - 0.02)
                    StartFade(Opacity, MaxPillOpacity, 120, false);
            }

            if (!animTimer.Enabled) animTimer.Start();
            Invalidate();
        }

        private void StartFade(double from, double to, int durationMs, bool hideWhenDone)
        {
            fadeStartOpacity = from;
            fadeTargetOpacity = to;
            fadeDurationMs = Math.Max(40, durationMs);
            fadeStartTick = Environment.TickCount;
            fadingOut = hideWhenDone;
            if (!animTimer.Enabled) animTimer.Start();
        }

        private void OnAutoHideTick(object sender, EventArgs e)
        {
            autoHideTimer.Stop();
            if (!Visible)
            {
                currentKind = StatusPillKind.Hidden; // 숨겨 둔 사이에 시간이 다 됐다 → 다시 보이지 않게 한다
                return;
            }
            StartFade(Opacity, 0.0, 260, true);
        }

        private void OnAnimTick(object sender, EventArgs e)
        {
            if (!Visible)
            {
                animTimer.Stop();
                return;
            }

            bool needTimer = false;
            if (fadeDurationMs > 0)
            {
                int elapsed = unchecked(Environment.TickCount - fadeStartTick);
                double t = elapsed >= fadeDurationMs ? 1.0 : Math.Max(0.0, (double)elapsed / fadeDurationMs);
                double eased = 1.0 - Math.Pow(1.0 - t, 3.0);
                double nextOp = fadeStartOpacity + (fadeTargetOpacity - fadeStartOpacity) * eased;
                if (nextOp < 0.0) nextOp = 0.0;
                if (nextOp > 1.0) nextOp = 1.0;
                Opacity = nextOp;

                if (t >= 1.0)
                {
                    fadeDurationMs = 0;
                    if (fadingOut)
                    {
                        fadingOut = false;
                        currentKind = StatusPillKind.Hidden;
                        animTimer.Stop();
                        Hide();
                        return;
                    }
                }
                else
                {
                    needTimer = true;
                }
            }

            if (currentKind == StatusPillKind.Translating || currentKind == StatusPillKind.Refining)
            {
                pulseStep = (pulseStep + 1) % 60;
                if ((pulseStep % 2) == 0) Invalidate();
                needTimer = true;
            }

            if (!needTimer) animTimer.Stop();
        }

        internal void SetPeekHidden(bool hidden)
        {
            if (peekHidden == hidden) return;
            peekHidden = hidden;
            if (peekHidden)
            {
                if (fadingOut) HideImmediately(); // 사라지던 중이면 끝난 것으로 친다
                else if (Visible) Hide();
            }
            else if (currentKind != StatusPillKind.Hidden && !fadingOut)
            {
                fadeDurationMs = 0;
                Opacity = MaxPillOpacity; // 서서히 나타나던 중에 숨겼으면 흐린 채로 남아 있다
                Show();
                if (IsHandleCreated)
                {
                    Native.KeepTopMostNoActivate(Handle);
                    excludedFromCapture = Native.SetWindowDisplayAffinity(Handle, Native.WDA_EXCLUDEFROMCAPTURE);
                }
                if (!animTimer.Enabled) animTimer.Start(); // 올라가는 시간 숫자를 다시 움직인다
                Invalidate();
            }
        }

        internal void HideImmediately()
        {
            autoHideTimer.Stop();
            animTimer.Stop();
            fadingOut = false;
            fadeDurationMs = 0;
            currentKind = StatusPillKind.Hidden;
            if (Visible) Hide();
        }

        private void ApplyRoundedRegion(int w, int h)
        {
            if (w <= 2 || h <= 2) return;
            using (GraphicsPath path = CreatePillPath(new Rectangle(0, 0, w, h)))
            {
                Region old = Region;
                Region = new Region(path);
                if (old != null) old.Dispose();
            }
        }

        private static GraphicsPath CreatePillPath(Rectangle rect)
        {
            int r = Math.Max(4, Math.Min(rect.Height / 2, Math.Max(17, rect.Height * 2 / 5)));
            int d = Math.Min(r * 2, Math.Min(rect.Width, rect.Height));
            var path = new GraphicsPath();
            path.AddArc(rect.X, rect.Y, d, d, 180, 90);
            path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
            path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
            path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            Color bg, border, accent;
            switch (currentKind)
            {
                case StatusPillKind.Refining:
                    bg = RefiningBg;
                    border = RefiningBorder;
                    accent = RefiningAccent;
                    break;
                case StatusPillKind.Done:
                    bg = DoneBg;
                    border = DoneBorder;
                    accent = DoneAccent;
                    break;
                case StatusPillKind.Notice:
                    bg = NoticeBg;
                    border = NoticeBorder;
                    accent = NoticeAccent;
                    break;
                default:
                    bg = TranslatingBg;
                    border = TranslatingBorder;
                    accent = TranslatingAccent;
                    break;
            }

            Rectangle full = new Rectangle(0, 0, Width, Height);
            using (var bgBrush = new SolidBrush(bg))
                g.FillRectangle(bgBrush, full);

            using (GraphicsPath borderPath = CreatePillPath(new Rectangle(0, 0, Width - 1, Height - 1)))
            using (var pen = new Pen(border, 1.3f))
                g.DrawPath(pen, borderPath);

            int padX = (int)Math.Round(13 * fontScale);
            int cy = Height / 2;
            int cx = padX + (int)Math.Round(7 * fontScale);

            if (currentKind == StatusPillKind.Translating || currentKind == StatusPillKind.Refining)
            {
                double wave = 0.5 + 0.5 * Math.Sin((pulseStep / 60.0) * Math.PI * 2.0);
                int haloAlpha = (int)Math.Round(40 + wave * 95);
                int haloR = (int)Math.Round((6.5 + wave * 2.5) * fontScale);
                using (var haloBrush = new SolidBrush(Color.FromArgb(haloAlpha, accent)))
                    g.FillEllipse(haloBrush, cx - haloR, cy - haloR, haloR * 2, haloR * 2);

                int dotR = Math.Max(3, (int)Math.Round(4.0 * fontScale));
                using (var dotBrush = new SolidBrush(accent))
                    g.FillEllipse(dotBrush, cx - dotR, cy - dotR, dotR * 2, dotR * 2);
            }
            else if (currentKind == StatusPillKind.Done)
            {
                int r = Math.Max(5, (int)Math.Round(6.5 * fontScale));
                using (var circleBrush = new SolidBrush(Color.FromArgb(42, accent)))
                    g.FillEllipse(circleBrush, cx - r, cy - r, r * 2, r * 2);
                using (var chkPen = new Pen(accent, Math.Max(1.6f, 1.8f * fontScale)))
                {
                    chkPen.StartCap = LineCap.Round;
                    chkPen.EndCap = LineCap.Round;
                    chkPen.LineJoin = LineJoin.Round;
                    g.DrawLines(chkPen, new[]
                    {
                        new PointF(cx - 3.2f * fontScale, cy + 0.2f * fontScale),
                        new PointF(cx - 0.8f * fontScale, cy + 2.8f * fontScale),
                        new PointF(cx + 3.6f * fontScale, cy - 2.6f * fontScale)
                    });
                }
            }
            else
            {
                int dotR = Math.Max(3, (int)Math.Round(4.2 * fontScale));
                using (var dotBrush = new SolidBrush(accent))
                    g.FillEllipse(dotBrush, cx - dotR, cy - dotR, dotR * 2, dotR * 2);
            }

            string displayMain = CurrentText;
            if (!live && (currentKind == StatusPillKind.Translating || currentKind == StatusPillKind.Refining))
            {
                int dots = (pulseStep / 15) % 4;
                displayMain = primaryText + new string('.', dots);
            }

            int textX = cx + (int)Math.Round(13 * fontScale);
            int rightLimit = Width - padX;
            if (!string.IsNullOrEmpty(subTag))
            {
                Size tagSz = TextRenderer.MeasureText(subTag, tagFont, new Size(180, Height),
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
                int tagPadH = (int)Math.Round(7 * fontScale);
                int tagW = tagSz.Width + tagPadH * 2;
                int tagH = Math.Max(16, (int)Math.Round(19 * fontScale));
                int tagX = rightLimit - tagW;
                int tagY = (Height - tagH) / 2;
                if (tagX > textX + 40)
                {
                    Rectangle tagRect = new Rectangle(tagX, tagY, tagW, tagH);
                    using (GraphicsPath tagPath = CreatePillPath(tagRect))
                    using (var tagBrush = new SolidBrush(TagBg))
                        g.FillPath(tagBrush, tagPath);
                    TextRenderer.DrawText(g, subTag, tagFont, tagRect, TagInk,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                    rightLimit = tagX - (int)Math.Round(7 * fontScale);
                }
            }

            Rectangle textRect = new Rectangle(textX, 0, Math.Max(20, rightLimit - textX), Height);
            if (secondLine.Length > 0)
            {
                int top = (int)Math.Round(5 * fontScale);
                int half = (Height - top * 2) / 2;
                TextRenderer.DrawText(g, displayMain, primaryFont, new Rectangle(textX, top, textRect.Width, half), accent,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
                TextRenderer.DrawText(g, secondLine, primaryFont, new Rectangle(textX, top + half, textRect.Width, half), PrimaryInk,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
                return;
            }
            TextRenderer.DrawText(g, displayMain, primaryFont, textRect, PrimaryInk,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix |
                TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                animTimer.Dispose();
                autoHideTimer.Dispose();
                if (primaryFont != null) primaryFont.Dispose();
                if (tagFont != null) tagFont.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
