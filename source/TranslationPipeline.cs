using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Lumi
{
    internal sealed class ProtectedText
    {
        internal readonly string Text;
        internal readonly List<string> Tokens;

        internal ProtectedText(string text, List<string> tokens)
        {
            Text = text;
            Tokens = tokens;
        }
    }

    internal sealed class TranslationHistoryItem
    {
        internal readonly string Source;
        internal readonly string Translation;
        internal readonly string Provider;
        internal readonly DateTime Timestamp;

        internal TranslationHistoryItem(string source, string translation, string provider, DateTime timestamp)
        {
            Source = source;
            Translation = translation;
            Provider = provider;
            Timestamp = timestamp;
        }
    }

    internal sealed class TranslationHistory
    {
        private const int MaxEntries = 100;
        private readonly object sync = new object();
        private readonly LinkedList<TranslationHistoryItem> items = new LinkedList<TranslationHistoryItem>();

        internal void Record(string source, string translation, string provider)
        {
            if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(translation)) return;
            string cleanSrc = OfflineEngine.NormalizeCacheKey(source);
            string cleanTr = translation.Trim();
            lock (sync)
            {
                for (LinkedListNode<TranslationHistoryItem> node = items.First; node != null; node = node.Next)
                {
                    if (string.Equals(node.Value.Source, cleanSrc, StringComparison.OrdinalIgnoreCase))
                    {
                        items.Remove(node);
                        break;
                    }
                }
                items.AddFirst(new TranslationHistoryItem(cleanSrc, cleanTr, provider ?? "", DateTime.Now));
                while (items.Count > MaxEntries) items.RemoveLast();
            }
        }

        internal List<TranslationHistoryItem> Snapshot()
        {
            lock (sync) return new List<TranslationHistoryItem>(items);
        }

        internal void Clear()
        {
            lock (sync) items.Clear();
        }
    }

    internal static class TranslationPipeline
    {
        private static readonly Regex ProtectPattern = new Regex(
            // 인터넷·메일 주소와 파일 경로. 그 안의 낱말을 용어집이 바꾸면 틀린 주소가 된다("info@방파제.example")
            //  문장의 닫는 괄호는 주소에 넣지 않는다("(see https://…/docs)"). 주소 안에서 짝이 맞는 괄호(…/Quay_(structure))는 넣는다
            @"(?:\b\w+://(?:\S*\([^\s()]*\)(?!\S*[\w/])|\S*[\w/])|[\w.+-]+@[\w-]+(?:\.[\w-]+)+|\b[A-Za-z]:\\\S*\w|(?<!\S)/[\w.-]+/\S*\w" +
            @"|\b(?:[Ww]{3}\.[\w-]+(?:\.[\w-]+)+|(?:[\w-]+\.)+(?:com|org|net|gov|edu|io|dev|app|info|kr|jp|uk|de|eu))\b(?:/(?:\S*[\w/])?)?" +
            @"|(?:Ctrl|Shift|Alt|Win|Cmd)\s*\+\s*(?:(?:Ctrl|Shift|Alt|Win|Cmd)\s*\+\s*)?(?:[A-Z0-9]|F\d{1,2}|Enter|Delete|Tab|Space|Esc)\b" +
            // 분수·거듭제곱. 번역기는 ½ 를 1⁄2, ² 를 2 로 풀어 "1½ cups" 가 "11⁄2 컵", "10⁶" 이 "106" 이 된다
            @"|(?<![\w.])\d+[\u00BC-\u00BE\u2150-\u215E](?!\w)|\b\d[\d.,]*[\u2070\u00B9\u00B2\u00B3\u2074-\u207F]+|(?<![A-Za-z])(?:[A-Za-z]{1,3}/)?(?:mm|cm|km|m|ft|in)[\u00B2\u00B3]" +
            @"|\bv?\d+\.\d+(?:\.\d+){0,2}(?:-[A-Za-z0-9.]+)?\b" +
            @"|\b[a-z_][A-Za-z0-9_]*\(\)" +
            @"|<[a-z_][a-z0-9_-]*>" +
            @"|(?<!\w)\.NET\b" +                                    // 점을 문장 끝으로 보아 "설치. NET 데스크톱 런타임" 이 됐다
            @"|(?<![\w.])\.?\b[A-Za-z0-9_-]+(?:\.[A-Za-z0-9_-]+)*\.(?:cs|ts|tsx|js|jsx|cjs|mjs|json|tsv|csv|txt|md|xml|yaml|yml|exe|dll|ps1|py|html|css|sql|pdf|png|jpg|svg|zip)\b" +   // ".mcp.json", "package.lock.json" 도 한 이름이다
            @"|\b(?:GitLens Pro|GitLens|VS Code|GitHub|GitLab|Bitbucket|PowerShell|TypeScript|JavaScript|PostgreSQL|Kubernetes|Docker|OpenAI|Gemini|Claude|Ollama|DeepL|XMLHttpRequest|Windows 11|Windows 10)\b)",
            RegexOptions.Compiled);

        private static readonly HashSet<string> PreservedAcronyms = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "API", "UI", "UX", "URL", "URI", "CPU", "GPU", "RAM", "SSD", "HDD", "USB", "PDF", "PNG", "JPG", "SVG",
            "JSON", "XML", "YAML", "HTML", "CSS", "SQL", "SSH", "SSL", "TLS", "HTTP", "HTTPS", "VPN", "DNS", "IP",
            "AI", "ML", "LLM", "OCR", "DPI", "FPS", "ID", "OK", "OS", "PC", "CLI", "SDK", "PR", "CI", "CD", "FAQ",
            "PRO", "VIP", "CSV", "TSV", "ZIP", "EXE", "DLL", "PIN", "OTP", "2FA", "MFA", "SSO", "RGB", "HEX", "GIT"
        };

        // Extended dynamic UI templates (instant 0ms offline translation)
        private static readonly Regex SignInTo = new Regex(@"^(?:Sign|Log)\s+in\s+to\s+(?<target>.{2,36})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex SignUpFor = new Regex(@"^Sign\s+up\s+for\s+(?<target>.{2,36})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex SearchIn = new Regex(@"^Search\s+(?:in\s+)?(?<target>[A-Za-z0-9_. -]{2,30})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex OpenInWith = new Regex(@"^Open\s+(?<prep>in|with)\s+(?<target>.{2,36})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex ConnectTo = new Regex(@"^Connect\s+to\s+(?<target>.{2,36})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex WaitingFor = new Regex(@"^Waiting\s+for\s+(?<target>.{2,36})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex ActionTimeAgo = new Regex(
            @"^(?:Last\s+)?(?<verb>Updated|Modified|Created|Edited|Synced|Saved|Published)\s+(?<n>\d+|a|an)\s+(?<unit>seconds?|secs?|minutes?|mins?|hours?|hrs?|days?|weeks?|months?|years?)\s+ago$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex ByteSizeStatus = new Regex(
            @"^(?<n>\d+(?:\.\d+)?)\s*(?<unit>B|KB|MB|GB|TB)(?:\s+(?<state>remaining|left|used|free|available|total))?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex ShowingRange = new Regex(
            @"^Showing\s+(?<a>\d[\d,]*)\s*[-–~]\s*(?<b>\d[\d,]*)\s+of\s+(?<c>\d[\d,]*)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex RatioOf = new Regex(
            @"^(?<a>\d[\d,]*)\s+of\s+(?<b>\d[\d,]*)(?:\s+(?<state>selected|completed|done|loaded))?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex VersionLabel = new Regex(
            @"^Version\s+(?<ver>v?\d+\.\d+(?:\.\d+)*(?:-[A-Za-z0-9.]+)?)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RepeatWordFix = new Regex(@"(\b[가-힣]{2,12})(?:\s+\1){2,}", RegexOptions.Compiled);
        private static readonly Regex DegenerateHangulRepeat = new Regex(@"([가-힣])(?:\s*\1){3,}|([가-힣]{2,3})(?:\s*\2){3,}", RegexOptions.Compiled);
        private static readonly Regex SpaceBeforePunct = new Regex(@"\s+([,;:!?]|\.(?![A-Za-z0-9]))", RegexOptions.Compiled);
        private static readonly Regex MultiSpaces = new Regex(@"\s{2,}", RegexOptions.Compiled);
        private static readonly Regex NumberRange = new Regex(
            @"^(?<a>\d+(?:[.,]\d+)?)\s*(?:to|-|–)\s*(?<b>\d+(?:[.,]\d+)?)(?<u>\s*(?:m|mm|cm|km|kN|t|s|%|m/s|deg|°)?)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex SentenceLikeSource = new Regex(@"[.!?;:]\s*$", RegexOptions.Compiled);

        // 이름표(LMTKn). 번역기가 조금 비틀어 내놓는 것도 받아 준다: "LMBTK3", "LMT K3", "LMTk3", "LMK3"
        private static readonly Regex TokenPlaceholder = new Regex(@"L\s?M[A-Z]?\s?T?\s?K\s?(\d{1,2})(?!\d)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        // 더 비틀린 이름표: "LTMTK0", "LCTK0", "LTK00". 아직 돌아오지 않은 번호이고 원문에 없는 글자일 때만 되돌린다
        private static readonly Regex OddPlaceholder = new Regex(@"(?<![A-Za-z])L[A-Z]{1,4}K\s?0?(\d{1,2})(?!\d)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        // "해야합니다/되어야합니다/해야할/해야했습니다" → 띄어 씀
        private static readonly Regex MustDoSpacing = new Regex(@"([가-힣])야(합니다|합니까|한다|할|했습니다|했다)", RegexOptions.Compiled);
        // 명사+을/를 바로 뒤에 '해야·하십시오·하세요·합니다' 가 붙은 경우 ("양생을해야" → "양생을 해야")
        private static readonly Regex ObjectThenDoSpacing = new Regex(@"([가-힣]{2,}[을를])(해야|하십시오|하세요|합니다|해주|하기)", RegexOptions.Compiled);
        // 번역 결과가 '영어·기호 그대로 + 조사 한 글자'뿐이면 조사를 뗀다 ("cot a는", "A standard.html는", "pData/Local/Temp의")
        // → 한글이 남지 않으므로 그 자리는 덮지 않고 원문을 그대로 둔다
        private static readonly Regex StrayAsciiTopicParticle = new Regex(@"^(?=[^가-힣]*\S)([^가-힣]{1,60}?)\s?(?:은|는|이|가|을|를|의|에|와|과|도|으로|로)$", RegexOptions.Compiled);
        private static readonly Regex StrayOcrResultPrefix = new Regex(@"^(?:\*[A-Za-z]?\s+|[:;]\s+(?=\S))", RegexOptions.Compiled);
        // Detects Argos CTranslate2 English-source echo appended right after a Korean translation
        // (e.g., "예제 코드 읽기Reading the example code", "...라이브러리입니다.SQLite is an in-process library...").
        private static readonly Regex ArgosEnglishEchoMid = new Regex(
            @"(?<=[가-힣][.!?)]{0,2})([A-Z][A-Za-z0-9'-]*(?:\s+[^\s가-힣]+){2,})(?=\s+[^\s가-힣]*[가-힣]|\s*$)",
            RegexOptions.Compiled);

        // 바꿔 넣은 말은 받침이 없다: "풀 요청을" → "풀 리퀘스트를", "지점은" → "브랜치는"
        private static readonly Regex AfterNewTerm = new Regex(@"(?<=풀 리퀘스트|브랜치)(?:을|은|이|과|으로)(?![가-힣])", RegexOptions.Compiled);

        private static readonly KeyValuePair<string, string>[] CommonGlossaryFixes =
        {
            new KeyValuePair<string, string>("응용 프로그램을", "앱을"),
            new KeyValuePair<string, string>("응용 프로그램의", "앱의"),
            new KeyValuePair<string, string>("응용 프로그램이", "앱이"),
            new KeyValuePair<string, string>("응용 프로그램", "앱"),
            new KeyValuePair<string, string>("풀 요청", "풀 리퀘스트"),
            new KeyValuePair<string, string>("끌어오기 요청", "풀 리퀘스트"),
            new KeyValuePair<string, string>("대화 상자", "대화상자"),
            new KeyValuePair<string, string>("단축 키", "단축키"),
            new KeyValuePair<string, string>("웹 사이트", "웹사이트"),
            new KeyValuePair<string, string>("스크린 샷", "스크린샷"),
            new KeyValuePair<string, string>("작업 공간", "작업 영역"),
            new KeyValuePair<string, string>("클립 보드", "클립보드"),
            new KeyValuePair<string, string>("사이드 바", "사이드바"),
            new KeyValuePair<string, string>("상태 표시 줄", "상태 표시줄"),
            new KeyValuePair<string, string>("새로 고침하십시오", "새로 고침하세요"),
            new KeyValuePair<string, string>("다시 시작하십시오", "다시 시작하세요"),
            new KeyValuePair<string, string>("선택하십시오", "선택하세요"),
            new KeyValuePair<string, string>("입력하십시오", "입력하세요"),
            new KeyValuePair<string, string>("클릭하십시오", "클릭하세요"),
            new KeyValuePair<string, string>("확인하십시오", "확인하세요")
        };

        // 진짜 숫자 범위인가: 앞 수가 뒤 수보다 작고, 줄표면 전화번호·점수·일련번호 꼴이 아니어야 한다
        private static bool IsRealRange(Match m)
        {
            double a, b;
            string sa = m.Groups["a"].Value.Replace(",", ""), sb = m.Groups["b"].Value.Replace(",", "");
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            if (!double.TryParse(sa, System.Globalization.NumberStyles.Float, inv, out a) || !double.TryParse(sb, System.Globalization.NumberStyles.Float, inv, out b)) return false;
            if (a >= b) return false;                                                                  // 102-98, 9 to 5, 2025-26, 24-7
            if (m.Value.IndexOf("to", StringComparison.OrdinalIgnoreCase) >= 0 || m.Groups["u"].Value.Trim().Length > 0) return true;
            if (sa.Length > 1 && sa[0] == '0' && sa.IndexOf('.') < 0) return false;                     // 010-1234
            if (sb.Length > 1 && sb[0] == '0' && sb.IndexOf('.') < 0) return false;                     // 12-0001
            return !(sa.Length == 3 && sb.Length == 4 && sa.IndexOf('.') < 0);                          // 555-1234
        }

        // 보통 낱말과 꼴이 같은 이름들. 여기에 없어도 번역기가 옮기므로 문제는 없다
        private static readonly HashSet<string> PlainWordNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "Google", "Microsoft", "Apple", "Amazon", "Windows", "Chrome", "Firefox", "Safari", "Edge", "Steam", "Word", "Excel", "Teams", "Outlook",
            "Slack", "Zoom", "Notion", "Discord", "Netflix", "Spotify", "Adobe", "Photoshop", "Facebook", "Instagram", "Twitter", "Reddit", "Dropbox",
            "Linux", "Android", "Gmail", "Skype", "Notepad", "Paint"
        };

        // 틀에 넣을 이름인가: 서비스·프로그램·장치·주소 이름만. "your account", "continue", "Files" 같은 보통 말은 번역기로 보낸다.
        //  (단추 글은 보통 말도 대문자로 시작하므로, 대문자로 시작하는 것만으로는 이름으로 보지 않는다)
        private static bool IsNameTarget(string target, string whole)
        {
            string[] parts = (target ?? "").Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0 || parts.Length > 3) return false;
            bool shouting = string.Equals(whole, whole.ToUpperInvariant(), StringComparison.Ordinal); // "SIGN IN TO CONTINUE"
            bool name = false;
            foreach (string part in parts)
            {
                bool digit = false, upper = false, innerUpper = false;
                for (int i = 0; i < part.Length; i++)
                {
                    if (char.IsDigit(part[i])) digit = true;
                    else if (char.IsUpper(part[i])) { upper = true; if (i > 0) innerUpper = true; }
                }
                int dot = part.IndexOf('.');
                bool address = dot > 0 && dot < part.Length - 1;                 // github.com, 192.168.0.12
                if (!upper && !digit && !address) return false;
                if (digit || address || PlainWordNames.Contains(part) || (!shouting && (innerUpper || !OcrWords.IsKnown(part)))) name = true;
            }
            return name;
        }

        // Extended dynamic templates evaluated before hitting neural translation.
        internal static bool TryTranslateDynamicTemplate(string source, out string translation)
        {
            translation = null;
            string key = TextFilters.Normalize(source);
            if (key.Length < 4 || key.Length > 72) return false;

            // 숫자 범위: "1.5 to 2.0" → "1.5~2.0", "10 to 20 m" → "10~20 m"
            Match range = NumberRange.Match(key);
            if (range.Success && !IsRealRange(range)) return false;
            if (range.Success)
            {
                string unit = range.Groups["u"].Value.Trim();
                translation = range.Groups["a"].Value + "~" + range.Groups["b"].Value + (unit.Length > 0 ? " " + unit : "");
                return true;
            }

            Match m = SignInTo.Match(key);
            if (m.Success && IsNameTarget(m.Groups["target"].Value, key))
            {
                translation = m.Groups["target"].Value.Trim() + "에 로그인";
                return true;
            }

            m = SignUpFor.Match(key);
            if (m.Success && IsNameTarget(m.Groups["target"].Value, key))
            {
                translation = m.Groups["target"].Value.Trim() + " 가입";
                return true;
            }

            m = OpenInWith.Match(key);
            if (m.Success && IsNameTarget(m.Groups["target"].Value, key))
            {
                string prep = m.Groups["prep"].Value.Equals("in", StringComparison.OrdinalIgnoreCase) ? "에서 열기" : "(으)로 열기";
                translation = m.Groups["target"].Value.Trim() + prep;
                return true;
            }

            m = ConnectTo.Match(key);
            if (m.Success && IsNameTarget(m.Groups["target"].Value, key))
            {
                translation = m.Groups["target"].Value.Trim() + "에 연결";
                return true;
            }

            m = WaitingFor.Match(key);
            if (m.Success && IsNameTarget(m.Groups["target"].Value, key))
            {
                translation = m.Groups["target"].Value.Trim() + " 대기 중";
                return true;
            }

            m = SearchIn.Match(key);
            if (m.Success && IsNameTarget(m.Groups["target"].Value, key))
            {
                string target = m.Groups["target"].Value.Trim();
                int spaces = 0;
                for (int i = 0; i < target.Length; i++) if (target[i] == ' ') spaces++;
                if (spaces <= 2)
                {
                    translation = target + " 검색";
                    return true;
                }
            }

            m = ActionTimeAgo.Match(key);
            if (m.Success)
            {
                string nRaw = m.Groups["n"].Value.ToLowerInvariant();
                string n = (nRaw == "a" || nRaw == "an") ? "1" : nRaw;
                string u = m.Groups["unit"].Value.ToLowerInvariant();
                string unitKo = u.StartsWith("sec") ? "초"
                    : u.StartsWith("min") ? "분"
                    : u.StartsWith("h") ? "시간"
                    : u.StartsWith("d") ? "일"
                    : u.StartsWith("w") ? "주"
                    : u.StartsWith("mo") ? "개월" : "년";
                string verb = m.Groups["verb"].Value.ToLowerInvariant();
                string verbKo = verb == "modified" || verb == "edited" ? "수정됨"
                    : verb == "created" ? "생성됨"
                    : verb == "synced" ? "동기화됨"
                    : verb == "saved" ? "저장됨"
                    : verb == "published" ? "게시됨" : "업데이트됨";
                translation = n + unitKo + " 전 " + verbKo;
                return true;
            }

            m = ByteSizeStatus.Match(key);
            if (m.Success && m.Groups["state"].Success)
            {
                string st = m.Groups["state"].Value.ToLowerInvariant();
                string stKo = st == "remaining" || st == "left" ? "남음"
                    : st == "used" ? "사용 중"
                    : st == "total" ? "전체" : "사용 가능";
                translation = m.Groups["n"].Value + " " + m.Groups["unit"].Value.ToUpperInvariant() + " " + stKo;
                return true;
            }

            m = ShowingRange.Match(key);
            if (m.Success)
            {
                translation = m.Groups["c"].Value + "개 중 " + m.Groups["a"].Value + "~" + m.Groups["b"].Value + " 표시";
                return true;
            }

            m = RatioOf.Match(key);
            if (m.Success)
            {
                string st = m.Groups["state"].Value.ToLowerInvariant();
                string suffix = st == "selected" ? " 선택됨"
                    : st == "completed" || st == "done" ? " 완료"
                    : st == "loaded" ? " 불러옴" : "";
                translation = m.Groups["a"].Value + " / " + m.Groups["b"].Value + suffix;
                return true;
            }

            m = VersionLabel.Match(key);
            if (m.Success)
            {
                translation = "버전 " + m.Groups["ver"].Value;
                return true;
            }

            m = BigAmount.Match(key);
            if (m.Success && m.Length == key.Length && (translation = KoreanAmount(m)) != null) return true;

            // v6.0.4 날짜·시간·개수·값이 든 이름표
            return LabelPatterns.TryTranslate(source, out translation);
        }

        // Normalizes ALL CAPS UI labels/headings so neural models translate them accurately instead of copying them verbatim.
        internal static string NormalizeAllCaps(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return text ?? "";
            string trimmed = text.Trim();

            int upper = 0, lower = 0;
            for (int i = 0; i < trimmed.Length; i++)
            {
                char c = trimmed[i];
                if (c >= 'A' && c <= 'Z') upper++;
                else if (c >= 'a' && c <= 'z') lower++;
            }
            if (upper < 4 || lower > 0) return trimmed;
            if (upper <= 4 && trimmed.IndexOf(' ') < 0 && PreservedAcronyms.Contains(trimmed)) return trimmed;

            string[] words = trimmed.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var sb = new StringBuilder(trimmed.Length);
            for (int i = 0; i < words.Length; i++)
            {
                if (i > 0) sb.Append(' ');
                string w = words[i];
                string core = w.Trim('.', ',', ':', ';', '!', '?', '(', ')', '"', '\'', '-');
                if (core.Length >= 2 && core.Length <= 5 && PreservedAcronyms.Contains(core))
                {
                    sb.Append(w);
                }
                // v6.0.4 기호로 쓰인 한 글자("TYPE B", "SECTION A-A", "DO I NEED")는 대문자로 둔다. 관사 A 는 맨 끝에 있을 때만 기호로 본다
                else if ((core.Length == 1 && (core[0] != 'A' || i == words.Length - 1)) || (core.Length == 3 && core[1] == '-' && core[0] == core[2]))
                {
                    sb.Append(w);
                }
                else
                {
                    string lowerWord = w.ToLowerInvariant();
                    if (i == 0 && lowerWord.Length > 0)
                        sb.Append(char.ToUpperInvariant(lowerWord[0]) + lowerWord.Substring(1));
                    else
                        sb.Append(lowerWord);
                }
            }
            return sb.ToString();
        }

        // 번역 결과에서 용어집 이름표(한글이 들어갈 LMTKn)가 하나라도 빠졌는지
        internal static bool HasMissingGlossaryToken(string translated, List<string> tokens)
        {
            if (tokens == null || tokens.Count == 0) return false;
            var seen = new HashSet<int>();
            if (!string.IsNullOrEmpty(translated))
            {
                foreach (Match m in TokenPlaceholder.Matches(translated))
                {
                    int idx;
                    if (int.TryParse(m.Groups[1].Value, out idx)) seen.Add(idx);
                }
            }
            for (int i = 0; i < tokens.Count; i++)
                if (Glossary.ContainsHangul(tokens[i]) && !seen.Contains(i)) return true;
            return false;
        }

        internal static ProtectedText PreprocessForEngine(string source, bool protectTokens)
        {
            return PreprocessForEngine(source, protectTokens, true);
        }

        // "$1.2 billion" 은 수만 숨기면 번역기가 "LMTK0억"(1.2억, 열 배 작다)으로 옮긴다. 다 쓴 수("$1,200,000,000")로 보내면 수를 그대로 두고
        //  앞뒤 말(약, 이상, 사이)도 바르게 옮긴다. 번역 뒤 "12억"으로 줄인다. "2 to 3 billion" 은 앞의 수에도 단위를 붙인다
        private const string DollarLand = "(?:US|CA|AU|NZ|HK|NT|A|C|S)?";
        private static readonly Regex BigAmount = new Regex(
            @"(?<![\w.,])(?:(?<cur>" + DollarLand + @"\$|[€£¥₩])\s?)?" +
            @"(?:(?<n0>\d+(?:\.\d+)?)(?<to>[-–~]|\s+(?:to|or)\s+|(?<=\bbetween\s+\S+)\s+and\s+)(?:(?:" + DollarLand + @"\$|[€£¥₩])\s?)?)?" +
            @"(?<n>\d{1,3}(?:,\d{3})+|\d+(?:\.\d+)?)[\s-](?<u>thousand|million|billion|trillion)\b(?:[\s-](?<cur2>dollars?|euros?|pounds|yen|won|people)\b)?",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        // "$100K" 는 "100만 달러"(열 배)나 "1억"(천 배)이, "$25M" 은 "25만 달러"(백분의 일)가 되기도 한다. 이것도 다 쓴 수로 보낸다.
        //  "$500K-$1M" 은 저마다 단위가 있으니 따로 보고, "$2-3M" 만 앞의 수에도 단위를 붙인다
        private static readonly Regex ShortAmount = new Regex(
            @"(?<![\w.,])(?<cur>" + DollarLand + @"\$|[€£¥₩])\s?" +
            @"(?:(?<n0>\d+(?:\.\d+)?)(?<to>[-–~]|\s+(?:to|or)\s+))?" +
            @"(?<n>\d{1,3}(?:,\d{3})+|\d+(?:\.\d+)?)(?<u>k|mn?|bn?|tn)(?!\w)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        // 사람 수나 횟수도 같다: "Over 100K people" 이 "100만 명"이 된다. "4K monitor", "5K run", "7B parameters" 는 수가 아니라 이름이므로 뒤의 말을 정해 둔다
        private static readonly Regex ShortCount = new Regex(
            @"(?<![\w.,$€£¥₩])(?<n>\d{1,3}(?:,\d{3})+|\d+(?:\.\d+)?)(?<u>[kKMB])(?=\+?\s+(?:[a-z]+\s+)?" +
            @"(?i:people|users|followers|subscribers|members|students|employees|workers|customers|visitors|residents|fans|players|viewers|readers|listeners|patients|children|voters|views|likes|downloads|installs|signatures|votes|jobs|homes|households|copies|tickets)\b)",
            RegexOptions.Compiled);
        private static IEnumerable<Match> AmountsIn(string source)
        {
            return BigAmount.Matches(source).Cast<Match>().Concat(ShortAmount.Matches(source).Cast<Match>()).Concat(ShortCount.Matches(source).Cast<Match>());
        }
        private static bool AmountValue(Match m, string number, out decimal v)
        {
            if (!decimal.TryParse(number.Replace(",", ""), System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture, out v) || v > 100000m) return false;
            string u = m.Groups["u"].Value.ToLowerInvariant();
            v *= u == "million" || u == "m" || u == "mn" ? 1000000m : u == "billion" || u == "b" || u == "bn" ? 1000000000m : u == "trillion" || u == "tn" ? 1000000000000m : 1000m;
            return v == decimal.Truncate(v);
        }
        private static string Digits(decimal v) { return v.ToString("#,0", System.Globalization.CultureInfo.InvariantCulture); }
        private static string KoreanNumber(decimal v)
        {
            var sb = new StringBuilder();
            decimal[] size = { 1000000000000m, 100000000m, 10000m, 1m };
            string[] name = { "조", "억", "만", "" };
            for (int i = 0; i < 4; i++)
            {
                decimal part = decimal.Truncate(v / size[i]);
                v -= part * size[i];
                if (part > 0) sb.Append(sb.Length > 0 ? " " : "").Append(Digits(part)).Append(name[i]);
            }
            return sb.ToString();
        }
        private static string MoneyKo(string cur)
        {
            switch (cur.ToUpperInvariant())
            {
                case "$": case "US$": return " 달러";
                case "HK$": return " 홍콩 달러";
                case "CA$": case "C$": return " 캐나다 달러";
                case "AU$": case "A$": return " 호주 달러";
                case "NZ$": return " 뉴질랜드 달러";
                case "NT$": return " 대만 달러";
                case "S$": return " 싱가포르 달러";
                case "€": return " 유로";
                case "£": return " 파운드";
                case "¥": return " 엔";
                case "₩": return " 원";
                default: return "";
            }
        }
        // 뜻이 하나로 정해지는 큰 수인가. "15 million people" 같은 것은 번역기가 바르게 옮기므로 그대로 둔다
        private static bool IsBigAmount(Match m, out decimal low, out decimal v)
        {
            low = 0m;
            if (!AmountValue(m, m.Groups["n"].Value, out v)) return false;
            bool range = m.Groups["n0"].Success;
            if (range && (!AmountValue(m, m.Groups["n0"].Value, out low) || low >= v)) { low = 0m; range = false; }   // "from 10 to 1.5 billion": 단위는 뒤의 수에만
            return range || m.Groups["n"].Value.IndexOf('.') > 0 || !string.Equals(m.Groups["u"].Value, "million", StringComparison.OrdinalIgnoreCase);
        }
        internal static string KoreanAmount(Match m)
        {
            decimal low, v;
            if (!IsBigAmount(m, out low, out v)) return null;
            if (low == 0m && m.Groups["n0"].Success) return null;
            string cur2 = m.Groups["cur2"].Value.ToLowerInvariant();
            string noun = m.Groups["cur"].Success ? MoneyKo(m.Groups["cur"].Value) : cur2.StartsWith("dollar") ? " 달러" : cur2.StartsWith("euro") ? " 유로" : cur2 == "pounds" ? " 파운드" : cur2 == "yen" ? " 엔" : cur2 == "won" ? " 원" : cur2 == "people" ? " 명" : "";
            return (low > 0m ? KoreanNumber(low) + "~" : "") + KoreanNumber(v) + noun;
        }
        private static string SpellAmounts(string text)
        {
            MatchEvaluator spell = delegate(Match m)
            {
                decimal low, v;
                if (!IsBigAmount(m, out low, out v)) return m.Value;
                string cur = m.Groups["cur"].Value, cur2 = m.Groups["cur2"].Value;
                if (cur2.StartsWith("dollar", StringComparison.OrdinalIgnoreCase)) cur = "";          // "$1.2-billion-dollar company"
                string head = low > 0m ? cur + Digits(low) + m.Groups["to"].Value + cur : m.Groups["n0"].Success ? m.Value.Substring(0, m.Groups["n"].Index - m.Index) : cur;
                return head + Digits(v) + (cur2.Length > 0 ? " " + cur2 : "");
            };
            return ShortCount.Replace(ShortAmount.Replace(BigAmount.Replace(text, spell), spell), spell);
        }
        // 번역기가 망가뜨리던 조각(½, 10⁶, m², .NET). 예전 판이 저장한 번역에 그대로 없으면 틀린 번역이다
        private static readonly Regex ExactPiece = new Regex(@"(?<![\w.])\d+[\u00BC-\u00BE\u2150-\u215E](?!\w)|\b\d[\d.,]*[\u2070\u00B9\u00B2\u00B3\u2074-\u207F]+|(?<![A-Za-z])(?:mm|cm|km|m|ft|in)[\u00B2\u00B3]|(?<!\w)\.NET\b", RegexOptions.Compiled);
        // 번역 기억을 읽을 때: 늘 같은 꼴의 잘못은 바로잡고, 수가 틀린 것은 버려(false) 다시 옮기게 한다.
        //  외부 AI 의 답(external)은 버리지 않는다: "25㎡", "1과 1/2컵"처럼 달리 적었을 뿐인데, 버리면 켤 때마다 돈을 내고 다시 묻는다
        internal static bool Reread(string source, ref string korean, bool external = false)
        {
            if ((!ShortenAmounts(source, ref korean) || SaysMoreInstead(source, korean)) && !external) return false;
            if (!external) foreach (Match m in ExactPiece.Matches(source)) if (korean.IndexOf(m.Value, StringComparison.Ordinal) < 0) return false;
            korean = LabelPatterns.Fix(source, FixNewTerms(CutEcho(korean)));
            return korean.Length > 0;
        }
        internal static bool LostAmount(string source, string translated)
        {
            string t = translated ?? "";
            return !ShortenAmounts(source, ref t);
        }
        // 우리말 뒤에 영어 원문이 통째로 붙은 것을 잘라 낸다. 뒤에 우리말 문장이 이어지면 그 문장의 첫 낱말("… message. GitHub Copilot에")은 남긴다
        private static string CutEcho(string result)
        {
            if (result.Length < 20) return result;
            result = ArgosEnglishEchoMid.Replace(result, delegate(Match m)
            {
                string seg = m.Groups[1].Value;
                if (seg.Length < 18) return m.Value;
                int end = m.Index + m.Length < result.Length ? seg.LastIndexOf(". ", StringComparison.Ordinal) : -1;
                return end >= 17 ? seg.Substring(end + 1) : "";
            });
            return MultiSpaces.Replace(result, " ").Trim();
        }

        private static string FixNewTerms(string korean)
        {
            return AfterNewTerm.Replace(korean, m => m.Value == "을" ? "를" : m.Value == "은" ? "는" : m.Value == "이" ? "가" : m.Value == "과" ? "와" : "로");
        }

        // 우리말 글에 그 수가 어떤 꼴로든 적혀 있는가("2,500만", "2500만", "2천5백만", "1억 2천만"). AI 의 맞는 답을 적는 꼴이 다르다고 버리면 돈을 내고 다시 묻는다
        private static readonly Regex NumberPart = new Regex(@"(?<n>\d[\d,]*(?:\.\d+)?)\s?(?<s>[천백십])?(?<b>[조억만])?", RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static bool Says(string korean, decimal wanted)
        {
            decimal total = 0m, small = 0m;
            int end = -9;
            foreach (Match m in NumberPart.Matches(korean))
            {
                decimal v;
                if (!decimal.TryParse(m.Groups["n"].Value.Replace(",", ""), System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture, out v) || v > 1000000000000000m) continue;
                if (m.Index > end + 1) total = small = 0m;
                string s = m.Groups["s"].Value, b = m.Groups["b"].Value;
                small += v * (s == "천" ? 1000m : s == "백" ? 100m : s == "십" ? 10m : 1m);
                if (b.Length > 0) { total += small * (b == "조" ? 1000000000000m : b == "억" ? 100000000m : 10000m); small = 0m; }
                if (total + small == wanted) return true;
                end = m.Index + m.Length;
            }
            return false;
        }

        private static readonly Regex SaysMoney = new Regex(@"달러|유로|파운드|엔(?![가-힣]{2})|\d\s?원|[$€£¥₩]", RegexOptions.CultureInvariant);
        // 다 쓴 수를 "12억 달러"로 줄인다. 원문의 큰 수가 번역에 하나라도 없으면 false
        internal static bool ShortenAmounts(string source, ref string korean)
        {
            bool all = true;
            if (string.IsNullOrEmpty(source)) return true;
            foreach (Match m in AmountsIn(source))
            {
                decimal low, v;
                if (!IsBigAmount(m, out low, out v)) continue;
                string money = m.Groups["cur"].Success ? MoneyKo(m.Groups["cur"].Value) : "";
                foreach (decimal one in low > 0m ? new[] { v, low } : new[] { v })
                {
                    string ko = KoreanNumber(one), before = korean;
                    // 돈인데 번역기가 사람 수로 읽은 것("More than $1B was donated" → "10억 명 이상")도 돈으로 되돌린다.
                    //  돈이 따로 적혀 있으면 그 수는 정말 사람 수다("We paid $1K to 1,000 people")
                    korean = Regex.Replace(korean, @"(?:(?<![A-Za-z])(?<cur>" + DollarLand + @"\$|[€£¥₩]))?\s?(?<![\d.,])" + Regex.Escape(Digits(one)) + @"(?![\d]|[.,]\d)(?<sp>\s?)(?<noun>달러|유로|파운드|엔|원|" + (money.Length > 0 && !SaysMoney.IsMatch(korean) ? "명|" : "") + "(?=[명개년]))?", delegate(Match k)
                    {
                        string noun = k.Groups["noun"].Value == "명" ? "달러" : k.Groups["noun"].Value, sign = k.Groups["cur"].Value;
                        return (k.Value[0] == ' ' ? " " : "") + ko +
                            (noun == "달러" && money.Length > 0 ? money : noun.Length > 0 || (k.Groups["noun"].Success && ko != Digits(one)) ? " " + noun : (sign.Length > 0 ? MoneyKo(sign) : "") + k.Groups["sp"].Value);
                    });
                    if (korean != before || korean.IndexOf(ko, StringComparison.Ordinal) >= 0) korean = Glossary.FixParticles(korean, new List<string> { ko + money, ko });
                    else if (!Says(korean, one) && korean.IndexOf(m.Groups["n"].Value + m.Groups["u"].Value, StringComparison.OrdinalIgnoreCase) < 0) all = false;   // "$100K" 를 그대로 둔 답도 맞는 답이다
                }
                if (low > 0m) korean = Regex.Replace(korean, "(" + Regex.Escape(KoreanNumber(low)) + "(?:" + money + @")?)\s?[-–~]\s?(?=" + Regex.Escape(KoreanNumber(v)) + ")", "$1~");
            }
            return all;
        }

        // "No more than 5 files" 를 오프라인 번역기는 "5개 이상의 파일"로 거꾸로 옮긴다. 뜻이 같은 "Up to 5 files" 는 바르게 옮긴다("최대 5개")
        //  "must be no more than 10 MB" 는 "must not exceed 10 MB" 로 바꾼다("up to" 로는 "최대 10MB 여야 합니다"가 된다)
        private static readonly Regex NoMoreThan = new Regex(@"\b(?:no|not)\s+(?:more|longer)\s+than\s+(?:(?<word>once|twice)\b|(?=[-−+]?[$€£¥₩]?\d|(?:one|two|three|four|five|six|seven|eight|nine|ten|twelve|fifteen|twenty|thirty|half|an?\s+(?:second|minute|hour|day|week|month|year|dozen|few|couple|handful))\b))", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex MustBeNoMoreThan = new Regex(@"\b(?<must>must|shall|should|may|can|cannot)\s+(?:not\s+be|be\s+(?:no|not))\s+(?:more|longer)\s+than\s+(?=[$€£¥₩]?\d)(?!\d[\d.,]*\s+\w+\s+(?:late|overdue|early|behind|away|apart|off|out)\b)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        // "at least 8 but no more than 20 characters" 는 "최대 20자 이상"이 되므로 "between 8 and 20 characters" 로 보낸다("8~20자 사이")
        private static readonly Regex LeastAndMost = new Regex(@"\bat\s+least\s+(?<a>\d+)(?<n>\s+(?:characters?|letters?|digits?))?(?:\s*,|\s+but|\s+and)\s+(?:(?:no|not)\s+(?:more|longer)\s+than|at\s+most)\s+(?<b>\d+)(?(n)(?:\s+(?:characters?|letters?|digits?))?(?=\s*(?:$|[^\w\s]|(?:long|in|and|or|with)\b))|(?<n>\s+(?:characters?|letters?|digits?)))\b(?![.,]?\d)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        // "No more than half of the members", "Up to half of …" 도 "절반 이상"이 된다
        private static readonly Regex HalfOf = new Regex(@"\b(?:(?:no|not)\s+more\s+than|up\s+to|at\s+most)\s+half\s+(?=of\b)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        // 그렇게 거꾸로 옮긴 답인가: 원문은 "넘지 않는"인데 우리말은 부정하는 말 없이 "이상"
        private static readonly Regex Negative = new Regex(@"없|않|못|말[고아것]|금지|불가|안\s|아니", RegexOptions.CultureInvariant);
        private static bool SaysMoreInstead(string source, string korean)
        {
            return korean.IndexOf("이상", StringComparison.Ordinal) >= 0 && NoMoreThan.IsMatch(source) && !Negative.IsMatch(korean);
        }

        internal static ProtectedText PreprocessForEngine(string source, bool protectTokens, bool useGlossary)
        {
            string normalized = OfflineEngine.NormalizeCacheKey(source);
            normalized = normalized.Replace('’', '\'').Replace('‘', '\'').Replace('“', '"').Replace('”', '"');
            normalized = NormalizeAllCaps(normalized);

            var tokens = new List<string>();
            if (!protectTokens || normalized.Length == 0)
                return new ProtectedText(normalized, tokens);

            // 여기부터는 오프라인 번역기에만 보내는 글이다. 외부 AI 에는 원문 그대로 보낸다
            normalized = LeastAndMost.Replace(normalized, m => (char.IsUpper(m.Value[0]) ? "Between " : "between ") + m.Groups["a"].Value + " and " + m.Groups["b"].Value + m.Groups["n"].Value.ToLowerInvariant().TrimEnd('s') + "s");
            normalized = HalfOf.Replace(normalized, m => char.IsUpper(m.Value[0]) ? "Half or less " : "half or less ");
            normalized = MustBeNoMoreThan.Replace(normalized, "${must} not exceed ").Replace("cannot not exceed", "cannot exceed");
            normalized = NoMoreThan.Replace(normalized, delegate(Match m)
            {
                string word = m.Groups["word"].Value.ToLowerInvariant();
                string to = word == "once" ? "up to one time" : word == "twice" ? "at most 2 times" : "up to ";
                return char.IsUpper(m.Value[0]) ? char.ToUpperInvariant(to[0]) + to.Substring(1) : to;
            });

            // 처음에는 다 쓴 수로, 그 수가 번역에서 사라져 다시 할 때(useGlossary == false)는 이름표로 숨겨 보낸다
            MatchEvaluator hide = delegate(Match m)
            {
                string ko = KoreanAmount(m);
                if (ko == null) return m.Value;
                tokens.Add(ko);
                return "LMTK" + (tokens.Count - 1);
            };
            string counted = useGlossary ? SpellAmounts(normalized) : ShortCount.Replace(ShortAmount.Replace(BigAmount.Replace(normalized, hide), hide), hide);
            string replaced = ProtectPattern.Replace(counted, delegate(Match m)
            {
                int idx = tokens.Count;
                tokens.Add(m.Value);
                return "LMTK" + idx;
            });
            // 용어집 용어도 이름표로 숨긴다 (번역 뒤 정해 둔 한글로 바꿔 끼움)
            if (useGlossary) replaced = Glossary.Protect(replaced, tokens, normalized);
            return new ProtectedText(replaced, tokens);
        }

        // 로마 숫자 번호를 "I(나)" 로 옮기거나("I. Background" → "나는. 배경") 작은 글자로 바꾼 것("II. RELATED WORK" → "Ii. 관련 업무")을 되돌린다
        private static readonly Regex RomanNumber = new Regex(@"^(?:I{1,3}|IV|VI{0,3}|IX|XI{0,3}|X)\.(?=\s+[A-Z])", RegexOptions.Compiled);
        private static readonly Regex OddRoman = new Regex(@"^(?:나는|저는|나|[IVX][ivx]{1,3})\.(?=\s)", RegexOptions.Compiled);

        internal static string PostprocessTranslation(string translated, List<string> tokens, bool isIdeContext, string sourceText = null)
        {
            if (string.IsNullOrWhiteSpace(translated)) return "";
            string result = translated.Trim();
            Match roman = RomanNumber.Match(sourceText ?? "");
            if (roman.Success) result = OddRoman.Replace(result, roman.Value, 1);

            ShortenAmounts(sourceText, ref result);
            if (tokens != null && tokens.Count > 0)
            {
                var back = new HashSet<int>();
                result = TokenPlaceholder.Replace(result, delegate(Match m)
                {
                    int idx;
                    if (int.TryParse(m.Groups[1].Value, out idx) && idx >= 0 && idx < tokens.Count)
                    {
                        back.Add(idx);
                        return tokens[idx];
                    }
                    return m.Value;
                });
                if (back.Count < tokens.Count)
                    result = OddPlaceholder.Replace(result, delegate(Match m)
                    {
                        int idx;
                        bool odd = int.TryParse(m.Groups[1].Value, out idx) && idx < tokens.Count && !back.Contains(idx) &&
                            (sourceText ?? "").IndexOf(m.Value, StringComparison.OrdinalIgnoreCase) < 0;
                        return odd ? tokens[idx] : m.Value;
                    });

                // 되돌린 용어집 한글 뒤의 조사를 받침에 맞게 고친다
                var insertedTerms = new List<string>();
                for (int i = 0; i < tokens.Count; i++)
                    if (Glossary.ContainsHangul(tokens[i])) insertedTerms.Add(tokens[i]);
                if (insertedTerms.Count > 0)
                    result = Glossary.FixParticles(result, insertedTerms);
            }

            // Apply UI glossary fixes for more natural Korean software phrasing.
            for (int i = 0; i < CommonGlossaryFixes.Length; i++)
            {
                string bad = CommonGlossaryFixes[i].Key;
                if (result.IndexOf(bad, StringComparison.Ordinal) >= 0)
                    result = result.Replace(bad, CommonGlossaryFixes[i].Value);
            }

            // 개발 도구 화면이라도 원문에 branch 가 있을 때만 '지점'을 '브랜치'로 바꾼다 ("중단 지점"이 "중단 브랜치"가 되지 않게)
            if (isIdeContext && sourceText != null &&
                sourceText.IndexOf("branch", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                if (result.IndexOf("지점", StringComparison.Ordinal) >= 0)
                    result = result.Replace("지점", "브랜치");
            }
            result = FixNewTerms(result);

            // Reject severe neural repetition hallucinations ("의 의 의 의...", "의의의의...", "어어어어...").
            if (IsDegenerateTranslation(result)) return "";

            // Strip accidental Markdown bold/italic emphasis markers (**text**, *text*) returned by LLMs.
            if (result.IndexOf('*') >= 0)
            {
                result = Regex.Replace(result, @"\*\*([^*\r\n]+)\*\*", "$1");
                result = Regex.Replace(result, @"(?<!\S)\*([^*\r\n]+)\*(?!\w)", "$1");
            }

            // 번역기가 자주 붙여 쓰는 '-야 하다' 띄어쓰기 ("계산해야합니다" → "계산해야 합니다", "양생을해야" → "양생을 해야")
            if (result.IndexOf("야합", StringComparison.Ordinal) >= 0 || result.IndexOf("야할", StringComparison.Ordinal) >= 0 ||
                result.IndexOf("야했", StringComparison.Ordinal) >= 0)
                result = MustDoSpacing.Replace(result, "$1야 $2");
            result = ObjectThenDoSpacing.Replace(result, "$1 $2");

            // Clean repetition hallucinations and awkward punctuation spacing.
            result = RepeatWordFix.Replace(result, "$1");
            result = SpaceBeforePunct.Replace(result, "$1");
            result = MultiSpaces.Replace(result, " ");
            result = result.Trim();

            // Strip stray OCR prefix punctuation (": ", "* ", "*A ") if any survived translation.
            Match noisyPrefix = StrayOcrResultPrefix.Match(result);
            if (noisyPrefix.Success && result.Length > noisyPrefix.Length + 1)
            {
                string after = result.Substring(noisyPrefix.Length).TrimStart();
                result = (result[0] == ':' && after.Length >= 18) ? ("• " + after) : after;
            }

            // Strip Argos English-source echo hallucination glued right after Korean text
            // (e.g., "예제 코드 읽기Reading the example code" -> "예제 코드 읽기",
            //  "라이브러리입니다.SQLite is an in-process library..." -> "라이브러리입니다.").
            result = CutEcho(result);

            // Strip awkward standalone topic particle appended by NMT to untranslated tech/brand names
            // (e.g. "JavaScript는" -> "JavaScript", "CSS는" -> "CSS", "DEV Shop은" -> "DEV Shop").
            Match topicMatch = StrayAsciiTopicParticle.Match(result);
            if (topicMatch.Success)
                result = topicMatch.Groups[1].Value;

            // 원문이 문장이 아닌 짧은 이름표(5낱말 이하, 끝에 문장부호 없음)면 끝에 붙은 '은/는'을 뗀다
            if (IsShortLabelSource(sourceText) && result.Length <= 24)
                result = StripTopicParticle(result);

            // v6.0.4 늘 같은 꼴로 나오는 잘못("분류: 영화", "검색 음악", "업로드 됨", "3 일 전")을 바로잡는다
            return LabelPatterns.Fix(sourceText, result);
        }

        // 짧은 이름표 끝에 번역기가 붙인 조사 '은/는'만 뗀다 ("4.2 피복층은" → "4.2 피복층").
        //  v6.0.4 "좋은"·"같은"·"움직이는"처럼 꾸미는 말의 끝은 그대로 둔다(예전에는 Good 이 "좋", Same 이 "같"으로 나왔다).
        internal const string StemsBeforeEun = "같많좋남찾받읽얻않깊높넓늦짧얕닫묶놓넣앉잃쌓덮젖늙낡벗맺잊섞붉밝맑굵얇젊붙줍굳곧찮좁짙옅묽싶";
        private const string StemsBeforeNeun = "하되르꾸추";
        private const string OneSyllableNouns = "것곳일날때탭값앱창열행줄답팁글책집돈물문길방팀셀섬맵점선면층폭말키표수비";
        private static readonly Regex ModifyingVerb = new Regex(
            "(?:만드|흔드|보이|움직이|쌓이|기다리|올리|내리|달리|걸리|떨어지|사라지|가지|나타나|나타내|보내|끝내|일어나|배우|나누|이루|다루|고치|남기|옮기|즐기|숨기|지키|시키|가리키|살피|들어오|들어가|다가오|떠오|돌아가|떠나|만나|지나|빛나|불타|잠자|깨어나|태어나|지나가|삼키|속삭이|반짝이|깜박이|[가-힣][어아]가)는$",
            RegexOptions.Compiled);

        internal static bool IsModifyingVerb(string label)
        {
            return ModifyingVerb.IsMatch(label);
        }

        internal static string StripTopicParticle(string label)
        {
            int n = label.Length;
            if (n < 2 || (label[n - 1] != '은' && label[n - 1] != '는')) return label;
            char before = label[n - 2];
            if (before < '가' || before > '힣') return label;
            bool eun = label[n - 1] == '은', closed = (before - '가') % 28 != 0;
            if (closed != eun) return label;                       // 조사는 받침 뒤에 '은', 받침 없는 글자 뒤에 '는'만 온다 ("있는", "나은" 은 조사가 아님)
            bool oneSyllable = n < 3 || label[n - 3] < '가' || label[n - 3] > '힣';
            if (oneSyllable) return OneSyllableNouns.IndexOf(before) >= 0 ? label.Substring(0, n - 1) : label;
            if ((eun ? StemsBeforeEun : StemsBeforeNeun).IndexOf(before) >= 0 || ModifyingVerb.IsMatch(label)) return label;
            return label.Substring(0, n - 1);
        }

        // 숫자 범위인가 ("1.5 to 2.0", "1.5to2.0", "10 - 20 m"). 전화번호·점수·날짜 꼴("555-1234", "2024-12")은 아니다
        internal static bool IsNumberRange(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            Match m = NumberRange.Match(TextFilters.Normalize(text));
            return m.Success && IsRealRange(m);
        }

        // 문장이 아닌 짧은 이름표인가 (5낱말 이하, 끝에 문장부호 없음): 제목·표 칸·메뉴
        private static bool IsShortLabelSource(string sourceText)
        {
            if (string.IsNullOrWhiteSpace(sourceText)) return false;
            string s = sourceText.Trim();
            if (SentenceLikeSource.IsMatch(s)) return false;
            return s.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).Length <= 5;
        }

        internal static bool IsDegenerateTranslation(string translated)
        {
            if (string.IsNullOrWhiteSpace(translated)) return false;
            if (DegenerateHangulRepeat.IsMatch(translated)) return true;

            int hangulCount = 0;
            var unique = new HashSet<char>();
            for (int i = 0; i < translated.Length; i++)
            {
                char c = translated[i];
                if (c >= '\uAC00' && c <= '\uD7A3')
                {
                    hangulCount++;
                    if (unique.Count <= 4) unique.Add(c);
                }
            }
            return hangulCount >= 12 && unique.Count <= 3;
        }
    }
}
