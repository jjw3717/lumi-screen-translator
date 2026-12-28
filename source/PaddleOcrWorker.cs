using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace Lumi
{
    internal enum OcrEngineMode
    {
        TesseractBuiltIn = 0,
        PaddleXLocal = 1
    }

    internal sealed class PaddleOcrItem
    {
        internal string Text;
        internal int X;
        internal int Y;
        internal int W;
        internal int H;
        internal float Confidence;
    }

    // Persistent local Python worker running PaddleX General OCR pipeline:
    //   from paddlex import create_pipeline
    //   pipeline = create_pipeline(pipeline="OCR")
    //   output = pipeline.predict(input=img_bgr)
    // All captured images are transferred in-memory (RAM) as base64 PNG over stdin/stdout pipes
    // and never written to disk or sent over the network.
    internal sealed class PaddleOcrWorker : IDisposable
    {
        private readonly string engineDirectory;
        private readonly bool mockMode;
        private readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
        private readonly object workerLock = new object();
        private readonly object writeLock = new object();   // v6.0.4 그림 보내기 차례(workerLock 을 쥔 채 보내면 IsReady 를 묻는 화면 스레드가 함께 멈춘다)
        private readonly ProcessJob job = new ProcessJob();
        private readonly Dictionary<int, TaskCompletionSource<List<PaddleOcrItem>>> pendingRequests =
            new Dictionary<int, TaskCompletionSource<List<PaddleOcrItem>>>();
        private readonly Dictionary<int, Action<List<PaddleOcrItem>>> partialCallbacks =
            new Dictionary<int, Action<List<PaddleOcrItem>>>();

        private Process worker;
        private TaskCompletionSource<bool> readySignal;
        private Task<List<PaddleOcrItem>> activeWorkerTask;
        private bool useBinaryIpc;
        private int nextRequestId;
        private DateTime retryAfter;
        private string lastError = "";
        private string activeEngineName = "";
        private string activeGpuName = "";
        private volatile bool disposed;
        private volatile bool everReady;

        // v6.0.4 읽기 프로그램이 스스로 하던 조각(글자 줄) 기억은 그림을 듬성듬성 본 값으로 같은 줄인지 가려서,
        //  숫자 하나만 다른 긴 줄에 다른 줄의 글을 내놓았다(실측: 120줄 중 15줄이 틀린 숫자). 그래서 그 기억은 끄고(StartLocked),
        //  그림 전체가 점 하나까지 같을 때만 앞의 결과를 다시 쓴다(1단계가 읽은 화면을 2단계가 또 읽는 경우).
        private const int RememberedPictures = 12;
        private readonly List<KeyValuePair<string, List<PaddleOcrItem>>> pictures = new List<KeyValuePair<string, List<PaddleOcrItem>>>();

        // 한 번 준비됐던 프로그램이 지금은 꺼져 있는가
        internal bool StoppedAfterReady { get { return everReady && !disposed && !IsReady; } }

        internal event Action ReadyChanged;

        internal static string FindRustWorkerExecutable(string engineDirectory)
        {
            if (string.IsNullOrEmpty(engineDirectory)) return null;
            string rustDir = Path.Combine(engineDirectory, "rust-ocr");
            string exe = Path.Combine(rustDir, "lumi-ocr.exe");
            if (File.Exists(exe) &&
                File.Exists(Path.Combine(rustDir, "onnxruntime.dll")) &&
                File.Exists(Path.Combine(rustDir, "ch_PP-OCRv4_det_mobile.onnx")) &&
                File.Exists(Path.Combine(rustDir, "en_PP-OCRv4_rec_mobile.onnx")) &&
                File.Exists(Path.Combine(rustDir, "en_dict.json")))
                return exe;
            return null;
        }

        private static readonly object probeLock = new object();
        private static DateTime lastProbeUtc;
        private static bool cachedProbeAvailable;
        private static string cachedProbeStatus = "";
        private static string cachedPythonPath = "";

        internal PaddleOcrWorker(string engineDirectory, bool mockMode = false)
        {
            this.engineDirectory = engineDirectory;
            this.mockMode = mockMode;
        }

        internal string WorkerScriptPath
        {
            get { return Path.Combine(engineDirectory, "paddle_ocr_worker.py"); }
        }

        internal string InstallerScriptPath
        {
            get { return Path.Combine(engineDirectory, "Install-PaddleX.ps1"); }
        }

        internal bool JobObjectActive
        {
            get { return job.Active; }
        }

        internal string LastError
        {
            get { return lastError; }
        }

        internal string ActiveEngineName
        {
            get { return activeEngineName; }
        }

        internal string ActiveGpuName
        {
            get { return activeGpuName; }
        }

        internal static string FormatModelLabel(string engineDirectory, bool isReady, string engineName, string gpuName, out string fullTooltip)
        {
            string eng = engineName ?? "";
            string gpu = gpuName ?? "";
            if (!string.IsNullOrEmpty(eng))
            {
                if (eng.IndexOf("Rust-DirectML", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    fullTooltip = string.IsNullOrEmpty(gpu)
                        ? "네이티브 Rust ONNX Runtime · PP-OCRv4 Mobile (DirectML GPU)"
                        : "네이티브 Rust ONNX Runtime · PP-OCRv4 Mobile · DirectML GPU (" + gpu + ")";
                    return "PP-OCRv4 (DirectML GPU)";
                }
                if (eng.IndexOf("Rust", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    fullTooltip = "네이티브 Rust ONNX Runtime · PP-OCRv4 Mobile (멀티코어 CPU)";
                    return "PP-OCRv4 (ONNX CPU)";
                }
                if (eng.IndexOf("PaddleOCR-DirectML", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    fullTooltip = "Python RapidOCR/ONNX · PP-OCRv4 Mobile (DirectML GPU)";
                    return "PP-OCRv4 Python (DirectML GPU)";
                }
                if (eng.IndexOf("PaddleOCR", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    fullTooltip = "Python RapidOCR/ONNX · PP-OCRv4 Mobile (CPU 병렬)";
                    return "PP-OCRv4 Python (CPU)";
                }
                if (eng.IndexOf("PaddleX", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    fullTooltip = "Python PaddleX · PP-OCRv5 Mobile 파이프라인";
                    return "PaddleX PP-OCRv5 Mobile";
                }
                fullTooltip = eng + (string.IsNullOrEmpty(gpu) ? "" : " (" + gpu + ")");
                return eng;
            }

            string rustExe = FindRustWorkerExecutable(engineDirectory);
            if (!string.IsNullOrEmpty(rustExe))
            {
                bool hasDml = File.Exists(Path.Combine(Path.GetDirectoryName(rustExe), "DirectML.dll"));
                if (hasDml)
                {
                    fullTooltip = "네이티브 Rust ONNX Runtime · PP-OCRv4 Mobile (DirectML GPU" + (isReady ? " 준비됨)" : " 대기/초기화 중)");
                    return isReady ? "PP-OCRv4 (DirectML GPU)" : "PP-OCRv4 (DirectML GPU · 준비 중)";
                }
                fullTooltip = "네이티브 Rust ONNX Runtime · PP-OCRv4 Mobile (ONNX CPU" + (isReady ? " 준비됨)" : " 대기/초기화 중)");
                return isReady ? "PP-OCRv4 (ONNX CPU)" : "PP-OCRv4 (ONNX CPU · 준비 중)";
            }

            fullTooltip = "PaddleX 로컬 OCR (" + (isReady ? "준비됨" : "대기/준비 중") + ")";
            return isReady ? "PaddleX OCR" : "PaddleX OCR (준비 중)";
        }

        internal bool IsReady
        {
            get
            {
                lock (workerLock)
                    return worker != null && !worker.HasExited && readySignal != null &&
                        readySignal.Task.IsCompleted && !readySignal.Task.IsFaulted && readySignal.Task.Result;
            }
        }

        internal static void ResetProbeCache()
        {
            lock (probeLock)
            {
                lastProbeUtc = DateTime.MinValue;
            }
        }

        internal static string FindPythonExecutable(string engineDirectory, bool preferPaddleVenv)
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var candidates = new List<string>();
            if (preferPaddleVenv)
            {
                if (!string.IsNullOrEmpty(localAppData))
                    candidates.Add(Path.Combine(localAppData, @"Lumi\paddlex-venv\Scripts\python.exe"));
                if (!string.IsNullOrEmpty(engineDirectory))
                    candidates.Add(Path.Combine(engineDirectory, @"paddlex-venv\Scripts\python.exe"));
            }

            if (!string.IsNullOrEmpty(localAppData))
            {
                candidates.Add(Path.Combine(localAppData, @"Programs\Python\Python312\python.exe"));
                candidates.Add(Path.Combine(localAppData, @"Programs\Python\Python311\python.exe"));
                candidates.Add(Path.Combine(localAppData, @"Programs\Python\Python310\python.exe"));
                candidates.Add(Path.Combine(localAppData, @"Python\bin\python.exe"));
            }
            candidates.Add(@"C:\Python312\python.exe");
            candidates.Add(@"C:\Python311\python.exe");
            candidates.Add(@"C:\Python310\python.exe");

            for (int i = 0; i < candidates.Count; i++)
            {
                string path = candidates[i];
                if (IsUsablePythonBinary(path)) return path;
            }

            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            string[] dirs = pathEnv.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < dirs.Length; i++)
            {
                try
                {
                    string candidate = Path.Combine(dirs[i].Trim(), "python.exe");
                    if (IsUsablePythonBinary(candidate)) return candidate;
                }
                catch { }
            }
            return null;
        }

        private static bool IsUsablePythonBinary(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return false;
            try
            {
                // Skip 0-byte Windows Store app execution alias stubs in WindowsApps.
                var info = new FileInfo(path);
                if (info.Length == 0) return false;
                if (path.IndexOf("WindowsApps", StringComparison.OrdinalIgnoreCase) >= 0 && info.Length < 32768)
                    return false;
                return true;
            }
            catch { return false; }
        }

        internal static bool ProbeAvailability(string engineDirectory, bool forceRefresh, out string statusText)
        {
            lock (probeLock)
            {
                if (!forceRefresh && (DateTime.UtcNow - lastProbeUtc).TotalSeconds < 12 && !string.IsNullOrEmpty(cachedProbeStatus))
                {
                    statusText = cachedProbeStatus;
                    return cachedProbeAvailable;
                }
            }

            // 1) Prefer self-contained native Rust DirectML/ONNX OCR binary when bundled (zero Python required).
            string rustExe = FindRustWorkerExecutable(engineDirectory);
            if (!string.IsNullOrEmpty(rustExe))
            {
                try
                {
                    var rPsi = new ProcessStartInfo
                    {
                        FileName = rustExe,
                        Arguments = "--check",
                        WorkingDirectory = Path.GetDirectoryName(rustExe),
                        CreateNoWindow = true,
                        UseShellExecute = false,
                        WindowStyle = ProcessWindowStyle.Hidden,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        StandardOutputEncoding = Encoding.UTF8,
                        StandardErrorEncoding = Encoding.UTF8
                    };
                    using (Process rProc = Process.Start(rPsi))
                    {
                        rProc.BeginErrorReadLine();
                        string stdout = ProcessTimeout.ReadStdout(rProc, 5000);
                        string jsonLine = ExtractLastJsonObjectLine(stdout);
                        var serializer = new JavaScriptSerializer();
                        var dict = !string.IsNullOrEmpty(jsonLine)
                            ? serializer.DeserializeObject(jsonLine) as Dictionary<string, object>
                            : null;
                        bool avail = dict != null && dict.ContainsKey("available") && dict["available"] is bool && (bool)dict["available"];
                        if (avail)
                        {
                            string eng = dict.ContainsKey("engine") && dict["engine"] != null ? dict["engine"].ToString() : "Rust-DirectML-GPU";
                            statusText = string.Format("✓ {0} 준비됨 (네이티브 Rust · Python 불필요)", eng);
                            lock (probeLock)
                            {
                                cachedProbeAvailable = true;
                                cachedProbeStatus = statusText;
                                cachedPythonPath = rustExe;
                                lastProbeUtc = DateTime.UtcNow;
                            }
                            return true;
                        }
                    }
                }
                catch { }
            }

            string script = Path.Combine(engineDirectory ?? "", "paddle_ocr_worker.py");
            if (!File.Exists(script))
            {
                statusText = "engine\\paddle_ocr_worker.py 스크립트를 찾지 못했습니다.";
                return false;
            }

            string py = FindPythonExecutable(engineDirectory, true);
            if (string.IsNullOrEmpty(py))
            {
                statusText = "Python이 설치되어 있지 않습니다. [PaddleX 설치] 클릭 시 자동 구성을 안내하며, 미설치 시 내장 Tesseract로 동작합니다.";
                lock (probeLock)
                {
                    cachedProbeAvailable = false;
                    cachedProbeStatus = statusText;
                    cachedPythonPath = "";
                    lastProbeUtc = DateTime.UtcNow;
                }
                return false;
            }

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = py,
                    Arguments = "\"" + script + "\" --check",
                    WorkingDirectory = engineDirectory,
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };
                psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
                psi.EnvironmentVariables["FLAGS_use_mkldnn"] = "0";
                psi.EnvironmentVariables["PADDLE_PDX_ENABLE_MKLDNN_BYDEFAULT"] = "False";
                psi.EnvironmentVariables["PADDLE_PDX_DISABLE_MODEL_SOURCE_CHECK"] = "True";
                using (Process proc = Process.Start(psi))
                {
                    // Drain stderr asynchronously so Paddle C++ warnings never deadlock stdout.
                    proc.BeginErrorReadLine();
                    string stdout = ProcessTimeout.ReadStdout(proc, 15000);
                    string jsonLine = ExtractLastJsonObjectLine(stdout);
                    var serializer = new JavaScriptSerializer();
                    var dict = !string.IsNullOrEmpty(jsonLine)
                        ? serializer.DeserializeObject(jsonLine) as Dictionary<string, object>
                        : null;
                    bool avail = dict != null && dict.ContainsKey("available") && dict["available"] is bool && (bool)dict["available"];
                    string pyVer = dict != null && dict.ContainsKey("python") && dict["python"] != null ? dict["python"].ToString() : "";
                    string reason = dict != null && dict.ContainsKey("reason") && dict["reason"] != null ? dict["reason"].ToString() : "";

                    if (avail)
                    {
                        string eng = dict != null && dict.ContainsKey("engine") && dict["engine"] != null ? dict["engine"].ToString() : "PaddleX";
                        statusText = string.Format("✓ {0} 준비됨 (Python {1} · 버전업 시 재설치 불필요)", eng, pyVer);
                    }
                    else
                    {
                        statusText = string.Format("PaddleX 미준비 (Python {0}{1}) — [PaddleX 설치] 실행 필요",
                            string.IsNullOrEmpty(pyVer) ? "감지됨" : pyVer,
                            string.IsNullOrEmpty(reason) ? "" : " · " + reason);
                    }

                    lock (probeLock)
                    {
                        cachedProbeAvailable = avail;
                        cachedProbeStatus = statusText;
                        cachedPythonPath = py;
                        lastProbeUtc = DateTime.UtcNow;
                    }
                    return avail;
                }
            }
            catch (Exception err)
            {
                statusText = "PaddleX 상태 확인 실패 (" + err.Message + ") · 내장 Tesseract로 자동 작동";
                return false;
            }
        }

        private static string ExtractLastJsonObjectLine(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "";
            string[] lines = text.Replace('\r', '\n').Split('\n');
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                string trimmed = lines[i].Trim();
                if (trimmed.StartsWith("{") && trimmed.EndsWith("}"))
                    return trimmed;
            }
            return text.Trim();
        }

        internal static string LaunchInstaller(string engineDirectory)
        {
            string installer = Path.Combine(engineDirectory ?? "", "Install-PaddleX.ps1");
            if (!File.Exists(installer))
                return "engine\\Install-PaddleX.ps1 설치 스크립트를 찾지 못했습니다.";

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = "-NoProfile -ExecutionPolicy Bypass -File \"" + installer + "\"",
                    WorkingDirectory = engineDirectory,
                    UseShellExecute = true
                };
                Process.Start(psi);
                ResetProbeCache();
                return "PaddleX 로컬 OCR 자동 설치 창을 열었습니다. 설치가 완료된 뒤 [연결 테스트]를 눌러 확인해 주세요.";
            }
            catch (Exception err)
            {
                return "설치 스크립트 실행 실패: " + err.Message;
            }
        }

        // Runs a live end-to-end in-memory OCR verification against paddle_ocr_worker.py (zero disk writes).
        internal static string TestConnection(string engineDirectory, out bool success)
        {
            success = false;
            ResetProbeCache();
            string probeStatus;
            if (!ProbeAvailability(engineDirectory, true, out probeStatus))
                return "연결 실패: " + probeStatus;

            var sw = Stopwatch.StartNew();
            try
            {
                using (var testBmp = new Bitmap(280, 56, PixelFormat.Format32bppRgb))
                {
                    using (Graphics g = Graphics.FromImage(testBmp))
                    {
                        g.Clear(Color.White);
                        using (var font = new Font("Segoe UI", 20f, FontStyle.Regular, GraphicsUnit.Pixel))
                        using (var brush = new SolidBrush(Color.FromArgb(24, 28, 34)))
                            g.DrawString("Save changes", font, brush, 18f, 14f);
                    }

                    using (var testWorker = new PaddleOcrWorker(engineDirectory, false))
                    {
                        List<DetectedLine> lines;
                        bool ok = testWorker.TryRecognize(testBmp, new Rectangle(0, 0, testBmp.Width, testBmp.Height),
                            1.0, -1, CancellationToken.None, out lines);
                        sw.Stop();
                        if (!ok)
                        {
                            string detail = string.IsNullOrWhiteSpace(testWorker.LastError)
                                ? "PaddleX OCR 워커 초기화 또는 인식에 실패했습니다."
                                : testWorker.LastError;
                            return "연결 실패: " + detail;
                        }

                        if (lines != null && lines.Count > 0)
                        {
                            var joined = new StringBuilder();
                            for (int i = 0; i < lines.Count; i++)
                            {
                                if (i > 0) joined.Append(" | ");
                                joined.Append(lines[i].Text);
                            }
                            success = true;
                            return string.Format("✓ 연결 성공 ({0}ms)\n인식 결과: {1}", sw.ElapsedMilliseconds, joined.ToString());
                        }

                        success = true;
                        return string.Format("✓ 연결 성공 ({0}ms) · PaddleX OCR 파이프라인 정상 응답", sw.ElapsedMilliseconds);
                    }
                }
            }
            catch (Exception err)
            {
                return "연결 실패: " + err.Message;
            }
        }

        internal void Prepare()
        {
            if (disposed || DateTime.UtcNow < retryAfter) return;
            if (!mockMode)
            {
                string ignored;
                if (!ProbeAvailability(engineDirectory, false, out ignored)) return;
            }
            lock (workerLock)
            {
                if (disposed) return;
                if (worker != null && !worker.HasExited) return;
                try { StartLocked(); }
                catch (Exception err) { RecordFailureLocked(err); }
            }
        }

        internal bool TryRecognize(Bitmap sample, Rectangle region, double scale, int splitAt, CancellationToken cancel,
            out List<DetectedLine> recognized, string mockText = null,
            List<Rectangle> skipBoxes = null, int focusY = -1, Action<List<DetectedLine>> onPartial = null)
        {
            recognized = null;
            if (disposed || sample == null || DateTime.UtcNow < retryAfter) return false;
            if (!mockMode && string.IsNullOrEmpty(FindRustWorkerExecutable(engineDirectory)) && !File.Exists(WorkerScriptPath))
                return false;
            if (mockMode && !File.Exists(WorkerScriptPath)) return false;

            // v6.0.4 이미 돌고 있으면 쓸 수 있는지 다시 알아보지 않는다(예전에는 12초마다 확인용 프로그램을 새로 띄웠다)
            if (!mockMode && !IsReady)
            {
                string ignored;
                if (!ProbeAvailability(engineDirectory, false, out ignored)) return false;
            }

            TaskCompletionSource<bool> readyWait;
            lock (workerLock)
            {
                if (disposed) return false;
                if (worker == null || worker.HasExited)
                {
                    try { StartLocked(); }
                    catch (Exception err)
                    {
                        RecordFailureLocked(err);
                        return false;
                    }
                }
                readyWait = readySignal;
            }

            if (readyWait != null && !readyWait.Task.IsCompleted)
            {
                try
                {
                    int initTimeoutMs = mockMode ? 5000 : 35000;
                    bool answered = readyWait.Task.Wait(initTimeoutMs, cancel);
                    if (!answered || !readyWait.Task.Result)
                    {
                        // v6.0.4 프로그램이 알려 준 까닭이 있으면 그것을 남긴다(예전에는 언제나 '시간 초과'로 덮였다)
                        if (!cancel.IsCancellationRequested)
                            lock (workerLock)
                                RecordFailureLocked(new IOException(!answered ? "PaddleX OCR worker init timeout."
                                    : (string.IsNullOrEmpty(lastError) ? "PP-OCR 프로그램이 준비되기 전에 끝났습니다." : lastError)));
                        return false;
                    }
                }
                catch (OperationCanceledException) { return false; }
                catch (Exception err)
                {
                    lock (workerLock) RecordFailureLocked(err);
                    return false;
                }
            }

            if (cancel.IsCancellationRequested) return false;

            bool sendBinary;
            lock (workerLock) sendBinary = useBinaryIpc && string.IsNullOrEmpty(mockText);
            List<int[]> encodedSkips = EncodeSkipBoxes(region, scale, skipBoxes);
            byte[] pixels = null;
            string pictureKey = null;
            if (sendBinary)
            {
                pixels = CopyPixels(sample);
                pictureKey = PictureKey(pixels, sample.Width, encodedSkips);
                List<PaddleOcrItem> known = RecallPicture(pictureKey);
                if (known != null)
                {
                    recognized = ConvertItemsToLines(known, region, scale, splitAt);
                    return true;
                }
            }

            // If a previously cancelled request is still finishing inside the single-threaded Python worker,
            // wait briefly for that slot so we never pile up stale frames in stdin.
            Task<List<PaddleOcrItem>> prevTask;
            lock (workerLock) prevTask = activeWorkerTask;
            if (prevTask != null && !prevTask.IsCompleted)
            {
                try { prevTask.Wait(2500, cancel); }
                catch (OperationCanceledException) { return false; }
                catch { }
                if (cancel.IsCancellationRequested) return false;
            }

            // Encode PNG only for Python JSON-Lines fallback; native Rust worker uses zero-PNG raw binary BGRA IPC!
            string b64Png = null;
            if (!sendBinary)
            {
                using (var ms = new MemoryStream())
                {
                    sample.Save(ms, ImageFormat.Png);
                    b64Png = Convert.ToBase64String(ms.ToArray());
                }
            }

            byte[] look = pixels ?? (string.IsNullOrEmpty(mockText) ? CopyPixels(sample) : null); // 빈칸 자리를 재는 그림
            int lookWidth = sample.Width, lookHeight = sample.Height;
            int reqId = 0;
            Process used = null;
            TaskCompletionSource<List<PaddleOcrItem>> tcs;
            int localFocusY = focusY >= 0 ? (int)Math.Round((focusY - region.Y) * scale) : -1;
            try
            {
                Stream input;
                lock (workerLock)
                {
                    if (disposed || worker == null || worker.HasExited) return false;
                    used = worker;
                    input = used.StandardInput.BaseStream;
                    reqId = ++nextRequestId;
                    tcs = new TaskCompletionSource<List<PaddleOcrItem>>();
                    pendingRequests[reqId] = tcs;
                    activeWorkerTask = tcs.Task;

                    if (onPartial != null)
                    {
                        Action<List<DetectedLine>> partialHandler = onPartial;
                        Rectangle capturedRegion = region;
                        double capturedScale = scale;
                        int capturedSplit = splitAt;
                        partialCallbacks[reqId] = delegate(List<PaddleOcrItem> partialItems)
                        {
                            if (cancel.IsCancellationRequested || partialItems == null || partialItems.Count == 0) return;
                            FixGaps(partialItems, look, lookWidth, lookHeight);
                            List<DetectedLine> partialLines = ConvertItemsToLines(partialItems, capturedRegion, capturedScale, capturedSplit);
                            if (partialLines.Count > 0 && !cancel.IsCancellationRequested)
                                partialHandler(partialLines);
                        };
                    }
                }

                byte[] head, body = null;
                if (sendBinary)
                {
                    head = BinaryRequestHead(reqId, sample.Width, sample.Height, encodedSkips, onPartial != null, localFocusY);
                    body = pixels;
                }
                else
                {
                    var payload = new Dictionary<string, object>
                    {
                        { "id", reqId },
                        { "png", b64Png }
                    };
                    if (!string.IsNullOrEmpty(mockText))
                        payload["mockText"] = mockText;
                    if (onPartial != null)
                    {
                        payload["stream"] = true;
                        if (localFocusY >= 0) payload["focusY"] = localFocusY;
                    }
                    if (encodedSkips != null && encodedSkips.Count > 0)
                        payload["skipBoxes"] = encodedSkips;
                    head = Encoding.UTF8.GetBytes(json.Serialize(payload) + "\n");
                }

                // 보내기는 뒤에서 한다: 읽기 프로그램이 멈춰 받지 않아도 여기서는 시간 한도와 취소가 듣는다(예전에는 끝없이 기다렸다)
                Task sending = Task.Run(delegate
                {
                    lock (writeLock)
                    {
                        input.Write(head, 0, head.Length);
                        if (body != null) input.Write(body, 0, body.Length);
                        input.Flush();
                    }
                });
                if (!sending.Wait(20000, cancel)) throw new IOException("PP-OCR 프로그램이 그림을 받지 않습니다.");

                if (!tcs.Task.Wait(20000, cancel))
                {
                    lock (workerLock)
                    {
                        pendingRequests.Remove(reqId);
                        partialCallbacks.Remove(reqId);
                    }
                    if (!cancel.IsCancellationRequested)
                        lock (workerLock) RecordFailureLocked(new IOException("PaddleX OCR request timed out."));
                    return false;
                }

                List<PaddleOcrItem> items = tcs.Task.Result;
                if (items == null) return false;
                FixGaps(items, look, lookWidth, lookHeight);
                if (pictureKey != null) RememberPicture(pictureKey, items);

                recognized = ConvertItemsToLines(items, region, scale, splitAt);
                return true;
            }
            catch (OperationCanceledException)
            {
                if (reqId > 0) lock (workerLock) partialCallbacks.Remove(reqId);
                return false;
            }
            catch (Exception err)
            {
                if (reqId > 0)
                {
                    lock (workerLock)
                    {
                        pendingRequests.Remove(reqId);
                        partialCallbacks.Remove(reqId);
                    }
                }
                lock (workerLock)
                    if (worker == null || ReferenceEquals(worker, used)) RecordFailureLocked(err); // 그사이 새로 뜬 프로그램은 건드리지 않는다
                return false;
            }
        }

        // v6.0.4 낱말 사이 빈칸을 틀리게 놓은 줄을 그림을 보고 바로잡는다("LICENSEAGREEMENT", "DECREAS E INDENT")
        private static void FixGaps(List<PaddleOcrItem> items, byte[] bgra, int width, int height)
        {
            if (bgra == null) return;
            foreach (PaddleOcrItem item in items)
                if (item.Text != null) item.Text = WordGaps.Fix(item.Text.Trim(), bgra, width, height, item.X, item.Y, item.W, item.H);
        }

        private static List<DetectedLine> ConvertItemsToLines(List<PaddleOcrItem> items, Rectangle region, double scale, int splitAt)
        {
            var result = new List<DetectedLine>(items.Count);
            for (int i = 0; i < items.Count; i++)
            {
                PaddleOcrItem item = items[i];
                if (string.IsNullOrWhiteSpace(item.Text)) continue;

                int left = item.X;
                int right = item.X + item.W;
                if (splitAt >= 0 && left < splitAt && right > splitAt)
                    right = splitAt;

                Rectangle area = Rectangle.Intersect(region, Rectangle.FromLTRB(
                    region.X + (int)Math.Floor(left / scale) - 2,
                    region.Y + (int)Math.Floor(item.Y / scale) - 1,
                    region.X + (int)Math.Ceiling(right / scale) + 2,
                    region.Y + (int)Math.Ceiling((item.Y + item.H) / scale) + 1));

                if (area.Width >= 6 && area.Height >= 6)
                {
                    string text = OcrTextFixer.Fix(item.Text.Trim()); // 줄 앞 아이콘 조각 떼기·"A"/"I" 붙음 띄우기
                    if (!string.IsNullOrWhiteSpace(text))
                        result.Add(new DetectedLine(text, area, item.Confidence));
                }
            }
            return result;
        }

        private static List<int[]> EncodeSkipBoxes(Rectangle region, double scale, List<Rectangle> skipBoxes)
        {
            if (skipBoxes == null || skipBoxes.Count == 0) return null;
            var encoded = new List<int[]>(skipBoxes.Count);
            for (int i = 0; i < skipBoxes.Count; i++)
            {
                Rectangle inter = Rectangle.Intersect(region, skipBoxes[i]);
                if (inter.Width >= 8 && inter.Height >= 8)
                {
                    encoded.Add(new int[]
                    {
                        (int)Math.Floor((inter.X - region.X) * scale),
                        (int)Math.Floor((inter.Y - region.Y) * scale),
                        (int)Math.Ceiling(inter.Width * scale),
                        (int)Math.Ceiling(inter.Height * scale)
                    });
                }
            }
            return encoded.Count > 0 ? encoded : null;
        }

        private List<PaddleOcrItem> RecallPicture(string key)
        {
            lock (pictures)
            {
                int at = pictures.FindIndex(p => p.Key == key);
                if (at < 0) return null;
                KeyValuePair<string, List<PaddleOcrItem>> hit = pictures[at];
                pictures.RemoveAt(at);
                pictures.Add(hit); // 방금 쓴 것은 맨 나중에 버린다
                return hit.Value;
            }
        }

        private void RememberPicture(string key, List<PaddleOcrItem> items)
        {
            lock (pictures)
            {
                pictures.RemoveAll(p => p.Key == key);
                pictures.Add(new KeyValuePair<string, List<PaddleOcrItem>>(key, items));
                if (pictures.Count > RememberedPictures) pictures.RemoveAt(0);
            }
        }

        // 그림의 모든 점과 건너뛸 자리로 만든 이름표(서로 다른 셈 두 가지를 함께 써서 우연히 같아질 일이 없다). 투명도 칸은 뜻이 없어 보지 않는다.
        internal static unsafe string PictureKey(byte[] pixels, int width, List<int[]> skips)
        {
            ulong a = 14695981039346656037UL, b = 0x9E3779B97F4A7C15UL;
            fixed (byte* start = pixels)
            {
                uint* p = (uint*)start, end = p + pixels.Length / 4;
                for (; p + 1 < end; p += 2)
                {
                    ulong v = *(ulong*)p & 0x00FFFFFF00FFFFFFUL;
                    a = (a ^ v) * 1099511628211UL;
                    b = ((b << 29) | (b >> 35)) + v * 0xC2B2AE3D27D4EB4FUL;
                }
                if (p < end) { a = (a ^ (*p & 0x00FFFFFFu)) * 1099511628211UL; b += *p & 0x00FFFFFFu; }
            }
            var key = new StringBuilder();
            key.Append(width).Append('x').Append(pixels.Length).Append(':').Append(a.ToString("x16")).Append(b.ToString("x16"));
            for (int i = 0; skips != null && i < skips.Count; i++)
                key.Append('|').Append(skips[i][0]).Append(',').Append(skips[i][1]).Append(',').Append(skips[i][2]).Append(',').Append(skips[i][3]);
            return key.ToString();
        }

        private static byte[] BinaryRequestHead(int reqId, int w, int h, List<int[]> skips, bool wantStream, int focusY)
        {
            int skipCount = skips != null ? skips.Count : 0;
            int headerBytes = 28 + skipCount * 16;
            byte[] header = new byte[headerBytes];
            header[0] = (byte)'L';
            header[1] = (byte)'U';
            header[2] = (byte)'M';
            header[3] = (byte)'I';
            WriteInt32LE(header, 4, reqId);
            WriteInt32LE(header, 8, w);
            WriteInt32LE(header, 12, h);
            WriteInt32LE(header, 16, wantStream ? 1 : 0);
            WriteInt32LE(header, 20, focusY);
            WriteInt32LE(header, 24, skipCount);
            int off = 28;
            for (int i = 0; i < skipCount; i++)
            {
                int[] sb = skips[i];
                WriteInt32LE(header, off, sb[0]);
                WriteInt32LE(header, off + 4, sb[1]);
                WriteInt32LE(header, off + 8, sb[2]);
                WriteInt32LE(header, off + 12, sb[3]);
                off += 16;
            }
            return header;
        }

        private static byte[] CopyPixels(Bitmap sample)
        {
            int w = sample.Width;
            int h = sample.Height;
            int rowBytes = w * 4;
            byte[] pixels = new byte[rowBytes * h];
            BitmapData data = sample.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                if (data.Stride == rowBytes)
                {
                    Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
                }
                else
                {
                    for (int y = 0; y < h; y++)
                        Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), pixels, y * rowBytes, rowBytes);
                }
            }
            finally
            {
                sample.UnlockBits(data);
            }
            return pixels;
        }

        private static void WriteInt32LE(byte[] buf, int offset, int value)
        {
            buf[offset] = (byte)(value & 0xFF);
            buf[offset + 1] = (byte)((value >> 8) & 0xFF);
            buf[offset + 2] = (byte)((value >> 16) & 0xFF);
            buf[offset + 3] = (byte)((value >> 24) & 0xFF);
        }

        private void StartLocked()
        {
            StopWorkerLocked();
            lastError = "";
            ProcessStartInfo psi;
            string rustExe = !mockMode ? FindRustWorkerExecutable(engineDirectory) : null;
            if (!string.IsNullOrEmpty(rustExe))
            {
                useBinaryIpc = true;
                psi = new ProcessStartInfo
                {
                    FileName = rustExe,
                    Arguments = "",
                    WorkingDirectory = Path.GetDirectoryName(rustExe),
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };
                if (Environment.GetEnvironmentVariable("LUMI_REC_NOCACHE") == null) psi.EnvironmentVariables["LUMI_REC_NOCACHE"] = "1"; // 위 RememberedPictures 의 설명
            }
            else
            {
                useBinaryIpc = false;
                string py = FindPythonExecutable(engineDirectory, true);
                if (string.IsNullOrEmpty(py))
                    throw new FileNotFoundException("Python executable not found for PaddleX worker.");

                string args = "\"" + WorkerScriptPath + "\"" + (mockMode ? " --mock" : "");
                psi = new ProcessStartInfo
                {
                    FileName = py,
                    Arguments = args,
                    WorkingDirectory = engineDirectory,
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };
                psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
                psi.EnvironmentVariables["FLAGS_use_mkldnn"] = "0";
                psi.EnvironmentVariables["PADDLE_PDX_ENABLE_MKLDNN_BYDEFAULT"] = "False";
                psi.EnvironmentVariables["PADDLE_PDX_DISABLE_MODEL_SOURCE_CHECK"] = "True";
                psi.EnvironmentVariables.Remove("OMP_THREAD_LIMIT");
            }

            Process proc = Process.Start(psi);
            job.Add(proc);
            proc.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
            {
                if (!string.IsNullOrEmpty(e.Data)) Debug.WriteLine("[PaddleX stderr] " + e.Data);
            };
            proc.BeginErrorReadLine();

            worker = proc;
            readySignal = new TaskCompletionSource<bool>();
            Task.Factory.StartNew(() => ReadStdoutLoop(proc, readySignal), TaskCreationOptions.LongRunning);
        }

        private void ReadStdoutLoop(Process proc, TaskCompletionSource<bool> ready)
        {
            try
            {
                while (true)
                {
                    string line = proc.StandardOutput.ReadLine();
                    if (line == null) break;
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    HandleWorkerLine(line, ready);
                }
            }
            catch (Exception err)
            {
                Debug.WriteLine("[PaddleX stdout] " + err.Message);
            }
            finally
            {
                ready.TrySetResult(false);
                lock (workerLock)
                {
                    foreach (var pair in pendingRequests)
                        pair.Value.TrySetException(new IOException("PaddleX OCR worker exited."));
                    pendingRequests.Clear();
                    if (ReferenceEquals(worker, proc)) worker = null;
                }
            }
        }

        private void HandleWorkerLine(string line, TaskCompletionSource<bool> ready)
        {
            object parsed;
            try { parsed = json.DeserializeObject(line); }
            catch { return; }

            var dict = parsed as Dictionary<string, object>;
            if (dict == null) return;

            object readyObj;
            if (dict.TryGetValue("ready", out readyObj) && readyObj is bool)
            {
                bool isReady = (bool)readyObj;
                if (isReady)
                {
                    everReady = true;
                    object engObj, gpuObj;
                    if (dict.TryGetValue("engine", out engObj) && engObj != null)
                        activeEngineName = engObj.ToString();
                    if (dict.TryGetValue("gpu", out gpuObj) && gpuObj != null)
                        activeGpuName = gpuObj.ToString();
                }
                else
                {
                    object initErr;
                    if (dict.TryGetValue("error", out initErr) && initErr != null)
                        lastError = initErr.ToString();
                }
                if (ready.TrySetResult(isReady) && isReady)
                {
                    Action handler = ReadyChanged;
                    if (handler != null) handler();
                }
                return;
            }

            object idObj;
            if (!dict.TryGetValue("id", out idObj)) return;
            int id;
            try { id = Convert.ToInt32(idObj); }
            catch { return; }

            object partialObj;
            bool isPartial = dict.TryGetValue("partial", out partialObj) && partialObj is bool && (bool)partialObj;

            if (isPartial)
            {
                Action<List<PaddleOcrItem>> partialCb = null;
                lock (workerLock) partialCallbacks.TryGetValue(id, out partialCb);
                if (partialCb == null) return;
                List<PaddleOcrItem> partialItems = ParseItems(dict);
                Task.Run(delegate
                {
                    try { partialCb(partialItems); }
                    catch { }
                });
                return;
            }

            TaskCompletionSource<List<PaddleOcrItem>> tcs = null;
            lock (workerLock)
            {
                if (pendingRequests.TryGetValue(id, out tcs))
                    pendingRequests.Remove(id);
                partialCallbacks.Remove(id);
            }
            if (tcs == null) return;

            object errObj;
            if (dict.TryGetValue("error", out errObj) && errObj != null)
            {
                tcs.TrySetException(new IOException(errObj.ToString()));
                return;
            }

            tcs.TrySetResult(ParseItems(dict));
        }

        private static List<PaddleOcrItem> ParseItems(Dictionary<string, object> dict)
        {
            object linesObj;
            if (!dict.TryGetValue("lines", out linesObj) || !(linesObj is object[]))
                return new List<PaddleOcrItem>();

            var rawList = (object[])linesObj;
            var items = new List<PaddleOcrItem>(rawList.Length);
            for (int i = 0; i < rawList.Length; i++)
            {
                var entry = rawList[i] as Dictionary<string, object>;
                if (entry == null) continue;
                object tObj, xObj, yObj, wObj, hObj, cObj;
                if (!entry.TryGetValue("text", out tObj) || tObj == null) continue;
                int x = entry.TryGetValue("x", out xObj) && xObj != null ? Convert.ToInt32(xObj) : 0;
                int y = entry.TryGetValue("y", out yObj) && yObj != null ? Convert.ToInt32(yObj) : 0;
                int w = entry.TryGetValue("w", out wObj) && wObj != null ? Convert.ToInt32(wObj) : 0;
                int h = entry.TryGetValue("h", out hObj) && hObj != null ? Convert.ToInt32(hObj) : 0;
                float conf = entry.TryGetValue("conf", out cObj) && cObj != null ? Convert.ToSingle(cObj) : 90f;
                items.Add(new PaddleOcrItem
                {
                    Text = tObj.ToString(),
                    X = x,
                    Y = y,
                    W = w,
                    H = h,
                    Confidence = conf
                });
            }
            return items;
        }

        private void RecordFailureLocked(Exception err)
        {
            if (err != null) lastError = err.InnerException != null ? err.InnerException.Message : err.Message;
            Debug.WriteLine("[PaddleOcrWorker] " + lastError);
            StopWorkerLocked();
            retryAfter = DateTime.UtcNow.AddSeconds(15);
        }

        private void StopWorkerLocked()
        {
            if (readySignal != null) readySignal.TrySetResult(false);
            activeWorkerTask = null;
            foreach (var pair in pendingRequests)
                pair.Value.TrySetException(new IOException("PaddleX worker stopped."));
            pendingRequests.Clear();
            partialCallbacks.Clear();

            if (worker == null) return;
            using (Process proc = worker)
            {
                worker = null;
                try { if (!proc.HasExited) proc.Kill(); }
                catch (InvalidOperationException) { }
                catch (Win32Exception) { }
            }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            lock (workerLock) StopWorkerLocked();
            job.Dispose();
        }
    }
}
