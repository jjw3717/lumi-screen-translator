using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace Lumi
{
    // v6.0.4 에서 고친 문제가 되살아나지 않는지 보는 점검. SelfTest.Run 이 맨 끝에 부른다.
    //  점검 하나가 오류로 멈춰도 나머지는 그대로 돈다. 인터넷은 쓰지 않는다(외부 번역기 점검은 이 PC 안의 가짜 서버로 한다).
    internal static class SelfTestFixes
    {
        // 점검 하나에서 나온 잘못과 참고 값
        private sealed class Findings
        {
            internal readonly List<string> Wrong = new List<string>();
            internal readonly List<string> Notes = new List<string>();
            internal void Expect(bool ok, string what) { if (!ok) Wrong.Add(what); }
            internal void Note(string format, params object[] args) { Notes.Add(string.Format(format, args)); }

            // 보기마다 돌려 보고 기대와 다른 것을 적는다. 기대가 null 이면 '손대지 않음'이 맞는 답이다
            internal void Each(string[,] cases, Func<string, string> run)
            {
                for (int i = 0; i < cases.GetLength(0); i++)
                {
                    string got = run(cases[i, 0]);
                    if (got != cases[i, 1]) Wrong.Add("'" + cases[i, 0] + "' → " + (got ?? "(없음)") + " (맞는 답: " + (cases[i, 1] ?? "없음") + ")");
                }
            }

            internal void All(string what, string[] texts, Func<string, bool> right)
            {
                foreach (string text in texts) if (!right(text)) Wrong.Add(what + ": '" + text + "'");
            }
        }

        internal static void Run(string appDirectory, string tempDataDir, Action<string, bool, string> check)
        {
            Action<string, Action<Findings>> step = delegate(string name, Action<Findings> body)
            {
                var f = new Findings();
                try { body(f); }
                catch (Exception error) { f.Wrong.Add("오류: " + error); }
                check(name, f.Wrong.Count == 0, string.Join(", ", f.Notes.Concat(f.Wrong).ToArray()));
            };

            string data = Path.Combine(tempDataDir, "fixes");
            Directory.CreateDirectory(data);
            OcrTextFixer.Init(Path.Combine(appDirectory, "engine"));
            OcrWords.Init(appDirectory, data);

            step("Small Change Timing (still 0.3s, unchanged text waits longer, moving areas, watched areas, clock wrap)", Timing);
            step("Small Change Reading (highlight and selection keep the text, new digits and vanished text do not)", ReadingChange);
            step("Finding Where Text Is Typed (letters added key by key, messages and buttons beside it are not)", Typed);
            step("Small Change on a Settled Screen (one line re-translated, highlight ignored, digits updated, vanished line removed)", f => OnScreen(appDirectory, data, f));
            step("Typing Detection (one shortcut key is not typing, paste is, Enter ends it)", Typing);
            step("Excluded Apps Are Blanked in Captures (visible part only, light and dark surroundings)", Excluded);
            step("Dense Screens (over 320 labels kept, over 120 lines translated in one pass)", f => Dense(appDirectory, data, f));
            step("External AI (long texts in small requests, cancel does not pause it, server error falls back)", f => External(appDirectory, data, f));
            step("Claude Settings (current models, same-family fallback, effort, time limit, 8 connections)", Claude);
            step("Start-up Failure Tells the Real Cause (runtime missing, file blocked, not unpacked)", f => StartFailure(data, f));
            step("A Stopped Program Takes Its Children Along", ProcessTree);
            step("PP-OCR Picture Memory (one changed pixel is a new picture)", Pictures);
            step("Labels with Numbers, Dates, Prices and Drawing Titles", f => Labels(appDirectory, data, f));
            step("Buttons and Status Messages (verb + noun, noun + state, compound names left alone)", Buttons);
            step("Name Templates Only for Names, Number Ranges Only for Ranges", Templates);
            step("Translator Slips Repaired (cut endings, category prefix, number spacing, old cache file)", f => Repairs(appDirectory, tempDataDir, f));
            step("Sentences with Links Are Translated, Code Is Not", ProseOrCode);
            step("Lists and Paragraphs (drawn bullets split items, dot stays uncovered, paragraph tail is no label)", Bullets);
            step("Tables, Marks and Tags as Drawn (values stay in their column, first letters and numbers kept, indents kept)", f => Drawn(appDirectory, data, f));
            step("Glossary Conditions, Numbered Terms and User Override", f => Terms(appDirectory, tempDataDir, f));
            step("Reading Differences That Matter (saved/unsaved, C++/C, currency, names)", Differences);
            step("Misread Marks Repaired (list numbers, detail marks, leading I, units, leader lines, tall boxes)", Marks);
            step("Word Gaps Taken from the Picture (joined and split words repaired, names and code untouched)", Gaps);
            step("Labels Side by Side in One Row Stay Separate, Inline Pieces Stay Joined", SideBySide);
            step("Overlay Layout (tag text fits, number labels keep their size, colored first word is text)", Layout);
            step("Settings Safety (locked file kept as .bak, quick change keeps the custom setup, autostart path)", f => SettingsSafety(tempDataDir, f));
            step("Update Script and Repository Address (brackets and quotes in folder names, personal files kept)", Updating);
            step("Update Package Is Compared with the SHA-256 from GitHub", f => PackageHash(data, f));
            step("Small Windows (status pill hidden while peeking, region hint stays on screen)", SmallWindows);
        }

        // ── 멈춘 화면의 작은 변화 ──

        private static Bitmap Box(int width, int height, Color back, Rectangle spot, Color ink)
        {
            var bmp = new Bitmap(width, height, PixelFormat.Format32bppRgb);
            using (Graphics g = Graphics.FromImage(bmp))
            using (var brush = new SolidBrush(ink))
            {
                g.Clear(back);
                g.FillRectangle(brush, spot);
            }
            return bmp;
        }

        private static void Timing(Findings f)
        {
            var spot = new Rectangle(20, 10, 60, 16);
            var bands = new List<Rectangle> { spot };
            using (Bitmap one = Box(120, 40, Color.White, spot, Color.Navy))
            using (Bitmap two = Box(120, 40, Color.White, spot, Color.Maroon))
            {
                var still = new SmallChangeGate();
                f.Expect(!still.Due(one, bands, 1000) && !still.Due(one, bands, 1250) && still.Due(one, bands, 1300), "멈춘 변화는 0.3초 뒤에 읽는다");
                still.MarkRead(false);
                f.Expect(!still.Due(two, bands, 2000) && !still.Due(two, bands, 2400) && still.Due(two, bands, 2600), "읽어도 그대로였던 자리는 0.6초 기다린다");
                still.MarkRead(true);
                f.Expect(!still.Due(one, bands, 3000) && still.Due(one, bands, 3300), "글이 바뀐 자리는 다시 0.3초");

                var moving = new SmallChangeGate();
                int first = -1;
                for (int t = 0; t <= 3000 && first < 0; t += 100)
                    if (moving.Due((t / 100) % 2 == 0 ? one : two, bands, 5000 + t)) first = t;
                f.Expect(first == 1200, "계속 움직이는 자리는 1.2초 뒤 한 번 (잰 값 " + first + ")");

                var watched = new SmallChangeGate();
                var none = new List<Rectangle>();
                f.Expect(!watched.Due(one, none, 1000, bands) && !watched.Due(one, none, 1400, bands) && watched.Due(one, bands, 1450), "지켜보던 자리는 처음 바뀐 때부터 센다");

                var wrap = new SmallChangeGate(); // 컴퓨터를 25일 넘게 켜 두면 시계가 음수로 넘어간다
                f.Expect(!wrap.Due(one, bands, int.MaxValue - 100) && wrap.Due(one, bands, unchecked(int.MaxValue + 200)), "시계가 한 바퀴 돌 때");
            }

            var screen = new Size(1920, 1040);
            var line = new Rectangle(100, 200, 500, 30);
            f.Expect(LocalTranslator.IsSmallChange(new List<Rectangle> { line }, screen) &&
                !LocalTranslator.IsSmallChange(new List<Rectangle>(), screen) &&
                !LocalTranslator.IsSmallChange(new List<Rectangle> { line, line, line }, screen) &&
                !LocalTranslator.IsSmallChange(new List<Rectangle> { new Rectangle(0, 0, 900, 300) }, screen), "작은 변화의 기준(두 군데까지, 화면의 1.5% 미만)");

            Func<int, int, string, TextPatch> patch = (x, y, text) => new TextPatch(new Rectangle(x, y, 200, 20), text, Color.White);
            var shown = new List<TextPatch> { patch(10, 10, "저장"), patch(10, 60, "취소") };
            f.Expect(LocalTranslator.SamePatches(shown, new List<TextPatch> { patch(12, 61, "취소"), patch(11, 9, "저장") }) &&
                !LocalTranslator.SamePatches(shown, new List<TextPatch> { patch(10, 10, "저장"), patch(10, 60, "닫기") }) &&
                !LocalTranslator.SamePatches(shown, new List<TextPatch> { patch(10, 10, "저장") }), "같은 번역이면 다시 그리지 않는다");
        }

        private static Bitmap TextLine(string text, Color back, Color ink)
        {
            var bmp = new Bitmap(420, 40, PixelFormat.Format32bppRgb);
            using (Graphics g = Graphics.FromImage(bmp))
            using (var font = new Font("Segoe UI", 18f, GraphicsUnit.Pixel))
            using (var brush = new SolidBrush(ink))
            {
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(back);
                g.DrawString(text, font, brush, 10, 8);
            }
            return bmp;
        }

        private static void ReadingChange(Findings f)
        {
            var area = new Rectangle(8, 6, 330, 28);
            using (Bitmap was = TextLine("Backups are kept for 30 days.", Color.White, Color.Black))
            using (Bitmap lit = TextLine("Backups are kept for 30 days.", Color.FromArgb(204, 224, 255), Color.Black))
            using (Bitmap picked = TextLine("Backups are kept for 30 days.", Color.FromArgb(0, 90, 180), Color.White))
            using (Bitmap digits = TextLine("Backups are kept for 45 days.", Color.White, Color.Black))
            using (Bitmap gone = TextLine("", Color.White, Color.Black))
            {
                f.Expect(SmallChangeText.ShapeChanges(was, lit, area).Count == 0, "바탕만 밝아진 줄은 같은 글");
                f.Expect(SmallChangeText.ShapeChanges(was, picked, area).Count == 0, "골라서 색이 뒤집힌 줄은 같은 글");
                List<Rectangle> number = SmallChangeText.ShapeChanges(was, digits, area);
                f.Expect(number.Count == 1 && number[0].Width < 40, "숫자가 바뀐 줄은 다른 글(바뀐 자리는 숫자만)");
                f.Expect(SmallChangeText.ShapeChanges(was, gone, area).Count > 0, "글이 없어진 줄");
                f.Expect(SmallChangeText.LeftStrongBack(picked, was, area) && !SmallChangeText.LeftStrongBack(lit, was, area) && !SmallChangeText.LeftStrongBack(was, picked, area), "짙은 색(고름)이 풀린 줄만 다시 읽는다");
            }
            // 둥근 강조 상자, 테두리, 붙어 있는 두 줄에서 강조가 아랫줄로 옮겨 감, 줄의 일부만 고름, 켜진 단추
            using (Bitmap plain = Menu(-1, 0))
            using (Bitmap round = Menu(0, 1))
            using (Bitmap ring = Menu(1, 2))
            using (Bitmap above = Menu(0, 3))
            using (Bitmap below = Menu(1, 3))
            using (Bitmap part = Menu(0, 4))
            using (Bitmap off = Menu(0, 5))
            using (Bitmap link = Menu(0, 6))
            {
                var all = new Rectangle(0, 0, plain.Width, plain.Height);
                Func<Bitmap, Bitmap, int> shapes = (a, b) => SmallChangeText.Pieces(a, b, all).Sum(p => SmallChangeText.ShapeChanges(a, b, p).Count);
                f.Expect(shapes(plain, round) == 0 && shapes(round, plain) == 0, "둥근 강조 상자는 같은 글");
                f.Expect(shapes(plain, ring) == 0 && shapes(ring, plain) == 0, "테두리만 생긴 줄은 같은 글");
                f.Expect(shapes(above, below) == 0 && shapes(below, above) == 0, "강조가 바로 아랫줄로 옮겨 가도 같은 글");
                f.Expect(shapes(plain, part) == 0 && shapes(part, plain) == 0, "줄의 일부만 골라도 같은 글");
                f.Expect(shapes(plain, link) == 0 && shapes(link, plain) == 0, "밑줄이 그어지고 색이 바뀐 링크는 같은 글");
                f.Expect(SmallChangeText.BecameClear(off, plain, new Rectangle(8, 6, 200, 28)) &&
                    !SmallChangeText.BecameClear(plain, round, new Rectangle(8, 6, 200, 28)), "흐리던 글이 또렷해지면 읽는다");
                f.Expect(SmallChangeText.BackChanged(plain, above, new Rectangle(8, 6, 200, 28)) && !SmallChangeText.BackChanged(plain, round, new Rectangle(8, 6, 200, 28)), "바탕이 크게 바뀐 줄만 번역 색을 맞춘다");
                List<Rectangle> upper = SmallChangeText.LeftStrongRows(above, below, all), lower = SmallChangeText.LeftStrongRows(below, above, all);
                f.Expect(upper.Count == 1 && upper[0].Bottom <= 42 && lower.Count == 1 && lower[0].Top >= 38, "맞닿은 두 줄에서는 고름이 풀린 줄만 다시 읽는다: " + upper.Count + "/" + lower.Count);
            }
            // 옅은 색 바탕(말풍선)은 희게 하고 읽는다
            using (Bitmap tip = TextLine("Ready to install", Color.FromArgb(212, 237, 218), Color.Black))
            {
                bool inverted;
                using (Bitmap clean = ColorControls.PreprocessForOcr(tip, new Rectangle(Point.Empty, tip.Size), tip.Size, out inverted))
                    f.Expect((clean.GetPixel(400, 5).ToArgb() & 0xFFFFFF) == 0xFFFFFF, "옅은 색 바탕이 남음 " + clean.GetPixel(400, 5));
            }
            // 글자가 하나 늘어난 글은 줄 끝이 움직인다. 줄 끝이 그대로면 글자 하나를 잘못 읽은 것이다. 글 옆에서 돌아가는 표시("(¢")는 글이 아니다
            var whole = new Rectangle(0, 0, 420, 40);
            foreach (string[] turn in new[] { new[] { "Queue", "Queued", "Queued" }, new[] { "Queue", "Queue", "Queve" }, new[] { "Loading", "Loading (¢", "Loading (¢" } }) // 있던 글, 지금 그려진 글, 그것을 읽은 글
                using (Bitmap one = TextLine(turn[0], Color.White, Color.Black))
                using (Bitmap two = TextLine(turn[1], Color.White, Color.Black))
                {
                    var known = new List<DetectedLine> { new DetectedLine(turn[0], SmallChangeText.InkIn(one, whole), 96f) };
                    var read = new List<DetectedLine> { new DetectedLine(turn[2], SmallChangeText.InkIn(two, whole), 96f) };
                    List<DetectedLine> screen, sidebar;
                    List<Rectangle> changed;
                    bool other = SmallChangeText.Merge(one, two, new List<Rectangle> { read[0].Area }, known, read, null, null, null, new List<Rectangle>(), out screen, out sidebar, out changed);
                    f.Expect(other == (turn[2] == "Queued"), turn[0] + " → " + turn[2]);
                }
            f.Expect(Capture.IsCaretOrNoise(new Rectangle(0, 0, 2, 18)) && Capture.IsCaretOrNoise(new Rectangle(0, 0, 8, 2)) && !Capture.IsCaretOrNoise(new Rectangle(0, 0, 4, 7)), "깜박이는 커서는 거르고, 작은 숫자의 바뀐 부분은 본다");
            f.Expect(SmallChangeText.SameText("Save changes", "Save changes."), "마침표만 다르게 읽힌 글은 같은 글");
            f.Expect(!SmallChangeText.SameText("Step 3 of 5", "Step 4 of 5"), "숫자가 다른 글");
            f.Expect(!SmallChangeText.SameText("You can save this", "You can't save this"), "뜻이 뒤집힌 글");
            f.Expect(!SmallChangeText.SameText("Build failed", "Build passed") && !SmallChangeText.SameText("Align left", "Align right") &&
                !SmallChangeText.SameText("Order cancelled", "Order confirmed") && !SmallChangeText.SameText("11 new messages", "1 new message") &&
                !SmallChangeText.SameText("Mute", "Unmute") && !SmallChangeText.SameText("Notifications closed", "Notifications opened"), "낱말이 정말 바뀐 글은 다른 글");
            f.Expect(!SmallChangeText.SameText("Send", "Sent") && SmallChangeText.SameText("Settings", "Settlngs"), "한 글자로 뜻이 바뀐 단추(Send → Sent)");
            f.Expect(SmallChangeText.SameText("Improved support for screen readers", "Improyed support for screen readers") &&
                SmallChangeText.SameText("11 files", "1l files"), "글자 하나를 잘못 읽은 글은 같은 글");
        }

        // 붙어 있는 두 줄(높이 40). look: 1 = 둥근 옅은 강조, 2 = 테두리, 3 = 진한 바탕에 흰 글자, 4 = 글의 일부만 고름, 5 = 꺼진 단추처럼 흐린 글, 6 = 밑줄 그은 파란 링크
        private static Bitmap Menu(int row, int look)
        {
            string[] texts = { "Export the current view", "Close all other windows" };
            var bmp = new Bitmap(300, 80, PixelFormat.Format32bppRgb);
            using (Graphics g = Graphics.FromImage(bmp))
            using (var font = new Font("Segoe UI", 18f, GraphicsUnit.Pixel))
            using (var path = new System.Drawing.Drawing2D.GraphicsPath())
            {
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.White);
                if (row >= 0)
                {
                    var box = new Rectangle(2, row * 40, 290, 39);
                    path.AddArc(box.Left, box.Top, 16, 16, 180, 90);
                    path.AddArc(box.Right - 16, box.Top, 16, 16, 270, 90);
                    path.AddArc(box.Right - 16, box.Bottom - 16, 16, 16, 0, 90);
                    path.AddArc(box.Left, box.Bottom - 16, 16, 16, 90, 90);
                    path.CloseFigure();
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    using (var shade = new SolidBrush(Color.FromArgb(204, 224, 255))) if (look == 1) g.FillPath(shade, path);
                    using (var pen = new Pen(Color.FromArgb(0, 90, 180), 2)) if (look == 2) g.DrawPath(pen, path);
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.None;
                    using (var dark = new SolidBrush(Color.FromArgb(0, 90, 180)))
                    {
                        if (look == 3) g.FillRectangle(dark, 0, row * 40, 300, 40);
                        if (look == 4) g.FillRectangle(dark, 10, row * 40 + 8, 90, 24);
                    }
                }
                for (int i = 0; i < 2; i++)
                {
                    Color ink = i != row || look < 3 || look == 4 ? Color.Black : look == 3 ? Color.White : look == 6 ? Color.FromArgb(0, 90, 180) : Color.FromArgb(200, 200, 200);
                    using (var brush = new SolidBrush(ink)) g.DrawString(texts[i], font, brush, 10, i * 40 + 8);
                    // 브라우저처럼 글자 꼬리(p)를 피해 끊어 긋는다
                    if (i == row && look == 6) using (var brush = new SolidBrush(ink)) { g.FillRectangle(brush, 13, 30, 14, 1); g.FillRectangle(brush, 40, 30, 150, 1); }
                }
                if (look == 4 && row >= 0)
                {
                    g.SetClip(new Rectangle(10, row * 40 + 8, 90, 24));
                    using (var dark = new SolidBrush(Color.FromArgb(0, 90, 180))) g.FillRectangle(dark, 10, row * 40 + 8, 90, 24);
                    g.DrawString(texts[row], font, Brushes.White, 10, row * 40 + 8);
                }
            }
            return bmp;
        }

        // 입력 칸 하나, 그 아래 안내 글 한 줄, 오른쪽 단추 하나
        private static Bitmap Form(string typed, string note, string button)
        {
            var bmp = new Bitmap(640, 140, PixelFormat.Format32bppRgb);
            using (Graphics g = Graphics.FromImage(bmp))
            using (var font = new Font("Segoe UI", 18f, GraphicsUnit.Pixel))
            {
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.White);
                g.DrawRectangle(Pens.Gray, 10, 10, 400, 34);
                g.DrawString(typed, font, Brushes.Black, 18, 14);
                g.DrawString(note, font, Brushes.Firebrick, 18, 80);
                g.DrawString(button, font, Brushes.DimGray, 480, 14);
            }
            return bmp;
        }

        // 화면을 0.15초마다 본다. looks 의 한 줄 = 입력 칸 / 안내 글 / 단추 / 'k' 면 그 사이에 글쇠를 눌렀음('e' = Enter).
        //  마지막으로 본 화면에서 자리마다 T(입력한 글)·W(더 지켜봄)·N(보통 변화)·-(바뀌지 않음)를 적어 돌려준다
        private static string WatchForm(params string[] looks)
        {
            var places = new TypedPlaces();
            var result = new StringBuilder();
            int now = 100000, typedAt = 0;
            string[] start = looks[0].Split('/');
            using (Bitmap before = Form(start[0], start[1], start[2]))
                for (int i = 1; i < looks.Length; i++)
                {
                    string[] look = looks[i].Split('/');
                    int gap = look.Length > 4 ? int.Parse(look[4]) : 150;
                    now += gap;
                    if (look[3] == "k") typedAt = now - 60;
                    if (look[3] == "e") typedAt = 0;
                    var typed = new List<Rectangle>();
                    var wait = new List<Rectangle>();
                    using (Bitmap page = Form(look[0], look[1], look[2]))
                    {
                        List<Rectangle> pieces = SmallChangeText.Pieces(before, page, new Rectangle(0, 0, 640, 140));
                        places.Look(before, page, pieces, now, now - gap, typedAt, typed, wait);
                        result.Clear();
                        foreach (Rectangle spot in new[] { new Rectangle(12, 12, 390, 30), new Rectangle(12, 74, 500, 34), new Rectangle(470, 8, 160, 34) })
                        {
                            Rectangle piece = pieces.FirstOrDefault(p => p.IntersectsWith(spot));
                            result.Append(piece.IsEmpty ? '-' : typed.Contains(piece) ? 'T' : wait.Contains(piece) ? 'W' : 'N');
                        }
                        Paste(page, before, typed); // 입력한 글은 견줄 그림에 넣는다(실제 프로그램과 같게)
                    }
                }
            return result.ToString();
        }

        private static void Paste(Bitmap from, Bitmap to, List<Rectangle> places)
        {
            using (Graphics g = Graphics.FromImage(to))
            {
                g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
                foreach (Rectangle place in places) g.DrawImage(from, place, place, GraphicsUnit.Pixel);
            }
        }

        // 흰 화면의 글 한 줄. texts 는 "왼쪽 자리:글|왼쪽 자리:글". GDI 로 그려야 글이 길어져도 앞 글자가 움직이지 않는다
        private static Bitmap Sheet(Size size, string font, int px, int y, string texts, Rectangle lit = default(Rectangle), Color back = default(Color), bool white = false)
        {
            var bmp = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppRgb);
            using (Graphics g = Graphics.FromImage(bmp))
            using (var face = new Font(font, px, GraphicsUnit.Pixel))
            using (var brush = new SolidBrush(back))
            {
                g.Clear(Color.White);
                if (!lit.IsEmpty) g.FillRectangle(brush, lit);
                foreach (string part in texts.Split('|'))
                    TextRenderer.DrawText(g, part.Substring(part.IndexOf(':') + 1), face, new Point(int.Parse(part.Substring(0, part.IndexOf(':'))), y), white ? Color.White : Color.Black, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            }
            return bmp;
        }

        // texts 뒤에 글자를 하나씩 친다. 화면은 0.15초마다 본다. last 는 마지막 화면
        private static TypedPlaces TypeOn(Size size, string font, int px, string texts, string keys, string others, out Bitmap last)
        {
            var places = new TypedPlaces();
            last = Sheet(size, font, px, 100, texts + others);
            for (int i = 1; i <= keys.Length; i++)
                using (Bitmap page = Sheet(size, font, px, 100, texts + keys.Substring(0, i) + others))
                {
                    int now = 100000 + i * 150;
                    var typed = new List<Rectangle>();
                    places.Look(last, page, SmallChangeText.Pieces(last, page, new Rectangle(Point.Empty, size)), now, now - 150, now - 60, typed, new List<Rectangle>());
                    Paste(page, last, typed);
                }
            return places;
        }

        // 입력한 글로 본 자리는 글자가 아주 커도, 그 글을 골라도, 화면이 밀려도 그대로 입력한 글이다
        private static void TypedLater(Findings f)
        {
            Bitmap last;
            f.Expect(TypeOn(new Size(1600, 1400), "Segoe UI", 90, "60:", "plan", "", out last).Any, "아주 큰 글자로 입력한 글을 모름");
            last.Dispose();

            var size = new Size(640, 400);
            Func<TypedPlaces, Bitmap, Bitmap, int> look = delegate(TypedPlaces p, Bitmap was, Bitmap now)
            {
                var typed = new List<Rectangle>();
                p.Look(was, now, SmallChangeText.Pieces(was, now, new Rectangle(Point.Empty, was.Size)), 104000, 103850, 0, typed, new List<Rectangle>());
                return typed.Count;
            };
            TypedPlaces places = TypeOn(size, "Segoe UI", 18, "60:", "plan", "", out last);
            using (Bitmap picked = Sheet(size, "Segoe UI", 18, 100, "60:plan", new Rectangle(60, 98, 36, 28), Color.FromArgb(0, 120, 215), true))
                f.Expect(look(places, last, picked) == 1 && places.Any, "입력한 글을 마우스로 고르면 잊음");
            using (Bitmap up = Sheet(size, "Segoe UI", 18, 76, "60:plan"))
            {
                places.MoveWith(last, up, -24, 105000);
                f.Expect(places.Areas().Any(a => a.Contains(new Point(70, 88))), "화면이 밀리면 입력한 자리를 잊음");
            }
            last.Dispose();

            // 두 줄이 된 입력 칸이 위로 늘어나 앞줄이 밀려 올라가도, 두 줄 모두 입력한 글이다
            places = TypeOn(size, "Segoe UI", 18, "60:", "after lunch", "", out last);
            using (Bitmap grown = Sheet(size, "Segoe UI", 18, 76, "60:after"))
            {
                using (Graphics g = Graphics.FromImage(grown))
                using (var face = new Font("Segoe UI", 18, GraphicsUnit.Pixel))
                    TextRenderer.DrawText(g, "lunch b", face, new Point(60, 100), Color.Black, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
                var typed = new List<Rectangle>();
                int at = 100000 + 11 * 150;
                List<Rectangle> pieces = SmallChangeText.Pieces(last, grown, new Rectangle(Point.Empty, size));
                places.GrowUp(last, grown, new List<Rectangle> { new Rectangle(50, 74, 300, 54) }, at + 150);
                places.Look(last, grown, pieces, at + 150, at, at + 60, typed, new List<Rectangle>());
                f.Expect(typed.Count == pieces.Count && places.Areas().Any(a => a.Contains(new Point(70, 88))), "입력 칸이 위로 늘어나면 앞줄을 잊음: 조각 " + pieces.Count + ", 입력한 글 " + typed.Count);
            }
            last.Dispose();

            const string beside = "|400:Only in print";
            places = TypeOn(size, "Segoe UI", 18, "60:", "plan", beside, out last);
            using (Bitmap hover = Sheet(size, "Segoe UI", 18, 100, "60:plan" + beside, new Rectangle(20, 92, 600, 40), Color.FromArgb(225, 238, 252)))
                f.Expect(look(places, last, hover) == 0 && places.Any && places.Areas().All(a => a.Right < 200), "마우스를 올린 줄 전체를 입력한 글로 봄");
            last.Dispose();

            // 글쇠를 누른 직후라도 화면이 통째로 바뀌며 다른 글이 오면 입력한 글이 아니다. 글자가 더 붙은 것은 그대로 입력한 글이다
            foreach (bool turned in new[] { true, false })
            {
                places = TypeOn(size, "Segoe UI", 18, "60:", "short notes", "", out last);
                using (Bitmap next = Sheet(size, "Segoe UI", 18, 100, turned ? "60:Learning to swim as an adult" : "60:short notes on"))
                {
                    var typed = new List<Rectangle>();
                    int at = 100000 + 11 * 150;
                    places.Look(last, next, SmallChangeText.Pieces(last, next, new Rectangle(Point.Empty, size)), at + 150, at, at - 60, typed, new List<Rectangle>(), true);
                    f.Expect(places.Any != turned && typed.Count == (turned ? 0 : 1), turned ? "글쇠를 누른 직후에 바뀐 쪽의 글을 입력한 글로 봄" : "글자가 더 붙은 글을 잊음");
                }
                last.Dispose();
            }

            // 입력 칸 바로 밑에 열린 제안 목록은 입력한 글이 아니다(두 줄짜리 목록도)
            foreach (int count in new[] { 5, 2 })
            {
                places = TypeOn(size, "Segoe UI", 18, "60:", "garde", "", out last);
                using (Bitmap open = Sheet(size, "Segoe UI", 18, 100, "60:garden"))
                {
                    using (Graphics g = Graphics.FromImage(open))
                    using (var small = new Font("Segoe UI", 14f, GraphicsUnit.Pixel))
                    {
                        g.DrawRectangle(Pens.Gray, 58, 126, 180, count * 24 + 4);
                        string[] rows = { "Garden furniture", "Garden tools", "Garden lighting", "Garden fence panels", "Garden shed prices" };
                        for (int i = 0; i < count; i++) TextRenderer.DrawText(g, rows[i], small, new Point(64, 130 + i * 24), Color.Black, Color.White);
                    }
                    var typed = new List<Rectangle>();
                    int at = 100000 + 5 * 150;
                    places.Look(last, open, SmallChangeText.Pieces(last, open, new Rectangle(Point.Empty, size)), at + 150, at, at + 60, typed, new List<Rectangle>());
                    f.Expect(!typed.Any(t => t.Height > 60), "입력 칸 밑에 열린 " + count + "줄 목록을 입력한 글로 봄 " + string.Join(" ", typed.Select(t => t.ToString()).ToArray()));
                }
                last.Dispose();
            }

            // 이미 번역한 글 뒤에 이어 쓰면(낱말 사이만큼 떨어짐) 그 번역을 걷는다. 입력 칸 앞에 놓인 이름표의 번역은 둔다
            var wide = new Size(900, 200);
            foreach (string font in new[] { "Segoe UI", "Consolas" })
                foreach (bool goesOn in new[] { true, false })
                {
                    string first = goesOn ? "20:We will be late for the meeting" : "20:Name";
                    Rectangle text;
                    using (Bitmap alone = Sheet(wide, font, 18, 100, first)) text = SmallChangeText.InkIn(alone, new Rectangle(Point.Empty, wide));
                    places = TypeOn(wide, font, 18, goesOn ? first + " " : first + "|" + (text.Right + 14) + ":", "because", "", out last);
                    bool uncovered = places.Uncover(new List<TextPatch> { new TextPatch(text, goesOn ? "회의에 늦을 것입니다" : "이름", Color.White) }, last);
                    f.Expect(uncovered == goesOn, font + (goesOn ? ": 이어 쓴 글 앞의 번역을 걷지 않음" : ": 입력 칸 앞 이름표의 번역을 걷음"));
                    last.Dispose();
                }
        }

        private static void Typed(Findings f)
        {
            f.Each(new string[,]
            {
                { "글쇠 하나로는 아직 모른다", "WNW" },
                { "세 번 늘어난 자리가 입력한 글", "TNN" },
                { "글을 다 치기 전에 멈춤", "TN-" },
                { "한글을 한 글자씩 만드는 동안", "W--" },
                { "한글 두 글자", "T--" },
                { "글쇠를 누르고 있는데 자막이 나옴", "-N-" },
                { "글쇠를 누를 때마다 자막이 바뀜", "-N-" },
                { "켜짐이 꺼짐으로(단축키)", "--N" },
                { "쉬었다가 글쇠 하나", "T--" },
                { "보내기를 누르자 안내 글이 돌아옴", "N--" },
                { "Enter 뒤에 바뀐 칸", "N--" },
                { "Enter 바로 앞에 친 글자", "T--" },
                { "표의 칸과 수식 입력줄에 함께 보임", "TT-" },
                { "안내 글이 있던 칸에 입력", "T--" }
            }, delegate(string name)
            {
                switch (name)
                {
                    case "글쇠 하나로는 아직 모른다": return WatchForm("//Send/", "h/Someone is typing/Sending/k");
                    case "세 번 늘어난 자리가 입력한 글":
                        return WatchForm("//Send/", "h/Someone is typing/Sending/k", "he/Someone is typing/Sending/k", "hel/Someone is typing/Sending/k");
                    case "글을 다 치기 전에 멈춤": return WatchForm("//Send/", "h//Send/k", "hi/Press Enter to send/Send/k", "hi/Press Enter to send/Send/-/800");
                    case "한글을 한 글자씩 만드는 동안": return WatchForm("//Send/", "ㅎ//Send/k", "하//Send/k", "한//Send/k");
                    case "한글 두 글자": return WatchForm("//Send/", "ㅎ//Send/k", "하//Send/k", "한//Send/k", "한ㄱ//Send/k", "한그//Send/k", "한글//Send/k");
                    case "글쇠를 누르고 있는데 자막이 나옴":
                        return WatchForm("//Send/", "/We have to leave now/Send/k", "/We have to leave now/Send/k", "/We have to leave now/Send/k", "/We have to leave now/Send/k");
                    case "글쇠를 누를 때마다 자막이 바뀜": // 길이가 비슷한 글로 통째로 바뀐다
                        return WatchForm("/The bridge is open/Send/", "/A storm is coming/Send/k", "/Nobody is at home/Send/k", "/Give me the letter/Send/k", "/We should go back/Send/k");
                    case "켜짐이 꺼짐으로(단축키)": return WatchForm("//On/", "//Off/k", "//Off/-/800");
                    case "쉬었다가 글쇠 하나":
                        return WatchForm("//Send/", "h//Send/k", "he//Send/k", "hel//Send/k", "hell//Send/k", "hello//Send/-/3000");
                    case "보내기를 누르자 안내 글이 돌아옴":
                        return WatchForm("//Send/", "h//Send/k", "he//Send/k", "hel//Send/k", "hell//Send/k", "Type a message here//Send/-/3000");
                    case "Enter 뒤에 바뀐 칸":
                        return WatchForm("//Send/", "h//Send/k", "he//Send/k", "hel//Send/k", "hell//Send/k", "Search//Send/e");
                    case "Enter 바로 앞에 친 글자": return WatchForm("//Send/", "h//Send/k", "he//Send/k", "hel//Send/k", "hello//Send/e");
                    case "표의 칸과 수식 입력줄에 함께 보임": return WatchForm("//Send/", "h/h/Send/k", "he/he/Send/k", "hel/hel/Send/k");
                    default:
                        return WatchForm("Search the store//Send/", "h//Send/k", "he//Send/k", "hel//Send/k");
                }
            });
            TypedLater(f);
        }

        private static readonly string[] PageLines =
        {
            "Release notes for the desktop client",
            "The installer now checks free disk space before it copies files.",
            "Backups are created every night and kept for 30 days.",
            "You can restore a deleted project from the archive page.",
            "Connecting to the update server, please wait.",
            "Shared folders show who opened a file most recently.",
            "Keyboard shortcuts can be changed on the settings page.",
            "Contact the support team if the problem continues."
        };

        // 흰 바탕의 글 여덟 줄. lit = 바탕을 밝게 칠할 줄, box = 오른쪽에 작은 강조 상자
        private static Bitmap Page(string[] lines, int lit, bool box)
        {
            var bmp = new Bitmap(1920, 1040, PixelFormat.Format32bppRgb);
            using (Graphics g = Graphics.FromImage(bmp))
            using (var font = new Font("Segoe UI", 18f, GraphicsUnit.Pixel))
            using (var shade = new SolidBrush(Color.FromArgb(214, 228, 250)))
            {
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.White);
                for (int i = 0; i < lines.Length; i++)
                {
                    if (i == lit) g.FillRectangle(shade, 112, 86 + i * 110, 560, 32);
                    g.DrawString(lines[i], font, Brushes.Black, 120, 90 + i * 110);
                }
                if (box) g.FillRectangle(shade, 1500, 500, 160, 34);
            }
            return bmp;
        }

        private static TranslationOptions Options(Bitmap page, bool refine)
        {
            var options = new TranslationOptions
            {
                UseOfflineEngine = true, UseUiAutomation = false, SkipCodeAndKorean = true,
                DisplayMode = TranslationDisplayMode.SinglePassFast,
                Backend = new BackendConfig { Mode = TranslationBackendMode.OfflineBergamot, BergamotHighQuality = refine },
                TargetWindow = IntPtr.Zero, WindowBounds = new Rectangle(Point.Empty, page.Size)
            };
            if (refine)
            {
                options.IsStage2Refine = true;
                options.Stage2Candidates = new List<BackendConfig> { options.Backend };
                options.FallbackStage1CacheNs = new BackendConfig { Mode = TranslationBackendMode.OfflineBergamot }.CacheNamespace;
            }
            else
            {
                options.IgnoreMicroChanges = true;
                options.UltraFastDraft = true;
            }
            return options;
        }

        private static string RowText(TranslationFrame frame, int row)
        {
            if (frame == null) return "(화면 없음)";
            int y = 90 + row * 110;
            TextPatch patch = frame.Patches.FirstOrDefault(p => p.Area.Top <= y + 20 && p.Area.Bottom >= y + 6);
            return patch == null ? "" : patch.Text;
        }

        // 화면을 되풀이해 확인하는 프로그램처럼 0.1초마다 물어본다. 새 번역이 나오면 그것을, 끝까지 없으면 null
        private static TranslationFrame Poll(LocalTranslator translator, Bitmap page, int generation, int limitMs, out int took)
        {
            int start = Environment.TickCount;
            TranslationFrame frame = null;
            while (frame == null && unchecked(Environment.TickCount - start) < limitMs)
            {
                frame = translator.Translate((Bitmap)page.Clone(), Options(page, false), generation, delegate { }, CancellationToken.None);
                if (frame == null) Thread.Sleep(100);
            }
            took = unchecked(Environment.TickCount - start);
            return frame;
        }

        private static void OnScreen(string appDirectory, string data, Findings f)
        {
            if (!File.Exists(Path.Combine(appDirectory, "engine", "translate.cjs"))) { f.Note("번역기 없음"); return; }
            string[] second = (string[])PageLines.Clone(), third;
            second[4] = "The update failed because the disk is full.";
            third = (string[])second.Clone();
            third[2] = "Backups are created every night and kept for 45 days.";
            third[6] = "";
            using (var translator = new LocalTranslator(appDirectory, data))
            using (Bitmap page = Page(PageLines, -1, false))
            using (Bitmap changed = Page(second, -1, false))
            using (Bitmap lit = Page(second, 2, true))
            using (Bitmap last = Page(third, 2, true))
            {
                int took;
                TranslationFrame draft = translator.Translate((Bitmap)page.Clone(), Options(page, false), 1, delegate { }, CancellationToken.None);
                TranslationFrame refined = translator.Translate((Bitmap)page.Clone(), Options(page, true), 1, null, CancellationToken.None);
                string old = RowText(refined, 4);
                f.Expect(draft != null && refined != null && old.Length > 0, "첫 화면 번역");

                TranslationFrame frame = Poll(translator, changed, 1, 6000, out took);
                string fresh = RowText(frame, 4);
                f.Note("바뀐 줄 {0}ms '{1}'", took, fresh);
                f.Expect(frame != null && TextFilters.HasKoreanChars(fresh) && fresh != old, "정밀 번역 뒤 바뀐 한 줄");

                frame = Poll(translator, lit, 1, 1600, out took);
                f.Expect(frame == null, "글은 그대로인 강조에 화면을 다시 띄움");

                frame = Poll(translator, last, 1, 6000, out took);
                f.Note("바뀐 숫자 {0}ms '{1}'", took, RowText(frame, 2));
                f.Expect(frame != null && RowText(frame, 2).Contains("45"), "숫자만 바뀐 줄");
                f.Expect(frame != null && RowText(frame, 6) == "", "없어진 줄의 번역이 남음");

                // 작은 변화에는 정밀 번역을 다시 받지 않고, 줄이 거의 다 바뀌면 다시 받는다
                f.Expect(!translator.RefineStale, "작은 변화에 정밀 번역을 다시 받으려 함");
                using (Bitmap turned = Page(PageLines.Reverse().ToArray(), -1, false))
                {
                    frame = translator.Translate((Bitmap)turned.Clone(), Options(turned, false), 1, delegate { }, CancellationToken.None);
                    f.Expect(frame != null && translator.RefineStale, "쪽을 바꿔도 정밀 번역을 다시 받지 않음");
                    frame = translator.Translate((Bitmap)turned.Clone(), Options(turned, true), 1, null, CancellationToken.None);
                    f.Expect(frame != null && frame.IsRefined && !translator.RefineStale && RowText(frame, 0) == RowText(refined, PageLines.Length - 1), "바꾼 쪽의 정밀 번역");
                }

                // 번역기를 기다리다 멈춘 줄이 남아 있을 때 작은 변화가 생겨도, 남은 줄을 마저 번역한다
                translator.ClearCache();
                using (var cancel = new CancellationTokenSource())
                {
                    Task<TranslationFrame> running = Task.Run(() => translator.Translate((Bitmap)page.Clone(), Options(page, false), 2, delegate { }, cancel.Token));
                    int start = Environment.TickCount;
                    while (!translator.IsWaitingOnEngine && !running.IsCompleted && unchecked(Environment.TickCount - start) < 20000) Thread.Sleep(1);
                    cancel.Cancel();
                    TranslationFrame stopped = null;
                    try { stopped = running.Result; }
                    catch (AggregateException) { }
                    using (Bitmap boxed = Page(PageLines, -1, true))
                    {
                        frame = Poll(translator, boxed, 2, 6000, out took);
                        if (frame == null) frame = stopped;
                    }
                    int rows = Enumerable.Range(0, PageLines.Length).Count(i => TextFilters.HasKoreanChars(RowText(frame, i)));
                    f.Note("멈춘 뒤 이어서 {0}ms {1}줄", took, rows);
                    f.Expect(rows == PageLines.Length, "번역하다 멈춘 줄이 영어로 남음");
                }
            }
        }

        private static void Typing(Findings f)
        {
            using (var hook = new KeyboardHook(IntPtr.Zero, 0, 1, 2, 3, 0, 0, () => true, null))
            {
                hook.NoteTyping('N', false, false, 1000);
                f.Expect(hook.LastTypedTick == 0, "글쇠 하나는 단축키로 본다");
                hook.NoteTyping('E', false, false, 1200);
                f.Expect(hook.LastTypedTick == 1200, "이어서 누르면 글을 치는 중");
                hook.NoteTyping(0x0D, false, false, 1300);
                f.Expect(hook.LastTypedTick == 0, "Enter 로 끝");
                hook.NoteTyping('C', true, true, 1400);
                f.Expect(hook.LastTypedTick == 0, "Ctrl+C 는 글이 아니다");
                hook.NoteTyping('V', true, true, 1500);
                f.Expect(hook.LastTypedTick == 1500, "붙여넣기는 글");
            }
        }

        // ── 번역 제외 앱 ──

        private static void Excluded(Findings f)
        {
            List<Rectangle> left = Native.Uncovered(new List<Rectangle> { new Rectangle(0, 0, 100, 100) }, new Rectangle(25, 25, 50, 50));
            f.Expect(left.Sum(r => r.Width * r.Height) == 7500 && !left.Any(r => r.IntersectsWith(new Rectangle(25, 25, 50, 50))), "가려진 부분 빼기");
            f.Expect(Native.Uncovered(left, new Rectangle(-10, -10, 200, 200)).Count == 0, "모두 가려진 창");

            var spot = new Rectangle(30, 20, 60, 30);
            foreach (bool dark in new[] { false, true })
                using (Bitmap picture = Box(200, 100, dark ? Color.FromArgb(30, 30, 34) : Color.FromArgb(245, 245, 245), spot, Color.OrangeRed))
                {
                    var origin = new Point(500, 300);
                    var area = new Rectangle(spot.X + origin.X, spot.Y + origin.Y, spot.Width, spot.Height); // 화면 좌표
                    Capture.Blank(picture, origin, new List<Rectangle> { area });
                    Color want = dark ? Color.FromArgb(24, 24, 24) : Color.White, got = picture.GetPixel(60, 35);
                    f.Expect(got.ToArgb() == want.ToArgb() && picture.GetPixel(89, 49).ToArgb() == want.ToArgb(), (dark ? "어두운" : "밝은") + " 바탕에서 지운 색 " + got);
                    f.Expect(picture.GetPixel(20, 10).ToArgb() == (dark ? Color.FromArgb(30, 30, 34) : Color.FromArgb(245, 245, 245)).ToArgb(), "지울 자리 밖은 그대로");
                }

            // 실제로 찍을 때도 지우는가
            Func<Rectangle, List<Rectangle>> before = Capture.HiddenAreas;
            try
            {
                Capture.HiddenAreas = bounds => new List<Rectangle> { new Rectangle(bounds.X + 20, bounds.Y + 20, 40, 30) };
                using (Bitmap shot = Capture.Read(new Rectangle(0, 0, 160, 100)))
                {
                    int first = shot.GetPixel(20, 20).ToArgb(), other = 0;
                    for (int y = 20; y < 50; y++) for (int x = 20; x < 60; x++) if (shot.GetPixel(x, y).ToArgb() != first) other++;
                    f.Expect(other == 0 && (first == Color.White.ToArgb() || first == Color.FromArgb(24, 24, 24).ToArgb()), "찍은 그림에서 지우지 않음");
                }
            }
            catch (System.ComponentModel.Win32Exception) { f.Note("화면을 찍을 수 없는 상태라 건너뜀"); }
            finally { Capture.HiddenAreas = before; }

            // 지울 자리를 정하는 쪽: 다른 프로그램의 창이 보이는 자리는 화면 안에 있고 서로 겹치지 않는다
            Rectangle all = SystemInformation.VirtualScreen;
            List<Rectangle> seen = Native.VisibleAreasOf(all, w => true);
            if (seen.Count == 0) f.Note("보이는 창이 하나도 없어 제외 앱 자리 찾기를 건너뜀");
            f.Expect(seen.All(r => all.Contains(r)) && seen.Sum(r => (long)r.Width * r.Height) <= (long)all.Width * all.Height, "보이는 자리가 화면보다 넓음");
            f.Expect(Native.VisibleAreasOf(all, w => false).Count == 0, "제외하지 않은 창을 지우려 함");
        }

        // ── 빽빽한 화면, 외부 번역기 ──

        private static readonly string[] Verbs = { "Archive", "Restore", "Export", "Rename", "Delete", "Review", "Approve", "Print", "Share", "Compare", "Download", "Schedule", "Assign", "Translate" };
        private static readonly string[] Things = { "the old invoices", "the deleted folder", "all customer records", "the weekly report", "the backup files", "your open tasks", "the travel photos",
            "the meeting notes", "the sales forecast", "this shared calendar", "the training videos", "the signed contracts", "the security settings", "the project budget", "the quality checklist" };

        private static string[] ShortTexts(int count) { return Enumerable.Range(0, count).Select(i => Verbs[i % Verbs.Length] + " " + Things[i % Things.Length]).ToArray(); }

        private static void Dense(string appDirectory, string data, Findings f)
        {
            // 네 칸 표에 이름표 400개
            string[] names = ShortTexts(210);
            var cells = new List<DetectedLine>();
            for (int i = 0; i < 400; i++)
                cells.Add(new DetectedLine(names[i % names.Length], new Rectangle(40 + i % 4 * 900, 20 + i / 4 * 60, 260, 22), 95f));
            int kept = TextFilters.FindPassages(cells, new List<TextPatch>(), true, Point.Empty).Count;
            f.Note("이름표 {0}/400", kept);
            f.Expect(kept == 400, "빽빽한 화면의 아래쪽 이름표가 빠짐");

            if (!File.Exists(Path.Combine(appDirectory, "engine", "translate.cjs"))) { f.Note("번역기 없음"); return; }
            string[] texts = ShortTexts(150);
            using (var engine = new OfflineEngine(Path.Combine(appDirectory, "engine"), data))
            {
                string used, ns, korean;
                engine.Translate(texts, new BackendConfig(), null, false, false, CancellationToken.None, out used, out ns, true, false);
                int done = texts.Count(t => engine.TryGetCached(t, ns, out korean));
                f.Note("한 번에 번역 {0}/150줄", done);
                f.Expect(done == texts.Length, "120줄을 넘는 줄이 영어로 남음");
            }
        }

        // 이 PC 안의 가짜 번역 서버(OpenAI 방식). 받은 글의 길이를 적어 두고 아무 한글이나 돌려준다
        private sealed class FakeServer : IDisposable
        {
            private readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
            internal volatile bool Thinks;  // 답 앞에 생각을 적는다
            internal volatile bool Forgets; // 다음 답 하나에서 첫 줄을 빠뜨린다
            internal readonly List<int> Letters = new List<int>();
            internal volatile bool Broken;
            internal volatile int BusyAt; // 이 번째 요청 하나만 '붐빔'으로 답한다
            internal string Endpoint { get { return "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port + "/v1"; } }

            internal FakeServer()
            {
                listener.Start();
                var accept = new Thread(delegate()
                {
                    while (true)
                    {
                        TcpClient client;
                        try { client = listener.AcceptTcpClient(); }
                        catch { return; }
                        var serve = new Thread(delegate() { try { Serve(client.GetStream()); } catch { } finally { client.Close(); } });
                        serve.IsBackground = true;
                        serve.Start();
                    }
                });
                accept.IsBackground = true;
                accept.Start();
            }

            private void Serve(Stream stream)
            {
                var json = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
                while (true)
                {
                    var head = new StringBuilder();
                    while (head.Length < 4 || head.ToString(head.Length - 4, 4) != "\r\n\r\n")
                    {
                        int next = stream.ReadByte();
                        if (next < 0) return;
                        head.Append((char)next);
                    }
                    var body = new byte[int.Parse(Regex.Match(head.ToString(), @"Content-Length:\s*(\d+)", RegexOptions.IgnoreCase).Groups[1].Value)];
                    if (head.ToString().IndexOf("100-continue", StringComparison.OrdinalIgnoreCase) >= 0) Send(stream, "HTTP/1.1 100 Continue\r\n\r\n");
                    for (int got = 0; got < body.Length; )
                    {
                        int n = stream.Read(body, got, body.Length - got);
                        if (n <= 0) return;
                        got += n;
                    }
                    var root = (Dictionary<string, object>)json.DeserializeObject(Encoding.UTF8.GetString(body));
                    var user = (Dictionary<string, object>)((object[])root["messages"])[1];
                    var texts = (Dictionary<string, object>)json.DeserializeObject((string)user["content"]);
                    int number;
                    lock (Letters) { Letters.Add(texts.Values.Sum(v => ((string)v).Length)); number = Letters.Count; }
                    bool fail = Broken || number == BusyAt;
                    string answer = json.Serialize(texts.Skip(Forgets ? 1 : 0).ToDictionary(p => p.Key, p => (object)("가짜 번역 " + p.Value.GetHashCode().ToString("x"))));
                    if (Thinks) answer = "<think>The keys are {\"0\": …}, so I answer with the same keys.</think>\n" + answer;
                    Forgets = false;
                    string reply = fail ? "{\"error\":{\"message\":\"broken\"}}" : json.Serialize(new Dictionary<string, object> { { "choices", new object[] {
                        new Dictionary<string, object> { { "message", new Dictionary<string, object> { { "role", "assistant" }, { "content", answer } } } } } } });
                    Send(stream, "HTTP/1.1 " + (fail ? "500 Internal Server Error" : "200 OK") + "\r\nContent-Type: application/json\r\nContent-Length: " +
                        Encoding.UTF8.GetByteCount(reply) + "\r\n\r\n" + reply);
                }
            }

            private static void Send(Stream stream, string text)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(text);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush();
            }

            public void Dispose() { listener.Stop(); }
        }

        private static BackendConfig LocalAi(string endpoint)
        {
            return new BackendConfig { Mode = TranslationBackendMode.OllamaLocal, OllamaEndpoint = endpoint, OllamaModel = "fake" };
        }

        private static void External(string appDirectory, string data, Findings f)
        {
            var sizes = new List<string> { new string('a', 900), new string('b', 900), new string('c', 900), "short", "short too" };
            f.Expect(OfflineEngine.ChunkSizeFor(sizes, 14, 1800) == 2 && OfflineEngine.ChunkSizeFor(ShortTexts(100).ToList(), 14, 1800) == 14 &&
                OfflineEngine.ChunkSizeFor(new List<string> { new string('a', 5000), "b" }, 14, 1800) == 1, "묶음 크기");

            // 긴 문단 여섯과 짧은 이름표 43개인 기사 화면: 문단 때문에 이름표까지 잘게 나누지 않는다
            List<string> article = Enumerable.Range(0, 6).Select(i => new string((char)('a' + i), 890)).ToList();
            article.InsertRange(3, ShortTexts(43));
            List<KeyValuePair<int, int>> packs = OfflineEngine.PackChunks(article, 14, 3000);
            f.Note("기사 화면 묶음 {0}개", packs.Count);
            f.Expect(packs.Count <= 6 && packs.Sum(p => p.Value) == article.Count && packs.All(p => p.Value <= 14 && article.Skip(p.Key).Take(p.Value).Sum(t => t.Length) <= 3000), "기사 화면의 묶음");
            f.Expect(OfflineEngine.PackChunks(new List<string> { new string('a', 5000), "b" }, 14, 1800).Count == 2, "한도보다 긴 글은 따로");

            using (var server = new FakeServer())
            using (var engine = new OfflineEngine(Path.Combine(appDirectory, "engine"), data))
            {
                string used, ns, korean;
                BackendConfig fake = LocalAi(server.Endpoint);

                // 긴 문단 8개와 짧은 글 130개: 모두 번역되고, 한 번에 보내는 글은 1,800자를 넘지 않는다
                string[] texts = Enumerable.Range(0, 8).Select(i => string.Join(" ", Enumerable.Range(0, 9).Select(k =>
                    Verbs[(i + k) % Verbs.Length] + " " + Things[(i * 3 + k) % Things.Length] + " before the " + (k + 2) + " o'clock meeting so that everyone can follow the plan.").ToArray()))
                    .Concat(ShortTexts(130)).ToArray();
                engine.Translate(texts, fake, null, false, true, CancellationToken.None, out used, out ns, true, false);
                int done = texts.Count(t => engine.TryGetCached(t, ns, out korean));
                f.Note("{0}/{1}줄, 요청 {2}번, 가장 긴 요청 {3}자", done, texts.Length, server.Letters.Count, server.Letters.DefaultIfEmpty(0).Max());
                f.Expect(done == texts.Length, "번역되지 않고 남은 글");
                f.Expect(server.Letters.Count > 0 && server.Letters.Max() <= 1800, "너무 긴 요청");

                // 요청 하나만 실패하면 남은 글만 다시 보낸다. 예전에는 남은 줄이 영어로 남거나 화면 전체를 다른 번역기로 다시 옮겼다.
                //  1단계는 받은 것부터 보여 주고 '덜 끝남'을 알리며, 다시 물을 기회가 없는 2단계는 그 자리에서 한 번 더 묻는다
                foreach (bool stage2 in new[] { false, true })
                {
                    string[] more = Enumerable.Range(0, 40).Select(i => "Please check the delivery list for room " + (i + (stage2 ? 200 : 100)) + ".").ToArray();
                    int noted = 0;
                    server.BusyAt = server.Letters.Count + 2;
                    bool left = engine.Translate(more, fake, null, false, true, CancellationToken.None, out used, out ns, true, stage2, 0, delegate { noted++; });
                    done = more.Count(t => engine.TryGetCached(t, ns, out korean) && korean.StartsWith("가짜 번역", StringComparison.Ordinal));
                    if (!stage2)
                    {
                        f.Expect(left && done == 14 && noted == 1, "1단계가 받은 묶음을 바로 알리지 않음: " + done + "줄, 알림 " + noted + "번, 덜 끝남=" + left);
                        left = engine.Translate(more, fake, null, false, true, CancellationToken.None, out used, out ns, true, false);
                        done = more.Count(t => engine.TryGetCached(t, ns, out korean) && korean.StartsWith("가짜 번역", StringComparison.Ordinal));
                    }
                    f.Expect(!left && done == more.Length && !engine.IsRemoteBackedOff(TranslationBackendMode.OllamaLocal), (stage2 ? "2" : "1") + "단계: 잠깐 붐빈 뒤 " + done + "/" + more.Length + "줄만 옮김");
                }

                // 답에서 빠진 줄은 다시 묻는다. 생각을 먼저 적는 모델의 답과 1부터 번호를 매긴 답도 읽는다
                string[] ten = Enumerable.Range(0, 10).Select(i => "Please bring the signed form to desk " + (i + 300) + ".").ToArray();
                server.Thinks = server.Forgets = true;
                bool missing = engine.Translate(ten, fake, null, false, true, CancellationToken.None, out used, out ns, true, false);
                bool again = engine.Translate(ten, fake, null, false, true, CancellationToken.None, out used, out ns, true, false);
                done = ten.Count(t => engine.TryGetCached(t, ns, out korean) && korean.StartsWith("가짜 번역", StringComparison.Ordinal));
                f.Expect(missing && !again && done == ten.Length, "답에 빠진 줄: 덜 끝남=" + missing + "/" + again + ", " + done + "/10줄");
                server.Thinks = false;

                // 다시 물어도 답이 없는 줄: 그 AI 를 쉬게 하지 않고, 이 PC 의 번역기도 없으면 더 묻지 않는다
                using (var alone = new OfflineEngine(Path.Combine(data, "no-engine"), Path.Combine(data, "alone")))
                {
                    string[] five = Enumerable.Range(0, 5).Select(i => "Please return the blue key to locker " + (i + 400) + ".").ToArray();
                    int asked = server.Letters.Count;
                    bool more = true;
                    for (int look = 0; look < 6 && more; look++)
                    {
                        server.Forgets = true; // 첫 물음에는 한 줄을 빠뜨리고, 그 줄만 물으면 빈 답 {} 을 준다
                        more = alone.Translate(five, fake, null, false, true, CancellationToken.None, out used, out ns, true, false);
                    }
                    server.Forgets = false;
                    asked = server.Letters.Count - asked;
                    f.Expect(!more && asked == 2 && !alone.IsRemoteBackedOff(TranslationBackendMode.OllamaLocal), "늘 빠지는 줄: 요청 " + asked + "번, 덜 끝남=" + more + ", AI 쉼=" + alone.IsRemoteBackedOff(TranslationBackendMode.OllamaLocal));
                }
                f.Expect(string.Join(" ", TranslationBackends.ExtractIndexedTranslations("{\"1\":\"가\",\"2\":\"나\"}", 2)) == "가 나", "1부터 번호를 매긴 답");

                // 이음을 살려 두려고 빈칸만 보내는 서버도 시간 한도 안에 그만둔다
                var drip = new TcpListener(IPAddress.Loopback, 0);
                drip.Start();
                var dripping = new Thread(delegate()
                {
                    try
                    {
                        using (TcpClient client = drip.AcceptTcpClient())
                        {
                            Stream line = client.GetStream();
                            byte[] head = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nConnection: close\r\n\r\n");
                            line.Write(head, 0, head.Length);
                            while (true) { line.WriteByte(32); Thread.Sleep(100); }
                        }
                    }
                    catch { }
                });
                dripping.IsBackground = true;
                dripping.Start();
                var request = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + ((IPEndPoint)drip.LocalEndpoint).Port + "/");
                request.Timeout = request.ReadWriteTimeout = 800;
                Task waiting = Task.Run(delegate
                {
                    try { typeof(TranslationBackends).GetMethod("ExecuteRequest", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, new object[] { request, null, CancellationToken.None }); }
                    catch { }
                });
                f.Expect(waiting.Wait(6000), "빈칸만 보내는 서버를 끝없이 기다림");
                request.Abort();
                drip.Stop();

                // 잇는 중에 그만둔 것은 고장이 아니다. 닫힌 자리에 이으면 Windows 가 2초쯤 되풀이해 두드린다
                int closed;
                var probe = new TcpListener(IPAddress.Loopback, 0);
                probe.Start();
                closed = ((IPEndPoint)probe.LocalEndpoint).Port;
                probe.Stop();
                engine.ResetRemoteBackoff();
                using (var cancel = new CancellationTokenSource())
                {
                    cancel.CancelAfter(250);
                    engine.Translate(new[] { "Please review the attached document today." }, LocalAi("http://127.0.0.1:" + closed + "/v1"), null, false, true,
                        cancel.Token, out used, out ns, true, false);
                    f.Expect(cancel.IsCancellationRequested, "그만두기 전에 끝나 버림");
                    f.Expect(!engine.IsRemoteBackedOff(TranslationBackendMode.OllamaLocal), "그만둔 것을 고장으로 보고 그 AI 를 쉬게 함");
                }

                // 진짜 고장이면 쉬게 하고 PC 안 번역기로 넘어간다
                if (!File.Exists(Path.Combine(appDirectory, "engine", "translate.cjs"))) return;
                engine.ResetRemoteBackoff();
                server.Broken = true;
                const string parcel = "The parcel arrives tomorrow morning.";
                engine.Translate(new[] { parcel }, fake, null, false, true, CancellationToken.None, out used, out ns, true, false);
                f.Expect(engine.IsRemoteBackedOff(TranslationBackendMode.OllamaLocal) && engine.TryGetCached(parcel, ns, out korean) &&
                    TextFilters.HasKoreanChars(korean), "서버가 고장 났을 때 넘어가기");
            }
        }

        private static void Claude(Findings f)
        {
            f.Each(new[,]
            {
                { "", "claude-haiku-5-5" }, { "haiku", "claude-haiku-5-5" }, { "Sonnet", "claude-sonnet-5-6" }, { "opus", "claude-opus-5-6" },
                { "claude-opus-4-8", "claude-opus-4-8" }
            }, TranslationBackends.ResolveClaudeModel);
            var list = new List<string> { "claude-haiku-5-5", "claude-sonnet-5-6", "claude-opus-5-6" };
            f.Expect(TranslationBackends.PickClaudeFallback(list, "claude-opus-4-1") == "claude-opus-5-6", "같은 계열로 바꾸기");
            f.Expect(TranslationBackends.PickClaudeFallback(list, "my-model") == "claude-haiku-5-5", "계열을 모르면 가장 가벼운 것");
            f.Expect(TranslationBackends.PickClaudeFallback(new List<string>(), "opus") == null, "쓸 모델이 없음");
            f.Expect(TranslationBackends.NormalizeClaudeApiEffort("xhigh", "claude-opus-5-6") == "xhigh" &&
                TranslationBackends.NormalizeClaudeApiEffort("xhigh", "claude-sonnet-4-6") == "max" &&
                TranslationBackends.NormalizeClaudeApiEffort("auto", "claude-opus-5-6") == null, "생각 깊이");
            var longText = new[] { new string('a', 3000) };
            f.Expect(TranslationBackends.TimeLimitFor(new[] { "Save" }, 12000, "low") == 12028 && TranslationBackends.TimeLimitFor(longText, 12000, "high") == 49500 &&
                TranslationBackends.TimeLimitFor(longText, 12000, "max") == 90000, "시간 한도");
            typeof(TranslationBackends).GetMethod("EnsureTls", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, null);
            int connections = ServicePointManager.FindServicePoint(new Uri("https://api.anthropic.com")).ConnectionLimit; // 잇지는 않는다
            f.Expect(connections >= 8, "한 서버에 " + connections + "개까지만 이음");
        }

        private static void StartFailure(string data, Findings f)
        {
            string app = Path.Combine(data, "start-app"), system = Path.Combine(data, "start-system"), link;
            Directory.CreateDirectory(Path.Combine(app, "x64"));
            Directory.CreateDirectory(Path.Combine(app, "tessdata"));
            Directory.CreateDirectory(system);
            var error = new TargetInvocationException("호출 대상이 예외를 Throw했습니다.", new DllNotFoundException("Failed to find library \"leptonica-1.82.0.dll\"."));
            string text = Program.StartFailureText(error, app, system, out link);
            f.Expect(link == null && text.Contains("압축") && text.Contains("leptonica"), "덜 푼 폴더: " + text);
            foreach (string file in Program.StartFiles) File.WriteAllText(Path.Combine(app, file), "");
            text = Program.StartFailureText(error, app, system, out link);
            f.Expect(link == Program.RuntimeLink && text.Contains("런타임(x64)이 없어") && !text.Contains("압축"), "런타임이 없는 PC: " + text);
            foreach (string file in Program.RuntimeFiles) File.WriteAllText(Path.Combine(system, file), "");
            text = Program.StartFailureText(error, app, system, out link);
            f.Expect(link == Program.RuntimeLink && text.Contains("막았을 수") && !text.Contains("없어"), "막힌 파일: " + text);
            text = Program.StartFailureText(new InvalidOperationException("다른 까닭"), app, system, out link);
            f.Expect(link == null && text.Contains("다른 까닭") && !text.Contains("압축") && !text.Contains("런타임"), "다른 오류: " + text);
        }

        // 묶음을 닫으면 그 안에서 띄운 프로그램도 끝나는가 (출력 통로가 닫히면 모두 끝난 것)
        private static void ProcessTree(Findings f)
        {
            var info = new ProcessStartInfo("cmd.exe", "/d /c ping -n 20 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            using (var tree = new ProcessJob())
            using (Process parent = Process.Start(info))
            {
                bool added = tree.Add(parent);
                Task<string> output = parent.StandardOutput.ReadToEndAsync();
                Thread.Sleep(300);
                tree.Dispose();
                f.Expect(added && output.Wait(3000), "뒤에서 띄운 프로그램이 남음");
                try { if (!parent.HasExited) parent.Kill(); }
                catch (InvalidOperationException) { }
            }
        }

        private static void Pictures(Findings f)
        {
            var one = new byte[1600 * 900 * 4];
            for (int i = 0; i < one.Length; i++) one[i] = (byte)(i * 7 + i / 6400);
            var two = (byte[])one.Clone();
            two[(431 * 1600 + 777) * 4 + 1] ^= 1; // 점 하나의 초록만 한 단계
            var clear = (byte[])one.Clone();
            for (int i = 3; i < clear.Length; i += 4) clear[i] = 0; // 투명도는 뜻이 없다
            string key = PaddleOcrWorker.PictureKey(one, 1600, null);
            f.Expect(key != PaddleOcrWorker.PictureKey(two, 1600, null), "점 하나가 다른 그림을 같은 그림으로 봄");
            f.Expect(key == PaddleOcrWorker.PictureKey(clear, 1600, null), "같은 그림을 다른 그림으로 봄");
            f.Expect(key != PaddleOcrWorker.PictureKey(one, 1600, new List<int[]> { new[] { 1, 2, 30, 40 } }) && key != PaddleOcrWorker.PictureKey(one, 900, null), "건너뛸 자리·너비가 다른 그림");
        }

        // ── 이름표와 글 ──

        private static void Labels(string appDirectory, string data, Findings f)
        {
            var book = new PhraseBook(appDirectory, data);
            Glossary.Load(appDirectory, data);
            f.Each(new[,]
            {
                { "120 characters left", "120자 남음" }, { "May 3, 2024", "2024년 5월 3일" }, { "3 May 2024", "2024년 5월 3일" }, { "7-day trial", "7일 체험" },
                { "12 files selected", "파일 12개 선택됨" }, { "Deleted 5 items", "항목 5개 삭제됨" }, { "3 new messages", "새 메시지 3개" },
                { "View all 12 comments", "댓글 12개 모두 보기" }, { "Only 3 left in stock", "재고 3개만 남음" }, { "and 5 more", "외 5개" },
                { "1.2M views", "조회수 120만회" }, { "1,234 followers", "팔로워 1,234명" }, { "5 min read", "읽는 데 5분" }, { "Posted on May 3", "5월 3일 게시됨" },
                { "Expires in 3 days", "3일 후 만료" }, { "Member since 2020", "2020년 가입" }, { "Today at 3:30 PM", "오늘 오후 3:30" },
                { "$9.99/month", "월 $9.99" }, { "Up to 50% off", "최대 50% 할인" }, { "50%off", "50% 할인" }, { "3.5 GB of 15 GB used", "15 GB 중 3.5 GB 사용" },
                { "4.5 out of 5", "5점 만점에 4.5점" }, { "Ln 12, Col 5", "줄 12, 열 5" }, { "Top 10", "상위 10" }, { "3-5 business days", "영업일 기준 3~5일" },
                { "3 of 12 files copied", "파일 12개 중 3개 복사됨" }, { "Copying 3 of 12 files", "파일 복사 중 (3/12)" }, { "Downloaded 3 of 12 files", "파일 12개 중 3개 다운로드됨" },
                { "Uploading 3 of 12", "업로드 중 (3/12)" }, { "Loading 2 of 8 pages", "8페이지 중 2페이지 불러오는 중" }, { "Showing 10 of 250", "250개 중 10개 표시" },
                { "12 of 15 people found this review helpful", "15명 중 12명이 도움이 되었다고 함" }, { "Ships in 2 days", "2일 후 발송" },
                { "Saved 4 of 12 files.", "파일 12개 중 4개 저장됨" }, { "Ships on Friday.", "금요일 발송" }, { "Completed in 3 minutes", "3분 만에 완료됨" },
                { "Closed on Sunday.", "일요일 휴무" }, { "Ships from and sold by Acme Corp.", "Acme Corp에서 발송 및 판매" }, { "Sold by Acme Corp", "판매자: Acme Corp" },
                { "1.2M views · 3 days ago", "조회수 120만회 · 3일 전" }, { "Reviews (12)", "리뷰 (12)" },
                { "SECTION A-A", "단면 A-A" }, { "TYPICAL SECTION B-B", "표준 단면 B-B" }, { "DETAIL A", "상세 A" }, { "VIEW A-A", "A-A 보기" }, { "REV. A", "개정 A" },
                { "SCALE 1:100", "축척 1:100" }, { "SLOPE 1:1.5", "경사 1:1.5" }, { "DRAWING NO. C-101", "도면 번호 C-101" }, { "Invoice No. 12345", "송장 번호 12345" },
                { "Approved by: Jane Sample", "승인자: Jane Sample" }, { "PLAN VIEW", "평면도" }, { "Berth No. 1", "선석 No. 1" }, { "Caisson 12", "케이슨 12" },
                { "SURCHARGE LOAD 10 kN/m2", "상재하중 10 kN/m2" }, { "Surcharge 10 kPa", "상재하중 10 kPa" }, { "Wave period T = 12.0 s", "파주기 T = 12.0 s" }, { "Settlement 25 mm", "침하량 25 mm" },
                { "Safety factor: 1.25", "안전율: 1.25" }, { "CAISSON (L=20 m, B=15 m)", "케이슨 (L=20 m, B=15 m)" }, { "Rebar D22@200", "철근 D22@200" }, { "SCALE = 1/200", "축척 1/200" },
                { "SEE DETAIL A", "상세 A 참조" }, { "SEE NOTE 3", "주 3 참조" }, { "REFER TO DRAWING NO. S-201", "도면 번호 S-201 참조" }, { "ALL DIMENSIONS ARE IN MILLIMETERS UNLESS OTHERWISE NOTED.", "모든 치수의 단위는 mm (별도 표기 제외)" },
                { "WAVE DIRECTION SSW", "파향 SSW" }, { "Thickness 300 mm", "두께 300 mm" }, { "Volume 1,200 m3", "부피 1,200 m3" }, { "Factor of safety against sliding 1.35", "활동 안전율 1.35" },
                { "3. CONCRETE COVER SHALL BE AT LEAST 80 mm.", "3. 피복두께는 80 mm 이상일 것" }, { "Compressive strength shall be 30 MPa.", "압축강도는 30 MPa일 것" }, { "2. ALL ELEVATIONS ARE IN METERS.", "2. 모든 표고의 단위는 m" },
                { "The factor of safety against sliding and overturning shall not be less than 1.2.", "활동·전도 안전율은 1.2 이상일 것" }, { "JOB NO. 24-103", "작업 번호 24-103" }, { "The meeting shall be 3 hours.", null },
                { "Concrete cover shall be 80 mm minimum.", "피복두께는 80 mm 이상일 것" }, { "Water depth shall not exceed 12 m.", "수심은 12 m 이하일 것" },
                { "Cover letter 2", null }, { "Draft 3", null }, { "Settlement of $25", null }, { "Dredging of 12 m", null }, { "Curing 28 days", null }, { "Volume 1.2M", null }, { "Volume 80%", null }, { "Crown Heights", null },
                { "Start recording", "녹화 시작" }, { "I agree", "동의합니다" }, { "Good", "좋음" }, { "Same", "같음" }, { "Revoke", "철회" },
                { "Extensions (3)", "확장 프로그램 (3)" }, { "Branches: 3", "브랜치: 3" }, { "History 12", "기록 12" }, { "Open: 3", "열림: 3" }, { "Issues 12 · Branches 3", "이슈 12 · 브랜치 3" },
                { "Status: Open", "상태: 열림" }, { "State: Disabled", "상태: 사용 안 함" }, { "Quality: Auto", "품질: 자동" }, { "Sort by: Newest", "정렬 기준: 최신순" }, { "Dark mode: Off", "다크 모드: 꺼짐" },
                { "Battery: Low", "배터리: 부족" }, { "Billing: Monthly", "결제: 월간" }, { "Repeat: Monthly", "반복: 매월" }, { "Status: Closed · Priority: High", "상태: 닫힘 · 우선순위: 높음" },
                { "[Solved]", "[해결됨]" }, { "[edit]", "[편집]" }, { "Duration: 5:32", "길이: 5:32" }, { "Country/Region", "국가/지역" }, { "Mute for 1 hour", "1시간 동안 음소거" },
                { "Author: Mark", null }, { "type: text", null }, { "Status: Open the file", null }, { "Title: Home", null }, { "[x86]", null },
                { "First seen 3 days ago", "3일 전 처음 발견" }, { "First published in 2019", "2019년 처음 발행" }, { "Built in 1990", "1990년 건축" }, { "Closed Sunday", "일요일 휴무" }, { "Sun 5", "5일 일요일" }, { "Mar", "3월" },
                { "Delivered by May 3", "5월 3일까지 배송" }, { "Submitted by May 3", "5월 3일까지 제출" }, { "2-3 billion people", "20억~30억 명" }, { "HK$1.2 billion", "12억 홍콩 달러" }, { "▼ 5 points", null }, { "Active since 2019", null }, { "Checked in yesterday", null }, { "Get $10", null }, { "3 MB of 10 MB", "10 MB 중 3 MB" }, { "8GB/256GB", "8GB/256GB" },
                { "SECTION C-C'", "단면 C-C'" }, { "SCALE : 1/100", "축척 1/100" }, { "Sort by: New", "정렬 기준: 최신순" }, { "Color: Clear", "색상: 투명" }, { "Camera: Back", "카메라: 후면" },
                { "From: 05/03/2024", "05/03/2024부터" }, { "To: $50", "$50까지" }, { "From: Anna", null }, { "Radius: 5", null }, { "Open (12)", "열림 (12)" }, { "Right?", null }, { "Right", "오른쪽" },
                { "> 30 days", null }, { "+$10/month", null }, { "+ Create new project", "+ 새 프로젝트 만들기" }, { "+ New project", "+ 새 프로젝트" }, { "5 years + 2 months", "5년 + 2개월" }, { "$1.2 billion", "12억 달러" },
                { "Yield strength of rebar", "철근의 항복강도" }, { "Backfill behind the quay wall", "안벽 뒤의 뒤채움" }, { "Fender for quay wall", "안벽에 대한 방충재" }, { "Terms of service", "서비스 약관" },
                { "Closed today", "오늘 휴무" }, { "Closed this week", "이번 주 닫힘" }, { "Ships From Warehouse", "창고에서 발송" }, { "Order status: Delivered", "주문 상태: 배송됨" }, { "Colour: Navy", "색상: 네이비" }, { "25 knots", "25노트" },
                { "I. General", "I. 일반" }, { "Confirm appointment", "예약 확인" }, { "View: 3", null }, { "Chapter 3", null }, { "Windows 11", "Windows 11" }
            }, delegate(string s) { string ko; return book.TryTranslateLabel(s, out ko) ? ko : null; });

            // 대문자 한 낱말: 사전·용어집에 있으면 옮기고, 이름과 짧은 약어는 그대로 둔다
            f.All("영어로 남은 대문자 낱말", new[] { "CANCEL", "PAUSE", "RESET", "RESUME", "LOGOUT", "UNDO", "BERTH", "QUAY", "VESSEL" }, s => !LocalTranslator.IsNameInCapitals(s, null, book));
            f.All("이름인데 옮길 낱말로 본 것", new[] { "PIANC", "NOAA", "NASA", "UNESCO", "TOYOTA", "GPU", "FAQ", "CC" }, s => LocalTranslator.IsNameInCapitals(s, null, book));

            // 틀에 맞는 듯해도 뜻이 갈리는 글은 번역기에 맡긴다
            f.All("틀로 옮기면 안 되는 글", new[] { "4K videos", "100 shares", "5 characters", "May 2024.", "Chapter 3", "555-1234", "2024-12", "Room 101", "2 of 3 required reviews", "Used 3 of 5 licenses" },
                delegate(string s) { string ko; return !LabelPatterns.TryTranslate(s, out ko); });
            f.Expect(LabelPatterns.Amount("1.2", "K") == "1.2천" && LabelPatterns.Amount("12", "K") == "1.2만" && LabelPatterns.Amount("1.2", "M") == "120만" &&
                LabelPatterns.Amount("3.4", "B") == "34억", "큰 수 읽기");

            // 모두 대문자인 글을 보통 글로 바꿀 때, 기호로 쓴 한 글자는 대문자로 둔다
            f.Expect(TranslationPipeline.NormalizeAllCaps("TYPE B").EndsWith(" B", StringComparison.Ordinal) &&
                TranslationPipeline.NormalizeAllCaps("CREATE A NEW FILE").IndexOf(" a new", StringComparison.Ordinal) > 0, "대문자 글");

            // 'a' 가 든 이름표를 깨진 글로 보지 않는다
            f.All("영어로 남은 이름표", new[] { "Add a tag", "Create a list", "Pick a file", "C++ Tutorial", "Vitamin C", "50% off", "[Solved]", "Price ($)", "Weight (%)", "Status: [Open]", "import data" },
                s => Alone(s).Count == 1);

            // 코드 설명 창: 함수 이름을 우리말로 풀 때 "Windows"·"Go" 를 상표 이름으로 보지 않는다
            f.Each(new[,] { { "openWindows", "창 열기" }, { "goBack", "뒤로 이동" }, { "goHome", "홈 이동" } }, s => CodeExplainer.DescribeIdentifierKorean(s, book));
        }

        private static void Templates(Findings f)
        {
            f.Each(new[,]
            {
                { "Sign in to GitHub", "GitHub에 로그인" }, { "Sign up for GitHub", "GitHub 가입" }, { "Open in VS Code", "VS Code에서 열기" }, { "Open in Excel", "Excel에서 열기" },
                { "Connect to Wi-Fi", "Wi-Fi에 연결" }, { "Search YouTube", "YouTube 검색" }, { "Waiting for github.com", "github.com 대기 중" },
                { "Sign in to your account", null }, { "Sign in to continue", null }, { "Sign up for free", null }, { "Connect to Server", null }, { "Search Files", "파일 검색" },
                { "Search everything", null }, { "Open in Preview", null }, { "Waiting for John", null },
                { "1.5 to 2.0", "1.5~2.0" }, { "10-20 m", "10~20 m" },
                { "555-1234", null }, { "2024-12", null }, { "2025-26", null }, { "010-1234", null }, { "24-7", null }
            }, delegate(string s) { string ko; return TranslationPipeline.TryTranslateDynamicTemplate(s, out ko) ? ko : null; });
            f.Expect(TranslationPipeline.IsNumberRange("1.5 to 2.0") && !TranslationPipeline.IsNumberRange("555-1234"), "숫자 범위");
            // 번역기에 보내지 않고 숨기는 말. 큰 수는 단위까지 함께 숨긴다(수만 숨기면 "$1.2 billion" 이 1.2억 달러가 된다)
            f.Each(new[,]
            {
                { "The project cost $1.2 billion last year.", "12억 달러" }, { "About 2.5 billion people use it.", "25억 명" }, { "They raised €3.4 million in May.", "340만 유로" },
                { "The budget is 1.25 trillion won.", "1조 2,500억 원" }, { "It has 250 billion downloads.", "2,500억" }, { "We paid $30 thousand for it.", "3만 달러" }, { "About 3 million users", "" },
                { "The house sold for $100K.", "10만 달러" }, { "They raised $25M last week.", "2,500만 달러" }, { "It costs $2-3M to build.", "200만~300만 달러" }, { "They paid HK$1.2 billion for it.", "12억 홍콩 달러" },
                { "Edit the .mcp.json file first.", ".mcp.json" },
                { "Add 1½ cups of flour.", "1½" }, { "Install .NET to run this app.", ".NET" }, { "The plate covers 25 cm² of soil.", "cm²" }
            }, s => string.Join(", ", TranslationPipeline.PreprocessForEngine(s, true, false).Tokens.ToArray()));
            // 번역기가 뜻을 거꾸로 옮기는 "no more than" 은 고쳐 보낸다. 외부 AI 에는 원문 그대로 보낸다
            f.Each(new[,]
            {
                { "No more than 5 files can be added.", "Up to 5 files can be added." }, { "Files must be no more than five pages long.", "Files must be up to five pages long." }, { "There is no more than this.", "There is no more than this." },
                { "Take no more than twice a day.", "Take at most 2 times a day." }, { "No more than half of the members agreed.", "Half or less of the members agreed." }, { "Over 100K people attended.", "Over 100,000 people attended." },
                { "Password must be at least 8 but no more than 20 characters long.", "Password must be between 8 and 20 characters long." }, { "At least 8 characters and at most 20.", "Between 8 and 20 characters." }, { "Use at least 2 digits and no more than 3 symbols.", "Use at least 2 digits and up to 3 symbols." }, { "You must not be more than 10 minutes late.", "You must not be more than 10 minutes late." }, { "Choose at least 2 but no more than 5 topics.", "Choose at least 2 but up to 5 topics." }
            }, s => TranslationPipeline.PreprocessForEngine(s, true).Text);
            f.Expect(TranslationPipeline.PreprocessForEngine("No more than 5 files can be added.", false).Text == "No more than 5 files can be added.", "외부 AI 에 고친 글을 보냄");
            // 다 쓴 수로 옮겨 온 답을 짧게 줄인다(원문 → 답 → 줄인 답)
            string[,] amounts =
            {
                { "The house sold for $100K.", "집은 $100,000에 팔렸다.", "집은 10만 달러에 팔렸다." }, { "More than $1B was donated.", "1,000,000,000명 이상이 기부되었습니다.", "10억 달러 이상이 기부되었습니다." },
                { "Sales grew from $1.2 million to $3.4 billion.", "매출은 $1,200,000에서 $3,400,000,000로 늘었다.", "매출은 120만 달러에서 34억 달러로 늘었다." },
                { "We paid $1K to 1,000 people.", "우리는 1,000명에게 $1,000를 지불했습니다.", "우리는 1,000명에게 1,000 달러를 지불했습니다." }
            };
            for (int i = 0; i < amounts.GetLength(0); i++)
            {
                string korean = amounts[i, 1];
                bool all = TranslationPipeline.ShortenAmounts(amounts[i, 0], ref korean);
                f.Expect(all && korean == amounts[i, 2], amounts[i, 1] + " → " + korean);
            }
            f.Each(new[,]
            {
                { "4.2 피복층은", "4.2 피복층" }, { "설정은", "설정" }, { "좋은", "좋은" }, { "같은", "같은" }, { "움직이는", "움직이는" }, { "있는", "있는" }, { "값은", "값" },
                { "수줍은", "수줍은" }, { "얼어붙은", "얼어붙은" }, { "빛나는", "빛나는" }, { "불타는", "불타는" }, { "죽어가는", "죽어가는" }, { "지나가는", "지나가는" }, { "하찮은", "하찮은" },
                { "폭이 좁은", "폭이 좁은" }, { "시작은", "시작" }
            }, TranslationPipeline.StripTopicParticle);
        }

        private static void Repairs(string appDirectory, string tempDataDir, Findings f)
        {
            string[,] slips =
            {
                { "Good", "좋", "좋은" }, { "Movies", "분류: 영화", "영화" }, { "Category: Books", "책", "카테고리: 책" }, { "Category: Books", "분류: 책", "카테고리: 책" }, { "Category: Books", "카테고리: 책", "카테고리: 책" },
                { "Upload complete", "업로드 됨", "업로드됨" }, { "3 days ago", "3 일 전", "3일 전" }, { "Search music", "검색 음악", "음악 검색" },
                { "Search results", "검색 결과", "검색 결과" }, { "Waiting for approval", "승인을 기다리기", "승인 대기 중" }, { "Set as default", "기본값으로 설정Set as default", "기본값으로 설정" },
                { "Search agents...", "검색 에이전트...", "에이전트 검색..." }, { "Search and Replace", "검색 및 바꾸기", "검색 및 바꾸기" }, { "Search trends", "검색 트렌드", "검색 트렌드" },
                { "Search failed", "검색 실패", "검색 실패" }, { "Soon", "곧", "곧" }, { "Small", "작", "작은" }, { "Better", "더 나", "더 나은" }, { "Narrow", "좁", "좁은" },
                { "Available", "사용할 수 있", "사용할 수 있는" }, { "Growing", "성장하", "성장하는" }, { "Shining", "빛나", "빛나는" }, { "Start", "시작", "시작" }, { "Me", "나", "나" },
                { "Loading", "과부하", "과부하" }, { "Acting", "배우", "배우" }, { "Classics", "분류: 고전", "고전" }, { "Subcategory", "분류: 하위 범주", "하위 범주" },
                { "Classification: Secret", "분류: 비밀", "분류: 비밀" }, { "Genre: Action", "분류: 액션", "분류: 액션" }, { "Template", "분류: 분류: 분류:", "Template" },
                { "Checkout to...", "관련 리뷰: Checkout to...", "Checkout to..." }, { "Waiting for players to join", "플레이어가 합류하기를 기다리며", "플레이어가 합류하기를 기다리며" },
                { "Steel pipe pile D1016 t14", "강관말뚝 D1016 t14는", "강관말뚝 D1016 t14" }, { "Version 3", "버전 3", "버전 3" },
                { "No. 3 Generator", "아니. 3 발전기", "No. 3 발전기" }, { "Question No. 3", "질문 아니요. 3", "질문 No. 3" }, { "No. 3 people came.", "아니요. 3명이 왔습니다.", "No. 3명이 왔습니다." }, { "Is it 3? No.", "3인가요? 아니요.", "3인가요? 아니요." },
                { "Apps you can use", "사용할 수있는 앱", "사용할 수 있는 앱" }, { "Help for users", "사용자를위한 도움말", "사용자를 위한 도움말" }, { "Connectors in this product", "커넥터는이 제품에 있습니다", "커넥터는 이 제품에 있습니다" },
                { "This young man", "젊은이 한 명", "젊은이 한 명" }, { "Up to $20", "최대 $ 20", "최대 $20" }, { "Up to $ 20", "최대 $ 20", "최대 $ 20" }
            };
            for (int i = 0; i < slips.GetLength(0); i++)
            {
                string once = LabelPatterns.Fix(slips[i, 0], slips[i, 1]);
                f.Expect(once == slips[i, 2], slips[i, 1] + " → " + once + " (맞는 답: " + slips[i, 2] + ")");
                f.Expect(LabelPatterns.Fix(slips[i, 0], once) == once, "두 번 고치면 달라짐: " + once);
            }
            f.Expect(LabelPatterns.Fix("", "3 일") == "3 일" && LabelPatterns.Fix("x", "") == "", "빈 글");

            // 예전 판이 저장한 번역 기억도 읽을 때 바로잡는다(지우지 않는다)
            string dir = Path.Combine(tempDataDir, "oldcache");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "translation-cache.tsv"), "Good\t좋\nMovies\t분류: 영화\nThe trial period is 7 days.\t체험 기간은 7 일입니다.\nKeep this one\t이것은 그대로\n" +
                "The company earned $1.2 billion last year.\t이 회사는 작년에 1.2억 달러를 벌었습니다.\nThe town earned $1.2 billion last year.\t이 도시는 작년에 12억 달러를 벌었습니다.\n" +
                "No more than 5 files can be added.\t5개 이상의 파일을 추가할 수 있습니다.\nNo more than 5 people can join.\t5명 이상은 참여할 수 없습니다.\n" +
                "claude:claude-haiku-5-5\u001fThe room is 25 m² in size.\t방은 25㎡입니다.\nThe room is 25 m² in size.\t방은 25㎡입니다.\ndeepl\u001fAdd 1½ cups of milk.\t우유 1과 1/2컵을 넣으세요.\n", new UTF8Encoding(false));
            using (var engine = new OfflineEngine(Path.Combine(appDirectory, "engine"), dir))
            {
                // 외부 AI 의 답은 "25㎡"처럼 달리 적었어도 버리지 않는다. 버리면 켤 때마다 다시 묻는다
                string paid;
                f.Expect(engine.TryGetCached("The room is 25 m² in size.", "claude:claude-haiku-5-5", out paid) && engine.TryGetCached("Add 1½ cups of milk.", "deepl", out paid), "외부 AI 의 답을 번역 기억에서 버림");
                f.Expect(!engine.TryGetCached("The room is 25 m² in size.", out paid), "단위가 깨진 번역을 남겨 둠");
                f.Each(new[,]
                {
                    { "Good", "좋은" }, { "Movies", "영화" }, { "The trial period is 7 days.", "체험 기간은 7일입니다." }, { "Keep this one", "이것은 그대로" },
                    // 금액이나 뜻이 틀린 옛 번역은 버리고 다시 옮긴다
                    { "The company earned $1.2 billion last year.", null }, { "The town earned $1.2 billion last year.", "이 도시는 작년에 12억 달러를 벌었습니다." },
                    { "No more than 5 files can be added.", null }, { "No more than 5 people can join.", "5명 이상은 참여할 수 없습니다." }
                }, delegate(string s) { string ko; return engine.TryGetCached(s, out ko) ? ko : null; });
            }
        }

        // 화면에 그 줄 하나만 있을 때 번역할 글로 남는 것
        private static List<DetectedLine> Alone(string text)
        {
            return TextFilters.FindPassages(new List<DetectedLine> { new DetectedLine(text, new Rectangle(100, 100, Math.Max(30, text.Length * 8), 18), 90f) }, new List<TextPatch>(), true, Point.Empty);
        }

        private static void ProseOrCode(Findings f)
        {
            f.All("영어로 남은 글", new[]
            {
                "For more information, visit https://example.com/docs and read the guide.",
                "Contact us at support@example.com if you have any questions about your order.",
                "For more on the subject, see https://example.com/wiki/Breakwater_(structure) and the list of links in it.",
                "import duties may apply to some of the items in your order.",
                "if you have not received the email within 5 minutes, check the spam folder.",
                "for the meeting in room 4 at 10:30",
                "class starts in the main hall at 9:15 every day",
                "You can change this in the Settings > Privacy page at any time.",
                "File > Settings > Editor",
                "git has a --force option that you can use to overwrite the branch on the server.",
                "https://example.com/docs is the place where you can find all of the documents for the project.",
                "The survey data is stored in /data/harbor_2/seabed/survey_1.xyz on the server for the team.",
                "Visit https://example.com for details", "Please contact us at support@example.com",
                "import tariffs", "import restrictions", "git clone copies a repository to your computer", "(a) submit the drawings to the engineer for approval;",
                "npm install failed", "docker build failed", "git push failed", "SUN MON TUE WED THU FRI SAT"
            }, s => Alone(s).Count == 1);
            f.All("번역하면 안 되는 코드", new[]
            {
                "for (int i = 0; i < 10; i++) {", "if (value == null) return false;", "import numpy as np", "from typing import List, Optional",
                "def translate(text, target):", "for name in names:", "while True:", "#include <stdio.h>", "SELECT * FROM users WHERE id = 1;",
                "npm install --save-dev typescript", "git commit -m \"fix\"", "npm install", "git checkout -b fix-the-error-in-the-server-file",
                "from datetime import datetime as dt", "from flask import Flask, request, jsonify", "files = [filename]", "items: [String]", "$value", "%PATH%", "git status", "kubectl get pods", "cargo build", "return total;",
                "import os.path", "Point(10, 20)", "Decimal('2.50')", "size + 1", "docker run -it --rm -v data:/data the-image-for-the-server", "curl -L https://example.com/how-to-get-the-data-for-the-user"
            }, s => Alone(s).Count == 0);
            f.All("번역하면 안 되는 주소", new[]
            {
                "https://example.com/questions/1234567/how-to-convert-a-string-to-an-int-in-java", "Source: https://www.example.com/how-to-use-the-new-editor-for-your-data",
                "const page = \"https://example.com/what-is-the-best-way-to-save\";", "fetch(\"https://example.com/how-to-get-the-data-for-the-user\")",
                "D:\\Projects\\Notes on the data for the client.docx", "/data/notes/what-is-the-best-way-to-save-for-your-retirement",
                "example.com/questions/how-to-convert-a-string-to-an-int-in-java", "Email: support@example.com"
            }, s => Alone(s).Count == 0);

            // 한 줄씩은 이름표 같은 import 줄도 모이면 코드다
            string[] imports = { "import contextlib", "import os", "import re", "import fnmatch", "import functools", "import itertools", "import operator", "import stat" };
            List<DetectedLine> block = imports.Select((s, i) => new DetectedLine(s, new Rectangle(60, 40 + i * 19, s.Length * 8, 16), 92f)).ToList();
            f.Expect(TextFilters.FindPassages(block, new List<TextPatch>(), true, Point.Empty).Count == 0, "import 묶음을 번역함");

            // 문장 속의 주소는 용어집이 건드리지 않는다
            foreach (string address in new[] { "info@breakwater.example.org", "https://www.overtopping-manual.example.com", "www.breakwater.example.org/mooring", "D:\\Projects\\Breakwater\\Caisson\\layout.dwg", "/data/harbor/seabed/survey.xyz" })
            {
                ProtectedText hidden = TranslationPipeline.PreprocessForEngine("Please send the caisson drawing to " + address + " before the end of the week.", true);
                f.Expect(hidden.Tokens.Contains(address) && hidden.Tokens.Contains("케이슨"), "주소를 지키지 못함: " + address + " → " + string.Join(" / ", hidden.Tokens.ToArray()));
            }
            // 문장의 닫는 괄호는 주소가 아니고, 주소 안에서 짝이 맞는 괄호는 주소다
            foreach (string address in new[] { "https://example.com/docs", "https://example.com/wiki/Quay_(structure)", "www.example.com/docs" })
                f.Expect(TranslationPipeline.PreprocessForEngine("Read the guide (see " + address + ") before you start.", true).Tokens.Contains(address), "괄호 속 주소: " + address);
        }

        private static void Bullets(Findings f)
        {
            string[] items =
            {
                "Fixed a crash that happened when the window was closed",
                "Improved the speed of the first page after a restart",
                "Added a button that clears the search box at the top"
            };
            var bare = new List<DetectedLine>();    // 점을 빼고 읽은 줄(내장 읽기)
            var whole = new List<DetectedLine>();   // 점까지 한 상자로 잡은 줄(PP-OCR)
            using (var bmp = new Bitmap(640, 240, PixelFormat.Format32bppRgb))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                using (var font = new Font("Segoe UI", 16f, GraphicsUnit.Pixel))
                {
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    g.Clear(Color.White);
                    for (int i = 0; i < items.Length; i++)
                    {
                        int y = 30 + i * 26;
                        g.FillEllipse(Brushes.Black, 40, y + 8, 7, 7);
                        g.DrawString(items[i], font, Brushes.Black, 60, y);
                        int width = (int)g.MeasureString(items[i], font).Width;
                        bare.Add(new DetectedLine(items[i], new Rectangle(62, y + 2, width - 4, 20), 95f));
                        whole.Add(new DetectedLine(items[i], new Rectangle(38, y + 2, width + 20, 20), 95f));
                    }
                    g.DrawString("N E W   F E A T U R E S", font, Brushes.Black, 40, 160);
                }
                List<Rectangle> dots = TextFilters.FindInkBullets(bmp, bare);
                int merged = TextFilters.FindPassages(bare, new List<TextPatch>(), true, Point.Empty, dots).Count;
                f.Expect(dots.Count == 3 && merged == 3, "목록이 붙음: 점 " + dots.Count + "개, 덩어리 " + merged + "개");

                dots = TextFilters.FindInkBullets(bmp, whole);
                f.Expect(dots.Count == 3 && whole.All(l => l.Area.Left > 47 && l.Area.Left <= 64), "점을 덮는 상자: " + string.Join(" ", whole.Select(l => l.Area.Left.ToString()).ToArray()));

                var spaced = new List<DetectedLine> { new DetectedLine("NEW FEATURES", new Rectangle(40, 162, 180, 20), 95f) };
                TextFilters.FindInkBullets(bmp, spaced);
                f.Expect(spaced[0].Area.Left == 40, "자간을 넓힌 글의 첫 글자를 점으로 봄");
            }

            var lines = new List<DetectedLine>
            {
                new DetectedLine("You can change this at any time from the", new Rectangle(100, 100, 400, 20), 95f),
                new DetectedLine("settings.", new Rectangle(100, 124, 70, 20), 95f),
                new DetectedLine("Settings", new Rectangle(700, 124, 70, 20), 95f),
                new DetectedLine("settings.", new Rectangle(100, 400, 70, 20), 95f)
            };
            f.Expect(TextFilters.IsParagraphTail(lines[1], lines) && !TextFilters.IsParagraphTail(lines[2], lines) && !TextFilters.IsParagraphTail(lines[3], lines), "문단의 마지막 줄");

            // 표의 행은 따로 옮기고, 두 단으로 된 기사의 문단은 하나로 옮긴다
            Func<int, int, string[], IEnumerable<DetectedLine>> column = (x, wide, texts) => texts.Select((s, i) => new DetectedLine(s, new Rectangle(x, 100 + i * 25, wide > 0 ? wide : s.Length * 8, 18), 95f));
            Func<IEnumerable<DetectedLine>, int> count = all => TextFilters.FindPassages(all.ToList(), new List<TextPatch>(), true, Point.Empty).Count;
            int rows = count(column(40, 0, new[] { "Harbor master plan review", "Quay wall design report", "Dredging volume estimate" }).Concat(column(420, 0, new[] { "Approved", "Pending", "Approved" })));
            int article = count(column(40, 350, new[] { "The new terminal at the port of", "Sampleton opened on Monday, and the", "Town Council already plans more." })
                .Concat(column(440, 350, new[] { "Ships now wait for less than a", "Day before they can enter the", "Harbor, half of the old time." })));
            f.Expect(rows == 6 && article == 2, "표 " + rows + "/6칸, 두 단 기사 " + article + "/2문단");
            string[] numbered = { "(a) the contractor shall submit the drawings", "(b) the engineer shall check the drawings", "(c) the owner shall approve the drawings" };
            f.Expect(count(column(40, 0, numbered)) == 3, "(a) (b) (c) 항목이 붙음");
            int section = count(column(40, 0, new[] { "The rules for the storage of dangerous goods in paragraph", "(b) of this section do not apply to ships in the harbour" }));
            int steps = count(column(40, 0, new[] { "The contractor is required to", "(a) submit the drawings to the engineer; and", "(b) obtain the approval of the owner; and", "(c) start the work within ten days" }));
            int notes = count(new[] { new DetectedLine("GENERAL NOTES", new Rectangle(40, 75, 110, 18), 95f) }.Concat(column(40, 420, new[] { "ALL CONCRETE FOR CAISSONS SHALL BE GRADE C40 AND THE", "REINFORCEMENT SHALL HAVE A COVER OF AT LEAST 75 MM", "UNLESS OTHERWISE NOTED ON THE DETAILED DRAWINGS OF", "THE CONTRACTOR AND APPROVED BY THE ENGINEER" }))
                .Concat(column(560, 0, new[] { "LEGEND", "EXISTING WALL", "ROCK FILL", "ARMOR STONE" })));
            int clause = count(new[] { new DetectedLine("1. The drawings have to be submitted for approval to the", new Rectangle(40, 100, 400, 18), 95f), new DetectedLine("Office of Harbours and Bridges before the work starts", new Rectangle(58, 122, 390, 18), 95f) });
            int ticks = count(column(40, 0, new[] { "v Open the report from last week", "vY Only members can see this page" }));
            f.Expect(section == 1 && steps == 4 && notes == 6 && clause == 1 && ticks == 2, "이어진 (b) " + section + "/1, 이어 적은 (a) (b) (c) " + steps + "/4, 대문자 주기와 범례 " + notes + "/6, 대문자로 이어진 번호 항목 " + clause + "/1, 체크 목록 " + ticks + "/2");
        }

        // 표의 값 칸, 글 앞의 표시, 색을 채운 꼬리표처럼 그려진 모양을 보아야 아는 것들
        private static void Drawn(string appDirectory, string data, Findings f)
        {
            Func<int, int, string[], List<DetectedLine>> column = (x, wide, texts) => texts.Select((s, i) => new DetectedLine(s, new Rectangle(x, 100 + i * 25, wide > 0 ? wide : s.Length * 7, 18), 95f)).ToList();
            Func<IEnumerable<DetectedLine>, List<DetectedLine>> passages = all => TextFilters.FindPassages(all.ToList(), new List<TextPatch>(), true, Point.Empty);

            // 설명과 값으로 된 표는 칸마다, 두 단으로 된 글은 문단마다 옮긴다
            string[] rows = { "Show the preview of a message on the lock screen", "Download large attachments only on a wireless network", "Delete messages from the trash folder after some days" };
            string[] values = { "Always", "Never", "Every month" };
            int far = passages(column(40, 0, rows).Concat(column(560, 0, values))).Count, near = passages(column(40, 0, rows).Concat(column(430, 0, values))).Count;
            int right = passages(column(40, 0, rows).Concat(values.Select((s, i) => new DetectedLine(s, new Rectangle(640 - s.Length * 7, 100 + i * 25, s.Length * 7, 18), 95f)))).Count;
            f.Expect(far == 6 && near == 6 && right == 6, "값 칸이 있는 표 " + far + "/" + near + "/" + right + " (맞는 답 6칸)");
            int article = passages(column(40, 400, new[] { "The new terminal at the port was opened by the mayor", "Monday morning after two years of work, and the first", "ferry to the island left at noon with eighty guests", "on board who had waited since the early morning" })
                .Concat(column(600, 400, new[] { "Ships from thirty countries will soon use the pier", "number seven, which is longer than the older ones", "between the lighthouse and the famous fish market", "where the old boats were repaired until last year" }))).Count;
            int beside = passages(column(40, 500, new[] { "The new terminal at the port was opened yesterday by the mayor of", "the city, who thanked the workers for their patience during the last", "Monday meeting. the owner of the ferry told us that the first ship", "leaves at noon and that every guest gets a small present from the", "Harbor Master on the way to the island." })
                .Concat(column(640, 0, new[] { "Overview", "Timetable", "Prices and tickets", "How to get there", "Contact us" }))).Count(l => l.Area.Left < 600);
            f.Expect(article == 2 && beside == 1, "두 단 글 " + article + "/2, 목차 옆 문단 " + beside + "/1");
            List<DetectedLine> item = passages(new[] { new DetectedLine("1. Download the installer from the start page and save it in a folder that you", new Rectangle(60, 100, 540, 18), 95f), new DetectedLine("can find again.", new Rectangle(82, 122, 100, 18), 95f) });
            f.Expect(item.Count == 1 && item[0].LineCount == 2, "번호 항목의 둘째 줄이 떨어짐");

            // 값이 가격뿐인 표: 가격은 옮길 글이 아니라서 먼저 빠진다. 그래도 설명 세 줄이 한 문단이 되면 안 된다
            List<DetectedLine> prices = column(40, 0, new[] { "Replacement of the front brake pads and discs", "Repair of a flat tyre including the balancing", "Battery test and cleaning of the contacts" });
            prices.AddRange(new[] { "$249.00", "$89.50", "$15.00" }.Select((s, i) => new DetectedLine(s, new Rectangle(640 - s.Length * 7, 100 + i * 25, s.Length * 7, 18), 95f)));
            using (var page = new Bitmap(900, 300, PixelFormat.Format32bppRgb))
            using (var translator = new LocalTranslator(appDirectory, data))
            {
                using (Graphics g = Graphics.FromImage(page)) g.Clear(Color.White);
                var options = new TranslationOptions { UseOfflineEngine = true, UseUiAutomation = false, SkipCodeAndKorean = true, DisplayMode = TranslationDisplayMode.SinglePassFast,
                    Backend = new BackendConfig { Mode = TranslationBackendMode.OfflineBergamot }, TargetWindow = IntPtr.Zero, WindowBounds = new Rectangle(Point.Empty, page.Size) };
                var call = new object[] { page, options, options.Backend.CacheNamespace, prices, null, null, false, null, null };
                typeof(LocalTranslator).GetMethod("PrepareTranslationsFrom", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).Invoke(translator, call);
                int apart = ((List<TextPatch>)call[7]).Count + ((List<DetectedLine>)call[8]).Count;
                f.Expect(apart == 3, "가격표의 설명 " + apart + "/3줄");
            }

            Func<string, float, int, Action<Graphics>, Bitmap> draw = delegate(string text, float px, int x, Action<Graphics> mark)
            {
                var bmp = new Bitmap(480, 60, PixelFormat.Format32bppRgb);
                using (Graphics g = Graphics.FromImage(bmp))
                using (var font = new Font("Segoe UI", px, GraphicsUnit.Pixel))
                {
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    g.Clear(Color.White);
                    mark(g);
                    g.DrawString(text, font, Brushes.Black, x, 16);
                }
                return bmp;
            };
            Func<Bitmap, PageBackdrop> back = delegate(Bitmap bmp)
            {
                BitmapData bits = bmp.LockBits(new Rectangle(Point.Empty, bmp.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
                try { return PageBackdrop.FromLocked(bits, bmp.Width, bmp.Height); }
                finally { bmp.UnlockBits(bits); }
            };

            // 그려진 점이나 동그라미 뒤의 글: 첫 글자 O 와 0 은 글의 것이고, 동그라미를 O 로 읽은 것은 뗀다
            Action<Graphics> dot = g => g.FillEllipse(Brushes.Black, 41, 24, 6, 6), ring = delegate(Graphics g) { using (var pen = new Pen(Color.Black, 1.2f)) g.DrawEllipse(pen, 41, 23, 7, 7); };
            foreach (string[] t in new[] { new[] { "Open the report", "Open the report", "." }, new[] { "Only for members", "Only for members", "." }, new[] { "0 errors in the last run", "0 errors in the last run", "." }, new[] { "OK to print", "OK to print", "." },
                new[] { "Open the report", "Open the report", "o" }, new[] { "Our team in Berlin", "Our team in Berlin", "o" }, new[] { "Call our service team", "OCall our service team", "o" }, new[] { "two screwdrivers", "O two screwdrivers", "o" } })
                using (Bitmap bmp = draw(t[0], 16, 58, t[2] == "." ? dot : ring))
                {
                    var read = new List<DetectedLine> { new DetectedLine(t[1], Rectangle.FromLTRB(38, 17, 60 + t[0].Length * 9, 38), 95f) };
                    int marks = TextFilters.FindInkBullets(bmp, read).Count;
                    f.Expect(marks == 1 && read[0].Text == t[0] && read[0].Area.Left > 50, "표시 뒤의 글 '" + t[1] + "' → '" + read[0].Text + "', 왼쪽 " + read[0].Area.Left + ", 표시 " + marks);
                }

            // 초록 체크 표시 뒤의 수는 글의 것이고, 체크를 J 로 읽은 것만 뗀다
            Action<Graphics> check = delegate(Graphics g) { using (var pen = new Pen(Color.FromArgb(22, 163, 74), 2.2f)) g.DrawLines(pen, new[] { new PointF(27, 28), new PointF(31, 32), new PointF(38, 23) }); };
            foreach (string[] t in new[] { new[] { "50 GB storage", "50 GB storage" }, new[] { "3 projects for free", "3 projects for free" }, new[] { "Daily backups", "J Daily backups" } })
                using (Bitmap bmp = draw(t[0], 14, 50, check))
                {
                    Rectangle text;
                    int end;
                    bool misread;
                    Stage2Polish.FindLeadingIcon(back(bmp), new Rectangle(24, 17, 30 + t[0].Length * 8, 20), Color.White, t[1], out text, out end, out misread);
                    f.Expect(misread == (t[0] != t[1]), "체크 표시 뒤의 글: '" + t[1] + "' 의 첫 낱말을 뗌=" + misread);
                }

            // 둥근 꼬리표: 바탕은 채운 색, 글자는 흰색이고 글자 크기는 꼬리표의 높이가 아니다
            foreach (Rectangle box in new[] { new Rectangle(40, 20, 59, 21), new Rectangle(38, 19, 63, 23) })
                using (var bmp = new Bitmap(200, 60, PixelFormat.Format32bppRgb))
                {
                    using (Graphics g = Graphics.FromImage(bmp))
                    using (var brush = new SolidBrush(Color.FromArgb(185, 28, 28)))
                    using (var font = new Font("Segoe UI Semibold", 12f, GraphicsUnit.Pixel))
                    {
                        g.Clear(Color.White);
                        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                        g.FillEllipse(brush, 40, 20, 21, 21); g.FillEllipse(brush, 78, 20, 21, 21); g.FillRectangle(brush, 50, 20, 39, 21);
                        g.DrawString("Blocked", font, Brushes.White, 45, 22);
                    }
                    TextStyle style = TextStyleAnalyzer.AnalyzeSingle(bmp, box, 1, false, "Blocked");
                    f.Expect(style.FontSizePx <= 14.5f && style.Foreground.G > 150 && style.Background.R > 150 && style.Background.G < 90, "둥근 꼬리표: 크기 " + style.FontSizePx + ", 글자 " + style.Foreground + ", 바탕 " + style.Background);
                }

            // ClearType 으로 그린 흰 글은 흰색이다(획 가장자리의 주황·청록 점이 글자색이 아니다)
            foreach (Color fill in new[] { Color.RoyalBlue, Color.FromArgb(220, 38, 38) })
                using (var bmp = new Bitmap(200, 40, PixelFormat.Format32bppRgb))
                {
                    using (Graphics g = Graphics.FromImage(bmp))
                    using (var font = new Font("Segoe UI", 16f, GraphicsUnit.Pixel)) { g.Clear(fill); TextRenderer.DrawText(g, "Blocked", font, new Point(20, 8), Color.White, fill); }
                    Color core;
                    f.Expect(Stage2Polish.StrokeColor(back(bmp), new Rectangle(20, 8, 70, 22), fill, out core) && core.R > 240 && core.G > 240 && core.B > 240, "흰 글을 다른 색으로 봄 " + core);
                }

            // 읽기 전에 연한 색 상자는 흰 바탕으로 바꾸되, 옅은 회색 글자는 지우지 않는다
            using (var bmp = new Bitmap(320, 80, PixelFormat.Format32bppRgb))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                using (var font = new Font("Segoe UI", 14f, GraphicsUnit.Pixel))
                using (var tint = new SolidBrush(Color.FromArgb(224, 242, 254)))
                {
                    g.Clear(Color.White);
                    g.FillRectangle(tint, 200, 10, 100, 50);
                    TextRenderer.DrawText(g, "Shipping is free", font, new Point(20, 20), Color.FromArgb(205, 205, 205), Color.White);
                    using (var line = new Pen(Color.FromArgb(205, 205, 205))) g.DrawLine(line, 10, 50, 180, 50); // 글자와 같은 색의 가는 테두리는 바탕이 아니다
                }
                bool inverted;
                using (Bitmap clean = ColorControls.PreprocessForOcr(bmp, new Rectangle(Point.Empty, bmp.Size), bmp.Size, out inverted))
                {
                    int ink = 0;
                    for (int y = 20; y < 44; y++) for (int x = 20; x < 130; x++) if (clean.GetPixel(x, y).G < 225) ink++;
                    f.Expect(ink > 60 && clean.GetPixel(250, 30).ToArgb() == Color.White.ToArgb(), "옅은 회색 글자를 지움: 남은 점 " + ink + ", 상자 " + clean.GetPixel(250, 30));
                }
            }

            // 들여쓴 항목은 윗줄보다 안쪽에서 시작한다. 프로필 사진 옆의 이름은 반만 읽은 글이 아니다
            string[] names = { "Getting started", "Install the program", "System requirements" }, ko = { "시작하기", "프로그램 설치", "시스템 요구 사항" };
            using (var bmp = new Bitmap(400, 200, PixelFormat.Format32bppRgb))
            using (var window = new OverlayWindow())
            {
                using (Graphics g = Graphics.FromImage(bmp))
                using (var font = new Font("Segoe UI", 14f, GraphicsUnit.Pixel))
                {
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    g.Clear(Color.White);
                    for (int i = 0; i < 3; i++) g.DrawString(names[i], font, Brushes.Black, 40 + i * 8, 20 + i * 26, StringFormat.GenericTypographic);
                    g.FillEllipse(Brushes.RoyalBlue, 20, 142, 32, 32);
                }
                List<TextPatch> styled = TextStyleAnalyzer.ApplyStylesAndExpand(bmp, names.Select((s, i) => new TextPatch(new Rectangle(39 + i * 8, 22 + i * 26, s.Length * 7, 17), ko[i], Color.Empty, 1, false, null, default(Rectangle), s)).ToList(), OverlayStyleMode.HarmonizedOriginal, true);
                int[] left = window.BuildLayoutForTest(styled, bmp.Size, 48, true).OrderBy(i => i.Area.Top).Select(i => (int)i.TextOriginX).ToArray();
                f.Expect(left.Length == 3 && left[1] - left[0] >= 5 && left[2] - left[1] >= 5, "들여쓴 항목의 시작 자리 " + string.Join(", ", left.Select(v => v.ToString()).ToArray()));
                var person = new DetectedLine("Tessa Sample", new Rectangle(62, 150, 78, 16), 80f);
                f.Expect(!LocalTranslator.IsOrphanOcrFragment(bmp, person, new List<DetectedLine> { person }), "사진 옆의 이름을 버림");
            }
        }

        private static void Terms(string appDirectory, string tempDataDir, Findings f)
        {
            try
            {
                Glossary.Load(appDirectory, tempDataDir);
                f.Note("용어 {0}개", Glossary.Count);
                f.All("용어로 옮겨야 할 글", new[]
                {
                    "The groin protects the beach from wave erosion.", "The surcharge load acts on the quay wall.",
                    "The design wave has a return period of 50 years.", "Check the caisson against sliding."
                }, Glossary.HasMatch);
                f.All("다른 뜻으로 쓴 글", new[]
                {
                    "He pulled a groin muscle during the match.", "A fuel surcharge applies to every order.",
                    "The return period for online orders is 30 days.", "Close the sliding door behind you."
                }, s => !Glossary.HasMatch(s));
                f.Expect(Glossary.CacheTag("A fuel surcharge applies to every order.") == "" && Glossary.CacheTag("The surcharge load acts on the quay wall.") != "", "번역 기억 표시");
                f.Each(new[,] { { "Berth No. 1", "선석 No. 1" }, { "Quay wall No. 2-1", "안벽 No. 2-1" }, { "Breakwater", "방파제" }, { "Change Order No. 12", "설계변경 No. 12" }, { "Plan B", null } },
                    delegate(string s) { string ko; return Glossary.TryExact(s, out ko) ? ko : null; });
                // 문장에서 바꿔 끼울 용어들. 흔한 낱말(pulled, migration …)이 섞여도 항만 글이면 용어를 쓰고, 항만 낱말이 옆에 있어도 다른 뜻이면 쓰지 않는다
                f.Each(new[,]
                {
                    { "The groin was pulled down after the storm damaged the breakwater.", "돌제, 방파제" },
                    { "The filter layer prevents migration of backfill material through the rubble mound.", "필터층, 뒤채움, 사석 마운드" },
                    { "Any missing backfill behind the quay wall shall be replaced.", "뒤채움, 안벽" },
                    { "Apply a resin-based curing compound to the concrete surface.", "양생" },
                    { "Approved Change Orders", "설계변경" }, { "Preliminary cost estimate", "공사비 산출" },
                    { "Vessels wait at the anchorage outside the breakwater.", "정박지, 방파제" },
                    { "He strained his groin during the match.", "" }, { "Run the backfill job for the missing data.", "" }, { "We need to backfill two vacant positions.", "" },
                    { "The UV resin needs two minutes of curing.", "" }, { "Flights to Anchorage start in May.", "" }, { "You can change order details before the shipment leaves.", "" },
                    { "He suffered a groin injury after falling from the wharf.", "부두" }, { "The front fender of the car was damaged when it hit the pier.", "잔교" },
                    { "Run the backfill job for the missing data on the critical path.", "주공정" }, { "Cruise ships stop in Anchorage every summer.", "" }, { "AWS cost estimate summary", "" },
                    { "Traffic live load on the bridge deck is 5 kPa.", "활하중" }, { "The live load time of the page is two seconds.", "" }, { "Design for a 100-year return period.", "재현기간" },
                    { "Read the boring log before you start the excavation.", "시추주상도" }, { "The surcharge fee is added to the invoice.", "" },
                    { "The storm has a 50-year return period and lasts 3 days.", "재현기간" }, { "The fender system must resist truck loads at the berth.", "방충재, 선석" }, { "The rear truck fender is rusty.", "" }, { "The adhesive will cure in 24 hours.", "" }
                }, delegate(string s) { var found = new List<string>(); Glossary.Protect(s, found); return string.Join(", ", found.ToArray()); });

                // 사용자 용어집에 조건 없이 적은 말은 어디서나 쓴다
                string dir = Path.Combine(tempDataDir, "userterms");
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "user-glossary.tsv"), "surcharge\t추가 요금\n", new UTF8Encoding(false));
                Glossary.Load(appDirectory, dir);
                var tokens = new List<string>();
                Glossary.Protect("A fuel surcharge applies to every order.", tokens);
                f.Expect(tokens.Contains("추가 요금"), "사용자 용어집이 이기지 못함");

                // 조건을 이어 적은 줄: + 낱말이 있어야 쓰고, - 낱말이 있으면 쓰지 않는다. 둘 다 있으면 - 가 이긴다
                File.WriteAllText(Path.Combine(dir, "user-glossary.tsv"), "skirt\t스커트 벽\t+pile soil -dress shop\ncollar\t목 고리\t+pile, soil -shirt; dog\n", new UTF8Encoding(false));
                Glossary.Load(appDirectory, dir);
                f.Each(new[,] { { "The skirt goes 3 m into the soil.", "스커트 벽" }, { "The skirt is too long.", "" }, { "The skirt shop is next to the pile.", "" },
                    { "The collar sits on the pile.", "목 고리" }, { "The dog lost its collar in the soil.", "" } },
                    delegate(string s) { var found = new List<string>(); Glossary.Protect(s, found); return string.Join(", ", found.ToArray()); });

                // 엑셀은 이 PC 의 기본 인코딩으로 저장한다
                if (Encoding.Default.GetString(Encoding.Default.GetBytes("회신 받을 곳")) == "회신 받을 곳")
                {
                    File.WriteAllText(Path.Combine(dir, "user-phrases.tsv"), "Reply address\t회신 받을 곳\n", Encoding.Default);
                    string reply;
                    f.Expect(new PhraseBook(appDirectory, dir).TryTranslateLabel("Reply address", out reply) && reply == "회신 받을 곳", "엑셀로 저장한 사용자 사전을 읽지 못함");

                    // UTF-8 사전에 한 줄만 기본 인코딩으로 덧붙인 것: 나머지 한글이 깨지지 않는다
                    string mixed = Path.Combine(dir, "mixed.txt");
                    File.WriteAllText(mixed, "Reply address\t회신 받을 곳\n", new UTF8Encoding(false));
                    File.AppendAllText(mixed, "Flux gate\t자속 문\n", Encoding.Default);
                    f.Expect(string.Join("|", PhraseBook.ReadUserLines(mixed)) == "Reply address\t회신 받을 곳|Flux gate\t자속 문", "인코딩이 섞인 사용자 사전");
                }
            }
            finally { Glossary.Load(appDirectory, tempDataDir); }
        }

        private static void Buttons(Findings f)
        {
            Func<string, string> run = delegate(string s) { string ko; return LabelPatterns.TryTranslate(s, out ko) ? ko : null; };
            f.Each(new[,]
            {
                { "File deleted", "파일 삭제됨" }, { "Report generated", "보고서 생성됨" }, { "Backup finished.", "백업 완료" }, { "CARD DECLINED", "카드 거부됨" }, { "Booking confirmed!", "예약 확정됨" },
                { "All files copied", "모든 파일 복사됨" }, { "New device connected", "새 장치 연결됨" }, { "User not found", "사용자를 찾을 수 없음" }, { "Server not responding", "서버 응답 없음" },
                { "File already exists", "파일이 이미 있음" }, { "Link copied to clipboard", "클립보드에 링크 복사됨" }, { "Items moved to trash", "휴지통으로 항목 이동됨" }, { "Disk full", "디스크 가득 참" },
                { "Ticket closed", "티켓 닫힘" }, { "Member left", "멤버 나감" }, { "Two jobs waiting", "작업 2개 대기 중" }, { "One person found this helpful", "1명이 도움이 되었다고 함" },
                { "Disable comments", "댓글 사용 안 함" }, { "Resume download", "다운로드 계속" }, { "Export report", "보고서 내보내기" }, { "Open window", "창 열기" }, { "Open a new tab", "새 탭 열기" },
                { "Turn on camera", "카메라 켜기" }, { "Enter your email address", "이메일 주소 입력" }, { "Delete this file", "이 파일 삭제" }, { "Close all tabs", "모든 탭 닫기" }, { "Unmute channel", "채널 음소거 해제" },
                { "Open tabs", "열린 탭" }, { "Failed jobs", "실패한 작업" }, { "Pending orders", "대기 중인 주문" }, { "Arrives by Friday", "금요일까지 도착" }, { "Due by Friday", "금요일 마감" }
            }, run);
            // 한 이름이 되는 말, 뜻이 갈리는 말, 묻는 말은 번역기에 맡긴다
            f.All("틀로 옮기면 안 되는 글", new[] { "Download history", "Share price", "Duplicate files", "Edit history", "Export settings", "Change order", "Test data", "Account closed", "Time left", "Users online",
                "Report title", "Open data", "Checking account", "Print job", "Delete this file?", "Two factor authentication", "One more thing", "Files", "Pin code", "Search history", "Update settings",
                "Export history", "Update notes", "Review request", "Edit menu", "Open notifications", "Open files", "Merge commit", "Lock screen", "Start menu" }, s => run(s) == null);
        }

        private static void Marks(Findings f)
        {
            f.Each(new[,]
            {
                { "1.ALL DIMENSIONS ARE IN MILLIMETERS.", "1. ALL DIMENSIONS ARE IN MILLIMETERS." }, { "2.Introduction", "2. Introduction" }, { "4, CONCRETE COVER SHALL BE 80 mm", "4. CONCRETE COVER SHALL BE 80 mm" },
                { "SEE DETAILA", "SEE DETAIL A" }, { "SECTIONB-B", "SECTION B-B" }, { "SLIDING1.35", "SLIDING 1.35" }, { "(L= =20 m)", "(L=20 m)" },
                { "lagree to the terms", "I agree to the terms" }, { "Taccept", "I accept" }, { "TAGREE", "I AGREE" }, { "l'm not a robot", "I'm not a robot" },
                { "DONT SHOW THIS AGAIN", "DON'T SHOW THIS AGAIN" }, { "Cant connect", "Can't connect" },
                { "10 kN/n2", "10 kN/m2" }, { "18 kNém3", "18 kN/m3" }, { "AT LEAST 80 mr.", "AT LEAST 80 mm." },
                { "Users cant reply to this", "Users can't reply to this" }, { "Why wont my phone charge", "Why won't my phone charge" }, { "Why cant I upload files", "Why can't I upload files" }, { "Cant login to my account", "Can't login to my account" },
                { "lam not a robot", "I am not a robot" }, { "6, ASPHALT ROAD", "6. ASPHALT ROAD" },
                { "Your battery wont charge", "Your battery won't charge" }, { "Cant turn on Bluetooth", "Can't turn on Bluetooth" }
            }, OcrTextFixer.Fix);
            f.All("고치면 안 되는 글", new[] { "DETAILS", "TYPED TEXT", "SECTIONS", "Tread carefully", "The agreement", "3.5 Mr", "2.4 GHz", "3.js", "10, Downing Street", "Want to agree", "10 kN/m2", "20 mm", "event", "Continent", "a == 1",
                "10, DOWNING STREET, LONDON", "CANT. BEAM", "The cant of the rail is 60 mm", "He was late, as is his wont", "dont 20 %", "The cant change is 5 mm" }, s => OcrTextFixer.Fix(s) == s);

            // 줄 첫머리의 "I" 를 세로줄로 읽은 것은 되돌리고, 인용문 옆의 막대는 I 로 보지 않는다
            f.Expect(OcrTextFixer.GoesWithI("agree", 2) && OcrTextFixer.GoesWithI("like", 4) && !OcrTextFixer.GoesWithI("like", 2) && !OcrTextFixer.GoesWithI("can", 0) == !OcrTextFixer.GoesWithI("can", 9), "I 뒤에 오는 낱말");
            f.Expect(LocalTranslator.StandsLikeLetter(new Rectangle(10, 20, 2, 12), new Rectangle(16, 20, 38, 15)) && !LocalTranslator.StandsLikeLetter(new Rectangle(4, 8, 3, 36), new Rectangle(16, 20, 38, 12)), "글자 I 와 인용문 막대");

            // 도면의 지시선을 글자로 읽은 것은 떼고, 인용·목록의 짧은 줄표는 둔다
            Func<string, int[], string> rules = delegate(string text, int[] widths)
            {
                var words = text.Split(' ').ToList();
                var boxes = new List<Rectangle>();
                int x = 10;
                foreach (int w in widths) { boxes.Add(new Rectangle(x, 20, w, 12)); x += w + 5; }
                Rectangle box = Rectangle.Empty;
                float confidence = 90 * words.Count;
                LocalTranslator.DropRules(words, boxes, ref box, ref confidence);
                return string.Join(" ", words) + (box.IsEmpty ? "" : " @" + box.X);
            };
            f.Expect(rules("——. CROWN CONCRETE", new[] { 45, 60, 70 }) == "CROWN CONCRETE @60", "지시선: " + rules("——. CROWN CONCRETE", new[] { 45, 60, 70 }));
            f.Expect(rules("— John Smith", new[] { 13, 30, 40 }) == "— John Smith" && rules("- Item one", new[] { 5, 30, 30 }) == "- Item one", "짧은 줄표를 뗌");

            // 사선이 붙어 키가 커진 낱말은 줄이고, 정말 큰 글자는 둔다
            var tall = new List<string> { "ARMOR", "STONE", "2", "ton/ea" };
            var at = new List<Rectangle> { new Rectangle(90, 417, 48, 26), new Rectangle(143, 422, 48, 11), new Rectangle(196, 422, 7, 11), new Rectangle(208, 421, 42, 13) };
            Rectangle whole = new Rectangle(90, 417, 160, 26);
            LocalTranslator.TrimTallWord(tall, at, ref whole);
            f.Expect(whole.Height <= 18 && whole.Top >= 418, "사선이 붙은 줄: " + whole);
            tall = new List<string> { "Only", "$49", "per", "month" };
            at = new List<Rectangle> { new Rectangle(10, 30, 26, 11), new Rectangle(42, 14, 62, 30), new Rectangle(110, 33, 20, 11), new Rectangle(135, 30, 36, 11) };
            whole = new Rectangle(10, 14, 161, 30);
            LocalTranslator.TrimTallWord(tall, at, ref whole);
            f.Expect(whole.Height == 30, "큰 값을 잘라 냄: " + whole);
        }

        private static void Gaps(Findings f)
        {
            // 그림에는 앞의 글을 그리고, 읽은 글은 뒤의 것이라고 하면 앞의 글이 되어야 한다
            string[,] cases =
            {
                { "LICENSE AGREEMENT", "LICENSEAGREEMENT" }, { "DECREASE INDENT", "DECREAS E INDENT" }, { "NETWORK AND INTERNET", "NETWORK A ND INTERNET" }, { "Questions and answers", "Questionsand answers" },
                { "TYPICAL CROSS SECTION", "TYPICALC ROSSS ECTION" }, { "GENERAL NOTES", "GENERA LNOTES" }, { "Don't show this message again", "Don't showthis message again" },
                { "MAIN MENU", "MAIN MENO" }, { "CONNECTED DEVICES", "CONNECTE D DEVCES" }, { "SCHEDULE A CALL", "SCHEDOLEA CALL" }
            };
            string[] keep = { "SOUNDCLOUD", "YouTube Music", "TYPESCRIPT", "Deselect all", "Premieres in 2 hours", "RUBBLE MOUND", "SPT N = 30", "CAISSON (L=20 m, B=15 m)", "CROWDSTRIKE SETTINGS", "ONION RINGS", "Marlo Bettarini", "Expires in 5 days", "Zone C at the gate", "R and D budget", "25 kN/m at the top", "ZONE C AT THE GATE", "R AND D BUDGET" };
            int right = 0, all = 0;
            foreach (string font in new[] { "Segoe UI", "Arial" })
                foreach (float size in new[] { 13f, 14f, 20f })
                {
                    for (int i = 0; i < cases.GetLength(0); i++)
                    {
                        string got = ReadAs(cases[i, 0], cases[i, 1], font, size);
                        all++;
                        if (got == cases[i, 0]) right++;
                        else if (got != cases[i, 1]) f.Wrong.Add(font + " " + size + " '" + cases[i, 1] + "' → '" + got + "'");
                    }
                    foreach (string text in keep)
                    {
                        string got = ReadAs(text, text, font, size);
                        if (got != text) f.Wrong.Add(font + " " + size + " 맞는 글을 바꿈: '" + text + "' → '" + got + "'");
                    }
                }
            // 밑줄 그은 링크의 빈칸도 잰다. 글자 사이를 벌려 쓴 낱말은 나누지 않는다
            f.Expect(ReadAs("Questions and answers", "Questionsand answers", "Segoe UI", 16f, FontStyle.Underline) == "Questions and answers", "밑줄 그은 링크");
            f.Expect(ReadAs("S E T T I N G S", "SETTINGS", "Segoe UI", 16f) == "SETTINGS", "벌려 쓴 낱말을 나눔");
            f.Expect(right * 100 >= all * 90, "빈칸을 바로잡은 비율이 낮음");
            f.Note("빈칸 {0}/{1}", right, all);
        }

        private static string ReadAs(string drawn, string read, string font, float size, FontStyle look = FontStyle.Bold)
        {
            using (var bmp = new Bitmap(520, 44, PixelFormat.Format32bppArgb))
            {
                Size box;
                using (Graphics g = Graphics.FromImage(bmp))
                using (var face = new Font(font, size, look, GraphicsUnit.Pixel))
                {
                    g.Clear(Color.White);
                    g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                    g.DrawString(drawn, face, Brushes.Black, 6, 6);
                    box = Size.Ceiling(g.MeasureString(drawn, face));
                }
                var pixels = new byte[bmp.Width * bmp.Height * 4];
                BitmapData data = bmp.LockBits(new Rectangle(Point.Empty, bmp.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try { System.Runtime.InteropServices.Marshal.Copy(data.Scan0, pixels, 0, pixels.Length); }
                finally { bmp.UnlockBits(data); }
                return WordGaps.Fix(read, pixels, bmp.Width, bmp.Height, 4, 4, box.Width + 4, box.Height + 2);
            }
        }

        private static void Differences(Findings f)
        {
            // 번역기가 비틀어 내놓은 이름표도 원래 값으로 되돌린다. 원문에 있던 글자(LTK5)는 그대로 둔다
            f.Each(new[,]
            {
                { "케이블은 LTMTK0입니다.", "케이블은 3⅛입니다." }, { "LCTK0 하네스", "3⅛ 하네스" }, { "£LTK00 억", "£3⅛ 억" }, { "LMTK0 LTK00", "3⅛ LTK00" }, { "LTK5 LMTK0", "LTK5 3⅛" }
            }, s => TranslationPipeline.PostprocessTranslation(s, new List<string> { "3⅛" }, false, "The LTK5 cable is 3⅛ in long."));
            // 닮은 글자를 잘못 읽은 낱말은 고치고, 진짜 낱말·이름은 그대로 둔다
            f.Each(new[,]
            {
                { "Or siqn in", "Or sign in" }, { "Loqin", "Login" }, { "Opdate now", "Update now" }, { "Reguired fields", "Required fields" }, { "Oncauqht error", "Uncaught error" }
            }, OcrTextFixer.Fix);
            f.All("고치면 안 되는 낱말", new[] { "Iraq and Qatar", "Nasdaq", "Faqs", "faqs", "Qing dynasty", "Onion soup", "Open", "Online", "Ongoing", "Guests", "Plague", "Paraguay", "Uruguay",
                "Antigua", "guava juice", "req.query", "sqlite3", "Osage County", "Opus", "Opal" }, s => OcrTextFixer.Fix(s) == s);
            string[,] other =
            {
                { "▲ 12 points this week", "▼ 12 points this week" }, { "↗ 5.2% this week", "↘ 5.2% this week" }, { "100 ㎡ room", "100 ㎥ room" }, { "½ cup of milk", "¼ cup of milk" }, { "-$500", "$500" }, { "6\" pipe", "6' pipe" }, { "≤ 50 people", "≥ 50 people" },
                { "All changes saved", "All changes unsaved" }, { "Learn C today", "Learn C++ today" }, { "Paid $12.50 today", "Paid €12.50 today" },
                { "Email Maria about the trip", "Email Marta about the trip" }, { "Files < 5 MB", "Files > 5 MB" },
                { "• Better error messages", "Better error messages" }, { "Better error messages", "• Better error messages" },
                { "Value", "$value" }, { "Abstract", "[Abstract]" }, { "size - 1", "size + 1" }, { "Price", "Price ($)" }, { "Set x = 5 before you start", "Set x ≠ 5 before you start" }
            };
            string[,] same = { { "50 % off", "50% off" }, { "[Abstract", "[Abstract]" }, { "Price ($)", "Price ( $ )" }, { "10 - 20 m", "10-20 m" }, { "Save changes.", "Save changes" }, { "6\" pipe", "6\u201D pipe" }, { "In the 90's music", "In the 90\u2019s music" } };
            for (int i = 0; i < same.GetLength(0); i++)
                f.Expect(OcrJitter.AreJitter(OfflineEngine.NormalizeCacheKey(same[i, 0]), OfflineEngine.NormalizeCacheKey(same[i, 1])), "다른 글로 봄: " + same[i, 0] + " / " + same[i, 1]);
            for (int i = 0; i < other.GetLength(0); i++)
                f.Expect(!OcrJitter.AreJitter(OfflineEngine.NormalizeCacheKey(other[i, 0]), OfflineEngine.NormalizeCacheKey(other[i, 1])), "같은 글로 봄: " + other[i, 0] + " / " + other[i, 1]);
            f.Each(new[,]
            {
                { "« Improved the start screen", "• Improved the start screen" }, { "Subscribe |", "Subscribe" }, { "[ Download", "Download" },
                { "© 2026 Example Inc. All rights reserved", "© 2026 Example Inc. All rights reserved" }, { "© Example Images / Jane Sample", "© Example Images / Jane Sample" },
                { "© Example Space Agency", "© Example Space Agency" }, { "© Improved support for large screens", "• Improved support for large screens" },
                { "© Museum of Example Art, Sampleton", "© Museum of Example Art, Sampleton" }, { "© Support for press releases / news", "• Support for press releases / news" }
            }, OcrTextFixer.StripLeadingIcon);
            f.All("모르는 낱말로 봄", new[] { "don't", "it's", "I'll", "wouldn't" }, OcrWords.IsKnown);
        }

        // ── 그리기 ──

        // 창이 알려 준 글 상자가 서로 맞닿아 있어도, 화면의 글이 넓게 떨어져 있으면 따로 옮긴다
        private static void SideBySide(Findings f)
        {
            Func<string, int, int, DetectedLine> box = (text, x, width) => new DetectedLine(text, new Rectangle(x, 10, width, 22), 98f, 1, true);
            Func<string, int, int, DetectedLine> ink = (text, x, width) => new DetectedLine(text, new Rectangle(x, 12, width, 16), 96f);
            Func<DetectedLine[], DetectedLine[], string> merge = (boxes, seen) => string.Join(" | ", TextFilters.MergeSameRowFragments(boxes.ToList()).Count == 1
                ? LocalTranslator.MergeDetections(null, seen.ToList(), null, TextFilters.MergeSameRowFragments(boxes.ToList())).OrderBy(l => l.Area.Left).Select(l => l.Text) : new[] { "(상자가 이어지지 않음)" });
            var cells = new[] { box("Printer", 10, 170), box("Offline", 180, 170), box("Two jobs waiting", 350, 164) };
            f.Each(new[,]
            {
                { "cells", "Printer | Offline | Two jobs waiting" }, { "misread", "Ready to save. | Or sign in" }, { "sentence", "Click the blue link to open it." },
                { "half", "Click the Settings button now" }, { "one line", "Printer Offline Two jobs waiting" }, { "one letter", "Size | Red" }
            }, delegate(string k)
            {
                if (k == "cells") return merge(cells, new[] { ink("Printer", 10, 45), ink("Offline", 180, 45), ink("Two jobs waiting", 350, 107) });
                // 한 글자짜리 칸(L)은 읽히지 않을 때가 많다. 양옆 칸이 한 줄로 붙지 않으면 된다
                if (k == "one letter") return merge(new[] { box("Size", 10, 170), box("L", 180, 170), box("Red", 350, 164) }, new[] { ink("Size", 10, 28), ink("Red", 350, 24) });
                if (k == "misread") return merge(new[] { box("Ready to save.", 10, 250), box("Or sign in", 260, 240) }, new[] { ink("Ready to save.", 10, 100), ink("Or siqn in", 260, 70) });
                // 문장 속 조각은 그대로 한 줄이다
                if (k == "sentence") return merge(new[] { box("Click the", 10, 60), box("blue link", 74, 58), box("to open it.", 136, 66) }, new[] { ink("Click the blue link to open it.", 10, 192) });
                // 가운데 낱말을 못 읽어 비어 보이는 자리에서는 나누지 않는다
                if (k == "half") return merge(new[] { box("Click the", 10, 60), box("Settings", 74, 58), box("button now", 136, 74) }, new[] { ink("Click the", 10, 60), ink("button now", 136, 74) });
                return merge(cells, new[] { ink("Printer Offline Two jobs waiting", 10, 447) });
            });
        }

        private static void Layout(Findings f)
        {
            // 오른쪽에 자리가 없는 좁은 칸: 왼쪽 여백까지 넓은 줄 알고 그리면 글 끝이 잘린다
            var tag = new Rectangle(200, 20, 90, 18);
            var style = new TextStyle(Color.White, Color.Black, 14f, false, false, false, new Rectangle(201, 22, 88, 14), tag, 0, 0, 0, 0);
            using (var window = new OverlayWindow())
            using (Graphics g = window.CreateGraphics())
                foreach (bool refined in new[] { false, true })
                    foreach (OverlayWindow.RenderItem item in window.BuildLayoutForTest(new List<TextPatch> {
                        new TextPatch(tag, "처음 하기에 좋은 이슈", Color.White, 1, false, style, new Rectangle(60, 20, 230, 18), "Good first issue") }, new Size(400, 80), 48, refined))
                        foreach (string line in item.Lines)
                        {
                            int need = TextRenderer.MeasureText(g, line, item.Font, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine).Width;
                            f.Expect(need <= item.Area.Width + 1, "글 " + need + "px 이 칸 " + item.Area.Width + "px 에서 잘림");
                        }

            using (var bmp = new Bitmap(480, 160, PixelFormat.Format32bppRgb))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                using (var small = new Font("Segoe UI", 14f, GraphicsUnit.Pixel))
                using (var big = new Font("Segoe UI", 26f, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var blue = new SolidBrush(Color.FromArgb(37, 99, 235)))
                {
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    g.Clear(Color.White);
                    g.DrawString("1,234 followers", small, Brushes.Black, 20, 10);
                    g.DrawString("some followers", small, Brushes.Black, 20, 40);
                    g.DrawString("Build", big, blue, 20, 70);
                    g.DrawString("faster apps", big, Brushes.Black, 100, 70);
                    g.FillRectangle(blue, 24, 124, 20, 20);
                    g.DrawString("Settings page", small, Brushes.Black, 54, 124);
                }
                // 여러 색이 섞인 배경 위의 굵은 제목: 글자색을 바탕색으로 잘못 고르면 흰 상자가 배너를 덮는다. 색을 채운 꼬리표는 채운 색이 바탕이다
                using (var banner = new Bitmap(480, 160, PixelFormat.Format32bppRgb))
                {
                    var tagBox = new Rectangle(20, 100, 96, 26);
                    using (Graphics g = Graphics.FromImage(banner))
                    using (var wide = new System.Drawing.Drawing2D.LinearGradientBrush(new Rectangle(0, 0, 480, 80), Color.FromArgb(37, 99, 235), Color.FromArgb(147, 51, 234), 0f))
                    using (var heavy = new Font("Arial", 40f, FontStyle.Bold, GraphicsUnit.Pixel))
                    using (var small = new Font("Segoe UI", 14f, FontStyle.Bold, GraphicsUnit.Pixel))
                    using (var green = new SolidBrush(Color.FromArgb(31, 136, 61)))
                    {
                        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                        g.Clear(Color.White);
                        g.FillRectangle(wide, 0, 0, 480, 80);
                        g.DrawString("BLACK FRIDAY", heavy, Brushes.White, 20, 16, StringFormat.GenericTypographic);
                        g.FillRectangle(Brushes.White, 20, 58, 300, 3); // 밑줄
                        g.FillRectangle(green, tagBox);
                        g.DrawString("Subscribe", small, Brushes.White, 28, 103);
                    }
                    Color under = TextStyleAnalyzer.AnalyzeSingle(banner, new Rectangle(21, 24, 296, 38), 1, false, "BLACK FRIDAY").Background;
                    Color fill = TextStyleAnalyzer.AnalyzeSingle(banner, Rectangle.Inflate(tagBox, 2, 2), 1, false, "Subscribe").Background;
                    f.Expect(under.R < 180 && under.B > 200, "배너 위 제목의 바탕을 글자색으로 봄 " + under);
                    f.Expect(Math.Abs(fill.R - 31) + Math.Abs(fill.G - 136) + Math.Abs(fill.B - 61) < 24, "꼬리표의 바탕을 채운 색으로 보지 않음 " + fill);
                }

                float number = TextStyleAnalyzer.AnalyzeSingle(bmp, new Rectangle(20, 10, 110, 20), 1, false, "1,234 followers").FontSizePx;
                float plain = TextStyleAnalyzer.AnalyzeSingle(bmp, new Rectangle(20, 40, 110, 20), 1, false, "some followers").FontSizePx;
                f.Note("글자 크기 {0:0.0}/{1:0.0}", number, plain);
                f.Expect(Math.Abs(number - plain) <= 1f, "숫자가 든 이름표가 다른 크기로 그려짐");

                PageBackdrop back;
                BitmapData data = bmp.LockBits(new Rectangle(Point.Empty, bmp.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
                try { back = PageBackdrop.FromLocked(data, bmp.Width, bmp.Height); }
                finally { bmp.UnlockBits(data); }
                Rectangle rest;
                int right;
                bool misread;
                f.Expect(!Stage2Polish.FindLeadingIcon(back, new Rectangle(20, 72, 230, 36), Color.White, "Build faster apps", out rest, out right, out misread), "색이 다른 첫 낱말을 그림으로 봄");
                f.Expect(Stage2Polish.FindLeadingIcon(back, new Rectangle(22, 122, 130, 24), Color.White, "Settings page", out rest, out right, out misread) && rest.Left > 44, "글 앞의 색 그림을 글로 봄");
            }

            // 코드 한 글자가 바뀌어도 새 화면으로 안다
            using (Bitmap one = TextLine("total = items[1] + 5", Color.White, Color.Black))
            using (Bitmap two = TextLine("total = items[2] + 5", Color.White, Color.Black))
            using (Bitmap same = TextLine("total = items[1] + 5", Color.White, Color.Black))
                f.Expect(Capture.ComputeQuickSignature(one) == Capture.ComputeQuickSignature(same) && Capture.ComputeQuickSignature(one) != Capture.ComputeQuickSignature(two), "코드 화면의 지문");
        }

        // ── 설정, 업데이트, 작은 창 ──

        private static void SettingsSafety(string tempDataDir, Findings f)
        {
            string path = Path.Combine(tempDataDir, "locked-settings.txt");
            new Settings { Interval = 777 }.Save(path);
            string original = File.ReadAllText(path);
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Settings.Load(path);
                f.Expect(Settings.CouldNotRead(path), "읽지 못한 것을 기억하지 않음");
                bool refused = false;
                try { new Settings().Save(path); }
                catch (IOException) { refused = true; }
                f.Expect(refused, "잠긴 설정 파일을 덮어씀");
            }
            f.Expect(File.ReadAllText(path) == original, "잠겨 있던 설정이 바뀜");
            new Settings().Save(path);
            f.Expect(File.Exists(path + ".bak") && File.ReadAllText(path + ".bak") == original && !Settings.CouldNotRead(path), "읽지 못했던 설정을 .bak 으로 남기지 않음");
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None)) Settings.Load(path);
            new Settings { Interval = 888 }.Save(path);
            f.Expect(File.ReadAllText(path + ".bak") == original && File.Exists(path + ".2.bak"), "두 번째에 진짜 설정이 든 .bak 을 덮어씀");

            // v6.1.0 Google 이 끝낸 Gemini 모델 이름이 저장돼 있으면 새 기본 모델로 읽고, 다른 이름은 그대로 둔다
            path = Path.Combine(tempDataDir, "old-model-settings.txt");
            string newest = new Settings().GeminiModel;
            foreach (string model in new[] { "gemini-2.0-flash", "gemini-2.5-flash", "gemini-2.5-flash-lite", "gemini-3.6-flash" })
            {
                new Settings { GeminiModel = model }.Save(path);
                string loaded = Settings.Load(path).GeminiModel;
                f.Expect(loaded == (model.EndsWith(".0-flash") || model.EndsWith(".5-flash") ? newest : model), "저장된 Gemini 모델: " + model + " → " + loaded);
            }

            // 다른 프로그램이 잡고 있어 읽지 못한 영역 기억도 덮어쓰지 않는다
            path = Path.Combine(tempDataDir, "locked-regions.tsv");
            Rectangle home = new Rectangle(0, 0, 800, 600), spot = new Rectangle(10, 10, 200, 100), found;
            string why;
            var early = new RegionMemory(path);
            early.Put("one.exe", home, spot);
            early.Save();
            RegionMemory late;
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                late = new RegionMemory(path);
                late.Put("two.exe", home, spot);
                late.Save();
            }
            late.Save();
            var both = new RegionMemory(path);
            f.Expect(both.TryGet("one.exe", home, out found, out why) && both.TryGet("two.exe", home, out found, out why), "읽지 못했던 영역 기억이 사라짐");

            // 루미 폴더를 옮겨 설정 자리가 바뀌면 쓰던 것이 따라온다. 새 자리에 적어 둔 사전은 덮지 않는다
            string before = Path.Combine(tempDataDir, "before"), after = Path.Combine(tempDataDir, "after");
            Directory.CreateDirectory(before); Directory.CreateDirectory(after);
            foreach (string name in new[] { "settings.txt", "user-phrases.tsv", "user-glossary.tsv", "translation-cache.tsv", "region-memory.tsv" })
                File.WriteAllText(Path.Combine(before, name), "old " + name);
            File.SetAttributes(Path.Combine(before, "settings.txt"), FileAttributes.ReadOnly);
            PhraseBook.EnsureUserFiles(after);
            f.Expect(new[] { "user-phrases.tsv", "user-glossary.tsv" }.All(n => File.ReadAllLines(Path.Combine(after, n)).All(l => l.StartsWith("# "))), "사용자 사전 견본에 설명이 아닌 줄이 있음");
            File.WriteAllText(Path.Combine(after, "user-glossary.tsv"), "# 설명\npier\t잔교\n");
            PhraseBook.EnsureUserFiles(after);
            f.Expect(Settings.ResolveDataDirectory(after, before) == after, "쓸 수 있는 루미 폴더를 쓰지 않음");
            Func<string, string> read = n => File.ReadAllText(Path.Combine(after, n));
            f.Expect(read("settings.txt") == "old settings.txt" && read("user-phrases.tsv") == "old user-phrases.tsv" && read("region-memory.tsv") == "old region-memory.tsv", "옮긴 폴더에 설정이 따라오지 않음");
            f.Expect(read("user-glossary.tsv").EndsWith("pier\t잔교\n"), "적어 둔 용어집을 덮어씀");
            File.WriteAllText(Path.Combine(after, "settings.txt"), "new"); // 읽기 전용이 따라왔으면 여기서 멈춘다
            Settings.BringData(before, after);
            f.Expect(read("settings.txt") == "new", "쓰던 설정을 옛 설정으로 덮어씀");
            File.Delete(Path.Combine(after, "settings.txt"));
            Settings.BringData(before, after);
            f.Expect(!File.Exists(Path.Combine(after, "settings.txt")), "일부러 지운 설정이 옛 설정으로 되살아남");
            File.SetAttributes(Path.Combine(before, "settings.txt"), FileAttributes.Normal);
            // 한 파일을 다른 프로그램이 잡고 있어도 나머지는 따라온다
            string partly = Path.Combine(tempDataDir, "partly");
            Directory.CreateDirectory(partly);
            using (new FileStream(Path.Combine(before, "user-phrases.tsv"), FileMode.Open, FileAccess.Read, FileShare.None)) Settings.BringData(before, partly);
            f.Expect(File.Exists(Path.Combine(partly, "settings.txt")) && File.Exists(Path.Combine(partly, "translation-cache.tsv")) && !File.Exists(Path.Combine(partly, "user-phrases.tsv")), "한 파일이 잡혀 있으면 설정이 따라오지 않음");

            var mine = new Settings { OcrMode = OcrEngineMode.PaddleXLocal, ActivePreset = QuickPreset.CustomUser };
            mine.ApplyFastLocalPreset(true, false);
            mine.StyleMode = OverlayStyleMode.UnifiedReading;
            mine.NoteQuickChange();
            f.Expect(mine.ActivePreset == QuickPreset.FastLocal && mine.CustomOcrMode == OcrEngineMode.PaddleXLocal, "빠른 전환이 맞춰 둔 사용자 설정을 덮음");
            var plain = new Settings { ActivePreset = QuickPreset.FastLocal, HasCustomPreset = false };
            plain.NoteQuickChange();
            f.Expect(plain.ActivePreset == QuickPreset.CustomUser && plain.HasCustomPreset, "따로 맞춰 둔 것이 없으면 지금 값이 사용자 설정");

            f.Each(new[,]
            {
                { "\"C:\\a b\\Lumi.exe\" -x", "C:\\a b\\Lumi.exe" }, { "\"C:\\a b\\Lumi.exe\"", "C:\\a b\\Lumi.exe" }, { "C:\\a\\Lumi.exe", "C:\\a\\Lumi.exe" }, { " ", null }, { "\"", null }
            }, Settings.ProgramOfCommand);
        }

        private static void Updating(Findings f)
        {
            string script = UpdateManager.BuildApplyScript(4321, @"C:\Temp\LumiAutoPatch_1\a.zip", @"C:\Temp\LumiAutoPatch_1", "D:\\Tools [new]\\Kim\u2019s 루미\\");
            f.Expect(script.Contains("$appDir = 'D:\\Tools [new]\\Kim\u2019\u2019s 루미'"), "폴더 이름의 따옴표");
            f.Expect(UpdateManager.BuildApplyScript(4321, "a.zip", "b", "E:\\").Contains("$appDir = 'E:\\'"), "드라이브 바로 아래에 푼 루미");
            foreach (string line in script.Split('\n'))
                if (Regex.IsMatch(line, @"\b(?:Test-Path|Copy-Item|Move-Item|Remove-Item|Get-ChildItem|Get-Content|Add-Content|Set-Content|Expand-Archive|Resolve-Path|Get-FileHash|New-Item)\b") &&
                    line.IndexOf("-LiteralPath", StringComparison.Ordinal) < 0) f.Expect(false, "[ ] 를 무늬로 읽는 줄: " + line.Trim());
            f.All("스크립트에 없는 것", new[] { "settings.txt", "user-phrases.tsv", "user-glossary.tsv", "translation-cache.tsv", "region-memory.tsv", "update-failed.txt", "Sort-Object { $_.Name -eq 'Lumi.exe' }", UpdateManager.StartedMarkName },
                s => script.Contains(s));
            // 이름만 있고 쓰이지 않으면 소용없다: 새 파일 목록을 만들기 전에 지킬 것을 빼고, 실패하면 건드린 것을 되돌린다
            f.Expect(Regex.IsMatch(script, @"foreach \(\$f in \$keep\) \{(?:(?!\n  \}).)*Remove-Item -Force -LiteralPath \$srcFile \}\s*\}\s*\$files = @\(Get-ChildItem -LiteralPath \$srcDir ", RegexOptions.Singleline), "쓰던 설정과 사전을 지키는 줄");
            f.Expect(Regex.IsMatch(script, @"\[IO\.File\]::Copy\(\$dst, \$b, \$true\).*\$touched\.Add\(\$rel\).*\[IO\.File\]::Copy\(\$f\.FullName, \$dst, \$true\).*\ncatch \{.*foreach \(\$rel in \$touched\) \{.*\[IO\.File\]::Copy\(\$b, \$dst, \$true\)", RegexOptions.Singleline), "실패하면 되돌리는 줄");
            f.Each(new[,]
            {
                { "owner/repo", "owner/repo" }, { "https://github.com/owner/repo", "owner/repo" }, { "https://github.com/owner/repo/releases/tag/v1", "owner/repo" },
                { "www.github.com/owner/repo.git", "owner/repo" }, { " owner/repo ", "owner/repo" }, { "github.com/owner", "" }, { "just words", "" }, { "", "" }
            }, UpdateManager.NormalizeRepo);
        }

        // 이 PC 안의 가짜 서버에서 받은 꾸러미가 알려 준 SHA-256 과 다르면 버리고, 같으면 쓴다
        private static void PackageHash(string data, Findings f)
        {
            string path = Path.Combine(data, "package.bin");
            File.WriteAllText(path, "abc", Encoding.ASCII);
            f.Expect(UpdateManager.FileSha256(path) == "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", "SHA-256 셈");
            var package = new byte[20000];
            new Random(7).NextBytes(package);
            File.WriteAllBytes(path, package);
            string right = UpdateManager.FileSha256(path);

            var server = new TcpListener(IPAddress.Loopback, 0);
            server.Start();
            var serving = new Thread(delegate()
            {
                while (true)
                {
                    try
                    {
                        using (TcpClient client = server.AcceptTcpClient())
                        {
                            Stream line = client.GetStream();
                            for (int ends = 0; ends < 2; ) { int b = line.ReadByte(); if (b < 0) break; if (b == '\n') ends++; else if (b != '\r') ends = 0; }
                            byte[] head = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: " + package.Length + "\r\n\r\n");
                            line.Write(head, 0, head.Length);
                            line.Write(package, 0, package.Length);
                        }
                    }
                    catch (IOException) { }
                    catch { return; }
                }
            });
            serving.IsBackground = true;
            serving.Start();
            try
            {
                string address = "http://127.0.0.1:" + ((IPEndPoint)server.LocalEndpoint).Port + "/Lumi.zip";
                foreach (string sha in new[] { right, "", new string('0', 64) })
                {
                    string script, why;
                    var release = new UpdateReleaseInfo("v99.0.0", new Version(99, 0, 0), "", "", "", "Lumi.zip", "", address, package.Length, sha);
                    bool ok = UpdateManager.DownloadAndStagePatch(release, "", data, null, out script, out why);
                    bool wanted = sha.Length == 0 || sha == right;
                    f.Expect(ok == wanted && (ok ? File.Exists(script) : why.Contains("SHA-256") && script.Length == 0), "'" + sha + "': " + ok + " " + why);
                    if (ok) UpdateManager.DiscardStage(script);
                }
            }
            finally { server.Stop(); }
        }

        private static void SmallWindows(Findings f)
        {
            // 원문 보기로 숨긴 동안 온 알림은, 시간이 지나면 다시 보일 때 나타나지 않는다
            using (var pill = new TranslationStatusPillWindow())
            {
                pill.SetPeekHidden(true);
                pill.ShowState(new Rectangle(100, 100, 600, 400), StatusPillKind.Done, "점검", "", 300);
                int start = Environment.TickCount;
                while (unchecked(Environment.TickCount - start) < 600) { Application.DoEvents(); Thread.Sleep(10); }
                pill.SetPeekHidden(false);
                f.Expect(!pill.Visible, "시간이 지난 알림이 다시 나타남");
                pill.HideImmediately();
            }

            var screen = new Rectangle(0, 0, 1920, 1080);
            foreach (Rectangle region in new[] { new Rectangle(1700, 0, 220, 1080), new Rectangle(0, 0, 200, 1080), screen })
                f.Expect(screen.Contains(RegionAdjustHintWindow.PlaceLabel(region, new Size(360, 28), screen, Rectangle.Empty, 8)), "안내 글이 화면 밖: " + region);
        }
    }
}
