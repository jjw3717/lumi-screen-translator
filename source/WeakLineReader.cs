using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Tesseract;

namespace Lumi
{
    // v5.3.39 글자 읽기 도우미 스레드마다 서로 다른 물리 코어 묶음을 쓰게 한다.
    //  그냥 두면 윈도우가 잠깐(수십 ms) 도는 스레드들을 깨어 있는 코어의 짝(하이퍼스레딩)에 몰아 넣어
    //  스레드 하나하나가 1.4~1.5배 느려진다(2026-11-29 실제 화면 측정: 같은 줄을 읽는 시간 합이 158ms → 227ms).
    //  부른 스레드(주 엔진)가 지금 도는 코어는 빼고, 나머지 코어를 도우미 수만큼 돌아가며 나눠 준다.
    internal static class OcrCorePin
    {
        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentThread();
        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern UIntPtr SetThreadAffinityMask(IntPtr thread, UIntPtr mask);
        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern uint GetCurrentProcessorNumber();

        internal static bool Enabled = true; // 시험용 스위치

        // 도우미 스레드 k 가 쓸 코어 비트(없으면 null → 손대지 않음). 부른 스레드에서 부른다.
        internal static long[] PickMasks(int helpers)
        {
            try
            {
                if (!Enabled || helpers <= 0) return null;
                List<long> cores = OfflineEngine.PhysicalCoreMasks();
                if (cores == null || cores.Count < helpers + 1) return null;
                long allowed;
                using (Process self = Process.GetCurrentProcess()) allowed = self.ProcessorAffinity.ToInt64();
                uint cur = GetCurrentProcessorNumber();
                long curBit = cur < 64 ? 1L << (int)cur : 0;
                return PickMasks(helpers, cores, curBit, allowed);
            }
            catch { return null; }
        }

        // 순수 계산 부분(자체 점검용): 주 스레드 코어(curBit 가 든 코어)를 빼고 남은 코어를 도우미 수만큼 돌아가며 나눈다
        internal static long[] PickMasks(int helpers, List<long> cores, long curBit, long allowed)
        {
            if (helpers <= 0 || cores == null) return null;
            var free = new List<long>();
            foreach (long core in cores)
                if ((core & curBit) == 0 && (core & allowed) == core) free.Add(core);
            if (free.Count < helpers) return null;
            var masks = new long[helpers];
            for (int i = 0; i < free.Count; i++) masks[i % helpers] |= free[i];
            return masks;
        }

        // 지금 스레드를 mask 코어들에 묶는다(도우미 스레드가 시작할 때 부름. 그 스레드는 일을 마치면 없어진다)
        internal static void PinCurrentThread(long mask)
        {
            if (mask == 0) return;
            try
            {
                Thread.BeginThreadAffinity();
                SetThreadAffinityMask(GetCurrentThread(), new UIntPtr(unchecked((ulong)mask)));
            }
            catch { }
        }
    }

