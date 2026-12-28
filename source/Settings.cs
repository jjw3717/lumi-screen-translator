using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Lumi
{
    internal enum ModifierCombo
    {
        CtrlWin = 0,
        CtrlShift = 1,
        CtrlAlt = 2,
        AltShift = 3
    }

    internal static class ModifierInfo
    {
        internal const uint ModAlt = 0x0001;
        internal const uint ModControl = 0x0002;
        internal const uint ModShift = 0x0004;
        internal const uint ModWin = 0x0008;
        internal const uint ModNoRepeat = 0x4000;

        internal static uint ToWin32(ModifierCombo combo)
        {
            switch (combo)
            {
                case ModifierCombo.CtrlShift: return ModNoRepeat | ModControl | ModShift;
                case ModifierCombo.CtrlAlt: return ModNoRepeat | ModControl | ModAlt;
                case ModifierCombo.AltShift: return ModNoRepeat | ModAlt | ModShift;
                default: return ModNoRepeat | ModControl | ModWin;
            }
        }

        internal static string Label(ModifierCombo combo)
        {
            switch (combo)
            {
                case ModifierCombo.CtrlShift: return "Ctrl + Shift";
                case ModifierCombo.CtrlAlt: return "Ctrl + Alt";
                case ModifierCombo.AltShift: return "Alt + Shift";
                default: return "Ctrl + Windows";
            }
        }

        internal static string Format(ModifierCombo combo, Keys key)
        {
            if (key == Keys.None) return "사용 안 함";
            return Label(combo) + " + " + key.ToString();
        }
    }

    internal enum CodeExplainEngineMode
    {
        FollowGeneral = 0,
        OfflineAnalyzer = 1,
        ClaudeApi = 2,
        GeminiApi = 3,
        OllamaLocal = 4
    }

    internal enum TranslationDisplayMode
    {
        SinglePassFast = 0,
        OverviewCardThenRefine = 1,
        ProgressiveStreaming = 2
    }

    internal enum DwellRefineEngineMode
    {
        Off = 0,
        AutoBest = 1,
        GeminiApi = 2,
        ClaudeApi = 3,
        DeepLApi = 4,
        OllamaLocal = 5,
        OfflineHighQuality = 6
    }

    internal enum OverlayStyleMode
    {
        HarmonizedOriginal = 0,
        UnifiedReading = 1,
        StrictOriginal = 2
    }

    internal enum QuickPreset
    {
        FastLocal = 0,
        CustomUser = 1
    }

    // v5.3.45 2단계(멈춘 뒤 다시 읽기)에서 쓸 글자 읽기 엔진
    internal enum Stage2OcrChoice
    {
        SameAsStage1 = 0,     // 1단계와 같음(기본 · 예전 동작 그대로)
        TesseractBuiltIn = 1,
        PaddleXLocal = 2
    }

    internal sealed class Settings
    {
        private const string RunRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValueName = "LumiOverlay";
        internal const string DefaultExcluded =
            "KakaoTalk, Hwp, HwpViewer, KeePass, KeePassXC, 1Password, Bitwarden, Taskmgr, League of Legends, VALORANT-Win64-Shipping";

        internal ModifierCombo StartModifiers = ModifierCombo.CtrlWin;
        internal Keys StartKey = Keys.A;
        internal ModifierCombo StopModifiers = ModifierCombo.CtrlWin;
        internal Keys StopKey = Keys.S;
        internal ModifierCombo PeekModifiers = ModifierCombo.CtrlWin;
        // v5.3.33 영역 캡처 처음 단축키 Ctrl+Win+Z, 원문 보기(누르고 있기)는 Ctrl+Win+X 로 맞바꿈
        internal Keys PeekKey = Keys.X;
        internal ModifierCombo CaptureModifiers = ModifierCombo.CtrlWin;
        internal Keys CaptureKey = Keys.Z;
        // 단축키 배치 판. 2 = v5.3.33 배치(영역 Z·원문 X). 옛 설정 파일(값 없음)은 1 로 읽음.
        internal const int CurrentHotkeyLayout = 2;
        internal int HotkeyLayout = CurrentHotkeyLayout;
        internal int Interval = 150;
        internal int MaxFont = 48;
        internal int OverlayOpacity = 100;
        internal bool MatchOriginalStyle = true;
        internal OverlayStyleMode StyleMode = OverlayStyleMode.HarmonizedOriginal;
        internal bool UseOfflineEngine = true;
        internal bool BergamotHighQuality = false;
        internal TranslationBackendMode BackendMode = TranslationBackendMode.OfflineBergamot;
        internal CodeExplainEngineMode CodeExplainMode = CodeExplainEngineMode.FollowGeneral;
        internal string OllamaEndpoint = "http://127.0.0.1:11434";
        internal string OllamaModel = "qwen2.5:7b";
        internal string GeminiApiKey = "";
        internal string GeminiModel = "gemini-3.5-flash-lite";
        internal string DeepLApiKey = "";
        internal string ClaudeApiKey = "";
        internal string ClaudeModel = "claude-haiku-5-5";
        internal string ClaudeEffort = "low";
        internal OcrEngineMode OcrMode = OcrEngineMode.TesseractBuiltIn;
        // v5.3.45 2단계 글자 읽기 엔진. 기본은 1단계와 같음. 예전 설정 파일(값 없음)도 1단계와 같음으로 읽는다.
        internal Stage2OcrChoice Stage2OcrMode = Stage2OcrChoice.SameAsStage1;
        internal Stage2OcrChoice CustomStage2OcrMode = Stage2OcrChoice.SameAsStage1;
        // 2단계가 실제로 쓰는 글자 읽기 엔진
        internal OcrEngineMode EffectiveStage2OcrMode
        {
            get
            {
                if (Stage2OcrMode == Stage2OcrChoice.TesseractBuiltIn) return OcrEngineMode.TesseractBuiltIn;
                if (Stage2OcrMode == Stage2OcrChoice.PaddleXLocal) return OcrEngineMode.PaddleXLocal;
                return OcrMode;
            }
        }
        // 2단계(멈춘 뒤 정밀 번역)가 도는 설정인가
        internal bool Stage2Active
        {
            get { return DwellRefineMode != DwellRefineEngineMode.Off || DisplayMode == TranslationDisplayMode.OverviewCardThenRefine; }
        }
        // PP-OCR 로 글자를 읽는 단계가 하나라도 있는가(프로그램을 미리 켜 둘지 정할 때 씀)
        internal bool UsesPaddleOcr
        {
            get { return OcrMode == OcrEngineMode.PaddleXLocal || (Stage2Active && EffectiveStage2OcrMode == OcrEngineMode.PaddleXLocal); }
        }
        internal TranslationDisplayMode DisplayMode = TranslationDisplayMode.SinglePassFast;
        internal DwellRefineEngineMode DwellRefineMode = DwellRefineEngineMode.OfflineHighQuality; // 기본은 PC 안에서만 (외부 전송 없음)
        // v5.3.46 단계 켜고 끄기. 1단계 = Stage1Enabled, 2단계 = DwellRefineMode 가 Off 가 아님.
        //  1단계만: 빠른 번역만 / 둘 다: 빠른 번역 뒤 정밀 번역 / 2단계만: 새 화면을 처음부터 정밀하게 읽고 번역(1단계 건너뜀)
        //  예전 설정 파일(값 없음)은 1단계 켬으로 읽는다. 둘 다 끌 수는 없다(NormalizeStages).
        internal bool Stage1Enabled = true;
        internal bool CustomStage1Enabled = true;
        // 2단계를 껐다가 다시 켤 때 되돌릴 정밀 번역 엔진(끄기 직전 값). 값이 없으면 예전 빠른 단추와 같은 '자동 선택'.
        internal DwellRefineEngineMode LastDwellRefineMode = DwellRefineEngineMode.AutoBest;
        internal bool Stage2Enabled { get { return DwellRefineMode != DwellRefineEngineMode.Off; } }
        // 2단계만: 새 화면을 1단계 없이 처음부터 정밀하게 읽고 번역한다
        internal bool Stage2Only { get { return !Stage1Enabled && DwellRefineMode != DwellRefineEngineMode.Off; } }
        internal void NormalizeStages()
        {
            if (!Stage1Enabled && DwellRefineMode == DwellRefineEngineMode.Off) Stage1Enabled = true;
        }
        // 단계 체크를 바꾼다. 둘 다 끄는 요청은 받지 않는다. 바뀐 것이 있으면 true.
        internal bool SetStages(bool stage1, bool stage2)
        {
            if (!stage1 && !stage2) return false;
            bool changed = false;
            if (Stage1Enabled != stage1) { Stage1Enabled = stage1; changed = true; }
            if (stage2 != Stage2Enabled)
            {
                if (stage2)
                {
                    DwellRefineMode = LastDwellRefineMode == DwellRefineEngineMode.Off ? DwellRefineEngineMode.AutoBest : LastDwellRefineMode;
                }
                else
                {
                    LastDwellRefineMode = DwellRefineMode;
                    DwellRefineMode = DwellRefineEngineMode.Off;
                }
                changed = true;
            }
            return changed;
        }
        // 화면을 멈춘 뒤 정밀 번역을 시작할 때까지 기다리는 시간. 1.5초 → 1.0초 (2026-11-29, 정밀 번역 5초 안 목표)
        internal int DwellRefineDelayMs = 1000;
        internal bool IgnoreMicroChangesWhenSettled = true;
        internal bool ShowStatusWidget = true;
        internal bool SmoothOverlayFade = true;
        internal bool UseUiAutomation = true;
        internal bool SkipCodeAndKorean = true;
        // v5.3.33 폴더 창·파일 열기/저장 창의 폴더·파일 이름은 번역하지 않음
        internal bool SkipFileNames = true;
        // v5.3.37 자신 없는 줄·작은 줄만 진하게·크게 다시 읽기(②③, 기본 켬), 그래도 흐린 줄은 PP-OCR 로 한 번 더(①, 기본 끔)
        internal bool RereadWeakLines = true;
        internal bool RereadWithPaddle = false;
        // v5.3.38 Bergamot 번역기를 몇 개 동시에 돌릴지. 0 = 자동(코어 수·메모리로 정함), 1 = 예전 방식(하나만), 2~6 = 정한 개수
        internal int TranslateWorkers = 0;
        // v5.3.39 흐린·작은 줄 다시 읽기(②③)에 Tesseract 엔진을 몇 개 쓸지. 0 = 자동(코어 수·메모리로 정함), 1 = 예전 방식(하나로 차례로), 2~8 = 정한 개수
        internal int OcrWorkers = 0;
        // v5.3.39 나눠 읽어 남는 시간에 더 많은 줄을 다시 읽을지. 기본 끔(예전과 같은 줄만 다시 읽고 시간만 줄임). 켜면 화면에 따라 결과가 예전과 달라짐
        internal bool RereadFillBudget = false;
        // v5.3.40 정밀 읽기: PP-OCR 과 내장 Tesseract 를 함께 돌려 맞춰 보고, 다르게 읽은 낱말만 꼼꼼히 다시 읽어 고른다.
        //  끄면 예전 방식과 완전히 같다. 기본값의 근거는 사용법.md v5.3.40 절의 측정표 참고.
        internal bool PreciseRead = DefaultPreciseRead;
        internal const bool DefaultPreciseRead = true;
        // v5.3.43 흔들린 글자 재번역 막기: 띄어쓰기·대소문자·I/l/1·문장부호만 다르게 읽힌 줄은 예전 번역을 그대로 씀 (숫자가 다르면 늘 새로 번역)
        internal bool OcrJitterGuard = true;
        // v5.3.43 앱마다 영역 기억: 영역 캡처 상자를 '프로그램 이름 + 창 크기'별로 기억해 다음 영역 캡처 때 미리 보여 줌
        internal bool RememberRegions = true;
        // v6.0.3 지난 영역에서 바로 번역을 시작한 뒤, 마우스로 끌어 영역을 바꿀 수 있는 시간 (0.5초~5초)
        internal const int MinRegionAdjustMs = 500;
        internal const int MaxRegionAdjustMs = 5000;
        internal int RegionAdjustMs = 2000;
        // v5.3.40 2단계(정밀 번역) 때 화면 전체를 고정밀 모델(tessdata\best)로 다시 읽기. 예전에는 모델 파일이 있으면 저절로 켜졌으나,
        //  이제 모델 파일을 함께 넣으므로 설정으로만 켠다(기본 끔 = 예전에 파일이 없던 PC 와 같은 동작). 정밀 읽기를 켜면 쓰이지 않는다.
        internal bool BestOcrStage2 = false;
        // v5.3.44 초고속 1단계: 새 화면은 무거운 읽기를 빼고 여러 코어로 나눠 읽어 개략 번역을 먼저 띄우고,
        //  멈춘 뒤(정밀 번역 대기 시간) 2단계가 같은 자리를 다시 찍어 정밀하게 읽고 번역해 바꾼다.
        //  v5.3.46 2단계가 꺼져 있어도 쓴다(1단계만 = 개략 번역만 표시). 1단계를 끄면(2단계만) 쓰지 않는다.
        //  새로 설치하면 켜짐, 예전 설정 파일(값 없음)은 꺼짐으로 읽는다.
        internal bool UltraFastStage1 = true;
        internal bool StartMinimized = false;
        internal bool AutoStart = false;
        internal string ExcludedProcesses = DefaultExcluded;
        // v6.1.0 업데이트를 받아 오는 공개 저장소. settings.txt 에 다른 주소가 적혀 있으면 그 주소를 쓴다.
        internal const string DefaultGitHubRepo = "jjw3717/lumi-screen-translator";
        internal string GitHubRepo = DefaultGitHubRepo;
        internal string GitHubToken = "";
        internal bool AutoCheckUpdate = true;
        // v5.3.44 새로 설치하면 '초고속 로컬' 묶음이 기본. 예전 설정 파일(값 없음)은 '사용자 설정'으로 읽는다.
        internal QuickPreset ActivePreset = QuickPreset.FastLocal;
        internal bool HasCustomPreset = false;
        internal bool CustomUltraFastStage1 = false;
        internal OcrEngineMode CustomOcrMode = OcrEngineMode.PaddleXLocal;
        internal bool CustomUseUiAutomation = true;
        internal TranslationBackendMode CustomBackendMode = TranslationBackendMode.ArgosLocal;
        internal bool CustomBergamotHighQuality = false;
        internal DwellRefineEngineMode CustomDwellRefineMode = DwellRefineEngineMode.AutoBest;
        internal TranslationDisplayMode CustomDisplayMode = TranslationDisplayMode.SinglePassFast;
        internal OverlayStyleMode CustomStyleMode = OverlayStyleMode.HarmonizedOriginal;

        internal void CaptureCustomPresetSnapshot()
        {
            HasCustomPreset = true;
            CustomOcrMode = OcrMode;
            CustomUseUiAutomation = UseUiAutomation;
            CustomBackendMode = BackendMode;
            CustomBergamotHighQuality = BergamotHighQuality;
            CustomDwellRefineMode = DwellRefineMode;
            CustomDisplayMode = DisplayMode;
            CustomStyleMode = StyleMode;
            CustomUltraFastStage1 = UltraFastStage1;
            CustomStage2OcrMode = Stage2OcrMode;
            CustomStage1Enabled = Stage1Enabled;
        }

        // 초고속 1단계가 실제로 도는가: 1단계가 켜져 있고 표시 방식이 '빠른 전체'일 때만
        //  v5.3.46 2단계가 꺼져 있어도 돈다(1단계만 = 개략 번역만). v5.3.45 까지는 2단계가 켜져 있어야 돌았다.
        internal bool UltraFastActive
        {
            get
            {
                return UltraFastStage1 && Stage1Enabled &&
                    DisplayMode == TranslationDisplayMode.SinglePassFast;
            }
        }

        // v5.3.44 '초고속 로컬' 묶음 설정: PC 안에서만. 1단계 = 초고속 개략 번역, 2단계 = 다시 찍어 정밀 읽기 + 고품질 번역.
        //  paddleReady·argosReady: PP-OCR·Argos 가 이 PC 에 준비돼 있는가(없으면 내장 엔진을 쓴다)
        internal void ApplyFastLocalPreset(bool paddleReady, bool argosReady)
        {
            if (ActivePreset != QuickPreset.FastLocal) CaptureCustomPresetSnapshot();
            OcrMode = FastLocalOcrMode(paddleReady);
            Stage2OcrMode = FastLocalStage2OcrMode;
            DisplayMode = TranslationDisplayMode.SinglePassFast;
            IgnoreMicroChangesWhenSettled = true;
            MatchOriginalStyle = true;
            StyleMode = OverlayStyleMode.HarmonizedOriginal;
            DwellRefineMode = DwellRefineEngineMode.OfflineHighQuality;
            // 번역은 내장 Bergamot: 시간을 잰 것이 이 조합이다(번역기 여러 개로 나눠 번역). Argos 는 이 방식에서 재지 않았다.
            BackendMode = TranslationBackendMode.OfflineBergamot;
            BergamotHighQuality = false;
            UltraFastStage1 = true;
            Stage1Enabled = true; // v5.3.46 묶음 설정은 두 단계를 모두 켠다
            ActivePreset = QuickPreset.FastLocal;
        }

        // '초고속 로컬'이 쓰는 글자 읽기 엔진 (근거: 사용법.md v6.0.0 절의 PP-OCRv4 측정표)
        //  개략 읽기는 내장 Tesseract 를 띠로 나눠 여러 코어로 읽는 쪽이 빠르다. PP-OCR 이 있어도 Tesseract 를 쓴다.
        //  v6.0.0 (2026-12-03, 65화면 1920×1040): 초고속 읽기 평균 0.24초(최대 0.43초), PP-OCR 혼자 읽기 평균 0.90초(최대 1.94초).
        //  (PP-OCR 손질 전 값 — v5.3.44, 2026-12-02 실제 화면 8곳: Tesseract 0.23~0.60초, PP-OCR 0.66~1.83초)
        internal static OcrEngineMode FastLocalOcrMode(bool paddleReady)
        {
            return OcrEngineMode.TesseractBuiltIn;
        }

        // v5.3.45 '초고속 로컬'의 2단계 글자 읽기 엔진 (근거: 사용법.md v6.0.0 절의 PP-OCRv4 측정표)
        //  v6.0.0 (2026-12-03, 65화면): PP-OCR 혼자 읽기는 영어 화면에서 내장 정밀 읽기보다 빠르고(평균 1.21초 ↔ 0.90초)
        //  정확하지만(영어 58화면 틀린 글자 1,958자 ↔ 1,446자), 영어가 아닌 줄은 읽지 못해 묻기 뒤 전체 결과가 내장 쪽보다 나쁘다(167자 ↔ 239자).
        //  그래서 묶음 설정은 바꾸지 않는다. 쓰고 싶으면 설정 창에서 따로 고른다.
        //  (PP-OCR 손질 전 값 — v5.3.45: 2단계 시간 2.61초 ↔ 2.58초, 정답 낱말 92.7% → 94.3%. 지금 엔진과는 맞지 않는다)
        internal const Stage2OcrChoice FastLocalStage2OcrMode = Stage2OcrChoice.SameAsStage1;

        // v6.0.4 시작 화면·트레이에서 스타일이나 단계 하나만 바꿨을 때. '초고속 로컬'을 쓰는 중이고 따로 맞춰 둔
        //  '사용자 설정'이 있으면 그 묶음은 건드리지 않는다(예전에는 이 한 번으로 맞춰 둔 엔진·스타일이 덮여 사라졌다).
        internal void NoteQuickChange()
        {
            if (ActivePreset == QuickPreset.FastLocal && HasCustomPreset) return;
            ActivePreset = QuickPreset.CustomUser;
            CaptureCustomPresetSnapshot();
        }

        internal void RestoreCustomPresetSnapshot()
        {
            if (HasCustomPreset)
            {
                OcrMode = CustomOcrMode;
                UseUiAutomation = CustomUseUiAutomation;
                BackendMode = CustomBackendMode;
                BergamotHighQuality = CustomBergamotHighQuality;
                DwellRefineMode = CustomDwellRefineMode;
                DisplayMode = CustomDisplayMode;
                StyleMode = CustomStyleMode;
                UltraFastStage1 = CustomUltraFastStage1;
                Stage2OcrMode = CustomStage2OcrMode;
                Stage1Enabled = CustomStage1Enabled;
            }
            else
            {
                Stage1Enabled = true;
                Stage2OcrMode = Stage2OcrChoice.SameAsStage1;
                StyleMode = OverlayStyleMode.HarmonizedOriginal;
                DisplayMode = TranslationDisplayMode.SinglePassFast;
                DwellRefineMode = DwellRefineEngineMode.AutoBest;
                UltraFastStage1 = false;
            }
            MatchOriginalStyle = true;
            ActivePreset = QuickPreset.CustomUser;
            NormalizeStages();
        }

        // v6.0.4 화면을 찍는 스레드에서도 부르므로, 적은 글과 그 목록을 한 묶음으로 바꿔 끼운다
        private sealed class ExcludedNames
        {
            internal readonly string Source;
            internal readonly HashSet<string> Names;

            internal ExcludedNames(string source, HashSet<string> names) { Source = source; Names = names; }
        }
        private volatile ExcludedNames excludedCache;

        internal BackendConfig ToBackendConfig()
        {
            return new BackendConfig
            {
                Mode = BackendMode,
                BergamotHighQuality = BergamotHighQuality,
                OllamaEndpoint = OllamaEndpoint,
                OllamaModel = OllamaModel,
                GeminiApiKey = GeminiApiKey,
                GeminiModel = GeminiModel,
                DeepLApiKey = DeepLApiKey,
                ClaudeApiKey = ClaudeApiKey,
                ClaudeModel = ClaudeModel,
                ClaudeEffort = ClaudeEffort
            };
        }

        // Stage 1 fast draft backend: when 2-stage dwell refinement is enabled, always use a fast local engine (beam=1)
        // for instant single-pass display; when 2-stage is OFF, use the user's selected general backend directly.
        internal BackendConfig ToStage1BackendConfig(string engineDirectory)
        {
            BackendConfig cfg = ToBackendConfig();
            if (DwellRefineMode == DwellRefineEngineMode.Off)
                return cfg;

            if (cfg.Mode == TranslationBackendMode.ArgosLocal)
            {
                cfg.BergamotHighQuality = false;
                return cfg;
            }
            if (cfg.Mode == TranslationBackendMode.OfflineBergamot)
            {
                cfg.BergamotHighQuality = false;
                return cfg;
            }

            bool argosReady = !string.IsNullOrEmpty(engineDirectory) && OfflineEngine.IsArgosAvailable(engineDirectory);
            cfg.Mode = argosReady ? TranslationBackendMode.ArgosLocal : TranslationBackendMode.OfflineBergamot;
            cfg.BergamotHighQuality = false;
            return cfg;
        }

        // Stage 2 ordered candidate list for dwell refinement (empty when disabled).
        // In AutoBest mode, returns every configured high-accuracy backend in priority order followed by
        // offline HQ (beam=2), so a 401/403/429 error on one provider seamlessly falls through to the next.
        // 설정 창에 직접 입력한 키가 있는지 (환경변수는 보지 않음)
        private bool HasExplicitKeyFor(TranslationBackendMode mode)
        {
            switch (mode)
            {
                case TranslationBackendMode.GeminiApi: return !string.IsNullOrWhiteSpace(GeminiApiKey);
                case TranslationBackendMode.ClaudeApi: return !string.IsNullOrWhiteSpace(ClaudeApiKey);
                case TranslationBackendMode.DeepLApi: return !string.IsNullOrWhiteSpace(DeepLApiKey);
                default: return false; // Ollama 등은 자동 선택에서 빼고, 사용자가 직접 고를 때만 씀
            }
        }

        internal List<BackendConfig> GetDwellRefineCandidates(string engineDirectory = null)
        {
            var list = new List<BackendConfig>();
            if (DwellRefineMode == DwellRefineEngineMode.Off) return list;

            Action<BackendConfig> addUnique = delegate(BackendConfig cand)
            {
                if (cand == null) return;
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i].Mode == cand.Mode && list[i].BergamotHighQuality == cand.BergamotHighQuality)
                        return;
                }
                list.Add(cand);
            };

            switch (DwellRefineMode)
            {
                case DwellRefineEngineMode.GeminiApi:
                    {
                        BackendConfig c = ToBackendConfig();
                        c.Mode = TranslationBackendMode.GeminiApi;
                        if (TranslationBackends.IsConfigured(c)) addUnique(c);
                    }
                    break;
                case DwellRefineEngineMode.ClaudeApi:
                    {
                        BackendConfig c = ToBackendConfig();
                        c.Mode = TranslationBackendMode.ClaudeApi;
                        if (TranslationBackends.IsConfigured(c)) addUnique(c);
                    }
                    break;
                case DwellRefineEngineMode.DeepLApi:
                    {
                        BackendConfig c = ToBackendConfig();
                        c.Mode = TranslationBackendMode.DeepLApi;
                        if (TranslationBackends.IsConfigured(c)) addUnique(c);
                    }
                    break;
                case DwellRefineEngineMode.OllamaLocal:
                    {
                        BackendConfig c = ToBackendConfig();
                        c.Mode = TranslationBackendMode.OllamaLocal;
                        if (TranslationBackends.IsConfigured(c)) addUnique(c);
                    }
                    break;
                case DwellRefineEngineMode.AutoBest:
                    {
                        BackendConfig general = ToBackendConfig();
                        if (BackendMode != TranslationBackendMode.OfflineBergamot &&
                            BackendMode != TranslationBackendMode.ArgosLocal &&
                            TranslationBackends.IsConfigured(general))
                            addUnique(general);

                        TranslationBackendMode[] order =
                        {
                            TranslationBackendMode.GeminiApi,
                            TranslationBackendMode.ClaudeApi,
                            TranslationBackendMode.DeepLApi,
                            TranslationBackendMode.OllamaLocal
                        };
                        for (int i = 0; i < order.Length; i++)
                        {
                            // 자동 선택은 사용자가 설정 창에 직접 넣은 API 키만 인정한다.
                            // (환경변수에 키가 있다는 이유만으로, 또는 Ollama 기본 주소만으로
                            //  화면 글을 밖으로 보내지 않는다. 직접 고른 엔진은 위 general 에서 이미 들어감)
                            if (!HasExplicitKeyFor(order[i])) continue;
                            BackendConfig probe = ToBackendConfig();
                            probe.Mode = order[i];
                            if (TranslationBackends.IsConfigured(probe)) addUnique(probe);
                        }
                    }
                    break;
            }

            // Always append beam=2 high-quality local offline engine as final guaranteed fallback.
            // Respect explicit OfflineBergamot choice when OfflineHighQuality is selected.
            bool preferArgos = BackendMode == TranslationBackendMode.ArgosLocal ||
                (BackendMode != TranslationBackendMode.OfflineBergamot &&
                 !string.IsNullOrEmpty(engineDirectory) &&
                 OfflineEngine.IsArgosAvailable(engineDirectory));
            BackendConfig offlineHq = ToBackendConfig();
            offlineHq.Mode = preferArgos ? TranslationBackendMode.ArgosLocal : TranslationBackendMode.OfflineBergamot;
            offlineHq.BergamotHighQuality = true;
            addUnique(offlineHq);
            return list;
        }

        // Stage 2 high-accuracy dwell refinement primary backend (returns null when disabled).
        internal BackendConfig ToDwellRefineBackendConfig(string engineDirectory = null)
        {
            List<BackendConfig> candidates = GetDwellRefineCandidates(engineDirectory);
            return candidates.Count > 0 ? candidates[0] : null;
        }

        internal BackendConfig ToCodeExplainBackendConfig()
        {
            BackendConfig cfg = ToBackendConfig();
            switch (CodeExplainMode)
            {
                case CodeExplainEngineMode.OfflineAnalyzer:
                    cfg.Mode = TranslationBackendMode.OfflineBergamot;
                    break;
                case CodeExplainEngineMode.ClaudeApi:
                    cfg.Mode = TranslationBackendMode.ClaudeApi;
                    break;
                case CodeExplainEngineMode.GeminiApi:
                    cfg.Mode = TranslationBackendMode.GeminiApi;
                    break;
                case CodeExplainEngineMode.OllamaLocal:
                    cfg.Mode = TranslationBackendMode.OllamaLocal;
                    break;
            }
            return cfg;
        }

        internal Settings Clone()
        {
            return new Settings
            {
                StartModifiers = StartModifiers,
                StartKey = StartKey,
                StopModifiers = StopModifiers,
                StopKey = StopKey,
                PeekModifiers = PeekModifiers,
                PeekKey = PeekKey,
                CaptureModifiers = CaptureModifiers,
                CaptureKey = CaptureKey,
                Interval = Interval,
                MaxFont = MaxFont,
                OverlayOpacity = OverlayOpacity,
                MatchOriginalStyle = MatchOriginalStyle,
                StyleMode = StyleMode,
                UseOfflineEngine = UseOfflineEngine,
                BergamotHighQuality = BergamotHighQuality,
                BackendMode = BackendMode,
                CodeExplainMode = CodeExplainMode,
                OllamaEndpoint = OllamaEndpoint,
                OllamaModel = OllamaModel,
                GeminiApiKey = GeminiApiKey,
                GeminiModel = GeminiModel,
                DeepLApiKey = DeepLApiKey,
                ClaudeApiKey = ClaudeApiKey,
                ClaudeModel = ClaudeModel,
                ClaudeEffort = ClaudeEffort,
                OcrMode = OcrMode,
                Stage2OcrMode = Stage2OcrMode,
                CustomStage2OcrMode = CustomStage2OcrMode,
                DisplayMode = DisplayMode,
                DwellRefineMode = DwellRefineMode,
                DwellRefineDelayMs = DwellRefineDelayMs,
                IgnoreMicroChangesWhenSettled = IgnoreMicroChangesWhenSettled,
                ShowStatusWidget = ShowStatusWidget,
                SmoothOverlayFade = SmoothOverlayFade,
                UseUiAutomation = UseUiAutomation,
                SkipCodeAndKorean = SkipCodeAndKorean,
                SkipFileNames = SkipFileNames,
                RereadWeakLines = RereadWeakLines,
                RereadWithPaddle = RereadWithPaddle,
                TranslateWorkers = TranslateWorkers,
                OcrWorkers = OcrWorkers,
                RereadFillBudget = RereadFillBudget,
                PreciseRead = PreciseRead,
                OcrJitterGuard = OcrJitterGuard,
                RememberRegions = RememberRegions,
                RegionAdjustMs = RegionAdjustMs,
                BestOcrStage2 = BestOcrStage2,
                UltraFastStage1 = UltraFastStage1,
                CustomUltraFastStage1 = CustomUltraFastStage1,
                Stage1Enabled = Stage1Enabled,
                CustomStage1Enabled = CustomStage1Enabled,
                LastDwellRefineMode = LastDwellRefineMode,
                StartMinimized = StartMinimized,
                AutoStart = AutoStart,
                ExcludedProcesses = ExcludedProcesses,
                GitHubRepo = GitHubRepo,
                GitHubToken = GitHubToken,
                AutoCheckUpdate = AutoCheckUpdate,
                ActivePreset = ActivePreset,
                HasCustomPreset = HasCustomPreset,
                CustomOcrMode = CustomOcrMode,
                CustomUseUiAutomation = CustomUseUiAutomation,
                CustomBackendMode = CustomBackendMode,
                CustomBergamotHighQuality = CustomBergamotHighQuality,
                CustomDwellRefineMode = CustomDwellRefineMode,
                CustomDisplayMode = CustomDisplayMode,
                CustomStyleMode = CustomStyleMode
            };
        }

        internal bool IsProcessExcluded(string processName)
        {
            if (string.IsNullOrWhiteSpace(processName)) return false;
            return ExcludedNameSet().Contains(processName.Trim());
        }

        // v6.0.4 그 창의 프로그램이 번역 제외 앱인가. v6.0.3 까지는 스토어 앱이 모두 ApplicationFrameHost 로 적혔으므로,
        //  목록에 그 이름이 있으면 전처럼 스토어 앱을 모두 뺀다.
        internal bool IsWindowExcluded(IntPtr window, string processName)
        {
            return IsProcessExcluded(processName) || (IsProcessExcluded(Native.StoreFrameName) && Native.IsStoreFrame(window));
        }

        internal bool AddExcludedProcess(string processName)
        {
            if (string.IsNullOrWhiteSpace(processName)) return false;
            string clean = processName.Trim();
            if (IsProcessExcluded(clean)) return false;
            ExcludedProcesses = string.IsNullOrWhiteSpace(ExcludedProcesses)
                ? clean
                : ExcludedProcesses.Trim().TrimEnd(',') + ", " + clean;
            return true;
        }

        private HashSet<string> ExcludedNameSet()
        {
            string source = ExcludedProcesses ?? "";
            ExcludedNames known = excludedCache;
            if (known != null && known.Source == source) return known.Names;
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string raw in source.Split(new[] { ',', ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string item = raw.Trim();
                if (item.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    item = item.Substring(0, item.Length - 4);
                if (item.Length > 0) set.Add(item);
            }
            excludedCache = new ExcludedNames(source, set);
            return set;
        }

        internal static string ResolveDataDirectory(string appDirectory, string fallback = null)
        {
            if (fallback == null) fallback = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lumi");
            if (IsDirectoryWritable(appDirectory))
            {
                BringData(fallback, appDirectory);
                return appDirectory;
            }
            try { Directory.CreateDirectory(fallback); }
            catch { return appDirectory; }
            BringData(appDirectory, fallback);
            return fallback;
        }

        // v6.0.4 루미 폴더를 쓸 수 없는 곳(Program Files 등)에서 쓸 수 있는 곳으로, 또는 거꾸로 옮기면 설정을 두는 자리가 바뀐다.
        //  새 자리에 쓴 자취가 없으면 쓰던 것을 베껴 온다. 예전에는 설정·사전·번역 기억이 모두 사라진 것처럼 보였다.
        internal static void BringData(string from, string to)
        {
            string[] kept = { RegionMemory.FileName, "translation-cache.tsv", "settings.txt" };
            try
            {
                if (kept.Any(name => File.Exists(Path.Combine(to, name)))) return;
                foreach (string name in new[] { "user-phrases.tsv", Glossary.UserFileName }.Concat(kept))
                {
                    string old = Path.Combine(from, name), now = Path.Combine(to, name);
                    // 한 파일을 다른 프로그램이 잡고 있어도 나머지는 가져온다. settings.txt 가 마지막이다
                    for (int attempt = 0; attempt < 5; attempt++)
                        try
                        {
                            // 설명 줄만 있는 견본은 바꿔도 되지만, 적어 둔 것이 있는 사전은 그대로 둔다
                            if (!File.Exists(old) || (File.Exists(now) && PhraseBook.ReadUserLines(now).Any(l => l.Trim().Length > 0 && !l.TrimStart().StartsWith("#")))) break;
                            if (File.Exists(now)) File.SetAttributes(now, FileAttributes.Normal);
                            File.Copy(old, now, true);
                            File.SetAttributes(now, FileAttributes.Normal);
                            break;
                        }
                        catch { System.Threading.Thread.Sleep(120); }
                }
            }
            catch { } // 베끼지 못하면 예전처럼 기본값으로 시작한다
        }

        internal static bool IsDirectoryWritable(string directory)
        {
            try
            {
                string probe = Path.Combine(directory, ".lumi-write-test-" + Guid.NewGuid().ToString("N"));
                using (FileStream stream = File.Create(probe, 1, FileOptions.DeleteOnClose)) { }
                return true;
            }
            catch { return false; }
        }

        // v6.0.4 있는데 읽지 못한 설정 파일들(백신·동기화 프로그램이 잡고 있음 등). 기본값으로 시작한 채 저장하면
        //  쓰던 설정이 통째로 사라지므로, 처음 저장하기 전에 그 파일을 settings.txt.bak 으로 남긴다.
        private static readonly HashSet<string> unreadFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        internal static bool CouldNotRead(string path)
        {
            lock (unreadFiles) return unreadFiles.Contains(Path.GetFullPath(path));
        }

        private static string[] ReadLinesPatiently(string path)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    string[] lines = File.ReadAllLines(path, Encoding.UTF8);
                    lock (unreadFiles) unreadFiles.Remove(Path.GetFullPath(path));
                    return lines;
                }
                catch (Exception)
                {
                    if (attempt >= 4)
                    {
                        lock (unreadFiles) unreadFiles.Add(Path.GetFullPath(path));
                        return null;
                    }
                }
                System.Threading.Thread.Sleep(120);
            }
        }

        internal static Settings Load(string path)
        {
            var settings = new Settings();
            settings.AutoStart = ReadAutoStart();
            if (!File.Exists(path)) return settings;
            string[] lines = ReadLinesPatiently(path);
            if (lines == null || lines.Length == 0) return settings;

            // v5.3.44 쓰던 설정 파일은 저절로 초고속 로컬로 바뀌지 않게 한다: 값이 없으면 예전 기본(사용자 설정·초고속 1단계 끔)으로 읽는다
            settings.UltraFastStage1 = false;
            settings.ActivePreset = QuickPreset.CustomUser;

            // Modern key=value format (v5+)
            if (lines.Any(line => line.StartsWith("version=", StringComparison.OrdinalIgnoreCase)))
            {
                bool hasStyleMode = false;
                bool hasStage1Key = false;
                settings.HotkeyLayout = 1;
                foreach (string raw in lines)
                {
                    int sep = raw.IndexOf('=');
                    if (sep <= 0) continue;
                    string key = raw.Substring(0, sep).Trim().ToLowerInvariant();
                    string val = raw.Substring(sep + 1).Trim();
                    if (key == "stylemode") hasStyleMode = true;
                    if (key == "stage1enabled") hasStage1Key = true;
                    ParseKeyValue(settings, key, val);
                }
                // v5.3.46 예전 설정 파일(stage1Enabled 없음): '초고속 1단계 켬 + 2단계 끔'은 그때 초고속으로 돌지 않았다.
                //  업데이트 뒤에도 똑같이 돌도록 초고속 1단계 값을 끈다(보통 읽기 그대로).
                if (!hasStage1Key)
                {
                    if (settings.UltraFastStage1 && settings.DwellRefineMode == DwellRefineEngineMode.Off) settings.UltraFastStage1 = false;
                    if (settings.CustomUltraFastStage1 && settings.CustomDwellRefineMode == DwellRefineEngineMode.Off) settings.CustomUltraFastStage1 = false;
                }
                settings.NormalizeStages();
                if (!hasStyleMode && !settings.MatchOriginalStyle)
                    settings.StyleMode = OverlayStyleMode.UnifiedReading;
                MigrateHotkeyLayout(settings);
                if (settings.StopKey != Keys.None &&
                    settings.StartModifiers == settings.StopModifiers && settings.StartKey == settings.StopKey)
                {
                    settings.StartModifiers = ModifierCombo.CtrlWin;
                    settings.StartKey = Keys.A;
                    settings.StopModifiers = ModifierCombo.CtrlWin;
                    settings.StopKey = Keys.S;
                }
                return settings;
            }

            // Legacy v2/v3 positional format compatibility
            if (lines.Length < 4) return settings;
            Keys start, stop;
            int interval, font;
            if (lines.Length >= 5 && (lines[4] == "win-v2" || lines[4] == "win-v3") &&
                Enum.TryParse(lines[0], out start) && start >= Keys.A && start <= Keys.Z &&
                Enum.TryParse(lines[1], out stop) && stop >= Keys.A && stop <= Keys.Z && start != stop)
            {
                settings.StartKey = start;
                settings.StopKey = stop;
            }
            if (int.TryParse(lines[2], out interval) && interval >= 250 && interval <= 2000) settings.Interval = interval;
            if (int.TryParse(lines[3], out font) && font >= 12 && font <= 36) settings.MaxFont = font;
            bool useOfflineEngine;
            if (lines.Length >= 6 && lines[4] == "win-v3" && bool.TryParse(lines[5], out useOfflineEngine))
                settings.UseOfflineEngine = useOfflineEngine;
            return settings;
        }

        private static void ParseKeyValue(Settings s, string key, string val)
        {
            ModifierCombo mod;
            Keys parsedKey;
            int num;
            bool flag;
            switch (key)
            {
                case "startmodifiers":
                    if (Enum.TryParse(val, true, out mod)) s.StartModifiers = mod;
                    break;
                case "startkey":
                    if (Enum.TryParse(val, true, out parsedKey) && parsedKey >= Keys.A && parsedKey <= Keys.Z) s.StartKey = parsedKey;
                    break;
                case "stopmodifiers":
                    if (Enum.TryParse(val, true, out mod)) s.StopModifiers = mod;
                    break;
                case "stopkey":
                    if (Enum.TryParse(val, true, out parsedKey) && (parsedKey == Keys.None || (parsedKey >= Keys.A && parsedKey <= Keys.Z)))
                        s.StopKey = parsedKey;
                    break;
                case "peekmodifiers":
                    if (Enum.TryParse(val, true, out mod)) s.PeekModifiers = mod;
                    break;
                case "peekkey":
                    if (Enum.TryParse(val, true, out parsedKey) && (parsedKey == Keys.None || (parsedKey >= Keys.A && parsedKey <= Keys.Z)))
                        s.PeekKey = parsedKey;
                    break;
                case "capturemodifiers":
                    if (Enum.TryParse(val, true, out mod)) s.CaptureModifiers = mod;
                    break;
                case "capturekey":
                    if (Enum.TryParse(val, true, out parsedKey) && (parsedKey == Keys.None || (parsedKey >= Keys.A && parsedKey <= Keys.Z)))
                        s.CaptureKey = parsedKey;
                    break;
                case "hotkeylayout":
                    if (int.TryParse(val, out num) && num >= 1 && num <= 99) s.HotkeyLayout = num;
                    break;
                case "interval":
                    if (int.TryParse(val, out num) && num >= 80 && num <= 2000) s.Interval = num;
                    break;
                case "maxfont":
                    if (int.TryParse(val, out num) && num >= 12 && num <= 72) s.MaxFont = num;
                    break;
                case "overlayopacity":
                    if (int.TryParse(val, out num) && num >= 20 && num <= 100) s.OverlayOpacity = num;
                    break;
                case "matchoriginalstyle":
                    if (bool.TryParse(val, out flag)) s.MatchOriginalStyle = flag;
                    break;
                case "stylemode":
                    OverlayStyleMode parsedStyleMode;
                    if (Enum.TryParse(val, true, out parsedStyleMode)) s.StyleMode = parsedStyleMode;
                    break;
                case "useofflineengine":
                    if (bool.TryParse(val, out flag)) s.UseOfflineEngine = flag;
                    break;
                case "bergamothighquality":
                    if (bool.TryParse(val, out flag)) s.BergamotHighQuality = flag;
                    break;
                case "backendmode":
                    TranslationBackendMode mode;
                    if (Enum.TryParse(val, true, out mode)) s.BackendMode = mode;
                    break;
                case "codeexplainmode":
                    CodeExplainEngineMode codeMode;
                    if (Enum.TryParse(val, true, out codeMode)) s.CodeExplainMode = codeMode;
                    break;
                case "ollamaendpoint":
                    if (!string.IsNullOrWhiteSpace(val)) s.OllamaEndpoint = val;
                    break;
                case "ollamamodel":
                    if (!string.IsNullOrWhiteSpace(val)) s.OllamaModel = val;
                    break;
                case "geminiapikey":
                    s.GeminiApiKey = SecretStore.Unprotect(val);
                    break;
                case "geminimodel":
                    // Google 이 끝낸 모델 이름(2.0: 2026-06-01, 2.5: 2026-12-01)이 저장돼 있으면 새 기본 모델을 쓴다 (v6.1.0)
                    if (val == "gemini-2.0-flash" || val == "gemini-2.5-flash") break;
                    if (!string.IsNullOrWhiteSpace(val)) s.GeminiModel = val;
                    break;
                case "deeplapikey":
                    s.DeepLApiKey = SecretStore.Unprotect(val);
                    break;
                case "claudeapikey":
                    s.ClaudeApiKey = SecretStore.Unprotect(val);
                    break;
                case "claudemodel":
                    if (!string.IsNullOrWhiteSpace(val)) s.ClaudeModel = val;
                    break;
                case "claudeeffort":
                    if (!string.IsNullOrWhiteSpace(val)) s.ClaudeEffort = TranslationBackends.NormalizeClaudeEffort(val);
                    break;
                case "ocrmode":
                    OcrEngineMode parsedOcr;
                    if (Enum.TryParse(val, true, out parsedOcr)) s.OcrMode = parsedOcr;
                    break;
                case "stage2ocrmode":
                    Stage2OcrChoice parsedOcr2;
                    if (Enum.TryParse(val, true, out parsedOcr2) && Enum.IsDefined(typeof(Stage2OcrChoice), parsedOcr2)) s.Stage2OcrMode = parsedOcr2;
                    break;
                case "customstage2ocrmode":
                    Stage2OcrChoice customOcr2;
                    if (Enum.TryParse(val, true, out customOcr2) && Enum.IsDefined(typeof(Stage2OcrChoice), customOcr2)) s.CustomStage2OcrMode = customOcr2;
                    break;
                case "displaymode":
                    TranslationDisplayMode parsedDisp;
                    if (Enum.TryParse(val, true, out parsedDisp)) s.DisplayMode = parsedDisp;
                    break;
                case "dwellrefinemode":
                    DwellRefineEngineMode parsedRef;
                    if (Enum.TryParse(val, true, out parsedRef)) s.DwellRefineMode = parsedRef;
                    break;
                case "dwellrefinedelayms":
                    if (int.TryParse(val, out num) && num >= 400 && num <= 8000) s.DwellRefineDelayMs = num;
                    break;
                case "ignoremicrochangeswhensettled":
                    if (bool.TryParse(val, out flag)) s.IgnoreMicroChangesWhenSettled = flag;
                    break;
                case "showstatuswidget":
                    if (bool.TryParse(val, out flag)) s.ShowStatusWidget = flag;
                    break;
                case "smoothoverlayfade":
                    if (bool.TryParse(val, out flag)) s.SmoothOverlayFade = flag;
                    break;
                case "useuiautomation":
                    if (bool.TryParse(val, out flag)) s.UseUiAutomation = flag;
                    break;
                case "skipcodeandkorean":
                    if (bool.TryParse(val, out flag)) s.SkipCodeAndKorean = flag;
                    break;
                case "skipfilenames":
                    if (bool.TryParse(val, out flag)) s.SkipFileNames = flag;
                    break;
                case "rereadweaklines":
                    if (bool.TryParse(val, out flag)) s.RereadWeakLines = flag;
                    break;
                case "rereadwithpaddle":
                    if (bool.TryParse(val, out flag)) s.RereadWithPaddle = flag;
                    break;
                case "translateworkers":
                    if (int.TryParse(val, out num) && num >= 0 && num <= OfflineEngine.MaxWorkerCount) s.TranslateWorkers = num;
                    break;
                case "rereadfillbudget":
                    if (bool.TryParse(val, out flag)) s.RereadFillBudget = flag;
                    break;
                case "preciseread":
                    if (bool.TryParse(val, out flag)) s.PreciseRead = flag;
                    break;
                case "ocrjitterguard":
                    if (bool.TryParse(val, out flag)) s.OcrJitterGuard = flag;
                    break;
                case "rememberregions":
                    if (bool.TryParse(val, out flag)) s.RememberRegions = flag;
                    break;
                case "regionadjustms":
                    if (int.TryParse(val, out num)) s.RegionAdjustMs = Math.Max(MinRegionAdjustMs, Math.Min(MaxRegionAdjustMs, num));
                    break;
                case "bestocrstage2":
                    if (bool.TryParse(val, out flag)) s.BestOcrStage2 = flag;
                    break;
                case "ultrafaststage1":
                    if (bool.TryParse(val, out flag)) s.UltraFastStage1 = flag;
                    break;
                case "customultrafaststage1":
                    if (bool.TryParse(val, out flag)) s.CustomUltraFastStage1 = flag;
                    break;
                case "stage1enabled":
                    if (bool.TryParse(val, out flag)) s.Stage1Enabled = flag;
                    break;
                case "customstage1enabled":
                    if (bool.TryParse(val, out flag)) s.CustomStage1Enabled = flag;
                    break;
                case "lastdwellrefinemode":
                    DwellRefineEngineMode lastRefine;
                    if (Enum.TryParse(val, true, out lastRefine) && Enum.IsDefined(typeof(DwellRefineEngineMode), lastRefine)) s.LastDwellRefineMode = lastRefine;
                    break;
                case "ocrworkers":
                    if (int.TryParse(val, out num) && num >= 0 && num <= LocalTranslator.MaxOcrWorkers) s.OcrWorkers = num;
                    break;
                case "startminimized":
                    if (bool.TryParse(val, out flag)) s.StartMinimized = flag;
                    break;
                case "autostart":
                    // v6.0.4 파일에 적힌 값은 쓰지 않는다. 실제로 켜지는지는 Windows 시작 프로그램 등록이 정하므로 그것만 본다(ReadAutoStart)
                    break;
                case "excludedprocesses":
                    s.ExcludedProcesses = val;
                    break;
                case "githubrepo":
                    if (!string.IsNullOrWhiteSpace(val)) s.GitHubRepo = val;
                    break;
                case "githubtoken":
                    s.GitHubToken = SecretStore.Unprotect(val);
                    break;
                case "autocheckupdate":
                    if (bool.TryParse(val, out flag)) s.AutoCheckUpdate = flag;
                    break;
                case "activepreset":
                    QuickPreset parsedPreset;
                    if (Enum.TryParse(val, true, out parsedPreset)) s.ActivePreset = parsedPreset;
                    break;
                case "hascustompreset":
                    if (bool.TryParse(val, out flag)) s.HasCustomPreset = flag;
                    break;
                case "customocrmode":
                    OcrEngineMode customOcr;
                    if (Enum.TryParse(val, true, out customOcr)) s.CustomOcrMode = customOcr;
                    break;
                case "customuseuiautomation":
                    if (bool.TryParse(val, out flag)) s.CustomUseUiAutomation = flag;
                    break;
                case "custombackendmode":
                    TranslationBackendMode customBackend;
                    if (Enum.TryParse(val, true, out customBackend)) s.CustomBackendMode = customBackend;
                    break;
                case "custombergamothighquality":
                    if (bool.TryParse(val, out flag)) s.CustomBergamotHighQuality = flag;
                    break;
                case "customdwellrefinemode":
                    DwellRefineEngineMode customRefine;
                    if (Enum.TryParse(val, true, out customRefine)) s.CustomDwellRefineMode = customRefine;
                    break;
                case "customdisplaymode":
                    TranslationDisplayMode customDisp;
                    if (Enum.TryParse(val, true, out customDisp)) s.CustomDisplayMode = customDisp;
                    break;
                case "customstylemode":
                    OverlayStyleMode customStyle;
                    if (Enum.TryParse(val, true, out customStyle)) s.CustomStyleMode = customStyle;
                    break;
            }
        }

        internal void Save(string path)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            if (CouldNotRead(path) && File.Exists(path))
            {
                // 앞서 남겨 둔 것이 있으면 다음 이름으로(settings.txt.2.bak …). 먼저 남긴 것이 진짜 설정일 수 있다
                string backup = path + ".bak";
                for (int n = 2; File.Exists(backup); n++) backup = path + "." + n + ".bak";
                File.Copy(path, backup, false); // 아직도 읽을 수 없으면 여기서 멈춘다(덮어쓰지 않음)
                lock (unreadFiles) unreadFiles.Remove(Path.GetFullPath(path));
            }
            string temp = path + ".tmp";
            string[] lines =
            {
                "version=win-v5",
                "startModifiers=" + StartModifiers,
                "startKey=" + StartKey,
                "stopModifiers=" + StopModifiers,
                "stopKey=" + StopKey,
                "peekModifiers=" + PeekModifiers,
                "peekKey=" + PeekKey,
                "captureModifiers=" + CaptureModifiers,
                "captureKey=" + CaptureKey,
                "hotkeyLayout=" + HotkeyLayout,
                "interval=" + Interval,
                "maxFont=" + MaxFont,
                "overlayOpacity=" + OverlayOpacity,
                "matchOriginalStyle=" + MatchOriginalStyle,
                "styleMode=" + StyleMode,
                "useOfflineEngine=" + UseOfflineEngine,
                "bergamotHighQuality=" + BergamotHighQuality,
                "backendMode=" + BackendMode,
                "codeExplainMode=" + CodeExplainMode,
                "ollamaEndpoint=" + (OllamaEndpoint ?? "").Trim(),
                "ollamaModel=" + (OllamaModel ?? "").Trim(),
                "geminiApiKey=" + SecretStore.Protect((GeminiApiKey ?? "").Trim()),
                "geminiModel=" + (GeminiModel ?? "").Trim(),
                "deepLApiKey=" + SecretStore.Protect((DeepLApiKey ?? "").Trim()),
                "claudeApiKey=" + SecretStore.Protect((ClaudeApiKey ?? "").Trim()),
                "claudeModel=" + (ClaudeModel ?? "").Trim(),
                "claudeEffort=" + TranslationBackends.NormalizeClaudeEffort(ClaudeEffort),
                "ocrMode=" + OcrMode,
                "stage2OcrMode=" + Stage2OcrMode,
                "displayMode=" + DisplayMode,
                "dwellRefineMode=" + DwellRefineMode,
                "dwellRefineDelayMs=" + DwellRefineDelayMs,
                "ignoreMicroChangesWhenSettled=" + IgnoreMicroChangesWhenSettled,
                "showStatusWidget=" + ShowStatusWidget,
                "smoothOverlayFade=" + SmoothOverlayFade,
                "useUiAutomation=" + UseUiAutomation,
                "skipCodeAndKorean=" + SkipCodeAndKorean,
                "skipFileNames=" + SkipFileNames,
                "rereadWeakLines=" + RereadWeakLines,
                "rereadWithPaddle=" + RereadWithPaddle,
                "translateWorkers=" + TranslateWorkers,
                "ocrWorkers=" + OcrWorkers,
                "rereadFillBudget=" + RereadFillBudget,
                "preciseRead=" + PreciseRead,
                "ocrJitterGuard=" + OcrJitterGuard,
                "rememberRegions=" + RememberRegions,
                "regionAdjustMs=" + RegionAdjustMs,
                "bestOcrStage2=" + BestOcrStage2,
                "ultraFastStage1=" + UltraFastStage1,
                "stage1Enabled=" + Stage1Enabled,
                "lastDwellRefineMode=" + LastDwellRefineMode,
                "startMinimized=" + StartMinimized,
                "autoStart=" + AutoStart,
                "excludedProcesses=" + (ExcludedProcesses ?? "").Replace("\r", "").Replace("\n", ", "),
                "gitHubRepo=" + (GitHubRepo ?? "").Trim(),
                "gitHubToken=" + SecretStore.Protect((GitHubToken ?? "").Trim()),
                "autoCheckUpdate=" + AutoCheckUpdate,
                "activePreset=" + ActivePreset,
                "hasCustomPreset=" + HasCustomPreset,
                "customOcrMode=" + CustomOcrMode,
                "customUseUiAutomation=" + CustomUseUiAutomation,
                "customBackendMode=" + CustomBackendMode,
                "customBergamotHighQuality=" + CustomBergamotHighQuality,
                "customDwellRefineMode=" + CustomDwellRefineMode,
                "customDisplayMode=" + CustomDisplayMode,
                "customStyleMode=" + CustomStyleMode,
                "customUltraFastStage1=" + CustomUltraFastStage1,
                "customStage2OcrMode=" + CustomStage2OcrMode,
                "customStage1Enabled=" + CustomStage1Enabled
            };
            File.WriteAllLines(temp, lines, Encoding.UTF8);
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
        }

        // 옛 기본 배치(영역 Ctrl+Win+X · 원문 Ctrl+Win+Z)를 그대로 쓰던 설정만 새 배치로 한 번 바꾼다.
        // 사용자가 직접 바꾼 단축키는 건드리지 않는다.
        internal static void MigrateHotkeyLayout(Settings s)
        {
            if (s.HotkeyLayout >= CurrentHotkeyLayout) return;
            if (s.CaptureModifiers == ModifierCombo.CtrlWin && s.CaptureKey == Keys.X &&
                s.PeekModifiers == ModifierCombo.CtrlWin && s.PeekKey == Keys.Z)
            {
                s.CaptureKey = Keys.Z;
                s.PeekKey = Keys.X;
            }
            s.HotkeyLayout = CurrentHotkeyLayout;
        }

        // Windows 시작 프로그램에 적힌 실행 파일. 등록이 없으면 null
        private static string AutoStartTarget()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, false))
                    return key == null ? null : ProgramOfCommand(key.GetValue(RunValueName) as string);
            }
            catch { return null; }
        }

        // 등록된 명령줄에서 실행 파일 경로만: "\"C:\\a b\\Lumi.exe\" -x" → C:\a b\Lumi.exe
        internal static string ProgramOfCommand(string command)
        {
            if (string.IsNullOrWhiteSpace(command)) return null;
            string s = command.Trim();
            if (s[0] != '"') return s;
            int end = s.IndexOf('"', 1);
            return end > 1 ? s.Substring(1, end - 1) : null;
        }

        // v6.0.4 이 루미가 Windows 시작 때 켜지는가. 다른 폴더에 남아 있는 루미가 등록돼 있으면 '끔'(켜지는 것은 그쪽이다).
        //  옮기거나 지워서 없어진 자리를 가리키면 '켬'으로 보고, 지금 자리로 고쳐 적는다(RepairAutoStart).
        internal static bool ReadAutoStart()
        {
            string target = AutoStartTarget();
            if (string.IsNullOrEmpty(target)) return false;
            return string.Equals(target, Application.ExecutablePath, StringComparison.OrdinalIgnoreCase) || !File.Exists(target);
        }

        internal static void RepairAutoStart()
        {
            string target = AutoStartTarget();
            if (!string.IsNullOrEmpty(target) && !File.Exists(target)) ApplyAutoStart(true);
        }

        internal static void ApplyAutoStart(bool enabled)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunRegistryPath))
                {
                    if (key == null) return;
                    if (enabled) key.SetValue(RunValueName, "\"" + Application.ExecutablePath + "\"");
                    else key.DeleteValue(RunValueName, false);
                }
            }
            catch { }
        }
    }
}
