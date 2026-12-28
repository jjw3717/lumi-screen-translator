using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Lumi
{
    internal sealed class CodeExplainResult
    {
        internal readonly string Summary;
        internal readonly string Provider;
        internal readonly string DetectedLanguage;
        internal readonly string SourceCode;
        internal readonly bool UsedVision;
        internal readonly long ElapsedMs;

        internal CodeExplainResult(string summary, string provider, string detectedLanguage,
            string sourceCode, bool usedVision, long elapsedMs)
        {
            Summary = summary;
            Provider = provider;
            DetectedLanguage = detectedLanguage;
            SourceCode = sourceCode;
            UsedVision = usedVision;
            ElapsedMs = elapsedMs;
        }
    }

    internal static class CodeExplainer
    {
        private static readonly Regex ClassDecl = new Regex(
            @"\b(?:class|struct|interface|enum|record)\s+([A-Za-z_][A-Za-z0-9_]*)",
            RegexOptions.Compiled);
        private static readonly Regex PythonFuncDecl = new Regex(
            @"^\s*(?:async\s+)?def\s+([A-Za-z_][A-Za-z0-9_]*)\s*\(([^)]*)\)",
            RegexOptions.Multiline | RegexOptions.Compiled);
        private static readonly Regex JsFuncDecl = new Regex(
            @"\b(?:async\s+)?function\s+([A-Za-z_$][A-Za-z0-9_$]*)\s*\(([^)]*)\)|\b(?:const|let|var)\s+([A-Za-z_$][A-Za-z0-9_$]*)\s*=\s*(?:async\s*)?\([^)]*\)\s*=>",
            RegexOptions.Compiled);
        private static readonly Regex CSharpMethodDecl = new Regex(
            @"\b(?:public|private|protected|internal|static|virtual|override|async|sealed|extern)\s+(?:[A-Za-z0-9_<>\[\],\.\?\s]+\s+)?([A-Za-z_][A-Za-z0-9_]*)\s*\(([^)\r\n]{0,120})\)\s*(?:\{|=>)",
            RegexOptions.Compiled);
        private static readonly Regex RustGoFuncDecl = new Regex(
            @"\b(?:pub\s+)?(?:async\s+)?(?:fn|func)\s+(?:\([^)]*\)\s*)?([A-Za-z_][A-Za-z0-9_]*)\s*\(([^)]*)\)",
            RegexOptions.Compiled);
        private static readonly Regex CommentLine = new Regex(
            @"(?:^|\s)(?://|#)\s*([A-Za-z][^\r\n]{4,120})",
            RegexOptions.Compiled);
        private static readonly Regex SplitCamel = new Regex(
            @"(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])",
            RegexOptions.Compiled);

        private static readonly HashSet<string> ControlFlowNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "if", "else", "for", "foreach", "while", "switch", "catch", "using", "lock", "return", "sizeof", "typeof", "nameof", "new", "main"
        };

        private static readonly Dictionary<string, string> CodeWordGlossary = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "get", "조회" }, { "fetch", "가져오기" }, { "load", "불러오기" }, { "read", "읽기" },
            { "set", "설정" }, { "save", "저장" }, { "write", "쓰기" }, { "store", "저장" },
            { "create", "생성" }, { "make", "생성" }, { "build", "구성" }, { "init", "초기화" }, { "initialize", "초기화" },
            { "update", "업데이트" }, { "refresh", "새로고침" }, { "sync", "동기화" }, { "apply", "적용" },
            { "delete", "삭제" }, { "remove", "제거" }, { "clear", "비우기" }, { "reset", "초기화" },
            { "add", "추가" }, { "append", "추가" }, { "insert", "삽입" }, { "push", "추가" },
            { "find", "찾기" }, { "search", "검색" }, { "filter", "필터링" }, { "match", "일치 검사" }, { "detect", "감지" },
            { "check", "확인" }, { "is", "여부 확인" }, { "has", "포함 여부" }, { "can", "가능 여부" }, { "validate", "검증" }, { "verify", "검증" },
            { "parse", "파싱" }, { "format", "서식 변환" }, { "convert", "변환" }, { "encode", "인코딩" }, { "decode", "디코딩" },
            { "calc", "계산" }, { "calculate", "계산" }, { "compute", "계산" }, { "count", "개수 계산" }, { "sum", "합계 계산" },
            { "render", "렌더링" }, { "draw", "그리기" }, { "paint", "그리기" }, { "show", "표시" }, { "hide", "숨기기" },
            { "open", "열기" }, { "close", "닫기" }, { "start", "시작" }, { "stop", "중지" }, { "run", "실행" }, { "execute", "실행" },
            { "handle", "처리" }, { "process", "처리" }, { "on", "이벤트 처리" }, { "send", "전송" }, { "post", "전송" }, { "request", "요청" },
            { "translate", "번역" }, { "explain", "설명" }, { "sort", "정렬" }, { "merge", "병합" }, { "split", "분할" }, { "trim", "정리" },
            { "user", "사용자" }, { "users", "사용자" }, { "data", "데이터" }, { "item", "항목" }, { "items", "항목" },
            { "file", "파일" }, { "path", "경로" }, { "config", "설정" }, { "settings", "설정" }, { "option", "옵션" }, { "options", "옵션" },
            { "total", "총합" }, { "price", "가격" }, { "amount", "금액" }, { "value", "값" }, { "result", "결과" }, { "list", "목록" },
            { "text", "텍스트" }, { "string", "문자열" }, { "line", "줄" }, { "lines", "줄" }, { "image", "이미지" }, { "window", "창" }, { "windows", "창" }, { "go", "이동" },
            { "scroll", "스크롤" }, { "click", "클릭" }, { "key", "키" }, { "mouse", "마우스" }, { "error", "오류" }, { "cache", "캐시" },
            { "token", "토큰" }, { "auth", "인증" }, { "login", "로그인" }, { "email", "이메일" }, { "password", "비밀번호" },
            { "valid", "유효성" }, { "state", "상태" }, { "status", "상태" }, { "response", "응답" }, { "json", "JSON" }, { "api", "API" }
        };

        internal static byte[] EncodePngForVision(Bitmap image)
        {
            if (image == null || image.Width < 4 || image.Height < 4) return null;
            const int MaxW = 1400;
            const int MaxH = 1000;
            Bitmap toSave = image;
            bool created = false;

            if (image.Width > MaxW || image.Height > MaxH)
            {
                double ratio = Math.Min((double)MaxW / image.Width, (double)MaxH / image.Height);
                int nw = Math.Max(1, (int)Math.Round(image.Width * ratio));
                int nh = Math.Max(1, (int)Math.Round(image.Height * ratio));
                toSave = new Bitmap(nw, nh, PixelFormat.Format32bppRgb);
                created = true;
                using (Graphics g = Graphics.FromImage(toSave))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(image, new Rectangle(0, 0, nw, nh), new Rectangle(Point.Empty, image.Size), GraphicsUnit.Pixel);
                }
            }

            try
            {
                using (var ms = new MemoryStream())
                {
                    toSave.Save(ms, ImageFormat.Png);
                    return ms.ToArray();
                }
            }
            finally
            {
                if (created) toSave.Dispose();
            }
        }

        internal static CodeExplainResult Explain(Bitmap capturedImage, string explicitCodeText, BackendConfig backend,
            Func<Bitmap, string> ocrReader, PhraseBook phrases, CancellationToken cancel)
        {
            var sw = Stopwatch.StartNew();
            string codeText = explicitCodeText ?? "";
            byte[] pngBytes = null;

            if (capturedImage != null)
            {
                if (string.IsNullOrWhiteSpace(codeText) && ocrReader != null)
                    codeText = ocrReader(capturedImage) ?? "";
                if (cancel.IsCancellationRequested) return null;

                if (backend != null && TranslationBackends.IsConfigured(backend) &&
                    (backend.Mode == TranslationBackendMode.ClaudeApi || backend.Mode == TranslationBackendMode.GeminiApi))
                {
                    pngBytes = EncodePngForVision(capturedImage);
                }
            }

            if (string.IsNullOrWhiteSpace(codeText) && (pngBytes == null || pngBytes.Length == 0))
            {
                sw.Stop();
                return new CodeExplainResult(
                    "영역 캡처 안에서 코드를 찾지 못했습니다.\r\n코드가 포함되도록 영역 박스를 이동·조절(원본 보기 키 + 드래그)해 주세요.",
                    "안내", "알 수 없음", "", false, sw.ElapsedMilliseconds);
            }

            string lang = DetectLanguage(codeText);
            string aiError = null;

            if (backend != null && TranslationBackends.IsConfigured(backend) &&
                (backend.Mode == TranslationBackendMode.ClaudeApi ||
                 backend.Mode == TranslationBackendMode.GeminiApi ||
                 backend.Mode == TranslationBackendMode.OllamaLocal))
            {
                try
                {
                    string provider;
                    bool usedVision;
                    string aiText = TranslationBackends.ExplainCode(backend, codeText, pngBytes, cancel, out provider, out usedVision);
                    if (cancel.IsCancellationRequested) return null;
                    if (!string.IsNullOrWhiteSpace(aiText))
                    {
                        sw.Stop();
                        string tag = usedVision ? provider + " (Vision)" : provider;
                        return new CodeExplainResult(aiText, tag, lang, codeText, usedVision, sw.ElapsedMilliseconds);
                    }
                }
                catch (OperationCanceledException)
                {
                    return null;
                }
                catch (Exception error)
                {
                    aiError = error.Message;
                }
            }

            string offlineSummary = BuildOfflineExplanation(codeText, phrases, aiError);
            sw.Stop();
            return new CodeExplainResult(offlineSummary, "오프라인 코드 분석", lang, codeText, false, sw.ElapsedMilliseconds);
        }

        internal static string DetectLanguage(string code)
        {
            if (string.IsNullOrWhiteSpace(code)) return "코드";
            string s = code.Trim();

            if ((s.StartsWith("{") && s.EndsWith("}")) || (s.StartsWith("[") && s.EndsWith("]")))
            {
                if (Regex.IsMatch(s, "\"[^\"]+\"\\s*:") && !s.Contains("function ") && !s.Contains("=>"))
                    return "JSON";
            }
            if (Regex.IsMatch(s, @"\b(namespace|using System|Console\.Write|internal sealed|public static void|List<|Dictionary<)\b"))
                return "C#";
            if (Regex.IsMatch(s, @"^\s*(def |class [A-Za-z_][A-Za-z0-9_]*(\([^)]*\))?:|import |from .+ import )", RegexOptions.Multiline) && !s.Contains(";"))
                return "Python";
            if (Regex.IsMatch(s, @"\b(const |let |var |function |=>|console\.log|document\.|export default|interface |async function)\b"))
                return s.Contains(": string") || s.Contains(": number") || s.Contains(": boolean") || s.Contains("interface ") ? "TypeScript" : "JavaScript";
            if (Regex.IsMatch(s, @"\b(SELECT|INSERT INTO|UPDATE |DELETE FROM|CREATE TABLE|WHERE |JOIN )\b", RegexOptions.IgnoreCase))
                return "SQL";
            if (Regex.IsMatch(s, @"#include\s*<|std::|printf\(|malloc\(|nullptr"))
                return "C / C++";
            if (Regex.IsMatch(s, @"\b(public class|System\.out\.|@Override|implements |extends )\b"))
                return "Java";
            if (Regex.IsMatch(s, @"\b(fn [a-z_]|let mut |println!|impl |match )\b"))
                return "Rust";
            if (Regex.IsMatch(s, @"\b(func [A-Za-z_]|package main|fmt\.|:=)\b"))
                return "Go";
            if (Regex.IsMatch(s, @"<(?:div|span|html|head|body|script|button|input|form|section)\b", RegexOptions.IgnoreCase))
                return "HTML";
            if (Regex.IsMatch(s, @"(?:display|color|background|margin|padding|font-size|flex-direction)\s*:"))
                return "CSS";
            if (Regex.IsMatch(s, @"\$(?:env:|PSScriptRoot|[A-Za-z_][A-Za-z0-9_]*\s*=)|\b(?:Get-ChildItem|Write-Output|curl |sudo |chmod |grep )\b"))
                return "PowerShell / Shell";

            return "일반 코드";
        }

        internal static string BuildOfflineExplanation(string code, PhraseBook phrases, string aiFallbackError = null)
        {
            if (string.IsNullOrWhiteSpace(code))
                return "[한 줄 요약]\r\n분석할 코드 텍스트가 비어 있습니다.";

            string lang = DetectLanguage(code);
            string[] rawLines = code.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            int nonEmptyLines = rawLines.Count(l => !string.IsNullOrWhiteSpace(l));

            var classes = ExtractUniqueMatches(ClassDecl, code, 1, 5);
            var functions = ExtractFunctions(code, 6);
            var capabilities = DetectCapabilities(code);
            var comments = ExtractComments(code, 3);

            var sb = new StringBuilder();
            sb.AppendLine("[한 줄 요약]");
            sb.Append(lang).Append(" 코드(약 ").Append(nonEmptyLines).Append("줄)로, ");
            if (functions.Count > 0)
            {
                string leadHint = DescribeIdentifierKorean(functions[0], phrases);
                if (!string.IsNullOrEmpty(leadHint))
                    sb.Append("'").Append(functions[0]).Append("'(").Append(leadHint).Append(")");
                else
                    sb.Append("'").Append(functions[0]).Append("' 함수");
                if (functions.Count > 1) sb.Append(" 외 ").Append(functions.Count - 1).Append("개 기능");
                sb.Append("을 중심으로 ");
            }
            else if (classes.Count > 0)
            {
                sb.Append("'").Append(classes[0]).Append("' 구조를 정의하며 ");
            }

            if (capabilities.Count > 0)
                sb.Append(string.Join(", ", capabilities.Take(3).ToArray())).Append(" 작업을 수행합니다.");
            else
                sb.Append("지정된 데이터 처리 및 로직을 수행합니다.");

            sb.AppendLine();
            sb.AppendLine();
            sb.AppendLine("[핵심 구성 및 동작]");

            if (classes.Count > 0)
                sb.Append("• 정의된 타입/클래스: ").AppendLine(string.Join(", ", classes.ToArray()));

            if (functions.Count > 0)
            {
                var funcDesc = new List<string>();
                for (int i = 0; i < functions.Count; i++)
                {
                    string fn = functions[i];
                    string hint = DescribeIdentifierKorean(fn, phrases);
                    funcDesc.Add(string.IsNullOrEmpty(hint) ? fn + "()" : fn + "() → " + hint);
                }
                sb.Append("• 주요 함수/메서드: ").AppendLine(string.Join(" / ", funcDesc.ToArray()));
            }

            if (capabilities.Count > 0)
                sb.Append("• 확인된 처리 흐름: ").AppendLine(string.Join(", ", capabilities.ToArray()));
            else
                sb.AppendLine("• 확인된 처리 흐름: 순차적인 값 할당·연산 또는 선언 구문 위주로 구성되어 있습니다.");

            if (comments.Count > 0)
            {
                sb.Append("• 코드 내 영어 주석: ");
                sb.AppendLine(string.Join(" / ", comments.ToArray()));
            }

            sb.AppendLine();
            if (!string.IsNullOrWhiteSpace(aiFallbackError))
                sb.Append("※ AI 연결 오류로 오프라인 분석으로 표시됨 (").Append(aiFallbackError).Append(")");
            else
                sb.Append("※ 환경설정에서 Claude / Gemini / Ollama를 연결하면 스크린샷 기반 상세 AI 해설이 자동 적용됩니다.");

            return sb.ToString().TrimEnd();
        }

        private static List<string> ExtractUniqueMatches(Regex regex, string input, int groupIndex, int limit)
        {
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match m in regex.Matches(input))
            {
                if (m.Groups.Count <= groupIndex) continue;
                string val = m.Groups[groupIndex].Value.Trim();
                if (val.Length >= 2 && seen.Add(val))
                {
                    result.Add(val);
                    if (result.Count >= limit) break;
                }
            }
            return result;
        }

        private static List<string> ExtractFunctions(string code, int limit)
        {
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            Action<string> add = delegate(string name)
            {
                if (string.IsNullOrWhiteSpace(name) || name.Length < 2) return;
                if (ControlFlowNames.Contains(name)) return;
                if (seen.Add(name) && result.Count < limit) result.Add(name);
            };

            foreach (Match m in PythonFuncDecl.Matches(code)) add(m.Groups[1].Value);
            foreach (Match m in JsFuncDecl.Matches(code))
            {
                if (m.Groups[1].Success) add(m.Groups[1].Value);
                if (m.Groups[3].Success) add(m.Groups[3].Value);
            }
            foreach (Match m in CSharpMethodDecl.Matches(code)) add(m.Groups[1].Value);
            foreach (Match m in RustGoFuncDecl.Matches(code)) add(m.Groups[1].Value);
            return result;
        }

        private static List<string> DetectCapabilities(string code)
        {
            var caps = new List<string>();
            if (Regex.IsMatch(code, @"\b(async|await|Task\.|Promise|then\()\b")) caps.Add("비동기 작업");
            if (Regex.IsMatch(code, @"\b(fetch|axios|HttpWebRequest|HttpClient|WebRequest|curl|https?://)\b", RegexOptions.IgnoreCase)) caps.Add("네트워크/API 통신");
            if (Regex.IsMatch(code, @"\b(File\.|StreamReader|StreamWriter|Directory\.|open\(|fs\.|readFile|writeFile)\b")) caps.Add("파일 입출력");
            if (Regex.IsMatch(code, @"\b(SELECT|INSERT|UPDATE|DELETE|SqlCommand|sqlite|prisma|mongoose)\b", RegexOptions.IgnoreCase)) caps.Add("데이터베이스 조회/변경");
            if (Regex.IsMatch(code, @"\b(JSON\.|json\.|Serialize|Deserialize|JsonConvert|JavaScriptSerializer)\b")) caps.Add("JSON 직렬화/파싱");
            if (Regex.IsMatch(code, @"\b(Regex|Match|Replace\()\b")) caps.Add("정규식/문자열 처리");
            if (Regex.IsMatch(code, @"\b(try|catch|except|finally|throw|raise)\b")) caps.Add("예외/오류 처리");
            if (Regex.IsMatch(code, @"\b(for|foreach|while|\.map\(|\.filter\(|\.forEach\()\b")) caps.Add("반복/목록 순회");
            if (Regex.IsMatch(code, @"\b(if\s*\(|if\s+.+:|switch\s*\(|elif\b)")) caps.Add("조건 분기");
            if (Regex.IsMatch(code, @"\b(onClick|addEventListener|Graphics|PaintEventArgs|Form|Button|useState|useEffect)\b")) caps.Add("UI/이벤트 제어");
            if (Regex.IsMatch(code, @"\b(import |from .+ import|using |require\(|#include)\b")) caps.Add("외부 모듈 불러오기");
            return caps;
        }

        private static List<string> ExtractComments(string code, int limit)
        {
            var comments = new List<string>();
            foreach (Match m in CommentLine.Matches(code))
            {
                string text = m.Groups[1].Value.Trim();
                if (text.Length >= 5 && !comments.Contains(text))
                {
                    comments.Add(text);
                    if (comments.Count >= limit) break;
                }
            }
            return comments;
        }

        internal static string DescribeIdentifierKorean(string identifier, PhraseBook phrases)
        {
            if (string.IsNullOrWhiteSpace(identifier)) return "";
            string spaced = SplitCamel.Replace(identifier.Replace('_', ' ').Replace('-', ' '), " ");
            string[] tokens = spaced.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0) return "";

            // Reorder leading English verb to natural Korean suffix (e.g., calculateTotal -> 총합 계산).
            string leadingVerb = null;
            int startIdx = 0;
            string firstMapped;
            if (tokens.Length >= 2 && CodeWordGlossary.TryGetValue(tokens[0], out firstMapped) &&
                IsLeadingVerb(tokens[0]))
            {
                leadingVerb = firstMapped;
                startIdx = 1;
            }

            var parts = new List<string>();
            for (int i = startIdx; i < tokens.Length; i++)
            {
                string tok = tokens[i];
                string mapped;
                if (CodeWordGlossary.TryGetValue(tok, out mapped))
                    parts.Add(mapped);
                else if (phrases != null && phrases.TryTranslateLabel(tok, out mapped))
                    parts.Add(mapped);
            }
            if (leadingVerb != null) parts.Add(leadingVerb);
            if (parts.Count == 0 && tokens.Length == 1)
            {
                string single;
                if (CodeWordGlossary.TryGetValue(tokens[0], out single)) parts.Add(single);
                else if (phrases != null && phrases.TryTranslateLabel(tokens[0], out single)) parts.Add(single);
            }
            return string.Join(" ", parts.ToArray());
        }

        private static bool IsLeadingVerb(string token)
        {
            string lower = token.ToLowerInvariant();
            return lower == "get" || lower == "fetch" || lower == "load" || lower == "read" ||
                lower == "set" || lower == "save" || lower == "write" || lower == "create" ||
                lower == "make" || lower == "build" || lower == "init" || lower == "update" ||
                lower == "refresh" || lower == "delete" || lower == "remove" || lower == "clear" ||
                lower == "add" || lower == "find" || lower == "search" || lower == "filter" ||
                lower == "detect" || lower == "check" || lower == "is" || lower == "has" ||
                lower == "validate" || lower == "verify" || lower == "parse" || lower == "format" ||
                lower == "convert" || lower == "calc" || lower == "calculate" || lower == "compute" ||
                lower == "render" || lower == "draw" || lower == "show" || lower == "hide" ||
                lower == "open" || lower == "close" || lower == "start" || lower == "stop" ||
                lower == "run" || lower == "handle" || lower == "process" || lower == "on" ||
                lower == "send" || lower == "translate" || lower == "explain" || lower == "go";
        }
    }

    internal enum ExplainDockPreference
    {
        Auto = 0,
        Right = 1,
        Left = 2,
        Bottom = 3,
        Top = 4
    }

    internal enum ExplainDockSide
    {
        Right = 0,
        Left = 1,
        Bottom = 2,
        Top = 3,
        Inside = 4
    }

    internal sealed class OverlayPlacement
    {
        internal readonly Rectangle Bounds;
        internal readonly ExplainDockSide Side;

        internal OverlayPlacement(Rectangle bounds, ExplainDockSide side)
        {
            Bounds = bounds;
            Side = side;
        }
    }

    // Click-through translucent floating overlay that renders concise Korean code explanations
    // automatically placed on the Left, Right, Top, or Bottom of the active Region Capture box.
    internal sealed class CodeExplainOverlayWindow : Form
    {
        private static readonly Color CardBg = Color.FromArgb(20, 28, 34);
        private static readonly Color HeaderBg = Color.FromArgb(16, 62, 50);
        private static readonly Color OuterBorder = Color.FromArgb(14, 72, 58);
        private static readonly Color AccentBorder = Color.FromArgb(74, 222, 128);
        private static readonly Color SectionColor = Color.FromArgb(124, 238, 180);
        private static readonly Color BodyColor = Color.FromArgb(238, 244, 248);
        private static readonly Color MetaColor = Color.FromArgb(174, 214, 198);

        private int headerHeight = 28;
        private int padX = 12;
        private int padY = 10;
        private float activeUiScale = 1.0f;

        private Font headerTitleFont = new Font("Malgun Gothic", 12f, FontStyle.Bold, GraphicsUnit.Pixel);
        private Font headerMetaFont = new Font("Malgun Gothic", 11f, FontStyle.Regular, GraphicsUnit.Pixel);
        private Font sectionFont = new Font("Malgun Gothic", 12.5f, FontStyle.Bold, GraphicsUnit.Pixel);
        private Font bodyFont = new Font("Malgun Gothic", 12.5f, FontStyle.Regular, GraphicsUnit.Pixel);
        private readonly SolidBrush headBrush = new SolidBrush(HeaderBg);
        private readonly Pen outerPen = new Pen(OuterBorder, 1f);
        private readonly Pen innerPen = new Pen(AccentBorder, 1f);

        private Rectangle currentRegion;
        private Rectangle lastOverlayBounds;
        private ExplainDockPreference currentPreference = ExplainDockPreference.Auto;
        private ExplainDockSide activeSide = ExplainDockSide.Right;
        private string headerMeta = "";
        private string bodyText = "";
        private string[] bodyLines = new string[0];
        private int opacityPercent = 100;
        private bool excludedFromCapture;
        private bool peekHidden;
        private bool hasContent;

        internal CodeExplainOverlayWindow()
        {
            Text = "루미 코드 설명 오버레이";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            BackColor = CardBg;
            DoubleBuffered = true;
        }

        internal bool ExcludedFromCapture { get { return excludedFromCapture; } }
        internal bool HasContent { get { return hasContent; } }
        internal ExplainDockSide ActiveSide { get { return activeSide; } }
        internal Rectangle LastBounds { get { return lastOverlayBounds; } }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams parameters = base.CreateParams;
                parameters.ExStyle |= 0x00080000 | 0x00000020 | 0x08000000 | 0x00000080;
                return parameters;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            ApplyOpacity();
            Native.SetClickThrough(Handle, true);
            excludedFromCapture = Native.SetWindowDisplayAffinity(Handle, Native.WDA_EXCLUDEFROMCAPTURE);
        }

        internal void SetOpacityPercent(int percent)
        {
            int clamped = percent < 20 ? 20 : (percent > 100 ? 100 : percent);
            opacityPercent = clamped;
            if (IsHandleCreated) ApplyOpacity();
        }

        private void ApplyOpacity()
        {
            double target = Math.Max(0.35, Math.Min(0.95, (opacityPercent / 100.0) * 0.94));
            if (Math.Abs(Opacity - target) > 0.004)
            {
                Opacity = target;
                if (IsHandleCreated)
                    excludedFromCapture = Native.SetWindowDisplayAffinity(Handle, Native.WDA_EXCLUDEFROMCAPTURE);
            }
        }

        internal void SetPeekHidden(bool hidden)
        {
            if (peekHidden == hidden) return;
            peekHidden = hidden;
            if (peekHidden)
            {
                if (Visible) Hide();
            }
            else if (hasContent && !lastOverlayBounds.IsEmpty)
            {
                Bounds = lastOverlayBounds;
                if (!Visible) Show();
                Invalidate();
            }
        }

        internal void ClearAndHide()
        {
            hasContent = false;
            bodyText = "";
            bodyLines = new string[0];
            headerMeta = "";
            currentRegion = Rectangle.Empty;
            lastOverlayBounds = Rectangle.Empty;
            peekHidden = false;
            if (Visible) Hide();
        }

        internal void Present(Rectangle region, string meta, string text, ExplainDockPreference preference, int opacity)
        {
            if (region.IsEmpty || string.IsNullOrWhiteSpace(text))
            {
                ClearAndHide();
                return;
            }
            SetOpacityPercent(opacity);
            currentRegion = region;
            currentPreference = preference;
            headerMeta = meta ?? "";
            bodyText = text.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
            bodyLines = bodyText.Split('\n');
            hasContent = true;

            LayoutAndShow();
        }

        internal void Reposition(Rectangle region, ExplainDockPreference preference)
        {
            if (!hasContent || region.IsEmpty) return;
            currentRegion = region;
            currentPreference = preference;
            LayoutAndShow();
        }

        private void EnsureScaleForRegion(Rectangle region)
        {
            float s = Native.GetUiScaleForRect(region);
            if (Math.Abs(s - activeUiScale) < 0.05f) return;
            activeUiScale = s;
            headerHeight = (int)Math.Round(28 * s);
            padX = (int)Math.Round(12 * s);
            padY = (int)Math.Round(10 * s);
            headerTitleFont.Dispose();
            headerMetaFont.Dispose();
            sectionFont.Dispose();
            bodyFont.Dispose();
            headerTitleFont = new Font("Malgun Gothic", 12f * s, FontStyle.Bold, GraphicsUnit.Pixel);
            headerMetaFont = new Font("Malgun Gothic", 11f * s, FontStyle.Regular, GraphicsUnit.Pixel);
            sectionFont = new Font("Malgun Gothic", 12.5f * s, FontStyle.Bold, GraphicsUnit.Pixel);
            bodyFont = new Font("Malgun Gothic", 12.5f * s, FontStyle.Regular, GraphicsUnit.Pixel);
        }

        private void LayoutAndShow()
        {
            EnsureScaleForRegion(currentRegion);
            Rectangle workArea = Screen.FromRectangle(currentRegion).WorkingArea;
            if (workArea.Width < 100 || workArea.Height < 100)
                workArea = Screen.PrimaryScreen.WorkingArea;

            OverlayPlacement placement = ComputePlacement(currentRegion, workArea, currentPreference, MeasureRequiredHeight, activeUiScale);
            activeSide = placement.Side;
            lastOverlayBounds = placement.Bounds;

            if (peekHidden)
            {
                if (Visible) Hide();
                return;
            }
            if (Bounds != placement.Bounds) Bounds = placement.Bounds;
            if (!Visible) Show();
            Invalidate();
        }

        private int MeasureRequiredHeight(int cardWidth)
        {
            int contentW = Math.Max(80, cardWidth - padX * 2);
            int totalH = headerHeight + padY * 2 + (int)Math.Round(4 * activeUiScale);
            var flags = TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
            for (int i = 0; i < bodyLines.Length; i++)
            {
                string line = bodyLines[i].TrimEnd();
                if (line.Length == 0)
                {
                    totalH += (int)Math.Round(6 * activeUiScale);
                    continue;
                }
                bool isSection = IsSectionLine(line);
                Font f = isSection ? sectionFont : bodyFont;
                Size sz = TextRenderer.MeasureText(line, f, new Size(contentW, 2400), flags);
                totalH += sz.Height + (int)Math.Round((isSection ? 3 : 2) * activeUiScale);
            }
            return totalH;
        }

        internal static OverlayPlacement ComputePlacement(Rectangle region, Rectangle workArea,
            ExplainDockPreference preference, Func<int, int> measureHeightForWidth, float uiScale = 1.0f)
        {
            int Gap = (int)Math.Round(10 * uiScale);
            int Edge = (int)Math.Round(8 * uiScale);
            int MinSideW = (int)Math.Round(260 * uiScale);
            int MaxSideW = (int)Math.Round(420 * uiScale);
            int MinHorizH = (int)Math.Round(92 * uiScale);
            int MaxHorizW = (int)Math.Round(660 * uiScale);

            int availR = workArea.Right - region.Right - Gap - Edge;
            int availL = region.Left - workArea.Left - Gap - Edge;
            int availB = workArea.Bottom - region.Bottom - Gap - Edge;
            int availT = region.Top - workArea.Top - Gap - Edge;

            Func<ExplainDockSide, OverlayPlacement> trySide = delegate(ExplainDockSide side)
            {
                if (side == ExplainDockSide.Right)
                {
                    if (availR < MinSideW) return null;
                    int w = Clamp(availR, MinSideW, MaxSideW);
                    int maxH = Math.Max(80, workArea.Height - Edge * 2);
                    int h = Clamp(measureHeightForWidth(w), 76, maxH);
                    int x = region.Right + Gap;
                    int y = Clamp(region.Top, workArea.Top + Edge, Math.Max(workArea.Top + Edge, workArea.Bottom - Edge - h));
                    return new OverlayPlacement(new Rectangle(x, y, w, h), ExplainDockSide.Right);
                }
                if (side == ExplainDockSide.Left)
                {
                    if (availL < MinSideW) return null;
                    int w = Clamp(availL, MinSideW, MaxSideW);
                    int maxH = Math.Max(80, workArea.Height - Edge * 2);
                    int h = Clamp(measureHeightForWidth(w), 76, maxH);
                    int x = region.Left - Gap - w;
                    int y = Clamp(region.Top, workArea.Top + Edge, Math.Max(workArea.Top + Edge, workArea.Bottom - Edge - h));
                    return new OverlayPlacement(new Rectangle(x, y, w, h), ExplainDockSide.Left);
                }
                if (side == ExplainDockSide.Bottom)
                {
                    if (availB < MinHorizH) return null;
                    int maxW = Math.Max(260, Math.Min(MaxHorizW, workArea.Width - Edge * 2));
                    int w = Clamp(Math.Max(region.Width, 340), 260, maxW);
                    int h = Clamp(measureHeightForWidth(w), 76, availB);
                    int x = Clamp(region.Left, workArea.Left + Edge, Math.Max(workArea.Left + Edge, workArea.Right - Edge - w));
                    int y = region.Bottom + Gap;
                    return new OverlayPlacement(new Rectangle(x, y, w, h), ExplainDockSide.Bottom);
                }
                if (side == ExplainDockSide.Top)
                {
                    if (availT < MinHorizH) return null;
                    int maxW = Math.Max(260, Math.Min(MaxHorizW, workArea.Width - Edge * 2));
                    int w = Clamp(Math.Max(region.Width, 340), 260, maxW);
                    int h = Clamp(measureHeightForWidth(w), 76, availT);
                    int x = Clamp(region.Left, workArea.Left + Edge, Math.Max(workArea.Left + Edge, workArea.Right - Edge - w));
                    int y = region.Top - Gap - h;
                    return new OverlayPlacement(new Rectangle(x, y, w, h), ExplainDockSide.Top);
                }
                return null;
            };

            // 1) Honor explicit user dock preference first when that side has room.
            if (preference != ExplainDockPreference.Auto)
            {
                ExplainDockSide prefSide = preference == ExplainDockPreference.Right ? ExplainDockSide.Right
                    : preference == ExplainDockPreference.Left ? ExplainDockSide.Left
                    : preference == ExplainDockPreference.Bottom ? ExplainDockSide.Bottom
                    : ExplainDockSide.Top;
                OverlayPlacement forced = trySide(prefSide);
                if (forced != null) return forced;
            }

            // 2) Auto mode: choose naturally between Left/Right and Top/Bottom depending on region shape & screen space.
            bool preferVerticalForWide = region.Width > region.Height * 3 &&
                availR < 340 && availL < 340 && Math.Max(availB, availT) >= 160;

            if (!preferVerticalForWide)
            {
                if (availR >= MinSideW && (availR >= 340 || availR >= availL))
                    return trySide(ExplainDockSide.Right);
                if (availL >= MinSideW)
                    return trySide(ExplainDockSide.Left);
            }

            if (availB >= MinHorizH || availT >= MinHorizH)
            {
                if (availB >= MinHorizH)
                {
                    OverlayPlacement bottomTry = trySide(ExplainDockSide.Bottom);
                    int needed = measureHeightForWidth(bottomTry.Bounds.Width);
                    if (availB >= needed || availB >= availT) return bottomTry;
                }
                if (availT >= MinHorizH) return trySide(ExplainDockSide.Top);
                if (availB >= MinHorizH) return trySide(ExplainDockSide.Bottom);
            }

            if (availR >= MinSideW) return trySide(ExplainDockSide.Right);
            if (availL >= MinSideW) return trySide(ExplainDockSide.Left);

            // 3) Full-screen fallback: tuck unobtrusively inside the bottom-right corner so it never clips off-screen.
            int fbW = Clamp(380, 240, Math.Max(240, workArea.Width - 24));
            int fbMaxH = Math.Max(80, workArea.Height / 2);
            int fbH = Clamp(measureHeightForWidth(fbW), 76, fbMaxH);
            int fbX = Math.Max(workArea.Left + Edge, workArea.Right - Edge - fbW);
            int fbY = Math.Max(workArea.Top + Edge, workArea.Bottom - Edge - fbH);
            return new OverlayPlacement(new Rectangle(fbX, fbY, fbW, fbH), ExplainDockSide.Inside);
        }

        internal static string FormatSideLabel(ExplainDockSide side)
        {
            switch (side)
            {
                case ExplainDockSide.Left: return "좌측";
                case ExplainDockSide.Bottom: return "아래";
                case ExplainDockSide.Top: return "위";
                case ExplainDockSide.Inside: return "내부";
                default: return "우측";
            }
        }

        internal static string FormatPreferenceLabel(ExplainDockPreference pref)
        {
            switch (pref)
            {
                case ExplainDockPreference.Right: return "우측";
                case ExplainDockPreference.Left: return "좌측";
                case ExplainDockPreference.Bottom: return "아래";
                case ExplainDockPreference.Top: return "위";
                default: return "자동";
            }
        }

        private static bool IsSectionLine(string line)
        {
            return line.StartsWith("[") && line.EndsWith("]") && line.Length <= 24;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            int w = ClientSize.Width;
            int h = ClientSize.Height;
            if (w < 8 || h < 8) return;

            // Header bar
            g.FillRectangle(headBrush, 1, 1, w - 2, headerHeight);

            string sideTag = FormatSideLabel(activeSide);
            Size sideSz = TextRenderer.MeasureText(g, sideTag, headerMetaFont);
            int rightTagW = sideSz.Width + (int)Math.Round(12 * activeUiScale);
            var sideRect = new Rectangle(w - rightTagW - 6, 1, rightTagW, headerHeight);
            TextRenderer.DrawText(g, sideTag, headerMetaFont, sideRect, SectionColor,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

            string titleStr = string.IsNullOrEmpty(headerMeta) ? "코드 한글 설명" : "코드 설명 · " + headerMeta;
            var titleRect = new Rectangle(padX, 1, Math.Max(40, w - padX - rightTagW - 10), headerHeight);
            TextRenderer.DrawText(g, titleStr, headerTitleFont, titleRect, Color.White,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);

            // Body lines
            int y = headerHeight + padY;
            int contentW = Math.Max(40, w - padX * 2);
            int maxY = h - padY;
            var flags = TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis;

            for (int i = 0; i < bodyLines.Length && y < maxY; i++)
            {
                string line = bodyLines[i].TrimEnd();
                if (line.Length == 0)
                {
                    y += (int)Math.Round(6 * activeUiScale);
                    continue;
                }
                bool isSection = IsSectionLine(line);
                Font f = isSection ? sectionFont : bodyFont;
                Color fg = isSection ? SectionColor : BodyColor;
                Size sz = TextRenderer.MeasureText(g, line, f, new Size(contentW, Math.Max(16, maxY - y)), flags);
                int drawH = Math.Min(sz.Height, Math.Max(14, maxY - y));
                var lineRect = new Rectangle(padX, y, contentW, drawH);
                TextRenderer.DrawText(g, line, f, lineRect, fg, flags);
                y += drawH + (int)Math.Round((isSection ? 3 : 2) * activeUiScale);
            }

            // Dual-contrast mint border matching Region Capture style
            g.DrawRectangle(outerPen, 0, 0, w - 1, h - 1);
            if (w > 4 && h > 4) g.DrawRectangle(innerPen, 1, 1, w - 3, h - 3);
        }

        private static int Clamp(int value, int min, int max)
        {
            return value < min ? min : (value > max ? max : value);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                headBrush.Dispose();
                outerPen.Dispose();
                innerPen.Dispose();
                headerTitleFont.Dispose();
                headerMetaFont.Dispose();
                sectionFont.Dispose();
                bodyFont.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    // Compact non-activating action chip anchored cleanly outside the active Region Capture box,
    // giving instant 1-click toggle for Code Explain overlay and Left/Right/Top/Bottom position switching.
    internal sealed class RegionToolbarWindow : Form
    {
        private const int WM_MOUSEACTIVATE = 0x0021;
        private const int MA_NOACTIVATE = 3;
        private const int BaseChipHeight = 26;
        private float activeUiScale = 1.0f;

        private readonly Button explainBtn;
        private readonly Button dockBtn;
        // v5.3.33 [✥ 이동] 단추: 누르면 영역을 끌어 옮기기·크기 바꾸기, 다시 누르거나 Enter 로 끝(Esc 는 취소)
        private readonly Button moveBtn;
        private bool moveActive;
        private Rectangle lastBounds;
        private bool excludedFromCapture;
        private bool activeVisible;
        private bool peekHidden;

        internal RegionToolbarWindow(Action toggleExplain, Action cycleDock, Action toggleMove = null)
        {
            Text = "루미 영역 도구";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            BackColor = Color.FromArgb(20, 30, 36);
            DoubleBuffered = true;

            explainBtn = new Button
            {
                Text = "코드 설명",
                FlatStyle = FlatStyle.Flat,
                UseVisualStyleBackColor = false,
                Cursor = Cursors.Hand,
                Font = new Font("Malgun Gothic", 11.5f, FontStyle.Bold, GraphicsUnit.Pixel),
                BackColor = Color.FromArgb(22, 34, 42),
                ForeColor = Color.FromArgb(124, 238, 180),
                Bounds = new Rectangle(1, 1, 86, BaseChipHeight - 2),
                TabStop = false
            };
            explainBtn.FlatAppearance.BorderSize = 1;
            explainBtn.FlatAppearance.BorderColor = Color.FromArgb(74, 222, 128);
            explainBtn.Click += delegate { if (toggleExplain != null) toggleExplain(); };

            dockBtn = new Button
            {
                Text = "위치: 자동",
                FlatStyle = FlatStyle.Flat,
                UseVisualStyleBackColor = false,
                Cursor = Cursors.Hand,
                Font = new Font("Malgun Gothic", 11f, FontStyle.Regular, GraphicsUnit.Pixel),
                BackColor = Color.FromArgb(28, 40, 48),
                ForeColor = Color.White,
                Bounds = new Rectangle(89, 1, 76, BaseChipHeight - 2),
                Visible = false,
                TabStop = false
            };
            dockBtn.FlatAppearance.BorderSize = 1;
            dockBtn.FlatAppearance.BorderColor = Color.FromArgb(60, 110, 96);
            dockBtn.Click += delegate { if (cycleDock != null) cycleDock(); };

            moveBtn = new Button
            {
                Text = "",
                FlatStyle = FlatStyle.Flat,
                UseVisualStyleBackColor = false,
                Cursor = Cursors.Hand,
                Font = new Font("Malgun Gothic", 11f, FontStyle.Bold, GraphicsUnit.Pixel),
                BackColor = Color.FromArgb(28, 40, 48),
                ForeColor = Color.White,
                Bounds = new Rectangle(89, 1, 64, BaseChipHeight - 2),
                TabStop = false
            };
            moveBtn.FlatAppearance.BorderSize = 1;
            moveBtn.FlatAppearance.BorderColor = Color.FromArgb(96, 165, 250);
            moveBtn.Cursor = Cursors.SizeAll;
            // 끌고 난 뒤 손을 떼면 단추 '클릭'도 함께 생기므로, 끌었으면 그 클릭은 버린다(옮기기 모드가 다시 켜지지 않게).
            moveBtn.Click += delegate
            {
                if (suppressMoveClick) { suppressMoveClick = false; return; }
                if (toggleMove != null) toggleMove();
            };
            moveBtn.Paint += PaintMoveButton;
            // v5.3.42 [이동] 단추를 누른 채로 끌면 바로 영역이 따라 움직이고, 손을 떼면 그 자리로 확정한다.
            moveBtn.MouseDown += delegate(object sender, MouseEventArgs e) { if (e.Button == MouseButtons.Left) MoveButtonPress(Cursor.Position); };
            moveBtn.MouseMove += delegate(object sender, MouseEventArgs e) { if ((e.Button & MouseButtons.Left) != 0) MoveButtonDrag(Cursor.Position); };
            moveBtn.MouseUp += delegate(object sender, MouseEventArgs e) { if (e.Button == MouseButtons.Left) MoveButtonRelease(); };
            moveBtn.MouseCaptureChanged += delegate { if (!moveBtn.Capture) MoveButtonRelease(); };

            Controls.Add(explainBtn);
            Controls.Add(dockBtn);
            Controls.Add(moveBtn);
        }

        // ── v5.3.42 [이동] 단추 누른 채 끌기 ──
        //  누른 뒤 커서가 4px(화면 배율 반영) 넘게 움직이면 끌기를 시작(MoveDragStarted),
        //  움직일 때마다 누른 곳에서 얼마나 움직였는지 알리고(MoveDragged), 손을 떼면 끝(MoveDragEnded).
        //  4px 안에서 떼면 예전처럼 '클릭'(옮기기 모드 켜고 끄기)으로 동작한다.
        internal event Action MoveDragStarted;
        internal event Action<Size> MoveDragged;
        internal event Action MoveDragEnded;
        private bool movePressed;
        private bool moveDragging;
        private bool suppressMoveClick;
        private Point movePressAt;
        internal bool MoveDragging { get { return moveDragging; } }

        internal void MoveButtonPress(Point screen)
        {
            movePressed = true;
            moveDragging = false;
            suppressMoveClick = false;
            movePressAt = screen;
        }

        internal void MoveButtonDrag(Point screen)
        {
            if (!movePressed) return;
            int dx = screen.X - movePressAt.X, dy = screen.Y - movePressAt.Y;
            if (!moveDragging)
            {
                int slop = (int)Math.Round(4 * activeUiScale);
                if (Math.Abs(dx) <= slop && Math.Abs(dy) <= slop) return;
                moveDragging = true;
                suppressMoveClick = true;
                Action started = MoveDragStarted;
                if (started != null) started();
            }
            Action<Size> moved = MoveDragged;
            if (moved != null) moved(new Size(dx, dy));
        }

        internal void MoveButtonRelease()
        {
            if (!movePressed) return;
            movePressed = false;
            if (!moveDragging) return;
            moveDragging = false;
            Action ended = MoveDragEnded;
            if (ended != null) ended();
        }

        // 시험용: 끈 뒤 생기는 클릭을 버리는가
        internal bool MoveClickSuppressed { get { return suppressMoveClick; } }

        internal bool MoveActive { get { return moveActive; } }
        internal string MoveButtonLabel { get { return MoveLabel(moveActive); } }
        internal Rectangle MoveButtonBounds { get { return moveBtn.Bounds; } }
        internal Rectangle DockButtonBounds { get { return dockShown ? dockBtn.Bounds : Rectangle.Empty; } }
        private bool dockShown;
        internal Rectangle ExplainButtonBounds { get { return explainBtn.Bounds; } }

        private static string MoveLabel(bool active) { return active ? "이동 끝" : "이동"; }

        // 옮기기 모드가 켜지면 단추를 파란색 '이동 끝'으로 바꾼다.
        internal void SetMoveActive(bool active)
        {
            if (moveActive == active) return;
            moveActive = active;
            moveBtn.BackColor = active ? Color.FromArgb(37, 99, 235) : Color.FromArgb(28, 40, 48);
            moveBtn.Invalidate();
        }

        // 십자 화살표(✥)를 글꼴에 기대지 않고 직접 그린다(글꼴에 기호가 없는 PC 대비).
        private void PaintMoveButton(object sender, PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            Rectangle r = moveBtn.ClientRectangle;
            float h = r.Height;
            float icon = Math.Max(10f, h * 0.56f);
            float cx = 6f * activeUiScale + icon / 2f;
            float cy = h / 2f;
            float half = icon / 2f;
            float head = icon * 0.22f;
            using (var pen = new Pen(moveBtn.ForeColor, Math.Max(1.4f, 1.6f * activeUiScale)))
            using (var brush = new SolidBrush(moveBtn.ForeColor))
            {
                g.DrawLine(pen, cx - half + head * 0.6f, cy, cx + half - head * 0.6f, cy);
                g.DrawLine(pen, cx, cy - half + head * 0.6f, cx, cy + half - head * 0.6f);
                g.FillPolygon(brush, new[] { new PointF(cx, cy - half), new PointF(cx - head, cy - half + head), new PointF(cx + head, cy - half + head) });
                g.FillPolygon(brush, new[] { new PointF(cx, cy + half), new PointF(cx - head, cy + half - head), new PointF(cx + head, cy + half - head) });
                g.FillPolygon(brush, new[] { new PointF(cx - half, cy), new PointF(cx - half + head, cy - head), new PointF(cx - half + head, cy + head) });
                g.FillPolygon(brush, new[] { new PointF(cx + half, cy), new PointF(cx + half - head, cy - head), new PointF(cx + half - head, cy + head) });
            }
            var textRect = new Rectangle((int)(cx + half + 4f * activeUiScale), 0, r.Width - (int)(cx + half + 4f * activeUiScale), r.Height);
            TextRenderer.DrawText(g, MoveLabel(moveActive), moveBtn.Font, textRect, moveBtn.ForeColor,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
        }

        internal bool ExcludedFromCapture { get { return excludedFromCapture; } }
        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams parameters = base.CreateParams;
                parameters.ExStyle |= 0x08000000 | 0x00000080;
                return parameters;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            excludedFromCapture = Native.SetWindowDisplayAffinity(Handle, Native.WDA_EXCLUDEFROMCAPTURE);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_MOUSEACTIVATE)
            {
                m.Result = new IntPtr(MA_NOACTIVATE);
                return;
            }
            base.WndProc(ref m);
        }

        internal void UpdateForRegion(Rectangle region, bool explainActive, ExplainDockPreference pref, ExplainDockSide? activeExplainSide)
        {
            if (region.IsEmpty)
            {
                ClearAndHide();
                return;
            }

            float s = Native.GetUiScaleForRect(region);
            int chipH = (int)Math.Round(BaseChipHeight * s);
            if (Math.Abs(s - activeUiScale) >= 0.05f)
            {
                activeUiScale = s;
                explainBtn.Font = new Font("Malgun Gothic", 11.5f * s, FontStyle.Bold, GraphicsUnit.Pixel);
                dockBtn.Font = new Font("Malgun Gothic", 11f * s, FontStyle.Regular, GraphicsUnit.Pixel);
                moveBtn.Font = new Font("Malgun Gothic", 11f * s, FontStyle.Bold, GraphicsUnit.Pixel);
            }
            explainBtn.Height = chipH - 2;
            dockBtn.Height = chipH - 2;
            moveBtn.Height = chipH - 2;
            moveBtn.Width = (int)Math.Round(70 * s);
            dockBtn.Width = (int)Math.Round(78 * s);

            if (explainActive)
            {
                explainBtn.Text = "코드 설명 끄기";
                explainBtn.BackColor = Color.FromArgb(17, 94, 74);
                explainBtn.ForeColor = Color.White;
                explainBtn.Width = (int)Math.Round(100 * s);
                dockBtn.Text = "위치: " + CodeExplainOverlayWindow.FormatPreferenceLabel(pref);
                dockBtn.Left = explainBtn.Right + 2;
                dockBtn.Visible = true;
                dockShown = true;
            }
            else
            {
                explainBtn.Text = "코드 설명";
                explainBtn.BackColor = Color.FromArgb(22, 34, 42);
                explainBtn.ForeColor = Color.FromArgb(124, 238, 180);
                explainBtn.Width = (int)Math.Round(86 * s);
                dockBtn.Visible = false;
                dockShown = false;
            }

            // [이동] 단추는 항상 맨 오른쪽(코드 설명 위치 단추가 있으면 그 오른쪽)에 둔다.
            // 창이 아직 안 보일 때 dockBtn.Visible 은 늘 false 로 읽히므로, 켜짐 여부(explainActive)로 자리를 정한다.
            moveBtn.Left = (explainActive ? dockBtn.Right : explainBtn.Right) + 2;
            int totalW = moveBtn.Right + 1;
            Rectangle work = Screen.FromRectangle(region).WorkingArea;
            if (work.Width < 100 || work.Height < 100) work = Screen.PrimaryScreen.WorkingArea;

            // Place cleanly above the region unless the top edge is tight or the explanation overlay sits on Top.
            bool explainOnTop = explainActive && activeExplainSide.HasValue && activeExplainSide.Value == ExplainDockSide.Top;
            int gap = (int)Math.Round(4 * s);
            bool fitsAbove = !explainOnTop && (region.Top - chipH - gap >= work.Top + 2);
            bool fitsBelow = region.Bottom + gap + chipH <= work.Bottom - 2;

            int y = fitsAbove
                ? region.Top - chipH - gap
                : (fitsBelow ? region.Bottom + gap : Math.Max(work.Top + 2, region.Top + gap));
            int x = region.Right - totalW;
            if (x < work.Left + 4) x = work.Left + 4;
            if (x + totalW > work.Right - 4) x = Math.Max(work.Left + 4, work.Right - 4 - totalW);

            lastBounds = new Rectangle(x, y, totalW, chipH);
            activeVisible = true;

            if (peekHidden)
            {
                if (Visible) Hide();
                return;
            }
            Bounds = lastBounds;
            if (!Visible) Show();
        }

        internal void SetPeekHidden(bool hidden)
        {
            if (peekHidden == hidden) return;
            peekHidden = hidden;
            if (peekHidden)
            {
                if (Visible) Hide();
            }
            else if (activeVisible && !lastBounds.IsEmpty)
            {
                Bounds = lastBounds;
                if (!Visible) Show();
            }
        }

        internal void ClearAndHide()
        {
            activeVisible = false;
            peekHidden = false;
            lastBounds = Rectangle.Empty;
            if (Visible) Hide();
        }
    }
}
