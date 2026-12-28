using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;

namespace Lumi
{
    // Extracts exact UI control text and bounding boxes via Windows UI Automation (zero OCR error).
    // Combines root UIA tree walking (WPF/WinUI/UWP) with EnumChildWindows seeding (Win32/WinForms/Electron/Chrome)
    // so child-HWND frameworks are covered reliably within a strict time and node budget.
    internal static class UiAutomationReader
    {
        // 화면 글자 읽기(OCR, FHD 약 0.7~1.5초)와 동시에 돌므로, 그보다 짧으면 전체 시간은 늘지 않는다.
        // 무거운 웹 페이지(GitHub 등)에서 메뉴 링크까지 닿도록 넉넉히 둔다.
        private const int MaxBudgetMs = 420;
        private const int MaxVisitedNodes = 900;
        private const int MaxDepth = 16;
        private const int MaxExtractedLines = 300;
        private const int MaxChildWindows = 128;
        internal static string LastDiagnostic = "";
        // 마지막으로 읽은 창에서 찾은 '웹 페이지 본문(Document)' 자리 (창 안 좌표). 브라우저 탭·주소창을 번역에서 빼는 데 씀.
        internal static Rectangle LastDocumentBounds = Rectangle.Empty;

        internal static void Warmup()
        {
            try
            {
                AutomationElement desktop = AutomationElement.RootElement;
                if (desktop != null)
                {
                    string ignored = desktop.Current.Name;
                }
            }
            catch { }
        }

        private sealed class QueueNode
        {
            internal readonly AutomationElement Element;
            internal readonly int Depth;
            internal readonly Rectangle ClipRect;

            internal QueueNode(AutomationElement element, int depth, Rectangle clipRect)
            {
                Element = element;
                Depth = depth;
                ClipRect = clipRect;
            }
        }

        // v6.0.4 응답하지 않는 창에 물으면 첫 물음 하나가 몇십 초씩 걸리고 도중에 멈출 수도 없다.
        //  그래서 글자 읽기(OCR)가 끝난 뒤에는 LateWaitMs 까지만 더 기다리고, 앞의 물음이 아직 묶여 있는 창에는 새로 묻지 않는다.
        internal const int LateWaitMs = 1200;
        private const int MaxReadsPerWindow = 2;    // 화면이 바뀌어 막 그만두려는 앞의 읽기 하나는 봐준다
        private static readonly Dictionary<IntPtr, int> readsRunning = new Dictionary<IntPtr, int>();

        // 뒤에서 읽기 시작한다. 물을 수 없는 창이면 결과가 null 이다.
        internal static Task<List<DetectedLine>> Start(IntPtr window, Rectangle windowBounds, CancellationToken cancel)
        {
            bool hung = Native.IsHungAppWindow(window);
            lock (readsRunning)
            {
                int before;
                readsRunning.TryGetValue(window, out before);
                if (hung || before >= MaxReadsPerWindow) return Task.FromResult<List<DetectedLine>>(null);
                readsRunning[window] = before + 1;
            }
            return Task.Run(delegate
            {
                try { return Read(window, windowBounds, cancel); }
                finally
                {
                    lock (readsRunning)
                    {
                        int left = readsRunning[window] - 1;
                        if (left > 0) readsRunning[window] = left; else readsRunning.Remove(window);
                    }
                }
            });
        }

