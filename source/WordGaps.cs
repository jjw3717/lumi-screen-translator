using System;
using System.Collections.Generic;

namespace Lumi
{
    // PP-OCR 이 낱말 사이 빈칸을 틀리게 놓은 줄을, 그림에서 잰 빈칸 자리로 바로잡는다 (v6.0.4)
    //   "LICENSEAGREEMENT" → "LICENSE AGREEMENT", "DECREAS E INDENT" → "DECREASE INDENT", "Networkand Internet" → "Network and Internet"
    // 모르는 낱말이 든 줄만 본다. 글자 너비로 어림한 자리와 그림의 빈칸을 맞춰 보며 글자를 다시 나누고, 아는 낱말이 더 많아질 때만 바꾼다.
    // 이름("YouTube", "SoundCloud")은 그림에 빈칸이 없으므로 나뉘지 않는다.
    internal static class WordGaps
    {
        private const int MaxLetters = 120, MaxWord = 30;
        private const double Space = 0.27;       // 낱말 사이 빈칸(글자 크기에 대한 비율)
        private const int MinPlain = 35;         // 바탕색이 상자의 이만큼(%)도 안 되면 사진·무늬 위의 글로 본다
        private const double MuchBetter = 0.10;  // 읽은 그대로도 그림에 맞으면, 이만큼 더 맞아야 바꾼다

        // 글자마다 너비·왼쪽 여백·오른쪽 여백(글자 크기의 1/1000). ' '(32) 부터 '~'(126) 까지, 흔한 화면 글꼴(Arial 계열)의 값
        private static readonly short[] Advance =
        {
            278, 278, 355, 556, 556, 889, 667, 191, 333, 333, 389, 584, 278, 333, 278, 278,
            556, 556, 556, 556, 556, 556, 556, 556, 556, 556, 278, 278, 584, 584, 584, 556,
            1015, 667, 667, 722, 722, 667, 611, 778, 722, 278, 500, 667, 556, 833, 722, 778,
            667, 778, 722, 667, 611, 722, 667, 944, 667, 667, 611, 278, 278, 278, 469, 556,
            333, 556, 556, 500, 556, 556, 278, 556, 556, 222, 222, 500, 222, 833, 556, 556,
            556, 556, 333, 500, 278, 556, 500, 722, 500, 500, 500, 334, 260, 334, 584
        };

        private static double Left(char c)
        {
            if (c == '1') return 0.11;
            if (c == '/' || c == '-' || c == '\'' || c == '"' || c == ')') return 0.04;
            if ("AVWXYvwxyTtfj".IndexOf(c) >= 0) return 0.01;
            if ("CGOQSJZacdegoqsz035689".IndexOf(c) >= 0) return 0.04;
            if (c >= 'A' && c <= 'Z') return 0.078;
            if (c >= 'a' && c <= 'z') return 0.065;
            return 0.07;
        }

        private static double Right(char c)
        {
            if (c == '1') return 0.18;
            if (c == '.' || c == ',' || c == ':' || c == ';') return 0.09;
            if (c == '/' || c == '-' || c == '\'' || c == '"' || c == '(') return 0.04;
            if ("AVWXYKRvwxykrftT".IndexOf(c) >= 0) return 0.01;
            if ("BCDEFGLOPQSZabceopsz0235689".IndexOf(c) >= 0) return 0.04;
            if (c >= 'A' && c <= 'Z') return 0.078;
            if (c >= 'a' && c <= 'z') return 0.065;
            return 0.07;
        }

