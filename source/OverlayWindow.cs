using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;

namespace Lumi
{
    internal enum RegionDragAction
    {
        None = 0,
        Move = 1,
        ResizeW = 2,
        ResizeE = 3,
        ResizeN = 4,
        ResizeS = 5,
        ResizeNW = 6,
        ResizeNE = 7,
        ResizeSW = 8,
        ResizeSE = 9
    }

    internal sealed class OverlayWindow : Form
    {
        internal static readonly Color KeyColor = Color.Magenta;
        private static readonly Color EditTintColor = Color.FromArgb(14, 54, 44);
        private static readonly Color BorderDark = Color.FromArgb(17, 86, 69);
        private static readonly Color BorderBright = Color.FromArgb(74, 222, 128);
        private const int MinRegionWidth = 48;
        private const int MinRegionHeight = 28;
        private const int EdgeGrip = 8;
        private const int CornerGrip = 16;

        private const TextFormatFlags SingleLineFlags =
            TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;

        internal sealed class RenderItem
        {
            internal readonly Rectangle Area;
            internal readonly Color Background;
            internal readonly Color Foreground;
            internal readonly Font Font;
            internal readonly string[] Lines;
            internal readonly int LineHeight;
            internal readonly int LinePitch;
            internal readonly int TextOriginX;
            internal readonly int TextOriginY;
            internal readonly bool Center;
            internal readonly string FallbackText;
            internal readonly float OriginalFontSizePx;
            internal readonly bool PreferSingleLine;
            internal readonly int SafeBottomPad;
            // 2단계 정밀 보정: 배경이 고르지 않을 때(그라데이션) 단색 대신 칠하는 채움 그림. 없으면 단색.
            internal Bitmap Fill;
            // 2단계 정밀 보정: 작은 글자도 가장자리를 부드럽게 그린다(글자가 가림 상자 안에 다 들어올 때만 켠다)
            internal bool Smooth;

            internal RenderItem(Rectangle area, Color background, Color foreground, Font font,
                string[] lines, int lineHeight, int linePitch, int textOriginX, int textOriginY,
                bool center, string fallbackText, float originalFontSizePx = 0f,
                bool preferSingleLine = false, int safeBottomPad = 0)
            {
                Area = area;
                Background = background;
                Foreground = foreground;
                Font = font;
                Lines = lines;
                LineHeight = lineHeight;
                LinePitch = linePitch;
                TextOriginX = textOriginX;
                TextOriginY = textOriginY;
                Center = center;
                FallbackText = fallbackText;
                OriginalFontSizePx = originalFontSizePx;
                PreferSingleLine = preferSingleLine;
                SafeBottomPad = safeBottomPad;
            }
        }

        private sealed class CachedLayout
        {
            internal readonly int RelDrawX;
            internal readonly int RelDrawY;
            internal readonly int DrawWidth;
            internal readonly int DrawHeight;
            internal readonly float FontSize;
            internal readonly FontStyle Style;
            internal readonly string[] Lines;
            internal readonly int LineHeight;
            internal readonly int LinePitch;
            internal readonly int RelTextOriginX;
            internal readonly int RelTextOriginY;

            internal CachedLayout(int relDrawX, int relDrawY, int drawWidth, int drawHeight,
                float fontSize, FontStyle style, string[] lines, int lineHeight, int linePitch,
                int relTextOriginX, int relTextOriginY)
            {
                RelDrawX = relDrawX;
                RelDrawY = relDrawY;
                DrawWidth = drawWidth;
                DrawHeight = drawHeight;
                FontSize = fontSize;
                Style = style;
                Lines = lines;
                LineHeight = lineHeight;
                LinePitch = linePitch;
                RelTextOriginX = relTextOriginX;
                RelTextOriginY = relTextOriginY;
            }
        }

        private const int LayoutCacheLimit = 512;
        private readonly Dictionary<long, Font> fontPool = new Dictionary<long, Font>();
        private readonly Dictionary<string, CachedLayout> layoutCache = new Dictionary<string, CachedLayout>(StringComparer.Ordinal);
        private readonly Font editHintFont = new Font("Malgun Gothic", 9f, FontStyle.Bold);
        private readonly SolidBrush paintBrush = new SolidBrush(Color.Black);
        private readonly SolidBrush textBrush = new SolidBrush(Color.White);
        private readonly StringFormat gdiPlusLeftFormat;
        private readonly StringFormat gdiPlusCenterFormat;
        private List<RenderItem> renderItems = new List<RenderItem>();
        private Rectangle lastBounds;
        private int opacityPercent = 100;
        private float activeDpiScale = 1.0f;
        private bool showRegionBorder;
        private bool excludedFromCapture;
        private bool peekHidden;

        // Interactive move/resize state while Peek key is held in Region Capture mode.
        private bool regionEditMode;
        private bool editKeyHeld;
        private bool isDragging;
        private bool boundsModified;
        private RegionDragAction activeDrag;
        private Point dragStartCursor;
        private Rectangle dragStartBounds;

        // Smooth DWM-composited fade-in / gentle Stage 2 clarify transition (zero repaint cost).
        private readonly Timer fadeTimer = new Timer { Interval = 15 };
        private double fadeStartOpacity;
        private double fadeTargetOpacity;
        private int fadeStartTick;
        private int fadeDurationMs;
        private bool smoothFadeEnabled = true;
        // v5.3.41 옛 번역 서서히 지우기: 창 전체 투명도를 0 으로 내린 뒤 비운다. 그사이 새 번역이 오면 멈추고 새 번역을 띄운다.
        private bool fadingOut;
        private Action fadeOutDone;
        internal bool IsFadingOut { get { return fadingOut; } }

        internal event Action<Rectangle> RegionBoundsCommitted;
        // v5.3.33 [이동] 단추로 켠 옮기기 모드: 켜짐/꺼짐 알림, 끄는 동안 바뀌는 자리 알림(도구 막대가 따라옴)
        internal event Action<bool> RegionMoveModeChanged;
        internal event Action<Rectangle> RegionDragging;
        private bool buttonEditActive;
        internal bool IsButtonRegionEditing { get { return buttonEditActive && regionEditMode; } }

        // [이동] 단추: 단축키를 누르고 있지 않아도 영역을 끌어 옮기거나 모서리로 크기를 바꾼다.
        internal bool BeginButtonRegionEdit()
        {
            if (buttonEditActive || regionEditMode || !showRegionBorder || lastBounds.IsEmpty) return false;
            buttonEditActive = true;
            editKeyHeld = false;
            peekHidden = false;
            EnterRegionEditMode();
            Action<bool> h = RegionMoveModeChanged;
            if (h != null) h(true);
            return true;
        }

        // v5.3.42 [이동] 단추를 누른 채 끌기: 끌기 시작한 때의 영역 자리에서 (dx, dy) 만큼 옮긴다(화면 밖으로는 안 나감).
        private Rectangle buttonDragStart;
        internal void BeginButtonDrag()
        {
            if (!IsButtonRegionEditing) return;
            buttonDragStart = Bounds;
        }

        internal void ButtonDragBy(int dx, int dy)
        {
            if (!IsButtonRegionEditing || buttonDragStart.IsEmpty) return;
            Rectangle next = ApplyRegionDrag(buttonDragStart, RegionDragAction.Move, dx, dy, SystemInformation.VirtualScreen);
            if (next == Bounds) return;
            Bounds = next;
            boundsModified = true;
            Invalidate();
            Action<Rectangle> h = RegionDragging;
            if (h != null) h(next);
        }

        // commit=true 면 새 자리를 확정(다시 번역), false 면 처음 자리로 되돌림.
        internal void EndButtonRegionEdit(bool commit)
        {
            if (!buttonEditActive) return;
            buttonEditActive = false;
            if (regionEditMode) ExitRegionEditMode(commit);
            Action<bool> h = RegionMoveModeChanged;
            if (h != null) h(false);
        }

        internal OverlayWindow()
        {
            Text = "루미 번역 오버레이";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            BackColor = KeyColor;
            TransparencyKey = KeyColor;
            DoubleBuffered = true;

            gdiPlusLeftFormat = new StringFormat(StringFormat.GenericTypographic);
            gdiPlusLeftFormat.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces;
            gdiPlusLeftFormat.Trimming = StringTrimming.None;
            gdiPlusLeftFormat.Alignment = StringAlignment.Near;
            gdiPlusLeftFormat.LineAlignment = StringAlignment.Near;

            gdiPlusCenterFormat = new StringFormat(gdiPlusLeftFormat);
            gdiPlusCenterFormat.Alignment = StringAlignment.Center;

            fadeTimer.Tick += OnFadeTimerTick;
        }

        internal void SetSmoothFadeEnabled(bool enabled)
        {
            smoothFadeEnabled = enabled;
            if (!enabled) StopFadeToTarget();
        }

        private void StartOpacityFade(double fromOpacity, double toOpacity, int durationMs)
        {
            if (regionEditMode || !smoothFadeEnabled || durationMs <= 0)
            {
                fadeTimer.Stop();
                fadeDurationMs = 0;
                if (!regionEditMode && Math.Abs(Opacity - toOpacity) > 0.004)
                    Opacity = toOpacity;
                return;
            }
            fadeStartOpacity = Math.Max(0.0, Math.Min(1.0, fromOpacity));
            fadeTargetOpacity = Math.Max(0.0, Math.Min(1.0, toOpacity));
            fadeDurationMs = durationMs;
            fadeStartTick = Environment.TickCount;
            Opacity = fadeStartOpacity;
            if (!fadeTimer.Enabled) fadeTimer.Start();
        }

        private void StopFadeToTarget()
        {
            fadeTimer.Stop();
            fadeDurationMs = 0;
            if (!regionEditMode)
            {
                double target = opacityPercent / 100.0;
                if (Math.Abs(Opacity - target) > 0.004)
                    Opacity = target;
            }
        }

        // v5.3.41 옛 번역을 서서히 지운다(ms 동안 투명해진 뒤 비움). done 은 다 지운 뒤 할 일(없으면 null).
        //  페이드 끔·영역 상자 표시 중·이미 숨김이면 예전처럼 바로 지운다.
        internal void FadeOutThen(int durationMs, Action done)
        {
            if (fadingOut)
            {
                fadeOutDone = done; // 이미 사라지는 중이면 그대로 두고 끝난 뒤 할 일만 바꾼다
                return;
            }
            if (regionEditMode || buttonEditActive || !smoothFadeEnabled || durationMs <= 0 || !Visible ||
                peekHidden || showRegionBorder || renderItems.Count == 0 || Opacity <= 0.02)
            {
                ClearAndHide();
                if (done != null) done();
                return;
            }
            fadingOut = true;
            fadeOutDone = done;
            StartOpacityFade(Opacity, 0.0, durationMs);
        }

        internal void FadeOutAndClear(int durationMs) { FadeOutThen(durationMs, null); }

        // 사라지기를 그 자리에서 멈춘다(새 번역을 띄우기 직전). 끝난 뒤 할 일은 버린다.
        private void CancelFadeOut()
        {
            if (!fadingOut) return;
            fadingOut = false;
            fadeOutDone = null;
            fadeTimer.Stop();
            fadeDurationMs = 0;
        }

        private void FinishFadeOut()
        {
            Action done = fadeOutDone;
            fadingOut = false;
            fadeOutDone = null;
            ClearAndHide();
            if (done != null) done();
        }

        private void OnFadeTimerTick(object sender, EventArgs e)
        {
            if (regionEditMode || !Visible || fadeDurationMs <= 0)
            {
                fadeTimer.Stop();
                fadeDurationMs = 0;
                if (fadingOut) FinishFadeOut(); // 사라지는 중에 숨겨졌으면 바로 비운다
                return;
            }
            int elapsed = unchecked(Environment.TickCount - fadeStartTick);
            double t = elapsed >= fadeDurationMs ? 1.0 : Math.Max(0.0, (double)elapsed / fadeDurationMs);
            // Smooth cubic ease-out so text settles gently without abrupt popping.
            double eased = 1.0 - Math.Pow(1.0 - t, 3.0);
            double nextOp = fadeStartOpacity + (fadeTargetOpacity - fadeStartOpacity) * eased;
            if (nextOp < 0.0) nextOp = 0.0;
            if (nextOp > 1.0) nextOp = 1.0;
            Opacity = nextOp;
            if (t >= 1.0)
            {
                fadeTimer.Stop();
                fadeDurationMs = 0;
                if (fadingOut) FinishFadeOut();
            }
        }

