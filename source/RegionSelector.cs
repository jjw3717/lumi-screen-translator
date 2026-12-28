using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Windows.Forms;

namespace Lumi
{
    internal sealed class RegionCaptureResult : IDisposable
    {
        internal readonly Rectangle ScreenBounds;
        internal Bitmap Image;

        internal RegionCaptureResult(Rectangle screenBounds, Bitmap image)
        {
            ScreenBounds = screenBounds;
            Image = image;
        }

        internal Bitmap DetachImage()
        {
            Bitmap img = Image;
            Image = null;
            return img;
        }

        public void Dispose()
        {
            if (Image != null)
            {
                Image.Dispose();
                Image = null;
            }
        }
    }

    // Full virtual-screen snipping overlay: dims the frozen desktop and highlights the dragged capture area.
    internal sealed class RegionSelectorForm : Form
    {
        private static RegionSelectorForm activeInstance;

        private readonly Rectangle virtualBounds;
        private readonly Bitmap frozenScreen;
        private readonly string guideHint;
        private readonly Brush dimBrush = new SolidBrush(Color.FromArgb(115, 12, 18, 22));
        private readonly Pen outerBorderPen = new Pen(Color.FromArgb(17, 86, 69), 2f);
        private readonly Pen innerBorderPen = new Pen(Color.FromArgb(74, 222, 128), 2f);
        private readonly Font hudFont = new Font("Malgun Gothic", 10.5f, FontStyle.Bold);
        private readonly Font sizeFont = new Font("Malgun Gothic", 9f, FontStyle.Bold);

        private bool dragging;
        private Point dragStart;
        private Point dragCurrent;
        private Rectangle selectedLocal;
        // v5.3.43 앱마다 영역 기억: 지난번 이 창에서 잡은 상자(창 안 좌표). 비어 있으면 예전과 같음
        private readonly Rectangle suggestedLocal;
        private readonly string suggestedLabel;
        private readonly Pen suggestPen = new Pen(Color.FromArgb(251, 191, 36), 2f) { DashStyle = DashStyle.Dash };
        // 마지막 캡처에서 지난 영역을 그대로 썼는지 (자체 점검·상태 표시용)
        internal static bool LastUsedSuggestion { get; private set; }

        internal static void CancelIfActive()
        {
            RegionSelectorForm form = activeInstance;
            if (form == null || form.IsDisposed) return;
            try
            {
                if (form.InvokeRequired) form.BeginInvoke(new Action(form.CancelSelection));
                else form.CancelSelection();
            }
            catch { }
        }

        private void CancelSelection()
        {
            if (IsDisposed) return;
            DialogResult = DialogResult.Cancel;
            Close();
        }

        private RegionSelectorForm(Rectangle virtualBounds, Bitmap frozenScreen, string guideHint,
            Rectangle suggestedScreen = default(Rectangle), string suggestedLabel = null)
        {
            this.virtualBounds = virtualBounds;
            this.frozenScreen = frozenScreen;
            suggestedLocal = SuggestionToLocal(suggestedScreen, virtualBounds);
            this.suggestedLabel = string.IsNullOrWhiteSpace(suggestedLabel) ? "지난 영역" : suggestedLabel;
            if (!string.IsNullOrWhiteSpace(guideHint))
                this.guideHint = guideHint;
            else if (!suggestedLocal.IsEmpty)
                this.guideHint = "Enter 또는 노란 상자 안 클릭 = 지난 영역 그대로  ·  끌어서 새로 그리기  ·  ESC 취소";
            else
                this.guideHint = "번역할 영역을 마우스로 드래그하세요  ·  ESC 또는 우클릭으로 취소";

            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Bounds = virtualBounds;
            TopMost = true;
            ShowInTaskbar = false;
            DoubleBuffered = true;
            KeyPreview = true;
            Cursor = Cursors.Cross;
        }

        // 화면 좌표 상자를 선택 창 안 좌표로 바꾼다. 화면 밖이거나 너무 작으면 빈 상자
        internal static Rectangle SuggestionToLocal(Rectangle suggestedScreen, Rectangle virtualBounds)
        {
            if (suggestedScreen.Width < 16 || suggestedScreen.Height < 16) return Rectangle.Empty;
            Rectangle clipped = Rectangle.Intersect(suggestedScreen, virtualBounds);
            if (clipped.Width < 16 || clipped.Height < 16) return Rectangle.Empty;
            clipped.Offset(-virtualBounds.Left, -virtualBounds.Top);
            return clipped;
        }