        internal static string Fix(string text, byte[] bgra, int imageWidth, int imageHeight, int x, int y, int w, int h)
        {
            if (string.IsNullOrEmpty(text) || text.Length < 4 || text.Length > MaxLetters * 2 || bgra == null || OcrTextFixer.VocabCount == 0) return text;
            foreach (char c in text) if (c < ' ' || c > '~' || "\\_{}<>@#=|~^`".IndexOf(c) >= 0) return text;   // 한글·꾸밈 글자나 주소·코드 기호가 섞인 줄은 그대로
            if (text.IndexOf("://", StringComparison.Ordinal) >= 0 || text.IndexOf("www.", StringComparison.OrdinalIgnoreCase) >= 0) return text;
            string[] old = text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            string letters = string.Concat(old);
            if (letters.Length < 4 || letters.Length > MaxLetters) return text;
            int before = KnownLetters(old);
            if (before >= CountLetters(letters)) return text;

            int inkHeight;
            var starts = new List<int>();
            var ends = new List<int>();
            int[] tops, bottoms;
            if (!FindInkRuns(bgra, imageWidth, imageHeight, x, y, w, h, starts, ends, out inkHeight, out tops, out bottoms)) return text;
            List<int> lefts, widths;
            double? fits;
            string[] now = Assign(letters, starts, ends, old, out lefts, out widths, out fits);
            if (now == null) return text;       // 그림에서 자리를 못 맞추면 그대로 둔다
            bool same = now.Length == old.Length;
            for (int i = 0; i < now.Length && same; i++) same = now[i].Length == old[i].Length;
            for (int i = 0; i < now.Length; i++)
            {
                string right = Repair(now[i]);
                if (right != now[i] && IsSeen(now[i], right, lefts[i], widths[i], starts, ends, tops, bottoms)) now[i] = right;
            }
            // 줄 첫머리의 "I" 를 "T" 로 읽은 것("T agree"): 그림에서 한 획 너비뿐이다
            if (now.Length > 1 && (now[0] == "T" || now[0] == "l") && widths[0] * 100 <= inkHeight * 34 && KnownLetters(new[] { now[1] }) >= 3) now[0] = "I";
            // 읽은 빈칸 자리가 그림과 어긋날 때만 바꾼다("OVE RTURNING" → "OVERTURNING"). 낱말만 보고 맞는 자리를 옮기지 않는다("Expires in" ↛ "Expire sin")
            int after = KnownLetters(now);
            bool change = same ? after > before : fits == null ? after >= before : after > before && (fits > MuchBetter || (after >= before + 4 && OnlyAdded(old, now)));
            return change ? string.Join(" ", now) : text;
        }

        // 고친 낱말이 그림과 맞는가: 넣은 I 만큼 가는 획이 더 있고, U 로 바꾼 자리는 위가 열려 있어야 한다.
        // 사전에 없는 진짜 낱말("ONION", "PORE", "FRANCS")을 닮은 낱말로 바꾸지 않는다
        private static bool IsSeen(string read, string right, int left, int width, List<int> starts, List<int> ends, int[] tops, int[] bottoms)
        {
            int top = int.MaxValue, bottom = -1, end = Math.Min(tops.Length, left + width);
            for (int c = left; c < end; c++) if (tops[c] >= 0) { top = Math.Min(top, tops[c]); bottom = Math.Max(bottom, bottoms[c]); }
            int high = bottom - top + 1;
            if (right.Length > read.Length)
            {
                int thin = 0, wanted = 0;
                for (int k = 0; k < starts.Count; k++) if (starts[k] >= left && ends[k] <= end && (ends[k] - starts[k]) * 100 <= high * 45) thin++;
                foreach (char c in right) if ("IJ1.,:;'!()-/\"".IndexOf(c) >= 0) wanted++;
                return thin >= wanted;
            }
            double em = EmWidth(right) - Left(right[0]) - Right(right[right.Length - 1]);
            for (int i = 0; i < right.Length; i++)
            {
                if (right[i] == read[i]) continue;
                double middle = EmWidth(right.Substring(0, i)) - Left(right[0]) + 0.361;       // U 의 한가운데
                int from = left + (int)((middle - 0.12) * width / em), to = left + (int)Math.Ceiling((middle + 0.12) * width / em);
                bool open = false;
                for (int c = Math.Max(left, from); c <= to && c < end; c++) if (tops[c] >= 0 && (tops[c] - top) * 2 >= high) open = true;
                if (!open) return false;
            }
            return true;
        }

        // 읽은 빈칸은 모두 그대로 두고 새 빈칸만 넣었는가
        private static bool OnlyAdded(string[] old, string[] now)
        {
            int k = 0;
            foreach (string t in old)
            {
                int left = t.Length;
                while (left > 0 && k < now.Length) left -= now[k++].Length;
                if (left != 0) return false;
            }
            return k == now.Length;
        }

