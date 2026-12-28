using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace Lumi
{
    // OCR 로 읽은 한 줄을 다듬는다.
    // 1) 줄 맨 앞 아이콘 조각 떼기: ▲ 같은 아이콘이 "4", "“", "‘", "\" 로 읽혀 첫 낱말에 붙은 것 ("4Novana" → "Novana")
    // 2) 붙은 낱말 띄우기: 띄어쓰기가 사라져 붙은 낱말을 영어 어휘로 나눈다 ("Ageneral" → "A general", "3hrsago" → "3 hrs ago")
    //    어휘는 내장 Bergamot 번역기의 영어 어휘 파일(engine\srcvocab.enko.spm)에서 '낱말 첫머리' 조각만 꺼내 쓴다 (새로 받을 파일 없음).
    internal static class OcrTextFixer
    {
        private static volatile Dictionary<string, float> vocab; // 소문자 낱말 → 점수(클수록 흔한 낱말)
        private static readonly object initLock = new object();
        private static string loadedFrom;

        // 흔한 낱말로 볼 점수 문턱 (SentencePiece 점수는 log 확률이라 음수, 0 에 가까울수록 흔함)
        internal static float MinPartScore = -10.5f;

        private static readonly HashSet<string> ShortWords = new HashSet<string>(StringComparer.Ordinal)
        {
            "a", "i", "an", "as", "at", "be", "by", "do", "go", "he", "if", "in", "is", "it", "me", "my", "no",
            "of", "on", "or", "so", "to", "up", "us", "we", "am"
        };

        internal static int VocabCount { get { Dictionary<string, float> v = vocab; return v == null ? 0 : v.Count; } }

        internal static void Init(string engineDirectory)
        {
            if (string.IsNullOrEmpty(engineDirectory)) return;
            string path = Path.Combine(engineDirectory, "srcvocab.enko.spm");
            lock (initLock)
            {
                if (vocab != null && string.Equals(loadedFrom, path, StringComparison.OrdinalIgnoreCase)) return;
                var map = new Dictionary<string, float>(StringComparer.Ordinal);
                try
                {
                    if (File.Exists(path)) ReadSentencePieceWords(File.ReadAllBytes(path), map);
                }
                catch { }
                vocab = map;
                loadedFrom = path;
            }
        }

        internal static bool TryGetScore(string word, out float score)
        {
            score = 0;
            Dictionary<string, float> v = vocab;
            return v != null && !string.IsNullOrEmpty(word) && v.TryGetValue(word.ToLowerInvariant(), out score);
        }

        // 사전·용어집에 든 낱말도 아는 낱말로 본다(v6.0.4). 어휘 파일에는 "seabed", "caisson" 같은 전문 낱말이 없다.
        private static volatile HashSet<string> taught = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        internal static void Teach(IEnumerable<string> texts)
        {
            var words = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string t in texts)
                for (int i = 0; i < t.Length; )
                {
                    int j = i;
                    while (j < t.Length && ((t[j] >= 'A' && t[j] <= 'Z') || (t[j] >= 'a' && t[j] <= 'z'))) j++;
                    if (j - i >= 4) words.Add(t.Substring(i, j - i));
                    i = Math.Max(j, i + 1);
                }
            taught = words;
        }

        internal static bool Knows(string word, out float score)
        {
            if (TryGetScore(word, out score)) return true;
            score = -10f;
            return word != null && taught.Contains(word);
        }

        // SentencePiece 모델(protobuf)에서 "▁낱말" 조각과 점수를 읽는다.
        private static void ReadSentencePieceWords(byte[] data, Dictionary<string, float> map)
        {
            int pos = 0;
            while (pos < data.Length)
            {
                ulong key = ReadVarint(data, ref pos);
                int field = (int)(key >> 3), wire = (int)(key & 7);
                if (wire == 2)
                {
                    int len = (int)ReadVarint(data, ref pos);
                    if (field == 1) ReadPiece(data, pos, len, map);
                    pos += len;
                }
                else if (wire == 0) ReadVarint(data, ref pos);
                else if (wire == 5) pos += 4;
                else if (wire == 1) pos += 8;
                else break;
            }
        }

        private static void ReadPiece(byte[] data, int start, int length, Dictionary<string, float> map)
        {
            int pos = start, end = start + length;
            string piece = null;
            float score = 0;
            while (pos < end)
            {
                ulong key = ReadVarint(data, ref pos);
                int field = (int)(key >> 3), wire = (int)(key & 7);
                if (wire == 2)
                {
                    int len = (int)ReadVarint(data, ref pos);
                    if (field == 1) piece = Encoding.UTF8.GetString(data, pos, len);
                    pos += len;
                }
                else if (wire == 5)
                {
                    if (field == 2) score = BitConverter.ToSingle(data, pos);
                    pos += 4;
                }
                else if (wire == 0) ReadVarint(data, ref pos);
                else if (wire == 1) pos += 8;
                else return;
            }
            if (piece == null || piece.Length < 2 || piece[0] != '▁') return;
            string word = piece.Substring(1);
            for (int i = 0; i < word.Length; i++)
            {
                char c = word[i];
                if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z'))) return;
            }
            string lower = word.ToLowerInvariant();
            float old;
            if (!map.TryGetValue(lower, out old) || score > old) map[lower] = score;
        }

        private static ulong ReadVarint(byte[] data, ref int pos)
        {
            ulong result = 0;
            int shift = 0;
            while (pos < data.Length)
            {
                byte b = data[pos++];
                result |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) break;
                shift += 7;
                if (shift > 63) break;
            }
            return result;
        }

        // ── 1) 줄 맨 앞 아이콘 조각
        // 붙은 경우: "4Novana", "“An", "‘Version", "\Version" (뒤가 대문자+소문자로 시작하는 낱말)
        private static readonly Regex GluedIconPrefix = new Regex(@"^[4“‘\\|»¢•~](?=[A-Z][a-z])", RegexOptions.Compiled);
        // 띄어진 경우: "“ Largest", "• The" (숫자 4 는 "4 Ways" 같은 진짜 숫자일 수 있어 띄어진 경우에는 떼지 않음)
        private static readonly Regex SpacedIconPrefix = new Regex(@"^[“‘\\|»¢•~]\s+(?=[A-Z])", RegexOptions.Compiled);

        // 글머리표(둥근 점)를 읽은 것: "• The", "« Improved", "© The", "e Fixed" 뒤에 낱말이 셋 이상이면 지우지 않고 "• " 로 통일한다(새 항목 표시)
        private static readonly Regex BulletLikePrefix = new Regex(@"^[•·«»¢°©eo]\s+(?=[A-Z][A-Za-z'’\-]*\s+\S+\s+\S)", RegexOptions.Compiled);
        // 둥근 점을 마침표로 읽어 붙인 것: ".Improved support for" (".NET Core", ".Where(x" 는 아니다)
        private static readonly Regex DotBullet = new Regex(@"^\.(?!Net\b)(?=[A-Z][a-z]+\s+[a-z]+\s+\S)", RegexOptions.Compiled);
        private static readonly Regex TrailingBar = new Regex(@"(?<=[A-Za-z0-9.!?)])\s+\|\s*$", RegexOptions.Compiled);
        private static readonly Regex LeadingBar = new Regex(@"^\[\s+(?=[A-Z])", RegexOptions.Compiled);
        // 저작권·사진 출처 줄("© 2026 …", "© Example Images / Jane Sample", "© Example Space Agency")의 © 는 글머리표가 아니다
        //  해·Inc.·reserved 가 있거나, 낱말이 모두 대문자로 시작하면(이름) 저작권 줄로 본다
        private static readonly Regex CopyrightLine = new Regex(@"^©.*(?:\b(?:19|20)\d\d\b|[Rr]eserved|Inc\b|Ltd\b|LLC\b|[Cc]opyright|.©)|" +
            @"^©\s+(?:(?:[A-Z0-9&/|,.–-]\S*|of|and|the|for|in|at|de|la|van|von|der|und)(?:\s+|$))+$", RegexOptions.Compiled);

        internal static string StripLeadingIcon(string line)
        {
            if (string.IsNullOrEmpty(line) || line.Length < 3) return line;
            if (BulletLikePrefix.IsMatch(line) && !CopyrightLine.IsMatch(line)) return BulletLikePrefix.Replace(line, "• ", 1);
            if (DotBullet.IsMatch(line)) return "• " + line.Substring(1);
            // 단추·칸 테두리를 글자로 읽은 외딴 세로줄: "Subscribe |", "[ Download |"
            if (TrailingBar.IsMatch(line) && line.IndexOf('|') >= line.TrimEnd().Length - 1) line = TrailingBar.Replace(line, "");
            if (LeadingBar.IsMatch(line) && line.IndexOf(']') < 0) line = LeadingBar.Replace(line, "", 1);
            // 여는 따옴표는 닫는 따옴표가 같은 줄에 있으면 진짜 따옴표로 보고 그대로 둔다
            char first = line[0];
            if ((first == '“' && line.IndexOf('”') > 0) || (first == '‘' && line.IndexOf('’') > 0)) return line;
            string s = GluedIconPrefix.Replace(line, "", 1);
            s = SpacedIconPrefix.Replace(s, "", 1);
            return s;
        }

        // ── 2) 붙은 낱말 띄우기
        private static readonly Regex TokenSplitter = new Regex(@"\S+", RegexOptions.Compiled);
        private static readonly Regex CandidateCore = new Regex(@"^(?<lead>[\(\[""'“‘]*)(?<num>\d{0,3})(?<word>[A-Za-z]{4,30})(?<trail>[\)\]\.,;:!?""'”’]*)$", RegexOptions.Compiled);

        internal static string SplitRunTogetherWords(string line)
        {
            Dictionary<string, float> v = vocab;
            if (string.IsNullOrEmpty(line) || v == null || v.Count == 0) return line;
            return TokenSplitter.Replace(line, delegate(Match m)
            {
                string tok = m.Value;
                Match c = CandidateCore.Match(tok);
                if (!c.Success) return tok;
                string word = c.Groups["word"].Value;
                string num = c.Groups["num"].Value;
                // 낱말 가운데 대문자가 있으면(JavaScript, YouTube) 원래 붙여 쓰는 이름이므로 건드리지 않음
                for (int i = 1; i < word.Length; i++) if (word[i] >= 'A' && word[i] <= 'Z') return tok;
                string lower = word.ToLowerInvariant();
                float whole;
                if (num.Length == 0 && v.TryGetValue(lower, out whole)) return tok; // 이미 있는 낱말
                if (num.Length > 0 && v.TryGetValue(lower, out whole) && word.Length <= 5) return tok; // "3hrs", "10px" 는 그대로
                string split = BestSplit(word, v);
                if (split == null)
                {
                    if (num.Length > 0 && v.TryGetValue(lower, out whole) && whole >= MinPartScore)
                        return c.Groups["lead"].Value + num + " " + word + c.Groups["trail"].Value; // "3hours" → "3 hours"
                    return tok;
                }
                return c.Groups["lead"].Value + (num.Length > 0 ? num + " " : "") + split + c.Groups["trail"].Value;
            });
        }

