using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;

namespace Lumi
{
    internal sealed class TextStyle
    {
        internal readonly Color Background;
        internal readonly Color Foreground;
        internal readonly float FontSizePx;
        internal readonly bool IsBold;
        internal readonly bool IsUnderline;
        internal readonly bool CenterAligned;
        internal readonly Rectangle InkBounds;
        internal readonly Rectangle CoverArea;
        internal readonly int RawLeftPad;
        internal readonly int RawRightPad;
        internal readonly int MeasuredLinePitch;
        internal readonly int RawBottomPad;
        // 2단계 정밀 보정에서만 채운다(1단계에서는 비어 있음)
        internal PageBackdrop Backdrop;   // 화면 그림 사본
        internal float StemPx;            // 글자 줄기 굵기(픽셀, 0 = 재지 않음)
        internal float MeasuredSizePx;    // 다듬기 전에 이 글만 재 본 크기
        internal Color StrokeColor;       // 원본 획의 가운데 색(HasStrokeColor 일 때만 뜻이 있음)
        internal bool HasStrokeColor;

        private TextStyle Carry(TextStyle next)
        {
            next.Backdrop = Backdrop;
            next.StemPx = StemPx;
            next.MeasuredSizePx = MeasuredSizePx;
            next.StrokeColor = StrokeColor;
            next.HasStrokeColor = HasStrokeColor;
            return next;
        }

        internal TextStyle(Color background, Color foreground, float fontSizePx, bool isBold, bool isUnderline,
            bool centerAligned, Rectangle inkBounds, Rectangle coverArea, int rawLeftPad = 0, int rawRightPad = 0,
            int measuredLinePitch = 0, int rawBottomPad = 0)
        {
            Background = background;
            Foreground = foreground;
            FontSizePx = fontSizePx;
            IsBold = isBold;
            IsUnderline = isUnderline;
            CenterAligned = centerAligned;
            InkBounds = inkBounds;
            CoverArea = coverArea;
            RawLeftPad = rawLeftPad;
            RawRightPad = rawRightPad;
            MeasuredLinePitch = measuredLinePitch;
            RawBottomPad = rawBottomPad;
        }

        internal TextStyle WithFontSize(float newSizePx)
        {
            if (Math.Abs(newSizePx - FontSizePx) < 0.01f) return this;
            return Carry(new TextStyle(Background, Foreground, newSizePx, IsBold, IsUnderline, CenterAligned,
                InkBounds, CoverArea, RawLeftPad, RawRightPad, MeasuredLinePitch, RawBottomPad));
        }

        internal TextStyle WithHarmonized(Color newBg, Color newFg, float newSizePx, bool newBold)
        {
            if (newBg.ToArgb() == Background.ToArgb() && newFg.ToArgb() == Foreground.ToArgb() &&
                Math.Abs(newSizePx - FontSizePx) < 0.01f && newBold == IsBold)
                return this;
            return Carry(new TextStyle(newBg, newFg, newSizePx, newBold, IsUnderline, CenterAligned,
                InkBounds, CoverArea, RawLeftPad, RawRightPad, MeasuredLinePitch, RawBottomPad));
        }

        internal TextStyle WithPolishedGeometry(Color newFg, Rectangle newInkBounds)
        {
            if (newFg.ToArgb() == Foreground.ToArgb() && newInkBounds == InkBounds)
                return this;
            return Carry(new TextStyle(Background, newFg, FontSizePx, IsBold, IsUnderline, CenterAligned,
                newInkBounds, CoverArea, RawLeftPad, RawRightPad, MeasuredLinePitch, RawBottomPad));
        }

        // 가림 영역만 바꾼다(2단계: 글 앞의 작은 그림을 덮지 않게)
        internal TextStyle WithCoverArea(Rectangle newCover)
        {
            if (newCover == CoverArea) return this;
            return Carry(new TextStyle(Background, Foreground, FontSizePx, IsBold, IsUnderline, CenterAligned,
                InkBounds, newCover, RawLeftPad, RawRightPad, MeasuredLinePitch, RawBottomPad));
        }
    }

    // Fast single-LockBits pixel analyzer that extracts exact ink position, typography-calibrated font size,
    // alignment, bold stroke weight, original foreground color, underline, and safe horizontal expansion space.
    internal static class TextStyleAnalyzer
    {
        [ThreadStatic] private static int[] scratchInts;
        [ThreadStatic] private static bool[] scratchBools;

