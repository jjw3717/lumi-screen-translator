// v6.0.0 자리로 묻기: 글자 읽기(OCR)가 찾은 줄의 자리마다, 그 창의 프로그램에게 "여기 있는 진짜 글"을 물어 정확한 글로 바꾼다.
// 화면의 글자는 사진이 아니라 프로그램이 이미 가지고 있는 글이므로, 자리만 알면 틀릴 일이 없는 글을 받을 수 있다.
// (UI 자동화 TextPattern.RangeFromPoint → 줄 단위로 넓히기 → 글·자리 받기. 줄 하나에 1ms 안팎)
// 쓰는 곳: 웹 브라우저처럼 문서(Document)와 TextPattern 을 내주는 창. 그렇지 않은 창·그림 속 글은 OCR 글 그대로 둔다.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Automation.Text;
using Point = System.Windows.Point;
using Rect = System.Windows.Rect;

namespace Lumi
{
    internal static class PointSnapReader
    {
        internal static bool Enabled = true;
        internal static bool RecoverMissed = true;
        internal static int RecoverBudgetMs = 150;
        internal static int NeighborBudgetMs = 0;    // 놓친 글 찾기 가운데 '이웃 줄 물어보기'에 쓰는 시간. 잉크 자리 물음이 다 찾으므로 평소에는 0(끔), 밝기 표를 못 만들었을 때만 대신 쓴다
        internal static string LastStat = "";
        internal static List<string> Trace = null;   // 점검용 기록(평소에는 비워 둔다): 줄마다 무엇을 물었고 어떻게 판정했는지

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int max);

        // 이미 물어본 줄(바뀐 줄·그대로 둔 줄)은 다음 화면에서 다시 묻지 않는다
        private static readonly ConditionalWeakTable<DetectedLine, object> asked = new ConditionalWeakTable<DetectedLine, object>();
        private static readonly object Marker = new object();

        private sealed class SnapLine
        {
            public string Text; public int X, Y, W, H; public int Kind; // Kind: 0 = OCR 그대로, 1 = 진짜 글로 바뀜, 2 = OCR 줄의 남은 조각, 3 = OCR 이 놓친 줄을 찾아 넣음
            public DetectedLine Src; public bool Skip;
            public SnapLine(string text, int x, int y, int w, int h, int kind) { Text = text; X = x; Y = y; W = w; H = h; Kind = kind; }
            public int Right { get { return X + W; } }
            public int Bottom { get { return Y + H; } }
        }

