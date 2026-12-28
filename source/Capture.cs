using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;

namespace Lumi
{
    internal sealed class ScrollShift
    {
        internal readonly int DeltaY;
        internal readonly Rectangle Viewport;

        internal ScrollShift(int deltaY, Rectangle viewport)
        {
            DeltaY = deltaY;
            Viewport = viewport;
        }
    }

    internal static class Capture
    {
        // v6.0.4 번역 제외 앱의 창이 화면에 보이는 자리를 알려 준다(화면 좌표, null = 확인 안 함).
        //  다른 창 위에 떠 있는 제외 앱(메신저 알림·비밀번호 관리 창)의 글을 읽지 않도록, 찍은 그림에서 그 자리를 지운다.
        internal static Func<Rectangle, List<Rectangle>> HiddenAreas;

        // 사람에게 보여 줄 그림(영역 고르기 화면): 아무것도 지우지 않는다. 글자 읽기에는 쓰지 않는다.
        internal static Bitmap ReadForDisplay(Rectangle bounds)
        {
            return ReadScreen(bounds, null, IntPtr.Zero, false, false);
        }

        internal static Bitmap Read(Rectangle bounds, Bitmap reusable = null, IntPtr targetWindow = default(IntPtr), bool preferWindowCapture = false)
        {
            return ReadScreen(bounds, reusable, targetWindow, preferWindowCapture, true);
        }

        private static List<Rectangle> FindHidden(Rectangle bounds)
        {
            Func<Rectangle, List<Rectangle>> find = HiddenAreas;
            return find == null ? null : find(bounds);
        }

        // 찍은 그림에서 areas(화면 좌표)를 한 가지 색으로 지운다. 바탕이 밝으면 흰색, 어두우면 검은색에 가깝게.
        internal static void Blank(Bitmap image, Point origin, List<Rectangle> areas)
        {
            if (image == null || areas == null || areas.Count == 0) return;
            var full = new Rectangle(Point.Empty, image.Size);
            for (int i = 0; i < areas.Count; i++)
            {
                Rectangle area = areas[i];
                area.Offset(-origin.X, -origin.Y);
                area.Intersect(full);
                if (area.Width <= 0 || area.Height <= 0) continue;
                Color fill = SurroundingIsDark(image, area) ? Color.FromArgb(24, 24, 24) : Color.White;
                using (Graphics g = Graphics.FromImage(image))
                using (var brush = new SolidBrush(fill))
                    g.FillRectangle(brush, area);
            }
        }

        // 자리 바로 바깥을 스물네 곳 찍어 밝기를 본다
        private static bool SurroundingIsDark(Bitmap image, Rectangle area)
        {
            int dark = 0, seen = 0;
            for (int i = 0; i < 6; i++)
            {
                int x = area.Left + area.Width * (2 * i + 1) / 12;
                int y = area.Top + area.Height * (2 * i + 1) / 12;
                var around = new[]
                {
                    new Point(x, area.Top - 3), new Point(x, area.Bottom + 2),
                    new Point(area.Left - 3, y), new Point(area.Right + 2, y)
                };
                for (int k = 0; k < around.Length; k++)
                {
                    Point p = around[k];
                    if (p.X < 0 || p.Y < 0 || p.X >= image.Width || p.Y >= image.Height) continue;
                    seen++;
                    if (image.GetPixel(p.X, p.Y).GetBrightness() < 0.5f) dark++;
                }
            }
            return dark * 2 > seen;
        }

