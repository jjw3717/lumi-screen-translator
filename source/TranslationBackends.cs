using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace Lumi
{
    internal enum TranslationBackendMode
    {
        OfflineBergamot = 0,
        OllamaLocal = 1,
        GeminiApi = 2,
        DeepLApi = 3,
        ClaudeApi = 4,
        ArgosLocal = 5
    }

    internal sealed class BackendConfig
    {
        internal TranslationBackendMode Mode = TranslationBackendMode.OfflineBergamot;
        internal bool BergamotHighQuality = false;
        internal string OllamaEndpoint = "http://127.0.0.1:11434";
        internal string OllamaModel = "qwen2.5:7b";
        internal string GeminiApiKey = "";
        internal string GeminiModel = "gemini-3.5-flash-lite";
        internal string DeepLApiKey = "";
        internal string ClaudeApiKey = "";
        internal string ClaudeModel = "claude-haiku-5-5";
        internal string ClaudeEffort = "low";

        internal string CacheNamespace
        {
            get
            {
                switch (Mode)
                {
                    case TranslationBackendMode.OllamaLocal: return "ollama:" + (OllamaModel ?? "");
                    case TranslationBackendMode.GeminiApi: return "gemini:" + (GeminiModel ?? "");
                    case TranslationBackendMode.DeepLApi: return "deepl";
                    case TranslationBackendMode.ClaudeApi: return "claude:" + (ClaudeModel ?? "");
                    case TranslationBackendMode.ArgosLocal: return BergamotHighQuality ? "argos2" : "argos";
                    default: return BergamotHighQuality ? "bergamot2" : "";
                }
            }
        }

        internal string DisplayName
        {
            get
            {
                switch (Mode)
                {
                    case TranslationBackendMode.OllamaLocal: return "Ollama 로컬 AI";
                    case TranslationBackendMode.GeminiApi: return "Gemini API";
                    case TranslationBackendMode.DeepLApi: return "DeepL API";
                    case TranslationBackendMode.ClaudeApi: return "Claude API";
                    case TranslationBackendMode.ArgosLocal: return "Argos 고속 오프라인";
                    default: return BergamotHighQuality ? "오프라인 고품질" : "오프라인 엔진";
                }
            }
        }

        internal string ProviderTag
        {
            get
            {
                switch (Mode)
                {
                    case TranslationBackendMode.OllamaLocal: return "Ollama";
                    case TranslationBackendMode.GeminiApi: return "Gemini";
                    case TranslationBackendMode.DeepLApi: return "DeepL";
                    case TranslationBackendMode.ClaudeApi: return "Claude";
                    case TranslationBackendMode.ArgosLocal: return "Argos";
                    default: return "Bergamot";
                }
            }
        }

        internal string ModelDisplayLabel
        {
            get
            {
                switch (Mode)
                {
                    case TranslationBackendMode.OllamaLocal:
                        return "Ollama (" + (string.IsNullOrWhiteSpace(OllamaModel) ? "qwen2.5:7b" : OllamaModel.Trim()) + ")";
                    case TranslationBackendMode.GeminiApi:
                        return "Gemini (" + (string.IsNullOrWhiteSpace(GeminiModel) ? "gemini-3.5-flash-lite" : GeminiModel.Trim()) + ")";
                    case TranslationBackendMode.DeepLApi:
                        return "DeepL API";
                    case TranslationBackendMode.ClaudeApi:
                        return "Claude (" + (string.IsNullOrWhiteSpace(ClaudeModel) ? "claude-haiku-5-5" : ClaudeModel.Trim()) + ")";
                    case TranslationBackendMode.ArgosLocal:
                        return BergamotHighQuality ? "Argos CTranslate2 (고품질)" : "Argos CTranslate2 (en→ko)";
                    default:
                        return BergamotHighQuality ? "Bergamot WASM (고품질)" : "Bergamot WASM (en→ko)";
                }
            }
        }

        internal string CompactModelLabel
        {
            get
            {
                switch (Mode)
                {
                    case TranslationBackendMode.OllamaLocal:
                        return "Ollama " + (string.IsNullOrWhiteSpace(OllamaModel) ? "qwen2.5:7b" : OllamaModel.Trim());
                    case TranslationBackendMode.GeminiApi:
                        return "Gemini " + (string.IsNullOrWhiteSpace(GeminiModel) ? "gemini-3.5-flash-lite" : GeminiModel.Trim());
                    case TranslationBackendMode.DeepLApi:
                        return "DeepL API";
                    case TranslationBackendMode.ClaudeApi:
                        return "Claude " + (string.IsNullOrWhiteSpace(ClaudeModel) ? "claude-haiku-5-5" : ClaudeModel.Trim());
                    case TranslationBackendMode.ArgosLocal:
                        return BergamotHighQuality ? "Argos 고품질" : "Argos";
                    default:
                        return BergamotHighQuality ? "Bergamot 고품질" : "Bergamot";
                }
            }
        }
    }

    // Optional high-quality translation backends (Local Ollama/LM Studio, Gemini API, DeepL API).
    // Uses only built-in .NET Framework 4.x HttpWebRequest + JavaScriptSerializer (zero external dependencies).
    internal static class TranslationBackends
    {
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 };
        private static bool tlsInitialized;

        private const string SystemPrompt =
            "You translate English software UI words, labels, menus, and sentences into natural, concise Korean for an on-screen overlay. " +
            "Always translate every regular English word into Korean, including single words and short labels (e.g. 'Artifacts'->'아티팩트', 'Billing'->'결제', 'Latency'->'지연 시간', 'Workflow'->'워크플로'). " +
            "Keep only actual programming functions/code identifiers, keyboard shortcuts, URLs, file paths, version numbers, and proper brand names intact. " +
            "Input is a JSON object mapping string index keys (\"0\", \"1\", ...) to English strings. " +
            "Return ONLY a JSON object with the exact same keys mapping each key to its Korean translation. No markdown or commentary.";

        // 번역 지시문 + 이 묶음에 나온 용어집 용어 목록
        private static string BuildSystemPrompt(string[] texts)
        {
            return SystemPrompt + Glossary.BuildPromptHint(texts);
        }

        private const string CodeExplainSystemPrompt =
            "당신은 개발자를 돕는 간결한 코드 해설 도우미입니다. " +
            "영어 프로그래밍 코드(또는 코드 스크린샷)를 보고 한국어로 핵심만 간략하고 알기 쉽게 설명하세요.\n" +
            "출력 형식:\n" +
            "[한 줄 요약]\n이 코드가 무엇을 하는지 1~2문장\n\n" +
            "[핵심 동작]\n• 주요 함수·변수·흐름을 3~5개의 짧은 불릿으로 설명\n\n" +
            "[참고/주의]\n예외 처리, 부작용, 성능 등 중요 포인트가 있을 때만 1줄 (없으면 이 항목 생략)\n\n" +
            "마크다운 기호(``` 또는 ** 등)나 불필요한 인사말 없이 깔끔한 한국어 평문으로만 답하세요.";

        private static void EnsureTls()
        {
            if (tlsInitialized) return;
            try
            {
                // Enable TLS 1.2 (3072) on .NET Framework 4.x
                ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;
            }
            catch { }
            // v6.0.4 .NET 은 한 서버에 2개까지만 동시에 잇는다. 묶음 3개를 함께 보내면 셋째는 줄을 서는 동안 자기 시간 한도를 까먹었다.
            ServicePointManager.DefaultConnectionLimit = Math.Max(ServicePointManager.DefaultConnectionLimit, 8);
            tlsInitialized = true;
        }

        // v6.0.4 요청 하나의 시간 한도: 글이 길거나 깊게 생각하도록 골랐으면 더 기다린다(짧은 글은 거의 예전 그대로).
        internal static int TimeLimitFor(string[] texts, int baseMs, string effort)
        {
            long chars = 0;
            for (int i = 0; texts != null && i < texts.Length; i++) chars += (texts[i] ?? "").Length;
            double depth = effort == "max" ? 3 : (effort == "xhigh" ? 2 : (effort == "high" ? 1.5 : 1));
            return (int)Math.Min(90000, (baseMs + chars * 7) * depth);
        }

        // Claude 답의 길이 한도. 생각하는 데 쓴 길이도 여기에 들어가므로, 예전 값(번역 2048, 코드 설명 1024)으로는 답이 잘릴 수 있었다.
        private const int ClaudeMaxTokens = 16000;

        // 짧은 이름(haiku·sonnet·opus)을 지금 세대의 모델 이름으로 바꾼다. 모델 이름을 그대로 적었으면 손대지 않는다.
        internal static string ResolveClaudeModel(string model)
        {
            string name = (model ?? "").Trim();
            switch (name.ToLowerInvariant())
            {
                case "":
                case "haiku": return "claude-haiku-5-5";
                case "sonnet": return "claude-sonnet-5-6";
                case "opus": return "claude-opus-5-6";
                default: return name;
            }
        }

        // 고른 모델이 없을 때 대신 쓸 모델: 같은 계열에서 먼저 찾고, 없으면 목록의 첫 모델(가장 가벼운 것)
        internal static string PickClaudeFallback(List<string> available, string wanted)
        {
            if (available == null) return null;
            string lower = (wanted ?? "").ToLowerInvariant();
            string first = null;
            foreach (string id in available)
            {
                if (string.Equals(id, wanted, StringComparison.OrdinalIgnoreCase)) continue;
                if (first == null) first = id;
                foreach (string family in new[] { "haiku", "sonnet", "opus" })
                    if (lower.Contains(family) && id.ToLowerInvariant().Contains(family)) return id;
            }
            return first;
        }

        // 답이 끝까지 오지 않은 경우를 따로 알린다(그대로 읽으면 '해석하지 못함'으로만 보인다)
        private static void ThrowIfClaudeStopped(Dictionary<string, object> root)
        {
            object reason;
            if (!root.TryGetValue("stop_reason", out reason) || reason == null) return;
            if (reason.ToString() == "refusal") throw new IOException("Claude 가 이 내용의 처리를 거절했습니다.");
            if (reason.ToString() == "max_tokens") throw new IOException("Claude 의 답이 길이 한도에서 잘렸습니다.");
        }

        internal static string ReadEnvKey(string envName)
        {
            string val = Environment.GetEnvironmentVariable(envName);
            if (!string.IsNullOrWhiteSpace(val)) return val.Trim();
            try
            {
                val = Environment.GetEnvironmentVariable(envName, EnvironmentVariableTarget.User);
                if (!string.IsNullOrWhiteSpace(val)) return val.Trim();
                val = Environment.GetEnvironmentVariable(envName, EnvironmentVariableTarget.Machine);
                if (!string.IsNullOrWhiteSpace(val)) return val.Trim();
            }
            catch { }
            return "";
        }

        internal static string ResolveApiKey(string explicitKey, string envName)
        {
            if (!string.IsNullOrWhiteSpace(explicitKey)) return explicitKey.Trim();
            return ReadEnvKey(envName);
        }

        // v6.1.0 Claude 는 본인 API 키로만 쓴다(구독 로그인으로 번역하는 기능은 뺐다)
        private const string ClaudeKeyMissing = "Claude API 키가 없습니다. 환경설정에서 본인 API 키를 넣어 주세요.";

        internal static string GetClaudeStatusHint(string explicitKey)
        {
            if (!string.IsNullOrWhiteSpace(explicitKey))
                return "✓ 입력된 Claude API 키를 사용합니다";
            if (!string.IsNullOrEmpty(ReadEnvKey("ANTHROPIC_API_KEY")))
                return "✓ 환경변수 ANTHROPIC_API_KEY 자동 감지됨 (API 키 입력 불필요)";
            return "Claude Console(platform.claude.com)에서 만든 본인 API 키를 넣어 주세요";
        }

        internal static bool IsConfigured(BackendConfig config)
        {
            if (config == null) return false;
            switch (config.Mode)
            {
                case TranslationBackendMode.OllamaLocal:
                    return !string.IsNullOrWhiteSpace(config.OllamaEndpoint) && !string.IsNullOrWhiteSpace(config.OllamaModel);
                case TranslationBackendMode.GeminiApi:
                    return !string.IsNullOrWhiteSpace(ResolveApiKey(config.GeminiApiKey, "GEMINI_API_KEY"));
                case TranslationBackendMode.DeepLApi:
                    return !string.IsNullOrWhiteSpace(ResolveApiKey(config.DeepLApiKey, "DEEPL_API_KEY"));
                case TranslationBackendMode.ClaudeApi:
                    return !string.IsNullOrWhiteSpace(ResolveApiKey(config.ClaudeApiKey, "ANTHROPIC_API_KEY"));
                default:
                    return false;
            }
        }

        internal static string[] TranslateBatch(BackendConfig config, string[] texts, CancellationToken cancel)
        {
            if (config == null || texts == null || texts.Length == 0) return null;
            EnsureTls();
            switch (config.Mode)
            {
                case TranslationBackendMode.OllamaLocal:
                    return TranslateViaOllamaOrOpenAi(config, texts, cancel);
                case TranslationBackendMode.GeminiApi:
                    return TranslateViaGemini(config, texts, cancel);
                case TranslationBackendMode.DeepLApi:
                    return TranslateViaDeepL(config, texts, cancel);
                case TranslationBackendMode.ClaudeApi:
                    return TranslateViaClaude(config, texts, cancel);
                default:
                    return null;
            }
        }

        internal static string TestConnection(BackendConfig config)
        {
            if (config.Mode == TranslationBackendMode.OfflineBergamot)
                return "기본 오프라인 Bergamot 모드는 별도 연결 없이 바로 사용할 수 있습니다.";
            if (config.Mode == TranslationBackendMode.ArgosLocal)
            {
                string engineDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "engine");
                string status;
                bool ok = OfflineEngine.ProbeArgosAvailability(engineDir, true, out status);
                return ok
                    ? "연결 성공: " + status
                    : "아직 Argos가 설치되지 않았습니다 (" + status + ").\n우측 [Argos 설치]를 누르면 자동 설치되며, 미설치 시 내장 Bergamot으로 자동 작동합니다.";
            }
            if (!IsConfigured(config))
                return "필수 연결 정보(주소/모델명 또는 API 키)를 먼저 입력해 주세요.";

            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                string[] sample = { "Restart the app to apply these changes." };
                string[] res = TranslateBatch(config, sample, CancellationToken.None);
                sw.Stop();
                if (res != null && res.Length == 1 && !string.IsNullOrWhiteSpace(res[0]))
                    return string.Format("연결 성공 ({0}ms)\n테스트 결과: {1}", sw.ElapsedMilliseconds, res[0]);
                return "응답은 받았으나 번역 결과를 해석하지 못했습니다.";
            }
            catch (Exception error)
            {
                return "연결 실패: " + error.Message;
            }
        }

        // Generates a concise Korean explanation of English code using Claude Vision/Text, Gemini Vision/Text, or Ollama.
        // Returns null when the configured backend is non-LLM (Bergamot/DeepL) or unconfigured.
        internal static string ExplainCode(BackendConfig config, string codeText, byte[] pngBytes,
            CancellationToken cancel, out string usedProvider, out bool usedVision)
        {
            usedProvider = "";
            usedVision = false;
            if (config == null || !IsConfigured(config)) return null;
            EnsureTls();

            switch (config.Mode)
            {
                case TranslationBackendMode.ClaudeApi:
                    usedProvider = "Claude API";
                    return ExplainViaClaude(config, codeText, pngBytes, cancel, out usedVision);
                case TranslationBackendMode.GeminiApi:
                    usedProvider = "Gemini API";
                    return ExplainViaGemini(config, codeText, pngBytes, cancel, out usedVision);
                case TranslationBackendMode.OllamaLocal:
                    usedProvider = "Ollama AI";
                    if (string.IsNullOrWhiteSpace(codeText)) return null;
                    return ExplainViaOllamaOrOpenAi(config, codeText, cancel);
                default:
                    return null;
            }
        }

        private static string ExplainViaClaude(BackendConfig config, string codeText, byte[] pngBytes,
            CancellationToken cancel, out bool usedVision)
        {
            usedVision = false;
            string apiKey = ResolveApiKey(config.ClaudeApiKey, "ANTHROPIC_API_KEY");
            string model = string.IsNullOrWhiteSpace(config.ClaudeModel) ? "claude-haiku-5-5" : config.ClaudeModel.Trim();
            string effort = NormalizeClaudeEffort(config.ClaudeEffort);

            if (string.IsNullOrWhiteSpace(apiKey)) throw new IOException(ClaudeKeyMissing);

            model = ResolveClaudeModel(model);
            bool tryVision = pngBytes != null && pngBytes.Length > 0;
            try
            {
                usedVision = tryVision;
                return CallClaudeExplain(apiKey, model, effort, codeText, tryVision ? pngBytes : null, cancel);
            }
            catch (IOException error)
            {
                if (error.Message.IndexOf("404", StringComparison.Ordinal) >= 0)
                {
                    string other = PickClaudeFallback(ListClaudeModels(apiKey), model);
                    if (other != null)
                    {
                        config.ClaudeModel = other;
                        usedVision = tryVision;
                        return CallClaudeExplain(apiKey, other, effort, codeText, tryVision ? pngBytes : null, cancel);
                    }
                }
                // If multimodal image input is rejected by a text-only model, fall back to OCR text seamlessly.
                if (tryVision && !string.IsNullOrWhiteSpace(codeText) && error.Message.IndexOf("400", StringComparison.Ordinal) >= 0)
                {
                    usedVision = false;
                    return CallClaudeExplain(apiKey, model, effort, codeText, null, cancel);
                }
                throw;
            }
        }

        private static string CallClaudeExplain(string apiKey, string model, string effort, string codeText, byte[] pngBytes, CancellationToken cancel)
        {
            string url = "https://api.anthropic.com/v1/messages";
            var headers = new Dictionary<string, string>
            {
                { "x-api-key", apiKey },
                { "anthropic-version", "2023-06-01" }
            };

            object contentPayload;
            if (pngBytes != null && pngBytes.Length > 0)
            {
                string prompt = string.IsNullOrWhiteSpace(codeText)
                    ? "이미지 속 영어 코드를 한국어로 간략하게 설명해 주세요."
                    : "이미지 속 영어 코드를 우선 기준으로 삼아 한국어로 간략하게 설명해 주세요.\n\n(참고 OCR 텍스트)\n" + TrimCodeForPrompt(codeText);
                contentPayload = new object[]
                {
                    new Dictionary<string, object>
                    {
                        { "type", "image" },
                        {
                            "source", new Dictionary<string, object>
                            {
                                { "type", "base64" },
                                { "media_type", "image/png" },
                                { "data", Convert.ToBase64String(pngBytes) }
                            }
                        }
                    },
                    new Dictionary<string, object>
                    {
                        { "type", "text" },
                        { "text", prompt }
                    }
                };
            }
            else
            {
                contentPayload = "다음 영어 코드를 한국어로 간략하게 설명해 주세요:\n\n" + TrimCodeForPrompt(codeText);
            }

            var req = new Dictionary<string, object>
            {
                { "model", model },
                { "max_tokens", ClaudeMaxTokens },
                { "system", CodeExplainSystemPrompt },
                {
                    "messages", new object[]
                    {
                        new Dictionary<string, object>
                        {
                            { "role", "user" },
                            { "content", contentPayload }
                        }
                    }
                }
            };
            string apiEffort = NormalizeClaudeApiEffort(effort, model);
            if (!string.IsNullOrEmpty(apiEffort))
            {
                req["output_config"] = new Dictionary<string, object> { { "effort", apiEffort } };
            }

            int limitMs = TimeLimitFor(null, 22000, effort);
            string response;
            try
            {
                response = PostJson(url, Json.Serialize(req), headers, limitMs, cancel);
            }
            catch (IOException error)
            {
                if (req.ContainsKey("output_config") && error.Message.IndexOf("400", StringComparison.Ordinal) >= 0)
                {
                    req.Remove("output_config");
                    response = PostJson(url, Json.Serialize(req), headers, limitMs, cancel);
                }
                else
                {
                    throw;
                }
            }
            var root = Json.DeserializeObject(response) as Dictionary<string, object>;
            if (root == null) throw new IOException("Invalid Claude API response.");

            object contentObj;
            if (!root.TryGetValue("content", out contentObj) || !(contentObj is object[]))
                throw new IOException("Missing content in Claude response.");

            var blocks = (object[])contentObj;
            var sb = new StringBuilder();
            for (int i = 0; i < blocks.Length; i++)
            {
                var block = blocks[i] as Dictionary<string, object>;
                object t;
                if (block != null && block.TryGetValue("text", out t) && t != null)
                {
                    if (sb.Length > 0) sb.AppendLine();
                    sb.Append(t.ToString().Trim());
                }
            }
            if (sb.Length == 0) ThrowIfClaudeStopped(root);
            return CleanPlainExplanation(sb.ToString());
        }

        private static string ExplainViaGemini(BackendConfig config, string codeText, byte[] pngBytes,
            CancellationToken cancel, out bool usedVision)
        {
            usedVision = false;
            bool tryVision = pngBytes != null && pngBytes.Length > 0;
            try
            {
                usedVision = tryVision;
                return CallGeminiExplain(config, codeText, tryVision ? pngBytes : null, cancel);
            }
            catch (IOException error)
            {
                if (tryVision && !string.IsNullOrWhiteSpace(codeText) && error.Message.IndexOf("400", StringComparison.Ordinal) >= 0)
                {
                    usedVision = false;
                    return CallGeminiExplain(config, codeText, null, cancel);
                }
                throw;
            }
        }

        private static string CallGeminiExplain(BackendConfig config, string codeText, byte[] pngBytes, CancellationToken cancel)
        {
            string model = string.IsNullOrWhiteSpace(config.GeminiModel) ? "gemini-3.5-flash-lite" : config.GeminiModel.Trim();
            if (model.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
                model = model.Substring(7);
            string apiKey = ResolveApiKey(config.GeminiApiKey, "GEMINI_API_KEY");
            string url = "https://generativelanguage.googleapis.com/v1beta/models/" +
                Uri.EscapeDataString(model) + ":generateContent";
            var headers = new Dictionary<string, string> { { "x-goog-api-key", apiKey } };

            var parts = new List<object>();
            if (pngBytes != null && pngBytes.Length > 0)
            {
                parts.Add(new Dictionary<string, object>
                {
                    {
                        "inlineData", new Dictionary<string, object>
                        {
                            { "mimeType", "image/png" },
                            { "data", Convert.ToBase64String(pngBytes) }
                        }
                    }
                });
                string prompt = string.IsNullOrWhiteSpace(codeText)
                    ? "이미지 속 영어 코드를 한국어로 간략하게 설명해 주세요."
                    : "이미지 속 영어 코드를 우선 기준으로 삼아 한국어로 간략하게 설명해 주세요.\n\n(참고 OCR 텍스트)\n" + TrimCodeForPrompt(codeText);
                parts.Add(new Dictionary<string, object> { { "text", prompt } });
            }
            else
            {
                parts.Add(new Dictionary<string, object>
                {
                    { "text", "다음 영어 코드를 한국어로 간략하게 설명해 주세요:\n\n" + TrimCodeForPrompt(codeText) }
                });
            }

            var req = new Dictionary<string, object>
            {
                {
                    "systemInstruction", new Dictionary<string, object>
                    {
                        { "parts", new object[] { new Dictionary<string, object> { { "text", CodeExplainSystemPrompt } } } }
                    }
                },
                {
                    "contents", new object[]
                    {
                        new Dictionary<string, object>
                        {
                            { "role", "user" },
                            { "parts", parts.ToArray() }
                        }
                    }
                },
                {
                    "generationConfig", new Dictionary<string, object>
                    {
                        { "temperature", 0.2 }
                    }
                }
            };

            string response = PostJson(url, Json.Serialize(req), headers, 22000, cancel);
            var root = Json.DeserializeObject(response) as Dictionary<string, object>;
            if (root == null) throw new IOException("Invalid Gemini API response.");

            object candObj;
            if (!root.TryGetValue("candidates", out candObj) || !(candObj is object[]))
                throw new IOException("Missing candidates in Gemini response.");
            var candidates = (object[])candObj;
            if (candidates.Length == 0 || !(candidates[0] is Dictionary<string, object>))
                throw new IOException("Empty Gemini candidates.");

            object contentObj;
            if (!((Dictionary<string, object>)candidates[0]).TryGetValue("content", out contentObj) || !(contentObj is Dictionary<string, object>))
                throw new IOException("Missing Gemini content.");

            object partsObj;
            if (!((Dictionary<string, object>)contentObj).TryGetValue("parts", out partsObj) || !(partsObj is object[]))
                throw new IOException("Missing Gemini parts.");

            var outParts = (object[])partsObj;
            var sb = new StringBuilder();
            for (int i = 0; i < outParts.Length; i++)
            {
                var part = outParts[i] as Dictionary<string, object>;
                object t;
                if (part != null && part.TryGetValue("text", out t) && t != null)
                {
                    if (sb.Length > 0) sb.AppendLine();
                    sb.Append(t.ToString().Trim());
                }
            }
            return CleanPlainExplanation(sb.ToString());
        }

        private static string ExplainViaOllamaOrOpenAi(BackendConfig config, string codeText, CancellationToken cancel)
        {
            string baseUrl = (config.OllamaEndpoint ?? "").Trim().TrimEnd('/');
            bool openAiCompat = baseUrl.EndsWith("/v1/chat/completions", StringComparison.OrdinalIgnoreCase) ||
                baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase);
            string userMsg = "다음 영어 코드를 한국어로 간략하게 설명해 주세요:\n\n" + TrimCodeForPrompt(codeText);

            string url;
            string payload;
            if (openAiCompat)
            {
                url = baseUrl.EndsWith("/v1/chat/completions", StringComparison.OrdinalIgnoreCase)
                    ? baseUrl
                    : baseUrl + "/chat/completions";
                var req = new Dictionary<string, object>
                {
                    { "model", config.OllamaModel.Trim() },
                    { "temperature", 0.2 },
                    {
                        "messages", new object[]
                        {
                            new Dictionary<string, object> { { "role", "system" }, { "content", CodeExplainSystemPrompt } },
                            new Dictionary<string, object> { { "role", "user" }, { "content", userMsg } }
                        }
                    }
                };
                payload = Json.Serialize(req);
            }
            else
            {
                url = baseUrl.EndsWith("/api/chat", StringComparison.OrdinalIgnoreCase)
                    ? baseUrl
                    : baseUrl + "/api/chat";
                var req = new Dictionary<string, object>
                {
                    { "model", config.OllamaModel.Trim() },
                    { "stream", false },
                    { "options", new Dictionary<string, object> { { "temperature", 0.2 } } },
                    {
                        "messages", new object[]
                        {
                            new Dictionary<string, object> { { "role", "system" }, { "content", CodeExplainSystemPrompt } },
                            new Dictionary<string, object> { { "role", "user" }, { "content", userMsg } }
                        }
                    }
                };
                payload = Json.Serialize(req);
            }

            string response = PostJson(url, payload, null, 25000, cancel);
            var root = Json.DeserializeObject(response) as Dictionary<string, object>;
            if (root == null) throw new IOException("Invalid JSON response from local AI.");

            string content = null;
            object msgObj;
            if (root.TryGetValue("message", out msgObj) && msgObj is Dictionary<string, object>)
            {
                object c;
                if (((Dictionary<string, object>)msgObj).TryGetValue("content", out c) && c != null)
                    content = c.ToString();
            }
            object choicesObj;
            if (content == null && root.TryGetValue("choices", out choicesObj) && choicesObj is object[])
            {
                var choices = (object[])choicesObj;
                if (choices.Length > 0 && choices[0] is Dictionary<string, object>)
                {
                    object m;
                    if (((Dictionary<string, object>)choices[0]).TryGetValue("message", out m) && m is Dictionary<string, object>)
                    {
                        object c;
                        if (((Dictionary<string, object>)m).TryGetValue("content", out c) && c != null)
                            content = c.ToString();
                    }
                }
            }
            return CleanPlainExplanation(content ?? "");
        }

        private static string TrimCodeForPrompt(string code)
        {
            if (string.IsNullOrEmpty(code)) return "";
            string trimmed = code.Trim();
            return trimmed.Length <= 6000 ? trimmed : trimmed.Substring(0, 6000) + "\n...(생략)";
        }

        private static string CleanPlainExplanation(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "";
            string[] lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Trim().Split('\n');
            var sb = new StringBuilder();
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].TrimEnd();
                string trimmedStart = line.TrimStart();
                if (trimmedStart.StartsWith("#"))
                {
                    int h = 0;
                    while (h < trimmedStart.Length && trimmedStart[h] == '#') h++;
                    if (h < trimmedStart.Length && trimmedStart[h] == ' ')
                        line = trimmedStart.Substring(h + 1).Trim();
                }
                line = line.Replace("**", "").Replace("`", "");
                if (i > 0) sb.Append(Environment.NewLine);
                sb.Append(line);
            }
            return sb.ToString().Trim();
        }

        private static string[] TranslateViaOllamaOrOpenAi(BackendConfig config, string[] texts, CancellationToken cancel)
        {
            string baseUrl = (config.OllamaEndpoint ?? "").Trim().TrimEnd('/');
            bool openAiCompat = baseUrl.EndsWith("/v1/chat/completions", StringComparison.OrdinalIgnoreCase) ||
                baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase);

            string url;
            string payload;
            string userJson = BuildIndexedInputJson(texts);

            if (openAiCompat)
            {
                url = baseUrl.EndsWith("/v1/chat/completions", StringComparison.OrdinalIgnoreCase)
                    ? baseUrl
                    : baseUrl + "/chat/completions";
                var req = new Dictionary<string, object>
                {
                    { "model", config.OllamaModel.Trim() },
                    { "temperature", 0.1 },
                    {
                        "messages", new object[]
                        {
                            new Dictionary<string, object> { { "role", "system" }, { "content", BuildSystemPrompt(texts) } },
                            new Dictionary<string, object> { { "role", "user" }, { "content", userJson } }
                        }
                    }
                };
                payload = Json.Serialize(req);
            }
            else
            {
                url = baseUrl.EndsWith("/api/chat", StringComparison.OrdinalIgnoreCase)
                    ? baseUrl
                    : baseUrl + "/api/chat";
                var req = new Dictionary<string, object>
                {
                    { "model", config.OllamaModel.Trim() },
                    { "stream", false },
                    { "options", new Dictionary<string, object> { { "temperature", 0.1 } } },
                    {
                        "messages", new object[]
                        {
                            new Dictionary<string, object> { { "role", "system" }, { "content", BuildSystemPrompt(texts) } },
                            new Dictionary<string, object> { { "role", "user" }, { "content", userJson } }
                        }
                    }
                };
                payload = Json.Serialize(req);
            }

            string response = PostJson(url, payload, null, TimeLimitFor(texts, 20000, null), cancel);
            var root = Json.DeserializeObject(response) as Dictionary<string, object>;
            if (root == null) throw new IOException("Invalid JSON response from local AI.");

            string content = null;
            object msgObj;
            if (root.TryGetValue("message", out msgObj) && msgObj is Dictionary<string, object>)
            {
                object c;
                if (((Dictionary<string, object>)msgObj).TryGetValue("content", out c) && c != null)
                    content = c.ToString();
            }
            object choicesObj;
            if (content == null && root.TryGetValue("choices", out choicesObj) && choicesObj is object[])
            {
                var choices = (object[])choicesObj;
                if (choices.Length > 0 && choices[0] is Dictionary<string, object>)
                {
                    object m;
                    if (((Dictionary<string, object>)choices[0]).TryGetValue("message", out m) && m is Dictionary<string, object>)
                    {
                        object c;
                        if (((Dictionary<string, object>)m).TryGetValue("content", out c) && c != null)
                            content = c.ToString();
                    }
                }
            }

            // v6.0.4 생각하는 모델은 답 앞에 생각을 적는다. 그 속의 중괄호 때문에 답을 찾지 못했다
            if (content != null) content = System.Text.RegularExpressions.Regex.Replace(content, @"(?s)^(?!\s*[{\[`]).*?</think>", ""); // 여는 태그가 물음 쪽에 들어 있어 닫는 태그만 오는 서버도 있다
            return ExtractIndexedTranslations(content, texts.Length);
        }

        internal static List<string> ListClaudeModels(string explicitApiKey)
        {
            string apiKey = ResolveApiKey(explicitApiKey, "ANTHROPIC_API_KEY");
            if (string.IsNullOrWhiteSpace(apiKey)) throw new IOException(ClaudeKeyMissing);
            EnsureTls();

            string url = "https://api.anthropic.com/v1/models?limit=50";
            var headers = new Dictionary<string, string>
            {
                { "x-api-key", apiKey },
                { "anthropic-version", "2023-06-01" }
            };
            string response = GetJson(url, headers, 12000, CancellationToken.None);
            var root = Json.DeserializeObject(response) as Dictionary<string, object>;
            if (root == null) throw new IOException("Claude 모델 목록 응답을 해석하지 못했습니다.");

            object dataObj;
            if (!root.TryGetValue("data", out dataObj) || !(dataObj is object[]))
                throw new IOException("사용 가능한 Claude 모델 목록이 비어 있습니다.");

            var result = new List<string>();
            foreach (object raw in (object[])dataObj)
            {
                var item = raw as Dictionary<string, object>;
                if (item == null) continue;
                object idObj;
                if (!item.TryGetValue("id", out idObj) || idObj == null) continue;
                string id = idObj.ToString().Trim();
                if (id.StartsWith("claude-", StringComparison.OrdinalIgnoreCase) && !result.Contains(id))
                    result.Add(id);
            }

            // Prefer fast, affordable Haiku models first, then Sonnet, then newer releases.
            result.Sort((a, b) =>
            {
                int sa = ScoreClaudeModel(a);
                int sb = ScoreClaudeModel(b);
                int cmp = sb.CompareTo(sa);
                return cmp != 0 ? cmp : string.Compare(b, a, StringComparison.OrdinalIgnoreCase);
            });
            return result;
        }

        private static int ScoreClaudeModel(string id)
        {
            string lower = id.ToLowerInvariant();
            if (lower.Contains("haiku")) return 40;
            if (lower.Contains("sonnet")) return 30;
            if (lower.Contains("opus")) return 10;
            return 0;
        }

        internal static string NormalizeClaudeEffort(string effort)
        {
            if (string.IsNullOrWhiteSpace(effort)) return "low";
            string lower = effort.Trim().ToLowerInvariant();
            if (lower == "low" || lower == "medium" || lower == "high" || lower == "xhigh" || lower == "max" || lower == "auto")
                return lower;
            return "low";
        }

        // xhigh 는 4.7 세대부터 있다. 4.6 모델에는 그 위 단계인 max 로 보낸다(effort 를 모르는 모델은 부르는 쪽이 빼고 다시 보낸다).
        internal static string NormalizeClaudeApiEffort(string effort, string model)
        {
            string norm = NormalizeClaudeEffort(effort);
            if (norm == "auto") return null;
            if (norm == "xhigh" && (model ?? "").IndexOf("-4-6", StringComparison.Ordinal) >= 0) return "max";
            return norm;
        }

        private static string[] TranslateViaClaude(BackendConfig config, string[] texts, CancellationToken cancel)
        {
            string apiKey = ResolveApiKey(config.ClaudeApiKey, "ANTHROPIC_API_KEY");
            string model = string.IsNullOrWhiteSpace(config.ClaudeModel) ? "claude-haiku-5-5" : config.ClaudeModel.Trim();
            string effort = NormalizeClaudeEffort(config.ClaudeEffort);

            if (string.IsNullOrWhiteSpace(apiKey)) throw new IOException(ClaudeKeyMissing);

            // v6.0.4 "sonnet"·"opus" 는 API 가 모르는 이름이라(404), 예전에는 고른 것과 달리 가장 가벼운 Haiku 로 번역됐다
            model = ResolveClaudeModel(model);
            try
            {
                return CallClaudeMessages(apiKey, model, effort, texts, cancel);
            }
            catch (IOException error)
            {
                // Auto-discover an available model of the same family if the configured model returned 404.
                if (error.Message.IndexOf("404", StringComparison.Ordinal) >= 0)
                {
                    string other = PickClaudeFallback(ListClaudeModels(apiKey), model);
                    if (other != null)
                    {
                        config.ClaudeModel = other;
                        return CallClaudeMessages(apiKey, other, effort, texts, cancel);
                    }
                }
                throw;
            }
        }

        private static string[] CallClaudeMessages(string apiKey, string model, string effort, string[] texts, CancellationToken cancel)
        {
            string url = "https://api.anthropic.com/v1/messages";
            var headers = new Dictionary<string, string>
            {
                { "x-api-key", apiKey },
                { "anthropic-version", "2023-06-01" }
            };
            var req = new Dictionary<string, object>
            {
                { "model", model },
                { "max_tokens", ClaudeMaxTokens },
                { "system", BuildSystemPrompt(texts) },
                {
                    "messages", new object[]
                    {
                        new Dictionary<string, object>
                        {
                            { "role", "user" },
                            { "content", BuildIndexedInputJson(texts) }
                        }
                    }
                }
            };
            string apiEffort = NormalizeClaudeApiEffort(effort, model);
            if (!string.IsNullOrEmpty(apiEffort))
            {
                req["output_config"] = new Dictionary<string, object> { { "effort", apiEffort } };
            }

            int limitMs = TimeLimitFor(texts, 15000, effort);
            string response;
            try
            {
                response = PostJson(url, Json.Serialize(req), headers, limitMs, cancel);
            }
            catch (IOException error)
            {
                if (req.ContainsKey("output_config") && error.Message.IndexOf("400", StringComparison.Ordinal) >= 0)
                {
                    req.Remove("output_config");
                    response = PostJson(url, Json.Serialize(req), headers, limitMs, cancel);
                }
                else
                {
                    throw;
                }
            }
            var root = Json.DeserializeObject(response) as Dictionary<string, object>;
            if (root == null) throw new IOException("Invalid Claude API response.");
            ThrowIfClaudeStopped(root);

            object contentObj;
            if (!root.TryGetValue("content", out contentObj) || !(contentObj is object[]))
                throw new IOException("Missing content in Claude response.");

            var blocks = (object[])contentObj;
            string textOut = null;
            for (int i = 0; i < blocks.Length; i++)
            {
                var block = blocks[i] as Dictionary<string, object>;
                object t;
                if (block != null && block.TryGetValue("text", out t) && t != null)
                {
                    textOut = t.ToString();
                    break;
                }
            }
            return ExtractIndexedTranslations(textOut, texts.Length);
        }

        internal static List<string> ListGeminiModels(string explicitApiKey)
        {
            string apiKey = ResolveApiKey(explicitApiKey, "GEMINI_API_KEY");
            if (string.IsNullOrWhiteSpace(apiKey))
                throw new IOException("Gemini API 키를 입력하거나 GEMINI_API_KEY 환경변수를 설정해 주세요.");
            EnsureTls();

            string url = "https://generativelanguage.googleapis.com/v1beta/models?pageSize=100";
            var headers = new Dictionary<string, string> { { "x-goog-api-key", apiKey } };
            string response = GetJson(url, headers, 12000, CancellationToken.None);
            var root = Json.DeserializeObject(response) as Dictionary<string, object>;
            if (root == null) throw new IOException("모델 목록 응답을 해석하지 못했습니다.");

            object modelsObj;
            if (!root.TryGetValue("models", out modelsObj) || !(modelsObj is object[]))
                throw new IOException("사용 가능한 모델 목록이 비어 있습니다.");

            var result = new List<string>();
            foreach (object raw in (object[])modelsObj)
            {
                var item = raw as Dictionary<string, object>;
                if (item == null) continue;
                object nameObj, methodsObj;
                if (!item.TryGetValue("name", out nameObj) || nameObj == null) continue;
                string name = nameObj.ToString();
                if (name.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
                    name = name.Substring(7);
                if (!name.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase)) continue;
                if (name.IndexOf("embedding", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("imagen", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("tts", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("audio", StringComparison.OrdinalIgnoreCase) >= 0)
                    continue;

                bool supportsGen = false;
                if (item.TryGetValue("supportedGenerationMethods", out methodsObj) && methodsObj is object[])
                {
                    foreach (object m in (object[])methodsObj)
                    {
                        if (m != null && string.Equals(m.ToString(), "generateContent", StringComparison.OrdinalIgnoreCase))
                        {
                            supportsGen = true;
                            break;
                        }
                    }
                }
                if (supportsGen && !result.Contains(name)) result.Add(name);
            }

            // Sort fast/cheap flash models to the top for instant overlay translation.
            result.Sort((a, b) =>
            {
                int sa = ScoreGeminiModel(a);
                int sb = ScoreGeminiModel(b);
                int cmp = sb.CompareTo(sa);
                return cmp != 0 ? cmp : string.Compare(b, a, StringComparison.OrdinalIgnoreCase);
            });
            return result;
        }

        private static int ScoreGeminiModel(string name)
        {
            string lower = name.ToLowerInvariant();
            int score = 0;
            if (lower.Contains("flash-lite")) score += 30;
            else if (lower.Contains("flash")) score += 40;
            if (lower.Contains("preview") || lower.Contains("exp")) score -= 5;
            if (lower.Contains("pro")) score += 10;
            return score;
        }

        private static string[] TranslateViaGemini(BackendConfig config, string[] texts, CancellationToken cancel)
        {
            string model = string.IsNullOrWhiteSpace(config.GeminiModel) ? "gemini-3.5-flash-lite" : config.GeminiModel.Trim();
            if (model.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
                model = model.Substring(7);
            string apiKey = ResolveApiKey(config.GeminiApiKey, "GEMINI_API_KEY");
            string url = "https://generativelanguage.googleapis.com/v1beta/models/" +
                Uri.EscapeDataString(model) + ":generateContent";
            var headers = new Dictionary<string, string> { { "x-goog-api-key", apiKey } };

            var req = new Dictionary<string, object>
            {
                {
                    "systemInstruction", new Dictionary<string, object>
                    {
                        { "parts", new object[] { new Dictionary<string, object> { { "text", BuildSystemPrompt(texts) } } } }
                    }
                },
                {
                    "contents", new object[]
                    {
                        new Dictionary<string, object>
                        {
                            { "role", "user" },
                            { "parts", new object[] { new Dictionary<string, object> { { "text", BuildIndexedInputJson(texts) } } } }
                        }
                    }
                },
                {
                    "generationConfig", new Dictionary<string, object>
                    {
                        { "temperature", 0.1 },
                        { "responseMimeType", "application/json" }
                    }
                }
            };

            string response = PostJson(url, Json.Serialize(req), headers, TimeLimitFor(texts, 15000, null), cancel);
            var root = Json.DeserializeObject(response) as Dictionary<string, object>;
            if (root == null) throw new IOException("Invalid Gemini API response.");

            object candObj;
            if (!root.TryGetValue("candidates", out candObj) || !(candObj is object[]))
                throw new IOException("Missing candidates in Gemini response.");
            var candidates = (object[])candObj;
            if (candidates.Length == 0 || !(candidates[0] is Dictionary<string, object>))
                throw new IOException("Empty Gemini candidates.");

            object contentObj;
            if (!((Dictionary<string, object>)candidates[0]).TryGetValue("content", out contentObj) || !(contentObj is Dictionary<string, object>))
                throw new IOException("Missing Gemini content.");

            object partsObj;
            if (!((Dictionary<string, object>)contentObj).TryGetValue("parts", out partsObj) || !(partsObj is object[]))
                throw new IOException("Missing Gemini parts.");

            var parts = (object[])partsObj;
            string textOut = null;
            for (int i = 0; i < parts.Length; i++)
            {
                var part = parts[i] as Dictionary<string, object>;
                object t;
                if (part != null && part.TryGetValue("text", out t) && t != null)
                {
                    textOut = t.ToString();
                    break;
                }
            }
            return ExtractIndexedTranslations(textOut, texts.Length);
        }

        private static string[] TranslateViaDeepL(BackendConfig config, string[] texts, CancellationToken cancel)
        {
            string key = ResolveApiKey(config.DeepLApiKey, "DEEPL_API_KEY");
            string url = key.EndsWith(":fx", StringComparison.OrdinalIgnoreCase)
                ? "https://api-free.deepl.com/v2/translate"
                : "https://api.deepl.com/v2/translate";

            var req = new Dictionary<string, object>
            {
                { "text", texts },
                { "source_lang", "EN" },
                { "target_lang", "KO" }
            };
            var headers = new Dictionary<string, string>
            {
                { "Authorization", "DeepL-Auth-Key " + key }
            };

            string response = PostJson(url, Json.Serialize(req), headers, TimeLimitFor(texts, 12000, null), cancel);
            var root = Json.DeserializeObject(response) as Dictionary<string, object>;
            if (root == null) throw new IOException("Invalid DeepL API response.");

            object trObj;
            if (!root.TryGetValue("translations", out trObj) || !(trObj is object[]))
                throw new IOException("Missing translations in DeepL response.");
            var arr = (object[])trObj;
            if (arr.Length != texts.Length)
                throw new IOException("DeepL returned mismatched translation count.");

            var result = new string[arr.Length];
            for (int i = 0; i < arr.Length; i++)
            {
                var entry = arr[i] as Dictionary<string, object>;
                object t;
                result[i] = (entry != null && entry.TryGetValue("text", out t) && t != null) ? t.ToString() : "";
            }
            return result;
        }

        internal static string BuildIndexedInputJson(string[] texts)
        {
            var map = new Dictionary<string, string>(texts.Length);
            for (int i = 0; i < texts.Length; i++)
                map[i.ToString()] = texts[i] ?? "";
            return Json.Serialize(map);
        }

        // Parses an LLM response as either an indexed JSON object {"0":"...", "1":"..."} (immune to element
        // shift/drop — tolerates isolated omitted keys without discarding the whole batch) or a fallback JSON array.
        internal static string[] ExtractIndexedTranslations(string raw, int expectedCount)
        {
            if (string.IsNullOrWhiteSpace(raw)) throw new IOException("Empty translation output.");
            string trimmed = raw.Trim();

            int objStart = trimmed.IndexOf('{');
            int objEnd = trimmed.LastIndexOf('}');
            if (objStart >= 0 && objEnd > objStart)
            {
                string objSlice = trimmed.Substring(objStart, objEnd - objStart + 1);
                try
                {
                    var dict = Json.DeserializeObject(objSlice) as Dictionary<string, object>;
                    if (dict != null && dict.Count > 0)
                    {
                        var result = new string[expectedCount];
                        int first = !dict.ContainsKey("0") && dict.ContainsKey(expectedCount.ToString()) ? 1 : 0; // 1부터 번호를 매긴 답
                        int matched = 0;
                        for (int i = 0; i < expectedCount; i++)
                        {
                            object val;
                            if (dict.TryGetValue((i + first).ToString(), out val) && val != null && !(val is System.Collections.ICollection))
                            {
                                result[i] = val.ToString();
                                matched++;
                            }
                            else
                            {
                                result[i] = "";
                            }
                        }
                        if (matched > 0 && (matched == expectedCount || matched * 10 >= expectedCount * 6))
                            return result;
                    }
                }
                catch { }
            }

            return ExtractJsonStringArray(trimmed, expectedCount);
        }

        internal static string[] ExtractJsonStringArray(string raw, int expectedCount)
        {
            if (string.IsNullOrWhiteSpace(raw)) throw new IOException("Empty translation output.");
            string trimmed = raw.Trim();
            int start = trimmed.IndexOf('[');
            int end = trimmed.LastIndexOf(']');
            if (start < 0 || end <= start)
                throw new IOException("Response did not contain a JSON array.");

            string slice = trimmed.Substring(start, end - start + 1);
            var arr = Json.DeserializeObject(slice) as object[];
            if (arr == null || arr.Length != expectedCount)
                throw new IOException("Translation array length mismatch.");

            var result = new string[arr.Length];
            for (int i = 0; i < arr.Length; i++)
                result[i] = arr[i] == null ? "" : arr[i].ToString();
            return result;
        }

        internal static string ExtractApiErrorMessage(string rawBody, int httpStatus)
        {
            string extracted = null;
            if (!string.IsNullOrWhiteSpace(rawBody))
            {
                try
                {
                    var root = Json.DeserializeObject(rawBody) as Dictionary<string, object>;
                    if (root != null)
                    {
                        object errObj;
                        if (root.TryGetValue("error", out errObj))
                        {
                            var errDict = errObj as Dictionary<string, object>;
                            if (errDict != null)
                            {
                                object msgObj;
                                if (errDict.TryGetValue("message", out msgObj) && msgObj != null)
                                    extracted = msgObj.ToString();
                            }
                            else if (errObj != null)
                            {
                                extracted = errObj.ToString();
                            }
                        }
                        if (string.IsNullOrWhiteSpace(extracted))
                        {
                            object msgObj;
                            if (root.TryGetValue("message", out msgObj) && msgObj != null)
                                extracted = msgObj.ToString();
                        }
                    }
                }
                catch { }
            }

            string clean = (extracted ?? rawBody ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
            while (clean.Contains("  ")) clean = clean.Replace("  ", " ");

            string lower = clean.ToLowerInvariant();
            if (lower.Contains("credit balance") || lower.Contains("prepayment credits") || httpStatus == 402)
                return string.Format("크레딧/결제 부족 ({0}): 플랫폼에서 크레딧 상태를 확인해 주세요. ({1})", httpStatus, Shorten(clean, 95));
            if (lower.Contains("api key not valid") || lower.Contains("api_key_invalid") || lower.Contains("invalid x-api-key") ||
                lower.Contains("authentication_error") || httpStatus == 401 || httpStatus == 403)
                return string.Format("API 키 오류 ({0}): 키를 다시 확인해 주세요. ({1})", httpStatus, Shorten(clean, 100));
            if (httpStatus == 404 || lower.Contains("not found"))
                return string.Format("모델을 찾을 수 없음 (404): '모델 조회'로 사용 가능한 모델을 선택해 주세요. ({0})", Shorten(clean, 90));
            if (httpStatus == 429 || lower.Contains("quota") || lower.Contains("resource_exhausted"))
                return string.Format("요청 한도 초과 (429): 무료 할당량 초과 또는 잠시 대기 필요 ({0})", Shorten(clean, 90));

            return httpStatus > 0
                ? string.Format("HTTP {0}: {1}", httpStatus, Shorten(clean, 140))
                : Shorten(clean, 140);
        }

        private static string Shorten(string text, int max)
        {
            if (string.IsNullOrEmpty(text)) return "";
            return text.Length <= max ? text : text.Substring(0, max) + "...";
        }

        private static string GetJson(string url, Dictionary<string, string> headers, int timeoutMs, CancellationToken cancel)
        {
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.Method = "GET";
            request.Timeout = timeoutMs;
            request.ReadWriteTimeout = timeoutMs;
            if (headers != null)
            {
                foreach (var pair in headers) request.Headers[pair.Key] = pair.Value;
            }
            return ExecuteRequest(request, null, cancel);
        }

        private static string PostJson(string url, string jsonBody, Dictionary<string, string> headers,
            int timeoutMs, CancellationToken cancel)
        {
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.Method = "POST";
            request.ContentType = "application/json; charset=utf-8";
            request.Timeout = timeoutMs;
            request.ReadWriteTimeout = timeoutMs;
            if (headers != null)
            {
                foreach (var pair in headers) request.Headers[pair.Key] = pair.Value;
            }
            return ExecuteRequest(request, Encoding.UTF8.GetBytes(jsonBody), cancel);
        }

        private static string ExecuteRequest(HttpWebRequest request, byte[] bodyBytes, CancellationToken cancel)
        {
            using (cancel.Register(delegate { try { request.Abort(); } catch { } }))
            using (new System.Threading.Timer(delegate { try { request.Abort(); } catch { } }, null, request.Timeout, Timeout.Infinite))
            {
                try
                {
                    // v6.0.4 잇는 중에 취소되거나 끊긴 것도 아래에서 함께 가려낸다(예전에는 취소가 'AI 고장'으로 세어졌다)
                    if (bodyBytes != null)
                    {
                        request.ContentLength = bodyBytes.Length;
                        using (Stream reqStream = request.GetRequestStream())
                            reqStream.Write(bodyBytes, 0, bodyBytes.Length);
                    }

                    using (var resp = (HttpWebResponse)request.GetResponse())
                    using (Stream respStream = resp.GetResponseStream())
                    using (var reader = new StreamReader(respStream, Encoding.UTF8))
                        return reader.ReadToEnd();
                }
                catch (WebException webError)
                {
                    if (cancel.IsCancellationRequested) throw new OperationCanceledException();
                    int status = 0;
                    string body = "";
                    var httpResp = webError.Response as HttpWebResponse;
                    if (httpResp != null)
                    {
                        status = (int)httpResp.StatusCode;
                        try
                        {
                            using (Stream errStream = httpResp.GetResponseStream())
                            using (var reader = new StreamReader(errStream, Encoding.UTF8))
                                body = reader.ReadToEnd();
                        }
                        catch { }
                    }
                    string detail = !string.IsNullOrWhiteSpace(body)
                        ? ExtractApiErrorMessage(body, status)
                        : webError.Message;
                    throw new IOException(detail, webError);
                }
            }
        }
    }
}