        internal static unsafe Color EstimateBackgroundFast(Bitmap image, Rectangle area, bool sampleInterior)
        {
            if (image == null || image.Width <= 0 || image.Height <= 0) return Color.FromArgb(30, 30, 30);
            var full = new Rectangle(Point.Empty, image.Size);
            BitmapData data = image.LockBits(full, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            try
            {
                return EstimateBackgroundLocked(data, image.Width, image.Height, area, sampleInterior);
            }
            finally { image.UnlockBits(data); }
        }

        internal static unsafe TextStyle AnalyzeSingle(Bitmap image, Rectangle area, int lineCount, bool sampleInterior, string sourceText = null)
        {
            var full = new Rectangle(Point.Empty, image.Size);
            BitmapData data = image.LockBits(full, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            try
            {
                return AnalyzeLocked(data, image.Width, image.Height, area, lineCount, sampleInterior, sourceText);
            }
            finally { image.UnlockBits(data); }
        }

        internal static unsafe List<TextPatch> ApplyStylesAndExpand(Bitmap image, List<TextPatch> rawPatches,
            OverlayStyleMode styleMode = OverlayStyleMode.HarmonizedOriginal, bool isStage2Refine = false)
        {
            if (rawPatches == null || rawPatches.Count == 0) return rawPatches;
            var styled = new List<TextPatch>(rawPatches.Count);
            var full = new Rectangle(Point.Empty, image.Size);
            PageBackdrop backdrop = null;
            BitmapData data = image.LockBits(full, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            try
            {
                // 2단계 정밀 보정: 화면 그림 사본을 한 번 떠 둔다(1단계는 뜨지 않는다)
                if (isStage2Refine) backdrop = PageBackdrop.FromLocked(data, image.Width, image.Height);
                for (int i = 0; i < rawPatches.Count; i++)
                {
                    TextPatch p = rawPatches[i];
                    string shownText = p.Text;
                    TextStyle style = AnalyzeLocked(data, image.Width, image.Height, p.Area, p.LineCount, p.FromUiAutomation, p.SourceText, isStage2Refine);
                    if (backdrop != null)
                    {
                        // 아이콘 글꼴의 글자는 그릴 수 없으니 번역 글에서 뺀다(빈칸으로 보이지 않게)
                        shownText = Stage2Polish.DropIconChars(shownText);
                        // 그림을 글로 잘못 읽은 것(아이콘 하나, 사진 무늬)은 그리지 않는다
                        if (!p.FromUiAutomation && p.LineCount <= 1 &&
                            Stage2Polish.LooksLikeNonText(backdrop, p.Area, style.InkBounds, style.Background, p.SourceText))
                            continue;
                        // 글 앞에 붙은 작은 그림(국기·아이콘)은 글 자리에서 떼어 내고 글만 다시 잰다
                        Rectangle textOnly;
                        int iconRight;
                        bool misreadToken;
                        if (!p.FromUiAutomation && p.LineCount <= 1 &&
                            Stage2Polish.FindLeadingIcon(backdrop, p.Area, style.Background, p.SourceText, out textOnly, out iconRight, out misreadToken))
                        {
                            string textSource = p.SourceText;
                            bool keepWhole = false;
                            if (misreadToken)
                            {
                                // 아이콘을 글자로 잘못 읽은 것: 번역 글 앞에 붙은 그 글자도 뗀다.
                                // 번역 글이 그 글자로 시작하지 않으면(낱말 순서가 바뀜) 손대지 않고 통째로 둔다.
                                string dropped = Stage2Polish.DropLeadingToken(p.SourceText, shownText);
                                if (dropped == null || shownText == null || dropped.Length == shownText.Length) keepWhole = true;
                                else
                                {
                                    shownText = dropped;
                                    textSource = Stage2Polish.DropLeadingToken(p.SourceText, p.SourceText);
                                }
                            }
                            if (!keepWhole)
                            {
                                TextStyle trimmed = AnalyzeLocked(data, image.Width, image.Height, textOnly, p.LineCount, false, textSource, true);
                                if (trimmed.CoverArea.Left <= iconRight && trimmed.CoverArea.Right > iconRight + 8)
                                    trimmed = trimmed.WithCoverArea(Rectangle.FromLTRB(iconRight + 1, trimmed.CoverArea.Top, trimmed.CoverArea.Right, trimmed.CoverArea.Bottom));
                                // 그림이 글보다 키가 커서 읽기 상자가 위아래로 부풀었으면, 가림 영역도 글 높이에 맞춰 줄인다
                                // (그림 높이만큼 덮으면 단추 바탕보다 큰 상자가 희미하게 비친다)
                                if (!trimmed.InkBounds.IsEmpty)
                                {
                                    int vPad = Math.Max(2, (int)Math.Round(trimmed.InkBounds.Height * 0.35));
                                    int newTop = Math.Max(trimmed.CoverArea.Top, trimmed.InkBounds.Top - vPad);
                                    int newBottom = Math.Min(trimmed.CoverArea.Bottom, trimmed.InkBounds.Bottom + vPad);
                                    if (newBottom - newTop >= 6 && trimmed.CoverArea.Height - (newBottom - newTop) >= 4)
                                        trimmed = trimmed.WithCoverArea(Rectangle.FromLTRB(trimmed.CoverArea.Left, newTop, trimmed.CoverArea.Right, newBottom));
                                }
                                style = trimmed;
                            }
                        }
                        // 글머리 기호(• ■ 등)까지 글자로 읽었는데 원본 기호가 읽기 상자 왼쪽에 그대로 보일 때:
                        // 번역 글 앞의 기호를 뗀다(기호가 두 번 보이지 않게)
                        if (!p.FromUiAutomation && Stage2Polish.StartsWithBullet(p.SourceText) && Stage2Polish.StartsWithBullet(shownText) &&
                            Stage2Polish.HasBulletLeftOf(backdrop, p.Area, style.InkBounds, style.Background, p.LineCount))
                            shownText = Stage2Polish.DropBullet(shownText);
                        // 여러 줄 글: 줄 띠를 '내려가는 글자가 있는 줄·없는 줄'로 갈라서 글자 크기를 다시 잰다
                        if (!p.FromUiAutomation && p.LineCount >= 2)
                        {
                            double multiEm = Stage2Polish.MultiLineEm(backdrop, style.InkBounds, style.Background, p.SourceText);
                            if (multiEm > 0.0)
                            {
                                float multiPx = CalibrateHangulOpticalSize(multiEm);
                                if (Math.Abs(multiPx - style.FontSizePx) >= 0.5f) style = style.WithFontSize(multiPx);
                            }
                        }
                        // 위첨자 각주([1] 같은 것)가 글 높이를 키웠으면 그만큼 글자 크기를 바로잡는다
                        if (!p.FromUiAutomation && p.LineCount <= 1 && Stage2Polish.HasCitationMark(p.SourceText))
                        {
                            float bodyRatio = Stage2Polish.BodyHeightRatio(backdrop, style.InkBounds, style.Background);
                            if (bodyRatio < 0.92f)
                            {
                                int unusedLower;
                                double fullScale = ComputeLatinEmScale(p.SourceText, out unusedLower);
                                double bodyScale = ComputeLatinEmScale(Stage2Polish.StripCitationMarks(p.SourceText), out unusedLower);
                                float fixedPx = (float)Math.Round(style.FontSizePx * bodyRatio * bodyScale / fullScale * 2.0) / 2f;
                                if (fixedPx >= 8f && fixedPx < style.FontSizePx) style = style.WithFontSize(fixedPx);
                            }
                        }
                        // 여러 줄 글도 줄마다 각주가 붙어 있으면(표 아래 주석 같은 것) 줄 높이가 부풀어 재진다
                        if (!p.FromUiAutomation && p.LineCount >= 2 && Stage2Polish.HasCitationMark(p.SourceText))
                        {
                            float bodyRatio = Stage2Polish.MultiLineBodyRatio(backdrop, style.InkBounds, style.Background, p.LineCount);
                            if (bodyRatio < 0.92f)
                            {
                                float fixedPx = (float)Math.Round(style.FontSizePx * bodyRatio * 2.0) / 2f;
                                if (fixedPx >= 8f && fixedPx < style.FontSizePx) style = style.WithFontSize(fixedPx);
                            }
                        }
                        style.MeasuredSizePx = style.FontSizePx;
                        // 원본 획 색을 재 둔다(색 맞추기가 끝난 뒤 원본과 뚜렷이 달라진 글자색을 되돌릴 때 쓴다)
                        Color strokeColor;
                        if (Stage2Polish.StrokeColor(backdrop, style.InkBounds, style.Background, out strokeColor))
                        {
                            style.StrokeColor = strokeColor;
                            style.HasStrokeColor = true;
                        }
                        if (style.FontSizePx >= 8f)
                        {
                            // 잰 글자색이 원본 획 색과 딴판이면(견줌이 약해 기본색으로 바뀐 글) 줄기는 원본 획 색으로 잰다
                            Color stemFg = style.HasStrokeColor && Stage2Polish.ColorGap(style.Foreground, strokeColor) >= 60
                                ? strokeColor : style.Foreground;
                            style.StemPx = Stage2Polish.MeasureStem(backdrop, style.InkBounds, style.Background, stemFg,
                                p.LineCount <= 1 ? 0 : (int)Math.Round(style.FontSizePx * 0.9f));
                        }
                    }
                    // Use tight CoverArea (only over actual glyphs + 1-2px) so nearby icons/borders stay untouched.
                    Rectangle baseArea = style.CoverArea.Width >= 6 && style.CoverArea.Height >= 6 ? style.CoverArea : p.Area;
                    styled.Add(new TextPatch(baseArea, shownText, style.Background, p.LineCount, p.FromUiAutomation, style, baseArea, p.SourceText));
                }
            }
            finally { image.UnlockBits(data); }

            // 2단계 정밀 보정: 같은 줄에 나란한 쌍둥이 글(잉크 위·아래 끝과 색이 같은 글)은 같은 크기로 맞춘다
            if (backdrop != null) Stage2Polish.AlignRowTwins(styled);

            // Harmonize sibling items in the same menu row or vertical list column to their median optical size (<0.02ms).
            // 2단계 정밀 보정: 문단과 같은 글꼴로 놓인 한 줄 글은, 형제 글끼리 크기를 맞추기 전에 먼저 문단 크기로 맞춘다
            // (잘못 작게 재진 본문 한 줄이 바로 아래 코드 줄과 묶여 함께 틀어지는 것을 막는다)
            if (backdrop != null) Stage2Polish.AlignParagraphKin(styled);

            HarmonizeSiblingFontSizes(styled, isStage2Refine);

            // 2단계 정밀 보정: 나뉘어 읽힌 한 문단, 같은 왼쪽 줄에 선 소제목들, 목록에서 접힌 항목은 같은 크기로 맞춘다
            if (backdrop != null) Stage2Polish.AlignColumnKin(styled);

            // Page-level palette, typography tier, and bold consistency harmonization (<0.2ms).
            if (styleMode != OverlayStyleMode.StrictOriginal)
                HarmonizePageStyles(styled, styleMode, backdrop != null);

            // 2단계 정밀 보정: 굵기를 줄기 굵기 실측값으로 다시 정한다(같은 글꼴·같은 굵기는 같은 값이 나오므로 이웃끼리 뒤섞이지 않는다)
            if (backdrop != null && styleMode != OverlayStyleMode.UnifiedReading)
                Stage2Polish.RefineWeights(styled);

            // Column left-edge snap, row baseline alignment & reading contrast (<0.1ms):
            // Run on BOTH Stage 1 and Stage 2 so initial local translations are already grid-aligned with zero wobble!
            if (styleMode != OverlayStyleMode.StrictOriginal)
                HarmonizeStage2Typography(styled);

            // 2단계 정밀 보정: 색 맞추기 뒤에 원본과 뚜렷이 달라진 글자색(옅게 쓴 부제, 연한 색 링크)은 원본 획 색으로 되돌린다
            if (backdrop != null && styleMode != OverlayStyleMode.UnifiedReading)
                Stage2Polish.RefineTextColors(styled);

            // 2단계 정밀 보정: 자리 잡기 단계에서 쓸 화면 그림 사본을 글 모양에 달아 둔다
            if (backdrop != null)
            {
                for (int i = 0; i < styled.Count; i++)
                    if (styled[i].Style != null) styled[i].Style.Backdrop = backdrop;
            }

            // Compute non-overlapping smart horizontal expansion areas so Korean text keeps harmonized font size
            // without isolated lines shrinking unnecessarily (for both single-line and multi-line patches).
            var resolved = new List<TextPatch>(styled.Count);
            for (int i = 0; i < styled.Count; i++)
            {
                TextPatch p = styled[i];
                Rectangle expanded = p.Area;
                if (p.Style != null && (p.Style.RawLeftPad > 2 || p.Style.RawRightPad > 2))
                {
                    int maxLeft = p.LineCount <= 1 ? (p.Area.Left - p.Style.RawLeftPad) : p.Area.Left;
                    int maxRight = p.Area.Right + p.Style.RawRightPad;
                    for (int j = 0; j < styled.Count; j++)
                    {
                        if (i == j) continue;
                        Rectangle other = styled[j].Area;
                        if (other.Bottom <= p.Area.Top || other.Top >= p.Area.Bottom) continue;
                        if (other.Right <= p.Area.Left) maxLeft = Math.Max(maxLeft, other.Right + 4);
                        if (other.Left >= p.Area.Right) maxRight = Math.Min(maxRight, other.Left - 4);
                    }
                    int finalLeft = Math.Min(p.Area.Left, maxLeft);
                    int finalRight = Math.Max(p.Area.Right, maxRight);
                    if (finalRight > finalLeft)
                        expanded = Rectangle.FromLTRB(finalLeft, p.Area.Top, finalRight, p.Area.Bottom);
                }
                resolved.Add(new TextPatch(p.Area, p.Text, p.Background, p.LineCount, p.FromUiAutomation, p.Style, expanded, p.SourceText));
            }
            return resolved;
        }

        private static unsafe TextStyle AnalyzeLocked(BitmapData data, int imgW, int imgH, Rectangle area,
            int lineCount, bool sampleInterior, string sourceText, bool probeMultiLineBottom = false)
        {
            Rectangle screen = new Rectangle(0, 0, imgW, imgH);
            Rectangle clipped = Rectangle.Intersect(screen, area);
            if (clipped.Width < 4 || clipped.Height < 4)
            {
                Color fallbackBg = Color.FromArgb(30, 30, 30);
                return new TextStyle(fallbackBg, Color.White, 14, false, false, false, clipped, clipped);
            }

            Color bg = EstimateBackgroundLocked(data, imgW, imgH, clipped, sampleInterior);
            int bgR = bg.R, bgG = bg.G, bgB = bg.B;

            int h = clipped.Height;
            int w = clipped.Width;

            // For UIA controls (buttons, inputs, cards), exclude 1-3px outer borders so borders are never measured as text ink.
            int scanLeft = 0, scanRight = w - 1, scanTop = 0, scanBottom = h - 1;
            if (sampleInterior && w >= 14 && h >= 14)
            {
                const int borderThresh = 28;
                for (int edge = 0; edge < 3 && scanTop < scanBottom - 6; edge++)
                {
                    if (RowDiffRatio(data, clipped.Left, clipped.Top + scanTop, w, bgR, bgG, bgB, borderThresh) >= 58)
                        scanTop++;
                    else break;
                }
                for (int edge = 0; edge < 3 && scanBottom > scanTop + 6; edge++)
                {
                    if (RowDiffRatio(data, clipped.Left, clipped.Top + scanBottom, w, bgR, bgG, bgB, borderThresh) >= 58)
                        scanBottom--;
                    else break;
                }
                for (int edge = 0; edge < 3 && scanLeft < scanRight - 6; edge++)
                {
                    if (ColDiffRatio(data, clipped.Left + scanLeft, clipped.Top + scanTop, scanBottom - scanTop + 1, bgR, bgG, bgB, borderThresh) >= 58)
                        scanLeft++;
                    else break;
                }
                for (int edge = 0; edge < 3 && scanRight > scanLeft + 6; edge++)
                {
                    if (ColDiffRatio(data, clipped.Left + scanRight, clipped.Top + scanTop, scanBottom - scanTop + 1, bgR, bgG, bgB, borderThresh) >= 58)
                        scanRight--;
                    else break;
                }
            }

            // 둥근 배지·단추를 통째로 덮은 상자는 모서리에 바깥 바탕이 보인다. 가장자리에서 이어지는 바깥 바탕은 글자가 아니다
            bool rounded = !sampleInterior && lineCount <= 1 && h >= 10 && h <= 60 && CornersOutside(data, clipped, bgR, bgG, bgB);

            // Pass 1: Find max color distance from background inside the text zone to set adaptive ink thresholds.
            int maxDist = 0;
            int stepX = (scanRight - scanLeft + 1) > 320 ? 2 : 1;
            int stepY = (scanBottom - scanTop + 1) > 160 ? 2 : 1;
            for (int ry = scanTop; ry <= scanBottom; ry += stepY)
            {
                uint* row = (uint*)((byte*)data.Scan0 + (clipped.Top + ry) * data.Stride);
                int from = scanLeft, to = scanRight;
                if (rounded) SkipOutside(row, clipped.Left, bgR, bgG, bgB, ref from, ref to);
                for (int rx = from; rx <= to; rx += stepX)
                {
                    int d = ColorDist(row[clipped.Left + rx], bgR, bgG, bgB);
                    if (d > maxDist) maxDist = d;
                }
            }

            if (maxDist < 36)
            {
                int fallbackFont = Clamp((int)Math.Round((scanBottom - scanTop + 1) * 0.78), 9, 72);
                return new TextStyle(bg, OverlayWindow.ChooseTextColor(bg), fallbackFont, false, false, false, clipped, clipped);
            }

            int inkThresh = Math.Max(40, maxDist * 38 / 100);
            int boldThresh = Math.Max(46, maxDist * 50 / 100);
            int coreThresh = Math.Max(56, maxDist * 68 / 100);
            int peakThresh = Math.Max(64, maxDist * 84 / 100);

            int neededInts = h * 6;
            if (scratchInts == null || scratchInts.Length < neededInts)
                scratchInts = new int[Math.Max(neededInts, 512 * 6)];
            if (scratchBools == null || scratchBools.Length < h)
                scratchBools = new bool[Math.Max(h, 512)];

            int[] buf = scratchInts;
            int offMaxRun = h;
            int offRunSum = h * 2;
            int offRunCount = h * 3;
            int offMinX = h * 4;
            int offMaxX = h * 5;

            for (int ry = 0; ry < h; ry++)
            {
                buf[ry] = 0;
                buf[offMaxRun + ry] = 0;
                buf[offRunSum + ry] = 0;
                buf[offRunCount + ry] = 0;
                buf[offMinX + ry] = w;
                buf[offMaxX + ry] = -1;
                scratchBools[ry] = false;
            }

            int minInkX = w, maxInkX = -1;
            long fgR = 0, fgG = 0, fgB = 0;
            int fgCount = 0;
            long peakR = 0, peakG = 0, peakB = 0;
            int peakCount = 0;
            int coreRunSumTotal = 0, coreRunCountTotal = 0, coreInkTotal = 0;
            int boldRunSumTotal = 0, boldRunCountTotal = 0, boldInkTotal = 0;

            for (int ry = scanTop; ry <= scanBottom; ry++)
            {
                uint* row = (uint*)((byte*)data.Scan0 + (clipped.Top + ry) * data.Stride);
                int run = 0;
                int maxRun = 0;
                int runSum = 0;
                int runCount = 0;
                int coreRun = 0;
                int boldRun = 0;
                int count = 0;
                int rMin = w, rMax = -1;

                int from = scanLeft, to = scanRight;
                if (rounded) SkipOutside(row, clipped.Left, bgR, bgG, bgB, ref from, ref to);
                for (int rx = from; rx <= to; rx++)
                {
                    uint px = row[clipped.Left + rx];
                    int d = ColorDist(px, bgR, bgG, bgB);
                    if (d >= inkThresh)
                    {
                        count++;
                        run++;
                        if (rx < rMin) rMin = rx;
                        if (rx > rMax) rMax = rx;
                        if (rx < minInkX) minInkX = rx;
                        if (rx > maxInkX) maxInkX = rx;
                        if (d >= boldThresh)
                        {
                            boldInkTotal++;
                            boldRun++;
                        }
                        else if (boldRun > 0)
                        {
                            boldRunSumTotal += boldRun;
                            boldRunCountTotal++;
                            boldRun = 0;
                        }
                        if (d >= coreThresh)
                        {
                            coreInkTotal++;
                            coreRun++;
                            fgR += (px >> 16) & 255u;
                            fgG += (px >> 8) & 255u;
                            fgB += px & 255u;
                            fgCount++;
                            if (d >= peakThresh)
                            {
                                peakR += (px >> 16) & 255u;
                                peakG += (px >> 8) & 255u;
                                peakB += px & 255u;
                                peakCount++;
                            }
                        }
                        else if (coreRun > 0)
                        {
                            coreRunSumTotal += coreRun;
                            coreRunCountTotal++;
                            coreRun = 0;
                        }
                    }
                    else
                    {
                        if (run > 0)
                        {
                            if (run > maxRun) maxRun = run;
                            runSum += run;
                            runCount++;
                            run = 0;
                        }
                        if (boldRun > 0)
                        {
                            boldRunSumTotal += boldRun;
                            boldRunCountTotal++;
                            boldRun = 0;
                        }
                        if (coreRun > 0)
                        {
                            coreRunSumTotal += coreRun;
                            coreRunCountTotal++;
                            coreRun = 0;
                        }
                    }
                }
                if (run > 0)
                {
                    if (run > maxRun) maxRun = run;
                    runSum += run;
                    runCount++;
                }
                if (boldRun > 0)
                {
                    boldRunSumTotal += boldRun;
                    boldRunCountTotal++;
                }
                if (coreRun > 0)
                {
                    coreRunSumTotal += coreRun;
                    coreRunCountTotal++;
                }

                buf[ry] = count;
                buf[offMaxRun + ry] = maxRun;
                buf[offRunSum + ry] = runSum;
                buf[offRunCount + ry] = runCount;
                buf[offMinX + ry] = rMin;
                buf[offMaxX + ry] = rMax;
            }

            int inkSpanW = maxInkX >= minInkX ? (maxInkX - minInkX + 1) : 0;
            if (inkSpanW < 4 || fgCount == 0)
            {
                int fallbackFont = Clamp((int)Math.Round(h * 0.78), 9, 72);
                return new TextStyle(bg, OverlayWindow.ChooseTextColor(bg), fallbackFont, false, false, false, clipped, clipped);
            }

            int lastInkRow = h - 1;
            while (lastInkRow > 0 && buf[lastInkRow] == 0) lastInkRow--;
            int firstInkRow = 0;
            while (firstInkRow < lastInkRow && buf[firstInkRow] == 0) firstInkRow++;

            // Detect thin horizontal underline in bottom 28% of ink zone.
            bool isUnderline = false;
            bool[] isUnderlineRow = scratchBools;
            int totalInkHeight = lastInkRow - firstInkRow + 1;
            if (lineCount <= 1 && inkSpanW >= 18 && totalInkHeight >= 8)
            {
                int ulStart = firstInkRow + (totalInkHeight * 70) / 100;
                for (int ry = ulStart; ry <= lastInkRow; ry++)
                {
                    int mr = buf[offMaxRun + ry];
                    if (mr * 100 >= inkSpanW * 58 && mr >= 16)
                    {
                        bool aboveClear = ry >= 2 && buf[offMaxRun + ry - 2] * 100 < inkSpanW * 45;
                        bool belowClear = ry + 2 >= h || buf[offMaxRun + ry + 2] * 100 < inkSpanW * 45;
                        if (aboveClear || belowClear)
                        {
                            isUnderline = true;
                            isUnderlineRow[ry] = true;
                        }
                    }
                }
            }

            // Recompute tight glyph bounds excluding underline rows.
            int glyphTop = h, glyphBottom = -1;
            int glyphLeft = w, glyphRight = -1;
            int totalRuns = 0, totalRunLen = 0, totalInkPx = 0;
            for (int ry = firstInkRow; ry <= lastInkRow; ry++)
            {
                int ri = buf[ry];
                if (isUnderlineRow[ry] || ri == 0) continue;
                if (ry < glyphTop) glyphTop = ry;
                if (ry > glyphBottom) glyphBottom = ry;
                if (buf[offMinX + ry] < glyphLeft) glyphLeft = buf[offMinX + ry];
                if (buf[offMaxX + ry] > glyphRight) glyphRight = buf[offMaxX + ry];
                totalInkPx += ri;
                totalRuns += buf[offRunCount + ry];
                totalRunLen += buf[offRunSum + ry];
            }

            if (glyphBottom < glyphTop) { glyphTop = firstInkRow; glyphBottom = lastInkRow; }
            if (glyphRight < glyphLeft) { glyphLeft = minInkX; glyphRight = maxInkX; }

            int glyphHeight = glyphBottom - glyphTop + 1;
            int glyphWidth = glyphRight - glyphLeft + 1;
            int measuredLinePitch;
            double latinEmPx = EstimateLatinEmSizePx(buf, isUnderlineRow, glyphTop, glyphBottom, lineCount, glyphHeight, sourceText, out measuredLinePitch);
            double singleLineGlyphH = lineCount <= 1 ? glyphHeight : Math.Max(6.0, latinEmPx / 1.09);
            float fontSizePx = CalibrateHangulOpticalSize(latinEmPx);

            // Bold detection measured at 50% ink depth (boldThresh) — calibrated empirically against real Chrome DirectWrite
            // Bold headings/nav labels (cr>=0.180, cd>=0.285) vs Regular 400 body prose (cr<=0.167 or cd<=0.280),
            // so H2/H3 headings & bold sidebar headers keep their true Bold weight while body paragraphs stay clean Regular!
            bool isBold = false;
            if (fontSizePx >= 11.5f && singleLineGlyphH >= 7.0)
            {
                double effectiveArea = Math.Max(1.0, (double)glyphWidth * Math.Max(1, glyphHeight));
                bool isMultiLineBodyProse = lineCount >= 2 && glyphWidth >= 220 && fontSizePx <= 19.0f;
                if (boldRunCountTotal >= 6)
                {
                    double boldAvgStroke = (double)boldRunSumTotal / boldRunCountTotal;
                    double boldRatio = boldAvgStroke / singleLineGlyphH;
                    double boldDensity = boldInkTotal / effectiveArea;
                    if (isMultiLineBodyProse)
                    {
                        isBold = boldRatio >= 0.215 && boldDensity >= 0.305;
                    }
                    else if (lineCount >= 2)
                    {
                        // Multi-line bold headings (e.g. the two-line title of a technical blog post):
                        // line spacing dilutes full-box area density, so rely on stroke ratio with relaxed density floor.
                        isBold = (boldRatio >= 0.188 && boldDensity >= 0.175) || (boldRatio >= 0.225);
                    }
                    else
                    {
                        isBold = (boldRatio >= 0.182 && boldDensity >= 0.285) || (boldRatio >= 0.235 && boldDensity >= 0.220);
                    }
                }
                else if (coreRunCountTotal >= 6)
                {
                    double coreAvgStroke = (double)coreRunSumTotal / coreRunCountTotal;
                    double coreRatio = coreAvgStroke / singleLineGlyphH;
                    double coreDensity = coreInkTotal / effectiveArea;
                    isBold = isMultiLineBodyProse
                        ? (coreRatio >= 0.240 && coreDensity >= 0.260)
                        : ((coreRatio >= 0.185 && coreDensity >= 0.210) || (coreRatio >= 0.235));
                }
            }

            // Crisp peak-contrast foreground color extraction (avoids averaging semi-transparent AA fringe gray pixels).
            Color extractedFg = peakCount >= 4
                ? Color.FromArgb((int)(peakR / peakCount), (int)(peakG / peakCount), (int)(peakB / peakCount))
                : Color.FromArgb((int)(fgR / fgCount), (int)(fgG / fgCount), (int)(fgB / fgCount));
            Color finalFg = ContrastRatio(bg, extractedFg) >= 2.8
                ? extractedFg
                : OverlayWindow.ChooseTextColor(bg);

            // Exact pixel bounds of the ink glyphs (and underline if present).
            Rectangle inkBounds = Rectangle.FromLTRB(
                clipped.Left + glyphLeft,
                clipped.Top + glyphTop,
                clipped.Left + glyphRight + 1,
                clipped.Top + glyphBottom + 1);

            // Tight cover area over actual original text + underline (+2-3px margin to prevent fringe bleed or clipping).
            // For OCR detections (!sampleInterior), ALWAYS cover at least the full OCR box (clipped ±2..3px) AND sweep
            // up to 10px outward above/below if tall hero ascenders/descenders extend beyond the DBNet box (fixes giant headings).
            int coverBottomRow = isUnderline ? lastInkRow : glyphBottom;
            int coverLeft = clipped.Left + Math.Min(minInkX, glyphLeft) - 2;
            int coverTop = clipped.Top + glyphTop - 2;
            int coverRight = clipped.Left + Math.Max(maxInkX, glyphRight) + 4;
            int coverBottom = clipped.Top + coverBottomRow + 3;
            if (!sampleInterior && !rounded)
            {
                coverLeft = Math.Min(coverLeft, clipped.Left - 2);
                coverRight = Math.Max(coverRight, clipped.Right + 3);
                if (h >= 24)
                {
                    coverTop = Math.Min(coverTop, clipped.Top - 2);
                    coverBottom = Math.Max(coverBottom, clipped.Bottom + 3);
                }
                else
                {
                    // Dense 11-23px list rows (e.g. Hacker News) have tight 2-3px vertical gaps; keep top/bottom tight (+-1px).
                    coverTop = Math.Min(coverTop, clipped.Top - 1);
                    coverBottom = Math.Max(coverBottom, clipped.Bottom + 1);
                }

                // Outward ink-sweep ONLY on large display headings (h >= 24px) where DBNet boxes can clip tall ascenders/descenders.
                int sweepCap = h >= 24 ? Math.Min(12, Math.Max(4, h / 5)) : 0;
                int sxL = Math.Max(0, coverLeft);
                int sxR = Math.Min(imgW - 1, coverRight - 1);
                if (sweepCap > 0 && sxR > sxL + 4)
                {
                    int xStep = (sxR - sxL) > 160 ? 2 : 1;
                    int sampleCols = Math.Max(1, (sxR - sxL) / xStep + 1);
                    int maxBorderHits = Math.Max(4, (sampleCols * 65) / 100);
                    // Sweep upward over protruding tall ascenders + AA fringes (stops before solid horizontal borders)
                    for (int step = 0; step < sweepCap && coverTop > 0; step++)
                    {
                        int probeY = coverTop - 1;
                        uint* pRow = (uint*)((byte*)data.Scan0 + probeY * data.Stride);
                        int hits = 0;
                        for (int pxX = sxL; pxX <= sxR; pxX += xStep)
                        {
                            if (ColorDist(pRow[pxX], bgR, bgG, bgB) >= inkThresh)
                                hits++;
                        }
                        if (hits == 0 || hits > maxBorderHits) break;
                        coverTop = probeY;
                    }
                    if (coverTop < clipped.Top - 2 && coverTop > 0) coverTop--;

                    // Sweep downward over protruding descenders + AA fringes
                    for (int step = 0; step < sweepCap && coverBottom < imgH; step++)
                    {
                        int probeY = coverBottom;
                        uint* pRow = (uint*)((byte*)data.Scan0 + probeY * data.Stride);
                        int hits = 0;
                        for (int pxX = sxL; pxX <= sxR; pxX += xStep)
                        {
                            if (ColorDist(pRow[pxX], bgR, bgG, bgB) >= inkThresh)
                                hits++;
                        }
                        if (hits == 0 || hits > maxBorderHits) break;
                        coverBottom = probeY + 1;
                    }
                    if (coverBottom > clipped.Bottom + 3 && coverBottom < imgH) coverBottom++;
                }
            }
            Rectangle tightCover = Rectangle.Intersect(screen, Rectangle.FromLTRB(
                coverLeft, coverTop, coverRight, coverBottom));

            // Determine true horizontal alignment: only center when text is genuinely centered inside a wider button/control.
            int innerW = Math.Max(1, scanRight - scanLeft + 1);
            int leftGap = Math.Max(0, glyphLeft - scanLeft);
            int rightGap = Math.Max(0, scanRight - glyphRight);
            bool centerAligned = sampleInterior && lineCount <= 1 &&
                leftGap >= 6 && rightGap >= 6 &&
                Math.Abs(leftGap - rightGap) <= Math.Max(8, innerW / 8);

            // Always use tightCover so button borders, rounded corners, and adjacent icons are never painted over.
            Rectangle coverArea = tightCover;

            // Measure clean same-background padding around coverArea for smart expansion without shrinking font size.
            int rawLeftPad = 0, rawRightPad = 0, rawBottomPad = 0;
            if (lineCount <= 1)
            {
                int probeMax = Math.Min(220, Math.Max(80, coverArea.Width * 3 / 4));
                rawRightPad = MeasureHorizontalPadding(data, imgW, coverArea, bgR, bgG, bgB, 1, probeMax);
                int leftProbe = centerAligned ? probeMax : Math.Min(56, probeMax / 2);
                rawLeftPad = MeasureHorizontalPadding(data, imgW, coverArea, bgR, bgG, bgB, -1, leftProbe);
                if (!centerAligned && coverArea.Width >= 85)
                {
                    int botProbe = Math.Min(40, Math.Max(18, coverArea.Height + 14));
                    rawBottomPad = MeasureVerticalBottomPadding(data, imgH, coverArea, bgR, bgG, bgB, botProbe);
                }
            }
            else
            {
                int multiRightProbe = Math.Min(96, Math.Max(32, coverArea.Width / 4));
                rawRightPad = MeasureHorizontalPadding(data, imgW, coverArea, bgR, bgG, bgB, 1, multiRightProbe);
                if (probeMultiLineBottom && coverArea.Width >= 140)
                {
                    int multiBotProbe = Math.Min(36, Math.Max(18, (coverArea.Height / Math.Max(2, lineCount)) + 10));
                    rawBottomPad = MeasureVerticalBottomPadding(data, imgH, coverArea, bgR, bgG, bgB, multiBotProbe);
                }
            }

            return new TextStyle(bg, finalFg, fontSizePx, isBold, isUnderline, centerAligned, inkBounds, coverArea,
                rawLeftPad, rawRightPad, measuredLinePitch, rawBottomPad);
        }

        // 상자의 왼쪽과 오른쪽 모서리에 같은 바깥 색이 보이는가(그라데이션은 양쪽 끝의 색이 서로 다르다). 옆면 가운데는 채운 색이거나 그 바깥 색이다
        private static unsafe bool CornersOutside(BitmapData data, Rectangle a, int bgR, int bgG, int bgB)
        {
            byte* scan = (byte*)data.Scan0;
            uint* top = (uint*)(scan + a.Top * data.Stride), low = (uint*)(scan + (a.Bottom - 1) * data.Stride), mid = (uint*)(scan + (a.Top + a.Height / 2) * data.Stride);
            int l = a.Left, r = a.Right - 1;
            uint left = ColorDist(top[l], bgR, bgG, bgB) >= 60 ? top[l] : low[l], right = ColorDist(top[r], bgR, bgG, bgB) >= 60 ? top[r] : low[r];
            return ColorDist(left, bgR, bgG, bgB) >= 60 && ColorDist(right, bgR, bgG, bgB) >= 60 && SameColor(left, right) &&
                Between(mid[l], left, bgR, bgG, bgB) && Between(mid[r], right, bgR, bgG, bgB);
        }

        // 채운 색과 바깥 색 사이의 색인가. 상자가 배지 가장자리에 꼭 맞으면 그 점은 두 색이 섞여 있다
        private static bool Between(uint p, uint outside, int bgR, int bgG, int bgB)
        {
            return ColorDist(p, bgR, bgG, bgB) + ColorDist(p, (int)((outside >> 16) & 255), (int)((outside >> 8) & 255), (int)(outside & 255)) <= ColorDist(outside, bgR, bgG, bgB) + 28;
        }

        private static bool SameColor(uint p, uint q) { return ColorDist(p, (int)((q >> 16) & 255), (int)((q >> 8) & 255), (int)(q & 255)) < 28; }

        private static unsafe void SkipOutside(uint* row, int left, int bgR, int bgG, int bgB, ref int from, ref int to)
        {
            while (from <= to && ColorDist(row[left + from], bgR, bgG, bgB) >= 28) from++;
            while (to >= from && ColorDist(row[left + to], bgR, bgG, bgB) >= 28) to--;
        }

        private static unsafe int RowDiffRatio(BitmapData data, int startX, int y, int width, int bgR, int bgG, int bgB, int thresh)
        {
            uint* row = (uint*)((byte*)data.Scan0 + y * data.Stride);
            int step = width > 120 ? 2 : 1;
            int total = 0, diff = 0;
            for (int i = 0; i < width; i += step)
            {
                total++;
                if (ColorDist(row[startX + i], bgR, bgG, bgB) >= thresh) diff++;
            }
            return total == 0 ? 0 : (diff * 100) / total;
        }

        private static unsafe int ColDiffRatio(BitmapData data, int x, int startY, int height, int bgR, int bgG, int bgB, int thresh)
        {
            int step = height > 80 ? 2 : 1;
            int total = 0, diff = 0;
            for (int i = 0; i < height; i += step)
            {
                uint* row = (uint*)((byte*)data.Scan0 + (startY + i) * data.Stride);
                total++;
                if (ColorDist(row[x], bgR, bgG, bgB) >= thresh) diff++;
            }
            return total == 0 ? 0 : (diff * 100) / total;
        }

        // Converts estimated Latin em-size (Segoe UI / Inter / Roboto / Georgia) into optically faithful Malgun Gothic
        // pixel size rounded to 0.5px steps (0.00ms runtime cost). Matched 1:1 against 63 original English pages so
        // Korean headings & body prose preserve the exact visual presence and hierarchy of the original website.
        internal static float CalibrateHangulOpticalSize(double latinEmPx)
        {
            double factor = latinEmPx >= 26.0 ? 0.92 : (latinEmPx >= 18.0 ? 0.94 : 0.95);
            double optical = latinEmPx * factor;
            double halfPx = Math.Round(optical * 2.0) * 0.5;
            if (halfPx < 8.0) return 8.0f;
            if (halfPx > 72.0) return 72.0f;
            return (float)halfPx;
        }

        // Dual-signal Latin em-size estimator reusing the already-computed row-density histogram buf[ry]:
        // 1) Trims 1px low-density ClearType/anti-alias fringe rows at top/bottom.
        // 2) Cross-checks clean glyph span against the dense x-height core band (or multi-line baseline pitch).
        private static double EstimateLatinEmSizePx(int[] rowInk, bool[] isUnderlineRow,
            int glyphTop, int glyphBottom, int lineCount, int totalGlyphH, string sourceText, out int measuredLinePitch)
        {
            measuredLinePitch = 0;

            if (lineCount <= 1)
            {
                // Strip stray neighbor-line descender/ascender slivers separated from the main ink band by >= 2 blank rows.
                int bestBandTop = glyphTop, bestBandBot = glyphBottom, bestBandInk = 0, bandCount = 0;
                int curStart = -1, curInk = 0, gapRows = 0;
                for (int ry = glyphTop; ry <= glyphBottom; ry++)
                {
                    int ri = isUnderlineRow[ry] ? 0 : rowInk[ry];
                    if (ri > 0)
                    {
                        if (curStart < 0) { curStart = ry; curInk = ri; }
                        else { curInk += ri; }
                        gapRows = 0;
                    }
                    else if (curStart >= 0)
                    {
                        gapRows++;
                        if (gapRows >= 2)
                        {
                            int curEnd = ry - gapRows;
                            bandCount++;
                            if (curInk > bestBandInk)
                            {
                                bestBandInk = curInk;
                                bestBandTop = curStart;
                                bestBandBot = curEnd;
                            }
                            curStart = -1;
                            curInk = 0;
                        }
                    }
                }
                if (curStart >= 0)
                {
                    int curEnd = glyphBottom;
                    while (curEnd > curStart && (isUnderlineRow[curEnd] || rowInk[curEnd] == 0)) curEnd--;
                    bandCount++;
                    if (curInk > bestBandInk)
                    {
                        bestBandInk = curInk;
                        bestBandTop = curStart;
                        bestBandBot = curEnd;
                    }
                }

                int cleanTop = glyphTop;
                int cleanBottom = glyphBottom;
                bool detectedMultiBand = false;
                if (bandCount >= 2 && (bestBandBot - bestBandTop + 1) >= 6)
                {
                    int outsideInk = 0;
                    for (int ry = glyphTop; ry <= glyphBottom; ry++)
                    {
                        if (ry < bestBandTop || ry > bestBandBot)
                            outsideInk += isUnderlineRow[ry] ? 0 : rowInk[ry];
                    }
                    if (outsideInk * 100 <= bestBandInk * 25)
                    {
                        cleanTop = bestBandTop;
                        cleanBottom = bestBandBot;
                    }
                    else
                    {
                        // Two or more substantial horizontal text bands inside a LineCount==1 box (e.g. a wrapped 2-line hyperlink
                        // or button): fall through to the multi-line band estimator so font size NEVER blows up to 2x-3x height!
                        detectedMultiBand = true;
                    }
                }

                if (!detectedMultiBand)
                {
                int maxRow = 0;
                for (int ry = cleanTop; ry <= cleanBottom; ry++)
                {
                    if (!isUnderlineRow[ry] && rowInk[ry] > maxRow) maxRow = rowInk[ry];
                }

                // Trim 1px weak anti-aliasing fringe rows at extreme top/bottom if present.
                if (cleanBottom - cleanTop + 1 >= 7 && maxRow >= 6)
                {
                    int fringeCut = Math.Max(1, maxRow / 10);
                    if (rowInk[cleanTop] < fringeCut && rowInk[cleanTop + 1] >= fringeCut) cleanTop++;
                    if (cleanBottom - cleanTop + 1 >= 6 && rowInk[cleanBottom] < fringeCut && rowInk[cleanBottom - 1] >= fringeCut) cleanBottom--;
                }
                double cleanH = cleanBottom - cleanTop + 1;

                int lowerCount;
                double spanScale = ComputeLatinEmScale(sourceText, out lowerCount);
                // 쉼표 꼬리는 글자 크기·글꼴에 따라 재지기도 하고 안 재지기도 한다. 기준선 아래로 꼬리만 남은 줄을 떼고 꼬리 없는 글로 잰다.
                int tails = CommaTails(sourceText);
                if (tails > 0)
                {
                    int tailInk = tails * Math.Max(2, (int)cleanH / 4);
                    while (cleanBottom - cleanTop + 1 > 6 && rowInk[cleanBottom] <= tailInk && rowInk[cleanBottom] * 3 < maxRow) cleanBottom--;
                    cleanH = cleanBottom - cleanTop + 1;
                    int unused;
                    spanScale = ComputeLatinEmScale(sourceText.Replace(',', ' ').Replace(';', ' '), out unused);
                }
                double emFromSpan = cleanH * spanScale;

                // Measure dense x-height core band (>= 34% of peak row ink) to stabilize against isolated dots/fringes
                // and clamp runaway single-line font blowups when stray neighbor ink inflates cleanH.
                if (lowerCount >= 3 && maxRow >= 6 && cleanH >= 7.0)
                {
                    int coreCut = Math.Max(2, (maxRow * 34) / 100);
                    int coreTop = -1, coreBottom = -1;
                    for (int ry = cleanTop; ry <= cleanBottom; ry++)
                    {
                        if (!isUnderlineRow[ry] && rowInk[ry] >= coreCut)
                        {
                            if (coreTop < 0) coreTop = ry;
                            coreBottom = ry;
                        }
                    }
                    if (coreTop >= 0 && coreBottom > coreTop)
                    {
                        double coreH = coreBottom - coreTop + 1;
                        if (coreH >= 5.0 && coreH < cleanH)
                        {
                            double emFromCore = coreH * 1.95;
                            if (Math.Abs(emFromCore - emFromSpan) <= emFromSpan * 0.25)
                                return emFromSpan * 0.65 + emFromCore * 0.35;
                            if (emFromSpan > emFromCore * 1.25 && emFromCore >= 9.0)
                                return Math.Min(emFromSpan, emFromCore * 1.15);
                        }
                    }
                }
                return emFromSpan;
                }
            }

            // Multi-line paragraph: extract per-line ink bands + center-to-center baseline pitch.
            var bandHeights = new List<int>();
            var bandCenters = new List<int>();
            int bandStart = -1;
            for (int ry = glyphTop; ry <= glyphBottom; ry++)
            {
                bool hasInk = !isUnderlineRow[ry] && rowInk[ry] > 0;
                if (hasInk && bandStart < 0) bandStart = ry;
                else if (!hasInk && bandStart >= 0)
                {
                    int bh = ry - bandStart;
                    if (bh >= 5)
                    {
                        bandHeights.Add(bh);
                        bandCenters.Add(bandStart + bh / 2);
                    }
                    bandStart = -1;
                }
            }
            if (bandStart >= 0)
            {
                int bh = glyphBottom - bandStart + 1;
                if (bh >= 5)
                {
                    bandHeights.Add(bh);
                    bandCenters.Add(bandStart + bh / 2);
                }
            }

            double medianPitch = 0;
            if (bandCenters.Count >= 2)
            {
                var pitches = new List<int>(bandCenters.Count - 1);
                for (int i = 1; i < bandCenters.Count; i++)
                {
                    int dp = bandCenters[i] - bandCenters[i - 1];
                    if (dp >= 8 && dp <= 120) pitches.Add(dp);
                }
                if (pitches.Count > 0)
                {
                    pitches.Sort();
                    medianPitch = pitches[pitches.Count / 2];
                    measuredLinePitch = (int)Math.Round(medianPitch);
                }
            }

            double singleLineH;
            if (bandHeights.Count >= 2)
            {
                bandHeights.Sort();
                singleLineH = bandHeights[bandHeights.Count / 2];
            }
            else
            {
                singleLineH = (double)totalGlyphH / (lineCount * 1.32);
            }

            // Multi-line ink bands nearly always span full cap+descender height (~0.92 * em),
            // matching single-line ComputeLatinEmScale (1.08x) so 1-line sentences and multi-line paragraphs
            // on the same page measure to the EXACT same font size without +20% paragraph inflation!
            double em = singleLineH * 1.09;
            if (medianPitch >= 12.0)
            {
                double pitchEm = medianPitch / 1.52;
                if (em > pitchEm * 1.15) em = pitchEm * 1.15;
                else if (em < pitchEm * 0.85) em = pitchEm * 0.85;
            }
            return em;
        }

        // Standard Latin UI fonts (Segoe UI / Inter / Roboto):
        // - Cap+Descender height ~= 0.93 * em -> 1.08x
        // - Cap/Ascender only ~= 0.72 * em -> 1.35x
        // - Lowercase + Descender ~= 0.72 * em -> 1.35x
        // - Lowercase x-height only (e.g. "more", "save") ~= 0.51 * em -> 1.95x
        // 괄호·세로줄(글자 꼭대기부터 밑줄 아래까지 닿음), 쉼표(조금 내려감), 한자·가나·한글(칸을 거의 다 채움)까지 따진다.
        // v6.0.4 이전에는 1단계만 쉼표·괄호를 따지지 않아 "1,234 followers" 같은 줄이 한 번 크게 그려졌다가 2단계에서 줄었다.
        private static double ComputeLatinEmScale(string sourceText, out int lowerCount)
        {
            lowerCount = 0;
            if (string.IsNullOrWhiteSpace(sourceText)) return 1.24;
            bool tall = false, deep = false, shallow = false;
            int wide = 0, seen = 0;
            for (int i = 0; i < sourceText.Length; i++)
            {
                char c = sourceText[i];
                if (c <= ' ') continue;
                seen++;
                if (c >= 'a' && c <= 'z') lowerCount++;
                if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') ||
                    c == 'b' || c == 'd' || c == 'f' || c == 'h' || c == 'i' || c == 'k' || c == 'l' || c == 't' ||
                    c == '!' || c == '?' || c == '#' || c == '%' || c == '&' || c == '/' || c == '\'' || c == '"')
                    tall = true;
                if (c == 'g' || c == 'j' || c == 'p' || c == 'q' || c == 'y')
                    deep = true;
                if (c == '(' || c == ')' || c == '[' || c == ']' || c == '{' || c == '}' || c == '|' || c == '$' || c == '@')
                {
                    tall = true;
                    deep = true;
                }
                if (c == ',' || c == ';' || c == '_') shallow = true;
                if ((c >= 0x3040 && c <= 0x30FF) || (c >= 0x3400 && c <= 0x9FFF) || (c >= 0xAC00 && c <= 0xD7A3) || (c >= 0xFF01 && c <= 0xFF60))
                    wide++;
            }
            if (seen > 0 && wide * 2 >= seen) { lowerCount = 0; return 1.12; }
            if (tall && deep) return 1.08;
            if (tall && shallow) return 1.17;
            if (tall) return 1.35;
            if (deep) return 1.35;
            if (shallow) return 1.60;
            return 1.95;
        }

        // 기준선 아래로 내려오는 것이 쉼표·쌍반점뿐인 글이면 그 개수, 아니면 0 (g·y·괄호·밑줄 표시가 있으면 어차피 더 내려온다)
        private static int CommaTails(string text)
        {
            int tails = 0;
            for (int i = 0; text != null && i < text.Length; i++)
            {
                char c = text[i];
                if (c == ',' || c == ';') tails++;
                else if (c > '~' || "gjpqyQJ()[]{}|$@_".IndexOf(c) >= 0) return 0;
            }
            return tails;
        }

        // Snaps sibling single-line items aligned in the same horizontal row (menus/tabs/buttons)
        // or vertical column (sidebar/settings lists) within +-2px to their median font size (<0.02ms).
        internal static void HarmonizeSiblingFontSizes(List<TextPatch> styled, bool fine = false)
        {
            int n = styled != null ? styled.Count : 0;
            if (n < 2) return;

            int[] parent = new int[n];
            for (int i = 0; i < n; i++) parent[i] = i;

            for (int i = 0; i < n; i++)
            {
                TextPatch pi = styled[i];
                if (pi.LineCount > 1 || pi.Style == null) continue;
                Rectangle ri = pi.Style.InkBounds.IsEmpty ? pi.Area : pi.Style.InkBounds;
                int cyI = ri.Top + ri.Height / 2;
                float szI = pi.Style.FontSizePx;

                for (int j = i + 1; j < n; j++)
                {
                    TextPatch pj = styled[j];
                    if (pj.LineCount > 1 || pj.Style == null) continue;
                    float szJ = pj.Style.FontSizePx;
                    bool sameNeutralStyle = pi.Style.IsBold == pj.Style.IsBold && !pi.Style.IsBold &&
                        RgbDist(pi.Style.Foreground, pj.Style.Foreground) <= 55 &&
                        RgbDist(pi.Background, pj.Background) <= 22;

                    Rectangle rj = pj.Style.InkBounds.IsEmpty ? pj.Area : pj.Style.InkBounds;
                    int cyJ = rj.Top + rj.Height / 2;
                    int minH = Math.Max(8, Math.Min(ri.Height, rj.Height));

                    bool sameRow = Math.Abs(cyI - cyJ) <= Math.Max(6, minH / 2) &&
                        HorizontalGap(ri, rj) <= 280;
                    bool sameCol = !sameRow && Math.Abs(ri.Left - rj.Left) <= 16 &&
                        VerticalGap(ri, rj) <= 110;
                    if (!sameRow && !sameCol) continue;

                    float tol = (sameCol && sameNeutralStyle && Math.Min(szI, szJ) <= 16.5f)
                        ? Math.Max(2.5f, Math.Min(szI, szJ) * 0.22f)
                        : Math.Max(2.0f, Math.Min(szI, szJ) * 0.16f);
                    // 2단계는 크기를 더 정확히 재므로, 같은 가로줄이라는 이유만으로는 조금 다른 크기까지만 묶는다
                    if (fine && sameRow) tol = Math.Max(1.0f, Math.Min(szI, szJ) * 0.085f);
                    if (Math.Abs(szI - szJ) > tol) continue;

                    int rootI = FindRoot(parent, i);
                    int rootJ = FindRoot(parent, j);
                    if (rootI != rootJ) parent[rootJ] = rootI;
                }
            }

            var groups = new Dictionary<int, List<int>>();
            for (int i = 0; i < n; i++)
            {
                if (styled[i].LineCount > 1 || styled[i].Style == null) continue;
                int r = FindRoot(parent, i);
                List<int> list;
                if (!groups.TryGetValue(r, out list))
                {
                    list = new List<int>(4);
                    groups[r] = list;
                }
                list.Add(i);
            }

            foreach (var kv in groups)
            {
                List<int> members = kv.Value;
                if (members.Count < 2) continue;
                float[] sizes = new float[members.Count];
                for (int k = 0; k < members.Count; k++)
                    sizes[k] = styled[members[k]].Style.FontSizePx;
                Array.Sort(sizes);
                float median = (sizes.Length & 1) == 1
                    ? sizes[sizes.Length / 2]
                    : (float)(Math.Round((sizes[sizes.Length / 2 - 1] + sizes[sizes.Length / 2])) * 0.5);

                // 2단계 정밀 보정: 사슬처럼 이어져 한 묶음이 됐더라도 더 큰 다른 글꼴(코드 줄 옆의 본문, 목록 위의 큰 머리글)은
                // 끌어내리지 않는다. 가운데값 가까이의 글들과 글자 종류가 같은데 잉크 높이가 2픽셀 넘게 다르면 다른 글꼴로 본다
                // (잉크 높이가 같으면 크기를 잘못 잰 것이므로 끌어온다). 더 작게 재진 글은 위가 가려져 잘린 글일 수 있어 그대로 끌어올린다.
                float nearTol = Math.Max(1.5f, median * 0.12f);
                float[] coreInkH = null;
                if (fine)
                {
                    coreInkH = new float[3];
                    var heights = new List<int>(members.Count);
                    for (int c = 0; c < 3; c++)
                    {
                        heights.Clear();
                        for (int k = 0; k < members.Count; k++)
                        {
                            TextPatch mp = styled[members[k]];
                            if (mp.Style.InkBounds.IsEmpty || Math.Abs(mp.Style.FontSizePx - median) > nearTol) continue;
                            if (Stage2Polish.LetterClass(mp.SourceText) != c) continue;
                            heights.Add(mp.Style.InkBounds.Height);
                        }
                        if (heights.Count > 0) { heights.Sort(); coreInkH[c] = heights[heights.Count / 2]; }
                    }
                }

                for (int k = 0; k < members.Count; k++)
                {
                    int idx = members[k];
                    TextPatch oldP = styled[idx];
                    if (fine && oldP.Style.FontSizePx - median > nearTol)
                    {
                        float refH = oldP.Style.InkBounds.IsEmpty ? 0f : coreInkH[Stage2Polish.LetterClass(oldP.SourceText)];
                        bool otherFont = refH > 0f
                            ? Math.Abs(oldP.Style.InkBounds.Height - refH) >= 2f
                            : Math.Abs(oldP.Style.FontSizePx - median) > Math.Max(2.5f, median * 0.2f);
                        if (otherFont) continue;
                    }
                    TextStyle nextStyle = oldP.Style.WithFontSize(median);
                    if (!ReferenceEquals(nextStyle, oldP.Style))
                    {
                        styled[idx] = new TextPatch(oldP.Area, oldP.Text, oldP.Background, oldP.LineCount,
                            oldP.FromUiAutomation, nextStyle, oldP.ExpandedArea, oldP.SourceText);
                    }
                }
            }

            // Body-column outlier guard: clamp any single-line non-bold body outlier whose font size blew up
            // (>1.28x) relative to an immediately adjacent same-column paragraph or sibling line of the same color.
            for (int i = 0; i < n; i++)
            {
                TextPatch pi = styled[i];
                if (pi.LineCount > 1 || pi.Style == null || pi.Style.IsBold || pi.Style.FontSizePx < 17.0f) continue;
                // 2단계 정밀 보정: 줄기 굵기가 잰 크기에 걸맞으면 진짜 큰 글(제목)이므로 누르지 않는다
                if (fine && pi.Style.StemPx > 0f && pi.Style.StemPx >= pi.Style.FontSizePx * 0.088f) continue;
                Rectangle ri = pi.Style.InkBounds.IsEmpty ? pi.Area : pi.Style.InkBounds;
                float bestNeighbor = 0f;
                int bestGap = int.MaxValue;
                for (int j = 0; j < n; j++)
                {
                    if (i == j || styled[j].Style == null) continue;
                    TextPatch pj = styled[j];
                    if (pj.Style.FontSizePx > 16.5f) continue;
                    if (pi.Style.FontSizePx < pj.Style.FontSizePx * 1.28f) continue;
                    Rectangle rj = pj.Style.InkBounds.IsEmpty ? pj.Area : pj.Style.InkBounds;
                    if (Math.Abs(ri.Left - rj.Left) > 28) continue;
                    int vGap = VerticalGap(ri, rj);
                    if (vGap > 18) continue;
                    // Never shrink a short heading sitting above a wide paragraph unless it is touching (gap <= 6px).
                    if (vGap > 6 && ri.Width * 100 < rj.Width * 58) continue;
                    int fgDist = Math.Abs(pi.Style.Foreground.R - pj.Style.Foreground.R) +
                        Math.Abs(pi.Style.Foreground.G - pj.Style.Foreground.G) +
                        Math.Abs(pi.Style.Foreground.B - pj.Style.Foreground.B);
                    if (fgDist > 120) continue;
                    if (fine)
                    {
                        // 잉크 높이가 이웃 한 줄보다 뚜렷이 크면 잘못 잰 것이 아니라 진짜 큰 글(제목)이다
                        float neighborLineH = pj.LineCount <= 1
                            ? rj.Height
                            : (pj.Style.MeasuredLinePitch > 0 ? pj.Style.MeasuredLinePitch * 0.72f : (float)rj.Height / pj.LineCount * 0.75f);
                        if (ri.Height >= neighborLineH * 1.32f) continue;
                    }
                    if (vGap < bestGap)
                    {
                        bestGap = vGap;
                        bestNeighbor = pj.Style.FontSizePx;
                    }
                }
                if (bestNeighbor >= 8.0f)
                {
                    TextStyle clampedStyle = pi.Style.WithFontSize(bestNeighbor);
                    styled[i] = new TextPatch(pi.Area, pi.Text, pi.Background, pi.LineCount,
                        pi.FromUiAutomation, clampedStyle, pi.ExpandedArea, pi.SourceText);
                }
            }
        }

        // Page-level palette, typography tier, and bold weight harmonizer (<0.2ms):
        // Unifies noisy per-patch BG/FG color drift and scattered single/multi-line font sizes into clean page tiers,
        // while preserving distinct accent colors (links, errors, buttons) and heading hierarchy.
        internal static void HarmonizePageStyles(List<TextPatch> styled, OverlayStyleMode mode, bool fine = false)
        {
            int n = styled != null ? styled.Count : 0;
            if (n == 0) return;

            var bgs = new Color[n];
            var fgs = new Color[n];
            var sizes = new float[n];
            var bolds = new bool[n];
            var valid = new bool[n];
            int validCount = 0;

            for (int i = 0; i < n; i++)
            {
                TextStyle st = styled[i].Style;
                if (st == null) continue;
                valid[i] = true;
                validCount++;
                bgs[i] = st.Background;
                fgs[i] = st.Foreground;
                sizes[i] = st.FontSizePx;
                bolds[i] = st.IsBold;
            }
            if (validCount == 0) return;

            // 1. Global Background Color Clustering (eliminates faint rectangular "sticker patch" border noise)
            int dominantBgClusterSize = 0;
            bool pageIsDark = false;
            if (validCount >= 2)
            {
                var bgFreq = new Dictionary<int, int>();
                for (int i = 0; i < n; i++)
                {
                    if (!valid[i]) continue;
                    int k = ((bgs[i].R >> 3) << 10) | ((bgs[i].G >> 3) << 5) | (bgs[i].B >> 3);
                    int c;
                    bgFreq[k] = bgFreq.TryGetValue(k, out c) ? c + Math.Max(1, styled[i].LineCount) : Math.Max(1, styled[i].LineCount);
                }
                var bgOrder = new List<int>(validCount);
                for (int i = 0; i < n; i++) if (valid[i]) bgOrder.Add(i);
                bgOrder.Sort((a, b) =>
                {
                    int ka = ((bgs[a].R >> 3) << 10) | ((bgs[a].G >> 3) << 5) | (bgs[a].B >> 3);
                    int kb = ((bgs[b].R >> 3) << 10) | ((bgs[b].G >> 3) << 5) | (bgs[b].B >> 3);
                    return bgFreq[kb].CompareTo(bgFreq[ka]);
                });

                var clusterR = new List<long>();
                var clusterG = new List<long>();
                var clusterB = new List<long>();
                var clusterW = new List<long>();
                var clusterMembers = new List<List<int>>();
                var clusterDark = new List<bool>();
                var clusterChroma = new List<int>();

                for (int oi = 0; oi < bgOrder.Count; oi++)
                {
                    int idx = bgOrder[oi];
                    Color c = bgs[idx];
                    bool cDark = OverlayWindow.RelativeLuminance(c) < 0.36;
                    int cChroma = ColorChroma(c);
                    int w = Math.Max(1, Math.Min(6, styled[idx].LineCount));

                    int bestC = -1;
                    int bestDist = int.MaxValue;
                    for (int ci = 0; ci < clusterW.Count; ci++)
                    {
                        if (clusterDark[ci] != cDark) continue;
                        if (Math.Abs(clusterChroma[ci] - cChroma) > 12) continue;
                        int mr = (int)(clusterR[ci] / clusterW[ci]);
                        int mg = (int)(clusterG[ci] / clusterW[ci]);
                        int mb = (int)(clusterB[ci] / clusterW[ci]);
                        int dr = Math.Abs(c.R - mr);
                        int dg = Math.Abs(c.G - mg);
                        int db = Math.Abs(c.B - mb);
                        int maxCh = Math.Max(dr, Math.Max(dg, db));
                        int dist = dr + dg + db;
                        // Keep subtle light-gray cards/sidebars (#F5F5F5 / #F6F7F9) strictly separate from #FFFFFF
                        // while still smoothing 1-5px AA noise on flat surfaces.
                        int maxDist = cDark ? 18 : 12;
                        int maxChLim = cDark ? 8 : 5;
                        if (dist <= maxDist && maxCh <= maxChLim && dist < bestDist)
                        {
                            bestDist = dist;
                            bestC = ci;
                        }
                    }

                    if (bestC >= 0)
                    {
                        clusterR[bestC] += (long)c.R * w;
                        clusterG[bestC] += (long)c.G * w;
                        clusterB[bestC] += (long)c.B * w;
                        clusterW[bestC] += w;
                        clusterMembers[bestC].Add(idx);
                    }
                    else
                    {
                        clusterR.Add((long)c.R * w);
                        clusterG.Add((long)c.G * w);
                        clusterB.Add((long)c.B * w);
                        clusterW.Add(w);
                        clusterDark.Add(cDark);
                        clusterChroma.Add(cChroma);
                        clusterMembers.Add(new List<int> { idx });
                    }
                }

                // Snap each BG cluster to its dominant mode color (preserving pure #FFFFFF / #1B1B1B cleanly
                // without tinting white body paragraphs with neighboring light-gray/callout-box surfaces).
                for (int ci = 0; ci < clusterMembers.Count; ci++)
                {
                    List<int> members = clusterMembers[ci];
                    if (clusterW[ci] == 0) continue;
                    if ((int)clusterW[ci] > dominantBgClusterSize)
                    {
                        dominantBgClusterSize = (int)clusterW[ci];
                        pageIsDark = clusterDark[ci];
                    }
                    if (members.Count < 2) continue;
                    var exactCounts = new Dictionary<int, int>();
                    Color modeColor = bgs[members[0]];
                    int modeBest = -1;
                    int pureWhiteW = 0;
                    for (int m = 0; m < members.Count; m++)
                    {
                        int mIdx = members[m];
                        Color mc = bgs[mIdx];
                        int argb = mc.ToArgb();
                        int mw = Math.Max(1, Math.Min(6, styled[mIdx].LineCount));
                        if (mc.R >= 252 && mc.G >= 252 && mc.B >= 252) pureWhiteW += mw;
                        int cur;
                        int next = exactCounts.TryGetValue(argb, out cur) ? cur + mw : mw;
                        exactCounts[argb] = next;
                        if (next > modeBest)
                        {
                            modeBest = next;
                            modeColor = mc;
                        }
                    }
                    // Snap ultra-near-white (251..254) AA tint cleanly to pure #FFFFFF without ever altering #F5F5F5/#F6F7F9 cards.
                    if (!clusterDark[ci] && clusterChroma[ci] <= 6 &&
                        modeColor.R >= 251 && modeColor.G >= 251 && modeColor.B >= 251 &&
                        pureWhiteW * 4 >= clusterW[ci])
                    {
                        modeColor = Color.White;
                    }
                    if (modeColor.ToArgb() == OverlayWindow.KeyColor.ToArgb())
                        modeColor = Color.FromArgb(254, 0, 255);
                    for (int m = 0; m < members.Count; m++)
                        bgs[members[m]] = modeColor;
                }
            }
            else
            {
                for (int i = 0; i < n; i++)
                    if (valid[i]) { pageIsDark = OverlayWindow.RelativeLuminance(bgs[i]) < 0.36; break; }
            }

            // 2. Global Foreground Color Clustering (separate neutral vs chromatic accents per BG polarity)
            if (validCount >= 2)
            {
                for (int polarity = 0; polarity < 2; polarity++)
                {
                    bool wantDarkBg = polarity == 1;
                    var indices = new List<int>();
                    for (int i = 0; i < n; i++)
                    {
                        if (!valid[i]) continue;
                        bool isDarkBg = OverlayWindow.RelativeLuminance(bgs[i]) < 0.36;
                        if (isDarkBg == wantDarkBg) indices.Add(i);
                    }
                    if (indices.Count < 2) continue;

                    var fgFreq = new Dictionary<int, int>();
                    for (int k = 0; k < indices.Count; k++)
                    {
                        Color c = fgs[indices[k]];
                        int key = ((c.R >> 4) << 8) | ((c.G >> 4) << 4) | (c.B >> 4);
                        int cur;
                        fgFreq[key] = fgFreq.TryGetValue(key, out cur) ? cur + Math.Max(1, styled[indices[k]].LineCount) : Math.Max(1, styled[indices[k]].LineCount);
                    }
                    indices.Sort((a, b) =>
                    {
                        int ka = ((fgs[a].R >> 4) << 8) | ((fgs[a].G >> 4) << 4) | (fgs[a].B >> 4);
                        int kb = ((fgs[b].R >> 4) << 8) | ((fgs[b].G >> 4) << 4) | (fgs[b].B >> 4);
                        return fgFreq[kb].CompareTo(fgFreq[ka]);
                    });

                    var cR = new List<long>();
                    var cG = new List<long>();
                    var cB = new List<long>();
                    var cW = new List<long>();
                    var cNeutral = new List<bool>();
                    var cHueDom = new List<int>();
                    var cMembers = new List<List<int>>();

                    for (int k = 0; k < indices.Count; k++)
                    {
                        int idx = indices[k];
                        Color c = fgs[idx];
                        bool isNeut = ColorChroma(c) <= 34;
                        int hueDom = isNeut ? -1 : DominantChannel(c);
                        int w = Math.Max(1, Math.Min(6, styled[idx].LineCount));
                        int maxDist = isNeut ? 66 : 68;

                        int bestC = -1;
                        int bestDist = int.MaxValue;
                        for (int ci = 0; ci < cW.Count; ci++)
                        {
                            if (cNeutral[ci] != isNeut) continue;
                            if (!isNeut && cHueDom[ci] != hueDom) continue;
                            int mr = (int)(cR[ci] / cW[ci]);
                            int mg = (int)(cG[ci] / cW[ci]);
                            int mb = (int)(cB[ci] / cW[ci]);
                            int dist = Math.Abs(c.R - mr) + Math.Abs(c.G - mg) + Math.Abs(c.B - mb);
                            if (dist <= maxDist && dist < bestDist)
                            {
                                bestDist = dist;
                                bestC = ci;
                            }
                        }

                        if (bestC >= 0)
                        {
                            cR[bestC] += (long)c.R * w;
                            cG[bestC] += (long)c.G * w;
                            cB[bestC] += (long)c.B * w;
                            cW[bestC] += w;
                            cMembers[bestC].Add(idx);
                        }
                        else
                        {
                            cR.Add((long)c.R * w);
                            cG.Add((long)c.G * w);
                            cB.Add((long)c.B * w);
                            cW.Add(w);
                            cNeutral.Add(isNeut);
                            cHueDom.Add(hueDom);
                            cMembers.Add(new List<int> { idx });
                        }
                    }

                    // Merge any FG clusters whose updated weighted centers are within clustering tolerance.
                    for (int pass = 0; pass < 4; pass++)
                    {
                        bool mergedAny = false;
                        for (int a = 0; a < cW.Count; a++)
                        {
                            if (cW[a] == 0) continue;
                            int ar = (int)(cR[a] / cW[a]);
                            int ag = (int)(cG[a] / cW[a]);
                            int ab = (int)(cB[a] / cW[a]);
                            int lim = cNeutral[a] ? 66 : 68;
                            for (int b = a + 1; b < cW.Count; b++)
                            {
                                if (cW[b] == 0 || cNeutral[a] != cNeutral[b]) continue;
                                if (!cNeutral[a] && cHueDom[a] != cHueDom[b]) continue;
                                int br = (int)(cR[b] / cW[b]);
                                int bg2 = (int)(cG[b] / cW[b]);
                                int bb = (int)(cB[b] / cW[b]);
                                if (Math.Abs(ar - br) + Math.Abs(ag - bg2) + Math.Abs(ab - bb) <= lim)
                                {
                                    cR[a] += cR[b];
                                    cG[a] += cG[b];
                                    cB[a] += cB[b];
                                    cW[a] += cW[b];
                                    cMembers[a].AddRange(cMembers[b]);
                                    cW[b] = 0;
                                    cMembers[b].Clear();
                                    mergedAny = true;
                                }
                            }
                        }
                        if (!mergedAny) break;
                    }

                    for (int ci = 0; ci < cMembers.Count; ci++)
                    {
                        List<int> members = cMembers[ci];
                        if (cW[ci] == 0 || members.Count < 2) continue;
                        Color avg = Color.FromArgb(
                            (int)(cR[ci] / cW[ci]),
                            (int)(cG[ci] / cW[ci]),
                            (int)(cB[ci] / cW[ci]));
                        for (int m = 0; m < members.Count; m++)
                        {
                            int idx = members[m];
                            if (ContrastRatio(avg, bgs[idx]) >= 3.6)
                                fgs[idx] = avg;
                        }
                    }
                }
            }

            // 3. Global Typography Tier Snapping (unifies BOTH single-line AND multi-line paragraphs into 3-4 clean tiers)
            float dominantBodySize = 14.0f;
            if (validCount >= 2)
            {
                var sizeIdx = new List<int>(validCount);
                for (int i = 0; i < n; i++) if (valid[i]) sizeIdx.Add(i);
                sizeIdx.Sort((a, b) => sizes[a].CompareTo(sizes[b]));

                var tiers = new List<List<int>>();
                if (fine)
                {
                    // 2단계 정밀 보정: 가장 많이 쓰인 크기를 중심으로 가까운 크기만 한 묶음으로 본다
                    Stage2Polish.BuildSizeTiers(styled, sizes, sizeIdx, tiers);
                }
                else
                {
                    var currentTier = new List<int> { sizeIdx[0] };
                    float tierAnchor = sizes[sizeIdx[0]];

                    for (int k = 1; k < sizeIdx.Count; k++)
                    {
                        int idx = sizeIdx[k];
                        float sz = sizes[idx];
                        float prevSz = sizes[sizeIdx[k - 1]];
                        float maxSpan = Math.Max(1.8f, tierAnchor * 0.14f);
                        float maxGap = Math.Max(1.6f, prevSz * 0.12f);
                        if (sz - tierAnchor > maxSpan || sz - prevSz > maxGap)
                        {
                            tiers.Add(currentTier);
                            currentTier = new List<int> { idx };
                            tierAnchor = sz;
                        }
                        else
                        {
                            currentTier.Add(idx);
                        }
                    }
                    tiers.Add(currentTier);
                }

                int bestBodyWeight = -1;
                int bestFallbackWeight = -1;
                float fallbackBodySize = 14.0f;
                for (int t = 0; t < tiers.Count; t++)
                {
                    List<int> members = tiers[t];
                    var weightedSizes = new List<float>(members.Count * 2);
                    int contentW = 0;
                    int anyW = 0;
                    for (int m = 0; m < members.Count; m++)
                    {
                        int idx = members[m];
                        int w = Math.Max(1, Math.Min(4, styled[idx].LineCount));
                        anyW += w;
                        // Weight wide main-article lines & multi-line paragraphs higher so narrow sidebars never hijack body size.
                        bool isMainBody = styled[idx].LineCount > 1 || styled[idx].Area.Width >= 220;
                        contentW += isMainBody ? (w * 3) : 1;
                        for (int r = 0; r < w; r++) weightedSizes.Add(sizes[idx]);
                    }
                    weightedSizes.Sort();
                    float median = (weightedSizes.Count & 1) == 1
                        ? weightedSizes[weightedSizes.Count / 2]
                        : (float)(Math.Round(weightedSizes[weightedSizes.Count / 2 - 1] + weightedSizes[weightedSizes.Count / 2]) * 0.5);

                    if (median >= 12.5f && median <= 20.5f && contentW > bestBodyWeight)
                    {
                        bestBodyWeight = contentW;
                        dominantBodySize = median;
                    }
                    if (median >= 10.0f && median <= 20.5f && anyW > bestFallbackWeight)
                    {
                        bestFallbackWeight = anyW;
                        fallbackBodySize = median;
                    }

                    if (members.Count >= 2)
                    {
                        for (int m = 0; m < members.Count; m++)
                            sizes[members[m]] = median;
                    }
                }
                if (bestBodyWeight < 0) dominantBodySize = fallbackBodySize;
            }
            else
            {
                for (int i = 0; i < n; i++)
                    if (valid[i]) { dominantBodySize = sizes[i]; break; }
            }

            // 4. Body Bold Majority Smoothing (prevents isolated body lines from flipping Bold due to anti-aliasing)
            if (validCount >= 3)
            {
                int[] bParent = new int[n];
                for (int i = 0; i < n; i++) bParent[i] = i;

                for (int i = 0; i < n; i++)
                {
                    if (!valid[i] || sizes[i] > 16.5f) continue;
                    Rectangle ri = styled[i].Area;
                    int cyI = ri.Top + ri.Height / 2;
                    for (int j = i + 1; j < n; j++)
                    {
                        if (!valid[j] || sizes[j] > 16.5f) continue;
                        if (Math.Abs(sizes[i] - sizes[j]) > 0.5f) continue;
                        if (RgbDist(bgs[i], bgs[j]) > 14) continue;
                        Rectangle rj = styled[j].Area;
                        int cyJ = rj.Top + rj.Height / 2;
                        bool sameCol = Math.Abs(ri.Left - rj.Left) <= 36 && VerticalGap(ri, rj) <= 140;
                        bool sameRow = Math.Abs(cyI - cyJ) <= 8 && HorizontalGap(ri, rj) <= 220;
                        if (sameCol || sameRow)
                        {
                            int r1 = FindRoot(bParent, i);
                            int r2 = FindRoot(bParent, j);
                            if (r1 != r2) bParent[r2] = r1;
                        }
                    }
                }

                var bGroups = new Dictionary<int, List<int>>();
                for (int i = 0; i < n; i++)
                {
                    if (!valid[i] || sizes[i] > 16.5f) continue;
                    int r = FindRoot(bParent, i);
                    List<int> list;
                    if (!bGroups.TryGetValue(r, out list))
                    {
                        list = new List<int>(4);
                        bGroups[r] = list;
                    }
                    list.Add(i);
                }

                foreach (var kv in bGroups)
                {
                    List<int> members = kv.Value;
                    if (members.Count < 3) continue;
                    int regCount = 0;
                    int[] widths = new int[members.Count];
                    for (int k = 0; k < members.Count; k++)
                    {
                        int idx = members[k];
                        if (!bolds[idx]) regCount++;
                        widths[k] = styled[idx].Area.Width;
                    }
                    if (regCount * 4 < members.Count * 3) continue; // require >=75% Regular majority
                    Array.Sort(widths);
                    int medW = widths[widths.Length / 2];

                    for (int k = 0; k < members.Count; k++)
                    {
                        int idx = members[k];
                        if (!bolds[idx]) continue;
                        // Keep intentional short bold subheadings; smooth wide body/paragraph bold noise to Regular.
                        if (styled[idx].LineCount > 1 || styled[idx].Area.Width * 100 >= medW * 65)
                            bolds[idx] = false;
                    }
                }
            }

            // 5. UnifiedReading Mode: crisp 100% uniform typography & high-contrast clean palette
            if (mode == OverlayStyleMode.UnifiedReading)
            {
                float bodyPx = dominantBodySize < 12.0f ? 12.5f : (dominantBodySize > 18.0f ? 18.0f : dominantBodySize);
                bodyPx = (float)(Math.Round(bodyPx * 2.0) * 0.5);
                float compactPx = Math.Max(11.0f, (float)(Math.Round((bodyPx - 2.0f) * 2.0) * 0.5));
                float subHeadPx = (float)(Math.Round(bodyPx * 1.30 * 2.0) * 0.5);
                float mainHeadPx = (float)(Math.Round(bodyPx * 1.65 * 2.0) * 0.5);

                for (int i = 0; i < n; i++)
                {
                    if (!valid[i]) continue;
                    bool patchDarkBg = OverlayWindow.RelativeLuminance(bgs[i]) < 0.36;
                    Color origFg = fgs[i];
                    int chroma = ColorChroma(origFg);
                    bool isChromatic = chroma > 38;

                    // Snap font sizes cleanly to 4 strict reading tiers without ever bolding multi-line body paragraphs
                    if (styled[i].LineCount > 1)
                    {
                        sizes[i] = bodyPx;
                        bolds[i] = false;
                    }
                    else if (sizes[i] < bodyPx * 0.84f)
                    {
                        sizes[i] = compactPx;
                        bolds[i] = false;
                    }
                    else if (sizes[i] <= bodyPx * 1.26f)
                    {
                        sizes[i] = bodyPx;
                        // Keep intentional short bold labels/subheadings, smooth wide body lines to Regular
                        if (styled[i].Area.Width >= 280) bolds[i] = false;
                    }
                    else if (sizes[i] <= bodyPx * 1.54f)
                    {
                        sizes[i] = subHeadPx;
                        bolds[i] = true;
                    }
                    else
                    {
                        sizes[i] = mainHeadPx;
                        bolds[i] = true;
                    }

                    // Snap foreground to crisp unified palette while preserving semantic links/errors/muted metadata
                    Color targetFg;
                    if (isChromatic)
                    {
                        int dom = DominantChannel(origFg);
                        if (dom == 2) // blue link
                            targetFg = patchDarkBg ? Color.FromArgb(108, 178, 255) : Color.FromArgb(14, 96, 198);
                        else if (dom == 0) // red error/warning
                            targetFg = patchDarkBg ? Color.FromArgb(250, 118, 110) : Color.FromArgb(196, 44, 40);
                        else // green/other accent
                            targetFg = patchDarkBg ? Color.FromArgb(118, 214, 146) : Color.FromArgb(22, 134, 72);
                    }
                    else
                    {
                        double origContrast = ContrastRatio(origFg, bgs[i]);
                        bool isMuted = origContrast < 6.0 && sizes[i] <= bodyPx;
                        if (patchDarkBg)
                            targetFg = isMuted ? Color.FromArgb(164, 174, 188) : Color.FromArgb(238, 242, 247);
                        else
                            targetFg = isMuted ? Color.FromArgb(92, 102, 114) : Color.FromArgb(24, 30, 38);
                    }

                    if (ContrastRatio(targetFg, bgs[i]) >= 4.2)
                        fgs[i] = targetFg;
                }
            }

            // Commit harmonized styles back to patches
            for (int i = 0; i < n; i++)
            {
                if (!valid[i]) continue;
                TextPatch oldP = styled[i];
                TextStyle nextStyle = oldP.Style.WithHarmonized(bgs[i], fgs[i], sizes[i], bolds[i]);
                if (!ReferenceEquals(nextStyle, oldP.Style) || bgs[i].ToArgb() != oldP.Background.ToArgb())
                {
                    styled[i] = new TextPatch(oldP.Area, oldP.Text, bgs[i], oldP.LineCount,
                        oldP.FromUiAutomation, nextStyle, oldP.ExpandedArea, oldP.SourceText);
                }
            }
        }

        // Stage 2 settled-screen typography polish (<0.1ms):
        // Runs ONLY when the screen has settled for AI refinement (zero overhead during Stage 1 fast pass).
        // 1) Snaps left edges of same-column left-aligned paragraphs/lines to one crisp vertical grid X.
        // 2) Snaps vertical centers of same-row navigation/tab items to one clean horizontal baseline Y.
        // 3) Ensures primary body text meets comfortable static reading contrast (>= 6.0) without altering muted captions.
        internal static void HarmonizeStage2Typography(List<TextPatch> styled)
        {
            int n = styled != null ? styled.Count : 0;
            if (n == 0) return;

            var inkRects = new Rectangle[n];
            var fgs = new Color[n];
            var valid = new bool[n];
            for (int i = 0; i < n; i++)
            {
                TextStyle st = styled[i].Style;
                if (st == null) continue;
                valid[i] = true;
                inkRects[i] = st.InkBounds.IsEmpty ? styled[i].Area : st.InkBounds;
                fgs[i] = st.Foreground;
            }

            // 1. Column left-edge grid snap (eliminates +-3..10px OCR horizontal wobble across paragraphs/list items)
            if (n >= 2)
            {
                int[] colParent = new int[n];
                for (int i = 0; i < n; i++) colParent[i] = i;

                for (int i = 0; i < n; i++)
                {
                    if (!valid[i] || styled[i].Style.CenterAligned) continue;
                    Rectangle ri = inkRects[i];
                    for (int j = i + 1; j < n; j++)
                    {
                        if (!valid[j] || styled[j].Style.CenterAligned) continue;
                        if (RgbDist(styled[i].Background, styled[j].Background) > 20) continue;
                        Rectangle rj = inkRects[j];
                        if (Math.Abs(ri.Left - rj.Left) <= 5 && VerticalGap(ri, rj) <= 220)   // 글자 잉크의 왼쪽 끝은 1~3px 만 흔들린다. 8~12px 차이는 목차·폴더의 단계다
                        {
                            int r1 = FindRoot(colParent, i);
                            int r2 = FindRoot(colParent, j);
                            if (r1 != r2) colParent[r2] = r1;
                        }
                    }
                }

                var colGroups = new Dictionary<int, List<int>>();
                for (int i = 0; i < n; i++)
                {
                    if (!valid[i] || styled[i].Style.CenterAligned) continue;
                    int r = FindRoot(colParent, i);
                    List<int> list;
                    if (!colGroups.TryGetValue(r, out list))
                    {
                        list = new List<int>(4);
                        colGroups[r] = list;
                    }
                    list.Add(i);
                }

                foreach (var kv in colGroups)
                {
                    List<int> members = kv.Value;
                    if (members.Count < 2) continue;
                    int[] lefts = new int[members.Count];
                    for (int k = 0; k < members.Count; k++)
                        lefts[k] = inkRects[members[k]].Left;
                    Array.Sort(lefts);
                    int medianLeft = lefts[lefts.Length / 2];

                    for (int k = 0; k < members.Count; k++)
                    {
                        int idx = members[k];
                        Rectangle curInk = inkRects[idx];
                        Rectangle curArea = styled[idx].Area;
                        int delta = medianLeft - curInk.Left;
                        if (delta == 0 || Math.Abs(delta) > 14) continue;
                        int newInkX = Clamp(medianLeft, curArea.Left, Math.Max(curArea.Left, curArea.Right - 8));
                        inkRects[idx] = new Rectangle(newInkX, curInk.Top, curInk.Width, curInk.Height);
                    }
                }

                // 2. Same-row vertical center alignment (keeps menu/tab/header siblings on one crisp horizontal line)
                int[] rowParent = new int[n];
                for (int i = 0; i < n; i++) rowParent[i] = i;

                for (int i = 0; i < n; i++)
                {
                    if (!valid[i] || styled[i].LineCount > 1) continue;
                    Rectangle ri = inkRects[i];
                    int cyI = ri.Top + ri.Height / 2;
                    for (int j = i + 1; j < n; j++)
                    {
                        if (!valid[j] || styled[j].LineCount > 1) continue;
                        if (Math.Abs(styled[i].Style.FontSizePx - styled[j].Style.FontSizePx) > 1.5f) continue;
                        Rectangle rj = inkRects[j];
                        int cyJ = rj.Top + rj.Height / 2;
                        if (Math.Abs(cyI - cyJ) <= 6 && HorizontalGap(ri, rj) <= 260)
                        {
                            int r1 = FindRoot(rowParent, i);
                            int r2 = FindRoot(rowParent, j);
                            if (r1 != r2) rowParent[r2] = r1;
                        }
                    }
                }

                var rowGroups = new Dictionary<int, List<int>>();
                for (int i = 0; i < n; i++)
                {
                    if (!valid[i] || styled[i].LineCount > 1) continue;
                    int r = FindRoot(rowParent, i);
                    List<int> list;
                    if (!rowGroups.TryGetValue(r, out list))
                    {
                        list = new List<int>(4);
                        rowGroups[r] = list;
                    }
                    list.Add(i);
                }

                foreach (var kv in rowGroups)
                {
                    List<int> members = kv.Value;
                    if (members.Count < 2) continue;
                    int[] cys = new int[members.Count];
                    for (int k = 0; k < members.Count; k++)
                    {
                        Rectangle rk = inkRects[members[k]];
                        cys[k] = rk.Top + rk.Height / 2;
                    }
                    Array.Sort(cys);
                    int medianCy = cys[cys.Length / 2];

                    for (int k = 0; k < members.Count; k++)
                    {
                        int idx = members[k];
                        Rectangle curInk = inkRects[idx];
                        int curCy = curInk.Top + curInk.Height / 2;
                        int dy = medianCy - curCy;
                        if (dy == 0 || Math.Abs(dy) > 5) continue;
                        int newTop = Math.Max(0, curInk.Top + dy);
                        inkRects[idx] = new Rectangle(curInk.Left, newTop, curInk.Width, curInk.Height);
                    }
                }
            }

            // 3. Comfortable static reading contrast lift for neutral body paragraphs (without touching intentional muted captions or accents)
            for (int i = 0; i < n; i++)
            {
                if (!valid[i]) continue;
                TextPatch oldP = styled[i];
                Color bg = oldP.Background;
                Color fg = fgs[i];
                bool isWideBody = oldP.LineCount > 1 || oldP.Area.Width >= 240;
                if (isWideBody && ColorChroma(fg) <= 32)
                {
                    double cr = ContrastRatio(fg, bg);
                    if (cr >= 3.2 && cr < 6.0)
                    {
                        bool darkBg = OverlayWindow.RelativeLuminance(bg) < 0.36;
                        Color boosted = darkBg
                            ? Color.FromArgb(Math.Min(242, fg.R + 32), Math.Min(244, fg.G + 32), Math.Min(248, fg.B + 32))
                            : Color.FromArgb(Math.Max(22, fg.R - 32), Math.Max(26, fg.G - 32), Math.Max(32, fg.B - 32));
                        if (ContrastRatio(boosted, bg) > cr)
                            fg = boosted;
                    }
                }

                TextStyle polished = oldP.Style.WithPolishedGeometry(fg, inkRects[i]);
                if (!ReferenceEquals(polished, oldP.Style))
                {
                    styled[i] = new TextPatch(oldP.Area, oldP.Text, oldP.Background, oldP.LineCount,
                        oldP.FromUiAutomation, polished, oldP.ExpandedArea, oldP.SourceText);
                }
            }
        }

        private static int RgbDist(Color a, Color b)
        {
            return Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B);
        }

        private static int ColorChroma(Color c)
        {
            int max = Math.Max(c.R, Math.Max(c.G, c.B));
            int min = Math.Min(c.R, Math.Min(c.G, c.B));
            return max - min;
        }

        private static int DominantChannel(Color c)
        {
            if (c.R >= c.G && c.R >= c.B) return 0;
            if (c.G >= c.R && c.G >= c.B) return 1;
            return 2;
        }

        private static unsafe int MeasureVerticalBottomPadding(BitmapData data, int imgH, Rectangle clipped,
            int bgR, int bgG, int bgB, int maxSteps)
        {
            int xLeft = clipped.Left + Math.Max(2, clipped.Width / 8);
            int xRight = clipped.Right - Math.Max(2, clipped.Width / 8);
            if (xRight <= xLeft) { xLeft = clipped.Left; xRight = clipped.Right - 1; }
            int xStep = Math.Max(2, (xRight - xLeft) / 10);

            int clear = 0;
            for (int step = 1; step <= maxSteps; step++)
            {
                int y = clipped.Bottom - 1 + step;
                if (y >= imgH) break;
                uint* row = (uint*)((byte*)data.Scan0 + y * data.Stride);
                bool rowClear = true;
                for (int x = xLeft; x <= xRight; x += xStep)
                {
                    if (ColorDist(row[x], bgR, bgG, bgB) > 28)
                    {
                        rowClear = false;
                        break;
                    }
                }
                if (!rowClear) break;
                clear = step;
            }
            return Math.Max(0, clear - 3);
        }

        private static int FindRoot(int[] parent, int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }
            return x;
        }