    // v5.3.37 자신 없는 줄·작은 줄만 다시 읽기
    //  화면 전체를 다시 읽지 않는다. 처음 읽은 줄 가운데 확신도가 낮거나 글자가 아주 작은 줄만 그 자리를 잘라
    //  ③ 흐린(회색) 글자는 밝기 차이를 넓혀 진하게, ② 작은 글자는 3배(나머지 2배) 키워 Tesseract '한 줄 읽기'로 다시 읽고,
    //  ① 그래도 자신 없으면 PP-OCR(설치돼 있고 준비됐을 때만)로 한 번 더 읽는다.
    //  더 그럴듯한 결과만 그 줄의 글자로 바꿔 끼우고, 줄 자리(Area)는 그대로 둔다 → 문단 묶기·문장 번역 흐름은 그대로.
    // v5.3.39 ②③ 을 Tesseract 엔진 여러 개로 나눠 읽기(helpers)
    //  줄 그림 만들기(자르기·진하게·키우기)는 부른 쪽 스레드 하나가 차례로 하고(GDI+ 그림은 여러 스레드가 함께 만지면 깨짐),
    //  만든 줄 그림을 엔진마다 한 스레드씩 나눠 읽는다. 줄마다 그림·설정·모델이 예전과 똑같으므로 읽은 글자·확신도도 똑같다.
    //  바꿔 끼우기 판단(Better)은 다 읽은 뒤 부른 쪽 스레드가 예전과 같은 차례로 한다.
    internal static class WeakLineReader
    {
        internal static bool Enabled = true;
        internal static float WeakConfidence = 82f;   // 이보다 낮으면 다시 읽음
        internal static int SmallLineHeight = 16;      // 줄 상자 높이(원래 화면 px)가 이 이하면 작은 글자
        internal static int MaxLines = 40;             // 한 화면에 다시 읽을 최대 줄 수
        internal static int BudgetMs = 220;            // ②③ 다시 읽기에 쓸 최대 시간(한 화면)
        internal static int PaddleBudgetMs = 120;      // ① PP-OCR 에 더 쓸 최대 시간(②③ 이 끝난 뒤 남은 줄만)
        internal static float AcceptGain = 4f;         // 확신도가 이만큼 이상 올라야 바꿈
        internal static bool UsePaddle = false;        // ① PP-OCR 로 한 번 더 (설정: 기본 끔)
        internal static float PaddleTrigger = 70f;     // Tesseract 로 다시 읽은 뒤에도 이보다 낮으면 PP-OCR

        // 시험용 집계
        internal static int LastTried, LastReplaced, LastPaddleTried, LastPaddleReplaced;
        internal static long LastMs;
        internal static int LastEngines;               // v5.3.39 방금 ②③ 에 쓴 Tesseract 엔진 수(1 = 예전처럼 차례로)
        internal static long TotalTried, TotalReplaced; // v5.3.39 프로그램을 켠 뒤 다시 읽은 줄·바꿔 끼운 줄 누계(시험용)
        // v5.3.39 나눠 읽을 때의 시간 예산:
        //  false(기본) = 예전과 같은 줄만 다시 읽는다. 줄마다 든 시간(그림 만들기 + 읽기)을 줄 차례대로 더해, 예전처럼 한 엔진으로
        //                차례로 읽었다면 220ms 안에 시작했을 줄까지만 받아들인다 → 다시 읽는 줄은 예전과 같고 걸리는 시간만 준다.
        //  true        = 실제로 흐른 시간이 220ms 가 될 때까지 더 많은 줄을 다시 읽는다(화면에 따라 결과가 예전과 달라짐. 기본 끔)
        internal static bool FillBudget = false;
        // 여러 엔진이 함께 읽으면 줄 하나에 드는 시간이 혼자 읽을 때보다 조금 길게 재진다 → 그만큼 나눠 예전 시간으로 맞춘다 (실측값, 엔진 수별)
        //  2026-11-29 실측(Ryzen 7 255): 쉬지 않고 되풀이해 읽을 때(FHD 화면 35장, 5회 가운데값)는 엔진 2개 1.00, 3개 1.01, 4개 1.03, 6개 1.05, 8개 1.08.
        //  실제 화면(엣지 4곳 x 2회, 엔진 4개, 화면 사이 8초 쉼)에서는 평균 1.09(1.02~1.22) → 실제 쓰임에 가까운 이 값을 쓴다.
        //  엔진 4개가 아닌 칸은 두 측정 사이를 어림한 값(추정).
        internal static double[] WorkScaleByEngines = { 1.0, 1.0, 1.03, 1.06, 1.09, 1.10, 1.12, 1.135, 1.15 };
        internal static long LastWorkMs;                // 방금 ②③(+①)에 든 '예전 방식으로 쳤을 때의 시간'. 한 화면 예산 누계에 씀
        internal static double LastRawWorkMs;           // 시험용: 맞추기 전 줄별 시간 합

        private static readonly Regex Digits = new Regex(@"\d+", RegexOptions.Compiled);

