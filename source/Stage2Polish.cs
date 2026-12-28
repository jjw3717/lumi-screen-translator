using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Lumi
{
    // 2단계 정밀 보정이 쓰는 화면 그림 사본(픽셀 배열).
    // 글 모양을 맞출 때 한 번 만들고, 자리 잡기 단계까지 글 모양(TextStyle)에 달려서 간다.
    internal sealed class PageBackdrop
    {
        internal readonly int Width;
        internal readonly int Height;
        internal readonly int[] Px;   // 0x??RRGGBB, 위에서 아래로

        private PageBackdrop(int width, int height, int[] px)
        {
            Width = width;
            Height = height;
            Px = px;
        }

        internal static PageBackdrop FromLocked(BitmapData data, int width, int height)
        {
            if (data == null || width <= 0 || height <= 0) return null;
            var px = new int[width * height];
            if (data.Stride == width * 4)
            {
                Marshal.Copy(data.Scan0, px, 0, width * height);
            }
            else
            {
                for (int y = 0; y < height; y++)
                    Marshal.Copy(new IntPtr(data.Scan0.ToInt64() + (long)y * data.Stride), px, y * width, width);
            }
            return new PageBackdrop(width, height, px);
        }

        internal Rectangle Clip(Rectangle r)
        {
            return Rectangle.Intersect(new Rectangle(0, 0, Width, Height), r);
        }
    }

    // 2단계 정밀 보정: 번역 글이 원본 글·둘레 글과 자연스럽게 보이도록 더 꼼꼼히 재고 다듬는다.
    // 1단계(빠른 표시)는 이 파일의 어떤 것도 쓰지 않는다.
    internal static class Stage2Polish
    {
        internal static int Dist(int px, int r, int g, int b)
        {
            int dr = ((px >> 16) & 255) - r;
            int dg = ((px >> 8) & 255) - g;
            int db = (px & 255) - b;
            return (dr < 0 ? -dr : dr) + (dg < 0 ? -dg : dg) + (db < 0 ? -db : db);
        }

        // ── 1) 글 앞에 붙은 작은 그림(국기·아이콘·체크 상자) 찾기 ──────────────────────────
        // 글자 읽기 상자가 그림까지 함께 잡으면 그림 색이 글자색으로, 그림 높이가 글자 크기로 잘못 재진다.
        // 그림이 분명할 때만(네모난 그림, 글과 색이 전혀 다른 덩어리, 글보다 위아래로 큰 덩어리) 글 자리에서 떼어 낸다.
        internal static bool FindLeadingIcon(PageBackdrop bd, Rectangle area, Color bg, string sourceText,
            out Rectangle textArea, out int iconRight, out bool misreadToken)
        {
            textArea = area;
            iconRight = -1;
            misreadToken = false;
            if (bd == null) return false;
            Rectangle r = bd.Clip(area);
            int w = r.Width, h = r.Height;
            if (w < 28 || h < 8 || h > 72) return false;
            int bgR = bg.R, bgG = bg.G, bgB = bg.B;
            const int inkThr = 60;
            const int faintThr = 24;

            var col = new int[w];
            int top = h, bot = -1;
            for (int y = 0; y < h; y++)
            {
                int row = (r.Top + y) * bd.Width + r.Left;
                for (int x = 0; x < w; x++)
                {
                    if (Dist(bd.Px[row + x], bgR, bgG, bgB) >= inkThr)
                    {
                        col[x]++;
                        if (y < top) top = y;
                        if (y > bot) bot = y;
                    }
                }
            }
            if (bot < top) return false;
            int inkH = bot - top + 1;
            if (inkH < 8) return false;

            int x0 = 0;
            while (x0 < w && col[x0] == 0) x0++;
            if (x0 >= w) return false;
            int gapMin = Math.Max(2, (int)Math.Round(inkH * 0.12));
            int x1 = x0, gap = 0, xi;
            for (xi = x0; xi < w; xi++)
            {
                if (col[xi] > 0) { x1 = xi; gap = 0; }
                else if (++gap >= gapMin) break;
            }
            if (xi >= w) return false;                      // 통째로 한 덩어리: 뒤에 글이 없다
            int next = xi + 1;
            while (next < w && col[next] == 0) next++;
            if (next >= w) return false;
            int last = w - 1;
            while (last > next && col[last] == 0) last--;
            int segW = x1 - x0 + 1;
            int restW = last - next + 1;
            if (restW < Math.Max(10, inkH)) return false;   // 뒤에 글다운 폭이 있어야 한다
            if (segW < 8 || segW * 10 < inkH * 6 || segW * 10 > inkH * 24) return false;

            // 앞 덩어리와 나머지(글)의 위아래 범위·색·채움
            int sTop = h, sBot = -1, sInk = 0;
            long sR = 0, sG = 0, sB = 0;
            int tTop = h, tBot = -1, tInk = 0;
            long tR = 0, tG = 0, tB = 0;
            for (int y = top; y <= bot; y++)
            {
                int row = (r.Top + y) * bd.Width + r.Left;
                for (int x = x0; x <= last; x++)
                {
                    if (x > x1 && x < next) continue;
                    int px = bd.Px[row + x];
                    if (Dist(px, bgR, bgG, bgB) < inkThr) continue;
                    if (x <= x1)
                    {
                        if (y < sTop) sTop = y;
                        if (y > sBot) sBot = y;
                        sInk++;
                        sR += (px >> 16) & 255; sG += (px >> 8) & 255; sB += px & 255;
                    }
                    else
                    {
                        if (y < tTop) tTop = y;
                        if (y > tBot) tBot = y;
                        tInk++;
                        tR += (px >> 16) & 255; tG += (px >> 8) & 255; tB += px & 255;
                    }
                }
            }
            if (sInk < 12 || tInk < 12) return false;
            int sH = sBot - sTop + 1;
            int tH = tBot - tTop + 1;
            if (sH < 8) return false;
            double fill = (double)sInk / (segW * sH);

            // (가) 네모난 그림: 네 변이 모두 거의 이어져 있다(연한 테두리도 센다)
            int eTop = 0, eBot = 0, eLeft = 0, eRight = 0;
            for (int x = x0; x <= x1; x++)
            {
                if (Dist(bd.Px[(r.Top + sTop) * bd.Width + r.Left + x], bgR, bgG, bgB) >= faintThr) eTop++;
                if (Dist(bd.Px[(r.Top + sBot) * bd.Width + r.Left + x], bgR, bgG, bgB) >= faintThr) eBot++;
            }
            for (int y = sTop; y <= sBot; y++)
            {
                int row = (r.Top + y) * bd.Width + r.Left;
                if (Dist(bd.Px[row + x0], bgR, bgG, bgB) >= faintThr) eLeft++;
                if (Dist(bd.Px[row + x1], bgR, bgG, bgB) >= faintThr) eRight++;
            }
            int eSideMax = Math.Max(eLeft, eRight), eSideMin = Math.Min(eLeft, eRight);
            bool rectLike = segW * 10 >= sH * 9 && segW * 10 <= sH * 20 &&
                eTop * 100 >= segW * 82 && eBot * 100 >= segW * 82 &&
                eSideMax * 100 >= sH * 82 && eSideMin * 100 >= sH * 55 &&
                (eSideMin * 100 >= sH * 82 || fill >= 0.5);

            // (나) 글과 색이 전혀 다른 꽉 찬 덩어리(색 아이콘)
            int smR = (int)(sR / sInk), smG = (int)(sG / sInk), smB = (int)(sB / sInk);
            int tmR = (int)(tR / tInk), tmG = (int)(tG / tInk), tmB = (int)(tB / tInk);
            int colorGap = Math.Abs(smR - tmR) + Math.Abs(smG - tmG) + Math.Abs(smB - tmB);
            int sChroma = Math.Max(smR, Math.Max(smG, smB)) - Math.Min(smR, Math.Min(smG, smB));
            bool blobLike = fill >= 0.5 && colorGap >= 110 && sChroma >= 50;
            // 색 글자를 그림으로 잘못 보지 않는다("Build faster apps" 의 첫 낱말만 파란 제목)
            if (blobLike && !rectLike)
            {
                // ㄱ) 바로 뒤 잉크가 앞 덩어리와 같은 색이면 같은 낱말의 첫 글자다
                long nR = 0, nG = 0, nB = 0; int nInk = 0;
                int nEnd = Math.Min(last, next + Math.Max(4, sH / 2));
                for (int y = top; y <= bot; y++)
                {
                    int row = (r.Top + y) * bd.Width + r.Left;
                    for (int x = next; x <= nEnd; x++)
                    {
                        int px = bd.Px[row + x];
                        if (Dist(px, bgR, bgG, bgB) < inkThr) continue;
                        nInk++; nR += (px >> 16) & 255; nG += (px >> 8) & 255; nB += px & 255;
                    }
                }
                if (nInk >= 6 && Math.Abs(smR - (int)(nR / nInk)) + Math.Abs(smG - (int)(nG / nInk)) + Math.Abs(smB - (int)(nB / nInk)) < 90) return false;
                // ㄴ) 글의 위아래 범위 안에 있고, 속에 거의 빈 세로 칸(글자 사이)이 있으면 낱말 하나다
                if (sTop >= tTop - 1 && sBot <= tBot + 1)
                {
                    int thin = Math.Max(1, sH * 12 / 100), edge = Math.Max(2, segW * 15 / 100);
                    for (int x = x0 + edge; x <= x1 - edge; x++) if (col[x] <= thin) return false;
                }
            }

            // (다) 글보다 위아래로 뚜렷이 큰 꽉 찬 덩어리(글에 아래로 내려가는 글자가 없을 때만)
            bool tallLike = false;
            if (!HasDescender(sourceText) && fill >= 0.5)
                tallLike = sBot >= tBot + Math.Max(2, tH / 6) && sTop <= tTop && sH * 10 >= tH * 13;

            // (라) 아이콘을 글자로 잘못 읽은 것: 원문 첫 토막이 한두 글자뿐이고,
            //      앞 덩어리의 색이 뒤 글과 뚜렷이 다르거나(색 차이 70 이상 — 실제 글은 48 이하, 색 아이콘은 84 였다)
            //      첫 토막이 'Q' 한 글자다(돋보기 아이콘을 Q 로 읽은 것 — 색으로는 가려낼 수 없다).
            //      어느 쪽이든 앞 덩어리는 원본 그대로 두고 뒤 글만 옮겨 그리므로, 진짜 글자였더라도 그 글자가 그대로 보인다.
            if (!rectLike && !blobLike && !tallLike)
            {
                int tokLen = LeadingTokenLength(sourceText);
                if (tokLen == 0 || segW * 10 > sH * 18) return false;
                bool magnifier = tokLen == 1 && sourceText.TrimStart()[0] == 'Q';
                // 앞 덩어리와 뒤 글 사이가 낱말 사이 빈칸보다 훨씬 넓으면(글 높이의 절반 이상) 글자가 아니라 그림이다
                // (탭 제목 앞의 사이트 그림을 'W 처럼 읽은 것 — 색으로는 가려낼 수 없다).
                bool wideGap = next - x1 - 1 >= Math.Max(6, (tH + 1) / 2);
                if (colorGap < 70 && !magnifier && !wideGap) return false;
                // "✓ 50 GB storage": 표시는 읽히지 않고 첫 토막이 진짜 글일 수 있다. 표시 뒤에 보이는 낱말 수가 원문의 낱말 수만큼이면 떼지 않는다
                misreadToken = WordsSeen(col, next, last, tH) < sourceText.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).Length;
            }
            textArea = Rectangle.FromLTRB(r.Left + next - 1, r.Top, r.Right, r.Bottom);
            iconRight = r.Left + x1;
            return true;
        }

        // 낱말 사이 빈칸(글 높이의 4분의 1 이상)으로 나뉜 잉크 덩어리의 수
        private static int WordsSeen(int[] col, int from, int to, int textH)
        {
            int words = 1, blank = 0, wordGap = Math.Max(3, (textH + 2) / 4);
            for (int x = from; x <= to; x++)
            {
                if (col[x] == 0) { blank++; continue; }
                if (blank >= wordGap) words++;
                blank = 0;
            }
            return words;
        }

        // 원문이 '한두 글자 + 빈칸 + 나머지'로 시작하면 그 첫 토막의 길이, 아니면 0
        internal static int LeadingTokenLength(string s)
        {
            if (string.IsNullOrEmpty(s)) return 0;
            int start = 0;
            while (start < s.Length && s[start] <= ' ') start++;
            int sp = s.IndexOf(' ', start);
            int len = sp - start;
            if (len < 1 || len > 2) return 0;
            for (int i = sp + 1; i < s.Length; i++) if (s[i] > ' ') return len;
            return 0;
        }

        // 글 앞의 첫 토막(아이콘을 잘못 읽은 글자)을 떼어 낸다. 번역 글은 원문과 같은 토막으로 시작할 때만 뗀다.
        internal static string DropLeadingToken(string sourceText, string text)
        {
            int len = LeadingTokenLength(sourceText);
            if (len == 0 || string.IsNullOrEmpty(text)) return text;
            string src = sourceText.TrimStart();
            string token = src.Substring(0, len);
            string t = text.TrimStart();
            if (t.Length > len + 1 && t[len] == ' ' && string.CompareOrdinal(t, 0, token, 0, len) == 0)
                return t.Substring(len + 1).TrimStart();
            return text;
        }

        // ── 글머리 기호(• ■ ▶ 같은 것) ──────────────────────────────────────────────────
        // 글자 읽기가 목록의 글머리 기호까지 글자로 읽으면 번역 글 앞에 기호가 붙는다. 그런데 읽기 상자는 글에서 시작하므로
        // 원본 기호는 가려지지 않고 그대로 남아, 기호가 두 번 보인다. 원본 기호가 상자 왼쪽에 보일 때만 번역 글의 기호를 뗀다.
        internal static bool IsBulletChar(char c)
        {
            return c == '\u2022' || c == '\u2023' || c == '\u2043' || c == '\u2219' || c == '\u00B7' || c == '\u30FB' ||
                   (c >= '\u25A0' && c <= '\u25FF');
        }

        // 글이 '글머리 기호 + 빈칸 + 나머지'로 시작하는가
        internal static bool StartsWithBullet(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            int i = 0;
            while (i < s.Length && s[i] <= ' ') i++;
            if (i + 2 >= s.Length || !IsBulletChar(s[i]) || s[i + 1] != ' ') return false;
            for (int k = i + 2; k < s.Length; k++) if (s[k] > ' ') return true;
            return false;
        }

        internal static string DropBullet(string s)
        {
            if (!StartsWithBullet(s)) return s;
            int i = 0;
            while (i < s.Length && s[i] <= ' ') i++;
            return s.Substring(i + 2).TrimStart();
        }

        // 아이콘 글꼴의 글자(사용자 정의 영역 U+E000~U+F8FF)는 한글 글꼴로 그릴 수 없어 빈칸으로 보인다 → 번역 글에서 뺀다.
        internal static string DropIconChars(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            int first = -1;
            for (int i = 0; i < s.Length; i++)
                if (s[i] >= '\uE000' && s[i] <= '\uF8FF') { first = i; break; }
            if (first < 0) return s;
            var sb = new System.Text.StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c >= '\uE000' && c <= '\uF8FF') continue;
                if (c == ' ' && sb.Length > 0 && sb[sb.Length - 1] == ' ') continue;   // 빠진 자리의 겹친 빈칸
                sb.Append(c);
            }
            string t = sb.ToString().Trim();
            return t.Length == 0 ? s : t;
        }

        // 읽기 상자 바로 왼쪽(첫 줄 높이)에 작고 외딴 덩어리가 있는가 = 원본 글머리 기호가 가려지지 않고 보인다
        internal static bool HasBulletLeftOf(PageBackdrop bd, Rectangle area, Rectangle ink, Color bg, int lineCount)
        {
            if (bd == null || ink.IsEmpty) return false;
            int lineH = Math.Max(6, ink.Height / Math.Max(1, lineCount));
            int y0 = Math.Max(0, ink.Top), y1 = Math.Min(bd.Height, ink.Top + lineH);
            int xEnd = Math.Min(Math.Min(area.Left, ink.Left), bd.Width);
            int xStart = Math.Max(0, xEnd - Math.Max(24, lineH * 2));
            int n = xEnd - xStart;
            if (y1 - y0 < 6 || n < 6) return false;
            int bgR = bg.R, bgG = bg.G, bgB = bg.B;
            var col = new int[n];
            for (int y = y0; y < y1; y++)
            {
                int row = y * bd.Width + xStart;
                for (int x = 0; x < n; x++)
                    if (Dist(bd.Px[row + x], bgR, bgG, bgB) >= 60) col[x]++;
            }
            // 상자에서 왼쪽으로 가며 만나는 첫 덩어리
            int right = n - 1;
            while (right >= 0 && col[right] == 0) right--;
            if (right < 0) return false;
            int left = right, gap = 0;
            for (int x = right; x >= 0; x--)
            {
                if (col[x] > 0) { left = x; gap = 0; }
                else if (++gap >= 2) break;
            }
            int maxSide = Math.Max(6, lineH * 8 / 10);
            int blobW = right - left + 1;
            if (blobW < 2 || blobW > maxSide) return false;
            // 글과 사이가 벌어져 있고(빈칸), 덩어리 왼쪽도 비어 있어야 한다(앞 낱말의 끝 글자가 아니다)
            if ((xEnd - 1 - (xStart + right)) + (ink.Left - xEnd) < 2) return false;
            int emptyLeft = 0;
            for (int k = left - 1; k >= 0 && col[k] == 0; k--) emptyLeft++;
            bool hitInk = left - 1 - emptyLeft >= 0;
            if (hitInk ? emptyLeft < Math.Max(4, lineH / 2) : (emptyLeft < 2 && xStart > 0)) return false;
            int bTop = int.MaxValue, bBot = -1, bInk = 0;
            for (int y = y0; y < y1; y++)
            {
                int row = y * bd.Width + xStart;
                for (int x = left; x <= right; x++)
                {
                    if (Dist(bd.Px[row + x], bgR, bgG, bgB) < 60) continue;
                    if (y < bTop) bTop = y;
                    if (y > bBot) bBot = y;
                    bInk++;
                }
            }
            int blobH = bBot - bTop + 1;
            return bInk >= 4 && blobH >= 2 && blobH <= maxSide;
        }

        private static bool HasDescender(string s)
        {
            if (string.IsNullOrEmpty(s)) return true;   // 모르면 있다고 본다(조심하는 쪽)
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == 'g' || c == 'j' || c == 'p' || c == 'q' || c == 'y' || c == 'Q' || c == 'J' ||
                    c == '(' || c == ')' || c == '[' || c == ']' || c == '{' || c == '}' || c == '|' ||
                    c == ',' || c == ';' || c == '_' || c == '@' || c == '$' || c == '/' || c > 0x7F)
                    return true;
            }
            return false;
        }

        // ── 2) 글자 줄기 굵기 재기 ────────────────────────────────────────────────
        // 가로줄마다 잉크가 이어진 토막의 '진하기 합'(= 줄기 폭, 소수점 픽셀)을 모아 가운데값을 낸다.
        // 흐린 테두리 픽셀까지 진하기로 더하므로 글자가 반 픽셀 어긋나 찍혀도 값이 흔들리지 않는다.
        internal static float MeasureStem(PageBackdrop bd, Rectangle ink, Color bg, Color fg, int lineHeight = 0)
        {
            if (bd == null) return 0f;
            Rectangle r = bd.Clip(ink);
            if (r.Width < 6 || r.Height < 6) return 0f;
            int dR = fg.R - bg.R, dG = fg.G - bg.G, dB = fg.B - bg.B;
            int norm = dR * dR + dG * dG + dB * dB;
            if (norm < 3 * 34 * 34) return 0f;              // 글자와 배경이 너무 비슷하면 재지 않는다
            int bgR = bg.R, bgG = bg.G, bgB = bg.B;
            float inv = 1f / norm;
            // 여러 줄 글은 잉크 높이가 줄 수만큼 크므로 한 줄 높이(lineHeight)를 기준으로 삼는다
            int maxLen = Math.Max(4, (int)((lineHeight > 0 ? lineHeight : r.Height) * 0.42f));
            var hist = new int[maxLen * 8 + 10];
            int total = 0;
            for (int y = r.Top; y < r.Bottom; y++)
            {
                int row = y * bd.Width;
                float mass = 0f;
                int len = 0;
                for (int x = r.Left; x <= r.Right; x++)
                {
                    float c = 0f;
                    if (x < r.Right)
                    {
                        int px = bd.Px[row + x];
                        c = ((((px >> 16) & 255) - bgR) * dR + (((px >> 8) & 255) - bgG) * dG + ((px & 255) - bgB) * dB) * inv;
                        if (c > 1f) c = 1f;
                    }
                    if (c >= 0.14f)
                    {
                        mass += c;
                        len++;
                    }
                    else if (len > 0)
                    {
                        if (len <= maxLen && mass >= 0.45f)
                        {
                            int bin = (int)(mass * 8f);
                            if (bin >= hist.Length) bin = hist.Length - 1;
                            hist[bin]++;
                            total++;
                        }
                        mass = 0f;
                        len = 0;
                    }
                }
            }
            if (total < 14) return 0f;
            int half = (total + 1) / 2, acc = 0;
            for (int i = 0; i < hist.Length; i++)
            {
                acc += hist[i];
                if (acc >= half) return (i + 0.5f) / 8f;
            }
            return 0f;
        }

        // 줄기 굵기 실측값으로 굵게/보통을 다시 정한다(한 줄짜리 글만).
        //  · 줄기 ÷ 글자 크기가 보통 글의 기대값(작은 글은 줄기가 1픽셀 밑으로 못 내려가므로 크기에 따라 달라짐)보다
        //    뚜렷이 작으면 보통, 뚜렷이 크면 굵게.
        //  · 그 사이 애매한 값은 같은 화면·비슷한 크기의 '분명한 보통 글'과 견준다. 그래도 애매하면 먼저 잰 값을 그대로 둔다.
        internal static void RefineWeights(List<TextPatch> styled)
        {
            int n = styled != null ? styled.Count : 0;
            if (n == 0) return;
            var ratio = new float[n];
            var rel = new float[n];
            var regular = new List<int>();
            for (int i = 0; i < n; i++)
            {
                TextStyle st = styled[i].Style;
                if (st == null || st.StemPx <= 0f || st.FontSizePx < 8f) continue;
                ratio[i] = st.StemPx / st.FontSizePx;
                float expected = Math.Max(1.22f / st.FontSizePx, 0.10f);
                rel[i] = ratio[i] / expected;
                if (rel[i] <= 1.12f) regular.Add(i);
            }

            // 본문 크기: 보통 굵기 글 가운데 (줄 수 × 폭)이 가장 많이 쌓인 크기
            float bodyPx = 0f;
            {
                var sizeWeight = new Dictionary<int, long>();
                long bestWeight = 0;
                for (int k = 0; k < regular.Count; k++)
                {
                    TextPatch rp = styled[regular[k]];
                    int key = (int)Math.Round(rp.Style.FontSizePx * 2f);
                    long sw;
                    sizeWeight.TryGetValue(key, out sw);
                    sw += (long)Math.Max(1, rp.LineCount) * Math.Max(1, rp.Area.Width);
                    sizeWeight[key] = sw;
                    if (sw > bestWeight) { bestWeight = sw; bodyPx = key / 2f; }
                }
            }
            // 같은 왼쪽 줄에 같은 크기·같은 색으로 놓인 글(소제목들)은 같은 굵기다.
            // 그 가운데 애매한 값끼리는 평균을 내어 함께 정한다(하나는 굵게, 하나는 보통으로 갈리지 않게).
            var relEff = (float[])rel.Clone();
            var ratioEff = (float[])ratio.Clone();
            var grouped = new bool[n];
            for (int i = 0; i < n; i++)
            {
                if (rel[i] <= 1.12f || rel[i] >= 1.36f || styled[i].LineCount > 1) continue;
                TextStyle a = styled[i].Style;
                float sumRel = 0f, sumRatio = 0f;
                int cnt = 0;
                for (int j = 0; j < n; j++)
                {
                    if (rel[j] <= 1.12f || rel[j] >= 1.36f || styled[j].LineCount > 1) continue;
                    TextStyle b = styled[j].Style;
                    if (Math.Abs(a.InkBounds.Left - b.InkBounds.Left) > 3) continue;
                    if (Math.Abs(a.FontSizePx - b.FontSizePx) > 0.6f) continue;
                    if (ColorGap(a.Foreground, b.Foreground) > 40) continue;
                    sumRel += rel[j];
                    sumRatio += ratio[j];
                    cnt++;
                }
                if (cnt < 2) continue;
                relEff[i] = sumRel / cnt;
                ratioEff[i] = sumRatio / cnt;
                grouped[i] = true;
            }

            var refs = new List<float>();
            for (int i = 0; i < n; i++)
            {
                if (rel[i] <= 0f) continue;
                TextStyle st = styled[i].Style;
                bool bold;
                if (rel[i] <= 1.12f) bold = false;
                else if (rel[i] >= 1.36f) bold = true;
                else if (styled[i].LineCount > 1)
                {
                    // 여러 줄 글의 애매한 값: 본문보다 뚜렷이 큰 글(제목)이고 같은 화면의 보통 글보다 줄기가 뚜렷이 굵을 때만 굵게.
                    // 본문 크기의 여러 줄 글은 굵은 낱말이 섞인 문단일 수 있으므로 먼저 잰 값을 그대로 둔다.
                    if (bodyPx > 0f && st.FontSizePx >= bodyPx * 1.15f)
                    {
                        refs.Clear();
                        for (int k = 0; k < regular.Count; k++)
                            if (styled[regular[k]].Style.FontSizePx >= 12f) refs.Add(rel[regular[k]]);
                        if (refs.Count >= 3)
                        {
                            refs.Sort();
                            bold = rel[i] / refs[refs.Count / 2] >= 1.22f;
                        }
                        else bold = rel[i] >= 1.24f;
                    }
                    else bold = st.IsBold;
                }
                else
                {
                    refs.Clear();
                    float px = st.FontSizePx;
                    for (int k = 0; k < regular.Count; k++)
                    {
                        float other = styled[regular[k]].Style.FontSizePx;
                        if (other >= px * 0.75f && other <= px * 1.25f) refs.Add(ratio[regular[k]]);
                    }
                    if (refs.Count >= 3)
                    {
                        refs.Sort();
                        float against = ratioEff[i] / refs[refs.Count / 2];
                        // 작은 글(14px 미만)은 줄기가 1픽셀 남짓이라 거칠게 재진다 → 보통 굵기로 처음 잰 글은 값이 뚜렷할 때만 굵게 바꾼다
                        bool weakSmall = px < 14f && relEff[i] < 1.20f && !st.IsBold;
                        if (against >= 1.22f && !weakSmall) bold = true;
                        else if (against <= 1.10f || weakSmall) bold = false;
                        else
                        {
                            // 그래도 애매하면 형제 글(같은 왼쪽 줄·같은 크기·같은 색의 한 줄 글)을 본다:
                            // 분명한 보통이 둘 이상이고 분명한 굵게가 없으면 보통, 그 반대면 굵게.
                            int clearRegular = 0, clearBold = 0;
                            for (int j = 0; j < n; j++)
                            {
                                if (j == i || rel[j] <= 0f || styled[j].LineCount > 1) continue;
                                TextStyle sib = styled[j].Style;
                                if (Math.Abs(st.InkBounds.Left - sib.InkBounds.Left) > 3) continue;
                                if (Math.Abs(st.FontSizePx - sib.FontSizePx) > 0.6f) continue;
                                if (ColorGap(st.Foreground, sib.Foreground) > 40) continue;
                                if (rel[j] <= 1.12f) clearRegular++;
                                else if (rel[j] >= 1.36f) clearBold++;
                            }
                            if (clearRegular >= 2 && clearBold == 0) bold = false;
                            else if (clearBold >= 2 && clearRegular == 0) bold = true;
                            else bold = grouped[i] ? relEff[i] >= 1.24f : st.IsBold;
                        }
                    }
                    else
                    {
                        bold = relEff[i] >= 1.24f;
                    }
                }
                if (bold == st.IsBold) continue;
                TextPatch old = styled[i];
                styled[i] = new TextPatch(old.Area, old.Text, old.Background, old.LineCount, old.FromUiAutomation,
                    st.WithHarmonized(st.Background, st.Foreground, st.FontSizePx, bold), old.ExpandedArea, old.SourceText);
            }
        }

        // ── 1-1) 같은 줄의 쌍둥이 글 ───────────────────────────────────────────────
        // 같은 줄에 바로 옆으로 놓였고 글자색이 같으며 잉크의 위 끝·아래 끝이 1픽셀 안으로 같은 두 한 줄 글은 같은 글꼴·같은 크기다.
        // 그런데도 잰 크기가 다르면 한쪽 원문을 잘못 읽은 것(세로줄 '|' 을 'I' 로 읽는 따위)이므로, 폭이 넓은 쪽(글자가 많아 더 믿을 만한 쪽) 크기로 맞춘다.
        internal static void AlignRowTwins(List<TextPatch> styled)
        {
            int n = styled != null ? styled.Count : 0;
            for (int i = 0; i < n; i++)
            {
                TextPatch a = styled[i];
                if (a.LineCount > 1 || a.Style == null || a.FromUiAutomation || a.Style.InkBounds.IsEmpty) continue;
                Rectangle ra = a.Style.InkBounds;
                if (ra.Height < 7) continue;
                int best = -1;
                for (int j = 0; j < n; j++)
                {
                    if (i == j) continue;
                    TextPatch b = styled[j];
                    if (b.LineCount > 1 || b.Style == null || b.FromUiAutomation || b.Style.InkBounds.IsEmpty) continue;
                    Rectangle rb = b.Style.InkBounds;
                    if (rb.Width <= ra.Width) continue;                                   // 더 넓은 쪽만 기준이 된다
                    if (Math.Abs(ra.Top - rb.Top) > 1 || Math.Abs(ra.Bottom - rb.Bottom) > 1) continue;
                    int gap = Math.Max(ra.Left, rb.Left) - Math.Min(ra.Right, rb.Right);
                    if (gap > ra.Height * 3) continue;
                    Color fa = a.Style.Foreground, fb = b.Style.Foreground;
                    if (Math.Abs(fa.R - fb.R) + Math.Abs(fa.G - fb.G) + Math.Abs(fa.B - fb.B) > 40) continue;
                    if (Math.Abs(a.Style.FontSizePx - b.Style.FontSizePx) <= 0.6f) { best = -1; break; }   // 이미 같은 크기의 이웃이 있다
                    if (best < 0 || rb.Width > styled[best].Style.InkBounds.Width) best = j;
                }
                if (best < 0) continue;
                float px = styled[best].Style.FontSizePx;
                TextStyle st = a.Style.WithFontSize(px);
                st.MeasuredSizePx = px;
                styled[i] = new TextPatch(a.Area, a.Text, a.Background, a.LineCount, a.FromUiAutomation, st, a.ExpandedArea, a.SourceText);
            }
        }

        // ── 1-2) 같은 세로줄의 한 식구 ─────────────────────────────────────────────
        // (가) 한 문단이 두 덩이로 나뉘어 읽힌 것: 한 줄 글이 여러 줄 글의 바로 위나 아래에, 그 문단의 줄 사이 빈틈만큼 떨어져
        //      같은 왼쪽 줄·같은 색으로 놓여 있으면 같은 문단이다 → 여러 줄 글의 크기를 따른다.
        // (나) 같은 왼쪽 줄(±1픽셀)·같은 색·비슷한 줄기 굵기의 한 줄 큰 글(소제목)끼리는 세로로 멀리 떨어져 있어도
        //      같은 크기다(잰 크기 차이가 12% 안쪽일 때).
        // (다) 좁은 목록에서 두세 줄로 접힌 항목: 같은 왼쪽 줄·같은 색의 한 줄 항목이 위아래에 둘 이상 있으면 그 크기를 따른다
        //      (같은 글꼴인데 여러 줄 글과 한 줄 글은 재는 방법이 달라 1픽셀 넘게 벌어질 때가 있다).
        // (라) 같은 화면의 넓은 문단과 같은 색인 한 줄 글: 위아래로 다 뻗는 글자가 있는데 잉크 높이가 그 문단의 한 줄 높이와
        //      같으면 같은 글꼴이다 → 문단의 크기를 따른다(한 줄 글은 세리프 글꼴·작은 글꼴에서 1~2픽셀 작게 재질 때가 있다).
        //      같은 왼쪽 줄의 문단을 먼저, 그다음 가까운 문단을 고른다.
        internal static void AlignParagraphKin(List<TextPatch> styled)
        {
            int n = styled != null ? styled.Count : 0;
            if (n < 2) return;

            for (int i = 0; i < n; i++)
            {
                TextPatch one = styled[i];
                if (one.LineCount > 1 || one.Style == null || one.FromUiAutomation || one.Style.InkBounds.IsEmpty) continue;
                Rectangle ro = one.Style.InkBounds;
                bool fullHeight = LetterClass(one.SourceText) == 2;
                bool sentenceLike = false;
                if (fullHeight)
                {
                    int spaces = 0;
                    string src = one.SourceText;
                    for (int k = 0; k < src.Length; k++) if (src[k] == ' ') spaces++;
                    sentenceLike = spaces >= 5;
                }
                int best = -1, bestScore = int.MaxValue;
                for (int j = 0; j < n; j++)
                {
                    TextPatch para = styled[j];
                    if (j == i || para.LineCount < 2 || para.Style == null || para.Style.InkBounds.IsEmpty) continue;
                    int pitch = para.Style.MeasuredLinePitch;
                    if (pitch < 8) continue;
                    Rectangle rp = para.Style.InkBounds;
                    if (ColorGap(one.Style.Foreground, para.Style.Foreground) > 40) continue;
                    float a = one.Style.FontSizePx, b = para.Style.FontSizePx;
                    bool sameLeft = Math.Abs(ro.Left - rp.Left) <= 2;
                    int gap;
                    if (ro.Top >= rp.Bottom) gap = ro.Top - rp.Bottom;
                    else if (rp.Top >= ro.Bottom) gap = rp.Top - ro.Bottom;
                    else gap = -1;   // 세로로 겹친다(옆 단의 문단)
                    int rank;
                    // (가) 문단 안에서 줄과 줄 사이 빈틈 = 줄 간격 − 한 줄 잉크 높이(em 의 0.72~1.0 배)
                    float em = b / 0.95f;
                    if (sameLeft && gap >= 0 && a <= b * 1.2f && b <= a * 1.2f &&
                        gap >= pitch - em - 2f && gap <= pitch - em * 0.72f + 2f)
                    {
                        rank = 0;
                    }
                    else
                    {
                        // (라) 한 문단은 아니지만 같은 글꼴인가
                        if (!fullHeight || para.Area.Width <= 360) continue;
                        if (a > b * 1.25f || b > a * 1.25f) continue;
                        // 문단 한 줄의 잉크 높이(위아래로 다 뻗은 줄) ≈ 글자 크기 ÷ 한글 보정 ÷ 1.08.
                        // 한 줄 글의 잉크 상자는 그보다 0~1픽셀 낮게 잡힌다. 2픽셀 낮으면 한 단계 작은 글꼴(16px 옆의 14px)이다.
                        float band = b / ((b < 17f ? 0.95f : (b < 24.5f ? 0.94f : 0.92f)) * 1.08f);
                        if (ro.Height < band - 1.3f || ro.Height > band + 0.6f) continue;
                        rank = sameLeft ? 1 : 2;
                        // 다른 세로줄의 문단을 따르는 것은 문장처럼 긴 줄만(짧은 이름표·경로 표시는 빗금·괄호 때문에 잉크가 높게 잡힐 수 있다)
                        if (rank == 2 && (ro.Width < 360 || !sentenceLike)) continue;
                    }
                    int score = rank * 100000 + (gap >= 0 ? Math.Min(gap, 50000) : 50000);
                    if (score < bestScore) { bestScore = score; best = j; }
                }
                if (best < 0) continue;
                float px = styled[best].Style.FontSizePx;
                if (Math.Abs(px - one.Style.FontSizePx) < 0.01f) continue;
                TextStyle st = one.Style.WithFontSize(px);
                st.MeasuredSizePx = px;
                styled[i] = new TextPatch(one.Area, one.Text, one.Background, one.LineCount, one.FromUiAutomation, st, one.ExpandedArea, one.SourceText);
            }
        }

        // 글자 종류: 2 = 위로 솟는 글자(대문자·숫자·b d f h k l t)와 아래로 내려가는 글자(g j p q y)가 모두 있다,
        //            1 = 위로 솟는 글자만 있다, 0 = 그 밖. 잉크 높이를 서로 견줄 수 있는 것은 같은 종류끼리다.
        internal static int LetterClass(string s)
        {
            if (string.IsNullOrEmpty(s)) return 0;
            bool tall = false, deep = false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || "bdfhklt".IndexOf(c) >= 0) tall = true;
                else if ("gjpqy".IndexOf(c) >= 0) deep = true;
                if (tall && deep) return 2;
            }
            return tall ? 1 : 0;
        }

        internal static void AlignColumnKin(List<TextPatch> styled)
        {
            int n = styled != null ? styled.Count : 0;
            if (n < 2) return;
            AlignParagraphKin(styled);

            var parent = new int[n];
            for (int i = 0; i < n; i++) parent[i] = i;
            for (int i = 0; i < n; i++)
            {
                TextPatch a = styled[i];
                if (a.LineCount > 1 || a.Style == null || a.FromUiAutomation || a.Style.InkBounds.IsEmpty || a.Style.FontSizePx < 17f) continue;
                for (int j = i + 1; j < n; j++)
                {
                    TextPatch b = styled[j];
                    if (b.LineCount > 1 || b.Style == null || b.FromUiAutomation || b.Style.InkBounds.IsEmpty || b.Style.FontSizePx < 17f) continue;
                    if (Math.Abs(a.Style.InkBounds.Left - b.Style.InkBounds.Left) > 1) continue;
                    if (ColorGap(a.Style.Foreground, b.Style.Foreground) > 40) continue;
                    float sa = a.Style.FontSizePx, sb = b.Style.FontSizePx;
                    if (sa > sb * 1.12f || sb > sa * 1.12f) continue;
                    if (a.Style.StemPx > 0f && b.Style.StemPx > 0f)
                    {
                        float ra = a.Style.StemPx / sa, rb = b.Style.StemPx / sb;
                        if (ra > rb * 1.25f || rb > ra * 1.25f) continue;
                    }
                    int x = i, y = j;
                    while (parent[x] != x) x = parent[x];
                    while (parent[y] != y) y = parent[y];
                    if (x != y) parent[y] = x;
                }
            }
            var groups = new Dictionary<int, List<int>>();
            for (int i = 0; i < n; i++)
            {
                int r = i;
                while (parent[r] != r) r = parent[r];
                if (r == i && parent[i] == i)
                {
                    // 혼자인 글은 아래에서 걸러진다(묶음 크기 2 이상만 다룬다)
                }
                List<int> list;
                if (!groups.TryGetValue(r, out list)) { list = new List<int>(); groups[r] = list; }
                list.Add(i);
            }
            foreach (var kv in groups)
            {
                List<int> members = kv.Value;
                if (members.Count < 2) continue;
                var sizes = new List<float>();
                for (int k = 0; k < members.Count; k++) sizes.Add(styled[members[k]].Style.FontSizePx);
                sizes.Sort();
                float px = sizes[sizes.Count / 2];
                for (int k = 0; k < members.Count; k++)
                {
                    TextPatch p = styled[members[k]];
                    if (Math.Abs(p.Style.FontSizePx - px) < 0.01f) continue;
                    TextStyle st = p.Style.WithFontSize(px);
                    st.MeasuredSizePx = px;
                    styled[members[k]] = new TextPatch(p.Area, p.Text, p.Background, p.LineCount, p.FromUiAutomation, st, p.ExpandedArea, p.SourceText);
                }
            }

            // (다) 좁은 목록에서 두세 줄로 접힌 항목
            var kin = new List<float>();
            for (int i = 0; i < n; i++)
            {
                TextPatch wrap = styled[i];
                if (wrap.LineCount < 2 || wrap.LineCount > 3 || wrap.Style == null || wrap.FromUiAutomation || wrap.Style.InkBounds.IsEmpty) continue;
                if (wrap.Area.Width > 360) continue;
                int pitch = wrap.Style.MeasuredLinePitch;
                if (pitch < 8) continue;
                Rectangle rw = wrap.Style.InkBounds;
                float b = wrap.Style.FontSizePx;
                kin.Clear();
                bool near = false;
                for (int j = 0; j < n; j++)
                {
                    TextPatch one = styled[j];
                    if (j == i || one.LineCount > 1 || one.Style == null || one.FromUiAutomation || one.Style.InkBounds.IsEmpty) continue;
                    Rectangle ro = one.Style.InkBounds;
                    if (Math.Abs(ro.Left - rw.Left) > 2) continue;
                    if (ColorGap(one.Style.Foreground, wrap.Style.Foreground) > 40) continue;
                    float a = one.Style.FontSizePx;
                    if (a > b * 1.15f || b > a * 1.15f) continue;
                    int gap;
                    if (ro.Top >= rw.Bottom) gap = ro.Top - rw.Bottom;
                    else if (rw.Top >= ro.Bottom) gap = rw.Top - ro.Bottom;
                    else continue;
                    if (gap > pitch * 8) continue;
                    if (gap <= pitch * 2.5f) near = true;
                    kin.Add(a);
                }
                if (!near || kin.Count < 2) continue;
                kin.Sort();
                float px = kin[kin.Count / 2];
                if (Math.Abs(px - b) < 0.01f) continue;
                TextStyle st = wrap.Style.WithFontSize(px);
                st.MeasuredSizePx = px;
                styled[i] = new TextPatch(wrap.Area, wrap.Text, wrap.Background, wrap.LineCount, wrap.FromUiAutomation, st, wrap.ExpandedArea, wrap.SourceText);
            }
        }

        // ── 2-0) 글이 아닌 것 ───────────────────────────────────────────────────
        // 글자 읽기가 그림을 글로 잘못 읽은 것을 가려낸다(한 줄짜리 글만). 그리지 않고 원본을 그대로 둔다.
        //  (가) 글자 수에 견줘 잉크 폭이 터무니없이 좁다: 아이콘 하나를 낱말로 읽은 것
        //       (잉크 폭 ÷ 잉크 높이 ÷ 글자 수 — 실제 글은 0.39 이상, 아이콘은 0.12 였다. 문턱 0.25)
        //  (나) 네 글자 이하인데 글 자리에서 배경색이 4.5할도 안 보인다: 사진 무늬를 글자로 읽은 것
        //       (실제 짧은 글은 0.62 이상, 사진은 0.40 이었다)
        internal static bool LooksLikeNonText(PageBackdrop bd, Rectangle area, Rectangle ink, Color bg, string sourceText)
        {
            if (bd == null || string.IsNullOrEmpty(sourceText)) return false;
            int chars = 0;
            for (int i = 0; i < sourceText.Length; i++) if (sourceText[i] > ' ') chars++;
            if (chars == 0) return false;
            if (chars >= 3 && ink.Height >= 8 && ink.Width > 0 && ink.Width * 4 < ink.Height * chars) return true;
            if (chars <= 4)
            {
                Rectangle r = bd.Clip(area);
                if (r.Width < 12 || r.Height < 12) return false;
                int bgR = bg.R, bgG = bg.G, bgB = bg.B, seen = 0, calm = 0;
                for (int y = r.Top; y < r.Bottom; y++)
                {
                    int row = y * bd.Width;
                    for (int x = r.Left; x < r.Right; x++)
                    {
                        seen++;
                        if (Dist(bd.Px[row + x], bgR, bgG, bgB) <= 60) calm++;
                    }
                }
                if (calm * 100 < seen * 45) return true;
            }
            return false;
        }

        // ── 2-1) 위첨자 각주 ────────────────────────────────────────────────────
        // 원문에 [1] · [12] · [a] 같은 각주 표시가 있는가
        internal static bool HasCitationMark(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            for (int i = 0; i + 2 < s.Length; i++)
            {
                if (s[i] != '[') continue;
                int j = i + 1;
                while (j < s.Length && j - i <= 3 && char.IsLetterOrDigit(s[j])) j++;
                if (j > i + 1 && j < s.Length && s[j] == ']') return true;
            }
            return false;
        }

        internal static string StripCitationMarks(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            var sb = new System.Text.StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] == '[')
                {
                    int j = i + 1;
                    while (j < s.Length && j - i <= 3 && char.IsLetterOrDigit(s[j])) j++;
                    if (j > i + 1 && j < s.Length && s[j] == ']') { i = j; continue; }
                }
                sb.Append(s[i]);
            }
            return sb.ToString();
        }

        // 글 높이 가운데 '본문 글자'가 차지하는 비율. 밑줄(글자 밑이 가장 많이 닿는 줄)까지 내려오지 않고
        // 위에 떠 있는 글자(위첨자)를 빼고 잰 높이 ÷ 전체 높이. 떠 있는 글자가 높이를 키우지 않았으면 1.
        internal static float BodyHeightRatio(PageBackdrop bd, Rectangle ink, Color bg)
        {
            if (bd == null) return 1f;
            Rectangle r = bd.Clip(ink);
            int w = r.Width, h = r.Height;
            if (w < 12 || h < 8 || h > 90) return 1f;
            int bgR = bg.R, bgG = bg.G, bgB = bg.B;
            var top = new int[w];
            var bot = new int[w];
            var hist = new int[h];
            int inkCols = 0;
            for (int x = 0; x < w; x++)
            {
                int t = -1, b = -1;
                for (int y = 0; y < h; y++)
                {
                    if (Dist(bd.Px[(r.Top + y) * bd.Width + r.Left + x], bgR, bgG, bgB) <= 60) continue;
                    if (t < 0) t = y;
                    b = y;
                }
                top[x] = t;
                bot[x] = b;
                if (b >= 0) { hist[b]++; inkCols++; }
            }
            if (inkCols < 10) return 1f;
            int baseRow = 0;
            for (int y = 1; y < h; y++) if (hist[y] > hist[baseRow]) baseRow = y;
            int floatGap = Math.Max(3, (int)Math.Round(h * 0.25));
            int fullTop = h, fullBot = -1, bodyTop = h, bodyBot = -1, floating = 0;
            for (int x = 0; x < w; x++)
            {
                if (bot[x] < 0) continue;
                if (top[x] < fullTop) fullTop = top[x];
                if (bot[x] > fullBot) fullBot = bot[x];
                if (bot[x] <= baseRow - floatGap) { floating++; continue; }
                if (top[x] < bodyTop) bodyTop = top[x];
                if (bot[x] > bodyBot) bodyBot = bot[x];
            }
            if (floating < 3 || floating * 2 > inkCols || bodyBot < 0) return 1f;
            float full = fullBot - fullTop + 1, body = bodyBot - bodyTop + 1;
            if (body < 6f || bodyTop - fullTop < 2) return 1f;
            return body / full;
        }

        // 여러 줄 글: 줄마다 BodyHeightRatio 를 재어 가운데값을 돌려준다(줄 대부분에 위첨자가 붙어 있을 때만 1보다 작다).
        internal static float MultiLineBodyRatio(PageBackdrop bd, Rectangle ink, Color bg, int lineCount)
        {
            if (bd == null || lineCount < 2) return 1f;
            Rectangle r = bd.Clip(ink);
            int w = r.Width, h = r.Height;
            if (w < 24 || h < 16) return 1f;
            int bgR = bg.R, bgG = bg.G, bgB = bg.B;
            int maxBand = (int)(h / (float)lineCount * 1.6f);
            var ratios = new List<float>();
            int start = -1;
            for (int y = 0; y <= h; y++)
            {
                bool hasInk = false;
                if (y < h)
                {
                    int row = (r.Top + y) * bd.Width + r.Left;
                    for (int x = 0; x < w; x++)
                        if (Dist(bd.Px[row + x], bgR, bgG, bgB) > 60) { hasInk = true; break; }
                }
                if (hasInk) { if (start < 0) start = y; continue; }
                if (start < 0) continue;
                int bandH = y - start;
                if (bandH >= 6 && bandH <= maxBand)
                {
                    float ratio = BodyHeightRatio(bd, Rectangle.FromLTRB(r.Left, r.Top + start, r.Right, r.Top + y), bg);
                    ratios.Add(ratio >= 0.6f ? ratio : 1f);
                }
                start = -1;
            }
            if (ratios.Count < 2) return 1f;
            ratios.Sort();
            return ratios[ratios.Count / 2];
        }

        // ── 2-3) 여러 줄 글의 글자 크기 ───────────────────────────────────────────
        // 줄마다 잉크 띠(글자 꼭대기~맨 아래)를 재면 높이가 두 가지로 나온다:
        // 아래로 내려가는 글자(g·j·p·q·y)가 있는 줄(약 0.93 em)과 없는 줄(약 0.72 em).
        // 먼저 잰 값은 띠 높이의 가운데값 하나에 같은 배율을 곱하므로, 내려가는 글자가 없는 줄이 많으면
        // 같은 글꼴인데도 작게 나오고, 줄 간격으로 묶는 범위 때문에 줄 간격이 좁은 제목도 작게 나온다.
        // 여기서는 가장 흔한 띠 높이가 어느 쪽인지 가려서 잰다.
        //  · 그보다 낮은 띠(0.70~0.85배)가 있으면 흔한 띠는 '내려가는 글자가 있는 줄'.
        //  · 그보다 높은 띠(1.18~1.42배)만 있으면: 원문의 내려가는 글자가 그 높은 줄에만 몰려 있을 확률이
        //    2% 가 안 되면 흔한 띠가 '있는 줄'(높은 띠는 위첨자·그림), 아니면 흔한 띠는 '없는 줄'.
        //  · 띠 높이가 한 가지뿐이면 원문에 내려가는 글자가 있는지로 정한다.
        // 돌려주는 값은 라틴 글자 em 크기(픽셀). 잴 수 없으면 0.
        internal static double MultiLineEm(PageBackdrop bd, Rectangle ink, Color bg, string sourceText)
        {
            if (bd == null || string.IsNullOrEmpty(sourceText)) return 0.0;
            Rectangle r = bd.Clip(ink);
            int w = r.Width, h = r.Height;
            if (w < 16 || h < 12) return 0.0;

            bool tall = false;
            int deep = 0, wide = 0, seen = 0;
            for (int i = 0; i < sourceText.Length; i++)
            {
                char c = sourceText[i];
                if (c <= ' ') continue;
                seen++;
                if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') ||
                    c == 'b' || c == 'd' || c == 'f' || c == 'h' || c == 'i' || c == 'k' || c == 'l' || c == 't' ||
                    c == '!' || c == '?' || c == '#' || c == '%' || c == '&' || c == '/' || c == '\'' || c == '"')
                    tall = true;
                if (c == 'g' || c == 'j' || c == 'p' || c == 'q' || c == 'y') deep++;
                if (c == '(' || c == ')' || c == '[' || c == ']' || c == '{' || c == '}' || c == '|' || c == '$' || c == '@')
                {
                    tall = true;
                    deep++;
                }
                if ((c >= 0x3040 && c <= 0x30FF) || (c >= 0x3400 && c <= 0x9FFF) || (c >= 0xAC00 && c <= 0xD7A3) || (c >= 0xFF01 && c <= 0xFF60))
                    wide++;
            }
            if (!tall || wide * 2 >= seen) return 0.0;

            int bgR = bg.R, bgG = bg.G, bgB = bg.B;
            var heights = new List<int>();
            var tops = new List<int>();
            var bots = new List<int>();
            int start = -1;
            for (int y = 0; y <= h; y++)
            {
                bool hasInk = false;
                if (y < h)
                {
                    int row = (r.Top + y) * bd.Width + r.Left;
                    for (int x = 0; x < w; x++)
                        if (Dist(bd.Px[row + x], bgR, bgG, bgB) > 60) { hasInk = true; break; }
                }
                if (hasInk) { if (start < 0) start = y; continue; }
                if (start < 0) continue;
                if (y - start >= 5)
                {
                    heights.Add(y - start);
                    tops.Add(start);
                    bots.Add(y);
                }
                start = -1;
            }
            if (heights.Count < 2) return 0.0;

            // 줄 간격: 띠 위 끝끼리·아래 끝끼리 거리의 가운데값
            var gaps = new List<int>();
            for (int i = 1; i < tops.Count; i++)
            {
                int dt = tops[i] - tops[i - 1], db = bots[i] - bots[i - 1];
                if (dt >= 8 && dt <= 120) gaps.Add(dt);
                if (db >= 8 && db <= 120) gaps.Add(db);
            }
            if (gaps.Count == 0) return 0.0;
            gaps.Sort();
            int pitch = gaps[gaps.Count / 2];

            var good = new List<int>();
            for (int i = 0; i < heights.Count; i++)
                if (heights[i] * 100 <= pitch * 105) good.Add(heights[i]);   // 두 줄이 붙어 한 띠가 된 것은 뺀다
            if (good.Count < 2) return 0.0;
            good.Sort();

            // 가장 흔한 띠 높이(±1 픽셀은 같은 것으로 본다. 같은 수면 높은 쪽)
            int bestC = 0, bestN = 0;
            for (int i = 0; i < good.Count; i++)
            {
                int cnt = 0;
                for (int k = 0; k < good.Count; k++)
                    if (Math.Abs(good[k] - good[i]) <= 1) cnt++;
                if (cnt >= bestN) { bestN = cnt; bestC = good[i]; }
            }
            var members = new List<int>();
            for (int k = 0; k < good.Count; k++)
                if (Math.Abs(good[k] - bestC) <= 1) members.Add(good[k]);
            double m = members[members.Count / 2];

            var higher = new List<int>();
            int lower = 0;
            for (int k = 0; k < good.Count; k++)
            {
                if (good[k] >= m * 1.18 && good[k] <= m * 1.42) higher.Add(good[k]);
                else if (good[k] >= m * 0.70 && good[k] <= m * 0.85) lower++;
            }

            double em;
            if (lower > 0) em = m * 1.08;
            else if (higher.Count > 0)
            {
                if (deep == 0) em = m * 1.35;
                else if (Math.Pow((double)higher.Count / good.Count, deep) < 0.02) em = m * 1.08;
                else
                {
                    double fromCap = m * 1.35, fromFull = higher[higher.Count / 2] * 1.08;
                    em = Math.Abs(fromCap - fromFull) <= 0.12 * Math.Max(fromCap, fromFull) ? (fromCap + fromFull) / 2.0 : fromCap;
                }
            }
            else em = m * (deep >= 1 ? 1.08 : 1.35);

            // 글자가 줄 간격보다 클 수는 없고(줄 간격 ÷ 1.05 까지), 줄 간격의 2.4분의 1보다 작지도 않다
            if (em > pitch / 1.05) em = pitch / 1.05;
            if (em < pitch / 2.4) em = pitch / 2.4;
            return em;
        }

        // ── 2-4) 글자 크기 묶기 ─────────────────────────────────────────────────
        // 화면 전체의 글자 크기를 묶을 때 작은 크기부터 사슬처럼 이어 붙이면(1단계 방식) 서로 다른 글(작은 단추 글과 목록 글)이
        // 한 묶음이 되거나, 같은 글이 묶음 경계에서 둘로 갈린다.
        // 2단계는 가장 많이 쓰인 크기를 중심으로 가까운 크기만 한 묶음으로 본다
        // (12.5px 미만 ±0.5px, 그 위는 ±1px, 큰 글은 ±5.5% — 잉크 높이가 1픽셀 달리 재지면 크기도 1px 쯤 달라지기 때문).
        internal static void BuildSizeTiers(List<TextPatch> styled, float[] sizes, List<int> indices, List<List<int>> tiers)
        {
            var weight = new Dictionary<int, int>();
            for (int k = 0; k < indices.Count; k++)
            {
                int idx = indices[k];
                int key = (int)Math.Round(sizes[idx] * 2f);
                int w;
                weight.TryGetValue(key, out w);
                weight[key] = w + Math.Max(1, Math.Min(4, styled[idx].LineCount));
            }
            var keys = new List<int>(weight.Keys);
            keys.Sort(delegate(int a, int b)
            {
                int c = weight[b].CompareTo(weight[a]);
                return c != 0 ? c : a.CompareTo(b);
            });
            var tierOf = new Dictionary<int, int>();
            for (int k = 0; k < keys.Count; k++)
            {
                int center = keys[k];
                if (tierOf.ContainsKey(center)) continue;
                int tol = center < 25 ? 1 : Math.Max(2, (int)Math.Round(center * 0.055));   // 반 픽셀 단위(1 = 0.5px)
                int t = tiers.Count;
                tiers.Add(new List<int>());
                for (int m = 0; m < keys.Count; m++)
                    if (!tierOf.ContainsKey(keys[m]) && Math.Abs(keys[m] - center) <= tol) tierOf[keys[m]] = t;
            }
            for (int k = 0; k < indices.Count; k++)
            {
                int idx = indices[k];
                tiers[tierOf[(int)Math.Round(sizes[idx] * 2f)]].Add(idx);
            }
        }

        // ── 2-2) 글자색 ─────────────────────────────────────────────────────
        internal static int ColorGap(Color a, Color b)
        {
            return Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B);
        }

        private static int Chroma(Color c)
        {
            return Math.Max(c.R, Math.Max(c.G, c.B)) - Math.Min(c.R, Math.Min(c.G, c.B));
        }

        // 글 한 덩이의 '획 가운데 색': 배경에서 가장 먼 15% 점의 평균색.
        // 그 점들의 색이 서로 고르지 않으면(검정 글과 빨강 글이 섞인 줄, 여러 색 로고) 한 가지 색이라고 할 수 없으므로 false.
        internal static bool StrokeColor(PageBackdrop bd, Rectangle ink, Color bg, out Color core)
        {
            core = Color.Empty;
            if (bd == null) return false;
            Rectangle r = bd.Clip(ink);
            if (r.Width < 4 || r.Height < 4) return false;
            int bgR = bg.R, bgG = bg.G, bgB = bg.B;
            int step = 1;
            while ((long)(r.Width / step) * (r.Height / step) > 16000) step++;
            var hist = new int[766];
            // 잉크 점(배경과 60 넘게 다른 점)은 처음 훑을 때 따로 모아 두고, 뒤의 셈은 그 점들만 본다
            // (가장 먼 15% 는 모두 잉크 점 안에 있으므로, 상자 전체를 다시 훑은 것과 결과가 같다)
            int cap = ((r.Width + step - 1) / step) * ((r.Height + step - 1) / step);
            int[] inkPx = strokeInkBuf;
            if (inkPx == null || inkPx.Length < cap) strokeInkBuf = inkPx = new int[Math.Max(cap, 4096)];
            int inkCount = 0;
            for (int y = r.Top; y < r.Bottom; y += step)
            {
                int row = y * bd.Width;
                for (int x = r.Left; x < r.Right; x += step)
                {
                    int px = bd.Px[row + x];
                    int d = Dist(px, bgR, bgG, bgB);
                    if (d > 60) { hist[d]++; inkPx[inkCount++] = px; }
                }
            }
            if (inkCount < 20) return false;
            // 흰 글을 ClearType 으로 그리면 획 가장자리의 주황·청록 점이 흰 점보다 배경에서 더 멀다. 정말 흰 점이 있으면 흰 글이다
            if (bgR + bgG + bgB < 600)
            {
                int white = 0;
                for (int i = 0; i < inkCount; i++) if (((inkPx[i] >> 16) & 255) >= 245 && ((inkPx[i] >> 8) & 255) >= 245 && (inkPx[i] & 255) >= 245) white++;
                if (white * 100 >= inkCount * 6) { core = Color.White; return true; }
            }
            int want = Math.Max(4, inkCount * 15 / 100);
            int cut = 765, acc = 0;
            for (; cut > 61; cut--)
            {
                acc += hist[cut];
                if (acc >= want) break;
            }
            long sr = 0, sg = 0, sb = 0;
            int n = 0;
            for (int i = 0; i < inkCount; i++)
            {
                int px = inkPx[i];
                if (Dist(px, bgR, bgG, bgB) < cut) continue;
                sr += (px >> 16) & 255;
                sg += (px >> 8) & 255;
                sb += px & 255;
                n++;
            }
            if (n < 4) return false;
            int mr = (int)(sr / n), mg = (int)(sg / n), mb = (int)(sb / n);
            long dev = 0;
            for (int i = 0; i < inkCount; i++)
            {
                int px = inkPx[i];
                if (Dist(px, bgR, bgG, bgB) < cut) continue;
                dev += Dist(px, mr, mg, mb);
            }
            if (dev > (long)n * 45) return false;
            core = Color.FromArgb(mr, mg, mb);
            return true;
        }

        // StrokeColor 가 잉크 점을 모아 두는 자리(부를 때마다 새로 만들지 않으려고 스레드마다 하나씩 두고 다시 쓴다)
        [ThreadStatic] private static int[] strokeInkBuf;

        // 배경과의 견줌(명암비)이 floor 에 못 미치면, 색조는 그대로 두고 견줌이 될 때까지만 진하게(어두운 배경에서는 밝게) 한다.
        private static Color WithContrastFloor(Color c, Color bg, double floor)
        {
            if (TextStyleAnalyzer.ContrastRatio(c, bg) >= floor) return c;
            bool darkBg = OverlayWindow.RelativeLuminance(bg) < 0.36;
            double r = c.R, g = c.G, b = c.B;
            Color t = c;
            for (int k = 0; k < 40; k++)
            {
                if (darkBg)
                {
                    r += (255.0 - r) * 0.06;
                    g += (255.0 - g) * 0.06;
                    b += (255.0 - b) * 0.06;
                }
                else
                {
                    r *= 0.95;
                    g *= 0.95;
                    b *= 0.95;
                }
                t = Color.FromArgb(ClampByte(r), ClampByte(g), ClampByte(b));
                if (TextStyleAnalyzer.ContrastRatio(t, bg) >= floor) break;
            }
            return t;
        }

        // 화면 전체 색 맞추기를 거치면 (1) 일부러 옅게 쓴 글(부제·설명 글)이 본문처럼 진해지고
        // (2) 배경과 견줌이 약한 색 글(연한 초록 링크 따위)이 검정으로 바뀐다.
        // 2단계에서는 원본 획 색을 재 두었다가, 그릴 색이 원본과 뚜렷이 다른 글(색 차이 60 이상)만 원본 색으로 되돌린다.
        //  · 그 화면의 본문 글(가장 많이 쓰인 무채색 글자색)은 읽기 좋게 맞춘 진하기를 그대로 둔다.
        //  · 되돌린 색도 견줌 바닥(무채색 4.5, 색 글 3.0)은 지킨다.
        internal static void RefineTextColors(List<TextPatch> styled)
        {
            int n = styled != null ? styled.Count : 0;
            if (n == 0) return;

            // 본문 글자색: 밝은 배경 쪽·어두운 배경 쪽마다 (줄 수 × 폭)으로 무게를 주어 가장 많이 쓰인 무채색 글자색
            var body = new Color[2];
            var hasBody = new bool[2];
            for (int pol = 0; pol < 2; pol++)
            {
                var weight = new Dictionary<int, long>();
                long best = 0;
                for (int i = 0; i < n; i++)
                {
                    TextStyle st = styled[i].Style;
                    if (st == null || Chroma(st.Foreground) > 48) continue;
                    if ((OverlayWindow.RelativeLuminance(st.Background) < 0.36 ? 1 : 0) != pol) continue;
                    int key = st.Foreground.ToArgb();
                    long w;
                    weight.TryGetValue(key, out w);
                    w += (long)Math.Max(1, styled[i].LineCount) * Math.Max(1, styled[i].Area.Width);
                    weight[key] = w;
                    if (w > best)
                    {
                        best = w;
                        body[pol] = st.Foreground;
                        hasBody[pol] = true;
                    }
                }
            }

            var restored = new List<Color>();   // 이미 되돌린 색(같은 색 글은 같은 값을 쓴다)
            for (int i = 0; i < n; i++)
            {
                TextPatch p = styled[i];
                TextStyle st = p.Style;
                if (st == null || !st.HasStrokeColor) continue;
                Color fg = st.Foreground, core = st.StrokeColor, bg = st.Background;
                if (ColorGap(fg, core) < 60) continue;
                int polarity = OverlayWindow.RelativeLuminance(bg) < 0.36 ? 1 : 0;
                bool coreTinted = Chroma(core) > 48;
                if (!coreTinted && Chroma(fg) <= 48 && hasBody[polarity] && ColorGap(fg, body[polarity]) <= 40) continue;
                Color target = WithContrastFloor(core, bg, coreTinted ? 3.0 : 4.5);
                if (ColorGap(target, fg) < 40) continue;
                bool known = false;
                for (int k = 0; k < restored.Count; k++)
                {
                    if (ColorGap(restored[k], target) > 24) continue;
                    target = restored[k];
                    known = true;
                    break;
                }
                if (!known) restored.Add(target);
                if (target.ToArgb() == OverlayWindow.KeyColor.ToArgb()) continue;
                styled[i] = new TextPatch(p.Area, p.Text, p.Background, p.LineCount, p.FromUiAutomation,
                    st.WithPolishedGeometry(target, st.InkBounds), p.ExpandedArea, p.SourceText);
            }
        }

        // ── 3) 둘레 색 ──────────────────────────────────────────────────────
        // 상자 바로 바깥 한 줄에서 가장 흔한 색과, 그 색(±14)이 차지하는 비율을 낸다.
        internal static Color RingMode(PageBackdrop bd, Rectangle r, out float share)
        {
            share = 0f;
            if (bd == null) return Color.Empty;
            int[] ring = CollectRing(bd, r, 320);
            if (ring == null || ring.Length < 8) return Color.Empty;
            return ModeOf(ring, out share);
        }

        private static int[] CollectRing(PageBackdrop bd, Rectangle r, int maxSamples)
        {
            Rectangle c = bd.Clip(r);
            if (c.Width < 2 || c.Height < 2) return null;
            int perim = 2 * (c.Width + c.Height);
            int step = Math.Max(1, perim / maxSamples);
            var list = new List<int>(Math.Min(perim, maxSamples) + 8);
            int yT = c.Top - 1, yB = c.Bottom, xL = c.Left - 1, xR = c.Right;
            if (yT >= 0) for (int x = c.Left; x < c.Right; x += step) list.Add(bd.Px[yT * bd.Width + x] & 0xFFFFFF);
            if (yB < bd.Height) for (int x = c.Left; x < c.Right; x += step) list.Add(bd.Px[yB * bd.Width + x] & 0xFFFFFF);
            if (xL >= 0) for (int y = c.Top; y < c.Bottom; y += step) list.Add(bd.Px[y * bd.Width + xL] & 0xFFFFFF);
            if (xR < bd.Width) for (int y = c.Top; y < c.Bottom; y += step) list.Add(bd.Px[y * bd.Width + xR] & 0xFFFFFF);
            return list.ToArray();
        }

        private static Color ModeOf(int[] samples, out float share)
        {
            share = 0f;
            int n = samples.Length;
            var keys = new int[n];
            for (int i = 0; i < n; i++)
            {
                int p = samples[i];
                keys[i] = (((p >> 16) & 255) >> 3 << 10) | (((p >> 8) & 255) >> 3 << 5) | ((p & 255) >> 3);
            }
            Array.Sort(keys);
            int bestKey = keys[0], bestRun = 0, run = 0;
            for (int i = 0; i < n; i++)
            {
                run = (i > 0 && keys[i] == keys[i - 1]) ? run + 1 : 1;
                if (run > bestRun) { bestRun = run; bestKey = keys[i]; }
            }
            int cR = ((bestKey >> 10) & 31) * 8 + 4, cG = ((bestKey >> 5) & 31) * 8 + 4, cB = (bestKey & 31) * 8 + 4;
            // 가장 흔한 칸 둘레의 색을 두 번 평균 내어 가운데 색을 잡는다
            for (int pass = 0; pass < 2; pass++)
            {
                long sR = 0, sG = 0, sB = 0;
                int cnt = 0;
                for (int i = 0; i < n; i++)
                {
                    if (Dist(samples[i], cR, cG, cB) > 14) continue;
                    sR += (samples[i] >> 16) & 255; sG += (samples[i] >> 8) & 255; sB += samples[i] & 255;
                    cnt++;
                }
                if (cnt == 0) break;
                cR = (int)((sR + cnt / 2) / cnt); cG = (int)((sG + cnt / 2) / cnt); cB = (int)((sB + cnt / 2) / cnt);
                share = (float)cnt / n;
            }
            return Color.FromArgb(cR, cG, cB);
        }

        // ── 4) 가림 상자가 넓어져도 되는 한계 ─────────────────────────────────────────
        // 한 줄(가로줄 또는 세로줄)을 본다: 0 = 배경뿐, 1 = 잉크(글 조각·그림 일부), 2 = 선(테두리처럼 길게 이어진 것)
        private static int LineClass(PageBackdrop bd, bool horizontalRow, int pos, int a0, int a1, int bgR, int bgG, int bgB)
        {
            int len = a1 - a0;
            if (len <= 0) return 0;
            int bad = 0;
            if (horizontalRow)
            {
                int row = pos * bd.Width;
                for (int x = a0; x < a1; x++)
                    if (Dist(bd.Px[row + x], bgR, bgG, bgB) > 30) bad++;
            }
            else
            {
                for (int y = a0; y < a1; y++)
                    if (Dist(bd.Px[y * bd.Width + pos], bgR, bgG, bgB) > 30) bad++;
            }
            if (bad <= len / 100) return 0;
            return bad * 100 >= len * 55 ? 2 : 1;
        }

        // core(원본 글 자리)의 한 변에서 바깥으로 걸어 나가며, 몇 줄까지 덮어도 되는지 센다.
        //  ① 바로 붙어 있는 잉크가 maxResidue 줄 안에서 끝나면 '남은 글 조각'으로 보고, 상자가 그 위를 지나가도 된다(residue).
        //  ② 그 뒤로는 배경뿐인 줄만 wantExtra 까지 넓힌다. 선·그림·남의 글을 만나면 거기서 멈춘다.
        private static int Outward(PageBackdrop bd, bool vertical, int from, int dir, int a0, int a1,
            int maxResidue, int wantExtra, int bgR, int bgG, int bgB, int fullInk, out int residue)
        {
            residue = 0;
            int limit = vertical ? bd.Height : bd.Width;
            int pos = from, k = 0;
            while (k < maxResidue && pos >= 0 && pos < limit && LineClass(bd, vertical, pos, a0, a1, bgR, bgG, bgB) == 1)
            {
                pos += dir;
                k++;
            }
            if (k >= 3 && fullInk > 0)
            {
                // 글 조각이라면 글자색만큼 진한 점이 있어야 한다. 옅기만 하면 글이 아닌 다른 그림이다.
                int strongest = 0;
                for (int q = 0, p = from; q < k; q++, p += dir)
                {
                    for (int a = a0; a < a1; a++)
                    {
                        int d = vertical ? Dist(bd.Px[p * bd.Width + a], bgR, bgG, bgB) : Dist(bd.Px[a * bd.Width + p], bgR, bgG, bgB);
                        if (d > strongest) strongest = d;
                    }
                }
                if (strongest * 10 < fullInk * 7) return 0;
            }
            if (k > 0)
            {
                if (pos < 0 || pos >= limit) { residue = k; return k; }
                int cls = LineClass(bd, vertical, pos, a0, a1, bgR, bgG, bgB);
                if (cls == 1) return 0;                 // 잉크가 계속 이어진다: 글 조각이 아니라 다른 것
                residue = k;
                if (cls == 2) return k;                 // 조각 바로 뒤가 선
            }
            int allowed = residue;
            int need = Math.Max(0, wantExtra - residue);
            while (need > 0 && pos >= 0 && pos < limit && LineClass(bd, vertical, pos, a0, a1, bgR, bgG, bgB) == 0)
            {
                pos += dir;
                allowed++;
                need--;
            }
            return allowed;
        }

        // 한 줄의 9할 이상이 배경과 다르고 그 색이 글자색 쪽도 아니면 '남의 띠'(옆 구역의 배경 띠·테두리)다.
        // 글줄은 글자 사이가 비어 9할을 못 채우고, 밑줄은 글자색이라 여기에 걸리지 않는다.
        private static bool IsForeignBand(PageBackdrop bd, bool horizontalRow, int pos, int a0, int a1,
            int bgR, int bgG, int bgB, int fgR, int fgG, int fgB)
        {
            int len = a1 - a0;
            if (len < 8) return false;
            int bad = 0, fgLike = 0;
            for (int a = a0; a < a1; a++)
            {
                int p = horizontalRow ? bd.Px[pos * bd.Width + a] : bd.Px[a * bd.Width + pos];
                int d = Dist(p, bgR, bgG, bgB);
                if (d <= 30) continue;
                bad++;
                if (Dist(p, fgR, fgG, fgB) < d) fgLike++;
            }
            return bad * 10 >= len * 9 && fgLike * 2 < bad;
        }

        // 글 자리(글자 읽기 상자)의 가장자리에 걸친 남의 띠를 덜어 낸다(위·아래는 한 줄 높이의 0.45배까지, 옆은 0.3배까지).
        private static Rectangle TrimBands(PageBackdrop bd, Rectangle core, int bgR, int bgG, int bgB, Color fg, int lineH)
        {
            int maxRows = Math.Max(2, lineH * 45 / 100), maxCols = Math.Max(2, lineH * 30 / 100);
            int top = core.Top, bottom = core.Bottom, left = core.Left, right = core.Right;
            int k = 0;
            while (k < maxRows && bottom - top > 6 && IsForeignBand(bd, true, top, left, right, bgR, bgG, bgB, fg.R, fg.G, fg.B)) { top++; k++; }
            k = 0;
            while (k < maxRows && bottom - top > 6 && IsForeignBand(bd, true, bottom - 1, left, right, bgR, bgG, bgB, fg.R, fg.G, fg.B)) { bottom--; k++; }
            k = 0;
            while (k < maxCols && right - left > 6 && IsForeignBand(bd, false, left, top, bottom, bgR, bgG, bgB, fg.R, fg.G, fg.B)) { left++; k++; }
            k = 0;
            while (k < maxCols && right - left > 6 && IsForeignBand(bd, false, right - 1, top, bottom, bgR, bgG, bgB, fg.R, fg.G, fg.B)) { right--; k++; }
            // 띠라면 글 자리와 만나는 곳에서 색이 뚝 바뀐다. 색이 조금씩 바뀌는 바탕(그라데이션)은 띠가 아니다
            if (left > core.Left && !SharpEdge(bd, left - 1, left, top, bottom)) left = core.Left;
            if (right < core.Right && !SharpEdge(bd, right, right - 1, top, bottom)) right = core.Right;
            return Rectangle.FromLTRB(left, top, right, bottom);
        }

        private static bool SharpEdge(PageBackdrop bd, int outer, int inner, int top, int bottom)
        {
            int jump = 0;
            for (int y = top; y < bottom; y++)
            {
                int p = bd.Px[y * bd.Width + inner];
                if (Dist(bd.Px[y * bd.Width + outer], (p >> 16) & 255, (p >> 8) & 255, p & 255) > 24) jump++;
            }
            return jump * 2 >= bottom - top;
        }

        // 원본 글 자리(core)와 지금 가림 상자(want)를 받아, 덮어도 되는 만큼만 남긴 상자를 돌려준다.
        internal static Rectangle SafeArea(PageBackdrop bd, Rectangle core, Rectangle want, Color bg, Color fg, int lineCount)
        {
            if (bd == null) return want;
            core = bd.Clip(core);
            if (core.Width < 4 || core.Height < 4) return want;
            int bgR = bg.R, bgG = bg.G, bgB = bg.B;
            int fullInk = Math.Abs(fg.R - bgR) + Math.Abs(fg.G - bgG) + Math.Abs(fg.B - bgB);
            int lineH = Math.Max(8, core.Height / Math.Max(1, lineCount));
            core = TrimBands(bd, core, bgR, bgG, bgB, fg, lineH);
            int resX = Math.Max(2, Math.Min(6, (int)Math.Round(lineH * 0.3)));
            int resY = Math.Max(3, Math.Min(8, lineH / 3));
            int left = Math.Max(0, want.Left), right = Math.Min(bd.Width, want.Right);
            int top = Math.Max(0, want.Top), bottom = Math.Min(bd.Height, want.Bottom);
            int res, allowed;

            if (right >= core.Right)
            {
                allowed = Outward(bd, false, core.Right, 1, core.Top, core.Bottom, resX, right - core.Right, bgR, bgG, bgB, fullInk, out res);
                right = core.Right + Math.Min(right - core.Right, allowed);
            }
            if (left <= core.Left)
            {
                allowed = Outward(bd, false, core.Left - 1, -1, core.Top, core.Bottom, resX, core.Left - left, bgR, bgG, bgB, fullInk, out res);
                left = core.Left - Math.Min(core.Left - left, allowed);
            }
            if (right - left < 4) return want;
            if (bottom >= core.Bottom)
            {
                allowed = Outward(bd, true, core.Bottom, 1, left, right, resY, bottom - core.Bottom, bgR, bgG, bgB, fullInk, out res);
                bottom = core.Bottom + Math.Min(bottom - core.Bottom, allowed);
            }
            if (top <= core.Top)
            {
                allowed = Outward(bd, true, core.Top - 1, -1, left, right, resY, core.Top - top, bgR, bgG, bgB, fullInk, out res);
                top = core.Top - Math.Min(core.Top - top, allowed);
            }
            if (bottom - top < 4) return want;
            return Rectangle.FromLTRB(left, top, right, bottom);
        }

        // 가림 상자를 inner 에서 outer 로 넓혀도 되는가: 넓어지는 띠가 화면 안에 있고, 원본에서 모두 상자 색과 같아야 한다
        // (색 차이 4 이하 — 조금이라도 다른 색 위로 넓히면 상자 가장자리가 이음매로 보인다).
        internal static bool IsPlainAround(PageBackdrop bd, Rectangle inner, Rectangle outer, Color bg)
        {
            if (bd == null) return false;
            if (outer.Left < 0 || outer.Top < 0 || outer.Right > bd.Width || outer.Bottom > bd.Height) return false;
            int bgR = bg.R, bgG = bg.G, bgB = bg.B;
            for (int y = outer.Top; y < outer.Bottom; y++)
            {
                int row = y * bd.Width;
                bool innerRow = y >= inner.Top && y < inner.Bottom;
                for (int x = outer.Left; x < outer.Right; x++)
                {
                    if (innerRow && x >= inner.Left && x < inner.Right) { x = inner.Right - 1; continue; }
                    if (Dist(bd.Px[row + x], bgR, bgG, bgB) > 4) return false;
                }
            }
            return true;
        }

        // area 아래로 배경뿐인 줄이 몇 줄 이어지는지(최대 max 줄). 둘레 색이 고르지 않으면 0(확인 못 함).
        internal static int ClearRowsBelow(PageBackdrop bd, Rectangle area, int max)
        {
            if (bd == null || max <= 0) return 0;
            Rectangle c = bd.Clip(area);
            if (c.Width < 4 || c.Height < 4) return 0;
            float share;
            Color bg = RingMode(bd, c, out share);
            if (share < 0.5f) return 0;
            int n = 0;
            for (int y = c.Bottom; y < bd.Height && n < max; y++)
            {
                if (LineClass(bd, true, y, c.Left, c.Right, bg.R, bg.G, bg.B) != 0) break;
                n++;
            }
            return n;
        }

        // ── 5) 배경 채움 ─────────────────────────────────────────────────────
        // 상자 안쪽의 '글자 아닌 점'(원본 그림에서 배경색에 가까운 점)을 모아 상자를 어떻게 칠할지 정한다.
        //  · 고르게 한 색이면 그 색(solid)으로 칠한다(먼저 잰 배경색과 조금 어긋나 생기는 이음매를 없앤다).
        //  · 가로·세로로 고르게 변하면(그라데이션) 그 기울기대로 만든 채움 그림을 돌려준다.
        //  · 그 밖(사진·무늬)은 먼저 잰 배경색을 그대로 쓴다(null, solid = bg).
        internal static Bitmap BuildFill(PageBackdrop bd, Rectangle area, Color bg, out Color solid)
        {
            solid = bg;
            if (bd == null) return null;
            Rectangle r = bd.Clip(area);
            int w = r.Width, h = r.Height;
            if (w < 6 || h < 6 || (long)w * h > 700000) return null;

            // 점을 듬성듬성(많아야 2,400개쯤) 모은다
            int step = Math.Max(1, (int)Math.Sqrt((double)w * h / 2400.0));
            int cap = ((w + step - 1) / step) * ((h + step - 1) / step);
            var colors = new int[cap];
            var px = new float[cap];
            var py = new float[cap];
            var use = new bool[cap];
            float cx = (w - 1) * 0.5f, cy = (h - 1) * 0.5f;
            int bgR = bg.R, bgG = bg.G, bgB = bg.B;
            int n = 0, seen = 0;
            for (int y = 0; y < h; y += step)
            {
                int row = (r.Top + y) * bd.Width + r.Left;
                for (int x = 0; x < w; x += step)
                {
                    seen++;
                    int p = bd.Px[row + x] & 0xFFFFFF;
                    if (Dist(p, bgR, bgG, bgB) > 60) continue;
                    colors[n] = p;
                    px[n] = x - cx;
                    py[n] = y - cy;
                    use[n] = true;
                    n++;
                }
            }
            if (n < 24 || n * 100 < seen * 25) return null;   // 배경이 조금밖에 안 보이면 모른다(사진·무늬 위의 글)

            // 빠른 길: 모은 점의 8할 이상이 똑같은 한 색이면 고른 배경이다(기울기를 맞춰 볼 것 없이 그 색으로 칠한다).
            // 웹 화면의 글 배경은 거의 다 여기서 끝난다 — 아래의 기울기 맞추기는 그라데이션·무늬 배경에서만 돈다.
            {
                int cand = colors[0], votes = 0;
                for (int i = 0; i < n; i++)
                {
                    if (votes == 0) { cand = colors[i]; votes = 1; }
                    else if (colors[i] == cand) votes++;
                    else votes--;
                }
                int same = 0;
                for (int i = 0; i < n; i++) if (colors[i] == cand) same++;
                if (same * 10 >= n * 8)
                {
                    int cR = (cand >> 16) & 255, cG = (cand >> 8) & 255, cB = cand & 255;
                    int gap = Math.Abs(cR - bgR) + Math.Abs(cG - bgG) + Math.Abs(cB - bgB);
                    if (gap >= 1 && gap <= 45) solid = Color.FromArgb(cR, cG, cB);
                    return null;
                }
            }

            // 색 = a + b·x + c·y 로 맞추고, 튀는 점(글자 가장자리의 번진 점)을 빼 가며 다시 맞춘다
            double[] cf = null;
            int inliers = n;
            for (int pass = 0; pass < 4; pass++)
            {
                cf = FitPlane(colors, px, py, use);
                if (cf == null) break;
                int tol = pass == 0 ? 24 : 10;
                inliers = 0;
                for (int i = 0; i < n; i++)
                {
                    int rr = (int)Math.Round(cf[0] + cf[1] * px[i] + cf[2] * py[i]);
                    int gg = (int)Math.Round(cf[3] + cf[4] * px[i] + cf[5] * py[i]);
                    int bb = (int)Math.Round(cf[6] + cf[7] * px[i] + cf[8] * py[i]);
                    use[i] = Dist(colors[i], rr, gg, bb) <= tol;
                    if (use[i]) inliers++;
                }
                if (inliers < 24) { cf = null; break; }
            }
            if (cf == null || inliers * 2 < n) return null;

            double span = Math.Max(Math.Abs(cf[1]) * w + Math.Abs(cf[2]) * h,
                Math.Max(Math.Abs(cf[4]) * w + Math.Abs(cf[5]) * h, Math.Abs(cf[7]) * w + Math.Abs(cf[8]) * h));
            if (span < 2.0)
            {
                // 고른 배경: 가장 흔한 색 그대로(넉넉히 흔할 때), 아니면 평균색
                var kept = new int[inliers];
                int k = 0;
                for (int i = 0; i < n; i++) if (use[i]) kept[k++] = colors[i];
                Array.Sort(kept);
                int best = kept[0], bestRun = 0, run = 0;
                for (int i = 0; i < kept.Length; i++)
                {
                    run = (i > 0 && kept[i] == kept[i - 1]) ? run + 1 : 1;
                    if (run > bestRun) { bestRun = run; best = kept[i]; }
                }
                Color flat = bestRun * 100 >= inliers * 40
                    ? Color.FromArgb((best >> 16) & 255, (best >> 8) & 255, best & 255)
                    : Color.FromArgb(ClampByte(cf[0]), ClampByte(cf[3]), ClampByte(cf[6]));
                int flatGap = Math.Abs(flat.R - bgR) + Math.Abs(flat.G - bgG) + Math.Abs(flat.B - bgB);
                if (flatGap >= 1 && flatGap <= 45) solid = flat;
                return null;
            }
            if (inliers * 10 < n * 7) return null;
            int centerGap = Math.Abs(ClampByte(cf[0]) - bgR) + Math.Abs(ClampByte(cf[3]) - bgG) + Math.Abs(ClampByte(cf[6]) - bgB);
            if (centerGap > 60) return null;
            return PlaneBitmap(w, h, cf, cx, cy);
        }

        private static int ClampByte(double v)
        {
            return v < 0 ? 0 : (v > 255 ? 255 : (int)Math.Round(v));
        }

        // 색 = a + b·x + c·y 를 빨강·초록·파랑마다 최소제곱으로 맞춘다. 돌려주는 값: [aR,bR,cR, aG,bG,cG, aB,bB,cB]
        private static double[] FitPlane(int[] colors, float[] px, float[] py, bool[] use)
        {
            double n = 0, sx = 0, sy = 0, sxx = 0, sxy = 0, syy = 0;
            var s = new double[9];   // 채널마다 Σc, Σc·x, Σc·y
            for (int i = 0; i < colors.Length; i++)
            {
                if (!use[i]) continue;
                double x = px[i], y = py[i];
                n++; sx += x; sy += y; sxx += x * x; sxy += x * y; syy += y * y;
                int c = colors[i];
                double r = (c >> 16) & 255, g = (c >> 8) & 255, b = c & 255;
                s[0] += r; s[1] += r * x; s[2] += r * y;
                s[3] += g; s[4] += g * x; s[5] += g * y;
                s[6] += b; s[7] += b * x; s[8] += b * y;
            }
            if (n < 12) return null;
            // 3x3 정규방정식 [n sx sy; sx sxx sxy; sy sxy syy] 의 역행렬
            double det = n * (sxx * syy - sxy * sxy) - sx * (sx * syy - sxy * sy) + sy * (sx * sxy - sxx * sy);
            if (Math.Abs(det) < 1e-6) return null;
            double i00 = (sxx * syy - sxy * sxy) / det, i01 = (sy * sxy - sx * syy) / det, i02 = (sx * sxy - sy * sxx) / det;
            double i11 = (n * syy - sy * sy) / det, i12 = (sx * sy - n * sxy) / det, i22 = (n * sxx - sx * sx) / det;
            var cf = new double[9];
            for (int ch = 0; ch < 3; ch++)
            {
                double a = s[ch * 3], bx = s[ch * 3 + 1], by = s[ch * 3 + 2];
                cf[ch * 3] = i00 * a + i01 * bx + i02 * by;
                cf[ch * 3 + 1] = i01 * a + i11 * bx + i12 * by;
                cf[ch * 3 + 2] = i02 * a + i12 * bx + i22 * by;
            }
            return cf;
        }

        // 기울기대로 칠한 채움 그림을 만든다. 한 줄씩 만들어 그림에 바로 옮긴다(상자만큼 큰 배열을 따로 만들지 않는다).
        // 한 줄 안에서 색은 x 를 따라 한쪽으로만 변한다. 그래서 어떤 구간의 두 끝 색이 같으면 그 사이도 모두 같은 색이고,
        // 그런 구간은 점마다 셈하지 않고 한 번에 채운다(점마다 셈한 것과 결과가 똑같다).
        private static Bitmap PlaneBitmap(int w, int h, double[] cf, float cx, float cy)
        {
            var bmp = new Bitmap(w, h, PixelFormat.Format32bppRgb);
            BitmapData data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
            try
            {
                var line = new int[w];
                for (int y = 0; y < h; y++)
                {
                    double dy = y - cy;
                    double r0 = cf[0] + cf[2] * dy - cf[1] * cx, g0 = cf[3] + cf[5] * dy - cf[4] * cx, b0 = cf[6] + cf[8] * dy - cf[7] * cx;
                    int first = PlanePixel(cf, r0, g0, b0, 0);
                    int last = w > 1 ? PlanePixel(cf, r0, g0, b0, w - 1) : first;
                    FillPlaneSpan(line, 0, w - 1, first, last, cf, r0, g0, b0);
                    Marshal.Copy(line, 0, new IntPtr(data.Scan0.ToInt64() + (long)y * data.Stride), w);
                }
            }
            finally { bmp.UnlockBits(data); }
            return bmp;
        }

        private static int PlanePixel(double[] cf, double r0, double g0, double b0, int x)
        {
            return Pack(ClampByte(r0 + cf[1] * x), ClampByte(g0 + cf[4] * x), ClampByte(b0 + cf[7] * x));
        }

        // line[x0..x1] 을 채운다. c0·c1 은 두 끝(x0·x1)의 색이다.
        private static void FillPlaneSpan(int[] line, int x0, int x1, int c0, int c1, double[] cf, double r0, double g0, double b0)
        {
            if (c0 == c1)
            {
                for (int x = x0; x <= x1; x++) line[x] = c0;
                return;
            }
            if (x1 - x0 <= 1)
            {
                line[x0] = c0;
                line[x1] = c1;
                return;
            }
            int mid = (x0 + x1) / 2;
            int cm = PlanePixel(cf, r0, g0, b0, mid);
            FillPlaneSpan(line, x0, mid, c0, cm, cf, r0, g0, b0);
            FillPlaneSpan(line, mid, x1, cm, c1, cf, r0, g0, b0);
        }

        private static int Pack(int r, int g, int b)
        {
            // 창의 투명 처리 색(자홍)과 똑같은 색은 피한다
            if (r == 255 && g == 0 && b == 255) r = 254;
            return unchecked((int)0xFF000000) | (r << 16) | (g << 8) | b;
        }
    }
}
