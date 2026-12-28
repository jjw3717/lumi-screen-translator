using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Tesseract;

namespace Lumi
{
    internal sealed class TranslationFrame
    {
        internal readonly List<TextPatch> Patches;
        internal readonly bool EngineUnavailable;
        internal readonly bool MorePending;
        internal readonly int UiAutomationCount;
        internal readonly int OcrLineCount;
        internal readonly string OverviewSummary;
        internal readonly bool IsRefined;
        internal readonly string ProviderLabel;
        internal readonly string CacheNamespace;
        // v5.3.41 화면이 통째로 바뀜(페이지 넘김·탭 바꿈): 옛 번역을 서서히 지우라는 알림. Patches 는 바뀌지 않은 자리의 번역만 담는다.
        internal bool StaleClear;
        // v5.3.44 초고속 1단계(개략 읽기)로 만든 번역인가. 2단계가 같은 자리를 정밀하게 다시 읽어 바꾼다.
        internal bool IsDraft;
        // v6.0.4 정밀 번역을 마친 화면에서 일부만 고친 번역인가. 정밀 번역과 같은 모양으로 그리되, 화면을 새로 밝히는 효과는 넣지 않는다.
        internal bool KeepsRefinedLook;
        // v6.0.4 화면의 한두 줄만 고친 번역인가. '완료' 알림과 단계 표시를 새로 하지 않는다.
        internal bool SmallUpdate;
        // 단계별 걸린 시간(ms). 예: "UIA 90 · 글자 읽기 560 · 다시 읽기 140 · 단추 20 · 준비 12 · 번역 1150 · 모양 64"
        internal string TimingSummary = "";
        internal long OcrMs, PrepareMs, EngineMs, StyleMs, TotalMs;
        internal long UiaMs, RereadMs, ButtonMs; // v5.3.37 더 잘게: UIA 기다림, 흐린·작은 줄 다시 읽기, 색 단추 글자 다시 읽기

        internal TranslationFrame(List<TextPatch> patches, bool engineUnavailable, bool morePending = false,
            int uiAutomationCount = 0, int ocrLineCount = 0, string overviewSummary = null,
            bool isRefined = false, string providerLabel = null, string cacheNamespace = null)
        {
            Patches = patches;
            EngineUnavailable = engineUnavailable;
            MorePending = morePending;
            UiAutomationCount = uiAutomationCount;
            OcrLineCount = ocrLineCount;
            OverviewSummary = overviewSummary;
            IsRefined = isRefined;
            ProviderLabel = providerLabel;
            CacheNamespace = cacheNamespace ?? "";
        }
    }

    internal sealed class TranslationOptions
    {
        internal bool UseOfflineEngine;
        internal bool UseUiAutomation;
        internal bool SkipCodeAndKorean;
        internal bool IsRegionCapture;
        internal bool MatchOriginalStyle = true;
        internal OverlayStyleMode StyleMode = OverlayStyleMode.HarmonizedOriginal;
        internal OcrEngineMode OcrMode = OcrEngineMode.TesseractBuiltIn;
        internal TranslationDisplayMode DisplayMode = TranslationDisplayMode.SinglePassFast;
        internal bool IgnoreMicroChanges;
        // v6.0.4 정밀 번역을 마친 화면이면 일부만 고칠 때도 정밀 번역과 같은 모양으로 그린다(한 줄 때문에 화면 전체 모양이 바뀌지 않게)
        internal bool KeepRefinedLook;
        // v6.0.4 마지막으로 글자를 입력한 때(Environment.TickCount, 0 = 없음). 입력하고 있는 줄을 번역으로 덮지 않으려고 본다.
        internal int LastTypedTick;
        internal bool IsStage2Refine;
        // v5.3.44 초고속 1단계: 새 화면을 통째로 읽을 때 무거운 일(정밀 읽기·다시 읽기·옆칸 2배 읽기·단추 다시 읽기)을 빼고
        // 가로 띠로 나눠 여러 코어로 읽는다. 뺀 일은 2단계가 같은 자리를 다시 찍어 모두 한다.
        internal bool UltraFastDraft;
        internal BackendConfig PreferredRefineCacheBackend;
        internal string PreferredRefineCacheNamespace;
        internal string PreferredRefineProviderLabel;
        internal List<BackendConfig> Stage2Candidates;
        internal string FallbackStage1CacheNs;
        internal string ProcessName = "";
        internal BackendConfig Backend;
        internal IntPtr TargetWindow;
        // v5.3.33 폴더 창·파일 대화상자 판별용 창(UIA 를 꺼도 넘어옴)과 '파일 이름 번역 안 함' 켜짐 여부
        internal IntPtr ShellWindow;
        internal bool SkipFileNames = true;
        internal Rectangle WindowBounds;
        internal Point FocusPoint;
    }

    internal sealed class LocalTranslator : IDisposable
    {
        private readonly object translateLock = new object();
        private readonly string engineDirectory;
        private readonly PhraseBook phraseBook;
        private readonly TesseractEngine engine;

        // 2단계(정밀)용 고정밀 글자 읽기: tessdata\best\eng.traineddata (Tesseract tessdata_best) 가 있으면 1.5배로 다시 읽는다.
        // 처음 쓸 때 한 번만 불러온다. 파일이 없으면 예전처럼 1단계 결과를 그대로 쓴다.
        private readonly string bestModelDirectory;
        private readonly string preciseDataDirectory; // v5.3.40 사용자 용어집이 있는 곳(정밀 읽기 사전용)
        private TesseractEngine bestEngine;
        private bool bestEngineTried;
        private bool useBestOcr; // translateLock 안에서만 켜고 끈다
        internal const double BestOcrMinScale = 1.5;

        internal bool BestOcrAvailable
        {
            get { return !string.IsNullOrEmpty(bestModelDirectory) && File.Exists(Path.Combine(bestModelDirectory, "eng.traineddata")); }
        }

        private readonly object bestEngineLock = new object();
        private bool EnsureBestEngine()
        {
            if (bestEngine != null) return true;
            lock (bestEngineLock) // v5.3.40 정밀 읽기가 뒤에서 미리 만들 수도 있으므로 한 번에 하나만
            {
                if (bestEngine != null) return true;
                if (bestEngineTried) return false;
                bestEngineTried = true;
                try
                {
                    if (BestOcrAvailable)
                        bestEngine = new TesseractEngine(bestModelDirectory, "eng", EngineMode.LstmOnly);
                }
                catch (Exception error)
                {
                    System.Diagnostics.Debug.WriteLine("[BestOcr] " + error.Message);
                    bestEngine = null;
                }
                return bestEngine != null;
            }
        }

        // ── v5.3.40 정밀 읽기: PP-OCR 과 내장 Tesseract 를 함께 돌려 맞춰 보고, 다르게 읽은 낱말만 꼼꼼히 다시 읽는다(PreciseReader)
        //  끄면 아래 코드는 하나도 돌지 않아 예전 방식과 완전히 같다.
        private volatile bool preciseRead;
        // 2단계에서 화면 전체를 고정밀 모델로 다시 읽기(예전 선택 기능). v5.3.40 부터 모델 파일을 함께 넣으므로 설정으로만 켠다(기본 끔).
        private volatile bool bestOcrStage2;
        private TesseractEngine preciseTessEngine;            // PP-OCR 모드에서 곁들여 읽을 Tesseract(주 엔진과 따로 둬 서로 기다리지 않게)
        private readonly object preciseTessLock = new object();
        private int preciseWarmRunning;
        private volatile bool preciseWarmTess;   // Tesseract 모드용 준비(PP-OCR 프로그램 + 고정밀 모델)가 끝났는가
        private volatile bool preciseWarmPaddle; // PP-OCR 모드용 준비(곁들여 읽을 Tesseract + 도우미 엔진)가 끝났는가
        private volatile bool preciseWarmQueuedTess, preciseWarmQueuedPaddle; // 준비가 도는 중에 들어온 다른 모드 준비 요청
        [ThreadStatic] private static bool insidePrecise;
        internal static long LastPreciseWaitMs;               // 시험용: 방금 다른 엔진을 기다린 시간

        private sealed class DeferredPrecise
        {
            internal Rectangle Region;
            internal Task<List<DetectedLine>> Task;
        }
        private DeferredPrecise preciseDeferred;             // 화면 전체 읽기에서 맞춰 보기를 미룰 때만 잠깐 쓴다(translateLock 안)

        internal bool PreciseRead { get { return preciseRead; } }
        internal void SetBestOcrStage2(bool on) { bestOcrStage2 = on; }

        // ── v5.3.44 초고속 1단계(개략 읽기)
        private bool draftRead;              // 지금 읽기가 개략 읽기인가 (translateLock 안에서만 켜고 끈다)
        private volatile bool draftPending;  // 화면의 줄들이 개략 읽기 결과라, 2단계가 화면을 통째로 다시 읽어야 하는가
        internal bool DraftPending { get { return draftPending; } }
        private volatile bool refineStale;   // v6.0.4 정밀 번역을 마친 뒤 보이던 번역의 절반 넘게가 바뀌어, 2단계를 다시 받아야 하는가
        internal bool RefineStale { get { return refineStale; } }
        // v5.3.45 지금 화면의 줄들을 읽은 글자 읽기 엔진. 2단계 엔진이 이것과 다르면 2단계가 화면을 통째로 다시 읽는다.
        private OcrEngineMode linesOcrMode = OcrEngineMode.TesseractBuiltIn;
        internal static int DraftStrips = 0;        // 개략 읽기 때 나눌 가로 띠 수 (0 = 자동: 물리 코어 수, 2~8)
        internal static int DraftChunkSize = 6;     // 개략 번역 때 한 묶음에 넣을 글 덩이 수 (작을수록 첫 번역이 빨리 뜸)
        internal static int DraftPreviewGapMs = 90; // 묶음이 끝날 때마다 화면을 고치되, 이 시간 안에는 다시 고치지 않는다
        internal static int LastDraftStrips;        // 시험용: 방금 개략 읽기에 쓴 띠 수
        internal static string LastDraftProfile = ""; // 시험용: 방금 개략 읽기의 구간별 시간
        // 설정 창 풍선 도움말 (숫자 근거: 사용법.md v5.3.44 절)
        internal const string UltraFastTip = "새 화면은 무거운 읽기(정밀 읽기·흐린 줄 다시 읽기)를 빼고 여러 코어로 나눠 읽어 개략 번역을 먼저 띄움. " +
            "멈춘 뒤 '정지 후 전환 대기' 시간이 지나면 같은 자리를 다시 읽어 정밀 번역으로 바꿈. " +
            "개략 번역은 작은 글자·흐린 줄이 빠지거나 어색할 수 있음. 1단계 표시가 '빠른 전체'일 때만 동작. " +
            "2단계를 끄면(1단계만) 개략 번역이 그대로 남음.";
        // 띠를 자를 빈 줄이 없으면 그 자리에서 그냥 자르되, 위아래로 이만큼(원래 화면 픽셀) 겹쳐 읽는다.
        // 겹친 곳의 줄은 가운데가 자기 띠 안에 있는 쪽만 남긴다. 0 이면 빈 줄이 있을 때만 자른다(예전 방식).
        internal static int DraftStripOverlapPx = 40;
        internal static double DraftScale = 0;         // 개략 읽기 때 그림 배율 (0 = 보통 읽기와 같은 배율)
        internal static long LastDraftFirstMs;      // 시험용: 방금 개략 번역에서 첫 번역이 나오기까지 걸린 시간(Translate 시작부터)
        private int stripEnginesReady;              // 띠 읽기용 추가 엔진이 몇 개 만들어져 있는가
        private int draftWarmRunning;

        internal static int AutoDraftStrips(int physicalCores)
        {
            return Math.Max(2, Math.Min(MaxDraftStrips, physicalCores));
        }
        internal const int MaxDraftStrips = 8;

        internal int DraftStripCount
        {
            get
            {
                if (DraftStrips > 0) return Math.Max(1, Math.Min(MaxDraftStrips, DraftStrips));
                int physical = OfflineEngine.PhysicalCoreMasks().Count;
                if (physical == 0) physical = Math.Max(1, Environment.ProcessorCount / 2);
                return AutoDraftStrips(physical);
            }
        }

        // 개략 읽기에 쓸 추가 엔진(띠 수 - 1 개)을 뒤에서 미리 만든다. 덜 만들어졌으면 만들어진 만큼만 띠를 나눈다.
        internal void WarmDraftEngines()
        {
            if (disposed || Volatile.Read(ref stripEnginesReady) >= DraftStripCount - 1) return;
            if (Interlocked.Exchange(ref draftWarmRunning, 1) == 1) return;
            Task.Run(delegate
            {
                try
                {
                    while (!disposed)
                    {
                        // 엔진 하나 만들 때마다 자물쇠를 놓아, 그 사이 화면 읽기가 만들어진 만큼 쓸 수 있게 한다
                        lock (stripEngineLock)
                        {
                            if (disposed || stripEngines.Count >= DraftStripCount - 1) break;
                            stripEngines.Add(CreateTesseractEngine(tessdataDirectory));
                            Volatile.Write(ref stripEnginesReady, stripEngines.Count);
                        }
                    }
                }
                catch (Exception error) { System.Diagnostics.Debug.WriteLine("[DraftWarm] " + error.Message); }
                finally { Interlocked.Exchange(ref draftWarmRunning, 0); }
            });
        }

        // 시험용: 개략 읽기 엔진이 다 만들어질 때까지 기다린다
        internal bool WaitDraftEngines(int timeoutMs)
        {
            int start = Environment.TickCount;
            while (unchecked(Environment.TickCount - start) < timeoutMs)
            {
                if (Volatile.Read(ref stripEnginesReady) >= DraftStripCount - 1) return true;
                WarmDraftEngines();
                Thread.Sleep(15);
            }
            return false;
        }

        // 바뀐 띠들이 화면의 절반 넘게 덮는가 (같은 창에서 화면이 통째로 바뀜)
        internal static bool CoversMostOfScreen(List<Rectangle> changes, Rectangle screen)
        {
            if (changes == null || changes.Count == 0) return false;
            long covered = 0;
            for (int i = 0; i < changes.Count; i++)
            {
                Rectangle c = Rectangle.Intersect(changes[i], screen);
                covered += (long)c.Width * c.Height;
            }
            return covered * 2 >= (long)screen.Width * screen.Height;
        }
        // paddleMode: 지금 글자 읽기가 PP-OCR 인가(그 모드에 필요한 것만 미리 준비해 메모리를 아낀다)
        internal void SetPreciseRead(bool on, bool paddleMode = false)
        {
            preciseRead = on;
            if (on) WarmPrecise(paddleMode);
        }

        // 정밀 읽기에 쓸 것들을 뒤에서 미리 준비한다. 준비가 덜 됐으면 그 화면은 예전 방식으로 읽으므로 첫 화면이 느려지지 않는다.
        //  - 두 모드 공통: 낱말 사전, PP-OCR 프로그램, 고정밀 모델(tessdata\best) 엔진과 그 도우미 엔진(수상한 줄 다시 읽기용)
        //  - PP-OCR 모드만: 곁들여 읽을 Tesseract 엔진 하나와 기본 모델 도우미 엔진(작은·흐린 줄 다시 읽기용)
        internal void WarmPrecise(bool paddleMode)
        {
            if (disposed) return;
            if (paddleMode ? preciseWarmPaddle : preciseWarmTess) { RevivePrecisePaddle(); return; }
            if (!PreciseMemoryOk(preciseTotalMemoryMb, paddleMode)) return; // 쓰지 않을 PC 에서는 준비도 하지 않는다
            if (Interlocked.Exchange(ref preciseWarmRunning, 1) == 1)
            {
                // v5.3.45 다른 모드 준비가 도는 중이면 적어 두었다가 끝난 뒤 이어서 준비한다(1·2단계 엔진이 다를 때)
                if (paddleMode) preciseWarmQueuedPaddle = true; else preciseWarmQueuedTess = true;
                return;
            }
            Task.Run(delegate
            {
                try
                {
                    OcrWords.Init(Path.GetDirectoryName(tessdataDirectory), preciseDataDirectory);
                    paddleOcr.Prepare();
                    if (EnsureBestEngine()) WarmRereadHelpers(true); // 수상한 줄 다시 읽기용(두 모드 공통)
                    if (paddleMode)
                    {
                        lock (preciseTessLock)
                        {
                            if (preciseTessEngine == null && !disposed) preciseTessEngine = CreateTesseractEngine(tessdataDirectory);
                        }
                        WarmRereadHelpers(false);
                        preciseWarmPaddle = true;
                    }
                    else preciseWarmTess = true;
                }
                catch (Exception error) { System.Diagnostics.Debug.WriteLine("[PreciseWarm] " + error.Message); }
                finally
                {
                    Interlocked.Exchange(ref preciseWarmRunning, 0);
                    if (preciseWarmQueuedPaddle) { preciseWarmQueuedPaddle = false; if (!preciseWarmPaddle && !disposed) WarmPrecise(true); }
                    else if (preciseWarmQueuedTess) { preciseWarmQueuedTess = false; if (!preciseWarmTess && !disposed) WarmPrecise(false); }
                }
            });
        }

        // v6.0.4 준비를 마친 뒤 PP-OCR 프로그램이 도중에 꺼졌으면 뒤에서 다시 띄운다(1분에 한 번까지).
        //  예전에는 한 번 꺼지면 루미를 껐다 켤 때까지 정밀 읽기가 말없이 꺼진 채였다.
        private int lastReviveTick;
        private void RevivePrecisePaddle()
        {
            if (!paddleOcr.StoppedAfterReady) return;
            int now = Environment.TickCount;
            if (lastReviveTick != 0 && unchecked((uint)(now - lastReviveTick)) < 60000) return;
            lastReviveTick = now == 0 ? 1 : now;
            Task.Run(delegate { try { paddleOcr.Prepare(); } catch (Exception error) { System.Diagnostics.Debug.WriteLine("[PreciseWarm] " + error.Message); } });
        }

        // 시험용: 정밀 읽기 준비가 끝날 때까지 기다린다(두 모드 모두)
        internal bool WaitPreciseReady(int timeoutMs)
        {
            int start = Environment.TickCount;
            while (unchecked(Environment.TickCount - start) < timeoutMs)
            {
                if (!preciseWarmTess) WarmPrecise(false);
                else if (!preciseWarmPaddle) WarmPrecise(true);
                else if (paddleOcr.IsReady && preciseTessEngine != null) { WaitRereadHelpers(true, 4000); WaitRereadHelpers(false, 4000); return true; }
                Thread.Sleep(20);
            }
            return false;
        }

        // 시험용: 한 모드에 필요한 준비만 기다린다(메모리 재기용)
        internal bool WaitPreciseReadyFor(bool paddleMode, int timeoutMs)
        {
            int start = Environment.TickCount;
            while (unchecked(Environment.TickCount - start) < timeoutMs)
            {
                if (!(paddleMode ? preciseWarmPaddle : preciseWarmTess)) WarmPrecise(paddleMode);
                else if (paddleOcr.IsReady) { WaitRereadHelpers(true, 4000); if (paddleMode) WaitRereadHelpers(false, 4000); return true; }
                Thread.Sleep(20);
            }
            return false;
        }

        // 이번 읽기에 정밀 읽기를 쓸 수 있는가: 화면(또는 바뀐 띠)을 처음 읽을 때만. 옆칸 2배 읽기·단추 읽기·2단계 고정밀 통째 읽기는 뺀다.
        private bool PreciseUsable(Bitmap image, Rectangle source, Rectangle region, double scale, int splitAt, bool preprocess)
        {
            if (!preciseRead || draftRead || insidePrecise || !preprocess || source != region || splitAt >= 0 || useBestOcr || disposed) return false;
            if (region.Width < 120 || region.Height < 24) return false;
            bool sidebarPass = activeOcrMode != OcrEngineMode.PaddleXLocal && scale == 2 && region.X == 0 && region.Y == 0 &&
                region.Height == image.Height && region.Width < image.Width && region.Width == ComputeSidebarWidth(image.Width);
            if (sidebarPass) return false;
            bool paddleMode = activeOcrMode == OcrEngineMode.PaddleXLocal;
            if (!PreciseMemoryOk(preciseTotalMemoryMb, paddleMode)) return false;
            if (paddleMode ? preciseTessEngine == null : !paddleOcr.IsReady) { WarmPrecise(paddleMode); return false; } // 아직 준비 중 → 이번은 예전 방식
            // PP-OCR 이 그래픽 카드(GPU) 없이 CPU 로 도는 PC 에서는 쓰지 않는다: 두 엔진이 CPU 를 나눠 써서 훨씬 느려진다(재 보지 못한 환경)
            if (paddleOcr.IsReady && !PreciseEngineOk(paddleOcr.ActiveEngineName)) return false;
            return true;
        }

        // 메모리가 넉넉한가. 실측(2026-11-29, 화면 6장 읽은 뒤 전용 메모리):
        //  - PP-OCR 모드에서 켜면 약 +0.14GB(곁들여 읽을 Tesseract 와 도우미 엔진들)
        //  - Tesseract 모드에서 켜면 약 +0.95GB(PP-OCR 프로그램 약 0.86GB 가 새로 뜸) → 메모리 12GB 미만 PC 에서는 쓰지 않는다
        //    (PP-OCR 프로그램은 화면과 그래픽 카드에 따라 더 쓴다: 2026-12-28 에 다시 재니 약 1.3GB)
        //  메모리 크기를 알 수 없으면(0) 막지 않는다.
        internal static bool PreciseMemoryOk(long totalMemoryMb, bool paddleMode)
        {
            if (paddleMode || totalMemoryMb <= 0) return true;
            return totalMemoryMb >= 12000;
        }
        private readonly long preciseTotalMemoryMb = OfflineEngine.TotalMemoryMb();