        private static int HorizontalGap(Rectangle a, Rectangle b)
        {
            if (a.Right < b.Left) return b.Left - a.Right;
            if (b.Right < a.Left) return a.Left - b.Right;
            return 0;
        }

        private static int VerticalGap(Rectangle a, Rectangle b)
        {
            if (a.Bottom < b.Top) return b.Top - a.Bottom;
            if (b.Bottom < a.Top) return a.Top - b.Bottom;
            return 0;
        }

        private static unsafe int MeasureHorizontalPadding(BitmapData data, int imgW, Rectangle clipped,
            int bgR, int bgG, int bgB, int dir, int maxSteps)
        {
            int yTop = clipped.Top + Math.Max(1, clipped.Height / 5);
            int yBot = clipped.Bottom - Math.Max(1, clipped.Height / 5);
            if (yBot <= yTop) { yTop = clipped.Top; yBot = clipped.Bottom - 1; }
            int yStep = Math.Max(1, (yBot - yTop) / 4);

            int clear = 0;
            for (int step = 1; step <= maxSteps; step++)
            {
                int x = dir > 0 ? clipped.Right - 1 + step : clipped.Left - step;
                if (x < 0 || x >= imgW) break;
                bool columnClear = true;
                for (int y = yTop; y <= yBot; y += yStep)
                {
                    uint* row = (uint*)((byte*)data.Scan0 + y * data.Stride);
                    if (ColorDist(row[x], bgR, bgG, bgB) > 30)
                    {
                        columnClear = false;
                        break;
                    }
                }
                if (!columnClear) break;
                clear = step;
            }
            return Math.Max(0, clear - 3);
        }

