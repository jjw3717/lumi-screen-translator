using System;
using System.Collections.Generic;
using System.Text;

namespace Lumi
{
    // v5.3.43 재번역 막기 (흔들린 글자 같은 글로 보기)
    //  글자 읽기(OCR)는 같은 줄을 읽어도 띄어쓰기·대소문자·I/l/1·문장부호가 조금씩 달라진다 ("06:33 Kolkata" ↔ "06:33Kolkata").
    //  번역 기억은 글자가 완전히 같아야 꺼내져서, 이런 흔들림마다 새 번역이 돌고 번역 글자가 바뀌며 깜빡였다.
    //  여기서는 "읽기 흔들림으로만 다른 두 글"을 같은 글로 본다. 진짜 바뀐 글은 놓치지 않게 아래 규칙을 지킨다.
    //   - 숫자가 하나라도 다르면 늘 다른 글 ("3 hours ago" → "4 hours ago", "3.5" → "35")
    //   - 낱말 사이 작은따옴표는 남김 ("can" ↔ "can't" 는 다른 글)
    //   - 글자 1~2개 틀린 낱말은, 새 쪽 낱말이 영어 어휘에 없을 때만 흔들림으로 봄 ("cornments" → "comments" 로 봄,
    //     "modem" ↔ "modern" 처럼 둘 다 있는 낱말이면 다른 글)
    internal static class OcrJitter
    {
        // 설정 '흔들린 글자 재번역 막기' (기본 켬). 끄면 예전처럼 글자가 완전히 같을 때만 번역 기억을 씀
        internal static volatile bool Enabled = true;

        // 번역 기억에서 최근에 쓴 몇 개까지 견줘 볼지 (최근 화면의 줄들만 보면 됨)
        internal const int RecentScanLimit = 320;

        private const char ConfusableMark = '\u0001'; // I · l · 1 · | 를 한 글자로 묶은 표시

        // 흔들림을 지운 열쇠: 띄어쓰기 없앰, 대소문자 무시, I/l/1/| 묶음, 숫자 사이가 아닌 문장부호 없앰
        internal static string NoiseKey(string text)
        {
            return NoiseKey(text, true);
        }

        internal static string NoiseKey(string text, bool foldCase)
        {
            return NoiseKey(text, foldCase, false);
        }

