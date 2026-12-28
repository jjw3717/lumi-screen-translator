using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Tesseract;

namespace Lumi
{
    // v5.3.40 정밀 읽기에 쓰는 영어 낱말 사전.
    //  새로 받는 파일 없이 이미 PC 에 있는 것으로 만든다:
    //   - 내장 Bergamot 번역기의 영어 어휘(engine\srcvocab.enko.spm, OcrTextFixer 가 읽어 둔 것)
    //   - 용어집(glossary.tsv, user-glossary.tsv)·문맥 사전(dict\*.tsv)·문구집(phrases.tsv 등)의 영어 쪽 낱말
    internal static class OcrWords
    {
        private static volatile HashSet<string> extra;
        private static readonly object initLock = new object();
        private static readonly HashSet<string> TwoLetter = new HashSet<string>(StringComparer.Ordinal)
        {
            "a", "i", "an", "as", "at", "be", "by", "do", "go", "he", "if", "in", "is", "it", "me", "my", "no", "of", "on", "or",
            "so", "to", "up", "us", "we", "am", "ok", "pm", "vs", "id", "tv", "uk", "eu", "ai", "ui", "os", "io", "hr", "oh", "hi"
        };
        private static readonly string[] Suffixes = { "'s", "’s", "s", "es", "ed", "d", "ing", "ly", "er", "est", "ers", "ings" };
        private static readonly Regex NumberShape = new Regex(@"^[#$€£₩~≈<>+\-]?\d[\d,.:/%\-–x]*(st|nd|rd|th|px|pt|em|ms|kb|mb|gb|tb|km|cm|mm|kg|hz|k|m|b|s|h|d|x|°c|°f|%)?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly char[] PartSeparators = { '-', '/', '–', '—', '_', '+', '&', '=', ':', '.', ',', '(', ')', '[', ']', '"', '\'', '’', '‘', '“', '”' };

