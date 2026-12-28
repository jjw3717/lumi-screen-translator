using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace Lumi
{
    internal sealed class OfflineEngine : IDisposable
    {
        private const int FirstBatchSize = 16;
        private const int NextBatchSize = 24;
        private const int CacheLimit = 4096;
        private const int SaveThreshold = 16;
        private static readonly Regex CollapseSpaces = new Regex(@"\s+", RegexOptions.Compiled);

        private sealed class CacheEntry
        {
            internal readonly string Key;
            internal string Value;
            internal OcrJitter.Sig Jitter; // v5.3.43 재번역 막기 비교용 모양 (처음 견줄 때 만들어 둠)

            internal CacheEntry(string key, string value)
            {
                Key = key;
                Value = value;
            }
        }

        private readonly string engineDirectory;
        private readonly string cachePath;
        private readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 };
        private readonly object cacheLock = new object();
        private readonly Dictionary<string, LinkedListNode<CacheEntry>> cache =
            new Dictionary<string, LinkedListNode<CacheEntry>>(StringComparer.Ordinal);
        private readonly LinkedList<CacheEntry> lru = new LinkedList<CacheEntry>();
        private int dirtyCacheWrites;

        private readonly object workerLock = new object();
        private readonly ProcessJob job = new ProcessJob();
        private readonly Dictionary<int, TaskCompletionSource<string[]>> pendingRequests =
            new Dictionary<int, TaskCompletionSource<string[]>>();
        private Process worker;
        private int activeBeamSize = 1;
        private bool activeUseArgos = false;
        private DateTime argosRetryAfter = DateTime.MinValue;
        private TaskCompletionSource<bool> readySignal;
        private int nextRequestId;
        private DateTime retryAfter;
        private readonly object remoteBackoffLock = new object();
        private readonly Dictionary<TranslationBackendMode, DateTime> remoteRetryAfterByMode =
            new Dictionary<TranslationBackendMode, DateTime>();
        private string lastRemoteError = "";
        // v6.0.4 AI 가 답에서 빠뜨린 글 → 빠뜨린 횟수. 한 번만 다시 묻고, 또 빠뜨리면 그 글은 이 PC 의 번역기에 맡긴다
        private readonly Dictionary<string, int> leftOutTimes = new Dictionary<string, int>(StringComparer.Ordinal);

        private int LeftOutTimes(string text, string ns)
        {
            int times;
            lock (leftOutTimes) return leftOutTimes.TryGetValue(ScopedKey(text, ns), out times) ? times : 0;
        }

        private void NoteLeftOut(string text, string ns)
        {
            int times = LeftOutTimes(text, ns);
            lock (leftOutTimes)
            {
                if (leftOutTimes.Count > 500) leftOutTimes.Clear();
                leftOutTimes[ScopedKey(text, ns)] = times + 1;
            }
        }
        private volatile bool disposed;

        // ───────── v5.3.38 보조 워커 (Bergamot 번역기를 몇 개 더 띄워 묶음을 나눠 맡김) ─────────
        // Bergamot 번역기는 프로그램 하나가 CPU 코어 하나만 쓴다. 화면 한 장이 여러 묶음(24문장씩)이면
        // 번역기를 더 띄워 묶음을 하나씩 나눠 맡긴다.
        // · 묶음 구성(어느 문장이 어느 묶음에 드는지)은 예전과 똑같다 → 번역 결과가 예전과 같다.
        //   (묶음을 더 잘게 쪼개면 번역기가 고르는 낱말이 달라져 용어집 이름표가 깨지는 문장이 나오므로 쪼개지 않는다)
        // · 번역기 하나에는 모델을 하나만(기본 beam 1 이거나 고품질 beam 2) 올린다.
        //   한 번역기에 두 모델을 올리면, 앞서 번역한 내용에 따라 나중 모델의 번역이 깨지거나
        //   번역기가 오류(memory access out of bounds)를 내는 경우가 있었다(v5.3.37 까지의 방식).
        //   그래서 주 워커는 처음 띄운 beam 만 맡고, 다른 beam 은 그 beam 전용 보조 워커가 맡는다.
        // · 주 워커(worker) 코드는 예전 그대로다. 보조 워커는 준비된 것만 쓰고, 느리거나 죽으면
        //   그 묶음을 다른 워커(끝내는 주 워커)가 다시 번역한다 → 가장 나쁜 경우에도 예전 방식으로 돌아간다.
        internal const int MaxWorkerCount = 6;
        private const int HelperIdleSeconds = 180;      // 이만큼 번역이 없으면 보조 워커를 꺼서 메모리를 돌려준다
        private const int HelperRescueMinMs = 2500;     // 보조 워커 답을 이만큼 기다려도 안 오면 주 워커가 대신 번역
        private const int HelperTimeoutMs = 14000;      // 주 워커와 같은 한 묶음 제한 시간
        private readonly object helperLock = new object();
        private readonly List<HelperWorker> helpers = new List<HelperWorker>();
        private int workerSetting;                      // 0 = 자동, 1 = 주 워커만(예전 방식), 2~6 = beam 마다 워커 개수
        private readonly bool[] beamWanted = new bool[3];   // [1]·[2]: 이 beam 을 실제로 썼거나 곧 쓴다고 알려 옴
        private bool helperStarting;
        private bool helpersDisabled;                   // 보조 워커가 연달아 실패하면 끈다 (설정을 바꾸거나 앱을 다시 켜면 풀림)
        private int helperFailures;
        private DateTime helperRetryAfter = DateTime.MinValue;
        private long lastLocalUseTicks = DateTime.UtcNow.Ticks;
        private Timer helperIdleTimer;
        private int parallelCalls;                      // 보조 워커와 나눠 번역한 호출 수 (점검·측정용)
        private int helperChunks;                       // 보조 워커가 번역한 묶음 수
        private int helperRescues;                      // 보조 워커 대신 주 워커가 번역한 묶음 수

        // 보조 워커 한 개: 주 워커와 똑같은 translate.cjs 를 똑같은 방법으로 띄운 프로그램
        private sealed class HelperWorker
        {
            internal readonly object Gate = new object();
            internal readonly Dictionary<int, TaskCompletionSource<string[]>> Pending =
                new Dictionary<int, TaskCompletionSource<string[]>>();
            internal readonly JavaScriptSerializer ReadJson = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 };
            internal readonly JavaScriptSerializer SendJson = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 };
            internal Process Proc;
            internal int Beam = 1;              // 이 워커가 맡는 beam. 다른 beam 요청은 절대 보내지 않는다(모델 하나만 올림)
            internal int Lane;                  // 같은 beam 워커들 사이의 차선 번호 (코어를 나눠 줄 때 씀)
            internal bool WarmAtStart;          // 뜨자마자 짧은 문장으로 데울지 (곧 쓸 워커만)
            internal bool WarmSent;             // 데우기 요청을 보냈는지 (Gate 안에서만 바꿈)
            internal int WarmupId;
            internal int NextId;
            internal volatile bool Ready;       // 번역기가 떠서 일을 맡길 수 있음 (데우는 워커는 데우기 답까지 받은 뒤)
            internal volatile bool Dead;        // 프로그램이 끝났거나 버림
            internal bool Retired;              // 목록에서 뺌 (helperLock 안에서만 바꿈)
            internal int Claimed;               // 0 = 비어 있음, 1 = 어느 번역 호출이 쓰는 중
            internal int Outstanding;           // 보냈는데 아직 답이 안 온 요청 수
            internal int LastSendTick;
            internal readonly int StartTick = Environment.TickCount;
        }

        // 묶음 하나의 번역 결과 (번역기 답 + 이름표를 되돌릴 때 쓸 정보)
        private sealed class ChunkResult
        {
            internal readonly string[] Translations;
            internal readonly List<ProtectedText> Protected;

            internal ChunkResult(string[] translations, List<ProtectedText> protectedList)
            {
                Translations = translations;
                Protected = protectedList;
            }
        }

        // 번역 호출 한 번이 묶음을 나눠 맡기는 동안 쓰는 공용 칠판
        private sealed class ParallelRun
        {
            internal readonly object Gate = new object();
            internal readonly List<string> Missing;
            internal readonly int ChunkSize;
            internal readonly int ChunkCount;
            internal readonly int Beam;
            internal readonly CancellationToken Cancel;
            internal readonly ChunkResult[] Results;        // 끝난 묶음
            internal readonly bool[] HelperFailed;          // 보조 워커가 못 끝내 주 워커가 다시 해야 하는 묶음
            internal readonly HelperWorker[] InFlight;      // 그 묶음을 지금 번역 중인 보조 워커
            internal int Next = -1;                         // 마지막으로 집어 간 묶음 번호
            internal int LanesStarted;
            internal volatile bool Stop;                    // 호출이 끝남(취소·실패 포함) → 보조 워커 차선은 그만
            internal Action OnStored;                       // v5.3.44 묶음이 번역 기억에 들어갈 때마다 알림(부른 스레드에서)

            internal ParallelRun(List<string> missing, int chunkSize, int chunkCount, int beam, CancellationToken cancel)
            {
                Missing = missing;
                ChunkSize = chunkSize;
                ChunkCount = chunkCount;
                Beam = beam;
                Cancel = cancel;
                Results = new ChunkResult[chunkCount];
                HelperFailed = new bool[chunkCount];
                InFlight = new HelperWorker[chunkCount];
            }
        }

        internal event Action ReadyChanged;

        private static readonly object argosProbeLock = new object();
        private static DateTime lastArgosProbeUtc;
        private static bool cachedArgosAvailable;
        private static string cachedArgosStatus = "";

        internal static void ResetArgosProbeCache()
        {
            lock (argosProbeLock)
            {
                lastArgosProbeUtc = DateTime.MinValue;
            }
        }

        private static int argosRefreshing;

        // v6.0.4 화면 스레드에서 쓰는 것: 이미 알아본 답을 바로 돌려주고, 오래됐으면 뒤에서 다시 알아본다.
        //  (예전에는 밖의 번역 엔진을 쓰면 화면 스레드가 12초마다 Python 을 띄우고 답을 기다렸다)
        internal static bool IsArgosAvailable(string engineDirectory)
        {
            bool known, fresh, available;
            lock (argosProbeLock)
            {
                known = !string.IsNullOrEmpty(cachedArgosStatus);
                fresh = (DateTime.UtcNow - lastArgosProbeUtc).TotalSeconds < 12;
                available = cachedArgosAvailable;
            }
            string ignored;
            if (!known) return ProbeArgosAvailability(engineDirectory, false, out ignored);
            if (!fresh && Interlocked.CompareExchange(ref argosRefreshing, 1, 0) == 0)
            {
                Task.Run(delegate
                {
                    string text;
                    try { ProbeArgosAvailability(engineDirectory, false, out text); }
                    finally { Interlocked.Exchange(ref argosRefreshing, 0); }
                });
            }
            return available;
        }

        internal static bool ProbeArgosAvailability(string engineDirectory, bool forceRefresh, out string statusText)
        {
            lock (argosProbeLock)
            {
                if (!forceRefresh && (DateTime.UtcNow - lastArgosProbeUtc).TotalSeconds < 12 && !string.IsNullOrEmpty(cachedArgosStatus))
                {
                    statusText = cachedArgosStatus;
                    return cachedArgosAvailable;
                }
            }

            string script = Path.Combine(engineDirectory ?? "", "argos_worker.py");
            if (!File.Exists(script))
            {
                statusText = "engine\\argos_worker.py 스크립트를 찾지 못했습니다.";
                return false;
            }

            string py = PaddleOcrWorker.FindPythonExecutable(engineDirectory, true);
            if (string.IsNullOrEmpty(py))
            {
                statusText = "Python이 설치되어 있지 않습니다. [Argos 설치] 클릭 시 자동 설치하며, 미설치 시 내장 Bergamot으로 작동합니다.";
                lock (argosProbeLock)
                {
                    cachedArgosAvailable = false;
                    cachedArgosStatus = statusText;
                    lastArgosProbeUtc = DateTime.UtcNow;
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
                psi.EnvironmentVariables.Remove("OMP_THREAD_LIMIT");
                using (Process proc = Process.Start(psi))
                {
                    proc.BeginErrorReadLine();
                    string stdout = ProcessTimeout.ReadStdout(proc, 8000);
                    string jsonLine = ExtractLastJsonObjectLine(stdout);
                    var serializer = new JavaScriptSerializer();
                    var dict = !string.IsNullOrEmpty(jsonLine)
                        ? serializer.DeserializeObject(jsonLine) as Dictionary<string, object>
                        : null;
                    bool avail = dict != null && dict.ContainsKey("available") && dict["available"] is bool && (bool)dict["available"];
                    string pyVer = dict != null && dict.ContainsKey("python") && dict["python"] != null ? dict["python"].ToString() : "";

                    if (avail)
                    {
                        statusText = string.Format("✓ Argos Translate (CTranslate2 INT8 고속 배치 · Python {0}) 준비됨 — 100% 내 PC 오프라인 작동", pyVer);
                    }
                    else
                    {
                        statusText = string.Format("Argos 패키지 미설치 (Python {0}) — 아래 [Argos 설치]로 자동 설치 가능 · 미설치 시 내장 Bergamot으로 자동 백업",
                            string.IsNullOrEmpty(pyVer) ? "감지됨" : pyVer);
                    }

                    lock (argosProbeLock)
                    {
                        cachedArgosAvailable = avail;
                        cachedArgosStatus = statusText;
                        lastArgosProbeUtc = DateTime.UtcNow;
                    }
                    return avail;
                }
            }
            catch (Exception err)
            {
                statusText = "Argos 상태 확인 실패 (" + err.Message + ") · 내장 Bergamot으로 자동 작동";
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

        internal static string LaunchArgosInstaller(string engineDirectory)
        {
            string installer = Path.Combine(engineDirectory ?? "", "Install-Argos.ps1");
            if (!File.Exists(installer))
                return "engine\\Install-Argos.ps1 설치 스크립트를 찾지 못했습니다.";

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
                ResetArgosProbeCache();
                return "Argos Translate (CTranslate2 고속 오프라인) 자동 설치 창을 열었습니다.";
            }
            catch (Exception err)
            {
                return "설치 스크립트 실행 실패: " + err.Message;
            }
        }

        internal static bool TestArgosMockProtocol(string engineDirectory)
        {
            string script = Path.Combine(engineDirectory ?? "", "argos_worker.py");
            if (!File.Exists(script)) return false;
            string py = PaddleOcrWorker.FindPythonExecutable(engineDirectory, true);
            if (string.IsNullOrEmpty(py)) return true;

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = py,
                    Arguments = "\"" + script + "\" --mock",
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
                using (Process proc = Process.Start(psi))
                {
                    string readyLine = proc.StandardOutput.ReadLine();
                    if (string.IsNullOrEmpty(readyLine) || readyLine.IndexOf("\"ready\": true", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        try { if (!proc.HasExited) proc.Kill(); } catch { }
                        return false;
                    }
                    byte[] req = Encoding.UTF8.GetBytes("{\"id\":7,\"texts\":[\"Save changes\",\"Settings\"]}\n");
                    proc.StandardInput.BaseStream.Write(req, 0, req.Length);
                    proc.StandardInput.BaseStream.Flush();
                    proc.StandardInput.Close();
                    string respLine = proc.StandardOutput.ReadLine();
                    proc.WaitForExit(3000);
                    return !string.IsNullOrEmpty(respLine) &&
                        respLine.IndexOf("\"id\": 7", StringComparison.OrdinalIgnoreCase) >= 0 &&
                        respLine.IndexOf("Save changes", StringComparison.OrdinalIgnoreCase) >= 0;
                }
            }
            catch
            {
                return false;
            }
        }

        internal OfflineEngine(string engineDirectory, string dataDirectory)
        {
            this.engineDirectory = engineDirectory;
            cachePath = Path.Combine(dataDirectory, "translation-cache.tsv");
            LoadDiskCache();
        }

        internal bool Available
        {
            get
            {
                return File.Exists(Path.Combine(engineDirectory, "node.exe")) &&
                    File.Exists(Path.Combine(engineDirectory, "bergamot.wasm"));
            }
        }

        internal bool Unavailable { get { return disposed || !Available || DateTime.UtcNow < retryAfter; } }
        internal bool JobObjectActive { get { return job.Active; } }
        internal string LastRemoteError { get { return lastRemoteError; } }

        internal bool IsReady
        {
            get
            {
                lock (workerLock)
                    return worker != null && !worker.HasExited && readySignal != null &&
                        readySignal.Task.IsCompleted && !readySignal.Task.IsFaulted && readySignal.Task.Result;
            }
        }

        internal int CacheCount
        {
            get { lock (cacheLock) return cache.Count; }
        }

        internal static string NormalizeCacheKey(string source)
        {
            if (string.IsNullOrWhiteSpace(source)) return "";
            return CollapseSpaces.Replace(source.Trim(), " ");
        }

        private static string ScopedKey(string source, string cacheNamespace)
        {
            string clean = NormalizeCacheKey(source);
            if (clean.Length == 0) return "";
            // 용어집 용어가 들어간 글은 용어집 지문을 열쇠에 붙인다 → 용어집을 고치면 그 글만 새로 번역됨
            string ns = (cacheNamespace ?? "") + Glossary.CacheTag(clean);
            return string.IsNullOrEmpty(ns) ? clean : ns + "\u001f" + clean;
        }

        internal bool TryGetCached(string source, out string translation)
        {
            return TryGetCached(source, "", out translation);
        }

        internal bool TryGetCached(string source, string cacheNamespace, out string translation)
        {
            string key = ScopedKey(source, cacheNamespace);
            if (key.Length == 0) { translation = null; return false; }
            lock (cacheLock)
            {
                LinkedListNode<CacheEntry> node;
                string better;
                if (OcrJitter.Enabled && jitterBetter.Count > 0 && jitterBetter.TryGetValue(key, out better) &&
                    cache.TryGetValue(better, out node))
                {
                    // 예전에 흔들려 읽은 글이 다시 읽혔지만, 같은 글을 더 바르게 읽어 번역해 둔 것이 있으면 그 번역을 쓴다
                    Interlocked.Increment(ref jitterHits);
                }
                else if (!cache.TryGetValue(key, out node))
                {
                    // v5.3.43 재번역 막기: 최근에 번역한 글 가운데 읽기 흔들림만 다른 글이 있으면 그 번역을 쓴다
                    if (!OcrJitter.Enabled) { translation = null; return false; }
                    bool freshBetter;
                    node = FindJitterMatchLocked(key, out freshBetter);
                    if (node == null) { translation = null; return false; }
                    if (freshBetter)
                    {
                        // 이번 것이 더 바르게 읽혔으면 새로 번역한다. 그 뒤로는 흔들린 쪽도 이 번역을 쓴다
                        if (jitterBetter.Count >= 1024) jitterBetter.Clear();
                        jitterBetter[node.Value.Key] = key;
                        translation = null;
                        return false;
                    }
                    Interlocked.Increment(ref jitterHits);
                }
                if (node != lru.First)
                {
                    lru.Remove(node);
                    lru.AddFirst(node);
                }
                translation = node.Value.Value;
                return true;
            }
        }

        private int jitterHits;
        // 번역 기억이 바뀐 횟수, 그리고 흔들림을 찾아봤으나 없던 글 → 그때의 횟수
        private int cacheVersion;
        private readonly Dictionary<string, int> jitterMiss = new Dictionary<string, int>(StringComparer.Ordinal);
        // 흔들려 읽은 열쇠 → 같은 글을 더 바르게 읽은 열쇠
        private readonly Dictionary<string, string> jitterBetter = new Dictionary<string, string>(StringComparer.Ordinal);
        // 흔들림으로 보고 예전 번역을 다시 쓴 횟수 (자체 점검·상태 확인용)
        internal int JitterHits { get { return Volatile.Read(ref jitterHits); } }

        // 같은 열쇠 갈래(번역 방식·용어집 지문)에서 최근 항목만 견준다. cacheLock 안에서 부름
        private LinkedListNode<CacheEntry> FindJitterMatchLocked(string key, out bool freshBetter)
        {
            freshBetter = false;
            int sep = key.IndexOf('\u001f');
            string prefix = sep >= 0 ? key.Substring(0, sep + 1) : "";
            string fresh = sep >= 0 ? key.Substring(sep + 1) : key;
            if (fresh.Length < 2) return null;
            // 번역 기억이 바뀌지 않았는데 같은 글을 또 찾으면 바로 '없음' (한 화면에서 같은 글을 여러 번 찾기 때문)
            int missStamp;
            if (jitterMiss.TryGetValue(key, out missStamp) && missStamp == cacheVersion) return null;
            OcrJitter.Sig freshSig = null;
            int scanned = 0;
            for (LinkedListNode<CacheEntry> n = lru.First; n != null && scanned < OcrJitter.RecentScanLimit; n = n.Next, scanned++)
            {
                CacheEntry e = n.Value;
                string k = e.Key;
                int ks = k.IndexOf('\u001f');
                if (ks != sep || (sep >= 0 && string.CompareOrdinal(k, 0, prefix, 0, prefix.Length) != 0)) continue;
                int knownLen = ks >= 0 ? k.Length - ks - 1 : k.Length;
                if (Math.Abs(knownLen - fresh.Length) > 6) continue;
                if (string.IsNullOrEmpty(e.Value)) continue;
                if (freshSig == null) freshSig = new OcrJitter.Sig(fresh);
                OcrJitter.Sig knownSig = e.Jitter ?? (e.Jitter = new OcrJitter.Sig(ks >= 0 ? k.Substring(ks + 1) : k));
                if (!string.Equals(freshSig.Digits, knownSig.Digits, StringComparison.Ordinal)) continue; // 숫자가 다르면 볼 것 없음
                if (OcrJitter.AreJitter(freshSig, knownSig))
                {
                    freshBetter = OcrJitter.Quality(fresh) > OcrJitter.Quality(knownSig.Text);
                    return n;
                }
            }
            if (jitterMiss.Count >= 4096) jitterMiss.Clear();
            jitterMiss[key] = cacheVersion;
            return null;
        }

        internal bool IsRemoteBackedOff(TranslationBackendMode mode)
        {
            lock (remoteBackoffLock)
            {
                DateTime until;
                return remoteRetryAfterByMode.TryGetValue(mode, out until) && DateTime.UtcNow < until;
            }
        }

        private void SetRemoteBackoff(TranslationBackendMode mode, TimeSpan duration)
        {
            lock (remoteBackoffLock)
                remoteRetryAfterByMode[mode] = DateTime.UtcNow.Add(duration);
        }

        internal void ResetRemoteBackoff()
        {
            lock (remoteBackoffLock)
                remoteRetryAfterByMode.Clear();
            lastRemoteError = "";
        }

        internal void ClearCache()
        {
            lock (cacheLock)
            {
                cache.Clear();
                lru.Clear();
                jitterBetter.Clear();
                jitterMiss.Clear();
                cacheVersion++;
                dirtyCacheWrites = 0;
            }
            try { if (File.Exists(cachePath)) File.Delete(cachePath); }
            catch { }
        }

        internal void Prepare(bool highQuality = false, bool preferArgos = false)
        {
            if (Unavailable) return;
            int desiredBeam = highQuality ? 2 : 1;
            string ignoredStatus;
            bool desiredArgos = preferArgos && ProbeArgosAvailability(engineDirectory, false, out ignoredStatus);
            lock (workerLock)
            {
                if (disposed) return;
                // Both argos_worker.py and translate.cjs accept per-request beam_size without restarting.
                if (!(worker != null && !worker.HasExited && activeUseArgos == desiredArgos))
                {
                    try { StartLocked(desiredBeam, desiredArgos); }
                    catch (Win32Exception error) { RecordFailureLocked(error); }
                    catch (InvalidOperationException error) { RecordFailureLocked(error); }
                }
            }
            // v5.3.38: Bergamot 이면 보조 워커를 뒤에서 미리 띄워 둔다 (부른 쪽은 기다리지 않음)
            if (!desiredArgos) EnsureHelpers();
        }

        internal bool Translate(IEnumerable<string> source, bool fastFirstBatch, CancellationToken cancel)
        {
            string ignoredProv;
            string ignoredNs;
            return Translate(source, new BackendConfig(), null, false, fastFirstBatch, cancel, out ignoredProv, out ignoredNs, false, false);
        }

        internal bool Translate(IEnumerable<string> source, BackendConfig config, bool isIdeContext,
            bool fastFirstBatch, CancellationToken cancel, out string usedProvider, bool translateAllAtOnce = false)
        {
            string ignoredNs;
            return Translate(source, config, null, isIdeContext, fastFirstBatch, cancel, out usedProvider, out ignoredNs, translateAllAtOnce, false);
        }

        internal bool Translate(IEnumerable<string> source, BackendConfig config, List<BackendConfig> fallbackChain,
            bool isIdeContext, bool fastFirstBatch, CancellationToken cancel,
            out string usedProvider, out string usedCacheNamespace, bool translateAllAtOnce = false,
            bool fallbackHighQualityOffline = false, int localChunkOverride = 0, Action<string, string> onChunkStored = null)
        {
            // v5.3.44 localChunkOverride: PC 안 번역 묶음 크기를 줄인다(0 = 예전 그대로).
            //         onChunkStored(번역 기억 이름공간, 번역기 이름): 묶음이 번역 기억에 들어갈 때마다 부른 스레드에서 알린다.
            BackendConfig cfg = config ?? new BackendConfig();
            usedProvider = cfg.ProviderTag;
            usedCacheNamespace = cfg.CacheNamespace;

            var sourceList = new List<string>();
            if (source != null)
            {
                var seenRaw = new HashSet<string>(StringComparer.Ordinal);
                foreach (string raw in source)
                {
                    string key = NormalizeCacheKey(raw);
                    if (key.Length == 0 || key.Length > 2400 || !seenRaw.Add(key)) continue;
                    sourceList.Add(key);
                }
            }
            if (sourceList.Count == 0 || cancel.IsCancellationRequested) return false;

            // 1) Try ordered external high-accuracy candidates (skipping individually backed-off providers).
            var externalCandidates = new List<BackendConfig>();
            if (fallbackChain != null && fallbackChain.Count > 0)
            {
                for (int ci = 0; ci < fallbackChain.Count; ci++)
                {
                    BackendConfig cand = fallbackChain[ci];
                    if (cand != null &&
                        cand.Mode != TranslationBackendMode.OfflineBergamot &&
                        cand.Mode != TranslationBackendMode.ArgosLocal &&
                        TranslationBackends.IsConfigured(cand) &&
                        !IsRemoteBackedOff(cand.Mode))
                    {
                        externalCandidates.Add(cand);
                    }
                }
            }
            else if (cfg.Mode != TranslationBackendMode.OfflineBergamot &&
                     cfg.Mode != TranslationBackendMode.ArgosLocal &&
                     TranslationBackends.IsConfigured(cfg) &&
                     !IsRemoteBackedOff(cfg.Mode))
            {
                externalCandidates.Add(cfg);
            }

            bool again = false; // 몇 묶음만 실패해 남은 글을 한 번 더 보내는 중
            bool noAnswer = false; // AI 는 멀쩡한데 이 글들에는 답을 주지 않았다
            for (int ci = 0; ci < externalCandidates.Count; ci++)
            {
                if (cancel.IsCancellationRequested) return false;
                BackendConfig cand = externalCandidates[ci];
                string candNs = cand.CacheNamespace;
                int askedAt = Environment.TickCount;
                // v6.0.4 한 번에 다 옮길 때는 줄 수를 자르지 않는다. 예전에는 120줄을 넘는 줄이 화면이 바뀔 때까지 영어로 남았다.
                int extLimit = translateAllAtOnce ? int.MaxValue : (fastFirstBatch ? 24 : 32);
                int extCharBudget = translateAllAtOnce ? int.MaxValue : 2400;
                List<string> missingExt = CollectUncached(sourceList, candNs, extLimit, extCharBudget);

                if (missingExt.Count == 0)
                {
                    usedProvider = cand.ProviderTag;
                    usedCacheNamespace = candNs;
                    return false;
                }
                bool asksAgain = missingExt.TrueForAll(line => LeftOutTimes(line, candNs) > 0);
                int givenUp = missingExt.RemoveAll(line => LeftOutTimes(line, candNs) > 1);
                if (missingExt.Count == 0) { noAnswer = true; continue; }

                try
                {
                    // Smaller indexed-JSON chunks (14 lines) keep LLM alignment 100% reliable;
                    // run up to 3 chunks concurrently for cloud AI backends so dense full-screen pages finish 2-3x faster.
                    int extChunkSize = cand.Mode == TranslationBackendMode.DeepLApi ? 40 : 14;
                    int maxParallel = cand.Mode == TranslationBackendMode.OllamaLocal ? 1 : 3;
                    // v6.0.4 긴 문단이 몰린 묶음은 답이 길어져 시간 안에 못 끝난다. 글자 수로도 나눈다(짧은 이름표가 많은 화면은 예전 그대로).
                    List<KeyValuePair<int, int>> chunks = PackChunks(missingExt, extChunkSize, ExternalChunkChars(cand.Mode));

                    int translatedCount = 0;
                    int failedInRow = 0;
                    int leftOut = 0; // 답에 빠진 줄 수
                    Exception firstError = null;
                    // v6.0.4 끝난 묶음은 바로 알려 화면에 먼저 보이게 한다. 예전에는 마지막 묶음이 올 때까지(긴 화면은 10초 넘게) 아무것도 보이지 않았다.
                    Action tell = delegate { try { onChunkStored(candNs, cand.ProviderTag); } catch { } };
                    // 묶음 하나를 보내고 답을 번역 기억에 넣는다
                    Action<KeyValuePair<int, int>> send = delegate(KeyValuePair<int, int> chunk)
                    {
                        int offset = chunk.Key, take = chunk.Value;
                        var prepared = new string[take];
                        for (int i = 0; i < take; i++)
                            prepared[i] = TranslationPipeline.PreprocessForEngine(missingExt[offset + i], false).Text;

                        string[] rawOut = TranslationBackends.TranslateBatch(cand, prepared, cancel);
                        if (cancel.IsCancellationRequested) return;
                        if (rawOut == null || rawOut.Length != take)
                            throw new IOException("Translation batch count mismatch.");

                        for (int i = 0; i < take; i++)
                        {
                            if (string.IsNullOrWhiteSpace(rawOut[i])) { NoteLeftOut(missingExt[offset + i], candNs); Interlocked.Increment(ref leftOut); continue; }
                            string cleaned = TranslationPipeline.PostprocessTranslation(rawOut[i], null, isIdeContext, missingExt[offset + i]);
                            if (string.IsNullOrWhiteSpace(cleaned)) continue;
                            Remember(ScopedKey(missingExt[offset + i], candNs), cleaned);
                            Interlocked.Increment(ref translatedCount);
                        }
                    };
                    if (chunks.Count == 1 || maxParallel == 1)
                    {
                        for (int cIdx = 0; cIdx < chunks.Count && firstError == null; cIdx++)
                        {
                            if (cancel.IsCancellationRequested) return false;
                            try { send(chunks[cIdx]); }
                            catch (OperationCanceledException) { throw; }
                            catch (Exception ex) { firstError = ex; }
                            if (cancel.IsCancellationRequested) return false;
                            if (onChunkStored != null && firstError == null && cIdx + 1 < chunks.Count) tell();
                        }
                    }
                    else
                    {
                        using (var sem = new SemaphoreSlim(maxParallel))
                        {
                            var tasks = new Task[chunks.Count];
                            for (int cIdx = 0; cIdx < chunks.Count; cIdx++)
                            {
                                KeyValuePair<int, int> chunk = chunks[cIdx];
                                tasks[cIdx] = Task.Run(delegate
                                {
                                    bool acquired = false;
                                    try
                                    {
                                        sem.Wait(cancel);
                                        acquired = true;
                                        if (cancel.IsCancellationRequested) return;
                                        // v6.0.4 잇달아 실패하면(연결이 끊김) 남은 묶음마다 시간 초과를 기다리지 않는다
                                        if (Volatile.Read(ref failedInRow) >= maxParallel) return;
                                        send(chunk);
                                        Interlocked.Exchange(ref failedInRow, 0);
                                    }
                                    catch (OperationCanceledException) { }
                                    catch (Exception ex)
                                    {
                                        Interlocked.Increment(ref failedInRow);
                                        Interlocked.CompareExchange(ref firstError, ex, null);
                                    }
                                    finally
                                    {
                                        // 취소되면 부른 쪽이 먼저 떠나며 sem 을 치웠을 수 있다
                                        if (acquired) { try { sem.Release(); } catch (ObjectDisposedException) { } }
                                    }
                                }, cancel);
                            }
                            try
                            {
                                int told = 0;
                                while (!Task.WaitAll(tasks, 90, cancel))
                                {
                                    int have = Volatile.Read(ref translatedCount);
                                    if (onChunkStored == null || have == told) continue;
                                    told = have;
                                    tell();
                                }
                            }
                            catch (OperationCanceledException) { return false; }
                        }
                    }

                    if (translatedCount == 0 && firstError != null && !again) throw firstError;
                    if (translatedCount > 0 || again)
                    {
                        // 몇 묶음만 실패했으면(잠깐 붐빔) true 를 돌려주어, 부른 쪽이 남은 줄을 지우지 않고 잠시 뒤 다시 묻는다.
                        //  2단계는 다시 물을 기회가 없으므로 여기서 남은 글만 한 번 더 보낸다. 답이 없어 오래 기다린 뒤면 되풀이하지 않는다.
                        if (firstError != null && !again && fallbackHighQualityOffline && unchecked(Environment.TickCount - askedAt) < 15000) { again = true; ci--; continue; }
                        lastRemoteError = firstError == null ? "" : firstError.Message ?? "";
                        MaybeSaveDiskCache(false);
                        usedProvider = cand.ProviderTag;
                        usedCacheNamespace = candNs;
                        return firstError != null || leftOut > 0 || givenUp > 0;
                    }
                    noAnswer = true;
                }
                catch (OperationCanceledException)
                {
                    return false;
                }
                catch (Exception error)
                {
                    // v6.0.4 화면이 바뀌어 우리가 끊은 요청은 AI 쪽 고장이 아니다. 예전에는 이것도 고장으로 세어 45초 동안 그 AI 를 쓰지 않았다.
                    if (cancel.IsCancellationRequested) return false;
                    if (again) { usedProvider = cand.ProviderTag; usedCacheNamespace = candNs; return true; }   // 앞 번에 받은 답은 그대로 쓴다
                    // 앞 답에서 빠졌던 글만 다시 물은 것이면 AI 고장으로 세지 않는다(45초 동안 그 AI 를 쉬게 하지 않는다)
                    if (asksAgain && !(error.InnerException is System.Net.WebException))
                    {
                        foreach (string line in missingExt) NoteLeftOut(line, candNs);
                        noAnswer = true;
                        continue;
                    }
                    lastRemoteError = error.Message ?? "";
                    bool isAuthOrQuotaError =
                        lastRemoteError.IndexOf("크레딧", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        lastRemoteError.IndexOf("401", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        lastRemoteError.IndexOf("403", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        lastRemoteError.IndexOf("API 키", StringComparison.OrdinalIgnoreCase) >= 0;
                    SetRemoteBackoff(cand.Mode, TimeSpan.FromSeconds(isAuthOrQuotaError ? 600 : 45));
                    Debug.WriteLine("[Backend fallback from " + cand.ProviderTag + "] " + lastRemoteError);
                }
            }

            // 2) Local persistent offline worker: Argos Translate (CTranslate2 batch) when selected OR when falling back
            // from an unavailable external AI engine if Argos is installed; otherwise built-in Bergamot.
            // Uses its own true offline cache namespace (never poisons external AI namespaces!) and switches beam_size
            // per request without killing or restarting the worker process.
            string argosStatus;
            bool useArgosLocal = cfg.Mode != TranslationBackendMode.OfflineBergamot &&
                DateTime.UtcNow >= argosRetryAfter &&
                ProbeArgosAvailability(engineDirectory, false, out argosStatus);
            // Argos 가 쉬는 중이면 아래에서 내장 Bergamot 으로 번역한다
            int desiredBeam = (cfg.BergamotHighQuality || fallbackHighQualityOffline) ? 2 : 1;
            string offlineNs = useArgosLocal
                ? (desiredBeam == 2 ? "argos2" : "argos")
                : (desiredBeam == 2 ? "bergamot2" : "");
            usedProvider = useArgosLocal
                ? (desiredBeam == 2 ? "Argos HQ" : "Argos")
                : (desiredBeam == 2 ? "Bergamot HQ" : "Bergamot");
            usedCacheNamespace = offlineNs;

            // v6.0.4 한 번에 다 옮길 때는 줄 수를 자르지 않는다(묶음으로 나눠 보내므로 한 요청의 시간 한도와는 상관없다).
            //  예전에는 1단계 64줄·2단계 120줄을 넘는 줄이 화면이 바뀔 때까지 영어로 남았다.
            int localLimit = translateAllAtOnce
                ? int.MaxValue
                : (useArgosLocal ? (fastFirstBatch ? 24 : 32) : (fastFirstBatch ? FirstBatchSize : NextBatchSize));
            int localCharBudget = translateAllAtOnce
                ? int.MaxValue
                : (useArgosLocal ? 2400 : (fastFirstBatch ? 1600 : 2400));
            List<string> missing = CollectUncached(sourceList, offlineNs, localLimit, localCharBudget);
            if (missing.Count == 0 || cancel.IsCancellationRequested) return false;

            // AI 가 답을 주지 않은 글이고 이 PC 의 번역기도 쓸 수 없으면 그만둔다. true 를 돌려주면 같은 글을 끝없이 다시 묻는다
            if (!useArgosLocal && Unavailable) return !noAnswer;
            if (cancel.IsCancellationRequested) return false;

            TaskCompletionSource<bool> readyWait;
            lock (workerLock)
            {
                if (disposed) return true;
                // Never kill/restart a healthy worker when only beam_size changed: pass beam_size per JSON request!
                if (worker == null || worker.HasExited || activeUseArgos != useArgosLocal)
                {
                    try { StartLocked(desiredBeam, useArgosLocal); }
                    catch (Exception error)
                    {
                        if (!(error is Win32Exception) && !(error is InvalidOperationException) && !(error is IOException)) throw;
                        RecordFailureLocked(error);
                        return true;
                    }
                }
                readyWait = readySignal;
            }

            if (readyWait != null && !readyWait.Task.IsCompleted)
            {
                try
                {
                    if (!WaitWithCancellation(readyWait.Task, TimeSpan.FromSeconds(30), cancel))
                    {
                        if (cancel.IsCancellationRequested) return false;
                        lock (workerLock) RecordFailureLocked(new IOException("The offline engine timed out while initializing."));
                        return true;
                    }
                    if (!readyWait.Task.Result)
                    {
                        lock (workerLock) RecordFailureLocked(new IOException("The offline engine failed to initialize."));
                        return true;
                    }
                }
                catch (OperationCanceledException) { return false; }
                catch (Exception error)
                {
                    lock (workerLock) RecordFailureLocked(error);
                    return true;
                }
            }

            if (cancel.IsCancellationRequested) return false;

            // Process offline batches in safe chunks (up to 32 per RPC for Argos, 24 for Bergamot) so
            // single-pass full-screen translation never hits the per-RPC 14s timeout on dense 60+ line pages.
            int localChunkSize = useArgosLocal ? 32 : 24;
            if (localChunkOverride > 0) localChunkSize = Math.Max(1, Math.Min(localChunkSize, localChunkOverride));
            Action storedNote = null;
            if (onChunkStored != null)
            {
                string noteNs = offlineNs, noteProvider = usedProvider;
                storedNote = delegate { try { onChunkStored(noteNs, noteProvider); } catch { } };
            }
            // v5.3.38: Bergamot 이면 보조 워커가 모자랄 때 뒤에서 띄운다 (이번 호출은 기다리지 않음)
            bool dedicated = !useArgosLocal && EffectiveWorkerCount > 1;
            bool ownBeam = true;
            if (!useArgosLocal)
            {
                int primaryBeam;
                lock (workerLock) primaryBeam = activeBeamSize;
                ownBeam = desiredBeam == primaryBeam;
                if (dedicated && !ownBeam) NoteBeamWanted(desiredBeam);
                EnsureHelpers();
            }
            try
            {
                // v5.3.44 개략 번역(묶음 크기를 줄여 부른 경우): 번역기 여러 개가 고르게 나눠 갖게 한다
                bool draftLocal = localChunkOverride > 0 && !useArgosLocal;
                if (draftLocal && DraftSentenceSplit)
                {
                    // 긴 문단은 문장으로 나눠 보낸다. 문단 하나를 번역기 하나가 붙들면 나머지 번역기가 놀기 때문이다.
                    List<string[]> pieces;
                    List<string> units = SplitMissingForDraft(missing, offlineNs, out pieces);
                    if (units != null)
                    {
                        List<string> whole = missing;
                        var done = new bool[whole.Count];
                        Action unitNote = delegate
                        {
                            ComposeSplitTexts(whole, pieces, done, offlineNs);
                            if (storedNote != null) storedNote();
                        };
                        int unitState = units.Count == 0 ? LocalOk : RunLocalChunks(units,
                            ChunkSizeFor(units, DraftUnitChunkSize(units.Count, localChunkSize, desiredBeam), LocalChunkChars),
                            desiredBeam, isIdeContext, offlineNs, cancel, dedicated, ownBeam, unitNote);
                        ComposeSplitTexts(whole, pieces, done, offlineNs);
                        if (unitState == LocalCancelled) return false;
                        if (unitState == LocalFailed) return true;
                        // 문장으로 나눠서는 다 채우지 못한 글(문장 하나가 빈 답으로 온 경우)만 예전처럼 통째로 번역한다
                        var rest = new List<string>();
                        for (int i = 0; i < whole.Count; i++) if (pieces[i] != null && !done[i]) rest.Add(whole[i]);
                        if (rest.Count == 0)
                        {
                            MaybeSaveDiskCache(false);
                            return false;
                        }
                        if (storedNote != null) storedNote();
                        missing = rest;
                    }
                }
                if (draftLocal) localChunkSize = DraftUnitChunkSize(missing.Count, localChunkSize, desiredBeam);
                localChunkSize = ChunkSizeFor(missing, localChunkSize, LocalChunkChars);
                int runState = RunLocalChunks(missing, localChunkSize, desiredBeam, isIdeContext, offlineNs, cancel, dedicated, ownBeam, storedNote);
                if (runState == LocalCancelled) return false;
                if (runState == LocalFailed) return true;
                MaybeSaveDiskCache(false);
                return false;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception error)
            {
                if (!(error is IOException) && !(error is InvalidOperationException) &&
                    !(error is ArgumentException) && !(error is AggregateException) && !(error is Win32Exception))
                    throw;
                lock (workerLock) RecordFailureLocked(error);
                return true;
            }
        }

        private const int LocalOk = 0, LocalCancelled = 1, LocalFailed = 2;
        private const int LocalChunkChars = 7200;   // PC 안 번역기 한 묶음의 글자 수 한도(요청 하나의 시간 한도 14초를 넘기지 않게)

        private static int ExternalChunkChars(TranslationBackendMode mode)
        {
            if (mode == TranslationBackendMode.DeepLApi) return 12000;   // 번역 전용이라 빠르다
            return mode == TranslationBackendMode.OllamaLocal ? 1800 : 3000;
        }

        // 글을 차례로 담아 묶음(시작 자리, 개수)을 만든다. 개수나 글자 수 한도를 넘기 직전에 끊으므로, 긴 문단 몇 개 때문에 짧은 글까지 잘게 나뉘지 않는다.
        internal static List<KeyValuePair<int, int>> PackChunks(List<string> texts, int maxCount, int maxChars)
        {
            var chunks = new List<KeyValuePair<int, int>>();
            for (int offset = 0; offset < texts.Count; )
            {
                int take = 1, sum = texts[offset].Length;
                while (take < maxCount && offset + take < texts.Count && sum + texts[offset + take].Length <= maxChars)
                {
                    sum += texts[offset + take].Length;
                    take++;
                }
                chunks.Add(new KeyValuePair<int, int>(offset, take));
                offset += take;
            }
            return chunks;
        }

        // 묶음 크기를 정한다: 어느 묶음도 글자 수 한도를 넘지 않을 때까지 줄인다(글 하나가 한도보다 길면 그 글만 따로 보낸다).
        internal static int ChunkSizeFor(List<string> texts, int size, int maxChars)
        {
            while (size > 1)
            {
                bool fits = true;
                for (int offset = 0; offset < texts.Count && fits; offset += size)
                {
                    int end = Math.Min(texts.Count, offset + size), sum = 0;
                    for (int i = offset; i < end; i++) sum += texts[i].Length;
                    if (sum > maxChars && end - offset > 1) fits = false;
                }
                if (fits) break;
                size = Math.Max(1, size * 2 / 3);
            }
            return size;
        }

        // 글 목록을 묶음으로 나눠 PC 안 번역기로 번역하고 번역 기억에 넣는다.
        private int RunLocalChunks(List<string> missing, int localChunkSize, int desiredBeam, bool isIdeContext, string offlineNs,
            CancellationToken cancel, bool dedicated, bool ownBeam, Action storedNote)
        {
            int chunkCount = (missing.Count + localChunkSize - 1) / localChunkSize;
            if (dedicated && (chunkCount >= 2 || !ownBeam))
            {
                // · 묶음이 둘 이상이면 같은 beam 전용 워커들이 묶음을 하나씩 나눠 번역한다 (묶음 구성은 예전 그대로)
                // · 주 워커와 beam 이 다르면(예: 기본 번역 뒤의 정밀 번역) 그 beam 전용 보조 워커가 번역한다
                return TranslateChunksInParallel(missing, localChunkSize, chunkCount, desiredBeam,
                    isIdeContext, offlineNs, cancel, ownBeam, storedNote);
            }
            for (int offset = 0; offset < missing.Count; offset += localChunkSize)
            {
                if (cancel.IsCancellationRequested) return LocalCancelled;
                int take = Math.Min(localChunkSize, missing.Count - offset);
                ChunkResult chunk;
                int chunkState = TranslateChunk(null, null, missing, offset, take, desiredBeam, cancel, out chunk);
                if (chunkState != LocalOk) return chunkState;
                StoreChunk(missing, offset, chunk, isIdeContext, offlineNs);
                if (storedNote != null && offset + take < missing.Count) storedNote();
            }
            return LocalOk;
        }

        // ── v5.3.44 개략 번역: 긴 문단을 문장으로 나눠 번역기 여러 개가 나눠 번역 ──
        internal static bool DraftSentenceSplit = true;   // 끄면 문단을 통째로 보낸다(예전 방식, 시험용)
        internal const int DraftSplitMinChars = 120;      // 이보다 짧은 글은 나누지 않는다
        private const int DraftSplitMinPiece = 24;        // 나눈 조각이 이보다 짧으면 옆 문장과 함께 둔다
        private static readonly HashSet<string> noSplitAbbreviations = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "mr", "mrs", "ms", "dr", "prof", "sr", "jr", "st", "vs", "etc", "no", "nos", "fig", "figs", "eq", "vol", "inc", "ltd", "co",
            "corp", "approx", "dept", "est", "ca", "cf", "al", "pp", "ed", "eds", "gen", "col", "lt", "sgt", "capt", "rev", "hon",
            "jan", "feb", "mar", "apr", "jun", "jul", "aug", "sep", "sept", "oct", "nov", "dec", "mt", "ave", "blvd", "rd", "sec", "ch", "art", "ref"
        };

        // 긴 글을 문장으로 나눈다. 나눌 것이 없으면 null.
        //  나누는 곳: . ! ? (뒤에 붙은 닫는 따옴표·괄호 포함) 다음에 빈칸이 있고 그다음이 대문자·숫자·여는 따옴표·여는 괄호일 때
        //  나누지 않는 곳: 약어(Mr. e.g. U.S. etc. Fig. …), 한 글자 머리글자(J. Smith), 번호(3. Title), 말줄임표 뒤
        internal static string[] SplitDraftSentences(string text)
        {
            if (string.IsNullOrEmpty(text) || text.Length < DraftSplitMinChars) return null;
            List<string> parts = null;
            int start = 0;
            for (int i = 0; i < text.Length - 2; i++)
            {
                char c = text[i];
                if (c != '.' && c != '!' && c != '?') continue;
                int j = i + 1;
                while (j < text.Length && (text[j] == '"' || text[j] == '\'' || text[j] == ')' || text[j] == ']' || text[j] == '\u201D' || text[j] == '\u2019')) j++;
                if (j >= text.Length || text[j] != ' ') continue;
                int k = j;
                while (k < text.Length && text[k] == ' ') k++;
                if (k >= text.Length) break;
                char n = text[k];
                if (!(char.IsUpper(n) || char.IsDigit(n) || n == '"' || n == '\u201C' || n == '(' || n == '[')) continue;
                if (c == '.' && !PeriodEndsSentence(text, start, i)) continue;
                if (j - start < DraftSplitMinPiece) continue;
                if (parts == null) parts = new List<string>();
                parts.Add(text.Substring(start, j - start));
                start = k;
                i = k - 1;
            }
            if (parts == null) return null;
            string tail = text.Substring(start);
            if (tail.Length < DraftSplitMinPiece) parts[parts.Count - 1] = parts[parts.Count - 1] + " " + tail;
            else parts.Add(tail);
            return parts.Count >= 2 ? parts.ToArray() : null;
        }

        // 이 마침표가 문장 끝인가(약어·머리글자·번호·말줄임표가 아닌가)
        private static bool PeriodEndsSentence(string text, int pieceStart, int dot)
        {
            int ws = dot;
            while (ws > pieceStart && (char.IsLetterOrDigit(text[ws - 1]) || text[ws - 1] == '.')) ws--;
            int len = dot - ws;
            if (len <= 0) return true;                       // 닫는 괄호·따옴표 뒤의 마침표
            bool allDigits = true, hasDot = false;
            for (int i = ws; i < dot; i++)
            {
                if (text[i] == '.') hasDot = true;
                if (!char.IsDigit(text[i])) allDigits = false;
            }
            if (hasDot) return false;                        // e.g.  U.S.  말줄임표  example.com.
            if (len == 1 && char.IsLetter(text[ws])) return false; // 머리글자
            if (allDigits && (len <= 3 || ws == pieceStart)) return false; // 번호
            return !noSplitAbbreviations.Contains(text.Substring(ws, len));
        }

        // 번역할 글 목록에서 긴 글을 문장으로 나눈 '보낼 글' 목록을 만든다. 나눈 글이 하나도 없으면 null.
        //  pieces[i] = i 번째 글의 문장들(나누지 않은 글은 null). 번역 기억에 이미 있는 문장과 겹치는 문장은 보내지 않는다.
        private List<string> SplitMissingForDraft(List<string> missing, string ns, out List<string[]> pieces)
        {
            pieces = null;
            var split = new List<string[]>(missing.Count);
            bool any = false;
            for (int i = 0; i < missing.Count; i++)
            {
                string[] s = SplitDraftSentences(missing[i]);
                split.Add(s);
                if (s != null) any = true;
            }
            if (!any) return null;
            var units = new List<string>(missing.Count * 2);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < missing.Count; i++)
            {
                if (split[i] == null)
                {
                    if (seen.Add(missing[i])) units.Add(missing[i]);
                    continue;
                }
                for (int k = 0; k < split[i].Length; k++)
                {
                    string dummy;
                    if (seen.Add(split[i][k]) && !TryGetCached(split[i][k], ns, out dummy)) units.Add(split[i][k]);
                }
            }
            pieces = split;
            return units;
        }

        // 문장이 모두 번역된 글은 문장 번역을 이어 붙여 그 글의 번역으로 번역 기억에 넣는다.
        private void ComposeSplitTexts(List<string> whole, List<string[]> pieces, bool[] done, string ns)
        {
            for (int i = 0; i < whole.Count; i++)
            {
                if (done[i] || pieces[i] == null) continue;
                var joined = new StringBuilder();
                bool all = true;
                for (int k = 0; k < pieces[i].Length; k++)
                {
                    string part;
                    if (!TryGetCached(pieces[i][k], ns, out part) || string.IsNullOrWhiteSpace(part)) { all = false; break; }
                    if (joined.Length > 0) joined.Append(' ');
                    joined.Append(part.Trim());
                }
                if (!all) continue;
                Remember(ScopedKey(whole[i], ns), joined.ToString());
                done[i] = true;
            }
        }

        // 개략 번역 묶음 크기: 글 수를 번역기 수로 나눈 만큼(번역기마다 한 묶음), 정해 둔 크기를 넘지 않게
        private int DraftUnitChunkSize(int count, int cap, int beam)
        {
            int lanes;
            lock (helperLock) lanes = Math.Max(1, WorkersForBeamLocked(beam, EffectiveWorkerCount));
            return Math.Max(1, Math.Min(cap, (count + lanes - 1) / lanes));
        }

        // 묶음 하나(최대 24문장, Argos 는 32문장)를 번역기에 보내 답을 받는다. 번역 기억에는 아직 넣지 않는다.
        // helper 가 null 이면 주 워커, 아니면 그 보조 워커가 번역한다. 보내는 글과 순서는 어느 쪽이든 똑같다.
        private int TranslateChunk(HelperWorker helper, ParallelRun run, List<string> missing, int offset, int take,
            int desiredBeam, CancellationToken cancel, out ChunkResult result)
        {
            result = null;
            var protectedList = new List<ProtectedText>(take);
            var sendTexts = new string[take];
            for (int i = 0; i < take; i++)
            {
                ProtectedText pt = TranslationPipeline.PreprocessForEngine(missing[offset + i], true);
                protectedList.Add(pt);
                sendTexts[i] = pt.Text;
            }

            string[] translations;
            int sendState = helper == null
                ? SendLocalBatch(sendTexts, desiredBeam, cancel, out translations)
                : SendHelperBatch(helper, run, sendTexts, desiredBeam, out translations);
            if (sendState != LocalOk) return sendState;

            // 번역기가 용어집 이름표(LMTKn)를 빠뜨린 문장은 용어집 없이 한 번 더 번역한다
            // (용어가 통째로 사라진 문장보다 용어집 없이 번역한 문장이 낫다)
            var retryIdx = new List<int>();
            for (int i = 0; i < take; i++)
                if (TranslationPipeline.HasMissingGlossaryToken(translations[i], protectedList[i].Tokens) || TranslationPipeline.LostAmount(missing[offset + i], translations[i])) retryIdx.Add(i);
            if (retryIdx.Count > 0)
            {
                var retryProtected = new List<ProtectedText>(retryIdx.Count);
                var retryTexts = new string[retryIdx.Count];
                for (int r = 0; r < retryIdx.Count; r++)
                {
                    ProtectedText plain = TranslationPipeline.PreprocessForEngine(missing[offset + retryIdx[r]], true, false);
                    retryProtected.Add(plain);
                    retryTexts[r] = plain.Text;
                }
                string[] retryOut;
                int retryState = helper == null
                    ? SendLocalBatch(retryTexts, desiredBeam, cancel, out retryOut)
                    : SendHelperBatch(helper, run, retryTexts, desiredBeam, out retryOut);
                if (retryState == LocalCancelled) return LocalCancelled;
                // 보조 워커가 다시 번역에 실패하면 이 묶음 전체를 주 워커가 처음부터 다시 한다 (결과를 예전과 같게)
                if (retryState == LocalFailed && helper != null) return LocalFailed;
                if (retryState == LocalOk)
                {
                    for (int r = 0; r < retryIdx.Count; r++)
                    {
                        translations[retryIdx[r]] = retryOut[r];
                        protectedList[retryIdx[r]] = retryProtected[r];
                    }
                }
            }

            result = new ChunkResult(translations, protectedList);
            return LocalOk;
        }

        // 번역한 묶음을 다듬어 번역 기억에 넣는다. 번역을 부른 스레드에서만, 묶음 차례대로 부른다.
        private void StoreChunk(List<string> missing, int offset, ChunkResult chunk, bool isIdeContext, string offlineNs)
        {
            for (int i = 0; i < chunk.Translations.Length; i++)
            {
                string cleaned = TranslationPipeline.PostprocessTranslation(chunk.Translations[i], chunk.Protected[i].Tokens, isIdeContext, missing[offset + i]);
                // 실패·환각으로 빈 결과가 나오면 저장하지 않는다 (저장하면 그 문장은 다시 번역되지 않음)
                if (string.IsNullOrWhiteSpace(cleaned)) continue;
                Remember(ScopedKey(missing[offset + i], offlineNs), cleaned);
            }
        }

        // 묶음 여러 개를 같은 beam 전용 워커들이 하나씩 나눠 번역한다.
        // · "운전 워커"는 부른 스레드가 직접 쓰는 워커다. 주 워커의 beam 과 같으면 주 워커(usePrimary),
        //   다르면 그 beam 전용 보조 워커 하나를 잡아 쓴다. 나머지 보조 워커는 옆 차선으로 합류한다.
        // · 번역 기억에는 앞 묶음부터 차례로 넣는다 → 중간에 취소·실패해도 예전(차례대로 번역)과 같은 모양으로 남는다.
        private int TranslateChunksInParallel(List<string> missing, int chunkSize, int chunkCount, int beam,
            bool isIdeContext, string offlineNs, CancellationToken cancel, bool usePrimary, Action onStored = null)
        {
            var run = new ParallelRun(missing, chunkSize, chunkCount, beam, cancel);
            run.OnStored = onStored;
            int stored = 0;
            long driverMaxMs = 0;
            var watch = new Stopwatch();
            HelperWorker driver = null;      // null 이면 주 워커가 번역
            CancellationTokenRegistration wake = default(CancellationTokenRegistration);
            try
            {
                // 취소되면 기다리던 쪽을 바로 깨운다
                wake = cancel.Register(delegate { lock (run.Gate) Monitor.PulseAll(run.Gate); });
            }
            catch (ObjectDisposedException) { }
            try
            {
                // 주 워커와 beam 이 다르면 그 beam 전용 워커를 잡는다. 못 잡으면 예전처럼 주 워커가 번역한다.
                if (!usePrimary) driver = AcquireDriver(beam, cancel);

                // 1) 운전 워커 차선: 묶음을 하나 집기 전에, 준비된 보조 워커가 있으면 합류시킨다
                while (true)
                {
                    if (cancel.IsCancellationRequested)
                    {
                        StoreFinishedPrefix(run, ref stored, isIdeContext, offlineNs);
                        return LocalCancelled;
                    }
                    AddHelperLanes(run);
                    int index = Interlocked.Increment(ref run.Next);
                    if (index >= chunkCount) break;
                    ChunkResult chunk;
                    watch.Restart();
                    int state = TranslateChunkOnDriver(ref driver, run, index, cancel, out chunk);
                    driverMaxMs = Math.Max(driverMaxMs, watch.ElapsedMilliseconds);
                    if (state != LocalOk)
                    {
                        StoreFinishedPrefix(run, ref stored, isIdeContext, offlineNs);
                        return state;
                    }
                    lock (run.Gate) run.Results[index] = chunk;
                    StoreFinishedPrefix(run, ref stored, isIdeContext, offlineNs);
                }

                // 2) 옆 차선이 맡은 묶음을 기다린다. 실패했거나 너무 오래 걸리면 운전 워커가 대신 번역한다.
                long rescueAfterMs = Math.Max(HelperRescueMinMs, driverMaxMs * 2);
                watch.Restart();
                while (true)
                {
                    StoreFinishedPrefix(run, ref stored, isIdeContext, offlineNs);
                    if (stored >= chunkCount) return LocalOk;
                    if (cancel.IsCancellationRequested) return LocalCancelled;

                    int takeOver = -1;
                    HelperWorker slow = null;
                    lock (run.Gate)
                    {
                        int firstOpen = -1;
                        for (int i = stored; i < chunkCount; i++)
                        {
                            if (run.Results[i] != null) continue;
                            if (firstOpen < 0) firstOpen = i;
                            if (run.HelperFailed[i]) { takeOver = i; break; }
                        }
                        if (firstOpen < 0) continue;
                        if (takeOver < 0)
                        {
                            long waited = watch.ElapsedMilliseconds;
                            if (waited < rescueAfterMs)
                            {
                                Monitor.Wait(run.Gate, (int)Math.Max(1, Math.Min(250, rescueAfterMs - waited)));
                                continue;
                            }
                            takeOver = firstOpen;
                            slow = run.InFlight[firstOpen];
                        }
                    }

                    // 이렇게 느린 보조 워커는 버린다 (쉬었다가 새로 띄움)
                    if (slow != null) RetireHelper(slow, true);
                    ChunkResult rescued;
                    int rescueState = TranslateChunkOnDriver(ref driver, run, takeOver, cancel, out rescued);
                    if (rescueState != LocalOk)
                    {
                        StoreFinishedPrefix(run, ref stored, isIdeContext, offlineNs);
                        return rescueState;
                    }
                    lock (run.Gate)
                    {
                        if (run.Results[takeOver] == null) run.Results[takeOver] = rescued;
                    }
                    Interlocked.Increment(ref helperRescues);
                    watch.Restart();
                }
            }
            finally
            {
                run.Stop = true;
                lock (run.Gate) Monitor.PulseAll(run.Gate);
                wake.Dispose();
                if (driver != null) Interlocked.Exchange(ref driver.Claimed, 0);
            }
        }

        // 운전 워커로 묶음 하나를 번역한다. 운전 워커가 보조 워커인데 실패하면 그 워커를 버리고
        // 같은 beam 의 다른 보조 워커로, 그것도 없으면 주 워커(예전 방식)로 같은 묶음을 다시 번역한다.
        private int TranslateChunkOnDriver(ref HelperWorker driver, ParallelRun run, int index, CancellationToken cancel, out ChunkResult chunk)
        {
            int offset = index * run.ChunkSize;
            int take = Math.Min(run.ChunkSize, run.Missing.Count - offset);
            while (true)
            {
                if (driver == null)
                    return TranslateChunk(null, null, run.Missing, offset, take, run.Beam, cancel, out chunk);

                int state;
                try { state = TranslateChunk(driver, run, run.Missing, offset, take, run.Beam, cancel, out chunk); }
                catch (Exception error)
                {
                    Debug.WriteLine("[OfflineEngine helper driver] " + error.Message);
                    chunk = null;
                    state = LocalFailed;
                }
                if (state == LocalOk)
                {
                    Interlocked.Increment(ref helperChunks);
                    lock (helperLock) helperFailures = 0;
                    return LocalOk;
                }
                if (state == LocalCancelled) return LocalCancelled;

                HelperWorker failed = driver;
                driver = null;
                Interlocked.Exchange(ref failed.Claimed, 0);
                RetireHelper(failed, true);
                Interlocked.Increment(ref helperRescues);
                // 같은 beam 의 다른 전용 워커가 살아 있으면(옆 차선에서 일하는 중이어도) 빌 때까지 기다려 그 워커로 다시 번역한다.
                // 하나도 없을 때만 주 워커로 돌아간다(예전 방식).
                driver = AcquireDriver(run.Beam, cancel);
                if (driver == null && cancel.IsCancellationRequested) return LocalCancelled;
            }
        }

        // 주 워커와 beam 이 다른 번역(예: 기본 번역 뒤의 정밀 번역)을 맡을 전용 워커 하나를 잡는다.
        // 준비된 워커가 없으면 뜰 때까지 잠깐(최대 4초) 기다린다. 끝내 못 잡으면 null → 예전처럼 주 워커가 번역.
        private HelperWorker AcquireDriver(int beam, CancellationToken cancel)
        {
            var waited = Stopwatch.StartNew();
            while (true)
            {
                List<HelperWorker> got = ClaimHelpers(beam, 1);
                if (got != null && got.Count > 0) return got[0];
                if (disposed || cancel.IsCancellationRequested) return null;
                if (waited.ElapsedMilliseconds >= 4000 || !HelperPossible(beam)) return null;
                EnsureHelpers();
                Thread.Sleep(10);
            }
        }

        // 이 beam 전용 워커를 곧 쓸 수 있는지 (떠 있거나, 뜨는 중이거나, 지금 띄울 수 있는지)
        private bool HelperPossible(int beam)
        {
            lock (helperLock)
            {
                if (disposed) return false;
                for (int i = 0; i < helpers.Count; i++)
                    if (helpers[i].Beam == beam && !helpers[i].Dead) return true;
                if (helperStarting) return true;
                return !helpersDisabled && DateTime.UtcNow >= helperRetryAfter;
            }
        }

        // 앞에서부터 이어서 끝난 묶음만 번역 기억에 넣는다 (부른 스레드에서만 부름)
        private void StoreFinishedPrefix(ParallelRun run, ref int stored, bool isIdeContext, string offlineNs)
        {
            int was = stored;
            while (stored < run.ChunkCount)
            {
                ChunkResult chunk;
                lock (run.Gate) chunk = run.Results[stored];
                if (chunk == null) break;
                StoreChunk(run.Missing, stored * run.ChunkSize, chunk, isIdeContext, offlineNs);
                stored++;
            }
            // v5.3.44 새로 들어간 묶음이 있고 아직 남은 묶음이 있으면 알린다(마지막 묶음은 부른 쪽이 곧 끝 화면을 만든다)
            if (stored != was && stored < run.ChunkCount && run.OnStored != null) run.OnStored();
        }

        // 아직 아무도 안 집은 묶음이 남아 있으면, 준비된 보조 워커를 차선으로 합류시킨다
        private void AddHelperLanes(ParallelRun run)
        {
            int unclaimed = run.ChunkCount - (run.Next + 1);
            int room = Math.Min(unclaimed - 1, (run.ChunkCount - 1) - run.LanesStarted);
            if (room <= 0) return;
            List<HelperWorker> claimed = ClaimHelpers(run.Beam, room);
            if (claimed == null) return;
            for (int i = 0; i < claimed.Count; i++)
            {
                HelperWorker lane = claimed[i];
                try
                {
                    Task.Factory.StartNew(delegate { RunHelperLane(lane, run); }, TaskCreationOptions.LongRunning);
                    run.LanesStarted++;
                    if (run.LanesStarted == 1) Interlocked.Increment(ref parallelCalls);
                }
                catch (Exception error)
                {
                    Interlocked.Exchange(ref lane.Claimed, 0);
                    Debug.WriteLine("[OfflineEngine helper lane] " + error.Message);
                }
            }
        }

        // 보조 워커 차선: 남은 묶음을 하나씩 집어 번역해 칠판에 올린다
        private void RunHelperLane(HelperWorker helper, ParallelRun run)
        {
            try
            {
                while (!run.Stop && !run.Cancel.IsCancellationRequested && !helper.Dead)
                {
                    int index = Interlocked.Increment(ref run.Next);
                    if (index >= run.ChunkCount) break;
                    lock (run.Gate) run.InFlight[index] = helper;

                    int offset = index * run.ChunkSize;
                    ChunkResult chunk = null;
                    int state;
                    try
                    {
                        state = TranslateChunk(helper, run, run.Missing, offset, Math.Min(run.ChunkSize, run.Missing.Count - offset),
                            run.Beam, run.Cancel, out chunk);
                    }
                    catch (Exception error)
                    {
                        Debug.WriteLine("[OfflineEngine helper lane] " + error.Message);
                        state = LocalFailed;
                    }

                    lock (run.Gate)
                    {
                        run.InFlight[index] = null;
                        if (state == LocalOk && chunk != null)
                        {
                            if (run.Results[index] == null) run.Results[index] = chunk;
                        }
                        else
                        {
                            // 못 끝낸 묶음은 주 워커가 다시 번역한다
                            run.HelperFailed[index] = true;
                        }
                        Monitor.PulseAll(run.Gate);
                    }

                    if (state == LocalOk)
                    {
                        Interlocked.Increment(ref helperChunks);
                        lock (helperLock) helperFailures = 0;
                        continue;
                    }
                    if (state == LocalFailed) RetireHelper(helper, true);
                    break;
                }
            }
            finally
            {
                Interlocked.Exchange(ref helper.Claimed, 0);
            }
        }

        // 보조 워커에 한 묶음을 보내고 답을 받는다 (주 워커의 SendLocalBatch 와 같은 일)
        private int SendHelperBatch(HelperWorker helper, ParallelRun run, string[] sendTexts, int desiredBeam, out string[] translations)
        {
            translations = null;
            int requestId;
            var responseTcs = new TaskCompletionSource<string[]>();
            try
            {
                lock (helper.Gate)
                {
                    if (helper.Dead || !helper.Ready || helper.Proc == null) return LocalFailed;
                    helper.WarmSent = true;     // 실제 번역을 맡았으니 따로 데울 필요 없음
                    requestId = ++helper.NextId;
                    helper.Pending[requestId] = responseTcs;

                    var payload = new Dictionary<string, object>
                    {
                        { "id", requestId },
                        { "beam_size", desiredBeam },
                        { "texts", sendTexts }
                    };
                    byte[] request = Encoding.UTF8.GetBytes(helper.SendJson.Serialize(payload) + "\n");
                    helper.Proc.StandardInput.BaseStream.Write(request, 0, request.Length);
                    helper.Proc.StandardInput.BaseStream.Flush();
                    Interlocked.Increment(ref helper.Outstanding);
                    helper.LastSendTick = Environment.TickCount;
                }
            }
            catch (Exception error)
            {
                Debug.WriteLine("[OfflineEngine helper send] " + error.Message);
                return LocalFailed;
            }

            var waited = Stopwatch.StartNew();
            while (true)
            {
                bool done;
                try { done = responseTcs.Task.Wait(100, run.Cancel); }
                catch (OperationCanceledException)
                {
                    lock (helper.Gate) helper.Pending.Remove(requestId);
                    return LocalCancelled;
                }
                catch (AggregateException) { return LocalFailed; }   // 보조 워커가 끝났거나 오류를 돌려줌
                if (done) break;
                if (run.Stop)
                {
                    lock (helper.Gate) helper.Pending.Remove(requestId);
                    return LocalCancelled;
                }
                if (waited.ElapsedMilliseconds >= HelperTimeoutMs)
                {
                    lock (helper.Gate) helper.Pending.Remove(requestId);
                    return LocalFailed;
                }
            }

            string[] result = responseTcs.Task.Result;
            if (result == null || result.Length != sendTexts.Length) return LocalFailed;
            translations = result;
            return LocalOk;
        }

        // 오프라인 번역기(Argos·Bergamot)에 한 묶음을 보내고 답을 받는다.
        private int SendLocalBatch(string[] sendTexts, int desiredBeam, CancellationToken cancel, out string[] translations)
        {
            translations = null;
            int requestId;
            TaskCompletionSource<string[]> responseTcs;
            lock (workerLock)
            {
                if (disposed || worker == null || worker.HasExited)
                {
                    RecordFailureLocked(new IOException("The offline translation process is not running."));
                    return LocalFailed;
                }
                requestId = ++nextRequestId;
                responseTcs = new TaskCompletionSource<string[]>();
                pendingRequests[requestId] = responseTcs;

                var payload = new Dictionary<string, object>
                {
                    { "id", requestId },
                    { "beam_size", desiredBeam },
                    { "texts", sendTexts }
                };
                byte[] request = Encoding.UTF8.GetBytes(json.Serialize(payload) + "\n");
                worker.StandardInput.BaseStream.Write(request, 0, request.Length);
                worker.StandardInput.BaseStream.Flush();
            }

            if (!WaitWithCancellation(responseTcs.Task, TimeSpan.FromSeconds(14), cancel))
            {
                lock (workerLock) pendingRequests.Remove(requestId);
                if (cancel.IsCancellationRequested) return LocalCancelled;
                lock (workerLock) RecordFailureLocked(new IOException("The offline translation process did not respond in time."));
                return LocalFailed;
            }

            string[] result = responseTcs.Task.Result;
            if (result == null || result.Length != sendTexts.Length)
            {
                lock (workerLock) RecordFailureLocked(new IOException("The offline translation response was incomplete."));
                return LocalFailed;
            }
            translations = result;
            return LocalOk;
        }

        private List<string> CollectUncached(List<string> sourceList, string ns, int limit, int charBudget)
        {
            var missing = new List<string>(Math.Min(limit, 64));
            int totalChars = 0;
            for (int i = 0; i < sourceList.Count; i++)
            {
                string key = sourceList[i];
                string dummy;
                if (TryGetCached(key, ns, out dummy)) continue;
                if (missing.Count > 0 && totalChars + key.Length > charBudget) break;
                missing.Add(key);
                totalChars += key.Length;
                if (missing.Count >= limit) break;
            }
            return missing;
        }

        private static bool WaitWithCancellation(Task task, TimeSpan timeout, CancellationToken cancel)
        {
            try { return task.Wait((int)timeout.TotalMilliseconds, cancel); }
            catch (OperationCanceledException) { return false; }
        }

        private void StartLocked(int beamSize, bool useArgos = false)
        {
            StopWorkerLocked();
            activeBeamSize = beamSize == 2 ? 2 : 1;
            string pyExe = useArgos ? PaddleOcrWorker.FindPythonExecutable(engineDirectory, true) : null;
            string argosScript = Path.Combine(engineDirectory, "argos_worker.py");
            bool canStartArgos = useArgos && !string.IsNullOrEmpty(pyExe) && File.Exists(argosScript);
            activeUseArgos = canStartArgos;

            ProcessStartInfo processInfo;
            if (canStartArgos)
            {
                processInfo = new ProcessStartInfo
                {
                    FileName = pyExe,
                    Arguments = "\"" + argosScript + "\" " + activeBeamSize,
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
                processInfo.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
                processInfo.EnvironmentVariables.Remove("OMP_THREAD_LIMIT");
            }
            else
            {
                processInfo = CreateBergamotStartInfo(activeBeamSize);
            }
            // Argos 로 바뀌면 Bergamot 보조 워커는 쓸 일이 없으니 꺼서 메모리를 돌려준다
            if (canStartArgos) StopHelpers();
            Process proc = Process.Start(processInfo);
            job.Add(proc);
            // v5.3.38: 워커를 여러 개 쓸 때는 워커마다 다른 물리 코어 묶음을 쓰게 한다 (주 워커 = 0번 차선)
            if (!canStartArgos) ApplyAffinity(proc, LaneAffinityMask(0, EffectiveWorkerCount));
            proc.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
            {
                if (!string.IsNullOrEmpty(e.Data)) Debug.WriteLine("[OfflineWorker stderr] " + e.Data);
            };
            proc.BeginErrorReadLine();

            worker = proc;
            readySignal = new TaskCompletionSource<bool>();
            Task.Factory.StartNew(() => ReadStdoutLoop(proc, readySignal), TaskCreationOptions.LongRunning);
        }

        // Bergamot 번역기(node.exe translate.cjs)를 띄우는 방법. 주 워커와 보조 워커가 똑같이 쓴다.
        private ProcessStartInfo CreateBergamotStartInfo(int beamSize)
        {
            var processInfo = new ProcessStartInfo
            {
                FileName = Path.Combine(engineDirectory, "node.exe"),
                Arguments = "translate.cjs " + (beamSize == 2 ? 2 : 1),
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
            processInfo.EnvironmentVariables.Remove("NODE_OPTIONS");
            return processInfo;
        }

        // ───────────────────────── v5.3.38 보조 워커 관리 ─────────────────────────

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatusEx
        {
            public uint Length;
            public uint MemoryLoad;
            public ulong TotalPhys;
            public ulong AvailPhys;
            public ulong TotalPageFile;
            public ulong AvailPageFile;
            public ulong TotalVirtual;
            public ulong AvailVirtual;
            public ulong AvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

        // 이 PC 의 메모리 크기(MB). 알 수 없으면 0.
        internal static long TotalMemoryMb()
        {
            try
            {
                var status = new MemoryStatusEx();
                status.Length = (uint)Marshal.SizeOf(typeof(MemoryStatusEx));
                if (GlobalMemoryStatusEx(ref status)) return (long)(status.TotalPhys / (1024UL * 1024UL));
            }
            catch { }
            return 0;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetLogicalProcessorInformation(IntPtr buffer, ref uint returnLength);

        private static List<long> cachedCoreMasks;

        // 물리 코어마다 "그 코어에 딸린 논리 프로세서" 비트를 돌려준다 (하이퍼스레딩이면 코어 하나에 비트 둘).
        // 알 수 없거나 논리 프로세서가 64개를 넘으면 빈 목록 → 코어 나누기를 하지 않는다.
        internal static List<long> PhysicalCoreMasks()
        {
            List<long> cached = cachedCoreMasks;
            if (cached != null) return cached;
            var cores = new List<long>();
            try
            {
                if (Environment.ProcessorCount <= 64)
                {
                    uint length = 0;
                    GetLogicalProcessorInformation(IntPtr.Zero, ref length);
                    if (length > 0)
                    {
                        IntPtr buffer = Marshal.AllocHGlobal((int)length);
                        try
                        {
                            if (GetLogicalProcessorInformation(buffer, ref length))
                            {
                                int entrySize = IntPtr.Size == 8 ? 32 : 24;
                                for (int offset = 0; offset + entrySize <= (int)length; offset += entrySize)
                                {
                                    long mask = IntPtr.Size == 8
                                        ? Marshal.ReadInt64(buffer, offset)
                                        : (long)(uint)Marshal.ReadInt32(buffer, offset);
                                    int relation = Marshal.ReadInt32(buffer, offset + IntPtr.Size);
                                    if (relation == 0 && mask != 0) cores.Add(mask);   // 0 = 물리 코어 항목
                                }
                            }
                        }
                        finally { Marshal.FreeHGlobal(buffer); }
                    }
                }
            }
            catch { cores.Clear(); }
            // 낮은 번호 코어부터 차례로
            cores.Sort(delegate(long a, long b) { return ((ulong)(a & -a)).CompareTo((ulong)(b & -b)); });
            cachedCoreMasks = cores;
            return cores;
        }

        // 물리 코어를 workerCount 묶음으로 돌아가며 나눈 것 가운데 lane 번째 묶음의 비트.
        // 워커마다 다른 묶음을 주면 워커끼리 같은 물리 코어(하이퍼스레딩 짝)를 나눠 쓰지 않는다.
        // (그냥 두면 윈도우가 잠깐씩 몰리는 일을 같은 코어의 짝에 몰아 넣어 워커 하나하나가 1.5배쯤 느려졌다 — 2026-11-29 측정)
        // 0 을 돌려주면 손대지 않는다.
        internal static long LaneAffinityMask(int lane, int workerCount, List<long> cores)
        {
            if (workerCount <= 1 || cores == null || cores.Count < workerCount) return 0;
            int slot = ((lane % workerCount) + workerCount) % workerCount;
            long mask = 0;
            for (int i = 0; i < cores.Count; i++)
                if (i % workerCount == slot) mask |= cores[i];
            return mask;
        }

        private static long LaneAffinityMask(int lane, int workerCount)
        {
            return LaneAffinityMask(lane, workerCount, PhysicalCoreMasks());
        }

        // 번역기 프로그램이 쓸 코어 묶음을 정한다. resetWhenZero 면 mask 가 0 일 때 루미가 쓸 수 있는 모든 코어로 되돌린다.
        private static void ApplyAffinity(Process proc, long mask, bool resetWhenZero = false)
        {
            if (proc == null) return;
            if (mask == 0 && !resetWhenZero) return;
            try
            {
                long allowed;
                using (Process self = Process.GetCurrentProcess()) allowed = self.ProcessorAffinity.ToInt64();
                long use = mask == 0 ? allowed : (mask & allowed);
                if (use == 0) return;
                proc.ProcessorAffinity = new IntPtr(use);
            }
            catch { }
        }

        // 워커 수 상한: 다른 작업을 방해하지 않게 논리 코어의 절반까지, 많아도 6개
        internal static int WorkerCap(int logicalCores)
        {
            return Math.Max(1, Math.Min(MaxWorkerCount, logicalCores / 2));
        }

        // 자동일 때의 워커 수(beam 하나에 붙는 워커 수, 주 워커 포함): 물리 코어 4개 이상이고 메모리 12GB 이상이면 2, 아니면 1.
        // · 실제 화면에서는 묶음 하나가 시간을 대부분 차지하는 일이 많아 3개부터는 거의 같다 → 자동은 2개까지.
        // · 워커 한 개는 번역에 쓴 뒤 메모리를 약 420MB 쓴다(기본·정밀을 모두 쓰면 beam 마다 따로 띄움 → 2개일 때 약 1.7GB).
        // · 물리 코어가 4개보다 적으면 번역하는 동안 다른 작업이 쓸 코어가 모자라므로 예전 방식(1)으로 둔다.
        internal static int AutoWorkerCount(int physicalCores, long totalMemoryMb)
        {
            int byCpu = physicalCores >= 4 ? 2 : 1;
            int byMemory = totalMemoryMb <= 0 ? byCpu : (totalMemoryMb >= 12000 ? 2 : 1);
            return Math.Max(1, Math.Min(byCpu, byMemory));
        }

        private static int cachedAutoWorkers;

        // v5.3.44 초고속 1단계: 빠른 번역기(기본 번역용, beam 1)만 이 개수까지 늘린다. 0 = 늘리지 않음.
        //  정밀 번역기(beam 2)는 그대로 둔다(번역기 하나가 메모리를 수백 MB 쓰므로 필요한 쪽만 늘림).
        private int fastBeamTarget;

        // 번역기 수가 '자동'일 때 초고속 1단계가 쓰는 빠른 번역기 수: 물리 코어 8개 이상이고 메모리 20GB 이상이면 4, 아니면 0(늘리지 않음)
        //  근거(2026-12-02, 8코어 PC, 실제 화면 8곳): 2개 → 4개에서 글 많은 화면의 번역이 1.0~1.15초 → 0.59~0.63초. 6개는 4개와 평균 0.05초 차이.
        //  번역기 하나가 약 420MB 를 쓰므로(2개 더 띄우면 약 0.84GB) 16GB PC 에서는 늘리지 않는다.
        internal static int AutoFastBeamWorkers(int physicalCores, long totalMemoryMb)
        {
            return physicalCores >= 8 && totalMemoryMb >= 20000 ? 4 : 0;
        }

        // 초고속 1단계를 켜고 끌 때 부른다. 번역기 수를 직접 정해 둔 경우(translateWorkers ≠ 0)에는 늘리지 않는다.
        internal void SetFastBeamBoost(bool on)
        {
            int target = 0;
            if (on && workerSetting <= 0)
            {
                int physical = PhysicalCoreMasks().Count;
                if (physical == 0) physical = Math.Max(1, Environment.ProcessorCount / 2);
                target = Math.Min(AutoFastBeamWorkers(physical, TotalMemoryMb()), WorkerCap(Environment.ProcessorCount));
            }
            lock (helperLock) fastBeamTarget = target;
        }

        // 시험용: 빠른 번역기 수를 직접 정한다
        internal void SetFastBeamWorkersForTest(int count)
        {
            lock (helperLock) fastBeamTarget = Math.Max(0, Math.Min(MaxWorkerCount, count));
        }

        // 그 beam 이 쓰는 번역기 수(주 번역기 포함)
        private int WorkersForBeamLocked(int beam, int workerCount)
        {
            return beam != 2 && fastBeamTarget > workerCount ? fastBeamTarget : workerCount;
        }

        internal int FastBeamWorkerCount
        {
            get { lock (helperLock) return WorkersForBeamLocked(1, EffectiveWorkerCount); }
        }

        // 지금 쓰는 워커 수(beam 하나에 붙는 워커 수, 주 워커 포함). 1 이면 예전 방식(주 워커 하나가 다 함)이다.
        internal int EffectiveWorkerCount
        {
            get
            {
                int setting = workerSetting;
                if (setting <= 0)
                {
                    if (cachedAutoWorkers == 0)
                    {
                        int physical = PhysicalCoreMasks().Count;
                        if (physical == 0) physical = Math.Max(1, Environment.ProcessorCount / 2);   // 코어 구성을 못 읽으면 논리 코어의 절반으로 봄
                        cachedAutoWorkers = Math.Min(AutoWorkerCount(physical, TotalMemoryMb()), WorkerCap(Environment.ProcessorCount));
                    }
                    return cachedAutoWorkers;
                }
                return Math.Max(1, Math.Min(setting, WorkerCap(Environment.ProcessorCount)));
            }
        }

        // 설정(translateWorkers)을 받는다. 0 = 자동, 1 = 주 워커만(예전 방식), 2~6 = beam 마다 워커 개수.
        internal void SetWorkerCount(int count)
        {
            int clean = Math.Max(0, Math.Min(MaxWorkerCount, count));
            bool changed;
            lock (helperLock)
            {
                int before = EffectiveWorkerCount;
                workerSetting = clean;
                helpersDisabled = false;
                helperFailures = 0;
                helperRetryAfter = DateTime.MinValue;
                changed = before != EffectiveWorkerCount;
            }
            // 개수가 바뀌었으면 모두 끄고, 다음 번역 때 맞는 개수로 다시 띄운다
            if (!changed) return;
            StopHelpers();
            lock (workerLock)
            {
                // 주 워커가 쓸 코어 묶음도 새 개수에 맞춘다 (1개면 모든 코어로 되돌림)
                if (worker != null && !activeUseArgos)
                    ApplyAffinity(worker, LaneAffinityMask(0, EffectiveWorkerCount), true);
            }
        }

        internal int WorkerSetting { get { return workerSetting; } }
        internal int ParallelCallCount { get { return parallelCalls; } }
        internal int HelperChunkCount { get { return helperChunks; } }
        internal int HelperRescueCount { get { return helperRescues; } }

        // 지금 바로 일을 맡길 수 있는 보조 워커 수 (beam 구분 없이)
        internal int ReadyHelperCount { get { return ReadyHelperCountFor(0); } }

        // beam 전용 보조 워커 가운데 지금 바로 일을 맡길 수 있는 수 (beam 0 = 전부)
        internal int ReadyHelperCountFor(int beam)
        {
            int count = 0;
            lock (helperLock)
            {
                for (int i = 0; i < helpers.Count; i++)
                    if (helpers[i].Ready && !helpers[i].Dead && (beam == 0 || helpers[i].Beam == beam)) count++;
            }
            return count;
        }

        // 자체 점검용: 보조 워커 하나를 강제로 끝내 "죽었을 때 대처"를 시험한다 (beam 0 = 아무거나)
        internal bool KillOneHelperForTest(int beam)
        {
            HelperWorker target = null;
            lock (helperLock)
            {
                for (int i = 0; i < helpers.Count; i++)
                    if (helpers[i].Ready && !helpers[i].Dead && (beam == 0 || helpers[i].Beam == beam)) { target = helpers[i]; break; }
            }
            if (target == null) return false;
            KillHelperProcess(target);
            return true;
        }

        // 이 beam 을 곧 쓴다고 미리 알린다 (예: 정밀 번역이 시작되기 약 1초 전).
        // 그 beam 전용 워커를 뒤에서 띄우고 데워 둔다. 부른 쪽은 기다리지 않는다.
        internal void PrepareBeam(bool highQuality)
        {
            if (Unavailable || EffectiveWorkerCount <= 1) return;
            lock (workerLock)
            {
                if (disposed || worker == null || activeUseArgos) return;
            }
            NoteBeamWanted(highQuality ? 2 : 1);
            EnsureHelpers();
        }

        private void NoteBeamWanted(int beam)
        {
            lock (helperLock) beamWanted[beam == 2 ? 2 : 1] = true;
        }

        private int CountHelpersLocked(int beam)
        {
            int count = 0;
            for (int i = 0; i < helpers.Count; i++)
                if (helpers[i].Beam == beam && !helpers[i].Dead) count++;
            return count;
        }

        // 다음에 띄울 보조 워커를 고른다.
        // · 주 워커와 같은 beam: (워커 수 - 1)개, 뜨자마자 데움
        // · 다른 beam: 쓴 적이 있거나 곧 쓴다고 알려 왔으면 (워커 수)개를 데워 두고,
        //   아니면 대기 워커 1개만 데우지 않고 띄워 둔다(메모리 약 155MB, 처음 쓸 때 기다리지 않게)
        private bool NextHelperToStartLocked(int primaryBeam, int workerCount, out int beam, out bool warm, out int lane)
        {
            int own = primaryBeam == 2 ? 2 : 1;
            int other = own == 2 ? 1 : 2;
            int ownCount = WorkersForBeamLocked(own, workerCount);     // v5.3.44 빠른 번역기는 초고속 1단계에서 더 많이 쓸 수 있다
            int otherCount = WorkersForBeamLocked(other, workerCount);
            if (CountHelpersLocked(own) < ownCount - 1)
            {
                beam = own;
                warm = true;
                lane = FreeLaneLocked(own, 1, ownCount);   // 0번 차선은 주 워커
                return true;
            }
            int otherTarget = beamWanted[other] ? otherCount : 1;
            if (CountHelpersLocked(other) < otherTarget)
            {
                beam = other;
                warm = beamWanted[other];
                lane = FreeLaneLocked(other, 0, otherCount);
                return true;
            }
            beam = 0;
            warm = false;
            lane = 0;
            return false;
        }

        // 그 beam 의 살아 있는 보조 워커가 쓰지 않는 가장 낮은 차선 번호
        private int FreeLaneLocked(int beam, int first, int workerCount)
        {
            for (int lane = first; lane < workerCount; lane++)
            {
                bool used = false;
                for (int i = 0; i < helpers.Count; i++)
                    if (helpers[i].Beam == beam && !helpers[i].Dead && helpers[i].Lane == lane) { used = true; break; }
                if (!used) return lane;
            }
            return first;
        }

        // 보조 워커가 모자라면 뒤에서 띄운다. 부른 쪽은 기다리지 않는다.
        private void EnsureHelpers()
        {
            if (disposed) return;
            Interlocked.Exchange(ref lastLocalUseTicks, DateTime.UtcNow.Ticks);
            int workerCount = EffectiveWorkerCount;
            if (workerCount <= 1) return;
            int primaryBeam;
            lock (workerLock)
            {
                if (worker == null || activeUseArgos) return;
                primaryBeam = activeBeamSize;
            }

            List<HelperWorker> toWarm = null;
            bool start = false;
            lock (helperLock)
            {
                if (disposed) return;
                // 곧 쓸 beam 의 대기 워커(아직 안 데운 것)는 지금 데운다
                for (int i = 0; i < helpers.Count; i++)
                {
                    HelperWorker helper = helpers[i];
                    if (!helper.Ready || helper.Dead || helper.WarmSent || !beamWanted[helper.Beam]) continue;
                    if (helper.Claimed != 0 || Thread.VolatileRead(ref helper.Outstanding) > 0) continue;
                    if (toWarm == null) toWarm = new List<HelperWorker>();
                    toWarm.Add(helper);
                }
                if (!helperStarting && !helpersDisabled && DateTime.UtcNow >= helperRetryAfter)
                {
                    PruneDeadHelpersLocked();
                    int beam;
                    bool warm;
                    int lane;
                    if (!helpersDisabled && DateTime.UtcNow >= helperRetryAfter &&
                        NextHelperToStartLocked(primaryBeam, workerCount, out beam, out warm, out lane))
                    {
                        helperStarting = true;
                        start = true;
                        if (helperIdleTimer == null) helperIdleTimer = new Timer(OnHelperIdleTick, null, 30000, 30000);
                    }
                }
            }
            if (toWarm != null)
                for (int i = 0; i < toWarm.Count; i++) SendHelperWarmup(toWarm[i]);
            if (!start) return;
            try
            {
                Task.Factory.StartNew(StartHelpersInBackground, TaskCreationOptions.LongRunning);
            }
            catch (Exception error)
            {
                Debug.WriteLine("[OfflineEngine helper] " + error.Message);
                lock (helperLock) helperStarting = false;
            }
        }

        private void StartHelpersInBackground()
        {
            try
            {
                // 주 워커가 준비를 마친 뒤에 시작한다 (앱을 켠 직후 첫 번역을 늦추지 않으려고)
                TaskCompletionSource<bool> primaryReady;
                lock (workerLock)
                {
                    if (disposed || worker == null || activeUseArgos) return;
                    primaryReady = readySignal;
                }
                if (primaryReady == null) return;
                try { if (!primaryReady.Task.Wait(30000) || !primaryReady.Task.Result) return; }
                catch (AggregateException) { return; }

                while (true)
                {
                    int primaryBeam;
                    lock (workerLock)
                    {
                        if (disposed || worker == null || activeUseArgos) return;
                        primaryBeam = activeBeamSize;
                    }
                    int workerCount = EffectiveWorkerCount;
                    int beam;
                    bool warm;
                    int lane;
                    int beamWorkers;
                    lock (helperLock)
                    {
                        if (disposed || helpersDisabled || DateTime.UtcNow < helperRetryAfter) return;
                        PruneDeadHelpersLocked();
                        if (helpersDisabled || DateTime.UtcNow < helperRetryAfter) return;
                        if (workerCount <= 1 || !NextHelperToStartLocked(primaryBeam, workerCount, out beam, out warm, out lane)) return;
                        beamWorkers = WorkersForBeamLocked(beam, workerCount);
                    }

                    // 주 워커가 번역 중이면(앱을 켜자마자 들어온 첫 번역 등) 그 번역이 끝날 때까지 비켜 준다.
                    // 새 번역기가 뜨는 동안에는 디스크·메모리를 많이 써서, 그때 돌던 번역이 0.02~0.1초 느려졌다(2026-11-29 측정).
                    // 주 워커가 15초 넘게 쉬지 않고 바쁘면 그냥 띄운다.
                    WaitForPrimaryIdle(15000, 40);
                    if (disposed) return;

                    HelperWorker created = StartHelper(beam, warm, lane, beamWorkers);
                    bool keep;
                    lock (helperLock)
                    {
                        keep = !disposed;
                        if (keep) helpers.Add(created);
                        else created.Retired = true;
                    }
                    if (!keep)
                    {
                        KillHelperProcess(created);
                        return;
                    }
                }
            }
            catch (Exception error)
            {
                // 보조 워커를 못 띄워도 번역은 주 워커로 계속된다
                Debug.WriteLine("[OfflineEngine helper] " + error.Message);
                lock (helperLock) NoteHelperFailureLocked();
            }
            finally
            {
                lock (helperLock) helperStarting = false;
            }
        }

        // 주 워커가 quietMs 동안 쉴 때까지 기다린다. 계속 바쁘면 maxWaitMs 까지만 기다리고 돌아온다.
        private void WaitForPrimaryIdle(int maxWaitMs, int quietMs)
        {
            var total = Stopwatch.StartNew();
            var quiet = Stopwatch.StartNew();
            while (!disposed && total.ElapsedMilliseconds < maxWaitMs)
            {
                bool busy;
                lock (workerLock) busy = pendingRequests.Count > 0;
                if (busy) quiet.Restart();
                else if (quiet.ElapsedMilliseconds >= quietMs) return;
                Thread.Sleep(10);
            }
        }

        private HelperWorker StartHelper(int beamSize, bool warmAtStart, int lane, int workerCount)
        {
            var helper = new HelperWorker();
            helper.Beam = beamSize == 2 ? 2 : 1;
            helper.WarmAtStart = warmAtStart;
            helper.Lane = lane;
            Process proc = Process.Start(CreateBergamotStartInfo(helper.Beam));
            job.Add(proc);
            ApplyAffinity(proc, LaneAffinityMask(lane, workerCount));
            proc.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
            {
                if (!string.IsNullOrEmpty(e.Data)) Debug.WriteLine("[OfflineHelper stderr] " + e.Data);
            };
            proc.BeginErrorReadLine();
            helper.Proc = proc;
            Task.Factory.StartNew(delegate { HelperReadLoop(helper); }, TaskCreationOptions.LongRunning);
            return helper;
        }

        private void HelperReadLoop(HelperWorker helper)
        {
            Process proc = helper.Proc;
            try
            {
                while (true)
                {
                    string line = proc.StandardOutput.ReadLine();
                    if (line == null) break;
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    HandleHelperLine(helper, line);
                }
            }
            catch (Exception error)
            {
                Debug.WriteLine("[Bergamot helper stdout loop] " + error.Message);
            }
            finally
            {
                helper.Ready = false;
                helper.Dead = true;
                lock (helper.Gate)
                {
                    foreach (var pair in helper.Pending)
                        pair.Value.TrySetException(new IOException("The helper translation process exited."));
                    helper.Pending.Clear();
                }
                try { proc.Dispose(); }
                catch { }
            }
        }

        private void HandleHelperLine(HelperWorker helper, string line)
        {
            object parsed;
            try { parsed = helper.ReadJson.DeserializeObject(line); }
            catch { return; }

            var dict = parsed as Dictionary<string, object>;
            if (dict == null) return;

            object readyObj;
            if (dict.TryGetValue("ready", out readyObj) && readyObj is bool && (bool)readyObj)
            {
                // 번역기가 떴다. 곧 쓸 워커는 짧은 문장 하나로 데운다(처음 번역이 느린 것을 미리 치름) → 데우기 답이 와야 일에 쓴다.
                // 대기 워커는 데우지 않고 바로 일을 맡길 수 있게 둔다.
                if (helper.WarmAtStart) SendHelperWarmup(helper);
                else helper.Ready = true;
                return;
            }

            object idObj;
            if (!dict.TryGetValue("id", out idObj)) return;
            int id;
            try { id = Convert.ToInt32(idObj); }
            catch { return; }
            if (id <= 0) return;
            Interlocked.Decrement(ref helper.Outstanding);

            object errObj;
            bool hasError = dict.TryGetValue("error", out errObj) && errObj != null;
            object listObj;
            object[] rawArray = dict.TryGetValue("translations", out listObj) ? listObj as object[] : null;

            if (id == helper.WarmupId)
            {
                if (!hasError && rawArray != null && rawArray.Length == 1) helper.Ready = true;
                else KillHelperProcess(helper);
                return;
            }

            TaskCompletionSource<string[]> tcs = null;
            lock (helper.Gate)
            {
                if (helper.Pending.TryGetValue(id, out tcs))
                    helper.Pending.Remove(id);
            }
            if (tcs == null) return;   // 취소되어 기다리는 쪽이 없는 답

            if (hasError)
            {
                tcs.TrySetException(new IOException(errObj.ToString()));
                return;
            }
            if (rawArray == null)
            {
                tcs.TrySetException(new IOException("Invalid translations array."));
                return;
            }

            var result = new string[rawArray.Length];
            for (int i = 0; i < rawArray.Length; i++)
                result[i] = rawArray[i] == null ? "" : rawArray[i].ToString();
            tcs.TrySetResult(result);
        }

        private void SendHelperWarmup(HelperWorker helper)
        {
            try
            {
                lock (helper.Gate)
                {
                    if (helper.Dead || helper.Proc == null || helper.WarmSent) return;
                    helper.WarmSent = true;
                    int id = ++helper.NextId;
                    helper.WarmupId = id;
                    var payload = new Dictionary<string, object>
                    {
                        { "id", id },
                        { "beam_size", helper.Beam },
                        { "texts", new[] { "Hello." } }
                    };
                    byte[] request = Encoding.UTF8.GetBytes(helper.SendJson.Serialize(payload) + "\n");
                    helper.Proc.StandardInput.BaseStream.Write(request, 0, request.Length);
                    helper.Proc.StandardInput.BaseStream.Flush();
                    Interlocked.Increment(ref helper.Outstanding);
                    helper.LastSendTick = Environment.TickCount;
                }
            }
            catch (Exception error)
            {
                Debug.WriteLine("[OfflineEngine helper warmup] " + error.Message);
                KillHelperProcess(helper);
            }
        }

        // 이 beam 전용이고, 준비가 끝나 쉬고 있는 보조 워커를 최대 max 개까지 이번 호출 몫으로 잡는다
        private List<HelperWorker> ClaimHelpers(int beam, int max)
        {
            if (max <= 0) return null;
            List<HelperWorker> claimed = null;
            List<HelperWorker> stuck = null;
            lock (helperLock)
            {
                for (int i = 0; i < helpers.Count; i++)
                {
                    HelperWorker helper = helpers[i];
                    if (helper.Beam != beam || helper.Dead || !helper.Ready) continue;
                    if (Thread.VolatileRead(ref helper.Outstanding) > 0)
                    {
                        // 데우는 중이거나, 취소된 예전 요청을 아직 번역 중 → 이번에는 건너뛴다. 너무 오래 답이 없으면 버린다.
                        if (unchecked(Environment.TickCount - helper.LastSendTick) > HelperTimeoutMs + 6000)
                        {
                            if (stuck == null) stuck = new List<HelperWorker>();
                            stuck.Add(helper);
                        }
                        continue;
                    }
                    if (Interlocked.CompareExchange(ref helper.Claimed, 1, 0) != 0) continue;
                    if (claimed == null) claimed = new List<HelperWorker>();
                    claimed.Add(helper);
                    if (claimed.Count >= max) break;
                }
            }
            if (stuck != null)
                for (int i = 0; i < stuck.Count; i++) RetireHelper(stuck[i], true);
            return claimed;
        }

        // 보조 워커를 버린다. countFailure 가 true 면 실패로 세고 한동안 새로 띄우지 않는다.
        private void RetireHelper(HelperWorker helper, bool countFailure)
        {
            lock (helperLock)
            {
                if (helper.Retired) return;
                helper.Retired = true;
                helpers.Remove(helper);
                if (countFailure) NoteHelperFailureLocked();
            }
            KillHelperProcess(helper);
        }

        // 실패할수록 오래 쉰다: 60초, 120초 … 최대 10분. 연달아 5번이면 보조 워커를 끈다.
        private void NoteHelperFailureLocked()
        {
            helperFailures++;
            helperRetryAfter = DateTime.UtcNow.AddSeconds(Math.Min(600, 60 * helperFailures));
            if (helperFailures >= 5) helpersDisabled = true;
        }

        // 혼자 죽었거나 30초가 지나도 준비가 안 된 보조 워커를 목록에서 뺀다 (실패로 셈)
        private void PruneDeadHelpersLocked()
        {
            for (int i = helpers.Count - 1; i >= 0; i--)
            {
                HelperWorker helper = helpers[i];
                bool neverReady = !helper.Ready && !helper.Dead && unchecked(Environment.TickCount - helper.StartTick) > 30000;
                if (!helper.Dead && !neverReady) continue;
                helper.Retired = true;
                helpers.RemoveAt(i);
                NoteHelperFailureLocked();
                if (neverReady) KillHelperProcess(helper);
            }
        }

        private void StopHelpers()
        {
            List<HelperWorker> stopped;
            lock (helperLock)
            {
                stopped = new List<HelperWorker>(helpers);
                helpers.Clear();
                for (int i = 0; i < stopped.Count; i++) stopped[i].Retired = true;
            }
            for (int i = 0; i < stopped.Count; i++) KillHelperProcess(stopped[i]);
        }

        private static void KillHelperProcess(HelperWorker helper)
        {
            helper.Ready = false;
            helper.Dead = true;
            Process proc = helper.Proc;
            if (proc == null) return;
            try { if (!proc.HasExited) proc.Kill(); }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
        }

        // 30초마다: 번역이 한동안 없었으면 보조 워커를 꺼서 메모리를 돌려준다 (다음 번역 때 뒤에서 다시 띄움)
        private void OnHelperIdleTick(object state)
        {
            if (disposed) return;
            long idleTicks = DateTime.UtcNow.Ticks - Interlocked.Read(ref lastLocalUseTicks);
            if (idleTicks < TimeSpan.FromSeconds(HelperIdleSeconds).Ticks) return;
            List<HelperWorker> stopped;
            lock (helperLock)
            {
                if (helpers.Count == 0 || helperStarting) return;
                for (int i = 0; i < helpers.Count; i++)
                    if (helpers[i].Claimed != 0) return;
                stopped = new List<HelperWorker>(helpers);
                helpers.Clear();
                for (int i = 0; i < stopped.Count; i++) stopped[i].Retired = true;
            }
            for (int i = 0; i < stopped.Count; i++) KillHelperProcess(stopped[i]);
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
            catch (Exception error)
            {
                Debug.WriteLine("[Bergamot stdout loop] " + error.Message);
            }
            finally
            {
                ready.TrySetResult(false);
                lock (workerLock)
                {
                    foreach (var pair in pendingRequests)
                        pair.Value.TrySetException(new IOException("The offline translation process exited."));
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
            if (dict.TryGetValue("ready", out readyObj) && readyObj is bool && (bool)readyObj)
            {
                if (ready.TrySetResult(true))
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

            TaskCompletionSource<string[]> tcs = null;
            lock (workerLock)
            {
                if (pendingRequests.TryGetValue(id, out tcs))
                    pendingRequests.Remove(id);
            }
            if (tcs == null) return;

            object errObj;
            if (dict.TryGetValue("error", out errObj) && errObj != null)
            {
                tcs.TrySetException(new IOException(errObj.ToString()));
                return;
            }

            object listObj;
            if (!dict.TryGetValue("translations", out listObj))
            {
                tcs.TrySetException(new IOException("Missing translations field."));
                return;
            }

            var rawArray = listObj as object[];
            if (rawArray == null)
            {
                tcs.TrySetException(new IOException("Invalid translations array."));
                return;
            }

            var result = new string[rawArray.Length];
            for (int i = 0; i < rawArray.Length; i++)
                result[i] = rawArray[i] == null ? "" : rawArray[i].ToString();
            tcs.TrySetResult(result);
        }

        private void RecordFailureLocked(Exception error)
        {
            Debug.WriteLine("[OfflineEngine] " + error.Message);
            // Argos 가 실패했으면 60초 동안 Argos 를 쉬고 내장 Bergamot 으로 번역한다
            // (예전에는 매 화면마다 Python 을 다시 띄우며 같은 실패를 되풀이했다)
            if (activeUseArgos) argosRetryAfter = DateTime.UtcNow.AddSeconds(60);
            StopWorkerLocked();
            retryAfter = DateTime.UtcNow.AddSeconds(15);
        }

        private void Remember(string key, string translation)
        {
            string value = translation == null ? "" : translation.Trim();
            lock (cacheLock)
            {
                cacheVersion++; // 새 번역이 들어오면 '없음'으로 기억해 둔 것을 다시 찾아볼 수 있게
                LinkedListNode<CacheEntry> existing;
                if (cache.TryGetValue(key, out existing))
                {
                    existing.Value.Value = value;
                    if (existing != lru.First)
                    {
                        lru.Remove(existing);
                        lru.AddFirst(existing);
                    }
                    return;
                }
                if (cache.Count >= CacheLimit && lru.Last != null)
                {
                    cache.Remove(lru.Last.Value.Key);
                    lru.RemoveLast();
                }
                var node = new LinkedListNode<CacheEntry>(new CacheEntry(key, value));
                lru.AddFirst(node);
                cache[key] = node;
                dirtyCacheWrites++;
            }
        }

        // 외부 AI 가 옮긴 글의 이름표(BackendConfig.CacheNamespace)
        private static readonly Regex FromAi = new Regex("^(?:(?:ollama|gemini|claude):|deepl)[^\u001f]*\u001f", RegexOptions.Compiled);
        private void LoadDiskCache()
        {
            if (!File.Exists(cachePath)) return;
            try
            {
                var entries = new List<CacheEntry>();
                foreach (string line in File.ReadLines(cachePath, Encoding.UTF8))
                {
                    int tab = line.IndexOf('\t');
                    if (tab <= 0) continue;
                    string key = UnescapeTsv(line.Substring(0, tab));
                    string val = UnescapeTsv(line.Substring(tab + 1));
                    // v6.0.4 예전 판이 저장한 번역의 늘 같은 꼴 잘못("좋"(Good), "분류: 영화")도 읽을 때 바로잡는다
                    if (key.Length > 0 && !string.IsNullOrWhiteSpace(val) && TranslationPipeline.Reread(key.Substring(key.LastIndexOf('\u001f') + 1), ref val, FromAi.IsMatch(key))) entries.Add(new CacheEntry(key, val)); // 빈 번역은 버림
                }
                lock (cacheLock)
                {
                    for (int i = Math.Min(entries.Count, CacheLimit) - 1; i >= 0; i--)
                    {
                        CacheEntry item = entries[i];
                        if (cache.ContainsKey(item.Key)) continue;
                        var node = new LinkedListNode<CacheEntry>(item);
                        lru.AddFirst(node);
                        cache[item.Key] = node;
                    }
                }
            }
            catch { }
        }

        private void MaybeSaveDiskCache(bool force)
        {
            List<string> lines;
            lock (cacheLock)
            {
                if (!force && dirtyCacheWrites < SaveThreshold) return;
                if (dirtyCacheWrites == 0 && !force) return;
                lines = new List<string>(lru.Count);
                for (LinkedListNode<CacheEntry> node = lru.First; node != null; node = node.Next)
                    lines.Add(EscapeTsv(node.Value.Key) + "\t" + EscapeTsv(node.Value.Value));
                dirtyCacheWrites = 0;
            }
            try
            {
                string dir = Path.GetDirectoryName(cachePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                string temp = cachePath + ".tmp";
                File.WriteAllLines(temp, lines, new UTF8Encoding(false));
                if (File.Exists(cachePath)) File.Replace(temp, cachePath, null);
                else File.Move(temp, cachePath);
            }
            catch { }
        }

        private static string EscapeTsv(string s)
        {
            return s.Replace("\\", "\\\\").Replace("\t", "\\t").Replace("\r", "\\r").Replace("\n", "\\n");
        }

        private static string UnescapeTsv(string s)
        {
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] == '\\' && i + 1 < s.Length)
                {
                    char next = s[++i];
                    if (next == 't') sb.Append('\t');
                    else if (next == 'n') sb.Append('\n');
                    else if (next == 'r') sb.Append('\r');
                    else sb.Append(next);
                }
                else sb.Append(s[i]);
            }
            return sb.ToString();
        }

        private void StopWorkerLocked()
        {
            if (readySignal != null) readySignal.TrySetResult(false);
            foreach (var pair in pendingRequests)
                pair.Value.TrySetException(new IOException("Worker stopped."));
            pendingRequests.Clear();

            if (worker == null) return;
            using (Process process = worker)
            {
                worker = null;
                try { if (!process.HasExited) process.Kill(); }
                catch (InvalidOperationException) { }
                catch (Win32Exception) { }
            }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            MaybeSaveDiskCache(true);
            lock (workerLock) StopWorkerLocked();
            // 보조 워커와 쉬는 시간 확인 시계도 함께 정리한다
            StopHelpers();
            Timer idleTimer;
            lock (helperLock)
            {
                idleTimer = helperIdleTimer;
                helperIdleTimer = null;
            }
            if (idleTimer != null) idleTimer.Dispose();
            job.Dispose();
        }
    }
}