        internal bool ExcludedFromCapture { get { return excludedFromCapture; } }
        // 사라지는 중인 옛 번역은 '보여 줄 내용'으로 치지 않는다(다시 띄우거나 지우기를 되풀이하지 않게)
        internal bool HasContent { get { return !fadingOut && (renderItems.Count > 0 || showRegionBorder); } }
        // v6.0.3 영역 테두리는 빼고, 번역 글이 화면에 있는지만 본다
        internal bool HasTranslations { get { return !fadingOut && renderItems.Count > 0; } }
        internal bool ShowingRegionBorder { get { return showRegionBorder && Visible; } }
        internal bool IsRegionEditing { get { return regionEditMode; } }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams parameters = base.CreateParams;
                parameters.ExStyle |= 0x00000008 | 0x00080000 | 0x00000020 | 0x08000000 | 0x00000080;
                return parameters;
            }
        }

        protected override void WndProc(ref Message m)
        {
            const int WM_MOUSEACTIVATE = 0x0021;
            const int MA_NOACTIVATE = 3;
            if (!regionEditMode && m.Msg == WM_MOUSEACTIVATE)
            {
                m.Result = new IntPtr(MA_NOACTIVATE);
                return;
            }
            base.WndProc(ref m);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Opacity = regionEditMode ? 0.30 : opacityPercent / 100.0;
            Native.SetClickThrough(Handle, !regionEditMode);
            excludedFromCapture = Native.SetWindowDisplayAffinity(Handle, Native.WDA_EXCLUDEFROMCAPTURE);
        }

        internal void SetOpacityPercent(int percent)
        {
            int clamped = percent < 20 ? 20 : (percent > 100 ? 100 : percent);
            opacityPercent = clamped;
            if (regionEditMode) return;
            double target = clamped / 100.0;
            if (fadeTimer.Enabled)
            {
                if (!fadingOut) fadeTargetOpacity = target; // 사라지는 중이면 목표(0)를 바꾸지 않는다
                return;
            }
            if (Math.Abs(Opacity - target) > 0.004)
            {
                Opacity = target;
                if (IsHandleCreated)
                    excludedFromCapture = Native.SetWindowDisplayAffinity(Handle, Native.WDA_EXCLUDEFROMCAPTURE);
            }
        }

        // Handles Peek / Menu hiding. In Region Capture mode, holding Peek switches into interactive
        // translucent move/resize mode so the user can view original text and drag/resize the box directly.
        internal void SetPeekState(bool hideTranslations, bool allowRegionEdit)
        {
            // [이동] 단추로 옮기는 중에는 원문 보기 키·메뉴가 옮기기 모드를 끊지 않는다.
            if (buttonEditActive) return;
            if (allowRegionEdit && hideTranslations && showRegionBorder && !lastBounds.IsEmpty)
            {
                editKeyHeld = true;
                peekHidden = false;
                if (!regionEditMode) EnterRegionEditMode();
                return;
            }

            editKeyHeld = false;
            if (regionEditMode)
            {
                // Keep drag alive until mouse button is released so releasing the hotkey mid-drag never snaps back.
                if (isDragging && !hideTranslations) return;
                ExitRegionEditMode(!hideTranslations);
                if (!hideTranslations) return;
            }

            if (peekHidden == hideTranslations) return;
            peekHidden = hideTranslations;
            if (peekHidden)
            {
                if (Visible) Hide();
            }
            else if (HasContent && !lastBounds.IsEmpty)
            {
                Bounds = lastBounds;
                StopFadeToTarget(); // v6.0.4 서서히 나타나던 중에 숨겼으면 흐린 채로 멈춰 있다 → 제 투명도로
                if (!Visible) Show();
                Invalidate();
            }
        }

        private void EnterRegionEditMode()
        {
            regionEditMode = true;
            isDragging = false;
            boundsModified = false;
            activeDrag = RegionDragAction.None;
            Bounds = lastBounds;
            TransparencyKey = Color.Empty;
            BackColor = EditTintColor;
            Opacity = 0.30;
            if (!Visible) Show();
            Native.SetClickThrough(Handle, false);
            excludedFromCapture = Native.SetWindowDisplayAffinity(Handle, Native.WDA_EXCLUDEFROMCAPTURE);
            Invalidate();
        }

        private void ExitRegionEditMode(bool allowCommit)
        {
            if (!regionEditMode) return;
            Rectangle finalBounds = Bounds;
            bool changed = allowCommit && boundsModified && finalBounds != lastBounds;

            regionEditMode = false;
            isDragging = false;
            boundsModified = false;
            activeDrag = RegionDragAction.None;
            Capture = false;
            Cursor = Cursors.Default;

            if (IsHandleCreated) Native.SetClickThrough(Handle, true);
            BackColor = KeyColor;
            TransparencyKey = KeyColor;
            Opacity = opacityPercent / 100.0;
            if (IsHandleCreated)
                excludedFromCapture = Native.SetWindowDisplayAffinity(Handle, Native.WDA_EXCLUDEFROMCAPTURE);

            if (changed)
            {
                lastBounds = finalBounds;
                renderItems = new List<RenderItem>();
                Invalidate();
                Action<Rectangle> handler = RegionBoundsCommitted;
                if (handler != null) handler(finalBounds);
            }
            else
            {
                Bounds = lastBounds;
                Invalidate();
            }
        }

        internal void ClearAndHide()
        {
            fadeTimer.Stop();
            fadeDurationMs = 0;
            fadingOut = false;
            fadeOutDone = null;
            if (buttonEditActive) EndButtonRegionEdit(false);
            if (regionEditMode) ExitRegionEditMode(false);
            renderItems = new List<RenderItem>();
            lastBounds = Rectangle.Empty;
            showRegionBorder = false;
            peekHidden = false;
            editKeyHeld = false;
            if (Visible) Hide();
        }

        internal void ShowRegionFrame(Rectangle bounds, int overlayOpacity)
        {
            if (regionEditMode || bounds.Width < 16 || bounds.Height < 16) return;
            if (fadingOut) { CancelFadeOut(); StopFadeToTarget(); }
            SetOpacityPercent(overlayOpacity);
            lastBounds = bounds;
            showRegionBorder = true;
            renderItems = new List<RenderItem>();
            if (peekHidden)
            {
                if (Visible) Hide();
                return;
            }
            Bounds = bounds;
            if (!Visible) Show();
            if (IsHandleCreated) Native.KeepTopMostNoActivate(Handle);
            Invalidate();
        }

        internal void EnsureRegionBorderVisible(Rectangle bounds, int overlayOpacity)
        {
            if (regionEditMode || peekHidden || bounds.Width < 16 || bounds.Height < 16) return;
            if (fadingOut) { CancelFadeOut(); StopFadeToTarget(); }
            SetOpacityPercent(overlayOpacity);
            bool changed = !showRegionBorder || lastBounds != bounds || Bounds != bounds || !Visible;
            lastBounds = bounds;
            showRegionBorder = true;
            if (Bounds != bounds) Bounds = bounds;
            if (!Visible) Show();
            if (IsHandleCreated) Native.KeepTopMostNoActivate(Handle);
            if (changed) Invalidate();
        }

        // isRefined = 방금 정밀 번역을 마쳤다(새로 밝히는 효과를 넣는다)
        // keepRefinedLook = 정밀 번역을 마친 화면에서 일부만 고쳤다(정밀 번역과 같은 모양으로 그리되 효과는 넣지 않는다)
        internal void Present(Rectangle bounds, List<TextPatch> items, int fontLimit, int overlayOpacity,
            bool regionBorder = false, bool matchOriginalStyle = true, float dpiScale = 1.0f, bool isRefined = false,
            bool keepRefinedLook = false)
        {
            bool empty = items == null || items.Count == 0;
            if (regionEditMode)
            {
                // v6.0.4 영역을 옮기는 동안 끝난 번역은 버리지 않고 담아 둔다. 자리를 바꾸지 않고 끝내면 그대로 보인다.
                //  (전에는 버려 놓고 띄운 것으로 쳐서, 옮기기를 그만둔 뒤에도 옛 번역이 남았다)
                if (bounds == lastBounds)
                {
                    activeDpiScale = ClampDpi(dpiScale);
                    List<RenderItem> kept = empty ? new List<RenderItem>() : BuildRenderLayout(items, fontLimit, matchOriginalStyle, isRefined || keepRefinedLook, bounds.Size);
                    ReleaseFills(renderItems, kept);
                    renderItems = kept;
                }
                return;
            }
            if (empty && !regionBorder)
            {
                ClearAndHide();
                return;
            }
            // v5.3.41 옛 번역이 사라지는 중이면 멈추고, 지금 투명도에서 새 번역을 서서히 띄운다
            bool wasFadingOut = fadingOut && Visible;
            double fadeFrom = Opacity;
            CancelFadeOut();
            SetOpacityPercent(overlayOpacity);
            activeDpiScale = ClampDpi(dpiScale);
            bool wasFreshAppearance = !Visible || renderItems.Count == 0 || wasFadingOut;
            bool borderChanged = showRegionBorder != regionBorder;
            bool boundsChanged = !Visible || lastBounds != bounds || Bounds != bounds;
            lastBounds = bounds;
            showRegionBorder = regionBorder;
            List<RenderItem> nextItems = empty ? new List<RenderItem>() : BuildRenderLayout(items, fontLimit, matchOriginalStyle, isRefined || keepRefinedLook, bounds.Size);
            bool itemsUnchanged = !boundsChanged && !borderChanged && AreRenderItemsEqual(renderItems, nextItems);
            ReleaseFills(renderItems, nextItems);
            renderItems = nextItems;
            if (peekHidden)
            {
                if (wasFadingOut) StopFadeToTarget(); // 원문 보기를 놓으면 제 투명도로 보이게
                if (Visible) Hide();
                return;
            }
            if (Bounds != bounds) Bounds = bounds;
            double targetOp = opacityPercent / 100.0;
            if (!Visible)
            {
                if (smoothFadeEnabled && !empty)
                {
                    Opacity = 0.0;
                    Show();
                    if (IsHandleCreated)
                    {
                        Native.ShowTopMostNoActivate(Handle, bounds);
                        excludedFromCapture = Native.SetWindowDisplayAffinity(Handle, Native.WDA_EXCLUDEFROMCAPTURE);
                    }
                    Invalidate();
                    StartOpacityFade(0.0, targetOp, 220);
                    return;
                }
                Show();
                if (IsHandleCreated) Native.ShowTopMostNoActivate(Handle, bounds);
            }
            else if (regionBorder && IsHandleCreated)
            {
                Native.KeepTopMostNoActivate(Handle);
            }
            if (!itemsUnchanged)
            {
                Invalidate();
                if (smoothFadeEnabled && !empty)
                {
                    if (wasFadingOut)
                        StartOpacityFade(Math.Min(fadeFrom, targetOp), targetOp, 220);
                    else if (wasFreshAppearance)
                        StartOpacityFade(0.05, targetOp, 220);
                    else if (isRefined)
                        StartOpacityFade(targetOp * 0.62, targetOp, 180);
                }
                else if (wasFadingOut) StopFadeToTarget();
            }
            else if (wasFadingOut)
            {
                // 같은 번역이 다시 왔으면 사라지던 것을 되돌린다
                if (smoothFadeEnabled) StartOpacityFade(Math.Min(fadeFrom, targetOp), targetOp, 160);
                else StopFadeToTarget();
            }
        }

        private static float ClampDpi(float scale)
        {
            return scale < 1.0f ? 1.0f : (scale > 2.5f ? 2.5f : scale);
        }

        // 더는 쓰지 않는 채움 그림을 치운다
        private static void ReleaseFills(List<RenderItem> old, List<RenderItem> next)
        {
            if (old == null || ReferenceEquals(old, next)) return;
            for (int i = 0; i < old.Count; i++)
            {
                Bitmap fill = old[i].Fill;
                if (fill == null) continue;
                old[i].Fill = null;
                try { fill.Dispose(); } catch { }
            }
        }

        private static bool AreRenderItemsEqual(List<RenderItem> a, List<RenderItem> b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null || a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
            {
                RenderItem x = a[i];
                RenderItem y = b[i];
                if (x.Area != y.Area || x.Background != y.Background || x.Foreground != y.Foreground ||
                    x.TextOriginX != y.TextOriginX || x.TextOriginY != y.TextOriginY ||
                    x.LinePitch != y.LinePitch || x.Center != y.Center ||
                    (x.Fill == null) != (y.Fill == null) || x.Smooth != y.Smooth ||
                    !ReferenceEquals(x.Font, y.Font) ||
                    !string.Equals(x.FallbackText, y.FallbackText, StringComparison.Ordinal))
                    return false;
            }
            return true;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (!regionEditMode || e.Button != MouseButtons.Left) return;
            activeDrag = HitTestDragAction(e.Location, ClientSize);
            if (activeDrag == RegionDragAction.None) activeDrag = RegionDragAction.Move;
            isDragging = true;
            dragStartCursor = Cursor.Position;
            dragStartBounds = Bounds;
            Capture = true;
            Cursor = CursorForAction(activeDrag);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!regionEditMode) return;
            if (!isDragging)
            {
                Cursor = CursorForAction(HitTestDragAction(e.Location, ClientSize));
                return;
            }

            Point cur = Cursor.Position;
            Rectangle next = ApplyRegionDrag(dragStartBounds, activeDrag,
                cur.X - dragStartCursor.X, cur.Y - dragStartCursor.Y, SystemInformation.VirtualScreen);
            if (next != Bounds)
            {
                Bounds = next;
                boundsModified = true;
                Invalidate();
                if (buttonEditActive)
                {
                    Action<Rectangle> h = RegionDragging;
                    if (h != null) h(next);
                }
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (!regionEditMode || e.Button != MouseButtons.Left) return;
            isDragging = false;
            activeDrag = RegionDragAction.None;
            Capture = false;
            if (!editKeyHeld && !buttonEditActive) ExitRegionEditMode(true);
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (regionEditMode && isDragging && !Capture)
            {
                isDragging = false;
                activeDrag = RegionDragAction.None;
                if (!editKeyHeld && !buttonEditActive) ExitRegionEditMode(true);
            }
        }

        private static RegionDragAction HitTestDragAction(Point local, Size size)
        {
            bool rightCorner = local.X >= size.Width - CornerGrip && local.Y >= size.Height - CornerGrip;
            if (rightCorner) return RegionDragAction.ResizeSE;

            bool left = local.X <= EdgeGrip;
            bool right = local.X >= size.Width - EdgeGrip;
            bool top = local.Y <= EdgeGrip;
            bool bottom = local.Y >= size.Height - EdgeGrip;

            if (top && left) return RegionDragAction.ResizeNW;
            if (top && right) return RegionDragAction.ResizeNE;
            if (bottom && left) return RegionDragAction.ResizeSW;
            if (bottom && right) return RegionDragAction.ResizeSE;
            if (left) return RegionDragAction.ResizeW;
            if (right) return RegionDragAction.ResizeE;
            if (top) return RegionDragAction.ResizeN;
            if (bottom) return RegionDragAction.ResizeS;
            return RegionDragAction.Move;
        }

        private static Cursor CursorForAction(RegionDragAction action)
        {
            switch (action)
            {
                case RegionDragAction.ResizeNW:
                case RegionDragAction.ResizeSE: return Cursors.SizeNWSE;
                case RegionDragAction.ResizeNE:
                case RegionDragAction.ResizeSW: return Cursors.SizeNESW;
                case RegionDragAction.ResizeW:
                case RegionDragAction.ResizeE: return Cursors.SizeWE;
                case RegionDragAction.ResizeN:
                case RegionDragAction.ResizeS: return Cursors.SizeNS;
                default: return Cursors.SizeAll;
            }
        }

        internal static Rectangle ApplyRegionDrag(Rectangle start, RegionDragAction action, int dx, int dy, Rectangle limits)
        {
            int left = start.Left;
            int top = start.Top;
            int right = start.Right;
            int bottom = start.Bottom;

            if (action == RegionDragAction.Move)
            {
                int w = start.Width;
                int h = start.Height;
                int nx = Clamp(start.Left + dx, limits.Left, Math.Max(limits.Left, limits.Right - w));
                int ny = Clamp(start.Top + dy, limits.Top, Math.Max(limits.Top, limits.Bottom - h));
                return new Rectangle(nx, ny, w, h);
            }

            if (action == RegionDragAction.ResizeW || action == RegionDragAction.ResizeNW || action == RegionDragAction.ResizeSW)
                left = Clamp(start.Left + dx, limits.Left, start.Right - MinRegionWidth);
            if (action == RegionDragAction.ResizeE || action == RegionDragAction.ResizeNE || action == RegionDragAction.ResizeSE)
                right = Clamp(start.Right + dx, start.Left + MinRegionWidth, limits.Right);
            if (action == RegionDragAction.ResizeN || action == RegionDragAction.ResizeNW || action == RegionDragAction.ResizeNE)
                top = Clamp(start.Top + dy, limits.Top, start.Bottom - MinRegionHeight);
            if (action == RegionDragAction.ResizeS || action == RegionDragAction.ResizeSW || action == RegionDragAction.ResizeSE)
                bottom = Clamp(start.Bottom + dy, start.Top + MinRegionHeight, limits.Bottom);

            return Rectangle.FromLTRB(left, top, right, bottom);
        }

        private Font GetFont(float pixelSize, FontStyle style)
        {
            // Snap small Hangul (<=16px @ 100%, scaled cleanly for 4K High-DPI) to exact integer pixel heights.
            float snapped = pixelSize <= 16.0f * activeDpiScale ? (float)Math.Round(pixelSize) : pixelSize;
            int halfPx = Math.Max(18, Math.Min(256, (int)Math.Round(snapped * 2f)));
            long key = ((long)(uint)halfPx << 4) | (long)((uint)style & 0xFu);
            Font font;
            if (!fontPool.TryGetValue(key, out font))
            {
                font = new Font("Malgun Gothic", halfPx * 0.5f, style, GraphicsUnit.Pixel);
                fontPool[key] = font;
            }
            return font;
        }

        internal List<RenderItem> BuildLayoutForTest(List<TextPatch> items, Size canvasSize, int maxFont, bool isRefined)
        {
            return BuildRenderLayout(items, maxFont, true, isRefined, canvasSize);
        }

        // Matches original glyph size & emphasis (bold/underline/color) first in 0.5px steps, expanding into
        // verified blank margins when Korean text is slightly wider so font size does not shrink unnecessarily.
        // In Stage 2 (isRefined), runs a dedicated post-AI screen optimization pass that re-verifies font sizes,
        // collisions, window edges, column typography consistency, and row/column pixel grid alignment.
        private List<RenderItem> BuildRenderLayout(List<TextPatch> items, int maxFont, bool matchOriginalStyle,
            bool isRefined = false, Size canvasSize = default(Size))
        {
            var layout = new List<RenderItem>(items.Count);
            if (layoutCache.Count > LayoutCacheLimit) layoutCache.Clear();

            Graphics graphics = null;
            try
            {
                var unlimited = new Size(int.MaxValue, int.MaxValue);
                foreach (TextPatch item in items)
                {
                    if (item.Area.Width < 6 || item.Area.Height < 6 || string.IsNullOrEmpty(item.Text)) continue;

                    TextStyle st = matchOriginalStyle ? item.Style : null;
                    Color fg = st != null ? st.Foreground : ChooseTextColor(item.Background);
                    FontStyle fontStyle = FontStyle.Regular;
                    if (st != null)
                    {
                        if (st.IsBold) fontStyle |= FontStyle.Bold;
                        if (st.IsUnderline) fontStyle |= FontStyle.Underline;
                    }

                    bool center = st != null ? st.CenterAligned : false;
                    bool preferSingleLine = item.LineCount <= 1;
                    Rectangle anchor = (st != null && !st.InkBounds.IsEmpty) ? st.InkBounds : item.Area;
                    Rectangle room = UsableRoom(item, center);
                    int fontTargetHalf = (st != null && st.FontSizePx >= 8f) ? (int)Math.Round(st.FontSizePx * 2f) : 0;
                    int measuredPitch = st != null ? st.MeasuredLinePitch : 0;

                    // Compute verified safe blank space below single-line items (width >= 85px) and multi-line paragraphs (Stage 2)
                    // so translated Korean keeps its full harmonized font size instead of shrinking awkwardly.
                    int safeBotExpand = 0;
                    if (st != null && st.RawBottomPad >= 6 && !center && item.Area.Width >= 85 &&
                        (preferSingleLine || isRefined))
                    {
                        Rectangle expCheck = item.ExpandedArea.Width > item.Area.Width ? item.ExpandedArea : item.Area;
                        int maxClear = st.RawBottomPad;
                        for (int j = 0; j < items.Count; j++)
                        {
                            TextPatch other = items[j];
                            if (ReferenceEquals(other, item)) continue;
                            if (other.Area.Right <= expCheck.Left + 2 || other.Area.Left >= expCheck.Right - 2) continue;
                            if (other.Area.Top >= expCheck.Bottom)
                                maxClear = Math.Min(maxClear, Math.Max(0, other.Area.Top - expCheck.Bottom - 2));
                        }
                        safeBotExpand = maxClear;
                    }

                    string cacheKey = BuildLayoutCacheKey(item, anchor, fontTargetHalf, measuredPitch, fontStyle, center, preferSingleLine, maxFont, safeBotExpand, isRefined);
                    CachedLayout cached;
                    if (layoutCache.TryGetValue(cacheKey, out cached))
                    {
                        var cachedDrawArea = new Rectangle(
                            item.Area.X + cached.RelDrawX,
                            Math.Max(0, item.Area.Y + cached.RelDrawY),
                            cached.DrawWidth,
                            cached.DrawHeight);
                        int cachedTextX = item.Area.X + cached.RelTextOriginX;
                        int cachedTextY = Math.Max(cachedDrawArea.Top, item.Area.Y + cached.RelTextOriginY);
                        Font cachedFont = GetFont(cached.FontSize, cached.Style);
                        layout.Add(new RenderItem(cachedDrawArea, item.Background, fg, cachedFont, cached.Lines,
                            cached.LineHeight, cached.LinePitch, cachedTextX, cachedTextY, center, item.Text,
                            st != null ? st.FontSizePx : cached.FontSize, preferSingleLine, safeBotExpand));
                        continue;
                    }

                    if (graphics == null) graphics = CreateGraphics();

                    Rectangle drawArea = item.Area;
                    float bestSize = 7f;
                    string[] bestLines = null;
                    int bestLineHeight = 10;

                    if (st != null && st.FontSizePx >= 8f)
                    {
                        int targetHalf = Clamp(fontTargetHalf, 16, maxFont * 2);
                        float target = targetHalf * 0.5f;
                        Font targetFont = GetFont(target, fontStyle);
                        int lh = Math.Max(1, TextRenderer.MeasureText(graphics, "한글", targetFont, unlimited, SingleLineFlags).Height);
                        int effectiveHeight = preferSingleLine ? Math.Max(item.Area.Height, lh) : item.Area.Height;

                        // Fast-path 1: optically matched original size fits inside original tight box.
                        string[] fitOriginal = WrapText(graphics, item.Text, targetFont, item.Area.Width, effectiveHeight, lh, preferSingleLine);
                        if (fitOriginal != null)
                        {
                            bestSize = target;
                            bestLines = fitOriginal;
                            bestLineHeight = lh;
                        }
                        else if (room.Width > item.Area.Width)
                        {
                            // Fast-path 2: keep optically matched font size by expanding gently into verified same-color margin.
                            string[] fitExpanded = WrapText(graphics, item.Text, targetFont, room.Width, effectiveHeight, lh, preferSingleLine);
                            if (fitExpanded != null)
                            {
                                bestSize = target;
                                bestLines = fitExpanded;
                                bestLineHeight = lh;
                                int neededW = MeasureMaxLineWidth(graphics, fitExpanded, targetFont) + 4;
                                drawArea = TrimExpandedArea(item.Area, room, neededW, effectiveHeight, center);
                            }
                        }

                        // Stage 2 Fast-path 2b: for settled multi-line AI paragraphs, expand gently into verified blank space below
                        // before shrinking so all body paragraphs keep one clean uniform font size.
                        if (bestLines == null && isRefined && !preferSingleLine && safeBotExpand >= 6)
                        {
                            Rectangle baseBox = room;
                            int availH = baseBox.Height + safeBotExpand;
                            string[] fitMultiBot = WrapText(graphics, item.Text, targetFont, baseBox.Width, availH, lh, false);
                            if (fitMultiBot != null)
                            {
                                bestSize = target;
                                bestLines = fitMultiBot;
                                bestLineHeight = lh;
                                int neededW = MeasureMaxLineWidth(graphics, fitMultiBot, targetFont) + 6;
                                int neededH = Math.Min(availH, Math.Max(baseBox.Height, lh * fitMultiBot.Length + 6));
                                Rectangle horizTrim = TrimExpandedArea(item.Area, baseBox, neededW, baseBox.Height, center);
                                drawArea = new Rectangle(horizTrim.X, baseBox.Top, horizTrim.Width, neededH);
                            }
                        }

                        // Fallback: shrink smoothly below target while keeping Hangul crisp (>= 9px @ 100%, scaled for 4K DPI).
                        if (bestLines == null)
                        {
                            Rectangle fallbackArea = room;
                            int minHalfPx = Math.Max(18, (int)Math.Round(18f * activeDpiScale));
                            int lo = minHalfPx, hi = Math.Max(minHalfPx, targetHalf - 1);
                            while (lo <= hi)
                            {
                                int midHalf = (lo + hi) / 2;
                                float midPx = midHalf * 0.5f;
                                Font font = GetFont(midPx, fontStyle);
                                int midLh = Math.Max(1, TextRenderer.MeasureText(graphics, "한글", font, unlimited, SingleLineFlags).Height);
                                int tryH = preferSingleLine ? Math.Max(fallbackArea.Height, midLh) : fallbackArea.Height;
                                string[] wrapped = WrapText(graphics, item.Text, font, fallbackArea.Width, tryH, midLh, preferSingleLine);
                                if (wrapped != null)
                                {
                                    bestSize = midPx;
                                    bestLines = wrapped;
                                    bestLineHeight = midLh;
                                    lo = midHalf + 1;
                                }
                                else hi = midHalf - 1;
                            }
                            if (bestLines != null && fallbackArea.Width > item.Area.Width)
                            {
                                int neededW = MeasureMaxLineWidth(graphics, bestLines, GetFont(bestSize, fontStyle)) + 6;
                                drawArea = TrimExpandedArea(item.Area, fallbackArea, neededW, fallbackArea.Height, center);
                            }
                            else
                            {
                                drawArea = fallbackArea;
                            }

                            // Prevent isolated shrinking lines: if a wide single-line Korean translation had to shrink >15%
                            // below the page's harmonized font size and verified blank background exists below, wrap into 2 clean lines.
                            if (preferSingleLine && safeBotExpand >= 6 && target >= 11.5f &&
                                (bestLines == null || bestSize < target * 0.85f))
                            {
                                int availTwoLineH = fallbackArea.Height + safeBotExpand;
                                int minWrapHalf = Math.Max((int)Math.Ceiling((bestSize + 1.0f) * 2f), (int)Math.Floor(target * 0.88f * 2f));
                                for (int tryHalf = targetHalf; tryHalf >= minWrapHalf; tryHalf--)
                                {
                                    float tryPx = tryHalf * 0.5f;
                                    Font tryFont = GetFont(tryPx, fontStyle);
                                    int tryLh = Math.Max(1, TextRenderer.MeasureText(graphics, "한글", tryFont, unlimited, SingleLineFlags).Height);
                                    if (tryLh * 2 > availTwoLineH) continue;
                                    string[] wrapped2 = WrapText(graphics, item.Text, tryFont, fallbackArea.Width, availTwoLineH, tryLh, false);
                                    if (wrapped2 != null && wrapped2.Length <= 2)
                                    {
                                        bestSize = tryPx;
                                        bestLines = wrapped2;
                                        bestLineHeight = tryLh;
                                        int neededW = MeasureMaxLineWidth(graphics, wrapped2, tryFont) + 6;
                                        int neededH = Math.Min(availTwoLineH, Math.Max(fallbackArea.Height, tryLh * wrapped2.Length + 4));
                                        Rectangle horizTrim = TrimExpandedArea(item.Area, fallbackArea, neededW, fallbackArea.Height, center);
                                        drawArea = new Rectangle(horizTrim.X, fallbackArea.Top, horizTrim.Width, neededH);
                                        break;
                                    }
                                }
                            }
                        }
                    }
                    else
                    {
                        int upperBound = item.LineCount > 1 ? item.Area.Height / item.LineCount : item.Area.Height;
                        int hi = Math.Max(14, Math.Min(maxFont * 2, upperBound * 2));
                        int lo = 14;
                        while (lo <= hi)
                        {
                            int midHalf = (lo + hi) / 2;
                            float midPx = midHalf * 0.5f;
                            Font font = GetFont(midPx, fontStyle);
                            int lineHeight = Math.Max(1, TextRenderer.MeasureText(graphics, "한글", font, unlimited, SingleLineFlags).Height);
                            int tryH = preferSingleLine ? Math.Max(item.Area.Height, lineHeight) : item.Area.Height;
                            string[] wrapped = WrapText(graphics, item.Text, font, item.Area.Width, tryH, lineHeight, preferSingleLine);
                            if (wrapped != null)
                            {
                                bestSize = midPx;
                                bestLines = wrapped;
                                bestLineHeight = lineHeight;
                                lo = midHalf + 1;
                            }
                            else hi = midHalf - 1;
                        }
                    }

                    Font chosen = GetFont(bestSize, fontStyle);

                    // Compute exact pixel X/Y alignment anchored to original InkBounds so text never shifts or clips.
                    int textOriginX = drawArea.X;
                    if (!center && bestLines != null && drawArea.X >= item.Area.X && anchor.X >= drawArea.X)
                    {
                        int maxLineW = MeasureMaxLineWidth(graphics, bestLines, chosen);
                        if (anchor.X + maxLineW <= drawArea.Right + 2)
                            textOriginX = anchor.X;
                    }

                    int linePitch = bestLineHeight;
                    int textOriginY = drawArea.Y;
                    if (bestLines != null && bestLines.Length == 1)
                    {
                        // 원문이 여러 줄인데 한글이 한 줄로 끝나면, 칸 한가운데가 아니라 '첫 줄 자리'에 맞춘다
                        // (문서처럼 위에서부터 읽히고, 남는 자리는 아래쪽 여백이 된다)
                        int firstLineH = item.LineCount > 1
                            ? Math.Max(bestLineHeight, measuredPitch > 0 ? Math.Min(measuredPitch, anchor.Height) : anchor.Height / item.LineCount)
                            : anchor.Height;
                        int anchorCenterY = anchor.Top + firstLineH / 2;
                        int idealY = Math.Max(0, anchorCenterY - bestLineHeight / 2);
                        int neededTop = Math.Min(drawArea.Top, idealY);
                        int neededBottom = Math.Max(drawArea.Bottom, idealY + bestLineHeight);
                        // Scale safe vertical cover expansion proportionally for large headings (up to 16px per side)
                        // while strictly respecting adjacent patches so Malgun Gothic ascenders/descenders NEVER clip!
                        int extraHalf = Math.Min(16, Math.Max(4, (bestLineHeight - drawArea.Height + 1) / 2 + 2));
                        int topFloor = Math.Max(0, drawArea.Top - extraHalf);
                        int botCeil = drawArea.Bottom + extraHalf;
                        for (int j = 0; j < items.Count; j++)
                        {
                            TextPatch other = items[j];
                            if (ReferenceEquals(other, item)) continue;
                            if (other.Area.Right <= drawArea.Left + 2 || other.Area.Left >= drawArea.Right - 2) continue;
                            if (other.Area.Bottom <= drawArea.Top)
                                topFloor = Math.Max(topFloor, other.Area.Bottom + 1);
                            else if (other.Area.Top >= drawArea.Bottom)
                                botCeil = Math.Min(botCeil, other.Area.Top - 1);
                        }
                        int clampedTop = Math.Max(topFloor, neededTop);
                        int clampedBottom = Math.Min(Math.Max(drawArea.Bottom, botCeil), neededBottom);
                        drawArea = Rectangle.FromLTRB(drawArea.Left, clampedTop, drawArea.Right, Math.Max(clampedTop + 1, clampedBottom));

                        // If adjacent patches prevented full vertical expansion and Hangul line height still exceeds drawArea,
                        // gently step font size down so zero top/bottom strokes ever clip vertically!
                        // 2단계 정밀 보정: 한글 글꼴의 줄 높이(글자 크기의 1.33배)는 글자 위아래에 빈 띠를 품고 있다.
                        // 줄 간격이 좁은 제목(글자 크기의 1.2배쯤)에서는 그 빈 띠가 칸 밖으로 나가도 글자가 잘리거나 겹치지 않으므로,
                        // 줄 높이의 14% 까지는 넘쳐도 글자 크기를 줄이지 않는다(1단계는 1픽셀 그대로).
                        int lineSlack = isRefined ? Math.Max(1, (int)Math.Round(bestLineHeight * 0.14)) : 1;
                        if (bestLineHeight > drawArea.Height + lineSlack && bestSize > 9.5f)
                        {
                            int fitHalf = (int)Math.Round(bestSize * 2f) - 1;
                            int minFitHalf = Math.Max(18, (int)Math.Round(18f * activeDpiScale));
                            while (fitHalf >= minFitHalf)
                            {
                                float tryPx = fitHalf * 0.5f;
                                Font tryF = GetFont(tryPx, fontStyle);
                                int tryLh = Math.Max(1, TextRenderer.MeasureText(graphics, "한글", tryF, unlimited, SingleLineFlags).Height);
                                int trySlack = isRefined ? Math.Max(1, (int)Math.Round(tryLh * 0.14)) : 1;
                                if (tryLh <= drawArea.Height + trySlack)
                                {
                                    bestSize = tryPx;
                                    chosen = tryF;
                                    bestLineHeight = tryLh;
                                    linePitch = tryLh;
                                    idealY = Math.Max(0, anchorCenterY - bestLineHeight / 2);
                                    break;
                                }
                                fitHalf--;
                            }
                        }

                        // (2단계) 줄 높이가 칸보다 크면 넘치는 만큼을 위아래로 나눈다 → 글자가 원본 글자와 같은 높이에 놓인다
                        int upSlack = isRefined && bestLineHeight > drawArea.Height ? (bestLineHeight - drawArea.Height + 1) / 2 : 0;
                        int topLimit = Math.Max(0, drawArea.Top - upSlack);
                        textOriginY = Clamp(idealY, topLimit, Math.Max(topLimit, drawArea.Bottom - bestLineHeight));
                    }
                    else if (bestLines != null && bestLines.Length > 1)
                    {
                        textOriginY = Clamp(anchor.Top - 1, drawArea.Top, drawArea.Bottom);
                        int remaining = drawArea.Bottom - textOriginY - bestLineHeight;
                        if (remaining > 0)
                        {
                            int availPitch = remaining / (bestLines.Length - 1);
                            int desiredPitch = measuredPitch >= bestLineHeight
                                ? Math.Min(availPitch, measuredPitch)
                                : availPitch;
                            if (isRefined)
                            {
                                int comfyMin = Math.Min(availPitch, (int)Math.Round(bestLineHeight * 1.14));
                                int comfyMax = (int)Math.Round(bestLineHeight * 1.34);
                                linePitch = Clamp(desiredPitch, Math.Max(bestLineHeight, comfyMin), Math.Max(bestLineHeight, comfyMax));
                            }
                            else
                            {
                                linePitch = Clamp(desiredPitch, bestLineHeight, (int)Math.Round(bestLineHeight * 1.36));
                            }
                        }
                        // Guarantee cover rectangle spans the final rendered line; if neighbors block downward expansion
                        // and text would vertically clip, smoothly step font size down so zero strokes ever clip!
                        int finalLineBottom = textOriginY + (bestLines.Length - 1) * linePitch + bestLineHeight + 1;
                        if (finalLineBottom > drawArea.Bottom)
                        {
                            int safeBot = Math.Min(drawArea.Bottom + 6, finalLineBottom);
                            for (int j = 0; j < items.Count; j++)
                            {
                                TextPatch other = items[j];
                                if (ReferenceEquals(other, item)) continue;
                                if (other.Area.Right <= drawArea.Left + 2 || other.Area.Left >= drawArea.Right - 2) continue;
                                if (other.Area.Top >= drawArea.Bottom)
                                    safeBot = Math.Min(safeBot, other.Area.Top - 1);
                            }
                            if (safeBot > drawArea.Bottom)
                                drawArea = Rectangle.FromLTRB(drawArea.Left, drawArea.Top, drawArea.Right, safeBot);

                            finalLineBottom = textOriginY + (bestLines.Length - 1) * linePitch + bestLineHeight + 1;
                            if (finalLineBottom > drawArea.Bottom + 2)
                            {
                                textOriginY = drawArea.Top;
                                int rem2 = drawArea.Height - bestLineHeight;
                                linePitch = rem2 > 0 ? Math.Max(bestLineHeight, Math.Min(linePitch, rem2 / (bestLines.Length - 1))) : bestLineHeight;
                                int totalHNow = (bestLines.Length - 1) * linePitch + bestLineHeight;
                                if (totalHNow > drawArea.Height + 2 && bestSize > 8.5f)
                                {
                                    int fitHalf = (int)Math.Round(bestSize * 2f) - 1;
                                    int minFitHalf = Math.Max(17, (int)Math.Round(17f * activeDpiScale));
                                    while (fitHalf >= minFitHalf)
                                    {
                                        float tryPx = fitHalf * 0.5f;
                                        Font tryF = GetFont(tryPx, fontStyle);
                                        int tryLh = Math.Max(1, TextRenderer.MeasureText(graphics, "한글", tryF, unlimited, SingleLineFlags).Height);
                                        string[] tryWrap = WrapText(graphics, item.Text, tryF, drawArea.Width, drawArea.Height + 1, tryLh, false);
                                        if (tryWrap != null)
                                        {
                                            bestSize = tryPx;
                                            chosen = tryF;
                                            bestLines = tryWrap;
                                            bestLineHeight = tryLh;
                                            linePitch = tryLh;
                                            if (tryWrap.Length > 1)
                                            {
                                                int rem3 = drawArea.Height - tryLh;
                                                if (rem3 > 0)
                                                    linePitch = Clamp(rem3 / (tryWrap.Length - 1), tryLh, Math.Max(tryLh, (int)Math.Round(tryLh * 1.24)));
                                            }
                                            break;
                                        }
                                        fitHalf--;
                                    }
                                }
                            }
                        }
                    }

                    layoutCache[cacheKey] = new CachedLayout(
                        drawArea.X - item.Area.X,
                        drawArea.Y - item.Area.Y,
                        drawArea.Width,
                        drawArea.Height,
                        bestSize,
                        fontStyle,
                        bestLines,
                        bestLineHeight,
                        linePitch,
                        textOriginX - item.Area.X,
                        textOriginY - item.Area.Y);

                    layout.Add(new RenderItem(drawArea, item.Background, fg, chosen, bestLines, bestLineHeight,
                        linePitch, textOriginX, textOriginY, center, item.Text,
                        st != null && st.FontSizePx >= 8f ? st.FontSizePx : bestSize, preferSingleLine, safeBotExpand));
                }

                // Sort top-to-bottom and resolve BOTH horizontal (same-row) and vertical box touches
                // so no background box ever slices a neighbor's text or overlaps horizontally on the same line.
                layout.Sort((a, b) =>
                {
                    int cmp = a.Area.Top.CompareTo(b.Area.Top);
                    return cmp != 0 ? cmp : a.Area.Left.CompareTo(b.Area.Left);
                });

                // Pass A: Clamp every box inside window/canvas boundaries and re-fit if edge clamping narrowed it.
                if (canvasSize.Width >= 32 && canvasSize.Height >= 32)
                {
                    for (int i = 0; i < layout.Count; i++)
                    {
                        RenderItem cur = layout[i];
                        int l = Clamp(cur.Area.Left, 0, Math.Max(0, canvasSize.Width - 8));
                        int t = Clamp(cur.Area.Top, 0, Math.Max(0, canvasSize.Height - 8));
                        int r = Clamp(cur.Area.Right, l + 8, canvasSize.Width);
                        int b = Clamp(cur.Area.Bottom, t + 8, canvasSize.Height);
                        Rectangle clamped = Rectangle.FromLTRB(l, t, r, b);
                        if (clamped != cur.Area)
                        {
                            if (graphics == null) graphics = CreateGraphics();
                            layout[i] = RefitItemToArea(graphics, cur, clamped, maxFont, isRefined);
                        }
                    }
                }

                // Pass B: Resolve horizontal (same-row) and vertical collisions, ALWAYS re-fitting trimmed text
                // on both Stage 1 and Stage 2 so no Korean characters ever clip or bleed into an adjacent box.
                for (int i = 0; i < layout.Count; i++)
                {
                    RenderItem upper = layout[i];
                    for (int j = i + 1; j < layout.Count; j++)
                    {
                        RenderItem lower = layout[j];
                        if (lower.Area.Top >= upper.Area.Bottom) break;
                        if (lower.Area.Right <= upper.Area.Left + 2 || lower.Area.Left >= upper.Area.Right - 2) continue;

                        int interH = Math.Min(upper.Area.Bottom, lower.Area.Bottom) - Math.Max(upper.Area.Top, lower.Area.Top);
                        int minH = Math.Max(1, Math.Min(upper.Area.Height, lower.Area.Height));
                        // 가로로 절반 넘게 겹치면 같은 줄의 옆 글이 아니라 위아래 글이다(목록 항목과 그 아래로 들여 쓴 항목)
                        int interW = Math.Min(upper.Area.Right, lower.Area.Right) - Math.Max(upper.Area.Left, lower.Area.Left);
                        bool sameRowOverlap = interH * 2 >= minH && Math.Abs(upper.Area.Left - lower.Area.Left) >= 12 && interW * 2 < Math.Min(upper.Area.Width, lower.Area.Width);

                        if (sameRowOverlap)
                        {
                            bool upperIsLeft = upper.Area.Left <= lower.Area.Left;
                            RenderItem leftItem = upperIsLeft ? upper : lower;
                            RenderItem rightItem = upperIsLeft ? lower : upper;
                            int midX = (leftItem.Area.Right + rightItem.Area.Left) / 2;
                            int newLeftR = Math.Max(leftItem.Area.Left + 8, midX - 2);
                            int newRightL = Math.Min(rightItem.Area.Right - 8, midX + 2);
                            if (newLeftR < leftItem.Area.Right)
                            {
                                Rectangle trimL = Rectangle.FromLTRB(leftItem.Area.Left, leftItem.Area.Top, newLeftR, leftItem.Area.Bottom);
                                if (graphics == null) graphics = CreateGraphics();
                                leftItem = RefitItemToArea(graphics, leftItem, trimL, maxFont, isRefined);
                            }
                            if (newRightL > rightItem.Area.Left)
                            {
                                Rectangle trimR = Rectangle.FromLTRB(newRightL, rightItem.Area.Top, rightItem.Area.Right, rightItem.Area.Bottom);
                                if (graphics == null) graphics = CreateGraphics();
                                rightItem = RefitItemToArea(graphics, rightItem, trimR, maxFont, isRefined);
                            }
                            if (upperIsLeft) { upper = leftItem; layout[i] = leftItem; layout[j] = rightItem; }
                            else { upper = rightItem; layout[i] = rightItem; layout[j] = leftItem; }
                            continue;
                        }

                        int mid = (upper.Area.Bottom + lower.Area.Top) / 2;
                        int newUpperBot = Math.Max(upper.Area.Top + 4, mid);
                        int newLowerTop = Math.Min(lower.Area.Bottom - 4, mid);
                        if (newUpperBot < upper.Area.Bottom)
                        {
                            Rectangle trimmedUpper = Rectangle.FromLTRB(upper.Area.Left, upper.Area.Top, upper.Area.Right, newUpperBot);
                            if (graphics == null) graphics = CreateGraphics();
                            upper = RefitItemToArea(graphics, upper, trimmedUpper, maxFont, isRefined);
                            layout[i] = upper;
                        }
                        if (newLowerTop > lower.Area.Top)
                        {
                            Rectangle trimmedLower = Rectangle.FromLTRB(lower.Area.Left, newLowerTop, lower.Area.Right, lower.Area.Bottom);
                            if (graphics == null) graphics = CreateGraphics();
                            layout[j] = RefitItemToArea(graphics, lower, trimmedLower, maxFont, isRefined);
                        }
                    }
                }

                // Pass C (Unified Screen Optimization — runs on BOTH Stage 1 & Stage 2, <0.6ms):
                // Harmonizes column body font sizes, multi-column card grids, left-edge alignment & row baselines!
                PageBackdrop backdrop = isRefined ? FindBackdrop(items, canvasSize) : null;
                if (layout.Count >= 2)
                {
                    if (graphics == null) graphics = CreateGraphics();
                    OptimizeRefinedRenderLayout(graphics, layout, canvasSize, maxFont, isRefined, backdrop);
                }

                // Pass D (2단계 정밀 보정): 가림 상자가 테두리·그림을 덮지 않게 하고, 남은 원본 글 조각을 덮고, 배경을 둘레 색에 맞춘다
                if (backdrop != null && layout.Count > 0)
                {
                    if (graphics == null) graphics = CreateGraphics();
                    PolishRefinedLayout(graphics, layout, items, backdrop, maxFont);
                }

                // Pass E (2단계 정밀 보정): 글자를 화면의 다른 글자처럼 부드럽게 그려도 되는 글을 가려 둔다
                if (isRefined && layout.Count > 0)
                {
                    if (graphics == null) graphics = CreateGraphics();
                    for (int i = 0; i < layout.Count; i++) layout[i] = PrepareSmooth(graphics, layout[i], backdrop);
                }
            }
            finally
            {
                if (graphics != null) graphics.Dispose();
            }

            return layout;
        }

        // 글자를 부드럽게(화면의 다른 글자와 같은 방식으로) 그리려면 글자가 가림 상자 안에 다 들어와야 한다.
        // 상자 밖은 창의 투명색이라, 밖으로 나간 부드러운 가장자리는 그 색과 섞여 색 테가 되기 때문이다.
        // 글자가 상자 밖으로 조금 나가면, 그 자리가 원본에서 배경뿐일 때만 상자를 그만큼 넓힌다. 아니면 예전 방식으로 그린다.
        private static RenderItem PrepareSmooth(Graphics g, RenderItem item, PageBackdrop bd)
        {
            item.Smooth = false;
            if (item.Font == null || item.Lines == null || item.Lines.Length == 0) return item;
            var unlimited = new Size(int.MaxValue, int.MaxValue);
            int last = item.Lines.Length - 1;
            int maxW = 0;
            for (int i = 0; i <= last; i++)
            {
                int w = TextRenderer.MeasureText(g, item.Lines[i], item.Font, unlimited, SingleLineFlags).Width;
                if (w > maxW) maxW = w;
            }
            // 한글·숫자·영문 대문자는 줄 높이의 0.2~0.9 사이에 그려진다. 괄호·악센트는 더 위로, g j p q y·쉼표는 더 아래로 간다.
            int lh = item.LineHeight;
            int top = item.TextOriginY + (int)(lh * (ReachesHigh(item.Lines[0]) ? 0.10f : 0.18f));
            int bottom = item.TextOriginY + last * item.LinePitch + (int)Math.Ceiling(lh * (ReachesDeep(item.Lines[last]) ? 0.99f : 0.92f));
            int left = item.TextOriginX;
            if (item.Center)
            {
                int boxW = Math.Max(1, item.Area.Right - item.TextOriginX) + 2;
                if (maxW > boxW) return item;
                left = item.TextOriginX + (boxW - maxW) / 2;
            }
            int right = left + maxW;
            Rectangle a = item.Area;
            if (left >= a.Left && right <= a.Right && top >= a.Top && bottom <= a.Bottom)
            {
                item.Smooth = true;
                return item;
            }
            if (bd == null || item.Fill != null) return item;
            int growL = Math.Max(0, a.Left - left), growR = Math.Max(0, right - a.Right);
            int growT = Math.Max(0, a.Top - top), growB = Math.Max(0, bottom - a.Bottom);
            int maxV = Math.Max(3, lh / 5), maxH = Math.Max(6, lh / 2);
            if (growL > maxH || growR > maxH || growT > maxV || growB > maxV) return item;
            Rectangle grown = Rectangle.FromLTRB(a.Left - growL, a.Top - growT, a.Right + growR, a.Bottom + growB);
            if (!Stage2Polish.IsPlainAround(bd, a, grown, item.Background)) return item;
            var wide = new RenderItem(grown, item.Background, item.Foreground, item.Font, item.Lines,
                item.LineHeight, item.LinePitch, item.TextOriginX, item.TextOriginY, item.Center, item.FallbackText,
                item.OriginalFontSizePx, item.PreferSingleLine, item.SafeBottomPad);
            wide.Smooth = true;
            return wide;
        }

        // 줄 아래쪽 끝까지 내려가는 글자가 있는가(g j p q y, 쉼표·괄호 같은 문장 부호, 한글·한자·영문이 아닌 글자)
        private static bool ReachesDeep(string s)
        {
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c < 0x80)
                {
                    if (c == 'g' || c == 'j' || c == 'p' || c == 'q' || c == 'y' || c == 'Q' || c == 'J' || c == ',' || c == ';' ||
                        c == '(' || c == ')' || c == '[' || c == ']' || c == '{' || c == '}' || c == '|' || c == '_' || c == '@' ||
                        c == '$' || c == '/' || c == '\\')
                        return true;
                }
                else if (c < 0x2E80) return true;
            }
            return false;
        }

        // 줄 위쪽으로 높이 올라가는 글자가 있는가(괄호·세로줄·빗금, 한글·한자·영문이 아닌 글자)
        private static bool ReachesHigh(string s)
        {
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c < 0x80)
                {
                    if (c == '(' || c == ')' || c == '[' || c == ']' || c == '{' || c == '}' || c == '|' || c == '/' || c == '\\' ||
                        c == '$' || c == '@')
                        return true;
                }
                else if (c < 0x2E80) return true;
            }
            return false;
        }

        // 2단계 정밀 보정에 쓸 화면 그림 사본(글 모양에 달려 온다). 크기가 그림판과 다르면 쓰지 않는다.
        private static PageBackdrop FindBackdrop(List<TextPatch> items, Size canvasSize)
        {
            for (int i = 0; i < items.Count; i++)
            {
                TextStyle st = items[i].Style;
                if (st == null || st.Backdrop == null) continue;
                PageBackdrop bd = st.Backdrop;
                if (canvasSize.Width > 0 && (bd.Width != canvasSize.Width || bd.Height != canvasSize.Height)) return null;
                return bd;
            }
            return null;
        }

        // 2단계 정밀 보정(자리 잡기 뒤, 화면 그림을 보고 한다):
        //  ① 가림 상자가 원본 글 자리 밖으로 넓어진 곳에 테두리·그림·남의 글이 있으면 그 앞까지만 덮는다.
        //  ② 원본 글 조각(위아래로 삐져나온 획, 잘려 남은 끝 글자)이 상자 밖에 붙어 있으면 그만큼 더 덮는다.
        //  ③ 상자 둘레 색을 보고 배경을 맞춘다: 한 색이면 그 색으로, 그라데이션이면 채움 그림으로.
        private void PolishRefinedLayout(Graphics g, List<RenderItem> layout, List<TextPatch> items, PageBackdrop bd, int maxFont)
        {
            for (int i = 0; i < layout.Count; i++)
            {
                RenderItem cur = layout[i];
                if (cur.Font == null || cur.Lines == null || cur.Lines.Length == 0) continue;

                // 이 상자의 원본 글 자리: 같은 번역 글을 가진 것 가운데 가장 많이 겹치는 것
                TextPatch src = null;
                long bestOverlap = 0;
                for (int k = 0; k < items.Count; k++)
                {
                    TextPatch cand = items[k];
                    if (!ReferenceEquals(cand.Text, cur.FallbackText) && !string.Equals(cand.Text, cur.FallbackText, StringComparison.Ordinal)) continue;
                    Rectangle inter = Rectangle.Intersect(cand.Area, cur.Area);
                    long ov = inter.Width > 0 && inter.Height > 0 ? (long)inter.Width * inter.Height : 0;
                    if (ov > bestOverlap) { bestOverlap = ov; src = cand; }
                }
                if (src == null || src.Style == null) continue;

                Rectangle core = bd.Clip(src.Area);
                if (core.Width < 4 || core.Height < 4) continue;
                float share;
                Color local = Stage2Polish.RingMode(bd, core, out share);
                Color measured = src.Style.Background;
                if (share < 0.5f || Math.Abs(local.R - measured.R) + Math.Abs(local.G - measured.G) + Math.Abs(local.B - measured.B) > 24)
                    local = measured;   // 둘레가 어수선하거나 옆 구역 색이면 먼저 잰 배경색을 기준으로 삼는다
                {
                    Rectangle want = cur.Area;
                    Rectangle safe = Stage2Polish.SafeArea(bd, core, want, local, src.Style.Foreground, Math.Max(1, src.LineCount));
                    if (safe != want && safe.Width >= 8 && safe.Height >= 6)
                    {
                        bool narrower = safe.Left > want.Left || safe.Right < want.Right;
                        int inkTop = cur.TextOriginY + (int)(cur.LineHeight * 0.14f);
                        int inkBottom = cur.TextOriginY + (cur.Lines.Length - 1) * cur.LinePitch + (int)(cur.LineHeight * 0.90f);
                        bool spills = (safe.Bottom < want.Bottom && inkBottom > safe.Bottom + 1) ||
                            (safe.Top > want.Top && inkTop < safe.Top - 1);
                        if (narrower || spills)
                            cur = RefitItemToArea(g, cur, safe, maxFont, true);
                        else
                            cur = new RenderItem(safe, cur.Background, cur.Foreground, cur.Font, cur.Lines,
                                cur.LineHeight, cur.LinePitch, cur.TextOriginX, cur.TextOriginY, cur.Center, cur.FallbackText,
                                cur.OriginalFontSizePx, cur.PreferSingleLine, cur.SafeBottomPad);
                    }
                }

                Color solid;
                Bitmap fill = Stage2Polish.BuildFill(bd, cur.Area, cur.Background, out solid);
                if (fill == null && solid.ToArgb() != cur.Background.ToArgb())
                {
                    if (solid.ToArgb() == KeyColor.ToArgb()) solid = Color.FromArgb(254, 0, 255);
                    cur = new RenderItem(cur.Area, solid, cur.Foreground, cur.Font, cur.Lines,
                        cur.LineHeight, cur.LinePitch, cur.TextOriginX, cur.TextOriginY, cur.Center, cur.FallbackText,
                        cur.OriginalFontSizePx, cur.PreferSingleLine, cur.SafeBottomPad);
                }
                cur.Fill = fill;
                layout[i] = cur;
            }
        }

        // Re-fits an item's font size, wrapping, and vertical alignment cleanly inside a constrained/trimmed area.
        private RenderItem RefitItemToArea(Graphics g, RenderItem item, Rectangle targetArea, int maxFont, bool isRefined)
        {
            if (item == null || item.Font == null || string.IsNullOrEmpty(item.FallbackText) ||
                targetArea.Width < 8 || targetArea.Height < 8)
                return item;

            var unlimited = new Size(int.MaxValue, int.MaxValue);
            FontStyle style = item.Font.Style;
            int curHalf = Clamp((int)Math.Round(item.Font.Size * 2f), 16, maxFont * 2);

            // Fast check: does existing font & wrapped lines already fit inside targetArea?
            if (item.Lines != null && item.Lines.Length > 0)
            {
                int maxW = MeasureMaxLineWidth(g, item.Lines, item.Font);
                int totalH = item.Lines.Length == 1
                    ? item.LineHeight
                    : (item.Lines.Length - 1) * item.LinePitch + item.LineHeight;
                int keepSlack = isRefined && item.Lines.Length == 1 ? Math.Max(1, (int)Math.Round(item.LineHeight * 0.14)) : 1;
                if (maxW <= targetArea.Width && totalH <= targetArea.Height + keepSlack)
                {
                    int keepX = item.Center
                        ? targetArea.Left
                        : Clamp(item.TextOriginX, targetArea.Left, Math.Max(targetArea.Left, targetArea.Right - maxW));
                    int keepY = item.Lines.Length == 1
                        ? Math.Max(0, targetArea.Top + (isRefined ? (targetArea.Height - item.LineHeight) / 2 : Math.Max(0, (targetArea.Height - item.LineHeight) / 2)))
                        : Clamp(item.TextOriginY, targetArea.Top, Math.Max(targetArea.Top, targetArea.Bottom - totalH));
                    return new RenderItem(targetArea, item.Background, item.Foreground, item.Font, item.Lines,
                        item.LineHeight, item.LinePitch, keepX, keepY, item.Center, item.FallbackText,
                        item.OriginalFontSizePx, item.PreferSingleLine, item.SafeBottomPad);
                }
            }

            int minHalf = Math.Max(18, (int)Math.Round(18f * activeDpiScale));
            bool preferSingle = item.PreferSingleLine;
            float bestPx = Math.Max(9f, minHalf * 0.5f);
            string[] bestLines = null;
            int bestLh = 12;

            // Try fitting at or below current font size via binary search, ensuring vertical line height fits targetArea!
            int lo = minHalf, hi = Math.Max(minHalf, curHalf);
            while (lo <= hi)
            {
                int midHalf = (lo + hi) / 2;
                float midPx = midHalf * 0.5f;
                Font f = GetFont(midPx, style);
                int lh = Math.Max(1, TextRenderer.MeasureText(g, "한글", f, unlimited, SingleLineFlags).Height);
                if (preferSingle && lh > targetArea.Height + (isRefined ? Math.Max(2, (int)Math.Round(lh * 0.14)) : 2) && midHalf > minHalf)
                {
                    hi = midHalf - 1;
                    continue;
                }
                int tryH = preferSingle ? Math.Max(targetArea.Height, lh) : targetArea.Height;
                string[] wrapped = WrapText(g, item.FallbackText, f, targetArea.Width, tryH, lh, preferSingle);
                if (wrapped != null)
                {
                    bestPx = midPx;
                    bestLines = wrapped;
                    bestLh = lh;
                    lo = midHalf + 1;
                }
                else
                {
                    hi = midHalf - 1;
                }
            }

            // If single-line couldn't fit even at min font and area is tall enough for 2 lines, allow wrapping.
            if (bestLines == null && preferSingle && targetArea.Height >= 22)
            {
                lo = minHalf;
                hi = Math.Max(minHalf, curHalf);
                while (lo <= hi)
                {
                    int midHalf = (lo + hi) / 2;
                    float midPx = midHalf * 0.5f;
                    Font f = GetFont(midPx, style);
                    int lh = Math.Max(1, TextRenderer.MeasureText(g, "한글", f, unlimited, SingleLineFlags).Height);
                    string[] wrapped = WrapText(g, item.FallbackText, f, targetArea.Width, targetArea.Height, lh, false);
                    if (wrapped != null)
                    {
                        bestPx = midPx;
                        bestLines = wrapped;
                        bestLh = lh;
                        lo = midHalf + 1;
                    }
                    else
                    {
                        hi = midHalf - 1;
                    }
                }
            }

            Font finalFont = GetFont(bestPx, style);
            if (bestLines == null)
            {
                bestLh = Math.Max(1, TextRenderer.MeasureText(g, "한글", finalFont, unlimited, SingleLineFlags).Height);
                bestLines = new[] { item.FallbackText };
            }

            int finalPitch = bestLh;
            int finalY;
            if (bestLines.Length == 1)
            {
                finalY = isRefined
                    ? Math.Max(0, targetArea.Top + (targetArea.Height - bestLh) / 2)
                    : targetArea.Top + Math.Max(0, (targetArea.Height - bestLh) / 2);
            }
            else
            {
                finalY = targetArea.Top;
                int rem = targetArea.Height - bestLh;
                if (rem > 0)
                {
                    int availPitch = rem / (bestLines.Length - 1);
                    int comfyMax = (int)Math.Round(bestLh * (isRefined ? 1.36 : 1.44));
                    finalPitch = Clamp(availPitch, bestLh, Math.Max(bestLh, comfyMax));
                }
            }

            int finalMaxW = MeasureMaxLineWidth(g, bestLines, finalFont);
            int finalX = item.Center
                ? targetArea.Left
                : Clamp(item.TextOriginX, targetArea.Left, Math.Max(targetArea.Left, targetArea.Right - finalMaxW));

            return new RenderItem(targetArea, item.Background, item.Foreground, finalFont, bestLines,
                bestLh, finalPitch, finalX, finalY, item.Center, item.FallbackText,
                item.OriginalFontSizePx, item.PreferSingleLine, item.SafeBottomPad);
        }

        // Stage 2 Post-AI Screen Optimization Pass:
        // 1) Re-checks column body paragraphs so verbose AI sentences recover the column's uniform font size
        //    (by expanding into verified empty vertical gap below) or harmonize cleanly with siblings.
        // 2) Aligns final column left edges (TextOriginX) and same-row single-line baselines (TextOriginY).
        private void OptimizeRefinedRenderLayout(Graphics g, List<RenderItem> layout, Size canvasSize, int maxFont,
            bool isRefined = false, PageBackdrop backdrop = null)
        {
            int n = layout.Count;
            var unlimited = new Size(int.MaxValue, int.MaxValue);

            // 1. Group body prose & sidebar list blocks by column (Left +-18px), Bold flag, and typography tier.
            var used = new bool[n];
            for (int i = 0; i < n; i++)
            {
                if (used[i]) continue;
                RenderItem seed = layout[i];
                if (seed.Center || seed.Font == null || seed.Area.Width < 120 ||
                    (seed.Lines != null && seed.Lines.Length <= 1 && seed.Area.Width < 140))
                    continue;

                var group = new List<int> { i };
                used[i] = true;
                bool seedBold = (seed.Font.Style & FontStyle.Bold) != 0;
                float seedOrig = seed.OriginalFontSizePx > 0f ? seed.OriginalFontSizePx : seed.Font.Size;
                float origTol = isRefined ? 0.6f : ((!seedBold && seedOrig <= 18.0f) ? 2.2f : 1.5f);

                for (int j = i + 1; j < n; j++)
                {
                    if (used[j]) continue;
                    RenderItem cand = layout[j];
                    if (cand.Center || cand.Font == null || cand.Area.Width < 120) continue;
                    bool candBold = (cand.Font.Style & FontStyle.Bold) != 0;
                    if (candBold != seedBold) continue;
                    if (Math.Abs(cand.Area.Left - seed.Area.Left) > 18) continue;
                    int bgDiff = Math.Abs(cand.Background.R - seed.Background.R) +
                        Math.Abs(cand.Background.G - seed.Background.G) +
                        Math.Abs(cand.Background.B - seed.Background.B);
                    if (bgDiff > 24) continue;
                    float candOrig = cand.OriginalFontSizePx > 0f ? cand.OriginalFontSizePx : cand.Font.Size;
                    if (Math.Abs(candOrig - seedOrig) > origTol) continue;
                    group.Add(j);
                    used[j] = true;
                }

                if (group.Count < 2) continue;

                float[] renderedSizes = new float[group.Count];
                for (int k = 0; k < group.Count; k++) renderedSizes[k] = layout[group[k]].Font.Size;
                Array.Sort(renderedSizes);
                float medianSz = renderedSizes[renderedSizes.Length / 2];

                // Step 1A: If a paragraph shrank below the column's median font size because AI Korean was slightly longer,
                // check verified empty vertical space below it and expand gently so it matches its column siblings!
                for (int k = 0; k < group.Count; k++)
                {
                    int idx = group[k];
                    RenderItem cur = layout[idx];
                    if (cur.Font.Size >= medianSz - 0.45f) continue;

                    Font targetFont = GetFont(medianSz, cur.Font.Style);
                    int targetLh = Math.Max(1, TextRenderer.MeasureText(g, "한글", targetFont, unlimited, SingleLineFlags).Height);
                    int safeExtra = ComputeSafeVerticalExpandBelow(layout, idx, canvasSize, cur.SafeBottomPad, targetLh * 2 + 4);
                    // 2단계: 아래가 정말 비어 있는지 화면 그림으로 확인한 만큼만 넓힌다
                    if (isRefined && backdrop != null) safeExtra = Math.Min(safeExtra, Stage2Polish.ClearRowsBelow(backdrop, cur.Area, safeExtra));
                    if (safeExtra < 4) continue;

                    int availH = cur.Area.Height + safeExtra;
                    string[] wrapped = WrapText(g, cur.FallbackText, targetFont, cur.Area.Width, availH, targetLh, false);
                    if (wrapped == null) continue;

                    int neededH = Math.Min(availH, Math.Max(cur.Area.Height, wrapped.Length * targetLh + 4));
                    Rectangle expanded = new Rectangle(cur.Area.Left, cur.Area.Top, cur.Area.Width, neededH);
                    int pitch = targetLh;
                    if (wrapped.Length > 1)
                    {
                        int rem = expanded.Height - targetLh;
                        if (rem > 0)
                        {
                            int availPitch = rem / (wrapped.Length - 1);
                            pitch = Clamp(availPitch, targetLh, Math.Max(targetLh, (int)Math.Round(targetLh * 1.32)));
                        }
                    }
                    int origY = wrapped.Length == 1
                        ? expanded.Top + Math.Max(0, (expanded.Height - targetLh) / 2)
                        : expanded.Top;
                    layout[idx] = new RenderItem(expanded, cur.Background, cur.Foreground, targetFont, wrapped,
                        targetLh, pitch, cur.TextOriginX, origY, cur.Center, cur.FallbackText,
                        cur.OriginalFontSizePx, cur.PreferSingleLine, Math.Max(0, cur.SafeBottomPad - (neededH - cur.Area.Height)));
                }

                // Step 1B: If an outlier still had to stay slightly smaller (>= 86% of median) with no free space below,
                // gently harmonize the column toward the shared fitting size so adjacent paragraphs never look mismatched.
                float minSz = float.MaxValue;
                float maxSz = 0f;
                for (int k = 0; k < group.Count; k++)
                {
                    float sz = layout[group[k]].Font.Size;
                    if (sz < minSz) minSz = sz;
                    if (sz > maxSz) maxSz = sz;
                }
                if (maxSz - minSz >= 0.9f && minSz >= 10.5f && minSz >= maxSz * 0.86f)
                {
                    for (int k = 0; k < group.Count; k++)
                    {
                        int idx = group[k];
                        RenderItem cur = layout[idx];
                        if (cur.Font.Size <= minSz + 0.25f) continue;
                        Font uniFont = GetFont(minSz, cur.Font.Style);
                        int uniLh = Math.Max(1, TextRenderer.MeasureText(g, "한글", uniFont, unlimited, SingleLineFlags).Height);
                        string[] wrapped = WrapText(g, cur.FallbackText, uniFont, cur.Area.Width, cur.Area.Height, uniLh, cur.PreferSingleLine);
                        if (wrapped == null) continue;
                        int pitch = uniLh;
                        if (wrapped.Length > 1)
                        {
                            int rem = cur.Area.Height - uniLh;
                            if (rem > 0)
                                pitch = Clamp(rem / (wrapped.Length - 1), uniLh, Math.Max(uniLh, (int)Math.Round(uniLh * 1.36)));
                        }
// A multi-line-tall box (≥1.7 lines) with only one line of Korean keeps its first-line position (not vertically centered)
                        bool multiLineBox = cur.Area.Height * 10 >= uniLh * 17;
                        int origY = (wrapped.Length == 1 && !multiLineBox)
                            ? cur.Area.Top + Math.Max(0, (cur.Area.Height - uniLh) / 2)
                            : Clamp(cur.TextOriginY, cur.Area.Top, Math.Max(cur.Area.Top, cur.Area.Bottom - uniLh));
                        layout[idx] = new RenderItem(cur.Area, cur.Background, cur.Foreground, uniFont, wrapped,
                            uniLh, pitch, cur.TextOriginX, origY, cur.Center, cur.FallbackText,
                            cur.OriginalFontSizePx, cur.PreferSingleLine, cur.SafeBottomPad);
                    }
                }
            }

            // 1C. Horizontal Multi-Column Card-Grid Unification (e.g. 2/3/4-column feature/course cards at the same Y):
            // Ensures side-by-side cards (like Rust's 3 columns or Kaggle's 4 cards) share one harmonious font size.
            var rowCardUsed = new bool[n];
            for (int i = 0; i < n; i++)
            {
                if (rowCardUsed[i]) continue;
                RenderItem seed = layout[i];
                if (seed.Center || seed.Font == null || seed.Lines == null || seed.Lines.Length < 1 || seed.Area.Width < 100)
                    continue;
                var rowCards = new List<int> { i };
                rowCardUsed[i] = true;
                bool seedBold = (seed.Font.Style & FontStyle.Bold) != 0;
                float seedOrig = seed.OriginalFontSizePx > 0f ? seed.OriginalFontSizePx : seed.Font.Size;

                for (int j = i + 1; j < n; j++)
                {
                    if (rowCardUsed[j]) continue;
                    RenderItem cand = layout[j];
                    if (cand.Center || cand.Font == null || cand.Lines == null || cand.Lines.Length < 1 || cand.Area.Width < 100)
                        continue;
                    bool candBold = (cand.Font.Style & FontStyle.Bold) != 0;
                    if (candBold != seedBold) continue;
                    if (Math.Abs(cand.Area.Top - seed.Area.Top) > 18) continue;
                    if (Math.Abs(cand.Area.Left - seed.Area.Left) < 70) continue;
                    double wRatio = (double)Math.Max(cand.Area.Width, seed.Area.Width) / Math.Max(1, Math.Min(cand.Area.Width, seed.Area.Width));
                    if (wRatio > 1.50) continue;
                    float candOrig = cand.OriginalFontSizePx > 0f ? cand.OriginalFontSizePx : cand.Font.Size;
                    if (Math.Abs(candOrig - seedOrig) > (isRefined ? 0.6f : 2.0f)) continue;
                    rowCards.Add(j);
                    rowCardUsed[j] = true;
                }

                if (rowCards.Count < 2) continue;

                float minRowSz = float.MaxValue;
                float maxRowSz = 0f;
                for (int k = 0; k < rowCards.Count; k++)
                {
                    float sz = layout[rowCards[k]].Font.Size;
                    if (sz < minRowSz) minRowSz = sz;
                    if (sz > maxRowSz) maxRowSz = sz;
                }
                if (maxRowSz - minRowSz < 0.8f || minRowSz < 10.5f) continue;

                // First try expanding smaller cards vertically into safe space below so they match maxRowSz;
                // otherwise harmonize all cards in the row to minRowSz when within 82% of maxRowSz.
                for (int k = 0; k < rowCards.Count; k++)
                {
                    int idx = rowCards[k];
                    RenderItem cur = layout[idx];
                    if (cur.Font.Size >= maxRowSz - 0.45f) continue;
                    Font targetFont = GetFont(maxRowSz, cur.Font.Style);
                    int targetLh = Math.Max(1, TextRenderer.MeasureText(g, "한글", targetFont, unlimited, SingleLineFlags).Height);
                    int safeExtra = ComputeSafeVerticalExpandBelow(layout, idx, canvasSize, cur.SafeBottomPad, targetLh * 2 + 4);
                    if (isRefined && backdrop != null) safeExtra = Math.Min(safeExtra, Stage2Polish.ClearRowsBelow(backdrop, cur.Area, safeExtra));
                    if (safeExtra < 4) continue;
                    int availH = cur.Area.Height + safeExtra;
                    string[] wrapped = WrapText(g, cur.FallbackText, targetFont, cur.Area.Width, availH, targetLh, false);
                    if (wrapped == null) continue;
                    int neededH = Math.Min(availH, Math.Max(cur.Area.Height, wrapped.Length * targetLh + 4));
                    Rectangle expanded = new Rectangle(cur.Area.Left, cur.Area.Top, cur.Area.Width, neededH);
                    int pitch = targetLh;
                    if (wrapped.Length > 1)
                    {
                        int rem = expanded.Height - targetLh;
                        if (rem > 0)
                            pitch = Clamp(rem / (wrapped.Length - 1), targetLh, Math.Max(targetLh, (int)Math.Round(targetLh * 1.28)));
                    }
                    layout[idx] = new RenderItem(expanded, cur.Background, cur.Foreground, targetFont, wrapped,
                        targetLh, pitch, cur.TextOriginX, expanded.Top, cur.Center, cur.FallbackText,
                        cur.OriginalFontSizePx, cur.PreferSingleLine, Math.Max(0, cur.SafeBottomPad - (neededH - cur.Area.Height)));
                }

                minRowSz = float.MaxValue;
                maxRowSz = 0f;
                for (int k = 0; k < rowCards.Count; k++)
                {
                    float sz = layout[rowCards[k]].Font.Size;
                    if (sz < minRowSz) minRowSz = sz;
                    if (sz > maxRowSz) maxRowSz = sz;
                }
                if (maxRowSz - minRowSz >= 0.8f && minRowSz >= 10.5f && minRowSz >= maxRowSz * 0.82f)
                {
                    for (int k = 0; k < rowCards.Count; k++)
                    {
                        int idx = rowCards[k];
                        RenderItem cur = layout[idx];
                        if (cur.Font.Size <= minRowSz + 0.25f) continue;
                        Font uniFont = GetFont(minRowSz, cur.Font.Style);
                        int uniLh = Math.Max(1, TextRenderer.MeasureText(g, "한글", uniFont, unlimited, SingleLineFlags).Height);
                        string[] wrapped = WrapText(g, cur.FallbackText, uniFont, cur.Area.Width, cur.Area.Height, uniLh, false);
                        if (wrapped == null) continue;
                        int pitch = uniLh;
                        if (wrapped.Length > 1)
                        {
                            int rem = cur.Area.Height - uniLh;
                            if (rem > 0)
                                pitch = Clamp(rem / (wrapped.Length - 1), uniLh, Math.Max(uniLh, (int)Math.Round(uniLh * 1.26)));
                        }
                        layout[idx] = new RenderItem(cur.Area, cur.Background, cur.Foreground, uniFont, wrapped,
                            uniLh, pitch, cur.TextOriginX, cur.Area.Top, cur.Center, cur.FallbackText,
                            cur.OriginalFontSizePx, cur.PreferSingleLine, cur.SafeBottomPad);
                    }
                }
            }

            // 2. Post-layout Column Left-Edge Snap via proximity clustering (eliminates fixed-bucket boundary misses
            // and aligns stacked paragraphs/list items within +-14px cleanly to their shared column margin).
            int[] colParent = new int[n];
            for (int i = 0; i < n; i++) colParent[i] = i;
            for (int i = 0; i < n; i++)
            {
                RenderItem a = layout[i];
                if (a.Center || a.Lines == null || a.Lines.Length == 0 || a.Font == null) continue;
                for (int j = i + 1; j < n; j++)
                {
                    RenderItem b = layout[j];
                    if (b.Center || b.Lines == null || b.Lines.Length == 0 || b.Font == null) continue;
                    if (Math.Abs(a.TextOriginX - b.TextOriginX) > 5) continue;   // 8~12px 씩 들어간 목차·폴더 나무의 단계는 서로 다른 열이다
                    int vGap = b.Area.Top >= a.Area.Bottom ? (b.Area.Top - a.Area.Bottom) : (a.Area.Top >= b.Area.Bottom ? (a.Area.Top - b.Area.Bottom) : 0);
                    if (vGap > 240) continue;
                    int bgDiff = Math.Abs(a.Background.R - b.Background.R) + Math.Abs(a.Background.G - b.Background.G) + Math.Abs(a.Background.B - b.Background.B);
                    if (bgDiff > 24) continue;
                    int r1 = i; while (colParent[r1] != r1) r1 = colParent[r1];
                    int r2 = j; while (colParent[r2] != r2) r2 = colParent[r2];
                    if (r1 != r2) colParent[r2] = r1;
                }
            }

            var colGroups = new Dictionary<int, List<int>>();
            for (int i = 0; i < n; i++)
            {
                RenderItem cur = layout[i];
                if (cur.Center || cur.Lines == null || cur.Lines.Length == 0 || cur.Font == null) continue;
                int root = i;
                while (colParent[root] != root) root = colParent[root];
                List<int> list;
                if (!colGroups.TryGetValue(root, out list))
                {
                    list = new List<int>();
                    colGroups[root] = list;
                }
                list.Add(i);
            }
            foreach (var kv in colGroups)
            {
                List<int> members = kv.Value;
                if (members.Count < 2) continue;
                int[] xs = new int[members.Count];
                for (int k = 0; k < members.Count; k++) xs[k] = layout[members[k]].TextOriginX;
                Array.Sort(xs);
                int medianX = xs[xs.Length / 2];

                for (int k = 0; k < members.Count; k++)
                {
                    int idx = members[k];
                    RenderItem cur = layout[idx];
                    int dx = Math.Abs(cur.TextOriginX - medianX);
                    if (dx == 0 || dx > 14) continue;
                    int maxW = MeasureMaxLineWidth(g, cur.Lines, cur.Font);
                    Rectangle targetArea = cur.Area;
                    if (medianX < targetArea.Left && targetArea.Left - medianX <= 6)
                    {
                        bool leftClear = medianX >= 0;
                        if (leftClear)
                        {
                            for (int o = 0; o < n; o++)
                            {
                                if (o == idx) continue;
                                Rectangle oa = layout[o].Area;
                                if (oa.Bottom <= targetArea.Top || oa.Top >= targetArea.Bottom) continue;
                                if (oa.Right > medianX - 1 && oa.Left < targetArea.Left) { leftClear = false; break; }
                            }
                        }
                        if (leftClear)
                            targetArea = Rectangle.FromLTRB(medianX, targetArea.Top, targetArea.Right, targetArea.Bottom);
                    }
                    if (medianX >= targetArea.Left && medianX + maxW <= targetArea.Right + 2)
                    {
                        layout[idx] = new RenderItem(targetArea, cur.Background, cur.Foreground, cur.Font, cur.Lines,
                            cur.LineHeight, cur.LinePitch, medianX, cur.TextOriginY, cur.Center, cur.FallbackText,
                            cur.OriginalFontSizePx, cur.PreferSingleLine, cur.SafeBottomPad);
                    }
                }
            }

            // 3. Post-layout Same-Row Single-Line Baseline Snap (align TextOriginY within +-5px on horizontal menus/rows).
            var rowGroups = new Dictionary<int, List<int>>();
            for (int i = 0; i < n; i++)
            {
                RenderItem cur = layout[i];
                if (cur.Lines == null || cur.Lines.Length != 1 || cur.Font == null) continue;
                int cy = cur.TextOriginY + cur.LineHeight / 2;
                int bucket = (cy + 3) / 6;
                List<int> list;
                if (!rowGroups.TryGetValue(bucket, out list))
                {
                    list = new List<int>();
                    rowGroups[bucket] = list;
                }
                list.Add(i);
            }
            foreach (var kv in rowGroups)
            {
                List<int> members = kv.Value;
                if (members.Count < 2) continue;
                int[] ys = new int[members.Count];
                for (int k = 0; k < members.Count; k++) ys[k] = layout[members[k]].TextOriginY;
                Array.Sort(ys);
                int medianY = ys[ys.Length / 2];

                for (int k = 0; k < members.Count; k++)
                {
                    int idx = members[k];
                    RenderItem cur = layout[idx];
                    if (Math.Abs(cur.TextOriginY - medianY) == 0 || Math.Abs(cur.TextOriginY - medianY) > 5) continue;
                    int snappedY = Clamp(medianY, cur.Area.Top, Math.Max(cur.Area.Top, cur.Area.Bottom - cur.LineHeight));
                    if (snappedY != cur.TextOriginY)
                    {
                        layout[idx] = new RenderItem(cur.Area, cur.Background, cur.Foreground, cur.Font, cur.Lines,
                            cur.LineHeight, cur.LinePitch, cur.TextOriginX, snappedY, cur.Center, cur.FallbackText,
                            cur.OriginalFontSizePx, cur.PreferSingleLine, cur.SafeBottomPad);
                    }
                }
            }
        }

        private static int ComputeSafeVerticalExpandBelow(List<RenderItem> layout, int selfIdx,
            Size canvasSize, int pixelVerifiedPad, int capPx)
        {
            RenderItem self = layout[selfIdx];
            int maxClear = pixelVerifiedPad > 0 ? Math.Min(pixelVerifiedPad, capPx) : capPx;
            if (canvasSize.Height > 0)
                maxClear = Math.Min(maxClear, Math.Max(0, canvasSize.Height - self.Area.Bottom - 2));

            for (int j = 0; j < layout.Count; j++)
            {
                if (j == selfIdx) continue;
                RenderItem other = layout[j];
                if (other.Area.Right <= self.Area.Left + 2 || other.Area.Left >= self.Area.Right - 2) continue;
                if (other.Area.Top >= self.Area.Bottom)
                {
                    // Preserve at least 4px comfortable gap above the next paragraph/element.
                    maxClear = Math.Min(maxClear, Math.Max(0, other.Area.Top - self.Area.Bottom - 4));
                }
            }
            return Math.Max(0, maxClear);
        }

        private static string BuildLayoutCacheKey(TextPatch item, Rectangle anchor, int fontTargetHalf,
            int measuredPitch, FontStyle style, bool center, bool preferSingleLine, int maxFont, int safeBotExpand = 0, bool isRefined = false)
        {
            int expLeftPad = item.Area.Left - item.ExpandedArea.Left;
            int expRightPad = item.ExpandedArea.Right - item.Area.Right;
            int ancX = anchor.Left - item.Area.Left;
            int ancY = anchor.Top - item.Area.Top;
            return string.Concat(
                item.Text, "\u001f",
                item.Area.Width.ToString(), ":", item.Area.Height.ToString(), ":",
                expLeftPad.ToString(), ":", expRightPad.ToString(), ":", safeBotExpand.ToString(), ":",
                ancX.ToString(), ":", ancY.ToString(), ":", anchor.Height.ToString(), ":",
                fontTargetHalf.ToString(), ":", measuredPitch.ToString(), ":", ((int)style).ToString(), ":",
                center ? "1" : "0", preferSingleLine ? "1" : "0", isRefined ? "R" : "F", ":", maxFont.ToString());
        }

        private static int MeasureMaxLineWidth(Graphics g, string[] lines, Font font)
        {
            var unlimited = new Size(int.MaxValue, int.MaxValue);
            int maxW = 0;
            for (int i = 0; i < lines.Length; i++)
            {
                int w = TextRenderer.MeasureText(g, lines[i], font, unlimited, SingleLineFlags).Width;
                if (w > maxW) maxW = w;
            }
            return maxW;
        }

        // 글이 실제로 넓어질 수 있는 자리. 왼쪽 맞춤 글은 오른쪽으로만 넓히므로(작은 이름표만 모자란 만큼 왼쪽도 씀) 그 폭으로 따진다.
        //  v6.0.4 이전에는 왼쪽 여백까지 더한 폭으로 "들어간다"고 보고 오른쪽만 넓혀서, 꼬리표 같은 좁은 자리에서 글 끝이 잘렸다.
        private static Rectangle UsableRoom(TextPatch item, bool center)
        {
            Rectangle a = item.Area, e = item.ExpandedArea;
            if (e.Width <= a.Width) return a;
            if (center || a.Width < 80) return e;
            return Rectangle.FromLTRB(a.Left, e.Top, Math.Max(a.Right, e.Right), e.Bottom);
        }

        private static Rectangle TrimExpandedArea(Rectangle original, Rectangle expanded, int neededWidth, int targetHeight, bool center)
        {
            int finalW = Math.Min(expanded.Width, Math.Max(original.Width, neededWidth));
            int extra = finalW - original.Width;
            int left = original.Left;
            int right = original.Right;

            if (extra > 0)
            {
                int availRight = Math.Max(0, expanded.Right - original.Right);
                int availLeft = Math.Max(0, original.Left - expanded.Left);
                if (center)
                {
                    int addL = Math.Min(availLeft, extra / 2);
                    int addR = Math.Min(availRight, extra - addL);
                    int rem = extra - addL - addR;
                    if (rem > 0) addL = Math.Min(availLeft, addL + rem);
                    left -= addL;
                    right += addR;
                }
                else
                {
                    // Left-aligned text expands strictly rightward to preserve razor-straight column left margins;
                    // only borrow leftward on tiny labels (<80px) when zero right margin is available.
                    int addR = Math.Min(availRight, extra);
                    int addL = original.Width < 80 ? Math.Min(availLeft, extra - addR) : 0;
                    left -= addL;
                    right += addR;
                }
            }

            int h = Math.Max(original.Height, targetHeight);
            int y = h > original.Height ? Math.Max(0, original.Y - (h - original.Height) / 2) : original.Y;
            return new Rectangle(left, y, Math.Max(original.Width, right - left), h);
        }

        private static string[] WrapText(Graphics g, string text, Font font, int maxWidth, int maxHeight, int lineHeight, bool preferSingleLine)
        {
            string[] lines = WrapTextRaw(g, text, font, maxWidth, maxHeight, lineHeight, preferSingleLine);
            if (lines == null || lines.Length < 2 || maxWidth < 96)
                return lines;

            // 넓은 문서 문단(400px 이상)은 원래처럼 폭을 꽉 채워 줄을 바꾼다 (폭을 줄여 가운데로 몰지 않음).
            // 마지막 줄에 낱말 하나만 외롭게 남을 때만 앞 줄 끝 낱말 하나를 내려 준다.
            if (maxWidth >= 400)
                return AvoidSingleWordLastLine(g, lines, font, maxWidth);
            if (lines.Length > 4)
                return lines;

            // Balanced multi-line typography: prevent ugly 1-word / 1-2 char orphan last lines
            // (e.g., "... 찾을 수 있는 곳 / 정보") by gently tightening target width while keeping the EXACT same line count.
            var unlimited = new Size(int.MaxValue, int.MaxValue);
            int maxW = 0;
            int lastW = 0;
            for (int i = 0; i < lines.Length; i++)
            {
                int w = TextRenderer.MeasureText(g, lines[i], font, unlimited, SingleLineFlags).Width;
                if (w > maxW) maxW = w;
                if (i == lines.Length - 1) lastW = w;
            }
            if (maxW < 90 || lastW * 100 >= maxW * 34)
                return lines;

            int[] percents = { 86, 76, 68 };
            string[] best = lines;
            int bestLastW = lastW;
            for (int p = 0; p < percents.Length; p++)
            {
                int narrowedW = Math.Max(64, (maxW * percents[p]) / 100);
                if (narrowedW >= maxW - 8) continue;
                string[] cand = WrapTextRaw(g, text, font, narrowedW, maxHeight, lineHeight, false);
                if (cand == null || cand.Length != lines.Length) break;
                int candLastW = TextRenderer.MeasureText(g, cand[cand.Length - 1], font, unlimited, SingleLineFlags).Width;
                if (candLastW > bestLastW + 8)
                {
                    best = cand;
                    bestLastW = candLastW;
                }
            }
            return best;
        }

        private static string[] AvoidSingleWordLastLine(Graphics g, string[] lines, Font font, int maxWidth)
        {
            int n = lines.Length;
            string last = lines[n - 1].Trim();
            if (last.IndexOf(' ') >= 0) return lines; // 마지막 줄에 낱말이 둘 이상이면 그대로
            string prev = lines[n - 2].TrimEnd();
            int cut = prev.LastIndexOf(' ');
            if (cut <= 0) return lines;
            string moved = prev.Substring(cut + 1) + " " + last;
            var unlimited = new Size(int.MaxValue, int.MaxValue);
            if (TextRenderer.MeasureText(g, moved, font, unlimited, SingleLineFlags).Width > maxWidth) return lines;
            var result = (string[])lines.Clone();
            result[n - 2] = prev.Substring(0, cut);
            result[n - 1] = moved;
            return result;
        }

        private static string[] WrapTextRaw(Graphics g, string text, Font font, int maxWidth, int maxHeight, int lineHeight, bool preferSingleLine)
        {
            var unlimited = new Size(int.MaxValue, int.MaxValue);
            int maxLines = Math.Max(1, maxHeight / lineHeight);

            if (TextRenderer.MeasureText(g, text, font, unlimited, SingleLineFlags).Width <= maxWidth)
                return new[] { text };

            if (preferSingleLine && maxLines == 1) return null;

            var lines = new List<string>();
            string[] words = text.Split(' ');
            string current = "";

            for (int w = 0; w < words.Length; w++)
            {
                string word = words[w];
                if (word.Length == 0) continue;
                string joined = current.Length == 0 ? word : current + " " + word;
                if (TextRenderer.MeasureText(g, joined, font, unlimited, SingleLineFlags).Width <= maxWidth)
                {
                    current = joined;
                    continue;
                }

                if (current.Length > 0)
                {
                    lines.Add(current);
                    if (lines.Count >= maxLines) return null;
                    current = "";
                }

                if (TextRenderer.MeasureText(g, word, font, unlimited, SingleLineFlags).Width <= maxWidth)
                {
                    current = word;
                    continue;
                }

                int pos = 0;
                while (pos < word.Length)
                {
                    int take = FitPrefixLength(g, word, pos, font, maxWidth);
                    if (take <= 0) return null;
                    string piece = word.Substring(pos, take);
                    pos += take;
                    if (pos < word.Length)
                    {
                        lines.Add(piece);
                        if (lines.Count >= maxLines) return null;
                    }
                    else
                    {
                        current = piece;
                    }
                }
            }

            if (current.Length > 0) lines.Add(current);
            return lines.Count <= maxLines ? lines.ToArray() : null;
        }

        private static int FitPrefixLength(Graphics g, string text, int start, Font font, int maxWidth)
        {
            var unlimited = new Size(int.MaxValue, int.MaxValue);
            int lo = 1;
            int hi = text.Length - start;
            int best = 0;
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                int w = TextRenderer.MeasureText(g, text.Substring(start, mid), font, unlimited, SingleLineFlags).Width;
                if (w <= maxWidth) { best = mid; lo = mid + 1; }
                else hi = mid - 1;
            }
            return best;
        }

        // 가림 상자와 번역 글을 그린다(화면 창과 시험용 그림 뽑기가 같이 쓴다)
        internal void PaintItems(Graphics g, List<RenderItem> items)
        {
            // Pass 1: Paint ALL opaque background cover rectangles first so no neighbor's box can ever slice already-drawn text.
            for (int idx = 0; idx < items.Count; idx++)
            {
                RenderItem item = items[idx];
                if (item.Fill != null)
                {
                    // 2단계 정밀 보정: 그라데이션 배경은 둘레 색을 이어 붙인 채움 그림으로 칠한다(픽셀을 섞지 않고 그대로)
                    InterpolationMode prevMode = g.InterpolationMode;
                    PixelOffsetMode prevOffset = g.PixelOffsetMode;
                    g.InterpolationMode = InterpolationMode.NearestNeighbor;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    try { g.DrawImage(item.Fill, item.Area); }
                    catch
                    {
                        paintBrush.Color = item.Background;
                        g.FillRectangle(paintBrush, item.Area);
                    }
                    g.InterpolationMode = prevMode;
                    g.PixelOffsetMode = prevOffset;
                    continue;
                }
                paintBrush.Color = item.Background;
                g.FillRectangle(paintBrush, item.Area);
            }

            // Pass 2: Paint ALL Korean glyphs on top with transparent background (zero inter-line descender slicing):
            // - Dark mode, translucent overlay (<100%), or large headings (>=17px): GDI+ AntiAliasGridFit (zero RGB ClearType fringe).
            // - Light mode at 100% opacity for small/medium text (<=16px): GDI TextRenderer pixel-grid hinting with transparent background.
            TextRenderingHint prevHint = g.TextRenderingHint;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            Region baseClip = null;
            try
            {
                for (int idx = 0; idx < items.Count; idx++)
                {
                    RenderItem item = items[idx];
                    bool useGdiPlus = RelativeLuminance(item.Background) < 0.30 || opacityPercent < 100 ||
                        (item.Font.Size >= 17f * activeDpiScale && !item.Smooth);

                    if (item.Lines != null && item.Lines.Length > 0)
                    {
                        int drawW = Math.Max(1, item.Area.Right - item.TextOriginX);
                        if (useGdiPlus)
                        {
                            textBrush.Color = item.Foreground;
                            StringFormat fmt = item.Center ? gdiPlusCenterFormat : gdiPlusLeftFormat;
                            for (int i = 0; i < item.Lines.Length; i++)
                            {
                                int ly = item.TextOriginY + i * item.LinePitch;
                                var rf = new RectangleF(item.TextOriginX, ly, drawW + 2, item.LineHeight + 2);
                                g.DrawString(item.Lines[i], item.Font, textBrush, rf, fmt);
                            }
                        }
                        else
                        {
                            TextFormatFlags drawFlags = SingleLineFlags |
                                (item.Center ? TextFormatFlags.HorizontalCenter : TextFormatFlags.Left);
                            // 2단계 정밀 보정: 작은 글자도 화면의 다른 글자처럼 가장자리를 부드럽게 그린다.
                            // 가림 상자 밖으로는 한 점도 나가지 않게 자른다(밖은 창의 투명색이라 섞이면 색 테가 생긴다).
                            bool smooth = item.Smooth;
                            if (smooth)
                            {
                                if (baseClip == null) baseClip = g.Clip;
                                g.SetClip(baseClip, CombineMode.Replace);
                                g.SetClip(item.Area, CombineMode.Intersect);
                                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                                drawFlags |= TextFormatFlags.PreserveGraphicsClipping;
                            }
                            for (int i = 0; i < item.Lines.Length; i++)
                            {
                                var lineRect = new Rectangle(item.TextOriginX, item.TextOriginY + i * item.LinePitch, drawW + 2, item.LineHeight + 1);
                                TextRenderer.DrawText(g, item.Lines[i], item.Font, lineRect, item.Foreground, Color.Transparent, drawFlags);
                            }
                            if (smooth)
                            {
                                g.SetClip(baseClip, CombineMode.Replace);
                                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                            }
                        }
                    }
                    else
                    {
                        TextFormatFlags fallbackFlags = TextFormatFlags.WordBreak | TextFormatFlags.NoPadding |
                            TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis |
                            (item.Center ? TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter : TextFormatFlags.Left);
                        TextRenderer.DrawText(g, item.FallbackText, item.Font, item.Area, item.Foreground, Color.Transparent, fallbackFlags);
                    }
                }
            }
            finally
            {
                g.TextRenderingHint = prevHint;
                if (baseClip != null)
                {
                    try { g.SetClip(baseClip, CombineMode.Replace); } catch { }
                    baseClip.Dispose();
                }
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (regionEditMode)
            {
                PaintRegionEditOverlay(e.Graphics);
                return;
            }

            PaintItems(e.Graphics, renderItems);

            // Dual-contrast green region border: crisp dark-green outer + bright emerald inner + corner accents.
            if (showRegionBorder && Width > 6 && Height > 6)
            {
                using (var darkPen = new Pen(BorderDark, 2f))
                using (var brightPen = new Pen(BorderBright, 2f))
                {
                    e.Graphics.DrawRectangle(darkPen, 1, 1, Width - 2, Height - 2);
                    if (Width > 10 && Height > 10)
                    {
                        brightPen.DashStyle = DashStyle.Dash;
                        e.Graphics.DrawRectangle(brightPen, 2, 2, Width - 5, Height - 5);

                        // Solid bright-green corner L-brackets for instant visibility on both light & dark themes.
                        int corner = Math.Min(12, Math.Min(Width / 4, Height / 4));
                        if (corner >= 4)
                        {
                            brightPen.DashStyle = DashStyle.Solid;
                            e.Graphics.DrawLine(brightPen, 1, 1, 1 + corner, 1);
                            e.Graphics.DrawLine(brightPen, 1, 1, 1, 1 + corner);
                            e.Graphics.DrawLine(brightPen, Width - 2 - corner, 1, Width - 2, 1);
                            e.Graphics.DrawLine(brightPen, Width - 2, 1, Width - 2, 1 + corner);
                            e.Graphics.DrawLine(brightPen, 1, Height - 2, 1 + corner, Height - 2);
                            e.Graphics.DrawLine(brightPen, 1, Height - 2 - corner, 1, Height - 2);
                            e.Graphics.DrawLine(brightPen, Width - 2 - corner, Height - 2, Width - 2, Height - 2);
                            e.Graphics.DrawLine(brightPen, Width - 2, Height - 2 - corner, Width - 2, Height - 2);
                        }
                    }
                }
            }
        }

        private void PaintRegionEditOverlay(Graphics g)
        {
            if (Width <= 4 || Height <= 4) return;
            using (var darkPen = new Pen(BorderDark, 2f))
            using (var brightPen = new Pen(BorderBright, 2f))
            {
                g.DrawRectangle(darkPen, 1, 1, Width - 2, Height - 2);
                if (Width > 8 && Height > 8)
                    g.DrawRectangle(brightPen, 3, 3, Width - 6, Height - 6);
            }

            // Bottom-right resize grip triangle
            int grip = Math.Min(14, Math.Min(Width - 4, Height - 4));
            if (grip >= 6)
            {
                Point[] tri =
                {
                    new Point(Width - 2, Height - 2 - grip),
                    new Point(Width - 2, Height - 2),
                    new Point(Width - 2 - grip, Height - 2)
                };
                using (var gripBrush = new SolidBrush(BorderBright))
                    g.FillPolygon(gripBrush, tri);
            }

            // High-contrast dark badge with move/resize hint & live dimensions
            string hint = Width >= 260
                ? "드래그 이동 · 모서리 크기 조절 (" + Width + "×" + Height + ")"
                : Width >= 120
                    ? "이동 (" + Width + "×" + Height + ")"
                    : Width + "×" + Height;
            Size sz = TextRenderer.MeasureText(g, hint, editHintFont);
            int bw = Math.Min(Width - 10, sz.Width + 14);
            int bh = Math.Min(Height - 10, sz.Height + 6);
            if (bw >= 36 && bh >= 16)
            {
                var badge = new Rectangle((Width - bw) / 2, Math.Max(5, (Height - bh) / 2), bw, bh);
                using (var bg = new SolidBrush(Color.FromArgb(20, 28, 34)))
                    g.FillRectangle(bg, badge);
                TextRenderer.DrawText(g, hint, editHintFont, badge, Color.White,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
            }
        }

        // WCAG 2.1 relative luminance and contrast ratio selection (fixes white text on yellow/cyan/bright green).
        internal static double RelativeLuminance(Color color)
        {
            double r = LinearizeChannel(color.R / 255.0);
            double g = LinearizeChannel(color.G / 255.0);
            double b = LinearizeChannel(color.B / 255.0);
            return 0.2126 * r + 0.7152 * g + 0.0722 * b;
        }

        private static double LinearizeChannel(double c)
        {
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        internal static Color ChooseTextColor(Color background)
        {
            double bgLum = RelativeLuminance(background);
            Color darkInk = Color.FromArgb(24, 30, 40);
            double darkLum = RelativeLuminance(darkInk);
            double contrastWithWhite = (1.0 + 0.05) / (bgLum + 0.05);
            double contrastWithDark = (bgLum + 0.05) / (darkLum + 0.05);
            return contrastWithDark >= contrastWithWhite ? darkInk : Color.White;
        }

        // Quantized 4-edge mode estimator resists underlines, borders, and neighboring glyphs (LockBits + stackalloc).
        internal static Color EstimateBackground(Bitmap image, Rectangle area, bool sampleInterior)
        {
            return TextStyleAnalyzer.EstimateBackgroundFast(image, area, sampleInterior);
        }

        private static int Clamp(int value, int min, int max)
        {
            return value < min ? min : (value > max ? max : value);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                fadeTimer.Dispose();
                paintBrush.Dispose();
                textBrush.Dispose();
                gdiPlusLeftFormat.Dispose();
                gdiPlusCenterFormat.Dispose();
                editHintFont.Dispose();
                foreach (Font font in fontPool.Values) font.Dispose();
                fontPool.Clear();
                layoutCache.Clear();
            }
            base.Dispose(disposing);
        }
    }
}