        // dropLoneBars: 앞뒤가 띄어진 홀로 선 | · I · l 을 아예 뺀다 ("18 hours ago | 487 comments" ↔ "18 hours ago 487 comments")
        internal static string NoiseKey(string text, bool foldCase, bool dropLoneBars)
        {
            if (string.IsNullOrEmpty(text)) return "";
            var sb = new StringBuilder(text.Length + 1);
            // 대괄호로 묶은 말("[Solved]")은 번역에도 대괄호가 남으므로 맨 낱말과 다른 글이다. 한쪽 괄호만 읽혀도 같은 글로 본다
            if (text.IndexOf('[') >= 0 || text.IndexOf(']') >= 0)
                for (int i = 0; i < text.Length; i++)
                    if ((text[i] == '[' && LetterAt(text, i + 1)) || (text[i] == ']' && LetterAt(text, i - 1))) { sb.Append('['); break; }
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (char.IsWhiteSpace(c)) continue;
                if (dropLoneBars && (c == '|' || c == 'I' || c == 'l') &&
                    (i == 0 || char.IsWhiteSpace(text[i - 1])) && (i == text.Length - 1 || char.IsWhiteSpace(text[i + 1])))
                    continue;
                if (c == '’' || c == '‘' || c == '`' || c == '´') c = '\'';
                if (c == 'I' || c == 'l' || c == '1' || c == '|') { sb.Append(ConfusableMark); continue; }
                if (char.IsLetter(c)) { sb.Append(foldCase ? char.ToLowerInvariant(c) : c); continue; }
                if (char.IsNumber(c)) { sb.Append(c); continue; }   // ½ ² ① Ⅳ 도 수다
                // 숫자 바로 뒤의 ' 와 " 는 피트와 인치다(6" 와 6'). 앞에 짝이 되는 따옴표가 있으면 묶는 따옴표로 본다
                if ((c == '\'' || c == '"' || c == '\u201D') && i > 0 && char.IsDigit(text[i - 1]) && text.IndexOfAny(new[] { '"', '\'', '\u201C', '\u2018', '\u201D', '\u2019' }) >= i) { sb.Append(c == '\u201D' ? '"' : c); continue; }
                if (c == '\'')
                {
                    // 낱말 사이 작은따옴표(can't, it's)는 뜻을 바꾸므로 남긴다. 따옴표로 쓴 것은 지운다
                    if (LetterAt(text, i - 1) && LetterAt(text, i + 1)) sb.Append(c);
                    continue;
                }
                // 숫자에 붙은 부호는 값이 바뀌므로 남긴다 ("3.5", "1,200", "06:33", "-5", "50%", "$3")
                bool digitBefore = DigitNear(text, i, -1);
                bool digitAfter = DigitNear(text, i, +1);
                if ((c == '.' || c == ',' || c == ':' || c == '/') && digitBefore && digitAfter) { sb.Append(c); continue; }
                bool moneyAfter = i + 2 < text.Length && "$€£¥₩".IndexOf(text[i + 1]) >= 0 && char.IsDigit(text[i + 2]);     // "-$500"
                if ((c == '-' || c == '+' || c == '−' || c == '–') && (digitAfter || moneyAfter)) { sb.Append(c == '−' || c == '–' ? '-' : c); continue; }
                // 돈·백분율 기호도 번역에 남는다: "Price ($)" 와 "Price", "$value" 와 "Value" 는 다른 글이다. 띄어쓰기만 다른 "50 %" 와 "50%" 는 같다
                if (c == '$' || c == '%' || c == '€' || c == '£' || c == '¥' || c == '₩') { sb.Append(c); continue; }
                // 글자 바로 뒤의 + 와 # (C++, C#), 숫자 앞의 부등호는 뜻을 바꾼다
                if ((c == '+' || c == '#') && i > 0 && (LetterAt(text, i - 1) || text[i - 1] == '+')) { sb.Append(c); continue; }
                if ((c == '<' || c == '>' || c == '≤' || c == '≥' || c == '±' || c == '≈' || c == '×' || c == '≠') && (digitAfter || (i + 2 < text.Length && text[i + 1] == ' ' && char.IsDigit(text[i + 2])))) { sb.Append(c); continue; }
                // 숫자 앞에 띄어 쓴 + -: "size + 1" 과 "size - 1" 은 다른 글이다
                if ((c == '+' || c == '-') && i > 0 && text[i - 1] == ' ' && i + 2 < text.Length && text[i + 1] == ' ' && char.IsDigit(text[i + 2])) { sb.Append(c); continue; }
                // 그 밖의 문장부호·기호(. , ! ? : ; " ( ) - … · •)는 흔들림으로 보고 지운다
            }
            return sb.ToString();
        }

        private static bool LetterAt(string s, int i)
        {
            return i >= 0 && i < s.Length && char.IsLetter(s[i]);
        }

        // 띄어쓰기를 건너뛰지 않고 바로 옆 글자가 숫자인지
        private static bool DigitNear(string s, int i, int dir)
        {
            int j = i + dir;
            return j >= 0 && j < s.Length && char.IsDigit(s[j]);
        }

        private static string Digits(string s)
        {
            var sb = new StringBuilder();
            foreach (char c in s) if (char.IsDigit(c)) sb.Append(c);
            return sb.ToString();
        }

        private static string LettersLower(string s)
        {
            var sb = new StringBuilder(s.Length);
            foreach (char c in s) if (char.IsLetter(c)) sb.Append(char.ToLowerInvariant(c));
            return sb.ToString();
        }

        // 새로 읽은 글(fresh)이 예전 글(known)의 읽기 흔들림인지. 두 글 모두 번역 기억 열쇠 꼴(띄어쓰기 하나로 줄임)이면 됨
        internal static bool IsJitterOf(string fresh, string known)
        {
            if (string.IsNullOrEmpty(fresh) || string.IsNullOrEmpty(known)) return false;
            return IsJitterOf(new Sig(fresh), new Sig(known));
        }

        // 한 글의 비교용 모양을 한 번만 만들어 둔다 (번역 기억 항목마다 붙여 두어 견줄 때마다 다시 만들지 않음)
        internal sealed class Sig
        {
            internal readonly string Text;   // 번역 기억 열쇠 꼴 글
            internal readonly string Key;    // 흔들림 지운 열쇠
            internal readonly string BarKey; // 홀로 선 | · I · l 까지 뺀 열쇠
            internal readonly string Digits; // 1 을 뺀 숫자들
            internal readonly int Tokens;    // 낱말 수
            internal readonly string Marks;  // 뜻을 바꾸는 기호들