        // 정밀 읽기를 써도 되는 PP-OCR 엔진인가: GPU 로 도는 것만(이름에 GPU 가 들어감. CPU 로 돌 때 이름은 Rust-ONNX-CPU-Parallel)
        internal static bool PreciseEngineOk(string engineName)
        {
            return !string.IsNullOrEmpty(engineName) && engineName.IndexOf("GPU", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // Tesseract 모드: PP-OCR 로 같은 구역을 함께 읽기 시작한다(그림은 따로 떠서 넘김 — GDI+ 그림은 두 스레드가 함께 못 만짐)
        private Task<List<DetectedLine>> StartPrecisePaddle(Bitmap image, Rectangle region, CancellationToken cancel)
        {
            try
            {
                long area = (long)region.Width * region.Height;
                double scale = area > 2600000L ? Math.Max(0.45, Math.Min(1.0, Math.Sqrt(2073600.0 / area))) : 1.0;
                var size = new Size(Math.Max(1, (int)Math.Ceiling(region.Width * scale)), Math.Max(1, (int)Math.Ceiling(region.Height * scale)));
                Bitmap copy = RenderPlainSample(image, region, size, scale == 1.0 && region.Size == image.Size ? 1 : 0);
                PaddleOcrWorker worker = paddleOcr;
                return Task.Run(delegate
                {
                    try
                    {
                        List<DetectedLine> lines;
                        return worker.TryRecognize(copy, region, scale, -1, cancel, out lines) ? lines : null;
                    }
                    catch { return null; }
                    finally { copy.Dispose(); }
                });
            }
            catch { return null; }
        }

        internal static double PreciseTesseractScale(Rectangle region)
        {
            long area = (long)region.Width * region.Height;
            return area <= 360000L ? 2.0 : (area <= 1200000L ? 1.5 : (area <= 2400000L ? 1.25 : 1.0));
        }

        // PP-OCR 모드: 내장 Tesseract(+작은·흐린 줄 다시 읽기)로 같은 구역을 함께 읽기 시작한다
        private Task<List<DetectedLine>> StartPreciseTesseract(Bitmap image, Rectangle region, CancellationToken cancel)
        {
            try
            {
                double scale = PreciseTesseractScale(region);
                var size = new Size(Math.Max(1, (int)Math.Ceiling(region.Width * scale)), Math.Max(1, (int)Math.Ceiling(region.Height * scale)));
                bool inverted;
                Bitmap sample = ColorControls.PreprocessForOcr(image, region, size, out inverted);
                Bitmap copy = WeakLineReader.Enabled ? RenderPlainSample(image, new Rectangle(Point.Empty, image.Size), image.Size, 1) : null;
                return Task.Factory.StartNew(delegate
                {
                    try
                    {
                        var lines = new List<DetectedLine>();
                        lock (preciseTessLock)
                        {
                            if (disposed || preciseTessEngine == null || cancel.IsCancellationRequested) return null;
                            RecognizeTesseractPage(preciseTessEngine, sample, 0, region, scale, -1, lines);
                            if (copy != null && !cancel.IsCancellationRequested)
                            {
                                bool rented = false;
                                TesseractEngine[] helpers = RentRereadHelpers(false, out rented);
                                try { lines = WeakLineReader.Refine(copy, lines, preciseTessEngine, null, cancel, 0, helpers); }
                                finally { if (rented) Monitor.Exit(rereadHelperLock); }
                            }
                        }
                        return lines;
                    }
                    catch { return null; }
                    finally { sample.Dispose(); if (copy != null) copy.Dispose(); }
                }, TaskCreationOptions.LongRunning);
            }
            catch { return null; }
        }

        // v6.0.0 PP-OCR 로 화면을 읽을 때 혼자 읽는가(true = 내장 엔진과 맞춰 보지 않고, 그림도 키우지 않고 그대로 보냄). 시험할 때 끌 수 있다.
        internal static bool PaddleSoloRead = true;

        // 다른 엔진이 다 읽기를 기다려 맞춰 보고(PreciseReader.Merge), 수상한 낱말만 다시 읽어 고른 결과를 돌려준다.
        private List<DetectedLine> FinishPrecise(Bitmap image, Rectangle region, List<DetectedLine> baseLines,
            Task<List<DetectedLine>> otherTask, bool baseIsPaddle, CancellationToken cancel)
        {
            if (otherTask == null || baseLines == null) return baseLines;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            List<DetectedLine> other = null;
            try { if (otherTask.Wait(2500, cancel)) other = otherTask.Result; } // 다른 엔진이 아주 늦으면 이번 화면은 예전 방식 그대로
            catch { }
            LastPreciseWaitMs = watch.ElapsedMilliseconds;
            if (other == null || cancel.IsCancellationRequested) { rereadWallAcc += watch.ElapsedMilliseconds; return baseLines; }
            List<DetectedLine> merged = baseLines;
            bool rented = false;
            TesseractEngine best = bestEngine; // 아직 준비가 안 됐으면 이번 화면은 다시 읽기 없이 맞춰 보기만 한다
            TesseractEngine[] helpers = best != null ? RentRereadHelpers(true, out rented) : null;
            insidePrecise = true;
            try { merged = PreciseReader.Merge(image, region, baseLines, other, baseIsPaddle, best, helpers, paddleOcr, cancel) ?? baseLines; }
            catch (Exception error) { System.Diagnostics.Debug.WriteLine("[Precise] " + error.Message); merged = baseLines; }
            finally
            {
                insidePrecise = false;
                if (rented) Monitor.Exit(rereadHelperLock);
            }
            rereadWallAcc += watch.ElapsedMilliseconds; // 단계별 시간 표시에서는 '다시 읽기'에 넣는다
            PreciseReader.LastStat += " 기다림 " + LastPreciseWaitMs + "ms";
            return merged;
        }

        // 시험·자체 점검용: 고정밀 모델로 읽기를 켜고 끈다
        internal void SetBestOcrForTest(bool on) { useBestOcr = on; }

        // 시험·자체 점검용: 화면 한 장을 내장 Tesseract 로 읽는다(글자 읽기 + 다시 읽기 + 색 단추 다시 읽기 — 실제 번역 때와 같은 길)
        internal List<DetectedLine> ReadLinesForTest(Bitmap image, bool recoverControls)
        {
            lock (translateLock)
            {
                OcrEngineMode keep = activeOcrMode;
                activeOcrMode = OcrEngineMode.TesseractBuiltIn;
                try
                {
                    rereadMsAcc = 0; rereadWallAcc = 0; buttonMsAcc = 0;
                    return ReadLines(image, new Rectangle(Point.Empty, image.Size), 1.25, recoverControls, null, "", -1, null, CancellationToken.None);
                }
                finally { activeOcrMode = keep; }
            }
        }
        // 시험·자체 점검용: 화면 한 장을 초고속 개략 읽기(띠로 나눠 여러 코어로, 무거운 읽기 없음)로 읽는다
        internal List<DetectedLine> ReadDraftLinesForTest(Bitmap image)
        {
            lock (translateLock)
            {
                OcrEngineMode keep = activeOcrMode;
                activeOcrMode = OcrEngineMode.TesseractBuiltIn;
                draftRead = true;
                try
                {
                    rereadMsAcc = 0; rereadWallAcc = 0; buttonMsAcc = 0;
                    return ReadLines(image, new Rectangle(Point.Empty, image.Size), 1.25, false, null, "", -1, null, CancellationToken.None);
                }
                finally { draftRead = false; activeOcrMode = keep; }
            }
        }
        private readonly OfflineEngine offline;
        private readonly PaddleOcrWorker paddleOcr;
        private readonly TranslationHistory history = new TranslationHistory();

        private Bitmap previousImage;
        private Bitmap judgedImage;  // v6.0.4 previousImage 와 다르지만 글은 그대로라고 본 가장 새 화면(마우스를 올려 둔 줄 등). 없으면 null
        private Bitmap spareImage;
        private Bitmap probeImage;
        private readonly object probeLock = new object();
        private readonly SmallChangeGate smallChanges = new SmallChangeGate(); // v6.0.4 작은 변화를 언제 읽을지 (translateLock 안에서만 씀)
        private readonly TypedPlaces typedPlaces = new TypedPlaces();          // v6.0.4 글자를 입력하고 있는 자리 (translateLock 안에서만 씀)
        private int lastLookTick;                                              // v6.0.4 보통 번역이 마지막으로 화면을 본 때 (0 = 없음)
        private int previousGeneration;
        private int previousPhraseVersion = -1;
        private int recognitionVersion;
        private volatile bool waitingOnEngine;
        private int engineWaitStartTick;
        private OcrEngineMode activeOcrMode = OcrEngineMode.TesseractBuiltIn;
        private List<DetectedLine> screenLines;
        private List<DetectedLine> sidebarLines;
        private List<DetectedLine> uiaLines;
        private DateTime lastUiaRefreshUtc;
        private List<TextPatch> ready;
        private List<DetectedLine> pending;
        private bool reportedUnavailable;
        private bool disposed;

        internal event Action WorkerReadyChanged;

        // 진행 단계 알림: (2단계인가, 단계 이름). 번역 스레드에서 부르므로 받는 쪽이 화면 스레드로 넘겨야 한다.
        internal event Action<bool, string> StepChanged;
        internal const string StepReading = "글자 확인 중";
        internal const string StepReReading = "글자 다시 확인 중";
        internal const string StepTranslating = "번역 중";
        internal const string StepRefining = "정밀 번역 중";
        internal const string StepFitting = "화면 맞춤 중";

        private void ReportStep(bool stage2, string step)
        {
            Action<bool, string> handler = StepChanged;
            if (handler == null) return;
            try { handler(stage2, step); } catch { }
        }

        // 단계별 시간 재기 (Translate 한 번마다 하나)
        private sealed class StepTimer
        {
            private readonly System.Diagnostics.Stopwatch total = System.Diagnostics.Stopwatch.StartNew();
            private readonly System.Diagnostics.Stopwatch lap = new System.Diagnostics.Stopwatch();
            internal long Ocr, Prepare, Engine, Style, Uia, Reread, Button;
            internal void Start() { lap.Restart(); }
            internal long Stop() { lap.Stop(); return lap.ElapsedMilliseconds; }
            internal TranslationFrame Stamp(TranslationFrame frame)
            {
                if (frame == null) return null;
                frame.OcrMs = Ocr; frame.PrepareMs = Prepare; frame.EngineMs = Engine; frame.StyleMs = Style;
                frame.UiaMs = Uia; frame.RereadMs = Reread; frame.ButtonMs = Button;
                frame.TotalMs = total.ElapsedMilliseconds;
                frame.TimingSummary = string.Format("UIA {0} · 글자 읽기 {1} · 다시 읽기 {2} · 단추 {3} · 준비 {4} · 번역 {5} · 모양 {6} · 합계 {7}ms",
                    Uia, Ocr, Reread, Button, Prepare, Engine, Style, frame.TotalMs);
                return frame;
            }
        }

        internal LocalTranslator(string appDirectory, string dataDirectory)
        {
            engineDirectory = Path.Combine(appDirectory, "engine");
            phraseBook = new PhraseBook(appDirectory, dataDirectory);
            tessdataDirectory = Path.Combine(appDirectory, "tessdata");
            preciseDataDirectory = dataDirectory;
            engine = CreateTesseractEngine(tessdataDirectory);
            bestModelDirectory = Path.Combine(appDirectory, "tessdata", "best");
            OcrTextFixer.Init(engineDirectory);
            offline = new OfflineEngine(engineDirectory, dataDirectory);
            paddleOcr = new PaddleOcrWorker(engineDirectory, false);
            offline.ReadyChanged += NotifyWorkerReadyChanged;
            paddleOcr.ReadyChanged += NotifyWorkerReadyChanged;
        }

        private void NotifyWorkerReadyChanged()
        {
            Action handler = WorkerReadyChanged;
            if (handler != null) handler();
        }

        internal string EngineDirectory { get { return engineDirectory; } }
        internal bool OfflineAvailable { get { return offline.Available; } }
        internal bool OfflineReady { get { return offline.IsReady; } }
        internal bool PaddleOcrReady { get { return paddleOcr.IsReady; } }
        internal string ActiveOcrEngineName { get { return paddleOcr.ActiveEngineName; } }
        internal string ActiveOcrGpuName { get { return paddleOcr.ActiveGpuName; } }
        internal bool IsWaitingOnEngine { get { return waitingOnEngine; } }
        internal bool JobObjectActive { get { return offline.JobObjectActive && paddleOcr.JobObjectActive; } }
        internal int CacheCount { get { return offline.CacheCount; } }
        internal string LastRemoteError { get { return offline.LastRemoteError; } }
        internal PhraseBook Phrases { get { return phraseBook; } }
        internal TranslationHistory History { get { return history; } }

        internal void WarmupOffline(bool highQuality = false, bool preferArgos = false) { offline.Prepare(highQuality, preferArgos); }
        internal void WarmupPaddleOcr() { paddleOcr.Prepare(); }
        // v5.3.38 Bergamot 번역기 동시 실행 개수 (0 = 자동, 1 = 예전 방식)
        internal void SetTranslateWorkers(int count) { offline.SetWorkerCount(count); }
        // v5.3.44 초고속 1단계가 켜져 있으면 빠른 번역기만 더 띄운다(번역기 수가 '자동'일 때)
        internal void SetDraftTranslateBoost(bool on) { offline.SetFastBeamBoost(on); }
        internal void SetFastTranslateWorkersForTest(int count) { offline.SetFastBeamWorkersForTest(count); }
        internal int FastTranslateWorkerCount { get { return offline.FastBeamWorkerCount; } }
        // 곧 PC 안 Bergamot 로 번역할 것을 미리 알림 (정밀 번역 대기 시작 때) → 그 번역기를 뒤에서 데워 둠
        internal void HintOfflineBeam(bool highQuality) { offline.PrepareBeam(highQuality); }
        internal int TranslateWorkerCount { get { return offline.EffectiveWorkerCount; } }
        internal int TranslateHelpersReady { get { return offline.ReadyHelperCount; } }
        internal void ResetRemoteBackoff() { offline.ResetRemoteBackoff(); }
        internal bool IsRemoteBackedOff(TranslationBackendMode mode) { return offline.IsRemoteBackedOff(mode); }
        internal void ClearCache() { offline.ClearCache(); }

        internal Bitmap CheckoutCaptureBuffer(Size size)
        {
            lock (translateLock)
            {
                if (spareImage != null && spareImage.Size == size)
                {
                    Bitmap reused = spareImage;
                    spareImage = null;
                    return reused;
                }
                return null;
            }
        }

        // Clones the most recent clean captured frame under lock so Code Explain can reuse it without re-capturing the screen.
        // v6.0.4 번역이 화면을 읽는 중이면 기다리지 않는다(부르는 쪽은 화면 스레드라, 기다리면 루미 창이 그동안 멈춘다. null 이면 화면을 새로 찍는다)
        internal Bitmap TryClonePreviousImage(Size expectedSize)
        {
            if (!Monitor.TryEnter(translateLock, 0)) return null;
            try
            {
                if (!disposed && previousImage != null && previousImage.Size == expectedSize)
                    return (Bitmap)previousImage.Clone();
                return null;
            }
            finally { Monitor.Exit(translateLock); }
        }

        private void ReturnSpareBuffer(Bitmap image)
        {
            if (image == null) return;
            if (disposed)
            {
                image.Dispose();
                return;
            }
            if (spareImage != null && !ReferenceEquals(spareImage, image)) spareImage.Dispose();
            spareImage = image;
        }

        // v6.0.4 견줄 그림을 바꾼다(지금 줄들을 읽은 화면). 예전 그림의 자리는 다음 화면 찍기에 다시 쓴다 (translateLock 안에서만)
        private void SetPrevious(Bitmap image, int generation)
        {
            Bitmap old = previousImage;
            SetJudged(null);
            colored = null;
            previousImage = image;
            previousGeneration = generation;
            if (old != null && !ReferenceEquals(old, image)) ReturnSpareBuffer(old);
        }

        private List<Rectangle> colored; // 아직 판단하지 않은 자리 가운데 번역 색은 이미 맞춘 자리

        private void SetJudged(Bitmap image)
        {
            Bitmap old = judgedImage;
            judgedImage = image;
            if (old != null && !ReferenceEquals(old, image)) ReturnSpareBuffer(old);
        }

        // v6.0.4 화면을 찍어 slot 에 담는다. 창 크기가 달라져 새 그림이 만들어졌으면 예전 그림은 바로 버린다
        //  (전에는 그대로 두어, 창 크기를 바꿀 때마다 화면 한 장만큼의 메모리가 늦게 풀렸다)
        private static void ReadInto(ref Bitmap slot, Rectangle bounds, IntPtr hwnd, bool preferWindowCapture)
        {
            Bitmap next = Capture.Read(bounds, slot, hwnd, preferWindowCapture);
            if (slot != null && !ReferenceEquals(slot, next)) slot.Dispose();
            slot = next;
        }

        internal int LastScrollDeltaY { get; private set; }

        // Fast (<3ms) non-blocking check while an external/offline engine call is in flight:
        // returns true ONLY on a real scroll or significant (>=4% screen area) page navigation,
        // ignoring tiny spinners/ads/clocks/hover highlights so full-screen scans never abort in an endless loop.
        internal bool HasScreenChangedWhileWaiting(Rectangle bounds, IntPtr targetWindow, bool preferWindowCapture)
        {
            if (disposed || !waitingOnEngine || bounds.Width < 16 || bounds.Height < 16) return false;
            if (unchecked(Environment.TickCount - engineWaitStartTick) < 500) return false;
            lock (probeLock)
            {
                if (disposed || !waitingOnEngine) return false;
                Bitmap prevRef = previousImage;
                if (prevRef == null || prevRef.Size != bounds.Size) return false;
                try
                {
                    ReadInto(ref probeImage, bounds, targetWindow, preferWindowCapture);
                    if (!waitingOnEngine) return false;
                    if (!Monitor.TryEnter(translateLock, 0)) return false;
                    try
                    {
                        if (previousImage == null || previousImage.Size != probeImage.Size) return false;
                        return IsSignificantScreenChange(previousImage, probeImage) &&
                            (judgedImage == null || IsSignificantScreenChange(judgedImage, probeImage));
                    }
                    finally
                    {
                        Monitor.Exit(translateLock);
                    }
                }
                catch
                {
                    return false;
                }
            }
        }

        // ── v5.3.41 화면이 통째로 바뀌었나(페이지 넘김·탭 바꿈) 빨리 알아보기 ──
        //  읽기 시작할 때의 화면을 4px 마다 한 점씩 떠 둔 '작은 그림'과, 지금 화면을 견준다.
        //  16x16px 칸 가운데 한 점이라도 달라진 칸이 PageSwitchPercent(%) 이상이면 '통째로 바뀜'.
        //  글자 줄이 있는 칸이 바뀌므로 흰 바탕 글 화면끼리 바뀌어도 잡히고, 마우스를 올린 한 줄 정도(2~3%)는 잡히지 않는다.
        //  실측(2026-11-29, 엣지 1920x1080 사이트 33곳): 다른 사이트로 바뀜 26~84%(가운데 43%), 한 줄 강조 0~2%,
        //  가운데 400x300 펼침 메뉴 1~6%, 60px 스크롤 19~57% → 문턱 25%
        internal const int PageSwitchPercent = 25;
        private sealed class FrameThumb
        {
            internal int Generation;
            internal Size Size;
            internal int W, H;        // 점 개수(가로·세로)
            internal int[] Px;
        }
        private volatile FrameThumb scanThumb;     // 지금 읽는(또는 방금 읽은) 화면의 작은 그림
        private readonly object pageProbeLock = new object();
        private Bitmap pageProbeImage;

        private static unsafe FrameThumb MakeThumb(Bitmap image, int generation)
        {
            if (image == null || image.Width < 16 || image.Height < 16) return null;
            var area = new Rectangle(Point.Empty, image.Size);
            int w = image.Width / 4, h = image.Height / 4;
            var px = new int[w * h];
            BitmapData data = image.LockBits(area, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            try
            {
                for (int y = 0; y < h; y++)
                {
                    uint* row = (uint*)((byte*)data.Scan0 + (y * 4) * data.Stride);
                    int o = y * w;
                    for (int x = 0; x < w; x++) px[o + x] = (int)(row[x * 4] & 0x00ffffffu);
                }
            }
            finally { image.UnlockBits(data); }
            return new FrameThumb { Generation = generation, Size = image.Size, W = w, H = h, Px = px };
        }

        // 16x16px 칸(작은 그림 4x4 점) 가운데 달라진 칸의 비율(%)
        private static int ThumbChangedPercent(FrameThumb a, FrameThumb b)
        {
            if (a == null || b == null || a.W != b.W || a.H != b.H) return 0;
            int bw = a.W / 4, bh = a.H / 4;
            if (bw == 0 || bh == 0) return 0;
            int changed = 0;
            for (int by = 0; by < bh; by++)
                for (int bx = 0; bx < bw; bx++)
                {
                    bool diff = false;
                    for (int y = by * 4; y < by * 4 + 4 && !diff; y++)
                    {
                        int o = y * a.W + bx * 4;
                        for (int x = 0; x < 4; x++)
                        {
                            int p = a.Px[o + x], q = b.Px[o + x];
                            if (p == q) continue;
                            int d = Math.Abs((p >> 16 & 255) - (q >> 16 & 255)) + Math.Abs((p >> 8 & 255) - (q >> 8 & 255)) + Math.Abs((p & 255) - (q & 255));
                            if (d > 36) { diff = true; break; } // 아주 옅은 차이(부드러운 그림자·글꼴 다듬기 흔들림)는 무시
                        }
                    }
                    if (diff) changed++;
                }
            return (int)(changed * 100L / ((long)bw * bh));
        }

        // 화면을 한 장 찍어 '지금 읽는 화면'과 견준다(번역 창이 화면 찍기에서 빠져 있을 때만 쓴다). 약 10~20ms.
        //  generation 이 다르면(창을 바꿔 새로 읽는 중) 견줄 화면이 없으므로 false.
        internal bool ProbePageSwitch(Rectangle bounds, IntPtr targetWindow, bool preferWindowCapture, int generation)
        {
            FrameThumb basis = scanThumb;
            if (disposed || basis == null || basis.Generation != generation || basis.Size != bounds.Size) return false;
            if (!Monitor.TryEnter(pageProbeLock, 0)) return false;
            try
            {
                if (disposed) return false;
                ReadInto(ref pageProbeImage, bounds, targetWindow, preferWindowCapture);
                if (pageProbeImage == null) return false;
                FrameThumb now = MakeThumb(pageProbeImage, generation);
                return ThumbChangedPercent(basis, now) >= PageSwitchPercent;
            }
            catch { return false; }
            finally { Monitor.Exit(pageProbeLock); }
        }

        // 시험용: 두 그림이 통째로 바뀐 것으로 보이는가
        internal static int PageChangedPercentForTest(Bitmap a, Bitmap b)
        {
            return ThumbChangedPercent(MakeThumb(a, 0), MakeThumb(b, 0));
        }

        // 바뀐 띠가 화면의 25% 이상을 덮고, 지금 보이는 번역의 절반 이상이 그 띠에 걸리면 '통째로 바뀜'으로 본다.
        //  untouched = 바뀐 띠에 걸리지 않은 번역(그대로 둘 것)
        internal static bool IsPageSwitchChange(List<Rectangle> changes, Size screen, List<TextPatch> shown, out List<TextPatch> untouched)
        {
            untouched = null;
            if (changes == null || changes.Count == 0 || shown == null || shown.Count == 0) return false;
            long changedPx = 0;
            for (int i = 0; i < changes.Count; i++) changedPx += (long)changes[i].Width * changes[i].Height;
            long screenPx = Math.Max(1L, (long)screen.Width * screen.Height);
            if (changedPx * 100L < screenPx * 25L) return false;
            var keep = new List<TextPatch>(shown.Count);
            for (int i = 0; i < shown.Count; i++)
            {
                TextPatch p = shown[i];
                bool hit = false;
                for (int c = 0; c < changes.Count && !hit; c++) hit = changes[c].IntersectsWith(p.Area);
                if (!hit) keep.Add(p);
            }
            int stale = shown.Count - keep.Count;
            if (stale * 2 < shown.Count) return false;
            untouched = keep;
            return true;
        }

        // v6.0.4 보이던 번역의 절반 이상이 바뀐 자리에 걸리는가(쪽 바꾸기, 막대를 끌어 내려 보기).
        //  바탕이 비슷한 쪽끼리는 바뀐 넓이가 25% 에 못 미치고, 영역 번역은 위의 '통째로 바뀜'을 보지 않아 1단계 번역만 남았다.
        internal static bool ReplacesMostPatches(List<Rectangle> changes, List<TextPatch> shown)
        {
            if (changes == null || changes.Count == 0 || shown == null || shown.Count == 0) return false;
            int hit = 0;
            for (int i = 0; i < shown.Count; i++)
                for (int c = 0; c < changes.Count; c++)
                    if (changes[c].IntersectsWith(shown[i].Area)) { hit++; break; }
            return hit * 2 >= shown.Count;
        }

        internal static bool IsSignificantScreenChange(Bitmap previous, Bitmap current)
        {
            if (previous == null || current == null || previous.Size != current.Size) return false;
            List<Rectangle> bands = Capture.ChangedBands(previous, current);
            if (bands.Count == 0) return false;
            if (Capture.DetectVerticalScroll(previous, current, bands) != null) return true;
            long changedPx = 0;
            for (int i = 0; i < bands.Count; i++)
                changedPx += (long)bands[i].Width * bands[i].Height;
            long screenPx = Math.Max(1L, (long)current.Width * current.Height);
            return changedPx * 100L >= screenPx * 4L;
        }

        // Takes ownership of the captured bitmap and recycles buffers to avoid repeated LOH allocations.
        // Supports three user-selectable display modes:
        //   1) SinglePassFast (default): zero intermediate flicker, translates the entire screen in 1 pass.
        //   2) OverviewCardThenRefine: quickly summarizes top headings & key sentences into a floating card for Stage 1.
        //   3) ProgressiveStreaming: legacy cursor-priority progressive preview while remaining lines finish.
        // Stage 2 (IsStage2Refine=true) forces a clean full re-capture OCR + high-accuracy full-screen translation.
        internal TranslationFrame Translate(Bitmap image, TranslationOptions options, int generation,
            Action<TranslationFrame> preview, CancellationToken cancel)
        {
            // v5.3.41 읽는 동안 화면이 통째로 바뀌는지 견줄 수 있게, 읽기 시작한 화면의 작은 그림을 떠 둔다(약 1ms)
            try { scanThumb = MakeThumb(image, generation); }
            catch { scanThumb = null; }

            if (options != null && options.IsStage2Refine)
                return TranslateStage2Refine(image, options, generation, cancel);

            BackendConfig backend = options.Backend ?? new BackendConfig();
            string cacheNs = backend.CacheNamespace;
            bool isIde = PhraseBook.IsIdeProcess(options.ProcessName);
            bool singlePass = options.IsStage2Refine || options.DisplayMode == TranslationDisplayMode.SinglePassFast;
            bool overviewOnly = !options.IsStage2Refine && options.DisplayMode == TranslationDisplayMode.OverviewCardThenRefine;
            bool allowPreview = !singlePass && !overviewOnly && preview != null;
            bool draft = false;         // v5.3.44 이번 읽기가 초고속 개략 읽기인가
            bool draftPreview = false;  // 개략 읽기에서 번역이 되는 대로 화면에 먼저 띄울 것인가
            var draftWatch = System.Diagnostics.Stopwatch.StartNew();
            long draftFirstMs = -1;
            bool firstBatchForScreen = false;
            int myVersion;
            int uiaCount;
            int ocrCount;
            string[] pendingSnapshot;
            List<DetectedLine> overviewCandidates = null;
            var timer = new StepTimer();
            bool refinedLook = false;                  // v6.0.4 정밀 번역과 같은 모양으로 그릴 것인가
            bool smallChange = false;                  // v6.0.4 멈춘 화면의 작은 변화를 고치는 중인가
            bool resumed = false;                      // v6.0.4 예전에 못 옮기고 남은 줄만 마저 번역하는가
            List<TextPatch> shownBefore = null;        // v6.0.4 작은 변화가 생기기 전에 띄워 둔 번역

            lock (translateLock)
            {
                bool keptAsPrevious = false;
                try
                {
                    if (disposed || cancel.IsCancellationRequested) return null;
                    activeOcrMode = options.OcrMode;

                    var screen = new Rectangle(Point.Empty, image.Size);
                    bool reuse = !options.IsStage2Refine && previousImage != null && previousImage.Size == image.Size && previousGeneration == generation;
                    bool phrasesChanged = previousPhraseVersion != phraseBook.Version;
                    List<Rectangle> changes = reuse ? Capture.ChangedBands(previousImage, image) : new List<Rectangle> { screen };
                    List<DetectedLine> rereadScreen = null, rereadSidebar = null; // v6.0.4 작은 변화 자리를 다시 읽어 고친 줄들
                    int lookBefore = lastLookTick;
                    int lookTick = Environment.TickCount;
                    if (lookTick == 0) lookTick = 1;
                    lastLookTick = lookTick;

                    if (cancel.IsCancellationRequested) return null;

                    if (!reuse)
                    {
                        smallChanges.Clear();
                        typedPlaces.Clear();
                        SetJudged(null);
                    }
                    else if (changes.Count == 0) smallChanges.Settle();

                    // When the screen is already settled and the user enabled micro-change suppression, never let tiny hover/icon
                    // flicker (<1.5% of screen area with no vertical scroll) flash the stable translation.
                    // v6.0.4 예전에는 여기서 끝까지 무시해 한 줄만 바뀌면 옛 번역이 남았다. 이제는 바뀐 자리를 살펴본다(LookAtChanges).
                    //  색만 바뀐 자리(마우스 올림 강조)는 읽지 않고, 글자 모양이 바뀐 자리는 잠깐 멈춘 뒤 읽어 글이 정말 바뀌었을 때만 번역을 고친다.
                    //  (SmallChangeGate = 언제 읽을지, SmallChangeText = 정말 바뀌었는지, TypedPlaces = 글자를 입력하고 있는 자리)
                    if (reuse && !phrasesChanged && changes.Count > 0)
                    {
                        // 글은 그대로라고 이미 본 모습과 같은 자리는 뺀다
                        List<Rectangle> open = judgedImage == null ? changes : Common(changes, Capture.ChangedBands(judgedImage, image));
                        if (CanResumePending(backend) && (open.Count == 0 || (options.IgnoreMicroChanges && IsSmallChange(changes, image.Size) &&
                            Capture.DetectVerticalScroll(previousImage, image, changes) == null)))
                        {
                            // 번역기를 기다리다 멈춘 줄이 남아 있으면 그것부터 마저 번역한다(작은 변화는 다음 확인 때 본다)
                            changes = new List<Rectangle>();
                        }
                        else
                        {
                            ChangeLook look = LookAtChanges(image, options, changes, open, lookTick, lookBefore, timer, cancel);
                            if (look.Done)
                            {
                                keptAsPrevious = ReferenceEquals(judgedImage, image);
                                return null;
                            }
                            if (look.Recolor)
                            {
                                // 글은 그대로이고 넓은 자리의 바탕색만 크게 바뀌었다(고른 칸, 켜진 카드) → 읽지 않고 번역의 색만 맞춘다
                                typedPlaces.DropReplaced(previousImage, image, lookTick);
                                List<TextPatch> styled = BuildStyledPatches(image, ready, options.StyleMode, options.KeepRefinedLook);
                                if (look.Undecided != null) foreach (Rectangle band in look.Undecided) CopyArea(previousImage, image, band);
                                SetPrevious(image, generation);
                                colored = look.Undecided;
                                keptAsPrevious = true;
                                var recolored = new TranslationFrame(styled,
                                    reportedUnavailable, false, uiaLines != null ? uiaLines.Count : 0,
                                    (screenLines != null ? screenLines.Count : 0) + (sidebarLines != null ? sidebarLines.Count : 0),
                                    null, false, backend.ProviderTag);
                                recolored.KeepsRefinedLook = options.KeepRefinedLook;
                                recolored.SmallUpdate = true;
                                return timer.Stamp(recolored);
                            }
                            if (look.Fix)
                            {
                                smallChange = true;
                                changes = look.Changes;
                                rereadScreen = look.Screen;
                                rereadSidebar = look.Sidebar;
                                singlePass = !overviewOnly || options.KeepRefinedLook; // 한두 줄이므로 나눠 띄우지 않는다
                                allowPreview = false;
                                shownBefore = ready;
                                // '개략 요약 카드' 표시라도 정밀 번역까지 마친 화면이면, 카드로 되돌리지 않고 바뀐 줄만 고친다
                                if (options.KeepRefinedLook) overviewOnly = false;
                            }
                        }
                    }

                    LastScrollDeltaY = 0;

                    // v5.3.44 초고속 1단계: 화면을 통째로 새로 읽을 때만 개략 읽기를 쓴다 (조금 바뀐 띠는 예전처럼 정밀하게 읽는다)
                    draft = options.UltraFastDraft && !overviewOnly && changes.Count != 0 &&
                        (!reuse || CoversMostOfScreen(changes, screen));
                    draftPreview = draft && preview != null;
                    refinedLook = options.KeepRefinedLook && !draft;
                    bool draftFull = draft && reuse; // 같은 창에서 통째로 바뀜 → 옛 줄을 버리고 통째로 새로 읽는다

                    if (changes.Count != 0)
                    {
                        firstBatchForScreen = true;
                        bool mostReplaced = reuse && !smallChange && ReplacesMostPatches(changes, ready);
                        if (options.UseOfflineEngine &&
                            (backend.Mode == TranslationBackendMode.OfflineBergamot || backend.Mode == TranslationBackendMode.ArgosLocal))
                            offline.Prepare(backend.BergamotHighQuality, backend.Mode == TranslationBackendMode.ArgosLocal);

                        ScrollShift scroll = reuse ? Capture.DetectVerticalScroll(previousImage, image, changes) : null;
                        List<DetectedLine> baseScreen = reuse ? screenLines : null;
                        List<DetectedLine> baseSidebar = reuse ? sidebarLines : null;
                        List<DetectedLine> baseUia = reuse ? uiaLines : null;
                        List<Rectangle> ocrBands = changes;
                        List<TextPatch> pageKept;

                        if (scroll != null && scroll.DeltaY != 0)
                        {
                            LastScrollDeltaY = scroll.DeltaY;
                            // Immediately clear old Korean overlays inside the scrolled viewport (preserving only untouched
                            // fixed regions outside the viewport) and freshly recognize all newly positioned text.
                            baseScreen = RemoveLinesInArea(baseScreen, scroll.Viewport);
                            baseSidebar = RemoveLinesInArea(baseSidebar, scroll.Viewport);
                            baseUia = RemoveLinesInArea(baseUia, scroll.Viewport);

                            if (preview != null && !cancel.IsCancellationRequested)
                            {
                                List<TextPatch> keptReady;
                                List<DetectedLine> ignoredPending;
                                PrepareTranslationsFrom(image, options, cacheNs, baseScreen, baseSidebar, baseUia, false,
                                    out keptReady, out ignoredPending);
                                List<TextPatch> keptStyled = BuildStyledPatches(image, keptReady, options.StyleMode, refinedLook);
                                int preUia = baseUia != null ? baseUia.Count : 0;
                                int preOcr = (baseScreen != null ? baseScreen.Count : 0) + (baseSidebar != null ? baseSidebar.Count : 0);
                                var keptFrame = new TranslationFrame(keptStyled, false, true, preUia, preOcr);
                                keptFrame.KeepsRefinedLook = refinedLook;
                                preview(keptFrame);
                            }

                            ocrBands = BuildFreshScrollBands(scroll, changes);
                        }
                        else if (reuse && preview != null && !options.IsRegionCapture && !cancel.IsCancellationRequested &&
                            IsPageSwitchChange(changes, image.Size, ready, out pageKept))
                        {
                            // v5.3.41 같은 창 안에서 화면이 통째로 바뀜(탭 바꿈·페이지 넘김): 새 번역을 기다리지 않고
                            // 옛 번역을 먼저 서서히 지운다. 바뀌지 않은 자리(머리글·옆 메뉴 등)의 번역은 다시 띄운다.
                            List<TextPatch> keptStyled = BuildStyledPatches(image, pageKept, options.StyleMode, refinedLook);
                            var staleFrame = new TranslationFrame(keptStyled, false, true,
                                uiaLines != null ? uiaLines.Count : 0,
                                (screenLines != null ? screenLines.Count : 0) + (sidebarLines != null ? sidebarLines.Count : 0));
                            staleFrame.KeepsRefinedLook = refinedLook;
                            staleFrame.StaleClear = true;
                            preview(staleFrame);
                        }
                        else if (allowPreview && reuse && ready != null && ready.Count > 0 && !cancel.IsCancellationRequested)
                        {
                            // In streaming mode, immediately hide stale Korean patches inside changed bands before OCR runs.
                            var untouched = new List<TextPatch>(ready.Count);
                            bool anyRemoved = false;
                            for (int i = 0; i < ready.Count; i++)
                            {
                                TextPatch rp = ready[i];
                                if (changes.Any(c => c.IntersectsWith(rp.Area)))
                                    anyRemoved = true;
                                else
                                    untouched.Add(rp);
                            }
                            if (anyRemoved)
                            {
                                List<TextPatch> cleanStyled = BuildStyledPatches(image, untouched, options.StyleMode, refinedLook);
                                var cleanFrame = new TranslationFrame(cleanStyled, false, true,
                                    uiaLines != null ? uiaLines.Count : 0,
                                    (screenLines != null ? screenLines.Count : 0) + (sidebarLines != null ? sidebarLines.Count : 0));
                                cleanFrame.KeepsRefinedLook = refinedLook;
                                preview(cleanFrame);
                            }
                        }

                        if (cancel.IsCancellationRequested) return null;

                        // v6.0.4 바뀐 자리 밖의 화면 요소 글은 그대로 쓴다. 창이 답을 못 주거나 늦어도 이미 알던 글까지 잃지 않는다
                        //  (전에는 답이 늦으면 모두 버려, 단추·메뉴의 번역이 한꺼번에 사라졌다)
                        List<DetectedLine> nextUia = UiaOutside(baseUia, changes);
                        Task<List<DetectedLine>> uiaTask = null;
                        if (options.UseUiAutomation && options.TargetWindow != IntPtr.Zero)
                        {
                            long changedArea = 0;
                            foreach (Rectangle c in changes) changedArea += (long)c.Width * c.Height;
                            long screenArea = Math.Max(1L, (long)screen.Width * screen.Height);
                            bool needUiaRefresh = !reuse || baseUia == null || scroll != null || smallChange ||
                                changedArea * 12 >= screenArea ||
                                (DateTime.UtcNow - lastUiaRefreshUtc).TotalMilliseconds >= 750;
                            if (needUiaRefresh)
                            {
                                IntPtr uiaHwnd = options.TargetWindow;
                                Rectangle uiaBounds = options.WindowBounds;
                                uiaTask = UiAutomationReader.Start(uiaHwnd, uiaBounds, cancel);
                                // Give native/browser UIA up to 90ms so UIA boxes can populate skipBoxes and skip redundant OCR Rec
                                // on full-screen windows; slower apps continue UIA in parallel behind OCR.
                                timer.Start();
                                // 개략 읽기: Tesseract 는 UIA 상자를 읽기에 쓰지 않으므로 기다리지 않고 바로 읽기 시작한다(UIA 는 그동안 뒤에서 읽음)
                                int uiaWaitMs = !draft ? 90 : (activeOcrMode == OcrEngineMode.PaddleXLocal ? 30 : 0);
                                try { uiaTask.Wait(uiaWaitMs, cancel); }
                                catch (OperationCanceledException) { return null; }
                                catch { }
                                timer.Uia += timer.Stop();
                                if (uiaTask.IsCompleted)
                                {
                                    if (!uiaTask.IsFaulted && !uiaTask.IsCanceled && uiaTask.Result != null)
                                    {
                                        nextUia = uiaTask.Result;
                                        lastUiaRefreshUtc = DateTime.UtcNow;
                                    }
                                    uiaTask = null;
                                }
                            }
                        }
                        else
                        {
                            nextUia = null;
                        }

                        if (cancel.IsCancellationRequested) return null;

                        // Progressive streaming preview callback (enabled ONLY in ProgressiveStreaming mode so
                        // SinglePassFast and Stage 2 Refine present cleanly once with zero flickering).
                        var partialImageLock = new object();
                        Task partialPreviewTask = null;
                        Action<List<DetectedLine>> onPartialOcr = null;
                        if ((allowPreview || draftPreview) && activeOcrMode == OcrEngineMode.PaddleXLocal)
                        {
                            List<DetectedLine> earlyUiaRef = nextUia;
                            bool partialLook = refinedLook;
                            onPartialOcr = delegate(List<DetectedLine> partialLines)
                            {
                                if (cancel.IsCancellationRequested || partialLines == null || partialLines.Count == 0) return;
                                partialPreviewTask = Task.Run(delegate
                                {
                                    try
                                    {
                                        if (cancel.IsCancellationRequested) return;
                                        List<TextPatch> pReady;
                                        List<DetectedLine> pPending;
                                        lock (partialImageLock)
                                        {
                                            if (cancel.IsCancellationRequested) return;
                                            PrepareTranslationsFrom(image, options, cacheNs, partialLines, null, earlyUiaRef, false,
                                                out pReady, out pPending);
                                        }
                                        if (pPending.Count > 0 && options.UseOfflineEngine && !cancel.IsCancellationRequested &&
                                            (backend.Mode == TranslationBackendMode.ArgosLocal || backend.Mode == TranslationBackendMode.OfflineBergamot))
                                        {
                                            string usedProv;
                                            string[] batch = pPending.Select(p => p.Text).ToArray();
                                            offline.Translate(batch, backend, isIde, true, cancel, out usedProv, false);
                                            if (!cancel.IsCancellationRequested)
                                            {
                                                for (int pi = 0; pi < pPending.Count; pi++)
                                                {
                                                    string ko;
                                                    if (offline.TryGetCached(pPending[pi].Text, cacheNs, out ko))
                                                        AddTranslation(pReady, pPending[pi], ko, usedProv, false);
                                                }
                                            }
                                        }
                                        if (pReady.Count > 0 && !cancel.IsCancellationRequested)
                                        {
                                            List<TextPatch> styledPartial;
                                            lock (partialImageLock)
                                            {
                                                if (cancel.IsCancellationRequested) return;
                                                styledPartial = BuildStyledPatches(image, pReady, options.StyleMode, partialLook);
                                            }
                                            var partialFrame = new TranslationFrame(styledPartial, false, true,
                                                earlyUiaRef != null ? earlyUiaRef.Count : 0, partialLines.Count);
                                            partialFrame.KeepsRefinedLook = partialLook;
                                            preview(partialFrame);
                                        }
                                    }
                                    catch { }
                                });
                            };
                        }

                        List<DetectedLine> nextScreen;
                        List<DetectedLine> nextSidebar;
                        ReportStep(false, StepReading);
                        rereadMsAcc = 0; rereadWallAcc = 0; buttonMsAcc = 0;
                        timer.Start();
                        if (draftFull)
                        {
                            baseScreen = null;
                            baseSidebar = null;
                            ocrBands = new List<Rectangle> { screen };
                        }
                        if (smallChange)
                        {
                            nextScreen = rereadScreen; // 위에서 이미 읽었다
                            nextSidebar = rereadSidebar;
                        }
                        else
                        {
                            draftRead = draft;
                            try
                            {
                                RefreshRecognitionFrom(image, ocrBands, reuse && !draftFull, scroll != null && !draftFull, baseScreen, baseSidebar, nextUia,
                                    options.IsRegionCapture, options.ProcessName, options.FocusPoint.Y, onPartialOcr, cancel,
                                    out nextScreen, out nextSidebar);
                            }
                            finally { draftRead = false; }
                        }
                        long readAll = timer.Stop();
                        timer.Reread += rereadWallAcc; timer.Button += buttonMsAcc;
                        timer.Ocr += Math.Max(0, readAll - rereadWallAcc - buttonMsAcc);

                        if (partialPreviewTask != null)
                        {
                            try { partialPreviewTask.Wait(1500, cancel); }
                            catch { }
                        }

                        if (uiaTask != null)
                        {
                            timer.Start();
                            try
                            {
                                // 개략 읽기: 느린 앱의 UIA 를 끝없이 기다리지 않는다(0.12초까지). 못 받은 UIA 글자는 2단계가 읽는다.
                                // v6.0.4 보통 읽기도 응답 없는 앱을 끝없이 기다리지 않는다(예전에는 25초까지 멈췄다)
                                uiaTask.Wait(draft ? 120 : UiAutomationReader.LateWaitMs, cancel);
                                if (uiaTask.IsCompleted && !uiaTask.IsFaulted && !uiaTask.IsCanceled && uiaTask.Result != null)
                                {
                                    nextUia = uiaTask.Result;
                                    lastUiaRefreshUtc = DateTime.UtcNow;
                                }
                            }
                            catch (OperationCanceledException) { return null; }
                            catch { }
                            timer.Uia += timer.Stop();
                        }

                        if (cancel.IsCancellationRequested) return null;

                        // v6.0.0 자리로 묻기: 읽은 줄의 자리마다 그 창의 프로그램이 가진 진짜 글을 물어 정확한 글로 바꾼다(브라우저류 창).
                        // 이미 물어본 줄은 다시 묻지 않고, 시간 한도를 넘으면 남은 줄은 읽은 글 그대로 둔다.
                        if (!smallChange && options.UseUiAutomation && options.TargetWindow != IntPtr.Zero && nextScreen != null && nextScreen.Count > 0)
                        {
                            timer.Start();
                            nextScreen = PointSnapReader.Snap(options.TargetWindow, options.WindowBounds, image, nextScreen, draft ? PointSnapReader.DraftBudget(readAll) : 600, cancel);
                            timer.Uia += timer.Stop();
                            if (cancel.IsCancellationRequested) return null;
                        }

                        // v6.0.4 글자를 입력하고 있는 자리는 번역으로 덮지 않는다(입력한 글이 그대로 보이게)
                        if (reuse) typedPlaces.DropReplaced(previousImage, image, lookTick);
                        List<Rectangle> typedAreas = typedPlaces.Areas();
                        if (typedAreas.Count > 0)
                        {
                            nextScreen = RemoveLinesTouching(nextScreen, typedAreas);
                            nextSidebar = RemoveLinesTouching(nextSidebar, typedAreas);
                            nextUia = RemoveLinesTouching(nextUia, typedAreas);
                        }

                        // Commit updated lines and previousImage atomically so cancelled rapid scrolls never double-shift.
                        screenLines = nextScreen;
                        sidebarLines = nextSidebar;
                        uiaLines = nextUia;
                        if (!smallChange)
                        {
                            linesOcrMode = options.OcrMode;
                            smallChanges.Settle();
                        }
                        // 개략 읽기였으면 2단계가 화면을 통째로 다시 읽게 표시한다. 정밀하게 통째로 읽었으면 표시를 지운다.
                        if (draft) draftPending = true;
                        else if (!reuse) draftPending = false;
                        if (mostReplaced) refineStale = true;
                        else if (!reuse) refineStale = false;

                        timer.Start();
                        PrepareTranslationsFrom(image, options, cacheNs, screenLines, sidebarLines, uiaLines, !overviewOnly, out ready, out pending);
                        timer.Prepare += timer.Stop();
                        SetPrevious(image, generation);
                        keptAsPrevious = true;
                        previousPhraseVersion = phraseBook.Version;

                        // v6.0.4 다시 읽었지만 띄울 번역은 그대로다(초 단위 시계 등) → 화면을 다시 그리지 않는다
                        if (smallChange && pending.Count == 0 && SamePatches(shownBefore, ready))
                        {
                            ready = shownBefore ?? ready;
                            smallChanges.MarkRead(false);
                            return null;
                        }
                    }
                    else if (phrasesChanged && previousImage != null)
                    {
                        PrepareTranslationsFrom(previousImage, options, cacheNs, screenLines, sidebarLines, uiaLines, !overviewOnly, out ready, out pending);
                        previousPhraseVersion = phraseBook.Version;
                    }
                    else if (!CanResumePending(backend))
                    {
                        return null;
                    }
                    else
                    {
                        resumed = true;
                        if (options.KeepRefinedLook && overviewOnly) { overviewOnly = false; singlePass = true; }
                    }

                    if (cancel.IsCancellationRequested) return null;

                    Bitmap activeImage = previousImage ?? image;
                    uiaCount = uiaLines != null ? uiaLines.Count : 0;
                    ocrCount = (screenLines != null ? screenLines.Count : 0) + (sidebarLines != null ? sidebarLines.Count : 0);

                    if (overviewOnly)
                    {
                        overviewCandidates = PickOverviewHighlights(screenLines, sidebarLines, uiaLines, options.SkipCodeAndKorean);
                        // Clear pending after queuing overview highlights so subsequent 150ms OnTick polls see an idle frame
                        // and allow dwellRefineTimer to fire cleanly for Stage 2 full translation.
                        if (pending != null) pending.Clear();
                        myVersion = ++recognitionVersion;
                        pendingSnapshot = overviewCandidates.Select(item => item.Text).ToArray();
                    }
                    else
                    {
                        bool externalReady = backend.Mode != TranslationBackendMode.OfflineBergamot &&
                            backend.Mode != TranslationBackendMode.ArgosLocal &&
                            TranslationBackends.IsConfigured(backend);
                        reportedUnavailable = options.UseOfflineEngine && !externalReady && offline.Unavailable;
                        if (pending.Count == 0 || reportedUnavailable)
                        {
                            ReportStep(false, StepFitting);
                            timer.Start();
                            List<TextPatch> finalPatches = BuildStyledPatches(activeImage, ready, options.StyleMode, refinedLook);
                            timer.Style += timer.Stop();
                            var readyFrame = new TranslationFrame(finalPatches, reportedUnavailable, false, uiaCount, ocrCount,
                                null, options.IsStage2Refine, backend.ProviderTag);
                            readyFrame.KeepsRefinedLook = refinedLook;
                            readyFrame.SmallUpdate = smallChange;
                            if (smallChange) smallChanges.MarkRead(true);
                            readyFrame.IsDraft = draft;
                            if (draft) LastDraftFirstMs = draftWatch.ElapsedMilliseconds;
                            return timer.Stamp(readyFrame);
                        }

                        // Push an immediate dictionary/cache preview ONLY in ProgressiveStreaming mode.
                        if (allowPreview && (changes.Count > 0 || phrasesChanged) && !cancel.IsCancellationRequested)
                        {
                            List<TextPatch> previewPatches = BuildStyledPatches(activeImage, ready, options.StyleMode, refinedLook);
                            var previewFrame = new TranslationFrame(previewPatches, false, true, uiaCount, ocrCount);
                            previewFrame.KeepsRefinedLook = refinedLook;
                            preview(previewFrame);
                        }
                        // v5.3.44 개략 읽기: 사전·번역 기억으로 이미 아는 글은 번역기를 기다리지 않고 바로 띄운다
                        else if (draftPreview && ready.Count > 0 && !cancel.IsCancellationRequested)
                        {
                            List<TextPatch> previewPatches = BuildStyledPatches(activeImage, ready, options.StyleMode);
                            var knownFrame = new TranslationFrame(previewPatches, false, true, uiaCount, ocrCount);
                            knownFrame.IsDraft = true;
                            draftFirstMs = draftWatch.ElapsedMilliseconds;
                            preview(knownFrame);
                        }

                        myVersion = ++recognitionVersion;
                        pendingSnapshot = pending.Select(item => item.Text).ToArray();
                    }
                }
                finally
                {
                    if (!keptAsPrevious && !ReferenceEquals(previousImage, image))
                        ReturnSpareBuffer(image);
                }
            }

            // Phase 2: Execute sentence engine translation OUTSIDE translateLock so new screen changes can preempt immediately.
            string usedProvider = backend.ProviderTag;
            string usedCacheNs = cacheNs;
            bool engineUnavail = false;
            if (pendingSnapshot != null && pendingSnapshot.Length > 0 && options.UseOfflineEngine)
            {
                engineWaitStartTick = Environment.TickCount;
                waitingOnEngine = true;
                ReportStep(false, StepTranslating);
                timer.Start();
                // v5.3.44 개략 읽기: 작은 묶음으로 나눠 번역하고, 묶음이 끝날 때마다 그때까지 된 번역을 화면에 먼저 띄운다
                Action<string, string> chunkStored = null;
                if (draftPreview && pendingSnapshot.Length > DraftChunkSize)
                {
                    int shownVersion = myVersion;
                    int shownUia = uiaCount, shownOcr = ocrCount;
                    long lastPreviewMs = -DraftPreviewGapMs;
                    chunkStored = delegate(string ns, string prov)
                    {
                        if (cancel.IsCancellationRequested) return;
                        long nowMs = draftWatch.ElapsedMilliseconds;
                        if (nowMs - lastPreviewMs < DraftPreviewGapMs) return;
                        List<TextPatch> styledSoFar;
                        lock (translateLock)
                        {
                            if (disposed || shownVersion != recognitionVersion || previousImage == null || pending == null) return;
                            int before = pending.Count;
                            pending.RemoveAll(passage =>
                            {
                                string korean;
                                if (!offline.TryGetCached(passage.Text, ns, out korean)) return false;
                                AddTranslation(ready, passage, korean, prov, true);
                                return true;
                            });
                            if (pending.Count == before) return;
                            styledSoFar = BuildStyledPatches(previousImage, ready, options.StyleMode);
                        }
                        lastPreviewMs = nowMs;
                        if (draftFirstMs < 0) draftFirstMs = nowMs;
                        var soFar = new TranslationFrame(styledSoFar, false, true, shownUia, shownOcr);
                        soFar.IsDraft = true;
                        preview(soFar);
                    };
                }
                try
                {
                    engineUnavail = offline.Translate(pendingSnapshot, backend, null, isIde,
                        firstBatchForScreen, cancel, out usedProvider, out usedCacheNs, singlePass || overviewOnly, false,
                        draft ? DraftChunkSize : 0, chunkStored);
                }
                finally
                {
                    waitingOnEngine = false;
                    timer.Engine += timer.Stop();
                }
            }

            if (cancel.IsCancellationRequested) return null;

            // Overview-card mode returns a clean 3-5 line Korean summary without covering the page.
            if (overviewOnly)
            {
                if (smallChange)
                    lock (translateLock) smallChanges.MarkRead(true);
                string summary = BuildOverviewSummaryText(overviewCandidates, options, usedCacheNs);
                return new TranslationFrame(new List<TextPatch>(), engineUnavail, false, uiaCount, ocrCount,
                    summary, false, usedProvider, usedCacheNs);
            }

            // Phase 3: Merge newly cached translations into ready if no newer screen frame superseded us.
            lock (translateLock)
            {
                if (disposed || cancel.IsCancellationRequested || myVersion != recognitionVersion || previousImage == null)
                    return null;

                reportedUnavailable = engineUnavail;
                int leftBefore = pending.Count;
                pending.RemoveAll(passage =>
                {
                    string korean;
                    if (!offline.TryGetCached(passage.Text, usedCacheNs, out korean)) return false;
                    AddTranslation(ready, passage, korean, usedProvider, true);
                    return true;
                });
                // v6.0.4 번역기가 아직 쉬는 중이라 하나도 더 옮기지 못했으면 같은 화면을 다시 띄우지 않는다
                if (engineUnavail && resumed && pending.Count == leftBefore) return null;
                // In single-pass / Stage 2 mode, clear any remaining untranslatable outliers so the 150ms timer
                // does not endlessly retry this frame and reset dwellRefineTimer.
                // v6.0.4 번역기가 잠깐 멈춰서 못 옮긴 줄은 남겨 둔다. 번역기가 돌아오면(15초 뒤 다시 시도) 마저 번역한다.
                //  예전에는 여기서 지워, 화면이 바뀔 때까지 그 줄들이 영어로 남았다.
                if (singlePass && !engineUnavail) pending.Clear();
                // v6.0.4 차례로 옮기는 방식에서 하나도 더 옮기지 못했으면(번역할 수 없는 줄) 같은 줄을 0.15초마다 되풀이해 묻지 않는다
                else if (!singlePass && !engineUnavail && leftBefore > 0 && pending.Count == leftBefore)
                    pending.RemoveRange(0, Math.Min(pending.Count, FirstStuckBatch));
                if (smallChange)
                {
                    bool same = SamePatches(shownBefore, ready);
                    smallChanges.MarkRead(!same);
                    if (same) return null;
                }
                ReportStep(false, StepFitting);
                timer.Start();
                List<TextPatch> styledFinal = BuildStyledPatches(previousImage, ready, options.StyleMode, refinedLook);
                timer.Style += timer.Stop();
                bool moreLeft = !singlePass && pending.Count != 0 && !reportedUnavailable;
                var finalFrame = new TranslationFrame(styledFinal, reportedUnavailable, moreLeft, uiaCount, ocrCount,
                    null, options.IsStage2Refine, usedProvider, usedCacheNs);
                finalFrame.KeepsRefinedLook = refinedLook;
                finalFrame.SmallUpdate = smallChange || (resumed && refinedLook);
                finalFrame.IsDraft = draft;
                if (draft) LastDraftFirstMs = draftFirstMs >= 0 ? draftFirstMs : draftWatch.ElapsedMilliseconds;
                return timer.Stamp(finalFrame);
            }
        }

        // Isolated Stage 2 dwell refinement:
        // - Reuses Stage 1's exact screenLines/uiaLines with 0ms OCR & 0px box shift when pixels did not change.
        // - Never mutates shared Stage 1 ready/pending/previousImage while in flight, so cancelling Stage 2
        //   never corrupts Stage 1 state or causes a Stage 1 <-> Stage 2 flicker loop.
        // - Preserves Stage 1 cached translations for any passage omitted or left in English by the Stage 2 engine.
        private TranslationFrame TranslateStage2Refine(Bitmap image, TranslationOptions options, int generation, CancellationToken cancel)
        {
            BackendConfig primary = PickActiveStage2Backend(options);
            string primaryNs = primary.CacheNamespace;
            bool isIde = PhraseBook.IsIdeProcess(options.ProcessName);
            var timer = new StepTimer();

            List<DetectedLine> s2Screen;
            List<DetectedLine> s2Sidebar;
            List<DetectedLine> s2Uia;
            List<TextPatch> s2Ready;
            List<DetectedLine> s2Pending;
            string[] pendingSnapshot;
            bool reusedGeometry = false;
            int myVersion;
            int uiaCount;
            int ocrCount;
            bool keptAsPrevious = false;

            try
            {
                lock (translateLock)
                {
                    if (disposed || cancel.IsCancellationRequested) return null;
                    activeOcrMode = options.OcrMode;

                    var screen = new Rectangle(Point.Empty, image.Size);
                    bool canCompare = previousImage != null && previousImage.Size == image.Size &&
                        previousGeneration == generation && screenLines != null;
                    List<Rectangle> changes = canCompare
                        ? Capture.ChangedBands(previousImage, image)
                        : new List<Rectangle> { screen };

                    if (cancel.IsCancellationRequested) return null;

                    // 고정밀 모델(tessdata\best)이 있으면 화면이 그대로여도 2단계에서 한 번 더 정밀하게 읽는다
                    bool bestPass = options.OcrMode != OcrEngineMode.PaddleXLocal && BestOcrAvailable && bestOcrStage2 && !preciseRead;

                    // v5.3.44 1단계가 개략 읽기였으면(draftPending) 화면이 그대로여도 통째로 정밀하게 다시 읽는다
                    // v5.3.45 2단계 글자 읽기 엔진을 따로 골랐으면(1단계가 읽은 엔진과 다르면) 그 엔진으로 통째로 다시 읽는다
                    bool engineSwitch = linesOcrMode != options.OcrMode;
                    // v6.0.4 색만 바뀐 화면(마우스를 올려 둔 줄)도 글은 그대로다
                    bool sameText = canCompare && (changes.Count == 0 ||
                        (judgedImage != null && Capture.ChangedBands(judgedImage, image).Count == 0));
                    if (sameText && !bestPass && !draftPending && !engineSwitch)
                    {
                        reusedGeometry = true;
                        s2Screen = screenLines;
                        s2Sidebar = sidebarLines;
                        s2Uia = uiaLines;
                    }
                    else
                    {
                        List<DetectedLine> nextUia = null;
                        Task<List<DetectedLine>> uiaTask = null;
                        if (options.UseUiAutomation && options.TargetWindow != IntPtr.Zero)
                        {
                            IntPtr uiaHwnd = options.TargetWindow;
                            Rectangle uiaBounds = options.WindowBounds;
                            uiaTask = UiAutomationReader.Start(uiaHwnd, uiaBounds, cancel);
                            try { uiaTask.Wait(35, cancel); }
                            catch (OperationCanceledException) { return null; }
                            catch { }
                            if (uiaTask.IsCompleted)
                            {
                                if (!uiaTask.IsFaulted && !uiaTask.IsCanceled) nextUia = uiaTask.Result;
                                uiaTask = null;
                            }
                        }

                        if (cancel.IsCancellationRequested) return null;

                        useBestOcr = bestPass;
                        ReportStep(true, StepReReading);
                        rereadMsAcc = 0; rereadWallAcc = 0; buttonMsAcc = 0;
                        timer.Start();
                        try
                        {
                            RefreshRecognitionFrom(image, new List<Rectangle> { screen }, false, false, null, null, nextUia,
                                options.IsRegionCapture, options.ProcessName, options.FocusPoint.Y, null, cancel,
                                out s2Screen, out s2Sidebar);
                        }
                        finally
                        {
                            useBestOcr = false;
                            long readAll2 = timer.Stop();
                            timer.Reread += rereadWallAcc; timer.Button += buttonMsAcc;
                            timer.Ocr += Math.Max(0, readAll2 - rereadWallAcc - buttonMsAcc);
                        }

                        if (uiaTask != null)
                        {
                            timer.Start();
                            try
                            {
                                if (uiaTask.Wait(UiAutomationReader.LateWaitMs, cancel) && !uiaTask.IsFaulted && !uiaTask.IsCanceled) nextUia = uiaTask.Result;
                            }
                            catch (OperationCanceledException) { return null; }
                            catch { }
                            timer.Uia += timer.Stop();
                        }
                        // v6.0.4 창이 답을 못 주었으면 바뀌지 않은 자리의 화면 요소 글은 1단계 것을 그대로 쓴다
                        s2Uia = nextUia ?? (canCompare ? UiaOutside(uiaLines, changes) : null);
                    }

                    if (cancel.IsCancellationRequested) return null;

                    // v6.0.0 자리로 묻기(2단계 정밀 읽기 결과에도 같은 방법)
                    if (options.UseUiAutomation && options.TargetWindow != IntPtr.Zero && s2Screen != null && s2Screen.Count > 0)
                    {
                        timer.Start();
                        s2Screen = PointSnapReader.Snap(options.TargetWindow, options.WindowBounds, image, s2Screen, 600, cancel);
                        timer.Uia += timer.Stop();
                        if (cancel.IsCancellationRequested) return null;
                    }

                    // v6.0.4 입력하고 있는 글은 정밀 번역으로도 덮지 않는다
                    if (canCompare && !reusedGeometry)
                    {
                        List<Rectangle> typedAreas = typedPlaces.StillThere(previousImage, image);
                        if (typedAreas.Count > 0)
                        {
                            s2Screen = RemoveLinesTouching(s2Screen, typedAreas);
                            s2Sidebar = RemoveLinesTouching(s2Sidebar, typedAreas);
                            s2Uia = RemoveLinesTouching(s2Uia, typedAreas);
                        }
                    }

                    timer.Start();
                    PrepareTranslationsFrom(image, options, primaryNs, s2Screen, s2Sidebar, s2Uia, false, out s2Ready, out s2Pending);
                    timer.Prepare += timer.Stop();
                    myVersion = recognitionVersion;
                    uiaCount = s2Uia != null ? s2Uia.Count : 0;
                    ocrCount = (s2Screen != null ? s2Screen.Count : 0) + (s2Sidebar != null ? s2Sidebar.Count : 0);
                    pendingSnapshot = s2Pending.Select(item => item.Text).ToArray();
                }

                // Phase 2: Translate outside translateLock using full Stage 2 candidate chain (with offline HQ fallback).
                string usedProvider = primary.ProviderTag;
                string usedCacheNs = primaryNs;
                bool engineUnavail = false;
                if (pendingSnapshot.Length > 0 && options.UseOfflineEngine)
                {
                    engineWaitStartTick = Environment.TickCount;
                    waitingOnEngine = true;
                    ReportStep(true, StepRefining);
                    timer.Start();
                    try
                    {
                        engineUnavail = offline.Translate(pendingSnapshot, primary, options.Stage2Candidates, isIde,
                            true, cancel, out usedProvider, out usedCacheNs, true, true);
                    }
                    finally
                    {
                        waitingOnEngine = false;
                        timer.Engine += timer.Stop();
                    }
                }

                if (cancel.IsCancellationRequested) return null;

                // Phase 3: Non-destructive merge & atomic commit only if no newer scroll/frame superseded us.
                lock (translateLock)
                {
                    if (disposed || cancel.IsCancellationRequested || myVersion != recognitionVersion)
                        return null;
                    if (reusedGeometry && (previousImage == null || previousGeneration != generation))
                        return null;

                    string fallbackNs = options.FallbackStage1CacheNs;
                    var untranslated = new List<DetectedLine>();
                    for (int i = 0; i < s2Pending.Count; i++)
                    {
                        DetectedLine passage = s2Pending[i];
                        string korean;
                        if (offline.TryGetCached(passage.Text, usedCacheNs, out korean) && TextFilters.HasKoreanChars(korean))
                        {
                            AddTranslation(s2Ready, passage, korean, usedProvider, true);
                        }
                        else if (!string.IsNullOrEmpty(fallbackNs) && !string.Equals(fallbackNs, usedCacheNs, StringComparison.Ordinal) &&
                            offline.TryGetCached(passage.Text, fallbackNs, out korean) && TextFilters.HasKoreanChars(korean))
                        {
                            AddTranslation(s2Ready, passage, korean, "1단계유지", false);
                        }
                        else if (offline.TryGetCached(passage.Text, "argos", out korean) && TextFilters.HasKoreanChars(korean))
                        {
                            AddTranslation(s2Ready, passage, korean, "1단계유지", false);
                        }
                        else if (offline.TryGetCached(passage.Text, "", out korean) && TextFilters.HasKoreanChars(korean))
                        {
                            AddTranslation(s2Ready, passage, korean, "1단계유지", false);
                        }
                        else untranslated.Add(passage);
                    }

                    if (!reusedGeometry)
                    {
                        draftPending = false; // 정밀하게 통째로 다시 읽은 줄로 바뀜
                        linesOcrMode = options.OcrMode;
                        screenLines = s2Screen;
                        sidebarLines = s2Sidebar;
                        uiaLines = s2Uia;
                        if (previousImage == null || previousImage.Size != image.Size || previousGeneration != generation) typedPlaces.Clear();
                        else typedPlaces.DropReplaced(previousImage, image, 0);
                        SetPrevious(image, generation);
                        keptAsPrevious = true;
                    }

                    ready = s2Ready;
                    refineStale = false;
                    // v6.0.4 번역기가 잠깐 멈춰서 못 옮긴 줄은 남겨 둔다. 번역기가 돌아오면 1단계 길로 마저 번역한다(CanResumePending).
                    pending = engineUnavail ? untranslated : new List<DetectedLine>();
                    reportedUnavailable = engineUnavail;
                    smallChanges.Settle();

                    Bitmap styleSource = previousImage ?? image;
                    ReportStep(true, StepFitting);
                    timer.Start();
                    List<TextPatch> styledFinal = BuildStyledPatches(styleSource, ready, options.StyleMode, true);
                    timer.Style += timer.Stop();
                    return timer.Stamp(new TranslationFrame(styledFinal, reportedUnavailable, false, uiaCount, ocrCount,
                        null, true, usedProvider, usedCacheNs));
                }
            }
            finally
            {
                if (!keptAsPrevious)
                {
                    lock (translateLock)
                    {
                        if (!ReferenceEquals(previousImage, image)) ReturnSpareBuffer(image);
                    }
                }
            }
        }

        private BackendConfig PickActiveStage2Backend(TranslationOptions options)
        {
            if (options != null && options.Stage2Candidates != null && options.Stage2Candidates.Count > 0)
            {
                for (int i = 0; i < options.Stage2Candidates.Count; i++)
                {
                    BackendConfig c = options.Stage2Candidates[i];
                    if (c == null) continue;
                    bool isLocal = c.Mode == TranslationBackendMode.OfflineBergamot || c.Mode == TranslationBackendMode.ArgosLocal;
                    if (isLocal || (TranslationBackends.IsConfigured(c) && !offline.IsRemoteBackedOff(c.Mode)))
                        return c;
                }
                return options.Stage2Candidates[options.Stage2Candidates.Count - 1];
            }
            return options != null && options.Backend != null ? options.Backend : new BackendConfig();
        }

        private List<DetectedLine> PickOverviewHighlights(List<DetectedLine> srcScreen, List<DetectedLine> srcSidebar,
            List<DetectedLine> srcUia, bool skipCodeAndKorean)
        {
            var merged = new List<DetectedLine>();
            if (srcScreen != null) merged.AddRange(srcScreen);
            if (srcUia != null) merged.AddRange(srcUia);
            if (merged.Count == 0 && srcSidebar != null) merged.AddRange(srcSidebar);

            var passages = TextFilters.FindPassages(merged, new List<TextPatch>(), skipCodeAndKorean, Point.Empty);
            if (passages.Count == 0) return new List<DetectedLine>();

            // Score by visual prominence (top headings + substantial lead sentences near top of screen).
            var ranked = passages
                .Where(p => p.Text.Length >= 8)
                .OrderByDescending(p => (p.Area.Height >= 22 ? 60 : 0) + Math.Min(50, p.Text.Length / 3) - (p.Area.Top / 25))
                .Take(5)
                .OrderBy(p => p.Area.Top)
                .ThenBy(p => p.Area.Left)
                .ToList();
            return ranked;
        }

        private string BuildOverviewSummaryText(List<DetectedLine> highlights, TranslationOptions options, string cacheNs)
        {
            if (highlights == null || highlights.Count == 0) return "";
            string refineNs = options.PreferredRefineCacheBackend != null
                ? options.PreferredRefineCacheBackend.CacheNamespace
                : null;
            var sb = new System.Text.StringBuilder();
            int added = 0;
            for (int i = 0; i < highlights.Count && added < 4; i++)
            {
                string src = highlights[i].Text;
                string ko = null;
                if (!string.IsNullOrEmpty(refineNs))
                    offline.TryGetCached(src, refineNs, out ko);
                if (string.IsNullOrEmpty(ko))
                    phraseBook.TryTranslateLabel(src, options.ProcessName, out ko);
                if (string.IsNullOrEmpty(ko))
                    offline.TryGetCached(src, cacheNs, out ko);
                if (string.IsNullOrWhiteSpace(ko)) continue;

                string line = ko.Trim();
                if (line.Length > 110) line = line.Substring(0, 107) + "...";
                if (added > 0) sb.AppendLine();
                sb.Append("• ").Append(line);
                added++;
            }
            return sb.ToString();
        }

        private static List<DetectedLine> RemoveLinesInArea(List<DetectedLine> lines, Rectangle viewport)
        {
            if (lines == null) return null;
            var kept = new List<DetectedLine>(lines.Count);
            for (int i = 0; i < lines.Count; i++)
            {
                DetectedLine line = lines[i];
                int cx = line.Area.Left + line.Area.Width / 2;
                int cy = line.Area.Top + line.Area.Height / 2;
                if (!viewport.Contains(cx, cy))
                    kept.Add(line);
            }
            return kept;
        }

        // ── v6.0.4 멈춘 화면의 작은 변화 ──

        // 한두 군데가 화면의 1.5% 미만으로 바뀌었는가 (마우스 올림 강조, 돌아가는 표시, 한 줄만 바뀐 글)
        internal static bool IsSmallChange(List<Rectangle> changes, Size screen)
        {
            if (changes == null || changes.Count == 0 || changes.Count > 2) return false;
            long changedPx = 0;
            for (int i = 0; i < changes.Count; i++) changedPx += (long)changes[i].Width * changes[i].Height;
            long screenPx = Math.Max(1L, (long)screen.Width * screen.Height);
            return changedPx * 1000L < screenPx * 15L;
        }

        // 번역하지 못하고 남은 줄을 지금 마저 번역할 수 있는가 (translateLock 안에서 부른다)
        private bool CanResumePending(BackendConfig backend)
        {
            if (pending == null || pending.Count == 0) return false;
            if (!reportedUnavailable || !offline.Unavailable) return true;
            return backend.Mode != TranslationBackendMode.OfflineBergamot && backend.Mode != TranslationBackendMode.ArgosLocal &&
                TranslationBackends.IsConfigured(backend) && !offline.IsRemoteBackedOff(backend.Mode);
        }

        // 바뀐 자리를 살펴보고 정한 할 일. 아무것도 켜지지 않았으면 보통 때처럼 바뀐 자리를 모두 읽는다
        private sealed class ChangeLook
        {
            internal bool Done;      // 더 할 일이 없다(글이 그대로이거나 조금 더 지켜본다)
            internal bool Recolor;   // 글은 그대로이고, 번역이 놓인 자리의 바탕색이 크게 바뀌었다
            internal List<Rectangle> Undecided; // 색을 맞춘 뒤에 예전 모습으로 되돌려 놓을 자리(아직 판단하지 않음)
            internal bool Fix;       // 바뀐 줄만 고친다. Screen·Sidebar = 고친 줄들, Changes = 글이 바뀐 자리
            internal List<DetectedLine> Screen, Sidebar;
            internal List<Rectangle> Changes;
        }

        // open = 바뀐 자리(changes) 가운데 아직 판단하지 않은 자리. 판단을 미룬 자리는 image 에 예전 모습으로 되돌려 놓는다.
        //  그래야 image 가 견줄 그림이 되어도 다음에 다시 바뀐 자리로 보인다.
        private ChangeLook LookAtChanges(Bitmap image, TranslationOptions options, List<Rectangle> changes, List<Rectangle> open,
            int now, int lookBefore, StepTimer timer, CancellationToken cancel)
        {
            var look = new ChangeLook();
            if (open.Count == 0)
            {
                smallChanges.Settle();
                look.Done = true;
                return look;
            }
            long screenPx = Math.Max(1L, (long)image.Width * image.Height), openPx = AreaOf(open);
            // 검색 결과가 창을 가득 채우며 바뀌어도, 입력하고 있는 검색어는 덮지 않는다
            bool typingNow = typedPlaces.Any || TypedPlaces.IsTyping(now, options.LastTypedTick);
            if (!typingNow && openPx * 5 >= screenPx * 2) return look; // 새 화면이다. 스크롤인지는 뒤에서 어차피 다시 보므로 여기서 재지 않는다
            ScrollShift shift = Capture.DetectVerticalScroll(previousImage, image, changes);
            if (!typingNow && shift != null) return look;
            if (shift != null) typedPlaces.MoveWith(previousImage, image, shift.DeltaY, now);
            else if (typingNow) typedPlaces.GrowUp(previousImage, image, open, now);
            bool readAll = shift != null || !options.IgnoreMicroChanges || open.Count > 6 || openPx * 10 >= screenPx;
            if (readAll && !typedPlaces.Any && !TypedPlaces.IsTyping(now, options.LastTypedTick)) return look;

            var pieces = new List<Rectangle>();
            foreach (Rectangle band in open) pieces.AddRange(SmallChangeText.Pieces(previousImage, image, band));
            var typed = new List<Rectangle>();
            var wait = new List<Rectangle>();
            typedPlaces.Look(previousImage, image, pieces, now, lookBefore, options.LastTypedTick, typed, wait, shift == null && (open.Count > 6 || openPx * 10 >= screenPx));

            // 색만 바뀐 자리는 글이 그대로다. 글자 모양이 바뀐 자리(places)만 읽는다
            List<Rectangle> rest = pieces.Where(p => !typed.Contains(p) && !wait.Contains(p)).ToList();
            var places = new List<Rectangle>();
            List<Rectangle> bands = null;
            long restPx = AreaOf(rest);
            if (!readAll)
            {
                foreach (Rectangle piece in rest)
                {
                    List<Rectangle> shapes = SmallChangeText.ShapeChanges(previousImage, image, piece);
                    if (shapes.Count == 0) shapes = SmallChangeText.LeftStrongRows(previousImage, image, piece);
                    if (shapes.Count > 0) places.AddRange(shapes);
                    else if (SmallChangeText.BecameClear(previousImage, image, piece) && !KnowsTextIn(piece)) places.Add(piece);
                }
                bands = JoinRows(places);
                // 여러 군데나 넓은 자리의 글이 바뀌었으면(펼친 메뉴, 새 화면) 기다리지 않고 바로 읽는다
                long placesPx = AreaOf(bands);
                readAll = CountRows(bands) > 2 || placesPx * 1000 >= screenPx * 15 || (restPx * 1000 >= screenPx * 15 && placesPx * 3 >= restPx);
            }
            bool uncover = typedPlaces.Uncover(ready, image); // 입력하고 있는 글을 번역이 덮고 있다 → 바로 걷어 낸다
            bool due = !readAll && smallChanges.Due(image, bands, now, wait);
            foreach (Rectangle piece in wait) if (shift == null || !shift.Viewport.IntersectsWith(piece)) CopyArea(previousImage, image, piece);
            if (readAll) return look;

            look.Screen = screenLines;
            look.Sidebar = sidebarLines;
            look.Changes = new List<Rectangle>();
            if (due)
            {
                // 지금 화면의 줄들을 읽은 엔진으로 읽어야 예전 글과 견줄 수 있다(2단계 엔진을 따로 고른 경우)
                activeOcrMode = linesOcrMode;
                look.Fix = RereadSmallChange(image, options, bands, places, timer, cancel, out look.Screen, out look.Sidebar, out look.Changes);
                if (cancel.IsCancellationRequested) { look.Done = true; return look; }
            }
            if (uncover)
            {
                look.Fix = true;
                look.Changes.AddRange(typedPlaces.Areas());
            }
            if (!look.Fix)
                look.Recolor = IsRecolored(image, colored == null ? rest : rest.Where(p => !colored.Any(c => c.IntersectsWith(p))).ToList(), restPx * 1000 >= screenPx * 15) &&
                    (options.KeepRefinedLook || options.DisplayMode != TranslationDisplayMode.OverviewCardThenRefine);
            if (look.Fix || look.Recolor)
            {
                // 색만 맞출 때는 번역의 색을 지금 화면에서 먼저 딴 뒤에 예전 모습으로 되돌린다(부른 쪽에서)
                if (!due && look.Fix) foreach (Rectangle band in bands) CopyArea(previousImage, image, band);
                else if (!due) look.Undecided = bands;
                return look;
            }

            // 글은 그대로다(마우스 올림 강조, 돌아가는 표시 등) → 번역은 건드리지 않는다. 이 모습은 다시 읽지 않는다.
            //  견줄 그림은 그대로 둔다. 강조된 그림으로 바꾸면 마우스가 다음 줄로 갈 때 두 줄이 함께 바뀐 것으로 보여 번역을 다시 띄웠다
            KeepTyped(image, typed);
            if (due) smallChanges.MarkRead(false);
            if (due || places.Count == 0) SetJudged(image);
            look.Done = true;
            return look;
        }

        // 입력한 글은 견줄 그림에 넣어 둔다. 그래야 바뀐 자리로 보이지 않아 번역하지 않는다
        private void KeepTyped(Bitmap image, List<Rectangle> typed)
        {
            if (typed.Count == 0) return;
            foreach (Rectangle piece in typed)
            {
                CopyArea(image, previousImage, piece);
                if (judgedImage != null) CopyArea(image, judgedImage, piece);
            }
            screenLines = RemoveLinesTouching(screenLines, typed);
            sidebarLines = RemoveLinesTouching(sidebarLines, typed);
            uiaLines = RemoveLinesTouching(uiaLines, typed);
        }

        private static unsafe void CopyArea(Bitmap from, Bitmap to, Rectangle area)
        {
            area = Rectangle.Intersect(area, new Rectangle(Point.Empty, to.Size));
            if (area.Width <= 0 || area.Height <= 0 || from.Size != to.Size) return;
            BitmapData source = from.LockBits(area, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            try
            {
                BitmapData target = to.LockBits(area, ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
                try
                {
                    for (int y = 0; y < area.Height; y++)
                    {
                        uint* p = (uint*)((byte*)source.Scan0 + y * source.Stride), q = (uint*)((byte*)target.Scan0 + y * target.Stride);
                        for (int x = 0; x < area.Width; x++) q[x] = p[x];
                    }
                }
                finally { to.UnlockBits(target); }
            }
            finally { from.UnlockBits(source); }
        }

        private static long AreaOf(List<Rectangle> areas)
        {
            long px = 0;
            for (int i = 0; i < areas.Count; i++) px += (long)areas[i].Width * areas[i].Height;
            return px;
        }

        // 두 목록이 함께 가리키는 자리들
        private static List<Rectangle> Common(List<Rectangle> first, List<Rectangle> second)
        {
            var both = new List<Rectangle>();
            foreach (Rectangle a in first)
                foreach (Rectangle b in second)
                {
                    Rectangle c = Rectangle.Intersect(a, b);
                    if (c.Width > 0 && c.Height > 0 && !Capture.IsCaretOrNoise(c)) both.Add(c);
                }
            return both;
        }

        // 같은 줄에 나란한 자리들을 하나로 묶는다(한 줄을 두 번 읽지 않게)
        private static List<Rectangle> JoinRows(List<Rectangle> places)
        {
            var joined = new List<Rectangle>();
            foreach (Rectangle place in places)
            {
                Rectangle all = place;
                for (int i = joined.Count - 1; i >= 0; i--)
                {
                    Rectangle next = joined[i];
                    if (Math.Min(all.Bottom, next.Bottom) <= Math.Max(all.Top, next.Top) ||
                        Math.Max(all.Left, next.Left) - Math.Min(all.Right, next.Right) > 280) continue;
                    all = Rectangle.Union(all, next);
                    joined.RemoveAt(i);
                    i = joined.Count; // 커진 자리로 처음부터 다시 견준다
                }
                joined.Add(all);
            }
            return joined;
        }

        // 바뀐 자리가 위아래로 몇 군데인가(사이가 28줄 이하이면 한 군데. Capture.ChangedBands 와 같은 셈)
        private static int CountRows(List<Rectangle> places)
        {
            int count = 0, bottom = -100;
            foreach (Rectangle place in places.OrderBy(p => p.Top))
            {
                if (place.Top - bottom > 28) count++;
                bottom = Math.Max(bottom, place.Bottom);
            }
            return count;
        }

        private bool KnowsTextIn(Rectangle place)
        {
            return new[] { screenLines, sidebarLines, uiaLines }.Any(lines => lines != null && lines.Any(l => TextFilters.SharesTextArea(l.Area, place)));
        }

        // 번역이 놓인 자리의 바탕색이 크게 바뀌었는가
        //  좁은 자리(목록의 한 줄)는 번역을 칠할 때 있던 짙은 색(고른 줄)이 없어졌을 때만 센다. 마우스를 올린 색으로는 다시 그리지 않는다
        private bool IsRecolored(Bitmap image, List<Rectangle> places, bool wide)
        {
            return ready != null && ready.Any(patch => places.Any(place =>
            {
                Rectangle both = Rectangle.Intersect(patch.Area, place);
                return TextFilters.SharesTextArea(patch.Area, place) && both.Width * 2 >= patch.Area.Width &&
                    (wide ? SmallChangeText.BackChanged(previousImage, image, both) : SmallChangeText.LeftStrongBack(previousImage, image, both));
            }));
        }

        private static List<DetectedLine> UiaOutside(List<DetectedLine> known, List<Rectangle> changes)
        {
            return known == null ? null : known.Where(u => !changes.Any(c => c.IntersectsWith(u.Area))).ToList();
        }

        private static List<DetectedLine> RemoveLinesTouching(List<DetectedLine> lines, List<Rectangle> areas)
        {
            return lines == null ? null : lines.Where(line => !areas.Any(area => TextFilters.SharesTextArea(line.Area, area))).ToList();
        }

        // 글자 모양이 바뀐 자리(places)의 글을 읽는다. 글이 정말 바뀌었으면 true 이고, screen·sidebar 는 바뀐 줄만 새 줄로 바꾼 목록이다.
        //  bands = 읽을 띠(같은 줄의 places 를 묶은 것), changed = 글이 바뀐 자리
        private bool RereadSmallChange(Bitmap image, TranslationOptions options, List<Rectangle> bands, List<Rectangle> places,
            StepTimer timer, CancellationToken cancel, out List<DetectedLine> screen, out List<DetectedLine> sidebar, out List<Rectangle> changed)
        {
            screen = screenLines;
            sidebar = sidebarLines;
            changed = new List<Rectangle>();
            List<DetectedLine> readScreen, readSidebar;
            rereadMsAcc = 0; rereadWallAcc = 0; buttonMsAcc = 0;
            timer.Start();
            RefreshRecognitionFrom(image, bands, true, false, screenLines, sidebarLines, null,
                options.IsRegionCapture, options.ProcessName, options.FocusPoint.Y, null, cancel, out readScreen, out readSidebar);
            timer.Ocr += timer.Stop();
            if (cancel.IsCancellationRequested) return false;

            // 자리로 묻기: 예전 줄도 이렇게 받은 정확한 글이므로, 새로 읽은 줄도 똑같이 물은 뒤 견준다(이미 물은 줄은 다시 묻지 않음)
            if (options.UseUiAutomation && options.TargetWindow != IntPtr.Zero && readScreen != null && readScreen.Count > 0)
            {
                timer.Start();
                readScreen = PointSnapReader.Snap(options.TargetWindow, options.WindowBounds, image, readScreen, 600, cancel);
                timer.Uia += timer.Stop();
                if (cancel.IsCancellationRequested) return false;
            }
            return SmallChangeText.Merge(previousImage, image, places, screenLines, readScreen, sidebarLines, readSidebar, uiaLines, typedPlaces.Areas(),
                out screen, out sidebar, out changed);
        }

        // 띄운 번역과 새 번역이 같은가. 같은 자리에 같은 한글이면 같은 것으로 본다(글자 자리는 다시 읽을 때마다 조금 흔들린다).
        internal static bool SamePatches(List<TextPatch> shown, List<TextPatch> next)
        {
            int count = shown == null ? 0 : shown.Count;
            if (count != (next == null ? 0 : next.Count)) return false;
            var used = new bool[count];
            for (int i = 0; i < count; i++)
            {
                TextPatch patch = next[i];
                int same = -1;
                for (int k = 0; k < count && same < 0; k++)
                {
                    int j = (i + k) % count; // 거의 언제나 같은 차례에 있다
                    if (used[j]) continue;
                    TextPatch old = shown[j];
                    if (ReferenceEquals(old, patch) || (string.Equals(old.Text, patch.Text, StringComparison.Ordinal) &&
                        Math.Abs(old.Area.Left + old.Area.Right - patch.Area.Left - patch.Area.Right) <= 12 &&
                        Math.Abs(old.Area.Top + old.Area.Bottom - patch.Area.Top - patch.Area.Bottom) <= 12)) same = j;
                }
                if (same < 0) return false;
                used[same] = true;
            }
            return true;
        }

        private static List<Rectangle> BuildFreshScrollBands(ScrollShift scroll, List<Rectangle> originalChanges)
        {
            var result = new List<Rectangle>();
            Rectangle vp = scroll.Viewport;
            if (vp.Width > 0 && vp.Height > 0) result.Add(vp);
            for (int i = 0; i < originalChanges.Count; i++)
            {
                Rectangle c = originalChanges[i];
                if (!c.IntersectsWith(vp)) result.Add(c);
            }
            return result;
        }

        private static List<TextPatch> BuildStyledPatches(Bitmap image, List<TextPatch> rawPatches,
            OverlayStyleMode styleMode = OverlayStyleMode.HarmonizedOriginal, bool isStage2Refine = false)
        {
            if (rawPatches == null || rawPatches.Count == 0) return new List<TextPatch>();
            return TextStyleAnalyzer.ApplyStylesAndExpand(image, rawPatches, styleMode, isStage2Refine);
        }

        private void PrepareTranslationsFrom(Bitmap image, TranslationOptions options, string cacheNs,
            List<DetectedLine> srcScreen, List<DetectedLine> srcSidebar, List<DetectedLine> srcUia, bool recordHistory,
            out List<TextPatch> readyOut, out List<DetectedLine> pendingOut)
        {
            // v5.3.33 폴더 창(탐색기)·파일 열기/저장 창·바탕화면의 폴더·파일 이름 자리는 번역하지 않는다
            if (options.SkipFileNames && options.ShellWindow != IntPtr.Zero)
            {
                List<Rectangle> nameZones = FileViewZones.ToImage(FileViewZones.FindScreenZones(options.ShellWindow),
                    options.WindowBounds.Location, image.Size);
                if (nameZones.Count > 0)
                {
                    if (srcScreen != null) srcScreen = srcScreen.Where(l => !FileViewZones.Covers(nameZones, l.Area)).ToList();
                    if (srcSidebar != null) srcSidebar = srcSidebar.Where(l => !FileViewZones.Covers(nameZones, l.Area)).ToList();
                    if (srcUia != null) srcUia = srcUia.Where(l => !FileViewZones.Covers(nameZones, l.Area)).ToList();
                }
            }

            // 브라우저는 탭·주소창·창 단추(웹 페이지 본문 위쪽)를 번역하지 않는다 (덮개가 주소창·아이콘을 가려 지저분해짐)
            if (srcUia != null && IsBrowserProcess(options.ProcessName))
            {
                Rectangle doc = UiAutomationReader.LastDocumentBounds;
                if (doc.Width * 2 >= image.Width && doc.Top >= 24 && doc.Top <= image.Height / 3)
                {
                    int cut = doc.Top + 2;
                    if (srcScreen != null) srcScreen = srcScreen.Where(l => l.Area.Bottom > cut).ToList();
                    if (srcSidebar != null) srcSidebar = srcSidebar.Where(l => l.Area.Bottom > cut).ToList();
                    srcUia = srcUia.Where(l => l.Area.Bottom > cut).ToList();
                }
            }

            var panel = new List<TextPatch>();
            if (srcSidebar != null) TextFilters.MatchPanel(image, srcSidebar, phraseBook, panel);
            if (srcScreen != null) TextFilters.MatchPanel(image, srcScreen, phraseBook, panel);

            List<DetectedLine> lines = MergeDetections(image, srcScreen, srcSidebar, srcUia, activeOcrMode == OcrEngineMode.PaddleXLocal);
            // 줄의 일부만 읽힌 짧은 조각("Ne", "yo", "sing")은 번역하면 영어와 엉뚱한 한글이 뒤섞이므로 영어 그대로 둔다
            lines = lines.Where(l => !IsOrphanOcrFragment(image, l, lines)).ToList();

            readyOut = new List<TextPatch>(panel);
            // 기관·회사 약어 한 낱말(BBC, PIANC, NOAA)은 이름이므로 번역하지 않는다 (로고를 덮지 않게)
            lines = lines.Where(l => !IsNameInCapitals(l.Text, options.ProcessName, phraseBook)).ToList();
            List<Rectangle> inkBullets = TextFilters.FindInkBullets(image, lines);
            foreach (DetectedLine line in lines)
            {
                if (TextFilters.IsIsolatedLowerStopWord(line.Text)) continue;
                if (TextFilters.IsParagraphTail(line, lines)) continue; // 문단의 마지막 줄("settings.")은 이름표가 아니다
                string translated;
                if (phraseBook.TryTranslateLabel(line.Text, options.ProcessName, out translated) &&
                    !panel.Any(patch => patch.Area.IntersectsWith(line.Area)))
                {
                    readyOut.Add(new TextPatch(line.Area, translated, Color.Empty, line.LineCount, line.FromUiAutomation,
                        null, default(Rectangle), line.Text));
                    if (recordHistory) history.Record(line.Text, translated, "사전");
                }
            }

            pendingOut = new List<DetectedLine>();
            if (!options.UseOfflineEngine) return;

            string providerLabel = options.Backend != null ? options.Backend.ProviderTag : "Bergamot";
            string actualRefineNs = !options.IsStage2Refine ? options.PreferredRefineCacheNamespace : null;
            string actualRefineProvider = !options.IsStage2Refine ? options.PreferredRefineProviderLabel : null;
            string refineNs = (!options.IsStage2Refine && options.PreferredRefineCacheBackend != null)
                ? options.PreferredRefineCacheBackend.CacheNamespace
                : null;
            string refineProviderLabel = (!options.IsStage2Refine && options.PreferredRefineCacheBackend != null)
                ? options.PreferredRefineCacheBackend.ProviderTag
                : null;
            // 값만 적힌 칸("$249.00", "10:12", "35%")은 번역할 것이 없어 lines 에서 빠져 있다. 표의 행인지 볼 때만 쓴다
            List<DetectedLine> values = new[] { srcScreen, srcSidebar, srcUia }.Where(s => s != null).SelectMany(s => s)
                .Where(l => l.Text != null && l.Text.Any(char.IsDigit) && !TextFilters.Words.IsMatch(l.Text)).ToList();
            foreach (DetectedLine passage in TextFilters.FindPassages(lines, readyOut, options.SkipCodeAndKorean, options.FocusPoint, inkBullets, values))
            {
                string korean;
                if (!string.IsNullOrEmpty(actualRefineNs) && offline.TryGetCached(passage.Text, actualRefineNs, out korean))
                    AddTranslation(readyOut, passage, korean, (actualRefineProvider ?? "정밀") + "(정밀캐시)", recordHistory);
                else if (!string.IsNullOrEmpty(refineNs) && !string.Equals(refineNs, actualRefineNs, StringComparison.Ordinal) &&
                    offline.TryGetCached(passage.Text, refineNs, out korean))
                    AddTranslation(readyOut, passage, korean, refineProviderLabel + "(정밀캐시)", recordHistory);
                else if (offline.TryGetCached(passage.Text, cacheNs, out korean))
                    AddTranslation(readyOut, passage, korean, providerLabel + "(캐시)", recordHistory);
                else
                    pendingOut.Add(passage);
            }
        }

        private static readonly System.Text.RegularExpressions.Regex AcronymToken =
            new System.Text.RegularExpressions.Regex(@"^[A-Z]{2,6}$", System.Text.RegularExpressions.RegexOptions.Compiled);

        // 대문자 2~6글자 한 낱말인데 흔한 영어 낱말이 아니면(어휘 점수 -11 아래) 기관·회사 이름으로 본다
        // (HOME·NEWS·SHOP·LIVE 같은 흔한 낱말은 그대로 번역)
        internal static bool IsLikelyAcronymName(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            string t = text.Trim();
            if (!AcronymToken.IsMatch(t) || t == "LOGIN") return false;
            if (OcrTextFixer.VocabCount == 0) return false;
            float score;
            return !OcrTextFixer.TryGetScore(t.ToLowerInvariant(), out score) || score < -11.0f;
        }

        // v6.0.4 "CANCEL"·"PAUSE"·"BERTH"처럼 사전이나 용어집에 있는 낱말은 이름이 아니다. 세 글자 이하(CC, FAQ, GPU)는 그대로 둔다
        private static readonly string[] CalendarCapitals = "SUN MON TUE WED THU FRI SAT JAN FEB MAR APR JUN JUL AUG SEP OCT NOV DEC MIN MAX AVG SUM".Split(' ');
        internal static bool IsNameInCapitals(string text, string processName, PhraseBook book)
        {
            if (!IsLikelyAcronymName(text)) return false;
            string t = text.Trim(), known;
            if (t.Length < 4 && Array.IndexOf(CalendarCapitals, t) < 0) return true;
            return !book.TryTranslateLabel(t, processName, out known);
        }

        internal static bool IsBrowserProcess(string processName)
        {
            if (string.IsNullOrEmpty(processName)) return false;
            string p = processName.ToLowerInvariant();
            return p == "msedge" || p == "chrome" || p == "firefox" || p == "brave" || p == "whale" ||
                p == "opera" || p == "vivaldi" || p == "iexplore";
        }

        private static bool ContainsHangul(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            for (int i = 0; i < text.Length; i++)
                if (text[i] >= '가' && text[i] <= '힣') return true;
            return false;
        }

        // UIA 상자는 칸·단추 전체(여백·테두리 포함)일 때가 많다. 상자 안 실제 글자 잉크와 OCR 줄에 맞춰 좁힌다
        // (표 칸 세로선·버튼 테두리를 덮지 않게).
        private static Rectangle TightUiaArea(Bitmap image, Rectangle uiArea, Rectangle ocrArea, bool ocrMissesText)
        {
            Rectangle result = ocrArea.IsEmpty ? uiArea : Rectangle.Intersect(uiArea, Rectangle.Inflate(ocrArea, 2, 2));
            // OCR 가 글자를 다 읽었으면 OCR 자리로 충분하다 (상자 안 아이콘·테두리를 글자 자리에 넣지 않음)
            if (image == null || (!ocrMissesText && result.Width >= 4 && result.Height >= 6)) return result.IsEmpty ? uiArea : result;
            Rectangle inner = Rectangle.Intersect(uiArea, new Rectangle(Point.Empty, image.Size));
            // OCR 가 일부만 읽었으면 OCR 줄 높이 안에서만 좌우로 잉크를 찾아 넓힌다
            if (!ocrArea.IsEmpty) inner = Rectangle.Intersect(inner, new Rectangle(inner.X, ocrArea.Y - 2, inner.Width, ocrArea.Height + 4));
            if (inner.Width > 10 && inner.Height > 10) inner.Inflate(-2, 0);
            if (inner.Width >= 6 && inner.Height >= 6)
            {
                Rectangle ink = Rectangle.Empty;
                try { ink = MeasureInkBounds(image, inner); }
                catch (InvalidOperationException) { }
                catch (ArgumentException) { }
                if (!ink.IsEmpty)
                {
                    ink.Inflate(1, 1);
                    result = result.IsEmpty ? ink : Rectangle.Union(result, ink);
                    result = Rectangle.Intersect(result, uiArea);
                }
            }
            return (result.Width < 4 || result.Height < 6) ? uiArea : result;
        }

        // UIA 이름표의 낱말(3글자 이상)이 겹친 OCR 글자 안에 40% 이상 들어 있는가
        private static bool UiaTextMatchesOcr(string uiaText, List<DetectedLine> overlapping)
        {
            var sb = new System.Text.StringBuilder();
            foreach (DetectedLine o in overlapping)
                foreach (char ch in o.Text)
                    if (char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
            string ocr = sb.ToString();
            int words = 0, found = 0;
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(uiaText ?? "", "[A-Za-z]{3,}"))
            {
                words++;
                if (ocr.Contains(m.Value.ToLowerInvariant())) found++;
            }
            if (words == 0) return true;
            if (words < 3)
            {
                // v6.0.4 글자 한둘만 다르게 읽힌 것("Or siqn in" ↔ "Or sign in")은 같은 글이다
                var named = new System.Text.StringBuilder();
                foreach (char ch in uiaText)
                    if (char.IsLetterOrDigit(ch)) named.Append(char.ToLowerInvariant(ch));
                if (Math.Abs(ocr.Length - named.Length) * 5 <= named.Length &&
                    TextFilters.EditDistance(ocr, named.ToString()) * 5 <= named.Length) return true;
                // 짧은 이름표: 낱말 하나라도 앞 4글자나 뒤 4글자가 OCR 글에 있으면 같은 글로 본다 (OCR 오타 허용)
                foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(uiaText ?? "", "[A-Za-z]{3,}"))
                {
                    string w = m.Value.ToLowerInvariant();
                    string head = w.Length > 4 ? w.Substring(0, 4) : w;
                    string tail = w.Length > 4 ? w.Substring(w.Length - 4) : w;
                    if (ocr.Contains(head) || ocr.Contains(tail)) return true;
                }
                return false;
            }
            return found * 10 >= words * 4;
        }

        // v6.0.4 창이 알려 준 글 상자는 글자보다 넓을 때가 많다(표의 칸, 상태 줄의 이름표). 그런 상자들은 서로 맞닿아 있어서
        //  "Printer"·"Offline"·"Two jobs waiting" 이 한 문장으로 이어졌다. 화면에서 읽은 글이 그 사이에서 넓게 비어 있으면 도로 나눈다.
        private static List<DetectedLine> SplitAtWideGaps(List<DetectedLine> uia, List<DetectedLine> seen)
        {
            List<DetectedLine> result = null;
            for (int i = 0; i < uia.Count; i++)
            {
                List<DetectedLine> cells = uia[i].Parts == null ? null : CellsOf(uia[i], seen);
                if (cells != null && result == null) result = uia.GetRange(0, i);
                if (cells != null) result.AddRange(cells);
                else if (result != null) result.Add(uia[i]);
            }
            return result ?? uia;
        }

        // 이어 붙인 줄을 넓은 빈 자리에서 나눈 칸들. 나눌 곳이 없으면 null
        private static List<DetectedLine> CellsOf(DetectedLine line, List<DetectedLine> seen)
        {
            int n = line.Parts.Count;
            int[] left = new int[n], right = new int[n], height = new int[n], read = new int[n];
            for (int p = 0; p < n; p++) { left[p] = int.MaxValue; right[p] = int.MinValue; }
            foreach (DetectedLine o in seen)
            {
                int middle = o.Area.Top + o.Area.Height / 2;
                if (o.FromUiAutomation || middle < line.Area.Top || middle > line.Area.Bottom || o.Area.Width <= 0) continue;
                for (int p = 0; p < n; p++)
                {
                    Rectangle box = line.Parts[p].Area;
                    int from = Math.Max(o.Area.Left, box.Left), to = Math.Min(o.Area.Right, box.Right);
                    if (to - from <= 6) continue;
                    left[p] = Math.Min(left[p], from);
                    right[p] = Math.Max(right[p], to);
                    height[p] = Math.Max(height[p], o.Area.Height);
                    read[p] += o.CompactText.Length * (to - from) / o.Area.Width;
                }
            }
            var cells = new List<DetectedLine>();
            int start = 0, last = right[0] > left[0] ? 0 : -1;
            for (int p = 1; p < n; p++)
            {
                if (right[p] <= left[p]) continue;
                if (last >= 0)
                {
                    // 읽히지 않은 글자(한 글자짜리 칸 "3"·"L" 등)가 차지할 폭을 빼고도 넓게 비어 있으면 서로 다른 칸이다
                    int h = Math.Min(height[last], height[p]), missing = 0;
                    for (int q = last; q <= p; q++)
                        if (read[q] * 10 < line.Parts[q].CompactText.Length * 7) missing += line.Parts[q].CompactText.Length - read[q];
                    if (left[p] - right[last] - missing * h * 7 / 10 >= Math.Max(18, h * 12 / 10))
                    {
                        AddCell(cells, line.Parts.GetRange(start, last - start + 1));
                        for (int q = last + 1; q < p; q++) AddCell(cells, line.Parts.GetRange(q, 1));
                        start = p;
                    }
                }
                last = p;
            }
            if (start == 0) return null;
            AddCell(cells, line.Parts.GetRange(start, n - start));
            return cells;
        }

        private static void AddCell(List<DetectedLine> cells, List<DetectedLine> group)
        {
            foreach (DetectedLine cell in TextFilters.MergeSameRowFragments(new List<DetectedLine>(group)))
                if (cell.Text.Length >= 2 && (TextFilters.Words.IsMatch(cell.Text) || TranslationPipeline.IsNumberRange(cell.Text))) cells.Add(cell);
        }

        // 메뉴 줄 나누기: OCR 이 한 줄로 읽은 "Explore Topics Trending Collections" 같은 메뉴·단추 줄 안에
        // UIA 항목(링크·단추)이 2개 이상, 서로 낱말 간격보다 넓게(0.8글자 높이 이상) 떨어져 나란히 있고
        // 항목 글을 모으면 OCR 줄 글과 거의 같으면, OCR 줄을 항목별 줄로 바꾼다.
        // (항목마다 제자리에 따로 번역되어, 메뉴가 한 덩어리로 겹치거나 단추 두 개를 한 상자로 덮지 않음)
        // 문장 속 링크는 낱말 간격(0.3글자 높이 안팎)으로 붙어 있어 나누지 않는다.
        private static HashSet<DetectedLine> SplitMenuRowsByUia(List<DetectedLine> lines, List<DetectedLine> srcUia)
        {
            var consumed = new HashSet<DetectedLine>();
            var ocrLines = lines.Where(l => !l.FromUiAutomation && l.LineCount <= 1).ToList();
            foreach (DetectedLine ocr in ocrLines)
            {
                int h = ocr.Area.Height;
                if (h < 8 || ocr.CompactText.Length < 6) continue;
                int midTop = ocr.Area.Top + h / 4, midBot = ocr.Area.Bottom - h / 4;
                var pieces = new List<DetectedLine>();
                foreach (DetectedLine ui in srcUia)
                {
                    if (consumed.Contains(ui) || ContainsHangul(ui.Text) || ui.LineCount > 1) continue;
                    int cy = ui.Area.Top + ui.Area.Height / 2;
                    if (cy < midTop || cy > midBot) continue;
                    if (ui.Area.Left < ocr.Area.Left - h || ui.Area.Right > ocr.Area.Right + h) continue;
                    if (ui.Area.Height > h * 2 + 6) continue;
                    pieces.Add(ui);
                }
                if (pieces.Count < 2) continue;
                pieces.Sort((a, b) => a.Area.Left.CompareTo(b.Area.Left));
                // 같은 자리를 두 번 품은 항목(부모·자식)은 뺀다
                var row = new List<DetectedLine>();
                foreach (DetectedLine p in pieces)
                {
                    if (row.Count > 0 && p.Area.Left < row[row.Count - 1].Area.Right - 2) continue;
                    row.Add(p);
                }
                if (row.Count < 2) continue;
                bool wideGaps = true;
                int minGap = Math.Max(12, h * 8 / 10);
                for (int i = 1; i < row.Count; i++)
                    if (row[i].Area.Left - row[i - 1].Area.Right < minGap) { wideGaps = false; break; }
                if (!wideGaps) continue;
                int sum = 0;
                foreach (DetectedLine p in row) sum += TextFilters.Compact(p.Text).Length;
                if (sum * 100 < ocr.CompactText.Length * 85 || sum * 100 > ocr.CompactText.Length * 125) continue;
                lines.Remove(ocr);
                foreach (DetectedLine p in row)
                {
                    Rectangle band = new Rectangle(p.Area.Left, ocr.Area.Top, p.Area.Width, ocr.Area.Height);
                    Rectangle tight = Rectangle.Intersect(band, ocr.Area);
                    if (tight.Width < 4) tight = band;
                    lines.Add(new DetectedLine(p.Text, tight, 98f, 1, true, true));
                    consumed.Add(p);
                }
            }
            return consumed;
        }

        // 확신이 낮은 1~4낱말 OCR 조각인데, 바로 옆(1글자 높이 안)에 읽히지 않은 글자 잉크가 붙어 있으면
        // 긴 줄의 일부만 읽힌 조각이다.
        internal static bool IsOrphanOcrFragment(Bitmap image, DetectedLine l, List<DetectedLine> all)
        {
            if (image == null || l == null || l.FromUiAutomation || l.LineCount > 1 || l.Confidence >= 90f) return false;
            int words = System.Text.RegularExpressions.Regex.Matches(l.Text ?? "", "[A-Za-z]{2,}").Count;
            if (words == 0 || words > 4) return false;
            int h = l.Area.Height;
            // 작은 글자(줄 상자 18픽셀 이하 ≈ 11px 글꼴 이하)만 본다. 큰 단추·메뉴 글은 옆에 아이콘이 붙어 있어도 번역한다.
            if (h < 8 || h > 18) return false;
            var bounds = new Rectangle(Point.Empty, image.Size);
            Rectangle[] sides =
            {
                new Rectangle(l.Area.Left - h - 1, l.Area.Top + h / 5, h, Math.Max(4, h * 3 / 5)),
                new Rectangle(l.Area.Right + 1, l.Area.Top + h / 5, h, Math.Max(4, h * 3 / 5))
            };
            foreach (Rectangle raw in sides)
            {
                Rectangle side = Rectangle.Intersect(raw, bounds);
                if (side.Width < 6 || side.Height < 4) continue;
                bool known = false;
                foreach (DetectedLine o in all)
                    if (!ReferenceEquals(o, l) && o.Area.IntersectsWith(side)) { known = true; break; }
                if (known) continue;
                Rectangle ink;
                // 못 읽은 글자는 낱말 간격(3~5px)만큼만 떨어져 있다. 글자 바로 옆이 비어 있으면, 그 너머의 것은 그림이다(얼굴 사진, 체크 표시, 아이콘)
                int near = Math.Min(side.Width, Math.Max(6, h * 2 / 5));
                try
                {
                    if (MeasureInkBounds(image, new Rectangle(raw.Left < l.Area.Left ? side.Right - near : side.Left, side.Top, near, side.Height)).IsEmpty) continue;
                    ink = MeasureInkBounds(image, side);
                }
                catch (InvalidOperationException) { continue; }
                catch (ArgumentException) { continue; }
                if (!ink.IsEmpty && ink.Width * 10 >= h * 4 && ink.Height * 100 >= h * 35) return true;
            }
            return false;
        }

        // UIA 상자 안, OCR 줄 높이 띠에서 OCR 이 읽은 자리 밖에 글자만 한 잉크가 더 있는가
        private static bool HasInkBeyondOcr(Bitmap image, Rectangle uiArea, Rectangle ocrArea)
        {
            if (image == null) return true;
            Rectangle band = Rectangle.Intersect(new Rectangle(uiArea.X, ocrArea.Y, uiArea.Width, ocrArea.Height),
                new Rectangle(Point.Empty, image.Size));
            if (band.Width > 10) band.Inflate(-2, 0);
            if (band.Width < 6 || band.Height < 6) return false;
            Rectangle ink;
            try { ink = MeasureInkBounds(image, band); }
            catch (InvalidOperationException) { return true; }
            catch (ArgumentException) { return true; }
            if (ink.IsEmpty) return false;
            int slack = Math.Max(6, ocrArea.Height);
            return ink.Left < ocrArea.Left - slack || ink.Right > ocrArea.Right + slack;
        }

        // 글자 너비가 이름표 글자 수에 비해 확실히 넉넉한가 (정사각형 단추 안 아이콘과 구분)
        private static bool HasStrongTextInk(Bitmap image, DetectedLine ui)
        {
            int letters = CountLetters(ui.Text);
            if (letters < 3 || image == null) return true;
            Rectangle area = Rectangle.Intersect(ui.Area, new Rectangle(Point.Empty, image.Size));
            if (area.Width > 14 && area.Height > 14) area.Inflate(-3, -3);
            if (area.Width < 6 || area.Height < 6) return false;
            Rectangle ink;
            try { ink = MeasureInkBounds(image, area); }
            catch (InvalidOperationException) { return true; }
            catch (ArgumentException) { return true; }
            if (ink.IsEmpty) return false;
            int inkH = Math.Max(8, Math.Min(ink.Height, 48));
            return ink.Width >= letters * 0.45 * inkH;
        }

        // UIA 글 자리에 실제로 글자만 한 잉크가 보이는가 (글자 수에 맞는 너비의 잉크)
        private static bool HasVisibleTextInk(Bitmap image, DetectedLine ui)
        {
            if (image == null) return true;
            int letters = Math.Max(1, CountLetters(ui.Text));
            Rectangle area = Rectangle.Intersect(ui.Area, new Rectangle(Point.Empty, image.Size));
            if (area.Width < 6 || area.Height < 6) return false;
            Rectangle ink;
            try { ink = MeasureInkBounds(image, area); }
            catch (InvalidOperationException) { return true; }
            catch (ArgumentException) { return true; }
            if (ink.IsEmpty) return false;
            int inkH = Math.Max(6, Math.Min(ink.Height, 40));
            return ink.Width >= Math.Min(area.Width * 0.5, letters * 0.25 * inkH) && ink.Height >= 5;
        }

        private static int CountLetters(string text)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            int n = 0;
            for (int i = 0; i < text.Length; i++)
                if ((text[i] >= 'A' && text[i] <= 'Z') || (text[i] >= 'a' && text[i] <= 'z')) n++;
            return n;
        }

        // UIA 이름표 자리의 '잉크'(배경과 다른 픽셀) 모양을 본다.
        // 실제로 "Settings" 가 쓰여 있으면 잉크가 가로로 길다. 잉크가 이름표 글자 수에 비해 너무 좁으면(정사각형 아이콘) 아이콘으로 본다.
        // 잉크가 아예 없으면(보이는 것이 없음) 역시 덮지 않는다.
        internal static bool LooksLikeIconOnly(Bitmap image, DetectedLine ui)
        {
            if (image == null || ui == null) return false;
            int letters = CountLetters(ui.Text);
            if (letters < 3) return false; // "OK", "Go" 같은 짧은 이름은 아이콘과 구분이 어려워 그대로 둔다
            Rectangle area = Rectangle.Intersect(ui.Area, new Rectangle(Point.Empty, image.Size));
            // 버튼 테두리·포커스 선이 잉크로 잡히지 않게 가장자리 3픽셀은 빼고 본다
            if (area.Width > 14 && area.Height > 14) area.Inflate(-3, -3);
            if (area.Width < 6 || area.Height < 6) return false;

            Rectangle ink;
            try { ink = MeasureInkBounds(image, area); }
            catch (InvalidOperationException) { return false; } // 다른 작업이 그림을 잠그고 있으면 예전처럼 둔다
            catch (ArgumentException) { return false; }

            if (ink.IsEmpty) return true;
            // 얇은 선 아이콘(최소화 '—' 등)도 글자처럼 보이지 않게 잉크 높이는 최소 8픽셀로 본다
            int inkH = Math.Max(8, Math.Min(ink.Height, 48));
            // 영어 글자 한 개의 너비는 보통 잉크 높이의 0.5~0.7배. 넉넉히 0.3배보다 좁으면 글자가 아니라고 본다.
            double expectedMinWidth = letters * 0.30 * inkH;
            return ink.Width < expectedMinWidth;
        }

        // area 안에서 가장자리 색(배경)과 뚜렷하게 다른 픽셀이 차지하는 사각형
        private static Rectangle MeasureInkBounds(Bitmap image, Rectangle area)
        {
            BitmapData data = image.LockBits(area, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                int w = area.Width, h = area.Height, stride = data.Stride;
                byte[] buf = new byte[stride * h];
                System.Runtime.InteropServices.Marshal.Copy(data.Scan0, buf, 0, buf.Length);

                // 배경 = 테두리 픽셀 중 가장 흔한 색 (4단계로 묶어 셈)
                var counts = new Dictionary<int, int>();
                int bestKey = 0, bestCount = -1;
                Action<int, int> vote = delegate(int x, int y)
                {
                    int o = y * stride + x * 4;
                    int key = ((buf[o + 2] >> 4) << 8) | ((buf[o + 1] >> 4) << 4) | (buf[o] >> 4);
                    int c; counts.TryGetValue(key, out c); c++; counts[key] = c;
                    if (c > bestCount) { bestCount = c; bestKey = key; }
                };
                for (int x = 0; x < w; x++) { vote(x, 0); vote(x, h - 1); }
                for (int y = 1; y < h - 1; y++) { vote(0, y); vote(w - 1, y); }
                int bgR = ((bestKey >> 8) & 15) * 16 + 8, bgG = ((bestKey >> 4) & 15) * 16 + 8, bgB = (bestKey & 15) * 16 + 8;

                int minX = w, minY = h, maxX = -1, maxY = -1;
                for (int y = 0; y < h; y++)
                {
                    int row = y * stride;
                    for (int x = 0; x < w; x++)
                    {
                        int o = row + x * 4;
                        int diff = Math.Abs(buf[o + 2] - bgR) + Math.Abs(buf[o + 1] - bgG) + Math.Abs(buf[o] - bgB);
                        if (diff < 90) continue;
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                    }
                }
                if (maxX < 0) return Rectangle.Empty;
                return new Rectangle(area.X + minX, area.Y + minY, maxX - minX + 1, maxY - minY + 1);
            }
            finally
            {
                image.UnlockBits(data);
            }
        }

        private const int FirstStuckBatch = 16;     // 번역기가 한 번에 받는 가장 적은 줄 수(OfflineEngine.FirstBatchSize)

        internal static List<DetectedLine> MergeDetections(Bitmap image, List<DetectedLine> srcScreen,
            List<DetectedLine> srcSidebar, List<DetectedLine> srcUia, bool ocrCoversInlineProse = false)
        {
            var lines = new List<DetectedLine>(srcScreen ?? new List<DetectedLine>());
            int imgW = image != null ? image.Width : 1920;
            int imgH = image != null ? image.Height : 1080;
            bool hasOcrScreen = srcScreen != null && srcScreen.Count > 0;
            if (srcSidebar != null)
            {
                int sidebarWidth = ComputeSidebarWidth(imgW);
                foreach (DetectedLine extra in srcSidebar)
                {
                    if (sidebarWidth < imgW && extra.Area.Right >= sidebarWidth - 3) continue;
                    if (extra.Confidence >= 52 && !lines.Any(line => TextFilters.SharesTextArea(line.Area, extra.Area)))
                        lines.Add(extra);
                }
            }

            int maxMultiOverlapH = Math.Max(imgW, imgH) >= 2400 ? 112 : 56;
            if (srcUia != null && srcUia.Count > 0)
            {
                srcUia = SplitAtWideGaps(srcUia, lines);
                var consumed = SplitMenuRowsByUia(lines, srcUia);
                foreach (DetectedLine ui in srcUia)
                {
                    if (consumed.Contains(ui)) continue;
                    // 이미 한글인 이름표(한글판 브라우저·윈도의 메뉴·탭·안내문)는 번역할 것이 없다
                    if (ContainsHangul(ui.Text)) continue;

                    var overlapping = lines.Where(line =>
                        TextFilters.SharesTextArea(line.Area, ui.Area) &&
                        Rectangle.Intersect(line.Area, ui.Area).Width * 2 >= Math.Min(line.Area.Width, ui.Area.Width)).ToList();

                    // 글자 없는 아이콘 버튼(톱니바퀴·휴지통·X 등)은 숨은 이름표("Settings")가 있어도 한글로 덮지 않는다.
                    // 화면에 글자가 안 보이거나 OCR 이 아이콘을 글자 1~2개로 잘못 읽은 경우에만 모양을 본다.
                    if (ui.IsStandaloneControl &&
                        (overlapping.Count == 0 || (overlapping.Count == 1 && CountLetters(overlapping[0].Text) < 3)) &&
                        LooksLikeIconOnly(image, ui))
                    {
                        continue;
                    }
                    // 정사각형에 가까운 작은 단추(동그라미 선택 단추·체크 상자·아이콘 단추)는 이름표 글자가 옆에 따로 있거나
                    // 아이콘뿐이다. 상자 안 잉크가 글자만큼 넓지 않으면 덮지 않는다 (같은 말이 두 번 그려지는 것 방지).
                    if (ui.IsStandaloneControl && ui.Area.Height <= 44 && ui.Area.Width * 10 <= ui.Area.Height * 15 &&
                        !HasStrongTextInk(image, ui))
                    {
                        continue;
                    }

                    // 화면에 보이는 글자(OCR)와 UIA 이름표가 거의 안 맞으면, 그 이름표는 화면에 안 보이는 설명문이다
                    // (예: 사진 위 "To get missing image descriptions..."). 보이는 OCR 글자를 그대로 쓴다.
                    // 겹친 OCR 글을 믿을 만할 때(확신 75 이상)만 맞춰 본다. OCR 이 작은 글자를 엉망으로 읽은 곳
                    // ("Srulphien le Seez2")에서는 UIA 글이 맞다.
                    bool ocrTrusted = overlapping.Count > 0 && overlapping.Average(o => o.Confidence) >= 75f;
                    if (ocrTrusted && !ui.IsStandaloneControl && !UiaTextMatchesOcr(ui.Text, overlapping))
                        continue;

                    if (overlapping.Count == 0)
                    {
                        // CRITICAL GUARD 3: When PaddleOCR already scanned 100% of non-standalone prose on screen,
                        // an inline DOM Text/Hyperlink node with ZERO overlapping visible OCR pixels is almost always
                        // scrolled off-screen behind a browser bookmarks bar or webpage sticky header -> skip ghost DOM!
                        if (ocrCoversInlineProse && hasOcrScreen && !ui.IsStandaloneControl)
                            continue;
                        // OCR 이 못 본 웹 글: 긴 문장·큰 상자(사진 위 설명, 숨은 안내문)이거나, 그 자리에 글자만 한 잉크가
                        // 보이지 않으면(숨은 "Skip to main content" 링크) 화면에 안 보이는 글이다.
                        // 글자가 실제로 보이면(색 바탕 흰 글씨·꾸민 글꼴처럼 OCR 이 놓친 메뉴·단추) 그대로 쓴다.
                        if (hasOcrScreen && !ui.IsStandaloneControl &&
                            (ui.Text.Length >= 30 || ui.Area.Height >= 40 || !HasVisibleTextInk(image, ui)))
                            continue;
                        lines.Add(ui);
                    }
                    else if (overlapping.Count == 1)
                    {
                        DetectedLine ocr = overlapping[0];
                        int interW = Rectangle.Intersect(ocr.Area, ui.Area).Width;
                        // CRITICAL GUARD 1: Never let a small inline <span>/<a href>/word UIA fragment delete a much wider
                        // or longer intact full-sentence or code-line OCR detection (fixes inline link & span shredding).
                        if (!ui.IsStandaloneControl &&
                            ((ocr.Area.Width > ui.Area.Width * 1.55 && interW * 100 < ocr.Area.Width * 60) ||
                             (ocr.Text.Length >= 16 && ui.Text.Length * 100 < ocr.Text.Length * 72)))
                        {
                            continue;
                        }
                        // 웹 문단 속 글 조각(링크 앞·뒤 조각)이 OCR 한 줄보다 짧으면 바꾸지 않는다:
                        // 바꾸면 줄의 나머지 낱말("numbers, but related")이 빠지고 문단이 조각난다.
                        int edgeTol = Math.Max(8, ocr.Area.Height * 6 / 10);
                        if (!ui.IsStandaloneControl && ocrTrusted && ocr.CompactText.Length >= 12 &&
                            (TextFilters.Compact(ui.Text).Length * 100 < ocr.CompactText.Length * 90 ||
                             ui.Area.Width * 100 < ocr.Area.Width * 80 ||
                             ui.Area.Left > ocr.Area.Left + edgeTol || ui.Area.Right < ocr.Area.Right - edgeTol))
                        {
                            continue;
                        }
                        bool uiaOversized = ui.Area.Width > ocr.Area.Width * 2 && ui.Area.Height <= ocr.Area.Height * 2;
                        // UIA 상자가 글자보다 크면(표 칸·단추 여백) 실제 글자 자리로 좁힌다
                        bool ocrMissesText = TextFilters.Compact(ui.Text).Length * 10 > Math.Max(1, ocr.CompactText.Length) * 13;
                        // UIA 이름이 보이는 글자보다 길고 보이는 글자를 그대로 품고 있으면("Category: Politics", "Home (current)",
                        // "Sky News - Go to homepage") 덧붙은 부분은 화면 읽기 프로그램용 숨은 설명이다.
                        // 상자 안에 OCR 이 읽은 것 말고 더 보이는 잉크가 없으면 보이는 글자(OCR)를 쓴다.
                        if (ocrMissesText && ocr.CompactText.Length >= 3 &&
                            TextFilters.Compact(ui.Text).IndexOf(ocr.CompactText, StringComparison.OrdinalIgnoreCase) >= 0 &&
                            !HasInkBeyondOcr(image, ui.Area, ocr.Area))
                        {
                            continue;
                        }
                        Rectangle chosenArea = uiaOversized ? ocr.Area : TightUiaArea(image, ui.Area, ocr.Area, ocrMissesText);
                        bool sampleInterior = !uiaOversized;
                        lines.Remove(ocr);
                        lines.Add(new DetectedLine(ui.Text, chosenArea, 98f, ui.LineCount, sampleInterior, ui.IsStandaloneControl));
                    }
                    else
                    {
                        // 옆의 아이콘이 글자("ill")로 읽힌 단추·링크: 이름과 똑같이 읽힌 조각이 있으면 그 자리에 쓰고, 아이콘 조각은 버린다
                        DetectedLine exact = !ui.IsStandaloneControl ? null : overlapping.FirstOrDefault(o => string.Equals(o.CompactText, TextFilters.Compact(ui.Text), StringComparison.OrdinalIgnoreCase));
                        if (exact != null)
                        {
                            // 이름 오른쪽의 아는 낱말("On", "Off", "New")이나 수가 든 글("Sep 3", "5 GB")은 아이콘이 아니라 그 줄의 값이다
                            foreach (DetectedLine old in overlapping)
                                if (ReferenceEquals(old, exact) || (CountLetters(old.Text) <= 3 && !(old.Area.Left > exact.Area.Right && (old.Text.Any(char.IsDigit) || OcrWords.IsKnown(old.Text.Trim()))))) lines.Remove(old);
                            lines.Add(new DetectedLine(ui.Text, exact.Area, 98f, ui.LineCount, true, true));
                            continue;
                        }
                        // CRITICAL GUARD 2: A wrapped inline <a href> link spanning 2 prose lines (e.g. "neighbourhood rainwater\ncontainer")
                        // produces a wide 2-line bounding rect that overlaps BOTH full OCR lines. Never let a shorter inline
                        // UIA node delete intact multi-line OCR prose!
                        int ocrTotalChars = 0;
                        for (int oi = 0; oi < overlapping.Count; oi++)
                            ocrTotalChars += overlapping[oi].Text.Length;
                        if (!ui.IsStandaloneControl && ui.Text.Length * 100 < ocrTotalChars * 80)
                        {
                            continue;
                        }
                        // 여러 OCR 줄에 걸친 웹 글 조각은 OCR 줄들의 글을 거의 다(95%) 담고 있을 때만 바꾼다
                        // (링크로 나뉜 문장 조각이 여러 줄을 지우고 낱말을 빠뜨리는 것 방지)
                        if (!ui.IsStandaloneControl && ocrTrusted)
                        {
                            int ocrCompact = 0;
                            foreach (DetectedLine o in overlapping) ocrCompact += o.CompactText.Length;
                            if (TextFilters.Compact(ui.Text).Length * 100 < ocrCompact * 95) continue;
                        }
                        if (ui.Area.Height <= maxMultiOverlapH)
                        {
                            // 여러 OCR 줄을 덮는 UIA 상자는 '실제 글자 줄들'을 합친 자리로 좁힌다.
                            // 글자 줄들이 상자 폭을 거의 다 채우지 못하면(사이에 아이콘 등) OCR 줄을 그대로 둔다.
                            Rectangle union = Rectangle.Empty;
                            foreach (DetectedLine old in overlapping)
                            {
                                if (old.Text.Trim().Length <= 2) continue; // 아이콘을 잘못 읽은 1~2글자 조각은 자리 계산에서 뺀다
                                union = union.IsEmpty ? old.Area : Rectangle.Union(union, old.Area);
                            }
                            if (union.IsEmpty) continue;
                            Rectangle tight;
                            if (union.Width * 100 >= ui.Area.Width * 85)
                                tight = Rectangle.Intersect(ui.Area, Rectangle.Inflate(union, 2, 2));
                            else if (!ocrTrusted)
                                // OCR 이 글을 조각조각 엉망으로 읽은 줄: UIA 글과 가로 자리를 쓰고 높이만 OCR 줄에 맞춘다
                                tight = Rectangle.Intersect(ui.Area, new Rectangle(ui.Area.X, union.Y - 2, ui.Area.Width, union.Height + 4));
                            else continue;
                            if (tight.Width < 4 || tight.Height < 6) tight = ui.Area;
                            foreach (DetectedLine old in overlapping) lines.Remove(old);
                            lines.Add(new DetectedLine(ui.Text, tight, 98f, ui.LineCount, true, ui.IsStandaloneControl));
                        }
                    }
                }
            }
            // Rejoin any remaining same-row inline fragments (e.g. inline bold/code spans) into full lines.
            return TextFilters.MergeSameRowFragments(lines);
        }

        // 숫자 범위 번역("1.5 to 2.0" → "1.5~2.0")은 한글이 없어도 받아 준다
        private static readonly System.Text.RegularExpressions.Regex NumericRangeResult =
            new System.Text.RegularExpressions.Regex(@"^\d+(?:[.,]\d+)?~\d+(?:[.,]\d+)?(?: \S{1,4})?$");

        private void AddTranslation(List<TextPatch> patches, DetectedLine passage, string korean, string provider, bool recordHistory)
        {
            if (TextFilters.HasKoreanChars(korean) ||
                (korean != null && korean != passage.Text && NumericRangeResult.IsMatch(korean)))
            {
                patches.Add(new TextPatch(passage.Area, korean, Color.Empty, passage.LineCount, passage.FromUiAutomation,
                    null, default(Rectangle), passage.Text));
                if (recordHistory) history.Record(passage.Text, korean, provider);
            }
        }

        private static int ComputeSidebarWidth(int imageWidth)
        {
            return Math.Min(imageWidth, Math.Max(360, imageWidth / 4));
        }

        internal static double ComputePaddleOcrScale(int width, int height, bool isPaddle, bool isRegionCapture, bool compact, long pixelArea)
        {
            if (isPaddle)
            {
                if (!isRegionCapture && pixelArea > 2600000L)
                    return Math.Max(0.45, Math.Min(1.0, Math.Sqrt(2073600.0 / pixelArea)));
                return 1.0;
            }
            return compact
                ? (pixelArea <= 650000L ? 2.0 : 1.5)
                : (pixelArea <= 2400000L ? 1.25 : 1.0);
        }

        private void RefreshRecognitionFrom(Bitmap image, List<Rectangle> changes, bool reuse, bool isScroll,
            List<DetectedLine> prevScreen, List<DetectedLine> prevSidebar, List<DetectedLine> activeUia,
            bool isRegionCapture, string processName, int focusY, Action<List<DetectedLine>> onPartial, CancellationToken cancel,
            out List<DetectedLine> outScreen, out List<DetectedLine> outSidebar)
        {
            outScreen = prevScreen;
            outSidebar = prevSidebar;

            var screen = new Rectangle(Point.Empty, image.Size);
            long pixelArea = (long)screen.Width * screen.Height;
            bool isPaddle = activeOcrMode == OcrEngineMode.PaddleXLocal;
            bool compact = isRegionCapture || (image.Width <= 420 && image.Height <= 1100) || pixelArea <= 480000;
            // Deep learning OCR (PaddleOCR/PaddleX): orientation-agnostic pixel-area normalization!
            // Both landscape FHD (1920x1080 = 2.07MP) AND portrait FHD (1080x1920 = 2.07MP) stay at 1.0x zero-copy
            // native sharpness so small 11px figure captions on vertical monitors NEVER blur into fragments.
            // True QHD/4K/5K (>2.6MP) downscales smoothly toward ~2.07MP (0.5x on 3840x2160 or 2160x3840).
            double scale = ComputePaddleOcrScale(image.Width, image.Height, isPaddle, isRegionCapture, compact, pixelArea);
            int sidebarWidth = ComputeSidebarWidth(image.Width);

            bool incrementalAllInSidebar = !isPaddle && reuse && !compact && changes.Count > 0 &&
                changes.All(c => c.Right <= sidebarWidth);
            double screenBandScale = incrementalAllInSidebar ? 2.0 : scale;

            // v5.3.40 정밀 읽기(Tesseract 모드, 화면 전체를 처음 읽을 때): 맞춰 보기를 옆칸 읽기 뒤로 미룬다
            preciseDeferred = (!isPaddle && !reuse && preciseRead && !compact && !draftRead) ? new DeferredPrecise { Region = screen } : null;
            DeferredPrecise deferred = preciseDeferred;
            try
            {
                // v5.3.44 개략 읽기는 색 단추 글자 다시 읽기를 하지 않는다
                outScreen = RefreshRegion(image, screen, changes, screenBandScale, reuse ? prevScreen : null,
                    !isPaddle && !draftRead, isScroll, activeUia, processName, focusY, onPartial, cancel);
            }
            finally { preciseDeferred = null; }
            if (cancel.IsCancellationRequested) return;

            if (draftRead)
            {
                // v5.3.44 개략 읽기는 옆칸 2배 읽기를 하지 않는다 (2단계가 읽는다)
                outSidebar = null;
            }
            else if (!isPaddle && !compact && !reuse)
            {
                var sidebar = new Rectangle(0, 0, sidebarWidth, image.Height);
                outSidebar = RefreshRegion(image, sidebar, changes, 2, null,
                    false, isScroll, activeUia, processName, -1, null, cancel);
            }
            else if (isPaddle || compact)
            {
                outSidebar = null;
            }
            else if (reuse && prevSidebar != null)
            {
                // During incremental updates, RefreshBand in outScreen already scans changed bands at up to 2.0x scale.
                // Simply prune stale sidebar lines in the changed bands to avoid running a duplicate 2nd OCR pass.
                var copy = new List<DetectedLine>(prevSidebar);
                foreach (Rectangle dirty in changes)
                {
                    if (dirty.Left >= sidebarWidth) continue;
                    int top = Math.Max(0, dirty.Top - 20);
                    int bottom = Math.Min(image.Height, dirty.Bottom + 20);
                    int left = Math.Max(0, dirty.Left - 24);
                    int right = Math.Min(sidebarWidth, dirty.Right + 24);
                    bool fullW = (right - left) * 100 >= sidebarWidth * 65;
                    copy.RemoveAll(line => InReplaceZone(line.Area, top, bottom, left, right, fullW));
                }
                outSidebar = copy;
            }
            // v5.3.40 미뤄 둔 정밀 읽기 맞춰 보기(옆칸을 읽는 동안 PP-OCR 이 화면을 다 읽었다)
            if (deferred != null && deferred.Task != null && !cancel.IsCancellationRequested)
                outScreen = FinishPrecise(image, screen, outScreen, deferred.Task, false, cancel);
        }

        private List<DetectedLine> RefreshRegion(Bitmap image, Rectangle region, List<Rectangle> changes, double scale,
            List<DetectedLine> previous, bool recoverControls, bool isScroll, List<DetectedLine> activeUia,
            string processName, int focusY, Action<List<DetectedLine>> onPartial, CancellationToken cancel)
        {
            if (cancel.IsCancellationRequested) return previous ?? new List<DetectedLine>();
            if (previous == null) return ReadLines(image, region, scale, recoverControls, activeUia, processName, focusY, onPartial, cancel);

            var bands = changes.Select(change => Rectangle.Intersect(region, change))
                .Where(dirty => dirty.Width > 0 && dirty.Height > 0).ToList();
            if (bands.Count == 0) return previous;

            int thresholdNum = isScroll ? 4 : 3;
            if (bands.Sum(band => Math.Min(region.Bottom, band.Bottom + 52) - Math.Max(region.Top, band.Top - 52)) * 5 >= region.Height * thresholdNum)
                return ReadLines(image, region, scale, recoverControls, activeUia, processName, focusY, onPartial, cancel);

            foreach (Rectangle dirty in bands)
            {
                if (cancel.IsCancellationRequested) break;
                previous = RefreshBand(image, region, dirty, scale, previous, recoverControls, activeUia, processName, cancel);
            }
            return previous;
        }

        private List<DetectedLine> RefreshBand(Bitmap image, Rectangle region, Rectangle dirty, double scale,
            List<DetectedLine> previous, bool recoverControls, List<DetectedLine> activeUia,
            string processName, CancellationToken cancel)
        {
            const int replacePaddingY = 24;
            const int readPaddingY = 28;
            const int horizPad = 140;

            int top = Math.Max(region.Top, dirty.Top - replacePaddingY);
            int bottom = Math.Min(region.Bottom, dirty.Bottom + replacePaddingY);

            bool fullWidth = dirty.Width * 100 >= region.Width * 55;
            int left = fullWidth ? region.Left : Math.Max(region.Left, dirty.Left - horizPad);
            int right = fullWidth ? region.Right : Math.Min(region.Right, dirty.Right + horizPad);

            foreach (DetectedLine line in previous)
            {
                if (line.Area.Bottom <= top || line.Area.Top >= bottom) continue;
                if (!fullWidth && (line.Area.Right <= left || line.Area.Left >= right)) continue;
                top = Math.Min(top, line.Area.Top);
                bottom = Math.Max(bottom, line.Area.Bottom);
                if (!fullWidth)
                {
                    left = Math.Min(left, Math.Max(region.Left, line.Area.Left - 24));
                    right = Math.Max(right, Math.Min(region.Right, line.Area.Right + 24));
                }
            }

            if (!fullWidth && (right - left) * 100 >= region.Width * 65)
            {
                left = region.Left;
                right = region.Right;
                fullWidth = true;
            }

            int readTop = Math.Max(region.Top, top - readPaddingY);
            int readBottom = Math.Min(region.Bottom, bottom + readPaddingY);
            Rectangle band = Rectangle.FromLTRB(left, readTop, right, readBottom);

            double bandScale = activeOcrMode == OcrEngineMode.PaddleXLocal
                ? 1.0
                : ((long)band.Width * band.Height <= 360000
                    ? Math.Max(scale, 2.0)
                    : Math.Max(scale, 1.5));
            List<DetectedLine> fresh = ReadLines(image, band, bandScale, recoverControls, activeUia, processName, -1, null, cancel);
            if (cancel.IsCancellationRequested) return previous;

            return previous.Where(line => !InReplaceZone(line.Area, top, bottom, left, right, fullWidth))
                .Concat(fresh.Where(line => InReplaceZone(line.Area, top, bottom, left, right, fullWidth))).ToList();
        }

        private static bool InReplaceZone(Rectangle box, int top, int bottom, int left, int right, bool fullWidth)
        {
            int cy = box.Top + box.Height / 2;
            if (cy < top || cy >= bottom) return false;
            if (fullWidth) return true;
            int cx = box.Left + box.Width / 2;
            return cx >= left && cx < right;
        }

        private List<DetectedLine> ReadLines(Bitmap image, Rectangle region, double scale, bool recoverControls,
            List<DetectedLine> activeUia, string processName, int focusY, Action<List<DetectedLine>> onPartial, CancellationToken cancel)
        {
            if (cancel.IsCancellationRequested) return new List<DetectedLine>();
            List<Rectangle> skipBoxes = null;
            if (activeOcrMode == OcrEngineMode.PaddleXLocal && activeUia != null && activeUia.Count > 0)
            {
                int maxSkipH = image.Height >= 1500 ? 112 : 56;
                skipBoxes = new List<Rectangle>(activeUia.Count);
                for (int i = 0; i < activeUia.Count; i++)
                {
                    DetectedLine ul = activeUia[i];
                    Rectangle u = ul.Area;
                    // Only skip neural OCR Rec for true standalone UI controls (buttons/menus/tabs/checkboxes)
                    // NEVER skip OCR for inline prose Text or Hyperlink nodes (which can wrap across 2 paragraph lines
                    // and suppress OCR on the entire surrounding sentences).
                    if (ul.IsStandaloneControl && u.Width >= 28 && u.Height >= 10 && u.Height <= maxSkipH && region.IntersectsWith(u))
                        skipBoxes.Add(u);
                }
            }
            var result = Recognize(image, region, region, scale, -1, true, cancel, skipBoxes, focusY, onPartial);
            if (!recoverControls || cancel.IsCancellationRequested) return result;
            var buttonWatch = System.Diagnostics.Stopwatch.StartNew();
            try {

            // v5.3.39 색 단추 글자 다시 읽기를 엔진 여러 개로 나눠 읽는다(도우미 엔진이 준비됐을 때만). 결과는 예전과 같다.
            if (RecoverButtonsParallel(image, region, activeUia, processName, cancel, result)) return result;

            foreach (Rectangle button in ColorControls.Find(image, region))
            {
                if (cancel.IsCancellationRequested) break;
                if (activeUia != null && activeUia.Any(u => TextFilters.SharesTextArea(u.Area, button)))
                    continue;

                Rectangle strip = ColorControls.ExpandButtonStrip(region, button);
                if (strip.Width < 12 || strip.Height < 12) continue;

                using (var mask = ColorControls.TextMask(image, strip, button))
                {
                    var corrected = Recognize(mask, new Rectangle(Point.Empty, mask.Size), strip, 3, (button.Right - strip.Left) * 3, false, cancel);
                    MergeButtonLabels(result, corrected, strip, image.Width, processName);
                }
            }
            } finally { buttonMsAcc += buttonWatch.ElapsedMilliseconds; }
            return result;
        }

        // 단추에서 다시 읽은 글자를 화면 줄 목록에 끼워 넣는다(겹치는 줄보다 확실하거나 아는 단추 이름일 때만)
        private void MergeButtonLabels(List<DetectedLine> result, List<DetectedLine> corrected, Rectangle strip, int imageWidth, string processName)
        {
            foreach (DetectedLine label in corrected)
            {
                if (label.Area.Right >= strip.Right - 2 && strip.Right < imageWidth) continue;
                string translated;
                bool known = phraseBook.TryTranslateLabel(label.Text, processName, out translated);
                if (!known && (label.Confidence < 62 || !TextFilters.Words.IsMatch(label.Text))) continue;
                var overlaps = result.Where(line => TextFilters.SharesTextArea(line.Area, label.Area) &&
                    Rectangle.Intersect(line.Area, label.Area).Width * 2 >= Math.Min(line.Area.Width, label.Area.Width)).ToList();
                if (!known && overlaps.Any(line => line.Confidence >= label.Confidence)) continue;
                foreach (DetectedLine old in overlaps) result.Remove(old);
                result.Add(label);
            }
        }

        // v5.3.39 단추 하나의 일감(엔진 여러 개로 나눠 읽을 때)
        private sealed class ButtonJob
        {
            internal Rectangle Strip;
            internal int SplitAt;
            internal Pix Picture;
            internal List<DetectedLine> Lines = new List<DetectedLine>();
        }
        internal static int LastButtonEngines; // 시험용: 방금 단추 다시 읽기에 쓴 엔진 수(0 = 예전처럼 차례로)

        // 색 단추 글자 다시 읽기를 엔진 여러 개로. 예전 방식과 같은 그림·같은 설정으로 읽고 같은 차례로 끼워 넣으므로 결과가 같다.
        //  - 단추 그림 만들기(글자만 남기기·3배 키우기·Pix 바꾸기)는 이 스레드가 차례로 (GDI+ 그림은 여러 스레드가 함께 만지면 깨짐)
        //  - 읽기만 엔진마다 한 스레드씩
        //  - 끼워 넣기는 다 읽은 뒤 이 스레드가 단추 차례대로
        // 나눠 읽지 않았으면(PP-OCR 모드·도우미 엔진 없음·단추 1개 이하) false → 부른 쪽이 예전 방식으로 읽는다.
        private bool RecoverButtonsParallel(Bitmap image, Rectangle region, List<DetectedLine> activeUia, string processName,
            CancellationToken cancel, List<DetectedLine> result)
        {
            LastButtonEngines = 0;
            if (activeOcrMode == OcrEngineMode.PaddleXLocal || MaxParallelStrips > 1 || OcrWorkerCount <= 1) return false;
            TesseractEngine tess = engine;
            if (useBestOcr && EnsureBestEngine()) tess = bestEngine;
            bool rented;
            TesseractEngine[] helpers = RentRereadHelpers(ReferenceEquals(tess, bestEngine), out rented);
            if (helpers == null) return false;
            var jobs = new List<ButtonJob>();
            try
            {
                foreach (Rectangle button in ColorControls.Find(image, region))
                {
                    if (cancel.IsCancellationRequested) break;
                    if (activeUia != null && activeUia.Any(u => TextFilters.SharesTextArea(u.Area, button)))
                        continue;
                    Rectangle strip = ColorControls.ExpandButtonStrip(region, button);
                    if (strip.Width < 12 || strip.Height < 12) continue;
                    using (var mask = ColorControls.TextMask(image, strip, button))
                    {
                        var targetSize = new Size(Math.Max(1, (int)Math.Ceiling(strip.Width * 3.0)), Math.Max(1, (int)Math.Ceiling(strip.Height * 3.0)));
                        using (Bitmap sample = RenderPlainSample(mask, new Rectangle(Point.Empty, mask.Size), targetSize, 3))
                            jobs.Add(new ButtonJob { Strip = strip, SplitAt = (button.Right - strip.Left) * 3, Picture = PixConverter.ToPix(sample) });
                    }
                }
                if (jobs.Count > 0)
                {
                    LastButtonEngines = Math.Min(jobs.Count, 1 + helpers.Length);
                    int next = -1;
                    Action<TesseractEngine> work = delegate(TesseractEngine eng)
                    {
                        while (!cancel.IsCancellationRequested)
                        {
                            int i = Interlocked.Increment(ref next);
                            if (i >= jobs.Count) break;
                            ButtonJob job = jobs[i];
                            RecognizeTesseractPix(eng, job.Picture, 0, job.Strip, 3, job.SplitAt, job.Lines);
                        }
                    };
                    var tasks = new List<Task>();
                    int helperCount = Math.Min(helpers.Length, jobs.Count - 1);
                    long[] pins = OcrCorePin.PickMasks(helperCount);
                    for (int k = 0; k < helperCount; k++)
                    {
                        TesseractEngine eng = helpers[k];
                        long pin = pins != null ? pins[k] : 0;
                        tasks.Add(Task.Factory.StartNew(delegate { OcrCorePin.PinCurrentThread(pin); work(eng); }, TaskCreationOptions.LongRunning));
                    }
                    try { work(tess); }
                    finally { Task.WaitAll(tasks.ToArray()); }
                    if (!cancel.IsCancellationRequested)
                        foreach (ButtonJob job in jobs) MergeButtonLabels(result, job.Lines, job.Strip, image.Width, processName);
                }
                return true;
            }
            finally
            {
                foreach (ButtonJob job in jobs) if (job.Picture != null) job.Picture.Dispose();
                if (rented) Monitor.Exit(rereadHelperLock);
            }
        }

        // 그림(또는 그 일부)을 바탕 손질 없이 targetSize 로 옮겨 그린다(단추 글자 그림처럼 이미 손질된 그림용)
        private static Bitmap RenderPlainSample(Bitmap image, Rectangle source, Size targetSize, double scale)
        {
            var sample = new Bitmap(targetSize.Width, targetSize.Height, PixelFormat.Format32bppRgb);
            using (Graphics graphics = Graphics.FromImage(sample))
            {
                graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                if (scale == 1 && source.Size == image.Size) graphics.DrawImageUnscaled(image, Point.Empty);
                else graphics.DrawImage(image, new Rectangle(Point.Empty, targetSize), source, GraphicsUnit.Pixel);
            }
            return sample;
        }

        private List<DetectedLine> Recognize(Bitmap image, Rectangle source, Rectangle region, double scale, int splitAt, bool preprocess, CancellationToken cancel,
            List<Rectangle> skipBoxes = null, int focusY = -1, Action<List<DetectedLine>> onPartial = null)
        {
            var result = new List<DetectedLine>();
            // 2단계 고정밀 읽기: Tesseract 일 때 best 모델 + 최소 1.5배
            TesseractEngine tess = engine;
            if (useBestOcr && activeOcrMode != OcrEngineMode.PaddleXLocal && EnsureBestEngine())
            {
                tess = bestEngine;
                if (scale < BestOcrMinScale) scale = BestOcrMinScale;
            }
            if (draftRead && DraftScale > 0) scale = DraftScale;
            var prepWatch = draftRead ? System.Diagnostics.Stopwatch.StartNew() : null;
            var targetSize = new Size(
                Math.Max(1, (int)Math.Ceiling(region.Width * scale)),
                Math.Max(1, (int)Math.Ceiling(region.Height * scale)));

            // v5.3.40 정밀 읽기: 다른 엔진으로 같은 구역을 함께 읽기 시작한다(끝에서 맞춰 본다)
            bool precise = PreciseUsable(image, source, region, scale, splitAt, preprocess);
            Task<List<DetectedLine>> preciseOther = null;

            // 1) Try local in-memory PaddleOCR/PaddleX deep learning OCR worker when enabled (falls back to built-in Tesseract seamlessly).
            if (activeOcrMode == OcrEngineMode.PaddleXLocal)
            {
                // v6.0.0 PP-OCR 로 화면을 읽을 때는 내장 엔진과 맞춰 보지 않는다(PaddleSoloRead).
                //  - 일꾼이 긴 줄을 나눠 읽게 된 뒤로는 혼자 읽은 결과가 맞춰 본 결과보다 낫고, 내장 엔진을 기다리는 시간(1초 남짓)이 없어진다.
                if (precise && !PaddleSoloRead) preciseOther = StartPreciseTesseract(image, region, cancel);
                // v6.0.0 화면 읽기는 키우지 않고 그대로 보낸다(일꾼이 글 자리를 긴 변 1600 으로 찾는다 — 1.25배로 키워 보낼 때와 정확도가 같고 그림 만들기·보내기가 빠르다).
                //  단추 글자 그림처럼 일부러 키운 그림(preprocess 아님)은 그대로 둔다.
                double paddleScale = scale;
                Size paddleSize = targetSize;
                if (PaddleSoloRead && preprocess && splitAt < 0 && source == region) { paddleScale = 1.0; paddleSize = region.Size; }
                // Zero-copy fast path for full-screen 1.0x capture (avoids allocating & GDI-copying an 8.3 MB 1080p Bitmap every scan).
                if (paddleScale == 1.0 && source.X == 0 && source.Y == 0 && source.Size == image.Size &&
                    image.PixelFormat == PixelFormat.Format32bppRgb)
                {
                    List<DetectedLine> paddleLines;
                    if (paddleOcr.TryRecognize(image, region, paddleScale, splitAt, cancel, out paddleLines, null, skipBoxes, focusY, onPartial) && paddleLines != null)
                        return FinishPrecise(image, region, paddleLines, preciseOther, true, cancel);
                    if (cancel.IsCancellationRequested) return result;
                }
                else
                {
                    using (var paddleSample = new Bitmap(paddleSize.Width, paddleSize.Height, PixelFormat.Format32bppRgb))
                    {
                        using (Graphics graphics = Graphics.FromImage(paddleSample))
                        {
                            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            if (paddleScale == 1 && source.Size == image.Size) graphics.DrawImageUnscaled(image, Point.Empty);
                            else graphics.DrawImage(image, new Rectangle(Point.Empty, paddleSize), source, GraphicsUnit.Pixel);
                        }
                        List<DetectedLine> paddleLines;
                        if (paddleOcr.TryRecognize(paddleSample, region, paddleScale, splitAt, cancel, out paddleLines, null, skipBoxes, focusY, onPartial) && paddleLines != null)
                            return FinishPrecise(image, region, paddleLines, preciseOther, true, cancel);
                        // Never fall through to Tesseract if the scan was cancelled while waiting on PaddleOCR.
                        if (cancel.IsCancellationRequested) return result;
                    }
                }
            }

            // PP-OCR 이 실패해 내장 Tesseract 로 넘어온 경우: 곁들여 읽던 결과는 쓰지 않는다
            if (preciseOther != null) preciseOther = null;
            else if (precise && activeOcrMode != OcrEngineMode.PaddleXLocal) preciseOther = StartPrecisePaddle(image, region, cancel);

            Bitmap sample;
            if (preprocess)
            {
                bool inverted;
                sample = ColorControls.PreprocessForOcr(image, source, targetSize, out inverted);
            }
            else
            {
                sample = RenderPlainSample(image, source, targetSize, scale);
            }
            long profPrep = prepWatch != null ? prepWatch.ElapsedMilliseconds : 0;

            using (sample)
            {
                // 큰 화면은 글자 없는 빈 줄에서 가로 띠로 잘라 여러 CPU 코어로 동시에 읽는다 (고정밀 모델일 때는 한 번에)
                // v5.3.44 개략 읽기는 띠를 더 많이 나눈다(준비된 엔진 수까지). 정확도는 조금 떨어지지만 2단계가 다시 읽는다.
                int stripLimit = MaxParallelStrips;
                if (draftRead)
                {
                    stripLimit = Math.Min(DraftStripCount, 1 + Volatile.Read(ref stripEnginesReady));
                    if (stripLimit < DraftStripCount) WarmDraftEngines();
                }
                var draftProf = draftRead ? System.Diagnostics.Stopwatch.StartNew() : null;
                bool[] forced = null; // 빈 줄이 없어 그냥 자른 경계인가(개략 읽기에서만)
                int overlap = draftRead ? (int)Math.Ceiling(DraftStripOverlapPx * scale) : 0;
                List<int> cuts = ReferenceEquals(tess, engine) ? FindParallelStripCuts(sample, stripLimit, overlap > 0, out forced) : null;
                long profCuts = draftProf != null ? draftProf.ElapsedMilliseconds : 0, profPix = 0, profRead = 0;
                if (draftRead) LastDraftStrips = cuts == null ? 1 : cuts.Count - 1;
                if (cuts == null)
                {
                    RecognizeTesseractPage(tess, sample, 0, region, scale, splitAt, result);
                }
                else
                {
                    int strips = cuts.Count - 1;
                    var parts = new List<DetectedLine>[strips];
                    // 그림 자르기와 Tesseract 용 그림(Pix) 바꾸기는 한 번에 하나씩 해야 한다
                    // (여러 스레드가 동시에 하면 그림이 깨져 낱말 가운데가 빠짐) → 읽기만 동시에
                    var stripPix = new Pix[strips];
                    var stripTop = new int[strips];
                    for (int k = 0; k < strips; k++)
                    {
                        // 그냥 자른 경계는 위아래로 겹쳐 읽는다(경계에 걸친 줄이 잘리지 않게)
                        int top = cuts[k] - (forced != null && forced[k] ? overlap : 0);
                        int bottom = cuts[k + 1] + (forced != null && forced[k + 1] ? overlap : 0);
                        top = Math.Max(0, top);
                        bottom = Math.Min(sample.Height, bottom);
                        stripTop[k] = top;
                        using (Bitmap strip = sample.Clone(new Rectangle(0, top, sample.Width, bottom - top), sample.PixelFormat))
                            stripPix[k] = PixConverter.ToPix(strip);
                    }
                    if (draftProf != null) profPix = draftProf.ElapsedMilliseconds - profCuts;
                    TesseractEngine[] engines = RentStripEngines(strips);
                    try
                    {
                        Parallel.For(0, strips, new ParallelOptions { MaxDegreeOfParallelism = StripsSequentialForTest ? 1 : strips }, delegate(int k)
                        {
                            parts[k] = new List<DetectedLine>();
                            RecognizeTesseractPix(engines[k], stripPix[k], stripTop[k], region, scale, splitAt, parts[k]);
                        });
                    }
                    finally
                    {
                        ReturnStripEngines();
                        for (int k = 0; k < strips; k++) if (stripPix[k] != null) stripPix[k].Dispose();
                    }
                    if (draftProf != null) profRead = draftProf.ElapsedMilliseconds - profCuts - profPix;
                    if (forced != null) MergeOverlappedStrips(parts, cuts, forced, region, scale);
                    for (int k = 0; k < strips; k++) result.AddRange(parts[k]);
                }
                if (draftProf != null)
                    LastDraftProfile = string.Format("그림 준비 {4} · 자를 곳 {0} · 띠 그림 {1} · 읽기 {2} · 띠 {3}", profCuts, profPix, profRead, LastDraftStrips, profPrep);
            }
            // v5.3.37 자신 없는 줄·작은 줄만 잘라 진하게·크게 다시 읽기 (화면 전체 다시 읽기 아님, 줄 자리는 그대로)
            if (preprocess && source == region && !cancel.IsCancellationRequested && !draftRead)
            {
                // v5.3.39 도우미 엔진이 준비돼 있으면 줄을 나눠 읽는다(없으면 예전처럼 차례로). 결과는 같다.
                bool rented = false;
                TesseractEngine[] helpers = WeakLineReader.Enabled ? RentRereadHelpers(ReferenceEquals(tess, bestEngine), out rented) : null;
                try { result = WeakLineReader.Refine(image, result, tess, paddleOcr, cancel, rereadMsAcc, helpers); }
                finally { if (rented) Monitor.Exit(rereadHelperLock); }
                rereadMsAcc += WeakLineReader.LastWorkMs; // 한 화면 예산 누계(나눠 읽어도 예전 방식으로 친 시간)
                rereadWallAcc += WeakLineReader.LastMs;   // 실제로 흐른 시간(단계별 시간 표시용)
            }
            if (preciseOther != null)
            {
                // 화면 전체를 처음 읽는 중이면 맞춰 보기를 옆칸 읽기 뒤로 미룬다(PP-OCR 이 그동안 다 읽으므로 기다리는 시간이 준다)
                DeferredPrecise slot = preciseDeferred;
                if (slot != null && slot.Task == null && region == slot.Region) slot.Task = preciseOther;
                else result = FinishPrecise(image, region, result, preciseOther, false, cancel);
            }
            return result;
        }

        // 한 장(또는 한 띠)을 Tesseract 로 읽어 줄로 묶는다. yOffset: 띠가 원래 그림에서 시작하는 높이(확대된 좌표)
        private static void RecognizeTesseractPage(TesseractEngine eng, Bitmap bmp, int yOffset, Rectangle region,
            double scale, int splitAt, List<DetectedLine> result)
        {
            using (var pix = PixConverter.ToPix(bmp))
                RecognizeTesseractPix(eng, pix, yOffset, region, scale, splitAt, result);
        }

        private static void RecognizeTesseractPix(TesseractEngine eng, Pix pix, int yOffset, Rectangle region,
            double scale, int splitAt, List<DetectedLine> result)
        {
            using (var page = eng.Process(pix, PageSegMode.SparseText))
            using (var lines = page.GetIterator())
            {
                var words = new List<string>();
                var wordBoxes = new List<Rectangle>();
                Rectangle box = Rectangle.Empty, lastWord = Rectangle.Empty;
                float confidence = 0;
                lines.Begin();
                do
                {
                    Rect rawBox;
                    string word = lines.GetText(PageIteratorLevel.Word);
                    if (string.IsNullOrWhiteSpace(word) || !lines.TryGetBoundingBox(PageIteratorLevel.Word, out rawBox)) continue;
                    Rectangle wordBox = Rectangle.FromLTRB(rawBox.X1, rawBox.Y1 + yOffset, rawBox.X2, rawBox.Y2 + yOffset);
                    bool splitBaseline = words.Count > 0 &&
                        Math.Abs((wordBox.Top + wordBox.Bottom) - (lastWord.Top + lastWord.Bottom)) >
                        Math.Max(14 * scale, Math.Min(lastWord.Height, wordBox.Height) * 1.4);
                    if (words.Count > 0 && (lines.IsAtBeginningOf(PageIteratorLevel.TextLine) ||
                        splitBaseline ||
                        (splitAt >= 0 && lastWord.Right <= splitAt && wordBox.Left >= splitAt) ||
                        wordBox.Left - lastWord.Right > Math.Max(10 * scale, lastWord.Height * 1.05)))
                    {
                        TidyWords(words, wordBoxes, ref box, ref confidence);
                        AddRecognizedLine(result, words, box, confidence, region, scale);
                        words.Clear();
                        wordBoxes.Clear();
                        confidence = 0;
                        box = Rectangle.Empty;
                    }
                    box = box.IsEmpty ? wordBox : Rectangle.Union(box, wordBox);
                    lastWord = wordBox;
                    words.Add(word.Trim());
                    wordBoxes.Add(wordBox);
                    confidence += lines.GetConfidence(PageIteratorLevel.Word);
                }
                while (lines.Next(PageIteratorLevel.Word));
                TidyWords(words, wordBoxes, ref box, ref confidence);
                AddRecognizedLine(result, words, box, confidence, region, scale);
            }
        }

        // ── 여러 코어로 나눠 읽기
        private readonly object stripEngineLock = new object();
        private readonly List<TesseractEngine> stripEngines = new List<TesseractEngine>();
        private string tessdataDirectory;
        // 화면을 가로 띠로 나눠 동시에 읽기: 기본은 끔(1).
        // 2026-11-29 실측: 실제 사이트 10곳에서 띠 2~4개로 나누면 인식률이 98.5% → 92~96.7% 로 떨어짐
        // (잘린 띠마다 Tesseract 의 쪽 배치 판단이 달라짐). 빠르지만 정확도가 우선이라 쓰지 않는다.
        internal static int MaxParallelStrips = 1;
        // v5.3.37 단계별 시간 나누기용(한 번 읽기 동안 쌓음)
        private long rereadMsAcc, buttonMsAcc;
        private long rereadWallAcc; // v5.3.39 다시 읽기에 실제로 흐른 시간(한 화면). rereadMsAcc 는 예산 누계(예전 방식으로 친 시간)
        // Tesseract 가 글자 크기를 스스로 짐작(해상도 추정)하면 그림 크기에 따라 결과가 흔들린다 → 고정한다 (0 이면 고정 안 함)
        internal static int TesseractDpi = 0;
        internal static bool StripsSequentialForTest = false; // 시험용: 띠를 차례로 읽기
        internal static int MinBlankRunForCut = 4;            // 띠를 자를 빈 줄이 최소 몇 줄 이어져야 하나(확대 좌표)

        // ── v5.3.39 다시 읽기(②③)를 나눠 읽을 도우미 Tesseract 엔진
        //  주 엔진과 같은 모델·같은 설정으로 만든다. 프로그램이 뜬 뒤 뒤에서 하나씩 만들어 두므로 첫 화면이 느려지지 않는다
        //  (아직 덜 만들어졌으면 만들어진 만큼만 쓴다. 하나도 없으면 예전처럼 주 엔진 하나로 차례로 읽는다).
        internal const int MaxOcrWorkers = 8;
        private readonly object rereadHelperLock = new object();
        private readonly List<TesseractEngine> rereadHelpers = new List<TesseractEngine>();     // 기본 모델
        private readonly List<TesseractEngine> rereadBestHelpers = new List<TesseractEngine>(); // 고정밀 모델(2단계)
        private int ocrWorkerSetting;        // 0 = 자동, 1 = 예전 방식(주 엔진만), 2~8 = 정한 개수
        private volatile bool rereadWarmWanted; // 도우미 엔진을 한 번이라도 쓰려고 했는가
        private int rereadWarmRunning;       // 뒤에서 만드는 중이면 1 (기본 모델)
        private int rereadBestWarmRunning;   // 뒤에서 만드는 중이면 1 (고정밀 모델)

        // 자동: 물리 코어의 절반까지, 최대 4개. 메모리가 8GB 미만이면 2개까지.
        //  (번역기 Bergamot 가 물리 코어 2개를 따로 쓰므로 코어를 다 쓰지 않는다. 실측: 4개를 넘겨도 더 빨라지지 않음)
        internal static int AutoOcrWorkers(int physicalCores, long totalMemoryMb)
        {
            int n = Math.Max(1, Math.Min(4, physicalCores / 2));
            if (totalMemoryMb > 0 && totalMemoryMb < 8000) n = Math.Min(n, 2);
            return n;
        }

        internal void SetOcrWorkers(int count)
        {
            ocrWorkerSetting = Math.Max(0, Math.Min(MaxOcrWorkers, count));
            // 개수를 줄였으면 남는 도우미 엔진을 치워 메모리를 돌려준다(읽는 중이면 그대로 두고 다음에)
            if (Monitor.TryEnter(rereadHelperLock))
            {
                try
                {
                    int keep = Math.Max(0, OcrWorkerCount - 1);
                    foreach (List<TesseractEngine> list in new[] { rereadHelpers, rereadBestHelpers })
                        while (list.Count > keep) { list[list.Count - 1].Dispose(); list.RemoveAt(list.Count - 1); }
                }
                finally { Monitor.Exit(rereadHelperLock); }
            }
            if (rereadWarmWanted) WarmRereadHelpers(false); // 이미 쓰고 있었으면 바뀐 개수만큼 더 만들어 둠
        }

        // 다시 읽기에 쓸 엔진 수(주 엔진 포함)
        internal int OcrWorkerCount
        {
            get
            {
                int setting = ocrWorkerSetting;
                if (setting > 0) return Math.Max(1, Math.Min(setting, Math.Max(1, Environment.ProcessorCount)));
                int physical = OfflineEngine.PhysicalCoreMasks().Count;
                if (physical == 0) physical = Math.Max(1, Environment.ProcessorCount / 2);
                return Math.Min(AutoOcrWorkers(physical, OfflineEngine.TotalMemoryMb()), Math.Max(1, Environment.ProcessorCount));
            }
        }

        internal int RereadHelpersReady { get { lock (rereadHelperLock) return rereadHelpers.Count; } }

        // 도우미 엔진을 뒤에서 만든다(이미 충분하면 아무것도 안 함). best: 고정밀 모델용
        internal void WarmRereadHelpers(bool best)
        {
            if (!best) rereadWarmWanted = true;
            if (disposed || OcrWorkerCount <= 1) return;
            if (best && bestEngine == null) return;
            if (best ? Interlocked.Exchange(ref rereadBestWarmRunning, 1) == 1 : Interlocked.Exchange(ref rereadWarmRunning, 1) == 1) return;
            Task.Run(delegate
            {
                try
                {
                    List<TesseractEngine> list = best ? rereadBestHelpers : rereadHelpers;
                    while (!disposed)
                    {
                        // 엔진 하나 만들 때마다 자물쇠를 놓아, 그 사이 화면 읽기가 만들어진 만큼 쓸 수 있게 한다
                        lock (rereadHelperLock)
                        {
                            if (disposed || list.Count >= OcrWorkerCount - 1) break;
                            list.Add(best ? new TesseractEngine(bestModelDirectory, "eng", EngineMode.LstmOnly)
                                          : CreateTesseractEngine(tessdataDirectory));
                        }
                    }
                }
                catch (Exception error) { System.Diagnostics.Debug.WriteLine("[RereadHelpers] " + error.Message); }
                finally { if (best) Interlocked.Exchange(ref rereadBestWarmRunning, 0); else Interlocked.Exchange(ref rereadWarmRunning, 0); }
            });
        }

        // 지금 쓸 수 있는 도우미 엔진들을 빌린다. rented 가 true 면 다 쓴 뒤 rereadHelperLock 을 풀어야 한다.
        // 모자라면 뒤에서 더 만들기 시작하고, 이번에는 있는 만큼만 쓴다(기다리지 않음).
        private TesseractEngine[] RentRereadHelpers(bool best, out bool rented)
        {
            rented = false;
            int want = OcrWorkerCount - 1;
            if (want <= 0) return null;
            if (!Monitor.TryEnter(rereadHelperLock)) return null; // 뒤에서 엔진을 만드는 중 → 이번 화면은 예전처럼
            List<TesseractEngine> list = best ? rereadBestHelpers : rereadHelpers;
            if (list.Count < want) WarmRereadHelpers(best);
            if (list.Count == 0) { Monitor.Exit(rereadHelperLock); return null; }
            rented = true;
            return list.Take(want).ToArray();
        }

        // 시험용: 도우미 엔진이 다 만들어질 때까지 기다린다
        internal bool WaitRereadHelpers(bool best, int timeoutMs)
        {
            WarmRereadHelpers(best);
            int start = Environment.TickCount;
            while (unchecked(Environment.TickCount - start) < timeoutMs)
            {
                lock (rereadHelperLock)
                    if ((best ? rereadBestHelpers : rereadHelpers).Count >= OcrWorkerCount - 1) return true;
                Thread.Sleep(15);
            }
            return false;
        }

        private static TesseractEngine CreateTesseractEngine(string dir)
        {
            var e = new TesseractEngine(dir, "eng", EngineMode.LstmOnly);
            if (TesseractDpi > 0) e.SetVariable("user_defined_dpi", TesseractDpi.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return e;
        }

        // 0번 띠는 기본 엔진, 나머지는 추가 엔진(처음 쓸 때 만들어 두고 계속 씀)
        private TesseractEngine[] RentStripEngines(int count)
        {
            Monitor.Enter(stripEngineLock);
            var arr = new TesseractEngine[count];
            arr[0] = engine;
            for (int i = 1; i < count; i++)
            {
                while (stripEngines.Count < i)
                    stripEngines.Add(CreateTesseractEngine(tessdataDirectory));
                arr[i] = stripEngines[i - 1];
            }
            Volatile.Write(ref stripEnginesReady, stripEngines.Count);
            return arr;
        }

        private void ReturnStripEngines()
        {
            Monitor.Exit(stripEngineLock);
        }

        // 겹쳐 읽은 띠들에서, 그냥 자른 경계 근처의 줄을 한쪽만 남긴다.
        //  - 줄 가운데가 자기 띠 범위(±3px) 밖이면 버린다(이웃 띠가 온전히 읽었다)
        //  - 그래도 두 띠에 모두 남은 같은 줄은 자신 있는 쪽만 남긴다
        internal static void MergeOverlappedStrips(List<DetectedLine>[] parts, List<int> cuts, bool[] forced, Rectangle region, double scale)
        {
            const int tol = 3;
            int strips = parts.Length;
            for (int k = 0; k < strips; k++)
            {
                bool cutTop = forced[k], cutBottom = forced[k + 1];
                if (!cutTop && !cutBottom) continue;
                double ownTop = region.Y + cuts[k] / scale, ownBottom = region.Y + cuts[k + 1] / scale;
                parts[k].RemoveAll(line =>
                {
                    double cy = line.Area.Top + line.Area.Height / 2.0;
                    return (cutTop && cy < ownTop - tol) || (cutBottom && cy >= ownBottom + tol);
                });
            }
            for (int k = 0; k + 1 < strips; k++)
            {
                if (!forced[k + 1]) continue;
                List<DetectedLine> upper = parts[k], lower = parts[k + 1];
                for (int i = upper.Count - 1; i >= 0; i--)
                {
                    Rectangle a = upper[i].Area;
                    for (int j = lower.Count - 1; j >= 0; j--)
                    {
                        Rectangle b = lower[j].Area;
                        Rectangle x = Rectangle.Intersect(a, b);
                        if (x.Width <= 0 || x.Height <= 0) continue;
                        long small = Math.Min((long)a.Width * a.Height, (long)b.Width * b.Height);
                        if ((long)x.Width * x.Height * 2 < small) continue;
                        if (upper[i].Confidence >= lower[j].Confidence) lower.RemoveAt(j);
                        else { upper.RemoveAt(i); break; }
                    }
                }
            }
        }

        // 확대된 그림에서 글자 없는 빈 가로줄을 찾아 띠 경계를 정한다. 나눌 필요가 없으면 null.
        // forceCuts: 빈 줄이 없는 자리도 그냥 자른다(forced 에 표시). 부른 쪽이 그 경계를 겹쳐 읽어야 한다.
        private static unsafe List<int> FindParallelStripCuts(Bitmap sample, int strips, bool forceCuts, out bool[] forced)
        {
            forced = null;
            int w = sample.Width, h = sample.Height;
            if (strips < 2 || h < 500 || (long)w * h < 900000L) return null;
            if (sample.PixelFormat != PixelFormat.Format32bppRgb && sample.PixelFormat != PixelFormat.Format32bppArgb) return null;

            var rowInk = new int[h];
            BitmapData data = sample.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, sample.PixelFormat);
            try
            {
                // 바로 위 줄과 밝기가 달라지는 픽셀 수를 센다.
                // 줄 사이 빈 칸은 위아래가 똑같아서 0 에 가깝고(회색 여백·카드 바탕도 위아래로는 같음),
                // 글자가 지나가는 줄은 위아래가 계속 달라진다. 확대로 흐려진 글자도 놓치지 않는다.
                // 가로 방향 밝기 변화(2픽셀 간격)도 함께 본다: 글자 줄은 획마다 밝음↔어두움이 되풀이된다.
                rowInk[0] = 1;
                // v5.3.44 가로줄마다 따로 세므로 여러 코어로 나눠 센다(결과는 차례로 셀 때와 같다)
                IntPtr scan0 = data.Scan0;
                int stride = data.Stride;
                Parallel.For(1, h, delegate(int y)
                {
                    byte* row = (byte*)scan0 + (long)y * stride;
                    byte* up = row - stride;
                    int changed = 0, across = 0;
                    for (int x = 0; x < w; x++)
                    {
                        byte* p = row + x * 4;
                        byte* q = up + x * 4;
                        int d = Math.Abs(p[0] - q[0]) + Math.Abs(p[1] - q[1]) + Math.Abs(p[2] - q[2]);
                        if (d > 60) changed++;
                        if (x >= 2)
                        {
                            byte* r = p - 8;
                            int dx = Math.Abs(p[0] - r[0]) + Math.Abs(p[1] - r[1]) + Math.Abs(p[2] - r[2]);
                            if (dx > 90) across++;
                        }
                    }
                    rowInk[y] = (changed <= 2 && across <= 12) ? 0 : changed + across;
                });
            }
            finally
            {
                sample.UnlockBits(data);
            }

            var cuts = new List<int> { 0 };
            var forcedList = new List<bool> { false };
            int window = h / (strips * 2);
            for (int k = 1; k < strips; k++)
            {
                int ideal = h * k / strips;
                int best = -1, bestDist = int.MaxValue;
                // 빈 줄이 4줄 이상 이어지는 곳의 가운데를 고른다
                for (int y = Math.Max(cuts[cuts.Count - 1] + 40, ideal - window); y <= Math.Min(h - 41, ideal + window); y++)
                {
                    if (rowInk[y] > 0) continue;
                    int a = y, b = y;
                    while (a > 0 && rowInk[a - 1] == 0) a--;
                    while (b < h - 1 && rowInk[b + 1] == 0) b++;
                    if (b - a + 1 < MinBlankRunForCut) { y = b; continue; }
                    int mid = (a + b) / 2;
                    int dist = Math.Abs(mid - ideal);
                    if (dist < bestDist) { bestDist = dist; best = mid; }
                    y = b;
                }
                if (best > cuts[cuts.Count - 1] + 40) { cuts.Add(best); forcedList.Add(false); }
                else if (forceCuts && ideal > cuts[cuts.Count - 1] + 40 && ideal < h - 40)
                {
                    // 넓은 빈 칸이 없다: 그 자리에서 자르되, 가까이에 글자가 안 지나가는 가로줄(줄 사이 좁은 틈)이 있으면 거기로 옮긴다
                    int at = ideal;
                    for (int d = 1; d <= window; d++)
                    {
                        int up = ideal - d, down = ideal + d;
                        if (up > cuts[cuts.Count - 1] + 40 && rowInk[up] == 0) { at = up; break; }
                        if (down < h - 40 && rowInk[down] == 0) { at = down; break; }
                    }
                    if (rowInk[ideal] == 0) at = ideal;
                    cuts.Add(at);
                    forcedList.Add(true);
                }
            }
            cuts.Add(h);
            forcedList.Add(false);
            if (cuts.Count < 3) return null;
            if (forceCuts) forced = forcedList.ToArray();
            return cuts;
        }

        private static void TidyWords(List<string> words, List<Rectangle> boxes, ref Rectangle box, ref float confidence)
        {
            DropRules(words, boxes, ref box, ref confidence);
            int before = words.Count;
            DropLeadingIcon(words, boxes, ref box, ref confidence);
            if (words.Count < before) DropRules(words, boxes, ref box, ref confidence);     // 세로선 뒤에 지시선이 이어진 것("| ——. CROWN")
            TrimTallWord(words, boxes, ref box);
        }

        // v6.0.4 도면의 지시선이나 칸 선을 글자로 읽어 줄 앞뒤에 붙인 것("——. CROWN CONCRETE"): 글 높이의 두 배가 넘게 긴 줄표를 뗀다.
        // 인용의 "— 이름", 목록의 "- 항목" 은 짧으므로 그대로 남는다.
        internal static void DropRules(List<string> words, List<Rectangle> boxes, ref Rectangle box, ref float confidence)
        {
            if (boxes.Count != words.Count) return;
            for (int side = 0; side < 2; side++)
                while (words.Count > 1)
                {
                    int at = side == 0 ? 0 : words.Count - 1, next = side == 0 ? 1 : words.Count - 2;
                    if (!IsRule(words[at]) || boxes[at].Width <= Math.Max(12, boxes[next].Height * 2)) break;
                    confidence -= confidence / words.Count;
                    words.RemoveAt(at);
                    boxes.RemoveAt(at);
                    box = boxes[0];
                    for (int i = 1; i < boxes.Count; i++) box = Rectangle.Union(box, boxes[i]);
                }
        }

        private static bool IsRule(string word)
        {
            int dashes = 0;
            foreach (char c in word)
            {
                if ("—–-―─_=~".IndexOf(c) >= 0) dashes++;
                else if (".,:·'’`".IndexOf(c) < 0) return false;
            }
            return dashes > 0;
        }

        // v6.0.4 글 옆을 지나는 사선·칸 선이 낱말 상자에 붙어 한 낱말만 키가 훌쩍 커진 것: 나머지 낱말의 높이에 맞춘다.
        // 정말 큰 글자("$49")는 너비도 크므로 건드리지 않는다.
        internal static void TrimTallWord(List<string> words, List<Rectangle> boxes, ref Rectangle box)
        {
            if (words.Count < 3 || boxes.Count != words.Count) return;
            for (int i = 0; i < words.Count; i++)
            {
                int top = int.MaxValue, bottom = int.MinValue, tallest = 0, others = 0;
                double size = 0;
                for (int k = 0; k < words.Count; k++)
                {
                    if (k == i || !HasTallLetter(words[k])) continue;
                    others++;
                    tallest = Math.Max(tallest, boxes[k].Height);
                    top = Math.Min(top, boxes[k].Top);
                    bottom = Math.Max(bottom, boxes[k].Bottom);
                    size += boxes[k].Width / WordGaps.EmWidth(words[k]);
                }
                Rectangle b = boxes[i];
                if (others < 2 || tallest < 6 || b.Height * 10 < tallest * 16 || bottom - top > tallest * 3 / 2) continue;
                if (b.Width / WordGaps.EmWidth(words[i]) > size / others * 1.4 || b.Top > bottom || b.Bottom < top) continue;
                int slack = Math.Max(1, tallest / 6);
                boxes[i] = Rectangle.FromLTRB(b.Left, Math.Max(b.Top, top - slack), b.Right, Math.Min(b.Bottom, bottom + slack));
                box = boxes[0];
                for (int k = 1; k < boxes.Count; k++) box = Rectangle.Union(box, boxes[k]);
                return;
            }
        }

        private static bool HasTallLetter(string word)
        {
            foreach (char c in word) if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || "bdfhklt".IndexOf(c) >= 0) return true;
            return false;
        }

        // 세로줄이 글자 I 처럼 옆 낱말과 같은 줄에 서 있는가. 인용문 옆의 막대나 글자 칸의 커서는 글자 아래로 내려가고 위로도 길다
        //  (이것을 I 로 읽으면 "can be used" 가 "I can be used" 가 된다)
        internal static bool StandsLikeLetter(Rectangle bar, Rectangle next)
        {
            return bar.Bottom <= next.Bottom + Math.Max(1, next.Height / 12) && bar.Top * 2 >= next.Top * 2 - next.Height &&
                next.Left - bar.Right <= Math.Max(bar.Height, 4);
        }

        // 줄 맨 앞 한 글자짜리 조각이 뒤 글자보다 뚜렷하게 크면(검색 돋보기 "Q", 선택 단추 "O"·"©") 글자가 아니라 아이콘이다.
        // 줄 글자와 자리에서 빼서, 덮개가 아이콘을 가리거나 글자 크기를 아이콘 높이로 잘못 재지 않게 한다.
        internal static void DropLeadingIcon(List<string> words, List<Rectangle> boxes, ref Rectangle box, ref float confidence)
        {
            if (words.Count < 2 || boxes.Count != words.Count) return;
            string w0 = words[0];
            if (w0.Length < 1 || w0.Length > 2) return;
            // 문장 첫머리의 "I" 를 세로줄로 읽은 것("| agree to the terms")은 아이콘이 아니다
            if (w0 == "|" && OcrTextFixer.GoesWithI(words[1], words.Count) && StandsLikeLetter(boxes[0], boxes[1])) { words[0] = "I"; return; }
            char ch = w0[0];
            if (w0.Length == 2 && (char.IsLetterOrDigit(ch) || char.IsLetterOrDigit(w0[1]))) return;
            if (char.IsDigit(ch) || ch == 'A' || ch == 'a' || ch == 'I' || ch == '(' || ch == '[' || ch == '"' ||
                ch == '\'' || ch == '-' || ch == '$' || ch == '#' || ch == '+' || ch == '*') return;
            int h0 = boxes[0].Height, h1 = boxes[1].Height;
            bool tall = h0 * 100 >= h1 * 125;
            bool symbol = !char.IsLetter(ch);
            if (!(tall || (symbol && h0 * 100 >= h1 * 90))) return;
            float perWord = confidence / words.Count;
            words.RemoveAt(0);
            boxes.RemoveAt(0);
            confidence -= perWord;
            box = boxes[0];
            for (int i = 1; i < boxes.Count; i++) box = Rectangle.Union(box, boxes[i]);
        }

        private static void AddRecognizedLine(List<DetectedLine> result, List<string> words, Rectangle box,
            float confidence, Rectangle region, double scale)
        {
            if (words.Count == 0) return;
            Rectangle area = Rectangle.Intersect(region, Rectangle.FromLTRB(
                region.X + (int)Math.Floor(box.Left / scale) - 2, region.Y + (int)Math.Floor(box.Top / scale) - 2,
                region.X + (int)Math.Ceiling(box.Right / scale) + 2, region.Y + (int)Math.Ceiling(box.Bottom / scale) + 2));
            if (area.Width >= 6 && area.Height >= 6)
            {
                // 줄 앞 아이콘 조각 떼기·"A"/"I" 붙음 띄우기
                string text = OcrTextFixer.Fix(string.Join(" ", words));
                if (!string.IsNullOrWhiteSpace(text))
                    result.Add(new DetectedLine(text, area, confidence / words.Count));
            }
        }

        // Extracts multi-line source code text from a cropped screenshot with dark-mode auto-inversion.
        internal string ReadCodeFromImage(Bitmap image, OcrEngineMode ocrMode = OcrEngineMode.TesseractBuiltIn)
        {
            if (image == null || image.Width < 8 || image.Height < 8) return "";
            lock (translateLock)
            {
                if (disposed) return "";
                var full = new Rectangle(Point.Empty, image.Size);
                long pixelArea = (long)image.Width * image.Height;
                double scale = pixelArea <= 750000 ? 2.0 : (pixelArea <= 1600000 ? 1.5 : 1.0);
                var targetSize = new Size(
                    Math.Max(1, (int)Math.Ceiling(image.Width * scale)),
                    Math.Max(1, (int)Math.Ceiling(image.Height * scale)));

                if (ocrMode == OcrEngineMode.PaddleXLocal)
                {
                    List<DetectedLine> paddleLines;
                    if (paddleOcr.TryRecognize(image, full, 1.0, -1, CancellationToken.None, out paddleLines) &&
                        paddleLines != null && paddleLines.Count > 0)
                    {
                        // Strict total-order sort by (Top, Left) followed by visual row grouping (never violates transitivity).
                        paddleLines.Sort((a, b) =>
                        {
                            int cmp = a.Area.Top.CompareTo(b.Area.Top);
                            return cmp != 0 ? cmp : a.Area.Left.CompareTo(b.Area.Left);
                        });
                        var orderedLines = new List<DetectedLine>(paddleLines.Count);
                        var rowGroup = new List<DetectedLine>();
                        int rowY = 0, rowH = 16;
                        for (int i = 0; i < paddleLines.Count; i++)
                        {
                            DetectedLine cur = paddleLines[i];
                            if (rowGroup.Count == 0)
                            {
                                rowY = cur.Area.Top;
                                rowH = Math.Max(8, cur.Area.Height);
                                rowGroup.Add(cur);
                            }
                            else if (Math.Abs(cur.Area.Top - rowY) <= Math.Max(8, Math.Min(rowH, cur.Area.Height) / 2))
                            {
                                rowGroup.Add(cur);
                            }
                            else
                            {
                                rowGroup.Sort((a, b) => a.Area.Left.CompareTo(b.Area.Left));
                                orderedLines.AddRange(rowGroup);
                                rowGroup.Clear();
                                rowY = cur.Area.Top;
                                rowH = Math.Max(8, cur.Area.Height);
                                rowGroup.Add(cur);
                            }
                        }
                        if (rowGroup.Count > 0)
                        {
                            rowGroup.Sort((a, b) => a.Area.Left.CompareTo(b.Area.Left));
                            orderedLines.AddRange(rowGroup);
                        }
                        paddleLines = orderedLines;
                        var sb = new System.Text.StringBuilder();
                        int lastBottom = int.MinValue;
                        for (int i = 0; i < paddleLines.Count; i++)
                        {
                            DetectedLine dl = paddleLines[i];
                            if (i > 0)
                            {
                                if (dl.Area.Top >= lastBottom - Math.Max(6, dl.Area.Height / 2))
                                    sb.AppendLine();
                                else
                                    sb.Append(' ');
                            }
                            sb.Append(dl.Text);
                            lastBottom = Math.Max(lastBottom, dl.Area.Bottom);
                        }
                        string joined = sb.ToString().Trim();
                        if (!string.IsNullOrWhiteSpace(joined)) return joined;
                    }
                }

                bool inverted;
                using (Bitmap sample = ColorControls.PreprocessForOcr(image, full, targetSize, out inverted))
                using (var pix = PixConverter.ToPix(sample))
                {
                    string raw = "";
                    using (var page = engine.Process(pix, PageSegMode.SingleBlock))
                        raw = page.GetText() ?? "";
                    if (string.IsNullOrWhiteSpace(raw))
                    {
                        using (var page = engine.Process(pix, PageSegMode.Auto))
                            raw = page.GetText() ?? "";
                    }

                    string[] split = raw.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
                    var cleaned = new List<string>(split.Length);
                    bool lastBlank = true;
                    for (int i = 0; i < split.Length; i++)
                    {
                        string line = split[i].TrimEnd();
                        if (line.Trim().Length == 0)
                        {
                            if (!lastBlank) cleaned.Add("");
                            lastBlank = true;
                        }
                        else
                        {
                            cleaned.Add(line);
                            lastBlank = false;
                        }
                    }
                    while (cleaned.Count > 0 && cleaned[cleaned.Count - 1].Length == 0)
                        cleaned.RemoveAt(cleaned.Count - 1);
                    return string.Join(Environment.NewLine, cleaned.ToArray());
                }
            }
        }

        public void Dispose()
        {
            disposed = true;
            offline.Dispose();
            paddleOcr.Dispose();
            phraseBook.Dispose();

            if (Monitor.TryEnter(translateLock, 3000))
            {
                try
                {
                    engine.Dispose();
                    if (bestEngine != null) { bestEngine.Dispose(); bestEngine = null; }
                    lock (preciseTessLock) { if (preciseTessEngine != null) { preciseTessEngine.Dispose(); preciseTessEngine = null; } }
                    lock (stripEngineLock)
                    {
                        foreach (TesseractEngine se in stripEngines) se.Dispose();
                        stripEngines.Clear();
                    }
                    lock (rereadHelperLock)
                    {
                        foreach (TesseractEngine he in rereadHelpers) he.Dispose();
                        rereadHelpers.Clear();
                        foreach (TesseractEngine he in rereadBestHelpers) he.Dispose();
                        rereadBestHelpers.Clear();
                    }
                    if (previousImage != null) { previousImage.Dispose(); previousImage = null; }
                    if (judgedImage != null) { judgedImage.Dispose(); judgedImage = null; }
                    if (spareImage != null) { spareImage.Dispose(); spareImage = null; }
                    if (probeImage != null) { probeImage.Dispose(); probeImage = null; }
                }
                finally { Monitor.Exit(translateLock); }
            }
            if (Monitor.TryEnter(pageProbeLock, 1000))
            {
                try { if (pageProbeImage != null) { pageProbeImage.Dispose(); pageProbeImage = null; } }
                finally { Monitor.Exit(pageProbeLock); }
            }
        }
    }
}