        private static Bitmap ReadScreen(Rectangle bounds, Bitmap reusable, IntPtr targetWindow, bool preferWindowCapture, bool hideExcluded)
        {
            Bitmap image = (reusable != null && reusable.Width == bounds.Width && reusable.Height == bounds.Height &&
                reusable.PixelFormat == PixelFormat.Format32bppRgb)
                ? reusable
                : new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppRgb);
            bool created = !ReferenceEquals(image, reusable);
            try
            {
                if (preferWindowCapture && targetWindow != IntPtr.Zero && TryPrintWindow(targetWindow, bounds, image))
                    return image;

                try
                {
                    // 찍기 전후에 한 번씩 본다(그사이 뜨거나 옮겨진 창도 지우도록)
                    List<Rectangle> hiddenBefore = hideExcluded ? FindHidden(bounds) : null;
                    using (Graphics graphics = Graphics.FromImage(image))
                        graphics.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size, CopyPixelOperation.SourceCopy);
                    if (hideExcluded)
                    {
                        Blank(image, bounds.Location, hiddenBefore);
                        Blank(image, bounds.Location, FindHidden(bounds));
                    }
                    return image;
                }
                catch
                {
                    if (targetWindow != IntPtr.Zero && TryPrintWindow(targetWindow, bounds, image))
                        return image;
                    throw;
                }
            }
            catch
            {
                if (created) image.Dispose();
                throw;
            }
        }

        private static bool TryPrintWindow(IntPtr targetWindow, Rectangle visibleBounds, Bitmap destination)
        {
            Rectangle raw = Native.RawWindowBounds(targetWindow);
            if (raw.Width < visibleBounds.Width || raw.Height < visibleBounds.Height || raw.Width <= 0 || raw.Height <= 0)
                return false;

            using (var full = new Bitmap(raw.Width, raw.Height, PixelFormat.Format32bppRgb))
            {
                bool ok;
                using (Graphics g = Graphics.FromImage(full))
                {
                    IntPtr hdc = g.GetHdc();
                    try { ok = Native.PrintWindow(targetWindow, hdc, Native.PW_RENDERFULLCONTENT); }
                    finally { g.ReleaseHdc(hdc); }
                }
                if (!ok) return false;

                int offsetX = Math.Max(0, visibleBounds.Left - raw.Left);
                int offsetY = Math.Max(0, visibleBounds.Top - raw.Top);
                int copyW = Math.Min(visibleBounds.Width, raw.Width - offsetX);
                int copyH = Math.Min(visibleBounds.Height, raw.Height - offsetY);
                if (copyW < 24 || copyH < 24) return false;

                // Verify PrintWindow produced real content instead of a blank/black DirectX surface.
                if (LooksBlank(full, offsetX, offsetY, copyW, copyH)) return false;

                using (Graphics dst = Graphics.FromImage(destination))
                {
                    if (copyW < destination.Width || copyH < destination.Height) dst.Clear(Color.Black);
                    dst.DrawImage(full,
                        new Rectangle(0, 0, copyW, copyH),
                        new Rectangle(offsetX, offsetY, copyW, copyH),
                        GraphicsUnit.Pixel);
                }
                return true;
            }
        }

        private static unsafe bool LooksBlank(Bitmap image, int offsetX, int offsetY, int width, int height)
        {
            var rect = new Rectangle(offsetX, offsetY, width, height);
            BitmapData data = image.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            try
            {
                uint first = ((uint*)data.Scan0)[0] & 0x00ffffffu;
                for (int gy = 1; gy <= 4; gy++)
                {
                    int y = (height - 1) * gy / 5;
                    uint* row = (uint*)((byte*)data.Scan0 + y * data.Stride);
                    for (int gx = 1; gx <= 4; gx++)
                    {
                        int x = (width - 1) * gx / 5;
                        if ((row[x] & 0x00ffffffu) != first) return false;
                    }
                }
                return first == 0u;
            }
            finally { image.UnlockBits(data); }
        }

        // Fast 64-bit diff that groups changed rows into vertical bands and filters blinking text carets.
        internal static unsafe List<Rectangle> ChangedBands(Bitmap previous, Bitmap current)
        {
            var area = new Rectangle(Point.Empty, current.Size);
            BitmapData before = previous.LockBits(area, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            try
            {
                BitmapData after = current.LockBits(area, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
                try
                {
                    var bands = new List<Rectangle>();
                    Rectangle band = Rectangle.Empty;
                    int width = area.Width;
                    int pairs = width >> 1;
                    // On QHD/4K+ frames (>2.5M pixels), step every 2nd row to cut 150ms diff CPU in half while still
                    // detecting every >=4px text/UI change immediately.
                    int rowStep = ((long)width * area.Height > 2500000L) ? 2 : 1;

                    for (int row = 0; row < area.Height; row += rowStep)
                    {
                        uint* oldPx = (uint*)((byte*)before.Scan0 + row * before.Stride);
                        uint* newPx = (uint*)((byte*)after.Scan0 + row * after.Stride);
                        ulong* old64 = (ulong*)oldPx;
                        ulong* new64 = (ulong*)newPx;

                        int p = 0;
                        while (p < pairs && (((old64[p] ^ new64[p]) & 0x00ffffff00ffffffUL) == 0UL)) p++;

                        int first = p << 1;
                        while (first < width && (((oldPx[first] ^ newPx[first]) & 0x00ffffffu) == 0u)) first++;
                        if (first >= width) continue;

                        int rp = pairs - 1;
                        int last = width - 1;
                        if ((width & 1) == 0 || (((oldPx[last] ^ newPx[last]) & 0x00ffffffu) == 0u))
                        {
                            while (rp > p && (((old64[rp] ^ new64[rp]) & 0x00ffffff00ffffffUL) == 0UL)) rp--;
                            last = Math.Min(width - 1, (rp << 1) + 1);
                            while (last > first && (((oldPx[last] ^ newPx[last]) & 0x00ffffffu) == 0u)) last--;
                        }

                        Rectangle slice = Rectangle.FromLTRB(first, row, last + 1, row + 1);
                        if (!band.IsEmpty && row - band.Bottom > 28)
                        {
                            if (!IsCaretOrNoise(band)) bands.Add(band);
                            band = Rectangle.Empty;
                        }
                        band = band.IsEmpty ? slice : Rectangle.Union(band, slice);
                    }
                    if (!band.IsEmpty && !IsCaretOrNoise(band)) bands.Add(band);
                    return bands;
                }
                finally { current.UnlockBits(after); }
            }
            finally { previous.UnlockBits(before); }
        }

        // Ignores 1-4px blinking carets and tiny single-pixel rendering jitter to stop endless re-OCR loops.
        internal static bool IsCaretOrNoise(Rectangle band)
        {
            // v6.0.4 커서는 글자만큼(10픽셀 이상) 높고 가늘다. 그보다 작은 자리는 작은 숫자의 바뀐 부분(19 → 18)이다
            if (band.Width <= 4 && band.Height >= 10 && band.Height <= 48) return true;
            if (band.Height <= 2 && band.Width > 4) return true; // 밑줄, 명령 창의 누운 커서
            return band.Width * band.Height < 6;
        }

        // Fast (<3ms) pixel-accurate vertical scroll shift detector for instant overlay repositioning.
        // Returns exact vertical shift (DeltaY) and scrolled viewport, or null when change is not a vertical scroll.
        internal static unsafe ScrollShift DetectVerticalScroll(Bitmap previous, Bitmap current, List<Rectangle> changedBands)
        {
            if (previous == null || current == null || previous.Size != current.Size) return null;
            if (changedBands == null || changedBands.Count == 0) return null;

            Rectangle largest = Rectangle.Empty;
            long largestArea = 0;
            Rectangle union = Rectangle.Empty;
            for (int i = 0; i < changedBands.Count; i++)
            {
                Rectangle b = changedBands[i];
                if (b.Width < 60 || b.Height < 30) continue;
                long a = (long)b.Width * b.Height;
                if (a > largestArea) { largestArea = a; largest = b; }
                union = union.IsEmpty ? b : Rectangle.Union(union, b);
            }

            Rectangle roi = largest;
            if (!union.IsEmpty && (largest.IsEmpty || largest.Height * 10 < union.Height * 6))
                roi = union;
            if (roi.Width < 80 || roi.Height < 100) return null;

            var full = new Rectangle(Point.Empty, current.Size);
            BitmapData before = previous.LockBits(full, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            try
            {
                BitmapData after = current.LockBits(full, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
                try
                {
                    int margin = Math.Min(28, Math.Max(4, roi.Width / 12));
                    int pLeft = roi.Left + margin;
                    int pRight = roi.Right - 1 - margin;
                    if (pRight - pLeft < 32) { pLeft = roi.Left; pRight = roi.Right - 1; }

                    ScrollShift found = TryDetectShiftInZone(before, after, roi, pLeft, pRight);
                    if (found != null) return found;

                    // If a fixed sidebar merged into roi, retry probing only the right 68% main content pane.
                    if (roi.Width >= 480)
                    {
                        int rightPaneLeft = roi.Left + (roi.Width * 30) / 100;
                        if (pRight - rightPaneLeft >= 120)
                        {
                            found = TryDetectShiftInZone(before, after, roi, rightPaneLeft, pRight);
                            if (found != null) return found;
                        }
                    }
                    return null;
                }
                finally { current.UnlockBits(after); }
            }
            finally { previous.UnlockBits(before); }
        }

        private static unsafe ScrollShift TryDetectShiftInZone(BitmapData before, BitmapData after,
            Rectangle roi, int probeLeft, int probeRight)
        {
            const int Samples = 48;
            int h = roi.Height;
            int minDy = 8;
            int maxDy = Math.Min((h * 3) / 4, 720);
            if (maxDy < minDy) return null;

            int[] xs = new int[Samples];
            int span = Math.Max(1, probeRight - probeLeft);
            for (int s = 0; s < Samples; s++)
                xs[s] = probeLeft + (span * s) / (Samples - 1);

            ulong[] beforeHash = new ulong[h];
            bool[] beforeInfo = new bool[h];
            ulong[] afterHash = new ulong[h];
            bool[] afterInfo = new bool[h];

            ComputeRowSignatures(before, roi.Top, h, xs, beforeHash, beforeInfo);
            ComputeRowSignatures(after, roi.Top, h, xs, afterHash, afterInfo);

            // Map unique informative rows in previous frame -> row index (-1 = duplicated row, skip).
            var beforeMap = new Dictionary<ulong, int>(h);
            for (int i = 0; i < h; i++)
            {
                if (!beforeInfo[i]) continue;
                int existing;
                if (beforeMap.TryGetValue(beforeHash[i], out existing))
                    beforeMap[beforeHash[i]] = -1;
                else
                    beforeMap[beforeHash[i]] = i;
            }

            var votes = new Dictionary<int, int>();
            for (int i = 0; i < h; i++)
            {
                if (!afterInfo[i]) continue;
                int prev;
                if (!beforeMap.TryGetValue(afterHash[i], out prev) || prev < 0) continue;
                int dy = i - prev;
                int absDy = Math.Abs(dy);
                if (absDy < minDy || absDy > maxDy) continue;
                int count;
                votes.TryGetValue(dy, out count);
                votes[dy] = count + 1;
            }

            var candidates = new List<int>(4);
            if (votes.Count > 0)
            {
                var ranked = new List<KeyValuePair<int, int>>(votes);
                ranked.Sort((a, b) => b.Value.CompareTo(a.Value));
                for (int i = 0; i < ranked.Count && i < 3; i++)
                {
                    if (ranked[i].Value >= 5) candidates.Add(ranked[i].Key);
                }
            }

            // Fallback coarse-to-fine search when subpixel anti-aliasing shifted quantization boundaries.
            if (candidates.Count == 0)
            {
                int coarseDy = FindCoarseShiftCandidate(before, after, roi.Top, h, xs, afterInfo, minDy, maxDy);
                if (coarseDy != 0) candidates.Add(coarseDy);
            }

            int bestDy = 0;
            int bestMatched = 0;
            var bestMatchedRows = new List<int>();
            for (int c = 0; c < candidates.Count; c++)
            {
                int dy = candidates[c];
                int tested, matched;
                var matchedRows = VerifyScrollCandidate(before, after, roi.Top, h, xs, afterInfo, dy,
                    out tested, out matched);
                if (tested >= 6 && matched * 100 >= tested * 75)
                {
                    if (matched > bestMatched)
                    {
                        bestMatched = matched;
                        bestDy = dy;
                        bestMatchedRows = matchedRows;
                    }
                }
            }

            if (bestDy == 0) return null;

            Rectangle viewport = RefineScrolledViewport(before, after, roi, bestDy, bestMatchedRows);
            if (viewport.Width < 60 || viewport.Height < 60) return null;
            return new ScrollShift(bestDy, viewport);
        }

        private static unsafe void ComputeRowSignatures(BitmapData data, int topY, int height, int[] xs,
            ulong[] hashes, bool[] informative)
        {
            int count = xs.Length;
            for (int i = 0; i < height; i++)
            {
                uint* row = (uint*)((byte*)data.Scan0 + (topY + i) * data.Stride);
                ulong hash = 14695981039346656037UL;
                int transitions = 0;
                uint prevPx = row[xs[0]];
                for (int s = 0; s < count; s++)
                {
                    uint px = row[xs[s]];
                    if (s > 0 && PixelColorDist(px, prevPx) >= 24) transitions++;
                    prevPx = px;
                    ulong q = ((px >> 20) & 0xFu) | (((px >> 12) & 0xFu) << 4) | (((px >> 4) & 0xFu) << 8);
                    hash ^= q;
                    hash *= 1099511628211UL;
                }
                hashes[i] = hash;
                informative[i] = transitions >= 2;
            }
        }

        private static unsafe int FindCoarseShiftCandidate(BitmapData before, BitmapData after, int topY, int h,
            int[] xs, bool[] afterInfo, int minDy, int maxDy)
        {
            var probeRows = new List<int>(10);
            int start = h / 6;
            int end = h - h / 6;
            int stride = Math.Max(1, (end - start) / 10);
            for (int i = start; i < end && probeRows.Count < 10; i++)
            {
                if (afterInfo[i])
                {
                    probeRows.Add(i);
                    i += stride - 1;
                }
            }
            if (probeRows.Count < 4) return 0;

            int bestCoarse = 0;
            long bestScore = long.MaxValue;
            for (int dy = -maxDy; dy <= maxDy; dy += 4)
            {
                if (Math.Abs(dy) < minDy) continue;
                long score = MeasureShiftError(before, after, topY, h, xs, probeRows, dy);
                if (score < bestScore) { bestScore = score; bestCoarse = dy; }
            }
            if (bestCoarse == 0 || bestScore == long.MaxValue) return 0;

            int bestFine = bestCoarse;
            for (int dy = bestCoarse - 4; dy <= bestCoarse + 4; dy++)
            {
                if (Math.Abs(dy) < minDy || Math.Abs(dy) > maxDy) continue;
                long score = MeasureShiftError(before, after, topY, h, xs, probeRows, dy);
                if (score < bestScore) { bestScore = score; bestFine = dy; }
            }
            return bestFine;
        }

        private static unsafe long MeasureShiftError(BitmapData before, BitmapData after, int topY, int h,
            int[] xs, List<int> probeRows, int dy)
        {
            long sum = 0;
            int used = 0;
            for (int r = 0; r < probeRows.Count; r++)
            {
                int i = probeRows[r];
                int prev = i - dy;
                if (prev < 0 || prev >= h) continue;
                uint* aRow = (uint*)((byte*)after.Scan0 + (topY + i) * after.Stride);
                uint* bRow = (uint*)((byte*)before.Scan0 + (topY + prev) * before.Stride);
                for (int s = 0; s < xs.Length; s += 2)
                    sum += PixelColorDist(aRow[xs[s]], bRow[xs[s]]);
                used++;
            }
            return used < 3 ? long.MaxValue : sum / used;
        }

        private static unsafe List<int> VerifyScrollCandidate(BitmapData before, BitmapData after, int topY, int h,
            int[] xs, bool[] afterInfo, int dy, out int tested, out int matched)
        {
            tested = 0;
            matched = 0;
            var matchedRows = new List<int>();
            int startI = Math.Max(0, dy);
            int endI = Math.Min(h - 1, h - 1 + dy);
            if (endI - startI + 1 < Math.Max(40, h / 4)) return matchedRows;

            // Compare actual pixel differences on changed informative rows so pages with short left-aligned text
            // and wide blank right margins are still verified with exact precision.
            for (int i = startI; i <= endI; i++)
            {
                if (!afterInfo[i]) continue;
                uint* aRow = (uint*)((byte*)after.Scan0 + (topY + i) * after.Stride);
                uint* bShift = (uint*)((byte*)before.Scan0 + (topY + i - dy) * before.Stride);
                uint* bZero = (uint*)((byte*)before.Scan0 + (topY + i) * before.Stride);
                int shiftBad = 0, zeroBad = 0;
                long shiftDiffSum = 0, zeroDiffSum = 0;
                for (int s = 0; s < xs.Length; s++)
                {
                    uint ap = aRow[xs[s]];
                    int sd = PixelColorDist(ap, bShift[xs[s]]);
                    int zd = PixelColorDist(ap, bZero[xs[s]]);
                    if (sd > 24) { shiftBad++; shiftDiffSum += sd; }
                    if (zd > 24) { zeroBad++; zeroDiffSum += zd; }
                }
                // Only evaluate rows that actually changed in place (ignoring static rows).
                if (zeroBad == 0) continue;
                tested++;
                if (shiftBad <= 2 && shiftDiffSum * 4 <= zeroDiffSum)
                {
                    matched++;
                    matchedRows.Add(i);
                }
            }
            return matchedRows;
        }

        private static unsafe Rectangle RefineScrolledViewport(BitmapData before, BitmapData after,
            Rectangle roi, int dy, List<int> matchedRows)
        {
            if (matchedRows.Count == 0) return roi;

            // Evaluate 32 evenly spaced columns across full roi width to exclude any fixed sidebar or moving scrollbar.
            const int Cols = 32;
            int sampleRows = Math.Min(24, matchedRows.Count);
            int rowStep = Math.Max(1, matchedRows.Count / sampleRows);
            bool[] colCompatible = new bool[Cols];
            int[] colXs = new int[Cols];
            for (int c = 0; c < Cols; c++)
                colXs[c] = roi.Left + ((roi.Width - 1) * c) / (Cols - 1);

            for (int c = 0; c < Cols; c++)
            {
                int x = colXs[c];
                int shiftOk = 0, total = 0;
                for (int r = 0; r < matchedRows.Count && total < sampleRows; r += rowStep)
                {
                    int i = matchedRows[r];
                    uint* aRow = (uint*)((byte*)after.Scan0 + (roi.Top + i) * after.Stride);
                    uint* bRow = (uint*)((byte*)before.Scan0 + (roi.Top + i - dy) * before.Stride);
                    if (PixelColorDist(aRow[x], bRow[x]) <= 24) shiftOk++;
                    total++;
                }
                colCompatible[c] = total > 0 && shiftOk * 100 >= total * 70;
            }

            // Pick the widest contiguous horizontal span of scrolled columns.
            int bestStart = 0, bestLen = 0, curStart = -1;
            for (int c = 0; c < Cols; c++)
            {
                if (colCompatible[c])
                {
                    if (curStart < 0) curStart = c;
                    int len = c - curStart + 1;
                    if (len > bestLen) { bestLen = len; bestStart = curStart; }
                }
                else curStart = -1;
            }
            if (bestLen < 3) return roi;

            int bestEnd = bestStart + bestLen - 1;
            int vpLeft = bestStart <= 1 ? roi.Left : colXs[bestStart];
            int vpRight = bestEnd >= Cols - 2 ? roi.Right : colXs[bestEnd] + 1;
            return Rectangle.FromLTRB(vpLeft, roi.Top, vpRight, roi.Bottom);
        }

        private static int PixelColorDist(uint a, uint b)
        {
            int dr = (int)((a >> 16) & 255u) - (int)((b >> 16) & 255u);
            int dg = (int)((a >> 8) & 255u) - (int)((b >> 8) & 255u);
            int db = (int)(a & 255u) - (int)(b & 255u);
            return (dr < 0 ? -dr : dr) + (dg < 0 ? -dg : dg) + (db < 0 ? -db : db);
        }

        // 64-bit hash to skip redundant code explanation calls when the captured region did not change.
        // v6.0.4 전에는 256점(16x16)만 봐서 코드 한 줄이 바뀐 것을 절반쯤 놓쳤다. 이제 두 줄에 한 줄, 두 칸에 한 칸씩 본다(4K 에서도 약 2ms).
        internal static unsafe ulong ComputeQuickSignature(Bitmap image)
        {
            if (image == null || image.Width < 2 || image.Height < 2) return 0UL;
            int width = image.Width;
            int height = image.Height;
            BitmapData data = image.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            try
            {
                ulong hash = 14695981039346656037UL;
                hash ^= (ulong)(uint)width; hash *= 1099511628211UL;
                hash ^= (ulong)(uint)height; hash *= 1099511628211UL;
                for (int y = 0; y < height; y += 2)
                {
                    uint* row = (uint*)((byte*)data.Scan0 + y * data.Stride);
                    for (int x = (y >> 1) & 1; x < width; x += 2)
                    {
                        hash ^= row[x] & 0x00F8F8F8u;
                        hash *= 1099511628211UL;
                    }
                }
                return hash == 0UL ? 1UL : hash;
            }
            finally { image.UnlockBits(data); }
        }
    }
}