        internal static List<DetectedLine> Read(IntPtr targetWindow, Rectangle windowBounds, CancellationToken cancel)
        {
            var results = new List<DetectedLine>();
            LastDiagnostic = "";
            Rectangle documentBounds = Rectangle.Empty;
            if (targetWindow == IntPtr.Zero || windowBounds.Width < 24 || windowBounds.Height < 24 || cancel.IsCancellationRequested)
                return results;

            var stopwatch = new Stopwatch();
            try
            {
                var cache = new CacheRequest();
                cache.Add(AutomationElement.NameProperty);
                cache.Add(AutomationElement.BoundingRectangleProperty);
                cache.Add(AutomationElement.ControlTypeProperty);
                cache.Add(AutomationElement.IsOffscreenProperty);
                cache.Add(AutomationElement.ClassNameProperty);
                cache.Add(AutomationElement.RuntimeIdProperty);
                cache.TreeScope = TreeScope.Element;
                cache.TreeFilter = Automation.ControlViewCondition;

                TreeWalker walker = TreeWalker.ControlViewWalker;
                using (cache.Activate())
                {
                    AutomationElement root = AutomationElement.FromHandle(targetWindow);
                    if (root == null) return results;
                    // Start traversal budget after FromHandle so one-time UIA COM cold-start does not starve the first scan.
                    stopwatch.Start();

                    var screen = new Rectangle(System.Drawing.Point.Empty, windowBounds.Size);
                    long maxArea = (long)windowBounds.Width * windowBounds.Height * 35 / 100;
                    var queue = new Queue<QueueNode>();
                    var seenIds = new HashSet<string>(StringComparer.Ordinal);

                    EnqueueUnique(queue, seenIds, root, 0, screen);

                    // Seed visible child HWNDs directly so Win32/WinForms/Electron/Chrome sub-HWNDs are never skipped by UIA2.
                    List<IntPtr> childHwnds = Native.EnumVisibleChildWindows(targetWindow, MaxChildWindows);
                    for (int i = 0; i < childHwnds.Count; i++)
                    {
                        if (cancel.IsCancellationRequested || stopwatch.ElapsedMilliseconds >= MaxBudgetMs) break;
                        try
                        {
                            AutomationElement childRoot = AutomationElement.FromHandle(childHwnds[i]);
                            if (childRoot != null) EnqueueUnique(queue, seenIds, childRoot, 1, screen);
                        }
                        catch { }
                    }

                    int visited = 0;
                    while (queue.Count > 0 && visited < MaxVisitedNodes && results.Count < MaxExtractedLines)
                    {
                        if (cancel.IsCancellationRequested) break;
                        QueueNode node = queue.Dequeue();
                        visited++;

                        AutomationElement el = node.Element;
                        ControlType type;
                        string className;
                        bool offscreen;
                        string name;
                        Rect rawRect;
                        try
                        {
                            type = el.Cached.ControlType;
                            className = el.Cached.ClassName ?? "";
                            offscreen = el.Cached.IsOffscreen;
                            name = el.Cached.Name ?? "";
                            rawRect = el.Cached.BoundingRectangle;
                        }
                        catch { continue; }

                        if (offscreen) continue;
                        if (ShouldSkipSubtree(type, className)) continue;

                        Rectangle rawLocal = ToLocalRect(rawRect, windowBounds, screen);
                        Rectangle childClip = node.ClipRect;
                        // Clip all browser Document descendants strictly to the Document viewport so scrolled-off DOM text
                        // NEVER leaks upward onto Chrome's bookmarks/address/tab bar.
                        if (type == ControlType.Document && rawLocal.Width >= 120 && rawLocal.Height >= 120)
                        {
                            Rectangle intersectedDoc = Rectangle.Intersect(childClip, rawLocal);
                            if (intersectedDoc.Width >= 120 && intersectedDoc.Height >= 120)
                            {
                                childClip = intersectedDoc;
                                if ((long)intersectedDoc.Width * intersectedDoc.Height > (long)documentBounds.Width * documentBounds.Height)
                                    documentBounds = intersectedDoc;
                            }
                        }

                        Rectangle area = Rectangle.Intersect(rawLocal, childClip);
                        bool clippedOut = !rawLocal.IsEmpty && (area.Height * 2 < rawLocal.Height || area.Width * 2 < rawLocal.Width);
                        if (!clippedOut && node.Depth > 0 && area.Width >= 8 && area.Height >= 8 &&
                            (long)area.Width * area.Height <= maxArea)
                        {
                            if (IsLeafTextControl(type))
                            {
                                bool added = TryAddControl(results, type, name, area);
                                if (type == ControlType.Text || type == ControlType.Hyperlink ||
                                    type == ControlType.CheckBox || type == ControlType.RadioButton ||
                                    (added && (type == ControlType.Button || type == ControlType.MenuItem ||
                                     type == ControlType.TabItem || type == ControlType.HeaderItem ||
                                     type == ControlType.SplitButton)))
                                    continue;
                            }
                        }

                        if (node.Depth >= MaxDepth || stopwatch.ElapsedMilliseconds >= MaxBudgetMs) continue;

                        AutomationElement child = null;
                        try { child = walker.GetFirstChild(el, cache); }
                        catch { continue; }

                        if (child == null)
                        {
                            int maxFallbackH = windowBounds.Height >= 1500 ? 144 : 72;
                            if (!clippedOut && node.Depth > 0 && IsContainerWithFallbackName(type) &&
                                area.Width >= 8 && area.Height >= 8 && area.Height <= maxFallbackH &&
                                (long)area.Width * area.Height <= maxArea)
                            {
                                TryAddControl(results, type, name, area);
                            }
                            continue;
                        }

                        int childCount = 0;
                        while (child != null && childCount < 80)
                        {
                            EnqueueUnique(queue, seenIds, child, node.Depth + 1, childClip);
                            childCount++;
                            if (stopwatch.ElapsedMilliseconds >= MaxBudgetMs) break;
                            try { child = walker.GetNextSibling(child, cache); }
                            catch { break; }
                        }
                    }

                    LastDiagnostic = string.Format("ms={0},vis={1},childHwnds={2}",
                        stopwatch.ElapsedMilliseconds, visited, childHwnds.Count);
                    // 이미 그만둔 읽기(다른 창으로 옮겨 감)가 늦게 끝나며 지금 창의 값을 덮지 않게 한다
                    if (!cancel.IsCancellationRequested) LastDocumentBounds = documentBounds;
                }
            }
            catch (Exception error)
            {
                LastDiagnostic = "err:" + error.GetType().Name + ":" + error.Message;
                Debug.WriteLine("UIA read skipped: " + error.Message);
            }
            // Rejoin word-by-word or inline-<span> DOM text nodes on the same horizontal row back into full lines.
            return TextFilters.MergeSameRowFragments(results);
        }