        private static unsafe Color EstimateBackgroundLocked(BitmapData data, int imgW, int imgH, Rectangle area, bool sampleInterior)
        {
            int maxX = imgW - 1;
            int maxY = imgH - 1;
            int left, right, top, bottom;
            if (sampleInterior && area.Width >= 8 && area.Height >= 8)
            {
                left = Clamp(area.Left + 2, 0, maxX);
                right = Clamp(area.Right - 3, 0, maxX);
                top = Clamp(area.Top + 2, 0, maxY);
                bottom = Clamp(area.Bottom - 3, 0, maxY);
            }
            else
            {
                left = Clamp(area.Left - 1, 0, maxX);
                right = Clamp(area.Right, 0, maxX);
                top = Clamp(area.Top - 1, 0, maxY);
                bottom = Clamp(area.Bottom, 0, maxY);
            }

            // Zero-allocation stackalloc bucket accumulator for 20 perimeter background samples.
            int* keys = stackalloc int[20];
            int* counts = stackalloc int[20];
            int* sumR = stackalloc int[20];
            int* sumG = stackalloc int[20];
            int* sumB = stackalloc int[20];
            int bucketCount = 0;

            int xStart = Clamp(area.Left, 0, maxX);
            int xEnd = Clamp(area.Right - 1, 0, maxX);
            int yStart = Clamp(area.Top, 0, maxY);
            int yEnd = Clamp(area.Bottom - 1, 0, maxY);

            uint* topRow = (uint*)((byte*)data.Scan0 + top * data.Stride);
            uint* botRow = (uint*)((byte*)data.Scan0 + bottom * data.Stride);
            for (int i = 0; i < 7; i++)
            {
                int x = xStart + (xEnd - xStart) * i / 6;
                AddBucketStack(keys, counts, sumR, sumG, sumB, ref bucketCount, topRow[x]);
                AddBucketStack(keys, counts, sumR, sumG, sumB, ref bucketCount, botRow[x]);
            }
            for (int i = 1; i <= 3; i++)
            {
                int y = yStart + (yEnd - yStart) * i / 4;
                uint* row = (uint*)((byte*)data.Scan0 + y * data.Stride);
                AddBucketStack(keys, counts, sumR, sumG, sumB, ref bucketCount, row[left]);
                AddBucketStack(keys, counts, sumR, sumG, sumB, ref bucketCount, row[right]);
            }

            if (bucketCount == 0) return Color.FromArgb(30, 30, 30);
            int bestIdx = 0;
            for (int i = 1; i < bucketCount; i++)
            {
                if (counts[i] > counts[bestIdx]) bestIdx = i;
            }
            int cnt = counts[bestIdx];
            Color bg = Color.FromArgb(sumR[bestIdx] / cnt, sumG[bestIdx] / cnt, sumB[bestIdx] / cnt);
            // 읽기 상자가 색 단추·배지를 통째로 덮은 경우: 상자 안의 절반 가까이를 채운 한 색이 바깥 색과 다르면 그 색이 바탕이다
            if (!sampleInterior && area.Height >= 10 && area.Height <= 60)
            {
                Color fill;
                if (InteriorFill(data, imgW, imgH, area, bg, out fill)) bg = fill;
            }
            return bg.ToArgb() == OverlayWindow.KeyColor.ToArgb() ? Color.FromArgb(254, 0, 255) : bg;
        }