            internal Sig(string text)
            {
                Text = text ?? "";
                Key = NoiseKey(Text);
                BarKey = NoiseKey(Text, true, true);
                Digits = DigitsNo1(Text);
                Marks = MarksOf(Text);
                int t = Text.Length == 0 ? 0 : 1;
                for (int i = 0; i < Text.Length; i++) if (Text[i] == ' ') t++;
                Tokens = t;
            }
        }

        // 뜻을 바꾸는 기호("▲ 5%" 와 "▼ 5%", "≤ 50" 과 "≥ 50"). 한쪽에서 기호를 놓친 것은 읽기 흔들림으로 보고, 둘 다 있는데 다르면 다른 글이다
        private const string MeaningMarks = "±≥≤≠≈×÷▲▼△▽↑↓←→↗↘↖↙㎡㎥☑☐✓✔✗✘★☆♂♀′″";
        private static string MarksOf(string s)
        {
            StringBuilder sb = null;
            foreach (char c in s) if (c > '~' && MeaningMarks.IndexOf(c) >= 0) (sb ?? (sb = new StringBuilder())).Append(c);
            return sb == null ? "" : sb.ToString();
        }

        internal static bool IsJitterOf(Sig fresh, Sig known)
        {
            if (fresh.Marks.Length > 0 && known.Marks.Length > 0 && !string.Equals(fresh.Marks, known.Marks, StringComparison.Ordinal)) return false;
            if (fresh.Text.Length == 0 || known.Text.Length == 0) return false;
            if (string.Equals(fresh.Text, known.Text, StringComparison.Ordinal)) return true;
            // 글머리 점까지 읽은 글과 점 없이 읽은 글은 번역을 나눠 쓰지 않는다(점이 두 번 나오거나 빠진다)
            if (fresh.Text.StartsWith("• ", StringComparison.Ordinal) != known.Text.StartsWith("• ", StringComparison.Ordinal)) return false;
            // 숫자가 다르면 늘 다른 글 (1 은 I·l 과 헷갈려 묶으므로 숫자 비교에서도 같이 봄)
            if (!string.Equals(fresh.Digits, known.Digits, StringComparison.Ordinal)) return false;
            if (fresh.Key.Length == 0 || known.Key.Length == 0) return false;
            if (string.Equals(fresh.Key, known.Key, StringComparison.Ordinal))
            {
                // 아주 짧은 글(4자 미만)은 대소문자가 뜻을 바꿀 수 있어 대소문자까지 같아야 함 ("US" ↔ "us", "Up" ↔ "up")
                if (fresh.Key.Length >= 4) return true;
                return string.Equals(NoiseKey(fresh.Text, false), NoiseKey(known.Text, false), StringComparison.Ordinal);
            }
            // 칸 나눔 막대(|)가 읽혔다 말았다 하는 경우
            if (fresh.BarKey.Length >= 6 && string.Equals(fresh.BarKey, known.BarKey, StringComparison.Ordinal)) return true;
            if (fresh.Tokens != known.Tokens || fresh.Tokens < 3) return false;
            return IsTypoJitter(fresh.Text, known.Text);
        }

        // 두 글이 서로의 흔들림인지 (어느 쪽이 먼저 읽혔든)
        internal static bool AreJitter(string a, string b)
        {
            return IsJitterOf(a, b) || IsJitterOf(b, a);
        }

        internal static bool AreJitter(Sig a, Sig b)
        {
            return IsJitterOf(a, b) || IsJitterOf(b, a);
        }

