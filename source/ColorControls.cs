using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace Lumi
{
    internal static class ColorControls
    {
        private const int MaxButtonCandidates = 12;

        // Converts an image crop into a clean high-contrast light-background bitmap for Tesseract LSTM.
        // Dark themes (VS Code, Discord, terminals, etc.) are automatically inverted so light text becomes crisp dark ink.
        internal static unsafe Bitmap PreprocessForOcr(Bitmap image, Rectangle source, Size targetSize, out bool inverted)
        {
            var sample = new Bitmap(targetSize.Width, targetSize.Height, PixelFormat.Format32bppRgb);
            try
            {
                using (Graphics g = Graphics.FromImage(sample))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    if (source.Size == targetSize && source.Location == Point.Empty && source.Size == image.Size)
                        g.DrawImageUnscaled(image, Point.Empty);
                    else
                        g.DrawImage(image, new Rectangle(Point.Empty, targetSize), source, GraphicsUnit.Pixel);
                }

                var rect = new Rectangle(Point.Empty, targetSize);
                BitmapData data = sample.LockBits(rect, ImageLockMode.ReadWrite, PixelFormat.Format32bppRgb);
                try
                {
                    int medianLum = SampleMedianLuminance(data, targetSize.Width, targetSize.Height);
                    inverted = medianLum < 120;

                    // Fast path: clean light background already matches Tesseract LSTM's native distribution.
                    if (!inverted && medianLum >= 195)
                    {
                        if ((long)targetSize.Width * targetSize.Height <= 1500000) WhitenLightTints(data, targetSize);
                        return sample;
                    }

                    // Lift the dominant background gently towards white while preserving stroke contrast.
                    int bg = inverted ? 255 - medianLum : medianLum;
                    int lift = bg < 245 && bg > 150 ? (248 - bg) : 0;

                    for (int y = 0; y < targetSize.Height; y++)
                    {
                        uint* row = (uint*)((byte*)data.Scan0 + y * data.Stride);
                        for (int x = 0; x < targetSize.Width; x++)
                        {
                            uint rgb = row[x];
                            int r = (int)((rgb >> 16) & 255);
                            int gr = (int)((rgb >> 8) & 255);
                            int b = (int)(rgb & 255);
                            int lum = (13933 * r + 46871 * gr + 4732 * b) >> 16;
                            if (inverted) lum = 255 - lum;
                            if (lift > 0)
                            {
                                // Soft contrast curve: push near-background pixels to white, deepen dark strokes.
                                if (lum >= bg - 14) lum = Math.Min(255, lum + lift);
                                else if (lum < 150) lum = Math.Max(0, lum - 14);
                            }
                            uint v = (uint)lum;
                            row[x] = (v << 16) | (v << 8) | v;
                        }
                    }
                }
                finally { sample.UnlockBits(data); }
                return sample;
            }
            catch
            {
                sample.Dispose();
                throw;
            }
        }

        // v6.0.4 바뀐 한두 줄만 오려 읽으면 글자가 적어, 흰 바탕과 연한 색 상자(알림·도움말 풍선) 사이에서 흑백이 갈려 상자가 통째로 글자로 보인다.
        //  가로로 길게(32점) 이어지고 8줄 아래에도 같은 연한 색은 바탕이므로 흰색으로 바꾼다. 옅은 회색 글자(안내 글, 꺼진 단추)는 그대로 둔다
        private static unsafe void WhitenLightTints(BitmapData data, Size size)
        {
            var tints = new List<uint>();
            for (int y = 0; y < size.Height - 8 && tints.Count < 8; y++)
            {
                uint* row = (uint*)((byte*)data.Scan0 + y * data.Stride);
                for (int x = 1, run = 1; x < size.Width && tints.Count < 8; x++)
                {
                    uint p = row[x] & 0xFFFFFF;
                    run = p == (row[x - 1] & 0xFFFFFF) ? run + 1 : 1;
                    if (run == 32 && IsLight(p) && (*(uint*)((byte*)(row + x) + data.Stride * 8) & 0xFFFFFF) == p && !tints.Contains(p)) tints.Add(p);
                }
            }
            for (int y = 0; y < size.Height; y++)
            {
                uint* row = (uint*)((byte*)data.Scan0 + y * data.Stride);
                for (int x = 0; x < size.Width; x++)
                {
                    uint p = row[x];
                    if (!IsLight(p)) continue;
                    for (int i = 0; i < tints.Count; i++)
                        if (Math.Abs((int)(p >> 16 & 255) - (int)(tints[i] >> 16 & 255)) + Math.Abs((int)(p >> 8 & 255) - (int)(tints[i] >> 8 & 255)) +
                            Math.Abs((int)(p & 255) - (int)(tints[i] & 255)) <= 24) { row[x] = 0xFFFFFF; break; }
                }
            }
        }
        private static bool IsLight(uint p) { return (p >> 16 & 255) >= 200 && (p >> 8 & 255) >= 200 && (p & 255) >= 200; }

        // 바탕 밝기(중간값). 화면 가장자리의 어두운 여백(PDF 보기 프로그램의 회색 바깥 등)에 끌려가지 않도록
        // 가로는 가운데 70%만, 9x9 점을 본다. (예전: 가장자리 포함 7x7 → 흰 쪽 + 회색 여백 화면을 '어두운 화면'으로 잘못 보고 뒤집음)
        internal static bool CenterMedianForOcr = true; // 시험용 스위치 (false = 예전 방식)

        private static unsafe int SampleMedianLuminance(BitmapData data, int width, int height)
        {
            int grid = CenterMedianForOcr ? 9 : 7;
            var samples = new int[grid * grid];
            int count = 0;
            int x0 = CenterMedianForOcr ? width * 15 / 100 : 0, x1 = CenterMedianForOcr ? width * 85 / 100 : width - 1;
            for (int gy = 0; gy < grid; gy++)
            {
                int y = Math.Min(height - 1, (height - 1) * gy / Math.Max(1, grid - 1));
                uint* row = (uint*)((byte*)data.Scan0 + y * data.Stride);
                for (int gx = 0; gx < grid; gx++)
                {
                    int x = Math.Min(width - 1, x0 + (x1 - x0) * gx / Math.Max(1, grid - 1));
                    samples[count++] = Luminance(row[x]);
                }
            }
            Array.Sort(samples, 0, count);
            return samples[count / 2];
        }

        internal static int Luminance(uint rgb)
        {
            int r = (int)((rgb >> 16) & 255);
            int g = (int)((rgb >> 8) & 255);
            int b = (int)(rgb & 255);
            return (13933 * r + 46871 * g + 4732 * b) >> 16;
        }

        internal static int Luminance(Color c)
        {
            return (13933 * c.R + 46871 * c.G + 4732 * c.B) >> 16;
        }

        // Locates solid or subtly-gradient colored CTA buttons (with rounded corner tolerance), capped to prevent slowdown.
        internal static unsafe List<Rectangle> Find(Bitmap image, Rectangle region, int maxCount = MaxButtonCandidates)
        {
            var buttons = new List<Rectangle>();
            if (region.Width < 44 || region.Height < 18) return buttons;
            BitmapData data = image.LockBits(region, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            try
            {
                for (int y = 2; y < region.Height - 2; y += 3)
                {
                    uint* row = (uint*)((byte*)data.Scan0 + y * data.Stride);
                    for (int x = 0; x < region.Width;)
                    {
                        int left = x++;
                        uint rgb = row[left] & 0xffffffu;
                        int r = (int)(rgb >> 16), g = (int)(rgb >> 8) & 255, b = (int)rgb & 255;
                        if (Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b)) < 48) continue;

                        while (x < region.Width && ColorNear(row[x] & 0xffffffu, rgb, 12)) x++;
                        int width = x - left;
                        if (width < 40 || width > 480) continue;

                        int inset = Math.Min(left + 5, x - 2);
                        int rightInset = Math.Max(inset, x - 6);
                        int top = y, bottom = y + 1;
                        while (top > 0 && y - top < 64 && ColorNear(Pixel(data, inset, top - 1), rgb, 14)) top--;
                        while (bottom < region.Height && bottom - top < 64 && ColorNear(Pixel(data, inset, bottom), rgb, 14)) bottom++;
                        int height = bottom - top;
                        if (height < 16 || height >= 64 || width < height) continue;

                        int vInset = Math.Min(4, height / 4);
                        if (!ColorNear(Pixel(data, rightInset, top + vInset), rgb, 16) ||
                            !ColorNear(Pixel(data, rightInset, bottom - 1 - vInset), rgb, 16)) continue;

                        var box = new Rectangle(region.X + left, region.Y + top, width, height);
                        int existing = buttons.FindIndex(button => button.IntersectsWith(box));
                        if (existing < 0) buttons.Add(box);
                        else if (box.Width * box.Height > buttons[existing].Width * buttons[existing].Height) buttons[existing] = box;
                    }
                }
            }
            finally { image.UnlockBits(data); }

            if (buttons.Count > maxCount)
            {
                buttons.Sort((a, b) => (b.Width * b.Height).CompareTo(a.Width * a.Height));
                buttons.RemoveRange(maxCount, buttons.Count - maxCount);
            }
            return buttons;
        }

        // Expands around a button dynamically proportional to button height so adjacent links are captured at any DPI.
        internal static Rectangle ExpandButtonStrip(Rectangle region, Rectangle button)
        {
            int padY = Math.Max(4, button.Height / 5);
            int padLeft = Math.Max(8, button.Height / 3);
            int padRight = Math.Max(148, button.Height * 6);
            return Rectangle.Intersect(region, Rectangle.FromLTRB(
                button.Left - padLeft,
                button.Top - padY,
                button.Right + padRight,
                button.Bottom + padY));
        }

        private static bool ColorNear(uint a, uint b, int tol)
        {
            if (a == b) return true;
            int dr = Math.Abs((int)((a >> 16) & 255) - (int)((b >> 16) & 255));
            if (dr > tol) return false;
            int dg = Math.Abs((int)((a >> 8) & 255) - (int)((b >> 8) & 255));
            if (dg > tol) return false;
            int db = Math.Abs((int)(a & 255) - (int)(b & 255));
            return db <= tol;
        }

        private static unsafe uint Pixel(BitmapData data, int x, int y)
        {
            return ((uint*)((byte*)data.Scan0 + y * data.Stride))[x] & 0xffffffu;
        }

        internal static unsafe Bitmap TextMask(Bitmap image, Rectangle strip, Rectangle button)
        {
            var mask = new Bitmap(strip.Width, strip.Height, PixelFormat.Format32bppRgb);
            button.Offset(-strip.Left, -strip.Top);
            var local = new Rectangle(Point.Empty, strip.Size);
            BitmapData src = image.LockBits(strip, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            try
            {
                BitmapData dst = mask.LockBits(local, ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
                try
                {
                    int sampleX = Math.Min(strip.Width - 1, Math.Max(0, button.Left + Math.Min(4, button.Width / 4)));
                    int sampleY = Math.Min(strip.Height - 1, Math.Max(0, button.Top + Math.Min(4, button.Height / 4)));
                    int fill = Luminance(Pixel(src, sampleX, sampleY));
                    int ambX = button.Right + 2 < strip.Width ? button.Right + 2 : Math.Max(0, button.Left - 2);
                    int ambY = Math.Min(strip.Height - 1, Math.Max(0, button.Top));
                    int ambient = Luminance(Pixel(src, ambX, ambY));

                    int upper = button.Top + button.Height / 4;
                    int lower = button.Bottom - button.Height / 4;
                    int underlineStartY = button.Top + (button.Height * 62) / 100;
                    int minUnderlineRun = Math.Max(14, button.Height / 2);

                    uint* upperRow = (uint*)((byte*)src.Scan0 + Math.Min(strip.Height - 1, upper) * src.Stride);
                    uint* lowerRow = (uint*)((byte*)src.Scan0 + Math.Min(strip.Height - 1, lower) * src.Stride);

                    // 단추 테두리(둥근 모서리·흐린 가장자리 열)는 글자가 아니다: 테두리 안팎 3px 은 비운다
                    Rectangle rimOut = Rectangle.Inflate(button, 3, 3), rimIn = Rectangle.Inflate(button, -3, -2);
                    for (int y = 0; y < strip.Height; y++)
                    {
                        uint* srcRow = (uint*)((byte*)src.Scan0 + y * src.Stride);
                        uint* output = (uint*)((byte*)dst.Scan0 + y * dst.Stride);
                        bool inBandY = y >= upper && y <= lower;
                        for (int x = 0; x < strip.Width; x++)
                        {
                            if (rimOut.Contains(x, y) && !rimIn.Contains(x, y)) { output[x] = 0xffffffu; continue; }
                            bool inside = button.Contains(x, y);
                            int bg = inside ? fill : ambient;
                            int lum = Luminance(srcRow[x] & 0xffffffu);

                            // Soft grayscale contrast normalization preserves anti-aliased glyph strokes for Tesseract LSTM.
                            int gray;
                            if (!inside && inBandY && x >= button.Right)
                            {
                                uint highlight = upperRow[x] & 0xffffffu;
                                int selected = Luminance(highlight);
                                if (selected > ambient + 42 && ColorNear(lowerRow[x] & 0xffffffu, highlight, 8))
                                {
                                    int diff = selected - lum;
                                    gray = diff <= 8 ? 255 : Math.Max(0, 255 - diff * 5);
                                    uint hv = (uint)gray;
                                    output[x] = (hv << 16) | (hv << 8) | hv;
                                    continue;
                                }
                            }

                            if (bg < 145)
                            {
                                int threshold = inside ? 16 : 22;
                                int diff = lum - bg;
                                gray = diff <= threshold ? 255 : Math.Max(0, 255 - (diff - threshold) * 4);
                            }
                            else
                            {
                                int threshold = 24;
                                int diff = bg - lum;
                                gray = diff <= threshold ? 255 : Math.Max(0, 255 - (diff - threshold) * 4);
                            }
                            uint gv = (uint)gray;
                            output[x] = (gv << 16) | (gv << 8) | gv;
                        }
                    }

                    // Remove thin horizontal underlines in the lower zone of link text without eroding thick glyph bars.
                    for (int y = Math.Max(1, underlineStartY); y < strip.Height - 1; y++)
                    {
                        uint* row = (uint*)((byte*)dst.Scan0 + y * dst.Stride);
                        int run = 0;
                        for (int x = 0; x <= strip.Width; x++)
                        {
                            bool isInk = x < strip.Width && !button.Contains(x, y) && (row[x] & 255u) < 200u;
                            if (isInk) run++;
                            else
                            {
                                if (run >= minUnderlineRun)
                                {
                                    int start = x - run;
                                    uint* above2 = y >= 2 ? (uint*)((byte*)dst.Scan0 + (y - 2) * dst.Stride) : null;
                                    uint* below2 = y + 2 < strip.Height ? (uint*)((byte*)dst.Scan0 + (y + 2) * dst.Stride) : null;
                                    int thickCount = 0;
                                    for (int i = start; i < x; i++)
                                    {
                                        if (above2 != null && (above2[i] & 255u) < 180u && below2 != null && (below2[i] & 255u) < 180u)
                                            thickCount++;
                                    }
                                    if (thickCount * 3 < run)
                                    {
                                        for (int i = start; i < x; i++) row[i] = 0xffffffu;
                                    }
                                }
                                run = 0;
                            }
                        }
                    }
                }
                finally { mask.UnlockBits(dst); }
            }
            catch { mask.Dispose(); throw; }
            finally { image.UnlockBits(src); }
            return mask;
        }
    }
}