        private static unsafe bool InteriorFill(BitmapData data, int imgW, int imgH, Rectangle area, Color ring, out Color fill)
        {
            fill = ring;
            Rectangle a = Rectangle.Intersect(area, new Rectangle(0, 0, imgW, imgH));
            if (a.Width < 10 || a.Height < 10) return false;
            var count = new Dictionary<int, int>();
            int total = 0, stepX = Math.Max(1, a.Width / 64), stepY = Math.Max(1, a.Height / 24);
            for (int y = a.Top; y < a.Bottom; y += stepY)
            {
                uint* row = (uint*)((byte*)data.Scan0 + y * data.Stride);
                for (int x = a.Left; x < a.Right; x += stepX)
                {
                    int key = (int)(row[x] & 0xF8F8F8u), n;
                    count.TryGetValue(key, out n); count[key] = n + 1; total++;
                }
            }
            int best = 0, bestN = 0;
            foreach (KeyValuePair<int, int> kv in count) if (kv.Value > bestN) { bestN = kv.Value; best = kv.Key; }
            if (bestN * 100 < total * 30) return false;
            long sr = 0, sg = 0, sb = 0;
            for (int y = a.Top; y < a.Bottom; y += stepY)
            {
                uint* row = (uint*)((byte*)data.Scan0 + y * data.Stride);
                for (int x = a.Left; x < a.Right; x += stepX)
                {
                    uint px = row[x];
                    if ((int)(px & 0xF8F8F8u) != best) continue;
                    sr += (px >> 16) & 255; sg += (px >> 8) & 255; sb += px & 255;
                }
            }
            int r = (int)(sr / bestN), g = (int)(sg / bestN), b = (int)(sb / bestN);
            if (Math.Abs(r - ring.R) + Math.Abs(g - ring.G) + Math.Abs(b - ring.B) < 90) return false;
            if (!HasClearRowAbove(data, a, r, g, b)) return false;
            fill = Color.FromArgb(r, g, b);
            return true;
        }

