using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;

namespace Lumi
{
    // v6.0.4 바뀐 자리의 글이 정말 바뀌었는지 가린다.
    //  - 마우스를 올리거나 글자를 골라 색만 바뀐 자리는 글이 그대로다. 그림만 견줘 알 수 있으므로 읽지도 않는다(ShapeChanges).
    //  - 글자 모양이 바뀐 자리는 다시 읽은 뒤 예전 글과 견준다. 조금 다르게 읽혔을 뿐이면 예전 줄을 그대로 둔다(Merge).
    //    그래야 번역이 깜빡이거나 사라지지 않는다.
    internal static class SmallChangeText
    {
        private const int Faint = 60;  // 이만큼(R·G·B 차이의 합)까지는 옅은 변화로 본다. 글자가 생기거나 없어지면 훨씬 크게 바뀐다
        private const int Strong = 90; // 글자로 볼 만한 색 차이
        private const int Near = 20;   // 같은 색으로 볼 차이
        private const int Edge = 3;    // 테두리로 봐주는 너비
        private const int Corner = 12; // 둥근 모서리로 봐주는 너비

        private static int Distance(int a, int b)
        {
            return Math.Abs((a >> 16 & 255) - (b >> 16 & 255)) + Math.Abs((a >> 8 & 255) - (b >> 8 & 255)) + Math.Abs((a & 255) - (b & 255));
        }

        private static unsafe int[] Pixels(Bitmap image, Rectangle area)
        {
            var px = new int[area.Width * area.Height];
            BitmapData data = image.LockBits(area, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            try
            {
                int o = 0;
                for (int y = 0; y < area.Height; y++)
                {
                    uint* row = (uint*)((byte*)data.Scan0 + y * data.Stride);
                    for (int x = 0; x < area.Width; x++) px[o++] = (int)(row[x] & 0x00ffffffu);
                }
            }
            finally { image.UnlockBits(data); }
            return px;
        }

        private static Rectangle Inside(Bitmap image, Rectangle area)
        {
            return image == null ? Rectangle.Empty : Rectangle.Intersect(new Rectangle(Point.Empty, image.Size), area);
        }

        private static Rectangle Inside(Bitmap before, Bitmap now, Rectangle area)
        {
            return before == null || now == null || before.Size != now.Size ? Rectangle.Empty : Inside(now, area);
        }

        // ── 바뀐 자리 나누기 ──

        // 띠 안에서 정말 바뀐 조각들. 사이에 바뀌지 않은 줄이 8개 이상이거나 칸이 28개 이상이면 다른 조각이다
        internal static List<Rectangle> Pieces(Bitmap before, Bitmap now, Rectangle band)
        {
            band = Inside(before, now, band);
            if (band.Width <= 0 || band.Height <= 0) return new List<Rectangle>();
            int[] a = Pixels(before, band), b = Pixels(now, band);
            var changed = new bool[a.Length];
            for (int i = 0; i < a.Length; i++) changed[i] = a[i] != b[i];
            return Group(changed, band).Where(piece => !Capture.IsCaretOrNoise(piece)).ToList();
        }

        // 켜진 점들을 가까운 것끼리 묶어 네모로 만든다. 점이 두 개 이하인 묶음은 버린다
        private static List<Rectangle> Group(bool[] on, Rectangle area)
        {
            var result = new List<Rectangle>();
            int w = area.Width, h = area.Height;
            foreach (Point rows in Runs(RowsIn(on, w, 0, w, 0, h), 8))
            {
                var columns = new bool[w];
                for (int y = rows.X; y < rows.Y; y++)
                    for (int x = 0; x < w; x++) if (on[y * w + x]) columns[x] = true;
                foreach (Point cols in Runs(columns, 28))
                    foreach (Point tight in Runs(RowsIn(on, w, cols.X, cols.Y, rows.X, rows.Y), 8))
                    {
                        int count = 0;
                        for (int y = rows.X + tight.X; y < rows.X + tight.Y && count < 3; y++)
                            for (int x = cols.X; x < cols.Y && count < 3; x++) if (on[y * w + x]) count++;
                        if (count >= 3)
                            result.Add(new Rectangle(area.X + cols.X, area.Y + rows.X + tight.X, cols.Y - cols.X, tight.Y - tight.X));
                    }
            }
            return result;
        }

        private static bool[] RowsIn(bool[] on, int w, int left, int right, int top, int bottom)
        {
            var rows = new bool[bottom - top];
            for (int y = top; y < bottom; y++)
                for (int x = left; x < right; x++)
                    if (on[y * w + x]) { rows[y - top] = true; break; }
            return rows;
        }

        // 켜진 칸들의 구간(X = 처음, Y = 끝 다음). 사이가 gap 보다 좁으면 이어진 것으로 본다
        private static List<Point> Runs(bool[] on, int gap)
        {
            var runs = new List<Point>();
            for (int i = 0; i < on.Length; i++)
            {
                if (!on[i]) continue;
                if (runs.Count > 0 && i - runs[runs.Count - 1].Y < gap) runs[runs.Count - 1] = new Point(runs[runs.Count - 1].X, i + 1);
                else runs.Add(new Point(i, i + 1));
            }
            return runs;
        }

        // ── 글자 모양이 바뀌었나 ──

        // 글자 모양이 달라진 자리들. 색만 바뀌었으면(마우스 올림 강조, 글자 고르기) 비어 있다.
        //  세로줄마다 본다: 예전에 바탕이던 점들이 지금도 모두 같은 색이고, 예전에 글자이던 점이 바탕색이 되지 않았으면 모양이 그대로다.
        //  세로줄마다 따로 보므로 줄의 일부만 골라 칠해져도 맞게 가린다. 위아래 바탕이 다르면(강조가 바로 아랫줄로 옮겨 감) 나눠서 본다.
        internal static List<Rectangle> ShapeChanges(Bitmap before, Bitmap now, Rectangle area)
        {
            area = Inside(before, now, area);
            if (area.Width <= 0 || area.Height <= 0) return new List<Rectangle>();
            int w = area.Width, h = area.Height;
            int[] a = Pixels(before, area), b = Pixels(now, area);
            var flips = new bool[a.Length];
            bool strong = false;
            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i] && Distance(a[i], b[i]) > Faint) { flips[i] = true; strong = true; }
            // 옅은 강조색만 바뀌었으면 글자가 생기거나 없어졌을 수 없다
            if (!strong) return new List<Rectangle>();
            if (w < 3 || h < 5) return Group(flips, area);
            Array.Clear(flips, 0, flips.Length);
            foreach (Point strip in Strips(a, b, w, h)) MarkFlips(a, b, w, strip.X, strip.Y, flips);
            DropLines(flips, w, h);
            return Group(flips, area);
        }