        private static bool IsLetter(char c) { return (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z'); }

        // 글의 어림 너비(글자 크기에 대한 비율)
        internal static double EmWidth(string s)
        {
            double sum = 0;
            foreach (char c in s) sum += c >= ' ' && c <= '~' ? Advance[c - ' '] / 1000.0 : 0.6;
            return sum;
        }

        private static int CountLetters(string s)
        {
            int n = 0;
            for (int i = 0; i < s.Length; i++) if (IsLetter(s[i])) n++;
            return n;
        }

        // 두 글자는 낱말 토막("LA ND")일 때가 많아 흔한 것만 안다고 본다
        private static readonly HashSet<string> TwoLetters = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "am", "an", "as", "at", "be", "by", "do", "go", "he", "hi", "if", "in", "is", "it", "me", "my", "no", "of", "ok", "on", "or", "so", "to",
            "up", "us", "vs", "we", "ai", "cd", "dj", "dr", "eu", "hd", "id", "ip", "mr", "ms", "os", "pc", "pm", "pr", "st", "tv", "ui", "uk"
        };

        private static bool IsKnown(string word)
        {
            if (word.Length == 1) return word == "A" || word == "I" || word == "a";
            if (word.Length == 2) return TwoLetters.Contains(word);
            float score;
            return OcrTextFixer.Knows(word, out score);
        }

        private static readonly HashSet<string> Endings = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "t", "s", "m", "re", "ve", "ll", "d" };

        // 아는 낱말에 든 글자 수. 낱말은 글자가 이어진 토막으로 본다("TWO-FACTOR" 는 둘, "Don't" 의 t 는 아는 끝).
        internal static int KnownLetters(IEnumerable<string> tokens)
        {
            int n = 0;
            foreach (string t in tokens)
                for (int i = 0; i < t.Length; )
                {
                    if (!IsLetter(t[i])) { i++; continue; }
                    int j = i;
                    while (j < t.Length && IsLetter(t[j])) j++;
                    string word = t.Substring(i, j - i);
                    if (i > 1 && t[i - 1] == '\'' && IsLetter(t[i - 2]) ? Endings.Contains(word) : IsKnown(word)) n += j - i;
                    i = j;
                }
            return n;
        }

        // 대문자 낱말에서 U 를 O 로 읽거나("MENO") 가느다란 I 를 빠뜨린 것("DEVCE")을 아는 낱말로 되돌린다. 되돌릴 것이 없으면 그대로.
        // twice: I 두 개가 빠진 것("SLDNG")까지 본다(여러 번 부르는 자리에서는 느려서 뺀다)
        internal static string Repair(string token, bool twice = true)
        {
            int a = 0, b = token.Length;
            while (a < b && !IsLetter(token[a])) a++;
            while (b > a && !IsLetter(token[b - 1])) b--;
            if (b - a < 3 || b - a > 20) return token;
            string word = token.Substring(a, b - a);
            for (int i = 0; i < word.Length; i++) if (word[i] < 'A' || word[i] > 'Z') return token;
            if (word.Length == 3 && word != "VEW" && word != "THS" && word != "SZE" && word != "HGH") return token; // 세 글자는 줄임말일 때가 많다

            float own, best = 0;
            bool known = OcrTextFixer.Knows(word, out own);
            string right = null;
            var candidates = new List<string>();
            var os = new List<int>();
            for (int i = 0; i < word.Length; i++) if (word[i] == 'O') os.Add(i);
            if (os.Count > 0 && os.Count <= 4)
                for (int mask = 1; mask < (1 << os.Count); mask++)
                {
                    char[] c = word.ToCharArray();
                    for (int k = 0; k < os.Count; k++) if ((mask & (1 << k)) != 0) c[os[k]] = 'U';
                    candidates.Add(new string(c));
                }
            if (!known)
                for (int i = 0; i <= word.Length; i++)
                {
                    string one = word.Insert(i, "I");
                    candidates.Add(one);
                    if (twice && word.Length >= 5) for (int k = i + 2; k <= one.Length; k++) candidates.Add(one.Insert(k, "I"));
                }
            foreach (string c in candidates)
            {
                float score;
                if (!OcrTextFixer.Knows(c, out score)) continue;
                if (score < OcrTextFixer.MinPartScore && c.Length < 7) continue;
                if (known && score < own + 3f) continue;      // 그대로도 낱말이면 훨씬 흔한 낱말일 때만
                if (right == null || score > best) { right = c; best = score; }
            }
            return right == null ? token : token.Substring(0, a) + right + token.Substring(b);
        }

