using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

[assembly: AssemblyTitle("루미 화면 번역")]
[assembly: AssemblyProduct("루미 화면 번역")]
[assembly: AssemblyVersion("6.1.0.0")]

namespace Lumi
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            // Prevent OpenMP thread contention across small incremental OCR bands.
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OMP_THREAD_LIMIT")))
                Environment.SetEnvironmentVariable("OMP_THREAD_LIMIT", "1");

            if (args != null && args.Length > 0 && string.Equals(args[0], "--self-test", StringComparison.OrdinalIgnoreCase))
            {
                string reportPath = args.Length > 1 ? args[1] : null;
                return SelfTest.Run(AppDomain.CurrentDomain.BaseDirectory, reportPath);
            }
            // 시험용 그림 뽑기(창을 띄우지 않음): Lumi.exe --render-lab <목록 파일> <결과 폴더>
            if (args != null && args.Length > 0 && string.Equals(args[0], "--render-lab", StringComparison.OrdinalIgnoreCase))
                return RenderLab.Run(AppDomain.CurrentDomain.BaseDirectory, args);

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            bool firstInstance;
            using (var instance = new Mutex(true, "Local\\LumiEnglishOverlay", out firstInstance))
            {
                if (!firstInstance)
                {
                    if (!Hotkeys.ShowRunningInstance())
                        MessageBox.Show("이전 루미가 실행 중입니다. 트레이에서 이전 버전을 종료한 뒤 다시 열어 주세요.", "루미");
                    return 0;
                }
                try
                {
                    using (var app = new OverlayApp(AppDomain.CurrentDomain.BaseDirectory))
                        Application.Run(app);
                }
                catch (Exception error)
                {
                    string link;
                    string text = StartFailureText(error, AppDomain.CurrentDomain.BaseDirectory, Environment.SystemDirectory, out link);
                    DialogResult answer = MessageBox.Show(text, "루미", link == null ? MessageBoxButtons.OK : MessageBoxButtons.OKCancel, MessageBoxIcon.Error);
                    if (link != null && answer == DialogResult.OK)
                    {
                        try { Process.Start(link); }
                        catch { }
                    }
                    return 1;
                }
            }
            return 0;
        }

        internal const string RuntimeLink = "https://aka.ms/vc14/vc_redist.x64.exe"; // Microsoft 공식 주소
        internal static readonly string[] StartFiles = { "Tesseract.dll", @"x64\tesseract50.dll", @"x64\leptonica-1.82.0.dll", @"tessdata\eng.traineddata" };
        internal static readonly string[] RuntimeFiles = { "vcruntime140.dll", "vcruntime140_1.dll", "msvcp140.dll" };

        // v6.1.0 시작하지 못한 까닭을 알린다. 글자 읽기 엔진은 Visual C++ 런타임이 있어야 열리는데, 예전에는 그것이 없어도 '압축을 풀라'고만 했다.
        //  link 는 [확인]을 누르면 열 주소(열 것이 없으면 null)
        internal static string StartFailureText(Exception error, string appDirectory, string systemDirectory, out string link)
        {
            link = null;
            bool library = error is DllNotFoundException;
            Exception cause = error;
            while (cause.InnerException != null)
            {
                cause = cause.InnerException;
                library |= cause is DllNotFoundException;
            }
            string detail = "\n\n(" + cause.Message + ")";
            foreach (string file in StartFiles)
                if (!File.Exists(Path.Combine(appDirectory, file)))
                    return "루미를 시작할 수 없습니다. 압축을 모두 푼 뒤 실행해 주세요." + detail;
            if (!library) return "루미를 시작할 수 없습니다." + detail;

            link = RuntimeLink;
            const string open = "\n\n[확인]을 누르면 Microsoft 의 런타임 설치 파일(vc_redist.x64.exe)을 내려받는 주소가 열립니다. 설치한 뒤 루미를 다시 실행해 주세요.";
            foreach (string file in RuntimeFiles)
                if (!File.Exists(Path.Combine(systemDirectory, file)))
                    return "이 PC 에 Microsoft Visual C++ 런타임(x64)이 없어 루미를 시작할 수 없습니다." + open + detail;
            return "루미의 글자 읽기 파일을 열지 못해 시작할 수 없습니다.\nVisual C++ 런타임이 오래되었거나, 백신·Windows 스마트 앱 컨트롤이 파일을 막았을 수 있습니다." + open + detail;
        }
    }

    internal sealed class Hotkeys : NativeWindow, IDisposable
    {
        internal const int StartId = 1;
        internal const int StopId = 2;
        internal const int CaptureId = 3;
        internal const int HotkeyMessage = 0x0312;
        private const string WindowName = "LumiCommands.v3";
        private static readonly IntPtr MessageOnlyWindow = new IntPtr(-3);
        private static readonly int ShowStartMessage = Native.RegisterWindowMessage("LumiCommands.v3.ShowStart");
        private static readonly int PeekMessage = Native.RegisterWindowMessage("LumiCommands.v5.Peek");
        internal static readonly int ScrollMessage = Native.RegisterWindowMessage("LumiCommands.v5.Scroll");

        private readonly KeyboardHook hook;
        private Settings current;
        private bool startRegistered;
        private bool stopRegistered;
        private bool captureRegistered;
        // v6.0.4 0 에서 시작하면, 컴퓨터를 25~50일 켜 둔 때(TickCount 가 음수)에는 '방금 눌렀다'로 잘못 보아 단축키가 듣지 않는다
        private int lastStartTick = LongAgo();
        private int lastCaptureTick = LongAgo();

        internal static int LongAgo() { return unchecked(Environment.TickCount - 60000); }

        internal event Action StartPressed;
        internal event Action StopPressed;
        internal event Action CapturePressed;
        internal event Action ShowRequested;
        internal event Action<bool> PeekChanged;
        internal event Action<int> ScrollDetected;

        internal static bool IsDirectScrollKind(int kind)
        {
            return kind == 0x020A || kind == 0x020E || // WM_MOUSEWHEEL, WM_MOUSEHWHEEL
                kind == 0x21 || kind == 0x22 ||        // PageUp, PageDown
                kind == 0x23 || kind == 0x24 ||        // End, Home
                kind == 0x26 || kind == 0x28;          // Up, Down
        }
        private bool translationEnabledState;
        internal bool TranslationEnabled
        {
            get { return translationEnabledState; }
            set
            {
                if (translationEnabledState == value) return;
                translationEnabledState = value;
                hook.SyncMouseHook();
            }
        }
        // v6.0.4 영역을 옮기는 중인가 (그동안 Enter·Esc 는 루미만 받는다)
        internal bool RegionMoving { get; set; }
        internal int LastTypedTick { get { return hook.LastTypedTick; } }
        internal bool HookInstalled { get { return hook.IsInstalled; } }
        internal bool MouseHookInstalled { get { return hook.IsMouseHookInstalled; } }

        internal Hotkeys()
        {
            CreateHandle(new CreateParams { Caption = WindowName, Parent = MessageOnlyWindow });
            hook = new KeyboardHook(Handle, HotkeyMessage, StartId, StopId, CaptureId, PeekMessage, ScrollMessage,
                () => TranslationEnabled, () => RegionMoving);
        }

        internal static bool ShowRunningInstance()
        {
            for (int attempt = 0; attempt < 12; attempt++)
            {
                IntPtr receiver = Native.FindWindowEx(MessageOnlyWindow, IntPtr.Zero, null, WindowName);
                if (receiver != IntPtr.Zero && ShowStartMessage != 0)
                {
                    int processId = Native.WindowProcessId(receiver);
                    try
                    {
                        using (var running = Process.GetProcessById(processId))
                        {
                            Version existing = AssemblyName.GetAssemblyName(running.MainModule.FileName).Version;
                            Version requested = typeof(Program).Assembly.GetName().Version;
                            if (existing != requested)
                            {
                                MessageBox.Show("다른 버전의 루미가 실행 중입니다. 작업 표시줄 트레이에서 루미의 ‘앱 종료’를 선택한 뒤 " +
                                    requested.ToString(3) + " 버전을 다시 열어 주세요.", "루미 화면 번역");
                                return true;
                            }
                        }
                    }
                    catch (System.ComponentModel.Win32Exception) { }
                    catch (InvalidOperationException) { }
                    catch (ArgumentException) { }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                    Native.AllowSetForegroundWindow(processId);
                    return Native.PostMessage(receiver, ShowStartMessage, IntPtr.Zero, IntPtr.Zero);
                }
                Thread.Sleep(75);
            }
            return false;
        }

        internal bool Configure(Settings settings)
        {
            if (current != null &&
                current.StartModifiers == settings.StartModifiers && current.StartKey == settings.StartKey &&
                current.StopModifiers == settings.StopModifiers && current.StopKey == settings.StopKey &&
                current.CaptureModifiers == settings.CaptureModifiers && current.CaptureKey == settings.CaptureKey &&
                current.PeekModifiers == settings.PeekModifiers && current.PeekKey == settings.PeekKey)
                return true;

            Settings previous = current != null ? current.Clone() : null;
            Unregister();
            if (Register(settings)) return true;
            if (previous != null) Register(previous);
            return false;
        }

        private bool Register(Settings settings)
        {
            uint startMod = ModifierInfo.ToWin32(settings.StartModifiers);

            bool needStartHook = false;
            if (Native.RegisterHotKey(Handle, StartId, startMod, (uint)settings.StartKey))
                startRegistered = true;
            else if (Marshal.GetLastWin32Error() == 1409)
                needStartHook = true;
            else
            {
                Unregister();
                return false;
            }

            bool needStopHook = false;
            if (settings.StopKey != Keys.None)
            {
                uint stopMod = ModifierInfo.ToWin32(settings.StopModifiers);
                if (Native.RegisterHotKey(Handle, StopId, stopMod, (uint)settings.StopKey))
                    stopRegistered = true;
                else if (Marshal.GetLastWin32Error() == 1409)
                    needStopHook = true;
                else
                {
                    Unregister();
                    return false;
                }
            }

            // Always arm the low-level hook for Capture (in addition to RegisterHotKey when available)
            // so Ctrl+Win+X works reliably even if Windows 11 Win+X shell shortcuts or another app claims it.
            bool needCaptureHook = settings.CaptureKey != Keys.None;
            if (settings.CaptureKey != Keys.None)
            {
                uint captureMod = ModifierInfo.ToWin32(settings.CaptureModifiers);
                if (Native.RegisterHotKey(Handle, CaptureId, captureMod, (uint)settings.CaptureKey))
                    captureRegistered = true;
                else if (Marshal.GetLastWin32Error() != 1409)
                {
                    // Even on unexpected RegisterHotKey errors, still allow low-level hook to service Capture.
                    captureRegistered = false;
                }
            }

            if (!hook.Configure(
                needStartHook, settings.StartModifiers, settings.StartKey,
                needStopHook, settings.StopModifiers, settings.StopKey,
                needCaptureHook, settings.CaptureModifiers, settings.CaptureKey,
                settings.PeekModifiers, settings.PeekKey))
            {
                if (needStartHook || needStopHook || (needCaptureHook && !captureRegistered))
                {
                    Unregister();
                    return false;
                }
            }

            current = settings.Clone();
            return true;
        }

        internal void Unregister()
        {
            if (startRegistered) { Native.UnregisterHotKey(Handle, StartId); startRegistered = false; }
            if (stopRegistered) { Native.UnregisterHotKey(Handle, StopId); stopRegistered = false; }
            if (captureRegistered) { Native.UnregisterHotKey(Handle, CaptureId); captureRegistered = false; }
            hook.Configure(
                false, ModifierCombo.CtrlWin, Keys.None,
                false, ModifierCombo.CtrlWin, Keys.None,
                false, ModifierCombo.CtrlWin, Keys.None,
                ModifierCombo.CtrlWin, Keys.None,
                false);
            current = null;
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == HotkeyMessage)
            {
                int id = message.WParam.ToInt32();
                if (id == CaptureId)
                {
                    int now = Environment.TickCount;
                    if (unchecked((uint)(now - lastCaptureTick)) >= 350) // 부호 없이 비교: 25일 넘게 누르지 않았어도 듣는다
                    {
                        lastCaptureTick = now;
                        Action handler = CapturePressed;
                        if (handler != null) handler();
                    }
                }
                else if (id == StartId)
                {
                    int now = Environment.TickCount;
                    if (unchecked((uint)(now - lastStartTick)) >= 300)
                    {
                        lastStartTick = now;
                        Action handler = StartPressed;
                        if (handler != null) handler();
                    }
                }
                else
                {
                    Action action = StopPressed;
                    if (action != null) action();
                }
            }
            else if (ShowStartMessage != 0 && message.Msg == ShowStartMessage)
            {
                Action handler = ShowRequested;
                if (handler != null) handler();
            }
            else if (PeekMessage != 0 && message.Msg == PeekMessage)
            {
                Action<bool> handler = PeekChanged;
                if (handler != null) handler(message.WParam != IntPtr.Zero);
            }
            else if (ScrollMessage != 0 && message.Msg == ScrollMessage)
            {
                Action<int> handler = ScrollDetected;
                if (handler != null) handler(message.WParam.ToInt32());
            }
            base.WndProc(ref message);
        }

        public void Dispose()
        {
            Unregister();
            hook.Dispose();
            DestroyHandle();
        }
    }

    internal sealed class OverlayApp : ApplicationContext
    {
        internal const bool DefaultTranslationEnabledOnStartup = false;

        private readonly string appDirectory;
        private readonly string dataDirectory;
        private readonly string settingsPath;
        private readonly LocalTranslator translator;
        private readonly Hotkeys hotkeys;
        private readonly WindowTracker tracker;
        private readonly OverlayWindow overlay = new OverlayWindow();
        private readonly PageOverviewOverlayWindow overviewOverlay = new PageOverviewOverlayWindow();
        private readonly CodeExplainOverlayWindow codeExplainOverlay = new CodeExplainOverlayWindow();
        private readonly TranslationStatusPillWindow statusPill = new TranslationStatusPillWindow();
        private readonly RegionToolbarWindow regionToolbar;
        private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        private readonly System.Windows.Forms.Timer scrollDebounceTimer = new System.Windows.Forms.Timer();
        private readonly System.Windows.Forms.Timer dwellRefineTimer = new System.Windows.Forms.Timer();
        private readonly System.Windows.Forms.Timer codeExplainDebounceTimer = new System.Windows.Forms.Timer();
        private readonly StartWindow start;
        private readonly NotifyIcon tray;
        private readonly ContextMenuStrip menu;
        private readonly ToolStripMenuItem fullWindowToggleMenuItem;
        private readonly ToolStripMenuItem regionToggleMenuItem;
        private readonly ToolStripMenuItem regionReselectMenuItem;
        private readonly ToolStripMenuItem codeExplainToggleMenuItem;
        private readonly ToolStripMenuItem codeExplainDockMenu;
        private readonly ToolStripMenuItem excludeCurrentMenuItem;
        private readonly ToolStripMenuItem opacityMenu;
        private readonly ToolStripMenuItem styleModeMenu;
        // v5.3.35 번역 범위: 모든 화면 번역 / 폴더·파일 이름은 빼기 (폴더 창을 잘못 알아볼 때 바로 바꾸려고)
        private ToolStripMenuItem fileNameScopeMenu;
        private ToolStripMenuItem scopeAllMenuItem;
        private ToolStripMenuItem scopeSkipNamesMenuItem;
        private readonly ToolStripMenuItem dwellRefineMenuItem;
        private readonly ToolStripMenuItem refineNowMenuItem;
        private readonly int processId = Process.GetCurrentProcess().Id;

        private Settings settings;
        private DemoWindow demo;
        private IntPtr target;
        private string lastExternalProcess = "";
        private IntPtr lastExternalWindow;
        private string lastStageLabel = "";
        private string lastStage2CacheNs = "";
        private string lastStage2Provider = "";
        private Rectangle lastBounds;
        private Rectangle pinnedRegion;
        private RegionMemory regionMemory;
        private Bitmap initialRegionSnapshot;
        private int? lastTranslationCount;
        private bool offlineUnavailable;
        private int generation;
        private int idleNoChangeTicks;
        private int lastScrollScanTick = Hotkeys.LongAgo();
        private int regionCapturedTick = Hotkeys.LongAgo();
        private bool scrollRescanRequested;
        private bool interactionFollowUpPending, clickFollowUp;
        private volatile bool probingWhileBusy;
        // v5.3.41 화면이 바뀌면 옛 번역을 서서히 지운다
        internal const int StaleFadeMs = 160;        // 창 바꿈·화면 통째 바뀜 때 사라지는 시간
        internal const int ScrollFadeMs = 100;       // 마우스 휠 스크롤 때(글자가 바로 움직이므로 더 짧게)
        private int workStartTick;                   // 지금 읽기·정밀 번역을 시작한 때
        private volatile bool probingPageSwitch;
        private int lastPageProbeTick = Hotkeys.LongAgo();
        private int pageSwitchCancels;               // 읽는 중 '통째 바뀜'으로 멈춘 횟수(동영상처럼 계속 바뀌는 화면에서 끝없이 멈추지 않게)
        private int stalePresentSkips;               // 다 읽었는데 그사이 화면이 바뀌어 버린 횟수
        private bool stage2CompletedForFrame;
        // v6.0.4 이 화면이 아직 정밀 번역(2단계)을 받지 못했는가. 클릭·글쇠·메뉴로 2단계가 멈추면 이 표시를 보고, 화면이 조용해졌을 때 다시 건다.
        //  전에는 클릭 한 번으로 2단계가 멈춘 뒤 화면이 바뀔 때까지 1단계 번역(초고속이면 개략 번역)만 남았다.
        private bool stage2Owed;
        private int stage2Failures; // 이 화면에서 2단계가 오류로 끝난 횟수(두 번까지만 다시 건다)
        // v5.3.46 '2단계만': 이 화면(generation)의 처음부터 정밀 번역을 마쳤는가, 끝내지 못했을 때 잠깐 쉬는 시간
        private int stage2OnlyDoneGeneration = -1;
        private bool stage2OnlyBackoff;
        private int stage2OnlyBackoffStart;
        private bool refining;
        private bool codeExplainActive;
        private ExplainDockPreference codeExplainDockPref = ExplainDockPreference.Auto;
        private ulong lastExplainedSignature;
        private CancellationTokenSource scanCancel;
        private CancellationTokenSource refineCancel;
        private CancellationTokenSource explainCancel;
        private bool busy, closing, shortcutsAvailable, translationEnabled;
        private bool peekActive, menuOpen, shownTrayHint, selectingRegion;

        private bool IsRegionCaptureActive { get { return translationEnabled && !pinnedRegion.IsEmpty; } }

        internal OverlayApp(string directory)
        {
            appDirectory = directory;
            dataDirectory = Settings.ResolveDataDirectory(directory);
            PhraseBook.EnsureUserFiles(dataDirectory);
            settingsPath = Path.Combine(dataDirectory, "settings.txt");
            settings = Settings.Load(settingsPath);
            Settings.RepairAutoStart();
            regionMemory = new RegionMemory(Path.Combine(dataDirectory, RegionMemory.FileName)); // v5.3.43 앱마다 영역 기억
            ApplyRereadOptions(false);
            overlay.SetOpacityPercent(settings.OverlayOpacity);
            overlay.SetSmoothFadeEnabled(settings.SmoothOverlayFade);
            overlay.RegionBoundsCommitted += OnRegionBoundsCommitted;
            overviewOverlay.SetOpacityPercent(settings.OverlayOpacity);
            codeExplainOverlay.SetOpacityPercent(settings.OverlayOpacity);
            regionToolbar = new RegionToolbarWindow(ToggleCodeExplain, CycleCodeExplainDock, ToggleRegionMove);
            regionToolbar.MoveDragStarted += OnMoveButtonDragStarted;   // v5.3.42 [이동] 단추 누른 채 끌기
            regionToolbar.MoveDragged += OnMoveButtonDragged;
            regionToolbar.MoveDragEnded += OnMoveButtonDragEnded;
            overlay.RegionMoveModeChanged += OnRegionMoveModeChanged;
            overlay.RegionDragging += OnRegionDragging;

            translator = new LocalTranslator(appDirectory, dataDirectory);
            translator.SetTranslateWorkers(settings.TranslateWorkers); // v5.3.38 Bergamot 번역기 동시 실행 개수
            translator.SetDraftTranslateBoost(settings.UltraFastActive); // v5.3.44 초고속 1단계: 빠른 번역기만 더 띄움
            translator.SetOcrWorkers(settings.OcrWorkers);             // v5.3.39 다시 읽기용 Tesseract 엔진 개수(도우미 엔진은 뒤에서 만들어 둠)
            ApplyRereadOptions(true); // 켤 때 ① 이 켜져 있으면 PP-OCR 미리 켜기
            translator.Phrases.Reloaded += OnPhrasesReloaded;
            translator.WorkerReadyChanged += OnWorkerReadyChanged;
            translator.StepChanged += OnTranslatorStep;
            // 번역 제외 앱의 창은 찍은 그림에서 지운다 (다른 창 위에 떠 있어도 글자를 읽지 않게)
            Capture.HiddenAreas = FindExcludedAreas;

            timer.Interval = settings.Interval;
            timer.Tick += OnTick;

            scrollDebounceTimer.Interval = 35;
            scrollDebounceTimer.Tick += OnScrollDebounceTick;

            dwellRefineTimer.Interval = Math.Max(400, settings.DwellRefineDelayMs);
            dwellRefineTimer.Tick += OnDwellRefineTick;

            codeExplainDebounceTimer.Interval = 650;
            codeExplainDebounceTimer.Tick += OnCodeExplainDebounceTick;

            hotkeys = new Hotkeys();
            hotkeys.StartPressed += ToggleFullWindowTranslation;
            hotkeys.StopPressed += StopTranslation;
            hotkeys.CapturePressed += DispatchToggleRegionCapture;
            hotkeys.ShowRequested += ShowStart;
            hotkeys.PeekChanged += OnPeekChanged;
            hotkeys.ScrollDetected += OnScrollDetected;
            shortcutsAvailable = hotkeys.Configure(settings);

            tracker = new WindowTracker();
            tracker.ForegroundChanged += OnForegroundChanged;
            tracker.TargetMovedOrResized += OnTargetMovedOrResized;
            tracker.MenuOpened += OnMenuOpened;
            tracker.MenuClosed += OnMenuClosed;

            start = new StartWindow(OpenDemo, OpenSettings, ToggleTranslation, DispatchToggleRegionCapture,
                ToggleCodeExplain, OpenHistory, SetOverlayOpacity,
                SetQuickStyleMode, SetQuickDwellRefine, ApplyQuickPreset, TriggerManualStage2Refine, CheckAndApplyUpdateInteractive,
                SetQuickStages);
            // Ensure StartWindow handle exists even when starting minimized so BeginInvoke always works.
            IntPtr ensureHandle = start.Handle;
            start.FormClosing += delegate(object sender, FormClosingEventArgs args)
            {
                if (!closing && args.CloseReason == CloseReason.UserClosing)
                {
                    args.Cancel = true;
                    start.Hide();
                    if (!shownTrayHint)
                    {
                        shownTrayHint = true;
                        tray.ShowBalloonTip(2500, "루미 화면 번역",
                            "트레이에서 계속 실행 중입니다. 우클릭으로 환경설정이나 앱 종료를 열 수 있어요.", ToolTipIcon.Info);
                    }
                }
            };

            regionToggleMenuItem = new ToolStripMenuItem("영역 캡처 번역", null, delegate { DispatchToggleRegionCapture(); });
            regionReselectMenuItem = new ToolStripMenuItem("새 영역 다시 캡처", null, delegate { DispatchBeginRegionCapture(); });
            regionReselectMenuItem.Visible = false;

            codeExplainToggleMenuItem = new ToolStripMenuItem("코드 한글 설명 (영역 캡처 전용)", null, delegate { ToggleCodeExplain(); });
            codeExplainToggleMenuItem.Enabled = false;

            codeExplainDockMenu = new ToolStripMenuItem("코드 설명 오버레이 위치");
            AddCodeExplainDockPreset(ExplainDockPreference.Auto, "자동 (좌·우·위·아래 자동 배치)");
            AddCodeExplainDockPreset(ExplainDockPreference.Right, "오른쪽");
            AddCodeExplainDockPreset(ExplainDockPreference.Left, "왼쪽");
            AddCodeExplainDockPreset(ExplainDockPreference.Bottom, "아래쪽");
            AddCodeExplainDockPreset(ExplainDockPreference.Top, "위쪽");
            codeExplainDockMenu.Visible = false;

            excludeCurrentMenuItem = new ToolStripMenuItem("현재 앱 번역 제외", null, delegate { ExcludeCurrentApp(); });
            excludeCurrentMenuItem.Enabled = false;

            opacityMenu = new ToolStripMenuItem("번역 글자 진하기 (원본 비침)");
            AddOpacityPreset(100, "100% · 선명");
            AddOpacityPreset(80, "80% · 약간 흐리게");
            AddOpacityPreset(60, "60% · 원본 살짝 보기");
            AddOpacityPreset(40, "40% · 원본 비침");
            AddOpacityPreset(25, "25% · 아주 흐리게");

            styleModeMenu = new ToolStripMenuItem("오버레이 스타일");
            AddStyleModePreset(OverlayStyleMode.HarmonizedOriginal, EngineScores.ForStyle(OverlayStyleMode.HarmonizedOriginal).Name);
            AddStyleModePreset(OverlayStyleMode.UnifiedReading, EngineScores.ForStyle(OverlayStyleMode.UnifiedReading).Name);
            AddStyleModePreset(OverlayStyleMode.StrictOriginal, EngineScores.ForStyle(OverlayStyleMode.StrictOriginal).Name);
            styleModeMenu.DropDown.ShowItemToolTips = true;

            dwellRefineMenuItem = new ToolStripMenuItem("정지 시 AI 정밀·깔끔 조판 교체", null, delegate
            {
                SetQuickDwellRefine(settings.DwellRefineMode == DwellRefineEngineMode.Off);
            });
            refineNowMenuItem = new ToolStripMenuItem("지금 바로 정밀 번역 실행", null, delegate { TriggerManualStage2Refine(); });
            refineNowMenuItem.Enabled = false;

            fullWindowToggleMenuItem = new ToolStripMenuItem("전체 창 자동 번역 켜기", null, delegate { ToggleFullWindowTranslation(); });

            menu = new ContextMenuStrip();
            menu.Items.Add("시작 화면", null, delegate { ShowStart(); });
            menu.Items.Add(regionToggleMenuItem);
            menu.Items.Add(regionReselectMenuItem);
            menu.Items.Add(codeExplainToggleMenuItem);
            menu.Items.Add(codeExplainDockMenu);
            menu.Items.Add("번역 기록 · 오역 수정", null, delegate { OpenHistory(); });
            menu.Items.Add("영어 예제 열기", null, delegate { OpenDemo(); });
            menu.Items.Add("환경설정", null, delegate { OpenSettings(); });
            menu.Items.Add("업데이트 확인 (GitHub)", null, delegate { CheckAndApplyUpdateInteractive(); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(styleModeMenu);
            fileNameScopeMenu = new ToolStripMenuItem("번역 범위 (폴더 창)");
            scopeAllMenuItem = new ToolStripMenuItem("모든 화면 번역 (폴더·파일 이름도)", null, delegate { SetQuickSkipFileNames(false); });
            scopeAllMenuItem.ToolTipText = "폴더 창·파일 열기/저장 창의 이름까지 모두 번역합니다.";
            scopeSkipNamesMenuItem = new ToolStripMenuItem("폴더·파일 이름은 빼기 (기본)", null, delegate { SetQuickSkipFileNames(true); });
            scopeSkipNamesMenuItem.ToolTipText = "탐색기·파일 열기/저장 창의 파일 목록, 폴더 나무, 주소창, 파일 이름 칸은 번역하지 않습니다.";
            fileNameScopeMenu.DropDownItems.Add(scopeAllMenuItem);
            fileNameScopeMenu.DropDownItems.Add(scopeSkipNamesMenuItem);
            fileNameScopeMenu.DropDown.ShowItemToolTips = true;
            menu.Items.Add(fileNameScopeMenu);
            menu.Items.Add(dwellRefineMenuItem);
            menu.Items.Add(refineNowMenuItem);
            menu.Items.Add(opacityMenu);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(fullWindowToggleMenuItem);
            menu.Items.Add("모든 번역 중지", null, delegate { StopTranslation(); });
            menu.Items.Add(excludeCurrentMenuItem);
            menu.Items.Add("사전 다시 불러오기", null, delegate { translator.Phrases.Reload(); ScheduleImmediateTick(); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("앱 종료", null, delegate { ExitThread(); });
            menu.Opening += delegate
            {
                RefreshRegionMenuItems();
                RefreshExcludeMenuItem();
                RefreshOpacityMenuChecks();
                RefreshQuickStyleMenuChecks();
                // v6.0.4 설정 창이 열려 있는 동안 여기서 바꾸면, 설정 창의 [저장]이 열 때의 값으로 되돌려 버린다
                bool free = settingsWindow == null;
                styleModeMenu.Enabled = free;
                fileNameScopeMenu.Enabled = free;
                dwellRefineMenuItem.Enabled = free;
                opacityMenu.Enabled = free;
                if (!free) excludeCurrentMenuItem.Enabled = false;
            };

            tray = new NotifyIcon { Icon = Appearance.AppIcon, ContextMenuStrip = menu, Visible = true };
            tray.DoubleClick += delegate { ShowStart(); };

            translationEnabled = DefaultTranslationEnabledOnStartup;
            hotkeys.TranslationEnabled = DefaultTranslationEnabledOnStartup;

            // Pre-warm offline translation worker, PaddleX OCR worker, and UI Automation COM runtime in background for zero cold-start lag.
            Task.Run(delegate
            {
                if (settings.UseUiAutomation) UiAutomationReader.Warmup();
                if (settings.UseOfflineEngine && translator.OfflineAvailable &&
                    (settings.BackendMode == TranslationBackendMode.OfflineBergamot || settings.BackendMode == TranslationBackendMode.ArgosLocal))
                    translator.WarmupOffline(settings.BergamotHighQuality, settings.BackendMode == TranslationBackendMode.ArgosLocal);
                else
                    OfflineEngine.IsArgosAvailable(translator.EngineDirectory); // 밖의 엔진과 함께 쓸 로컬 엔진을 미리 알아 둔다
                if (settings.UsesPaddleOcr) // v5.3.45 2단계만 PP-OCR 로 읽어도 미리 켜 둔다
                    translator.WarmupPaddleOcr();
                if (!closing && start.IsHandleCreated)
                {
                    try { start.BeginInvoke(new Action(UpdateStatus)); }
                    catch { }
                }
            });

            if (translationEnabled) timer.Start();
            UpdateStatus();
            if (!settings.StartMinimized) ShowStart();

            if (Settings.CouldNotRead(settingsPath))
                tray.ShowBalloonTip(8000, "루미 화면 번역",
                    "설정 파일을 읽지 못해 기본값으로 시작했습니다. 설정을 저장하면 원래 파일은 같은 폴더에 .bak 파일(settings.txt.bak)로 남깁니다.", ToolTipIcon.Warning);
            string updateFailure = UpdateManager.TakeFailureNote();
            if (updateFailure != null)
                OnUiThread(delegate { MessageBox.Show(updateFailure, "루미 업데이트 실패", MessageBoxButtons.OK, MessageBoxIcon.Warning); });

            if (settings.AutoCheckUpdate && !string.IsNullOrWhiteSpace(settings.GitHubRepo))
            {
                Task.Run(delegate
                {
                    Thread.Sleep(4000);
                    if (closing) return;
                    string ignoredErr;
                    UpdateReleaseInfo rel = UpdateManager.CheckLatestRelease(settings.GitHubRepo, settings.GitHubToken, out ignoredErr);
                    if (rel != null && UpdateManager.IsNewerVersion(rel.ParsedVersion, UpdateManager.CurrentVersion) && !closing)
                    {
                        try
                        {
                            start.BeginInvoke(new Action(delegate
                            {
                                start.SetUpdateAvailable(rel.TagName);
                                tray.ShowBalloonTip(4000, "루미 새 버전 알림 (" + rel.TagName + ")",
                                    "시작 화면의 [↑ " + rel.TagName + "] 또는 트레이 [업데이트 확인]으로 1클릭 자동 패치할 수 있어요.",
                                    ToolTipIcon.Info);
                            }));
                        }
                        catch { }
                    }
                });
            }
        }

        // ── 진행 단계 표시 (오른쪽 아래 상태 알약)
        private Rectangle pillBounds;
        private int stage1StartTick;
        private int stage2StartTick;
        private int stage1DoneGeneration = -1; // 1차를 한 번 끝까지 읽은 화면(generation)
        private bool stage1Open; // 1차가 시작됐고 아직 끝나지 않음
        private readonly StageClock stageClock = new StageClock(); // v6.0.3 1차·2차에 걸린 시간

        // v6.0.3 1차 번역(파랑) / 2차 번역(보라)과 올라가는 시간을 보여 준다. 꼬리표에는 지금 하는 일(글자 읽는 중 등)을 적는다
        private void ShowStep(bool stage2, string step)
        {
            if (!settings.ShowStatusWidget || pillBounds.Width < 40) return;
            if (stage2 || settings.Stage2Only)
                statusPill.ShowLive(pillBounds, StatusPillKind.Refining, stageClock.Stage2LivePrefix, stage2StartTick, step);
            else
                statusPill.ShowLive(pillBounds, StatusPillKind.Translating, stageClock.Stage1LivePrefix, stage1StartTick, step);
        }

        private bool PillWorking
        {
            get { return statusPill.CurrentKind == StatusPillKind.Translating || statusPill.CurrentKind == StatusPillKind.Refining; }
        }

        private void HideWorkingPill()
        {
            if (PillWorking) statusPill.HideImmediately();
        }

        // 윗줄 '완료', 아랫줄 '최종 1.6초'(1차 + 2차)
        private void ShowAllDone(Rectangle bounds, string title = "완료")
        {
            TimingLog("완료 표시 " + stageClock.TotalText + " (1차 " + stageClock.Stage1Ms + "ms, 2차 " + stageClock.Stage2Ms + "ms)");
            if (settings.ShowStatusWidget) statusPill.ShowDone(bounds, title, stageClock.TotalText, 3000);
        }

        // 1차 읽기가 끝났을 때: 걸린 시간을 적고, 2차가 남았으면 '2차 대기', 아니면 '완료'를 보여 준다
        private void FinishStage1(TranslationFrame translated, Rectangle bounds, int scanStart, bool stage2Pending, bool newRound)
        {
            int began = stage1Open ? stage1StartTick : scanStart;
            if (translated.MorePending)
            {
                // 아직 남은 줄이 있어 이어서 읽는다 → 처음 시작한 때부터 계속 잰다
                stage1StartTick = began;
                stage1Open = true;
                return;
            }
            int took = unchecked(Environment.TickCount - began);
            bool fresh = stage1Open;
            stage1Open = false;
            bool hasText = translated.Patches != null && translated.Patches.Count > 0;
            if (settings.Stage2Only)
            {
                // 2단계만: 바뀐 곳도 정밀 번역 엔진으로 번역했다
                stageClock.Reset();
                stageClock.SetStage2(took);
                if (hasText && PillWorking) ShowAllDone(bounds);
                return;
            }
            // 2차를 기다리는 동안 조금 바뀐 곳만 다시 읽은 시간으로 덮어쓰지 않는다
            if (fresh || newRound || stageClock.Stage1Ms < 0) stageClock.SetStage1(took);
            if (!hasText) return;
            if (stage2Pending)
            {
                if (settings.ShowStatusWidget && statusPill.CurrentKind == StatusPillKind.Translating)
                    statusPill.ShowState(bounds, StatusPillKind.Waiting, stageClock.WaitingText, "",
                        Math.Max(400, settings.DwellRefineDelayMs) + 2500);
            }
            else if (settings.DwellRefineMode == DwellRefineEngineMode.Off || statusPill.CurrentKind == StatusPillKind.Translating)
                ShowAllDone(bounds);
        }

        // 번역 스레드에서 오는 단계 알림 → 화면 스레드로 넘겨, 지금 그 단계의 알약이 떠 있을 때만 글자를 바꾼다
        private void OnTranslatorStep(bool stage2, string step)
        {
            if (closing || !start.IsHandleCreated) return;
            try
            {
                start.BeginInvoke(new Action(delegate
                {
                    if (closing) return;
                    StatusPillKind expected = stage2 || settings.Stage2Only ? StatusPillKind.Refining : StatusPillKind.Translating;
                    if (statusPill.CurrentKind == expected) ShowStep(stage2, step);
                }));
            }
            catch { }
        }

        private void OnWorkerReadyChanged()
        {
            if (closing || !start.IsHandleCreated) return;
            try { start.BeginInvoke(new Action(UpdateStatus)); }
            catch { }
        }

        private void OnPhrasesReloaded()
        {
            if (closing || !start.IsHandleCreated) return;
            try
            {
                start.BeginInvoke(new Action(delegate
                {
                    idleNoChangeTicks = 0;
                    ScheduleImmediateTick();
                }));
            }
            catch { }
        }

        private void OnPeekChanged(bool active)
        {
            if (closing) return;
            peekActive = active;
            bool hideAll = peekActive || menuOpen;
            bool allowRegionEdit = translationEnabled && !pinnedRegion.IsEmpty && !menuOpen;
            overlay.SetPeekState(hideAll, allowRegionEdit && peekActive);
            overviewOverlay.SetPeekHidden(hideAll);
            codeExplainOverlay.SetPeekHidden(hideAll);
            statusPill.SetPeekHidden(hideAll);
            regionToolbar.SetPeekHidden(hideAll);
        }

        private void OnMenuOpened()
        {
            if (closing || !translationEnabled) return;
            menuOpen = true;
            overlay.SetPeekState(true, false);
            overviewOverlay.SetPeekHidden(true);
            codeExplainOverlay.SetPeekHidden(true);
            statusPill.SetPeekHidden(true);
            regionToolbar.SetPeekHidden(true);
        }

        private void OnMenuClosed()
        {
            if (closing) return;
            menuOpen = false;
            bool allowRegionEdit = translationEnabled && !pinnedRegion.IsEmpty && peekActive;
            overlay.SetPeekState(peekActive, allowRegionEdit);
            overviewOverlay.SetPeekHidden(peekActive);
            codeExplainOverlay.SetPeekHidden(peekActive);
            statusPill.SetPeekHidden(peekActive);
            regionToolbar.SetPeekHidden(peekActive);
            if (translationEnabled && !overlay.IsRegionEditing) ScheduleImmediateTick();
        }

        private void OnRegionBoundsCommitted(Rectangle newBounds)
        {
            if (closing || !translationEnabled || pinnedRegion.IsEmpty) return;
            if (newBounds.Width < 16 || newBounds.Height < 16) return;
            pinnedRegion = newBounds;
            RememberRegion(pinnedRegion); // v5.3.43 옮기거나 크기를 바꾼 상자도 기억
            DropRegionSnapshot();
            generation++;
            CancelInFlightScan();
            // v6.0.4 옮긴 자리는 새 화면이므로 정밀 번역도 처음부터 다시 받는다('초고속'을 끈 설정에서는 옮긴 뒤 1단계 번역만 남았다)
            CancelDwellRefine(true);
            stageClock.Reset();
            lastBounds = Rectangle.Empty;
            idleNoChangeTicks = 0;
            timer.Interval = settings.Interval;
            overlay.ShowRegionFrame(pinnedRegion, settings.OverlayOpacity);

            if (codeExplainActive)
            {
                codeExplainOverlay.Reposition(pinnedRegion, codeExplainDockPref);
                lastExplainedSignature = 0UL;
                SyncRegionToolbar();
                RefreshCodeExplainAsync(true);
            }
            else
            {
                SyncRegionToolbar();
            }

            UpdateStatus();
            ScheduleImmediateTick();
        }

        // v5.3.33 [✥ 이동] 단추: 누르면 옮기기 모드, 다시 누르면 새 자리로 확정
        private void ToggleRegionMove()
        {
            if (closing) return;
            if (overlay.IsButtonRegionEditing)
            {
                overlay.EndButtonRegionEdit(true);
                return;
            }
            if (!IsRegionCaptureActive || selectingRegion || menuOpen || peekActive) return;
            overlay.BeginButtonRegionEdit();
        }

        // v5.3.42 [이동] 단추를 누른 채 끌면 옮기기 모드를 켜고 영역을 바로 따라 움직인다. 손을 떼면 그 자리로 확정하고 다시 번역한다.
        //  (옮기기 모드를 클릭으로 먼저 켜 둔 상태에서 끌어도 같다. 끈 뒤에는 옮기기 모드가 꺼진다.)
        private void OnMoveButtonDragStarted()
        {
            if (closing) return;
            if (!overlay.IsButtonRegionEditing)
            {
                if (!IsRegionCaptureActive || selectingRegion || menuOpen || peekActive) return;
                if (!overlay.BeginButtonRegionEdit()) return;
            }
            overlay.BeginButtonDrag();
        }

        private void OnMoveButtonDragged(Size delta)
        {
            if (closing || !overlay.IsButtonRegionEditing) return;
            overlay.ButtonDragBy(delta.Width, delta.Height);
        }

        private void OnMoveButtonDragEnded()
        {
            if (closing || !overlay.IsButtonRegionEditing) return;
            overlay.EndButtonRegionEdit(true);
        }

        private void OnRegionMoveModeChanged(bool active)
        {
            hotkeys.RegionMoving = active && !closing;
            if (closing) return;
            regionToolbar.SetMoveActive(active);
            // 옮기는 동안에는 번역·코드 설명을 숨겨 아래 원문이 보이게 한다.
            bool hide = active || peekActive || menuOpen;
            overviewOverlay.SetPeekHidden(hide);
            codeExplainOverlay.SetPeekHidden(hide);
            statusPill.SetPeekHidden(hide);
            if (!active)
            {
                SyncRegionToolbar();
                if (translationEnabled) ScheduleImmediateTick();
            }
        }

        private void OnRegionDragging(Rectangle bounds)
        {
            if (closing || !IsRegionCaptureActive) return;
            ExplainDockSide? side = codeExplainActive && codeExplainOverlay.HasContent
                ? (ExplainDockSide?)codeExplainOverlay.ActiveSide
                : null;
            regionToolbar.UpdateForRegion(bounds, codeExplainActive, codeExplainDockPref, side);
        }

        private void OnScrollDetected(int kind)
        {
            // 옮기기 모드에서 Enter = 확정, Esc = 취소
            if (!closing && overlay.IsButtonRegionEditing && (kind == 0x0D || kind == 0x1B))
            {
                overlay.EndButtonRegionEdit(kind == 0x0D);
                return;
            }
            if (closing || selectingRegion || !translationEnabled || menuOpen || peekActive || overlay.IsRegionEditing) return;
            // Ignore trailing mouse-up right after finishing RegionSelectorForm so Scan 1 is never interrupted.
            if (IsRegionCaptureActive && unchecked((uint)(Environment.TickCount - regionCapturedTick)) < 350) return;
            idleNoChangeTicks = 0;
            if (timer.Interval != settings.Interval) timer.Interval = settings.Interval;

            if (Hotkeys.IsDirectScrollKind(kind))
            {
                // On direct scroll: clear stale overlays immediately and wait for wheel scrolling to settle (145ms)
                // so pages fade in cleanly once instead of thrashing mid-scroll.
                ResetFrame(ScrollFadeMs);
                interactionFollowUpPending = false;
                scrollDebounceTimer.Interval = 145;
                scrollDebounceTimer.Stop();
                scrollDebounceTimer.Start();
                return;
            }

            // On mouse click / Enter / Tab: cancel any pending Stage 2 dwell refinement timer so we don't refine mid-navigation,
            // and schedule a gentle post-click rescan without killing an active OCR pass.
            // v5.3.46 '2단계만'에서 도는 중인 정밀 번역은 클릭으로 멈추지 않는다(멈추면 화면에 아무것도 남지 않는다).
            //  화면이 통째로 바뀌면 0.25초마다 도는 확인이 멈추고 새로 읽는다.
            if (!(settings.Stage2Only && refining)) CancelDwellRefine(false);
            interactionFollowUpPending = true;
            scrollDebounceTimer.Interval = 55;
            scrollDebounceTimer.Stop();
            scrollDebounceTimer.Start();

            if (busy)
            {
                scrollRescanRequested = true; // 화면이 정말 바뀌었으면 OnTick 이 지금 하는 번역을 끊는다. 바뀌지 않았으면 끝까지 둔다
                return;
            }

            int now = Environment.TickCount;
            if (unchecked((uint)(now - lastScrollScanTick)) >= 120)
            {
                lastScrollScanTick = now;
                OnTick(null, EventArgs.Empty);
            }
        }

        private void OnScrollDebounceTick(object sender, EventArgs args)
        {
            scrollDebounceTimer.Stop();
            if (closing || selectingRegion || !translationEnabled || menuOpen || peekActive || overlay.IsRegionEditing)
            {
                interactionFollowUpPending = false;
                return;
            }
            bool wasInteractionClick = interactionFollowUpPending || clickFollowUp;
            clickFollowUp = interactionFollowUpPending;
            if (interactionFollowUpPending)
            {
                interactionFollowUpPending = false;
                scrollDebounceTimer.Interval = 140;
                scrollDebounceTimer.Start();
            }
            lastScrollScanTick = Environment.TickCount;
            if (busy)
            {
                scrollRescanRequested = true;
                // Only cancel in-flight work if we are waiting on a slow remote/offline engine or on an explicit scroll reset.
                if (translator.IsWaitingOnEngine && !wasInteractionClick)
                    CancelInFlightScan();
                return;
            }
            OnTick(null, EventArgs.Empty);
        }

        private static bool BoundsNearlyEqual(Rectangle a, Rectangle b, int tol)
        {
            return Math.Abs(a.X - b.X) <= tol &&
                Math.Abs(a.Y - b.Y) <= tol &&
                Math.Abs(a.Width - b.Width) <= tol &&
                Math.Abs(a.Height - b.Height) <= tol;
        }

        private bool IsOwnOverlayWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return false;
            return (overlay.IsHandleCreated && hwnd == overlay.Handle) ||
                (overviewOverlay.IsHandleCreated && hwnd == overviewOverlay.Handle) ||
                (codeExplainOverlay.IsHandleCreated && hwnd == codeExplainOverlay.Handle) ||
                (statusPill.IsHandleCreated && hwnd == statusPill.Handle) ||
                (regionToolbar.IsHandleCreated && hwnd == regionToolbar.Handle);
        }

        private void OnForegroundChanged()
        {
            if (closing || selectingRegion || !translationEnabled) return;
            // In pinned region mode, changing window focus (e.g. clicking the Region Toolbar, StartWindow,
            // or closing RegionSelectorForm) must NEVER wipe or cancel the pinned region's translations.
            if (!pinnedRegion.IsEmpty) return;

            IntPtr fg = Native.GetForegroundWindow();
            if (IsOwnOverlayWindow(fg)) return;
            Rectangle bounds = fg != IntPtr.Zero ? Native.VisibleBounds(fg) : Rectangle.Empty;
            if (fg != target || (!lastBounds.IsEmpty && bounds != lastBounds))
            {
                ResetFrame();
                idleNoChangeTicks = 0;
                timer.Interval = settings.Interval;
                interactionFollowUpPending = false;
                scrollDebounceTimer.Interval = 110;
                scrollDebounceTimer.Stop();
                scrollDebounceTimer.Start();
            }
        }

        private void OnTargetMovedOrResized()
        {
            if (closing || selectingRegion || !translationEnabled) return;
            if (IsRegionCaptureActive && unchecked((uint)(Environment.TickCount - regionCapturedTick)) < 350) return;

            // If the tracked window under a pinned region moves or resizes, clear stale Korean immediately
            // (keeping the green box visible) and freshly recognize the newly positioned content.
            if (!pinnedRegion.IsEmpty)
            {
                ResetFrame();
                idleNoChangeTicks = 0;
                timer.Interval = settings.Interval;
                interactionFollowUpPending = false;
                scrollDebounceTimer.Interval = 110;
                scrollDebounceTimer.Stop();
                scrollDebounceTimer.Start();
                return;
            }

            IntPtr fg = Native.GetForegroundWindow();
            Rectangle bounds = fg != IntPtr.Zero ? Native.VisibleBounds(fg) : Rectangle.Empty;
            if (fg != target || (!lastBounds.IsEmpty && bounds != lastBounds))
            {
                ResetFrame();
                idleNoChangeTicks = 0;
                timer.Interval = settings.Interval;
                interactionFollowUpPending = false;
                scrollDebounceTimer.Interval = 110;
                scrollDebounceTimer.Stop();
                scrollDebounceTimer.Start();
            }
        }

        private void ScheduleImmediateTick()
        {
            if (closing || selectingRegion || !translationEnabled) return;
            timer.Interval = settings.Interval;
            if (start.IsHandleCreated)
            {
                try { start.BeginInvoke(new Action(() => OnTick(null, EventArgs.Empty))); }
                catch { }
            }
        }

        private void ShowStart()
        {
            // 설정 창이 열려 있으면 그 창을 앞으로. 시작 화면에서 바꾼 것을 설정 창의 [저장]이 열 때의 값으로 되돌려 버린다
            if (settingsWindow != null) { settingsWindow.Activate(); return; }
            start.Show();
            start.WindowState = FormWindowState.Normal;
            start.Activate();
        }

        private void OpenDemo()
        {
            if (demo == null || demo.IsDisposed) demo = new DemoWindow();
            demo.Show();
            demo.WindowState = FormWindowState.Normal;
            demo.Activate();
        }

        private SettingsWindow settingsWindow; // 열려 있는 설정 창

        private void OpenSettings()
        {
            // v6.0.4 트레이에서 또 열면 있던 창을 앞으로 (두 창이 서로 다른 값으로 저장하지 않게)
            if (settingsWindow != null) { settingsWindow.Activate(); return; }
            using (var window = new SettingsWindow(settings, translator.CacheCount, translator.Phrases.PhraseCount,
                ApplySettings, OpenUserDictionary, OpenHistory, ClearTranslationCache,
                percent => { overlay.SetOpacityPercent(percent); overviewOverlay.SetOpacityPercent(percent); codeExplainOverlay.SetOpacityPercent(percent); },
                StartUpdate))
            {
                settingsWindow = window;
                try { window.ShowDialog(); }
                finally { settingsWindow = null; }
            }
            overlay.SetOpacityPercent(settings.OverlayOpacity);
            overviewOverlay.SetOpacityPercent(settings.OverlayOpacity);
            codeExplainOverlay.SetOpacityPercent(settings.OverlayOpacity);
            UpdateStatus();
        }

        private void OpenHistory()
        {
            using (var window = new TranslationHistoryWindow(
                () => translator.History.Snapshot(),
                (src, tr) =>
                {
                    bool ok = translator.Phrases.AddOrUpdateUserPhrase(src, tr);
                    if (ok)
                    {
                        translator.History.Record(src, tr, "사용자 사전");
                        ScheduleImmediateTick();
                    }
                    return ok;
                }))
                window.ShowDialog();
        }

        private void AddCodeExplainDockPreset(ExplainDockPreference pref, string label)
        {
            var item = new ToolStripMenuItem(label, null, delegate { SetCodeExplainDock(pref); });
            item.Tag = pref;
            codeExplainDockMenu.DropDownItems.Add(item);
        }

        private void SetCodeExplainDock(ExplainDockPreference pref)
        {
            codeExplainDockPref = pref;
            if (codeExplainActive && IsRegionCaptureActive)
            {
                codeExplainOverlay.Reposition(pinnedRegion, codeExplainDockPref);
                SyncRegionToolbar();
            }
        }

        private void CycleCodeExplainDock()
        {
            int next = ((int)codeExplainDockPref + 1) % 5;
            SetCodeExplainDock((ExplainDockPreference)next);
        }

        private void SyncRegionToolbar()
        {
            if (!IsRegionCaptureActive || selectingRegion)
            {
                regionToolbar.ClearAndHide();
                return;
            }
            ExplainDockSide? side = codeExplainActive && codeExplainOverlay.HasContent
                ? (ExplainDockSide?)codeExplainOverlay.ActiveSide
                : null;
            regionToolbar.UpdateForRegion(pinnedRegion, codeExplainActive, codeExplainDockPref, side);
        }

        // Strictly limited to the active Region Capture toggled content.
        private void ToggleCodeExplain()
        {
            if (closing || selectingRegion || !IsRegionCaptureActive) return;
            if (codeExplainActive)
            {
                DisableCodeExplain();
                SyncRegionToolbar();
                UpdateStatus();
                return;
            }

            codeExplainActive = true;
            lastExplainedSignature = 0UL;
            codeExplainOverlay.Present(pinnedRegion, "분석 중", "영역 캡처 안의 코드를 분석하고 있어요...",
                codeExplainDockPref, settings.OverlayOpacity);
            SyncRegionToolbar();
            UpdateStatus();
            RefreshCodeExplainAsync(true);
        }

        private void DisableCodeExplain()
        {
            codeExplainActive = false;
            lastExplainedSignature = 0UL;
            codeExplainDebounceTimer.Stop();
            CancelInFlightExplain();
            codeExplainOverlay.ClearAndHide();
        }

        private void CancelInFlightExplain()
        {
            CancellationTokenSource old = explainCancel;
            explainCancel = null;
            if (old != null)
            {
                try { old.Cancel(); }
                catch { }
                old.Dispose();
            }
        }

        private void OnCodeExplainDebounceTick(object sender, EventArgs args)
        {
            codeExplainDebounceTimer.Stop();
            if (closing || selectingRegion || !IsRegionCaptureActive || !codeExplainActive || peekActive || menuOpen || overlay.IsRegionEditing)
                return;
            RefreshCodeExplainAsync(false);
        }

        // 영역의 가운데·네 귀퉁이·네 변 가운데(9곳)에 보이는 창 중 '번역 제외 앱'이 있는지 본다
        private bool RegionHasExcludedWindow(Rectangle r)
        {
            int inset = 4;
            int[] xs = { r.Left + inset, r.Left + r.Width / 2, r.Right - 1 - inset };
            int[] ys = { r.Top + inset, r.Top + r.Height / 2, r.Bottom - 1 - inset };
            for (int i = 0; i < xs.Length; i++)
            {
                for (int j = 0; j < ys.Length; j++)
                {
                    IntPtr w = Native.RootWindowAt(new Point(xs[i], ys[j]));
                    if (w == IntPtr.Zero || w == overlay.Handle) continue;
                    if (Native.WindowProcessId(w) == processId) continue;
                    string name = Native.WindowProcessName(w);
                    if (!string.IsNullOrEmpty(name) && settings.IsWindowExcluded(w, name)) return true;
                }
            }
            return false;
        }

        private async void RefreshCodeExplainAsync(bool force)
        {
            if (closing || selectingRegion || !IsRegionCaptureActive || !codeExplainActive) return;

            Rectangle region = pinnedRegion;
            if (region.Width < 16 || region.Height < 16) return;
            if (RegionHasExcludedWindow(region)) return; // 번역 제외 앱이 영역에 보이면 코드 설명(외부 전송 가능)도 안 함

            // Reuse the already-captured clean region frame from LocalTranslator whenever available (0 screen-capture overhead).
            Bitmap snapshot = translator.TryClonePreviousImage(region.Size);
            if (snapshot == null)
            {
                bool needHideOverlay = !overlay.ExcludedFromCapture && overlay.Visible;
                bool needHideExplain = !codeExplainOverlay.ExcludedFromCapture && codeExplainOverlay.Visible;
                bool needHideBar = !regionToolbar.ExcludedFromCapture && regionToolbar.Visible;
                try
                {
                    if (needHideOverlay) overlay.Hide();
                    if (needHideExplain) codeExplainOverlay.Hide();
                    if (needHideBar) regionToolbar.Hide();
                    try
                    {
                        snapshot = Capture.Read(region);
                    }
                    finally
                    {
                        if (needHideOverlay && !peekActive && !menuOpen && overlay.HasContent) overlay.Show();
                        if (needHideExplain && !peekActive && !menuOpen && codeExplainOverlay.HasContent) codeExplainOverlay.Show();
                        if (needHideBar && !peekActive && !menuOpen && IsRegionCaptureActive) regionToolbar.Show();
                    }
                }
                catch
                {
                    if (snapshot != null) snapshot.Dispose();
                    return;
                }
            }

            if (snapshot == null) return;
            ulong sig = Capture.ComputeQuickSignature(snapshot);
            if (!force && sig != 0UL && sig == lastExplainedSignature)
            {
                snapshot.Dispose();
                return;
            }

            CancelInFlightExplain();
            var cts = new CancellationTokenSource();
            explainCancel = cts;
            CancellationToken token = cts.Token;
            BackendConfig backend = settings.ToCodeExplainBackendConfig();
            OcrEngineMode ocrMode = settings.OcrMode;

            CodeExplainResult result = null;
            try
            {
                result = await Task.Run(delegate
                {
                    try
                    {
                        return CodeExplainer.Explain(snapshot, null, backend,
                            img => translator.ReadCodeFromImage(img, ocrMode), translator.Phrases, token);
                    }
                    finally
                    {
                        snapshot.Dispose();
                    }
                }, token);
            }
            catch (OperationCanceledException)
            {
                try { snapshot.Dispose(); }
                catch { }
                return;
            }
            catch (Exception error)
            {
                try { snapshot.Dispose(); }
                catch { }
                if (!closing && !token.IsCancellationRequested && codeExplainActive && IsRegionCaptureActive && region == pinnedRegion)
                {
                    codeExplainOverlay.Present(pinnedRegion, "오류", "코드 분석 중 오류가 발생했습니다.\r\n" + error.Message,
                        codeExplainDockPref, settings.OverlayOpacity);
                    SyncRegionToolbar();
                }
                return;
            }

            if (closing || token.IsCancellationRequested || result == null || !codeExplainActive || !IsRegionCaptureActive || region != pinnedRegion)
                return;

            lastExplainedSignature = sig;
            string meta = result.DetectedLanguage + " · " + result.Provider;
            codeExplainOverlay.Present(pinnedRegion, meta, result.Summary, codeExplainDockPref, settings.OverlayOpacity);
            SyncRegionToolbar();
        }

        private void AddOpacityPreset(int percent, string label)
        {
            var item = new ToolStripMenuItem(label, null, delegate { SetOverlayOpacity(percent, true); });
            item.Tag = percent;
            opacityMenu.DropDownItems.Add(item);
        }

        private void RefreshOpacityMenuChecks()
        {
            foreach (ToolStripItem raw in opacityMenu.DropDownItems)
            {
                var item = raw as ToolStripMenuItem;
                if (item != null && item.Tag is int)
                    item.Checked = (int)item.Tag == settings.OverlayOpacity;
            }
        }

        private void SetOverlayOpacity(int percent, bool persist)
        {
            int clamped = percent < 20 ? 20 : (percent > 100 ? 100 : percent);
            settings.OverlayOpacity = clamped;
            overlay.SetOpacityPercent(clamped);
            overviewOverlay.SetOpacityPercent(clamped);
            codeExplainOverlay.SetOpacityPercent(clamped);
            if (persist)
            {
                try { settings.Save(settingsPath); }
                catch { }
            }
            UpdateStatus();
        }

        private void OpenUserDictionary()
        {
            translator.Phrases.EnsureUserPhrasesFile();
            try { Process.Start("notepad.exe", "\"" + translator.Phrases.UserPhrasesPath + "\""); }
            catch { }
        }

        private void ClearTranslationCache()
        {
            translator.ClearCache();
            ResetFrame();
            UpdateStatus();
        }

        private void RefreshRegionMenuItems()
        {
            bool active = IsRegionCaptureActive;
            bool fullActive = translationEnabled && pinnedRegion.IsEmpty;
            fullWindowToggleMenuItem.Text = fullActive ? "전체 창 자동 번역 끄기" : "전체 창 자동 번역 켜기";
            regionToggleMenuItem.Text = active ? "영역 캡처 번역 끄기" : "영역 캡처 번역";
            regionReselectMenuItem.Visible = active;

            codeExplainToggleMenuItem.Enabled = active;
            codeExplainToggleMenuItem.Text = !active
                ? "코드 한글 설명 (영역 캡처 전용)"
                : (codeExplainActive ? "코드 한글 설명 끄기" : "코드 한글 설명 켜기");

            codeExplainDockMenu.Visible = active;
            foreach (ToolStripItem raw in codeExplainDockMenu.DropDownItems)
            {
                var item = raw as ToolStripMenuItem;
                if (item != null && item.Tag is ExplainDockPreference)
                    item.Checked = (ExplainDockPreference)item.Tag == codeExplainDockPref;
            }
        }

        private void RefreshExcludeMenuItem()
        {
            if (string.IsNullOrEmpty(lastExternalProcess))
            {
                excludeCurrentMenuItem.Text = "현재 앱 번역 제외";
                excludeCurrentMenuItem.Enabled = false;
            }
            else if (settings.IsWindowExcluded(lastExternalWindow, lastExternalProcess))
            {
                excludeCurrentMenuItem.Text = "제외됨: " + lastExternalProcess;
                excludeCurrentMenuItem.Enabled = false;
            }
            else
            {
                excludeCurrentMenuItem.Text = "‘" + lastExternalProcess + "’ 번역 제외에 추가";
                excludeCurrentMenuItem.Enabled = true;
            }
        }

        private void ExcludeCurrentApp()
        {
            if (string.IsNullOrEmpty(lastExternalProcess)) return;
            if (!settings.AddExcludedProcess(lastExternalProcess)) return;
            try { settings.Save(settingsPath); }
            catch { }
            ResetFrame();
            UpdateStatus();
        }

        private void AddStyleModePreset(OverlayStyleMode mode, string label)
        {
            var item = new ToolStripMenuItem(label, null, delegate { SetQuickStyleMode(mode); });
            item.Tag = mode;
            item.ToolTipText = EngineScores.ForStyle(mode).ToolTip;
            styleModeMenu.DropDownItems.Add(item);
        }

        private void RefreshQuickStyleMenuChecks()
        {
            foreach (ToolStripItem raw in styleModeMenu.DropDownItems)
            {
                var item = raw as ToolStripMenuItem;
                if (item != null && item.Tag is OverlayStyleMode)
                    item.Checked = (OverlayStyleMode)item.Tag == settings.StyleMode;
            }
            dwellRefineMenuItem.Checked = settings.DwellRefineMode != DwellRefineEngineMode.Off;
            if (scopeAllMenuItem != null)
            {
                scopeAllMenuItem.Checked = !settings.SkipFileNames;
                scopeSkipNamesMenuItem.Checked = settings.SkipFileNames;
            }
            refineNowMenuItem.Enabled = translationEnabled && !selectingRegion;
        }

        private void SetQuickStyleMode(OverlayStyleMode mode)
        {
            if (settings.StyleMode == mode) return;
            Settings next = settings.Clone();
            next.StyleMode = mode;
            next.MatchOriginalStyle = true;
            next.NoteQuickChange();
            ApplySettings(next);
        }

        // 트레이 메뉴에서 번역 범위 바꾸기: 바로 저장하고 화면을 다시 번역한다
        internal void SetQuickSkipFileNames(bool skip)
        {
            if (settings.SkipFileNames == skip) return;
            Settings next = settings.Clone();
            next.SkipFileNames = skip;
            ApplySettings(next);
        }

        private void SetQuickDwellRefine(bool enabled)
        {
            // v5.3.46 끄기 직전 엔진을 기억했다가 다시 켤 때 되돌린다. 2단계만 켜진 상태에서 끄면 1단계를 켠다.
            SetQuickStages(enabled ? settings.Stage1Enabled : true, enabled);
        }

        // v5.3.46 시작 화면의 단계 체크: 1단계만 / 둘 다 / 2단계만. 둘 다 끄는 요청은 받지 않는다.
        internal void SetQuickStages(bool stage1, bool stage2)
        {
            Settings next = settings.Clone();
            if (!next.SetStages(stage1, stage2)) { UpdateStatus(); return; }
            next.NoteQuickChange();
            ApplySettings(next);
        }

        private void ApplyQuickPreset(QuickPreset preset)
        {
            Settings next = settings.Clone();
            if (preset == QuickPreset.FastLocal)
            {
                // v5.3.44 초고속 로컬 = 1단계 초고속 개략 번역 + 2단계 다시 찍어 정밀 번역 (PC 안에서만)
                // v6.0.4 이 묶음은 PP-OCR·Argos 가 있어도 쓰지 않으므로 알아보지 않는다(알아보는 동안 화면이 멈췄다)
                next.ApplyFastLocalPreset(false, false);
            }
            else
            {
                next.RestoreCustomPresetSnapshot();
            }
            ApplySettings(next);
        }

        private void TriggerManualStage2Refine()
        {
            if (closing || selectingRegion || !translationEnabled || refining) return;
            CancelDwellRefine(true);
            // 메뉴가 아직 닫히는 중이라 지금 못 돌면, 닫힌 뒤 다시 건다
            stage2Owed = true;
            if (settings.Stage2Only) stage2OnlyDoneGeneration = -1;
            OnDwellRefineTick(null, EventArgs.Empty);
        }

        private void CheckAndApplyUpdateInteractive()
        {
            if (closing) return;
            string repo = settings.GitHubRepo;
            string token = settings.GitHubToken;
            Task.Run(delegate
            {
                string err;
                UpdateReleaseInfo rel = UpdateManager.CheckLatestRelease(repo, token, out err);
                try
                {
                    start.BeginInvoke(new Action(delegate
                    {
                        if (closing) return;
                        if (rel == null)
                        {
                            DialogResult openCfg = MessageBox.Show(
                                err + "\n\n[환경설정 → 앱 · 업데이트]에서 저장소 주소를 확인하시겠습니까?",
                                "루미 업데이트 확인",
                                MessageBoxButtons.YesNo,
                                MessageBoxIcon.Warning);
                            if (openCfg == DialogResult.Yes) OpenSettings();
                            return;
                        }

                        string curVer = UpdateManager.CurrentVersion.ToString(3);
                        if (!UpdateManager.IsNewerVersion(rel.ParsedVersion, UpdateManager.CurrentVersion))
                        {
                            MessageBox.Show(
                                "이미 최신 버전(v" + curVer + ")을 사용 중입니다.\n(GitHub 최신 릴리즈: " + rel.TagName + ")",
                                "루미 업데이트 확인",
                                MessageBoxButtons.OK,
                                MessageBoxIcon.Information);
                            return;
                        }

                        start.SetUpdateAvailable(rel.TagName);
                        string sizeText = rel.AssetSizeBytes > 0
                            ? string.Format(" ({0:0.0} MB)", rel.AssetSizeBytes / 1048576.0)
                            : "";
                        DialogResult ask = MessageBox.Show(
                            "새 버전 " + rel.TagName + sizeText + " 이(가) 있습니다! (현재 v" + curVer + ")\n\n" +
                            "지금 자동으로 다운로드·패치 후 재실행할까요?\n(개인 설정·사용자 사전·번역 캐시는 그대로 유지됩니다.)",
                            "루미 자동 업데이트",
                            MessageBoxButtons.YesNo,
                            MessageBoxIcon.Information);
                        if (ask != DialogResult.Yes) return;

                        tray.ShowBalloonTip(3000, "루미 자동 업데이트", rel.TagName + " 패키지를 다운로드하는 중입니다...", ToolTipIcon.Info);
                        StartUpdate(rel, token, null, delegate(string error)
                        {
                            MessageBox.Show(error, "루미 업데이트 실패", MessageBoxButtons.OK, MessageBoxIcon.Error);
                        });
                    }));
                }
                catch { }
            });
        }

        private bool updating;

        // v6.0.4 내려받기 → 업데이트 도우미 띄우기 → 루미 끄기. 도우미가 정말 돌기 시작했을 때만 루미를 끈다.
        //  설정 창에서 시작했다가 그 창을 닫아도 이어진다. report(진행)·failed(까닭)는 화면 스레드에서 부른다.
        private void StartUpdate(UpdateReleaseInfo release, string token, Action<string> report, Action<string> failed)
        {
            if (updating) { failed("이미 업데이트를 내려받는 중입니다."); return; }
            updating = true;
            Action<string> progress = null;
            if (report != null) progress = delegate(string message) { OnUiThread(delegate { report(message); }); };
            Task.Run(delegate
            {
                string script, error;
                bool ok = UpdateManager.DownloadAndStagePatch(release, token, appDirectory, progress, out script, out error);
                if (ok && closing) { UpdateManager.DiscardStage(script); return; }
                if (ok) ok = UpdateManager.LaunchStagedPatch(script, out error);
                OnUiThread(delegate
                {
                    updating = false;
                    if (ok) ExitThread();
                    else failed(error);
                });
            });
        }

        private void OnUiThread(Action action)
        {
            try { start.BeginInvoke(action); }
            catch (InvalidOperationException) { } // 루미를 끄는 중
        }

        private string ApplySettings(Settings updated)
        {
            updated.NormalizeStages(); // v5.3.46 1단계·2단계를 둘 다 끌 수는 없다
            if (!hotkeys.Configure(updated))
                return "이미 사용 중인 단축키가 있습니다. 다른 조합을 선택해 주세요.";
            try { updated.Save(settingsPath); }
            catch (Exception error)
            {
                if (!(error is IOException) && !(error is UnauthorizedAccessException)) throw;
                if (shortcutsAvailable) shortcutsAvailable = hotkeys.Configure(settings);
                else hotkeys.Unregister();
                UpdateStatus();
                return "환경설정을 저장할 수 없습니다. 쓰기 권한을 확인해 주세요.";
            }

            // 켜져 있으면 늘 지금 실행 파일 자리로 다시 적는다(폴더를 옮긴 뒤에도 맞게)
            if (updated.AutoStart || settings.AutoStart)
                Settings.ApplyAutoStart(updated.AutoStart);

            settings = updated;
            ApplyRereadOptions(true);
            overlay.SetOpacityPercent(settings.OverlayOpacity);
            overlay.SetSmoothFadeEnabled(settings.SmoothOverlayFade);
            overviewOverlay.SetOpacityPercent(settings.OverlayOpacity);
            codeExplainOverlay.SetOpacityPercent(settings.OverlayOpacity);
            if (!settings.ShowStatusWidget) statusPill.HideImmediately();
            dwellRefineTimer.Interval = Math.Max(400, settings.DwellRefineDelayMs);
            translator.ResetRemoteBackoff();
            translator.SetTranslateWorkers(settings.TranslateWorkers);
            translator.SetDraftTranslateBoost(settings.UltraFastActive);
            translator.SetOcrWorkers(settings.OcrWorkers);
            offlineUnavailable = false;
            shortcutsAvailable = true;
            idleNoChangeTicks = 0;
            timer.Interval = settings.Interval;
            BackendConfig stage1Cfg = settings.ToStage1BackendConfig(translator.EngineDirectory);
            bool stage1NeedsLocal = stage1Cfg.Mode == TranslationBackendMode.OfflineBergamot || stage1Cfg.Mode == TranslationBackendMode.ArgosLocal;
            if (settings.UseOfflineEngine && translator.OfflineAvailable && stage1NeedsLocal)
                Task.Run(() => translator.WarmupOffline(stage1Cfg.BergamotHighQuality, stage1Cfg.Mode == TranslationBackendMode.ArgosLocal));
            if (settings.UsesPaddleOcr)
                Task.Run(() => translator.WarmupPaddleOcr());
            ResetFrame();
            if (codeExplainActive && IsRegionCaptureActive)
            {
                lastExplainedSignature = 0UL;
                RefreshCodeExplainAsync(true);
            }
            UpdateStatus();
            if (translationEnabled) ScheduleImmediateTick();
            return null;
        }

        private void DispatchToggleRegionCapture()
        {
            if (closing) return;
            if (selectingRegion && regionAdjuster == null)
            {
                RegionSelectorForm.CancelIfActive();
                return;
            }
            if (start.IsHandleCreated)
            {
                try { start.BeginInvoke(new Action(ToggleRegionCapture)); return; }
                catch { }
            }
            ToggleRegionCapture();
        }

        private void DispatchBeginRegionCapture()
        {
            if (closing || selectingRegion) return;
            if (start.IsHandleCreated)
            {
                try { start.BeginInvoke(new Action(ReselectRegion)); return; }
                catch { }
            }
            ReselectRegion();
        }

        // '새 영역 다시 캡처': 새로 그리려고 누른 것이므로 저절로 시작하지 않고 그릴 때까지 기다린다
        private void ReselectRegion() { BeginRegionCapture(true); }

        private void ToggleRegionCapture()
        {
            if (closing) return;
            if (regionAdjuster != null && selectingRegion)
            {
                // 새 영역을 끌어 그리는 중에 단축키를 다시 누름 = 끄기
                StopTranslation();
                return;
            }
            if (selectingRegion)
            {
                RegionSelectorForm.CancelIfActive();
                return;
            }
            // Pressing the same region-capture shortcut while region translation is active turns it OFF completely.
            if (translationEnabled && !pinnedRegion.IsEmpty)
            {
                StopTranslation();
                return;
            }
            BeginRegionCapture(false);
        }

        private void BeginRegionCapture(bool drawNew)
        {
            if (closing || selectingRegion) return;
            EndRegionAdjust();
            selectingRegion = true;
            // v5.3.43 앱마다 영역 기억: 앞에 있는 창이 예전에 영역을 잡은 프로그램·같은 크기 창이면 지난 상자를 미리 보여 준다
            Rectangle suggested = Rectangle.Empty;
            string suggestedLabel = null;
            if (settings.RememberRegions && regionMemory != null)
            {
                try
                {
                    string app, why;
                    if (regionMemory.TryRecall(RegionMemory.PickTargetWindow(), out suggested, out app, out why))
                        suggestedLabel = "지난 영역 (" + app + ")";
                    else
                        suggested = Rectangle.Empty;
                }
                catch { suggested = Rectangle.Empty; }
            }
            bool wasEnabled = translationEnabled;
            bool startWasVisible = start.Visible;
            bool hadRegion = !pinnedRegion.IsEmpty;
            timer.Stop();
            scrollDebounceTimer.Stop();
            codeExplainDebounceTimer.Stop();
            scrollRescanRequested = false;
            ResetFrame(0);
            codeExplainOverlay.SetPeekHidden(true);
            regionToolbar.SetPeekHidden(true);

            if (startWasVisible)
            {
                start.Hide();
                Application.DoEvents();
                Thread.Sleep(40);
            }

            // v6.0.3 지난 영역이 있으면 그리기 화면 없이 바로 번역하고, 정한 시간 동안만 끌어서 바꿀 수 있게 한다
            if (!drawNew && !suggested.IsEmpty)
            {
                selectingRegion = false;
                ActivateRegion(suggested, null, false);
                BeginRegionAdjust(suggested);
                return;
            }

            RegionCaptureResult captured = null;
            List<Rectangle> excludedNow = FindExcludedAreas(SystemInformation.VirtualScreen);
            try
            {
                captured = RegionSelectorForm.CaptureRegion(null, suggested, suggestedLabel);
            }
            catch (Exception error)
            {
                Debug.WriteLine("Region capture failed: " + error.Message);
                tray.ShowBalloonTip(2500, "영역 캡처 오류", error.Message, ToolTipIcon.Warning);
            }
            finally
            {
                selectingRegion = false;
            }

            if (captured == null)
            {
                if (startWasVisible) { start.Show(); ShowStart(); } // 설정 창이 열려 있으면 ShowStart 는 설정 창만 앞으로 가져온다
                if (wasEnabled)
                {
                    if (hadRegion)
                    {
                        codeExplainOverlay.SetPeekHidden(false);
                        regionToolbar.SetPeekHidden(false);
                        SyncRegionToolbar();
                    }
                    timer.Start();
                    ScheduleImmediateTick();
                }
                return;
            }

            using (captured)
            {
                // v6.0.4 고를 때 찍어 둔 그림에 번역 제외 앱이 들어 있으면 쓰지 않는다(새로 찍으면 그 자리는 지워진다)
                bool reuse = !TouchesAny(excludedNow, captured.ScreenBounds) &&
                    !TouchesAny(FindExcludedAreas(captured.ScreenBounds), captured.ScreenBounds);
                ActivateRegion(captured.ScreenBounds, reuse ? captured.DetachImage() : null, true);
            }
        }

        // 이 영역에서 번역을 시작한다. snapshot 이 없으면 지금 화면을 새로 찍는다
        private void ActivateRegion(Rectangle region, Bitmap snapshot, bool remember)
        {
            ClearPinnedRegion();
            pinnedRegion = region;
            initialRegionSnapshot = snapshot;
            if (remember) RememberRegion(pinnedRegion);

            translationEnabled = true;
            hotkeys.TranslationEnabled = true;
            peekActive = false;
            menuOpen = false;
            regionCapturedTick = Environment.TickCount;
            overlay.SetPeekState(false, false);
            codeExplainOverlay.SetPeekHidden(false);
            regionToolbar.SetPeekHidden(false);
            target = IntPtr.Zero;
            tracker.SetTrackedWindow(IntPtr.Zero);
            idleNoChangeTicks = 0;
            timer.Interval = settings.Interval;
            ResetFrame();
            overlay.ShowRegionFrame(pinnedRegion, settings.OverlayOpacity);
            SyncRegionToolbar();
            timer.Start();
            UpdateStatus();
            if (busy || refining) scrollRescanRequested = true; // 하던 읽기가 멈추는 대로 새 영역을 바로 읽는다
            OnTick(null, EventArgs.Empty);
        }

        // ── v6.0.3 지난 영역으로 바로 시작한 뒤 잠깐 동안 끌어서 영역 바꾸기
        private RegionAdjuster regionAdjuster;

        private void BeginRegionAdjust(Rectangle region)
        {
            EndRegionAdjust();
            var adjuster = new RegionAdjuster(region, settings.RegionAdjustMs,
                () => regionToolbar.Visible ? regionToolbar.Bounds : Rectangle.Empty,
                hwnd => hwnd != IntPtr.Zero && Native.WindowProcessId(hwnd) == processId &&
                    !(demo != null && demo.IsHandleCreated && hwnd == demo.Handle),
                OnRegionAdjustDragStarted, OnRegionAdjustFinished);
            regionAdjuster = adjuster;
            if (!adjuster.Start()) EndRegionAdjust();
        }

        private void EndRegionAdjust()
        {
            RegionAdjuster old = regionAdjuster;
            regionAdjuster = null;
            if (old != null) old.Dispose();
        }

        // 끌기 시작: 지난 영역의 번역을 멈추고 지운다
        private void OnRegionAdjustDragStarted()
        {
            if (closing || regionAdjuster == null || !IsRegionCaptureActive) return;
            selectingRegion = true;
            timer.Stop();
            scrollDebounceTimer.Stop();
            scrollRescanRequested = false;
            ResetFrame(0);
            regionToolbar.SetPeekHidden(true);
        }

        private void OnRegionAdjustFinished(RegionAdjustResult result, Rectangle picked)
        {
            if (closing || regionAdjuster == null) return;
            regionAdjuster = null; // 이미 스스로 정리함
            bool dragged = selectingRegion;
            selectingRegion = false;
            regionCapturedTick = Environment.TickCount; // 방금 뗀 마우스 때문에 다시 읽지 않게
            if (result == RegionAdjustResult.Off)
            {
                StopTranslation();
                return;
            }
            if (!IsRegionCaptureActive) return;
            if (result == RegionAdjustResult.Changed)
                ActivateRegion(picked, null, true);
            else if (dragged)
                ActivateRegion(pinnedRegion, null, false); // 너무 작게 그림 → 지난 영역으로 되돌림
        }

        // v5.3.43 영역 상자를 그 아래 창(프로그램 이름 + 창 크기) 기준으로 기억한다
        private void RememberRegion(Rectangle region)
        {
            if (!settings.RememberRegions || regionMemory == null || region.IsEmpty) return;
            try { regionMemory.Remember(region); }
            catch (Exception error) { Debug.WriteLine("Region memory failed: " + error.Message); }
        }

        private void ClearPinnedRegion()
        {
            if (overlay.IsButtonRegionEditing) overlay.EndButtonRegionEdit(false);
            pinnedRegion = Rectangle.Empty;
            DisableCodeExplain();
            regionToolbar.ClearAndHide();
            DropRegionSnapshot();
        }

        private void DropRegionSnapshot()
        {
            Bitmap old = initialRegionSnapshot;
            initialRegionSnapshot = null;
            if (old != null) old.Dispose();
        }

        // v6.0.4 번역 제외 앱의 창이 bounds 안에서 보이는 자리. 화면을 찍는 스레드에서도 부른다.
        private List<Rectangle> FindExcludedAreas(Rectangle bounds)
        {
            Settings current = settings;
            if (current == null || string.IsNullOrWhiteSpace(current.ExcludedProcesses)) return null;
            return Native.VisibleAreasOf(bounds, window => current.IsWindowExcluded(window, Native.WindowProcessName(window)));
        }

        private static bool TouchesAny(List<Rectangle> areas, Rectangle bounds)
        {
            if (areas == null) return false;
            for (int i = 0; i < areas.Count; i++)
                if (areas[i].IntersectsWith(bounds)) return true;
            return false;
        }

        private void ToggleFullWindowTranslation()
        {
            if (closing || selectingRegion) return;
            // Unified Ctrl+Win+A toggle: if full-window translation is currently ON, turn it OFF;
            // if OFF or in Region Capture mode, switch directly into full-window translation.
            if (translationEnabled && pinnedRegion.IsEmpty)
                StopTranslation();
            else
                StartTranslation();
        }

        private void StartTranslation()
        {
            EndRegionAdjust();
            ClearPinnedRegion();
            translationEnabled = true;
            hotkeys.TranslationEnabled = true;
            peekActive = false;
            menuOpen = false;
            overlay.SetPeekState(false, false);
            overviewOverlay.SetPeekHidden(false);
            idleNoChangeTicks = 0;
            timer.Interval = settings.Interval;
            ResetFrame();
            timer.Start();
            UpdateStatus();
            OnTick(null, EventArgs.Empty);
        }

        private void StopTranslation()
        {
            if (regionAdjuster != null) selectingRegion = false;
            EndRegionAdjust();
            ClearPinnedRegion();
            translationEnabled = false;
            hotkeys.TranslationEnabled = false;
            peekActive = false;
            menuOpen = false;
            target = IntPtr.Zero;
            tracker.SetTrackedWindow(IntPtr.Zero);
            timer.Stop();
            scrollDebounceTimer.Stop();
            scrollRescanRequested = false;
            ResetFrame();
            UpdateStatus();
        }

        private void ToggleTranslation()
        {
            if (translationEnabled) StopTranslation();
            else StartTranslation();
        }

        private void ResetFrame()
        {
            ResetFrame(StaleFadeMs);
        }

        // fadeMs: 옛 번역이 사라지는 시간(0 이면 바로 지움). '부드러운 페이드' 설정을 끄면 늘 바로 지운다.
        private void ResetFrame(int fadeMs)
        {
            generation++;
            CancelInFlightScan();
            CancelDwellRefine(true);
            lastBounds = Rectangle.Empty;
            lastStageLabel = "";
            lastStage2CacheNs = "";
            lastStage2Provider = "";
            overviewOverlay.ClearAndHide();
            statusPill.HideImmediately();
            stageClock.Reset();
            stage1Open = false;
            if (IsRegionCaptureActive && !selectingRegion)
                overlay.ShowRegionFrame(pinnedRegion, settings.OverlayOpacity);
            else if (fadeMs > 0 && settings.SmoothOverlayFade)
                overlay.FadeOutAndClear(fadeMs);
            else
                overlay.ClearAndHide();
        }

        private void CancelDwellRefine(bool resetCompleted)
        {
            dwellRefineTimer.Stop();
            if (resetCompleted)
            {
                stage2CompletedForFrame = false;
                stage2Owed = false;
                stage2Failures = 0;
            }
            CancellationTokenSource old = refineCancel;
            refineCancel = null;
            if (old != null)
            {
                try { old.Cancel(); }
                catch { }
                old.Dispose();
            }
        }

        // 정밀 번역(2단계)을 건다: 화면을 '정지 후 전환 대기' 시간만큼 가만히 두면 돈다
        private void ArmDwellRefine()
        {
            dwellRefineTimer.Interval = Math.Max(400, settings.DwellRefineDelayMs);
            dwellRefineTimer.Start();
            HintRefineEngine(); // v5.3.38 정밀 번역이 PC 안 Bergamot 면 기다리는 동안 그 번역기를 데워 둠
        }

        // v6.0.4 멈춰 둔 정밀 번역이 있으면, 화면이 그대로인 것을 확인한 지금 다시 건다(대기 시간은 처음부터 다시 잰다)
        private void RearmRefineIfOwed()
        {
            if (!stage2Owed || closing || refining || stage2CompletedForFrame || settings.Stage2Only || dwellRefineTimer.Enabled) return;
            ArmDwellRefine();
        }

        private void CancelInFlightScan()
        {
            CancellationTokenSource old = scanCancel;
            scanCancel = null;
            if (old != null)
            {
                try { old.Cancel(); }
                catch { }
                old.Dispose();
            }
        }

        internal static void BuildStatusModelSummary(
            Settings settings, string engineDirectory, bool offlineAvailable, bool offlineReady,
            bool offlineUnavailable, bool paddleReady, string activeOcrEngine, string activeOcrGpu,
            Func<TranslationBackendMode, bool> isRemoteBackedOff,
            out string captureText, out string translateText, out string captureTip, out string translateTip)
        {
            // 1) Capture / OCR recognition model
            if (settings.OcrMode == OcrEngineMode.PaddleXLocal)
            {
                string ocrTip;
                string ocrModel = PaddleOcrWorker.FormatModelLabel(
                    engineDirectory, paddleReady, activeOcrEngine, activeOcrGpu, out ocrTip);
                captureText = settings.UseUiAutomation ? ("UIA + " + ocrModel) : ocrModel;
                captureTip = (settings.UseUiAutomation ? "UI Automation 텍스트 직접 추출 + " : "") + ocrTip;
            }
            else
            {
                string ocrModel = "Tesseract 5 (내장 CPU)";
                captureText = settings.UseUiAutomation ? ("UIA + " + ocrModel) : ocrModel;
                captureTip = (settings.UseUiAutomation ? "UI Automation 텍스트 직접 추출 + " : "") + "내장 Tesseract 5 LSTM 영문 OCR";
            }

            // 2) Translation model (1-stage or 2-stage)
            BackendConfig backendCfg = settings.ToBackendConfig();
            if (!settings.UseOfflineEngine)
            {
                translateText = "사전 번역 전용 (오프라인 엔진 꺼짐)";
                translateTip = "내장 사전 및 사용자 사전만 사용하여 번역합니다.";
                return;
            }

            if (settings.DwellRefineMode != DwellRefineEngineMode.Off)
            {
                BackendConfig stage1 = settings.ToStage1BackendConfig(engineDirectory);
                List<BackendConfig> candidates = settings.GetDwellRefineCandidates(engineDirectory);
                BackendConfig stage2 = null;
                if (candidates != null && candidates.Count > 0)
                {
                    stage2 = candidates[candidates.Count - 1];
                    for (int i = 0; i < candidates.Count; i++)
                    {
                        BackendConfig cand = candidates[i];
                        bool isLocal = cand.Mode == TranslationBackendMode.OfflineBergamot || cand.Mode == TranslationBackendMode.ArgosLocal;
                        bool backedOff = !isLocal && isRemoteBackedOff != null && isRemoteBackedOff(cand.Mode);
                        if (isLocal || (TranslationBackends.IsConfigured(cand) && !backedOff))
                        {
                            stage2 = cand;
                            break;
                        }
                    }
                }
                if (stage2 == null) stage2 = backendCfg;

                bool s1Local = stage1.Mode == TranslationBackendMode.OfflineBergamot || stage1.Mode == TranslationBackendMode.ArgosLocal;
                string s1Label = stage1.CompactModelLabel + (s1Local && !offlineReady && offlineAvailable && !offlineUnavailable ? " (준비 중)" : "");
                string s2Label = stage2.CompactModelLabel;
                string s2TipDetail = stage2.ModelDisplayLabel;

                // If user explicitly picked a cloud/local AI for Stage 2 that is not configured yet (e.g. missing API key),
                // show that clearly instead of silently looking stuck on the offline fallback.
                BackendConfig explicitStage2 = null;
                if (settings.DwellRefineMode == DwellRefineEngineMode.GeminiApi && stage2.Mode != TranslationBackendMode.GeminiApi)
                {
                    explicitStage2 = settings.ToBackendConfig();
                    explicitStage2.Mode = TranslationBackendMode.GeminiApi;
                }
                else if (settings.DwellRefineMode == DwellRefineEngineMode.ClaudeApi && stage2.Mode != TranslationBackendMode.ClaudeApi)
                {
                    explicitStage2 = settings.ToBackendConfig();
                    explicitStage2.Mode = TranslationBackendMode.ClaudeApi;
                }
                else if (settings.DwellRefineMode == DwellRefineEngineMode.DeepLApi && stage2.Mode != TranslationBackendMode.DeepLApi)
                {
                    explicitStage2 = settings.ToBackendConfig();
                    explicitStage2.Mode = TranslationBackendMode.DeepLApi;
                }
                else if (settings.DwellRefineMode == DwellRefineEngineMode.OllamaLocal && stage2.Mode != TranslationBackendMode.OllamaLocal)
                {
                    explicitStage2 = settings.ToBackendConfig();
                    explicitStage2.Mode = TranslationBackendMode.OllamaLocal;
                }
                if (explicitStage2 != null)
                {
                    s2Label = explicitStage2.CompactModelLabel + " (키/연결 필요 → " + stage2.CompactModelLabel + ")";
                    s2TipDetail = explicitStage2.ModelDisplayLabel + " (미설정으로 " + stage2.ModelDisplayLabel + " 백업 동작)";
                }

                translateText = "1단계 " + s1Label + " → 2단계 " + s2Label;
                translateTip = "1단계(즉시 표시): " + stage1.ModelDisplayLabel + "\n2단계(정지 정밀): " + s2TipDetail;
                return;
            }

            if (backendCfg.Mode != TranslationBackendMode.OfflineBergamot &&
                backendCfg.Mode != TranslationBackendMode.ArgosLocal &&
                TranslationBackends.IsConfigured(backendCfg))
            {
                translateText = backendCfg.ModelDisplayLabel;
                translateTip = "단일 단계 번역 모델: " + backendCfg.ModelDisplayLabel;
            }
            else if (!offlineAvailable || offlineUnavailable)
            {
                translateText = "사전 번역 (오프라인 엔진 대기)";
                translateTip = "오프라인 번역 엔진이 준비되지 않아 내장 사전 번역으로 동작 중입니다.";
            }
            else
            {
                // 고른 외부 AI 에 키가 없으면 '준비됨'이라고 하지 않는다. PC 안 번역이 대신한다 (v6.1.0)
                bool local = backendCfg.Mode == TranslationBackendMode.OfflineBergamot || backendCfg.Mode == TranslationBackendMode.ArgosLocal;
                translateText = local
                    ? backendCfg.ModelDisplayLabel + (offlineReady ? " · 준비됨" : " · 준비 중")
                    : backendCfg.CompactModelLabel + " (키/연결 필요 → PC 안 번역)";
                translateTip = local
                    ? "단일 단계 오프라인 번역 모델: " + backendCfg.ModelDisplayLabel
                    : backendCfg.ModelDisplayLabel + " (미설정으로 PC 안 번역이 대신 동작)";
            }
        }

        internal static void BuildPrecisionEffectSummary(Settings settings, out string summaryText, out string tooltipText)
        {
            if (settings == null)
            {
                summaryText = "";
                tooltipText = "";
                return;
            }

            string displayShort;
            string displayFull;
            switch (settings.DisplayMode)
            {
                case TranslationDisplayMode.OverviewCardThenRefine:
                    displayShort = "개략 요약";
                    displayFull = "개략 요약 카드";
                    break;
                case TranslationDisplayMode.ProgressiveStreaming:
                    displayShort = "실시간 점진";
                    displayFull = "실시간 점진 표시";
                    break;
                default:
                    // v5.3.44 초고속 1단계가 도는 설정이면 그렇게 적는다
                    displayShort = settings.UltraFastActive ? "초고속 개략" : "빠른 전체";
                    displayFull = settings.UltraFastActive
                        ? (settings.Stage2Enabled ? "초고속 개략 번역 (멈추면 다시 읽어 정밀 번역)" : "초고속 개략 번역")
                        : "빠른 전체 표시";
                    break;
            }

            bool refineActive = settings.DwellRefineMode != DwellRefineEngineMode.Off ||
                settings.DisplayMode == TranslationDisplayMode.OverviewCardThenRefine;
            string delaySec = (Math.Max(400, settings.DwellRefineDelayMs) / 1000.0).ToString("0.0");

            // v5.3.46 2단계만: 1단계를 건너뛰고 처음부터 정밀하게 번역
            bool stage2Only = settings.Stage2Only;
            string modePart = stage2Only
                ? "처음부터 정밀"
                : refineActive
                    ? string.Format("{0}({1}초)", displayShort, delaySec)
                    : string.Format("정밀 꺼짐({0})", displayShort);

            var fxList = new List<string>(3);
            if (settings.ShowStatusWidget) fxList.Add("상태위젯");
            if (settings.SmoothOverlayFade) fxList.Add("페이드인");
            if (settings.IgnoreMicroChangesWhenSettled) fxList.Add("깜빡임방지");
            string fxPart = fxList.Count > 0 ? string.Join(" · ", fxList.ToArray()) : "연출 꺼짐";

            summaryText = modePart + " · " + fxPart;
            string tipLine1 = stage2Only
                ? "정밀 표시: 새 화면을 처음부터 정밀하게 읽고 번역 (1단계 건너뜀)"
                : refineActive
                    ? string.Format("정밀 표시: {0} → 정지 {1}초 후 정밀 · 화면 최적화", displayFull, delaySec)
                    : string.Format("정밀 표시: {0} (2단계 정밀 교체 꺼짐)", displayFull);
            string tipLine2 = string.Format("화면 연출: 상태 위젯 {0} · 페이드 인 {1} · 깜빡임 방지 {2}",
                settings.ShowStatusWidget ? "켜짐" : "꺼짐",
                settings.SmoothOverlayFade ? "켜짐" : "꺼짐",
                settings.IgnoreMicroChangesWhenSettled ? "켜짐" : "꺼짐");
            tooltipText = tipLine1 + "\n" + tipLine2;
        }

        // v5.3.45 시작 화면·설정 창 요약을 단계별로 묶는다: 1단계(읽기 → 번역), 2단계(다시 읽기 → 번역)
        //  captureText·translateText 는 BuildStatusModelSummary 가 만든 글
        internal static void BuildStageRows(Settings settings, string captureText, string translateText,
            out string stage1Text, out string stage2Text, out string stage2Tip)
        {
            string s1Tr = translateText ?? "";
            string s2Tr = null;
            const string mark = " → 2단계 ";
            int at = s1Tr.IndexOf(mark, StringComparison.Ordinal);
            if (at > 4 && s1Tr.StartsWith("1단계 ", StringComparison.Ordinal))
            {
                s2Tr = s1Tr.Substring(at + mark.Length);
                s1Tr = s1Tr.Substring(4, at - 4);
            }
            stage1Text = "읽기 " + (captureText ?? "") + "  →  번역 " + s1Tr;
            // v5.3.46 2단계만: 1단계를 건너뛰고 새 화면을 처음부터 정밀하게 읽고 번역한다
            bool stage2Only = settings != null && settings.Stage2Only;
            if (stage2Only) stage1Text = "꺼짐 (처음부터 정밀 번역)";
            if (settings == null || !settings.Stage2Active)
            {
                stage2Text = "꺼짐 (1단계만 사용)";
                stage2Tip = "2단계 정밀 번역이 꺼져 있음 (설정 창 '2단계 · 정밀' 탭에서 켤 수 있음)";
                return;
            }
            OcrEngineMode ocr2 = settings.EffectiveStage2OcrMode;
            string ocr2Name = ocr2 == OcrEngineMode.PaddleXLocal ? "PP-OCRv4" : "Tesseract 5";
            // 2단계가 화면을 통째로 다시 읽는 경우: 1단계가 개략 읽기였거나, 2단계 엔진을 따로 골랐을 때
            bool rereads = settings.UltraFastActive || ocr2 != settings.OcrMode;
            string readPart = rereads
                ? "다시 읽기 " + ocr2Name + (settings.PreciseRead ? " (두 엔진 대조)" : "")
                : "읽기 1단계 결과 사용";
            string delaySec = (Math.Max(400, settings.DwellRefineDelayMs) / 1000.0).ToString("0.0");
            if (stage2Only)
            {
                stage2Text = "읽기 " + ocr2Name + (settings.PreciseRead ? " (두 엔진 대조)" : "") + "  →  번역 " + (s2Tr ?? s1Tr);
                stage2Tip = string.Format("새 화면을 기다리지 않고 처음부터 정밀하게 읽고 번역\n글자 읽기: {0}\n번역: {1}",
                    ocr2Name + (settings.PreciseRead ? " (정밀 읽기: 두 엔진 대조)" : ""), s2Tr ?? s1Tr);
                return;
            }
            stage2Text = readPart + "  →  번역 " + (s2Tr ?? s1Tr);
            stage2Tip = string.Format("화면이 {0}초 멈추면 시작\n글자 읽기: {1}\n번역: {2}", delaySec,
                rereads ? ocr2Name + " 로 화면을 통째로 다시 읽음" + (settings.PreciseRead ? " (정밀 읽기: 두 엔진 대조)" : "")
                        : "1단계가 읽은 글을 그대로 씀 (화면이 바뀐 곳만 다시 읽음)",
                s2Tr ?? s1Tr);
        }

        private void UpdateStatus()
        {
            string status = !translationEnabled
                ? "자동 번역 꺼짐"
                : (!pinnedRegion.IsEmpty ? (codeExplainActive ? "영역 번역 · 코드 설명 중" : "영역 번역 중") : "자동 번역 켜짐");
            tray.Text = "루미 · " + status;

            string captureText, translateText, captureTip, translateTip;
            BuildStatusModelSummary(
                settings,
                translator.EngineDirectory,
                translator.OfflineAvailable,
                translator.OfflineReady,
                offlineUnavailable,
                translator.PaddleOcrReady,
                translator.ActiveOcrEngineName,
                translator.ActiveOcrGpuName,
                translator.IsRemoteBackedOff,
                out captureText,
                out translateText,
                out captureTip,
                out translateTip);

            string precisionText, precisionTip;
            BuildPrecisionEffectSummary(settings, out precisionText, out precisionTip);

            var rightParts = new List<string>(3);
            if (!string.IsNullOrEmpty(lastStageLabel)) rightParts.Add(lastStageLabel);
            if (lastTranslationCount.HasValue) rightParts.Add("표시 " + lastTranslationCount.Value + "개");
            if (translator.CacheCount > 0) rightParts.Add("캐시 " + translator.CacheCount + "건");
            string stageSummary = string.Join(" · ", rightParts.ToArray());

            // v5.3.45 요약을 단계별 두 줄로 묶는다. 고른 엔진의 별점과 실측 숫자는 말풍선에 붙인다.
            string stage1Text, stage2Text, stage2Tip;
            BuildStageRows(settings, captureText, translateText, out stage1Text, out stage2Text, out stage2Tip);
            AppendScoreTip(EngineScores.ForOcr(settings.OcrMode), ref captureTip);
            if (settings.UseOfflineEngine)
            {
                BackendConfig s1 = settings.ToStage1BackendConfig(System.IO.Path.Combine(appDirectory, "engine"));
                if (s1 != null) AppendScoreTip(EngineScores.ForBackend(s1.Mode, s1.BergamotHighQuality), ref translateTip);
            }
            string stage1Tip = "글자 읽기: " + captureTip + "\n번역: " + translateTip;
            if (settings.Stage2Only) stage1Tip = "1단계가 꺼져 있음 (새 화면을 처음부터 정밀하게 번역)";

            start.UpdateStatus(settings, translationEnabled, pinnedRegion, codeExplainActive,
                stage1Text, shortcutsAvailable, stageSummary, stage2Text, stage1Tip, stage2Tip,
                precisionText, precisionTip);
        }

        // v5.3.37 흐린·작은 줄 다시 읽기 설정을 글자 읽기 쪽에 알린다.
        // ① PP-OCR 로 한 번 더 를 켰고 지금 글자 읽기가 Tesseract 면, PP-OCR 프로그램을 뒤에서 미리 켜 둔다(약 0.7초·메모리 약 105MB).
        private void ApplyRereadOptions(bool warm)
        {
            WeakLineReader.Enabled = settings.RereadWeakLines;
            WeakLineReader.UsePaddle = settings.RereadWeakLines && settings.RereadWithPaddle;
            WeakLineReader.FillBudget = settings.RereadFillBudget; // v5.3.39 기본 끔
            OcrJitter.Enabled = settings.OcrJitterGuard;           // v5.3.43 흔들린 글자 재번역 막기
            // v5.3.40 정밀 읽기: 켜면 PP-OCR 프로그램·고정밀 모델·도우미 엔진을 뒤에서 미리 준비한다(준비 전 화면은 예전 방식으로 읽음)
            if (translator != null)
            {
                translator.SetBestOcrStage2(settings.BestOcrStage2);
                translator.SetPreciseRead(settings.PreciseRead, settings.OcrMode == OcrEngineMode.PaddleXLocal);
                // v5.3.45 2단계 글자 읽기 엔진이 1단계와 다르면 그 엔진용 정밀 읽기 준비도 해 둔다
                if (settings.PreciseRead && settings.Stage2Active && settings.EffectiveStage2OcrMode != settings.OcrMode)
                    translator.WarmPrecise(settings.EffectiveStage2OcrMode == OcrEngineMode.PaddleXLocal);
            }
            if (warm && WeakLineReader.UsePaddle && settings.OcrMode == OcrEngineMode.TesseractBuiltIn && translator != null &&
                PaddleOcrWorker.FindRustWorkerExecutable(translator.EngineDirectory) != null)
                Task.Run(() => translator.WarmupPaddleOcr());
            // v5.3.39 글자 읽기가 Tesseract 이고 다시 읽기가 켜져 있으면, 나눠 읽을 도우미 엔진을 뒤에서 미리 만들어 둔다
            // (PP-OCR 로 읽을 때는 만들지 않는다. Tesseract 로 넘어가 다시 읽기가 처음 돌 때 그때 뒤에서 만든다)
            bool tessSomewhere = settings.OcrMode == OcrEngineMode.TesseractBuiltIn ||
                (settings.Stage2Active && settings.EffectiveStage2OcrMode == OcrEngineMode.TesseractBuiltIn);
            if (warm && settings.RereadWeakLines && tessSomewhere && translator != null)
                translator.WarmRereadHelpers(false);
            // v5.3.44 초고속 1단계가 켜져 있고 글자 읽기가 Tesseract 면, 띠로 나눠 읽을 엔진을 뒤에서 미리 만들어 둔다
            if (warm && settings.UltraFastActive && settings.OcrMode == OcrEngineMode.TesseractBuiltIn && translator != null)
                translator.WarmDraftEngines();
        }

        // v5.3.45 말풍선에만 별점과 실측 숫자를 붙인다
        private static void AppendScoreTip(EngineScore score, ref string tip)
        {
            if (score == null) return;
            string line = score.Measured
                ? "속도" + EngineScores.Stars(score.Speed) + " 정확" + EngineScores.Stars(score.Accuracy)
                : "";
            if (!string.IsNullOrEmpty(score.Detail)) line += (line.Length > 0 ? " · " : "") + score.Detail;
            if (line.Length > 0) tip = (string.IsNullOrEmpty(tip) ? "" : tip + "\n") + line;
        }

        private static void AppendScore(EngineScore score, ref string text, ref string tip)
        {
            if (score == null) return;
            if (score.Measured)
                text = (text ?? "") + "   속도" + EngineScores.Stars(score.Speed) + " 정확" + EngineScores.Stars(score.Accuracy);
            if (!string.IsNullOrEmpty(score.Detail))
                tip = (string.IsNullOrEmpty(tip) ? "" : tip + "\n") + score.Detail;
        }

        private void AdjustAdaptiveInterval(bool hadChanges)
        {
            if (hadChanges || Native.IdleMilliseconds() < 1200)
            {
                idleNoChangeTicks = 0;
                if (timer.Interval != settings.Interval) timer.Interval = settings.Interval;
                return;
            }
            idleNoChangeTicks++;
            if (idleNoChangeTicks >= 8)
            {
                int targetInterval = Math.Min(280, Math.Max(settings.Interval + 70, 220));
                if (idleNoChangeTicks >= 20) targetInterval = Math.Min(360, Math.Max(settings.Interval * 2, 300));
                if (timer.Interval != targetInterval) timer.Interval = targetInterval;
            }
        }

        private async void OnTick(object sender, EventArgs args)
        {
            // v6.0.4 메뉴를 연 창이 메뉴를 닫지 못하고 사라졌다(강제 종료 등). 끝났다는 알림이 오지 않으므로 직접 푼다
            if (menuOpen && tracker.MenuWindow != IntPtr.Zero && !Native.IsWindow(tracker.MenuWindow)) OnMenuClosed();
            if (closing || selectingRegion || !translationEnabled || menuOpen || peekActive || overlay.IsRegionEditing) return;

            bool regionMode = !pinnedRegion.IsEmpty;
            Rectangle bounds;
            IntPtr uiaTarget = IntPtr.Zero;
            IntPtr captureFallbackWindow = IntPtr.Zero;
            bool preferWindowCapture = false;
            string activeProcessName = "";

            if (regionMode)
            {
                bounds = pinnedRegion;
                if (bounds.Width < 16 || bounds.Height < 16) { ClearPinnedRegion(); ResetFrame(); return; }
                // Always keep the green region box visible on top while region capture mode is active.
                if (!overlay.ShowingRegionBorder)
                    overlay.EnsureRegionBorderVisible(bounds, settings.OverlayOpacity);
                Point center = new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
                IntPtr under = Native.RootWindowAt(center);
                bool ownDemo = demo != null && demo.IsHandleCreated && under == demo.Handle;
                if (under != IntPtr.Zero && under != overlay.Handle &&
                    (Native.WindowProcessId(under) != processId || ownDemo))
                {
                    if (!ownDemo) activeProcessName = Native.WindowProcessName(under);
                    if (settings.UseUiAutomation) uiaTarget = under;
                    captureFallbackWindow = under;
                    tracker.SetTrackedWindow(under);
                }
                // 영역 안(가운데·네 귀퉁이·네 변)에 번역 제외 앱 창이 하나라도 보이면 읽지 않는다
                if (RegionHasExcludedWindow(bounds))
                {
                    DropRegionSnapshot(); // v6.0.4 영역을 잡을 때 찍은 그림에 제외 앱이 들어 있을 수 있다 → 나중에도 읽지 않는다
                    if (overlay.HasContent) ResetFrame();
                    return;
                }
            }
            else
            {
                IntPtr foreground = Native.GetForegroundWindow();
                if (IsOwnOverlayWindow(foreground)) foreground = target;
                if (foreground != target)
                {
                    target = foreground;
                    tracker.SetTrackedWindow(target);
                    idleNoChangeTicks = 0;
                    timer.Interval = settings.Interval;
                    ResetFrame();
                }

                if (target == IntPtr.Zero || target == Native.GetShellWindow()) return;

                bool isOwnDemo = demo != null && demo.IsHandleCreated && target == demo.Handle;
                if (Native.WindowProcessId(target) == processId && !isOwnDemo) return;

                if (!isOwnDemo)
                {
                    activeProcessName = Native.WindowProcessName(target);
                    if (!string.IsNullOrEmpty(activeProcessName))
                    {
                        lastExternalProcess = activeProcessName;
                        lastExternalWindow = target;
                    }
                    if (settings.IsWindowExcluded(target, activeProcessName))
                    {
                        if (overlay.HasContent) ResetFrame();
                        return;
                    }
                }

                bounds = Native.VisibleBounds(target);
                if (bounds.Width < 24 || bounds.Height < 24) { ResetFrame(); return; }
                if (!lastBounds.IsEmpty && !BoundsNearlyEqual(bounds, lastBounds, 2)) ResetFrame();
                uiaTarget = target;
                captureFallbackWindow = target;
                preferWindowCapture = !isOwnDemo && Native.HasOccludingWindow(target, bounds, overlay.Handle);
            }

            if (busy || refining)
            {
                // While waiting for a slow sentence translation engine, probe if screen pixels changed (<3ms)
                // and immediately cancel the stale engine wait so the new screen text is captured right away.
                if (busy && translator.IsWaitingOnEngine && !probingWhileBusy && (overlay.ExcludedFromCapture || !overlay.Visible))
                {
                    probingWhileBusy = true;
                    Rectangle probeBounds = bounds;
                    IntPtr probeWin = regionMode ? IntPtr.Zero : target;
                    bool probePreferWin = preferWindowCapture;
                    Task ignoredTask = Task.Run(delegate
                    {
                        try
                        {
                            if (translator.HasScreenChangedWhileWaiting(probeBounds, probeWin, probePreferWin) &&
                                !closing && start.IsHandleCreated)
                            {
                                start.BeginInvoke(new Action(delegate
                                {
                                    if (busy && translator.IsWaitingOnEngine)
                                    {
                                        scrollRescanRequested = true;
                                        CancelInFlightScan();
                                    }
                                }));
                            }
                        }
                        catch { }
                        finally { probingWhileBusy = false; }
                    });
                }
                // v5.3.41 읽는 중·정밀 번역 중에도 화면이 통째로 바뀌었는지 0.25초마다 본다(약 10~20ms).
                //  바뀌었으면 하던 일을 멈추고 옛 번역을 서서히 지운 뒤 새로 읽는다. 계속 바뀌는 화면에서는 두 번까지만 멈춘다.
                int nowTick = Environment.TickCount;
                if (!regionMode && !probingPageSwitch && overlay.ExcludedFromCapture && pageSwitchCancels < 2 &&
                    unchecked(nowTick - workStartTick) >= 300 && unchecked(nowTick - lastPageProbeTick) >= 250)
                {
                    probingPageSwitch = true;
                    lastPageProbeTick = nowTick;
                    int probeGen = generation;
                    Rectangle pageBounds = bounds;
                    IntPtr pageWin = target;
                    bool pagePrefer = preferWindowCapture;
                    Task ignoredPage = Task.Run(delegate
                    {
                        try
                        {
                            if (translator.ProbePageSwitch(pageBounds, pageWin, pagePrefer, probeGen) && !closing && start.IsHandleCreated)
                            {
                                start.BeginInvoke(new Action(delegate
                                {
                                    if (closing || generation != probeGen || !(busy || refining)) return;
                                    pageSwitchCancels++;
                                    ResetFrame();               // 하던 읽기·정밀 번역을 멈추고 옛 번역을 서서히 지움
                                    scrollRescanRequested = true; // 하던 일이 끝나는 대로 새로 읽음
                                }));
                            }
                        }
                        catch { }
                        finally { probingPageSwitch = false; }
                    });
                }
                return;
            }

            // v5.3.46 '2단계만': 새 화면은 1단계를 건너뛰고 바로 정밀 번역(2단계)을 돌린다.
            //  정밀 번역을 한 번 마친 화면(같은 generation)의 스크롤·일부 변화는 아래 보통 읽기가 정밀 번역 엔진으로 처리한다.
            if (settings.Stage2Only && stage2OnlyDoneGeneration != generation)
            {
                DropRegionSnapshot();
                lastBounds = bounds;
                bool resting = stage2OnlyBackoff && unchecked(Environment.TickCount - stage2OnlyBackoffStart) < 400;
                if (!dwellRefineTimer.Enabled && !resting)
                {
                    stage2OnlyBackoff = false;
                    stage2CompletedForFrame = false;
                    stageClock.Reset(); // 1차가 없으므로 2차 시간만 잰다
                    HintRefineEngine();
                    dwellRefineTimer.Interval = 1;
                    dwellRefineTimer.Start();
                }
                return;
            }

            busy = true;
            workStartTick = Environment.TickCount;
            int scanStart = workStartTick;
            int scanGeneration = generation;
            CancelInFlightScan();
            var cts = new CancellationTokenSource();
            scanCancel = cts;
            CancellationToken cancel = cts.Token;

            Bitmap readySnapshot = null;
            if (regionMode && initialRegionSnapshot != null)
            {
                readySnapshot = initialRegionSnapshot;
                initialRegionSnapshot = null;
            }

            try
            {
                Point cursor = Native.CursorPosition();
                Point focusLocal = bounds.Contains(cursor)
                    ? new Point(cursor.X - bounds.Left, cursor.Y - bounds.Top)
                    : new Point(bounds.Width / 2, bounds.Height / 2);

                TranslationDisplayMode activeDisplayMode = regionMode && settings.DisplayMode == TranslationDisplayMode.OverviewCardThenRefine
                    ? TranslationDisplayMode.SinglePassFast
                    : settings.DisplayMode;
                BackendConfig stage1Backend = settings.ToStage1BackendConfig(translator.EngineDirectory);
                BackendConfig refineBackend = settings.ToDwellRefineBackendConfig(translator.EngineDirectory);
                // v5.3.46 '2단계만': 정밀 번역을 마친 화면에서 바뀐 곳도 정밀 번역 엔진·2단계 글자 읽기 엔진으로 처리한다
                bool stage2OnlyPass = settings.Stage2Only;
                if (stage2OnlyPass)
                {
                    activeDisplayMode = TranslationDisplayMode.SinglePassFast;
                    BackendConfig picked = PickRefineBackendNow();
                    if (picked != null) stage1Backend = picked;
                }

                var options = new TranslationOptions
                {
                    UseOfflineEngine = settings.UseOfflineEngine,
                    UseUiAutomation = settings.UseUiAutomation,
                    SkipCodeAndKorean = settings.SkipCodeAndKorean,
                    IsRegionCapture = regionMode,
                    MatchOriginalStyle = settings.MatchOriginalStyle,
                    StyleMode = settings.StyleMode,
                    OcrMode = stage2OnlyPass ? settings.EffectiveStage2OcrMode : settings.OcrMode,
                    DisplayMode = activeDisplayMode,
                    IgnoreMicroChanges = settings.IgnoreMicroChangesWhenSettled &&
                        (stage2CompletedForFrame || activeDisplayMode != TranslationDisplayMode.ProgressiveStreaming),
                    KeepRefinedLook = stage2CompletedForFrame,
                    // 글쇠는 맨 앞 창에 들어간다. 다른 창에 글을 치는 동안 이 화면에 생긴 글은 입력한 글이 아니다
                    LastTypedTick = Native.BelongTogether(Native.GetForegroundWindow(), captureFallbackWindow) ? hotkeys.LastTypedTick : 0,
                    IsStage2Refine = false,
                    UltraFastDraft = settings.UltraFastActive, // v5.3.44 초고속 1단계(개략 읽기)
                    PreferredRefineCacheBackend = refineBackend,
                    PreferredRefineCacheNamespace = lastStage2CacheNs,
                    PreferredRefineProviderLabel = lastStage2Provider,
                    ProcessName = activeProcessName,
                    Backend = stage1Backend,
                    TargetWindow = uiaTarget,
                    ShellWindow = captureFallbackWindow,
                    SkipFileNames = settings.SkipFileNames,
                    WindowBounds = bounds,
                    FocusPoint = focusLocal
                };

                bool needTempHide = readySnapshot == null && !overlay.ExcludedFromCapture && overlay.Visible;

                // 진행 단계 표시: 새 화면(아직 한글이 없을 때)에서만 띄운다 (스크롤 중 깜빡임 방지)
                // v6.0.3 영역 번역에서도 처음 읽을 때는 1차 시간을 보여 준다. 글이 없는 영역에서 계속 깜빡이지 않게 화면마다 한 번만
                bool freshScan = !overlay.HasContent || (regionMode && (!overlay.Visible ||
                    (!overlay.HasTranslations && stage1DoneGeneration != generation)));
                if (freshScan)
                {
                    // 새 화면을 찍기 시작한 때 (0.15초마다 도는 확인에서는 바꾸지 않음)
                    if (stage2OnlyPass) stage2StartTick = scanStart;
                    stage1StartTick = scanStart;
                    stage1Open = true;
                    pillBounds = bounds;
                    ShowStep(false, "화면 찍는 중");
                }

                bool finalPresented = false;
                IProgress<TranslationFrame> progress = new Progress<TranslationFrame>(preview =>
                {
                    if (finalPresented) return;
                    if (preview.StaleClear)
                    {
                        FadeOutStale(preview, bounds, scanGeneration); // v5.3.41
                        // 같은 창에서 화면이 통째로 바뀌면 새 번역이 뜰 때까지 걸리는 시간을 처음부터 다시 잰다
                        if (!closing && generation == scanGeneration)
                        {
                            stageClock.Reset();
                            // v6.0.4 새 화면이므로 정밀 번역도 다시 받는다('초고속'을 끈 설정에서는 1단계 번역만 남았다)
                            if (!stage2OnlyPass) CancelDwellRefine(true);
                            if (stage2OnlyPass) stage2StartTick = scanStart;
                            stage1StartTick = scanStart;
                            stage1Open = true;
                            pillBounds = bounds;
                            ShowStep(false, "화면 읽는 중");
                            TimingLog("시간 다시 재기(같은 창에서 화면이 통째로 바뀜)");
                        }
                        return;
                    }
                    Present(preview, bounds, scanGeneration, regionMode);
                    TimingLog("1단계 미리보기 " + (preview.Patches == null ? 0 : preview.Patches.Count) + "개 · 시작 뒤 " + unchecked(Environment.TickCount - workStartTick) + "ms");
                });
                lastBounds = bounds;

                Bitmap captured;
                if (readySnapshot != null)
                {
                    captured = readySnapshot;
                    readySnapshot = null;
                }
                else if (needTempHide)
                {
                    overlay.Hide();
                    try
                    {
                        Bitmap buf = translator.CheckoutCaptureBuffer(bounds.Size);
                        captured = Capture.Read(bounds, buf, captureFallbackWindow, preferWindowCapture);
                    }
                    finally
                    {
                        if (!peekActive && !menuOpen && overlay.HasContent) overlay.Show();
                    }
                }
                else
                {
                    captured = await Task.Run(() =>
                    {
                        Bitmap buf = translator.CheckoutCaptureBuffer(bounds.Size);
                        return Capture.Read(bounds, buf, captureFallbackWindow, preferWindowCapture);
                    }, cancel);
                }

                if (cancel.IsCancellationRequested || closing || generation != scanGeneration)
                {
                    if (captured != null) captured.Dispose();
                    return;
                }

                int captureDoneMs = unchecked(Environment.TickCount - workStartTick);
                TranslationFrame translated = await Task.Run(() =>
                    translator.Translate(captured, options, scanGeneration, progress.Report, cancel));
                if (translated != null)
                    TimingLog((translated.IsDraft ? "1단계 개략 끝 " : "1단계 끝 ") + (translated.Patches == null ? 0 : translated.Patches.Count) + "개 · 시작 뒤 " +
                        unchecked(Environment.TickCount - workStartTick) + "ms (찍기 " + captureDoneMs + "ms, 확인 주기 " + timer.Interval + "ms) | " + translated.TimingSummary);

                // v5.3.41 오래 걸린 읽기(0.35초 넘음)는, 그사이 화면이 통째로 바뀌었으면 옛 화면 번역을 띄우지 않고 버린다.
                //  동영상처럼 계속 바뀌는 화면에서 끝없이 버리지 않게 두 번까지만 버린다.
                if (translated != null && !cancel.IsCancellationRequested && !regionMode && overlay.ExcludedFromCapture &&
                    stalePresentSkips < 2 && unchecked(Environment.TickCount - workStartTick) >= 350)
                {
                    IntPtr probeWin = captureFallbackWindow;
                    bool probePrefer = preferWindowCapture;
                    Rectangle probeBounds = bounds;
                    bool switched = await Task.Run(() => translator.ProbePageSwitch(probeBounds, probeWin, probePrefer, scanGeneration));
                    if (switched && !closing && generation == scanGeneration)
                    {
                        stalePresentSkips++;
                        finalPresented = true;
                        ResetFrame();
                        scrollRescanRequested = true; // 끝에서 바로 새로 읽는다
                        return;
                    }
                }
                if (translated != null) { stalePresentSkips = 0; pageSwitchCancels = 0; }

                finalPresented = true;
                if (translated != null && !cancel.IsCancellationRequested)
                {
                    if (!translated.MorePending) stage1DoneGeneration = scanGeneration;
                    bool newRound = stage2CompletedForFrame; // 2차까지 마친 뒤 새로 바뀐 곳
                    bool refineStale = false;
                    if (!string.IsNullOrEmpty(translated.OverviewSummary))
                    {
                        overlay.ClearAndHide();
                        string delaySec = (Math.Max(400, settings.DwellRefineDelayMs) / 1000.0).ToString("0.0");
                        overviewOverlay.Present(bounds,
                            "화면 개략 요약 (" + (translated.ProviderLabel ?? stage1Backend.ProviderTag) + ")",
                            translated.OverviewSummary,
                            "스크롤·클릭 멈춤 후 " + delaySec + "초 뒤 자동으로 전체 정밀 번역으로 전환",
                            settings.OverlayOpacity);
                        lastStageLabel = "1단계 개략 요약";
                        FinishStage1(translated, bounds, scanStart, true, newRound);
                        HideWorkingPill();
                        UpdateStatus();
                    }
                    else
                    {
                        overviewOverlay.ClearAndHide();
                        // v5.3.44 방금 화면이 개략 읽기 결과면, 이미 정밀 번역을 마친 창이어도 2단계를 다시 건다
                        bool draftShown = translator.DraftPending;
                        // v6.0.4 보이던 번역의 절반 넘게가 바뀌었으면 '초고속'을 끈 설정이나 영역 번역에서도 정밀 번역을 다시 받는다
                        refineStale = !stage2OnlyPass && translator.RefineStale;
                        if (draftShown || refineStale) stage2CompletedForFrame = false;
                        // v6.0.4 한두 줄만 고친 것이면 단계 표시와 '완료' 알림을 새로 하지 않는다
                        bool smallUpdate = translated.SmallUpdate && !freshScan;
                        if (!smallUpdate)
                            lastStageLabel = (settings.DwellRefineMode != DwellRefineEngineMode.Off && !stage2CompletedForFrame)
                                ? (draftShown ? "1단계 개략 표시" : "1단계 빠른 표시")
                                : "";
                        // v5.3.46 '2단계만': 바뀐 곳도 정밀 번역 엔진으로 번역했다
                        if (stage2OnlyPass && translated.Patches != null && translated.Patches.Count > 0)
                            lastStageLabel = "정밀 완료(" + (!string.IsNullOrEmpty(lastStage2Provider)
                                ? lastStage2Provider : (translated.ProviderLabel ?? stage1Backend.ProviderTag)) + ")";
                        if (Present(translated, bounds, scanGeneration, regionMode) && !smallUpdate)
                        {
                            bool stage2Pending = !stage2CompletedForFrame && (settings.DwellRefineMode != DwellRefineEngineMode.Off ||
                                activeDisplayMode == TranslationDisplayMode.OverviewCardThenRefine);
                            FinishStage1(translated, bounds, scanStart, stage2Pending, newRound);
                        }
                        if (translated.Patches == null || translated.Patches.Count == 0) HideWorkingPill();
                    }

                    AdjustAdaptiveInterval(true);
                    if (regionMode && codeExplainActive && !closing && generation == scanGeneration)
                    {
                        codeExplainDebounceTimer.Stop();
                        codeExplainDebounceTimer.Start();
                    }
                    if (!closing && generation == scanGeneration && translated.MorePending)
                    {
                        ScheduleImmediateTick();
                    }
                    else if (!closing && generation == scanGeneration && !stage2CompletedForFrame &&
                        (settings.DwellRefineMode != DwellRefineEngineMode.Off || activeDisplayMode == TranslationDisplayMode.OverviewCardThenRefine))
                    {
                        // Arm Stage 2 dwell timer only if not already counting down for this generation.
                        stage2Owed = true;
                        stage2Failures = 0;
                        if (!dwellRefineTimer.Enabled || refineStale) ArmDwellRefine(); // 계속 바뀌는 화면이면 멈출 때까지 미룬다
                    }
                }
                else
                {
                    stage1Open = false;
                    HideWorkingPill();
                    if (!cancel.IsCancellationRequested)
                    {
                        stage1DoneGeneration = scanGeneration;
                        AdjustAdaptiveInterval(false);
                        RearmRefineIfOwed();
                    }
                }
            }
            catch (OperationCanceledException)
            {
                if (readySnapshot != null) readySnapshot.Dispose();
            }
            catch (Exception error)
            {
                if (readySnapshot != null) readySnapshot.Dispose();
                // 예상 못 한 오류도 앱 전체를 끄지 않는다 (async void 에서 다시 던지면 루미가 통째로 꺼짐).
                // 흔한 캡처·OCR 오류가 아니면 원인을 찾을 수 있게 기록만 남긴다.
                if (!(error is ExternalException) && !(error is InvalidOperationException) &&
                    !(error is Tesseract.TesseractException))
                    WriteErrorLog("OnTick", error);
                Debug.WriteLine(error);
                if (!closing && generation == scanGeneration) ResetFrame();
            }
            finally
            {
                busy = false;
                if (scrollRescanRequested && !closing && translationEnabled && !selectingRegion &&
                    !menuOpen && !peekActive && !overlay.IsRegionEditing)
                {
                    scrollRescanRequested = false;
                    ScheduleImmediateTick();
                }
            }
        }

        // Stage 2: fires after the user views a settled screen for DwellRefineDelayMs.
        // Freshly re-captures the underlying window (without hiding Stage 1 overlay thanks to WDA_EXCLUDEFROMCAPTURE)
        // and swaps in the full high-accuracy translation in a single zero-flicker update.
        // v5.3.38 정밀 번역에 쓸 엔진이 PC 안 Bergamot 면, 정밀 번역을 기다리는 동안(기본 1초) 그 번역기를 뒤에서 데워 둔다.
        // 화면을 그리는 스레드를 붙잡지 않도록 뒤에서 확인한다. 외부 AI 를 쓰는 설정이면 아무 일도 하지 않는다.
        private void HintRefineEngine()
        {
            if (closing || !settings.UseOfflineEngine || !translator.OfflineAvailable) return;
            Settings snapshot = settings;
            string engineDirectory = translator.EngineDirectory;
            Task.Run(delegate
            {
                try
                {
                    List<BackendConfig> candidates = snapshot.GetDwellRefineCandidates(engineDirectory);
                    for (int i = 0; i < candidates.Count; i++)
                    {
                        BackendConfig cand = candidates[i];
                        bool isLocal = cand.Mode == TranslationBackendMode.OfflineBergamot || cand.Mode == TranslationBackendMode.ArgosLocal;
                        if (!isLocal && !(TranslationBackends.IsConfigured(cand) && !translator.IsRemoteBackedOff(cand.Mode))) continue;
                        if (cand.Mode == TranslationBackendMode.OfflineBergamot) translator.HintOfflineBeam(cand.BergamotHighQuality);
                        return;
                    }
                }
                catch { }
            });
        }

        // v5.3.46 '2단계만'에서 바뀐 곳을 번역할 엔진: 정밀 번역 후보 가운데 지금 쓸 수 있는 첫 엔진(OnDwellRefineTick 과 같은 고르기)
        private BackendConfig PickRefineBackendNow()
        {
            List<BackendConfig> candidates = settings.GetDwellRefineCandidates(translator.EngineDirectory);
            if (candidates.Count == 0) return null;
            for (int ci = 0; ci < candidates.Count; ci++)
            {
                BackendConfig cand = candidates[ci];
                bool isLocal = cand.Mode == TranslationBackendMode.OfflineBergamot || cand.Mode == TranslationBackendMode.ArgosLocal;
                if (isLocal || (TranslationBackends.IsConfigured(cand) && !translator.IsRemoteBackedOff(cand.Mode)))
                    return cand;
            }
            return candidates[candidates.Count - 1];
        }

        // 멈춘 것이 아니라 오류로 끝난 2단계는 같은 화면에서 두 번까지만 다시 건다(끝없이 되풀이하지 않게)
        private void NoteStage2Failure()
        {
            if (++stage2Failures > 2) stage2Owed = false;
        }

        private async void OnDwellRefineTick(object sender, EventArgs args)
        {
            dwellRefineTimer.Stop();
            if (closing || selectingRegion || !translationEnabled || menuOpen || peekActive ||
                overlay.IsRegionEditing || refining || stage2CompletedForFrame)
                return;
            // Never silently drop Stage 2 if OnTick happens to be mid-poll: retry shortly once busy clears.
            if (busy)
            {
                dwellRefineTimer.Interval = 120;
                dwellRefineTimer.Start();
                return;
            }

            bool regionMode = !pinnedRegion.IsEmpty;
            Rectangle bounds;
            IntPtr uiaTarget = IntPtr.Zero;
            IntPtr captureFallbackWindow = IntPtr.Zero;
            bool preferWindowCapture = false;
            string activeProcessName = "";

            if (regionMode)
            {
                bounds = pinnedRegion;
                if (bounds.Width < 16 || bounds.Height < 16) return;
                Point center = new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
                IntPtr under = Native.RootWindowAt(center);
                bool ownDemo = demo != null && demo.IsHandleCreated && under == demo.Handle;
                if (under != IntPtr.Zero && under != overlay.Handle &&
                    (Native.WindowProcessId(under) != processId || ownDemo))
                {
                    if (!ownDemo) activeProcessName = Native.WindowProcessName(under);
                    if (settings.UseUiAutomation) uiaTarget = under;
                    captureFallbackWindow = under;
                }
                if (RegionHasExcludedWindow(bounds)) return; // 번역 제외 앱이 영역에 보이면 정밀 번역도 안 함
            }
            else
            {
                IntPtr fg = Native.GetForegroundWindow();
                if (IsOwnOverlayWindow(fg)) fg = target;
                if (fg == IntPtr.Zero || fg != target) return;
                bounds = Native.VisibleBounds(target);
                if (bounds.Width < 24 || bounds.Height < 24 || (!lastBounds.IsEmpty && !BoundsNearlyEqual(bounds, lastBounds, 2))) return;
                bool isOwnDemo = demo != null && demo.IsHandleCreated && target == demo.Handle;
                if (!isOwnDemo) activeProcessName = Native.WindowProcessName(target);
                if (!isOwnDemo && settings.IsWindowExcluded(target, activeProcessName)) return; // 번역 제외 앱
                uiaTarget = target;
                captureFallbackWindow = target;
                preferWindowCapture = !isOwnDemo && Native.HasOccludingWindow(target, bounds, overlay.Handle);
            }

            List<BackendConfig> refineCandidates = settings.GetDwellRefineCandidates(translator.EngineDirectory);
            if (refineCandidates.Count == 0)
            {
                if (settings.DisplayMode == TranslationDisplayMode.OverviewCardThenRefine)
                    refineCandidates.Add(settings.ToBackendConfig());
                else
                {
                    stage2Owed = false; // 정밀 번역에 쓸 엔진이 없다
                    return;
                }
            }
            BackendConfig refineBackend = refineCandidates[refineCandidates.Count - 1];
            for (int ci = 0; ci < refineCandidates.Count; ci++)
            {
                BackendConfig cand = refineCandidates[ci];
                bool isLocal = cand.Mode == TranslationBackendMode.OfflineBergamot || cand.Mode == TranslationBackendMode.ArgosLocal;
                if (isLocal || (TranslationBackends.IsConfigured(cand) && !translator.IsRemoteBackedOff(cand.Mode)))
                {
                    refineBackend = cand;
                    break;
                }
            }
            BackendConfig stage1FallbackCfg = settings.ToStage1BackendConfig(translator.EngineDirectory);

            refining = true;
            workStartTick = Environment.TickCount;
            TimingLog("2단계 시작");
            int scanGeneration = generation;
            CancelDwellRefine(false);
            var cts = new CancellationTokenSource();
            refineCancel = cts;
            CancellationToken cancel = cts.Token;
            if (overviewOverlay.Visible)
                overviewOverlay.UpdateFooter("화면 재캡처 및 전체 정밀 번역 진행 중... (" + refineBackend.DisplayName + ")");
            int refineStart = workStartTick;
            stage2StartTick = refineStart;
            pillBounds = bounds;
            ShowStep(true, "화면 찍는 중");

            try
            {
                Point cursor = Native.CursorPosition();
                Point focusLocal = bounds.Contains(cursor)
                    ? new Point(cursor.X - bounds.Left, cursor.Y - bounds.Top)
                    : new Point(bounds.Width / 2, bounds.Height / 2);

                var refineOpts = new TranslationOptions
                {
                    UseOfflineEngine = settings.UseOfflineEngine,
                    UseUiAutomation = settings.UseUiAutomation,
                    SkipCodeAndKorean = settings.SkipCodeAndKorean,
                    IsRegionCapture = regionMode,
                    MatchOriginalStyle = settings.MatchOriginalStyle,
                    StyleMode = settings.StyleMode,
                    OcrMode = settings.EffectiveStage2OcrMode, // v5.3.45 2단계 글자 읽기 엔진(기본 = 1단계와 같음)
                    DisplayMode = TranslationDisplayMode.SinglePassFast,
                    IgnoreMicroChanges = false,
                    IsStage2Refine = true,
                    Stage2Candidates = refineCandidates,
                    FallbackStage1CacheNs = stage1FallbackCfg != null ? stage1FallbackCfg.CacheNamespace : "",
                    ProcessName = activeProcessName,
                    Backend = refineBackend,
                    TargetWindow = uiaTarget,
                    ShellWindow = captureFallbackWindow,
                    SkipFileNames = settings.SkipFileNames,
                    WindowBounds = bounds,
                    FocusPoint = focusLocal
                };

                Bitmap freshCaptured;
                // Check each overlay's own ExcludedFromCapture independently so OverviewCardThenRefine
                // never hides/flashes overviewOverlay just because main overlay hasn't created its HWND yet.
                bool hideMain = overlay.Visible && !overlay.ExcludedFromCapture;
                bool hideOverview = overviewOverlay.Visible && !overviewOverlay.ExcludedFromCapture;
                if (hideMain || hideOverview)
                {
                    if (hideMain) overlay.Hide();
                    if (hideOverview) overviewOverlay.Hide();
                    try
                    {
                        Bitmap buf = translator.CheckoutCaptureBuffer(bounds.Size);
                        freshCaptured = Capture.Read(bounds, buf, captureFallbackWindow, preferWindowCapture);
                    }
                    finally
                    {
                        if (!peekActive && !menuOpen)
                        {
                            if (hideMain && overlay.HasContent) overlay.Show();
                            if (hideOverview && overviewOverlay.HasContent) overviewOverlay.Show();
                        }
                    }
                }
                else
                {
                    freshCaptured = await Task.Run(() =>
                    {
                        Bitmap buf = translator.CheckoutCaptureBuffer(bounds.Size);
                        return Capture.Read(bounds, buf, captureFallbackWindow, preferWindowCapture);
                    }, cancel);
                }

                if (cancel.IsCancellationRequested || closing || generation != scanGeneration)
                {
                    if (freshCaptured != null) freshCaptured.Dispose();
                    return;
                }

                TranslationFrame refined = await Task.Run(() =>
                    translator.Translate(freshCaptured, refineOpts, scanGeneration, null, cancel));
                if (refined != null)
                    TimingLog("2단계 끝 " + (refined.Patches == null ? 0 : refined.Patches.Count) + "개 · 시작 뒤 " +
                        unchecked(Environment.TickCount - workStartTick) + "ms | " + refined.TimingSummary);

                if (!cancel.IsCancellationRequested && !closing && generation == scanGeneration)
                {
                    if (refined != null) stage2Owed = false;
                    else NoteStage2Failure();
                }
                if (refined != null && !cancel.IsCancellationRequested && !closing && generation == scanGeneration)
                {
                    if (refined.Patches != null && refined.Patches.Count > 0)
                    {
                        overviewOverlay.ClearAndHide();
                        stage2CompletedForFrame = true;
                        lastStage2CacheNs = refined.CacheNamespace ?? "";
                        lastStage2Provider = refined.ProviderLabel ?? refineBackend.ProviderTag;
                        lastStageLabel = "정밀 완료(" + lastStage2Provider + ")";
                        if (Present(refined, bounds, scanGeneration, regionMode))
                        {
                            stageClock.SetStage2(unchecked(Environment.TickCount - refineStart));
                            ShowAllDone(bounds);
                        }
                    }
                    else if (overviewOverlay.Visible)
                    {
                        overviewOverlay.UpdateFooter("번역할 추가 영어 문장이 없어 요약을 유지합니다.");
                        stage2CompletedForFrame = true;
                    }
                    if (settings.Stage2Only)
                    {
                        // v5.3.46 '2단계만': 번역할 글이 없어도 이 화면은 끝난 것으로 본다(끝없이 다시 읽지 않게)
                        stage2CompletedForFrame = true;
                        stage2OnlyDoneGeneration = scanGeneration;
                        stage2OnlyBackoff = false;
                        if (regionMode && codeExplainActive)
                        {
                            codeExplainDebounceTimer.Stop();
                            codeExplainDebounceTimer.Start();
                        }
                    }
                }
                else if (overviewOverlay.Visible && !closing && generation == scanGeneration)
                {
                    overviewOverlay.UpdateFooter("정밀 번역 대기 중 (화면이 안정되면 자동 재시도)");
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                Debug.WriteLine("[DwellRefine] " + error.Message);
                // v6.0.4 1단계와 같은 기준으로 기록을 남긴다(전에는 2단계 오류가 아무 데도 남지 않았다)
                if (!(error is ExternalException) && !(error is InvalidOperationException) &&
                    !(error is Tesseract.TesseractException))
                    WriteErrorLog("OnDwellRefineTick", error);
                if (!cancel.IsCancellationRequested && !closing && generation == scanGeneration) NoteStage2Failure();
            }
            finally
            {
                refining = false;
                // v5.3.46 '2단계만': 이 화면의 정밀 번역을 끝내지 못했으면(취소·오류) 0.4초 쉬었다가 다시 건다
                if (settings.Stage2Only && generation == scanGeneration && stage2OnlyDoneGeneration != generation)
                {
                    stage2OnlyBackoff = true;
                    stage2OnlyBackoffStart = Environment.TickCount;
                }
                if (statusPill.CurrentKind == StatusPillKind.Refining)
                {
                    // 2차에서 새로 띄운 번역이 없으면(글 없음·엔진 오류) 1차 시간만으로 끝맺는다
                    if (!cancel.IsCancellationRequested && !closing && generation == scanGeneration &&
                        !settings.Stage2Only && overlay.HasTranslations && stageClock.Stage1Ms >= 0)
                        ShowAllDone(bounds, "1차만 완료");
                    else
                        statusPill.HideImmediately();
                }
                if (scrollRescanRequested && !closing && translationEnabled && !selectingRegion &&
                    !menuOpen && !peekActive && !overlay.IsRegionEditing)
                {
                    scrollRescanRequested = false;
                    ScheduleImmediateTick();
                }
            }
        }

        // 시간 재기용 기록(평소에는 꺼짐): 환경 변수 LUMI_TIMING_LOG 에 파일 경로를 넣고 루미를 켜면
        //  단계가 끝날 때마다 걸린 시간과 번역 개수만 그 파일에 적는다(화면 글자는 적지 않음)
        private static readonly string timingLogPath = Environment.GetEnvironmentVariable("LUMI_TIMING_LOG");
        private static readonly object timingLogGate = new object();
        internal static void TimingLog(string what)
        {
            if (string.IsNullOrEmpty(timingLogPath)) return;
            try
            {
                lock (timingLogGate)
                    File.AppendAllText(timingLogPath, DateTime.Now.ToString("HH:mm:ss.fff") + " " + what + "\r\n");
            }
            catch { }
        }

        // %LOCALAPPDATA%\Lumi\error-log.txt 에 오류를 남긴다 (화면 글자는 남기지 않음, 1MB 넘으면 새로 시작)
        internal static void WriteErrorLog(string where, Exception error)
        {
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lumi");
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, "error-log.txt");
                if (File.Exists(path) && new FileInfo(path).Length > 1024 * 1024) File.Delete(path);
                File.AppendAllText(path,
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " [" + where + "] " +
                    (error == null ? "" : error.GetType().FullName + ": " + error.Message + "\r\n" + error.StackTrace) + "\r\n",
                    System.Text.Encoding.UTF8);
            }
            catch { }
        }

        // v5.3.41 같은 창 안에서 화면이 통째로 바뀜(탭 바꿈·페이지 넘김): 옛 번역을 서서히 지운다.
        //  새 번역은 다 되면 서서히 나타난다(사라지는 중에 오면 사라지기를 멈추고 그 자리에서 나타남).
        //  '부드러운 페이드'를 끈 설정이면, 바뀐 자리의 옛 번역만 바로 지우고 나머지는 그대로 둔다.
        private void FadeOutStale(TranslationFrame kept, Rectangle bounds, int scanGeneration)
        {
            if (closing || generation != scanGeneration || !overlay.Visible || !overlay.HasContent) return;
            if (settings.SmoothOverlayFade)
            {
                overlay.FadeOutAndClear(StaleFadeMs);
                return;
            }
            if (kept.Patches == null || kept.Patches.Count == 0) { overlay.ClearAndHide(); return; }
            float monitorDpi = Native.GetMonitorDpiScale(bounds);
            int effectiveMaxFont = Math.Min(128, Math.Max(settings.MaxFont, (int)Math.Round(settings.MaxFont * monitorDpi)));
            overlay.Present(bounds, kept.Patches, effectiveMaxFont, settings.OverlayOpacity, false,
                settings.MatchOriginalStyle, monitorDpi, false, kept.KeepsRefinedLook);
        }

        // 번역을 화면에 띄운다. 그사이 화면이 바뀌어 띄우지 않았으면 false
        private bool Present(TranslationFrame translated, Rectangle bounds, int scanGeneration, bool regionMode)
        {
            if (closing || generation != scanGeneration) return false;
            if (regionMode)
            {
                if (pinnedRegion.IsEmpty || bounds != pinnedRegion) return false;
            }
            else
            {
                IntPtr fgNow = Native.GetForegroundWindow();
                if (IsOwnOverlayWindow(fgNow)) fgNow = target;
                if (target != fgNow || !BoundsNearlyEqual(bounds, Native.VisibleBounds(target), 2))
                {
                    ResetFrame();
                    return false;
                }
            }
            float monitorDpi = Native.GetMonitorDpiScale(bounds);
            int effectiveMaxFont = Math.Min(128, Math.Max(settings.MaxFont, (int)Math.Round(settings.MaxFont * monitorDpi)));
            overlay.Present(bounds, translated.Patches, effectiveMaxFont, settings.OverlayOpacity, regionMode,
                settings.MatchOriginalStyle, monitorDpi, translated.IsRefined, translated.KeepsRefinedLook);
            lastTranslationCount = translated.Patches.Count;
            offlineUnavailable = translated.EngineUnavailable;

            UpdateStatus();
            return true;
        }

        protected override void ExitThreadCore()
        {
            closing = true;
            timer.Stop();
            EndRegionAdjust();
            scrollDebounceTimer.Stop();
            dwellRefineTimer.Stop();
            codeExplainDebounceTimer.Stop();
            scrollRescanRequested = false;
            CancelInFlightScan();
            CancelDwellRefine(true);
            ClearPinnedRegion();
            overviewOverlay.ClearAndHide();
            statusPill.HideImmediately();
            overlay.ClearAndHide();
            tray.Visible = false;
            base.ExitThreadCore();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                closing = true;
                CancelInFlightScan();
                CancelDwellRefine(true);
                ClearPinnedRegion();
                timer.Dispose();
                scrollDebounceTimer.Dispose();
                dwellRefineTimer.Dispose();
                codeExplainDebounceTimer.Dispose();
                tracker.Dispose();
                hotkeys.Dispose();
                tray.Dispose();
                menu.Dispose();
                start.Dispose();
                overlay.Dispose();
                overviewOverlay.Dispose();
                codeExplainOverlay.Dispose();
                statusPill.Dispose();
                regionToolbar.Dispose();
                if (demo != null) demo.Dispose();
                // Always dispose translator so node.exe child process and disk cache are cleanly finalized.
                translator.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
