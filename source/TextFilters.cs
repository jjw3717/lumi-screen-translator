using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Lumi
{
    internal sealed class DetectedLine
    {
        internal readonly string Text;
        internal readonly string CompactText;
        internal readonly Rectangle Area;
        internal readonly float Confidence;
        internal readonly int LineCount;
        internal readonly bool FromUiAutomation;
        internal readonly bool IsStandaloneControl;
        internal List<DetectedLine> Parts;      // v6.0.4 창이 알려 준 글 상자 여럿을 이어 붙인 줄이면 그 상자들(왼쪽부터)

        internal DetectedLine(string text, Rectangle area, float confidence, int lineCount = 1,
            bool fromUiAutomation = false, bool isStandaloneControl = false)
        {
            Text = text;
            CompactText = TextFilters.Compact(text);
            Area = area;
            Confidence = confidence;
            LineCount = lineCount;
            FromUiAutomation = fromUiAutomation;
            IsStandaloneControl = isStandaloneControl;
        }
    }

    internal sealed class TextPatch
    {
        internal readonly Rectangle Area;
        internal readonly Rectangle ExpandedArea;
        internal readonly string Text;
        internal readonly Color Background;
        internal readonly int LineCount;
        internal readonly bool FromUiAutomation;
        internal readonly TextStyle Style;
        internal readonly string SourceText;

        internal TextPatch(Rectangle area, string text, Color background, int lineCount = 0,
            bool fromUiAutomation = false, TextStyle style = null, Rectangle expandedArea = default(Rectangle),
            string sourceText = null)
        {
            Area = area;
            ExpandedArea = expandedArea.IsEmpty ? area : expandedArea;
            Text = text;
            Background = background;
            LineCount = lineCount;
            FromUiAutomation = fromUiAutomation;
            Style = style;
            SourceText = sourceText;
        }
    }

    internal sealed class PhraseBook : IDisposable
    {
        private sealed class Snapshot
        {
            internal readonly Dictionary<string, string> BasePhrases;
            internal readonly Dictionary<string, string> UserPhrases;
            internal readonly Dictionary<string, Dictionary<string, string>> AppPhrases;
            internal readonly List<KeyValuePair<string, string>> PanelPhrases;

            internal Snapshot(
                Dictionary<string, string> basePhrases,
                Dictionary<string, string> userPhrases,
                Dictionary<string, Dictionary<string, string>> appPhrases,
                List<KeyValuePair<string, string>> panelPhrases)
            {
                BasePhrases = basePhrases;
                UserPhrases = userPhrases;
                AppPhrases = appPhrases;
                PanelPhrases = panelPhrases;
            }
        }

        private readonly string appDirectory;
        private readonly string dataDirectory;
        private readonly List<FileSystemWatcher> watchers = new List<FileSystemWatcher>();
        private volatile Snapshot current;
        private int reloadVersion;

        internal event Action Reloaded;

        internal PhraseBook(string appDirectory, string dataDirectory)
        {
            this.appDirectory = appDirectory;
            this.dataDirectory = dataDirectory;
            Reload();
            StartWatching(appDirectory);
            string dictDir = Path.Combine(appDirectory, "dict");
            if (Directory.Exists(dictDir)) StartWatching(dictDir);
            if (!string.Equals(appDirectory, dataDirectory, StringComparison.OrdinalIgnoreCase))
                StartWatching(dataDirectory);
        }

        internal int Version { get { return reloadVersion; } }
        internal int PhraseCount { get { return current.BasePhrases.Count + current.UserPhrases.Count; } }
        internal string UserPhrasesPath { get { return Path.Combine(dataDirectory, "user-phrases.tsv"); } }

        internal void EnsureUserPhrasesFile() { EnsureUserFiles(dataDirectory); }

        // 사용자 사전과 사용자 용어집이 없으면 설명만 든 파일을 만든다.
        //  v6.0.4 배포 ZIP 에는 이 두 파일을 넣지 않는다. ZIP 을 루미 폴더에 직접 덮어쓰면 쓰던 사전이 빈 견본으로 바뀌었다.
        internal static void EnsureUserFiles(string dataDirectory)
        {
            CreateIfMissing(Path.Combine(dataDirectory, "user-phrases.tsv"),
                "# 루미 사용자 사전 (원문[탭]번역 형식으로 추가하면 저장 즉시 자동 반영됩니다)\r\n" +
                "# 예시:\r\n" +
                "# Deploy now\t지금 배포\r\n");
            CreateIfMissing(Path.Combine(dataDirectory, Glossary.UserFileName),
                "# 루미 사용자 용어집 (영어[탭]한글). 여기 적은 용어가 기본 용어집(glossary.tsv)보다 먼저 쓰이고, 업데이트 때도 지워지지 않는다.\r\n" +
                "# 셋째 칸(탭으로 나눔)에는 조건을 적을 수 있다. +낱말 = 같은 글에 그 낱말이나 조건 없는 다른 용어가 있을 때만 쓴다, -낱말 = 같은 글에 그 낱말이 있으면 쓰지 않는다. 낱말은 빈칸이나 쉼표로 나누며, + 와 - 를 이어 적어도 된다(사용법.md 의 v6.0.4 절).\r\n" +
                "# 저장하면 바로 반영된다.\r\n" +
                "# 예시:\r\n" +
                "# armor stone\t피복석\r\n");
        }

        private static void CreateIfMissing(string path, string text)
        {
            if (File.Exists(path)) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                byte[] bytes = new UTF8Encoding(false).GetBytes(text);
                using (var file = new FileStream(path, FileMode.CreateNew)) file.Write(bytes, 0, bytes.Length); // 그 사이에 생겼으면 손대지 않는다
            }
            catch { }
        }

        internal bool AddOrUpdateUserPhrase(string source, string translation)
        {
            if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(translation)) return false;
            string cleanSrc = TextFilters.Normalize(source);
            string cleanTr = translation.Trim().Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
            if (cleanSrc.Length == 0 || cleanTr.Length == 0) return false;

            EnsureUserPhrasesFile();
            string path = UserPhrasesPath;
            try
            {
                var lines = File.Exists(path) ? ReadUserLines(path).ToList() : new List<string>();
                bool updated = false;
                for (int i = 0; i < lines.Count; i++)
                {
                    string raw = lines[i];
                    if (string.IsNullOrWhiteSpace(raw) || raw.TrimStart().StartsWith("#")) continue;
                    string[] parts = raw.Split(new[] { '\t' }, 2);
                    if (parts.Length == 2 && string.Equals(TextFilters.Normalize(parts[0]), cleanSrc, StringComparison.OrdinalIgnoreCase))
                    {
                        lines[i] = source.Trim().Replace('\t', ' ') + "\t" + cleanTr;
                        updated = true;
                        break;
                    }
                }
                if (!updated)
                    lines.Add(source.Trim().Replace('\t', ' ') + "\t" + cleanTr);

                string temp = path + ".tmp";
                File.WriteAllLines(temp, lines, new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
                Reload();
                return true;
            }
            catch { return false; }
        }

        // 엑셀 등에서 ANSI 로 저장한 사전도 읽는다: UTF-8 로 읽히지 않으면 이 PC 의 기본 인코딩으로.
        //  UTF-8 사전에 몇 줄만 ANSI 로 덧붙였거나 한 곳이 깨졌으면 그 줄만 그렇게 읽는다(통째로 읽으면 멀쩡한 한글이 깨지고, 다음 저장 때 굳는다)
        internal static string[] ReadUserLines(string path)
        {
            var strict = new UTF8Encoding(false, true);
            try { return File.ReadAllLines(path, strict); }
            catch (DecoderFallbackException) { }
            byte[] all = File.ReadAllBytes(path);
            var lines = new List<string>();
            bool mostlyUtf8 = false;
            int from = all.Length > 2 && all[0] == 0xEF && all[1] == 0xBB && all[2] == 0xBF ? 3 : 0;
            while (from < all.Length)
            {
                int end = Array.IndexOf(all, (byte)10, from);
                if (end < 0) end = all.Length;
                string line;
                try
                {
                    line = strict.GetString(all, from, end - from);
                    if (TextFilters.HasKoreanChars(line)) mostlyUtf8 = true;
                }
                catch (DecoderFallbackException) { line = Encoding.Default.GetString(all, from, end - from); }
                lines.Add(line.TrimEnd((char)13));
                from = end + 1;
            }
            return mostlyUtf8 ? lines.ToArray() : File.ReadAllLines(path, Encoding.Default);
        }

        internal void Reload()
        {
            var basePhrases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var userPhrases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var appPhrases = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            var panelMap = new Dictionary<string, string>(StringComparer.Ordinal);

            LoadFile(Path.Combine(appDirectory, "phrases.tsv"), basePhrases, TextFilters.Normalize);
            LoadFile(Path.Combine(appDirectory, "panel-phrases.tsv"), panelMap, TextFilters.Compact);
            LoadFile(UserPhrasesPath, userPhrases, TextFilters.Normalize);

            string dictDir = Path.Combine(appDirectory, "dict");
            if (Directory.Exists(dictDir))
            {
                try
                {
                    foreach (string file in Directory.GetFiles(dictDir, "*.tsv"))
                    {
                        string name = Path.GetFileNameWithoutExtension(file);
                        if (string.IsNullOrEmpty(name)) continue;
                        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        LoadFile(file, map, TextFilters.Normalize);
                        if (map.Count > 0) appPhrases[name] = map;
                    }
                }
                catch { }
            }

            // 전문 용어집 (glossary.tsv + user-glossary.tsv)
            Glossary.Load(appDirectory, dataDirectory);
            OcrTextFixer.Teach(basePhrases.Keys.Concat(userPhrases.Keys).Concat(Glossary.TermNames));

            var orderedPanels = panelMap.OrderByDescending(item => item.Key.Length).ToList();
            current = new Snapshot(basePhrases, userPhrases, appPhrases, orderedPanels);
            System.Threading.Interlocked.Increment(ref reloadVersion);
            Action handler = Reloaded;
            if (handler != null) handler();
        }

        private static void LoadFile(string path, Dictionary<string, string> destination, Func<string, string> normalize)
        {
            if (!File.Exists(path)) return;
            try
            {
                foreach (string raw in ReadUserLines(path))
                {
                    if (string.IsNullOrWhiteSpace(raw)) continue;
                    string line = raw.TrimStart();
                    if (line.StartsWith("#")) continue;
                    string[] parts = raw.Split(new[] { '\t' }, 2);
                    if (parts.Length == 2 && parts[0].Trim().Length > 0 && parts[1].Trim().Length > 0)
                    {
                        string key = normalize(parts[0]);
                        if (key.Length > 0) destination[key] = parts[1].Trim();
                    }
                }
            }
            catch { }
        }

        // 짧은 시간에 여러 번 오는 변경 알림을 0.3초 모아서 한 번만 다시 읽는다
        private System.Threading.Timer reloadTimer;
        private readonly object reloadTimerLock = new object();
        private bool disposed;
        private void ScheduleReload()
        {
            lock (reloadTimerLock)
            {
                if (disposed) return;
                if (reloadTimer == null)
                    reloadTimer = new System.Threading.Timer(delegate
                    {
                        if (disposed) return;
                        try { Reload(); } catch { }
                    }, null, System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite);
                reloadTimer.Change(300, System.Threading.Timeout.Infinite);
            }
        }

        private void StartWatching(string directory)
        {
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)) return;
            try
            {
                var watcher = new FileSystemWatcher(directory, "*.tsv")
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                    IncludeSubdirectories = false,
                    EnableRaisingEvents = true
                };
                FileSystemEventHandler onChange = delegate(object sender, FileSystemEventArgs args)
                {
                    string ext = Path.GetExtension(args.FullPath);
                    if (!string.Equals(ext, ".tsv", StringComparison.OrdinalIgnoreCase)) return;
                    // 번역 기록 파일은 사전이 아니므로 다시 읽지 않는다 (저장할 때마다 사전 전체 재읽기·재캡처가 일어나던 문제)
                    string file = Path.GetFileName(args.FullPath);
                    if (file.StartsWith("translation-cache", StringComparison.OrdinalIgnoreCase)) return;
                    ScheduleReload();
                };
                watcher.Changed += onChange;
                watcher.Created += onChange;
                watcher.Deleted += onChange;
                watcher.Renamed += delegate(object sender, RenamedEventArgs args) { onChange(sender, args); };
                watchers.Add(watcher);
            }
            catch { }
        }

        internal static bool IsIdeProcess(string processName)
        {
            if (string.IsNullOrWhiteSpace(processName)) return false;
            string p = processName.Trim().ToLowerInvariant();
            return p == "code" || p == "code - insiders" || p == "cursor" || p == "antigravity" ||
                p == "windsurf" || p == "devenv" || p == "rider64" || p == "idea64" || p == "pycharm64" ||
                p == "webstorm64" || p == "sublime_text";
        }

        private static string ResolveAppDictionaryName(string processName)
        {
            if (string.IsNullOrWhiteSpace(processName)) return null;
            string p = processName.Trim().ToLowerInvariant();
            if (IsIdeProcess(p)) return "code";
            if (p == "chrome" || p == "msedge" || p == "firefox" || p == "brave" || p == "whale" || p == "opera" || p == "vivaldi")
                return "browser";
            return p;
        }

        internal bool TryTranslateLabel(string source, out string translation)
        {
            return TryTranslateLabel(source, null, out translation);
        }

        // 자막·게임의 외침과 맞장구("Right!", "Right?")는 단추 이름이 아니다. 번역기에 맡긴다
        private static readonly Regex Shout = new Regex(@"^(?:right|left|go|major|top|back|up|down|clear|cover|contact|forward|charge|copy)\s?[!?]+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex AddMark = new Regex(@"^\s*\+\s*(?=\p{L})", RegexOptions.CultureInvariant);

        internal bool TryTranslateLabel(string source, string processName, out string translation)
        {
            Snapshot snap = current;
            if (source != null && source.Length <= 12 && Shout.IsMatch(source.Trim()) && !(snap.UserPhrases.Count > 0 && TryLookup(snap.UserPhrases, source, out translation))) { translation = null; return false; }
            Dictionary<string, string> appMap = null;
            if (!string.IsNullOrWhiteSpace(processName))
            {
                if (!snap.AppPhrases.TryGetValue(processName.Trim(), out appMap))
                {
                    string mapped = ResolveAppDictionaryName(processName);
                    if (!string.IsNullOrEmpty(mapped)) snap.AppPhrases.TryGetValue(mapped, out appMap);
                }
            }

            if (TryLookupOrdered(snap, appMap, source, out translation)) return true;

            string stripped = TextFilters.StripIconNoise(source);
            if (!string.Equals(stripped, source, StringComparison.Ordinal) && stripped.Length >= 2 &&
                (TryLookupOrdered(snap, appMap, stripped, out translation) || TextFilters.TryTranslatePattern(stripped, out translation) ||
                 TranslationPipeline.TryTranslateDynamicTemplate(stripped, out translation)))
            {
                // v6.0.4 "+ New project" 의 + 는 그림이 아니라 글이다. 떼고 옮기면 화면에서 사라진다
                if (AddMark.IsMatch(source)) translation = "+ " + translation;
                return true;
            }

            if (TextFilters.TryTranslatePattern(source, out translation)) return true;
            if (Glossary.TryPair(source, out translation)) return true;
            if (TranslationPipeline.TryTranslateDynamicTemplate(source, out translation)) return true;
            return TryTranslateParts(snap, appMap, processName, source, out translation);
        }

        private static readonly Regex PartMark = new Regex(@"\s+([·•∙‧⋅|])\s+", RegexOptions.CultureInvariant);
        private static readonly Regex LoosePartMark = new Regex(@"\s+([-–—+*])\s+", RegexOptions.CultureInvariant);
        private static readonly Regex CountInParens = new Regex(@"^(?<label>[^()]{2,40}?)\s*\((?<n>\d[\d,]*\+?)\)$", RegexOptions.CultureInvariant);
        private static readonly Regex CountAfterLabel = new Regex(@"^(?<label>[A-Za-z][A-Za-z'’ &/-]{1,39}?)(?:(?<colon>\s*:\s*)(?<n>[$€£₩#]?\d[\d.,:/%+~-]*)|\s+(?<n>\d[\d,]*\+?))$", RegexOptions.CultureInvariant);
        private static readonly Regex Countable = new Regex(@"(?:[a-rtv-z]s|^(?:History|Inbox|Spam|Trash|Junk|Archive|Starred|Unread|Following|Feedback))$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // 수가 붙은 이름표의 뜻: 사용자 사전 → 상태("Open: 3" 은 '열기'가 아니라 '열림') → 사전
        private static bool TryCountName(Snapshot snap, Dictionary<string, string> appMap, string label, out string ko)
        {
            ko = null;
            if (snap.UserPhrases.Count > 0 && TryLookup(snap.UserPhrases, label, out ko)) return true;
            if (OtherMeaning.Contains(label)) return false;
            ko = LabelPatterns.StateName(label);
            return ko != null || TryLookupOrdered(snap, appMap, label, out ko);
        }

        // 아는 이름표 뒤에 수만 붙은 것: "Reviews (12)", "Branches: 3", "Followers 1,234". 번역기는 수가 붙으면 다른 뜻으로 옮긴다("Branches 3" → "분지 3")
        private static bool TryCountedLabel(Snapshot snap, Dictionary<string, string> appMap, string s, out string translation)
        {
            translation = null;
            if (s.Length < 4 || s.Length > 60) return false;
            char end = s[s.Length - 1];
            if (end == ')')
            {
                Match count = CountInParens.Match(s);
                if (!count.Success || !TryCountName(snap, appMap, count.Groups["label"].Value, out translation)) return false;
                translation += " (" + count.Groups["n"].Value + ")";
                return true;
            }
            if (!char.IsDigit(end) && end != '%' && end != '+') return false;
            Match m = CountAfterLabel.Match(s);
            if (!m.Success) return false;
            string label = m.Groups["label"].Value;
            bool colon = m.Groups["colon"].Success;
            // "From: 05/03/2024", "To: $50" 는 사람이 아니라 범위의 처음과 끝이다
            if (colon && RangeEnd.IsMatch(m.Groups["n"].Value) && (string.Equals(label, "from", StringComparison.OrdinalIgnoreCase) || string.Equals(label, "to", StringComparison.OrdinalIgnoreCase)) &&
                !(snap.UserPhrases.Count > 0 && TryLookup(snap.UserPhrases, label, out translation)))
            {
                translation = m.Groups["n"].Value + (label.Length == 4 ? "부터" : "까지");
                return true;
            }
            string ko;
            if (LabelPatterns.StateName(label) == null && (LabelPatterns.IsCommand(label) || (!colon && !Countable.IsMatch(label)))) return false;
            if (!TryCountName(snap, appMap, label, out ko)) return false;
            string n = m.Groups["n"].Value;
            if (colon && n.IndexOf(':') > 0 && string.Equals(label, "duration", StringComparison.OrdinalIgnoreCase)) ko = "길이";   // "Duration: 5:32" 는 동영상의 길이
            translation = ko + (colon ? ": " : " ") + n;
            return true;
        }

        private static readonly Regex RangeEnd = new Regex(@"^(?:\d{1,2}[/.]\d{1,2}[/.](?:\d{4}|\d{2})|\d{4}[-/.]\d{1,2}[-/.]\d{1,2}|\d{1,2}:\d{2}|[$€£₩]\d[\d,.]*)$", RegexOptions.CultureInvariant);
        // 수가 붙으면 단추의 뜻이 아닌 말("From: 05/03/2024", "Radius: 5", "Margin: 12%"). 사전을 쓰지 않고 번역기에 맡긴다
        private static readonly HashSet<string> OtherMeaning = new HashSet<string>(
            "radius margin health power block missing set record ask".Split(' '), StringComparer.OrdinalIgnoreCase);

        private static readonly Regex NamedValue = new Regex(@"^(?<name>[A-Z][A-Za-z -]{1,24}?)\s?:\s*(?<value>[A-Za-z][A-Za-z'’,/ -]{0,32})$", RegexOptions.CultureInvariant);

        // "Status: Open", "Dark mode: Off": 이름표와 값이 모두 아는 말일 때. 소문자로 시작하는 "type: text" 는 코드이므로 그대로 둔다
        private static bool TryNamedValue(Snapshot snap, Dictionary<string, string> appMap, string s, out string translation)
        {
            translation = null;
            if (s.Length > 60 || s.IndexOf(':') < 2) return false;
            Match m = NamedValue.Match(s);
            if (!m.Success) return false;
            string name = m.Groups["name"].Value, value = m.Groups["value"].Value.Trim(), nameKo, valueKo = null;
            string known = LabelPatterns.SettingName(name);
            if (known == null && !LabelPatterns.IsPlainValue(value)) return false;
            if (snap.UserPhrases.Count == 0 || !TryLookup(snap.UserPhrases, value, out valueKo))
            {
                valueKo = LabelPatterns.SettingValue(name, value);
                if (valueKo == null && !TryLookupOrdered(snap, appMap, value, out valueKo)) return false;
            }
            if (!TryLookupOrdered(snap, appMap, name, out nameKo)) nameKo = known;
            if (nameKo == null) return false;
            translation = nameKo + ": " + valueKo;
            return true;
        }

        // 도면·계산서의 "용어 + 값": "SURCHARGE LOAD 10 kN/m2" → "상재하중 10 kN/m2". 용어집에 있는 말일 때만 옮긴다.
        //  번역기는 이런 글을 영어로 남기거나 값 뒤에 조사를 붙인다("안전율 1.25는")
        private static bool TryMeasured(Snapshot snap, string s, out string translation)
        {
            translation = null;
            string name, value, number, tail;
            bool unit;
            if (s.Length > 100) return false;
            if (LabelPatterns.SplitRule(s, out number, out name, out value, out tail))
            {
                string term = MeasuredName(snap, s, name, value, true);
                if (term == null) return false;
                translation = number + Glossary.FixParticles(term + "은 ", new[] { term }) + value + tail + "일 것";     // "피복두께는 80 mm 이상일 것"
                return true;
            }
            if (!LabelPatterns.SplitValue(s, out name, out value, out unit)) return false;
            string ko = MeasuredName(snap, s, name, value, unit);
            if (ko == null) return false;
            translation = ko + value;
            return true;
        }

        private static string MeasuredName(Snapshot snap, string s, string name, string value, bool unit)
        {
            string ko;
            if (snap.UserPhrases.Count > 0 && TryLookup(snap.UserPhrases, name, out ko)) return ko;
            return Glossary.TryExact(name, out ko, s) ? ko : LabelPatterns.MeasureName(name, value, unit);
        }

        // v6.0.4 "1.2M views · 3 days ago", "Public | 12 members", "Reviews (12)": 조각이 모두 아는 말일 때만 조각마다 옮긴다.
        //  글자 읽기가 가운뎃점을 - + * 로 읽는 일이 있어, 조각마다 숫자가 있으면 그것도 나눔 표로 본다.
        private static readonly Regex ListNumber = new Regex(@"^(\(?\d{1,2}[.)]|(?:I{1,3}|IV|VI{0,3}|IX|XI{0,3}|X)\.|[a-z]\)|\([a-z]\))\s+(?=[A-Za-z])(.{3,})$", RegexOptions.CultureInvariant);

        private bool TryTranslateParts(Snapshot snap, Dictionary<string, string> appMap, string processName, string source, out string translation)
        {
            translation = null;
            string s = (source ?? "").Trim();
            if (s.Length < 5 || s.Length > 120) return false;
            Match numbered = ListNumber.Match(s);
            if (numbered.Success)                                                            // "6. DO NOT SCALE DRAWING." → "6. 축척을 재지 말 것"
            {
                if (!TryTranslateLabel(numbered.Groups[2].Value, processName, out translation)) return false;
                translation = numbered.Groups[1].Value + " " + translation;
                return true;
            }
            if (TryCountedLabel(snap, appMap, s, out translation) || TryNamedValue(snap, appMap, s, out translation) || TryMeasured(snap, s, out translation)) return true;
            if (s[0] == '[' && s[s.Length - 1] == ']')                                        // 글머리에 붙는 표시: "[Solved]" → "[해결됨]"
            {
                if (!TryLookupOrdered(snap, appMap, s.Substring(1, s.Length - 2), out translation)) return false;
                translation = "[" + translation + "]";
                return true;
            }
            string[] parts = PartMark.Split(s); // 짝수 자리 = 조각, 홀수 자리 = 나눔 표
            bool loose = parts.Length < 3;
            if (loose) parts = LoosePartMark.Split(s);
            translation = null;
            if (parts.Length < 3 || parts.Length > 11) return false;
            var sb = new StringBuilder();
            bool any = false;
            for (int i = 0; i < parts.Length; i++)
            {
                if (i % 2 == 1)
                {
                    sb.Append(' ').Append(parts[i]).Append(' ');
                    continue;
                }
                string part = parts[i].Trim(), ko;
                bool letter = false, digit = false;
                for (int k = 0; k < part.Length; k++)
                {
                    if (char.IsLetter(part[k])) letter = true;
                    else if (char.IsDigit(part[k])) digit = true;
                }
                if (part.Length == 0 || (loose && !(letter && digit))) return false;
                if (!letter) { sb.Append(part); continue; } // 숫자만 있는 조각("4.5")은 그대로
                if (!TryLookupOrdered(snap, appMap, part, out ko) && !TextFilters.TryTranslatePattern(part, out ko) &&
                    !TranslationPipeline.TryTranslateDynamicTemplate(part, out ko) && !TryCountedLabel(snap, appMap, part, out ko) &&
                    !TryNamedValue(snap, appMap, part, out ko)) return false;
                sb.Append(ko);
                any = true;
            }
            if (!any) return false;
            translation = sb.ToString();
            return true;
        }

        private static bool TryLookupOrdered(Snapshot snap, Dictionary<string, string> appMap, string source, out string translation)
        {
            if (snap.UserPhrases.Count > 0 && TryLookup(snap.UserPhrases, source, out translation)) return true;
            // 글 전체가 용어집 용어 하나면 그 한글을 바로 쓴다 (사용자 사전 다음, 기본 사전보다 먼저)
            if (Glossary.TryExact(source, out translation)) return true;
            if (appMap != null && appMap.Count > 0 && TryLookup(appMap, source, out translation)) return true;
            if (TryLookup(snap.BasePhrases, source, out translation)) return true;

            // Also retry after normalizing ALL CAPS labels (e.g., "GET STARTED" -> "Get started").
            string deCaps = TranslationPipeline.NormalizeAllCaps(source);
            if (!string.Equals(deCaps, source, StringComparison.Ordinal))
            {
                if (snap.UserPhrases.Count > 0 && TryLookup(snap.UserPhrases, deCaps, out translation)) return true;
                if (appMap != null && appMap.Count > 0 && TryLookup(appMap, deCaps, out translation)) return true;
                if (TryLookup(snap.BasePhrases, deCaps, out translation)) return true;
            }

            translation = null;
            return false;
        }

        private static bool TryLookup(Dictionary<string, string> phrases, string source, out string translation)
        {
            string key = TextFilters.Normalize(source);
            if (key.Length == 0) { translation = null; return false; }
            if (phrases.TryGetValue(key, out translation)) return true;

            Match suffix = TextFilters.LabelSuffix.Match(key);
            string label = suffix.Success ? TextFilters.Normalize(suffix.Groups["label"].Value) : key;
            if ((suffix.Success || label.Contains("&")) && phrases.TryGetValue(label.Replace("&", ""), out translation))
            {
                if (suffix.Success) translation += " " + suffix.Groups["suffix"].Value.Trim();
                return true;
            }
            translation = null;
            return false;
        }

        internal List<KeyValuePair<string, string>> PanelPhrases { get { return current.PanelPhrases; } }

        public void Dispose()
        {
            lock (reloadTimerLock)
            {
                disposed = true;
                if (reloadTimer != null)
                {
                    try { reloadTimer.Dispose(); } catch { }
                    reloadTimer = null;
                }
            }
            foreach (FileSystemWatcher watcher in watchers)
            {
                try { watcher.EnableRaisingEvents = false; watcher.Dispose(); }
                catch { }
            }
            watchers.Clear();
        }
    }

    internal static class TextFilters
    {
        internal static readonly Regex Words = new Regex(@"\b(?:[a-zA-Z]{2,}|[aAI])\b", RegexOptions.Compiled);
        internal static readonly Regex LabelSuffix = new Regex(
            @"^(?<label>.+?)\s*(?<suffix>\(&?[A-Z]\)|\s+(?:(?:Ctrl|Shift|Alt|Win)\s*\+\s*)+(?:[A-Z0-9]|F\d{1,2}|Enter|Delete|Tab))$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex CountLabel = new Regex(
            @"^(?<n>\d[\d,]*)\s+(?<unit>files?|items?|results?|matches|match|warnings?|errors?|problems?|changes?|commits?|branches|branch|tabs?|windows?|lines?|notifications?|updates?)(?:\s+(?<state>selected|found|available|staged|remaining))?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex RelativeTime = new Regex(
            @"^(?<n>\d+|a|an)\s+(?<unit>seconds?|secs?|minutes?|mins?|hours?|hrs?|days?|weeks?|months?|years?)\s+ago$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex ProgressLabel = new Regex(
            @"^(?<verb>Loading|Downloading|Installing|Uploading|Syncing|Building)\s+(?<pct>\d{1,3}%)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex PageOfLabel = new Regex(
            @"^(?<kind>Page|Step)\s+(?<cur>\d+)\s+of\s+(?<tot>\d+)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex ContinuedAfter = new Regex(
            @"(?:\b(?:the|a|an|in|on|to|with|using|from|for|and|or|by|of|as|at|that|which|your|our|this|these)|[,-])$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        // 뒤에 번호가 이어질 수 있는 말: "in paragraph / (b) of this section", "his group in / (2) and it was"
        private static readonly Regex BeforeReference = new Regex(
            @"\b(?:the|in|on|to|with|using|from|for|and|or|by|of|as|at|that|which|paragraphs?|sections?|clauses?|articles?|items?|steps?|equations?|eqs?|figures?|tables?|parts?|rules?|options?|cases?)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex FirstEnumerator = new Regex(@"^\([aA1iI]\)", RegexOptions.Compiled);
        // 줄 첫머리의 "(b)"·"(2)" 가 항목 번호가 아니라 앞 문장이 가리키는 번호인가. (…)로 시작한 항목 뒤나 첫 번호 "(a)" 는 항목으로 본다
        private static bool IsReference(string first, string before, string next)
        {
            return next[0] == '(' && first[0] != '(' && !FirstEnumerator.IsMatch(next) && BeforeReference.IsMatch(before);
        }
        private static readonly Regex NonAlphaNum = new Regex("[^a-z0-9]", RegexOptions.Compiled);
        private static readonly Regex Whitespace = new Regex(@"\s+", RegexOptions.Compiled);
        private static readonly Regex HasEnglishWord = new Regex("[A-Za-z]{2,}", RegexOptions.Compiled);
        private static readonly Regex HasKorean = new Regex("[가-힣]", RegexOptions.Compiled);
        private static readonly Regex UrlOrPath = new Regex(@"://|\w:\\|\S+@\S+\.|(?:^|\s)/[A-Za-z0-9._-]+/[A-Za-z0-9._/-]+", RegexOptions.Compiled);
        private static readonly Regex SingleWordLabel = new Regex(
            @"^[\s\d\.\-\•\·\(\[\*\#\>›»]*[A-Za-z][A-Za-z0-9'\-/+&]*[A-Za-z][\s\d\.\!\?\:\;\,\)\]\*\+\%…]*$",
            RegexOptions.Compiled);
        private static readonly Regex CitationFootnote = new Regex(@"\[(?:\d{1,3}|[a-zA-Z]|citation needed)\]", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex UpperStartWord = new Regex(@"^[A-Z][a-zA-Z0-9'-]*", RegexOptions.Compiled);
        private static readonly Regex EndPunctuation = new Regex("[.!?:;]$", RegexOptions.Compiled);
        private static readonly Regex LowerStart = new Regex("^[a-z]", RegexOptions.Compiled);
        private static readonly Regex ListItemStart = new Regex(
            @"^(?:\d+(?:\.\d+)*\.?(?:\s|$)|[•·▪▫●○◦■□▸▹▶▷\-\–\—\*:;+]\s|\.\s+[A-Za-z]|[vV]\s+(?=[A-Z0-9])|v[¥_yY]\s+(?=[A-Za-z0-9])|[o©¢°¥]\s+(?=[A-Z0-9])|\d{1,2}[.)]\s?(?=[A-Z])|\((?:[^\s()]|[ivx]{2,4}|\d{1,2})\)\s)",
            RegexOptions.Compiled);
        private static readonly Regex BulletContinuationStart = new Regex(
            @"^(?:[•·▪▫●○◦■□▸▹▶▷\-\–\—\*:;]\s|\+\s(?=(?:\S+\s+){3})|\.\s+[A-Za-z])",
            RegexOptions.Compiled);
        private static readonly Regex MetaSubtextStart = new Regex(
            @"^\d+\s+(?:points?|comments?|hours?|minutes?|days?|votes?|views?|replies)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex OcrLeadingGlyphNoise = new Regex(
            @"^(?:\*[A-Za-z]\s+|[:;]\s+(?=[A-Za-z0-9""'\(])|\*\s+(?=[A-Za-z0-9""'\(])|\.\s+(?=[A-Za-z]))",
            RegexOptions.Compiled);
        private static readonly Regex IconNoisePrefix = new Regex(@"^(?:[\s›»•·▪▫●○◦■□▸▹▶▷×✕✖✓✔★☆\[\]\(\)\|]|[▾▿▼▽](?!\s?[$€£¥₩+-]?\d[\d.,]*\s?(?:%|points?\b|pts?\b|thousand\b|million\b|billion\b|trillion\b|[KMBT]?$))|\+(?=\s?\d[\d,]*\s+more\b)|[>+](?!\s?[$€£¥₩]?\d))+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex IconNoiseSuffix = new Regex(@"[\s›»▾▿▼×✕✖]+$", RegexOptions.Compiled);

        // Programming code & function detection patterns (only excludes actual code/functions, never ordinary English UI words)
        private static readonly Regex CodeOperators = new Regex(@"(?:=>|::|->|!=|==|&&|\|\||<=|>=|\+=|-=|\*=|/=|//|/\*|\*/|</|/>|\{\s*\}|\[\s*\])", RegexOptions.Compiled);
        private static readonly Regex CodeTracebackOrException = new Regex(
            @"^\s*(?:Traceback\s*\(|File\s+""[^""]+""\s*,\s*line\s+\d+|[A-Z][A-Za-z0-9]*(?:Error|Exception|Warning|Panic):\s|>>>\s|\.\.\.\s|(?:try|catch|finally|else)\s*[:\{\}]?\s*$|(?:if|while|for|switch|catch)\s*\([^)]*\)\s*[\{:]?\s*$|while\s+True\b|throw\s+new\s+)",
            RegexOptions.Compiled);
        private static readonly Regex CodeKeywords = new Regex(
            @"^\s*(?:(?:#include|#define|#pragma)|@[a-z_][A-Za-z0-9_.]*(?:\([^)]*\))?\s*$|(?:const|let|var|function|def|fn|class|interface|struct|enum|namespace|typedef|template|package|public|private|protected|internal|static|async|await|return|import|export|using|void|int|float|double|string|bool|boolean|typeof|sizeof|nullptr|elif|foreach|switch|try|catch|finally|throw)\b.*[\(\{\=\;\<\>\[\]]|(?:def|class|elif|except|finally)\s+[A-Za-z_][A-Za-z0-9_]*[\(\s:].*:|(?:if|while)\s+[^.!?\r\n]{1,70}(?:<=|>=|==|!=|<|>|\.[a-z_][A-Za-z0-9_]*\([^)]*\))[\s:]*$|(?:for)\s+[A-Za-z_][A-Za-z0-9_, ]*\s+in\s+\S.*:|(?:import|from)\s+[A-Za-z0-9_.*]+\s+(?:from|import)\b" +
            // "import os", "import numpy as np". 화면 글로도 쓰는 말("import data")은 빼고
            @"|import\s+(?!(?:data|settings?|files?|images?|photos?|videos?|music|contacts?|bookmarks?|passwords?|projects?|records?|users?|products?|items?|text|pdf|excel|from|and|or|now|it|them|this|these|all|goods|prices?|costs?|rules?|bans?|controls?|dut(?:y|ies)|tariffs?|tax(?:es)?|quotas?|restrictions?|licen[cs]es?|lists?)\s*$)\w+(?:\.\w+)*(?:\s+as\s+\w+)?\s*$)",
            RegexOptions.Compiled);
        // v6.0.4 명령 줄: "npm install --save-dev typescript", "git commit -m …" (번역기에 보내면 엉뚱한 말이 덧붙는다)
        private static readonly Regex CommandLine = new Regex(
            @"^\s*(?:[$#>]\s+)?(?:npm|npx|yarn|pnpm|pip3?|git|docker|kubectl|brew|apt|apt-get|sudo|cargo|dotnet|curl|wget|ssh|python3?|node|conda|winget|choco)\s(?:.*\s)?--?[A-Za-z]" +
            // 옵션이 없는 짧은 명령("git status", "yarn build", "kubectl get pods"). 문장("git clone copies a repository")은 빼고
            @"|^\s*(?:[$#>]\s+)?(?:npm|npx|yarn|pnpm|pip3?|git|docker|kubectl|brew|apt|apt-get|cargo|dotnet|conda|winget|choco)\s+(?:add|apply|activate|blame|branch|build|checkout|ci|clone|commit|compose|create|delete|describe|diff|exec|fetch|freeze|get|images?|init|install|list|logs?|merge|new|ps|publish|pull|push|rebase|remote|remove|reset|restore|run|show|start|stash|status|stop|switch|tag|test|uninstall|update|upgrade)" +
            @"(?!.*\b(?:the|an?|is|are|was|to|and|or|your|you|with|for|from|this|that|will|can|failed|failure|succeeded|successful|successfully|completed|finished|passed|errors?|messages?)\b)(?:\s+[\w.@/:~^*=-]+){0,3}\s*$",
            RegexOptions.Compiled);
        // 문장이 아니라 코드인 꼴: 대입·중괄호·호출·첨자·주석·self.·콜론으로 끝나는 제어문
        private static readonly Regex CodeEnding = new Regex(@"^\s*from\s+[\w.]+\s+import\b|^\s*import\s+[\w.]+\s+(?:as|import)\b|^\s*(?:git|npm|npx|docker|pip3?)\s.*\s-{1,2}[a-z].*\w-\w+-\w+-\w|[;{}=]|\w\(|\(\(|\)\)|!\(|::|\w_\w|(?:^|\s)_\w|\w\[[A-Za-z_]\w+|\bself\.|\bthis\.\w|\s#\s|\s//\s|^\s*(?:foreach|switch|catch|elif)\b|^\s*return\s+[""'\[(]|^\s*(?:for|if|while|with|class|def|else|except|try|case)\b(?!.*\b(?:the|an|this|that|these|those|your|our|their|its|his|her|my|you|we|they)\b).*:$", RegexOptions.Compiled);
        // 주소·경로만 있는 줄: "https://…/how-to-…", "Source: https://…", "C:\…\Notes on the data.docx"
        private static readonly Regex AddressOnly = new Regex(@"^[\W\d]*(?:[A-Za-z]+:\s+)?(?:(?:(?:\w+://|(?:[\w-]+\.)+[a-z]{2,}/|/[\w.-]+/)\S+(?:\s+|$)){1,3}|[A-Za-z]:\\.*\.\w{1,5})\W*$", RegexOptions.Compiled);
        // 문장 속의 주소·경로·메일. 문장인지 코드인지 볼 때는 빼고 본다(주소 속 괄호·밑줄은 코드가 아니고, how-to-convert-a-string 은 문장이 아니다)
        private static readonly char[] AddressMarks = { '/', '\\', '@' };
        private static readonly Regex AddressInText = new Regex(@"\b\w+://\S*|\b[A-Za-z]:\\\S*|(?<!\S)/[\w.-]+/\S*|[\w.+-]+@[\w-]+(?:\.[\w-]+)+|\b(?:[\w-]+\.)+[a-z]{2,}/\S*", RegexOptions.Compiled);
        private static readonly Regex DashedName = new Regex(@"\S*\w[-_/\\]\w+[-_/\\]\w+[-_/\\]\w\S*", RegexOptions.Compiled);
        // 주소를 뺀 나머지가 짧은 말: "Visit … for details", "Saved to …", "Please contact us at …"
        private static readonly Regex NoteAroundAddress = new Regex(@"^(?=.*\s(?:at|to|for|from|on|in|via|with|by|of|and|about)\s)\W*[A-Z][a-z]+(?:[\s,]+[A-Za-z'’-]+)+[\s.,:!)]*$", RegexOptions.Compiled);
        private static readonly Regex Arithmetic = new Regex(@"^\s*[a-z]\w*\s[-+*/%<>]\s\d[\d.]*\W*$", RegexOptions.Compiled);
        // 낱말 하나 + 숫자·돈·기호·대문자 한 글자로 된 이름표("50% off", "Plan B", "C++ Tutorial", "Price ($)"). 따옴표·대입·대괄호·밑줄이 있으면 코드로 본다
        //  "$value"·"%PATH%"(변수), "Point(10, 20)"(호출), "size + 1"(셈)도 코드다
        private static readonly Regex LabelWithNumber = new Regex(@"^(?!.*(?:^|[\s(,])[$%&#][A-Za-z])(?!.*[A-Za-z]\((?:'|-?[\d@][\d.@]*\s*,))(?=.*(?:\d|[$€£%+#&]|(?:^|\s)[A-Z](?:\s|$)))[^""=;{}\[\]_\\]*[^,""=;{}\[\]_\\]$", RegexOptions.Compiled);
        private static readonly Regex MenuPath = new Regex(@"^[A-Z][A-Za-z&' ]*(?:\s(?:->|=>|>|»|›)\s[A-Z][A-Za-z&' ]*)+$", RegexOptions.Compiled);
        private static readonly Regex TimeAfterColon = new Regex(@"^[a-z]+\s[^=;{}()<>\[\]]*\b\d{1,2}:\d{2}\b[^=;{}()<>\[\]]*$", RegexOptions.Compiled);
        private static readonly Regex BracketWord = new Regex(@"(?:^|(?<=\s))\[[A-Za-z][A-Za-z ]{1,20}\](?=\s|$|[.,:!?])", RegexOptions.Compiled);
        // 대입이나 형식 표시("files = [filename]", "items: [String]")는 이름표가 아니라 코드다. "Status: [Open]" 은 글
        private static readonly Regex ListAssign = new Regex(@"=|^\s*[a-z_]\w*\??\s*:\s*\[", RegexOptions.Compiled);
        private static readonly HashSet<string> IsolatedLowerStopWords = new HashSet<string>(StringComparer.Ordinal)
        {
            "a", "an", "the", "of", "in", "to", "for", "is", "was", "were", "are", "be", "been",
            "it", "its", "that", "this", "these", "those", "by", "on", "at", "as", "or", "and",
            "from", "with", "not", "if", "but", "so", "into", "onto", "than", "then", "only"
        };
        private static readonly Regex CodeFunctionCall = new Regex(
            @"(?:\b[a-z_][A-Za-z0-9_]*\((?!s\)|es\))[^()\r\n]{0,80}\)|\b[A-Z][a-z]+[A-Z][A-Za-z0-9]*\([^()\r\n]{0,80}\)|\b[A-Za-z_][A-Za-z0-9_]*\.[A-Za-z_][A-Za-z0-9_]*\s*\([^()\r\n]{0,80}\)|\b[A-Za-z_][A-Za-z0-9_]*\(\s*\))",
            RegexOptions.Compiled);
        private static readonly Regex CamelOrSnake = new Regex(@"\b(?:[a-z]+[A-Z][A-Za-z0-9]*|[a-zA-Z][a-zA-Z0-9]*_[a-zA-Z0-9_]+)\b", RegexOptions.Compiled);
        private static readonly Regex CaretNoise = new Regex(@"[A-Za-z][~^]|[~^][A-Za-z]", RegexOptions.Compiled);
        private static readonly Regex HexOrVersion = new Regex(@"^(?:0x[0-9a-fA-F]+|[0-9a-fA-F]{7,40}|v?\d+\.\d+(?:\.\d+)*(?:-[A-Za-z0-9.]+)?)$", RegexOptions.Compiled);
        private static readonly Regex HasVowel = new Regex("[aeiouyAEIOUY]", RegexOptions.Compiled);
        private static readonly HashSet<string> ProseStopWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "the", "is", "are", "was", "were", "you", "your", "can", "that", "this", "these", "those",
            "with", "from", "for", "and", "which", "will", "have", "has", "where", "when", "what",
            "by", "of", "in", "on", "to", "be", "as", "it", "or", "not", "so", "into", "here",
            "there", "since", "because", "however", "also", "only", "called", "made", "used", "uses",
            "returns", "printed", "missing", "before", "after", "example", "line", "file", "function",
            "object", "value", "values", "data", "server", "request", "response", "error"
        };
        private static readonly HashSet<string> KnownMixedCaseTerms = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "GitLens", "GitHub", "GitLab", "Bitbucket", "JavaScript", "TypeScript", "PowerShell",
            "YouTube", "OneDrive", "SharePoint", "LinkedIn", "WhatsApp", "MacBook", "iPhone", "iPad",
            "macOS", "iOS", "DevTools", "ChatGPT", "OpenAI", "GraphQL", "PostgreSQL", "MySQL",
            "MongoDB", "NodeJS", "NextJS", "VueJS", "ReactJS", "VSCode", "IntelliJ", "PyCharm",
            "WebStorm", "DropBox", "WordPress", "CloudFlare", "FastAPI", "DirectX", "OpenGL"
        };
        private static readonly HashSet<string> KnownAcronyms = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "OK", "UI", "UX", "ID", "PC", "OS", "TV", "HR", "PR", "QA", "CI", "CD", "DB", "IP", "DNS",
            "SSL", "TLS", "SSH", "API", "SDK", "CLI", "CPU", "GPU", "RAM", "SSD", "HDD", "USB", "VPN",
            "URL", "PDF", "PNG", "JPG", "SVG", "ZIP", "CSV", "TSV", "XML", "JSON", "YAML", "HTML", "CSS",
            "HTTP", "HTTPS", "FAQ", "PRO", "VIP", "AI", "ML", "LLM", "OCR", "DPI", "FPS", "RGB", "HEX",
            "CTRL", "ALT", "SHIFT", "WIN", "ESC", "TAB", "DEL", "INS", "CMD", "FN", "ETC", "SYNC", "DIFF"
        };

        internal static string Compact(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            return NonAlphaNum.Replace(text.ToLowerInvariant(), "");
        }

        internal static string Normalize(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            return Whitespace.Replace(
                text.Trim().TrimEnd('.', ':', '!', '?', '…').TrimEnd().Replace('’', '\''), " ");
        }

        internal static string StripIconNoise(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            string s = IconNoisePrefix.Replace(text.Trim(), "");
            s = IconNoiseSuffix.Replace(s, "");
            return s.Trim();
        }

        internal static bool HasKoreanChars(string text)
        {
            return !string.IsNullOrEmpty(text) && HasKorean.IsMatch(text);
        }

        internal static bool IsIsolatedLowerStopWord(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            string t = text.Trim().Trim('.', ',', ':', ';', '!', '?', '"', '\'', '(', ')');
            return t.Length > 0 && IsolatedLowerStopWords.Contains(t);
        }

        // Merges adjacent same-row inline text fragments (e.g., web pages that wrap each word or inline
        // <span> / <code> / <strong> token in its own DOM/UIA node) back into complete sentences and code lines.
        // Standalone interactive controls (Button, TabItem, MenuItem, CheckBox, etc.) are never merged.
        internal static List<DetectedLine> MergeSameRowFragments(List<DetectedLine> input)
        {
            if (input == null || input.Count <= 1) return input ?? new List<DetectedLine>();

            var controls = new List<DetectedLine>();
            var flow = new List<DetectedLine>();
            for (int i = 0; i < input.Count; i++)
            {
                DetectedLine item = input[i];
                if (item == null || string.IsNullOrWhiteSpace(item.Text)) continue;
                if (item.IsStandaloneControl) controls.Add(item);
                else flow.Add(item);
            }

            if (flow.Count <= 1)
            {
                var kept = new List<DetectedLine>(controls.Count + flow.Count);
                kept.AddRange(controls);
                for (int i = 0; i < flow.Count; i++)
                {
                    if (flow[i].Text.Trim().Length >= 2 && Words.IsMatch(flow[i].Text))
                        kept.Add(flow[i]);
                }
                return kept;
            }

            // Sort top-to-bottom, left-to-right, then bucket into horizontal rows.
            flow.Sort((a, b) =>
            {
                int cyA = a.Area.Top + a.Area.Height / 2;
                int cyB = b.Area.Top + b.Area.Height / 2;
                int minH = Math.Min(a.Area.Height, b.Area.Height);
                if (Math.Abs(cyA - cyB) <= Math.Max(6, minH / 2))
                    return a.Area.Left.CompareTo(b.Area.Left);
                return a.Area.Top.CompareTo(b.Area.Top);
            });

            var rows = new List<List<DetectedLine>>();
            for (int i = 0; i < flow.Count; i++)
            {
                DetectedLine cur = flow[i];
                List<DetectedLine> targetRow = null;
                for (int r = rows.Count - 1; r >= 0 && r >= rows.Count - 6; r--)
                {
                    DetectedLine rep = rows[r][rows[r].Count - 1];
                    int ovTop = Math.Max(rep.Area.Top, cur.Area.Top);
                    int ovBot = Math.Min(rep.Area.Bottom, cur.Area.Bottom);
                    int ovH = ovBot - ovTop;
                    int minH = Math.Max(1, Math.Min(rep.Area.Height, cur.Area.Height));
                    if (ovH * 100 >= minH * 55 && Math.Abs(rep.Area.Height - cur.Area.Height) <= Math.Max(7, minH / 2))
                    {
                        targetRow = rows[r];
                        break;
                    }
                }
                if (targetRow == null)
                {
                    targetRow = new List<DetectedLine>();
                    rows.Add(targetRow);
                }
                targetRow.Add(cur);
            }

            var merged = new List<DetectedLine>(controls.Count + flow.Count);
            merged.AddRange(controls);

            for (int r = 0; r < rows.Count; r++)
            {
                List<DetectedLine> row = rows[r];
                row.Sort((a, b) => a.Area.Left.CompareTo(b.Area.Left));

                int idx = 0;
                while (idx < row.Count)
                {
                    DetectedLine runStart = row[idx];
                    var sb = new StringBuilder(runStart.Text.Trim());
                    Rectangle area = runStart.Area;
                    float minConf = Words.IsMatch(runStart.Text) ? runStart.Confidence : 100f;   // 체크 표시·아이콘을 잘못 읽은 조각의 낮은 확신도로 옆 이름표를 버리지 않는다
                    bool allUia = runStart.FromUiAutomation;
                    int maxLines = runStart.LineCount;
                    int runCount = 1;
                    List<DetectedLine> parts = null;

                    int j = idx + 1;
                    while (j < row.Count)
                    {
                        DetectedLine next = row[j];
                        int minH = Math.Max(1, Math.Min(area.Height, next.Area.Height));
                        int gap = next.Area.Left - area.Right;
                        // Standard inter-word spacing inside a sentence is ~0.22-0.45em (3-9px). Keep separate
                        // side-by-side UI labels / tabs / columns (typically 14px+ apart) strictly distinct.
                        int maxGap = Math.Max(9, (int)Math.Round(minH * 0.52));
                        if (gap < -6 || gap > maxGap) break;
                        if (runCount == 1 && IsLoneMark(runStart, next, gap)) break;   // 글머리표는 글이 아니다(화면에 그대로 남긴다)
                        // Separate UI status labels after sentence-ending punctuation when visually spaced apart.
                        if (sb.Length > 0 && EndPunctuation.IsMatch(sb[sb.Length - 1].ToString()) && gap > Math.Max(6, (int)Math.Round(minH * 0.38)))
                            break;
                        if (Math.Abs(area.Height - next.Area.Height) > Math.Max(7, minH / 2)) break;
                        if (sb.Length + next.Text.Length + 1 > 400) break;

                        Rectangle candidate = Rectangle.Union(area, next.Area);
                        bool hitsControl = false;
                        for (int c = 0; c < controls.Count; c++)
                        {
                            Rectangle inter = Rectangle.Intersect(candidate, controls[c].Area);
                            if (inter.Width > 6 && inter.Height > 6) { hitsControl = true; break; }
                        }
                        if (hitsControl) break;

                        string nextPiece = next.Text.Trim();
                        if (nextPiece.Length > 0)
                        {
                            if (NeedsSpaceBetween(sb, nextPiece, gap))
                                sb.Append(' ');
                            sb.Append(nextPiece);
                        }
                        area = candidate;
                        if (next.Confidence < minConf && Words.IsMatch(next.Text)) minConf = next.Confidence;
                        allUia = allUia && next.FromUiAutomation;
                        if (next.LineCount > maxLines) maxLines = next.LineCount;
                        if (parts == null) parts = new List<DetectedLine> { runStart };
                        parts.Add(next);
                        runCount++;
                        j++;
                    }

                    string finalText = Whitespace.Replace(sb.ToString().Trim(), " ");
                    if (finalText.Length >= 2 && (Words.IsMatch(finalText) || TranslationPipeline.IsNumberRange(finalText)))
                    {
                        merged.Add(runCount == 1
                            ? runStart
                            : new DetectedLine(finalText, area, minConf, maxLines, allUia, false) { Parts = allUia ? parts : null });
                    }
                    idx = j;
                }
            }
            return merged;
        }

        // 글 앞에 따로 서 있는 작은 표시를 글자 읽기가 한 글자로 적은 것인가 ("©"·"o"·"="·"e" = ◦ ▪ •)
        private static bool IsLoneMark(DetectedLine mark, DetectedLine text, int gap)
        {
            string s = mark.Text.Trim();
            if (mark.FromUiAutomation || s.Length != 1 || text.Area.Height < 8) return false;
            if (mark.Area.Width * 10 > text.Area.Height * 9 || mark.Area.Height * 10 > text.Area.Height * 9) return false;
            if ("©®¢°«»=*¤•·●○◦■□▪▫".IndexOf(s[0]) >= 0) return gap >= 4;
            return "eoOa0.".IndexOf(s[0]) >= 0 && gap * 100 >= text.Area.Height * 45;   // 낱말 "a" 는 이보다 가까이 붙어 있다
        }

        private static bool IsSplitWord(StringBuilder left, string right)
        {
            if (OcrTextFixer.VocabCount == 0) return false;
            int i = left.Length - 1;
            while (i >= 0 && char.IsLetter(left[i])) i--;
            string a = left.ToString(i + 1, left.Length - 1 - i);
            int j = 0;
            while (j < right.Length && char.IsLetter(right[j])) j++;
            string b = right.Substring(0, j);
            if (a.Length == 0 || b.Length < 2 || a.Length + b.Length < 5) return false;
            float sJoined, sA, sB;
            if (!OcrTextFixer.TryGetScore(a + b, out sJoined) || sJoined < -11f) return false;
            bool aWord = OcrTextFixer.TryGetScore(a, out sA) && sA >= -10.5f;
            bool bWord = OcrTextFixer.TryGetScore(b, out sB) && sB >= -10.5f;
            return !(aWord && bWord) && !bWord;
        }

        private static bool NeedsSpaceBetween(StringBuilder left, string right, int gapPx)
        {
            if (left.Length == 0 || string.IsNullOrEmpty(right)) return false;
            char lc = left[left.Length - 1];
            char rc = right[0];
            if (rc == ',' || rc == '.' || rc == ':' || rc == ';' || rc == '!' || rc == '?' || rc == ')' || rc == ']' || rc == '”' || rc == '’')
                return false;
            if (lc == '(' || lc == '[' || lc == '“' || lc == '‘' || lc == '$')
                return false;
            if (lc == '.' && char.IsLetterOrDigit(rc) && gapPx <= 1)
                return false;
            // 글자 읽기가 낱말 한가운데를 쪼갠 경우("Des" + "ign of…"): 붙이면 흔한 낱말이 되고
            // 오른쪽 조각만으로는 낱말이 아니면 띄우지 않는다
            if (char.IsLetter(lc) && char.IsLetter(rc) && gapPx <= 8 && IsSplitWord(left, right)) return false;
            if (gapPx >= 2) return true;
            return char.IsLetterOrDigit(lc) && char.IsLetterOrDigit(rc);
        }

        internal static bool TryTranslatePattern(string source, out string translation)
        {
            string key = Normalize(source);
            translation = null;
            if (key.Length == 0) return false;

            Match count = CountLabel.Match(key);
            if (count.Success)
            {
                string unit = count.Groups["unit"].Value.ToLowerInvariant();
                string noun = MapUnitNoun(unit);
                string state = count.Groups["state"].Value.ToLowerInvariant();
                string suffix = "";
                if (state == "selected") suffix = " 선택됨";
                else if (state == "found" && noun != "검색 결과") suffix = " 찾음";
                else if (state == "available") suffix = " 있음";
                else if (state == "staged") suffix = " 스테이징됨";
                else if (state == "remaining") suffix = " 남음";
                translation = noun + " " + count.Groups["n"].Value + "개" + suffix;
                return true;
            }

            Match rel = RelativeTime.Match(key);
            if (rel.Success)
            {
                string nRaw = rel.Groups["n"].Value.ToLowerInvariant();
                string n = (nRaw == "a" || nRaw == "an") ? "1" : nRaw;
                string u = rel.Groups["unit"].Value.ToLowerInvariant();
                string unitKo = u.StartsWith("sec") ? "초"
                    : u.StartsWith("min") ? "분"
                    : u.StartsWith("h") ? "시간"
                    : u.StartsWith("d") ? "일"
                    : u.StartsWith("w") ? "주"
                    : u.StartsWith("mo") ? "개월" : "년";
                translation = n + unitKo + " 전";
                return true;
            }

            Match prog = ProgressLabel.Match(key);
            if (prog.Success)
            {
                string verb = prog.Groups["verb"].Value.ToLowerInvariant();
                string verbKo = verb == "loading" ? "불러오는 중"
                    : verb == "downloading" ? "다운로드 중"
                    : verb == "installing" ? "설치 중"
                    : verb == "uploading" ? "업로드 중"
                    : verb == "syncing" ? "동기화 중" : "빌드 중";
                translation = verbKo + " " + prog.Groups["pct"].Value;
                return true;
            }

            Match page = PageOfLabel.Match(key);
            if (page.Success)
            {
                string kind = page.Groups["kind"].Value.Equals("Page", StringComparison.OrdinalIgnoreCase) ? "페이지" : "단계";
                translation = page.Groups["cur"].Value + " / " + page.Groups["tot"].Value + " " + kind;
                return true;
            }

            return false;
        }

        private static string MapUnitNoun(string unit)
        {
            if (unit.StartsWith("file")) return "파일";
            if (unit.StartsWith("item")) return "항목";
            if (unit.StartsWith("warning")) return "경고";
            if (unit.StartsWith("error")) return "오류";
            if (unit.StartsWith("problem")) return "문제";
            if (unit.StartsWith("change")) return "변경 사항";
            if (unit.StartsWith("commit")) return "커밋";
            if (unit.StartsWith("branch")) return "브랜치";
            if (unit.StartsWith("tab")) return "탭";
            if (unit.StartsWith("window")) return "창";
            if (unit.StartsWith("line")) return "줄";
            if (unit.StartsWith("notification")) return "알림";
            if (unit.StartsWith("update")) return "업데이트";
            return "검색 결과";
        }

        private static readonly Regex AcronymShape = new Regex(@"^[A-Z]{2,5}s?$", RegexOptions.Compiled);
        // 약어(SQL, MCP, GPTs) 옆에 사전에 있는 네 글자 이상 낱말이 있으면 진짜 이름표다
        private static bool HasKnownWord(string[] tokens)
        {
            for (int i = 0; i < tokens.Length; i++)
            {
                string t = tokens[i].Trim('.', ',', ':', '!', '?', '(', ')');
                if (t.Length >= 4 && !AcronymShape.IsMatch(t) && OcrWords.IsKnown(t)) return true;
            }
            return false;
        }

        // Detects programming functions, code syntax, hashes/versions, and OCR garbage produced when reading Korean glyphs.
        // Allows all regular English words and UI labels (including hyphenated, slashed, numbered, and punctuated labels).
        internal static bool ShouldSkipPassage(string text, float confidence, bool skipCodeAndKorean)
        {
            if (string.IsNullOrWhiteSpace(text)) return true;
            string trimmed = text.Trim();
            // "(a) submit the drawings to the engineer for approval;" 계약서·시방서의 조항은 쌍반점으로 끝나도 문장이다. 쌍반점을 떼고 판단한다
            if (trimmed.EndsWith(";"))
            {
                string clause = trimmed.TrimEnd(';', ' ');
                if (!CodeEnding.IsMatch(clause) && IsNaturalEnglishProse(clause)) trimmed = clause;
            }
            // 숫자 범위("1.5 to 2.0")는 번역 틀로 바꾸므로 거르지 않는다
            if (TranslationPipeline.IsNumberRange(trimmed)) return false;
            if (!HasEnglishWord.IsMatch(trimmed)) return true;
            // 자연스러운 문장 속의 주소·메일·괄호·화살표·예약어는 코드가 아니다(코드 꼴로 끝나거나 대입·중괄호가 있으면 빼고)
            bool marks = trimmed.IndexOfAny(AddressMarks) >= 0;
            if (marks && AddressOnly.IsMatch(trimmed)) return true;
            string rest = marks ? AddressInText.Replace(trimmed, " ") : trimmed;
            bool plainSentence = !CodeEnding.IsMatch(rest) &&
                (IsNaturalEnglishProse(marks || rest.IndexOf('-') >= 0 ? DashedName.Replace(rest, " ") : rest) || (rest.Length < trimmed.Length && NoteAroundAddress.IsMatch(rest)));
            if (!plainSentence && UrlOrPath.IsMatch(trimmed)) return true;
            if (!skipCodeAndKorean) return false;

            if (HasKorean.IsMatch(trimmed)) return true;
            if (HexOrVersion.IsMatch(trimmed)) return true;
            if (CaretNoise.IsMatch(trimmed)) return true;
            if (IsGarbageOcrToken(trimmed, confidence)) return true;
            if (IsIsolatedLowerStopWord(trimmed)) return true;

            // 1) Programming function, traceback & code syntax detection
            if (!plainSentence && CodeOperators.IsMatch(trimmed) && !MenuPath.IsMatch(trimmed)) return true;
            if (CodeTracebackOrException.IsMatch(trimmed)) return true;
            if (!plainSentence && (CommandLine.IsMatch(trimmed) || Arithmetic.IsMatch(trimmed))) return true;
            if (!plainSentence && CodeKeywords.IsMatch(trimmed) && !TimeAfterColon.IsMatch(trimmed)) return true;

            // Technical docs frequently mention inline code like fetch(), print(), <stdin>, or XMLHttpRequest
            // inside ordinary English prose sentences. Keep natural English prose instead of skipping the whole line.
            bool naturalProse = IsNaturalEnglishProse(trimmed);

            if (!naturalProse && CodeFunctionCall.IsMatch(trimmed)) return true;

            // Strip Wikipedia / academic citation footnotes ([1], [2], [a]) before counting code brackets so short
            // prose lines ending with a citation (e.g., "of achieving defined goals.[1]") are NEVER skipped as code!
            string braceCheckText = trimmed.IndexOf('[') >= 0 ? CitationFootnote.Replace(trimmed, "") : trimmed;
            if (trimmed.IndexOf('[') >= 0 && !ListAssign.IsMatch(trimmed)) braceCheckText = BracketWord.Replace(braceCheckText, "");
            if (MenuPath.IsMatch(trimmed)) braceCheckText = trimmed.Replace(">", "");
            int codeBraces = 0, codeSymbols = 0, letters = 0, digits = 0;
            for (int i = 0; i < braceCheckText.Length; i++)
            {
                char c = braceCheckText[i];
                if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z')) letters++;
                else if (c >= '0' && c <= '9') digits++;
                else if (c == '{' || c == '}' || c == ';' || c == '[' || c == ']' || c == '\\' || c == '<' || c == '>')
                {
                    codeBraces++;
                    codeSymbols++;
                }
                else if (c == '=' || c == '$' || c == '^' || c == '~' || c == '`' || c == '@' || c == '|')
                {
                    codeSymbols++;
                }
            }

            if (!naturalProse && codeBraces >= 2) return true;
            if (trimmed.EndsWith(";") && (trimmed.IndexOf('(') >= 0 || trimmed.IndexOf('=') >= 0)) return true;
            if (codeSymbols >= 3 && codeSymbols * 4 >= Math.Max(1, letters)) return true;

            // Count genuine camelCase / snake_case identifiers excluding well-known brand/product names.
            if (!naturalProse)
            {
                MatchCollection idMatches = CamelOrSnake.Matches(trimmed);
                if (idMatches.Count > 0)
                {
                    int codeIds = 0;
                    foreach (Match m in idMatches)
                    {
                        if (!KnownMixedCaseTerms.Contains(m.Value)) codeIds++;
                    }
                    int totalWords = Math.Max(1, Words.Matches(trimmed).Count);
                    if (codeIds >= 2 || (codeIds >= 1 && totalWords == 1) ||
                        (codeIds >= 1 && totalWords <= 2 && trimmed.IndexOf('_') >= 0))
                        return true;
                }
            }

            // 2) OCR-garbled non-English (e.g., Korean glyphs misread as random Latin fragments)
            string[] tokens = trimmed.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            int alphaTokens = 0, vowellessTokens = 0, weirdCaseTokens = 0;
            foreach (string rawTok in tokens)
            {
                string tok = rawTok.Trim('.', ',', ':', ';', '!', '?', '(', ')', '"', '\'', '-', '…', '/', '+', '*', '#', '•', '·');
                if (tok.Length == 0) continue;
                bool allLetters = true;
                for (int i = 0; i < tok.Length; i++)
                {
                    if (!((tok[i] >= 'A' && tok[i] <= 'Z') || (tok[i] >= 'a' && tok[i] <= 'z')))
                    {
                        allLetters = false;
                        break;
                    }
                }
                if (!allLetters) continue;
                alphaTokens++;
                if (tok.Length >= 3 && !HasVowel.IsMatch(tok) && !KnownAcronyms.Contains(tok) && !(AcronymShape.IsMatch(tok) && HasKnownWord(tokens)))
                    vowellessTokens++;
                if (tok.Length >= 3 && !KnownMixedCaseTerms.Contains(tok) && HasWeirdInternalCaps(tok))
                    weirdCaseTokens++;
            }

            if (alphaTokens >= 2 && vowellessTokens * 2 >= alphaTokens) return true;
            if (confidence < 72 && alphaTokens >= 2 && weirdCaseTokens * 2 >= alphaTokens) return true;
            if (confidence < 62 && letters < 3 && letters < digits + codeSymbols) return true;

            // 3) 한글을 영어 OCR 이 라틴 글자로 잘못 읽은 줄 ("SAVIZE ABS BAA Ag", "So AS S AOD HA A7I")
            //    UIA 로 읽은 글(확신도 98)은 진짜 글자이므로 OCR 로 읽은 줄에만 쓴다.
            if (confidence < 97 && LooksLikeMisreadHangul(trimmed, confidence >= 72)) return true;

            return false;
        }

        // 자주 쓰는 짧은 영어 낱말 (2~3글자 낱말이 여기에 없으면 의심 조각으로 본다)
        private static readonly HashSet<string> CommonShortWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "an", "as", "at", "be", "by", "do", "go", "he", "if", "in", "is", "it", "me", "my", "no", "of", "on", "or",
            "so", "to", "up", "us", "we", "am", "ok", "vs", "id", "mr", "ms", "dr", "st", "eg", "ie", "tv", "pm", "px",
            "kb", "mb", "gb", "tb", "km", "kg", "mm", "cm", "hz", "ms",
            "all", "and", "any", "are", "but", "can", "did", "for", "get", "got", "had", "has", "her", "him", "his", "how",
            "its", "let", "may", "new", "not", "now", "off", "old", "one", "our", "out", "own", "put", "run", "say", "see",
            "set", "she", "the", "too", "top", "two", "use", "was", "way", "who", "why", "yes", "yet", "you", "add", "app",
            "ask", "big", "buy", "end", "few", "fix", "key", "log", "map", "max", "min", "net", "per", "pin", "raw", "red",
            "row", "sum", "tag", "tip", "try", "web", "win", "box", "bug", "day", "due", "eye", "far", "fit", "fun", "hot",
            "job", "kit", "lot", "low", "man", "mix", "odd", "oil", "pay", "sea", "sky", "via", "war", "cut", "age", "ago",
            "air", "art", "bad", "bar", "bed", "car", "cat", "dog", "era", "gap", "gas", "hit", "ice", "lab", "law", "lay",
            "leg", "lie", "mid", "mod", "nor", "pet", "pop", "pot", "rid", "saw", "sec", "six", "ten", "toy", "van", "zoo",
            "inc", "ltd", "dev", "doc", "docs", "faq", "dot", "bit", "far", "led", "lid", "cap", "tab", "aim", "act", "arm",
            "jan", "feb", "mar", "apr", "jun", "jul", "aug", "sep", "oct", "nov", "dec", "mon", "tue", "wed", "thu", "fri",
            "sat", "sun", "usd", "eur", "gbp", "jpy", "krw", "cny", "yen", "won", "ten", "six", "ask", "own", "met", "men"
        };

        // "a": v6.0.4 이전에는 빠져 있어 "Add a comment", "Upload a file" 같은 짧은 단추 글이 깨진 조각으로 여겨져 영어로 남았다
        private static readonly HashSet<string> MoreShortWords = new HashSet<string>(StringComparer.Ordinal) { "a", "hi", "Hi", "oh", "Oh", "ad", "Ad", "re", "Re", "Wi", "Fi", "wi", "fi", "UK", "EU", "US", "AI", "PC", "npm", "npx", "pip", "git", "ssh", "sql", "css", "cli", "sdk", "url", "api" };

        // 영어 낱말 첫머리에 올 수 있는 자음 두 개 (이 밖의 조합으로 시작하면 의심 조각)
        private static readonly HashSet<string> EnglishOnsetPairs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "bl", "br", "ch", "cl", "cr", "dr", "dw", "fl", "fr", "gh", "gl", "gn", "gr", "kn", "kr", "ph", "pl", "pr", "ps",
            "pt", "qu", "rh", "sc", "sh", "sk", "sl", "sm", "sn", "sp", "sq", "st", "sw", "th", "tr", "tw", "wh", "wr", "sch", "chr"
        };

        private static readonly Regex VersionLikeToken = new Regex(@"^[vV]?\d+(?:\.\d+)+[A-Za-z]?$", RegexOptions.Compiled);
        private static readonly Regex NumberUnitToken = new Regex(
            @"^\d{1,5}(?:px|k|K|x|X|D|d|p|P|GB|MB|KB|TB|gb|mb|kb|ms|s|h|m|nd|st|rd|th|fps|Hz|hz|am|pm|AM|PM)$", RegexOptions.Compiled);
        private static readonly Regex ShortCodeToken = new Regex(@"^(?:[A-Z]{1,3}|[a-z]{1,3})\d{1,4}$", RegexOptions.Compiled);

        // 0 = 셈에서 뺌(숫자·문장부호), 1 = 영어 낱말 같음, 2 = 의심 조각
        private static int ClassifyMisreadToken(string raw, bool clear)
        {
            string tok = raw.Trim('.', ',', ':', ';', '!', '?', '(', ')', '"', '\'', '…', '“', '”', '‘', '’', '-', '*', '•', '·');
            if (tok.Length == 0) return 0;
            // 글자·숫자가 하나도 없는 기호 조각("©", "~", ">")은 아이콘일 수 있으니 셈에서 뺀다
            bool anyAlnum = false;
            for (int i = 0; i < tok.Length; i++)
                if (char.IsLetterOrDigit(tok[i])) { anyAlnum = true; break; }
            if (!anyAlnum) return 0;
            // 글자 사이에 끼어든 기호("SIO|", "#0]", "3}")는 오인식 조각
            if (tok.IndexOfAny(new[] { '|', '#', '@', '>', '<', '{', '}', '[', ']', '\\', '^', '~', '=' }) >= 0) return 2;

            // 낱말 안의 ( ) ' - . _ & + 는 빼고 본다 ("file(s)", "don't", "Wi-Fi")
            var sb = new System.Text.StringBuilder(tok.Length);
            for (int i = 0; i < tok.Length; i++)
            {
                char c = tok[i];
                if (c == '(' || c == ')' || c == '\'' || c == '’' || c == '-' || c == '.' || c == '_' || c == '&' || c == '+') continue;
                sb.Append(c);
            }
            string core = sb.ToString();
            if (core.Length == 0) return 0;

            int letterCount = 0, digitCount = 0, vowels = 0, other = 0;
            for (int i = 0; i < core.Length; i++)
            {
                char c = core[i];
                if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z'))
                {
                    letterCount++;
                    if ("aeiouyAEIOUY".IndexOf(c) >= 0) vowels++;
                }
                else if (c >= '0' && c <= '9') digitCount++;
                else other++;
            }
            if (letterCount == 0) return other > 0 ? 2 : 0;           // 숫자만 → 셈에서 뺌
            if (other > 0) return 2;
            if (digitCount > 0)
            {
                if (VersionLikeToken.IsMatch(tok) || NumberUnitToken.IsMatch(core) || ShortCodeToken.IsMatch(core)) return 1;
                return 2;                                                   // "A7I", "Sel71", "2ASBHR"
            }

            if (core.Length == 1) return (core == "a" || core == "A" || core == "I") ? 1 : 2;
            if (CommonShortWords.Contains(core) || KnownAcronyms.Contains(core) || KnownMixedCaseTerms.Contains(core) ||
                ProseStopWords.Contains(core))
                return 1;
            if (clear && MoreShortWords.Contains(core)) return 1;
            if (clear && core.Length == 3 && core.ToUpperInvariant() != core && OcrWords.IsKnown(core)) return 1;   // "cup", "Mom", "gym"
            if (core.Length <= 3) return 2;                                 // "Ae", "BB", "FOB", "eet"
            if (vowels == 0) return 2;
            if (HasWeirdInternalCaps(core)) return 2;                       // "SciQ", "QAl"
            string onset = core.Substring(0, 2);
            bool c0 = "aeiouyAEIOUY".IndexOf(onset[0]) < 0, c1 = "aeiouyAEIOUY".IndexOf(onset[1]) < 0;
            if (c0 && c1 && !EnglishOnsetPairs.Contains(onset)) return 2;   // "BSIH", "FSIS"
            if (core.Length >= 6)
            {
                int mask = 0, distinct = 0;
                string lower = core.ToLowerInvariant();
                for (int i = 0; i < lower.Length; i++)
                {
                    int bit = 1 << (lower[i] - 'a');
                    if ((mask & bit) == 0) { mask |= bit; distinct++; }
                }
                if (distinct * 100 < core.Length * 45) return 2;            // "ASASSAALUSA"
            }
            return 1;
        }

        // 의심 조각이 절반 이상이면 한글 오인식으로 보고 번역하지 않는다
        internal static bool LooksLikeMisreadHangul(string text) { return LooksLikeMisreadHangul(text, false); }
        internal static bool LooksLikeMisreadHangul(string text, bool clear)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            string[] parts = text.Split(new[] { ' ', '\t', '/' }, StringSplitOptions.RemoveEmptyEntries);
            int counted = 0, suspicious = 0;
            for (int i = 0; i < parts.Length; i++)
            {
                int kind = ClassifyMisreadToken(parts[i], clear);
                if (kind == 0) continue;
                counted++;
                if (kind == 2) suspicious++;
            }
            if (counted >= 3) return suspicious * 2 >= counted;
            if (counted == 2) return suspicious == 2;
            return false;
        }

        private static bool IsNaturalEnglishProse(string trimmed)
        {
            if (trimmed.Length < 24) return false;
            char last = trimmed[trimmed.Length - 1];
            if (last == ';' || last == '{' || last == '}') return false;

            MatchCollection wm = Words.Matches(trimmed);
            if (wm.Count < 6) return false;
            int proseHits = 0;
            for (int i = 0; i < wm.Count; i++)
            {
                if (ProseStopWords.Contains(wm[i].Value))
                {
                    proseHits++;
                    if (proseHits >= 2) return true;
                }
            }
            return false;
        }

        private static bool IsGarbageOcrToken(string trimmed, float confidence)
        {
            // Catch repeated-character caret/tilde misreads like "AAAA", "AAAAA", "NNNNNN", or low-confidence "NAN".
            if (trimmed.IndexOf(' ') >= 0) return false;
            string clean = trimmed.Trim('.', ',', ':', ';', '!', '?', '(', ')', '"', '\'', '-', '^', '~');
            if (clean.Length < 3) return false;

            bool allLetters = true;
            bool allUpper = true;
            int distinctMask = 0;
            int distinctCount = 0;
            for (int i = 0; i < clean.Length; i++)
            {
                char c = clean[i];
                if (c >= 'A' && c <= 'Z')
                {
                    int bit = 1 << (c - 'A');
                    if ((distinctMask & bit) == 0) { distinctMask |= bit; distinctCount++; }
                }
                else if (c >= 'a' && c <= 'z')
                {
                    allUpper = false;
                    int bit = 1 << (c - 'a');
                    if ((distinctMask & bit) == 0) { distinctMask |= bit; distinctCount++; }
                }
                else
                {
                    allLetters = false;
                    break;
                }
            }
            if (!allLetters) return false;
            if (clean.Length >= 4 && distinctCount <= 2 && !(confidence >= 72 && OcrWords.IsKnown(clean))) return true;   // Noon, Anna, Mama 는 낱말
            if (allUpper && clean.Length <= 4 && !KnownAcronyms.Contains(clean) && confidence < 82f) return true;
            return false;
        }

        private static bool HasWeirdInternalCaps(string token)
        {
            // Detects patterns like "aBcD" or "oTl" common in misread Hangul while allowing normal TitleCase / ALLCAPS.
            bool allUpper = true;
            for (int i = 0; i < token.Length; i++)
                if (token[i] >= 'a' && token[i] <= 'z') { allUpper = false; break; }
            if (allUpper) return false;

            int transitions = 0;
            for (int i = 1; i < token.Length; i++)
            {
                bool prevUpper = token[i - 1] >= 'A' && token[i - 1] <= 'Z';
                bool curUpper = token[i] >= 'A' && token[i] <= 'Z';
                if (prevUpper != curUpper) transitions++;
            }
            return transitions >= 3;
        }

        internal static bool SharesTextArea(Rectangle first, Rectangle second)
        {
            Rectangle overlap = Rectangle.Intersect(first, second);
            return overlap.Width > 0 && overlap.Height * 2 >= Math.Min(first.Height, second.Height);
        }

        // v6.0.4 글자 읽기가 놓친 둥근 글머리표: 줄 상자 왼쪽에 작고 외딴 점이 그려져 있으면 그 자리를 모은다.
        //  새 항목 표시로만 쓴다(점은 화면에 그대로 남아 있으므로 글에는 붙이지 않는다). 이 표시가 없으면 목록의 항목들이 한 문단으로 붙었다.
        //  점이 줄 상자 안에 들어와 있으면(PP-OCR 은 점까지 한 상자로 잡는다) 그 줄을 점을 뺀 상자로 바꾼다. 그대로 두면 번역이 점을 덮고,
        //  접힌 다음 줄과 왼쪽 끝이 어긋나 한 항목의 두 줄이 따로 번역됐다.
        internal static List<Rectangle> FindInkBullets(Bitmap image, List<DetectedLine> lines)
        {
            var bullets = new List<Rectangle>();
            if (image == null || lines == null) return bullets;
            PointSnapReader.LumMap lum = null;
            for (int i = 0; i < lines.Count; i++)
            {
                DetectedLine l = lines[i];
                if (l.FromUiAutomation || l.IsStandaloneControl || l.LineCount != 1 || l.Area.Height < 8 || l.Area.Height > 48) continue;
                string t = (l.Text ?? "").TrimStart();
                Match misread = MisreadBullet.Match(t);
                if (t.Length < 3 || (!misread.Success && !char.IsLetterOrDigit(t[0]))) continue;
                if (lum == null) { lum = PointSnapReader.BuildLum(image, 0, 0, image.Width, image.Height); if (lum == null) return bullets; }
                int textLeft;
                Rectangle dot = InkBulletInside(lum, l.Area, false, out textLeft);
                // "• Open the report", "● 0 errors": 꽉 찬 점은 O·0 으로 읽히지 않으므로 첫 글자는 글의 것이다. 속이 빈 동그라미 뒤에서도 "Open" 처럼 아는 낱말이면 그렇다
                bool ring = dot.IsEmpty && misread.Success, mark = misread.Success && ("Oo0".IndexOf(t[0]) < 0 || (ring && !StartsWithKnownO(t)));
                if (ring) dot = InkBulletInside(lum, l.Area, true, out textLeft);
                // "a quick guide": 첫 낱말이 한 글자면 지금 본 점이 그 글자일 수 있다. 점 뒤에 그 글자가 또 따로 서 있을 때만 점으로 본다
                if (!dot.IsEmpty && !misread.Success && t[1] == ' ' && !StandsAlone(lum, l.Area, textLeft)) dot = Rectangle.Empty;
                if (!dot.IsEmpty)
                {
                    lines[i] = new DetectedLine(mark ? t.Substring(misread.Length) : l.Text, Rectangle.FromLTRB(textLeft - 2, l.Area.Top, l.Area.Right, l.Area.Bottom), l.Confidence);
                    bullets.Add(dot);
                    continue;
                }
                if (t.Length < 12 || !char.IsLetter(t[0]) || Words.Matches(t).Count < 3) continue;
                dot = InkBulletBefore(lum, l.Area);
                if (!dot.IsEmpty) bullets.Add(dot);
            }
            return bullets;
        }

        // 바로 윗줄에서 이어지는 문단의 마지막 줄인가: 소문자로 시작하고 문장부호로 끝나며 왼쪽 끝이 같고 간격이 줄 간격이다
        internal static bool IsParagraphTail(DetectedLine line, List<DetectedLine> lines)
        {
            string t = (line.Text ?? "").Trim();
            if (t.Length < 2 || line.IsStandaloneControl || !char.IsLower(t[0]) || ".!?".IndexOf(t[t.Length - 1]) < 0) return false;
            for (int i = 0; i < lines.Count; i++)
            {
                DetectedLine o = lines[i];
                if (ReferenceEquals(o, line) || o.Area.Bottom > line.Area.Top + line.Area.Height / 3) continue;
                int gap = line.Area.Top - o.Area.Bottom;
                if (gap > line.Area.Height * 6 / 5 || Math.Abs(o.Area.Left - line.Area.Left) > Math.Max(8, line.Area.Height)) continue;
                string p = (o.Text ?? "").Trim();
                if (p.Length < 12 || Words.Matches(p).Count < 3 || ".!?:".IndexOf(p[p.Length - 1]) >= 0) continue;
                return true;
            }
            return false;
        }

        private static Rectangle InkBulletBefore(PointSnapReader.LumMap lum, Rectangle a)
        {
            int h = a.Height, x1 = Math.Min(lum.X0 + lum.W, a.Left - 1), x0 = Math.Max(lum.X0, a.Left - Math.Max(26, h * 2));
            int y0 = Math.Max(lum.Y0, a.Top), y1 = Math.Min(lum.Y0 + lum.H, a.Bottom);
            int w = x1 - x0;
            if (w < 8 || y1 - y0 < 8) return Rectangle.Empty;
            int bg = CommonLum(lum, x0, y0, x1, y1);
            int left = -1, right = -1, top = int.MaxValue, bottom = -1, ink = 0;
            for (int x = x1 - 1; x >= x0; x--)
            {
                int n = 0;
                for (int y = y0; y < y1; y++)
                    if (Math.Abs(lum.At(x, y) - bg) >= 60) { n++; if (y < top) top = y; if (y > bottom) bottom = y; }
                if (n > 0) { if (right < 0) right = x; left = x; ink += n; }
                else if (right >= 0) break;
            }
            if (right >= 0) ink = Math.Max(ink, (right - left + 1) * (bottom - top + 1));   // 속이 빈 동그라미도 글머리표다
            if (right < 0 || (!LooksLikeDot(left, top, right, bottom, ink, h, y0, y1) && !LooksLikeDash(left, top, right, bottom, h, y0, y1))) return Rectangle.Empty;
            for (int x = left - 1; x >= x0 && x >= left - Math.Max(4, h / 3); x--)
                for (int y = y0; y < y1; y++) if (Math.Abs(lum.At(x, y) - bg) >= 60) return Rectangle.Empty;       // 왼쪽도 비어 있어야 한다
            return Rectangle.FromLTRB(left, top, right + 1, bottom + 1);
        }

        // 줄 상자 안 맨 왼쪽에 글자가 아닌 점이 있나. 있으면 그 자리를 돌려주고, 글이 시작하는 x 를 textLeft 에 담는다
        // 속이 빈 동그라미(둘째 단계 목록의 글머리표)는 글자 읽기가 "©"·"O"·"¢" 로 적는다
        private static readonly Regex MisreadBullet = new Regex(@"^(?:[©®¢°«»=*¤]\s*|[Oo0]\s*(?=[A-Za-z]))(?=\S)", RegexOptions.Compiled);

        // 첫 글자 O 가 낱말의 것인가: "Open", "OK" 는 낱말이고 "OCall"·"Otwo"·"O at" 은 동그라미를 읽은 것이다
        private static bool StartsWithKnownO(string t)
        {
            int n = 1;
            while (n < t.Length && char.IsLetter(t[n])) n++;
            return n > 1 && t[0] != '0' && OcrWords.IsKnown(t.Substring(0, n));
        }

        private static Rectangle InkBulletInside(PointSnapReader.LumMap lum, Rectangle a, bool hollow, out int textLeft)
        {
            textLeft = a.Left;
            int h = a.Height, x0 = Math.Max(lum.X0, a.Left), x1 = Math.Min(lum.X0 + lum.W, a.Right);
            int y0 = Math.Max(lum.Y0, a.Top), y1 = Math.Min(lum.Y0 + lum.H, a.Bottom);
            if (y1 - y0 < 8 || x1 - x0 < h * 2) return Rectangle.Empty;
            int bg = CommonLum(lum, x0, y0, Math.Min(x1, x0 + h * 8), y1), reach = Math.Min(x1, x0 + h * 4);
            int left = -1, right = -1, top = int.MaxValue, bottom = -1, ink = 0, blank = 0, next = -1;
            for (int x = x0; x < reach && next < 0; x++)
            {
                int n = 0, t = int.MaxValue, b = -1;
                for (int y = y0; y < y1; y++)
                    if (Math.Abs(lum.At(x, y) - bg) >= 60) { n++; if (y < t) t = y; b = y; }
                if (n == 0) { if (right >= 0) blank++; continue; }
                if (blank > 0) { next = x; break; }
                if (left < 0) left = x;
                right = x; ink += n; top = Math.Min(top, t); bottom = Math.Max(bottom, b);
                if (right - left > h) return Rectangle.Empty;
            }
            if (hollow) ink = Math.Max(ink, (right - left + 1) * (bottom - top + 1));
            if (next < 0 || blank < Math.Max(4, h / 5) || (!LooksLikeDot(left, top, right, bottom, ink, h, y0, y1) && !LooksLikeDash(left, top, right, bottom, h, y0, y1))) return Rectangle.Empty;
            // 뒤 글자보다 뚜렷이 작아야 점이다(자간을 넓힌 글의 첫 글자를 점으로 보지 않게)
            int textTop = int.MaxValue, textBottom = -1;
            for (int x = next; x < Math.Min(x1, next + h * 4); x++)
                for (int y = y0; y < y1; y++)
                    if (Math.Abs(lum.At(x, y) - bg) >= 60) { if (y < textTop) textTop = y; if (y > textBottom) textBottom = y; }
            if ((bottom - top + 1) * 10 > (textBottom - textTop + 1) * 7) return Rectangle.Empty;
            textLeft = next;
            return Rectangle.FromLTRB(left, top, right + 1, bottom + 1);
        }

        // from 에서 시작하는 글자가 낱말 간격만큼 떨어져 혼자 서 있는가
        private static bool StandsAlone(PointSnapReader.LumMap lum, Rectangle a, int from)
        {
            int h = a.Height, y0 = Math.Max(lum.Y0, a.Top), y1 = Math.Min(lum.Y0 + lum.H, a.Bottom), right = Math.Min(lum.X0 + lum.W, a.Right);
            int bg = CommonLum(lum, from, y0, Math.Min(right, from + h * 8), y1), blank = 0;
            for (int x = from; x < Math.Min(right, from + h * 2); x++)
            {
                bool ink = false;
                for (int y = y0; y < y1 && !ink; y++) ink = Math.Abs(lum.At(x, y) - bg) >= 60;
                if (ink && x - from > h) return false;
                blank = ink ? 0 : blank + 1;
                if (blank >= Math.Max(4, h / 5)) return true;
            }
            return false;
        }

        private static int CommonLum(PointSnapReader.LumMap lum, int x0, int y0, int x1, int y1)
        {
            var hist = new int[256];
            for (int y = y0; y < y1; y++) for (int x = x0; x < x1; x++) hist[lum.At(x, y)]++;
            int bg = 0;
            for (int v = 1; v < 256; v++) if (hist[v] > hist[bg]) bg = v;
            return bg;
        }

        // 목록 앞의 줄표("– 항목"): 짧고 가늘며 줄 가운데 높이에 있다
        private static bool LooksLikeDash(int left, int top, int right, int bottom, int h, int y0, int y1)
        {
            int bw = right - left + 1, bh = bottom - top + 1, mid = (top + bottom) / 2;
            return bw >= Math.Max(4, h / 4) && bw <= h && bh <= Math.Max(2, h / 7) && mid >= y0 + (y1 - y0) * 3 / 10 && mid <= y1 - (y1 - y0) / 4;
        }

        // 작고, 둥글거나 네모나게 꽉 차고, 줄 가운데 높이에 있는 점인가
        private static bool LooksLikeDot(int left, int top, int right, int bottom, int ink, int h, int y0, int y1)
        {
            int bw = right - left + 1, bh = bottom - top + 1, mid = (top + bottom) / 2, most = Math.Max(5, h * 6 / 10);
            if (bw < 3 || bh < 3 || bw > most || bh > most) return false;
            if (Math.Abs(bw - bh) > Math.Max(2, h / 6) || ink * 100 < bw * bh * 55) return false;
            return mid >= y0 + (y1 - y0) / 4 && mid <= y1 - (y1 - y0) / 5;
        }

        // 줄 왼쪽 가까이(4~34px, 큰 글자는 글자 높이의 두 배까지)에 글머리표 조각이 같은 높이로 있나
        private static bool HasBulletMarkBefore(List<Rectangle> marks, Rectangle line)
        {
            if (marks == null || marks.Count == 0) return false;
            int cy = line.Top + line.Height / 2;
            for (int i = 0; i < marks.Count; i++)
            {
                Rectangle m = marks[i];
                int gap = line.Left - m.Right;
                if (gap < 2 || gap > Math.Max(34, line.Height * 2)) continue;
                if (m.Height > line.Height + 4) continue;
                if (cy >= m.Top - 4 && cy <= m.Bottom + 4) return true;
            }
            return false;
        }

        // 같은 단(왼쪽 시작이 같은 줄들)에서 가장 넓은 줄보다 뚜렷하게 짧은 줄인가 (문단·항목의 마지막 줄)
        private static bool IsShortParagraphEnd(List<DetectedLine> lines, DetectedLine line)
        {
            int tol = Math.Max(12, line.Area.Height);
            int span = Math.Max(300, line.Area.Height * 20);
            int colMax = line.Area.Width;
            for (int i = 0; i < lines.Count; i++)
            {
                Rectangle a = lines[i].Area;
                if (Math.Abs(a.Left - line.Area.Left) > tol) continue;
                if (Math.Abs(a.Top - line.Area.Top) > span) continue;
                if (a.Width > colMax) colMax = a.Width;
            }
            return colMax >= 300 && line.Area.Width * 100 < colMax * 85;
        }

        // 작은 글자가 제대로 안 읽혀 생긴 조각인가 ("this el", "alu", "ce a site spec")
        // 이런 조각을 번역해 덮으면 엉터리가 되므로, 차라리 영어 그대로 둔다.
        private static bool IsBrokenOcrFragment(DetectedLine line)
        {
            if (line == null || line.FromUiAutomation || line.Confidence >= 92f) return false;
            if (OcrTextFixer.VocabCount == 0) return false;
            string text = line.Text ?? "";
            MatchCollection ws = Words.Matches(text);
            if (ws.Count == 0 || ws.Count > 4) return false;
            int letters = 0;
            for (int i = 0; i < text.Length; i++) if (char.IsLetter(text[i])) letters++;
            if (letters > 16) return false;
            foreach (Match w in ws)
            {
                string t = w.Value;
                if (t.Length > 3 || t.Length == 0) continue;
                if (KnownAcronyms.Contains(t) || ProseStopWords.Contains(t)) continue;
                bool allUpper = true;
                for (int i = 0; i < t.Length; i++) if (!(t[i] >= 'A' && t[i] <= 'Z')) { allUpper = false; break; }
                if (allUpper) continue;
                // 두 글자는 흔한 영어 두 글자 낱말(of, to, in…)만 인정한다 ("el", "ce" 는 깨진 조각)
                if (t.Length <= 2)
                {
                    if (!CommonShortWords.Contains(t) && !(line.Confidence >= 72f && MoreShortWords.Contains(t))) return true;
                    continue;
                }
                // 세 글자는 어휘에 있고 흔한 낱말이어야 한다 ("alu" 는 깨진 조각). 또렷이(72 이상) 읽은 것은 사전에 있기만 하면 된다
                float sc;
                if (line.Confidence >= 72f && (OcrWords.IsKnown(t) || MoreShortWords.Contains(t))) continue;   // "npm install failed"
                if (!OcrTextFixer.TryGetScore(t, out sc) || sc < -9.5f) return true;
            }
            return false;
        }

        // 한 화면에서 번역할 덩어리(문단·이름표)의 가장 많은 수. v6.0.4 이전에는 320 이라 큰 화면의 빽빽한 표에서 아래쪽이 영어로 남았다
        private const int MaxPassages = 600;

        // inkBullets: 글자 읽기는 놓쳤지만 화면에 그려진 글머리표 자리(FindInkBullets)
        internal static List<DetectedLine> FindPassages(List<DetectedLine> detected, List<TextPatch> known,
            bool skipCodeAndKorean, Point focusPoint, List<Rectangle> inkBullets = null, List<DetectedLine> values = null)
        {
            // 글머리표 자리(•, ©, · 처럼 짧은 기호 조각): 문단 묶기에서 '새 항목 시작' 표시로 쓴다
            List<Rectangle> bulletMarks = detected
                .Where(line => !line.FromUiAutomation && line.Text != null && line.Text.Trim().Length <= 2 &&
                    !Words.IsMatch(line.Text) && line.Area.Width <= 24 && line.Area.Height <= 26)
                .Select(line => line.Area).ToList();
            if (inkBullets != null) bulletMarks.AddRange(inkBullets);
            List<DetectedLine> cells = values == null || values.Count == 0 ? detected : detected.Concat(values).ToList();

            List<DetectedLine> lines = detected.Where(line => line.Confidence >= 45 && line.Area.Height >= 6 &&
                !ShouldSkipPassage(line.Text, line.Confidence, skipCodeAndKorean) &&
                !IsBrokenOcrFragment(line) &&
                !known.Any(patch => SharesTextArea(patch.Area, line.Area)))
                .OrderBy(line => line.Area.Top).ThenBy(line => line.Area.Left).ToList();

            var consumed = new HashSet<int>();
            var result = new List<DetectedLine>();
            for (int i = 0; i < lines.Count && result.Count < MaxPassages; i++)
            {
                if (consumed.Contains(i)) continue;
                DetectedLine first = lines[i];
                var text = new StringBuilder(Whitespace.Replace(first.Text.Trim(), " "));
                Rectangle area = first.Area;
                int last = i;
                int rows = 1;

                // Keep standalone interactive UIA controls (buttons, tabs, menus) distinct while allowing
                // full multi-line prose paragraphs (up to 18 lines / 1800 chars) to merge cleanly into ONE block
                // without chopping mid-sentence or splitting every 5 lines / period.
                bool canMerge = !first.IsStandaloneControl;
                string firstTextRaw = text.ToString();
                bool firstIsListItem = ListItemStart.IsMatch(firstTextRaw);
                bool firstIsBulletItem = BulletContinuationStart.IsMatch(firstTextRaw);
                Match firstLeadWordM = UpperStartWord.Match(firstTextRaw);
                string firstLeadWord = firstLeadWordM.Success ? firstLeadWordM.Value : "";
                int minIntraGap = int.MaxValue;
                while (canMerge && rows < 18 && Words.Matches(text.ToString()).Count >= 2)
                {
                    string curStr = text.ToString();
                    bool endedSentence = EndPunctuation.IsMatch(curStr);
                    int next = NextLine(lines, first.Area, last, firstIsBulletItem || firstIsListItem);
                    if (next < 0 || consumed.Contains(next) || lines[next].IsStandaloneControl) break;
                    DetectedLine continuation = lines[next];
                    string nextText = Whitespace.Replace(continuation.Text.Trim(), " ");
                    // Never merge a new numbered/bulleted list, TOC section item, or forum metadata subtext into the previous item.
                    if ((ListItemStart.IsMatch(nextText) && !IsReference(firstTextRaw, curStr, nextText)) || MetaSubtextStart.IsMatch(nextText)) break;
                    // "1. …"·"(a) …" 의 둘째 줄은 번호 폭만큼 들어가 있다. 문장이 이어질 때만(소문자로 시작하거나, 앞 줄이 the·of 같은 말로 끝남) 붙인다
                    if (firstIsListItem && !firstIsBulletItem && continuation.Area.Left > first.Area.Left + Math.Max(10, first.Area.Height / 2) && !LowerStart.IsMatch(nextText) && !ContinuedAfter.IsMatch(curStr)) break;
                    // 다음 줄 왼쪽에 글머리표(•·© 등)가 있으면 새 항목이다
                    if (HasBulletMarkBefore(bulletMarks, continuation.Area)) break;
                    // 마침표로 끝난 줄이 같은 단에서 가장 넓은 줄보다 뚜렷하게 짧으면 문단(항목) 끝이다
                    if (endedSentence && IsShortParagraphEnd(lines, lines[last])) break;

                    // Modern web prose (Tailwind / MDN / Next.js / Vite / React) commonly uses line-height 1.5-1.75,
                    // leaving an OCR glyph-to-glyph gap of 0.55x-0.86x height between wrapped lines of the SAME paragraph.
                    // Narrow sidebar/TOC links (<210px) keep a tighter gap limit so adjacent menu items never merge.
                    int maxIntraParaGap = first.Area.Width < 210
                        ? Math.Max(5, (int)Math.Round(first.Area.Height * 0.42))
                        : Math.Max(10, (int)Math.Round(first.Area.Height * 0.86));
                    int curGap = continuation.Area.Top - lines[last].Area.Bottom;
                    if (curGap > maxIntraParaGap) break;

                    // Guard 1 (Subheading protection — e.g. Git Book "Local Version Control Systems" above a wide paragraph):
                    // Never swallow a short subheading into a much wider paragraph starting below it!
                    if (rows == 1 && !firstIsBulletItem &&
                        lines[last].Area.Width < 360 &&
                        continuation.Area.Width > lines[last].Area.Width * 135 / 100 &&
                        UpperStartWord.IsMatch(nextText) &&
                        !ContinuedAfter.IsMatch(curStr))
                        break;

                    // Guard 2 (CSS paragraph margin-bottom break protection):
                    // Once we have seen at least 1 intra-paragraph line gap, a noticeably larger gap after a sentence-ending
                    // period indicates a genuine paragraph break between two separate paragraphs -> stop merging!
                    if (rows >= 2 && endedSentence && minIntraGap < int.MaxValue &&
                        curGap > minIntraGap + Math.Max(4, first.Area.Height / 4))
                        break;

                    // Guard 3 (Separate unbulleted list / TOC items — e.g. React "You will learn" "How to..." items & Go TOC):
                    // Short/medium lines (<390px) where the next line starts with an uppercase word (especially repeating the same
                    // leading word like "How to...") and previous line didn't end mid-clause are separate list items!
                    Match nextLeadM = UpperStartWord.Match(nextText);
                    if (!firstIsBulletItem && !ContinuedAfter.IsMatch(curStr) &&
                        first.Area.Width < 390 && lines[last].Area.Width < 390 && nextLeadM.Success)
                    {
                        bool sameLeadVerb = firstLeadWord.Length >= 2 &&
                            string.Equals(firstLeadWord, nextLeadM.Value, StringComparison.Ordinal);
                        if (sameLeadVerb || curGap >= Math.Max(6, (int)Math.Round(first.Area.Height * 0.44)))
                            break;
                    }

                    bool startsLowerOrCont = LowerStart.IsMatch(nextText) || ContinuedAfter.IsMatch(curStr);
                    // 문장이 분명히 이어지면(소문자로 시작·앞 줄이 문장 중간에서 끝남) 줄 높이 차이를 넉넉히 봐준다
                    // (문단 마지막 줄은 글자 읽기가 상자를 더 높게 잡는 일이 잦다: 19px → 27px)
                    bool strongContinuation = startsLowerOrCont && !endedSentence &&
                        Math.Abs(continuation.Area.Left - first.Area.Left) <= Math.Max(10, first.Area.Height / 2) &&
                        continuation.Area.Height <= lines[last].Area.Height * 17 / 10 &&
                        continuation.Area.Height * 10 >= lines[last].Area.Height * 6;
                    bool similarHeight = strongContinuation ||
                        Math.Abs(continuation.Area.Height - lines[last].Area.Height) <= Math.Max(4, lines[last].Area.Height / 4);
                    bool bulletWrap = firstIsBulletItem &&
                        similarHeight &&
                        lines[last].Area.Width >= Math.Max(140, first.Area.Width * 65 / 100) &&
                        continuation.Area.Left >= first.Area.Left - 8 &&
                        continuation.Area.Left <= first.Area.Left + Math.Max(28, first.Area.Height * 2) &&
                        (!endedSentence || lines[last].Area.Width >= first.Area.Width * 82 / 100);
                    bool sameColumnTightGap = !firstIsListItem &&
                        first.Area.Width >= 240 &&
                        lines[last].Area.Width >= first.Area.Width * 82 / 100 &&
                        Math.Abs(continuation.Area.Left - first.Area.Left) <= Math.Max(10, first.Area.Height / 2) &&
                        similarHeight &&
                        curGap <= Math.Max(10, (int)Math.Round(first.Area.Height * 0.84));
                    bool wideParagraphWrap = !firstIsListItem &&
                        first.Area.Width >= 260 &&
                        lines[last].Area.Width >= first.Area.Width * 70 / 100 &&
                        similarHeight;

                    // If previous line ended a sentence (., !, ?, :), ONLY continue merging when it is unmistakably
                    // the same continuous full-width paragraph (NOT a short final paragraph line or blank paragraph break).
                    bool likelyWrap = endedSentence
                        ? (sameColumnTightGap || bulletWrap)
                        : (startsLowerOrCont || wideParagraphWrap || bulletWrap);
                    if (!likelyWrap ||
                        text.Length + nextText.Length > 1800 ||
                        (!strongContinuation && Math.Abs(continuation.Area.Height - lines[last].Area.Height) > Math.Max(6, lines[last].Area.Height / 3))) break;

                    // 두 줄이 표·목록의 서로 다른 행이면 문단이 아니다
                    if (!startsLowerOrCont && !endedSentence && RowsOfOneTable(cells, lines[last], continuation)) break;

                    // Prevent merged bounding boxes from ever swallowing another unconsumed line or known patch.
                    Rectangle candidateArea = Rectangle.Union(area, continuation.Area);
                    if (WouldOverlapOtherLine(candidateArea, lines, consumed, i, next, known)) break;

                    if (curGap >= 0 && curGap < minIntraGap) minIntraGap = curGap;
                    bool hyphenated = text[text.Length - 1] == '-';
                    if (!hyphenated) text.Append(' ');
                    text.Append(nextText);
                    area = candidateArea;
                    consumed.Add(next);
                    last = next;
                    rows++;
                }

                string source = CleanOcrPassagePrefix(text.ToString());
                // v6.0.4 문장으로 읽히는 여러 줄은 다시 거르지 않는다. 이어 붙이면 괄호·기호가 모여 멀쩡한 문단이 코드로 보인다(한글 오인식만 다시 본다).
                //  문장이 아니면 이어 붙인 글로도 거른다: 한 줄씩은 이름표 같은 "import os"·"import re" 가 모이면 코드인 것이 드러난다
                if (rows == 1 || !IsNaturalEnglishProse(source) ? ShouldSkipPassage(source, first.Confidence, skipCodeAndKorean)
                    : (skipCodeAndKorean && first.Confidence < 97 && LooksLikeMisreadHangul(source, first.Confidence >= 72))) continue;
                MatchCollection wordMatches = Words.Matches(source);
                int words = wordMatches.Count;
                bool singleLabel = false;
                if (words == 1 && SingleWordLabel.IsMatch(source))
                {
                    string w = wordMatches[0].Value;
                    bool looksLikeWord = HasVowel.IsMatch(w) || KnownAcronyms.Contains(w);
                    float minConf = w.Length <= 2 ? 72f : 52f;
                    singleLabel = looksLikeWord && (first.FromUiAutomation || first.Confidence >= minConf);
                }
                // "50% off", "1,234 followers", "Plan B", "C++ Tutorial": 사전에 있는 낱말 하나에 숫자·기호·한 글자가 붙은 이름표
                if (!singleLabel && words == 1 && wordMatches[0].Length >= 3 && LabelWithNumber.IsMatch(source) && (first.FromUiAutomation || first.Confidence >= 72f) &&
                    OcrWords.IsKnown(wordMatches[0].Value) && !IsIsolatedLowerStopWord(wordMatches[0].Value)) singleLabel = true;
                if (source.Length <= 1800 && (words >= 2 || singleLabel || TranslationPipeline.IsNumberRange(source)))
                    result.Add(new DetectedLine(source, area, first.Confidence, rows, first.FromUiAutomation));
            }

            // Prioritize passages closest to the user's cursor (or focus point) so visible content translates first.
            if (!focusPoint.IsEmpty && result.Count > 6)
            {
                result.Sort((a, b) => DistanceSq(a.Area, focusPoint).CompareTo(DistanceSq(b.Area, focusPoint)));
            }
            return result;
        }

        // 위·아래 두 줄이 표·목록의 서로 다른 행인가. 두 줄의 옆(왼쪽이나 오른쪽)에 나란한 칸의 글이 있고, 이 칸의 줄은 대부분 새로 시작하며(대문자·숫자),
        //  줄 대부분 옆에 그 칸의 글이 있거나 아래 줄의 첫 낱말이 위 줄 끝에 들어갈 자리가 있었을 때만 그렇게 본다.
        //  두 단으로 된 기사나 목차 옆의 문단은 넘어간 줄이 대부분 소문자로 시작하므로 걸리지 않는다
        private static bool RowsOfOneTable(List<DetectedLine> all, DetectedLine a, DetectedLine b)
        {
            List<DetectedLine> cells = all.Where(x => SameRow(x, a) && CellAt(all, b, x) != null).ToList();
            if (cells.Count == 0) return false;
            // 이 칸에서 위아래로 고르게 이어진 줄들(다른 표나 문단이 섞이지 않게)
            int h = a.Area.Height, step = (b.Area.Top - a.Area.Top) * 3 / 2;
            List<DetectedLine> column = all.Where(x => Math.Abs(x.Area.Left - a.Area.Left) <= h / 2 || Math.Abs(x.Area.Left - b.Area.Left) <= h / 2).OrderBy(x => x.Area.Top).ToList();
            int from = column.IndexOf(a), to = column.IndexOf(b);
            if (from < 0 || to < from) return false;
            while (from > 0 && column[from].Area.Top - column[from - 1].Area.Top <= step) from--;
            while (to + 1 < column.Count && column[to + 1].Area.Top - column[to].Area.Top <= step) to++;
            column = column.GetRange(from, to - from + 1);
            // 모두 대문자면 줄의 첫 글자로는 알 수 없다. 다음 줄의 첫 낱말이 들어갈 자리가 남은 줄이 드물면(제목 한 줄쯤) 문단(도면의 주기)이다
            if (!column.Any(x => x.Text.Any(char.IsLower)))
            {
                int full = column.Max(x => x.Area.Right);
                int room = 0;
                for (int k = 1; k < column.Count; k++) if (!EndPunctuation.IsMatch(column[k - 1].Text.Trim()) && FirstWordFits(column[k - 1], column[k], full)) room++;
                if (room * 3 <= column.Count - 1) return false;
            }
            foreach (DetectedLine cell in cells)
            {
                List<DetectedLine> rows = column.Where(c => CellAt(all, c, cell) != null).ToList();
                int starts = rows.Count(c =>
                {
                    DetectedLine next = CellAt(all, c, cell);
                    return !LowerStart.IsMatch(c.Text.Trim()) && (!LowerStart.IsMatch(next.Text.Trim()) || next.Area.Width * 10 < c.Area.Width * 6);
                });
                if (starts * 4 < rows.Count * 3) continue;
                if (column.Count >= 3 && rows.Count * 5 >= column.Count * 4 && rows.Count(c => CellAt(all, c, cell).Area.Width * 10 < c.Area.Width * 6) * 4 >= rows.Count * 3) return true;
                int wall = column.Max(x => x.Area.Right);   // 이 칸의 글이 놓일 수 있는 오른쪽 끝
                List<DetectedLine> beside = all.Where(x => x.Area.Left > a.Area.Right && x.Area.Top < b.Area.Bottom && x.Area.Bottom > a.Area.Top).ToList();
                if (beside.Count > 0) wall = Math.Max(wall, beside.Min(x => x.Area.Left) - h * 4);
                if (FirstWordFits(a, b, wall)) return true;
            }
            return false;
        }
        // 아래 줄의 첫 낱말이 위 줄의 끝과 wall 사이에 들어갔을까
        private static bool FirstWordFits(DetectedLine a, DetectedLine b, int wall)
        {
            string text = b.Text.Trim();
            int word = text.IndexOf(' ');
            if (word < 0) word = text.Length;
            return a.Area.Right + (long)b.Area.Width * (word + 2) / Math.Max(1, text.Length) <= wall;
        }

        // 줄 a 의 옆 칸 가운데 cell 과 왼쪽 끝이나 오른쪽 끝(가격·시각처럼 오른쪽에 맞춘 칸)이 나란한 글
        private static DetectedLine CellAt(List<DetectedLine> all, DetectedLine a, DetectedLine cell)
        {
            return all.FirstOrDefault(x => (Math.Abs(x.Area.Left - cell.Area.Left) <= 4 || Math.Abs(x.Area.Right - cell.Area.Right) <= 4) && SameRow(x, a));
        }
        private static bool SameRow(DetectedLine x, DetectedLine a)
        {
            return x.Area.Height <= a.Area.Height * 3 / 2 && Math.Abs(x.Area.Top + x.Area.Height / 2 - a.Area.Top - a.Area.Height / 2) <= a.Area.Height / 4 &&
                (x.Area.Right + a.Area.Height <= a.Area.Left || x.Area.Left >= a.Area.Right + a.Area.Height);
        }

        private static long DistanceSq(Rectangle area, Point pt)
        {
            long cx = area.Left + area.Width / 2;
            long cy = area.Top + area.Height / 2;
            long dx = cx - pt.X;
            long dy = cy - pt.Y;
            return dx * dx + dy * dy;
        }

        internal static void MatchPanel(Bitmap image, List<DetectedLine> detected, PhraseBook book, List<TextPatch> result)
        {
            List<KeyValuePair<string, string>> panels = book.PanelPhrases;
            if (panels.Count == 0) return;

            List<DetectedLine> lines = detected.Where(line => line.CompactText.Length > 0)
                .OrderBy(line => line.Area.Top).ThenBy(line => line.Area.Left).ToList();
            foreach (var phrase in panels)
            {
                int tolerance = phrase.Key.Length < 30 ? 1 : Math.Min(9, phrase.Key.Length / 10);
                for (int i = 0; i < lines.Count; i++)
                {
                    DetectedLine first = lines[i];
                    int prefixLength = Math.Min(14, Math.Min(first.CompactText.Length, phrase.Key.Length));
                    if (prefixLength < 5 || EditDistance(first.CompactText.Substring(0, prefixLength),
                        phrase.Key.Substring(0, prefixLength)) > Math.Min(3, tolerance)) continue;

                    string candidate = first.CompactText;
                    Rectangle area = first.Area;
                    int last = i;
                    for (int count = 1; count <= 12; count++)
                    {
                        if (Math.Abs(candidate.Length - phrase.Key.Length) <= tolerance &&
                            EditDistance(candidate, phrase.Key) <= tolerance)
                        {
                            if (!result.Any(patch => SharesTextArea(patch.Area, area)))
                                result.Add(new TextPatch(area, phrase.Value, OverlayWindow.EstimateBackground(image, area, false),
                                    count, false, null, default(Rectangle), first.Text));
                            break;
                        }
                        if (candidate.Length >= phrase.Key.Length + tolerance) break;
                        int following = NextLine(lines, first.Area, last);
                        if (following < 0) break;
                        last = following;
                        candidate += lines[last].CompactText;
                        area = Rectangle.Union(area, lines[last].Area);
                    }
                }
            }
        }

        private static bool WouldOverlapOtherLine(Rectangle candidateArea, List<DetectedLine> lines,
            HashSet<int> consumed, int firstIdx, int nextIdx, List<TextPatch> known)
        {
            for (int k = 0; k < lines.Count; k++)
            {
                if (k == firstIdx || k == nextIdx || consumed.Contains(k)) continue;
                Rectangle other = lines[k].Area;
                if (other.Top >= candidateArea.Bottom) break;
                if (other.Bottom <= candidateArea.Top) continue;
                Rectangle inter = Rectangle.Intersect(candidateArea, other);
                if (inter.Width > 8 && inter.Height > 6) return true;
            }
            if (known != null)
            {
                for (int k = 0; k < known.Count; k++)
                {
                    Rectangle inter = Rectangle.Intersect(candidateArea, known[k].Area);
                    if (inter.Width > 8 && inter.Height > 6) return true;
                }
            }
            return false;
        }

        // Normalizes OCR-misread bullet/icon prefixes (e.g. "*A English", ": Basic understanding...", ". Can we...")
        // before translation so neural translators never emit stray colons, periods, or icon characters.
        internal static string CleanOcrPassagePrefix(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return raw ?? "";
            string trimmed = raw.Trim();
            Match m = OcrLeadingGlyphNoise.Match(trimmed);
            if (!m.Success) return trimmed;
            string rest = trimmed.Substring(m.Length).TrimStart();
            if (rest.Length < 2) return trimmed;
            // Preserve genuine bullet semantics cleanly with "• " for multi-word list prose, strip icon junk on short labels.
            bool isBulletProse = (trimmed[0] == ':' || trimmed[0] == '.') && rest.Length >= 18 && rest.IndexOf(' ') > 0;
            return isBulletProse ? ("• " + rest) : rest;
        }

        // Supports both left-aligned paragraphs, hanging-indent bullet continuations, and centered dialogs/cards.
        internal static int NextLine(List<DetectedLine> lines, Rectangle first, int last, bool allowHangingIndent = false)
        {
            Rectangle previous = lines[last].Area;
            int firstCenter = first.Left + first.Width / 2;
            int leftTol = Math.Max(10, first.Height / 2);
            int centerTol = Math.Max(14, first.Height);
            int hangMax = Math.Max(28, first.Height * 2);
            int colLeft = Math.Min(first.Left, previous.Left);
            int colRight = Math.Max(first.Right, previous.Right);

            for (int i = last + 1; i < lines.Count; i++)
            {
                Rectangle next = lines[i].Area;
                if (next.Top > previous.Bottom + Math.Max(12, previous.Height)) break;
                if (next.Top < previous.Bottom - 5) continue;

                bool leftAligned = Math.Abs(next.Left - first.Left) <= leftTol ||
                    (allowHangingIndent && next.Left >= first.Left - 8 && next.Left <= first.Left + hangMax);
                int nextCenter = next.Left + next.Width / 2;
                bool horizOverlap = Math.Min(previous.Right, next.Right) > Math.Max(previous.Left, next.Left);
                bool centerAligned = horizOverlap && Math.Abs(nextCenter - firstCenter) <= centerTol;
                if (leftAligned || centerAligned) return i;

                // If an unrelated intervening line (such as list metadata/subtext) occupies this column
                // between 'previous' and any lower line, stop immediately so we never merge across it.
                if (Math.Min(colRight, next.Right) > Math.Max(colLeft, next.Left) + 8)
                    return -1;
            }
            return -1;
        }

        internal static int EditDistance(string first, string second)
        {
            int[] row = new int[second.Length + 1];
            for (int j = 0; j < row.Length; j++) row[j] = j;
            for (int i = 1; i <= first.Length; i++)
            {
                int diagonal = row[0];
                row[0] = i;
                for (int j = 1; j < row.Length; j++)
                {
                    int above = row[j];
                    row[j] = first[i - 1] == second[j - 1] ? diagonal : 1 + Math.Min(diagonal, Math.Min(above, row[j - 1]));
                    diagonal = above;
                }
            }
            return row[second.Length];
        }
    }
}