        private static void EnqueueUnique(Queue<QueueNode> queue, HashSet<string> seenIds, AutomationElement el, int depth, Rectangle clipRect)
        {
            try
            {
                int[] rid = el.GetCachedPropertyValue(AutomationElement.RuntimeIdProperty, true) as int[];
                if (rid != null && rid.Length > 0)
                {
                    string key = string.Join(".", rid);
                    if (!seenIds.Add(key)) return;
                }
            }
            catch { }
            queue.Enqueue(new QueueNode(el, depth, clipRect));
        }

        private static bool ShouldSkipSubtree(ControlType type, string className)
        {
            if (type == ControlType.Edit || type == ControlType.ScrollBar || type == ControlType.Thumb ||
                type == ControlType.Slider || type == ControlType.ProgressBar || type == ControlType.Separator ||
                type == ControlType.TitleBar)
                return true;
            if (!string.IsNullOrEmpty(className))
            {
                string lower = className.ToLowerInvariant();
                if (lower.Contains("monaco") || lower.Contains("scintilla") || lower.Contains("richedit") ||
                    lower.Contains("codeeditor") || lower.Contains("terminal"))
                    return true;
            }
            return false;
        }

        private static bool IsLeafTextControl(ControlType type)
        {
            return type == ControlType.Button || type == ControlType.Hyperlink ||
                type == ControlType.MenuItem || type == ControlType.TabItem ||
                type == ControlType.Text || type == ControlType.CheckBox ||
                type == ControlType.RadioButton || type == ControlType.HeaderItem ||
                type == ControlType.SplitButton;
        }

        private static bool IsContainerWithFallbackName(ControlType type)
        {
            return type == ControlType.ListItem || type == ControlType.TreeItem || type == ControlType.DataItem;
        }

