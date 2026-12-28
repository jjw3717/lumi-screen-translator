using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Lumi
{
    // 전문 용어집 (항만·토목 등)
    // - glossary.tsv (기본, 업데이트 때 새것으로 바뀜) + user-glossary.tsv (사용자, 업데이트 때 보존, 같은 말이면 이쪽이 이김)
    // - 형식: 영어[탭]한글[탭]조건(없어도 됨). # 으로 시작하는 줄은 설명(무시).
    // - 조건(v6.0.4): 뜻이 갈리는 말에 붙인다. "+낱말 …" 같은 글에 그 낱말이나 조건 없는 다른 용어가 있을 때만 쓴다. "-낱말 …" 같은 글에 그 낱말이 있으면 쓰지 않는다.
    //   둘을 이어 적을 수 있다("+kpa soil -fee invoice"). 이때는 - 쪽이 이긴다.
    //   groin 은 항만 글에서는 돌제, 운동 경기 글에서는 사타구니다. 예전에는 어디서나 바꿔서 "돌제 부상"이 나왔다.
    // - 오프라인 번역(Bergamot·Argos): 번역 전에 용어를 이름표(LMTKn)로 숨기고, 번역 뒤 한글 용어로 바꿔 끼운 다음 조사(은/는·이/가…)를 받침에 맞춘다.
    // - AI 번역(Claude·Gemini·Ollama): 그 묶음에 나온 용어만 "이렇게 번역하라" 목록으로 지시문에 붙인다.
    // - 용어집 내용이 바뀌면 그 용어가 들어간 문장의 번역 기억 열쇠가 달라져서, 예전에 틀리게 기억한 번역을 다시 쓰지 않는다.
    internal static class Glossary
    {
        internal const string DefaultFileName = "glossary.tsv";
        internal const string UserFileName = "user-glossary.tsv";

        private sealed class Snapshot
        {
            internal readonly Dictionary<string, string> Terms; // 정규화한 영어 → 한글
            internal readonly Dictionary<string, Condition> Conditions; // 뜻이 갈리는 용어만: 정규화한 영어 → 쓰는 조건
            internal readonly Regex Pattern;                    // 용어가 없으면 null
            internal readonly string Signature;                 // 내용 지문 (번역 기억 열쇠에 붙임)

            internal Snapshot(Dictionary<string, string> terms, Dictionary<string, Condition> conditions, Regex pattern, string signature)
            {
                Terms = terms;
                Conditions = conditions;
                Pattern = pattern;
                Signature = signature;
            }
        }

        private sealed class Condition
        {
            private readonly Regex need;     // + 묶음. 없으면 null
            private readonly Regex block;    // - 묶음. 없으면 null
            internal readonly string Raw;

            private Condition(Regex need, Regex block, string raw)
            {
                this.need = need;
                this.block = block;
                Raw = raw;
            }

            // "+concrete cement* front_fender -illness*": + 나 - 가 붙은 낱말부터 그 뒤가 한 묶음이다.
            //  끝의 * 는 그렇게 시작하는 말 모두, _ 는 빈칸, 글자가 없는 것($)은 그 기호. 조건으로 읽을 수 없으면 null(조건 없음)
            internal static Condition Parse(string cell)
            {
                string raw = (cell ?? "").Trim();
                if (raw.Length < 2 || (raw[0] != '+' && raw[0] != '-')) return null;
                var needed = new List<string>();
                var blocked = new List<string>();
                List<string> into = needed;
                foreach (string token in raw.Split(new[] { ' ', '\t', ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string word = token;
                    if (word[0] == '+' || word[0] == '-')
                    {
                        into = word[0] == '+' ? needed : blocked;
                        word = word.Substring(1);
                    }
                    string stem = word.TrimEnd('*');
                    bool symbol = stem.Length > 0 && !stem.Any(char.IsLetterOrDigit);
                    if (stem.Length < (symbol ? 1 : 2)) continue;
                    string body = Regex.Escape(stem).Replace("_", @"[\s\-]+");
                    if (!symbol) body = (char.IsLetterOrDigit(stem[0]) ? "(?<![A-Za-z])" : "") + body + (stem.Length < word.Length ? "[A-Za-z]*" : "(?:e?s)?") + "(?![A-Za-z0-9])";   // 앞의 숫자는 괜찮다("10kPa")
                    into.Add(body);
                }
                return needed.Count + blocked.Count == 0 ? null : new Condition(Any(needed), Any(blocked), raw);
            }

            private static Regex Any(List<string> parts)
            {
                return parts.Count == 0 ? null : new Regex("(?:" + string.Join("|", parts) + ")", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            }

            internal bool Blocks(string text) { return block != null && block.IsMatch(text); }
            internal bool Lacks(string text) { return need != null && !need.IsMatch(text); }
        }

        private static readonly Snapshot Empty =
            new Snapshot(new Dictionary<string, string>(StringComparer.Ordinal), new Dictionary<string, Condition>(StringComparer.Ordinal), null, "");
        private static volatile Snapshot current = Empty;

        private static readonly Regex WordSplit = new Regex(@"[\s\-]+", RegexOptions.Compiled);

        internal static int Count { get { return current.Terms.Count; } }
        internal static IEnumerable<string> TermNames { get { return current.Terms.Keys; } }
        internal static string Signature { get { return current.Signature; } }

        // 기본 용어집을 먼저 읽고, 사용자 용어집으로 덮어쓴다.
        internal static void Load(string appDirectory, string dataDirectory)
        {
            var terms = new Dictionary<string, string>(StringComparer.Ordinal);
            var conditions = new Dictionary<string, Condition>(StringComparer.Ordinal);
            if (!string.IsNullOrEmpty(appDirectory))
            {
                ReadFile(Path.Combine(appDirectory, DefaultFileName), terms, conditions);
                ReadFile(Path.Combine(appDirectory, UserFileName), terms, conditions);
            }
            if (!string.IsNullOrEmpty(dataDirectory) &&
                !string.Equals(dataDirectory, appDirectory, StringComparison.OrdinalIgnoreCase))
            {
                ReadFile(Path.Combine(dataDirectory, UserFileName), terms, conditions);
            }
            current = Build(terms, conditions);
        }

        // 시험용: 파일 없이 바로 용어를 넣는다.
        internal static void LoadFromPairs(IEnumerable<KeyValuePair<string, string>> pairs)
        {
            var terms = new Dictionary<string, string>(StringComparer.Ordinal);
            var conditions = new Dictionary<string, Condition>(StringComparer.Ordinal);
            if (pairs != null)
            {
                foreach (KeyValuePair<string, string> p in pairs)
                {
                    string[] cells = (p.Value ?? "").Split(new[] { '\t' }, 2);
                    Add(terms, conditions, p.Key, cells[0], cells.Length > 1 ? cells[1] : null);
                }
            }
            current = Build(terms, conditions);
        }

        private static void ReadFile(string path, Dictionary<string, string> terms, Dictionary<string, Condition> conditions)
        {
            if (!File.Exists(path)) return;
            try
            {
                foreach (string raw in PhraseBook.ReadUserLines(path))
                {
                    if (string.IsNullOrWhiteSpace(raw)) continue;
                    if (raw.TrimStart().StartsWith("#")) continue;
                    string[] parts = raw.Split(new[] { '\t' }, 3);
                    if (parts.Length < 2) continue;
                    Add(terms, conditions, parts[0], parts[1], parts.Length > 2 ? parts[2] : null);
                }
            }
            catch { }
        }

        private static void Add(Dictionary<string, string> terms, Dictionary<string, Condition> conditions, string english, string korean, string condition)
        {
            string key = NormalizeKey(english);
            string value = (korean ?? "").Trim();
            // 영어 한 글자짜리나 빈 칸은 넣지 않는다 (엉뚱한 곳이 바뀌지 않게)
            if (key.Length < 2 || value.Length == 0) return;
            terms[key] = value;
            // 나중에 읽은 줄(사용자 용어집)이 이긴다: 거기에 조건이 없으면 어디서나 쓴다
            Condition when = Condition.Parse(condition);
            if (when == null) conditions.Remove(key);
            else conditions[key] = when;
        }

        private static Snapshot Build(Dictionary<string, string> terms, Dictionary<string, Condition> conditions)
        {
            if (terms.Count == 0) return Empty;

            // 긴 용어부터 맞춰 본다 ("rubble mound breakwater" 가 "breakwater" 보다 먼저)
            List<string> keys = terms.Keys.OrderByDescending(k => k.Length).ThenBy(k => k, StringComparer.Ordinal).ToList();
            var alternatives = new List<string>(keys.Count);
            foreach (string key in keys)
            {
                string[] words = key.Split(' ');
                string body = string.Join(@"[\s\-]+", words.Select(Regex.Escape));
                // 끝 단어의 복수형(stones, boxes)도 같이 잡는다
                alternatives.Add(body + "(?:e?s)?");
            }
            var pattern = new Regex(
                @"(?<![A-Za-z0-9])(?:" + string.Join("|", alternatives) + @")(?![A-Za-z0-9])",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

            // 내용 지문: 정렬한 "영어=한글" 줄들의 FNV-1a 32비트
            uint hash = 2166136261;
            foreach (string key in terms.Keys.OrderBy(k => k, StringComparer.Ordinal))
            {
                Condition when;
                string line = key + "=" + terms[key] + (conditions.TryGetValue(key, out when) ? "\t" + when.Raw : "") + "\n";
                for (int i = 0; i < line.Length; i++)
                {
                    hash ^= line[i];
                    hash *= 16777619;
                }
            }
            return new Snapshot(terms, conditions, pattern, hash.ToString("x8"));
        }

        // 영어 용어 비교용: 소문자, 공백·하이픈을 빈칸 하나로
        private static string NormalizeKey(string english)
        {
            if (string.IsNullOrWhiteSpace(english)) return "";
            return WordSplit.Replace(english.Trim(), " ").ToLowerInvariant();
        }

        // 찾은 글자(복수형 포함)에 맞는 용어(정규화한 영어)
        private static string KeyOf(Snapshot snap, string matched)
        {
            string key = NormalizeKey(matched);
            if (snap.Terms.ContainsKey(key)) return key;
            if (key.EndsWith("es") && snap.Terms.ContainsKey(key.Substring(0, key.Length - 2))) return key.Substring(0, key.Length - 2);
            if (key.EndsWith("s") && snap.Terms.ContainsKey(key.Substring(0, key.Length - 1))) return key.Substring(0, key.Length - 1);
            return null;
        }

        // 찾은 글자에 맞는 한글 용어. 뜻이 갈리는 말이 이 글(context)에서 다른 뜻으로 쓰였으면 null
        private static string Lookup(Snapshot snap, string matched, string context)
        {
            string key = KeyOf(snap, matched);
            if (key == null) return null;
            Condition when;
            if (snap.Conditions.TryGetValue(key, out when))
            {
                // 막는 말이 있으면 항만 낱말이 곁에 있어도 쓰지 않는다: "부두에서 떨어져 사타구니(groin)를 다쳤다", "선석(berth) 할증료 하루 $250"
                if (when.Blocks(context)) return null;
                // 쓰는 말이 없어도 조건 없는 용어(방파제·안벽 …)가 같이 있으면 쓴다(그 분야의 글이다)
                if (when.Lacks(context) && !HasPlainTerm(snap, context)) return null;
            }
            return snap.Terms[key];
        }

        // 조건 없는 용어가 하나라도 들어 있으면 그 분야의 글이다
        private static bool HasPlainTerm(Snapshot snap, string text)
        {
            foreach (Match m in snap.Pattern.Matches(text))
            {
                string key = KeyOf(snap, m.Value);
                if (key != null && !snap.Conditions.ContainsKey(key)) return true;
            }
            return false;
        }

        internal static bool HasMatch(string text)
        {
            Snapshot snap = current;
            if (snap.Pattern == null || string.IsNullOrEmpty(text)) return false;
            foreach (Match m in snap.Pattern.Matches(text))
                if (Lookup(snap, m.Value, text) != null) return true;
            return false;
        }

        // 번역 기억 열쇠에 붙일 표시: 용어가 들어간 글에만 지문을 붙인다 (용어가 없는 글의 기억은 그대로 씀)
        internal static string CacheTag(string text)
        {
            return HasMatch(text) ? "g" + current.Signature : "";
        }

        // v6.0.4 용어 뒤에 번호만 붙은 이름표: "Berth No. 1", "Caisson 12", "Quay wall No. 2-1". 번역기에 보내면 No. 를 "아니."로 옮겨 "선석 아니. 1"이 됐다
        private static readonly Regex NumberedTerm = new Regex(@"^(?<term>[A-Za-z].*?)\s+(?<no>(?:Nos?\.?\s?)?\d{1,4}[A-Z]?(?:\s?[-~]\s?\d{1,4}[A-Z]?)?)$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        // "Yield strength of rebar" → "철근의 항복강도". 두 용어를 이름표로 숨기면 번역기가 앞뒤를 바꾸지 못한다("항복강도의 철근")
        private static readonly Regex Joint = new Regex(@"\s(?<p>of|for|on|in|at|to|against|under|behind)\s(?:the\s+)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        internal static bool TryPair(string text, out string korean)
        {
            korean = null;
            string s = (text ?? "").Trim();
            if (s.Length < 9 || s.Length > 72 || current.Pattern == null) return false;
            foreach (Match m in Joint.Matches(s))
            {
                string a, b;
                if (!TryExact(s.Substring(0, m.Index), out a, s) || !TryExact(s.Substring(m.Index + m.Length), out b, s)) continue;
                string p = m.Groups["p"].Value.ToLowerInvariant();
                korean = b + (p == "against" || p == "for" || p == "to" ? "에 대한 " : p == "under" ? " 아래의 " : p == "behind" ? " 뒤의 " : "의 ") + a;
                return true;
            }
            return false;
        }

        // 글 전체가 용어 하나일 때 (예: 메뉴 이름 "Breakwater"). context: 뜻이 갈리는 말을 가릴 때 볼 글. 없으면 text
        internal static bool TryExact(string text, out string korean, string context = null)
        {
            korean = null;
            Snapshot snap = current;
            if (snap.Pattern == null || string.IsNullOrWhiteSpace(text)) return false;
            string trimmed = text.Trim().TrimEnd('.', ':');
            Match numbered = NumberedTerm.Match(trimmed);
            string term = numbered.Success ? numbered.Groups["term"].Value : trimmed;
            Match m = snap.Pattern.Match(term);
            if (!m.Success || m.Index != 0 || m.Length != term.Length) return false;
            korean = Lookup(snap, m.Value, context ?? trimmed);
            if (korean != null && numbered.Success) korean += " " + numbered.Groups["no"].Value;
            return korean != null;
        }

        // 번역 전: 용어를 이름표(LMTKn)로 바꾸고, 이름표 자리에 들어갈 한글을 tokens 에 넣는다.
        //  context: 뜻이 갈리는 말을 가릴 때 볼 글(다른 이름표로 숨기기 전의 글). 없으면 text
        internal static string Protect(string text, List<string> tokens, string context = null)
        {
            Snapshot snap = current;
            if (snap.Pattern == null || string.IsNullOrEmpty(text) || tokens == null) return text;
            return snap.Pattern.Replace(text, delegate(Match m)
            {
                string korean = Lookup(snap, m.Value, context ?? text);
                if (korean == null) return m.Value;
                int idx = tokens.Count;
                tokens.Add(korean);
                return "LMTK" + idx;
            });
        }

        // AI 지시문에 붙일 용어 목록 (그 묶음에 실제로 나온 용어만, 최대 40개)
        internal static string BuildPromptHint(IEnumerable<string> texts)
        {
            Snapshot snap = current;
            if (snap.Pattern == null || texts == null) return "";
            var used = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string t in texts)
            {
                if (string.IsNullOrEmpty(t)) continue;
                foreach (Match m in snap.Pattern.Matches(t))
                {
                    string korean = Lookup(snap, m.Value, t);
                    if (korean == null) continue;
                    string baseKey = KeyOf(snap, m.Value);
                    if (!used.ContainsKey(baseKey)) used[baseKey] = korean;
                    if (used.Count >= 40) break;
                }
                if (used.Count >= 40) break;
            }
            if (used.Count == 0) return "";
            var sb = new StringBuilder();
            sb.Append(" Use this fixed Korean terminology (harbor / civil engineering glossary) exactly as given: ");
            bool first = true;
            foreach (KeyValuePair<string, string> kv in used)
            {
                if (!first) sb.Append("; ");
                first = false;
                sb.Append('\'').Append(kv.Key).Append("' -> '").Append(kv.Value).Append('\'');
            }
            sb.Append('.');
            return sb.ToString();
        }

        private static readonly Regex ParticleAfter = new Regex(
            @"\s?(으로|은|는|이|가|을|를|과|와|로)(?=$|[\s.,!?;:)\]」』""'·])",
            RegexOptions.Compiled);

        // 이름표를 한글 용어로 되돌린 뒤, 바로 뒤 조사를 받침에 맞게 고친다 ("피복석를" → "피복석을", "파고은" → "파고는")
        internal static string FixParticles(string text, IEnumerable<string> insertedTerms)
        {
            if (string.IsNullOrEmpty(text) || insertedTerms == null) return text;
            string result = text;
            foreach (string term in insertedTerms.Distinct().OrderByDescending(t => t.Length))
            {
                if (string.IsNullOrEmpty(term)) continue;
                char last = term[term.Length - 1];
                if (last < '가' || last > '힣') continue; // 끝 글자가 한글이 아니면 손대지 않음
                int jong = (last - 0xAC00) % 28;
                bool hasBatchim = jong != 0;
                bool rieul = jong == 8;

                var rx = new Regex(Regex.Escape(term) + ParticleAfter.ToString(), RegexOptions.CultureInvariant);
                result = rx.Replace(result, delegate(Match m)
                {
                    string p = m.Groups[1].Value;
                    string fixedParticle;
                    switch (p)
                    {
                        case "은": case "는": fixedParticle = hasBatchim ? "은" : "는"; break;
                        case "이": case "가": fixedParticle = hasBatchim ? "이" : "가"; break;
                        case "을": case "를": fixedParticle = hasBatchim ? "을" : "를"; break;
                        case "과": case "와": fixedParticle = hasBatchim ? "과" : "와"; break;
                        case "으로": case "로": fixedParticle = (hasBatchim && !rieul) ? "으로" : "로"; break;
                        default: fixedParticle = p; break;
                    }
                    return term + fixedParticle;
                });
            }
            return result;
        }

        internal static bool ContainsHangul(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            for (int i = 0; i < s.Length; i++)
                if (s[i] >= '가' && s[i] <= '힣') return true;
            return false;
        }
    }
}