        // 한 번 누르고 뗀 것(끌지 않음)이 지난 영역을 고른 것인지
        internal static bool IsSuggestionPick(Rectangle suggestedLocal, Point down, Point up)
        {
            if (suggestedLocal.IsEmpty) return false;
            if (Math.Abs(up.X - down.X) >= 16 || Math.Abs(up.Y - down.Y) >= 16) return false;
            return suggestedLocal.Contains(up);
        }

        internal static RegionCaptureResult CaptureRegion(string guideHint = null,
            Rectangle suggestedScreen = default(Rectangle), string suggestedLabel = null)
        {
            LastUsedSuggestion = false;
            Rectangle screen = SystemInformation.VirtualScreen;
            Bitmap snapshot = null;
            if (screen.Width >= 24 && screen.Height >= 24)
            {
                try { snapshot = Lumi.Capture.ReadForDisplay(screen); }
                catch { snapshot = null; }
            }

            // Fallback to the active monitor if full virtual-screen capture fails on unusual multi-monitor layouts.
            if (snapshot == null)
            {
                screen = Screen.FromPoint(Native.CursorPosition()).Bounds;
                if (screen.Width < 24 || screen.Height < 24) return null;
                try { snapshot = Lumi.Capture.ReadForDisplay(screen); }
                catch
                {
                    snapshot = new Bitmap(screen.Width, screen.Height, PixelFormat.Format32bppRgb);
                    using (Graphics g = Graphics.FromImage(snapshot)) g.Clear(Color.FromArgb(24, 30, 36));
                }
            }

            try
            {
                using (var selector = new RegionSelectorForm(screen, snapshot, guideHint, suggestedScreen, suggestedLabel))
                {
                    activeInstance = selector;
                    try
                    {
                        if (selector.ShowDialog() != DialogResult.OK) return null;
                    }
                    finally { if (ReferenceEquals(activeInstance, selector)) activeInstance = null; }
                    Rectangle local = selector.selectedLocal;
                    if (local.Width < 16 || local.Height < 16) return null;
                    Rectangle sug = selector.suggestedLocal;
                    LastUsedSuggestion = !sug.IsEmpty && local == sug;

                    var cropped = new Bitmap(local.Width, local.Height, PixelFormat.Format32bppRgb);
                    using (Graphics g = Graphics.FromImage(cropped))
                        g.DrawImage(snapshot, new Rectangle(Point.Empty, local.Size), local, GraphicsUnit.Pixel);

                    var screenRect = new Rectangle(screen.Left + local.Left, screen.Top + local.Top, local.Width, local.Height);
                    return new RegionCaptureResult(screenRect, cropped);
                }
            }
            finally
            {
                snapshot.Dispose();
            }
        }

        internal static Rectangle NormalizeSelection(Point a, Point b, Size bounds)
        {
            int left = Math.Max(0, Math.Min(a.X, b.X));
            int top = Math.Max(0, Math.Min(a.Y, b.Y));
            int right = Math.Min(bounds.Width, Math.Max(a.X, b.X));
            int bottom = Math.Min(bounds.Height, Math.Max(a.Y, b.Y));
            if (right <= left || bottom <= top) return Rectangle.Empty;
            return Rectangle.FromLTRB(left, top, right, bottom);
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            Bounds = virtualBounds;
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Native.ForceTopMostForeground(Handle, virtualBounds);
            Activate();
            Focus();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape)
            {
                DialogResult = DialogResult.Cancel;
                Close();
                return;
            }
            if (e.KeyCode == Keys.Enter && !dragging && !suggestedLocal.IsEmpty)
            {
                selectedLocal = suggestedLocal;
                DialogResult = DialogResult.OK;
                Close();
                return;
            }
            base.OnKeyDown(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Right)
            {
                rightDown = true; // v6.0.4 뗄 때 닫는다. 누를 때 닫으면 떼는 것이 아래 프로그램에 들어가 그 메뉴가 열린다
                return;
            }
            if (e.Button == MouseButtons.Left)
            {
                dragging = true;
                dragStart = e.Location;
                dragCurrent = e.Location;
                selectedLocal = Rectangle.Empty;
                Invalidate();
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (dragging)
            {
                dragCurrent = e.Location;
                selectedLocal = NormalizeSelection(dragStart, dragCurrent, ClientSize);
                Invalidate();
            }
            base.OnMouseMove(e);
        }