        // 일꾼에게 시킨 물음의 결과
        private sealed class SnapJob { public List<SnapLine> Rows; public Exception Error; }
        private static readonly HashSet<IntPtr> busyWindows = new HashSet<IntPtr>(); // 아직 끝나지 않은 일꾼이 묻고 있는 창들(멈출 수 없는 느린 물음에 묶여 있음)
        private static IntPtr slowHwnd = IntPtr.Zero;   // 시간 안에 답하지 못한 창
        private static long slowUntil;                  // 그 창을 다시 물어봐도 되는 때(Stopwatch 눈금)
        private static string slowTitle = "";           // 그때의 창 제목(다른 문서로 옮겨 갔는지 보는 데 쓴다)

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int count);

        private static string WindowTitle(IntPtr hwnd)
        {
            var sb = new StringBuilder(256);
            try { GetWindowText(hwnd, sb, sb.Capacity); } catch { }
            return sb.ToString();
        }
        internal static int WaitSlackMs = 200;          // 정한 시간보다 이만큼까지는 더 기다려 준다
        internal static int SlowWindowRestMs = 600000;  // 시간 안에 답하지 못한 창(그 문서)을 쉬게 두는 시간: 10분
        internal static int SlowQueryMs = 300;          // 물음 한 번이 이보다 오래 걸리면 '느린 문서'로 보고 바로 그만둔다
        internal static int SlowishQueryMs = 25;        // 물음 한 번이 이만큼 걸리면 '느린 물음'으로 센다(보통은 1ms 안팎). 느린 물음이 잦으면 그만둔다
        internal static int TargetTotalMs = 900;        // 읽기와 묻기를 합쳐 이 시간 안에 끝내는 것이 목표(1초 목표에 여유 100ms)

        // 초고속 읽기 뒤 묻기에 쓸 시간 한도: 읽기가 빨리 끝났으면 남는 시간을 더 쓴다(가장 짧게 420ms, 가장 길게 560ms).
        // 줄이 아주 많은 표처럼 물을 것이 많은 화면에서만 차이가 난다. 보통 화면은 한도보다 훨씬 일찍 끝난다.
        internal static int DraftBudget(long readMs)
        {
            long b = TargetTotalMs - readMs;
            return (int)Math.Max(420, Math.Min(560, b));
        }

        internal static int RetryWaitMs = 12;           // 같은 자리를 다시 물을 때 답이 바뀌기를 기다리는 가장 긴 시간
        internal static int RetryQuickMs = 4;           // 첫 바퀴에서는 이만큼만 기다린다(대부분 2~4ms 안에 바뀐다)
        internal static int HugeNodeChars = 20000;      // 글 한 덩어리가 이보다 길면 '긴 글 문서'로 보고 아예 묻지 않는다
        internal static int HugeProbeMax = 10;          // 긴 글 문서인지 알아보려고 문서 맨 위에서 훑어보는 물체 수

        private static void MarkSlow(IntPtr hwnd)
        {
            slowHwnd = hwnd; slowTitle = WindowTitle(hwnd);
            Interlocked.Exchange(ref slowUntil, Stopwatch.GetTimestamp() + (long)SlowWindowRestMs * Stopwatch.Frequency / 1000);
        }

        // 문서 글을 내주는 창인가 (크로미움 계열: 엣지·크롬·웨일과 같은 엔진으로 만든 앱)
        internal static bool IsTextPatternWindow(IntPtr hwnd)
        {
            var sb = new StringBuilder(128);
            if (GetClassName(hwnd, sb, sb.Capacity) <= 0) return false;
            return sb.ToString().StartsWith("Chrome_WidgetWin", StringComparison.Ordinal);
        }

        // lines: 화면 그림 좌표의 OCR 줄. windowBounds: 그 그림이 화면에서 차지하는 자리. 돌려주는 값: 고친 줄 목록(실패하면 받은 목록 그대로)
        internal static List<DetectedLine> Snap(IntPtr hwnd, Rectangle windowBounds, Bitmap image, List<DetectedLine> lines, int budgetMs, CancellationToken cancel)
        {
            LastStat = "";
            if (!Enabled || hwnd == IntPtr.Zero || lines == null || lines.Count == 0 || cancel.IsCancellationRequested) return lines;
            try
            {
                if (!IsTextPatternWindow(hwnd)) return lines;
                var rows = new List<SnapLine>(lines.Count);
                int fresh = 0;
                foreach (DetectedLine l in lines)
                {
                    object seen;
                    var r = new SnapLine(l.Text ?? "", l.Area.X, l.Area.Y, l.Area.Width, l.Area.Height, 0);
                    r.Src = l;
                    r.Skip = l.FromUiAutomation || l.LineCount != 1 || asked.TryGetValue(l, out seen);
                    if (!r.Skip) fresh++;
                    rows.Add(r);
                }
                if (fresh == 0) return lines;
                // 아주 큰 문서(수십만 자가 한 덩어리인 글)에서는 물음 한 번이 몇 초에서 몇십 초까지 걸리고, 도중에 멈출 수도 없다.
                // 그래서 묻는 일은 따로 일꾼에게 시키고, 정한 시간 안에 못 끝내면 기다리지 않고 받은 줄을 그대로 쓴다. 그 창은 한동안 묻지 않는다.
                // v6.0.4 멈춘 창 하나에 일꾼이 묶여 있어도 다른 창에는 묻는다(예전에는 30초 가까이 모든 창에서 꺼졌다)
                bool stuck;
                lock (busyWindows) stuck = busyWindows.Count >= 2 || busyWindows.Contains(hwnd);
                if (stuck) { LastStat = "앞의 물음이 아직 안 끝남: 건너뜀"; return lines; }
                if (Native.IsHungAppWindow(hwnd)) { LastStat = "응답 없는 창: 묻지 않음"; return lines; }
                // (창 제목이 바뀌었으면 다른 문서로 옮겨 간 것이므로 다시 물어본다)
                if (hwnd == slowHwnd && Stopwatch.GetTimestamp() < Interlocked.Read(ref slowUntil) && WindowTitle(hwnd) == slowTitle) { LastStat = "느린 문서: 한동안 묻지 않음"; return lines; }
                // 밝기 표는 부르는 쪽에서 미리 만든다(일꾼이 늦게 끝나도 화면 그림에는 손대지 않게)
                LumMap full = image == null ? null : BuildLum(image, 0, 0, image.Width, image.Height);
                var job = new SnapJob();
                var done = new ManualResetEventSlim(false);
                CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                int jobX = windowBounds.X, jobY = windowBounds.Y;
                lock (busyWindows) busyWindows.Add(hwnd);
                ThreadPool.QueueUserWorkItem(delegate
                {
                    try { job.Rows = Core(hwnd, jobX, jobY, rows, full, budgetMs, cts.Token); }
                    catch (Exception e) { job.Error = e; }
                    finally
                    {
                        lock (busyWindows) busyWindows.Remove(hwnd);
                        done.Set();
                    }
                });
                if (!done.Wait(budgetMs + WaitSlackMs))
                {
                    cts.Cancel();
                    MarkSlow(hwnd);
                    LastStat = "시간 초과(" + (budgetMs + WaitSlackMs) + "ms): 받은 줄 그대로 씀";
                    return lines;
                }
                cts.Dispose(); done.Dispose();
                if (job.Error != null) { LastStat = "오류: " + job.Error.GetType().Name; return lines; }
                List<SnapLine> outRows = job.Rows;
                if (outRows == null || cancel.IsCancellationRequested) return lines;
                var result = new List<DetectedLine>(outRows.Count);
                foreach (SnapLine r in outRows)
                {
                    if (r.Kind == 0)
                    {
                        if (r.Src == null) continue;
                        if (!r.Skip) asked.GetValue(r.Src, delegate(DetectedLine k) { return Marker; });
                        result.Add(r.Src);
                        continue;
                    }
                    if (r.W < 2 || r.H < 2 || string.IsNullOrWhiteSpace(r.Text)) continue;
                    var made = new DetectedLine(r.Text, new Rectangle(r.X, r.Y, r.W, r.H), r.Kind == 2 ? 80f : 99f);
                    asked.GetValue(made, delegate(DetectedLine k) { return Marker; });
                    result.Add(made);
                }
                return result;
            }
            catch (Exception error)
            {
                LastStat = "오류: " + error.GetType().Name;
                return lines;
            }
        }

        // 그 자리에 실제로 무언가 그려져 있는가(밝기 차이). 숨은 글을 화면에 있는 글로 잘못 넣지 않으려는 확인.
        internal static bool HasInkAt(Bitmap image, int x, int y, int w, int h)
        {
            if (image == null) return false;
            try
            {
                int x1 = Math.Max(0, x), y1 = Math.Max(0, y), x2 = Math.Min(image.Width, x + w), y2 = Math.Min(image.Height, y + h);
                if (x2 - x1 < 3 || y2 - y1 < 3) return false;
                int sx = Math.Max(1, (x2 - x1) / 48), sy = Math.Max(1, (y2 - y1) / 10);
                int lo = 255, hi = 0;
                for (int py = y1; py < y2; py += sy)
                    for (int px = x1; px < x2; px += sx)
                    {
                        Color c = image.GetPixel(px, py);
                        int lum = (c.R * 299 + c.G * 587 + c.B * 114) / 1000;
                        if (lum < lo) lo = lum;
                        if (lum > hi) hi = lum;
                    }
                return hi - lo >= 48;
            }
            catch { return false; }
        }


        private sealed class Piece
        {
            public string Text; public int L, T, R, B; public TextPatternRange Range; public bool IsObject; public bool ByInk;
            public int[] Rects;      // 글 상자들(l,t,r,b 를 차례로). 브라우저의 '한 줄'이 화면에서는 여러 줄일 때 줄을 가려내는 데 쓴다
            public bool Crop;        // 글이 화면의 이 줄보다 길다(여러 줄을 품었거나 숨은 글이 붙음): OCR 줄과 맞는 토막만 잘라 써야 한다
            public bool Bad;         // 잘라 쓸 토막을 찾지 못함: 믿지 않는다
            public string Full; public int CutA, CutB;   // 잘라 쓴 글의 원래 글과 자른 자리(같은 줄의 다른 토막과 이어 붙일 때 쓴다)
        }

        // 잘라 쓴 글 한 줄의 기록: 같은 줄의 다른 토막이 또 나오면 사이 글까지 이어 붙인다
        private sealed class CropRun { public SnapLine Line; public int A, B, Chars, Widths; }

        // 화면 그림의 밝기 표(문서 영역만). 잉크가 어디에 있는지 빠르게 보려고 한 번만 만든다.
        internal sealed class LumMap
        {
            public byte[] V; public int X0, Y0, W, H;
            public int At(int x, int y) { return V[(y - Y0) * W + (x - X0)]; }
        }

        internal static LumMap BuildLum(Bitmap image, int x0, int y0, int x1, int y1)
        {
            if (image == null) return null;
            BitmapData bd = null;
            try
            {
                x0 = Math.Max(0, x0); y0 = Math.Max(0, y0); x1 = Math.Min(image.Width, x1); y1 = Math.Min(image.Height, y1);
                int w = x1 - x0, h = y1 - y0;
                if (w < 8 || h < 8) return null;
                bd = image.LockBits(new Rectangle(x0, y0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                var map = new LumMap(); map.V = new byte[w * h]; map.X0 = x0; map.Y0 = y0; map.W = w; map.H = h;
                byte[] row = new byte[w * 4];
                for (int y = 0; y < h; y++)
                {
                    Marshal.Copy(new IntPtr(bd.Scan0.ToInt64() + (long)y * bd.Stride), row, 0, row.Length);
                    int o = y * w;
                    for (int x = 0, i = 0; x < w; x++, i += 4) map.V[o + x] = (byte)((row[i] * 29 + row[i + 1] * 150 + row[i + 2] * 77) >> 8);
                }
                return map;
            }
            catch { return null; }
            finally { if (bd != null) { try { image.UnlockBits(bd); } catch { } } }
        }

        // 그 글 상자에 잉크가 '딱 맞게' 있는가: 바탕색이 뚜렷하고, 상자 안에는 왼쪽 끝부터 오른쪽 끝까지 글자 잉크가 이어지며,
        // 상자 바로 바깥 좌우는 비어 있다. 프로그램이 말한 글이 정말 그 자리에 그려져 있다는 증거로 쓴다(가려진 글·다른 겹의 글 걸러내기).
        internal static bool InkFits(LumMap lum, int l, int t, int r, int b)
        {
            bool lb, rb;
            return InkCheck(lum, l, t, r, b, true, out lb, out rb) && !lb && !rb;
        }

        // strictRight: 잉크가 상자 오른쪽 끝까지 닿아야 한다(끄면 상자 너비의 절반 이상이면 됨: 글 상자가 글자보다 넉넉한 경우).
        // leftBusy/rightBusy: 상자 바로 바깥(왼쪽/오른쪽)에 잉크가 있다. 부르는 쪽이 '그 자리에 다른 것이 있는지' 따로 확인한다.
        internal static bool InkCheck(LumMap lum, int l, int t, int r, int b, bool strictRight, out bool leftBusy, out bool rightBusy)
        {
            leftBusy = false; rightBusy = false;
            if (lum == null) return false;
            int h = b - t, w = r - l;
            if (h < 6 || w < 3 || h > 120) return false;
            const int m = 4;
            int x0 = Math.Max(lum.X0, l - m), x1 = Math.Min(lum.X0 + lum.W, r + m), y0 = Math.Max(lum.Y0, t), y1 = Math.Min(lum.Y0 + lum.H, b);
            if (x1 - x0 < 3 || y1 - y0 < 6) return false;
            int[] hist = new int[18];
            for (int y = y0; y < y1; y++)
            {
                int o = (y - lum.Y0) * lum.W - lum.X0;
                for (int x = x0; x < x1; x++) hist[(lum.V[o + x] >> 4) + 1]++;
            }
            int bin = 1;
            for (int i = 2; i <= 16; i++) if (hist[i] > hist[bin]) bin = i;
            int total = (x1 - x0) * (y1 - y0);
            if ((hist[bin - 1] + hist[bin] + hist[bin + 1]) * 100 < total * 45) return false;   // 사진·무늬 위: 판단하지 않는다
            int bg = (bin - 1) * 16 + 8;
            // 표의 가로줄(상자 너비를 통째로 가로지르는 줄)은 글자 잉크로 치지 않는다
            // (꼬리표·단추의 둥근 테두리는 모서리에서 줄이 끊기므로, 상자 바깥 여백은 빼고 상자 너비 안에서만 잰다)
            int rowsAll = y1 - y0, rowsUsed = 0;
            bool[] ruleRow = new bool[rowsAll];
            int bx0 = Math.Max(x0, l), bx1 = Math.Min(x1, r);
            if (bx1 - bx0 < 3) return false;
            for (int y = y0; y < y1; y++)
            {
                int o = (y - lum.Y0) * lum.W - lum.X0, n = 0;
                for (int x = bx0; x < bx1; x++) { int d = lum.V[o + x] - bg; if (d >= 48 || d <= -48) n++; }
                ruleRow[y - y0] = n * 100 >= (bx1 - bx0) * 95;
                if (!ruleRow[y - y0]) rowsUsed++;
            }
            if (rowsUsed < 6) return false;
            int first = -1, last = -1, gap = 0, maxGap = 0, cols = 0;
            int band = Math.Max(2, (y1 - y0) / 4);
            for (int x = x0; x < x1; x++)
            {
                int n = 0, nMid = 0;
                for (int y = y0; y < y1; y++)
                {
                    if (ruleRow[y - y0]) continue;
                    int d = lum.V[(y - lum.Y0) * lum.W + (x - lum.X0)] - bg;
                    if (d >= 48 || d <= -48) { n++; if (y >= y0 + band && y < y1 - band) nMid++; }
                }
                // 위에서 아래까지 통째로 잉크인 열은 표의 세로줄이다(글자는 줄 높이를 다 채우지 않는다)
                bool ink = n > 0 && n * 100 < rowsUsed * 95;
                if (!ink) { if (first >= 0) gap++; continue; }
                if (x < l - 1 || x > r + 1)
                {
                    // 상자 바깥쪽 잉크: 옆 글자는 줄 가운데 높이에 잉크가 있다.
                    // 꼬리표·단추의 둥근 테두리(위아래 끝에만 있거나, 높이를 거의 다 채우는 세로줄)는 옆 글자가 아니다.
                    if (nMid > 0 && n * 100 < rowsUsed * 75) { if (x < l - 1) leftBusy = true; else rightBusy = true; }
                    continue;
                }
                if (first < 0) first = x; else if (gap > maxGap) maxGap = gap;
                last = x; gap = 0; cols++;
            }
            if (first < 0) return false;
            int tol = Math.Max(6, h / 2);
            if (first > l + tol) return false;                                             // 왼쪽 끝에서 잉크가 시작하지 않음
            // 오른쪽 끝은 조금 더 봐준다: 한자·가나 글은 줄 끝의 마침표(。)가 칸의 왼쪽 아래에만 찍혀 오른쪽이 반 글자쯤 빈다
            int tolR = Math.Max(6, h * 3 / 4);
            if (strictRight ? last < r - tolR : (last - first + 1) * 2 < w) return false;   // 잉크가 상자를 다 채우지 못함: 글이 여기 다 그려져 있지 않다
            if (maxGap > h * 5 / 2 + 6) return false;                                      // 가운데가 크게 비어 있음
            return cols * 100 >= (last - first + 1) * 35;
        }

        // 읽은 줄이 하나도 덮지 않는 자리의 잉크 덩어리(글줄만 한 크기)를 찾는다. OCR 이 통째로 놓친 글을 찾는 데 쓴다.
        internal static List<Rectangle> FindInkBlobs(LumMap lum, List<Rectangle> known)
        {
            var blobs = new List<Rectangle>();
            if (lum == null) return blobs;
            const int cell = 4;
            int gw = lum.W / cell, gh = lum.H / cell;
            if (gw < 2 || gh < 2) return blobs;
            var ink = new bool[gw * gh];
            int[] lo = new int[gw], hi = new int[gw];
            for (int gy = 0; gy < gh; gy++)
            {
                for (int gx = 0; gx < gw; gx++) { lo[gx] = 255; hi[gx] = 0; }
                for (int py = 0; py < cell; py++)
                {
                    int o = (gy * cell + py) * lum.W;
                    for (int gx = 0; gx < gw; gx++)
                    {
                        int q = o + gx * cell;
                        for (int k = 0; k < cell; k++)
                        {
                            int v = lum.V[q + k];
                            if (v < lo[gx]) lo[gx] = v;
                            if (v > hi[gx]) hi[gx] = v;
                        }
                    }
                }
                int go = gy * gw;
                for (int gx = 0; gx < gw; gx++)
                {
                    if (hi[gx] - lo[gx] < 48) continue;
                    // 표의 줄·상자 테두리(한 방향으로만 변하는 칸)는 빼고, 가로로도 세로로도 밝기가 변하는 칸만 글자 잉크로 본다
                    int hr = 0, vr = 0, b0 = gy * cell * lum.W + gx * cell;
                    for (int a = 0; a < cell; a++)
                    {
                        int rmin = 255, rmax = 0, cmin = 255, cmax = 0;
                        for (int k = 0; k < cell; k++)
                        {
                            int rv = lum.V[b0 + a * lum.W + k], cv = lum.V[b0 + k * lum.W + a];
                            if (rv < rmin) rmin = rv; if (rv > rmax) rmax = rv;
                            if (cv < cmin) cmin = cv; if (cv > cmax) cmax = cv;
                        }
                        if (rmax - rmin > hr) hr = rmax - rmin;
                        if (cmax - cmin > vr) vr = cmax - cmin;
                    }
                    ink[go + gx] = hr >= 40 && vr >= 40;
                }
            }
            // 이미 읽은 줄이 덮는 칸은 지운다
            foreach (Rectangle k in known)
            {
                int gx0 = Math.Max(0, (k.X - 4 - lum.X0) / cell), gx1 = Math.Min(gw - 1, (k.Right + 3 - lum.X0) / cell);
                int gy0 = Math.Max(0, (k.Y - 3 - lum.Y0) / cell), gy1 = Math.Min(gh - 1, (k.Bottom + 2 - lum.Y0) / cell);
                for (int gy = gy0; gy <= gy1; gy++)
                    for (int gx = gx0; gx <= gx1; gx++) ink[gy * gw + gx] = false;
            }
            // 큰 덩어리(사진·큰 그림: 가로세로 모두 64px 넘음)는 먼저 지운다.
            // 그대로 두면 바로 옆의 작은 글이 아래의 틈 잇기로 사진과 한 덩어리가 되어 통째로 버려진다
            {
                var seen0 = new bool[gw * gh];
                var cells = new int[gw * gh];
                for (int start = 0; start < ink.Length; start++)
                {
                    if (!ink[start] || seen0[start]) continue;
                    int n0 = 0, head = 0, minX = int.MaxValue, maxX = -1, minY = int.MaxValue, maxY = -1;
                    cells[n0++] = start; seen0[start] = true;
                    while (head < n0)
                    {
                        int c = cells[head++];
                        int cx = c % gw, cy = c / gw;
                        if (cx < minX) minX = cx; if (cx > maxX) maxX = cx; if (cy < minY) minY = cy; if (cy > maxY) maxY = cy;
                        for (int dy = -1; dy <= 1; dy++)
                        {
                            int ny = cy + dy;
                            if (ny < 0 || ny >= gh) continue;
                            for (int dx = -1; dx <= 1; dx++)
                            {
                                int nx = cx + dx;
                                if (nx < 0 || nx >= gw) continue;
                                int n = ny * gw + nx;
                                if (ink[n] && !seen0[n]) { seen0[n] = true; cells[n0++] = n; }
                            }
                        }
                    }
                    if ((maxX - minX + 1) * cell > 64 && (maxY - minY + 1) * cell > 64)
                        for (int i = 0; i < n0; i++) ink[cells[i]] = false;
                }
            }
            // 가로로 가까운 칸은 잇는다(글자 사이·낱말 사이 틈)
            for (int gy = 0; gy < gh; gy++)
            {
                int go = gy * gw, lastInk = -100;
                for (int gx = 0; gx < gw; gx++)
                {
                    if (!ink[go + gx]) continue;
                    if (gx - lastInk > 1 && gx - lastInk <= 4) for (int f = lastInk + 1; f < gx; f++) ink[go + f] = true;
                    lastInk = gx;
                }
            }
            // 붙어 있는 칸끼리 한 덩어리로
            var seen = new bool[gw * gh];
            var stack = new int[gw * gh];
            for (int start = 0; start < ink.Length; start++)
            {
                if (!ink[start] || seen[start]) continue;
                int sp = 0, minX = int.MaxValue, maxX = -1, minY = int.MaxValue, maxY = -1, count = 0;
                stack[sp++] = start; seen[start] = true;
                while (sp > 0)
                {
                    int c = stack[--sp];
                    int cx = c % gw, cy = c / gw;
                    count++;
                    if (cx < minX) minX = cx; if (cx > maxX) maxX = cx; if (cy < minY) minY = cy; if (cy > maxY) maxY = cy;
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        int ny = cy + dy;
                        if (ny < 0 || ny >= gh) continue;
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int nx = cx + dx;
                            if (nx < 0 || nx >= gw) continue;
                            int n = ny * gw + nx;
                            if (ink[n] && !seen[n]) { seen[n] = true; stack[sp++] = n; }
                        }
                    }
                }
                int bw = (maxX - minX + 1) * cell, bh = (maxY - minY + 1) * cell;
                if (bh < 8 || bh > 64 || bw < 8 || count < 2) continue;      // 줄·점·큰 그림은 글줄이 아니다
                blobs.Add(new Rectangle(lum.X0 + minX * cell, lum.Y0 + minY * cell, bw, bh));
            }
            blobs.Sort(delegate(Rectangle a, Rectangle b) { int c = a.Y.CompareTo(b.Y); return c != 0 ? c : a.X.CompareTo(b.X); });
            return blobs;
        }

        internal static string Fold(string s)
        {
            if (s == null) return "";
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (char.IsWhiteSpace(c) || c == '￼' || c == '​' || c == '‌' || c == '‍' || c == '‎' || c == '‏' || c == '﻿' || c == '­' || c == '⁠') continue;
                if (c == '‘' || c == '’') c = '\'';
                else if (c == '“' || c == '”') c = '"';
                else if (c == '–' || c == '—' || c == '−' || c == '‐' || c == '‑') c = '-';
                sb.Append(char.ToLowerInvariant(c));
            }
            return sb.ToString();
        }

        // pattern 이 text 안의 어느 토막과 가장 비슷한지(편집거리). text 가 비면 pattern 길이.
        internal static int SubstringDistance(string pattern, string text)
        {
            int m = pattern.Length, n = text.Length;
            if (m == 0) return 0;
            if (n == 0) return m;
            int[] prev = new int[n + 1], cur = new int[n + 1];
            for (int i = 1; i <= m; i++)
            {
                cur[0] = i;
                char pc = pattern[i - 1];
                for (int j = 1; j <= n; j++)
                {
                    int v = prev[j - 1] + (pc == text[j - 1] ? 0 : 1);
                    if (prev[j] + 1 < v) v = prev[j] + 1;
                    if (cur[j - 1] + 1 < v) v = cur[j - 1] + 1;
                    cur[j] = v;
                }
                int[] t = prev; prev = cur; cur = t;
            }
            int best = prev[0];
            for (int j = 1; j <= n; j++) if (prev[j] < best) best = prev[j];
            return best;
        }

        internal static int EditDistance(string a, string b)
        {
            int m = a.Length, n = b.Length;
            if (m == 0) return n;
            if (n == 0) return m;
            int[] prev = new int[n + 1], cur = new int[n + 1];
            for (int j = 0; j <= n; j++) prev[j] = j;
            for (int i = 1; i <= m; i++)
            {
                cur[0] = i;
                char pc = a[i - 1];
                for (int j = 1; j <= n; j++)
                {
                    int v = prev[j - 1] + (pc == b[j - 1] ? 0 : 1);
                    if (prev[j] + 1 < v) v = prev[j] + 1;
                    if (cur[j - 1] + 1 < v) v = cur[j - 1] + 1;
                    cur[j] = v;
                }
                int[] t = prev; prev = cur; cur = t;
            }
            return prev[n];
        }

        // 자리와 크기가 꼭 맞는가: OCR 이 찾은 잉크 줄과 프로그램이 말하는 글 줄의 왼쪽·오른쪽 끝이 거의 같다
        private static bool SameExtent(SnapLine line, Piece p)
        {
            int tolR = Math.Max(10, line.W * 20 / 100);
            if (Math.Abs(p.L - line.X) > 8 || Math.Abs(p.R - line.Right) > tolR) return false;
            int cy = line.Y + line.H / 2;
            return cy >= p.T && cy <= p.B && AlnumCount(p.Text) >= 1;
        }

        // 짧은 글(3글자 이하)은 글자 너비가 OCR 줄과 비슷해야 믿는다 ("English" 자리에 "S" 한 글자가 나오는 경우 막기)
        private static bool WidthPlausible(SnapLine line, Piece p)
        {
            string ft = Fold(p.Text);
            if (ft.Length > 3 || ft.Length == 0) return true;
            string fo = Fold(line.Text);
            if (fo.Length == 0) return false;
            double ocrCw = (double)line.W / fo.Length, uiaCw = (double)(p.R - p.L) / ft.Length;
            return uiaCw <= ocrCw * 3.0 + 6 && uiaCw >= ocrCw * 0.3;
        }

        // pattern 이 text 의 어느 토막 [start,end) 과 가장 비슷한지
        internal static int SubstringMatch(string pattern, string text, out int start, out int end)
        {
            int m = pattern.Length, n = text.Length;
            start = 0; end = 0;
            if (m == 0) return 0;
            if (n == 0) return m;
            int[] prev = new int[n + 1], cur = new int[n + 1];
            for (int i = 1; i <= m; i++)
            {
                cur[0] = i;
                char pc = pattern[i - 1];
                for (int j = 1; j <= n; j++)
                {
                    int v = prev[j - 1] + (pc == text[j - 1] ? 0 : 1);
                    if (prev[j] + 1 < v) v = prev[j] + 1;
                    if (cur[j - 1] + 1 < v) v = cur[j - 1] + 1;
                    cur[j] = v;
                }
                int[] t = prev; prev = cur; cur = t;
            }
            int best = prev[0]; end = 0;
            for (int j = 1; j <= n; j++) if (prev[j] < best) { best = prev[j]; end = j; }
            // 시작 자리: 끝을 고정하고 거꾸로 한 번 더
            int lo = Math.Max(0, end - m - best - 2), w = end - lo;
            int[] p2 = new int[w + 1], c2 = new int[w + 1];
            for (int j = 0; j <= w; j++) p2[j] = j;
            for (int i = 1; i <= m; i++)
            {
                c2[0] = i;
                char pc = pattern[m - i];
                for (int j = 1; j <= w; j++)
                {
                    int v = p2[j - 1] + (pc == text[end - j] ? 0 : 1);
                    if (p2[j] + 1 < v) v = p2[j] + 1;
                    if (c2[j - 1] + 1 < v) v = c2[j - 1] + 1;
                    c2[j] = v;
                }
                int[] t = p2; p2 = c2; c2 = t;
            }
            int bj = 0;
            for (int j = 1; j <= w; j++) if (p2[j] < p2[bj]) bj = j;
            start = end - bj;
            return best;
        }

        private static TextPattern FindPattern(IntPtr hwnd, out Rect docRect, out AutomationElement docEl)
        {
            docRect = Rect.Empty; docEl = null;
            AutomationElement root = AutomationElement.FromHandle(hwnd);
            if (root == null) return null;
            AutomationElement doc = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document));
            if (doc == null) return null;
            object po;
            if (!doc.TryGetCurrentPattern(TextPattern.Pattern, out po)) return null;
            docRect = doc.Current.BoundingRectangle;
            docEl = doc;
            return (TextPattern)po;
        }

        // 글 한 덩어리가 아주 긴 문서인가(글 파일·기록 파일을 그대로 연 화면: 문서 → 상자 → 글 하나).
        // 이런 글 덩어리 안의 자리를 물으면 브라우저가 글자 하나하나의 자리를 다 셈해서, 답이 수십 초 걸리고 그동안 브라우저가 멈춘다.
        // 그래서 묻기 전에 문서 맨 위쪽의 물체 몇 개만(자식은 셋까지, 네 겹까지) 훑어 이름 길이를 본다. 글의 자리는 묻지 않으므로 빠르다.
        private static bool HugeTextDoc(AutomationElement doc)
        {
            if (doc == null) return false;
            try
            {
                var cr = new CacheRequest();
                cr.Add(AutomationElement.NameProperty);
                cr.TreeFilter = Automation.RawViewCondition;
                TreeWalker w = TreeWalker.RawViewWalker;
                var queue = new List<AutomationElement>(); var depth = new List<int>();
                queue.Add(doc); depth.Add(0);
                int seen = 0;
                for (int qi = 0; qi < queue.Count && seen < HugeProbeMax; qi++)
                {
                    if (depth[qi] >= 4) continue;
                    AutomationElement c = w.GetFirstChild(queue[qi], cr);
                    for (int n = 0; c != null && n < 3 && seen < HugeProbeMax; n++)
                    {
                        seen++;
                        string name = c.Cached.Name;
                        if (name != null && name.Length >= HugeNodeChars) return true;
                        queue.Add(c); depth.Add(depth[qi] + 1);
                        c = w.GetNextSibling(c, cr);
                    }
                }
            }
            catch { }
            return false;
        }

        private static string KeyOf(Piece p) { return p.Text + "|" + (p.L / 4) + "|" + (p.T / 4); }

        private static string Tr(Piece p) { return p == null ? "(없음)" : "[" + p.Text + "]" + p.L + "," + p.T + "~" + p.R + "," + p.B + (p.IsObject ? " 그림" : ""); }

        private static bool HasInk(string s)
        {
            for (int i = 0; i < s.Length; i++) if (!char.IsWhiteSpace(s[i]) && s[i] != '￼') return true;
            return false;
        }

        private static Piece FromRange(TextPatternRange r, int wx, int wy)
        {
            string text = r.GetText(-1);
            if (text == null) return null;
            bool isObject = !HasInk(text);
            if (isObject && text.IndexOf('\uFFFC') < 0) return null;
            Rect[] rs = r.GetBoundingRectangles();
            if (rs == null || rs.Length == 0) return null;
            double l = double.MaxValue, t = double.MaxValue, rr = double.MinValue, b = double.MinValue;
            for (int i = 0; i < rs.Length; i++)
            {
                Rect q = rs[i];
                if (q.IsEmpty || q.Width <= 0 || q.Height <= 0) continue;
                if (q.Left < l) l = q.Left; if (q.Top < t) t = q.Top; if (q.Right > rr) rr = q.Right; if (q.Bottom > b) b = q.Bottom;
            }
            if (l == double.MaxValue) return null;
            var p = new Piece();
            p.Text = text.Replace('\r', ' ').Replace('\n', ' ').Replace("￼", " ").Trim();
            while (p.Text.IndexOf("  ", StringComparison.Ordinal) >= 0) p.Text = p.Text.Replace("  ", " ");
            p.L = (int)Math.Round(l) - wx; p.T = (int)Math.Round(t) - wy; p.R = (int)Math.Round(rr) - wx; p.B = (int)Math.Round(b) - wy;
            p.Range = r; p.IsObject = isObject;
            if (!isObject && rs.Length > 1)
            {
                var list = new List<int>(rs.Length * 4);
                for (int i = 0; i < rs.Length; i++)
                {
                    Rect q = rs[i];
                    if (q.IsEmpty || q.Width <= 0 || q.Height <= 0) continue;
                    list.Add((int)Math.Round(q.Left) - wx); list.Add((int)Math.Round(q.Top) - wy); list.Add((int)Math.Round(q.Right) - wx); list.Add((int)Math.Round(q.Bottom) - wy);
                }
                p.Rects = list.ToArray();
            }
            return p;
        }

        // 받은 글이 화면의 한 줄보다 긴 경우를 가려낸다.
        // (가) 브라우저의 '한 줄'이 화면에서는 여러 줄: 물어본 높이(y)에 있는 줄의 상자만 남긴다. (나) 상자 너비에 견주어 글자가 너무 많다: 숨은 글이 이어 붙은 것.
        private static void Normalize(Piece p, int y)
        {
            if (p == null || p.IsObject) return;
            if (p.Rects != null)
            {
                int maxH = 0;
                for (int i = 0; i + 3 < p.Rects.Length; i += 4) maxH = Math.Max(maxH, p.Rects[i + 3] - p.Rects[i + 1]);
                if (maxH > 0 && (p.B - p.T) * 10 > maxH * 16)
                {
                    // 물어본 높이에 가장 가까운 상자를 찾고, 그 상자와 같은 높이에 있는 상자들을 한 줄로 묶는다
                    int best = -1, bestD = int.MaxValue;
                    for (int i = 0; i + 3 < p.Rects.Length; i += 4)
                    {
                        int cy = (p.Rects[i + 1] + p.Rects[i + 3]) / 2, d = Math.Abs(cy - y);
                        if (d < bestD) { bestD = d; best = i; }
                    }
                    if (best >= 0)
                    {
                        int rowC = (p.Rects[best + 1] + p.Rects[best + 3]) / 2, rowH = p.Rects[best + 3] - p.Rects[best + 1];
                        int l = int.MaxValue, t = int.MaxValue, r = int.MinValue, b = int.MinValue;
                        for (int i = 0; i + 3 < p.Rects.Length; i += 4)
                        {
                            int cy = (p.Rects[i + 1] + p.Rects[i + 3]) / 2;
                            if (Math.Abs(cy - rowC) * 10 > Math.Max(rowH, 8) * 6) continue;
                            if (p.Rects[i] < l) l = p.Rects[i]; if (p.Rects[i + 1] < t) t = p.Rects[i + 1]; if (p.Rects[i + 2] > r) r = p.Rects[i + 2]; if (p.Rects[i + 3] > b) b = p.Rects[i + 3];
                        }
                        if (l != int.MaxValue) { p.L = l; p.T = t; p.R = r; p.B = b; }
                    }
                    p.Crop = true;
                }
            }
            if (!p.Crop && p.Text.Length >= 12 && (p.R - p.L) * 100 < p.Text.Length * (p.B - p.T) * 24) p.Crop = true;
        }

        // 진짜 글이 화면의 이 줄보다 길 때: OCR 줄과 맞는 토막만 잘라 쓴다. 맞는 토막이 없으면 false.
        private static bool CropToOcr(SnapLine line, Piece p)
        {
            string fo = Fold(OcrPart(line, Math.Max(line.X, p.L - line.H), Math.Min(line.Right, p.R + line.H)));
            if (fo.Length < 6) return false;
            var map = new List<int>(p.Text.Length);
            var sb = new StringBuilder(p.Text.Length);
            for (int i = 0; i < p.Text.Length; i++)
            {
                string f = Fold(p.Text.Substring(i, 1));
                if (f.Length > 0) { sb.Append(f[0]); map.Add(i); }
            }
            string fu = sb.ToString();
            if (fu.Length == 0) return false;
            int s, e;
            int d = SubstringMatch(fo, fu, out s, out e);
            if (d * 100 > fo.Length * 30 || e <= s) return false;
            int a = map[s], b = map[e - 1] + 1;
            string t = p.Text;
            // 낱말 중간에서 잘렸으면 한두 글자 넓혀 낱말 경계에 맞춘다(OCR 이 줄 끝 글자를 놓친 경우)
            for (int k = 1; k <= 2 && a - k >= 0; k++)
            {
                if (char.IsWhiteSpace(t[a - k])) break;
                if (a - k == 0 || char.IsWhiteSpace(t[a - k - 1])) { a -= k; break; }
            }
            for (int k = 1; k <= 2 && b + k <= t.Length; k++)
            {
                if (char.IsWhiteSpace(t[b + k - 1])) break;
                if (b + k == t.Length || char.IsWhiteSpace(t[b + k])) { b += k; break; }
            }
            while (a < b && char.IsWhiteSpace(t[a])) a++;
            while (b > a && char.IsWhiteSpace(t[b - 1])) b--;
            if (b <= a) return false;
            p.Full = t; p.CutA = a; p.CutB = b;
            p.Text = t.Substring(a, b - a);
            return true;
        }

        // 번호·숫자 꼴 글인가: "1.1." "12." "3.2" "1,234" "0.5%" 처럼 숫자와 점·쉼표(끝에는 % 도)만으로 된 두 글자 이상
        internal static bool IsNumberToken(string s)
        {
            if (s == null || s.Length < 2 || !char.IsDigit(s[0])) return false;
            int n = s.Length;
            if (s[n - 1] == '%') n--;
            for (int i = 1; i < n; i++)
            {
                if (char.IsDigit(s[i])) continue;
                if ((s[i] != '.' && s[i] != ',') || !char.IsDigit(s[i - 1])) return false;
            }
            return true;
        }

        private static Piece Query(TextPattern tp, int wx, int wy, int x, int y)
        {
            TextPatternRange r;
            try { r = tp.RangeFromPoint(new Point(wx + x, wy + y)); }
            catch { return null; }
            if (r == null) return null;
            try { r.ExpandToEnclosingUnit(TextUnit.Line); Piece p = FromRange(r, wx, wy); Normalize(p, y); return p; }
            catch { return null; }
        }

        // 화면에 고정된 머리띠처럼 겹쳐 있는 곳은, 첫 물음에 아래에 깔린 것을 답하는 일이 있다(브라우저가 정확한 답을 조금 늦게 준비함).
        // 답이 이상하면 같은 자리를 다시 묻는다. 한 화면에서 몇 번까지만.
        private static Piece QueryAgain(TextPattern tp, int wx, int wy, int x, int y, ref int retriesLeft)
        {
            if (retriesLeft <= 0) return null;
            retriesLeft--;
            return AskUntilChanged(tp, wx, wy, x, y, null, RetryWaitMs);
        }

        private static bool SamePiece(Piece a, Piece b)
        {
            if (a == null || b == null) return a == null && b == null;
            return a.L == b.L && a.T == b.T && a.R == b.R && a.IsObject == b.IsObject && a.Text == b.Text;
        }

        // 아주 짧게 기다린다(잠자기는 한 번에 15ms 까지 늘어질 수 있어 쓰지 않는다)
        private static void SpinMs(double ms)
        {
            long until = Stopwatch.GetTimestamp() + (long)(ms * Stopwatch.Frequency / 1000.0);
            while (Stopwatch.GetTimestamp() < until) Thread.SpinWait(40);
        }

        // 같은 자리를 답이 바뀔 때까지 이어서 묻는다. 브라우저는 첫 물음에 어림 답(아래 깔린 것일 수 있음)을 주고
        // 정확한 답을 보통 2~4ms 뒤에 준비한다. 정해 둔 시간(waitMs)까지 바뀌지 않으면 마지막 답을 그대로 돌려준다.
        private static Piece AskUntilChanged(TextPattern tp, int wx, int wy, int x, int y, Piece first, int waitMs)
        {
            long until = Stopwatch.GetTimestamp() + (long)waitMs * Stopwatch.Frequency / 1000;
            while (true)
            {
                SpinMs(1.0);
                Piece last = Query(tp, wx, wy, x, y);
                if (!SamePiece(last, first) || Stopwatch.GetTimestamp() >= until) return last;
            }
        }

        // 그 글 상자에 잉크가 맞게 있는가. 상자 바로 옆에 잉크가 붙어 있으면, 그 자리에 다른 것(다른 글·그림)이 따로 있다고 프로그램이 말할 때만 인정한다.
        private static bool InkOk(LumMap lum, TextPattern tp, int wx, int wy, Piece p, int dl, int dr, bool strictRight, ref int probes)
        {
            if (lum == null) return false;
            bool lb, rb;
            int l = Math.Max(p.L, dl), r = Math.Min(p.R, dr), cy = (p.T + p.B) / 2;
            if (!InkCheck(lum, l, p.T, r, p.B, strictRight, out lb, out rb)) return false;
            if (lb)
            {
                probes++;
                Piece q = Query(tp, wx, wy, l - 3, cy);
                bool other = !(q == null || (q.L == p.L && q.T == p.T && q.Text == p.Text) || q.R > l + 2 || l - 3 < q.L - 2 || cy < q.T - 2 || cy > q.B + 2);
                if (!other && !OwnBoxEdge(p, wx, true)) return false;
            }
            if (rb)
            {
                probes++;
                Piece q = Query(tp, wx, wy, r + 3, cy);
                bool other = !(q == null || (q.L == p.L && q.T == p.T && q.Text == p.Text) || q.L < r - 2 || r + 3 > q.R + 2 || cy < q.T - 2 || cy > q.B + 2);
                if (!other && !OwnBoxEdge(p, wx, false)) return false;
            }
            return true;
        }

        // 그 글을 품은 물체(꼬리표·단추·링크)의 가장자리가 글 상자 바로 바깥에 있는가.
        // 테두리를 두른 꼬리표는 글 바로 옆에 테두리 잉크가 있다: 다른 것이 아니라 '자기 테두리'이므로 인정한다.
        private static bool OwnBoxEdge(Piece p, int wx, bool left)
        {
            if (p == null || p.Range == null) return false;
            try
            {
                AutomationElement el = p.Range.GetEnclosingElement();
                if (el == null) return false;
                Rect er = el.Current.BoundingRectangle;
                if (er.IsEmpty) return false;
                int d = left ? p.L - ((int)Math.Round(er.Left) - wx) : ((int)Math.Round(er.Right) - wx) - p.R;
                return d >= 1 && d <= 7;
            }
            catch { return false; }
        }

        // OCR 이 찾은 잉크 줄(들)이 그 글 상자를 왼쪽 끝부터 오른쪽 끝까지 덮는가. 양옆으로 아이콘·괄호만큼 조금 넘치는 것은 봐준다.
        // OCR 이 그 나라 글자를 읽지 못해 글로는 견줄 수 없을 때, '그 자리에 그만한 글줄이 있다'는 증거로 쓴다.
        private static bool OcrCovers(List<SnapLine> lines, Piece p)
        {
            int h = p.B - p.T, w = p.R - p.L;
            if (h < 6 || w < 8) return false;
            int minX = int.MaxValue, maxX = int.MinValue, sum = 0, slack = h * 2 + 8;
            foreach (SnapLine s in lines)
            {
                int oy = Math.Min(s.Bottom, p.B) - Math.Max(s.Y, p.T);
                if (oy * 2 < Math.Min(s.H, h)) continue;
                int ox = Math.Min(s.Right, p.R) - Math.Max(s.X, p.L);
                if (ox <= 0) continue;
                if (s.X < minX) minX = s.X;
                if (s.Right > maxX) maxX = s.Right;
                sum += ox;
            }
            if (minX == int.MaxValue) return false;
            int tolR = Math.Max(10, w * 20 / 100);
            return minX >= p.L - slack && minX <= p.L + 8 && maxX <= p.R + slack && maxX >= p.R - tolR && sum * 100 >= w * 60;
        }

        // 그 조각 바로 다음 줄
        private static Piece NextLine(Piece from, int wx, int wy, int y)
        {
            if (from == null || from.Range == null) return null;
            try
            {
                TextPatternRange r = from.Range.Clone();
                if (r.Move(TextUnit.Line, 1) == 0) return null;
                r.ExpandToEnclosingUnit(TextUnit.Line);
                Piece p = FromRange(r, wx, wy);
                Normalize(p, y);
                return p;
            }
            catch { return null; }
        }

        // 글자 자리 idx 를 가까운 낱말 경계로 옮긴다(앞뒤 두 글자 안에서)
        private static int SnapToWord(string s, int idx, bool wordStart)
        {
            if (idx <= 0) return 0;
            if (idx >= s.Length) return s.Length;
            int[] deltas = { 0, -1, 1, -2, 2 };
            for (int i = 0; i < deltas.Length; i++)
            {
                int j = idx + deltas[i];
                if (j <= 0) return 0;
                if (j >= s.Length) return s.Length;
                if (wordStart ? char.IsWhiteSpace(s[j - 1]) : char.IsWhiteSpace(s[j])) return j;
            }
            return idx;
        }

        private static string OcrPart(SnapLine line, int x1, int x2)
        {
            // 줄 글자가 같은 너비라고 치고, 가로 구간 [x1,x2) 에 드는 글자를 고른다
            string s = line.Text;
            if (s.Length == 0 || line.W <= 0) return "";
            int a = (int)Math.Floor((double)(x1 - line.X) * s.Length / line.W);
            int b = (int)Math.Ceiling((double)(x2 - line.X) * s.Length / line.W);
            if (a < 0) a = 0; if (b > s.Length) b = s.Length;
            if (b <= a) return "";
            return s.Substring(a, b - a);
        }

        private static int AlnumCount(string s)
        {
            int n = 0;
            for (int i = 0; i < s.Length; i++) if (char.IsLetterOrDigit(s[i])) n++;
            return n;
        }

        private static bool Similar(string ocrPart, string ocrWhole, string uia)
        {
            string fu = Fold(uia), fp = Fold(ocrPart), fw = Fold(ocrWhole);
            if (fu.Length == 0) return false;
            if (fu.Length <= 2) return fw == fu || fp == fu;
            // (가) 진짜 글이 OCR 줄 안에 거의 그대로 들어 있다 (OCR 줄에 아이콘 글자 같은 군더더기가 붙은 경우 포함)
            int d1 = SubstringDistance(fu, fw);
            if (d1 * 100 <= fu.Length * 34) return true;
            // (나) OCR 조각이 진짜 글의 한 토막이다 (OCR 이 줄의 일부만 읽은 경우)
            if (fp.Length >= 3)
            {
                int d2 = SubstringDistance(fp, fu);
                if (d2 * 100 <= fp.Length * 30) return true;
            }
            if (fw.Length >= 3 && fw.Length < fu.Length)
            {
                int d3 = SubstringDistance(fw, fu);
                if (d3 * 100 <= fw.Length * 30) return true;
            }
            // (다) 글자·숫자만 놓고 견준다 (OCR 줄에 아이콘·각주 기호를 잘못 읽은 군더더기가 섞인 경우)
            string au = AlnumOnly(fu), aw = AlnumOnly(fw);
            if (au.Length >= 4 && aw.Length >= 4)
            {
                int d4 = SubstringDistance(au, aw);
                if (d4 * 100 <= au.Length * 25) return true;
            }
            return false;
        }

        // OCR 이 읽은 글과 프로그램이 말한 글이 서로 어긋나는가(같은 자리의 글일 수 없다): 둘 다 영문·숫자인데 닮은 데가 거의 없다.
        // 표의 숫자 자리에 밑에 깔린 메뉴 글이 나오는 경우를 막는다. 진짜 글이 한글·한자·가나면 따지지 않는다
        // (OCR 이 그 글자를 못 읽어 영문·숫자 쓰레기 글을 내는 것이라 어긋남이 아니다).
        internal static bool Contradicts(string ocr, string uia)
        {
            string a = AlnumOnly(Fold(ocr)), b = AlnumOnly(Fold(uia));
            if (a.Length == 0 || b.Length == 0) return false;
            int asciiA = 0, asciiB = 0;
            for (int i = 0; i < a.Length; i++) if (a[i] < 128) asciiA++;
            for (int i = 0; i < b.Length; i++) if (b[i] < 128) asciiB++;
            if (a.Length >= 4 && b.Length >= 4 && asciiA * 100 >= a.Length * 80 && asciiB * 100 >= b.Length * 80)
            {
                string s = a.Length <= b.Length ? a : b, l = a.Length <= b.Length ? b : a;
                if (SubstringDistance(s, l) * 100 >= s.Length * 75) return true;
            }
            return false;
        }

        private static string AlnumOnly(string s)
        {
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++) if (char.IsLetterOrDigit(s[i])) sb.Append(s[i]);
            return sb.ToString();
        }

        // 밝기 표에서 문서 영역만 잘라 낸다
        internal static LumMap CropLum(LumMap full, int x0, int y0, int x1, int y1)
        {
            if (full == null) return null;
            x0 = Math.Max(full.X0, x0); y0 = Math.Max(full.Y0, y0); x1 = Math.Min(full.X0 + full.W, x1); y1 = Math.Min(full.Y0 + full.H, y1);
            int w = x1 - x0, h = y1 - y0;
            if (w < 8 || h < 8) return null;
            if (w == full.W && h == full.H) return full;
            var map = new LumMap(); map.V = new byte[w * h]; map.X0 = x0; map.Y0 = y0; map.W = w; map.H = h;
            for (int y = 0; y < h; y++) Buffer.BlockCopy(full.V, (y0 - full.Y0 + y) * full.W + (x0 - full.X0), map.V, y * w, w);
            return map;
        }

        private static List<SnapLine> Core(IntPtr hwnd, int wx, int wy, List<SnapLine> ocr, LumMap full, int budgetMs, CancellationToken cancel)
        {
            var results = new List<SnapLine>();
            var sw = Stopwatch.StartNew();
            Rect docRect;
            TextPattern tp = null;
            AutomationElement docEl = null;
            try { tp = FindPattern(hwnd, out docRect, out docEl); } catch { docRect = Rect.Empty; }
            if (tp == null || docRect.IsEmpty) { LastStat = "문서 없음"; return null; }
            long tHuge = sw.ElapsedMilliseconds;
            if (HugeTextDoc(docEl)) { MarkSlow(hwnd); LastStat = "긴 글 한 덩어리 문서: 묻지 않음"; return null; }
            tHuge = sw.ElapsedMilliseconds - tHuge;
            long tFind = sw.ElapsedMilliseconds;
            int dl = (int)docRect.Left - wx, dt = (int)docRect.Top - wy, dr = (int)docRect.Right - wx, db = (int)docRect.Bottom - wy;
            var emitted = new Dictionary<string, SnapLine>(StringComparer.Ordinal);
            var ranges = new List<Piece>();
            var pendingLines = new List<SnapLine>();
            var pendingPieces = new List<Piece>();
            int absorbed = 0, icons = 0, inkTrusted = 0, overlapDrop = 0;
            var emLines = new List<SnapLine>(); var emRatio = new List<int>();
            var cropRuns = new Dictionary<string, CropRun>(StringComparer.Ordinal);
            int probes = 0, snapped = 0, kept = 0, left = 0, skipped = 0;
            var skippedLines = new List<SnapLine>();   // 시간이 모자라 묻지 못하고 OCR 글 그대로 둔 줄
            LumMap lum = null; bool lumTried = false;
            int retriesLeft = 8, lineRetriesLeft = 40, retried = 0, contradicted = 0;
            var retryLines = new List<SnapLine>(); int retryFront = 0;
            int offRetriesLeft = 30, offChanged = 0, offSame = 0;
            int lineAsks = 0, slowAsks = 0;
            var order = new List<SnapLine>(ocr);
            order.Sort(delegate(SnapLine a, SnapLine b) { int c = a.Y.CompareTo(b.Y); return c != 0 ? c : a.X.CompareTo(b.X); });
            foreach (SnapLine line in order)
            {
                int cx = line.X + line.W / 2, cy = line.Y + line.H / 2;
                if (line.Skip || cx < dl || cx > dr || cy < dt || cy > db || line.W < 4 || line.H < 4) { results.Add(line); continue; }
                if (cancel.IsCancellationRequested) return null;
                if (sw.ElapsedMilliseconds > budgetMs) { results.Add(line); skippedLines.Add(line); skipped++; continue; }
                bool emptyAnswer = false, nextTried = false, offTried = false;
                var pieces = new List<Piece>();
                Piece iconHit = null;
                StringBuilder tr = Trace != null ? new StringBuilder("줄 [" + line.Text + "] @" + line.X + "," + line.Y + " " + line.W + "x" + line.H) : null;
                int cursor = line.X, fails = 0, dups = 0;
                int stepIn = Math.Max(2, Math.Min(5, line.W / 3));
                while (cursor < line.Right - 3 && pieces.Count < 24 && fails < 6 && dups < 24 && sw.ElapsedMilliseconds <= budgetMs + 100)
                {
                    int px = Math.Min(line.Right - 1, cursor + stepIn);
                    probes++;
                    long askedAt = sw.ElapsedMilliseconds;
                    Piece p = Query(tp, wx, wy, px, cy);
                    // 글 한 덩어리가 수십만 자인 문서는 물음 한 번에 몇 초씩 걸리고 그동안 브라우저도 멈춘다: 바로 그만두고 그 문서는 한동안 묻지 않는다
                    if (sw.ElapsedMilliseconds - askedAt > SlowQueryMs) { MarkSlow(hwnd); LastStat = "느린 문서(물음 한 번에 " + (sw.ElapsedMilliseconds - askedAt) + "ms): 한동안 묻지 않음"; return null; }
                    // 줄이 많은 글 한 덩어리(작은 글 파일, 큰 코드 상자)는 물음마다 수십 ms 가 걸려, 한도를 다 써도 몇 줄밖에 못 묻고 그동안 브라우저만 바쁘다.
                    // 느린 물음이 네 번 나오고 그때까지 물음의 절반 이상이 느리면 그만두고, 그 문서는 한동안 묻지 않는다.
                    lineAsks++;
                    if (sw.ElapsedMilliseconds - askedAt >= SlowishQueryMs) slowAsks++;
                    if (slowAsks >= 4 && slowAsks * 2 >= lineAsks) { MarkSlow(hwnd); LastStat = "느린 문서(물음 " + lineAsks + "번 가운데 " + slowAsks + "번이 " + SlowishQueryMs + "ms 이상): 한동안 묻지 않음"; return null; }
                    // 받은 글의 상자가 물어본 자리를 품지 않는다: 아래 깔린 것(넓은 표 밑의 숨은 메뉴 따위)을 어림으로 답했을 수 있다.
                    // 그 줄에서 처음 한 번, 답이 바뀔 때까지 같은 자리를 이어서 묻는다(보통 2~4ms).
                    // 한 화면에서 정해 둔 번수까지만. 다시 물어도 그 자리를 품는 답이 안 나오는 일이 잦으면(헛물음이 넷 이상이고 성공의 두 배를 넘음) 이 화면에서는 그만둔다.
                    if (p != null && !p.IsObject && !offTried && offRetriesLeft > 0 &&
                        (px < p.L - 6 || px > p.R + 6 || Math.Min(p.B, line.Bottom) - Math.Max(p.T, line.Y) <= 0))
                    {
                        offTried = true; offRetriesLeft--; retried++; probes++;
                        Piece again = AskUntilChanged(tp, wx, wy, px, cy, p, RetryQuickMs);
                        bool nowOn = again != null && !again.IsObject && px >= again.L - 6 && px <= again.R + 6 &&
                                     Math.Min(again.B, line.Bottom) - Math.Max(again.T, line.Y) > 0;
                        if (nowOn) { p = again; offChanged++; }
                        else if (++offSame >= 4 && offChanged * 2 < offSame) offRetriesLeft = 0;
                    }
                    if (p == null && pieces.Count == 0) emptyAnswer = true;
                    if (p != null && p.IsObject && px > p.R + 2 && !nextTried)
                    {
                        // 글 없는 작은 토막 바로 뒤에서 줄이 새로 시작하는 경우(한 줄이 둘로 나뉘어 있음): 그다음 줄이 이 자리를 덮는지 본다
                        nextTried = true; probes++;
                        Piece q = NextLine(p, wx, wy, cy);
                        if (q != null && !q.IsObject && px >= q.L - 6 && px <= q.R + 6) p = q;
                    }
                    bool ok = p != null, dup = false;
                    if (ok && p.IsObject) { if (px >= p.L - 2 && px <= p.R + 2 && cy >= p.T - 2 && cy <= p.B + 2) iconHit = p; ok = false; }
                    if (ok)
                    {
                        int ov = Math.Min(p.B, line.Bottom) - Math.Max(p.T, line.Y);
                        if (ov * 2 < Math.Min(p.B - p.T, line.H)) ok = false;           // 세로로 안 겹침: 다른 줄을 집어 옴
                        if (px < p.L - 6 || px > p.R + 6) ok = false;                 // 물어본 자리가 그 글 상자 밖
                        if (p.B - p.T > line.H * 3 + 12) ok = false;                  // 너무 큰 상자(여러 줄 덩어리)
                    }
                    if (p != null && pieces.Count > 0 && pieces[pieces.Count - 1].L == p.L && pieces[pieces.Count - 1].T == p.T && pieces[pieces.Count - 1].Text == p.Text) { ok = false; dup = true; }
                    if (tr != null) tr.Append("\n   물음 x=" + px + " → " + Tr(p) + (ok ? "" : " (버림)"));
                    // 같은 글이 또 나온 것(칸 사이 빈 곳을 물음)은 실패로 세지 않는다: 칸이 많은 표 머리줄도 끝까지 묻는다
                    if (!ok) { if (dup) dups++; else fails++; cursor += Math.Max(12, line.H); continue; }
                    pieces.Add(p);
                    cursor = Math.Max(cursor + stepIn, p.R + Math.Max(4, line.H / 3));
                    // 남은 꼬리가 좁고 글자·숫자가 없으면(아이콘을 기호로 읽은 것) 더 묻지 않는다
                    if (line.Right - cursor < line.H * 3 / 2 && AlnumCount(OcrPart(line, p.R + 1, line.Right)) == 0) break;
                }
                // 줄의 오른쪽 끝까지 닿지 못했으면(가운데가 넓게 빈 줄) 오른쪽 끝에서 한 번 더 물어본다
                {
                    int maxR = line.X;
                    for (int i = 0; i < pieces.Count; i++) if (pieces[i].R > maxR) maxR = pieces[i].R;
                    if (pieces.Count > 0 && maxR < line.Right - line.H * 2)
                    {
                        probes++;
                        Piece p = Query(tp, wx, wy, line.Right - stepIn, cy);
                        if (p != null && !p.IsObject && p.L > maxR - 4 && line.Right - stepIn >= p.L - 6 && line.Right - stepIn <= p.R + 6 &&
                            (Math.Min(p.B, line.Bottom) - Math.Max(p.T, line.Y)) * 2 >= Math.Min(p.B - p.T, line.H) && p.B - p.T <= line.H * 3 + 12)
                            pieces.Add(p);
                    }
                }
                // 그림(아이콘) 자리에서 읽힌 글: 작은 그림 안에 통째로 들어 있으면 아이콘을 글자로 잘못 읽은 것이므로 버린다
                if (iconHit != null && pieces.Count == 0)
                {
                    if (iconHit.L - 3 <= line.X && line.Right <= iconHit.R + 3 && Math.Max(iconHit.R - iconHit.L, iconHit.B - iconHit.T) <= 30) { icons++; if (tr != null) Trace.Add(tr + "\n   ⇒ 아이콘으로 보고 버림"); continue; }
                }
                // 조각마다 '믿을 만한가' 판정
                var good = new List<Piece>();
                bool anySimilar = false;
                bool[] sim = new bool[pieces.Count];
                for (int i = 0; i < pieces.Count; i++)
                {
                    Piece p = pieces[i];
                    if (p.Crop)
                    {
                        // 화면의 이 줄보다 긴 글: OCR 줄과 맞는 토막만 잘라 쓴다. 못 찾으면 이 조각은 믿지 않는다.
                        sim[i] = CropToOcr(line, p);
                        if (!sim[i]) p.Bad = true; else if (Fold(p.Text).Length >= 3) anySimilar = true;
                        continue;
                    }
                    string part = OcrPart(line, Math.Max(line.X, p.L - line.H), Math.Min(line.Right, p.R + line.H));
                    sim[i] = WidthPlausible(line, p) && Similar(part, line.Text, p.Text);
                    if (sim[i] && Fold(p.Text).Length >= 3) anySimilar = true;
                }
                bool tiles = false;
                if (pieces.Count >= 1)
                {
                    int minL = int.MaxValue, maxR = int.MinValue, sum = 0;
                    for (int i = 0; i < pieces.Count; i++) { if (pieces[i].L < minL) minL = pieces[i].L; if (pieces[i].R > maxR) maxR = pieces[i].R; sum += Math.Min(pieces[i].R, line.Right) - Math.Max(pieces[i].L, line.X); }
                    var one = new Piece(); one.L = minL; one.R = maxR; one.T = pieces[0].T; one.B = pieces[0].B; one.Text = pieces[0].Text;
                    tiles = (SameExtent(line, one) && (pieces.Count == 1 || sum * 100 >= line.W * 60)) || (pieces.Count >= 3 && sum * 100 >= line.W * 50);
                }
                int contraAtLine = contradicted;
                for (int i = 0; i < pieces.Count; i++)
                {
                    // 한 줄 안에서 글이 맞는 조각이 하나라도 있으면 같은 줄의 나머지 조각도 믿는다. 하나도 없으면 자리·크기가 꼭 맞을 때만.
                    if (pieces[i].Bad) continue;
                    if (sim[i]) { good.Add(pieces[i]); continue; }
                    if (!WidthPlausible(line, pieces[i])) continue;
                    // 글이 안 맞는 조각은 (1) 이 OCR 줄 자리에 있는 것이어야 하고(옆 칸의 것이 딸려 온 게 아님)
                    // (2) OCR 이 읽은 글과 서로 어긋나지 않아야 한다(영문·숫자끼리 닮은 데가 없음 = 밑에 깔린 다른 글).
                    {
                        Piece c = pieces[i];
                        int ovl = Math.Min(c.R, line.Right) - Math.Max(c.L, line.X);
                        if (ovl * 2 < Math.Min(c.R - c.L, line.W)) continue;
                        if (Contradicts(OcrPart(line, Math.Max(line.X, c.L - line.H), Math.Min(line.Right, c.R + line.H)), c.Text)) { contradicted++; continue; }
                    }
                    if (anySimilar || tiles) good.Add(pieces[i]);
                    else
                    {
                        // 글도 자리도 OCR 과 안 맞지만 그 글 상자에 잉크가 딱 맞게 그려져 있으면 믿는다(OCR 이 줄의 일부만, 그것도 틀리게 읽은 경우)
                        Piece q = pieces[i];
                        if (!lumTried) { lumTried = true; lum = CropLum(full, dl, dt, dr, db); }
                        if (lum != null && q.B - q.T <= line.H * 2 + 8 && InkOk(lum, tp, wx, wy, q, dl, dr, true, ref probes)) { q.ByInk = true; good.Add(q); inkTrusted++; }
                        else if (lum != null && q.B - q.T <= line.H * 2 + 8 && OcrCovers(order, q))
                        {
                            // 옆에 아이콘·괄호가 붙어 있어 '딱 맞게'는 아니지만, OCR 이 찾은 잉크 줄이 그 글 상자를 끝에서 끝까지 덮고 상자 안에도 잉크가 맞게 있다
                            bool lb2, rb2;
                            if (InkCheck(lum, Math.Max(q.L, dl), q.T, Math.Min(q.R, dr), q.B, true, out lb2, out rb2)) { q.ByInk = true; good.Add(q); inkTrusted++; }
                        }
                    }
                }
                if (tr != null)
                {
                    tr.Append("\n   판정: 글 맞음");
                    for (int i = 0; i < sim.Length; i++) tr.Append(sim[i] ? " O" : " X");
                    tr.Append(" · 하나라도 맞음 " + anySimilar + " · 자리 맞음 " + tiles + " · 믿는 조각 " + good.Count + "/" + pieces.Count);
                    Trace.Add(tr.ToString());
                }
                if (good.Count == 0)
                {
                    // 글은 안 비슷해도, 이 줄이 통째로 어떤 진짜 줄 안에 들어 있으면 나중에 그 줄에 합친다
                    Piece inside = null;
                    for (int i = 0; i < pieces.Count; i++)
                        if (pieces[i].L - 4 <= line.X && line.Right <= pieces[i].R + 4) inside = pieces[i];
                    if (inside != null) { pendingLines.Add(line); pendingPieces.Add(inside); }
                    else
                    {
                        results.Add(line); kept++;
                        // 받은 답이 비었거나 글·잉크 어느 것과도 맞지 않는다: 시간이 남으면 맨 뒤에 한 번 더 물어본다
                        // (답이 비었거나 OCR 글과 어긋난 줄은 아래 깔린 것을 답했을 가능성이 커서 먼저 다시 묻는다)
                        if (iconHit == null && (pieces.Count > 0 || emptyAnswer))
                        {
                            if (emptyAnswer || contradicted > contraAtLine) retryLines.Insert(retryFront++, line);
                            else retryLines.Add(line);
                        }
                    }
                    continue;
                }
                string foldLine = Fold(line.Text);
                for (int i = 0; i < good.Count; i++)
                {
                    Piece p = good[i];
                    // 가로 자리: 진짜 줄이 OCR 줄보다 조금만 넓으면(여백) OCR 자리, 많이 넓으면(OCR 이 덜 읽음) 진짜 줄 자리
                    int pad = Math.Max(8, line.H);
                    int x1 = (line.X - p.L <= pad) ? Math.Max(p.L, line.X) : p.L;
                    int x2 = (p.R - line.Right <= pad) ? Math.Min(p.R, line.Right) : p.R;
                    if (good.Count > 1) { x1 = Math.Max(p.L, Math.Min(x1, p.R)); x2 = Math.Min(p.R, Math.Max(x2, p.L)); if (p.R - p.L <= line.W) { x1 = p.L; x2 = p.R; } }
                    if (x2 - x1 < 4) { x1 = p.L; x2 = p.R; }
                    // OCR 이 이 줄의 글자를 두 자 넘게 덜 읽었으면(끝 낱말을 놓침) 진짜 줄 자리를 쓴다
                    if (good.Count == 1 && !p.Crop && Fold(p.Text).Length >= foldLine.Length + 2) { x1 = p.L; x2 = p.R; }
                    x1 = Math.Max(x1, dl); x2 = Math.Min(x2, dr);
                    // 세로 자리: OCR 줄과 진짜 줄이 잘 겹치면 겹친 곳(잉크에 꼭 맞음), 아니면 진짜 줄 자리
                    int y1 = Math.Max(line.Y, p.T), y2 = Math.Min(line.Bottom, p.B);
                    if ((y2 - y1) * 10 < (p.B - p.T) * 6) { y1 = p.T; y2 = p.B; }
                    if (p.ByInk) { x1 = Math.Max(p.L, dl); x2 = Math.Min(p.R, dr); y1 = p.T; y2 = p.B; }   // 잉크로 확인한 글은 그 글 상자 그대로
                    if (p.Crop) { x1 = Math.Max(Math.Max(p.L, line.X - 2), dl); x2 = Math.Min(Math.Min(p.R, line.Right + 2), dr); if (x2 - x1 < 4) { x1 = Math.Max(p.L, dl); x2 = Math.Min(p.R, dr); } }   // 잘라 쓴 글은 OCR 줄 자리
                    string key = KeyOf(p);
                    SnapLine prev;
                    if (emitted.TryGetValue(key, out prev))
                    {
                        int nx = Math.Min(prev.X, x1), nr = Math.Max(prev.Right, x2), ny = Math.Min(prev.Y, y1), nb = Math.Max(prev.Bottom, y2);
                        prev.X = nx; prev.W = nr - nx; prev.Y = ny; prev.H = nb - ny;
                    }
                    else
                    {
                        // 이미 낸 진짜 줄과 자리가 겹치는가.
                        // (가) 한쪽이 다른 쪽 안에 들어 있고 글도 그 안에 들어 있다: 같은 줄을 다른 데서 끊어 읽은 것 → 긴 쪽만 남긴다.
                        // (나) 서로 엇갈려 겹친다: 한쪽은 화면에 안 보이는 글(읽어 주기용 이름표) → OCR 글과 더 잘 맞는 쪽만 남긴다.
                        // 잘라 쓴 글: 같은 진짜 줄의 다른 토막을 이미 냈으면(OCR 이 한 줄을 띄엄띄엄 읽음) 사이 글까지 이어서 한 줄로 만든다.
                        // 이어 붙인 글자 수가 그 너비에 견주어 너무 많으면(숨은 글이 사이에 낌) 붙이지 않는다.
                        string ckey = (p.Crop && p.Full != null) ? p.Full + "|" + (p.L / 4) + "|" + (p.T / 4) : null;
                        CropRun run;
                        if (ckey != null && cropRuns.TryGetValue(ckey, out run))
                        {
                            int na = Math.Min(run.A, p.CutA), nb = Math.Max(run.B, p.CutB);
                            int ux = Math.Min(run.Line.X, x1), ur = Math.Max(run.Line.Right, x2);
                            int chars = run.Chars + (p.CutB - p.CutA), widths = run.Widths + (x2 - x1);
                            if (widths > 0 && (long)(nb - na) * widths * 10 <= (long)(ur - ux) * chars * 13 + 30L * widths)
                            {
                                int uy = Math.Min(run.Line.Y, y1), ub = Math.Max(run.Line.Bottom, y2);
                                run.A = na; run.B = nb; run.Chars = chars; run.Widths = widths;
                                run.Line.Text = p.Full.Substring(na, nb - na);
                                run.Line.X = ux; run.Line.W = ur - ux; run.Line.Y = uy; run.Line.H = ub - uy;
                                emitted[key] = run.Line; absorbed++;
                                if (Trace != null) Trace.Add("   이어 붙임 ⇒ [" + run.Line.Text + "]");
                                continue;
                            }
                        }
                        string fnew = Fold(p.Text);
                        int ratio = fnew.Length == 0 ? 100 : SubstringDistance(fnew, foldLine) * 100 / fnew.Length;
                        int hit = -1; bool newWins = false, union = false;
                        for (int e = 0; e < emLines.Count && hit < 0; e++)
                        {
                            SnapLine o = emLines[e];
                            int ox = Math.Min(o.Right, x2) - Math.Max(o.X, x1), oy = Math.Min(o.Bottom, y2) - Math.Max(o.Y, y1);
                            if (ox < 12 || ox * 100 < Math.Min(o.W, x2 - x1) * 30 || oy * 2 <= Math.Min(o.H, y2 - y1)) continue;
                            string fold0 = Fold(o.Text);
                            bool newIn = x1 >= o.X - 3 && x2 <= o.Right + 3, oldIn = o.X >= x1 - 3 && o.Right <= x2 + 3;
                            if (newIn && fold0.IndexOf(fnew, StringComparison.Ordinal) >= 0) { hit = e; newWins = false; }
                            else if (oldIn && fnew.IndexOf(fold0, StringComparison.Ordinal) >= 0) { hit = e; newWins = true; union = true; }
                            else if ((x1 < o.X - 5 && x2 < o.Right - 5) || (x1 > o.X + 5 && x2 > o.Right + 5)) { hit = e; newWins = ratio < emRatio[e]; }
                        }
                        if (hit >= 0)
                        {
                            SnapLine o = emLines[hit];
                            if (Trace != null) Trace.Add("   겹침: [" + p.Text + "] ↔ [" + o.Text + "] ⇒ " + (newWins ? "앞의 것으로 바꿈" : "뒤의 것을 버림"));
                            overlapDrop++;
                            if (!newWins) continue;
                            int nx = x1, nr = x2, ny = y1, nb = y2;
                            if (union) { nx = Math.Min(o.X, x1); nr = Math.Max(o.Right, x2); ny = Math.Min(o.Y, y1); nb = Math.Max(o.Bottom, y2); }
                            o.Text = p.Text; o.X = nx; o.W = nr - nx; o.Y = ny; o.H = nb - ny;
                            emRatio[hit] = ratio; emitted[key] = o; ranges.Add(p);
                            continue;
                        }
                        var sl = new SnapLine(p.Text, x1, y1, x2 - x1, y2 - y1, 1);
                        results.Add(sl); emitted[key] = sl; snapped++; ranges.Add(p);
                        emLines.Add(sl); emRatio.Add(ratio);
                        if (ckey != null && !cropRuns.ContainsKey(ckey))
                        {
                            var cr = new CropRun(); cr.Line = sl; cr.A = p.CutA; cr.B = p.CutB; cr.Chars = p.CutB - p.CutA; cr.Widths = x2 - x1;
                            cropRuns[ckey] = cr;
                        }
                    }
                }
                // OCR 줄에서 진짜 글과 짝지어지지 않은 나머지 글: 글자가 꽤 있고 진짜 글이 없는 자리면 OCR 글 그대로 남긴다(그림 속 글·입력칸 글)
                string ocrText = line.Text;
                var fo2 = new StringBuilder(); var map = new List<int>();
                for (int i = 0; i < ocrText.Length; i++) { string f1 = Fold(ocrText.Substring(i, 1)); if (f1.Length > 0) { fo2.Append(f1[0]); map.Add(i); } }
                string fold2 = fo2.ToString();
                bool[] used = new bool[ocrText.Length];
                bool[] textHit = new bool[good.Count];
                for (int i = 0; i < good.Count; i++)
                {
                    string fpiece = Fold(good[i].Text);
                    if (fpiece.Length == 0 || fold2.Length == 0) continue;
                    int ms, me;
                    int dd = SubstringMatch(fpiece, fold2, out ms, out me);
                    if (dd * 100 <= fpiece.Length * 45 && me > ms)
                    {
                        for (int k = map[ms]; k <= map[me - 1]; k++) used[k] = true;
                        textHit[i] = true;
                    }
                }
                // 자리로도 표시한다: 진짜 글 조각이 덮는 가로 구간의 OCR 글자는 그 조각으로 바뀐 것이다
                // (OCR 이 한 줄을 둘로 나눠 읽었을 때 같은 글이 두 번 남는 것을 막는다)
                // 글 맞대기로 이미 짝을 찾은 조각은 건너뛴다(자리는 어림이라 조각 바로 앞의 번호 "1." 까지 지워 버릴 수 있다)
                for (int i = 0; i < good.Count && ocrText.Length > 0 && line.W > 0; i++)
                {
                    if (textHit[i]) continue;
                    int ol = Math.Max(good[i].L, line.X), orr = Math.Min(good[i].R, line.Right);
                    if (orr <= ol) continue;
                    int a = SnapToWord(ocrText, (int)Math.Floor((double)(ol - line.X) * ocrText.Length / line.W), true);
                    int b = SnapToWord(ocrText, (int)Math.Ceiling((double)(orr - line.X) * ocrText.Length / line.W), false);
                    for (int k = Math.Max(0, a); k < b && k < used.Length; k++) used[k] = true;
                }
                // 남는 글의 세로 자리는 같은 줄의 진짜 글 조각에 맞춘다(OCR 줄 상자가 위아래로 넉넉하게 잡힌 경우)
                int leftY1 = line.Y, leftY2 = line.Bottom;
                {
                    int gt = int.MaxValue, gb = int.MinValue;
                    for (int i = 0; i < good.Count; i++) { if (good[i].T < gt) gt = good[i].T; if (good[i].B > gb) gb = good[i].B; }
                    gt = Math.Max(gt, line.Y); gb = Math.Min(gb, line.Bottom);
                    if (gb - gt >= 6) { leftY1 = gt; leftY2 = gb; }
                }
                int runStart = -1;
                for (int i = 0; i <= ocrText.Length; i++)
                {
                    bool free = i < ocrText.Length && !used[i];
                    if (free && runStart < 0) runStart = i;
                    if (!free && runStart >= 0)
                    {
                        string rest = ocrText.Substring(runStart, i - runStart).Trim();
                        int rx1 = line.X + (int)((long)runStart * line.W / ocrText.Length), rx2 = line.X + (int)((long)i * line.W / ocrText.Length);
                        bool overlapsPiece = false;
                        int covered = 0;
                        for (int k = 0; k < pieces.Count && !overlapsPiece; k++)
                        {
                            int ov = Math.Min(pieces[k].R, rx2) - Math.Max(pieces[k].L, rx1);
                            if (ov > 0) covered += ov;
                            if (ov * 2 > rx2 - rx1 || covered * 2 > rx2 - rx1) overlapsPiece = true;
                        }
                        // 글자가 꽤 있는 글(그림 속 글·입력칸 글)이나 번호 꼴 글("1.1." 처럼 프로그램이 따로 알려 주지 않는 번호)만 남긴다
                        if (!overlapsPiece && ((AlnumCount(rest) >= 4 && rx2 - rx1 >= line.H) || (IsNumberToken(rest) && rx2 - rx1 >= 6))) { results.Add(new SnapLine(rest, rx1, leftY1, rx2 - rx1, leftY2 - leftY1, 2)); left++; }
                        runStart = -1;
                    }
                }
            }
            // 미뤄 둔 줄: 그 줄을 품은 진짜 줄이 이미 나왔으면 버리고(같은 줄의 토막), 아니면 OCR 글 그대로 둔다
            for (int i = 0; i < pendingLines.Count; i++)
            {
                SnapLine host;
                if (emitted.TryGetValue(KeyOf(pendingPieces[i]), out host))
                {
                    SnapLine pl = pendingLines[i];
                    int nx = Math.Min(host.X, pl.X), nr = Math.Max(host.Right, pl.Right);
                    host.X = nx; host.W = nr - nx; absorbed++;
                }
                else { results.Add(pendingLines[i]); kept++; retryLines.Add(pendingLines[i]); }
            }
            long tSnap = sw.ElapsedMilliseconds;
            int recovered = 0, moves = 0, blobAsked = 0, byNeighbor = 0;
            int blobOffLeft = 24, blobOffChanged = 0, blobOffSame = 0;
            int nearLeft = 24, nearFound = 0;
            long tInkMap = 0;
            if (RecoverMissed && sw.ElapsedMilliseconds < budgetMs)
            {
                var have = new List<SnapLine>(results);
                // 묻기가 일찍 끝난 화면(글은 적고 도표·아이콘이 많은 화면)은 남은 시간의 절반까지 놓친 글 찾기에 쓴다
                long recoverUntil = sw.ElapsedMilliseconds + Math.Max(RecoverBudgetMs, (budgetMs - sw.ElapsedMilliseconds) / 2);
                if (!lumTried) { lumTried = true; lum = CropLum(full, dl, dt, dr, db); }
                // OCR 이 놓친 글 찾기 (1): 잉크는 있는데 읽은 줄이 없는 자리마다 그 자리의 진짜 글을 물어본다.
                // 받은 글의 상자에 잉크가 딱 맞게 있을 때만 넣는다(아이콘·그림·가려진 글은 걸러짐).
                if (lum != null)
                {
                    var knownRects = new List<Rectangle>(have.Count);
                    foreach (SnapLine k in have) knownRects.Add(new Rectangle(k.X, k.Y, k.W, k.H));
                    long tb = sw.ElapsedMilliseconds;
                    List<Rectangle> blobs = FindInkBlobs(lum, knownRects);
                    tInkMap = sw.ElapsedMilliseconds - tb;
                    // (덩어리는 위에서 아래로, 왼쪽에서 오른쪽으로 묻는다. 브라우저의 어림 답은 직전에 물은 자리에 영향을 받으므로 순서를 바꾸지 않는다)
                    foreach (Rectangle bl in blobs)
                    {
                        if (blobAsked >= 160 || sw.ElapsedMilliseconds > budgetMs || sw.ElapsedMilliseconds > recoverUntil || cancel.IsCancellationRequested) break;
                        var todo = new List<int[]>();
                        int inX = Math.Max(2, Math.Min(6, bl.Width / 3));
                        todo.Add(new int[] { bl.X + inX, bl.Y + Math.Min(bl.Height / 2, 9), 0 });
                        for (int k = 0; k < todo.Count && k < 6; k++)
                        {
                            int px = todo[k][0], py = todo[k][1];
                            if (px >= bl.Right || py >= bl.Bottom) continue;
                            blobAsked++; probes++;
                            Piece p = Query(tp, wx, wy, px, py);
                            if (p == null && retriesLeft > 0) { retried++; p = QueryAgain(tp, wx, wy, px, py, ref retriesLeft); }
                            // 답이 물어본 자리를 품지 않으면 브라우저의 어림 답일 수 있다(직전에 물은 자리의 글이 다시 나옴).
                            // 글줄처럼 가로로 긴 덩어리에 한해 답이 바뀔 때까지 잠깐 다시 묻는다. 바뀌지 않는 일이 잦은 화면에서는 그만둔다.
                            if (p != null && !p.IsObject && blobOffLeft > 0 && bl.Width >= 24 && bl.Width * 2 >= bl.Height * 3 &&
                                (px < p.L - 6 || px > p.R + 6 || py < p.T - 4 || py > p.B + 4))
                            {
                                blobOffLeft--; retried++; probes++;
                                Piece again = AskUntilChanged(tp, wx, wy, px, py, p, RetryQuickMs);
                                if (!SamePiece(again, p)) { p = again; blobOffChanged++; }
                                else if (++blobOffSame >= 4 && blobOffChanged * 2 < blobOffSame) blobOffLeft = 0;
                            }
                            bool ok = p != null && !p.IsObject && !p.Crop, near = false;
                            if (ok)
                            {
                                int ph = p.B - p.T;
                                ok = ph >= 9 && ph <= 80 && p.R - p.L >= 4 && AlnumCount(p.Text) >= 1 && p.T >= dt && p.B <= db && p.R > dl && p.L < dr;
                                // 글자 수에 견주어 상자가 너무 넓으면 그 글이 아니다(큰 단추 자리에 "S" 한 글자만 알려 주는 경우)
                                if (ok && p.R - p.L > Fold(p.Text).Length * ph * 2 + 8) ok = false;
                                int bx = Math.Min(p.R, bl.Right) - Math.Max(p.L, bl.X), by = Math.Min(p.B, bl.Bottom) - Math.Max(p.T, bl.Y);
                                if (ok && (bx <= 0 || by * 2 < Math.Min(ph, bl.Height)))
                                {
                                    // 답이 덩어리와 겹치지 않아도 바로 곁의 글이면 후보로 둔다(도표의 이름표: 글이 테두리·화살표와 한 덩어리로 묶여 글 자리의 덩어리가 따로 안 잡힘)
                                    int gdx = Math.Max(0, Math.Max(p.L - bl.Right, bl.X - p.R)), gdy = Math.Max(0, Math.Max(p.T - bl.Bottom, bl.Y - p.B));
                                    near = nearLeft > 0 && gdx <= 48 && gdy <= 32;
                                    if (!near) ok = false;
                                }
                                if (ok && emitted.ContainsKey(KeyOf(p))) ok = false;
                                for (int q = 0; q < have.Count && ok; q++)
                                {
                                    SnapLine h = have[q];
                                    int ovx = Math.Min(h.Right, p.R) - Math.Max(h.X, p.L), ovy = Math.Min(h.Bottom, p.B) - Math.Max(h.Y, p.T);
                                    // 아는 줄과 가로로 조금만(좁은 쪽 너비의 4분의 1 이하) 걸치면 같은 글이 아니다(옆 줄의 상자가 넘쳐 들어온 것, OCR 이 테두리를 글로 잘못 읽은 것)
                                    if (ovx * 4 > Math.Min(h.W, p.R - p.L) && ovy * 2 >= Math.Min(h.H, ph)) ok = false;
                                }
                                if (ok && !InkOk(lum, tp, wx, wy, p, dl, dr, false, ref probes)) ok = false;
                                // 곁의 글은 그 글 자리를 다시 물어, 같은 답이 잠깐 동안 이어질 때만 믿는다(어림 답·가려진 글 거르기)
                                if (ok && near)
                                {
                                    nearLeft--; probes++;
                                    int qx = p.L + Math.Max(2, Math.Min(6, (p.R - p.L) / 3)), qy = (p.T + p.B) / 2;
                                    if (SamePiece(AskUntilChanged(tp, wx, wy, qx, qy, p, RetryQuickMs), p)) nearFound++; else ok = false;
                                }
                            }
                            if (Trace != null) Trace.Add("잉크 덩어리 @" + bl.X + "," + bl.Y + " " + bl.Width + "x" + bl.Height + " 물음 " + px + "," + py + " → " + Tr(p) + (ok ? (near ? " ⇒ 찾아 넣음(곁의 글)" : " ⇒ 찾아 넣음") : " (버림)"));
                            if (!ok)
                            {
                                // 오른쪽으로 이어 찾는 중에 방금 찾은 글이 또 나오면(두 글 사이 빈 곳을 물음) 조금 더 오른쪽에서 다시 묻는다
                                if (todo[k][2] == 1 && p != null && !p.IsObject && emitted.ContainsKey(KeyOf(p)) && px + 10 < bl.Right - 2) todo.Add(new int[] { px + 10, py, 1 });
                                // 덩어리가 작은 그림(아이콘·표식)으로 시작하면 그 그림 바로 오른쪽에서 다시 묻는다(그림 뒤에 놓친 글이 이어진다)
                                else if (p != null && p.IsObject && p.R - p.L <= 48 && p.L <= px + 2 && p.R >= px - 8 && bl.Right - p.R >= Math.Max(12, bl.Height))
                                    todo.Add(new int[] { Math.Max(px + 4, p.R + Math.Max(4, bl.Height / 2)), py, todo[k][2] });
                                // 그림에 딸린 숨은 이름표(높이가 낮은 작은 상자가 물은 자리 왼쪽에서 끝남)가 답으로 오면 조금 더 오른쪽을 묻는다
                                else if (p != null && !p.IsObject && p.B - p.T < 12 && p.R - p.L <= 48 && p.R <= px + 2 && bl.Right - px >= Math.Max(12, bl.Height))
                                    todo.Add(new int[] { px + Math.Max(4, bl.Height / 2), py, todo[k][2] });
                                continue;
                            }
                            var s = new SnapLine(p.Text, Math.Max(p.L, dl), p.T, Math.Min(p.R, dr) - Math.Max(p.L, dl), p.B - p.T, 3);
                            results.Add(s); have.Add(s); emitted[KeyOf(p)] = s; ranges.Add(p); recovered++;
                            if (near) continue;   // 곁의 글은 이 덩어리 안의 글이 아니므로 덩어리 안을 이어 찾지 않는다
                            if (bl.Right - p.R > 14) todo.Add(new int[] { p.R + Math.Max(6, (p.B - p.T) / 2), (p.T + p.B) / 2, 1 });
                            if (todo[k][2] == 0 && bl.Bottom - p.B > 9) todo.Add(new int[] { bl.X + inX, p.B + Math.Min(9, (bl.Bottom - p.B) / 2), 0 });
                        }
                    }
                }
                // 다시 묻기(시간이 남을 때만): 답이 비었거나 글·잉크와 맞지 않아 OCR 글 그대로 둔 줄.
                // 화면에 고정된 머리띠처럼 겹쳐 있는 곳은 첫 물음에 아래 깔린 것을 답할 수 있으므로, 한 번 물어 두고 답이 바뀔 때까지 같은 자리를 다시 묻는다.
                // 두 바퀴: 먼저 모든 줄을 짧게 기다리며 묻고(대부분 여기서 바뀐다), 시간이 남으면 안 바뀐 줄만 길게 기다리며 한 번 더 묻는다.
                for (int pass = 0; pass < 2; pass++)
                for (int i = 0; i < retryLines.Count && lineRetriesLeft > 0 && sw.ElapsedMilliseconds + 25 < budgetMs && !cancel.IsCancellationRequested; i++)
                {
                    SnapLine line = retryLines[i];
                    if (line == null) continue;
                    int px = Math.Min(line.Right - 1, line.X + Math.Max(2, Math.Min(5, line.W / 3))), cy = line.Y + line.H / 2;
                    lineRetriesLeft--; retried++; probes += 2;
                    Piece p = AskUntilChanged(tp, wx, wy, px, cy, Query(tp, wx, wy, px, cy), pass == 0 ? RetryQuickMs : RetryWaitMs);
                    bool ok = p != null && !p.IsObject && px >= p.L - 6 && px <= p.R + 6 && p.B - p.T <= line.H * 3 + 12 &&
                              (Math.Min(p.B, line.Bottom) - Math.Max(p.T, line.Y)) * 2 >= Math.Min(p.B - p.T, line.H) &&
                              !emitted.ContainsKey(KeyOf(p)) && WidthPlausible(line, p);
                    if (ok && p.Crop) ok = CropToOcr(line, p);
                    else if (ok && !Similar(line.Text, line.Text, p.Text)) ok = lum != null && !Contradicts(line.Text, p.Text) && InkOk(lum, tp, wx, wy, p, dl, dr, true, ref probes);
                    if (Trace != null) Trace.Add("다시 물음: 줄 [" + line.Text + "] @" + line.X + "," + line.Y + " → " + Tr(p) + (ok ? " ⇒ 바꿈" : " (그대로)"));
                    if (!ok || !results.Remove(line)) continue;
                    have.Remove(line); retryLines[i] = null;
                    var sl = new SnapLine(p.Text, Math.Max(p.L, dl), p.T, Math.Min(p.R, dr) - Math.Max(p.L, dl), p.B - p.T, 1);
                    results.Add(sl); have.Add(sl); emitted[KeyOf(p)] = sl; ranges.Add(p); kept--; snapped++;
                }
                // OCR 이 놓친 글 찾기 (2): 찾아낸 진짜 줄의 바로 앞줄·뒷줄을 물어봐서, 화면 안에 있는데 아직 없는 줄이면 넣는다
                int neighborMs = lum == null ? RecoverBudgetMs : NeighborBudgetMs;
                recoverUntil = Math.Min(recoverUntil, sw.ElapsedMilliseconds + neighborMs);
                if (neighborMs <= 0) recoverUntil = -1;
                for (int i = 0; i < ranges.Count && sw.ElapsedMilliseconds <= budgetMs && sw.ElapsedMilliseconds <= recoverUntil; i++)
                {
                    for (int dir = -1; dir <= 1; dir += 2)
                    {
                        try
                        {
                            TextPatternRange r = ranges[i].Range.Clone();
                            for (int hop = 0; hop < 2; hop++)
                            {
                                moves++;
                                if (r.Move(TextUnit.Line, dir) == 0) break;
                                r.ExpandToEnclosingUnit(TextUnit.Line);
                                Piece p = FromRange(r, wx, wy);
                                if (Trace != null) Trace.Add("놓친 줄 찾기: " + Tr(ranges[i]) + (dir < 0 ? " 앞 " : " 뒤 ") + (hop + 1) + " → " + Tr(p));
                                if (p == null || p.IsObject) continue;
                                int pcx = (p.L + p.R) / 2, pcy = (p.T + p.B) / 2;
                                if (pcx < dl || pcx > dr || pcy < dt || pcy > db || p.T < dt || p.B > db) break;
                                if (p.B - p.T > 80 || p.R - p.L < 4) break;
                                if (p.B - p.T < Math.Max(9, (ranges[i].B - ranges[i].T) * 6 / 10)) continue;   // 화면 끝에 걸려 잘린 줄
                                bool known = false;
                                for (int k = 0; k < have.Count && !known; k++)
                                {
                                    SnapLine h = have[k];
                                    int ovx = Math.Min(h.Right, p.R) - Math.Max(h.X, p.L), ovy = Math.Min(h.Bottom, p.B) - Math.Max(h.Y, p.T);
                                    if (ovx > 0 && ovy * 2 >= Math.Min(h.H, p.B - p.T)) known = true;
                                }
                                if (known) break;
                                if (AlnumCount(p.Text) < 1) continue;
                                // 화면에 그 글의 잉크가 없으면 숨은 글·가려진 글이다
                                if (lum == null || !InkOk(lum, tp, wx, wy, p, dl, dr, false, ref probes)) continue;
                                var s = new SnapLine(p.Text, Math.Max(p.L, dl), p.T, Math.Min(p.R, dr) - Math.Max(p.L, dl), p.B - p.T, 3);
                                results.Add(s); have.Add(s); recovered++; byNeighbor++;
                                if (Trace != null) Trace.Add("   ⇒ 찾아 넣음 " + Tr(p));
                            }
                        }
                        catch { }
                    }
                }
            }
            if (cancel.IsCancellationRequested) return null;
            // 묻지 못한 줄이 이미 진짜 글로 바뀐 줄(같은 줄의 다른 조각을 물어 얻은 글) 안에 들어 있으면 버린다.
            //  - 한 줄을 여러 조각으로 읽는 엔진에서는 뒤 조각의 답이 줄 전체를 덮는데, 앞 조각이 그대로 남아 같은 글이 두 번 나왔다.
            if (skippedLines.Count > 0)
            {
                var dup = new HashSet<SnapLine>();
                foreach (SnapLine sl in skippedLines)
                {
                    string fs = Fold(sl.Text);
                    if (fs.Length < 4) continue;
                    foreach (SnapLine o in results)
                    {
                        if (o.Kind != 1 || ReferenceEquals(o, sl)) continue;
                        int ox = Math.Min(o.Right, sl.Right) - Math.Max(o.X, sl.X), oy = Math.Min(o.Bottom, sl.Bottom) - Math.Max(o.Y, sl.Y);
                        if (ox * 10 < sl.W * 7 || oy * 2 <= Math.Min(o.H, sl.H)) continue;
                        string fo = Fold(o.Text);
                        if (fo.Length < fs.Length || SubstringDistance(fs, fo) * 5 > fs.Length) continue;
                        dup.Add(sl);
                        if (Trace != null) Trace.Add("   묻지 못한 줄이 바뀐 줄 안에 있음: [" + sl.Text + "] ⊂ [" + o.Text + "] ⇒ 버림");
                        break;
                    }
                }
                if (dup.Count > 0) { results.RemoveAll(x => dup.Contains(x)); overlapDrop += dup.Count; }
            }
            LastStat = "찾기 " + tFind + "ms(머리 훑기 " + tHuge + "ms) 묻기 " + (tSnap - tFind) + "ms 놓친 줄 " + (sw.ElapsedMilliseconds - tSnap) + "ms · 물음 " + probes + " 바꿈 " + snapped + " 그대로 " + kept + " 남김 " + left + " 못 물음 " + skipped + " 찾아 넣음 " + recovered + "(이웃 " + byNeighbor + ") 합침 " + absorbed + " 겹쳐 버림 " + overlapDrop + " 어긋남 " + contradicted + " 아이콘 " + icons + " 잉크로 믿음 " + inkTrusted + " 잉크 자리 물음 " + blobAsked + " 곁의 글 " + nearFound + " 다시 물음 " + retried + " (잉크 지도 " + tInkMap + "ms)";
            return results;
        }
    }
}