        // spentMs: 이 화면에서 이미 다시 읽기에 쓴 시간(여러 조각으로 나눠 읽어도 한 화면 상한을 넘지 않게)
        // helpers: tess 와 같은 모델·같은 설정으로 만든 도우미 엔진들(없으면 예전처럼 tess 하나로 차례로 읽음)
        internal static List<DetectedLine> Refine(Bitmap image, List<DetectedLine> lines, TesseractEngine tess,
            PaddleOcrWorker paddle, CancellationToken cancel, long spentMs = 0, TesseractEngine[] helpers = null)
        {
            LastTried = LastReplaced = LastPaddleTried = LastPaddleReplaced = 0;
            LastMs = 0; LastWorkMs = 0; LastRawWorkMs = 0;
            LastEngines = 1;
            if (!Enabled || image == null || lines == null || lines.Count == 0 || tess == null) return lines;
            long budget = BudgetMs - spentMs;
            if (budget <= 10) return lines;
            var sw = Stopwatch.StartNew();
            var imageRect = new Rectangle(Point.Empty, image.Size);

            // 다시 읽을 줄 고르기: 확신도 낮은 줄 먼저
            var picks = new List<int>();
            for (int i = 0; i < lines.Count; i++)
            {
                DetectedLine l = lines[i];
                if (l.FromUiAutomation || l.LineCount > 1 || l.Area.Width < 10 || l.Area.Height < 7) continue;
                if (Letters(l.Text) < 2) continue; // "=", "_", "%" 같은 아이콘 조각은 다시 읽지 않음
                if (l.Confidence < WeakConfidence || l.Area.Height <= SmallLineHeight) picks.Add(i);
            }
            if (picks.Count == 0) return lines;
            picks.Sort((a, b) => lines[a].Confidence.CompareTo(lines[b].Confidence));
            if (picks.Count > MaxLines) picks.RemoveRange(MaxLines, picks.Count - MaxLines);

            bool paddleReady = UsePaddle && paddle != null && paddle.IsReady;
            var output = new List<DetectedLine>(lines);
            var stillWeak = new List<int>();
            double parallelWorkMs = -1; // 나눠 읽었으면 예전 방식으로 친 시간(ms)
            // 1단계: ③ 진하게 + ② 키워서 Tesseract 한 줄 읽기 (모든 고른 줄)
            if (helpers != null && helpers.Length > 0 && picks.Count >= 2)
                parallelWorkMs = ReadPicksParallel(image, imageRect, lines, picks, tess, helpers, cancel, sw, budget, output, stillWeak);
            else
            foreach (int idx in picks)
            {
                if (cancel.IsCancellationRequested || sw.ElapsedMilliseconds > budget) break;
                DetectedLine old = lines[idx];
                Rectangle crop = Rectangle.Intersect(imageRect, Rectangle.Inflate(old.Area, 3, 2));
                if (crop.Width < 8 || crop.Height < 6) continue;
                double factor = old.Area.Height <= SmallLineHeight ? 3.0 : 2.0;
                if (crop.Width * factor > 2000) factor = Math.Max(1.5, 2000.0 / crop.Width);
                LastTried++;

                using (Bitmap prepared = PrepareLine(image, crop, factor))
                {
                    if (prepared == null) continue;
                    string t; float c;
                    if (ReadSingleLine(tess, prepared, out t, out c) && Better(old.Text, old.Confidence, t, c))
                    {
                        output[idx] = new DetectedLine(t, old.Area, c, old.LineCount, old.FromUiAutomation, old.IsStandaloneControl);
                        LastReplaced++;
                    }
                }
                if (output[idx].Confidence < PaddleTrigger) stillWeak.Add(idx);
            }

            long stage1WallMs = sw.ElapsedMilliseconds;
            // 2단계: ① 그래도 자신 없는 줄만 PP-OCR 로 한 번 더 (준비돼 있을 때만, 남는 시간 안에서)
            if (paddleReady && stillWeak.Count > 0)
            {
                long paddleStart = sw.ElapsedMilliseconds;
                foreach (int idx in stillWeak)
                {
                    if (cancel.IsCancellationRequested || sw.ElapsedMilliseconds - paddleStart > PaddleBudgetMs) break;
                    DetectedLine cur = output[idx];
                    Rectangle crop = Rectangle.Intersect(imageRect, Rectangle.Inflate(cur.Area, 3, 2));
                    if (crop.Width < 8 || crop.Height < 6) continue;
                    double factor = cur.Area.Height <= SmallLineHeight ? 3.0 : 2.0;
                    if (crop.Width * factor > 3200) factor = Math.Max(1.0, 3200.0 / crop.Width);
                    LastPaddleTried++;
                    using (Bitmap prepared = PrepareLine(image, crop, factor))
                    {
                        if (prepared == null) continue;
                        string pt; float pc;
                        if (ReadWithPaddle(paddle, prepared, cancel, out pt, out pc) && Better(cur.Text, cur.Confidence, pt, pc))
                        {
                            if (ReferenceEquals(cur, lines[idx])) LastReplaced++;
                            output[idx] = new DetectedLine(pt, cur.Area, pc, cur.LineCount, cur.FromUiAutomation, cur.IsStandaloneControl);
                            LastPaddleReplaced++;
                        }
                    }
                }
            }
            LastMs = sw.ElapsedMilliseconds;
            // 예산 누계용 시간: 차례로 읽었으면 실제 시간 그대로, 나눠 읽었으면 '예전 방식으로 친 시간' + ① 에 든 시간
            LastWorkMs = parallelWorkMs < 0 || FillBudget ? LastMs : (long)Math.Round(parallelWorkMs) + (LastMs - stage1WallMs);
            TotalTried += LastTried; TotalReplaced += LastReplaced;
            return output;
        }

