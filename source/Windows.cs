using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Lumi
{
    internal static class Appearance
    {
        internal static readonly Color Ink = Color.FromArgb(24, 36, 44);
        internal static readonly Color Muted = Color.FromArgb(92, 108, 118);
        internal static readonly Color Paper = Color.FromArgb(243, 246, 245);
        internal static readonly Color CardBg = Color.FromArgb(255, 255, 255);
        internal static readonly Color CardBorder = Color.FromArgb(214, 224, 220);
        internal static readonly Color Green = Color.FromArgb(15, 102, 80);
        internal static readonly Color GreenHover = Color.FromArgb(12, 82, 64);
        internal static readonly Color GreenSoft = Color.FromArgb(232, 245, 240);
        internal static readonly Color ChipBg = Color.FromArgb(237, 242, 240);
        internal static readonly Color Border = Color.FromArgb(196, 208, 202);
        internal static readonly Color Error = Color.FromArgb(176, 52, 44);
        internal static readonly Color DangerSoft = Color.FromArgb(253, 238, 236);

        private static Icon cachedAppIcon;

        internal static Icon AppIcon
        {
            get
            {
                if (cachedAppIcon == null) cachedAppIcon = CreateBrandIcon();
                return cachedAppIcon;
            }
        }

        private static Icon CreateBrandIcon()
        {
            using (var bmp = new Bitmap(32, 32))
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (GraphicsPath path = RoundedRect(new Rectangle(1, 1, 30, 30), 8))
                using (var brush = new SolidBrush(Green))
                    g.FillPath(brush, path);

                using (var accent = new SolidBrush(Color.FromArgb(132, 224, 195)))
                    g.FillEllipse(accent, 21, 6, 5, 5);

                using (var font = new Font("Segoe UI", 17f, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var white = new SolidBrush(Color.White))
                    g.DrawString("L", font, white, 7f, 5f);

                IntPtr hIcon = bmp.GetHicon();
                try
                {
                    using (Icon raw = Icon.FromHandle(hIcon))
                        return (Icon)raw.Clone();
                }
                finally { Native.DestroyIcon(hIcon); }
            }
        }

        private static GraphicsPath RoundedRect(Rectangle bounds, int radius)
        {
            int d = radius * 2;
            var path = new GraphicsPath();
            path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
            path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
            path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
            path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        internal static void Style(Form window, string text, Size size)
        {
            window.Text = text;
            window.Icon = AppIcon;
            window.Font = new Font("Malgun Gothic", 9.5f);
            window.ForeColor = Ink;
            window.BackColor = Paper;
            window.FormBorderStyle = FormBorderStyle.FixedSingle;
            window.ClientSize = size;
            window.StartPosition = FormStartPosition.CenterScreen;
            window.MaximizeBox = false;
            window.AutoScaleMode = AutoScaleMode.None;
        }

        // 시험용: 0 보다 크면 이 배율을, 비어 있지 않으면 이 작업 영역을 쓴다(해상도별 점검 도구가 씀)
        internal static float TestUiScale = 0f;
        internal static Rectangle TestWorkArea = Rectangle.Empty;
        internal static float TestDpi = 0f;

        // v6.0.2 창마다 지금 쓰는 배율과 바라는 안쪽 크기를 기억한다(모니터를 옮길 때 다시 맞추려고)
        private sealed class ScaleState
        {
            internal float Scale = 1f;
            internal Size WantedClient = Size.Empty;
            internal DpiWatcher Watcher;
        }
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Form, ScaleState> scaleStates =
            new System.Runtime.CompilerServices.ConditionalWeakTable<Form, ScaleState>();

        // 창을 너무 작은 화면에 맞출 때 이보다 더 줄이지 않는다(글자가 9px 밑으로 내려가지 않게)
        internal const float MinFitScale = 0.80f;

        internal static float CurrentScale(Form form, float fallback)
        {
            ScaleState st;
            if (form != null && scaleStates.TryGetValue(form, out st)) return st.Scale;
            return fallback;
        }

        private static float ResolveMonitorDpi(Rectangle work)
        {
            if (TestDpi > 0f) return TestDpi;
            return Native.GetMonitorDpiScale(work);
        }

        // 제목 표시줄·테두리까지 넣어 창이 작업 영역의 96% 안에 들어가는 가장 큰 배율
        private static float FitScaleToWork(Size baseClient, float dpi, Rectangle work, float scale)
        {
            if (work.Width <= 200 || work.Height <= 200 || baseClient.Width <= 0 || baseClient.Height <= 0) return scale;
            float frameW = 16f * dpi;
            float frameH = 39f * dpi;
            float fitW = (work.Width * 0.96f - frameW) / baseClient.Width;
            float fitH = (work.Height * 0.96f - frameH) / baseClient.Height;
            float fitCap = Math.Min(fitW, fitH);
            if (fitCap < scale) scale = Math.Max(MinFitScale, fitCap);
            return scale;
        }

        internal static float ResolveCurrentUiScale()
        {
            if (TestUiScale > 0f) return TestUiScale;
            return Native.GetUiScaleForRect(Rectangle.Empty);
        }

        // Deterministic pixel-exact High-DPI & 4K scaling for .NET 4.x WinForms under PerMonitorV2.
        // Converts all fonts explicitly to GraphicsUnit.Pixel scaled by uiScale so dialogs never render tiny
        // on 4K/200% displays or double-scale across mixed FHD + 4K multi-monitor setups.
        internal static float ApplyDpiScale(Form form, float explicitScale = 0f)
        {
            float scale = explicitScale > 0f ? explicitScale : ResolveCurrentUiScale();
            if (scale < 1.0f) scale = 1.0f;
            if (scale > 2.5f) scale = 2.5f;

            Screen targetScreen = Screen.FromPoint(Native.CursorPosition());
            Rectangle work = !TestWorkArea.IsEmpty ? TestWorkArea
                : (targetScreen != null ? targetScreen.WorkingArea : Screen.PrimaryScreen.WorkingArea);
            float dpi = ResolveMonitorDpi(work);
            // v6.0.2 1280x720 같은 작은 화면에서는 1.0 보다 작게(최소 0.8) 줄여 창이 화면 밖으로 나가지 않게 한다
            scale = FitScaleToWork(form.ClientSize, dpi, work, scale);

            form.SuspendLayout();
            try
            {
                Font origFormFont = form.Font;
                Font scaledFormFont = ScaleFontToPixels(origFormFont, scale);
                // Scale children BEFORE mutating form.Font so inherited fonts still compare equal to origFormFont
                // and are NEVER double/triple-scaled across Form -> TabControl -> TabPage -> Button hierarchies!
                ScaleChildControls(form.Controls, scale, origFormFont);
                form.Font = scaledFormFont;
                form.ClientSize = new Size(
                    (int)Math.Round(form.ClientSize.Width * scale),
                    (int)Math.Round(form.ClientSize.Height * scale));
                if (form.StartPosition == FormStartPosition.CenterScreen && work.Width > 200 && work.Height > 200)
                {
                    form.StartPosition = FormStartPosition.Manual;
                    int x = work.Left + Math.Max(0, (work.Width - form.Width) / 2);
                    int y = work.Top + Math.Max(0, (work.Height - form.Height) / 2);
                    form.Location = new Point(x, y);
                }
            }
            finally
            {
                form.ResumeLayout(true);
            }
            FitTextToControls(form, dpi);
            Remember(form, scale);
            return scale;
        }

        private static void Remember(Form form, float scale)
        {
            ScaleState st = scaleStates.GetValue(form, delegate(Form f) { return new ScaleState(); });
            st.Scale = scale;
            st.WantedClient = form.ClientSize;
            if (st.Watcher == null)
            {
                st.Watcher = new DpiWatcher(form);
                // 다른 배율 모니터에서 창이 처음 만들어지면 제목 표시줄 두께가 달라 안쪽이 줄 수 있다 → 바라는 크기로 바로잡는다
                form.HandleCreated += delegate { EnsureClientSize(form); };
            }
        }

        private static void EnsureClientSize(Form form)
        {
            ScaleState st;
            if (!scaleStates.TryGetValue(form, out st) || st.WantedClient.IsEmpty) return;
            Size now = form.ClientSize;
            int dw = st.WantedClient.Width - now.Width;
            int dh = st.WantedClient.Height - now.Height;
            if (dw != 0 || dh != 0) form.Size = new Size(form.Width + dw, form.Height + dh);
        }

        // v6.0.2 모니터를 옮겨 화면 배율이 바뀌면(WM_DPICHANGED) 창 안 모든 칸·글자를 새 배율로 다시 맞춘다
        private sealed class DpiWatcher : NativeWindow
        {
            private const int WM_DPICHANGED = 0x02E0;
            private readonly Form form;

            internal DpiWatcher(Form form)
            {
                this.form = form;
                form.HandleCreated += delegate { if (Handle == IntPtr.Zero) AssignHandle(form.Handle); };
                if (form.IsHandleCreated) AssignHandle(form.Handle);
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == WM_DPICHANGED && m.LParam != IntPtr.Zero)
                {
                    bool done = false;
                    try
                    {
                        int dpiX = (int)((long)m.WParam & 0xFFFF);
                        var suggested = Rectangle.FromLTRB(
                            System.Runtime.InteropServices.Marshal.ReadInt32(m.LParam, 0),
                            System.Runtime.InteropServices.Marshal.ReadInt32(m.LParam, 4),
                            System.Runtime.InteropServices.Marshal.ReadInt32(m.LParam, 8),
                            System.Runtime.InteropServices.Marshal.ReadInt32(m.LParam, 12));
                        if (dpiX >= 48 && dpiX <= 960)
                        {
                            RescaleForDpi(form, dpiX / 96f, suggested);
                            done = true;
                        }
                    }
                    catch { }
                    if (done) { m.Result = IntPtr.Zero; return; }
                }
                base.WndProc(ref m);
            }
        }

        internal static float RescaleForDpi(Form form, float dpi, Rectangle suggested)
        {
            ScaleState st;
            if (form == null || !scaleStates.TryGetValue(form, out st)) return 0f;
            Screen scr = Screen.FromRectangle(suggested);
            Rectangle work = !TestWorkArea.IsEmpty ? TestWorkArea : scr.WorkingArea;
            if (TestDpi > 0f) dpi = TestDpi;
            float want = TestUiScale > 0f ? TestUiScale : Native.ComputeUiScale(scr.Bounds, dpi);
            if (want < 1.0f) want = 1.0f;
            if (want > 2.5f) want = 2.5f;
            Size baseClient = new Size(
                (int)Math.Round(form.ClientSize.Width / st.Scale),
                (int)Math.Round(form.ClientSize.Height / st.Scale));
            want = FitScaleToWork(baseClient, dpi, work, want);
            float ratio = want / st.Scale;
            form.SuspendLayout();
            try
            {
                if (Math.Abs(ratio - 1f) > 0.01f)
                {
                    Font orig = form.Font;
                    ScaleChildControls(form.Controls, ratio, orig);
                    form.Font = ScaleFontToPixels(orig, ratio);
                    form.ClientSize = new Size(
                        (int)Math.Round(form.ClientSize.Width * ratio),
                        (int)Math.Round(form.ClientSize.Height * ratio));
                    st.Scale = want;
                }
                st.WantedClient = form.ClientSize;
                int x = Math.Max(work.Left, Math.Min(suggested.Left, work.Right - form.Width));
                int y = Math.Max(work.Top, Math.Min(suggested.Top, work.Bottom - form.Height));
                form.Location = new Point(x, y);
            }
            finally
            {
                form.ResumeLayout(true);
            }
            EnsureClientSize(form);
            FitTextToControls(form, dpi);
            return want;
        }

        // v6.0.2 창 배율이 화면 배율보다 작을 때(작은 화면에 맞춰 줄였을 때) 체크 네모·글자가 칸보다 커져 잘리는 것을 막는다.
        // 체크 글: 옆이 비어 있으면 칸을 넓힌다. 설명 글: 아래가 비어 있으면 높이를 늘리고, 아니면 글자를 조금(최대 12%) 줄인다.
        internal static void FitTextToControls(Control parent, float dpi)
        {
            foreach (Control c in parent.Controls)
            {
                if (c.HasChildren) FitTextToControls(c, dpi);
                if (string.IsNullOrEmpty(c.Text) || c.Width < 8 || c.Height < 8) continue;
                var cb = c as CheckBox;
                var rb = c as RadioButton;
                if ((cb != null && !cb.AutoSize && cb.Appearance == System.Windows.Forms.Appearance.Normal) ||
                    (rb != null && !rb.AutoSize && rb.Appearance == System.Windows.Forms.Appearance.Normal))
                {
                    WidenCheckToFit(c, dpi);
                    continue;
                }
                var lbl = c as Label;
                if (lbl != null && !lbl.AutoSize && !lbl.AutoEllipsis && !(lbl is LinkLabel))
                    FitLabel(lbl);
            }
        }

        private static bool CollidesWithSibling(Control c, Rectangle r)
        {
            if (c.Parent == null) return true;
            foreach (Control s in c.Parent.Controls)
            {
                if (ReferenceEquals(s, c)) continue;
                Rectangle x = Rectangle.Intersect(r, s.Bounds);
                if (x.Width > 4 && x.Height > 4) return true;
            }
            return false;
        }

        private static void WidenCheckToFit(Control c, float dpi)
        {
            if (c.Text.IndexOf('\n') >= 0 || c.Parent == null) return;
            if (c.Height > c.Font.Height * 2) return;
            int need = TextRenderer.MeasureText(c.Text, c.Font).Width + (int)Math.Ceiling(13f * dpi) + (int)Math.Ceiling(6f * dpi) + 2;
            if (need <= c.Width) return;
            int maxRight = c.Parent.ClientSize.Width - 2;
            int newW = Math.Min(need, maxRight - c.Left);
            if (newW > c.Width)
            {
                var wider = new Rectangle(c.Left, c.Top, newW, c.Height);
                if (!CollidesWithSibling(c, wider)) c.Bounds = wider;
            }
            if (c.Width >= need) return;
            int left = Math.Max(2, c.Right - need);
            var shifted = new Rectangle(left, c.Top, c.Right - left, c.Height);
            if (shifted.Width > c.Width && !CollidesWithSibling(c, shifted)) c.Bounds = shifted;
        }

        private static void FitLabel(Label l)
        {
            if (l.Parent == null) return;
            const TextFormatFlags wrap = TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl;
            int availW = l.ClientSize.Width - l.Padding.Horizontal;
            if (availW < 12) return;
            bool multiLine = l.Text.IndexOf('\n') >= 0 || l.Height >= l.Font.Height * 1.8f;
            Func<Font, bool> fits = delegate(Font f)
            {
                if (multiLine)
                    return TextRenderer.MeasureText(l.Text, f, new Size(availW, int.MaxValue), wrap).Height + l.Padding.Vertical <= l.Height + 1;
                return TextRenderer.MeasureText(l.Text, f).Width <= availW + 1;
            };
            if (fits(l.Font)) return;
            if (multiLine)
            {
                int needH = TextRenderer.MeasureText(l.Text, l.Font, new Size(availW, int.MaxValue), wrap).Height + l.Padding.Vertical;
                var taller = new Rectangle(l.Left, l.Top, l.Width, needH);
                if (taller.Bottom <= l.Parent.ClientSize.Height && !CollidesWithSibling(l, taller)) { l.Bounds = taller; return; }
            }
            else if (l.TextAlign == ContentAlignment.MiddleLeft || l.TextAlign == ContentAlignment.TopLeft || l.TextAlign == ContentAlignment.BottomLeft)
            {
                int needW = TextRenderer.MeasureText(l.Text, l.Font).Width + l.Padding.Horizontal + 1;
                var wider = new Rectangle(l.Left, l.Top, needW, l.Height);
                if (wider.Right <= l.Parent.ClientSize.Width - 2 && !CollidesWithSibling(l, wider)) { l.Bounds = wider; return; }
            }
            Font cur = l.Font;
            float px = cur.Unit == GraphicsUnit.Pixel ? cur.Size : cur.SizeInPoints * 96f / 72f;
            float minPx = Math.Max(9f, px * 0.88f);
            for (float s = px - 0.5f; s >= minPx; s -= 0.5f)
            {
                var f2 = new Font(cur.FontFamily, s, cur.Style, GraphicsUnit.Pixel);
                if (fits(f2)) { l.Font = f2; return; }
                f2.Dispose();
            }
        }

        private static void ScaleChildControls(Control.ControlCollection controls, float scale, Font origParentFont)
        {
            for (int i = 0; i < controls.Count; i++)
            {
                Control c = controls[i];
                Font origOwnFont = c.Font;
                bool hasExplicitFont = origOwnFont != null && !ReferenceEquals(origOwnFont, origParentFont);

                if (c.HasChildren)
                    ScaleChildControls(c.Controls, scale, origOwnFont);

                if (c is TabPage)
                {
                    if (hasExplicitFont) c.Font = ScaleFontToPixels(origOwnFont, scale);
                    continue;
                }

                Rectangle b = c.Bounds;
                c.Bounds = new Rectangle(
                    (int)Math.Round(b.X * scale),
                    (int)Math.Round(b.Y * scale),
                    Math.Max(1, (int)Math.Round(b.Width * scale)),
                    Math.Max(1, (int)Math.Round(b.Height * scale)));

                if (c.Padding != Padding.Empty)
                {
                    c.Padding = new Padding(
                        (int)Math.Round(c.Padding.Left * scale),
                        (int)Math.Round(c.Padding.Top * scale),
                        (int)Math.Round(c.Padding.Right * scale),
                        (int)Math.Round(c.Padding.Bottom * scale));
                }

                if (hasExplicitFont)
                    c.Font = ScaleFontToPixels(origOwnFont, scale);

                var combo = c as ComboBox;
                if (combo != null && combo.DropDownWidth > 0)
                    combo.DropDownWidth = (int)Math.Round(combo.DropDownWidth * scale);

                var lv = c as ListView;
                if (lv != null)
                {
                    for (int ci = 0; ci < lv.Columns.Count; ci++)
                        lv.Columns[ci].Width = (int)Math.Round(lv.Columns[ci].Width * scale);
                }

                var tc = c as TabControl;
                if (tc != null && tc.DrawMode == TabDrawMode.OwnerDrawFixed)
                {
                    if (tc.ItemSize.Height > 0)
                        tc.ItemSize = new Size(
                            tc.ItemSize.Width > 0 ? (int)Math.Round(tc.ItemSize.Width * scale) : 0,
                            Math.Max(26, (int)Math.Round(tc.ItemSize.Height * scale)));
                    tc.Padding = new Point(
                        Math.Max(6, (int)Math.Round(tc.Padding.X * scale)),
                        Math.Max(3, (int)Math.Round(tc.Padding.Y * scale)));
                }
            }
        }

        internal static Font ScaleFontToPixels(Font source, float scale)
        {
            if (source == null) return new Font("Malgun Gothic", 12.5f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
            float basePx = source.Unit == GraphicsUnit.Pixel
                ? source.Size
                : source.SizeInPoints * (96.0f / 72.0f);
            float targetPx = Math.Max(9.0f, (float)Math.Round(basePx * scale * 2.0f) * 0.5f);
            return new Font(source.FontFamily, targetPx, source.Style, GraphicsUnit.Pixel);
        }

        internal static Label Label(string text, int x, int y, int wide, int high, float size, Color color)
        {
            return new Label
            {
                Text = text,
                UseMnemonic = false,
                Bounds = new Rectangle(x, y, wide, high),
                ForeColor = color,
                Font = new Font("Malgun Gothic", size, size >= 16 ? FontStyle.Bold : FontStyle.Regular)
            };
        }

        internal static Button Button(string text, int x, int y, int width, bool primary, int height = 40)
        {
            var button = new Button
            {
                Text = text,
                UseMnemonic = false,
                Bounds = new Rectangle(x, y, width, height),
                Cursor = Cursors.Hand,
                FlatStyle = FlatStyle.Flat,
                UseVisualStyleBackColor = false,
                BackColor = primary ? Green : Color.White,
                ForeColor = primary ? Color.White : Ink,
                Font = new Font("Malgun Gothic", 9.2f, primary ? FontStyle.Bold : FontStyle.Regular)
            };
            button.FlatAppearance.BorderColor = primary ? Green : Border;
            button.FlatAppearance.BorderSize = 1;
            button.FlatAppearance.MouseOverBackColor = primary ? GreenHover : GreenSoft;
            button.FlatAppearance.MouseDownBackColor = primary ? Color.FromArgb(10, 68, 53) : Color.FromArgb(216, 236, 228);
            return button;
        }

        internal static Panel Card(int x, int y, int width, int height)
        {
            var panel = new Panel
            {
                Bounds = new Rectangle(x, y, width, height),
                BackColor = CardBg
            };
            panel.Paint += delegate(object sender, PaintEventArgs e)
            {
                using (var pen = new Pen(CardBorder, 1f))
                    e.Graphics.DrawRectangle(pen, 0, 0, panel.Width - 1, panel.Height - 1);
            };
            return panel;
        }

        internal static Label Keycap(string text, int x, int y, int width, int height, bool highlight = false)
        {
            var lbl = new Label
            {
                Text = text,
                UseMnemonic = false,
                Bounds = new Rectangle(x, y, width, height),
                BackColor = highlight ? GreenSoft : ChipBg,
                ForeColor = highlight ? Green : Ink,
                TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font("Malgun Gothic", 8.4f, FontStyle.Bold)
            };
            lbl.Paint += delegate(object sender, PaintEventArgs e)
            {
                using (var pen = new Pen(highlight ? Color.FromArgb(164, 214, 198) : CardBorder, 1f))
                    e.Graphics.DrawRectangle(pen, 0, 0, lbl.Width - 1, lbl.Height - 1);
            };
            return lbl;
        }
    }

    internal sealed class StartWindow : Form
    {
        private sealed class QuickStyleItem
        {
            internal readonly OverlayStyleMode Mode;
            internal readonly string Text;
            internal QuickStyleItem(OverlayStyleMode mode, string text) { Mode = mode; Text = text; }
            public override string ToString() { return Text; }
        }

        private readonly Label statusBadge;
        private readonly Label stageBadge;
        private readonly Label captureDetail;
        private readonly Label translateDetail;
        private readonly Label precisionTag;
        private readonly Label precisionDetail;
        private Color precisionTagBorder = Color.FromArgb(172, 202, 244);
        private readonly ToolTip modelToolTip = new ToolTip();
        private readonly Label keyStart;
        private readonly Label keyCapture;
        private readonly Label keyPeek;
        private readonly Label shortcutWarn;
        private readonly ComboBox quickStyleBox;
        private readonly Button quickRefineBtn;
        private readonly CheckBox stage1Check; // v5.3.46 단계 켜고 끄기
        private readonly CheckBox stage2Check;
        private readonly Button presetFastBtn;
        private readonly Button presetCustomBtn;
        private readonly Label opacityValue;
        private readonly TrackBar opacitySlider;
        private readonly Button toggleButton;
        private readonly Button captureButton;
        private readonly Button explainButton;
        private readonly Button refineNowButton;
        private readonly Button updateButton;
        private bool syncingControls;

        internal StartWindow(Action demo, Action settings, Action toggle, Action captureRegion,
            Action explainCode, Action openHistory, Action<int, bool> opacityChanged,
            Action<OverlayStyleMode> styleModeChanged = null,
            Action<bool> dwellRefineToggled = null,
            Action<QuickPreset> presetApplied = null,
            Action refineNow = null,
            Action checkUpdate = null,
            Action<bool, bool> stagesChanged = null)
        {
            Appearance.Style(this, "루미 화면 번역", new Size(520, 478));

            // Clean Header
            Controls.Add(Appearance.Label("루미 화면 번역", 22, 14, 174, 34, 17.5f, Appearance.Ink));
            string version = typeof(Program).Assembly.GetName().Version.ToString(3);
            var verBadge = Appearance.Keycap("v" + version, 198, 20, 64, 22, true);
            Controls.Add(verBadge);

            updateButton = Appearance.Button("업데이트", 322, 16, 84, false, 30);
            updateButton.Font = new Font("Malgun Gothic", 8.6f, FontStyle.Regular);
            updateButton.Click += delegate { if (checkUpdate != null) checkUpdate(); };
            Controls.Add(updateButton);

            var settingsButton = Appearance.Button("환경설정", 414, 16, 84, false, 30);
            settingsButton.Font = new Font("Malgun Gothic", 8.6f, FontStyle.Regular);
            settingsButton.Click += delegate { if (settings != null) settings(); };
            Controls.Add(settingsButton);

            // Card 1: Live Status, Active Models (Capture / Translate / Precision & Effects) & Primary Actions
            Panel statusCard = Appearance.Card(22, 58, 476, 174);
            statusBadge = Appearance.Keycap("○ 대기 중", 14, 12, 186, 24, false);
            statusBadge.TextAlign = ContentAlignment.MiddleLeft;
            statusBadge.Padding = new Padding(8, 0, 0, 0);

            stageBadge = Appearance.Label("", 206, 13, 256, 22, 8.2f, Appearance.Muted);
            stageBadge.TextAlign = ContentAlignment.MiddleRight;

            Panel modelBox = new Panel
            {
                Bounds = new Rectangle(14, 42, 448, 72),
                BackColor = Color.FromArgb(246, 249, 248)
            };
            modelBox.Paint += delegate(object sender, PaintEventArgs e)
            {
                using (var pen = new Pen(Color.FromArgb(224, 232, 229), 1f))
                    e.Graphics.DrawRectangle(pen, 0, 0, modelBox.Width - 1, modelBox.Height - 1);
            };
            // v5.3.45 요약을 단계별로: 1단계(읽기 → 번역) / 2단계(다시 읽기 → 번역) / 표시
            // v5.3.46 줄 앞 체크로 단계를 켜고 끈다: 1단계만 / 둘 다(차례로) / 2단계만(처음부터 정밀)
            stage1Check = new CheckBox { Bounds = new Rectangle(7, 7, 14, 14), Checked = true, Cursor = Cursors.Hand };
            stage2Check = new CheckBox { Bounds = new Rectangle(7, 29, 14, 14), Checked = true, Cursor = Cursors.Hand };
            Label captureTag = Appearance.Keycap("1단계", 26, 5, 44, 18, false);
            captureTag.Font = new Font("Malgun Gothic", 7.6f, FontStyle.Bold);
            captureDetail = Appearance.Label("", 76, 5, 364, 18, 8.3f, Appearance.Ink);
            captureDetail.TextAlign = ContentAlignment.MiddleLeft;
            captureDetail.AutoEllipsis = true;

            Label translateTag = Appearance.Keycap("2단계", 26, 27, 44, 18, true);
            translateTag.Font = new Font("Malgun Gothic", 7.6f, FontStyle.Bold);
            translateDetail = Appearance.Label("", 76, 27, 364, 18, 8.3f, Appearance.Ink);
            translateDetail.TextAlign = ContentAlignment.MiddleLeft;
            translateDetail.AutoEllipsis = true;

            EventHandler stageCheckChanged = delegate(object sender, EventArgs e)
            {
                if (syncingControls) return;
                if (!stage1Check.Checked && !stage2Check.Checked)
                {
                    // 둘 다 끌 수는 없다: 방금 끈 칸을 다시 켠다
                    syncingControls = true;
                    try { ((CheckBox)sender).Checked = true; }
                    finally { syncingControls = false; }
                    return;
                }
                if (stagesChanged != null) stagesChanged(stage1Check.Checked, stage2Check.Checked);
            };
            stage1Check.CheckedChanged += stageCheckChanged;
            stage2Check.CheckedChanged += stageCheckChanged;
            captureTag.Cursor = Cursors.Hand;
            translateTag.Cursor = Cursors.Hand;
            captureTag.Click += delegate { stage1Check.Checked = !stage1Check.Checked; };
            translateTag.Click += delegate { stage2Check.Checked = !stage2Check.Checked; };
            modelToolTip.SetToolTip(stage1Check, StageCheckTip);
            modelToolTip.SetToolTip(stage2Check, StageCheckTip);
            modelToolTip.SetToolTip(captureTag, StageCheckTip);
            modelToolTip.SetToolTip(translateTag, StageCheckTip);

            precisionTag = new Label
            {
                Text = "표시",
                UseMnemonic = false,
                Bounds = new Rectangle(26, 49, 44, 18),
                BackColor = Color.FromArgb(232, 241, 253),
                ForeColor = Color.FromArgb(28, 100, 194),
                TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font("Malgun Gothic", 7.6f, FontStyle.Bold)
            };
            precisionTag.Paint += delegate(object sender, PaintEventArgs e)
            {
                using (var pen = new Pen(precisionTagBorder, 1f))
                    e.Graphics.DrawRectangle(pen, 0, 0, precisionTag.Width - 1, precisionTag.Height - 1);
            };
            precisionDetail = Appearance.Label("", 76, 49, 364, 18, 8.3f, Appearance.Ink);
            precisionDetail.TextAlign = ContentAlignment.MiddleLeft;
            precisionDetail.AutoEllipsis = true;

            modelBox.Controls.AddRange(new Control[]
            {
                stage1Check, stage2Check, captureTag, captureDetail, translateTag, translateDetail, precisionTag, precisionDetail
            });

            toggleButton = Appearance.Button("▶ 번역 켜기", 14, 124, 268, true, 38);
            captureButton = Appearance.Button("영역 캡처", 290, 124, 172, false, 38);
            explainButton = Appearance.Button("코드 설명", 302, 124, 160, false, 38);
            explainButton.Visible = false;

            toggleButton.Click += delegate { if (toggle != null) toggle(); };
            captureButton.Click += delegate { if (captureRegion != null) captureRegion(); };
            explainButton.Click += delegate { if (explainCode != null) explainCode(); };

            statusCard.Controls.AddRange(new Control[]
            {
                statusBadge, stageBadge, modelBox, toggleButton, captureButton, explainButton
            });

            // Card 2: Compact Quick Controls
            Panel quickCard = Appearance.Card(22, 242, 476, 134);

            quickCard.Controls.Add(Appearance.Label("프리셋", 16, 18, 62, 20, 8.8f, Appearance.Muted));
            presetFastBtn = Appearance.Button("⚡ 초고속 로컬", 84, 13, 186, false, 30);
            presetCustomBtn = Appearance.Button("⚙ 사용자 설정", 276, 13, 186, false, 30);
            presetFastBtn.Font = new Font("Malgun Gothic", 8.5f, FontStyle.Bold);
            presetCustomBtn.Font = new Font("Malgun Gothic", 8.5f, FontStyle.Bold);
            presetFastBtn.Click += delegate { if (presetApplied != null) presetApplied(QuickPreset.FastLocal); };
            presetCustomBtn.Click += delegate { if (presetApplied != null) presetApplied(QuickPreset.CustomUser); };

            quickCard.Controls.Add(Appearance.Label("스타일", 16, 58, 62, 20, 8.8f, Appearance.Muted));
            quickStyleBox = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Bounds = new Rectangle(84, 54, 248, 26),
                DropDownWidth = 264
            };
            quickStyleBox.Items.AddRange(new object[]
            {
                new QuickStyleItem(OverlayStyleMode.HarmonizedOriginal, EngineScores.ForStyle(OverlayStyleMode.HarmonizedOriginal).Name),
                new QuickStyleItem(OverlayStyleMode.UnifiedReading, EngineScores.ForStyle(OverlayStyleMode.UnifiedReading).Name),
                new QuickStyleItem(OverlayStyleMode.StrictOriginal, EngineScores.ForStyle(OverlayStyleMode.StrictOriginal).Name)
            });
            quickStyleBox.SelectedIndex = 0;
            // v5.3.33 펼치면 스타일마다 좋은 점·아쉬운 점이 보임
            quickStyleBox.DropDownWidth = 440;
            EngineScores.AttachStyleDrawing(quickStyleBox, o => EngineScores.ForStyle(((QuickStyleItem)o).Mode), modelToolTip);
            quickStyleBox.SelectedIndexChanged += delegate
            {
                if (syncingControls) return;
                var sel = quickStyleBox.SelectedItem as QuickStyleItem;
                if (sel != null && styleModeChanged != null) styleModeChanged(sel.Mode);
            };

            quickRefineBtn = Appearance.Button("AI 정밀: 켜짐", 340, 53, 122, false, 28);
            quickRefineBtn.Font = new Font("Malgun Gothic", 8.4f, FontStyle.Bold);
            quickRefineBtn.Click += delegate
            {
                if (syncingControls || dwellRefineToggled == null) return;
                bool currentlyOn = quickRefineBtn.Tag is bool && (bool)quickRefineBtn.Tag;
                dwellRefineToggled(!currentlyOn);
            };

            quickCard.Controls.Add(Appearance.Label("진하기", 16, 98, 62, 20, 8.8f, Appearance.Muted));
            opacitySlider = new TrackBar
            {
                Minimum = 20,
                Maximum = 100,
                TickStyle = TickStyle.None,
                SmallChange = 5,
                LargeChange = 10,
                Value = 100,
                AutoSize = false,
                Bounds = new Rectangle(80, 93, 326, 28),
                BackColor = Appearance.CardBg
            };
            opacityValue = Appearance.Label("100%", 410, 98, 52, 20, 8.8f, Appearance.Green);
            opacityValue.Font = new Font("Malgun Gothic", 8.8f, FontStyle.Bold);
            opacityValue.TextAlign = ContentAlignment.MiddleRight;

            opacitySlider.Scroll += delegate
            {
                if (syncingControls) return;
                opacityValue.Text = opacitySlider.Value + "%";
                if (opacityChanged != null) opacityChanged(opacitySlider.Value, false);
            };
            opacitySlider.MouseUp += delegate
            {
                if (!syncingControls && opacityChanged != null) opacityChanged(opacitySlider.Value, true);
            };
            opacitySlider.KeyUp += delegate
            {
                if (!syncingControls && opacityChanged != null) opacityChanged(opacitySlider.Value, true);
            };
            // v6.0.4 휠로 바꾼 값도 저장한다. 값은 이 이벤트가 끝난 뒤에 바뀐다
            opacitySlider.MouseWheel += delegate
            {
                BeginInvoke(new Action(delegate { if (opacityChanged != null) opacityChanged(opacitySlider.Value, true); }));
            };

            quickCard.Controls.AddRange(new Control[]
            {
                presetFastBtn, presetCustomBtn, quickStyleBox, quickRefineBtn, opacitySlider, opacityValue
            });

            // Compact 1-Line Shortcut Strip
            Label kLbl1 = Appearance.Label("전체", 24, 391, 30, 18, 8.2f, Appearance.Muted);
            keyStart = Appearance.Keycap("", 56, 388, 108, 22, false);
            keyStart.Font = new Font("Malgun Gothic", 7.9f, FontStyle.Bold);

            Label kLbl2 = Appearance.Label("영역", 178, 391, 30, 18, 8.2f, Appearance.Green);
            keyCapture = Appearance.Keycap("", 210, 388, 108, 22, true);
            keyCapture.Font = new Font("Malgun Gothic", 7.9f, FontStyle.Bold);

            Label kLbl3 = Appearance.Label("원본", 332, 391, 30, 18, 8.2f, Appearance.Muted);
            keyPeek = Appearance.Keycap("", 364, 388, 134, 22, false);
            keyPeek.Font = new Font("Malgun Gothic", 7.9f, FontStyle.Bold);

            shortcutWarn = Appearance.Label("일부 단축키가 다른 앱과 겹쳤습니다. [환경설정 → 단축키]에서 변경해 주세요.",
                24, 389, 474, 20, 8.2f, Appearance.Error);
            shortcutWarn.Visible = false;

            // Clean 2-Button Footer Row
            var historyButton = Appearance.Button("번역 기록 · 오역 수정", 22, 424, 234, false, 36);
            refineNowButton = Appearance.Button("지금 정밀 번역 실행", 264, 424, 234, false, 36);
            refineNowButton.Enabled = false;

            historyButton.Click += delegate { if (openHistory != null) openHistory(); };
            refineNowButton.Click += delegate { if (refineNow != null) refineNow(); };

            Controls.AddRange(new Control[]
            {
                statusCard, quickCard, kLbl1, keyStart, kLbl2, keyCapture, kLbl3, keyPeek, shortcutWarn,
                historyButton, refineNowButton
            });
            updateButton.TabIndex = 999; // v6.1.0 창이 뜨자마자 누른 Space·Enter 가 업데이트를 부르지 않게 맨 뒤로(다 붙인 뒤에 정해야 함)
            Appearance.ApplyDpiScale(this);
        }

        internal void SetUpdateAvailable(string tagName)
        {
            if (string.IsNullOrEmpty(tagName)) return;
            updateButton.Text = "↑ " + tagName;
            updateButton.BackColor = Appearance.GreenSoft;
            updateButton.ForeColor = Appearance.Green;
            updateButton.FlatAppearance.BorderColor = Appearance.Green;
            updateButton.Font = new Font("Malgun Gothic", 8.5f, FontStyle.Bold);
        }

        internal static string FormatOpacityHint(int percent)
        {
            if (percent >= 95) return percent + "% (선명)";
            if (percent >= 65) return percent + "% (약간 흐림)";
            if (percent >= 40) return percent + "% (원본 비침)";
            return percent + "% (아주 흐림)";
        }

        private static string FormatCompactKey(ModifierCombo combo, Keys key)
        {
            if (key == Keys.None) return "사용 안 함";
            string mod;
            switch (combo)
            {
                case ModifierCombo.CtrlShift: mod = "Ctrl+Shift"; break;
                case ModifierCombo.CtrlAlt: mod = "Ctrl+Alt"; break;
                case ModifierCombo.AltShift: mod = "Alt+Shift"; break;
                default: mod = "Ctrl+Win"; break;
            }
            return mod + "+" + key.ToString();
        }

        private static void StylePresetButton(Button btn, bool active)
        {
            btn.BackColor = active ? Appearance.GreenSoft : Color.White;
            btn.ForeColor = active ? Appearance.Green : Appearance.Ink;
            btn.FlatAppearance.BorderColor = active ? Appearance.Green : Appearance.Border;
        }

        // v5.3.46 단계 체크 말풍선
        internal const string StageCheckTip = "체크로 번역 단계를 고름\n" +
            "· 1단계만: 빠른 번역만 띄움\n" +
            "· 1단계 + 2단계: 빠른 번역을 먼저 띄우고, 화면이 멈추면 정밀 번역으로 바꿈\n" +
            "· 2단계만: 1단계 없이 처음부터 정밀하게 읽고 번역 (뜰 때까지 '정밀 번역 중' 표시)\n" +
            "2단계 번역은 가림 상자 배경·글자색·크기·굵기를 원본 글과 둘레 글에 맞춰 그림(정밀 보정)\n" +
            "둘 다 끌 수는 없음";

        internal bool Stage1CheckedForTest { get { return stage1Check.Checked; } }
        internal bool Stage2CheckedForTest { get { return stage2Check.Checked; } }
        // 시험용: 체크 칸을 사람이 누른 것처럼 바꾼다
        internal void SetStageCheckForTest(int stage, bool value)
        {
            (stage == 1 ? stage1Check : stage2Check).Checked = value;
        }

        internal void UpdateStatus(Settings settings, bool running, Rectangle pinnedRegion, bool codeExplainActive,
            string captureModel, bool shortcutsAvailable, string stageSummary = "",
            string translateModel = null, string captureTooltip = null, string translateTooltip = null,
            string precisionEffect = null, string precisionTooltip = null)
        {
            bool regionActive = running && !pinnedRegion.IsEmpty;
            if (regionActive)
            {
                statusBadge.Text = "● 영역 번역 (" + pinnedRegion.Width + "×" + pinnedRegion.Height + ")";
                statusBadge.BackColor = Appearance.GreenSoft;
                statusBadge.ForeColor = Appearance.Green;
            }
            else if (running)
            {
                statusBadge.Text = "● 번역 실행 중";
                statusBadge.BackColor = Appearance.GreenSoft;
                statusBadge.ForeColor = Appearance.Green;
            }
            else
            {
                statusBadge.Text = "○ 대기 중";
                statusBadge.BackColor = Appearance.ChipBg;
                statusBadge.ForeColor = Appearance.Muted;
            }

            stageBadge.Text = stageSummary ?? "";
            stageBadge.ForeColor = (!string.IsNullOrEmpty(stageSummary) && stageSummary.Contains("정밀"))
                ? Appearance.Green
                : Appearance.Muted;
            captureDetail.Text = captureModel ?? "";
            translateDetail.Text = translateModel ?? "";
            if (precisionEffect == null)
            {
                string autoPrec, autoTip;
                OverlayApp.BuildPrecisionEffectSummary(settings, out autoPrec, out autoTip);
                precisionEffect = autoPrec;
                if (string.IsNullOrEmpty(precisionTooltip)) precisionTooltip = autoTip;
            }
            bool precisionActive = settings != null &&
                (settings.DwellRefineMode != DwellRefineEngineMode.Off ||
                 settings.DisplayMode == TranslationDisplayMode.OverviewCardThenRefine);
            precisionTag.BackColor = precisionActive ? Color.FromArgb(232, 241, 253) : Appearance.ChipBg;
            precisionTag.ForeColor = precisionActive ? Color.FromArgb(28, 100, 194) : Appearance.Muted;
            precisionTagBorder = precisionActive ? Color.FromArgb(172, 202, 244) : Appearance.CardBorder;
            precisionTag.Invalidate();
            precisionDetail.Text = precisionEffect ?? "";
            precisionDetail.ForeColor = precisionActive ? Appearance.Ink : Appearance.Muted;
            translateDetail.ForeColor = precisionActive ? Appearance.Ink : Appearance.Muted; // v5.3.45 2단계 줄: 꺼져 있으면 흐리게
            // v5.3.46 단계 체크를 설정 값에 맞춘다. 1단계가 꺼져 있으면 1단계 줄을 흐리게
            if (settings != null)
            {
                bool wasSyncing = syncingControls;
                syncingControls = true;
                try
                {
                    stage1Check.Checked = settings.Stage1Enabled;
                    stage2Check.Checked = settings.Stage2Enabled;
                }
                finally { syncingControls = wasSyncing; }
                captureDetail.ForeColor = settings.Stage1Enabled ? Appearance.Ink : Appearance.Muted;
            }

            modelToolTip.SetToolTip(captureDetail, !string.IsNullOrEmpty(captureTooltip) ? captureTooltip : (captureModel ?? ""));
            modelToolTip.SetToolTip(translateDetail, !string.IsNullOrEmpty(translateTooltip) ? translateTooltip : (translateModel ?? ""));
            string resolvedPrecTip = !string.IsNullOrEmpty(precisionTooltip) ? precisionTooltip : (precisionEffect ?? "");
            modelToolTip.SetToolTip(precisionTag, resolvedPrecTip);
            modelToolTip.SetToolTip(precisionDetail, resolvedPrecTip);

            // Dynamically switch between clean 2-button hero (idle/full) and 3-button hero (region active)
            int actionY = toggleButton.Top;
            int actionH = toggleButton.Height;
            int cardInnerRight = toggleButton.Parent != null ? toggleButton.Parent.ClientSize.Width - toggleButton.Left : 462;
            int gap = Math.Max(6, (int)Math.Round(8 * (actionH / 38.0)));
            int totalW = Math.Max(200, cardInnerRight - toggleButton.Left);
            if (regionActive)
            {
                int w1 = (int)Math.Round((totalW - gap * 2) * 0.34);
                int w2 = (int)Math.Round((totalW - gap * 2) * 0.30);
                int w3 = totalW - gap * 2 - w1 - w2;
                toggleButton.Bounds = new Rectangle(toggleButton.Left, actionY, w1, actionH);
                captureButton.Bounds = new Rectangle(toggleButton.Right + gap, actionY, w2, actionH);
                explainButton.Bounds = new Rectangle(captureButton.Right + gap, actionY, w3, actionH);
                explainButton.Visible = true;
                explainButton.Enabled = true;
            }
            else
            {
                int w1 = (int)Math.Round((totalW - gap) * 0.61);
                int w2 = totalW - gap - w1;
                toggleButton.Bounds = new Rectangle(toggleButton.Left, actionY, w1, actionH);
                captureButton.Bounds = new Rectangle(toggleButton.Right + gap, actionY, w2, actionH);
                explainButton.Visible = false;
                explainButton.Enabled = false;
            }

            if (running)
            {
                toggleButton.Text = "■ 번역 끄기";
                toggleButton.BackColor = Appearance.DangerSoft;
                toggleButton.ForeColor = Appearance.Error;
                toggleButton.FlatAppearance.BorderColor = Color.FromArgb(228, 168, 164);
                toggleButton.FlatAppearance.MouseOverBackColor = Color.FromArgb(248, 222, 218);
            }
            else
            {
                toggleButton.Text = "▶ 번역 켜기";
                toggleButton.BackColor = Appearance.Green;
                toggleButton.ForeColor = Color.White;
                toggleButton.FlatAppearance.BorderColor = Appearance.Green;
                toggleButton.FlatAppearance.MouseOverBackColor = Appearance.GreenHover;
            }

            captureButton.Text = regionActive ? "영역 끄기" : "영역 캡처";
            captureButton.BackColor = regionActive ? Appearance.GreenSoft : Color.White;
            captureButton.ForeColor = regionActive ? Appearance.Green : Appearance.Ink;
            captureButton.FlatAppearance.BorderColor = regionActive ? Appearance.Green : Appearance.Border;

            if (regionActive)
            {
                if (codeExplainActive)
                {
                    explainButton.Text = "코드 설명 끄기";
                    explainButton.BackColor = Appearance.Green;
                    explainButton.ForeColor = Color.White;
                    explainButton.FlatAppearance.BorderColor = Appearance.Green;
                }
                else
                {
                    explainButton.Text = "코드 설명 켜기";
                    explainButton.BackColor = Color.White;
                    explainButton.ForeColor = Appearance.Green;
                    explainButton.FlatAppearance.BorderColor = Appearance.Green;
                }
            }

            refineNowButton.Enabled = running;
            refineNowButton.ForeColor = running ? Appearance.Green : Appearance.Muted;
            refineNowButton.FlatAppearance.BorderColor = running ? Appearance.Green : Appearance.CardBorder;

            keyStart.Text = FormatCompactKey(settings.StartModifiers, settings.StartKey);
            keyCapture.Text = FormatCompactKey(settings.CaptureModifiers, settings.CaptureKey);
            keyPeek.Text = settings.PeekKey == Keys.None
                ? "사용 안 함"
                : FormatCompactKey(settings.PeekModifiers, settings.PeekKey) + " (홀드)";
            shortcutWarn.Visible = !shortcutsAvailable;
            keyStart.Visible = shortcutsAvailable;
            keyCapture.Visible = shortcutsAvailable;
            keyPeek.Visible = shortcutsAvailable;

            syncingControls = true;
            try
            {
                for (int i = 0; i < quickStyleBox.Items.Count; i++)
                {
                    var item = quickStyleBox.Items[i] as QuickStyleItem;
                    if (item != null && item.Mode == settings.StyleMode)
                    {
                        if (quickStyleBox.SelectedIndex != i) quickStyleBox.SelectedIndex = i;
                        break;
                    }
                }

                bool refineOn = settings.DwellRefineMode != DwellRefineEngineMode.Off;
                quickRefineBtn.Tag = refineOn;
                quickRefineBtn.Text = refineOn ? "AI 정밀: 켜짐" : "AI 정밀: 꺼짐";
                quickRefineBtn.BackColor = refineOn ? Appearance.GreenSoft : Appearance.ChipBg;
                quickRefineBtn.ForeColor = refineOn ? Appearance.Green : Appearance.Muted;
                quickRefineBtn.FlatAppearance.BorderColor = refineOn ? Appearance.Green : Appearance.Border;

                bool isFast = settings.ActivePreset == QuickPreset.FastLocal;
                StylePresetButton(presetFastBtn, isFast);
                StylePresetButton(presetCustomBtn, !isFast);

                int clamped = settings.OverlayOpacity < 20 ? 20 : (settings.OverlayOpacity > 100 ? 100 : settings.OverlayOpacity);
                if (opacitySlider.Value != clamped) opacitySlider.Value = clamped;
                opacityValue.Text = clamped + "%";
            }
            finally { syncingControls = false; }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) modelToolTip.Dispose();
            base.Dispose(disposing);
        }
    }

    internal sealed class SettingsWindow : Form
    {
        // v5.3.45 단계별 탭 이름과 안내 글(자체 점검에서도 씀)
        internal const string Stage1TabTitle = "1단계 · 빠르게";
        internal const string Stage2TabTitle = "2단계 · 정밀";
        internal const string CommonTabTitle = "공통";
        internal const string DictSharedNote = "사전·용어집·번역 캐시는 1단계와 2단계에 똑같이 적용됩니다.";
        internal const string Stage2OcrTip = "화면이 멈춘 뒤 2단계가 화면을 다시 읽을 때 쓸 글자 읽기 엔진.\n" +
            "'1단계와 같음'이면 1단계에서 고른 엔진으로 읽음. 다른 엔진을 고르면 멈출 때마다 그 엔진으로 화면을 통째로 다시 읽음.\n" +
            "기본 내장: 내장 엔진이 읽고 PP-OCR 과 맞춰 봄(정밀 읽기 켬). 일본어·중국어·한국어 브라우저 화면에 알맞음.\n" +
            "PP-OCRv4: 혼자 읽음. 영어 화면에서 더 빠르고 정확함. 영어가 아닌 줄은 읽지 못해 빠짐.\n" +
            "2026-12-03 실측(65화면, 내장 그래픽 PC 1대) 기본 내장 · PP-OCRv4 차례: 읽는 시간 평균 1.21초 · 0.90초, " +
            "영어 58화면 틀린 글자 1,958자 · 1,446자, 브라우저에 물은 뒤 전체 틀린 글자 167자 · 239자(영어 화면 151자 · 143자).";
        // v6.0.1 'UI Automation 함께 사용' 풍선 설명: v6.0.0 자리로 묻기는 이 설정을 켰을 때만 돈다는 것을 알린다
        // v6.1.0 외부 AI 를 고르면 보이는 주의 글(두 줄 안)
        internal const string GeminiNotice = "무료 키로 보낸 글은 Google 이 쓰고 사람이 볼 수 있습니다. 개인·기밀 화면에는 쓰지 마세요. 18세 이상 · 유럽은 유료 키만";
        internal const string DeepLNotice = "무료 키(:fx)로 보낸 글은 DeepL 이 보관할 수 있습니다. 개인정보가 있는 화면에는 쓰지 마세요.";
        internal const string UiaTip = "버튼·메뉴·링크의 글자를 프로그램에서 직접 받아 정확도를 높임.\n" +
            "크로미움 계열 창(엣지·크롬 등)에서는 화면을 읽은 뒤, 읽은 줄의 자리마다 그 자리의 진짜 글을 물어 바꿈(자리로 묻기).\n" +
            "2026-12 실측(엣지, 실제 웹 화면 65개): 글자 인식율 초고속 읽기만 92.14% → 묻기 뒤 99.82%.\n" +
            "끄면 자리로 묻기도 하지 않음.";
        // 자체 점검용: 설정 창의 탭 이름들
        internal string[] TabTitlesForTest()
        {
            foreach (Control c in Controls)
            {
                var tc = c as TabControl;
                if (tc == null) continue;
                var names = new string[tc.TabPages.Count];
                for (int i = 0; i < names.Length; i++) names[i] = tc.TabPages[i].Text;
                return names;
            }
            return new string[0];
        }

        private sealed class ComboItem<T>
        {
            internal readonly T Value;
            internal readonly string Text;

            internal ComboItem(T value, string text) { Value = value; Text = text; }
            public override string ToString() { return Text; }
        }

        internal SettingsWindow(Settings current, int cacheCount, int dictCount, Func<Settings, string> save,
            Action openUserDict, Action openHistory, Action clearCache, Action<int> previewOpacity,
            Action<UpdateReleaseInfo, string, Action<string>, Action<string>> startUpdate = null)
        {
            Appearance.Style(this, "루미 환경설정", new Size(560, 654));
            ShowInTaskbar = false;
            MinimizeBox = false;
            float activeUiScale = 1.0f;
            Func<int, int> sc = delegate(int px) { return (int)Math.Round(px * Appearance.CurrentScale(this, activeUiScale)); };

            int originalOpacity = current.OverlayOpacity;
            Settings lastSaved = current; // 마지막으로 저장한 값(업데이트 직전에 저장소·토큰만 더해 저장할 때 씀)

            Controls.Add(Appearance.Label("환경설정", 22, 12, 150, 32, 17.5f, Appearance.Ink));
            string version = typeof(Program).Assembly.GetName().Version.ToString(3);
            var versionLabel = Appearance.Keycap("v" + version, 470, 17, 68, 22, true);
            Controls.Add(versionLabel);

            // Clean 2-preset strip above tabs: Fast Local vs Custom User profile
            Controls.Add(Appearance.Label("프리셋", 22, 54, 58, 22, 8.8f, Appearance.Muted));
            var setFastBtn = Appearance.Button("⚡ 초고속 로컬", 84, 50, 224, false, 28);
            var setCustomBtn = Appearance.Button("⚙ 사용자 설정", 316, 50, 222, false, 28);
            setFastBtn.Font = new Font("Malgun Gothic", 8.5f, FontStyle.Bold);
            setCustomBtn.Font = new Font("Malgun Gothic", 8.5f, FontStyle.Bold);
            Controls.AddRange(new Control[] { setFastBtn, setCustomBtn });

            QuickPreset selectedPreset = current.ActivePreset;
            bool syncingPresetControls = false;
            Settings customSnapshot = current.Clone();
            if (!customSnapshot.HasCustomPreset && current.ActivePreset != QuickPreset.FastLocal)
                customSnapshot.CaptureCustomPresetSnapshot();

            Action refreshPresetButtons = delegate
            {
                bool isFast = selectedPreset == QuickPreset.FastLocal;
                setFastBtn.BackColor = isFast ? Appearance.GreenSoft : Color.White;
                setFastBtn.ForeColor = isFast ? Appearance.Green : Appearance.Ink;
                setFastBtn.FlatAppearance.BorderColor = isFast ? Appearance.Green : Appearance.Border;
                setCustomBtn.BackColor = !isFast ? Appearance.GreenSoft : Color.White;
                setCustomBtn.ForeColor = !isFast ? Appearance.Green : Appearance.Ink;
                setCustomBtn.FlatAppearance.BorderColor = !isFast ? Appearance.Green : Appearance.Border;
            };
            refreshPresetButtons();

            var tabs = new TabControl
            {
                Bounds = new Rectangle(20, 86, 520, 458),
                DrawMode = TabDrawMode.OwnerDrawFixed,
                SizeMode = TabSizeMode.Normal,
                ItemSize = new Size(0, 32),
                Padding = new Point(12, 5)
            };
            // v5.3.45 탭을 단계별로 묶는다: 1단계(글자 읽기·번역) / 2단계(다시 읽기·정밀 번역) / 공통(화면·사전)
            var tabStage1 = new TabPage(Stage1TabTitle) { BackColor = Appearance.Paper };
            var tabStage2 = new TabPage(Stage2TabTitle) { BackColor = Appearance.Paper };
            var tabCommon = new TabPage(CommonTabTitle) { BackColor = Appearance.Paper };
            var tabShortcuts = new TabPage("단축키 · 제외") { BackColor = Appearance.Paper };
            var tabUpdate = new TabPage("앱 · 업데이트") { BackColor = Appearance.Paper };
            tabs.TabPages.AddRange(new[] { tabStage1, tabStage2, tabCommon, tabShortcuts, tabUpdate });

            Color[] tabAccentBg =
            {
                Color.FromArgb(15, 118, 92),   // 1단계 · 빠르게 (Emerald)
                Color.FromArgb(28, 100, 194),  // 2단계 · 정밀 (Royal Blue)
                Color.FromArgb(100, 66, 194),  // 공통 (Indigo)
                Color.FromArgb(192, 112, 20),  // 단축키 · 제외 (Amber)
                Color.FromArgb(14, 134, 138)   // 앱 · 업데이트 (Teal)
            };
            Color[] tabSoftBg =
            {
                Color.FromArgb(230, 245, 240),
                Color.FromArgb(232, 241, 253),
                Color.FromArgb(241, 236, 253),
                Color.FromArgb(253, 244, 229),
                Color.FromArgb(229, 247, 248)
            };
            tabs.DrawItem += delegate(object sender, DrawItemEventArgs e)
            {
                int idx = e.Index;
                if (idx < 0 || idx >= tabs.TabPages.Count) return;
                bool isSelected = (e.State & DrawItemState.Selected) == DrawItemState.Selected;
                Color accent = idx < tabAccentBg.Length ? tabAccentBg[idx] : Appearance.Green;
                Color soft = idx < tabSoftBg.Length ? tabSoftBg[idx] : Appearance.ChipBg;
                Rectangle rect = e.Bounds;

                using (var bgBrush = new SolidBrush(isSelected ? accent : soft))
                    e.Graphics.FillRectangle(bgBrush, rect);

                if (!isSelected)
                {
                    int barH = Math.Max(3, (int)Math.Round(3 * Appearance.CurrentScale(this, activeUiScale)));
                    using (var barBrush = new SolidBrush(accent))
                        e.Graphics.FillRectangle(barBrush, rect.X, rect.Y, rect.Width, barH);
                    using (var borderPen = new Pen(Appearance.CardBorder, 1f))
                        e.Graphics.DrawRectangle(borderPen, rect.X, rect.Y, rect.Width - 1, rect.Height - 1);
                }

                string title = tabs.TabPages[idx].Text;
                Font baseFont = tabs.Font ?? Font;
                using (var drawFont = new Font(baseFont.FontFamily, baseFont.Size, FontStyle.Bold, baseFont.Unit))
                {
                    TextFormatFlags flags = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                        TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
                    Rectangle textRect = isSelected ? rect : new Rectangle(rect.X, rect.Y + 2, rect.Width, rect.Height - 2);
                    TextRenderer.DrawText(e.Graphics, title, drawFont, textRect, isSelected ? Color.White : accent, flags);
                }
            };

            Func<string, int, int, int, Label> sectionTitle = delegate(string text, int sx, int syPos, int sw)
            {
                var lbl = Appearance.Label(text, sx, syPos, sw, 20, 8.9f, Appearance.Ink);
                lbl.Font = new Font("Malgun Gothic", 8.9f, FontStyle.Bold);
                return lbl;
            };

            // === 1단계 · 빠르게 탭: 글자 읽기 카드(여기) + 번역 카드 + 엔진 세부 설정 카드(아래에서 만듦) ===
            string appEngineDir = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "engine");

            Panel ocrCard = Appearance.Card(10, 10, 492, 128);
            ocrCard.Controls.Add(sectionTitle("1단계 글자 읽기 (화면 캡처 · OCR)", 14, 10, 320));
            // v5.3.46 단계 켜고 끄기 (시작 화면의 체크와 같은 값)
            var stage1UseCheck = Check("1단계 사용", 386, 5, 96, current.Stage1Enabled);
            var stage2UseCheck = Check("2단계 사용", 386, 5, 96, current.DwellRefineMode != DwellRefineEngineMode.Off);
            ocrCard.Controls.Add(stage1UseCheck);
            DwellRefineEngineMode lastRefineChoice = current.DwellRefineMode != DwellRefineEngineMode.Off
                ? current.DwellRefineMode : current.LastDwellRefineMode;
            bool syncingStageChecks = false;
            // v5.3.33 점수 말풍선(실측 숫자)
            var scoreTip = new ToolTip { AutoPopDelay = 20000, InitialDelay = 300, ReshowDelay = 100 };
            scoreTip.SetToolTip(stage1UseCheck, StartWindow.StageCheckTip);
            scoreTip.SetToolTip(stage2UseCheck, StartWindow.StageCheckTip);
            var ocrModeBox = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Bounds = new Rectangle(14, 34, 464, 26), DropDownWidth = 464 };
            var ocrItems = new[]
            {
                new ComboItem<OcrEngineMode>(OcrEngineMode.TesseractBuiltIn, "기본 내장 (Tesseract 5 · CPU)"),
                new ComboItem<OcrEngineMode>(OcrEngineMode.PaddleXLocal, "PP-OCRv4 딥러닝 (DirectML GPU)")
            };
            foreach (var item in ocrItems)
            {
                ocrModeBox.Items.Add(item);
                if (item.Value == current.OcrMode) ocrModeBox.SelectedItem = item;
            }
            if (ocrModeBox.SelectedIndex < 0) ocrModeBox.SelectedIndex = 0;
            EngineScores.AttachScoreDrawing(ocrModeBox, o => EngineScores.ForOcr(((ComboItem<OcrEngineMode>)o).Value), scoreTip);

            var testPaddleBtn = Appearance.Button("연결 테스트", 14, 66, 94, false, 28);
            var installPaddleBtn = Appearance.Button("설치", 114, 66, 78, false, 28);
            installPaddleBtn.ForeColor = Appearance.Green;
            installPaddleBtn.FlatAppearance.BorderColor = Appearance.Green;
            var ocrStatusLabel = Appearance.Label("", 200, 65, 278, 30, 8.1f, Appearance.Muted);
            ocrStatusLabel.TextAlign = ContentAlignment.MiddleLeft;
            ocrStatusLabel.AutoEllipsis = true;

            var useUia = Check("UI Automation 함께 사용", 14, 98, 186, current.UseUiAutomation);
            scoreTip.SetToolTip(useUia, UiaTip);
            var skipCode = Check("프로그래밍 코드 및 한글 오인식 건너뛰기", 204, 98, 274, current.SkipCodeAndKorean);
            // v5.3.40 정밀 읽기(두 엔진을 함께 돌려 맞춰 보고 다르게 읽은 낱말만 다시 읽기). v5.3.45 '2단계 · 정밀' 탭의 다시 읽기 카드에 놓는다
            var preciseReadCheck = Check("정밀 읽기 (두 엔진 대조)", 14, 88, 230, current.PreciseRead);
            scoreTip.SetToolTip(preciseReadCheck, PreciseReader.SettingTip);

            Action<bool> refreshOcrUi = delegate(bool forceProbe)
            {
                OcrEngineMode selectedOcr = ((ComboItem<OcrEngineMode>)ocrModeBox.SelectedItem).Value;
                bool isPaddle = selectedOcr == OcrEngineMode.PaddleXLocal;
                testPaddleBtn.Visible = isPaddle;
                installPaddleBtn.Visible = isPaddle;
                ocrStatusLabel.Bounds = isPaddle
                    ? new Rectangle(sc(200), sc(65), sc(278), sc(30))
                    : new Rectangle(sc(14), sc(66), sc(464), sc(26));
                if (!isPaddle)
                {
                    ocrStatusLabel.ForeColor = Appearance.Muted;
                    // v6.0.1: 줄에는 짧은 글만 보이고(칸 너비에 다 들어가게), 전체 측정값은 풍선 설명에 둔다
                    ocrStatusLabel.Text = EngineScores.TesseractStatusLine;
                    scoreTip.SetToolTip(ocrStatusLabel, EngineScores.ForOcr(OcrEngineMode.TesseractBuiltIn).Detail);
                }
                else
                {
                    ocrStatusLabel.ForeColor = Appearance.Muted;
                    ocrStatusLabel.Text = "로컬 딥러닝 OCR 상태 확인 중...";
                    // v6.0.1: PP-OCR 을 골랐을 때는 그 줄의 풍선 설명도 PP-OCR 측정값으로 바꾼다(전에는 내장 엔진 글이 남아 있었음)
                    scoreTip.SetToolTip(ocrStatusLabel, EngineScores.ForOcr(OcrEngineMode.PaddleXLocal).Detail);
                    Task.Run(delegate
                    {
                        string statusMsg;
                        bool ready = PaddleOcrWorker.ProbeAvailability(appEngineDir, forceProbe, out statusMsg);
                        try
                        {
                            BeginInvoke(new Action(delegate
                            {
                                if (((ComboItem<OcrEngineMode>)ocrModeBox.SelectedItem).Value != OcrEngineMode.PaddleXLocal)
                                    return;
                                ocrStatusLabel.ForeColor = ready ? Appearance.Green : Appearance.Muted;
                                ocrStatusLabel.Text = statusMsg;
                                installPaddleBtn.Text = ready ? "재설치" : "설치";
                                installPaddleBtn.ForeColor = ready ? Appearance.Muted : Appearance.Green;
                                installPaddleBtn.FlatAppearance.BorderColor = ready ? Appearance.Border : Appearance.Green;
                            }));
                        }
                        catch { }
                    });
                }
            };

            ocrModeBox.SelectedIndexChanged += delegate { refreshOcrUi(false); };
            testPaddleBtn.Click += delegate
            {
                testPaddleBtn.Enabled = false;
                ocrStatusLabel.ForeColor = Appearance.Muted;
                ocrStatusLabel.Text = "로컬 OCR 샘플 인식 테스트 중...";
                Task.Run(delegate
                {
                    bool ok;
                    string resultMsg = PaddleOcrWorker.TestConnection(appEngineDir, out ok);
                    try
                    {
                        BeginInvoke(new Action(delegate
                        {
                            testPaddleBtn.Enabled = true;
                            ocrStatusLabel.ForeColor = ok ? Appearance.Green : Appearance.Error;
                            ocrStatusLabel.Text = resultMsg.Replace("\n", " · ");
                            if (ok)
                            {
                                installPaddleBtn.Text = "재설치";
                                installPaddleBtn.ForeColor = Appearance.Muted;
                                installPaddleBtn.FlatAppearance.BorderColor = Appearance.Border;
                            }
                        }));
                    }
                    catch { }
                });
            };
            installPaddleBtn.Click += delegate
            {
                ocrStatusLabel.ForeColor = Appearance.Green;
                ocrStatusLabel.Text = PaddleOcrWorker.LaunchInstaller(appEngineDir);
            };
            ocrCard.Controls.AddRange(new Control[] { ocrModeBox, testPaddleBtn, installPaddleBtn, ocrStatusLabel, useUia, skipCode });

            // 공통 탭: 화면 표시
            Panel viewCard = Appearance.Card(10, 10, 492, 92);
            viewCard.Controls.Add(sectionTitle("화면 표시", 14, 10, 140));
            viewCard.Controls.Add(Appearance.Label("오버레이 스타일", 14, 37, 106, 20, 8.8f, Appearance.Muted));
            var styleModeBox = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Bounds = new Rectangle(124, 33, 354, 26), DropDownWidth = 354 };
            var styleModeItems = new[]
            {
                new ComboItem<OverlayStyleMode>(OverlayStyleMode.HarmonizedOriginal, EngineScores.ForStyle(OverlayStyleMode.HarmonizedOriginal).Name),
                new ComboItem<OverlayStyleMode>(OverlayStyleMode.UnifiedReading, EngineScores.ForStyle(OverlayStyleMode.UnifiedReading).Name),
                new ComboItem<OverlayStyleMode>(OverlayStyleMode.StrictOriginal, EngineScores.ForStyle(OverlayStyleMode.StrictOriginal).Name)
            };
            foreach (var item in styleModeItems)
            {
                styleModeBox.Items.Add(item);
                if (item.Value == current.StyleMode) styleModeBox.SelectedItem = item;
            }
            if (styleModeBox.SelectedIndex < 0) styleModeBox.SelectedIndex = 0;
            styleModeBox.DropDownWidth = 470;
            EngineScores.AttachStyleDrawing(styleModeBox, o => EngineScores.ForStyle(((ComboItem<OverlayStyleMode>)o).Value), scoreTip);

            int initialOpacity = current.OverlayOpacity < 20 ? 20 : (current.OverlayOpacity > 100 ? 100 : current.OverlayOpacity);
            viewCard.Controls.Add(Appearance.Label("글자 진하기", 14, 65, 106, 20, 8.8f, Appearance.Muted));
            var opacitySlider = new TrackBar
            {
                Minimum = 20,
                Maximum = 100,
                TickStyle = TickStyle.None,
                SmallChange = 5,
                LargeChange = 10,
                Value = initialOpacity,
                AutoSize = false,
                Bounds = new Rectangle(120, 60, 294, 26),
                BackColor = Appearance.CardBg
            };
            var opacityLabel = Appearance.Label(initialOpacity + "%", 418, 65, 60, 20, 8.8f, Appearance.Green);
            opacityLabel.Font = new Font("Malgun Gothic", 8.8f, FontStyle.Bold);
            opacityLabel.TextAlign = ContentAlignment.MiddleRight;
            opacitySlider.Scroll += delegate
            {
                opacityLabel.Text = opacitySlider.Value + "%";
                if (previewOpacity != null) previewOpacity(opacitySlider.Value);
            };
            viewCard.Controls.AddRange(new Control[] { styleModeBox, opacitySlider, opacityLabel });

            // 앱 · 업데이트 탭: 앱 동작
            Panel appCard = Appearance.Card(10, 10, 492, 92);
            appCard.Controls.Add(sectionTitle("앱 동작 · 세부 수치", 14, 10, 200));
            var autoStart = Check("Windows 시작 시 자동 실행", 14, 32, 224, current.AutoStart);
            var startMin = Check("트레이로 최소화 시작", 246, 32, 232, current.StartMinimized);
            appCard.Controls.Add(Appearance.Label("스캔 간격(ms)", 14, 63, 94, 20, 8.6f, Appearance.Muted));
            var interval = Number(112, 60, 80, 2000, 30, current.Interval);
            interval.Width = 94;
            appCard.Controls.Add(Appearance.Label("최대 글자(px)", 246, 63, 94, 20, 8.6f, Appearance.Muted));
            var font = Number(344, 60, 12, 72, 1, current.MaxFont);
            font.Width = 94;
            appCard.Controls.AddRange(new Control[] { autoStart, startMin, interval, font });

            // === 2단계 · 정밀 탭 (v5.3.45): 다시 읽기 카드 + 정밀 번역 카드 ===
            Panel stage2ReadCard = Appearance.Card(10, 10, 492, 162);
            stage2ReadCard.Controls.Add(sectionTitle("2단계 글자 읽기 (멈춘 뒤 다시 읽기)", 14, 10, 320));
            stage2ReadCard.Controls.Add(stage2UseCheck);
            stage2ReadCard.Controls.Add(Appearance.Label("글자 읽기 엔진", 14, 34, 110, 18, 8.6f, Appearance.Muted));
            var stage2OcrHint = Appearance.Label("", 130, 34, 348, 18, 8.1f, Appearance.Muted);
            stage2OcrHint.TextAlign = ContentAlignment.MiddleRight;
            stage2OcrHint.AutoEllipsis = true;
            // v5.3.45 2단계 글자 읽기 엔진 고르기(기본 = 1단계와 같음)
            var stage2OcrBox = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Bounds = new Rectangle(14, 54, 464, 26), DropDownWidth = 464 };
            var stage2OcrItems = new[]
            {
                new ComboItem<Stage2OcrChoice>(Stage2OcrChoice.SameAsStage1, "1단계와 같음 (기본)"),
                new ComboItem<Stage2OcrChoice>(Stage2OcrChoice.TesseractBuiltIn, "기본 내장 (Tesseract 5 · CPU)"),
                new ComboItem<Stage2OcrChoice>(Stage2OcrChoice.PaddleXLocal, "PP-OCRv4 딥러닝 (DirectML GPU)")
            };
            foreach (var item in stage2OcrItems)
            {
                stage2OcrBox.Items.Add(item);
                if (item.Value == current.Stage2OcrMode) stage2OcrBox.SelectedItem = item;
            }
            if (stage2OcrBox.SelectedIndex < 0) stage2OcrBox.SelectedIndex = 0;
            scoreTip.SetToolTip(stage2OcrBox, Stage2OcrTip);
            Action refreshStage2OcrUi = delegate
            {
                Stage2OcrChoice pick = ((ComboItem<Stage2OcrChoice>)stage2OcrBox.SelectedItem).Value;
                stage2OcrHint.ForeColor = Appearance.Muted;
                if (pick == Stage2OcrChoice.SameAsStage1) { stage2OcrHint.Text = "1단계에서 고른 엔진으로 읽음"; return; }
                if (pick == Stage2OcrChoice.TesseractBuiltIn) { stage2OcrHint.Text = "내장 엔진 · 일본어·중국어 브라우저 화면에 알맞음"; return; }
                stage2OcrHint.Text = "PP-OCR 상태 확인 중...";
                Task.Run(delegate
                {
                    string statusMsg;
                    bool ready = PaddleOcrWorker.ProbeAvailability(appEngineDir, false, out statusMsg);
                    try
                    {
                        BeginInvoke(new Action(delegate
                        {
                            if (((ComboItem<Stage2OcrChoice>)stage2OcrBox.SelectedItem).Value != Stage2OcrChoice.PaddleXLocal) return;
                            stage2OcrHint.ForeColor = ready ? Appearance.Green : Appearance.Error;
                            stage2OcrHint.Text = ready ? "PP-OCR · 영어 화면에서 더 빠르고 정확함" : "PP-OCR 설치 필요 ('" + Stage1TabTitle + "' 탭에서 설치)";
                        }));
                    }
                    catch { }
                });
            };
            stage2OcrBox.SelectedIndexChanged += delegate { refreshStage2OcrUi(); };
            var stage2ReadNote = Appearance.Label("초고속 1단계를 끄면 정밀 읽기·다시 읽기는 1단계 글자 읽기에 함께 적용됩니다.", 14, 138, 464, 18, 8.1f, Appearance.Muted);
            stage2ReadNote.AutoEllipsis = true;

            Panel refineCard = Appearance.Card(10, 180, 492, 146);
            refineCard.Controls.Add(sectionTitle("2단계 정밀 번역", 14, 10, 200));
            // 1단계 표시 방식은 '1단계 · 빠르게' 탭의 번역 카드에 놓는다
            var displayModeBox = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Bounds = new Rectangle(90, 65, 262, 26), DropDownWidth = 300 };
            var displayModeItems = new[]
            {
                new ComboItem<TranslationDisplayMode>(TranslationDisplayMode.SinglePassFast, "빠른 전체 표시 (추천)"),
                new ComboItem<TranslationDisplayMode>(TranslationDisplayMode.OverviewCardThenRefine, "개략 요약 카드 먼저"),
                new ComboItem<TranslationDisplayMode>(TranslationDisplayMode.ProgressiveStreaming, "실시간 점진 표시")
            };
            foreach (var item in displayModeItems)
            {
                displayModeBox.Items.Add(item);
                if (item.Value == current.DisplayMode) displayModeBox.SelectedItem = item;
            }
            if (displayModeBox.SelectedIndex < 0) displayModeBox.SelectedIndex = 0;

            refineCard.Controls.Add(Appearance.Label("정밀 번역 엔진", 14, 34, 200, 18, 8.6f, Appearance.Muted));
            var refineModeBox = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Bounds = new Rectangle(14, 54, 464, 26), DropDownWidth = 464 };
            var refineModeItems = new[]
            {
                new ComboItem<DwellRefineEngineMode>(DwellRefineEngineMode.AutoBest, "자동 선택 (AI 연결 시 AI / 없으면 PC 안 정밀)"),
                new ComboItem<DwellRefineEngineMode>(DwellRefineEngineMode.GeminiApi, "Gemini API 정밀 번역"),
                new ComboItem<DwellRefineEngineMode>(DwellRefineEngineMode.ClaudeApi, "Claude API 정밀 번역"),
                new ComboItem<DwellRefineEngineMode>(DwellRefineEngineMode.DeepLApi, "DeepL API 정밀 번역"),
                new ComboItem<DwellRefineEngineMode>(DwellRefineEngineMode.OllamaLocal, "로컬 AI (Ollama / LM Studio)"),
                new ComboItem<DwellRefineEngineMode>(DwellRefineEngineMode.OfflineHighQuality, "PC 안 정밀 (Bergamot 고품질)"),
                new ComboItem<DwellRefineEngineMode>(DwellRefineEngineMode.Off, "사용 안 함 (1단계만 사용)")
            };
            foreach (var item in refineModeItems)
            {
                refineModeBox.Items.Add(item);
                if (item.Value == current.DwellRefineMode) refineModeBox.SelectedItem = item;
            }
            if (refineModeBox.SelectedIndex < 0) refineModeBox.SelectedIndex = 0;
            EngineScores.AttachScoreDrawing(refineModeBox, o => EngineScores.ForRefine(((ComboItem<DwellRefineEngineMode>)o).Value), scoreTip);

            refineCard.Controls.Add(Appearance.Label("정지 후 전환 대기 (ms)", 14, 91, 148, 20, 8.8f, Appearance.Muted));
            var dwellDelayNum = Number(166, 88, 400, 8000, 100, current.DwellRefineDelayMs);
            dwellDelayNum.Width = 104;
            var dwellDelaySecLbl = Appearance.Label("", 278, 91, 76, 20, 8.8f, Appearance.Green);
            // v5.3.44 초고속 1단계: 새 화면은 개략 번역을 먼저 띄우고, 멈춘 뒤 2단계가 다시 읽어 정밀하게 바꾼다
            var ultraFastCheck = Check("초고속 1단계", 360, 65, 118, current.UltraFastStage1);
            scoreTip.SetToolTip(ultraFastCheck, LocalTranslator.UltraFastTip);
            var flowSummaryLabel = Appearance.Label("", 14, 119, 464, 18, 8.1f, Appearance.Green);
            flowSummaryLabel.AutoEllipsis = true;

            Action refreshDisplayUi = delegate
            {
                TranslationDisplayMode dm = ((ComboItem<TranslationDisplayMode>)displayModeBox.SelectedItem).Value;
                DwellRefineEngineMode rm = ((ComboItem<DwellRefineEngineMode>)refineModeBox.SelectedItem).Value;
                double sec = (double)dwellDelayNum.Value / 1000.0;
                dwellDelaySecLbl.Text = "= " + sec.ToString("0.0") + "초";
                bool refineActive = rm != DwellRefineEngineMode.Off || dm == TranslationDisplayMode.OverviewCardThenRefine;
                // v5.3.46 2단계만: 1단계를 건너뛰고 처음부터 정밀하게 번역(기다리는 시간 없음)
                bool stage1On = stage1UseCheck.Checked;
                bool stage2OnlyUi = !stage1On && rm != DwellRefineEngineMode.Off;
                dwellDelayNum.Enabled = refineActive && !stage2OnlyUi;
                stage2OcrBox.Enabled = refineActive;
                displayModeBox.Enabled = stage1On;
                // 초고속 1단계는 1단계가 켜져 있고 '빠른 전체 표시'일 때 돈다 (v5.3.46 2단계가 꺼져 있어도 됨)
                bool ultraPossible = stage1On && dm == TranslationDisplayMode.SinglePassFast;
                ultraFastCheck.Enabled = ultraPossible;
                bool ultraOn = ultraPossible && ultraFastCheck.Checked;
                string stage2Text = rm == DwellRefineEngineMode.Off
                    ? (dm == TranslationDisplayMode.OverviewCardThenRefine ? "일반 엔진" : "꺼짐")
                    : ((ComboItem<DwellRefineEngineMode>)refineModeBox.SelectedItem).Text.Split('(')[0].Trim();
                flowSummaryLabel.Text = stage2OnlyUi
                    ? string.Format("흐름: 2단계만 · 새 화면을 처음부터 정밀하게 읽고 [{0}] 번역", stage2Text)
                    : refineActive
                        ? string.Format(ultraOn
                            ? "흐름: 1단계 개략 번역(초고속) → 정지 {0:0.0}초 후 다시 읽어 [{1}] 정밀 교체"
                            : "흐름: 1단계 즉시 표시 → 정지 {0:0.0}초 후 [{1}] 화면 최적화 교체", sec, stage2Text)
                        : (ultraOn
                            ? "흐름: 1단계만 · 개략 번역(초고속)만 표시 (작은 글자·숫자가 틀릴 수 있음)"
                            : "흐름: 1단계 단독 표시 (2단계 정밀 교체 꺼짐)");
            };
            // v5.3.46 단계 체크 ↔ 정밀 번역 엔진 칸 맞물리기. 둘 다 끌 수는 없다.
            Action<DwellRefineEngineMode> pickRefineMode = delegate(DwellRefineEngineMode mode)
            {
                for (int i = 0; i < refineModeBox.Items.Count; i++)
                {
                    if (((ComboItem<DwellRefineEngineMode>)refineModeBox.Items[i]).Value == mode)
                    {
                        refineModeBox.SelectedIndex = i;
                        return;
                    }
                }
            };
            refineModeBox.SelectedIndexChanged += delegate
            {
                DwellRefineEngineMode picked = ((ComboItem<DwellRefineEngineMode>)refineModeBox.SelectedItem).Value;
                if (picked != DwellRefineEngineMode.Off) lastRefineChoice = picked;
                if (syncingStageChecks) return;
                syncingStageChecks = true;
                try
                {
                    stage2UseCheck.Checked = picked != DwellRefineEngineMode.Off;
                    if (picked == DwellRefineEngineMode.Off && !stage1UseCheck.Checked) stage1UseCheck.Checked = true;
                }
                finally { syncingStageChecks = false; }
            };
            stage2UseCheck.CheckedChanged += delegate
            {
                if (syncingStageChecks) return;
                syncingStageChecks = true;
                try
                {
                    if (stage2UseCheck.Checked)
                    {
                        pickRefineMode(lastRefineChoice == DwellRefineEngineMode.Off ? DwellRefineEngineMode.AutoBest : lastRefineChoice);
                    }
                    else
                    {
                        pickRefineMode(DwellRefineEngineMode.Off);
                        if (!stage1UseCheck.Checked) stage1UseCheck.Checked = true;
                    }
                }
                finally { syncingStageChecks = false; }
                refreshDisplayUi();
            };
            stage1UseCheck.CheckedChanged += delegate
            {
                if (!syncingStageChecks && !stage1UseCheck.Checked && !stage2UseCheck.Checked)
                {
                    syncingStageChecks = true;
                    try { stage1UseCheck.Checked = true; }
                    finally { syncingStageChecks = false; }
                }
                refreshDisplayUi();
            };
            displayModeBox.SelectedIndexChanged += delegate { refreshDisplayUi(); };
            refineModeBox.SelectedIndexChanged += delegate { refreshDisplayUi(); };
            dwellDelayNum.ValueChanged += delegate { refreshDisplayUi(); };
            ultraFastCheck.CheckedChanged += delegate { refreshDisplayUi(); };
            refineCard.Controls.AddRange(new Control[] { refineModeBox, dwellDelayNum, dwellDelaySecLbl, flowSummaryLabel });

            // 공통 탭: 화면 연출 · 안정화
            Panel fxCard = Appearance.Card(10, 108, 492, 156); // v6.0.3 영역 바꾸는 시간 줄만큼 늘림
            fxCard.Controls.Add(sectionTitle("화면 연출 · 안정화", 14, 8, 200));
            var showStatusWidgetCheck = Check("화면 우측 하단에 번역 진행 상태 위젯 표시 (1차 · 2차 · 완료 시간)", 14, 30, 464, current.ShowStatusWidget);
            var smoothFadeCheck = Check("번역 글자 부드럽게 나타나고 사라지기 (페이드 인 · 아웃)", 14, 54, 464, current.SmoothOverlayFade);
            var ignoreMicroCheck = Check("정지 상태에서 미세 화면 변화(마우스 호버 등) 무시해 깜빡임 방지", 14, 78, 464, current.IgnoreMicroChangesWhenSettled);
            // v5.3.37 흐린·작은 줄 다시 읽기
            var rereadCheck = Check("작은·흐린 줄 다시 읽기", 14, 112, 210, current.RereadWeakLines);
            var rereadPaddleCheck = Check("+ PP-OCR 로 한 번 더 (느려짐)", 232, 112, 246, current.RereadWithPaddle);
            rereadPaddleCheck.Enabled = current.RereadWeakLines;
            rereadCheck.CheckedChanged += delegate { rereadPaddleCheck.Enabled = rereadCheck.Checked; };
            scoreTip.SetToolTip(rereadCheck, "글자 읽기 뒤 자신 없는 줄과 아주 작은 줄만 잘라 진하게·2~3배 크게 다시 읽음 (2026-11 실측: 낱말 97.5%→97.9%, 화면 한 장 +0.14초)");
            scoreTip.SetToolTip(rereadPaddleCheck, "그래도 흐린 줄은 PP-OCR 로 한 번 더 읽음 (실측: 정확도 차이 없음, 화면 한 장 +0.14초 더, PP-OCR 프로그램 메모리 약 105MB)");
            // v5.3.43 흔들린 글자 재번역 막기 · 앱마다 영역 기억
            var jitterGuardCheck = Check("흔들린 글자 재번역 막기", 14, 102, 210, current.OcrJitterGuard);
            var rememberRegionsCheck = Check("앱마다 영역 캡처 상자 기억", 232, 102, 246, current.RememberRegions);
            scoreTip.SetToolTip(jitterGuardCheck, "같은 줄이 띄어쓰기·대소문자·I/l/1·문장부호만 다르게 읽히면 예전 번역을 그대로 써서 번역 글자가 깜빡이지 않게 함 (숫자가 다르면 늘 새로 번역)");
            scoreTip.SetToolTip(rememberRegionsCheck, "영역 캡처 상자를 '프로그램 이름 + 창 크기'별로 기억(최대 20개). 같은 창에서 다시 영역 캡처를 누르면 지난 영역에서 바로 번역을 시작하고, 아래 시간 안에 마우스로 끌면 영역을 바꿈");
            // v6.0.3 지난 영역으로 시작한 뒤 영역을 바꿀 수 있는 시간
            var regionAdjustLabel = Appearance.Label("지난 영역으로 시작한 뒤, 끌어서 바꿀 수 있는 시간", 14, 130, 304, 20, 8.9f, Appearance.Muted);
            var regionAdjustNum = new NumericUpDown
            {
                Location = new Point(322, 127),
                Width = 70,
                DecimalPlaces = 1,
                Increment = 0.5m,
                Minimum = Settings.MinRegionAdjustMs / 1000m,
                Maximum = Settings.MaxRegionAdjustMs / 1000m,
                Value = Math.Max(Settings.MinRegionAdjustMs, Math.Min(Settings.MaxRegionAdjustMs, current.RegionAdjustMs)) / 1000m,
                Enabled = current.RememberRegions
            };
            var regionAdjustUnit = Appearance.Label("초 (0.5~5)", 398, 130, 84, 20, 8.9f, Appearance.Muted);
            rememberRegionsCheck.CheckedChanged += delegate { regionAdjustNum.Enabled = rememberRegionsCheck.Checked; };
            string adjustTip = "영역 캡처를 켜면 지난 영역에서 바로 번역을 시작함. 이 시간 안에 마우스로 끌면 새 영역으로 바꿔 다시 번역함.\n" +
                "이 시간 동안은 아래 프로그램이 클릭되지 않음. 클릭하거나 Enter 를 누르면 바로 끝남, ESC 는 영역 번역 끄기.";
            scoreTip.SetToolTip(regionAdjustNum, adjustTip);
            scoreTip.SetToolTip(regionAdjustLabel, adjustTip);
            fxCard.Controls.AddRange(new Control[] { showStatusWidgetCheck, smoothFadeCheck, ignoreMicroCheck, jitterGuardCheck, rememberRegionsCheck,
                regionAdjustLabel, regionAdjustNum, regionAdjustUnit });
            stage2ReadCard.Controls.AddRange(new Control[] { stage2OcrHint, stage2OcrBox, preciseReadCheck, rereadCheck, rereadPaddleCheck, stage2ReadNote });

            Panel stage2InfoCard = Appearance.Card(10, 334, 492, 74);
            stage2InfoCard.Controls.Add(Appearance.Label(
                "화면이 멈추면 같은 자리를 다시 찍어 정밀하게 읽고, 번역을 더 좋은 번역으로 바꿉니다.\n" +
                "2단계 번역은 배경·글자색·크기·굵기를 원본 글과 둘레 글에 맞춰 그립니다(정밀 보정).\n" +
                "1단계 번역은 2단계가 끝나면 바뀝니다. 사전·용어집은 두 단계에 똑같이 적용됩니다.",
                14, 10, 464, 54, 8.3f, Appearance.Muted));

            // === 1단계 · 빠르게 탭: 번역 카드(번역 엔진 · 표시 방식 · 초고속 1단계) ===
            Panel enginePickCard = Appearance.Card(10, 146, 492, 98);
            var useEngine = Check("사전에 없는 문장도 번역 엔진으로 번역", 14, 8, 464, current.UseOfflineEngine);

            enginePickCard.Controls.Add(Appearance.Label("번역 엔진", 14, 39, 74, 20, 8.9f, Appearance.Muted));
            var backendBox = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Bounds = new Rectangle(90, 35, 322, 26), DropDownWidth = 470 };
            var backendItems = new[]
            {
                new ComboItem<TranslationBackendMode>(TranslationBackendMode.OfflineBergamot, "기본 PC 안 번역 (Bergamot · 무료)"),
                new ComboItem<TranslationBackendMode>(TranslationBackendMode.ArgosLocal, "Argos Translate (PC 안 · 빠름)"),
                new ComboItem<TranslationBackendMode>(TranslationBackendMode.ClaudeApi, "Claude API (본인 API 키 · 고품질)"),
                new ComboItem<TranslationBackendMode>(TranslationBackendMode.GeminiApi, "Gemini API (본인 API 키 · 고품질)"),
                new ComboItem<TranslationBackendMode>(TranslationBackendMode.DeepLApi, "DeepL API (본인 API 키 · 고품질)"),
                new ComboItem<TranslationBackendMode>(TranslationBackendMode.OllamaLocal, "로컬 AI (Ollama / LM Studio · 오프라인)")
            };
            foreach (var item in backendItems)
            {
                backendBox.Items.Add(item);
                if (item.Value == current.BackendMode) backendBox.SelectedItem = item;
            }
            if (backendBox.SelectedIndex < 0) backendBox.SelectedIndex = 0;
            var editGeneralBtn = Appearance.Button("설정", 418, 34, 60, false, 26);

            enginePickCard.Controls.Add(Appearance.Label("표시 방식", 14, 69, 74, 20, 8.9f, Appearance.Muted));
            // v5.3.45 코드 설명 엔진은 단계와 상관없어 '공통' 탭에 놓는다(세부 설정은 [설정]을 누르면 1단계 탭의 세부 설정 카드에서)
            Panel codeCard = Appearance.Card(10, 270, 492, 44);
            codeCard.Controls.Add(Appearance.Label("코드 설명 엔진", 14, 13, 92, 20, 8.9f, Appearance.Muted));
            var codeExplainBox = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Bounds = new Rectangle(110, 9, 302, 26), DropDownWidth = 350 };
            var codeExplainItems = new[]
            {
                new ComboItem<CodeExplainEngineMode>(CodeExplainEngineMode.FollowGeneral, "일반 번역 엔진과 동일하게 사용"),
                new ComboItem<CodeExplainEngineMode>(CodeExplainEngineMode.ClaudeApi, "Claude API (Vision 지원 · 고품질 코드 해설)"),
                new ComboItem<CodeExplainEngineMode>(CodeExplainEngineMode.GeminiApi, "Gemini API (Vision 지원 · 고품질 코드 해설)"),
                new ComboItem<CodeExplainEngineMode>(CodeExplainEngineMode.OllamaLocal, "로컬 AI (Ollama / LM Studio · 오프라인)"),
                new ComboItem<CodeExplainEngineMode>(CodeExplainEngineMode.OfflineAnalyzer, "오프라인 내장 코드 분석기 (무료 · 즉시)")
            };
            foreach (var item in codeExplainItems)
            {
                codeExplainBox.Items.Add(item);
                if (item.Value == current.CodeExplainMode) codeExplainBox.SelectedItem = item;
            }
            if (codeExplainBox.SelectedIndex < 0) codeExplainBox.SelectedIndex = 0;
            var editCodeBtn = Appearance.Button("설정", 418, 8, 60, false, 26);
            enginePickCard.Controls.AddRange(new Control[] { useEngine, backendBox, editGeneralBtn, displayModeBox, ultraFastCheck });
            codeCard.Controls.AddRange(new Control[] { codeExplainBox, editCodeBtn });

            Panel detailCard = Appearance.Card(10, 252, 492, 166);
            var editingTargetLabel = Appearance.Label("", 14, 10, 464, 20, 8.7f, Appearance.Green);
            editingTargetLabel.Font = new Font("Malgun Gothic", 8.7f, FontStyle.Bold);

            int ey = 34;
            var bergamotHq = Check("오프라인 고품질 디코딩 (beam=2 · 조금 더 자연스러운 문장)", 14, ey, 464, current.BergamotHighQuality);
            var bergamotHint = Appearance.Label("인터넷·API 키 없이 PC 안에서만 동작하며, 외부 엔진 연결 실패 시 자동 백업됩니다.", 16, ey + 28, 460, 34, 8.3f, Appearance.Muted);
            // v5.3.33 일반 번역 칸 점수: Bergamot·Argos 는 '고품질' 체크에 따라 점수가 달라진다
            EngineScores.AttachScoreDrawing(backendBox,
                o => EngineScores.ForBackend(((ComboItem<TranslationBackendMode>)o).Value, bergamotHq.Checked), scoreTip);
            bergamotHq.CheckedChanged += delegate
            {
                backendBox.Invalidate();
                var selBackend = backendBox.SelectedItem as ComboItem<TranslationBackendMode>;
                EngineScore sb = selBackend != null ? EngineScores.ForBackend(selBackend.Value, bergamotHq.Checked) : null;
                scoreTip.SetToolTip(backendBox, sb != null ? sb.Detail : "");
                if (selBackend != null && selBackend.Value == TranslationBackendMode.OfflineBergamot && bergamotHint.Visible && sb != null)
                    bergamotHint.Text = "PC 안에서만 동작(인터넷·API 키 필요 없음). 외부 엔진 실패 때 자동 대신 사용.\n" + sb.Detail;
            };

            var field1Label = Appearance.Label("", 14, ey + 3, 104, 22, 8.8f, Appearance.Muted);
            var field1Box = new TextBox { Bounds = new Rectangle(122, ey, 356, 24) };
            var field2Label = Appearance.Label("", 14, ey + 33, 104, 22, 8.8f, Appearance.Muted);
            var field2Box = new ComboBox { DropDownStyle = ComboBoxStyle.DropDown, Bounds = new Rectangle(122, ey + 30, 254, 24), DropDownWidth = 254 };
            var effortBox = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Bounds = new Rectangle(272, ey + 30, 104, 24), DropDownWidth = 185 };
            var effortItems = new[]
            {
                new ComboItem<string>("low", "노력: low (빠름·추천)"),
                new ComboItem<string>("medium", "노력: medium (균형)"),
                new ComboItem<string>("high", "노력: high (높음)"),
                new ComboItem<string>("xhigh", "노력: xhigh (매우 높음)"),
                new ComboItem<string>("max", "노력: max (최대)"),
                new ComboItem<string>("auto", "노력: auto (기본값)")
            };
            string initEffort = TranslationBackends.NormalizeClaudeEffort(current.ClaudeEffort);
            foreach (var item in effortItems)
            {
                effortBox.Items.Add(item);
                if (item.Value == initEffort) effortBox.SelectedItem = item;
            }
            if (effortBox.SelectedIndex < 0) effortBox.SelectedIndex = 0;

            var listModelsBtn = Appearance.Button("모델 조회", 384, ey + 29, 94, false, 26);
            var backendHint = Appearance.Label("", 14, ey + 60, 464, 18, 8.1f, Appearance.Muted);
            backendHint.AutoEllipsis = true;
            var testConnBtn = Appearance.Button("연결 테스트", 14, ey + 84, 98, false, 30);
            var argosInstallBtn = Appearance.Button("Argos 설치", 118, ey + 84, 92, false, 30);
            argosInstallBtn.ForeColor = Appearance.Green;
            argosInstallBtn.FlatAppearance.BorderColor = Appearance.Green;
            var testResultLabel = new Label
            {
                Bounds = new Rectangle(218, ey + 82, 260, 42),
                Font = new Font("Malgun Gothic", 8.1f),
                ForeColor = Appearance.Green,
                UseMnemonic = false
            };

            string ollamaEndpointVal = current.OllamaEndpoint ?? "http://127.0.0.1:11434";
            string ollamaModelVal = current.OllamaModel ?? "qwen2.5:7b";
            string geminiKeyVal = current.GeminiApiKey ?? "";
            string geminiModelVal = current.GeminiModel ?? "gemini-3.5-flash-lite";
            string deepLKeyVal = current.DeepLApiKey ?? "";
            string claudeKeyVal = current.ClaudeApiKey ?? "";
            string claudeModelVal = current.ClaudeModel ?? "claude-haiku-5-5";
            string claudeEffortVal = initEffort;
            bool editingCodeExplain = false;
            TranslationBackendMode activeModeInUi = current.BackendMode;

            Func<TranslationBackendMode> resolveEditedMode = delegate
            {
                TranslationBackendMode generalMode = ((ComboItem<TranslationBackendMode>)backendBox.SelectedItem).Value;
                if (!editingCodeExplain) return generalMode;
                CodeExplainEngineMode codeMode = ((ComboItem<CodeExplainEngineMode>)codeExplainBox.SelectedItem).Value;
                switch (codeMode)
                {
                    case CodeExplainEngineMode.ClaudeApi: return TranslationBackendMode.ClaudeApi;
                    case CodeExplainEngineMode.GeminiApi: return TranslationBackendMode.GeminiApi;
                    case CodeExplainEngineMode.OllamaLocal: return TranslationBackendMode.OllamaLocal;
                    case CodeExplainEngineMode.OfflineAnalyzer: return TranslationBackendMode.OfflineBergamot;
                    default: return generalMode;
                }
            };

            Action stashActiveInputs = delegate
            {
                if (activeModeInUi == TranslationBackendMode.OllamaLocal)
                {
                    ollamaEndpointVal = field1Box.Text.Trim();
                    ollamaModelVal = field2Box.Text.Trim();
                }
                else if (activeModeInUi == TranslationBackendMode.GeminiApi)
                {
                    geminiKeyVal = field1Box.Text.Trim();
                    geminiModelVal = field2Box.Text.Trim();
                }
                else if (activeModeInUi == TranslationBackendMode.DeepLApi)
                {
                    deepLKeyVal = field1Box.Text.Trim();
                }
                else if (activeModeInUi == TranslationBackendMode.ClaudeApi)
                {
                    claudeKeyVal = field1Box.Text.Trim();
                    claudeModelVal = field2Box.Text.Trim();
                    if (effortBox.SelectedItem is ComboItem<string>)
                        claudeEffortVal = ((ComboItem<string>)effortBox.SelectedItem).Value;
                }
            };

            Action refreshBackendUi = delegate
            {
                CodeExplainEngineMode selectedCodeMode = ((ComboItem<CodeExplainEngineMode>)codeExplainBox.SelectedItem).Value;
                TranslationBackendMode mode = resolveEditedMode();
                activeModeInUi = mode;

                bool isOfflineCodeAnalyzer = editingCodeExplain && selectedCodeMode == CodeExplainEngineMode.OfflineAnalyzer;
                bool isBergamot = mode == TranslationBackendMode.OfflineBergamot;
                bool isArgos = mode == TranslationBackendMode.ArgosLocal;
                bool isOllama = mode == TranslationBackendMode.OllamaLocal;
                bool isGemini = mode == TranslationBackendMode.GeminiApi;
                bool isDeepL = mode == TranslationBackendMode.DeepLApi;
                bool isClaude = mode == TranslationBackendMode.ClaudeApi;

                editGeneralBtn.ForeColor = !editingCodeExplain ? Appearance.Green : Appearance.Ink;
                editGeneralBtn.FlatAppearance.BorderColor = !editingCodeExplain ? Appearance.Green : Appearance.Border;
                editCodeBtn.ForeColor = editingCodeExplain ? Appearance.Green : Appearance.Ink;
                editCodeBtn.FlatAppearance.BorderColor = editingCodeExplain ? Appearance.Green : Appearance.Border;

                string scopeTag = editingCodeExplain ? "코드 설명" : "번역 엔진";
                string engineTag = isOfflineCodeAnalyzer ? "오프라인 코드 분석기"
                    : (isClaude ? "Claude" : (isGemini ? "Gemini API" : (isOllama ? "Ollama 로컬 AI"
                    : (isDeepL ? "DeepL API" : (isArgos ? "Argos Translate" : "기본 오프라인 Bergamot")))));
                editingTargetLabel.Text = string.Format("[{0}] {1} 상세 설정", scopeTag, engineTag);

                bergamotHq.Visible = (isBergamot && !isOfflineCodeAnalyzer) || isArgos;
                bergamotHint.Visible = isBergamot || isArgos;

                field1Label.Visible = !isBergamot && !isArgos;
                field1Box.Visible = !isBergamot && !isArgos;
                field2Label.Visible = isOllama || isGemini || isClaude;
                field2Box.Visible = isOllama || isGemini || isClaude;
                effortBox.Visible = isClaude;
                listModelsBtn.Visible = isGemini || isClaude;
                backendHint.Visible = !isBergamot && !isArgos;
                testConnBtn.Visible = !isBergamot;
                argosInstallBtn.Visible = isArgos;
                testResultLabel.Bounds = isArgos
                    ? new Rectangle(sc(218), sc(ey + 82), sc(260), sc(42))
                    : new Rectangle(sc(120), sc(ey + 82), sc(358), sc(42));
                testResultLabel.Visible = !isBergamot;
                // v6.1.0 무료 키로 보낸 글을 그 회사가 어떻게 쓰는지 고를 때 알린다
                testResultLabel.ForeColor = Appearance.Muted;
                testResultLabel.Text = isGemini ? GeminiNotice : isDeepL ? DeepLNotice : "";

                if (isOfflineCodeAnalyzer)
                {
                    bergamotHint.ForeColor = Appearance.Muted;
                    bergamotHint.Text = "외부 AI 없이 영역 캡처된 코드의 언어·함수·흐름을 내 PC 안에서 즉시 한글로 요약합니다.";
                }
                else if (isBergamot)
                {
                    bergamotHint.ForeColor = Appearance.Muted;
                    bergamotHint.Text = "PC 안에서만 동작(인터넷·API 키 필요 없음). 외부 엔진 실패 때 자동 대신 사용.\n" +
                        EngineScores.ForBackend(TranslationBackendMode.OfflineBergamot, bergamotHq.Checked).Detail;
                }
                else if (isArgos)
                {
                    bergamotHint.ForeColor = Appearance.Muted;
                    bergamotHint.Text = "Argos Translate (CTranslate2 고속 배치) 상태 확인 중...";
                    Task.Run(delegate
                    {
                        string statusMsg;
                        bool ready = OfflineEngine.ProbeArgosAvailability(appEngineDir, false, out statusMsg);
                        try
                        {
                            BeginInvoke(new Action(delegate
                            {
                                if (activeModeInUi != TranslationBackendMode.ArgosLocal) return;
                                bergamotHint.ForeColor = ready ? Appearance.Green : Appearance.Muted;
                                bergamotHint.Text = statusMsg + "\n" + EngineScores.ForBackend(TranslationBackendMode.ArgosLocal, bergamotHq.Checked).Detail;
                            }));
                        }
                        catch { }
                    });
                }
                else if (isOllama)
                {
                    field1Label.Text = "로컬 서버 주소";
                    field1Box.UseSystemPasswordChar = false;
                    field1Box.Text = ollamaEndpointVal;
                    field2Label.Text = "모델 이름";
                    field2Box.Width = sc(356);
                    field2Box.Items.Clear();
                    field2Box.Items.AddRange(new object[] { "qwen2.5:7b", "qwen2.5:3b", "gemma3:4b", "llama3.2:3b" });
                    field2Box.Text = ollamaModelVal;
                    backendHint.Text = "Ollama(http://127.0.0.1:11434) 또는 LM Studio(.../v1) 주소 입력";
                }
                else if (isClaude)
                {
                    field1Label.Text = "Claude API 키";
                    field1Box.UseSystemPasswordChar = true;
                    field1Box.Text = claudeKeyVal;
                    field2Label.Text = "모델 · 노력";
                    field2Box.Width = sc(142);
                    field2Box.Items.Clear();
                    field2Box.Items.AddRange(new object[] { "haiku", "sonnet", "opus", "claude-haiku-5-5", "claude-sonnet-5-6", "claude-opus-5-6", "claude-sonnet-4-6", "claude-haiku-4-5" });
                    field2Box.Text = claudeModelVal;
                    backendHint.Text = TranslationBackends.GetClaudeStatusHint(claudeKeyVal);
                }
                else if (isGemini)
                {
                    field1Label.Text = "Gemini API 키";
                    field1Box.UseSystemPasswordChar = true;
                    field1Box.Text = geminiKeyVal;
                    field2Label.Text = "모델 이름";
                    field2Box.Width = sc(254);
                    field2Box.Items.Clear();
                    field2Box.Items.AddRange(new object[] { "gemini-3.5-flash-lite", "gemini-3.6-flash", "gemini-3.8-flash" });
                    field2Box.Text = geminiModelVal;
                    bool hasEnv = !string.IsNullOrEmpty(TranslationBackends.ReadEnvKey("GEMINI_API_KEY"));
                    backendHint.Text = hasEnv && string.IsNullOrEmpty(geminiKeyVal)
                        ? "✓ 환경변수 GEMINI_API_KEY 자동 감지됨 (키 비워도 연결)"
                        : "Google AI Studio 키 입력 후 [모델 조회]로 사용 가능 모델 확인";
                }
                else if (isDeepL)
                {
                    field1Label.Text = "DeepL API 키";
                    field1Box.UseSystemPasswordChar = true;
                    field1Box.Text = deepLKeyVal;
                    bool hasEnv = !string.IsNullOrEmpty(TranslationBackends.ReadEnvKey("DEEPL_API_KEY"));
                    backendHint.Text = hasEnv && string.IsNullOrEmpty(deepLKeyVal)
                        ? "✓ 환경변수 DEEPL_API_KEY 자동 감지됨 (키 비워도 연결)"
                        : "무료 키(:fx)와 Pro 키 자동 구분 · 실패 시 오프라인 백업";
                }
            };

            listModelsBtn.Click += delegate
            {
                stashActiveInputs();
                TranslationBackendMode targetMode = activeModeInUi;
                string key = targetMode == TranslationBackendMode.ClaudeApi ? claudeKeyVal : geminiKeyVal;
                listModelsBtn.Enabled = false;
                testResultLabel.ForeColor = Appearance.Muted;
                testResultLabel.Text = "사용 가능한 모델 목록 조회 중...";
                Task.Run(delegate
                {
                    try
                    {
                        List<string> models = targetMode == TranslationBackendMode.ClaudeApi
                            ? TranslationBackends.ListClaudeModels(key)
                            : TranslationBackends.ListGeminiModels(key);
                        BeginInvoke(new Action(delegate
                        {
                            listModelsBtn.Enabled = true;
                            if (activeModeInUi != targetMode) return; // 그 사이 다른 엔진을 골랐으면 그 칸에 적지 않는다 (v6.1.0)
                            if (models.Count == 0)
                            {
                                testResultLabel.ForeColor = Appearance.Error;
                                testResultLabel.Text = "사용 가능한 텍스트 모델이 없습니다.";
                                return;
                            }
                            field2Box.Items.Clear();
                            foreach (string m in models) field2Box.Items.Add(m);
                            if (!models.Contains(field2Box.Text.Trim()))
                                field2Box.Text = models[0];
                            testResultLabel.ForeColor = Appearance.Green;
                            testResultLabel.Text = string.Format("모델 {0}개 확인 (추천: {1})", models.Count, models[0]);
                        }));
                    }
                    catch (Exception err)
                    {
                        try
                        {
                            BeginInvoke(new Action(delegate
                            {
                                listModelsBtn.Enabled = true;
                                if (activeModeInUi != targetMode) return;
                                testResultLabel.ForeColor = Appearance.Error;
                                testResultLabel.Text = "모델 조회 실패: " + err.Message;
                            }));
                        }
                        catch { }
                    }
                });
            };

            argosInstallBtn.Click += delegate
            {
                testResultLabel.ForeColor = Appearance.Green;
                testResultLabel.Text = OfflineEngine.LaunchArgosInstaller(appEngineDir);
            };

            backendBox.SelectedIndexChanged += delegate
            {
                stashActiveInputs();
                editingCodeExplain = false;
                refreshBackendUi();
            };

            codeExplainBox.SelectedIndexChanged += delegate
            {
                stashActiveInputs();
                CodeExplainEngineMode cm = ((ComboItem<CodeExplainEngineMode>)codeExplainBox.SelectedItem).Value;
                editingCodeExplain = cm != CodeExplainEngineMode.FollowGeneral;
                refreshBackendUi();
            };

            editGeneralBtn.Click += delegate
            {
                stashActiveInputs();
                editingCodeExplain = false;
                refreshBackendUi();
            };

            editCodeBtn.Click += delegate
            {
                stashActiveInputs();
                editingCodeExplain = true;
                refreshBackendUi();
                tabs.SelectedTab = tabStage1; // 세부 설정 카드는 1단계 탭에 있다
            };

            testConnBtn.Click += delegate
            {
                stashActiveInputs();
                var probe = new BackendConfig
                {
                    Mode = activeModeInUi,
                    BergamotHighQuality = bergamotHq.Checked,
                    OllamaEndpoint = ollamaEndpointVal,
                    OllamaModel = ollamaModelVal,
                    GeminiApiKey = geminiKeyVal,
                    GeminiModel = geminiModelVal,
                    DeepLApiKey = deepLKeyVal,
                    ClaudeApiKey = claudeKeyVal,
                    ClaudeModel = claudeModelVal,
                    ClaudeEffort = claudeEffortVal
                };
                testConnBtn.Enabled = false;
                testResultLabel.ForeColor = Appearance.Muted;
                testResultLabel.Text = "연결 확인 중...";
                Task.Run(delegate
                {
                    string res = TranslationBackends.TestConnection(probe);
                    try
                    {
                        BeginInvoke(new Action(delegate
                        {
                            testConnBtn.Enabled = true;
                            if (activeModeInUi != probe.Mode) return;
                            if (activeModeInUi == TranslationBackendMode.ClaudeApi && !string.IsNullOrEmpty(probe.ClaudeModel) &&
                                !string.Equals(field2Box.Text.Trim(), probe.ClaudeModel, StringComparison.OrdinalIgnoreCase))
                            {
                                field2Box.Text = probe.ClaudeModel;
                                claudeModelVal = probe.ClaudeModel;
                            }
                            testResultLabel.ForeColor = res.StartsWith("연결 성공") ? Appearance.Green : Appearance.Error;
                            testResultLabel.Text = res;
                        }));
                    }
                    catch { }
                });
            };

            detailCard.Controls.AddRange(new Control[]
            {
                editingTargetLabel, bergamotHq, bergamotHint,
                field1Label, field1Box, field2Label, field2Box, effortBox, listModelsBtn,
                backendHint, testConnBtn, argosInstallBtn, testResultLabel
            });

            // 공통 탭: 사전 · 번역 캐시 (1단계와 2단계가 같은 사전을 쓴다)
            Panel dictCard = Appearance.Card(10, 320, 492, 94);
            dictCard.Controls.Add(sectionTitle("사전 · 번역 캐시 (사전 " + dictCount + "개)", 14, 10, 300));
            dictCard.Controls.Add(Appearance.Label(DictSharedNote, 14, 70, 464, 18, 8.1f, Appearance.Muted));
            var userDictBtn = Appearance.Button("사용자 사전 열기", 14, 35, 148, false, 29);
            var historyBtn = Appearance.Button("번역 기록 · 수정", 170, 35, 144, false, 29);
            var clearCacheBtn = Appearance.Button("캐시 비우기 (" + cacheCount + ")", 322, 35, 156, false, 29);
            userDictBtn.Click += delegate { if (openUserDict != null) openUserDict(); };
            historyBtn.Click += delegate { if (openHistory != null) openHistory(); };
            clearCacheBtn.Click += delegate
            {
                if (clearCache != null) clearCache();
                clearCacheBtn.Text = "캐시 비우기 (0)";
            };
            dictCard.Controls.AddRange(new Control[] { userDictBtn, historyBtn, clearCacheBtn });

            // v5.3.45 탭마다 카드 넣기
            tabStage1.Controls.AddRange(new Control[] { ocrCard, enginePickCard, detailCard });
            tabStage2.Controls.AddRange(new Control[] { stage2ReadCard, refineCard, stage2InfoCard });
            tabCommon.Controls.AddRange(new Control[] { viewCard, fxCard, codeCard, dictCard });
            refreshBackendUi();

            // === TAB 4: Shortcuts & Exclusions ===
            Panel keySettingCard = Appearance.Card(10, 10, 492, 174);
            keySettingCard.Controls.Add(sectionTitle("단축키 설정", 14, 10, 200));

            int sy = 36;
            keySettingCard.Controls.Add(Appearance.Label("전체 번역 토글", 14, sy + 3, 140, 22, 8.9f, Appearance.Ink));
            var startMod = ModifierChoice(162, sy, current.StartModifiers);
            var startKey = LetterChoice(322, sy, current.StartKey, false);

            sy += 34;
            keySettingCard.Controls.Add(Appearance.Label("영역 캡처 토글", 14, sy + 3, 140, 22, 8.9f, Appearance.Ink));
            var capMod = ModifierChoice(162, sy, current.CaptureModifiers);
            var capKey = LetterChoice(322, sy, current.CaptureKey, true);

            sy += 34;
            keySettingCard.Controls.Add(Appearance.Label("원본 · 박스 이동", 14, sy + 3, 140, 22, 8.9f, Appearance.Muted));
            var peekMod = ModifierChoice(162, sy, current.PeekModifiers);
            var peekKey = LetterChoice(322, sy, current.PeekKey, true);

            sy += 34;
            keySettingCard.Controls.Add(Appearance.Label("보조 번역 중지", 14, sy + 3, 140, 22, 8.9f, Appearance.Muted));
            var stopMod = ModifierChoice(162, sy, current.StopModifiers);
            var stopKey = LetterChoice(322, sy, current.StopKey, true);

            keySettingCard.Controls.AddRange(new Control[] { startMod, startKey, capMod, capKey, peekMod, peekKey, stopMod, stopKey });

            Panel exclCard = Appearance.Card(10, 192, 492, 172);
            exclCard.Controls.Add(sectionTitle("번역 제외 앱 (프로세스 이름, 쉼표 구분)", 14, 10, 380));
            var excluded = new TextBox
            {
                Multiline = true,
                ScrollBars = ScrollBars.Vertical,
                Bounds = new Rectangle(14, 34, 464, 100),
                Text = current.ExcludedProcesses ?? "",
                Font = new Font("Malgun Gothic", 8.9f)
            };
            exclCard.Controls.Add(excluded);
            // v5.3.33 폴더 창·파일 대화상자의 폴더·파일 이름은 번역하지 않기 (기본 켬)
            var skipFileNames = Check("폴더 창·파일 열기/저장 창의 폴더·파일 이름은 번역 안 함", 14, 140, 464, current.SkipFileNames);
            exclCard.Controls.Add(skipFileNames);
            tabShortcuts.Controls.AddRange(new Control[] { keySettingCard, exclCard });

            // === TAB 5: GitHub Auto-Update ===
            Panel updCard = Appearance.Card(10, 110, 492, 246);
            updCard.Controls.Add(sectionTitle("GitHub 자동 업데이트", 14, 12, 240));
            var updateStatusLbl = Appearance.Label("현재 설치 버전: v" + version, 260, 12, 218, 20, 8.6f, Appearance.Muted);
            updateStatusLbl.TextAlign = ContentAlignment.MiddleRight;

            updCard.Controls.Add(Appearance.Label("저장소", 14, 44, 78, 22, 8.9f, Appearance.Muted));
            var gitHubRepoBox = new TextBox
            {
                Bounds = new Rectangle(96, 40, 382, 25),
                Text = string.IsNullOrWhiteSpace(current.GitHubRepo) ? "" : current.GitHubRepo.Trim()
            };

            updCard.Controls.Add(Appearance.Label("토큰", 14, 76, 78, 22, 8.9f, Appearance.Muted));
            var gitHubTokenBox = new TextBox
            {
                Bounds = new Rectangle(96, 72, 382, 25),
                UseSystemPasswordChar = true,
                Text = current.GitHubToken ?? ""
            };

            updCard.Controls.Add(Appearance.Label(
                "보통은 그대로 두면 됩니다. 토큰은 비공개 저장소를 쓸 때만 넣습니다(암호화 저장).",
                14, 104, 464, 18, 8.0f, Appearance.Muted));

            var autoCheckUpdateCheck = Check("루미 실행 시 자동으로 최신 버전 확인", 14, 128, 464, current.AutoCheckUpdate);
            var checkUpdateBtn = Appearance.Button("지금 업데이트 확인 및 자동 패치", 14, 160, 244, true, 36);
            var updateDetailLbl = Appearance.Label("개인 설정·사용자 사전·번역 캐시는 업데이트 시 그대로 보존됩니다.", 14, 204, 464, 34, 8.2f, Appearance.Muted);

            checkUpdateBtn.Click += delegate
            {
                if (string.IsNullOrWhiteSpace(gitHubRepoBox.Text)) gitHubRepoBox.Text = Settings.DefaultGitHubRepo;
                string repoVal = gitHubRepoBox.Text.Trim();
                string tokenVal = gitHubTokenBox.Text.Trim();
                checkUpdateBtn.Enabled = false;
                updateDetailLbl.ForeColor = Appearance.Muted;
                updateDetailLbl.Text = "GitHub 최신 릴리즈 확인 중...";
                Task.Run(delegate
                {
                    string err;
                    UpdateReleaseInfo rel = UpdateManager.CheckLatestRelease(repoVal, tokenVal, out err);
                    try
                    {
                        BeginInvoke(new Action(delegate
                        {
                            if (rel == null)
                            {
                                checkUpdateBtn.Enabled = true;
                                updateDetailLbl.ForeColor = Appearance.Error;
                                updateDetailLbl.Text = err;
                                return;
                            }
                            if (!UpdateManager.IsNewerVersion(rel.ParsedVersion, UpdateManager.CurrentVersion))
                            {
                                checkUpdateBtn.Enabled = true;
                                updateDetailLbl.ForeColor = Appearance.Green;
                                updateDetailLbl.Text = "✓ 이미 최신 버전(v" + version + ")을 사용 중입니다. (GitHub 최신: " + rel.TagName + ")";
                                return;
                            }

                            DialogResult ask = MessageBox.Show(
                                "새 버전 " + rel.TagName + " 이(가) 있습니다! (현재 v" + version + ")\n\n" +
                                "지금 다운로드하여 자동 패치 후 재실행할까요?\n(개인 설정·사용자 사전·캐시는 그대로 보존됩니다.)",
                                "루미 자동 업데이트",
                                MessageBoxButtons.YesNo,
                                MessageBoxIcon.Information);
                            if (ask != DialogResult.Yes)
                            {
                                checkUpdateBtn.Enabled = true;
                                updateDetailLbl.ForeColor = Appearance.Green;
                                updateDetailLbl.Text = "새 버전 " + rel.TagName + " 확인됨 (업데이트 대기)";
                                return;
                            }

                            // v6.0.4 방금 넣은 저장소·토큰은 저장해 둔다(루미가 다시 켜지면 이 창의 값은 사라진다)
                            if ((lastSaved.GitHubRepo ?? "").Trim() != repoVal || (lastSaved.GitHubToken ?? "").Trim() != tokenVal)
                            {
                                Settings withAddress = lastSaved.Clone();
                                withAddress.GitHubRepo = repoVal;
                                withAddress.GitHubToken = tokenVal;
                                if (string.IsNullOrEmpty(save(withAddress))) lastSaved = withAddress;
                            }
                            if (startUpdate == null) return;
                            startUpdate(rel, tokenVal,
                                delegate(string msg)
                                {
                                    updateDetailLbl.ForeColor = Appearance.Green;
                                    updateDetailLbl.Text = msg;
                                },
                                delegate(string error)
                                {
                                    if (IsDisposed)
                                    {
                                        MessageBox.Show(error, "루미 업데이트 실패", MessageBoxButtons.OK, MessageBoxIcon.Error);
                                        return;
                                    }
                                    checkUpdateBtn.Enabled = true;
                                    updateDetailLbl.ForeColor = Appearance.Error;
                                    updateDetailLbl.Text = error;
                                });
                        }));
                    }
                    catch { }
                });
            };

            updCard.Controls.AddRange(new Control[]
            {
                updateStatusLbl, gitHubRepoBox, gitHubTokenBox, autoCheckUpdateCheck, checkUpdateBtn, updateDetailLbl
            });
            tabUpdate.Controls.AddRange(new Control[] { appCard, updCard });

            // 아래쪽: 단계별 두 줄 요약(1단계 / 2단계) + 오른쪽 단추
            var note = new Label
            {
                Bounds = new Rectangle(20, 550, 520, 40),
                Font = new Font("Malgun Gothic", 8.2f, FontStyle.Regular),
                ForeColor = Appearance.Green,
                BackColor = Appearance.GreenSoft,
                TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(8, 0, 8, 0),
                AutoEllipsis = true,
                UseMnemonic = false
            };
            var cancel = Appearance.Button("취소", 232, 598, 92, false, 36);
            var applyNowBtn = Appearance.Button("즉시 적용", 332, 598, 104, false, 36);
            applyNowBtn.ForeColor = Appearance.Green;
            applyNowBtn.FlatAppearance.BorderColor = Appearance.Green;
            var confirm = Appearance.Button("저장", 444, 598, 96, true, 36);

            Action<ComboBox, object> selectEnumItem = delegate(ComboBox box, object targetVal)
            {
                for (int i = 0; i < box.Items.Count; i++)
                {
                    object item = box.Items[i];
                    var field = item.GetType().GetField("Value", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                    if (field != null && Equals(field.GetValue(item), targetVal))
                    {
                        box.SelectedIndex = i;
                        return;
                    }
                }
            };

            Func<Settings> buildDraftSettings = delegate
            {
                stashActiveInputs();
                var draft = new Settings
                {
                    StartModifiers = ((ComboItem<ModifierCombo>)startMod.SelectedItem).Value,
                    StartKey = ((ComboItem<Keys>)startKey.SelectedItem).Value,
                    StopModifiers = ((ComboItem<ModifierCombo>)stopMod.SelectedItem).Value,
                    StopKey = ((ComboItem<Keys>)stopKey.SelectedItem).Value,
                    CaptureModifiers = ((ComboItem<ModifierCombo>)capMod.SelectedItem).Value,
                    CaptureKey = ((ComboItem<Keys>)capKey.SelectedItem).Value,
                    PeekModifiers = ((ComboItem<ModifierCombo>)peekMod.SelectedItem).Value,
                    PeekKey = ((ComboItem<Keys>)peekKey.SelectedItem).Value,
                    Interval = (int)interval.Value,
                    MaxFont = (int)font.Value,
                    OverlayOpacity = opacitySlider.Value,
                    MatchOriginalStyle = true,
                    StyleMode = ((ComboItem<OverlayStyleMode>)styleModeBox.SelectedItem).Value,
                    UseOfflineEngine = useEngine.Checked,
                    BergamotHighQuality = bergamotHq.Checked,
                    BackendMode = ((ComboItem<TranslationBackendMode>)backendBox.SelectedItem).Value,
                    CodeExplainMode = ((ComboItem<CodeExplainEngineMode>)codeExplainBox.SelectedItem).Value,
                    OllamaEndpoint = string.IsNullOrWhiteSpace(ollamaEndpointVal) ? "http://127.0.0.1:11434" : ollamaEndpointVal,
                    OllamaModel = string.IsNullOrWhiteSpace(ollamaModelVal) ? "qwen2.5:7b" : ollamaModelVal,
                    GeminiApiKey = geminiKeyVal,
                    GeminiModel = string.IsNullOrWhiteSpace(geminiModelVal) ? "gemini-3.5-flash-lite" : geminiModelVal,
                    DeepLApiKey = deepLKeyVal,
                    ClaudeApiKey = claudeKeyVal,
                    ClaudeModel = string.IsNullOrWhiteSpace(claudeModelVal) ? "claude-haiku-5-5" : claudeModelVal,
                    ClaudeEffort = TranslationBackends.NormalizeClaudeEffort(claudeEffortVal),
                    OcrMode = ((ComboItem<OcrEngineMode>)ocrModeBox.SelectedItem).Value,
                    Stage2OcrMode = ((ComboItem<Stage2OcrChoice>)stage2OcrBox.SelectedItem).Value, // v5.3.45 2단계 글자 읽기 엔진
                    Stage1Enabled = stage1UseCheck.Checked,   // v5.3.46 단계 켜고 끄기
                    LastDwellRefineMode = lastRefineChoice,
                    CustomStage1Enabled = customSnapshot.CustomStage1Enabled,
                    DisplayMode = ((ComboItem<TranslationDisplayMode>)displayModeBox.SelectedItem).Value,
                    DwellRefineMode = ((ComboItem<DwellRefineEngineMode>)refineModeBox.SelectedItem).Value,
                    DwellRefineDelayMs = (int)dwellDelayNum.Value,
                    IgnoreMicroChangesWhenSettled = ignoreMicroCheck.Checked,
                    RereadWeakLines = rereadCheck.Checked,
                    RereadWithPaddle = rereadPaddleCheck.Checked,
                    TranslateWorkers = current.TranslateWorkers, // 설정 창에 칸이 없는 값(settings.txt 로만 바꿈)은 그대로 이어 줌
                    OcrWorkers = current.OcrWorkers,             // v5.3.39 위와 같음
                    RereadFillBudget = current.RereadFillBudget, // v5.3.39 위와 같음
                    PreciseRead = preciseReadCheck.Checked,      // v5.3.40 정밀 읽기
                    OcrJitterGuard = jitterGuardCheck.Checked,   // v5.3.43 흔들린 글자 재번역 막기
                    RememberRegions = rememberRegionsCheck.Checked, // v5.3.43 앱마다 영역 기억
                    RegionAdjustMs = (int)Math.Round(regionAdjustNum.Value * 1000m), // v6.0.3
                    BestOcrStage2 = current.BestOcrStage2,       // v5.3.40 설정 창에 칸이 없는 값은 그대로 이어 줌
                    UltraFastStage1 = ultraFastCheck.Checked,    // v5.3.44 초고속 1단계
                    ShowStatusWidget = showStatusWidgetCheck.Checked,
                    SmoothOverlayFade = smoothFadeCheck.Checked,
                    UseUiAutomation = useUia.Checked,
                    SkipCodeAndKorean = skipCode.Checked,
                    SkipFileNames = skipFileNames.Checked,
                    AutoStart = autoStart.Checked,
                    StartMinimized = startMin.Checked,
                    ExcludedProcesses = excluded.Text.Trim(),
                    GitHubRepo = string.IsNullOrWhiteSpace(gitHubRepoBox.Text) ? Settings.DefaultGitHubRepo : gitHubRepoBox.Text.Trim(), // v6.1.0 비워 두면 공개 저장소
                    GitHubToken = gitHubTokenBox.Text.Trim(),
                    AutoCheckUpdate = autoCheckUpdateCheck.Checked,
                    ActivePreset = selectedPreset,
                    HasCustomPreset = customSnapshot.HasCustomPreset,
                    CustomOcrMode = customSnapshot.CustomOcrMode,
                    CustomUseUiAutomation = customSnapshot.CustomUseUiAutomation,
                    CustomBackendMode = customSnapshot.CustomBackendMode,
                    CustomBergamotHighQuality = customSnapshot.CustomBergamotHighQuality,
                    CustomDwellRefineMode = customSnapshot.CustomDwellRefineMode,
                    CustomDisplayMode = customSnapshot.CustomDisplayMode,
                    CustomStyleMode = customSnapshot.CustomStyleMode,
                    CustomUltraFastStage1 = customSnapshot.CustomUltraFastStage1,
                    CustomStage2OcrMode = customSnapshot.CustomStage2OcrMode
                };
                if (draft.ActivePreset == QuickPreset.CustomUser)
                    draft.CaptureCustomPresetSnapshot();
                return draft;
            };

            Action refreshLivePreviewNote = delegate
            {
                Settings draft = buildDraftSettings();
                string capTxt, trTxt, capTip, trTip, precTxt, precTip;
                OverlayApp.BuildStatusModelSummary(draft, appEngineDir, true, true, false, true, "", "", null,
                    out capTxt, out trTxt, out capTip, out trTip);
                OverlayApp.BuildPrecisionEffectSummary(draft, out precTxt, out precTip);
                note.ForeColor = Appearance.Green;
                // v5.3.45 아래 한 줄 요약도 단계별로
                string s1Txt, s2Txt, s2Tip;
                OverlayApp.BuildStageRows(draft, capTxt, trTxt, out s1Txt, out s2Txt, out s2Tip);
                note.Text = "1단계: " + s1Txt + "\n2단계: " + s2Txt;
            };

            Action markCustomModified = delegate
            {
                if (syncingPresetControls) return;
                selectedPreset = QuickPreset.CustomUser;
                refreshPresetButtons();
                refreshLivePreviewNote();
            };

            // When user picks a general translation engine in Tab 3 while 2-stage refine is ON,
            // automatically align Tab 2's Stage 2 engine so their newly picked model takes effect immediately!
            backendBox.SelectedIndexChanged += delegate
            {
                if (syncingPresetControls) return;
                TranslationBackendMode picked = ((ComboItem<TranslationBackendMode>)backendBox.SelectedItem).Value;
                DwellRefineEngineMode curRefine = ((ComboItem<DwellRefineEngineMode>)refineModeBox.SelectedItem).Value;
                if (curRefine != DwellRefineEngineMode.Off)
                {
                    syncingPresetControls = true;
                    try
                    {
                        switch (picked)
                        {
                            case TranslationBackendMode.GeminiApi:
                                selectEnumItem(refineModeBox, DwellRefineEngineMode.GeminiApi);
                                break;
                            case TranslationBackendMode.ClaudeApi:
                                selectEnumItem(refineModeBox, DwellRefineEngineMode.ClaudeApi);
                                break;
                            case TranslationBackendMode.DeepLApi:
                                selectEnumItem(refineModeBox, DwellRefineEngineMode.DeepLApi);
                                break;
                            case TranslationBackendMode.OllamaLocal:
                                selectEnumItem(refineModeBox, DwellRefineEngineMode.OllamaLocal);
                                break;
                            default:
                                selectEnumItem(refineModeBox, DwellRefineEngineMode.OfflineHighQuality);
                                break;
                        }
                    }
                    finally { syncingPresetControls = false; }
                    refreshDisplayUi();
                }
                markCustomModified();
            };

            ocrModeBox.SelectedIndexChanged += delegate { markCustomModified(); };
            stage2OcrBox.SelectedIndexChanged += delegate { markCustomModified(); };
            stage1UseCheck.CheckedChanged += delegate { markCustomModified(); };
            useUia.CheckedChanged += delegate { markCustomModified(); };
            useEngine.CheckedChanged += delegate { markCustomModified(); };
            bergamotHq.CheckedChanged += delegate { markCustomModified(); };
            styleModeBox.SelectedIndexChanged += delegate { markCustomModified(); };
            displayModeBox.SelectedIndexChanged += delegate { markCustomModified(); };
            refineModeBox.SelectedIndexChanged += delegate { markCustomModified(); };
            dwellDelayNum.ValueChanged += delegate { if (!syncingPresetControls) refreshLivePreviewNote(); };
            showStatusWidgetCheck.CheckedChanged += delegate { if (!syncingPresetControls) refreshLivePreviewNote(); };
            smoothFadeCheck.CheckedChanged += delegate { if (!syncingPresetControls) refreshLivePreviewNote(); };
            ignoreMicroCheck.CheckedChanged += delegate { if (!syncingPresetControls) refreshLivePreviewNote(); };
            ultraFastCheck.CheckedChanged += delegate { markCustomModified(); };
            field2Box.TextChanged += delegate { if (!syncingPresetControls) refreshLivePreviewNote(); };

            Action<QuickPreset> applyPresetInDialog = delegate(QuickPreset preset)
            {
                syncingPresetControls = true;
                try
                {
                    if (preset == QuickPreset.FastLocal)
                    {
                        if (selectedPreset != QuickPreset.FastLocal)
                        {
                            Settings snap = buildDraftSettings();
                            snap.CaptureCustomPresetSnapshot();
                            customSnapshot = snap;
                        }
                        // v5.3.44 초고속 로컬 = 1단계 초고속 개략 번역 + 2단계 다시 읽어 PC 안 정밀 번역 (Settings.ApplyFastLocalPreset 과 같은 값)
                        var fast = new Settings();
                        fast.ApplyFastLocalPreset(false, false); // 이 묶음은 PP-OCR·Argos 가 있어도 쓰지 않는다
                        selectEnumItem(ocrModeBox, fast.OcrMode);
                        selectEnumItem(stage2OcrBox, fast.Stage2OcrMode);
                        stage1UseCheck.Checked = fast.Stage1Enabled;
                        selectEnumItem(displayModeBox, fast.DisplayMode);
                        ignoreMicroCheck.Checked = fast.IgnoreMicroChangesWhenSettled;
                        selectEnumItem(styleModeBox, fast.StyleMode);
                        selectEnumItem(refineModeBox, fast.DwellRefineMode);
                        selectEnumItem(backendBox, fast.BackendMode);
                        bergamotHq.Checked = fast.BergamotHighQuality;
                        ultraFastCheck.Checked = fast.UltraFastStage1;
                        selectedPreset = QuickPreset.FastLocal;
                    }
                    else
                    {
                        Settings restored = customSnapshot.Clone();
                        restored.RestoreCustomPresetSnapshot();
                        selectEnumItem(ocrModeBox, restored.OcrMode);
                        selectEnumItem(stage2OcrBox, restored.Stage2OcrMode);
                        useUia.Checked = restored.UseUiAutomation;
                        selectEnumItem(styleModeBox, restored.StyleMode);
                        selectEnumItem(displayModeBox, restored.DisplayMode);
                        selectEnumItem(refineModeBox, restored.DwellRefineMode);
                        selectEnumItem(backendBox, restored.BackendMode);
                        bergamotHq.Checked = restored.BergamotHighQuality;
                        ultraFastCheck.Checked = restored.UltraFastStage1;
                        stage1UseCheck.Checked = restored.Stage1Enabled;
                        selectedPreset = QuickPreset.CustomUser;
                    }
                }
                finally { syncingPresetControls = false; }

                refreshPresetButtons();
                refreshOcrUi(false);
                refreshStage2OcrUi();
                refreshDisplayUi();
                refreshBackendUi();
                refreshLivePreviewNote();
            };
            setFastBtn.Click += delegate { applyPresetInDialog(QuickPreset.FastLocal); };
            setCustomBtn.Click += delegate { applyPresetInDialog(QuickPreset.CustomUser); };
            cancel.DialogResult = DialogResult.Cancel;
            CancelButton = cancel;
            AcceptButton = confirm;

            FormClosed += delegate
            {
                if (DialogResult != DialogResult.OK && previewOpacity != null)
                    previewOpacity(originalOpacity);
            };

            Func<bool, bool> validateAndSave = delegate(bool closeOnSuccess)
            {
                Settings next = buildDraftSettings();

                if (next.StopKey != Keys.None && SameShortcut(next.StartModifiers, next.StartKey, next.StopModifiers, next.StopKey))
                {
                    note.ForeColor = Appearance.Error;
                    note.Text = "전체 번역 토글과 보조 중지 단축키는 서로 달라야 합니다.";
                    tabs.SelectedTab = tabShortcuts;
                    return false;
                }
                if (next.CaptureKey != Keys.None &&
                    (SameShortcut(next.CaptureModifiers, next.CaptureKey, next.StartModifiers, next.StartKey) ||
                     (next.StopKey != Keys.None && SameShortcut(next.CaptureModifiers, next.CaptureKey, next.StopModifiers, next.StopKey))))
                {
                    note.ForeColor = Appearance.Error;
                    note.Text = "영역 캡처 단축키는 다른 단축키와 달라야 합니다.";
                    tabs.SelectedTab = tabShortcuts;
                    return false;
                }
                if (next.PeekKey != Keys.None &&
                    (SameShortcut(next.PeekModifiers, next.PeekKey, next.StartModifiers, next.StartKey) ||
                     (next.StopKey != Keys.None && SameShortcut(next.PeekModifiers, next.PeekKey, next.StopModifiers, next.StopKey)) ||
                     (next.CaptureKey != Keys.None && SameShortcut(next.PeekModifiers, next.PeekKey, next.CaptureModifiers, next.CaptureKey))))
                {
                    note.ForeColor = Appearance.Error;
                    note.Text = "원본 보기 키는 다른 단축키와 달라야 합니다.";
                    tabs.SelectedTab = tabShortcuts;
                    return false;
                }

                string err = save(next);
                if (!string.IsNullOrEmpty(err))
                {
                    note.ForeColor = Appearance.Error;
                    note.Text = err;
                    return false;
                }

                originalOpacity = next.OverlayOpacity;
                lastSaved = next;
                if (next.ActivePreset == QuickPreset.CustomUser)
                {
                    customSnapshot = next.Clone();
                    customSnapshot.CaptureCustomPresetSnapshot();
                }

                if (closeOnSuccess)
                {
                    DialogResult = DialogResult.OK;
                }
                else
                {
                    string capTxt, trTxt, capTip, trTip;
                    OverlayApp.BuildStatusModelSummary(next, appEngineDir, true, true, false, true, "", "", null,
                        out capTxt, out trTxt, out capTip, out trTip);
                    note.ForeColor = Appearance.Green;
                    note.Text = "✓ 즉시 적용 완료! · 캡처: " + capTxt + "  |  번역: " + trTxt;
                }
                return true;
            };

            applyNowBtn.Click += delegate { validateAndSave(false); };
            confirm.Click += delegate { validateAndSave(true); };

            Controls.AddRange(new Control[] { tabs, note, cancel, applyNowBtn, confirm });
            activeUiScale = Appearance.ApplyDpiScale(this);
            // v6.0.4 창 핸들을 먼저 만든다. 없으면 뒤에서 알아본 엔진 상태를 글자 칸에 쓰지 못해 '확인 중...'이 그대로 남을 수 있었다
            IntPtr ensureHandle = Handle;
            syncingPresetControls = true;
            try
            {
                refreshOcrUi(false);
                refreshStage2OcrUi();
                refreshBackendUi();
                refreshDisplayUi();
            }
            finally { syncingPresetControls = false; }
            refreshLivePreviewNote();
        }

        private static bool SameShortcut(ModifierCombo m1, Keys k1, ModifierCombo m2, Keys k2)
        {
            return m1 == m2 && k1 == k2;
        }

        private static CheckBox Check(string text, int x, int y, int width, bool value)
        {
            // v6.0.2 높이 26 → 24: 24px 간격으로 쌓인 체크 칸이 2px씩 겹쳐 배율이 커지면 3~4px 겹치던 것을 없앰
            return new CheckBox { Text = text, Bounds = new Rectangle(x, y, width, 24), Checked = value };
        }

        private static ComboBox ModifierChoice(int x, int y, ModifierCombo selected)
        {
            var box = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Location = new Point(x, y), Width = 152 };
            foreach (ModifierCombo combo in Enum.GetValues(typeof(ModifierCombo)))
            {
                var item = new ComboItem<ModifierCombo>(combo, ModifierInfo.Label(combo));
                box.Items.Add(item);
                if (combo == selected) box.SelectedItem = item;
            }
            if (box.SelectedIndex < 0) box.SelectedIndex = 0;
            return box;
        }

        private static ComboBox LetterChoice(int x, int y, Keys selected, bool allowNone)
        {
            var box = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Location = new Point(x, y), Width = 154 };
            if (allowNone)
            {
                var noneItem = new ComboItem<Keys>(Keys.None, "사용 안 함");
                box.Items.Add(noneItem);
                if (selected == Keys.None) box.SelectedItem = noneItem;
            }
            for (int letter = (int)Keys.A; letter <= (int)Keys.Z; letter++)
            {
                Keys key = (Keys)letter;
                var item = new ComboItem<Keys>(key, key.ToString());
                box.Items.Add(item);
                if (key == selected) box.SelectedItem = item;
            }
            if (box.SelectedIndex < 0) box.SelectedIndex = 0;
            return box;
        }

        private static NumericUpDown Number(int x, int y, int min, int max, int step, int value)
        {
            int clamped = value < min ? min : (value > max ? max : value);
            return new NumericUpDown
            {
                Location = new Point(x, y),
                Width = 154,
                Minimum = min,
                Maximum = max,
                Increment = step,
                Value = clamped
            };
        }
    }

    // Allows inspecting recent translations with instant live search and overriding awkward ones into user-phrases.tsv.
    internal sealed class TranslationHistoryWindow : Form
    {
        private readonly Func<List<TranslationHistoryItem>> fetchHistory;
        private readonly Func<string, string, bool> saveOverride;
        private readonly ListView list;
        private readonly TextBox searchBox;
        private readonly TextBox sourceBox;
        private readonly TextBox translationBox;
        private readonly Label countLabel;
        private readonly Label statusLabel;
        private List<TranslationHistoryItem> allRows = new List<TranslationHistoryItem>();

        internal TranslationHistoryWindow(Func<List<TranslationHistoryItem>> fetchHistory, Func<string, string, bool> saveOverride)
        {
            this.fetchHistory = fetchHistory;
            this.saveOverride = saveOverride;

            Appearance.Style(this, "번역 기록 · 오역 즉석 수정", new Size(656, 516));
            ShowInTaskbar = false;
            MinimizeBox = false;

            Controls.Add(Appearance.Label("최근 번역된 문장을 검색·선택해 원하는 한국어로 바로 고칠 수 있어요.", 20, 14, 460, 22, 9.2f, Appearance.Muted));
            countLabel = Appearance.Label("", 484, 14, 152, 22, 8.8f, Appearance.Green);
            countLabel.TextAlign = ContentAlignment.MiddleRight;

            Controls.Add(Appearance.Label("검색", 20, 48, 42, 22, 9.0f, Appearance.Ink));
            searchBox = new TextBox { Bounds = new Rectangle(64, 44, 476, 26) };
            searchBox.TextChanged += delegate { ApplyFilter(); };
            var refreshBtn = Appearance.Button("새로고침", 548, 42, 88, false, 28);
            refreshBtn.Click += delegate { LoadRows(); };

            list = new ListView
            {
                Bounds = new Rectangle(20, 78, 616, 260),
                View = System.Windows.Forms.View.Details,
                FullRowSelect = true,
                GridLines = true,
                MultiSelect = false
            };
            list.Columns.Add("영어 원문", 260);
            list.Columns.Add("번역 결과", 256);
            list.Columns.Add("출처", 80);
            list.SelectedIndexChanged += delegate
            {
                if (list.SelectedItems.Count == 0) return;
                ListViewItem row = list.SelectedItems[0];
                sourceBox.Text = row.SubItems[0].Text;
                translationBox.Text = row.SubItems[1].Text;
                statusLabel.Text = "";
            };

            Controls.Add(Appearance.Label("원문", 20, 354, 68, 22, 9.2f, Appearance.Ink));
            sourceBox = new TextBox { Bounds = new Rectangle(92, 350, 544, 26) };

            Controls.Add(Appearance.Label("수정 번역", 20, 388, 68, 22, 9.2f, Appearance.Ink));
            translationBox = new TextBox { Bounds = new Rectangle(92, 384, 544, 26) };

            statusLabel = Appearance.Label("", 20, 422, 616, 24, 9f, Appearance.Green);

            var saveBtn = Appearance.Button("사용자 사전에 저장 & 즉시 반영", 316, 456, 240, true, 38);
            var closeBtn = Appearance.Button("닫기", 564, 456, 72, false, 38);
            closeBtn.DialogResult = DialogResult.Cancel;
            CancelButton = closeBtn;
            AcceptButton = saveBtn;

            saveBtn.Click += delegate
            {
                string src = sourceBox.Text.Trim();
                string tr = translationBox.Text.Trim();
                if (src.Length == 0 || tr.Length == 0)
                {
                    statusLabel.ForeColor = Appearance.Error;
                    statusLabel.Text = "원문과 수정할 한국어 번역을 모두 입력해 주세요.";
                    return;
                }
                if (saveOverride != null && saveOverride(src, tr))
                {
                    statusLabel.ForeColor = Appearance.Green;
                    statusLabel.Text = "저장 완료! user-phrases.tsv에 반영되어 다음 화면부터 즉시 적용됩니다.";
                    LoadRows();
                }
                else
                {
                    statusLabel.ForeColor = Appearance.Error;
                    statusLabel.Text = "사용자 사전에 저장하지 못했습니다.";
                }
            };

            Controls.AddRange(new Control[] { countLabel, searchBox, refreshBtn, list, sourceBox, translationBox, statusLabel, saveBtn, closeBtn });
            Appearance.ApplyDpiScale(this);
            LoadRows();
        }

        private void LoadRows()
        {
            allRows = fetchHistory != null ? fetchHistory() : new List<TranslationHistoryItem>();
            ApplyFilter();
        }

        private void ApplyFilter()
        {
            string query = (searchBox.Text ?? "").Trim();
            list.BeginUpdate();
            try
            {
                list.Items.Clear();
                int shown = 0;
                foreach (TranslationHistoryItem item in allRows)
                {
                    if (query.Length > 0 &&
                        item.Source.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0 &&
                        item.Translation.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                    var lvi = new ListViewItem(item.Source);
                    lvi.SubItems.Add(item.Translation);
                    lvi.SubItems.Add(item.Provider);
                    list.Items.Add(lvi);
                    shown++;
                }
                countLabel.Text = query.Length > 0
                    ? string.Format("검색 {0} / 전체 {1}건", shown, allRows.Count)
                    : string.Format("총 {0}건", allRows.Count);
            }
            finally { list.EndUpdate(); }
        }
    }

    internal sealed class DemoWindow : Form
    {
        internal DemoWindow()
        {
            Appearance.Style(this, "루미 영어 예제", new Size(524, 426));
            Font = new Font("Segoe UI", 12f);
            BackColor = Color.White;

            var title = Appearance.Label("Settings", 27, 18, 400, 48, 24, Appearance.Ink);
            title.Font = new Font("Segoe UI", 24f, FontStyle.Bold, GraphicsUnit.Pixel);
            Controls.Add(title);

            Controls.Add(Appearance.Label("Display language", 30, 80, 260, 28, 13, Appearance.Ink));
            var errLabel = Appearance.Label("Connection lost", 310, 82, 180, 26, 11.5f, Color.FromArgb(196, 43, 28));
            errLabel.Font = new Font("Segoe UI", 14f, FontStyle.Bold, GraphicsUnit.Pixel);
            Controls.Add(errLabel);

            Controls.Add(Appearance.Label("Notifications", 30, 120, 400, 28, 13, Appearance.Ink));
            Controls.Add(Appearance.Label("Restart the app to apply these changes.", 30, 160, 460, 28, 11f, Appearance.Ink));

            var check = Appearance.Label("Ready to save.", 30, 200, 240, 28, 11f, Appearance.Muted);
            var updated = Appearance.Label("Updated 2 hours ago", 280, 200, 210, 28, 10.5f, Color.FromArgb(120, 130, 136));

            var cta = Appearance.Button("Try GitLens Pro", 30, 246, 174, true, 38);
            cta.BackColor = Color.FromArgb(0, 122, 204);
            cta.FlatAppearance.BorderColor = Color.FromArgb(0, 122, 204);
            var link = Appearance.Label("Or sign in", 218, 254, 130, 26, 11f, Color.FromArgb(0, 102, 204));
            link.Font = new Font("Segoe UI", 14f, FontStyle.Underline, GraphicsUnit.Pixel);

            var save = Appearance.Button("Save changes", 30, 314, 176, true, 42);
            var cancel = Appearance.Button("Cancel", 220, 314, 118, false, 42);
            save.Font = new Font("Segoe UI", 14f, FontStyle.Bold, GraphicsUnit.Pixel);
            cancel.Font = new Font("Segoe UI", 14f, FontStyle.Regular, GraphicsUnit.Pixel);
            cta.Font = new Font("Segoe UI", 14f, FontStyle.Bold, GraphicsUnit.Pixel);
            save.Click += delegate { check.Text = "Changes saved."; };
            cancel.Click += delegate { check.Text = "Ready to save."; };
            Controls.AddRange(new Control[] { check, updated, cta, link, save, cancel });
            Appearance.ApplyDpiScale(this);
        }
    }
}