// Split is attempted only for the safest case: an uppercase single-letter word "A"/"I" stuck to the next word ("Ageneral" → "A general").
        // Allowing general 2–3 word splits wrongly broke up real compound words like "Logout"→"Log out" and "Sidebar"→"Side bar",
        // so it was removed (in an English check of 2,459 lines, 62 lines were changed wrongly).
        // Real words that start with A/I where the rest is also a word (must not be split)
        private static readonly HashSet<string> AiWordExceptions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "iframe", "iframes", "irate", "amass", "aright", "abase", "abed", "akin", "alight", "amiss", "avow", "aloft",
            "afar", "atop", "ajar", "aglow", "askew", "astir", "adrift", "ashore", "abroad", "ablaze", "anew", "await",
            "awoke", "abide", "abode", "atone", "ascribe", "arise", "apart", "aside", "ahead", "alike", "aloud", "awake",
            "asleep", "aware", "away", "along", "alone", "amaze", "amid", "around", "arouse", "aboard", "afloat", "afoot",
            "agape", "aground", "alive", "anon", "apiece", "arose", "aspire", "assign", "astray", "aright", "avert",
            "ibid", "icon", "icons", "idle", "itself", "ivory", "inbox", "input", "inset", "insight", "invent"
        };

        private static string BestSplit(string word, Dictionary<string, float> v)
        {
            if (word.Length < 5 || !(word[0] == 'A' || word[0] == 'I')) return null;
            if (AiWordExceptions.Contains(word)) return null;
            if (!(word[1] >= 'a' && word[1] <= 'z')) return null;
            string rest = word.Substring(1).ToLowerInvariant();
            float s;
            if (!v.TryGetValue(rest, out s) || s < MinPartScore) return null;
            return word.Substring(0, 1) + " " + word.Substring(1);
        }

        private static bool PartOk(string part, char originalFirst, bool isFirst, Dictionary<string, float> v, out float score)
        {
            score = 0;
            if (part.Length == 1)
            {
                // 한 글자는 맨 앞의 대문자 "A"/"I" 만 인정 ("Ageneral" → "A general")
                if (!isFirst || !(originalFirst == 'A' || originalFirst == 'I')) return false;
                score = -3f;
                return true;
            }
            if (part.Length == 2 && !ShortWords.Contains(part)) return false;
            if (!v.TryGetValue(part, out score)) return false;
            return score >= MinPartScore;
        }

        // ── 3) 모양이 닮은 글자를 잘못 읽은 낱말 (v6.0.4): "siqn" → "sign", "Reguired" → "Required", "Opdate" → "Update"
        //    영어에는 q 뒤에 u 가 없는 낱말이 거의 없다. 바꾼 것이 흔한 낱말일 때만 고치고, 주소·파일 이름처럼 다른 기호가 낀 것은 건드리지 않는다.
        private static readonly Regex OddQ = new Regex(@"q(?!u)", RegexOptions.Compiled);
        private static readonly Regex LostU = new Regex(@"^O(?=pdat|pload|pgrad|pcoming|nknown|ninstall|nsubscrib|nlock|nread|ntitled|ncaught|nsaved|nmute|nable$)", RegexOptions.Compiled);

        internal static string FixMisreadLetters(string line)
        {
            Dictionary<string, float> v = vocab;
            if (string.IsNullOrEmpty(line) || v == null || v.Count == 0) return line;
            if (line.IndexOf('q') < 0 && line.IndexOf("gu", StringComparison.Ordinal) < 0 && line.IndexOf("Op", StringComparison.Ordinal) < 0 &&
                line.IndexOf("On", StringComparison.Ordinal) < 0) return line;
            return TokenSplitter.Replace(line, delegate(Match m)
            {
                Match c = CandidateCore.Match(m.Value);
                if (!c.Success || c.Groups["num"].Length > 0) return m.Value;
                string word = c.Groups["word"].Value;
                for (int i = 1; i < word.Length; i++) if (word[i] >= 'A' && word[i] <= 'Z') return m.Value;
                if (v.ContainsKey(word.ToLowerInvariant()) || word.StartsWith("faq", StringComparison.OrdinalIgnoreCase)) return m.Value;
                string plain = OddQ.Replace(word, "g");
                string withU = LostU.Replace(plain, "U");
                string right = null;
                if (withU != plain) right = withU;
                else if (plain != word && (IsCommon(plain, v) || (word.Length >= 5 && v.ContainsKey(plain.ToLowerInvariant())))) right = plain;
                else if (word.Length >= 6 && word.IndexOf("gu", StringComparison.Ordinal) >= 0 && IsCommon(word.Replace("gu", "qu"), v)) right = word.Replace("gu", "qu");
                return right == null ? m.Value : c.Groups["lead"].Value + right + c.Groups["trail"].Value;
            });
        }

        private static bool IsCommon(string word, Dictionary<string, float> v)
        {
            float score;
            return v.TryGetValue(word.ToLowerInvariant(), out score) && score >= MinPartScore;
        }

        // ── 4) 붙거나 어긋난 표시 (v6.0.4)
        // 목록 번호 뒤 빈칸이 사라진 것: "1.ALL DIMENSIONS ARE", "2.Introduction" (붙은 채로는 앞 항목과 한 문단으로 묶인다)
        private static readonly Regex GluedNumber = new Regex(@"^(\(?\d{1,2}[.)])(?=[A-Z][A-Za-z]+\s|[A-Z][a-z]{3,}\b)", RegexOptions.Compiled);
        // "4, CONCRETE COVER SHALL" (영국식 주소 "10, DOWNING STREET, LONDON" 은 그대로. "6, ASPHALT ROAD" 는 도면의 주다)
        private static readonly Regex CommaNumber = new Regex(@"^(\(?\d{1,2}),(?=\s+[A-Z]{2,}\s)(?:(?=(?:\s+[A-Z'.]+){0,2}\s+(?:ACCESS|ASPHALT|CONCRETE|EXISTING|PROPOSED|PAVED|GRAVEL|TEMPORARY|HAUL|OF)\s)|(?!(?:\s+[A-Z'.]+){1,3}\s+(?:STREET|ROAD|AVENUE|LANE|CRESCENT|TERRACE|GARDENS)\b\s*(?:,|$)))", RegexOptions.Compiled);
        private static readonly Regex GluedValue = new Regex(@"\b([A-Z]{4,})(\d+\.\d+)(?=$|\s)", RegexOptions.Compiled);                     // "SLIDING1.35"
        private static readonly Regex TwoEquals = new Regex(@"=\s=(?=\s?\d)", RegexOptions.Compiled);                                       // "(L= =20 m"
        // 도면 기호가 붙은 것: "SEE DETAILA", "SECTIONB-B" ("DETAILS", "TYPED" 는 낱말)
        private static readonly Regex GluedMark = new Regex(@"\b(?:(DETAIL|SECTION|VIEW)([A-RT-Z](?:-[A-Z])?)|(ZONE|TYPE|PHASE)([A-CE-QT-Z]))(?![A-Za-z0-9])", RegexOptions.Compiled);
        // 줄 첫머리의 "I" 를 "l" 이나 "T" 로 읽고 뒤 낱말에 붙인 것: "lagree", "Taccept", "l'm", "lam not a robot"
        private static readonly Regex GluedI = new Regex(@"^(?:[lT|]\s?(?=(?:agree|accept|have|want|understand|need|forgot|already|would|consent|confirm|don['’]?t|can['’]?t|acknowledge|certify|authorize)\b)|T(?=(?:AGREE|ACCEPT|CONSENT|CONFIRM|UNDERSTAND)\b)|[l|]\s?(?=am\s)|[l|](?=['’](?:m|ve|ll|d)\b))", RegexOptions.Compiled);
        private static readonly Regex AfterI = new Regex(@"^(?:agree|accept|am|have|had|was|will|want|wish|understand|need|forgot|already|would|could|can|cannot|should|must|did|do|consent|confirm|certify|authori[sz]e|acknowledge|think|know|(?:do|did|ca|wo|have)n['’]?t|AGREE|ACCEPT|AM|HAVE|CONSENT|CONFIRM|UNDERSTAND)$", RegexOptions.Compiled);
        // 세 낱말이 넘는 줄에서만 보는 말("| like this song"). 짧은 줄에서는 칸막이 뒤의 메뉴일 수 있다("| like")
        private static readonly Regex AfterILong = new Regex(@"^(?:like|love|hate|hope|feel|felt|found|got|just|thought|wanted|needed|bought|received|ordered|paid|tried|took|went|saw|said|made|knew|really|still|never|always|also|may|might|shall|wonder|guess|mean|prefer|believe|recommend|appreciate|noticed)$", RegexOptions.Compiled);
        internal static bool GoesWithI(string next, int words) { return AfterI.IsMatch(next) || (words > 3 && AfterILong.IsMatch(next)); }

        // 수 뒤의 단위를 잘못 읽은 것: "10 kN/n2", "18 kNém3" → "kN/m2", "kN/m3"; "80 mr." → "80 mm."
        private static readonly Regex OddUnit = new Regex(@"(?<=\d\s?)(kN|N|kgf?|tf?)\s?[/é|lI1]\s?(?:m|n|rn|r)([23²³])(?![A-Za-z0-9])", RegexOptions.Compiled);
        // 줄임표가 사라진 것: "DONT SHOW", "Cant connect" → "DON'T SHOW", "Can't connect"
        // 주소·파일 이름 안의 것("example.com/dont-panic")과 프랑스어 dont("dont 20 %")는 두고, 낱말이기도 한 "cant"(외팔보·궤도 캔트)·"wont"(습관)는 주어 뒤나 흔한 동사 앞에서만 고친다
        private static readonly Regex LostApostrophe = new Regex(@"(?<![A-Za-z'’/_.#@-])(?:(do|does|did|is|are|was|were|have|has|had|would|could|should)(n)(t)(?![A-Za-z'’/_-]|\s+(?:je|tu|il|elle|nous|vous|ils|elles|on|en|le|la|les|un|une|des|ce|cette|ces|ses|son|sa|leurs?|tout|toute|tous|toutes|certains|certaines|plusieurs|deux|trois|acte|l['’]|\d)(?![a-z]))|(?:(?<=\b(?:I|you|we|they|he|she|it|who|why)\s)(ca|wo)(n)(t)(?![A-Za-z'’/_-])|(?<!\b(?:the|of|an?|his|her|its|their|max(?:imum)?|min(?:imum)?|rail|track|design|applied|actual)\s)(ca|wo)(n)(t)(?=\s+(?:" +
            "be|believe|connect|open|find|load|play|save|sign|log|access|see|read|reach|delete|remove|create|update|install|send|receive|download|upload|start|stop|wait|do|get|use|go|help|hear|join|show|undo|verify|process|complete|continue|add|edit|move|rename|make|take|run|work|have|let|tell|remember|decide|fix|" +
            @"change|charge|turn|fit|stay|lose|count|keep|call|check|put|bring|stand|handle|support|break|hurt|last|allow|print|sleep|share|pay|reply|respond|affect|appear|happen|post|comment|vote|buy|watch|listen|talk|speak|choose|select|enter|leave|exit|quit|close|copy|paste|scan|pair|boot|launch|sync|export|import|unlock|reset|resume|pause|cancel|submit|upgrade|expire|reconnect|recognize|detect|afford|imagine|explain|understand|figure|know|say|ask|think|seem|it|you|we|they|login|(?-i:I(?=\s+[a-z]))" +
            @")\b)))", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex OddMillimetre = new Regex(@"(?<=\d\s?)(?:mr|rnm|mrn)(?=\.?(?:$|[\s,;)]))", RegexOptions.Compiled);

        internal static string FixMarks(string line)
        {
            if (string.IsNullOrEmpty(line) || line.Length < 4) return line;
            string s = GluedNumber.Replace(line, "$1 ", 1);
            s = CommaNumber.Replace(s, "$1.", 1);
            s = GluedValue.Replace(s, "$1 $2");
            if (s.IndexOf('=') >= 0) s = TwoEquals.Replace(s, "=");
            if (s.IndexOf("nt", StringComparison.OrdinalIgnoreCase) >= 0) s = LostApostrophe.Replace(s, "$1$4$7$2$5$8'$3$6$9");
            s = GluedMark.Replace(s, delegate(Match m) { return m.Groups[1].Value + m.Groups[3].Value + " " + m.Groups[2].Value + m.Groups[4].Value; });
            s = GluedI.Replace(s, delegate(Match m) { return s.Length > m.Length && (s[m.Length] == '\'' || s[m.Length] == '’') ? "I" : "I "; }, 1);
            if (s.IndexOf('m') >= 0 || s.IndexOf('n') >= 0 || s.IndexOf('r') >= 0)
            {
                s = OddUnit.Replace(s, "$1/m$2");
                s = OddMillimetre.Replace(s, "mm");
            }
            return s;
        }

        internal static string Fix(string line)
        {
            if (string.IsNullOrEmpty(line)) return line;
            string s = StripLeadingIcon(line);
            s = SplitRunTogetherWords(s);
            return FixMarks(FixMisreadLetters(s));
        }
    }
}