        // v5.3.39 엔진 여러 개로 나눠 읽을 때 줄 하나의 일감
        private sealed class LineJob
        {
            internal int Index;       // lines 안의 줄 번호
            internal Pix Picture;     // 읽을 줄 그림(읽은 엔진 스레드가 치움). 그림을 못 만든 줄은 처음부터 null
            internal bool NoPicture;  // 글자가 거의 없어 그림을 만들지 않은 줄(예전에도 읽지 않고 넘어감)
            internal bool Started;    // 엔진이 읽기 시작했는가(시간이 다 돼 건너뛴 줄은 false)
            internal bool Read;       // 글자를 얻었는가
            internal string Raw;      // 읽은 글자(다듬기 전)
            internal float Confidence;
            internal long PrepTicks;  // 줄 그림 만드는 데 든 시간
            internal long ReadTicks;  // 읽는 데 든 시간
        }

        // 고른 줄을 엔진 여러 개로 나눠 읽는다. 결과는 예전(차례로 읽기)과 같은 차례로 판단해 output·stillWeak 에 담는다.
        // 돌려주는 값: 예전처럼 한 엔진으로 차례로 읽었다고 쳤을 때 든 시간(ms)
        private static double ReadPicksParallel(Bitmap image, Rectangle imageRect, List<DetectedLine> lines, List<int> picks,
            TesseractEngine tess, TesseractEngine[] helpers, CancellationToken cancel, Stopwatch sw, long budget,
            List<DetectedLine> output, List<int> stillWeak)
        {
            int engines = 1 + helpers.Length;
            LastEngines = engines;
            double scale = WorkScaleByEngines[Math.Min(engines, WorkScaleByEngines.Length - 1)];
            if (scale < 1.0) scale = 1.0;
            double startMs = sw.Elapsed.TotalMilliseconds;         // 줄 고르기에 든 시간(예전에도 예산에 들어감)
            double ticksPerMs = Stopwatch.Frequency / 1000.0;
            long doneTicks = 0;                                    // 다 읽은 줄들에 든 시간 합(그림 만들기 + 읽기)
            // 새 줄을 시작해도 되는가. 기본: 지금까지 끝난 줄들의 시간 합(예전 방식으로 침)이 예산 안일 때만.
            Func<bool> outOfBudget = delegate
            {
                if (cancel.IsCancellationRequested || sw.ElapsedMilliseconds > budget) return true;
                return !FillBudget && startMs + Interlocked.Read(ref doneTicks) / ticksPerMs / scale > budget;
            };
            var made = new List<LineJob>(picks.Count);
            using (var queue = new System.Collections.Concurrent.BlockingCollection<LineJob>())
            {
                Action<TesseractEngine> consume = delegate(TesseractEngine eng)
                {
                    foreach (LineJob job in queue.GetConsumingEnumerable())
                    {
                        try
                        {
                            // 예전과 같은 규칙: 시간이 다 됐으면 새 줄은 시작하지 않는다
                            if (outOfBudget()) continue;
                            job.Started = true;
                            long t0 = sw.ElapsedTicks;
                            job.Read = ReadRawLine(eng, job.Picture, out job.Raw, out job.Confidence);
                            job.ReadTicks = sw.ElapsedTicks - t0;
                            Interlocked.Add(ref doneTicks, job.PrepTicks + job.ReadTicks);
                        }
                        catch { job.Read = false; }
                        finally { job.Picture.Dispose(); job.Picture = null; }
                    }
                };
                var tasks = new Task[helpers.Length];
                long[] pins = OcrCorePin.PickMasks(helpers.Length);
                for (int k = 0; k < helpers.Length; k++)
                {
                    TesseractEngine eng = helpers[k];
                    long pin = pins != null ? pins[k] : 0;
                    tasks[k] = Task.Factory.StartNew(delegate { OcrCorePin.PinCurrentThread(pin); consume(eng); }, TaskCreationOptions.LongRunning);
                }
                try
                {
                    // 줄 그림 만들기는 이 스레드 하나가 차례로 (GDI+ 그림과 Pix 바꾸기는 한 번에 하나씩)
                    foreach (int idx in picks)
                    {
                        if (outOfBudget()) break;
                        long p0 = sw.ElapsedTicks;
                        DetectedLine old = lines[idx];
                        Rectangle crop = Rectangle.Intersect(imageRect, Rectangle.Inflate(old.Area, 3, 2));
                        if (crop.Width < 8 || crop.Height < 6) continue;
                        double factor = old.Area.Height <= SmallLineHeight ? 3.0 : 2.0;
                        if (crop.Width * factor > 2000) factor = Math.Max(1.5, 2000.0 / crop.Width);
                        var job = new LineJob { Index = idx };
                        made.Add(job);
                        using (Bitmap prepared = PrepareLine(image, crop, factor))
                        {
                            Pix pix = null;
                            if (prepared == null) job.NoPicture = true;
                            else { try { pix = PixConverter.ToPix(prepared); } catch { pix = null; } }
                            job.PrepTicks = sw.ElapsedTicks - p0;
                            if (pix == null)
                            {
                                // 읽을 그림이 없는 줄: 예전에도 '시도한 줄'로 세고 넘어감
                                job.Started = true;
                                Interlocked.Add(ref doneTicks, job.PrepTicks);
                                continue;
                            }
                            job.Picture = pix;
                            queue.Add(job);
                        }
                    }
                }
                finally
                {
                    queue.CompleteAdding();
                    // 그림을 다 만들었으면 이 스레드도 주 엔진으로 함께 읽는다
                    try { consume(tess); } catch { }
                    try { Task.WaitAll(tasks); } catch { }
                }
            }

            // 바꿔 끼우기: 예전과 같은 차례(자신 없는 줄 먼저)로 판단.
            // 기본(FillBudget 끔): 앞 줄들에 든 시간을 차례로 더해, 예전 방식이었다면 예산이 다 돼 시작하지 않았을 줄부터는 받아들이지 않는다.
            var started = new List<LineJob>(made.Count);
            var lineMs = new List<double>(made.Count);
            foreach (LineJob job in made)
            {
                if (!job.Started) continue;
                double ms = (job.PrepTicks + job.ReadTicks) / ticksPerMs;
                started.Add(job);
                lineMs.Add(job.NoPicture ? ms : ms / scale);
            }
            int accept = FillBudget ? started.Count : BudgetPrefix(startMs, lineMs, budget);
            double spent = startMs, raw = startMs;
            for (int j = 0; j < accept; j++)
            {
                LineJob job = started[j];
                raw += (job.PrepTicks + job.ReadTicks) / ticksPerMs;
                spent += lineMs[j];
                LastTried++;
                if (job.NoPicture) continue;
                int idx = job.Index;
                DetectedLine old = lines[idx];
                string t; float c;
                if (job.Read && FinishLine(job.Raw, job.Confidence, out t, out c) && Better(old.Text, old.Confidence, t, c))
                {
                    output[idx] = new DetectedLine(t, old.Area, c, old.LineCount, old.FromUiAutomation, old.IsStandaloneControl);
                    LastReplaced++;
                }
                if (output[idx].Confidence < PaddleTrigger) stillWeak.Add(idx);
            }
            LastRawWorkMs = raw;
            return spent;
        }