        // 밑줄·취소선은 글자가 아니다(마우스를 올린 링크). 길고(24칸 이상) 얇은 가로선은 뺀다. g·p 의 꼬리를 피해 끊긴 밑줄도 이어서 본다
        private static void DropLines(bool[] flips, int w, int h)
        {
            int thick = Math.Max(3, h / 12), gap = Math.Max(14, h * 2 / 3);
            var thin = new bool[flips.Length];
            for (int x = 0; x < w; x++)
                for (int y = 0; y < h; y++)
                {
                    if (!flips[y * w + x]) continue;
                    int end = y;
                    while (end < h && flips[end * w + x]) end++;
                    if (end - y <= thick) for (int i = y; i < end; i++) thin[i * w + x] = true;
                    y = end;
                }
            for (int y = 0; y < h; y++)
            {
                int from = -1, last = -1, count = 0;
                for (int x = 0; x <= w; x++)
                {
                    if (x < w && thin[y * w + x])
                    {
                        if (from < 0) { from = x; count = 0; }
                        last = x;
                        count++;
                        continue;
                    }
                    if (from < 0 || (x < w && x - last <= gap)) continue;
                    if (last - from >= 23 && count * 2 > last - from)
                        for (int i = from; i <= last; i++) if (thin[y * w + i]) flips[y * w + i] = false;
                    from = -1;
                }
            }
        }

        // 위아래로 바탕색이 다른 띠들(X = 처음 줄, Y = 끝 다음 줄)
        private static List<Point> Strips(int[] a, int[] b, int w, int h)
        {
            var strips = new List<Point>();
            int from = 0, was = -1, isNow = -1;
            for (int y = 0; y < h; y++)
            {
                int p = RowColor(a, w, y), q = RowColor(b, w, y);
                if (p < 0 || q < 0) continue;
                if (was >= 0 && (Distance(p, was) > Near || Distance(q, isNow) > Near) && y - from >= 5)
                {
                    strips.Add(new Point(from, y));
                    from = y;
                }
                was = p;
                isNow = q;
            }
            if (h - from >= 5 || strips.Count == 0) strips.Add(new Point(from, h));
            else strips[strips.Count - 1] = new Point(strips[strips.Count - 1].X, h);
            return strips;
        }

        // 한 줄의 절반 넘게를 차지한 색. 그런 색이 없으면 -1
        private static int RowColor(int[] px, int w, int y)
        {
            int color = -1, lead = 0;
            for (int x = 0, i = y * w; x < w; x++, i++)
            {
                if (lead == 0) { color = px[i]; lead = 1; }
                else if (Distance(px[i], color) <= Near) lead++;
                else lead--;
            }
            int count = 0;
            for (int x = 0, i = y * w; x < w; x++, i++) if (Distance(px[i], color) <= Near) count++;
            return count * 2 > w ? color : -1;
        }