        // 글 줄의 세로줄마다 글자가 지나가는지 보고, 이어진 덩어리들의 시작과 끝을 적는다.
        //  밑줄, 상자에 걸친 윗줄의 글자 꼬리, 아랫줄의 머리는 낱말 사이를 메우므로 뺀다. 사진처럼 얼룩진 바탕에서는 재지 않는다
        internal static unsafe bool FindInkRuns(byte[] bgra, int imageWidth, int imageHeight, int x, int y, int w, int h,
            List<int> starts, List<int> ends, out int inkHeight, out int[] tops, out int[] bottoms)
        {
            inkHeight = 0;
            tops = bottoms = null;              // 세로줄마다 맨 위·맨 아래 획의 높이(획이 없으면 -1)
            int x0 = Math.Max(0, x), y0 = Math.Max(0, y), x1 = Math.Min(imageWidth, x + w), y1 = Math.Min(imageHeight, y + h);
            int cw = x1 - x0, ch = y1 - y0;
            if (cw < 12 || ch < 6 || cw > 4000 || ch > 200 || (long)imageWidth * imageHeight * 4 > bgra.LongLength) return false;
            var mask = new bool[cw * ch];
            fixed (byte* start = bgra)
            {
                var counts = new int[4096];
                int background = 0;
                for (int r = 0; r < ch; r++)
                {
                    byte* p = start + ((long)(y0 + r) * imageWidth + x0) * 4;
                    for (int c = 0; c < cw; c++, p += 4)
                    {
                        int key = ((p[2] >> 4) << 8) | ((p[1] >> 4) << 4) | (p[0] >> 4);
                        if (++counts[key] > counts[background]) background = key;
                    }
                }
                int br = ((background >> 8) & 15) * 16 + 8, bg = ((background >> 4) & 15) * 16 + 8, bb = (background & 15) * 16 + 8;
                int most = 0, plain = 0;
                for (int r = 0; r < ch; r++)
                {
                    byte* p = start + ((long)(y0 + r) * imageWidth + x0) * 4;
                    for (int c = 0; c < cw; c++, p += 4)
                    {
                        int d = Math.Abs(p[2] - br) + Math.Abs(p[1] - bg) + Math.Abs(p[0] - bb);
                        if (d > most) most = d;
                        if (d <= 36) plain++;
                    }
                }
                if (plain * 100 < cw * ch * MinPlain) return false;
                int need = Math.Max(60, most * 35 / 100);
                for (int r = 0, at = 0; r < ch; r++)
                {
                    byte* p = start + ((long)(y0 + r) * imageWidth + x0) * 4;
                    for (int c = 0; c < cw; c++, p += 4, at++)
                        mask[at] = Math.Abs(p[2] - br) + Math.Abs(p[1] - bg) + Math.Abs(p[0] - bb) >= need;
                }
            }
            // 가로줄마다 획이 몇 개 지나가는지, 가장 긴 획이 얼마인지 센다
            var strokes = new int[ch];
            var longest = new int[ch];
            int mostStrokes = 0;
            for (int r = 0; r < ch; r++)
                for (int c = 0, at = r * cw; c < cw; )
                {
                    if (!mask[at + c]) { c++; continue; }
                    int e = c;
                    while (e < cw && mask[at + e]) e++;
                    strokes[r]++;
                    if (e - c > longest[r]) longest[r] = e - c;
                    if (strokes[r] > mostStrokes) mostStrokes = strokes[r];
                    c = e;
                }
            if (mostStrokes == 0) return false;
            // 글자의 밑선까지만 본다. 밑줄은 획이 몇 개 안 되고, g·y 의 꼬리는 몸통보다 넓지 않다. 위로는 빈 줄을 만날 때까지
            int bottom = ch - 1;
            while (strokes[bottom] * 100 < mostStrokes * 35) bottom--;
            int top = bottom;
            while (top > 0 && strokes[top - 1] > 0) top--;
            inkHeight = bottom - top + 1;
            if (inkHeight < 4) return false;
            var skip = new bool[ch];
            for (int r = top + inkHeight * 3 / 10; r <= bottom; r++)
            {
                // 꼬리 달린 글자가 많아 밑선 안에 든 밑줄, 글자를 가로지르는 취소선
                if (longest[r] * 10 <= ch * 12) continue;
                int around = 0;
                for (int k = Math.Max(top, r - 3); k <= Math.Min(bottom, r + 3); k++) around = Math.Max(around, strokes[k]);
                skip[r] = strokes[r] * 100 <= around * 35;
            }            tops = new int[cw];
            bottoms = new int[cw];
            for (int c = 0, from = -1; c <= cw; c++)
            {
                bool ink = false;
                if (c < cw)
                {
                    tops[c] = bottoms[c] = -1;
                    for (int r = top; r <= bottom; r++)
                    {
                        if (skip[r] || !mask[r * cw + c]) continue;
                        if (!ink) tops[c] = r;
                        bottoms[c] = r;
                        ink = true;
                    }
                }
                if (ink && from < 0) from = c;
                else if (!ink && from >= 0) { starts.Add(from); ends.Add(c); from = -1; }
            }
            return starts.Count > 0 && starts.Count <= 200;
        }
        // 글자들을 그림의 덩어리에 맞춰 나눈다. 낱말의 너비가 맞고, 낱말 사이가 빈칸만큼 벌어져 있고, 아는 낱말이 되고, 읽은 빈칸 자리와 같을수록 좋다.
        // fits: 새로 나눈 것이 읽은 그대로보다 그림에 얼마나 더 맞는가. null 이면 읽은 빈칸 자리가 그림에 없다.
        internal static string[] Assign(string s, List<int> starts, List<int> ends, string[] old, out List<int> lefts, out List<int> widths, out double? fits)
        {
            lefts = widths = null;
            fits = 0;
            int n = s.Length, r = starts.Count;
            var sum = new double[n + 1];
            for (int i = 0; i < n; i++) sum[i + 1] = sum[i] + Advance[s[i] - ' '] / 1000.0;
            var row = new Row { Text = s, Starts = starts, Ends = ends, Sum = sum, WasCut = new bool[n + 1], Apart = new bool[n + 1], Keep = new bool[n + 1], KeepCaps = new bool[n + 1], Camel = new bool[n + 1], Strange = new double[n, MaxWord + 1] };
            int at = 0;
            for (int k = 0; k < old.Length; k++)
            {
                at += old[k].Length;
                row.WasCut[at] = true;
                if (k + 1 == old.Length) break;
                row.Keep[at] = IsLoneLetter(old, k, false);
                row.KeepCaps[at] = IsLoneLetter(old, k, true);
                row.Camel[at] = char.IsLower(s[at - 1]) && char.IsUpper(s[at]);
                row.Apart[at] = row.Camel[at] || (CountLetters(old[k]) >= 4 && CountLetters(old[k + 1]) >= 4);
            }
            for (int i = 0; i < n; i++) for (int k = 0; k <= MaxWord; k++) row.Strange[i, k] = -1;

            // 이 줄에서 글자 사이의 흔한 너비
            var gaps = new List<int>();
            for (int k = 0; k + 1 < r; k++) gaps.Add(starts[k + 1] - ends[k]);
            gaps.Sort();
            int median = gaps.Count == 0 ? 0 : gaps[(gaps.Count - 1) / 2];

            string[] best = null;
            int words = old.Length;
            double total = ends[r - 1] - starts[0];
            for (int pass = 0; pass < 3; pass++)
            {
                double em = sum[n] + Space * (words - 1) - Left(s[0]) - Right(s[n - 1]);
                if (em <= 0.3) break;
                row.Px = total / em;
                row.Spread = 0;
                row.Usual = r * 10 >= n * 7 ? median : Math.Min(median, row.Px * 0.16);   // 글자끼리 붙어 있으면 보이는 빈칸이 대개 낱말 사이다
                // 글자 사이를 벌려 쓴 글("S A L E"): 흔한 너비에서 글자의 여백을 뺀 만큼이 글자마다 더 들어 있다
                int between = n + words - 2;
                double tight = em - 0.10 * between;
                if (r * 10 >= n * 7 && row.Usual > 0.16 * row.Px && tight > 0.3 && total > between * row.Usual)
                {
                    row.Px = (total - between * row.Usual) / tight;
                    row.Spread = Math.Max(0, row.Usual / row.Px - 0.10);
                }
                // 글자마다 덩어리가 하나씩이면 자리를 어림할 것 없이 그대로 맞춘다(글자 너비가 모두 같은 글꼴도 맞는다)
                row.Exact = r == n && s.IndexOf('"') < 0 && s.IndexOf('%') < 0;
                for (int k = 0; k < r && row.Exact; k++) row.Exact = ends[k] - starts[k] <= Math.Max(0.62, (sum[k + 1] - sum[k]) * 1.1) * row.Px + 1;

                List<int> from, now;
                double seenAsRead, seen;
                row.Word = 0;
                bool readable = row.Real = Fit(row, true, out from, out now, out seenAsRead) != null;
                string[] parts = Fit(row, false, out from, out now, out seen);
                fits = readable ? seenAsRead - seen : (double?)null;
                if (parts == null) break;
                best = parts;
                lefts = from;
                widths = now;
                if (parts.Length == words) break;
                words = parts.Length;       // 낱말 수가 달라졌으면 글자 크기를 다시 어림해 한 번 더 맞춘다
            }
            return best;
        }