        // 채운 바탕이면 글자 위쪽에 그 색이 끊기지 않고 이어진 줄이 있다. 여러 색이 섞인 배경(기울기·사진) 위의 굵은 글은
        // 글자색이 상자에서 가장 많은 색이 되기도 하는데, 글자 획은 줄 전체를 잇지 못하고 밑줄은 아래쪽에만 있다.
        private static unsafe bool HasClearRowAbove(BitmapData data, Rectangle a, int r, int g, int b)
        {
            int skip = Math.Min(6, a.Width / 6), x0 = a.Left + skip, x1 = a.Right - skip;
            for (int y = a.Top; y < a.Top + a.Height / 2; y++)
            {
                uint* row = (uint*)((byte*)data.Scan0 + y * data.Stride);
                int hit = 0;
                for (int x = x0; x < x1; x++) if (ColorDist(row[x], r, g, b) <= 36) hit++;
                if (hit * 100 >= (x1 - x0) * 90) return true;
            }
            return false;
        }

        private static unsafe void AddBucketStack(int* keys, int* counts, int* sumR, int* sumG, int* sumB,
            ref int bucketCount, uint px)
        {
            int r = (int)((px >> 16) & 255u);
            int g = (int)((px >> 8) & 255u);
            int b = (int)(px & 255u);
            int key = ((r >> 4) << 8) | ((g >> 4) << 4) | (b >> 4);
            for (int i = 0; i < bucketCount; i++)
            {
                if (keys[i] == key)
                {
                    counts[i]++;
                    sumR[i] += r;
                    sumG[i] += g;
                    sumB[i] += b;
                    return;
                }
            }
            if (bucketCount < 20)
            {
                int idx = bucketCount++;
                keys[idx] = key;
                counts[idx] = 1;
                sumR[idx] = r;
                sumG[idx] = g;
                sumB[idx] = b;
            }
        }

        private static int ColorDist(uint px, int r, int g, int b)
        {
            int pr = (int)((px >> 16) & 255u);
            int pg = (int)((px >> 8) & 255u);
            int pb = (int)(px & 255u);
            return Math.Abs(pr - r) + Math.Abs(pg - g) + Math.Abs(pb - b);
        }

        internal static double ContrastRatio(Color a, Color b)
        {
            double la = OverlayWindow.RelativeLuminance(a);
            double lb = OverlayWindow.RelativeLuminance(b);
            double hi = Math.Max(la, lb);
            double lo = Math.Min(la, lb);
            return (hi + 0.05) / (lo + 0.05);
        }

        private static int Clamp(int value, int min, int max)
        {
            return value < min ? min : (value > max ? max : value);
        }
    }
}