        private bool rightDown;

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (rightDown && e.Button == MouseButtons.Right)
            {
                rightDown = false;
                DialogResult = DialogResult.Cancel;
                Close();
                return;
            }
            if (dragging && e.Button == MouseButtons.Left)
            {
                dragging = false;
                dragCurrent = e.Location;
                selectedLocal = NormalizeSelection(dragStart, dragCurrent, ClientSize);
                if (IsSuggestionPick(suggestedLocal, dragStart, dragCurrent))
                    selectedLocal = suggestedLocal; // 노란 상자 안을 한 번 누름 = 지난 영역 그대로
                DialogResult = (selectedLocal.Width >= 16 && selectedLocal.Height >= 16)
                    ? DialogResult.OK
                    : DialogResult.Cancel;
                Close();
            }
            base.OnMouseUp(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.DrawImageUnscaled(frozenScreen, Point.Empty);
            g.FillRectangle(dimBrush, ClientRectangle);

            // 지난 영역: 새로 끌기 시작하기 전까지 노란 점선 상자로 보여 준다
            if (!suggestedLocal.IsEmpty && !dragging && selectedLocal.IsEmpty)
            {
                g.DrawImage(frozenScreen, suggestedLocal, suggestedLocal, GraphicsUnit.Pixel);
                g.DrawRectangle(suggestPen, suggestedLocal);
                string tag = suggestedLabel + "  ·  " + suggestedLocal.Width + " × " + suggestedLocal.Height;
                Size ts = TextRenderer.MeasureText(g, tag, sizeFont);
                int tx = suggestedLocal.Left;
                int ty = suggestedLocal.Top - ts.Height - 8;
                if (ty < 4) ty = suggestedLocal.Bottom + 6;
                var tagRect = new Rectangle(tx, ty, ts.Width + 10, ts.Height + 4);
                using (var bg = new SolidBrush(Color.FromArgb(225, 120, 80, 8)))
                    g.FillRectangle(bg, tagRect);
                TextRenderer.DrawText(g, tag, sizeFont, tagRect, Color.White,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }

            if (!selectedLocal.IsEmpty && selectedLocal.Width > 0 && selectedLocal.Height > 0)
            {
                // Draw bright un-dimmed original screen inside the dragged selection with dual-contrast border.
                g.DrawImage(frozenScreen, selectedLocal, selectedLocal, GraphicsUnit.Pixel);
                g.DrawRectangle(outerBorderPen, selectedLocal);
                if (selectedLocal.Width > 4 && selectedLocal.Height > 4)
                    g.DrawRectangle(innerBorderPen, selectedLocal.X + 2, selectedLocal.Y + 2, selectedLocal.Width - 4, selectedLocal.Height - 4);

                string badge = selectedLocal.Width + " × " + selectedLocal.Height;
                Size textSize = TextRenderer.MeasureText(g, badge, sizeFont);
                int bx = selectedLocal.Left;
                int by = selectedLocal.Top - textSize.Height - 8;
                if (by < 4) by = selectedLocal.Bottom + 6;
                var badgeRect = new Rectangle(bx, by, textSize.Width + 10, textSize.Height + 4);
                using (var bg = new SolidBrush(Color.FromArgb(215, 17, 86, 69)))
                    g.FillRectangle(bg, badgeRect);
                TextRenderer.DrawText(g, badge, sizeFont, badgeRect, Color.White,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }

            DrawGuideBanner(g);
        }

        private void DrawGuideBanner(Graphics g)
        {
            Rectangle primary = Screen.PrimaryScreen.Bounds;
            int localX = primary.Left - virtualBounds.Left;
            int localY = primary.Top - virtualBounds.Top;
            string hint = guideHint;
            Size textSize = TextRenderer.MeasureText(g, hint, hudFont);
            int w = textSize.Width + 32;
            int h = textSize.Height + 16;
            var banner = new Rectangle(localX + (primary.Width - w) / 2, localY + 24, w, h);

            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var bg = new SolidBrush(Color.FromArgb(225, 22, 34, 40)))
            using (var border = new Pen(Color.FromArgb(74, 222, 128), 1.5f))
            {
                g.FillRectangle(bg, banner);
                g.DrawRectangle(border, banner);
            }
            TextRenderer.DrawText(g, hint, hudFont, banner, Color.White,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                dimBrush.Dispose();
                outerBorderPen.Dispose();
                innerBorderPen.Dispose();
                hudFont.Dispose();
                sizeFont.Dispose();
                suggestPen.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