        // 한 글자 낱말이나 단위와 그 옆 낱말의 사이인가("Zone C at", "R and D", "25 kN/m at"). 붙이면 다른 낱말이 된다("Cat", "Rand")
        private static bool IsLoneLetter(string[] old, int k, bool caps)
        {
            string a = old[k], b = old[k + 1];
            char last = a[a.Length - 1];
            if (b.Length == 1 && char.IsUpper(b[0]) && (caps ? char.IsUpper(last) : char.IsLower(last)) && a.Length > 1 && AllKnown(a)) return true;
            if (!IsLetter(last) || (a.Length > 1 && IsLetter(a[a.Length - 2])) || !(caps ? char.IsUpper(b[0]) && char.IsUpper(b[b.Length - 1]) : char.IsLower(b[0])) || b.Length < 2 || !AllKnown(b)) return false;
            if (a.Length > 1) return true;
            if (k == 0) return char.IsUpper(last) && (caps ? b == "AND" || b == "OR" || b == "IS" : b == "and" || b == "or" || b == "is");
            return char.IsUpper(last) ? AllKnown(old[k - 1]) : CountLetters(old[k - 1]) == 0;
        }
        private static bool AllKnown(string word) { return KnownLetters(new[] { word }) == CountLetters(word); }

        private sealed class Row
        {
            internal string Text;
            internal List<int> Starts, Ends;
            internal double[] Sum;
            internal double[,] Strange;
            internal bool[] WasCut;     // 읽은 빈칸 자리
            internal bool[] Keep;       // 그 가운데 지우지 않는 자리(한 글자 낱말이나 단위의 옆)
            internal bool[] KeepCaps;   // 대문자 줄에서 그런 자리("ZONE C AT"). 읽은 빈칸이 모두 그림에도 있을 때만(Real) 지우지 않는다. PP-OCR 은 대문자 낱말을 정말 나눠 읽기도 한다("T HE")
            internal bool Real;
            internal bool[] Apart;      // 그 가운데 양쪽이 온전한 낱말로 보이는 자리("Marlo Bettarini"). 붙여서 아는 낱말이 될 때만 붙인다
            internal bool[] Camel;      // 그 가운데 소문자 뒤에 대문자가 오는 자리. 빈칸이 옆 글자로 옮겨 가지도 않는다("Kili Tamarind" ↛ "Kil iTamarind")
            internal double Px;         // 글자 크기
            internal double Spread;     // 글자마다 더 벌어진 너비(글자 크기에 대한 비율)
            internal double Usual;      // 글자 사이의 흔한 너비
            internal double Word;       // 읽은 빈칸들의 너비(0 = 모름)
            internal bool Exact;        // 글자마다 덩어리가 하나씩이다