        // 얼마나 바르게 읽혔는지 점수 (흔들림끼리 견줄 때만 씀).
        //  어휘에 있는 낱말이 많을수록, I/l/1/| 가 앞뒤 글자와 어울릴수록 높고, "wcAg"·"DOcS" 같은 뒤섞인 대소문자는 깎는다.
        //  새로 읽은 글이 더 높으면 새로 번역하고 그다음부터 그 번역을 쓴다 ("Ask Al" 을 먼저 번역했어도 "Ask AI" 가 읽히면 바로잡음)
        internal static int Quality(string text)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            int score = 0;
            float dummy;
            foreach (string token in text.Split(' '))
            {
                if (token.Length == 0) continue;
                string letters = LettersLower(token);
                if (letters.Length >= 1 && OcrTextFixer.VocabCount > 0 && OcrTextFixer.TryGetScore(letters, out dummy)) score += 2;
                for (int i = 0; i < token.Length; i++)
                {
                    char c = token[i];
                    char prev = i > 0 ? token[i - 1] : ' ';
                    char next = i + 1 < token.Length ? token[i + 1] : ' ';
                    if (c == 'I' && (token.Length == 1 || char.IsUpper(prev) || char.IsUpper(next))) score++;
                    else if (c == 'l' && (char.IsLower(prev) || char.IsLower(next))) score++;
                    else if (c == '1' && (token.Length == 1 || char.IsDigit(prev) || char.IsDigit(next) || next == '.')) score++;
                    else if (c == '|' && token.Length == 1) score++;
                    // 소문자 사이에 낀 대문자 하나·대문자 사이에 낀 소문자 하나 (wcAg, DOcS, sQLite)
                    if (char.IsLetter(prev) && char.IsLetter(next) && char.IsLetter(c))
                    {
                        if (char.IsUpper(c) && char.IsLower(prev) && char.IsLower(next) && i >= 2) score--;
                        else if (char.IsLower(c) && char.IsUpper(prev) && char.IsUpper(next)) score--;
                    }
                }
            }
            return score;
        }

        private static string DigitsNo1(string s)
        {
            var sb = new StringBuilder();
            foreach (char c in s) if (char.IsDigit(c) && c != '1') sb.Append(c);
            return sb.ToString();
        }

        // 앞머리만 붙어 뜻이 뒤집히는 낱말인가(unsaved ← saved, inactive ← active, reopened ← opened)
        private static bool OppositeForm(string longer, string shorter)
        {
            if (longer.Length <= shorter.Length || !longer.EndsWith(shorter, StringComparison.Ordinal)) return false;
            string p = longer.Substring(0, longer.Length - shorter.Length);
            return p == "un" || p == "in" || p == "im" || p == "ir" || p == "il" || p == "non" || p == "dis" || p == "de" || p == "re" || p == "mis";
        }

        // 낱말 1~2개만 글자 1~2개 틀린 경우 (예: "Fixed 2 cornments" ← "Fixed 2 comments")
        private static bool IsTypoJitter(string fresh, string known)
        {
            if (OcrTextFixer.VocabCount == 0) return false; // 어휘가 없으면 판단하지 않음
            if (Math.Abs(fresh.Length - known.Length) > 4) return false;
            string[] fa = fresh.Split(' ');
            string[] ka = known.Split(' ');
            if (fa.Length != ka.Length || fa.Length < 3) return false; // 짧은 단추 글은 건드리지 않음
            int allowed = fa.Length >= 8 ? 2 : 1;
            int differ = 0;
            for (int i = 0; i < fa.Length; i++)
            {
                string nf = NoiseKey(fa[i]), nk = NoiseKey(ka[i]);
                if (string.Equals(nf, nk, StringComparison.Ordinal)) continue;
                if (++differ > allowed) return false;
                if (!string.Equals(Digits(fa[i]), Digits(ka[i]), StringComparison.Ordinal)) return false;
                string lf = LettersLower(fa[i]);
                string lk = LettersLower(ka[i]);
                if (lf.Length < 4 || lk.Length < 4) return false;
                float score;
                if (OcrTextFixer.TryGetScore(lf, out score)) return false; // 새 낱말이 진짜 낱말이면 진짜 바뀐 글로 봄
                if (!OcrTextFixer.TryGetScore(lk, out score)) return false; // 예전 낱말은 진짜 낱말이어야 함
                if (OppositeForm(lf, lk) || OppositeForm(lk, lf)) return false;                       // saved ↔ unsaved 는 반대말
                if (i > 0 && char.IsUpper(fa[i][0]) && char.IsUpper(ka[i][0]) && !char.IsUpper(ka[i][ka[i].Length - 1])) return false; // 문장 속 이름 Marta ↔ Maria
                int dist = TextFilters.EditDistance(nf, nk);
                if (dist > 2 || dist * 3 > Math.Max(nf.Length, nk.Length)) return false;
            }
            return differ > 0;
        }
    }
}