        // 예전 방식(한 엔진으로 차례로)이었다면 몇 번째 줄까지 시작했을까:
        // 줄을 시작하기 전에 그때까지 든 시간이 예산을 넘었으면 그 줄부터는 시작하지 않는다(예전 반복문의 규칙 그대로).
        internal static int BudgetPrefix(double startMs, IList<double> lineMs, long budget)
        {
            double spent = startMs;
            int n = 0;
            foreach (double ms in lineMs)
            {
                if (spent > budget) break;
                n++;
                spent += ms;
            }
            return n;
        }

        // 바꿔도 되는지: 확신도가 충분히 오르고, 글자 수가 크게 달라지지 않고, 숫자가 바뀌면 아주 확실할 때만
        internal static bool Better(string oldText, float oldConf, string newText, float newConf)
        {
            if (string.IsNullOrWhiteSpace(newText)) return false;
            if (newConf < oldConf + AcceptGain) return false;
            int a = Letters(oldText), b = Letters(newText);
            if (a > 0 && (b * 10 < a * 6 || b * 10 > a * 16)) return false;
            string da = string.Join(",", Digits.Matches(oldText ?? "").Cast<Match>().Select(m => m.Value));
            string db = string.Join(",", Digits.Matches(newText).Cast<Match>().Select(m => m.Value));
            if (da != db && newConf < 92f) return false;
            return true;
        }