        private static void MarkFlips(int[] a, int[] b, int w, int top, int bottom, bool[] flips)
        {
            int h = bottom - top;
            // 넓은 자리는 테두리와 둥근 모서리를 봐준다(강조 상자의 가장자리). 글자만 한 자리는 봐주지 않는다
            bool framed = w >= 40 && h >= 20;
            int step = Math.Max(4, h / 2);     // 바탕색은 이 너비마다 한 번씩 고른다
            var counts = new ushort[32768];
            for (int from = 0; from < w; from += step)
            {
                int to = Math.Min(w, from + step);
                int bgBefore = MostCommon(a, w, top, bottom, Math.Max(0, from - step / 2), Math.Min(w, to + step / 2), counts);
                for (int x = from; x < to; x++)
                {
                    // 이 세로줄에서 예전 바탕점들이 지금 어떤 색이 되었나(가장 흔한 색)
                    int bgNow = 0, bgCount = 0, lead = 0;
                    for (int y = top; y < bottom; y++)
                    {
                        if (Distance(a[y * w + x], bgBefore) > Near) continue;
                        bgCount++;
                        int q = b[y * w + x];
                        if (lead == 0) { bgNow = q; lead = 1; }
                        else if (Distance(q, bgNow) <= Near) lead++;
                        else lead--;
                    }
                    for (int y = top; y < bottom; y++)
                    {
                        if (framed)
                        {
                            int side = Math.Min(x, w - 1 - x), end = Math.Min(y - top, bottom - 1 - y);
                            if (side < Edge || end < Edge || (side < Corner && end < Corner)) continue;
                        }
                        int i = y * w + x, p = a[i], q = b[i];
                        if (bgCount < 2)
                        {
                            // 사진 위 글자처럼 바탕을 알 수 없는 세로줄은 크게 바뀐 점을 모두 센다
                            if (p != q && Distance(p, q) > Faint) flips[i] = true;
                            continue;
                        }
                        int was = Distance(p, bgBefore), isNow = Distance(q, bgNow);
                        if (was <= Near && isNow > Faint) flips[i] = true;           // 바탕이던 곳에 글자가 생김
                        else if (was >= Strong && isNow <= Near) flips[i] = true;    // 글자가 없어짐
                    }
                }
            }
        }

        // 비슷한 색을 묶어(색마다 32단계) 가장 흔한 색을 고른다. counts 는 0 으로 비워 받고 비워서 돌려준다
        private static int MostCommon(int[] px, int w, int top, int bottom, int left, int right, ushort[] counts)
        {
            int best = -1, bestCount = 0;
            for (int y = top; y < bottom; y++)
                for (int x = left; x < right; x++)
                {
                    int p = px[y * w + x];
                    int key = ColorKey(p);
                    if (counts[key] == ushort.MaxValue) continue;
                    if (++counts[key] > bestCount) { bestCount = counts[key]; best = p; }
                }
            for (int y = top; y < bottom; y++)
                for (int x = left; x < right; x++) counts[ColorKey(px[y * w + x])] = 0;
            return best;
        }

        private static int ColorKey(int p) { return (p >> 19 & 31) << 10 | (p >> 11 & 31) << 5 | (p >> 3 & 31); }