            // e 번째 덩어리 뒤의 빈칸이 낱말 사이의 빈칸에 견줘 얼마나 넓은가(1 = 빈칸 하나). j = 그 뒤에 오는 글자
            internal double Open(int e, int j)
            {
                return ((Starts[e + 1] - Ends[e]) / Px - Spread - Right(Text[j - 1]) - Left(Text[j])) / Space;
            }

            // 이 줄의 다른 빈칸들보다 눈에 띄게 넓은가
            internal bool IsClear(int e)
            {
                int gap = Starts[e + 1] - Ends[e], next = 0;
                for (int k = 0; k + 1 < Starts.Count; k++)
                {
                    int other = Starts[k + 1] - Ends[k];
                    if (other < gap && other > next) next = other;
                }
                return gap >= Math.Max(next, Usual) + Math.Max(2.0, Px * 0.1) || (next == 0 && gap >= Px * 0.3);
            }
        }

        // asRead: 읽은 빈칸 자리에서만 나눈다(그대로도 맞는지 볼 때)
        // seen: 낱말을 빼고 그림하고만 어긋난 정도
        private static string[] Fit(Row row, bool asRead, out List<int> lefts, out List<int> widths, out double seen)
        {
            lefts = widths = null;
            seen = 0;
            string s = row.Text;
            List<int> starts = row.Starts, ends = row.Ends;
            double[] sum = row.Sum;
            double[,] strange = row.Strange;
            bool[] wasCut = row.WasCut;
            double px = row.Px, spread = row.Spread;
            int n = s.Length, r = starts.Count;
            // 낱말 안에 있기에는 넓은 빈칸의 벌점(앞에서부터 더한 값)
            var inner = new double[r];
            for (int k = 0; k + 1 < r; k++)
            {
                double wide = ((starts[k + 1] - ends[k]) / px - spread - 0.11) / Space;
                inner[k + 1] = inner[k] + (wide > 0.35 ? (wide - 0.35) * (wide - 0.35) * 4.0 : 0);
            }
            var cost = new double[n + 1, r + 1];
            var look = new double[n + 1, r + 1];
            var fromChar = new int[n + 1, r + 1];
            var fromRun = new int[n + 1, r + 1];
            for (int i = 0; i <= n; i++) for (int q = 0; q <= r; q++) cost[i, q] = double.MaxValue;
            cost[0, 0] = 0;
            for (int i = 0; i < n; i++)
                for (int q = row.Exact ? i : 0; q < (row.Exact ? i + 1 : r); q++)
                {
                    double soFar = cost[i, q];
                    if (soFar == double.MaxValue) continue;
                    int first = q;
                    int crossed = 0;
                    // 읽지 않은 빈칸을 넣은 자리의 옆은 아는 낱말이거나, 빈칸이 아주 뚜렷해야 한다
                    bool doubtful = i > 0 && !wasCut[i] && !row.IsClear(q - 1);
                    for (int j = i + 1; j <= n && j - i <= MaxWord; j++)
                    {
                        if (asRead && j > i + 1 && wasCut[j - 1]) break;
                        if (asRead && !wasCut[j]) continue;
                        // 숫자·문장 부호 옆의 빈칸은 읽은 그대로 둔다(글자와 글자 사이만 고친다)
                        if (j > i + 1 && wasCut[j - 1] && (row.Keep[j - 1] || (row.Real && row.KeepCaps[j - 1]) || !(IsLetter(s[j - 2]) && IsLetter(s[j - 1])))) break;
                        if (j > i + 1 && row.Apart[j - 1] && !row.Exact) crossed = j - 1;
                        if (j < n && !wasCut[j] && !(IsLetter(s[j - 1]) && IsLetter(s[j]))) continue;
                        double want = (sum[j] - sum[i] - Left(s[i]) - Right(s[j - 1])) * px + spread * px * (j - i - 1);
                        double sigma = px * 0.30 + want * 0.05, slack = sigma * 2.0;
                        if (row.Exact) first = j - 1;
                        else while (first < r && ends[first] - starts[q] < want - slack) first++;
                        for (int e = first; e < (row.Exact ? j : r); e++)
                        {
                            double off = row.Exact ? 0 : ends[e] - starts[q] - want;
                            if (off > slack) break;
                            bool last = e == r - 1;
                            if (last != (j == n)) continue;
                            double c = off * off / (sigma * sigma) + inner[e] - inner[q];
                            bool unclear = doubtful, added = i > 0 && !wasCut[i];
                            // 온전한 낱말 둘을 붙이려면 아는 낱말이 되거나, 빈칸이 바로 옆 글자로 옮겨 간 것이어야 한다("Unstag echanges")
                            bool joined = crossed > 0 && (row.Camel[crossed] || !added || doubtful || crossed - i > 2);
                            if (!last)
                            {
                                double open = row.Open(e, j);
                                int gap = starts[e + 1] - ends[e];
                                // 이만큼 붙어 있으면 낱말 사이가 아니다. 없던 빈칸을 넣을 때는 더 뚜렷하고, 읽은 빈칸만큼 넓어야 한다
                                if (wasCut[j] ? open < 0.35 && gap < row.Usual + Math.Max(1.0, px * 0.065)
                                    : open < 0.6 || gap < row.Usual + Math.Max(1.0, px * 0.065) || gap * 5 < row.Word * 3) continue;
                                if (open < 1) c += (1 - open) * (1 - open) * 2.0;
                                if (!wasCut[j])
                                {
                                    added = true;
                                    if (!row.IsClear(e)) unclear = true;
                                    else if (crossed > 0 && !row.Camel[crossed] && j - crossed <= 2) joined = false;
                                }
                            }
                            if (strange[i, j - i] < 0) strange[i, j - i] = Strangeness(s.Substring(i, j - i));
                            double odd = strange[i, j - i];
                            if (!asRead && (odd > 0.3 ? joined || unclear || (added && j - i < 5 && CountLetters(s.Substring(i, j - i)) < 3) : odd == Rare && unclear)) continue;
                            if (added && j - i == 1) c += 0.5;
                            double image = look[i, q] + c;
                            c += soFar + strange[i, j - i] - (wasCut[j] ? 0.2 : 0);
                            if (c < cost[j, e + 1]) { cost[j, e + 1] = c; look[j, e + 1] = image; fromChar[j, e + 1] = i; fromRun[j, e + 1] = q; }
                        }
                        if (first >= r) break;
                    }
                }
            if (cost[n, r] == double.MaxValue) return null;
            seen = look[n, r];
            var parts = new List<string>();
            var words = new List<int>();
            lefts = new List<int>();
            widths = new List<int>();
            for (int i = n, q = r; i > 0; )
            {
                int pi = fromChar[i, q], pq = fromRun[i, q];
                parts.Insert(0, s.Substring(pi, i - pi));
                lefts.Insert(0, starts[pq]);
                widths.Insert(0, ends[q - 1] - starts[pq]);
                if (pq > 0) words.Add(starts[pq] - ends[pq - 1]);
                i = pi;
                q = pq;
            }
            if (asRead && words.Count > 0)
            {
                words.Sort();
                row.Word = words[(words.Count - 1) / 2];
            }
            return parts.ToArray();
        }

        private const double Rare = 0.05;       // 사전에는 있지만 드문 짧은 낱말("Ari", "ana")

        private static bool IsCommon(string token)
        {
            for (int i = 0; i < token.Length; )
            {
                if (!IsLetter(token[i])) { i++; continue; }
                int j = i;
                while (j < token.Length && IsLetter(token[j])) j++;
                float score;
                if (j - i > 2 && j - i < 7 && OcrTextFixer.Knows(token.Substring(i, j - i), out score) && score < OcrTextFixer.MinPartScore) return false;
                i = j;
            }
            return true;
        }

        // 아는 낱말 0, 모르는 낱말은 길수록 크다(모르는 낱말 둘을 하나로 붙인다고 크게 좋아지지는 않게)
        private static double Strangeness(string token)
        {
            int letters = CountLetters(token);
            if (letters == 0) return 0;
            int known = KnownLetters(new[] { token });
            if (known == letters) return IsCommon(token) ? 0 : Rare;
            if (Repair(token, false) != token) return 0.3;
            return 0.6 + 0.1 * (letters - known);
        }
    }
}