        private static int Letters(string s)
        {
            int n = 0;
            if (s == null) return 0;
            foreach (char ch in s) if (char.IsLetterOrDigit(ch)) n++;
            return n;
        }

        // ③ 흐린 글자 진하게 + ② 키우기: 줄 조각을 회색조로 바꾸고 밝기 차이를 0~255 로 넓힌다(어두운 바탕은 뒤집음).
        // 둘레에 흰 여백을 둬 Tesseract 가 줄 끝 글자를 놓치지 않게 한다.
        internal static unsafe Bitmap PrepareLine(Bitmap image, Rectangle crop, double factor)
        {
            int w = Math.Max(1, (int)Math.Round(crop.Width * factor));
            int h = Math.Max(1, (int)Math.Round(crop.Height * factor));
            const int pad = 10;
            var scaled = new Bitmap(w, h, PixelFormat.Format32bppRgb);
            using (Graphics g = Graphics.FromImage(scaled))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(image, new Rectangle(0, 0, w, h), crop, GraphicsUnit.Pixel);
            }
            var lum = new byte[w * h];
            var hist = new int[256];
            BitmapData d = scaled.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            try
            {
                for (int y = 0; y < h; y++)
                {
                    byte* row = (byte*)d.Scan0 + (long)y * d.Stride;
                    for (int x = 0; x < w; x++)
                    {
                        byte* p = row + x * 4;
                        int v = (p[2] * 299 + p[1] * 587 + p[0] * 114) / 1000;
                        lum[y * w + x] = (byte)v;
                        hist[v]++;
                    }
                }
            }
            finally { scaled.UnlockBits(d); scaled.Dispose(); }

            int total = w * h;
            int median = Percentile(hist, total, 0.5);
            bool dark = median < 120;
            int lo = Percentile(hist, total, 0.02), hi = Percentile(hist, total, 0.98);
            if (hi - lo < 24) return null; // 글자가 거의 없음