        private static bool IsStandaloneUiControl(ControlType type)
        {
            return type == ControlType.Button || type == ControlType.MenuItem ||
                type == ControlType.TabItem || type == ControlType.CheckBox ||
                type == ControlType.RadioButton || type == ControlType.HeaderItem ||
                type == ControlType.SplitButton || type == ControlType.ListItem ||
                type == ControlType.TreeItem || type == ControlType.DataItem;
        }

        private static bool TryAddControl(List<DetectedLine> results, ControlType type, string rawName, Rectangle area)
        {
            if (string.IsNullOrWhiteSpace(rawName)) return false;
            string text = rawName.Replace('\r', ' ').Replace('\n', ' ').Trim();
            bool standalone = IsStandaloneUiControl(type);
            if (text.Length == 0 || text.Length > 260) return false;
            // Standalone controls must be real 2+ char English labels; inline Text/Hyperlink nodes may temporarily
            // keep 1-char tokens ("a", "I", "<", "=", "(") so MergeSameRowFragments reconstructs full sentences/code.
            if (standalone)
            {
                if (text.Length < 2 || !TextFilters.Words.IsMatch(text)) return false;
            }
            else if (text.Length == 1)
            {
                char c = text[0];
                bool inlineChar = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') ||
                    c == '(' || c == ')' || c == '[' || c == ']' || c == '=' || c == '<' || c == '>' ||
                    c == ':' || c == ';' || c == ',' || c == '.' || c == '$' || c == '-' || c == '—' || c == '–';
                if (!inlineChar) return false;
            }

            Rectangle adjusted = AdjustControlArea(type, area);
            if (adjusted.Width < 3 || adjusted.Height < 8) return false;
            if (standalone && adjusted.Width < 8) return false;

            for (int i = 0; i < results.Count; i++)
            {
                if (TextFilters.SharesTextArea(results[i].Area, adjusted) &&
                    Rectangle.Intersect(results[i].Area, adjusted).Width * 2 >= Math.Min(results[i].Area.Width, adjusted.Width))
                    return true;
            }

            int estimatedLines = (adjusted.Height >= 40 && text.Length >= 16)
                ? Math.Min(6, Math.Max(2, (int)Math.Round(adjusted.Height / 22.0)))
                : 1;
            results.Add(new DetectedLine(text, adjusted, 98f, estimatedLines, true, standalone));
            return true;
        }

        private static Rectangle AdjustControlArea(ControlType type, Rectangle area)
        {
            if (type == ControlType.CheckBox || type == ControlType.RadioButton)
            {
                int box = Math.Min(area.Height + 2, Math.Max(18, area.Width / 4));
                if (area.Width > box + 12)
                    return new Rectangle(area.X + box, area.Y + 1, area.Width - box - 1, Math.Max(8, area.Height - 2));
            }
            else if (type == ControlType.Button || type == ControlType.SplitButton)
            {
                if (area.Width > 14 && area.Height > 12)
                    return new Rectangle(area.X + 2, area.Y + 2, area.Width - 4, area.Height - 4);
            }
            return area;
        }

        private static Rectangle ToLocalRect(Rect rect, Rectangle windowBounds, Rectangle screen)
        {
            if (rect.IsEmpty || double.IsNaN(rect.Left) || double.IsInfinity(rect.Left) ||
                double.IsNaN(rect.Width) || double.IsInfinity(rect.Width) ||
                rect.Width <= 0 || rect.Height <= 0)
                return Rectangle.Empty;

            int left = (int)Math.Round(rect.Left) - windowBounds.Left;
            int top = (int)Math.Round(rect.Top) - windowBounds.Top;
            int right = (int)Math.Round(rect.Right) - windowBounds.Left;
            int bottom = (int)Math.Round(rect.Bottom) - windowBounds.Top;
            if (right <= left || bottom <= top) return Rectangle.Empty;
            return Rectangle.Intersect(screen, Rectangle.FromLTRB(left, top, right, bottom));
        }
    }
}
