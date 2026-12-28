using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace Lumi
{
    // Click-through, capture-excluded floating summary card for Stage 1 of OverviewCardThenRefine mode.
    // Shows a concise Korean overview of the current screen without covering the underlying English text,
    // then hides automatically once Stage 2 dwell refinement presents full inline translations.
    internal sealed class PageOverviewOverlayWindow : Form
    {
        private static readonly Color CardBg = Color.FromArgb(20, 34, 32);
        private static readonly Color CardBorder = Color.FromArgb(52, 168, 128);
        private static readonly Color HeaderColor = Color.FromArgb(132, 224, 195);
        private static readonly Color BodyColor = Color.FromArgb(242, 247, 245);
        private static readonly Color HintColor = Color.FromArgb(160, 185, 178);

        private Font headerFont = new Font("Malgun Gothic", 12.5f, FontStyle.Bold, GraphicsUnit.Pixel);
        private Font bodyFont = new Font("Malgun Gothic", 13.5f, FontStyle.Regular, GraphicsUnit.Pixel);
        private Font hintFont = new Font("Malgun Gothic", 11.5f, FontStyle.Regular, GraphicsUnit.Pixel);
        private float fontScale = 1.0f;

        private string headerText = "";
        private string bodyText = "";
        private string footerText = "";
        private Rectangle lastBounds;
        private int opacityPercent = 92;
        private bool peekHidden;
        private bool excludedFromCapture;

        internal PageOverviewOverlayWindow()
        {
            Text = "루미 개략 요약";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            BackColor = CardBg;
            DoubleBuffered = true;
        }

        internal bool ExcludedFromCapture { get { return excludedFromCapture; } }
        internal bool HasContent { get { return !string.IsNullOrEmpty(bodyText); } }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                // WS_EX_TOPMOST (0x8) | WS_EX_TRANSPARENT (0x20) | WS_EX_TOOLWINDOW (0x80) | WS_EX_LAYERED (0x80000) | WS_EX_NOACTIVATE (0x08000000)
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
            Opacity = Math.Min(0.94, Math.Max(0.25, opacityPercent / 100.0));
            Native.SetClickThrough(Handle, true);
            excludedFromCapture = Native.SetWindowDisplayAffinity(Handle, Native.WDA_EXCLUDEFROMCAPTURE);
        }

        internal void SetOpacityPercent(int percent)
        {
            int clamped = percent < 25 ? 25 : (percent > 100 ? 100 : percent);
            opacityPercent = clamped;
            double target = Math.Min(0.94, clamped / 100.0);
            if (IsHandleCreated && Math.Abs(Opacity - target) > 0.005)
            {
                Opacity = target;
                excludedFromCapture = Native.SetWindowDisplayAffinity(Handle, Native.WDA_EXCLUDEFROMCAPTURE);
            }
        }

        internal void SetPeekHidden(bool hidden)
        {
            if (peekHidden == hidden) return;
            peekHidden = hidden;
            if (peekHidden)
            {
                if (Visible) Hide();
            }
            else if (HasContent && !lastBounds.IsEmpty)
            {
                Bounds = lastBounds;
                if (!Visible) Show();
                Invalidate();
            }
        }

        internal void ClearAndHide()
        {
            headerText = "";
            bodyText = "";
            footerText = "";
            lastBounds = Rectangle.Empty;
            if (Visible) Hide();
        }

        internal void UpdateFooter(string footer)
        {
            footerText = footer ?? "";
            if (Visible) Invalidate();
        }

        internal void Present(Rectangle targetBounds, string header, string summary, string footer, int overlayOpacity)
        {
            if (string.IsNullOrWhiteSpace(summary) || targetBounds.Width < 120 || targetBounds.Height < 80)
            {
                ClearAndHide();
                return;
            }

            SetOpacityPercent(overlayOpacity);
            float uiScale = Native.GetUiScaleForRect(targetBounds);
            EnsureFontsForScale(uiScale);
            headerText = header ?? "화면 개략 요약";
            bodyText = summary.Trim();
            footerText = footer ?? "";

            int padX = (int)Math.Round(16 * uiScale);
            int cardW = Math.Min((int)Math.Round(580 * uiScale), Math.Max((int)Math.Round(300 * uiScale), targetBounds.Width - (int)Math.Round(48 * uiScale)));
            // Measure without CreateGraphics() so we never force premature HWND creation before Show().
            Size measured = TextRenderer.MeasureText(bodyText, bodyFont,
                new Size(Math.Max(120, cardW - padX * 2), (int)Math.Round(260 * uiScale)),
                TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.TextBoxControl);
            int bodyH = Math.Min((int)Math.Round(230 * uiScale), Math.Max((int)Math.Round(34 * uiScale), measured.Height));
            int cardH = (int)Math.Round(38 * uiScale) + bodyH + (string.IsNullOrEmpty(footerText) ? (int)Math.Round(14 * uiScale) : (int)Math.Round(30 * uiScale));

            int x = targetBounds.Left + Math.Max((int)Math.Round(12 * uiScale), (targetBounds.Width - cardW) / 2);
            int y = targetBounds.Top + (int)Math.Round(14 * uiScale);
            Rectangle screen = Screen.FromRectangle(targetBounds).WorkingArea;
            int margin = (int)Math.Round(8 * uiScale);
            if (x + cardW > screen.Right - margin) x = Math.Max(screen.Left + margin, screen.Right - cardW - margin);
            if (y + cardH > screen.Bottom - margin) y = Math.Max(screen.Top + margin, screen.Bottom - cardH - margin);

            lastBounds = new Rectangle(x, y, cardW, cardH);
            if (peekHidden)
            {
                if (Visible) Hide();
                return;
            }
            if (Bounds != lastBounds) Bounds = lastBounds;
            if (!Visible) Show();
            if (IsHandleCreated) Native.ShowTopMostNoActivate(Handle, lastBounds);
            Invalidate();
        }

        private void EnsureFontsForScale(float uiScale)
        {
            if (Math.Abs(uiScale - fontScale) < 0.05f) return;
            fontScale = uiScale;
            headerFont.Dispose();
            bodyFont.Dispose();
            hintFont.Dispose();
            headerFont = new Font("Malgun Gothic", 12.5f * uiScale, FontStyle.Bold, GraphicsUnit.Pixel);
            bodyFont = new Font("Malgun Gothic", 13.5f * uiScale, FontStyle.Regular, GraphicsUnit.Pixel);
            hintFont = new Font("Malgun Gothic", 11.5f * uiScale, FontStyle.Regular, GraphicsUnit.Pixel);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(CardBg);

            float s = fontScale;
            int padX = (int)Math.Round(16 * s);
            using (var borderPen = new Pen(CardBorder, Math.Max(1.5f, 1.5f * s)))
                g.DrawRectangle(borderPen, 1, 1, ClientSize.Width - 3, ClientSize.Height - 3);

            TextRenderer.DrawText(g, headerText, headerFont,
                new Rectangle(padX, (int)Math.Round(10 * s), ClientSize.Width - padX * 2, (int)Math.Round(24 * s)),
                HeaderColor, TextFormatFlags.Left | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

            int bodyTop = (int)Math.Round(36 * s);
            int bodyBottom = string.IsNullOrEmpty(footerText)
                ? ClientSize.Height - (int)Math.Round(10 * s)
                : ClientSize.Height - (int)Math.Round(28 * s);
            TextRenderer.DrawText(g, bodyText, bodyFont,
                new Rectangle(padX, bodyTop, ClientSize.Width - padX * 2, Math.Max(20, bodyBottom - bodyTop)),
                BodyColor, TextFormatFlags.Left | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.TextBoxControl);

            if (!string.IsNullOrEmpty(footerText))
            {
                TextRenderer.DrawText(g, footerText, hintFont,
                    new Rectangle(padX, ClientSize.Height - (int)Math.Round(24 * s), ClientSize.Width - padX * 2, (int)Math.Round(20 * s)),
                    HintColor, TextFormatFlags.Left | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                headerFont.Dispose();
                bodyFont.Dispose();
                hintFont.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