        private static readonly Regex Contraction = new Regex(@"['’](?:s|t|re|ve|ll|d|m)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly HashSet<string> NegStems = new HashSet<string>(StringComparer.Ordinal)
        {
            "don", "won", "can", "didn", "doesn", "isn", "aren", "wasn", "weren", "hasn", "haven", "hadn", "couldn", "wouldn", "shouldn", "ain"
        };
        internal static int ExtraCount { get { HashSet<string> e = extra; return e == null ? 0 : e.Count; } }

        internal static void Init(string appDirectory, string dataDirectory)
        {
            lock (initLock)
            {
                if (extra != null) return;
                var set = new HashSet<string>(StringComparer.Ordinal);
                var files = new List<string>();
                try
                {
                    foreach (string name in new[] { "glossary.tsv", "user-glossary.tsv", "phrases.tsv", "panel-phrases.tsv", "user-phrases.tsv" })
                    {
                        if (!string.IsNullOrEmpty(appDirectory)) files.Add(Path.Combine(appDirectory, name));
                        if (!string.IsNullOrEmpty(dataDirectory)) files.Add(Path.Combine(dataDirectory, name));
                    }
                    string dictDir = string.IsNullOrEmpty(appDirectory) ? null : Path.Combine(appDirectory, "dict");
                    if (dictDir != null && Directory.Exists(dictDir)) files.AddRange(Directory.GetFiles(dictDir, "*.tsv"));
                }
                catch { }
                foreach (string file in files)
                {
                    try
                    {
                        if (!File.Exists(file)) continue;
                        foreach (string raw in File.ReadAllLines(file, Encoding.UTF8))
                        {
                            string line = raw.TrimStart('#', ' ', '﻿');
                            int tab = line.IndexOf('\t');
                            string english = tab > 0 ? line.Substring(0, tab) : "";
                            foreach (Match m in Regex.Matches(english, "[A-Za-z]{2,}"))
                                set.Add(m.Value.ToLowerInvariant());
                        }
                    }
                    catch { }
                }
                extra = set;
            }
        }

        // 낱말 하나(문장부호 없이, 소문자)가 사전에 있는가
        private static bool WordKnown(string lower)
        {
            if (lower.Length == 0) return false;
            if (lower.Length == 1) return lower == "a" || lower == "i";
            if (lower.Length == 2) return TwoLetter.Contains(lower);
            HashSet<string> e = extra;
            if (e != null && e.Contains(lower)) return true;
            float score;
            if (OcrTextFixer.TryGetScore(lower, out score)) return lower.Length >= 4 || score >= -11.5f;
            return false;
        }

        private static bool WordOrInflectionKnown(string lower)
        {
            if (WordKnown(lower)) return true;
            foreach (string suffix in Suffixes)
            {
                if (lower.Length - suffix.Length < 3 || !lower.EndsWith(suffix, StringComparison.Ordinal)) continue;
                string stem = lower.Substring(0, lower.Length - suffix.Length);
                if (WordKnown(stem) || WordKnown(stem + "e")) return true;
                if (suffix == "es" && stem.EndsWith("i", StringComparison.Ordinal) && WordKnown(stem.Substring(0, stem.Length - 1) + "y")) return true;
                if (stem.Length >= 4 && stem[stem.Length - 1] == stem[stem.Length - 2] && WordKnown(stem.Substring(0, stem.Length - 1))) return true;
            }
            return false;
        }

        // 화면에 나온 낱말 하나(문장부호가 붙어 있어도 됨)가 '있을 법한 낱말'인가:
        //  사전에 있는 영어 낱말, 그 변화형, 숫자 꼴, 또는 그런 조각을 - / . 로 이은 것
        internal static bool IsKnown(string token)
        {
            if (string.IsNullOrEmpty(token)) return false;
            string core = token.Trim('.', ',', ';', ':', '!', '?', '(', ')', '[', ']', '"', '\'', '|', '<', '>', '“', '”', '‘', '’', '…', '*');
            if (core.Length == 0) return false;
            if (NumberShape.IsMatch(core)) return true;
            // 줄임말: don't → 앎, it's → it, I'll → I
            Match cm = Contraction.Match(core);
            if (cm.Success && NegStems.Contains(core.Substring(0, cm.Index).ToLowerInvariant())) return true;
            if (cm.Success && cm.Index > 0) core = core.Substring(0, cm.Index);
            string[] parts = core.Split(PartSeparators, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return false;
            foreach (string part in parts)
            {
                bool allDigits = true, allLetters = true;
                foreach (char ch in part)
                {
                    if (!(ch >= '0' && ch <= '9')) allDigits = false;
                    if (!((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z'))) allLetters = false;
                }
                if (allDigits) continue;
                if (!allLetters) return false;
                if (!WordOrInflectionKnown(part.ToLowerInvariant())) return false;
            }
            return true;
        }

        internal static bool AllKnown(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            foreach (string token in text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                bool hasAlnum = false;
                foreach (char ch in token) if (char.IsLetterOrDigit(ch)) { hasAlnum = true; break; }
                if (hasAlnum && !IsKnown(token)) return false;
            }
            return true;
        }
    }

    // v5.3.40 정밀 읽기
    //  ⓐ 두 엔진(PP-OCR 과 내장 Tesseract)이 같은 화면을 따로 읽은 결과를 줄 자리로 묶는다.
    //  ⓑ 한 묶음에서 다른 엔진이 훨씬 많이 '사전에 있는 낱말'로 읽었으면(지금 엔진이 줄을 뭉개거나 잘라 읽음) 그 줄을 다른 엔진 것으로
    //     통째로 바꾸고, 지금 엔진이 놓친 줄은 다른 엔진 것으로 채운다.
    //  ⓒ 줄 자리가 맞는 묶음은 글자 단위로 맞춰 보고, 다르게 읽은 낱말(수상한 낱말)만 본다. 생김새로 정해지는 것(대소문자·I/l·빈칸)은
    //     바로 정하고, 나머지는 그 줄을 잘라 진하게·크게 만들어 고정밀 Tesseract 모델(tessdata\best)로 다시 읽어 고른다(Decide 의 설명 참고).
    //     숫자가 달라지는 낱말은 다시 읽어 확인된 경우에만 바꾼다.
    //  ⓓ 이메일·주소·하이픈 낱말이 빈칸으로 끊긴 것은 생김새 규칙으로 잇는다(아주 뚜렷한 경우만).
    //  ⓑ 에서 가져온 줄 말고는 줄 자리(Area)를 지금 엔진의 것 그대로 쓴다 → 문단 묶기·번역 흐름은 그대로.
    //  문턱과 규칙은 2026-11-29 정답 사이트 33곳(낱말 7,921개)·기존 10곳(519개)으로 정했다(사용법.md v5.3.40 절).
    internal static class PreciseReader
    {
        internal static int BudgetMs = 250;          // 수상한 줄 다시 읽기를 새로 시작해도 되는 시간(한 번 읽기). 이 뒤에는 읽던 줄만 마친다
        internal static int MaxRereadLines = 24;     // 한 번에 다시 읽을 최대 줄 수(고정밀 Tesseract)
        // PP-OCR 로 다시 읽기는 비싸다(2026-11-29 실측, Radeon 780M: 한 번 부르는 데 약 65ms + 줄 토막 하나에 약 35ms) → 조금만
        internal static int MaxPaddleLines = 5;      // PP-OCR 로 다시 읽을 최대 줄 수
        internal static int MaxPaddlePieces = 7;     // PP-OCR 로 다시 읽을 최대 토막 수(긴 줄은 여러 토막)
        internal static bool UseBestReread = true;   // 고정밀 Tesseract 로 다시 읽기
        // PP-OCR 로 키운 줄 그림 다시 읽기: 기본 끔. 실측(Radeon 780M)으로 한 번 부르는 데 약 65ms + 줄 토막 하나에 약 35ms 라
        //  5줄만 읽어도 0.2~0.45초가 들고, 얻는 것은 고정밀 Tesseract 다시 읽기와 비슷했다(33곳에서 낱말 +29 대 +28).
        internal static bool UsePaddleReread = false;
        internal static bool AddMissingLines = true; // 처음 읽은 엔진이 통째로 놓친 줄을 다른 엔진 것으로 채움
        internal static bool JoinSymbols = true;     // 이메일·주소·하이픈 낱말 잇기

        // 시험용 집계
        internal static string LastStat = "";
        internal static long LastMs;
        internal static int LastUnits, LastChanged, LastRereadLines, LastAdded, LastJoined;
        internal static List<string> DebugLog = null; // null 이 아니면 판단 기록을 쌓는다(시험용)
        // 설정 창 말풍선(실측 숫자는 사용법.md v5.3.40 절)
        // v6.0.1: PP-OCR 로 읽을 때는 v6.0.0 부터 맞춰 보지 않으므로(혼자 읽기) 그 내용을 적고, 맞지 않게 된 PP-OCR 쪽 옛 값은 뺀다
        internal const string SettingTip = "내장 Tesseract 로 읽을 때 PP-OCR 로도 화면을 함께 읽어 맞춰 봄. 한쪽이 뭉개거나 놓친 줄은 다른 쪽 것으로 채우고, 서로 다르게 읽은 낱말은 고정밀 모델로 다시 읽어 고름.\n" +
            "2026-11 실측(사이트 33곳 낱말 7,921개): Tesseract 82.1%→92.7%, 화면 한 장 +0.2~0.35초, 메모리 +0.95GB.\n" +
            "메모리 12GB 미만 PC 와 PP-OCR 이 CPU 로 도는 PC 에서는 켜도 쓰지 않음.\n" +
            "PP-OCR 로 읽을 때는 v6.0.0 부터 맞춰 보지 않고 혼자 읽음(긴 줄 나눠 읽기 뒤로 혼자 읽은 결과가 더 낫고, 내장 엔진을 기다리는 1초 남짓이 없어짐).";

        private static readonly Regex Digits = new Regex(@"\d+", RegexOptions.Compiled);
        private static readonly char[] Space = { ' ' };

        // ── 글자 단위 맞춰 보기 ─────────────────────────────────────────────
        internal sealed class Unit
        {
            internal int AStart, AEnd;   // a 글 안의 자리 [AStart, AEnd)
            internal string A, B;        // 서로 대응하는 조각(둘 다 앞뒤 빈칸 없음, 비어 있을 수 있음)
        }

        // 두 글을 글자 단위로 맞추고, 두 글 모두 빈칸인 자리에서 끊어 조각(Unit)으로 나눈다.
        // 조각 안에서 한쪽에만 빈칸이 있으면(낱말이 끊기거나 붙음) 그 낱말들이 한 조각으로 묶인다.
        internal static List<Unit> AlignUnits(string a, string b)
        {
            var units = new List<Unit>();
            if (a == null) a = "";
            if (b == null) b = "";
            int n = a.Length, m = b.Length;
            if (n > 600 || m > 600) return null; // 너무 긴 줄은 맞춰 보지 않는다
            var cost = new int[n + 1, m + 1];
            for (int i = 1; i <= n; i++) cost[i, 0] = i * 2;
            for (int j = 1; j <= m; j++) cost[0, j] = j * 2;
            for (int i = 1; i <= n; i++)
            {
                char ca = a[i - 1];
                for (int j = 1; j <= m; j++)
                {
                    int best = cost[i - 1, j - 1] + SubCost(ca, b[j - 1]);
                    int del = cost[i - 1, j] + 2; if (del < best) best = del;
                    int ins = cost[i, j - 1] + 2; if (ins < best) best = ins;
                    cost[i, j] = best;
                }
            }
            // 거꾸로 따라가며 짝(ia, ib)을 만든다 (-1 = 그쪽에 없음)
            var pairs = new List<int[]>(n + m);
            int x = n, y = m;
            while (x > 0 || y > 0)
            {
                if (x > 0 && y > 0 && cost[x, y] == cost[x - 1, y - 1] + SubCost(a[x - 1], b[y - 1])) { pairs.Add(new[] { x - 1, y - 1 }); x--; y--; }
                else if (x > 0 && cost[x, y] == cost[x - 1, y] + 2) { pairs.Add(new[] { x - 1, -1 }); x--; }
                else { pairs.Add(new[] { -1, y - 1 }); y--; }
            }
            pairs.Reverse();
            int aFrom = 0, bFrom = 0;
            foreach (int[] p in pairs)
            {
                if (p[0] >= 0 && p[1] >= 0 && a[p[0]] == ' ' && b[p[1]] == ' ')
                {
                    AddUnit(units, a, b, aFrom, p[0], bFrom, p[1]);
                    aFrom = p[0] + 1; bFrom = p[1] + 1;
                }
            }
            AddUnit(units, a, b, aFrom, n, bFrom, m);
            return units;
        }

        private static int SubCost(char p, char q)
        {
            if (p == q) return 0;
            if (p == ' ' || q == ' ') return 3;                         // 빈칸과 글자를 맞추는 것은 비싸게(낱말 경계가 잘 맞도록)
            if (char.ToLowerInvariant(p) == char.ToLowerInvariant(q)) return 1;
            return 2;
        }

        private static void AddUnit(List<Unit> units, string a, string b, int aFrom, int aTo, int bFrom, int bTo)
        {
            while (aFrom < aTo && a[aFrom] == ' ') aFrom++;
            while (aTo > aFrom && a[aTo - 1] == ' ') aTo--;
            while (bFrom < bTo && b[bFrom] == ' ') bFrom++;
            while (bTo > bFrom && b[bTo - 1] == ' ') bTo--;
            if (aFrom == aTo && bFrom == bTo) return;
            units.Add(new Unit { AStart = aFrom, AEnd = aTo, A = a.Substring(aFrom, aTo - aFrom), B = b.Substring(bFrom, bTo - bFrom) });
        }

        // a 글의 [start, end) 자리에 대응하는 b 쪽 글자(조각 경계가 딱 맞을 때만). 못 구하면 null
        internal static string Project(List<Unit> units, int start, int end)
        {
            if (units == null || start >= end) return null;
            var parts = new List<string>();
            int covered = start;
            bool began = false;
            foreach (Unit u in units)
            {
                if (u.AStart == u.AEnd)
                {
                    // b 쪽에만 있는 글자: 자리 안쪽에 끼어 있을 때만 이 조각의 것으로 친다
                    if (u.AStart > start && u.AStart < end && u.B.Length > 0) parts.Add(u.B);
                    continue;
                }
                if (u.AEnd <= start) continue;
                if (u.AStart >= end) break;
                if (u.AStart < start || u.AEnd > end) return null; // 경계가 어긋남(이웃 낱말과 붙어 읽힘)
                began = true;
                if (u.B.Length > 0) parts.Add(u.B);
                covered = u.AEnd;
            }
            if (!began || covered != end) return null;
            return string.Join(" ", parts);
        }

        // ── 판단 ────────────────────────────────────────────────────────────
        private static string DigitKey(string s)
        {
            return string.Join(",", Digits.Matches(s ?? "").Cast<Match>().Select(m => m.Value));
        }

        private static bool HasAlnum(string s)
        {
            foreach (char ch in s) if (char.IsLetterOrDigit(ch)) return true;
            return false;
        }

        private static int AlnumCount(string s)
        {
            int n = 0;
            foreach (char ch in s) if (char.IsLetterOrDigit(ch)) n++;
            return n;
        }

        private static string OnlyAlnum(string s)
        {
            var sb = new StringBuilder(s.Length);
            foreach (char ch in s) if (char.IsLetterOrDigit(ch)) sb.Append(ch);
            return sb.ToString();
        }

        // 헷갈리기 쉬운 글자(I l 1 | !)를 한 글자로 본 모양
        private static string LookAlike(string s)
        {
            var sb = new StringBuilder(s.Length);
            foreach (char ch in s) sb.Append(ch == 'I' || ch == 'l' || ch == '1' || ch == '|' || ch == '!' ? 'l' : ch);
            return sb.ToString();
        }

        // 다른 엔진만 읽은 낱말을 끼워 넣어도 되는가(사전에 있거나 숫자 꼴이고, 아이콘 조각처럼 생기지 않음)
        private static bool GoodToInsert(string text, float otherConf)
        {
            if (otherConf < 85f) return false;
            string[] tokens = text.Split(Space, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0 || tokens.Length > 6) return false;
            foreach (string token in tokens)
            {
                if (!HasAlnum(token)) continue;
                if (!OcrWords.IsKnown(token)) return false;
                string core = token.Trim('.', ',', ';', ':', '!', '?', '(', ')', '[', ']', '"', '\'');
                if (core.Length == 1 && !(core == "a" || core == "A" || core == "I" || char.IsDigit(core[0]))) return false;
            }
            return true;
        }

        // 조각 하나를 무엇으로 읽을지 고른다.
        //  b = 처음 읽은 엔진(지금 모드), o = 다른 엔진,
        //  rTess = 그 줄을 진하게·크게 만들어 고정밀 Tesseract 로 다시 읽은 것, rPaddle = 같은 그림을 PP-OCR 로 다시 읽은 것(기본으로는 쓰지 않음). 없으면 null
        //  같은 계열끼리는 같은 버릇으로 틀리므로(실측), '계열이 다른 둘이 같게 읽었는가'를 가장 믿는다.
        //   - Tesseract 모드: 고정밀 Tesseract 가 PP-OCR 과 같게 읽으면 PP-OCR 것으로 바꾼다.
        //   - PP-OCR 모드: Tesseract 두 번(처음·고정밀)이 같게 읽었고 PP-OCR 것이 사전에 없는 낱말일 때 Tesseract 것으로 바꾼다.
        //  groupAgree = 이 줄 묶음에서 두 엔진이 같게 읽은 조각의 비율. 절반도 안 맞는 줄(한쪽이 줄을 통째로 잘못 읽음)에서는
        //  사전·생김새만 보고 고르는 규칙을 쓰지 않고, 다시 읽어 확인된 것만 바꾼다.
        internal static string Decide(string b, string o, string rTess, string rPaddle, bool baseIsPaddle, float otherConf, out string why, double groupAgree = 1.0)
        {
            why = "keep";
            if (b == o) return b;
            bool loose = groupAgree < 0.5;
            string rBase = baseIsPaddle ? rPaddle : rTess, rOther = baseIsPaddle ? rTess : rPaddle;
            if (b.Length == 0)
            {
                // 처음 읽은 엔진이 빠뜨린 낱말
                bool confirmed = (rBase != null && rBase == o) || (rOther != null && rOther == o);
                if (confirmed && HasAlnum(o)) { why = "insert-confirmed"; return o; }
                if (!loose && GoodToInsert(o, otherConf)) { why = "insert-known"; return o; }
                return b;
            }
            if (o.Length == 0) return b; // 다른 엔진이 못 읽은 낱말은 그대로 둔다
            string ab = OnlyAlnum(b), ao = OnlyAlnum(o);
            bool knownB = OcrWords.AllKnown(b), knownO = OcrWords.AllKnown(o);
            if (ab == ao)
            {
                // 문장부호만 다르면 그대로. 빈칸만 다르면(낱말이 붙어 읽히거나 끊겨 읽힘) 사전에 있는 쪽으로
                if (!loose && b.Replace(" ", "") == o.Replace(" ", "") && knownO && !knownB) { why = "space-known"; return o; }
                return b;
            }
            bool digitsDiffer = DigitKey(b) != DigitKey(o);
            // 대소문자만 다름: Tesseract 쪽이 맞는 일이 많다(실측 18:4) — PP-OCR 은 s/S, w/W, c/C 처럼 모양이 같은 글자의 크기를 자주 틀림
            if (string.Equals(ab, ao, StringComparison.OrdinalIgnoreCase))
            {
                if (!loose && baseIsPaddle && otherConf >= 80f) { why = "case-tess"; return o; }
                return b;
            }
            // I l 1 | 만 다름: 사전에 있는 쪽, 둘 다 같으면 PP-OCR 쪽(실측 12:5 — Tesseract 는 AI 를 Al 로 자주 읽음)
            //  ("mapleowl" ↔ "mapleow!" 처럼 글자와 문장부호가 뒤바뀐 것도 여기에 든다. 그때는 사전을 보지 않고 PP-OCR 쪽)
            if (!digitsDiffer && (LookAlike(ab) == LookAlike(ao) || LookAlike(b) == LookAlike(o)))
            {
                if (loose) return b;
                if (ab.Length == ao.Length && knownO != knownB) { if (knownO) { why = "alike-known"; return o; } return b; }
                if (!baseIsPaddle) { why = "alike-paddle"; return o; }
                return b;
            }
            // 글자를 많이 잃는 쪽으로는 바꾸지 않는다(잘린 줄)
            bool shorter = ao.Length * 10 < ab.Length * 8;
            if (baseIsPaddle && rPaddle == null)
            {
                // PP-OCR 모드(보통): 고정밀 Tesseract 로 다시 읽은 것이 처음 Tesseract 와 똑같을 때만 바꿀 수 있다.
                //  실측(정답 사이트 33곳): 그때 사전에 있는 쪽으로 바꾸면 19:0, 다시 읽은 것이 엇갈릴 때 바꾸면 19:9
                if (rTess == null || rTess != o || shorter) return b;
                if (digitsDiffer) { why = "digit-tess2"; return o; }
                if (!knownB) { why = knownO ? "known-tess2" : "tess2"; return o; }
                return b; // 둘 다 사전에 있는 낱말이면 그대로(실측 2:3)
            }
            if (digitsDiffer)
            {
                // 숫자가 달라지는 경우: 같은 계열로 꼼꼼히 다시 읽은 것이 다른 엔진과 똑같을 때만(계열이 다른 둘이 일치)
                if (rBase != null && rBase == o && (rOther == null || rOther != b)) { why = "digit-cross"; return o; }
                return b;
            }
            if (rBase != null && rBase == o && !shorter) { why = "cross-agree"; return o; }
            if (rBase != null && rBase == b) return b;
            if (rBase != null && rBase.Length > 0)
            {
                // 다시 읽은 것이 제3의 글자: 그것이 사전에 있고 처음 읽은 것은 없을 때만
                string ar = OnlyAlnum(rBase);
                if (DigitKey(rBase) == DigitKey(b) && ar.Length * 10 >= ab.Length * 8 && ar.Length * 10 <= ab.Length * 13 && !knownB && OcrWords.AllKnown(rBase))
                { why = "reread-known"; return rBase; }
            }
            // 다시 읽지 못했거나 표가 갈림: 사전에 있는 쪽
            if (!loose && knownO && !knownB && !shorter) { why = "known-other"; return o; }
            return b;
        }

        // ── 기호 낱말 잇기 ──────────────────────────────────────────────────
        private static readonly Regex EmailSplitAt = new Regex(@"(?<![\w@])([A-Za-z0-9][\w.+\-]*@) ([A-Za-z0-9][\w\-]*(\.[A-Za-z0-9\-]+)*\.(com|org|net|io|dev|gov|edu|co|uk|de|fr|jp|kr|us|info|app|ai)\b)", RegexOptions.Compiled);
        private static readonly Regex EmailSplitBeforeAt = new Regex(@"(?<![\w@])([A-Za-z0-9][\w.+\-]*) (@[A-Za-z0-9][\w\-]*(\.[A-Za-z0-9\-]+)*\.(com|org|net|io|dev|gov|edu|co|uk|de|fr|jp|kr|us|info|app|ai)\b)", RegexOptions.Compiled);
        private static readonly Regex EmailSplitDot = new Regex(@"(?<![\w@])([A-Za-z0-9]+\.) ([A-Za-z0-9][\w.+\-]*@[A-Za-z0-9][\w\-]*\.[A-Za-z]{2,})", RegexOptions.Compiled);
        private static readonly Regex UrlSplitSlash = new Regex(@"((?:https?://|www\.)\S*/|\b[a-z0-9\-]+(?:\.[a-z0-9\-]+)*\.(?:com|org|net|io|dev|gov|edu)/) ([a-z0-9][\w\-./]*)(?=$|[\s)\],])", RegexOptions.Compiled);
        private static readonly Regex HyphenChainSplit = new Regex(@"\b([A-Za-z0-9]+(?:-[A-Za-z0-9]+)+-) ([A-Za-z][A-Za-z0-9]*)\b", RegexOptions.Compiled);

        // 빈칸으로 끊긴 이메일·주소·하이픈 낱말을 잇는다(아주 뚜렷한 꼴만).
        internal static string JoinSymbolWords(string line)
        {
            if (string.IsNullOrEmpty(line) || line.IndexOf(' ') < 0) return line;
            string s = line;
            if (s.IndexOf('@') >= 0)
            {
                s = EmailSplitAt.Replace(s, "$1$2");
                s = EmailSplitBeforeAt.Replace(s, "$1$2");
                s = EmailSplitDot.Replace(s, "$1$2");
            }
            if (s.IndexOf('/') >= 0) s = UrlSplitSlash.Replace(s, "$1$2");
            if (s.IndexOf("- ", StringComparison.Ordinal) >= 0) s = HyphenChainSplit.Replace(s, "$1$2");
            return s;
        }

        // ── 줄 짝짓기 + 다시 읽기 + 고르기 ──────────────────────────────────
        private sealed class Suspect
        {
            internal int Line;        // baseLines 안의 줄 번호
            internal int Start, End;  // 그 줄 글 안의 자리
            internal string B, O;
            internal float OtherConf;
            internal double Agree;    // 이 줄 묶음에서 두 엔진이 같게 읽은 조각의 비율
            internal string Chosen, Why;
        }

        private sealed class RereadJob
        {
            internal int Line;
            internal Bitmap Prepared;
            internal Pix Picture;
            internal string BestText, PaddleText;
            internal float BestConf, PaddleConf;
            internal int TextHeight;   // 키운 그림에서 글자 높이(대략)
            internal List<Rectangle> Pieces = new List<Rectangle>(); // 줄 그림을 빈칸에서 자른 토막(줄 그림 안의 자리)
            internal List<Rectangle> Slots = new List<Rectangle>();  // 토막이 모아 붙인 그림 안에 놓인 자리
            internal List<int> Sheets = new List<int>();
        }

        private static float Conf100(float c) { return c <= 1.0f ? c * 100f : c; }

        // 줄 묶음의 '읽힌 정도': 사전에 있는 낱말의 글자 수(known), 낱말 수(words), 사전에 있는 낱말 수(knownWords)
        private static void LineStats(IEnumerable<DetectedLine> lines, out int known, out int words, out int knownWords)
        {
            known = 0; words = 0; knownWords = 0;
            foreach (DetectedLine l in lines)
            {
                foreach (string token in (l.Text ?? "").Split(Space, StringSplitOptions.RemoveEmptyEntries))
                {
                    int count = AlnumCount(token);
                    if (count == 0) continue;
                    words++;
                    if (OcrWords.IsKnown(token)) { known += count; knownWords++; }
                }
            }
        }

        // 통째 바꾸기 문턱(2026-11-29 정답 사이트 33곳으로 정함: 사용법.md v5.3.40 절)
        internal static double ReplaceRatioRows = 1.3;   // 줄 자리가 잘 맞는 묶음: 다른 엔진의 '사전에 있는 글자 수'가 이 배수 + ReplaceExtra 이상이면 통째로 바꿈
        internal static double ReplaceRatioLoose = 1.2;  // 줄 자리가 어긋난 묶음(한쪽이 두 줄을 한 줄로 읽는 등)
        internal static int ReplaceExtra = 4;
        internal static double ReplaceKnownShare = 0.5;  // 바꿔 넣을 줄들의 낱말 가운데 사전에 있는 비율
        internal static float ReplaceMinConf = 80f;
        internal static float MissingMinConf = 80f;
        internal static double MissingKnownShare = 0.6;
        internal static bool ReplaceWholeLines = true;
        internal static int LastReplaced;
        internal static List<DetectedLine> LastBaseSnapshot;

        // baseLines: 지금 모드의 엔진이 읽은 줄, otherLines: 다른 엔진이 읽은 줄(같은 그림·같은 구역)
        // best/bestHelpers: 고정밀 Tesseract 엔진들(없으면 null), paddle: PP-OCR(준비됐을 때만 씀)
        internal static List<DetectedLine> Merge(Bitmap image, Rectangle region, List<DetectedLine> baseLines, List<DetectedLine> otherLines,
            bool baseIsPaddle, TesseractEngine best, TesseractEngine[] bestHelpers, PaddleOcrWorker paddle, CancellationToken cancel)
        {
            LastStat = ""; LastMs = 0; LastUnits = LastChanged = LastRereadLines = LastAdded = LastJoined = LastReplaced = 0;
            if (DebugLog != null) LastBaseSnapshot = baseLines; // 시험용: 맞춰 보기 전의 줄(같은 실행 안에서 앞뒤를 견주려고)
            if (baseLines == null || otherLines == null || image == null) return baseLines;
            var sw = Stopwatch.StartNew();
            var imageRect = new Rectangle(Point.Empty, image.Size);
            List<string> log = DebugLog;

            // 1) 줄 묶기: 자리가 겹치는(가로로 겹치고 세로로 줄 높이의 1/3 이상 겹치는) 두 엔진의 줄들을 한 묶음으로
            int nb = baseLines.Count, no = otherLines.Count;
            var parent = new int[nb + no];
            for (int v = 0; v < parent.Length; v++) parent[v] = v;
            Func<int, int> find = null;
            find = delegate(int v) { while (parent[v] != v) { parent[v] = parent[parent[v]]; v = parent[v]; } return v; };
            var usable = new bool[nb + no];
            for (int i = 0; i < nb; i++) usable[i] = !baseLines[i].FromUiAutomation && baseLines[i].LineCount <= 1 && !string.IsNullOrWhiteSpace(baseLines[i].Text);
            for (int j = 0; j < no; j++) usable[nb + j] = otherLines[j].LineCount <= 1 && !string.IsNullOrWhiteSpace(otherLines[j].Text);
            var blocked = new bool[no]; // 손대지 않는 base 줄(UIA 등)과 겹치는 다른 엔진 줄
            for (int i = 0; i < nb; i++)
            {
                for (int j = 0; j < no; j++)
                {
                    if (!Touches(baseLines[i].Area, otherLines[j].Area)) continue;
                    if (!usable[i]) { blocked[j] = true; continue; }
                    if (usable[nb + j]) parent[find(i)] = find(nb + j);
                }
            }
            var groups = new Dictionary<int, List<int>>();
            for (int v = 0; v < nb + no; v++)
            {
                if (!usable[v] || (v >= nb && blocked[v - nb])) continue;
                int g = find(v);
                List<int> list;
                if (!groups.TryGetValue(g, out list)) groups[g] = list = new List<int>();
                list.Add(v);
            }

            var texts = new string[nb];
            for (int i = 0; i < nb; i++) texts[i] = baseLines[i].Text ?? "";
            var suspects = new List<Suspect>();
            var dropped = new bool[nb];                      // 통째로 바뀌어 빠지는 base 줄
            var extra = new List<DetectedLine>();            // 다른 엔진에서 가져와 넣는 줄
            foreach (List<int> all in groups.Values)
            {
                List<int> members = all.Where(v => v < nb).ToList();
                List<int> others = all.Where(v => v >= nb).Select(v => v - nb).ToList();
                if (others.Count == 0) continue;
                if (members.Count == 0)
                {
                    // 처음 읽은 엔진이 통째로 놓친 줄: 다른 엔진이 자신 있게 읽었고 사전에 있는 낱말이 많으면 채운다
                    if (!AddMissingLines) continue;
                    foreach (int j in others)
                    {
                        DetectedLine ol = otherLines[j];
                        bool ok = GoodMissingLine(ol);
                        if (log != null)
                            log.Add(string.Join("\t", new[] { "L", ol.Area.X.ToString(), ol.Area.Y.ToString(), ol.Area.Width.ToString(), ol.Area.Height.ToString(), "", ol.Text, "", "", "", Conf100(ol.Confidence).ToString("0"), "", "", ok ? ol.Text : "", ok ? "add-line" : "skip" }));
                        if (!ok) continue;
                        extra.Add(new DetectedLine(ol.Text, ol.Area, Conf100(ol.Confidence)));
                        LastAdded++;
                    }
                    continue;
                }
                members.Sort((p, q) => baseLines[p].Area.Left.CompareTo(baseLines[q].Area.Left));
                others.Sort((p, q) => otherLines[p].Area.Left.CompareTo(otherLines[q].Area.Left));
                bool rowsOk = InRowOrder(members.Select(i => baseLines[i].Area).ToList()) && InRowOrder(others.Select(j => otherLines[j].Area).ToList()) &&
                    members.All(i => others.Any(j => SameRow(baseLines[i].Area, otherLines[j].Area)));

                // 통째 바꾸기: 다른 엔진이 훨씬 많이 '읽을 수 있는 낱말'로 읽었으면(처음 읽은 엔진이 줄을 뭉개거나 잘라 읽음) 그 줄들을 다른 엔진 것으로 바꾼다
                if (ReplaceWholeLines)
                {
                    int kb, wb, kwb, ko, wo, kwo;
                    LineStats(members.Select(i => baseLines[i]), out kb, out wb, out kwb);
                    // 글자 한두 개짜리 자신 없는 부스러기(흐린 글이 잘게 끊겨 읽힌 조각)는 셈에서 빼고, 바꿔 넣을 때도 버린다
                    //  - 부스러기 하나의 낮은 믿음값 때문에 뭉개진 줄을 통째로 못 바꾸는 일이 있었다
                    List<int> solid = others.Where(j => !(AlnumCount(otherLines[j].Text ?? "") <= 2 && Conf100(otherLines[j].Confidence) < ReplaceMinConf)).ToList();
                    LineStats(solid.Select(j => otherLines[j]), out ko, out wo, out kwo);
                    float minConf = solid.Count == 0 ? 0f : solid.Min(j => Conf100(otherLines[j].Confidence));
                    double ratio = rowsOk ? ReplaceRatioRows : ReplaceRatioLoose;
                    if (ko >= ratio * kb + ReplaceExtra && kwo >= ReplaceKnownShare * wo && minConf >= ReplaceMinConf)
                    {
                        foreach (int i in members) dropped[i] = true;
                        foreach (int j in solid) extra.Add(new DetectedLine(otherLines[j].Text, otherLines[j].Area, Conf100(otherLines[j].Confidence)));
                        LastReplaced += members.Count;
                        if (log != null)
                        {
                            Rectangle a = baseLines[members[0]].Area;
                            log.Add(string.Join("\t", new[] { "R", a.X.ToString(), a.Y.ToString(), a.Width.ToString(), a.Height.ToString(),
                                string.Join(" || ", members.Select(i => texts[i])), string.Join(" || ", others.Select(j => otherLines[j].Text)), "", "", kb.ToString(), ko.ToString(), "", "", "", rowsOk ? "replace-rows" : "replace-loose" }));
                        }
                        continue;
                    }
                }
                if (!rowsOk) continue; // 줄 자리가 어긋났는데 바꿀 만큼 뚜렷하지도 않음 → 그대로

                var sb = new StringBuilder();
                var lineStart = new int[members.Count];
                for (int k = 0; k < members.Count; k++)
                {
                    if (k > 0) sb.Append(' ');
                    lineStart[k] = sb.Length;
                    sb.Append(texts[members[k]].Trim());
                }
                string baseText = sb.ToString();
                string otherText = string.Join(" ", others.Select(j => (otherLines[j].Text ?? "").Trim()));
                float otherConf = others.Min(j => Conf100(otherLines[j].Confidence));
                List<Unit> units = AlignUnits(baseText, otherText);
                if (units == null) continue;
                double agree = units.Count == 0 ? 1.0 : units.Count(u => u.A == u.B) / (double)units.Count;
                foreach (Unit u in units)
                {
                    LastUnits++;
                    if (u.A == u.B) continue;
                    // 이 조각이 어느 base 줄 안에 있는가(두 줄에 걸치면 건드리지 않음)
                    int owner = -1;
                    for (int k = 0; k < members.Count; k++)
                    {
                        int s = lineStart[k], e = s + texts[members[k]].Trim().Length;
                        if (u.AStart >= s && u.AEnd <= e) { owner = k; break; }
                    }
                    if (owner < 0) continue;
                    int lead = texts[members[owner]].Length - texts[members[owner]].TrimStart().Length;
                    suspects.Add(new Suspect
                    {
                        Line = members[owner], Start = u.AStart - lineStart[owner] + lead, End = u.AEnd - lineStart[owner] + lead,
                        B = u.A, O = u.B, OtherConf = otherConf, Agree = agree
                    });
                }
            }

            // 2) 수상한 줄 다시 읽기: 그 줄을 잘라 진하게·크게 만들어 고정밀 Tesseract 모델(엔진 여러 개)로 읽는다
            var jobs = new Dictionary<int, RereadJob>();
            bool canBest = UseBestReread && best != null;
            bool canPaddle = UsePaddleReread && paddle != null && paddle.IsReady;
            if (suspects.Count > 0 && (canBest || canPaddle) && !cancel.IsCancellationRequested)
            {
                // 다시 읽어야 판단이 서는 조각이 있는 줄만, 확신도 낮은 줄 먼저
                // 다시 읽어야만 바뀔 수 있는 조각(숫자가 다른 조각, 둘 다 사전에 있거나 둘 다 없는 조각)이 많은 줄 먼저, 같으면 짧은 줄 먼저
                int maxLines = canBest ? MaxRereadLines : MaxPaddleLines * 2;
                // (PP-OCR 모드에서는 PP-OCR 이 사전에 있는 낱말로 읽은 조각은 다시 읽어도 바꾸지 않으므로 뺀다)
                var lineIds = suspects.Where(s => NeedsReread(s) && (!baseIsPaddle || s.B.Length == 0 || DigitKey(s.B) != DigitKey(s.O) || !OcrWords.AllKnown(s.B))).GroupBy(s => s.Line)
                    .OrderByDescending(g => g.Count(s => DependsOnReread(s))).ThenBy(g => baseLines[g.Key].Area.Width / Math.Max(1, baseLines[g.Key].Area.Height))
                    .Select(g => g.Key).Take(maxLines).ToList();
                try
                {
                    ReadSuspectLines(image, imageRect, baseLines, lineIds, canBest ? best : null, bestHelpers, canPaddle ? paddle : null, cancel, sw, jobs);
                }
                catch (Exception error) { Debug.WriteLine("[PreciseReader] " + error.Message); }
                LastRereadLines = jobs.Count;
            }

            // 3) 조각마다 고르고 줄 글자를 고친다(뒤에서부터 바꿔야 자리가 안 밀린다)
            var output = new List<DetectedLine>(baseLines);
            foreach (IGrouping<int, Suspect> byLine in suspects.GroupBy(s => s.Line))
            {
                int line = byLine.Key;
                string text = texts[line];
                RereadJob job;
                jobs.TryGetValue(line, out job);
                List<Unit> u1 = job != null && job.BestText != null ? AlignUnits(text, job.BestText) : null;
                List<Unit> u2 = job != null && job.PaddleText != null ? AlignUnits(text, job.PaddleText) : null;
                bool changed = false;
                foreach (Suspect s in byLine.OrderByDescending(v => v.Start).ThenByDescending(v => v.End))
                {
                    string r1 = u1 != null ? Project(u1, s.Start, s.End) : null;
                    string r2 = u2 != null ? Project(u2, s.Start, s.End) : null;
                    if (s.B.Length == 0)
                    {
                        // 끼워 넣을 낱말: 다시 읽은 글에 그 낱말이 있으면 확인된 것으로 본다
                        if (job != null && job.BestText != null && ContainsToken(job.BestText, s.O)) r1 = s.O;
                        if (job != null && job.PaddleText != null && ContainsToken(job.PaddleText, s.O)) r2 = s.O;
                    }
                    string why;
                    s.Chosen = Decide(s.B, s.O, r1, r2, baseIsPaddle, s.OtherConf, out why, s.Agree);
                    s.Why = why;
                    if (log != null)
                    {
                        Rectangle a = baseLines[line].Area;
                        log.Add(string.Join("\t", new[] { "U", a.X.ToString(), a.Y.ToString(), a.Width.ToString(), a.Height.ToString(), s.B, s.O, r1 ?? "\u2205", r2 ?? "\u2205",
                            Conf100(baseLines[line].Confidence).ToString("0"), s.OtherConf.ToString("0"), job != null ? job.BestConf.ToString("0") : "", job != null ? job.PaddleConf.ToString("0") : "", s.Chosen, why,
                            (OcrWords.AllKnown(s.B) ? "1" : "0") + (OcrWords.AllKnown(s.O) ? "1" : "0") + (r1 != null && OcrWords.AllKnown(r1) ? "1" : "0") + (r2 != null && OcrWords.AllKnown(r2) ? "1" : "0") }));
                    }
                    if (s.Chosen == s.B) continue;
                    string before = text.Substring(0, s.Start), after = text.Substring(s.End);
                    if (s.B.Length == 0)
                    {
                        // 끼워 넣기: 앞뒤 낱말과 빈칸 하나씩
                        text = (before.TrimEnd() + " " + s.Chosen + " " + after.TrimStart()).Trim();
                    }
                    else text = before + s.Chosen + after;
                    changed = true;
                    LastChanged++;
                }
                if (changed)
                {
                    DetectedLine old = baseLines[line];
                    while (text.Contains("  ")) text = text.Replace("  ", " ");
                    text = OcrTextFixer.FixMarks(text);     // 두 엔진의 조각을 섞다 생긴 것("L= =20 m")
                    output[line] = new DetectedLine(text, old.Area, old.Confidence, old.LineCount, old.FromUiAutomation, old.IsStandaloneControl);
                }
            }

            // 4) 통째로 바뀐 줄은 빼고, 다른 엔진에서 가져온 줄을 넣는다
            if (LastReplaced > 0 || extra.Count > 0)
            {
                var kept = new List<DetectedLine>(output.Count + extra.Count);
                for (int i = 0; i < output.Count; i++) if (!dropped[i]) kept.Add(output[i]);
                kept.AddRange(extra);
                output = kept;
            }

            // 5) 기호 낱말 잇기
            if (JoinSymbols)
            {
                for (int i = 0; i < output.Count; i++)
                {
                    DetectedLine l = output[i];
                    if (l.FromUiAutomation || string.IsNullOrEmpty(l.Text)) continue;
                    string joined = JoinSymbolWords(l.Text);
                    if (ReferenceEquals(joined, l.Text) || joined == l.Text) continue;
                    if (log != null) log.Add(string.Join("\t", new[] { "J", l.Area.X.ToString(), l.Area.Y.ToString(), l.Area.Width.ToString(), l.Area.Height.ToString(), l.Text, joined, "", "", "", "", "", "", joined, "join" }));
                    output[i] = new DetectedLine(joined, l.Area, l.Confidence, l.LineCount, l.FromUiAutomation, l.IsStandaloneControl);
                    LastJoined++;
                }
            }

            LastMs = sw.ElapsedMilliseconds;
            LastStat = string.Format("[조각 {0} 수상 {1} 다시읽은줄 {2} 바꿈 {3} 통째 {4} 채운줄 {5} 이음 {6} {7}ms]", LastUnits, suspects.Count, LastRereadLines, LastChanged, LastReplaced, LastAdded, LastJoined, LastMs);
            return output;
        }

        // 다시 읽어야 판단이 서는 조각인가(문장부호·빈칸·대소문자·I/l 만 다른 것, 한쪽이 빈 것은 다시 읽지 않아도 정해진다)
        private static bool NeedsReread(Suspect s)
        {
            if (s.O.Length == 0) return false;
            if (s.B.Length == 0) return HasAlnum(s.O) && !GoodToInsert(s.O, s.OtherConf);
            string ab = OnlyAlnum(s.B), ao = OnlyAlnum(s.O);
            if (string.Equals(ab, ao, StringComparison.OrdinalIgnoreCase)) return false;
            if (DigitKey(s.B) == DigitKey(s.O) && (LookAlike(ab) == LookAlike(ao) || LookAlike(s.B) == LookAlike(s.O))) return false;
            if (ab == ao) return false;
            return true;
        }

        // 다시 읽지 않으면 그대로 둘 수밖에 없는 조각인가(다시 읽어 다른 엔진과 같게 나오면 바뀜)
        private static bool DependsOnReread(Suspect s)
        {
            if (s.B.Length == 0 || s.O.Length == 0) return false;
            if (DigitKey(s.B) != DigitKey(s.O)) return true;
            return OcrWords.AllKnown(s.B) == OcrWords.AllKnown(s.O) || s.Agree < 0.5;
        }

        private static bool ContainsToken(string text, string token)
        {
            if (string.IsNullOrEmpty(token)) return false;
            return (" " + text + " ").IndexOf(" " + token + " ", StringComparison.Ordinal) >= 0;
        }

        private static bool GoodMissingLine(DetectedLine l)
        {
            if (Conf100(l.Confidence) < MissingMinConf) return false;
            if (l.Area.Height < 8 || l.Area.Width < 14) return false;
            int known, words, knownWords, letters = 0;
            LineStats(new[] { l }, out known, out words, out knownWords);
            foreach (char ch in l.Text) if (char.IsLetter(ch)) letters++;
            if (words < 1 || letters < 3) return false;
            if (words <= 2) return knownWords == words;
            return knownWords >= MissingKnownShare * words;
        }

        private static bool Touches(Rectangle a, Rectangle b)
        {
            int overlapX = Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left);
            int overlapY = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top);
            return overlapX > 0 && overlapY * 3 >= Math.Min(a.Height, b.Height);
        }

        private static bool SameRow(Rectangle a, Rectangle b)
        {
            int overlapY = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top);
            if (overlapY * 2 < Math.Min(a.Height, b.Height)) return false;
            int overlapX = Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left);
            return overlapX > 0;
        }

        private static bool InRowOrder(List<Rectangle> boxes)
        {
            for (int k = 1; k < boxes.Count; k++)
            {
                if (boxes[k].Left < boxes[k - 1].Right - Math.Max(6, boxes[k - 1].Height / 2)) return false;
                int overlapY = Math.Min(boxes[k].Bottom, boxes[k - 1].Bottom) - Math.Max(boxes[k].Top, boxes[k - 1].Top);
                if (overlapY * 2 < Math.Min(boxes[k].Height, boxes[k - 1].Height)) return false;
            }
            return true;
        }

        // 수상한 줄들을 잘라 진하게·크게 만든 뒤 고정밀 Tesseract(엔진 여러 개)로 읽는다. paddle 을 주면 PP-OCR(모아 붙인 그림)로도 읽는다(기본은 안 줌)
        private static void ReadSuspectLines(Bitmap image, Rectangle imageRect, List<DetectedLine> baseLines, List<int> lineIds,
            TesseractEngine best, TesseractEngine[] bestHelpers, PaddleOcrWorker paddle, CancellationToken cancel, Stopwatch sw, Dictionary<int, RereadJob> jobs)
        {
            var made = new List<RereadJob>();
            try
            {
                // 줄 그림 만들기는 이 스레드가 차례로(GDI+ 그림은 여러 스레드가 함께 만지면 깨짐)
                foreach (int idx in lineIds)
                {
                    if (cancel.IsCancellationRequested || sw.ElapsedMilliseconds > BudgetMs / 3) break;
                    DetectedLine l = baseLines[idx];
                    Rectangle crop = Rectangle.Intersect(imageRect, Rectangle.Inflate(l.Area, 4, 3));
                    if (crop.Width < 8 || crop.Height < 6) continue;
                    // 작은 글자일수록 크게: 높이 11px 이하 4배, 16px 이하 3배, 나머지 2배
                    double factor = l.Area.Height <= 11 ? 4.0 : (l.Area.Height <= 16 ? 3.0 : 2.0);
                    if (crop.Width * factor > 2000) factor = Math.Max(1.5, 2000.0 / crop.Width);
                    Bitmap prepared = WeakLineReader.PrepareLine(image, crop, factor);
                    if (prepared == null) continue;
                    var job = new RereadJob { Line = idx, Prepared = prepared, TextHeight = Math.Max(8, (int)Math.Round(l.Area.Height * factor)) };
                    if (best != null) { try { job.Picture = PixConverter.ToPix(prepared); } catch { job.Picture = null; } }
                    made.Add(job);
                }
                if (made.Count == 0) return;

                // 고정밀 Tesseract: 엔진마다 한 스레드씩 나눠 읽기
                Task[] tasks = null;
                int next = -1;
                Action<TesseractEngine> consume = delegate(TesseractEngine eng)
                {
                    while (!cancel.IsCancellationRequested && sw.ElapsedMilliseconds <= BudgetMs)
                    {
                        int k = Interlocked.Increment(ref next);
                        if (k >= made.Count) break;
                        RereadJob job = made[k];
                        if (job.Picture == null) continue;
                        string raw; float conf;
                        if (WeakLineReader.ReadRawLine(eng, job.Picture, out raw, out conf))
                        {
                            job.BestConf = conf;
                            job.BestText = raw;
                        }
                    }
                };
                if (best != null)
                {
                    int helperCount = bestHelpers == null ? 0 : Math.Min(bestHelpers.Length, made.Count - 1);
                    long[] pins = helperCount > 0 ? OcrCorePin.PickMasks(helperCount) : null;
                    tasks = new Task[helperCount + 1];
                    for (int k = 0; k < helperCount; k++)
                    {
                        TesseractEngine eng = bestHelpers[k];
                        long pin = pins != null ? pins[k] : 0;
                        tasks[k] = Task.Factory.StartNew(delegate { OcrCorePin.PinCurrentThread(pin); consume(eng); }, TaskCreationOptions.LongRunning);
                    }
                    tasks[helperCount] = Task.Factory.StartNew(delegate { consume(best); }, TaskCreationOptions.LongRunning);
                }

                // PP-OCR: 줄 그림들을 한 장(최대 1280x1280)에 모아 붙여 한 번에 읽는다(이 스레드)
                try
                {
                    if (paddle != null) ReadWithPaddleSheets(made, paddle, cancel, sw);
                }
                finally
                {
                    if (tasks != null) { try { Task.WaitAll(tasks); } catch { } }
                }
                foreach (RereadJob job in made)
                {
                    if (job.BestText != null) job.BestText = OcrTextFixer.Fix(job.BestText);
                    if (job.BestText != null || job.PaddleText != null) jobs[job.Line] = job;
                }
            }
            finally
            {
                foreach (RereadJob job in made)
                {
                    if (job.Picture != null) { job.Picture.Dispose(); job.Picture = null; }
                    if (job.Prepared != null) { job.Prepared.Dispose(); job.Prepared = null; }
                }
            }
        }

        private const int SheetSide = 1280;
        // PP-OCR 은 줄 그림을 높이 48 로 맞춘 뒤 너비가 1280 을 넘으면 가로로 눌러 읽어 글자를 빠뜨린다(긴 줄에 약함).
        // 그래서 긴 줄은 낱말 사이 빈칸에서 토막 내어 따로 읽힌다. 토막 너비는 글자 높이의 이 배수까지.
        internal static int PieceAspect = 18;

        // 줄 그림(흰 바탕·검은 글자)을 낱말 사이 빈칸에서 잘라 토막 자리들을 돌려준다
        internal static unsafe List<Rectangle> SplitAtGaps(Bitmap prepared, int textHeight)
        {
            var pieces = new List<Rectangle>();
            int w = prepared.Width, h = prepared.Height;
            int maxWidth = Math.Min(SheetSide - 16, Math.Max(160, textHeight * PieceAspect));
            if (w <= maxWidth) { pieces.Add(new Rectangle(0, 0, w, h)); return pieces; }
            var ink = new bool[w];
            BitmapData data = prepared.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            try
            {
                for (int y = 0; y < h; y++)
                {
                    byte* row = (byte*)data.Scan0 + (long)y * data.Stride;
                    for (int x = 0; x < w; x++) if (row[x * 4] < 150) ink[x] = true;
                }
            }
            finally { prepared.UnlockBits(data); }
            int minGap = Math.Max(3, textHeight / 6);
            int start = 0;
            while (w - start > maxWidth)
            {
                // [start + 절반, start + 최대] 안에서 가장 넓은 빈칸을 찾는다(없으면 최대 너비에서 그냥 자름)
                int from = start + maxWidth / 2, to = start + maxWidth;
                int bestCut = -1, bestLen = 0, run = 0;
                for (int x = from; x <= to && x < w; x++)
                {
                    if (!ink[x]) { run++; if (run >= minGap && run >= bestLen) { bestLen = run; bestCut = x - run / 2; } }
                    else run = 0;
                }
                int cut = bestCut > start ? bestCut : to;
                pieces.Add(new Rectangle(start, 0, cut - start, h));
                start = cut;
            }
            pieces.Add(new Rectangle(start, 0, w - start, h));
            return pieces;
        }

        private static void ReadWithPaddleSheets(List<RereadJob> made, PaddleOcrWorker paddle, CancellationToken cancel, Stopwatch sw)
        {
            // 선반 쌓기: 왼쪽부터 놓고, 넘치면 다음 줄, 다 차면 다음 장
            int sheet = 0, x = 0, y = 0, shelf = 0;
            const int gap = 6, margin = 8;
            int usedLines = 0, usedPieces = 0;
            foreach (RereadJob job in made)
            {
                if (usedLines >= MaxPaddleLines) break;
                List<Rectangle> pieces = SplitAtGaps(job.Prepared, job.TextHeight);
                if (usedPieces + pieces.Count > MaxPaddlePieces && usedLines > 0) continue; // 토막이 너무 많은 긴 줄은 건너뛴다
                usedLines++; usedPieces += pieces.Count;
                job.Pieces = pieces;
                foreach (Rectangle piece in job.Pieces)
                {
                    int w = Math.Min(SheetSide, piece.Width + margin * 2), h = Math.Min(SheetSide, piece.Height);
                    if (x > 0 && x + w > SheetSide) { x = 0; y += shelf + gap; shelf = 0; }
                    if (y + h > SheetSide) { sheet++; x = 0; y = 0; shelf = 0; }
                    job.Sheets.Add(sheet);
                    job.Slots.Add(new Rectangle(x, y, w, h));
                    x += w + gap;
                    if (h > shelf) shelf = h;
                }
            }
            var texts = new Dictionary<RereadJob, string[]>();
            var confs = new Dictionary<RereadJob, float>();
            bool allRead = true;
            for (int s = 0; s <= sheet; s++)
            {
                if (cancel.IsCancellationRequested || sw.ElapsedMilliseconds > BudgetMs) { allRead = false; break; }
                int width = 64, height = 48;
                foreach (RereadJob job in made)
                    for (int k = 0; k < job.Slots.Count; k++)
                        if (job.Sheets[k] == s) { width = Math.Max(width, job.Slots[k].Right); height = Math.Max(height, job.Slots[k].Bottom); }
                using (var sheetBmp = new Bitmap(width, height, PixelFormat.Format32bppRgb))
                {
                    using (Graphics g = Graphics.FromImage(sheetBmp))
                    {
                        g.Clear(Color.White);
                        foreach (RereadJob job in made)
                            for (int k = 0; k < job.Slots.Count; k++)
                                if (job.Sheets[k] == s)
                                    g.DrawImage(job.Prepared, new Rectangle(job.Slots[k].X + margin, job.Slots[k].Y, job.Pieces[k].Width, job.Pieces[k].Height), job.Pieces[k], GraphicsUnit.Pixel);
                    }
                    List<DetectedLine> got;
                    var region = new Rectangle(0, 0, sheetBmp.Width, sheetBmp.Height);
                    if (!paddle.TryRecognize(sheetBmp, region, 1.0, -1, cancel, out got) || got == null) { allRead = false; continue; }
                    foreach (RereadJob job in made)
                    {
                        for (int k = 0; k < job.Slots.Count; k++)
                        {
                            if (job.Sheets[k] != s) continue;
                            var parts = new List<DetectedLine>();
                            foreach (DetectedLine l in got)
                            {
                                int cx = l.Area.Left + l.Area.Width / 2, cy = l.Area.Top + l.Area.Height / 2;
                                if (job.Slots[k].Contains(cx, cy) && !string.IsNullOrWhiteSpace(l.Text)) parts.Add(l);
                            }
                            string[] arr;
                            if (!texts.TryGetValue(job, out arr)) { texts[job] = arr = new string[job.Slots.Count]; confs[job] = 100f; }
                            parts.Sort((p, q) => p.Area.Left.CompareTo(q.Area.Left));
                            arr[k] = string.Join(" ", parts.Select(p => p.Text.Trim()));
                            if (parts.Count > 0) confs[job] = Math.Min(confs[job], parts.Min(p => Conf100(p.Confidence)));
                        }
                    }
                }
            }
            foreach (KeyValuePair<RereadJob, string[]> pair in texts)
            {
                // 토막을 모두 읽은 줄만 쓴다(일부만 읽었으면 줄 글자가 모자람)
                if (pair.Value.Any(t => t == null)) continue;
                string joined = string.Join(" ", pair.Value.Where(t => t.Length > 0));
                if (joined.Length == 0) continue;
                pair.Key.PaddleText = joined;
                pair.Key.PaddleConf = confs[pair.Key];
            }
            LastSheets = sheet + 1;
            if (!allRead) LastSheets = -LastSheets;
        }
        internal static int LastSheets;
    }
}