            var outBmp = new Bitmap(w + pad * 2, h + pad * 2, PixelFormat.Format32bppRgb);
            BitmapData o = outBmp.LockBits(new Rectangle(0, 0, outBmp.Width, outBmp.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
            try
            {
                for (int y = 0; y < outBmp.Height; y++)
                {
                    byte* row = (byte*)o.Scan0 + (long)y * o.Stride;
                    for (int x = 0; x < outBmp.Width; x++)
                    {
                        int sx = x - pad, sy = y - pad;
                        int v = 255;
                        if (sx >= 0 && sy >= 0 && sx < w && sy < h)
                        {
                            int s = lum[sy * w + sx];
                            int t = (s - lo) * 255 / Math.Max(1, hi - lo);
                            if (t < 0) t = 0; else if (t > 255) t = 255;
                            v = dark ? 255 - t : t;
                        }
                        byte* p = row + x * 4;
                        p[0] = p[1] = p[2] = (byte)v; p[3] = 255;
                    }
                }
            }
            finally { outBmp.UnlockBits(o); }
            return outBmp;
        }

        private static int Percentile(int[] hist, int total, double q)
        {
            long target = (long)(total * q), acc = 0;
            for (int i = 0; i < 256; i++) { acc += hist[i]; if (acc > target) return i; }
            return 255;
        }

        private static bool ReadSingleLine(TesseractEngine tess, Bitmap bmp, out string text, out float conf)
        {
            text = ""; conf = 0;
            try
            {
                using (var pix = PixConverter.ToPix(bmp))
                {
                    string raw; float c;
                    if (!ReadRawLine(tess, pix, out raw, out c)) return false;
                    return FinishLine(raw, c, out text, out conf);
                }
            }
            catch { return false; }
        }

        // 엔진이 하는 부분: 줄 그림 하나를 '한 줄 읽기'로 읽어 글자(빈칸 정리만)와 확신도를 낸다. 엔진마다 다른 스레드에서 불러도 된다.
        internal static bool ReadRawLine(TesseractEngine tess, Pix pix, out string raw, out float conf)
        {
            raw = ""; conf = 0;
            try
            {
                using (var page = tess.Process(pix, PageSegMode.SingleLine))
                {
                    raw = (page.GetText() ?? "").Replace('\n', ' ').Trim();
                    while (raw.Contains("  ")) raw = raw.Replace("  ", " ");
                    if (raw.Length == 0) return false;
                    conf = page.GetMeanConfidence() * 100f;
                    return true;
                }
            }
            catch { return false; }
        }

        // 읽은 글자 다듬기(아이콘 조각 떼기 등). 부른 쪽 스레드에서 한다.
        private static bool FinishLine(string raw, float rawConf, out string text, out float conf)
        {
            text = OcrTextFixer.Fix(raw);
            conf = rawConf;
            return !string.IsNullOrWhiteSpace(text);
        }

        private static bool ReadWithPaddle(PaddleOcrWorker paddle, Bitmap bmp, CancellationToken cancel, out string text, out float conf)
        {
            text = ""; conf = 0;
            try
            {
                List<DetectedLine> got;
                var region = new Rectangle(0, 0, bmp.Width, bmp.Height);
                if (!paddle.TryRecognize(bmp, region, 1.0, -1, cancel, out got) || got == null || got.Count == 0) return false;
                got.Sort((a, b) => a.Area.Left.CompareTo(b.Area.Left));
                var parts = new List<string>();
                float sum = 0; int n = 0;
                foreach (DetectedLine l in got)
                {
                    if (string.IsNullOrWhiteSpace(l.Text)) continue;
                    parts.Add(l.Text.Trim());
                    sum += l.Confidence; n++;
                }
                if (n == 0) return false;
                text = OcrTextFixer.Fix(string.Join(" ", parts));
                conf = sum / n;
                if (conf <= 1.0f) conf *= 100f; // 0~1 로 오는 경우
                return !string.IsNullOrWhiteSpace(text);
            }
            catch { return false; }
        }
    }
}