        // 이 자리의 글이 지금 dy 만큼 아래(위)에 그대로 있는가
        internal static bool MovedBy(Bitmap before, Bitmap now, Rectangle area, int dy)
        {
            Rectangle to = area;
            to.Offset(0, dy);
            if (area.Width <= 0 || area.Height <= 0 || Inside(before, now, area) != area || Inside(before, now, to) != to) return false;
            int[] a = Pixels(before, area), b = Pixels(now, to);
            int other = 0;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i] && Distance(a[i], b[i]) > Strong) other++;
            return other * 40 <= a.Length;
        }

        // 이 자리의 글이 위로 몇 점 밀려 올라갔는가(most 까지 본다). 밀리지 않았으면 0
        internal static int MovedUp(Bitmap before, Bitmap now, Rectangle area, int most)
        {
            const int Least = 8;
            area = Inside(before, now, area);
            most = Math.Min(most, area.Top);
            if (most < Least || area.Width <= 0 || area.Height <= 0) return 0;
            int[] a = Pixels(before, area), b = Pixels(now, new Rectangle(area.X, area.Y - most, area.Width, area.Height + most));
            int fewest = Others(a, b, most * area.Width, int.MaxValue) / 4, best = 0;
            for (int up = Least; up <= most; up++)
            {
                int other = Others(a, b, (most - up) * area.Width, fewest);
                if (other >= fewest) continue;
                fewest = other;
                best = up;
            }
            return best;
        }

        // a 와, b 의 from 부터가 크게 다른 점의 수. enough 에 이르면 그만 센다
        private static int Others(int[] a, int[] b, int from, int enough)
        {
            int other = 0;
            for (int i = 0; i < a.Length && other < enough; i++) if (a[i] != b[from + i] && Distance(a[i], b[from + i]) > Strong) other++;
            return other;
        }

        // 크게(글자가 생기거나 없어질 만큼) 바뀐 점의 수
        internal static int StrongPixels(Bitmap before, Bitmap now, Rectangle area)
        {
            area = Inside(before, now, area);
            if (area.Width <= 0 || area.Height <= 0) return 0;
            int[] a = Pixels(before, area), b = Pixels(now, area);
            int count = 0;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i] && Distance(a[i], b[i]) > Strong) count++;
            return count;
        }

        // 바탕색이 크게 바뀌었는가(고른 칸이 파랗게 칠해짐). 옅은 강조색은 아니다
        internal static bool BackChanged(Bitmap before, Bitmap now, Rectangle area)
        {
            area = Inside(before, now, area);
            if (area.Width <= 0 || area.Height <= 0) return false;
            var counts = new ushort[32768];
            return Distance(MostCommon(Pixels(before, area), area.Width, 0, area.Height, 0, area.Width, counts),
                MostCommon(Pixels(now, area), area.Width, 0, area.Height, 0, area.Width, counts)) > 100;
        }

        // 짙은 색(고른 줄) 위에 있던 글이 이제 보통 바탕에 있는가. 짙은 색 위의 글은 잘못 읽히거나 안 읽히므로 그때 읽은 것을 믿지 않는다
        internal static bool LeftStrongBack(Bitmap before, Bitmap now, Rectangle area)
        {
            area = Inside(before, now, area);
            if (area.Width < 5 || area.Height < 5) return false;
            var counts = new ushort[32768];
            int was = MostCommon(Pixels(before, area), area.Width, 0, area.Height, 0, area.Width, counts);
            int isNow = MostCommon(Pixels(now, area), area.Width, 0, area.Height, 0, area.Width, counts);
            return Saturation(was) >= 60 && Saturation(isNow) < 60 && Distance(was, isNow) > 100;
        }

        // 짙은 색에서 벗어난 줄들(그 줄의 글자 자리). 목록의 줄이 서로 붙어 있으면 벗어난 줄과 새로 고른 줄이 한 조각으로 보이므로, 바탕색이 다른 띠로 나눠서 본다
        internal static List<Rectangle> LeftStrongRows(Bitmap before, Bitmap now, Rectangle area)
        {
            var rows = new List<Rectangle>();
            area = Inside(before, now, area);
            if (area.Width < 5 || area.Height < 5) return rows;
            foreach (Point s in Strips(Pixels(before, area), Pixels(now, area), area.Width, area.Height))
            {
                var strip = new Rectangle(area.X, area.Y + s.X, area.Width, s.Y - s.X);
                if (LeftStrongBack(before, now, strip)) rows.Add(InkIn(now, strip));
            }
            return rows;
        }

        private static int Saturation(int p)
        {
            int r = p >> 16 & 255, g = p >> 8 & 255, b = p & 255;
            return Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b));
        }

        internal static Rectangle InkIn(Bitmap image, Rectangle area)
        {
            Rectangle ink = Take(image, area).Ink;
            if (ink.Width <= 0) return area;
            ink.Inflate(2, 2);
            return Rectangle.Intersect(ink, area);
        }

        // 한 줄에서 낱말 사이가 가장 넓게 벌어진 너비(낱말이 하나면 글자 사이). end = 그 줄의 글자가 끝난 자리
        internal static int WordGap(Bitmap image, Rectangle line, out int end)
        {
            end = line.Right;
            line = Inside(image, line);
            if (line.Width < 5 || line.Height < 5) return 0;
            bool[] ink = InkMask(Pixels(image, line), line.Width, line.Height);
            int last = -1, widest = 0;
            for (int x = 0; x < line.Width; x++)
                for (int y = 0; y < line.Height; y++)
                {
                    if (!ink[y * line.Width + x]) continue;
                    if (last >= 0) widest = Math.Max(widest, x - last - 1);
                    last = x;
                    break;
                }
            if (last >= 0) end = line.Left + last + 1;
            return widest;
        }

        // ── 글자로 보이는 점 ──

        // 바탕색에서 가장 먼 점들의 거리(글자가 얼마나 또렷한가). 외딴 점 몇 개는 세지 않는다
        private static int Contrast(int[] px, int bg)
        {
            var bins = new int[96];
            for (int i = 0; i < px.Length; i++) bins[Distance(px[i], bg) >> 3]++;
            int count = 0;
            for (int i = bins.Length - 1; i > 0; i--)
            {
                count += bins[i];
                if (count >= 6) return i << 3;
            }
            return 0;
        }

        // 흐려서 못 읽던 글이 또렷해졌는가(꺼져 있던 단추가 켜짐)
        internal static bool BecameClear(Bitmap before, Bitmap now, Rectangle area)
        {
            area = Inside(before, now, area);
            if (area.Width < 5 || area.Height < 5) return false;
            var counts = new ushort[32768];
            int[] a = Pixels(before, area), b = Pixels(now, area);
            int was = Contrast(a, MostCommon(a, area.Width, 0, area.Height, 0, area.Width, counts));
            int isNow = Contrast(b, MostCommon(b, area.Width, 0, area.Height, 0, area.Width, counts));
            return was < 330 && isNow >= 150 && isNow * 4 > was * 5;
        }

        private static bool[] InkMask(int[] px, int w, int h)
        {
            int bg = MostCommon(px, w, 0, h, 0, w, new ushort[32768]);
            int most = 0;
            for (int i = 0; i < px.Length; i++) most = Math.Max(most, Distance(px[i], bg));
            var mask = new bool[px.Length];
            if (most < Strong) return mask;
            int cut = Math.Max(Faint, most * 4 / 10);
            for (int i = 0; i < px.Length; i++) mask[i] = Distance(px[i], bg) >= cut;
            return mask;
        }

        // 한 자리를 찍어 둔 것. Ink = 그 안에서 글자가 차지한 네모(글자가 없으면 비어 있다)
        internal sealed class Shot
        {
            internal Rectangle Area, Ink;
            internal int[] Colors;
        }

        internal static Shot Take(Bitmap image, Rectangle area)
        {
            var shot = new Shot { Area = Inside(image, area) };
            if (shot.Area.Width <= 0 || shot.Area.Height <= 0) return shot;
            shot.Colors = Pixels(image, shot.Area);
            shot.Ink = InkArea(shot.Colors, shot.Area);
            return shot;
        }

        // 두 글이 앞에서부터, 그리고 뒤에서부터 몇 칸이나 똑같은가. 글자 몇 개를 넣거나 지운 글이면 나머지는 모두 같다.
        //  가운데나 오른쪽에 맞춘 글은 통째로 조금 옮겨 가므로 글의 양 끝을 맞춰 견준다
        internal static int SameColumns(Shot a, Shot b)
        {
            int top = Math.Max(a.Area.Top, b.Area.Top), bottom = Math.Min(a.Area.Bottom, b.Area.Bottom);
            int most = bottom > top ? Math.Min(a.Ink.Width, b.Ink.Width) : 0;
            int front = 0, back = 0;
            while (front < most && SameColumn(a, a.Ink.Left + front, b, b.Ink.Left + front, top, bottom)) front++;
            while (front + back < most && SameColumn(a, a.Ink.Right - 1 - back, b, b.Ink.Right - 1 - back, top, bottom)) back++;
            return front + back;
        }

        private static bool SameColumn(Shot a, int xa, Shot b, int xb, int top, int bottom)
        {
            for (int y = top; y < bottom; y++)
                if (Distance(a.Colors[(y - a.Area.Y) * a.Area.Width + xa - a.Area.X], b.Colors[(y - b.Area.Y) * b.Area.Width + xb - b.Area.X]) > Near) return false;
            return true;
        }

        private static Rectangle InkArea(int[] px, Rectangle area)
        {
            bool[] mask = InkMask(px, area.Width, area.Height);
            int left = area.Width, right = -1, top = area.Height, bottom = -1;
            for (int y = 0; y < area.Height; y++)
                for (int x = 0; x < area.Width; x++)
                {
                    if (!mask[y * area.Width + x]) continue;
                    left = Math.Min(left, x); right = Math.Max(right, x);
                    top = Math.Min(top, y); bottom = Math.Max(bottom, y);
                }
            return right < 0 ? Rectangle.Empty : new Rectangle(area.X + left, area.Y + top, right - left + 1, bottom - top + 1);
        }

        // 바뀐 자리(places)에서 글자로 보이는 점들이 예전과 얼마나 겹치는가(0~1). 지금 그 자리에 글자로 볼 것이 없으면 -1
        private static double InkOverlap(Bitmap before, Bitmap now, List<Rectangle> places)
        {
            int na = 0, nb = 0, both = 0;
            foreach (Rectangle place in places)
            {
                Rectangle area = Inside(before, now, place);
                if (area.Width <= 0 || area.Height <= 0) continue;
                bool[] a = InkMask(Pixels(before, area), area.Width, area.Height);
                bool[] b = InkMask(Pixels(now, area), area.Width, area.Height);
                for (int i = 0; i < a.Length; i++)
                {
                    if (a[i]) na++;
                    if (b[i]) { nb++; if (a[i]) both++; }
                }
            }
            if (nb < 6) return -1;
            return 2.0 * both / (na + nb);
        }

        // ── 글 견주기 ──

        private static bool SameSpot(Rectangle a, Rectangle b)
        {
            return TextFilters.SharesTextArea(a, b) &&
                Rectangle.Intersect(a, b).Width * 2 >= Math.Min(a.Width, b.Width);
        }

        private static bool HasWords(string text)
        {
            return !string.IsNullOrEmpty(text) && TextFilters.Words.IsMatch(text);
        }

        private static int Middle(DetectedLine line) { return line.Area.Top + line.Area.Height / 2; }

        // 읽는 차례(위 줄부터, 같은 줄은 왼쪽부터)로 이어 붙인다
        private static string Join(List<DetectedLine> lines)
        {
            List<DetectedLine> rest = lines.OrderBy(l => Middle(l)).ToList();
            var parts = new List<string>();
            while (rest.Count > 0)
            {
                DetectedLine first = rest[0];
                List<DetectedLine> row = rest.Where(l => Math.Abs(Middle(l) - Middle(first)) * 2 <= first.Area.Height)
                    .OrderBy(l => l.Area.Left).ToList();
                parts.AddRange(row.Select(l => (l.Text ?? "").Trim()));
                rest.RemoveAll(l => row.Contains(l));
            }
            return string.Join(" ", parts.ToArray());
        }

        private static Rectangle Union(List<DetectedLine> lines)
        {
            Rectangle all = lines[0].Area;
            for (int i = 1; i < lines.Count; i++) all = Rectangle.Union(all, lines[i].Area);
            return all;
        }

        private static string Digits(string text)
        {
            return new string(text.Where(c => char.IsDigit(c) && c != '1').ToArray());
        }

        // 같은 글로 볼 것인가. 읽기 흔들림이거나, 글자 몇 개만 다르면서 예전보다 뚜렷하게 못 읽은 글이면 같은 글로 본다.
        internal static bool SameText(string known, string fresh)
        {
            // 앞의 글머리표는 읽는 자리에 따라 들었다 빠졌다 한다. 글이 바뀌었는지는 그 뒤의 글로만 본다
            if (known.StartsWith("• ", StringComparison.Ordinal)) known = known.Substring(2);
            if (fresh.StartsWith("• ", StringComparison.Ordinal)) fresh = fresh.Substring(2);
            if (RealChange(known, fresh)) return false;
            if (OcrJitter.AreJitter(known, fresh)) return true;
            string k = known.ToLowerInvariant(), f = fresh.ToLowerInvariant();
            if (k.Length < 4 || f.Length < 3 || !string.Equals(Digits(k), Digits(f), StringComparison.Ordinal)) return false;
            if (k.Count(c => c == '\'' || c == '’') != f.Count(c => c == '\'' || c == '’')) return false; // can ↔ can't
            if (TextFilters.EditDistance(k, f) * 4 > k.Length) return false;
            return OcrTextFixer.VocabCount > 0 && OcrJitter.Quality(fresh) < OcrJitter.Quality(known);
        }

        private static string[] WordsOf(string text)
        {
            return text.ToLowerInvariant().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(w => new string(w.Where(c => char.IsLetterOrDigit(c)).ToArray())).Where(w => w.Length > 0).ToArray();
        }

        // 숫자에 낀 l·i 는 1, o 는 0 을 잘못 읽은 것이다
        private static string AsNumber(string word)
        {
            return word.Replace('l', '1').Replace('i', '1').Replace('o', '0');
        }

        // 낱말마다 견준다. 글자 하나(또는 4분의 1)만 다르고, 그렇게 바뀐 것이 아는 낱말이 아닐 때만 잘못 읽은 것으로 본다.
        //  "failed" → "passed", "11 new" → "1 new", "Mute" → "Unmute" 는 글이 정말 바뀐 것이다
        private static bool RealChange(string known, string fresh)
        {
            string[] a = WordsOf(known), b = WordsOf(fresh);
            if (a.Length != b.Length) return TextFilters.EditDistance(string.Concat(a), string.Concat(b)) > 2;
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] == b[i]) continue;
                if (a[i].Any(char.IsDigit) || b[i].Any(char.IsDigit))
                {
                    string x = AsNumber(a[i]), y = AsNumber(b[i]);
                    if (x == y) continue;
                    if (new string(x.Where(char.IsDigit).ToArray()) != new string(y.Where(char.IsDigit).ToArray())) return true;
                }
                if (TextFilters.EditDistance(a[i], b[i]) > Math.Max(1, Math.Max(a[i].Length, b[i].Length) / 4)) return true;
                float score;
                if (b[i].Length >= 2 && OcrTextFixer.TryGetScore(a[i], out score) && OcrTextFixer.TryGetScore(b[i], out score)) return true;
            }
            return false;
        }

        private static bool SamePlace(Rectangle a, Rectangle b)
        {
            int h = Math.Max(a.Height, b.Height);
            // 오른쪽 끝은 그대로인데 왼쪽만 다르면 앞의 글머리표·아이콘이 읽기 상자에 들었다 빠졌다 한 것이다(글이 옮겨 갔다면 양쪽이 함께 움직인다)
            int left = Math.Abs(a.Right - b.Right) <= Math.Max(4, h / 3) ? h * 3 / 2 + 4 : Math.Max(6, h / 2);
            return Math.Abs(a.Left - b.Left) <= left &&
                Math.Abs(a.Right - b.Right) <= Math.Max(10, h) &&
                Math.Abs(a.Top + a.Height / 2 - b.Top - b.Height / 2) <= Math.Max(4, h / 3);
        }

        // 다시 읽은 결과(readScreen·readSidebar)를 예전 줄과 견줘, 글이 정말 바뀐 줄만 새 줄로 바꾼다. 바뀐 글이 있으면 true.
        //  places = 다시 읽어 볼 까닭이 있던 자리(글자 모양이 바뀐 자리), typed = 글자를 입력하고 있는 자리(새 줄로 넣지 않는다)
        //  changedAreas = 글이 바뀐 자리
        internal static bool Merge(Bitmap before, Bitmap now, List<Rectangle> places, List<DetectedLine> oldScreen, List<DetectedLine> readScreen,
            List<DetectedLine> oldSidebar, List<DetectedLine> readSidebar, List<DetectedLine> uia, List<Rectangle> typed,
            out List<DetectedLine> screen, out List<DetectedLine> sidebar, out List<Rectangle> changedAreas)
        {
            screen = oldScreen;
            sidebar = oldSidebar;
            var none = new List<DetectedLine>();
            List<DetectedLine> was = oldScreen ?? none, read = readScreen ?? none;
            List<DetectedLine> wasSide = oldSidebar ?? none;

            var readSet = new HashSet<DetectedLine>(read);
            var wasSet = new HashSet<DetectedLine>(was);
            var sideSet = new HashSet<DetectedLine>(readSidebar ?? none);
            List<DetectedLine> gone = was.Where(l => !readSet.Contains(l)).ToList();
            List<DetectedLine> goneSide = wasSide.Where(l => !sideSet.Contains(l)).ToList();
            List<DetectedLine> fresh = read.Where(l => !wasSet.Contains(l) &&
                (typed == null || !typed.Any(t => t.Contains(l.Area.Left + l.Area.Width / 2, l.Area.Top + l.Area.Height / 2)))).ToList();
            List<DetectedLine> readNow = fresh.ToList();

            // 예전 줄: 화면 읽기의 줄 + 옆칸 읽기에만 있던 줄
            var olds = new List<DetectedLine>(gone);
            foreach (DetectedLine s in goneSide)
                if (s.Confidence >= 52 && !was.Any(l => TextFilters.SharesTextArea(l.Area, s.Area))) olds.Add(s);

            var take = new List<DetectedLine>();           // 새로 넣을 줄
            var areas = new List<Rectangle>();
            var usedOld = new bool[olds.Count];
            var usedFresh = new bool[fresh.Count];
            for (int seed = 0; seed < olds.Count + fresh.Count; seed++)
            {
                bool seedOld = seed < olds.Count;
                if (seedOld ? usedOld[seed] : usedFresh[seed - olds.Count]) continue;
                // 자리가 겹치는 예전 줄과 새 줄을 한 묶음으로
                var o = new List<DetectedLine>();
                var f = new List<DetectedLine>();
                if (seedOld) { usedOld[seed] = true; o.Add(olds[seed]); }
                else { usedFresh[seed - olds.Count] = true; f.Add(fresh[seed - olds.Count]); }
                bool grew = true;
                while (grew)
                {
                    grew = false;
                    for (int i = 0; i < fresh.Count; i++)
                        if (!usedFresh[i] && o.Any(l => SameSpot(l.Area, fresh[i].Area))) { usedFresh[i] = true; f.Add(fresh[i]); grew = true; }
                    for (int i = 0; i < olds.Count; i++)
                        if (!usedOld[i] && f.Any(l => SameSpot(l.Area, olds[i].Area))) { usedOld[i] = true; o.Add(olds[i]); grew = true; }
                }

                if (!GroupChanged(before, now, places, o, f, uia)) continue;
                foreach (DetectedLine l in o) areas.Add(l.Area);
                foreach (DetectedLine l in f) { areas.Add(l.Area); take.Add(l); }
            }
            changedAreas = areas;
            bool textChanged = areas.Count > 0;
            areas.AddRange(UiaTextGone(before, now, places, uia, was.Concat(wasSide).ToList(), readNow));
            if (!textChanged) return areas.Count > 0;

            var goneSet = new HashSet<DetectedLine>(gone);
            screen = was.Where(l => !goneSet.Contains(l) || !areas.Contains(l.Area)).ToList();
            screen.AddRange(take);
            sidebar = oldSidebar == null ? null
                : wasSide.Where(l => sideSet.Contains(l) || !areas.Any(a => TextFilters.SharesTextArea(a, l.Area))).ToList();
            return true;
        }

        // 화면 요소 글(UIA)로만 알던 글이 화면에서 없어졌거나 바뀐 자리 (PP-OCR 은 단추·메뉴 글을 읽지 않고 UIA 글을 쓰므로 예전 줄에 없다)
        private static List<Rectangle> UiaTextGone(Bitmap before, Bitmap now, List<Rectangle> places, List<DetectedLine> uia,
            List<DetectedLine> ocr, List<DetectedLine> readNow)
        {
            var gone = new List<Rectangle>();
            if (uia == null) return gone;
            foreach (DetectedLine u in uia)
            {
                List<Rectangle> inside = places.Where(p => TextFilters.SharesTextArea(u.Area, p)).ToList();
                if (inside.Count == 0 || !HasWords(u.Text) || ocr.Any(l => SameSpot(l.Area, u.Area)) ||
                    readNow.Any(l => SameSpot(l.Area, u.Area) && SameText(u.Text, l.Text))) continue;
                if (InkOverlap(before, now, inside) < 0.6) gone.Add(u.Area);
            }
            return gone;
        }

        // 한 자리의 예전 줄(o)과 새로 읽은 줄(f)을 견준다. 글이 정말 바뀌었으면 true
        private static bool GroupChanged(Bitmap before, Bitmap now, List<Rectangle> places, List<DetectedLine> o, List<DetectedLine> f, List<DetectedLine> uia)
        {
            // 글자 모양이 바뀐 자리가 아니면(바뀐 줄 둘레라서 함께 다시 읽힌 줄) 글도 그대로다
            Rectangle spot = Union(o.Concat(f).ToList());
            List<Rectangle> inside = places.Where(p => p.IntersectsWith(spot)).ToList();
            if (inside.Count == 0) return false;
            if (f.Count == 0)
            {
                // 예전 글이 이번에는 읽히지 않았다: 바뀐 자리의 글자가 정말 없어졌거나 다른 것으로 바뀌었을 때만 지운다
                return o.Any(l => HasWords(l.Text)) && InkOverlap(before, now, inside) < 0.6;
            }
            if (o.Count == 0)
            {
                // 전에 글이 없던(또는 못 읽던) 자리에서 글이 읽혔다
                f.RemoveAll(l => l.Confidence < 60 || !HasWords(l.Text) || !inside.Any(p => p.IntersectsWith(l.Area)) ||
                    (uia != null && uia.Any(u => SameSpot(l.Area, u.Area) && SameText(u.Text, l.Text))));
                return f.Count > 0;
            }
            string known = Join(o), fresh = Join(f);
            if (!HasWords(known) && !HasWords(fresh)) return false;       // 시계·숫자처럼 번역하지 않는 글
            // 글자가 늘거나 줄면 줄 끝도 움직인다("Queue" → "Queued"). 잘못 읽은 글자는 끝을 움직이지 않는다
            Rectangle a = Union(o), b = Union(f);
            //  글 옆에서 돌아가는 표시는 기호나 떨어진 글자로 읽힌다("Loading (¢"). 늘어난 끝이 글자뿐일 때만 글이 바뀐 것으로 본다
            string more = known.Length > fresh.Length ? known : fresh;
            bool longer = known.Length != fresh.Length && more.Skip(Math.Min(known.Length, fresh.Length)).All(char.IsLetter) && Math.Sign(known.Length - fresh.Length) == Math.Sign(a.Width - b.Width) &&
                Math.Abs(a.Left - b.Left) <= 2 && Math.Abs(a.Right - b.Right) >= Math.Max(3, Math.Max(a.Height, b.Height) / 4);
            return longer || !SameText(known, fresh) || !SamePlace(a, b);
        }
    }
}
