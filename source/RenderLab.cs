using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace Lumi
{
    // 시험용 그림 뽑기(--render-lab): 저장해 둔 화면 그림과 읽은 줄을 받아, 번역 → 모양 맞추기 → 자리 잡기 → 그리기를
    // 실제 코드 그대로 돌려 1단계·2단계 결과를 그림 파일로 남긴다. 화면에 창을 띄우지 않는다.
    //   Lumi.exe --render-lab <목록 파일> <결과 폴더>
    //   목록 파일 한 줄: 이름 <탭> 화면 그림(png) <탭> 1단계 줄 파일 <탭> 2단계 줄 파일
    //   줄 파일 한 줄: x <탭> y <탭> 너비 <탭> 높이 <탭> 믿음값 <탭> 글
    internal static class RenderLab
    {
        private sealed class Page
        {
            public string Id, Png, Lines1, Lines2;
            public List<DetectedLine> Passages1, Passages2;
        }

        internal static int Run(string appDirectory, string[] args)
        {
            if (args == null || args.Length < 3) return 2;
            string listPath = args[1], outDir = args[2];
            Directory.CreateDirectory(outDir);
            string dataDir = Path.Combine(outDir, "_data");
            Directory.CreateDirectory(dataDir);
            var log = new StringBuilder();
            var times = new StringBuilder("id\tstage\tpatches\titems\tstyleMs\tlayoutMs\tpaintMs\r\n");
            int code = 0;
            try
            {
                var pages = new List<Page>();
                foreach (string row in File.ReadAllLines(listPath, Encoding.UTF8))
                {
                    string[] c = row.Split('\t');
                    if (c.Length < 4 || c[0].StartsWith("#")) continue;
                    var p = new Page { Id = c[0], Png = c[1], Lines1 = c[2], Lines2 = c[3] };
                    p.Passages1 = TextFilters.FindPassages(ReadLines(p.Lines1), new List<TextPatch>(), true, Point.Empty);
                    p.Passages2 = TextFilters.FindPassages(ReadLines(p.Lines2), new List<TextPatch>(), true, Point.Empty);
                    pages.Add(p);
                }
                log.AppendLine("pages " + pages.Count);

                using (var eng = new OfflineEngine(Path.Combine(appDirectory, "engine"), dataDir))
                {
                    var cfg1 = new BackendConfig { Mode = TranslationBackendMode.OfflineBergamot };
                    var cfg2 = new BackendConfig { Mode = TranslationBackendMode.OfflineBergamot, BergamotHighQuality = true };
                    var swT = Stopwatch.StartNew();
                    TranslateAll(eng, cfg1, pages.SelectMany(p => p.Passages1).Select(l => l.Text), log);
                    log.AppendLine("translate stage1 " + swT.ElapsedMilliseconds + "ms");
                    swT.Restart();
                    TranslateAll(eng, cfg2, pages.SelectMany(p => p.Passages2).Select(l => l.Text), log);
                    log.AppendLine("translate stage2 " + swT.ElapsedMilliseconds + "ms");

                    using (var win = new OverlayWindow())
                    {
                        bool warmed = false;
                        foreach (Page p in pages)
                        {
                            using (Bitmap bmp = LoadRgb(p.Png))
                            {
                                if (!warmed)
                                {
                                    // 처음 한 번은 재지 않고 돌려 둔다(처음 실행 때만 드는 준비 시간을 빼려고)
                                    RenderStage(win, eng, cfg1, p, bmp, p.Passages1, false, null, null, 47);
                                    RenderStage(win, eng, cfg2, p, bmp, p.Passages2, true, null, null, 47);
                                    warmed = true;
                                }
                                RenderStage(win, eng, cfg1, p, bmp, p.Passages1, false, outDir, times, 48);
                                RenderStage(win, eng, cfg2, p, bmp, p.Passages2, true, outDir, times, 48);
                            }
                        }
                    }
                }
            }
            catch (Exception e)
            {
                log.AppendLine("ERROR " + e);
                code = 1;
            }
            File.WriteAllText(Path.Combine(outDir, "_times.tsv"), times.ToString(), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(outDir, "_lab.log"), log.ToString(), new UTF8Encoding(false));
            return code;
        }

        private static List<DetectedLine> ReadLines(string path)
        {
            var list = new List<DetectedLine>();
            foreach (string row in File.ReadAllLines(path, Encoding.UTF8))
            {
                string[] c = row.Split('\t');
                if (c.Length < 6) continue;
                int x, y, w, h;
                float conf;
                if (!int.TryParse(c[0], out x) || !int.TryParse(c[1], out y) || !int.TryParse(c[2], out w) || !int.TryParse(c[3], out h)) continue;
                float.TryParse(c[4], NumberStyles.Float, CultureInfo.InvariantCulture, out conf);
                if (w < 1 || h < 1 || string.IsNullOrWhiteSpace(c[5])) continue;
                list.Add(new DetectedLine(c[5], new Rectangle(x, y, w, h), conf));
            }
            return list;
        }

        private static Bitmap LoadRgb(string path)
        {
            using (var src = new Bitmap(path))
            {
                var bmp = new Bitmap(src.Width, src.Height, PixelFormat.Format32bppRgb);
                using (Graphics g = Graphics.FromImage(bmp)) g.DrawImage(src, new Rectangle(0, 0, src.Width, src.Height));
                return bmp;
            }
        }

        // 한 번에 한 묶음씩만 번역하므로, 남은 것이 없을 때까지 되풀이한다
        private static void TranslateAll(OfflineEngine eng, BackendConfig cfg, IEnumerable<string> texts, StringBuilder log)
        {
            List<string> all = texts.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct().ToList();
            eng.Prepare(cfg.BergamotHighQuality);
            int last = int.MaxValue, stall = 0;
            for (int round = 0; round < 400; round++)
            {
                var missing = new List<string>();
                foreach (string t in all)
                {
                    string ko;
                    if (!eng.TryGetCached(t, cfg.CacheNamespace, out ko)) missing.Add(t);
                }
                if (missing.Count == 0) break;
                if (missing.Count >= last) { if (++stall >= 3) { log.AppendLine("left untranslated " + missing.Count); break; } }
                else stall = 0;
                last = missing.Count;
                string provider;
                bool unavailable = eng.Translate(missing, cfg, false, true, CancellationToken.None, out provider, true);
                if (unavailable) { log.AppendLine("engine unavailable"); break; }
            }
        }

        private static void RenderStage(OverlayWindow win, OfflineEngine eng, BackendConfig cfg, Page page, Bitmap bmp,
            List<DetectedLine> passages, bool stage2, string outDir, StringBuilder times, int maxFont)
        {
            var raw = new List<TextPatch>();
            foreach (DetectedLine p in passages)
            {
                string ko;
                if (!eng.TryGetCached(p.Text, cfg.CacheNamespace, out ko) || !TextFilters.HasKoreanChars(ko)) continue;
                raw.Add(new TextPatch(p.Area, ko, Color.Empty, p.LineCount, p.FromUiAutomation, null, default(Rectangle), p.Text));
            }
            // 모양 맞추기는 세 번 돌려 가장 짧은 시간을 쓴다
            List<TextPatch> styled = null;
            double styleMs = double.MaxValue;
            for (int k = 0; k < 3; k++)
            {
                var sw0 = Stopwatch.StartNew();
                styled = TextStyleAnalyzer.ApplyStylesAndExpand(bmp, raw, OverlayStyleMode.HarmonizedOriginal, stage2);
                styleMs = Math.Min(styleMs, sw0.Elapsed.TotalMilliseconds);
            }
            var sw = Stopwatch.StartNew();
            List<OverlayWindow.RenderItem> items = win.BuildLayoutForTest(styled, bmp.Size, maxFont, stage2);
            double layoutMs = sw.Elapsed.TotalMilliseconds;
            double paintMs = double.MaxValue;
            string tag = stage2 ? "s2" : "s1";
            for (int k = 0; k < 3; k++)
            {
                // 화면 창과 같은 조건으로 그린다: 그림 파일에 바로 그리면 글자 가장자리가 그림과 섞이지 않으므로,
                // 창이 쓰는 것과 같은 종류의 그림판(화면용 버퍼)에 그린 뒤 그림 파일로 옮긴다.
                using (Bitmap canvas = bmp.Clone(new Rectangle(0, 0, bmp.Width, bmp.Height), PixelFormat.Format32bppRgb))
                using (Graphics cg = Graphics.FromImage(canvas))
                using (BufferedGraphics buf = BufferedGraphicsManager.Current.Allocate(cg, new Rectangle(0, 0, canvas.Width, canvas.Height)))
                {
                    Graphics g = buf.Graphics;
                    g.DrawImageUnscaled(bmp, 0, 0);
                    g.Flush();
                    sw.Restart();
                    win.PaintItems(g, items);
                    g.Flush();
                    paintMs = Math.Min(paintMs, sw.Elapsed.TotalMilliseconds);
                    buf.Render(cg);
                    if (k == 2 && outDir != null) canvas.Save(Path.Combine(outDir, page.Id + "." + tag + ".png"), ImageFormat.Png);
                }
            }
            if (outDir == null) return;
            if (times != null)
                times.Append(page.Id).Append('\t').Append(tag).Append('\t').Append(styled.Count).Append('\t').Append(items.Count).Append('\t')
                    .Append(styleMs.ToString("0.0", CultureInfo.InvariantCulture)).Append('\t')
                    .Append(layoutMs.ToString("0.0", CultureInfo.InvariantCulture)).Append('\t')
                    .Append(paintMs.ToString("0.0", CultureInfo.InvariantCulture)).Append("\r\n");

            var sb = new StringBuilder("x\ty\tw\th\tbg\tfg\tfontPx\tbold\tlines\tlineH\tpitch\tox\toy\tcenter\torigPx\ttext\tsmooth\r\n");
            foreach (OverlayWindow.RenderItem it in items)
            {
                sb.Append(it.Area.X).Append('\t').Append(it.Area.Y).Append('\t').Append(it.Area.Width).Append('\t').Append(it.Area.Height).Append('\t')
                    .Append(Hex(it.Background)).Append('\t').Append(Hex(it.Foreground)).Append('\t')
                    .Append(it.Font.Size.ToString("0.0", CultureInfo.InvariantCulture)).Append('\t').Append((it.Font.Style & FontStyle.Bold) != 0 ? 1 : 0).Append('\t')
                    .Append(it.Lines == null ? 0 : it.Lines.Length).Append('\t').Append(it.LineHeight).Append('\t').Append(it.LinePitch).Append('\t')
                    .Append(it.TextOriginX).Append('\t').Append(it.TextOriginY).Append('\t').Append(it.Center ? 1 : 0).Append('\t')
                    .Append(it.OriginalFontSizePx.ToString("0.0", CultureInfo.InvariantCulture)).Append('\t')
                    .Append(Flat(it.Lines == null ? it.FallbackText : string.Join(" / ", it.Lines))).Append('\t')
                    .Append(it.Smooth ? 1 : 0).Append("\r\n");
            }
            File.WriteAllText(Path.Combine(outDir, page.Id + "." + tag + ".items.tsv"), sb.ToString(), new UTF8Encoding(false));

            sb = new StringBuilder("x\ty\tw\th\tex\tey\tew\teh\tlineCount\tbg\tfg\tpx\tbold\tunderline\tcenter\tinkX\tinkY\tinkW\tinkH\tcovX\tcovY\tcovW\tcovH\tsrc\tko\trawPx\trawBold\trawFg\tstem\tmeasPx\r\n");
            foreach (TextPatch t in styled)
            {
                TextStyle s = t.Style;
                sb.Append(t.Area.X).Append('\t').Append(t.Area.Y).Append('\t').Append(t.Area.Width).Append('\t').Append(t.Area.Height).Append('\t')
                    .Append(t.ExpandedArea.X).Append('\t').Append(t.ExpandedArea.Y).Append('\t').Append(t.ExpandedArea.Width).Append('\t').Append(t.ExpandedArea.Height).Append('\t')
                    .Append(t.LineCount).Append('\t');
                if (s == null) sb.Append("\t\t\t\t\t\t\t\t\t\t\t\t\t\t");
                else
                    sb.Append(Hex(s.Background)).Append('\t').Append(Hex(s.Foreground)).Append('\t')
                        .Append(s.FontSizePx.ToString("0.0", CultureInfo.InvariantCulture)).Append('\t').Append(s.IsBold ? 1 : 0).Append('\t')
                        .Append(s.IsUnderline ? 1 : 0).Append('\t').Append(s.CenterAligned ? 1 : 0).Append('\t')
                        .Append(s.InkBounds.X).Append('\t').Append(s.InkBounds.Y).Append('\t').Append(s.InkBounds.Width).Append('\t').Append(s.InkBounds.Height).Append('\t')
                        .Append(s.CoverArea.X).Append('\t').Append(s.CoverArea.Y).Append('\t').Append(s.CoverArea.Width).Append('\t').Append(s.CoverArea.Height).Append('\t');
                TextStyle rawStyle = null;
                try { rawStyle = TextStyleAnalyzer.AnalyzeSingle(bmp, t.Area, t.LineCount, false, t.SourceText); } catch { }
                sb.Append(Flat(t.SourceText)).Append('\t').Append(Flat(t.Text)).Append('\t');
                if (rawStyle == null) sb.Append("\t\t");
                else sb.Append(rawStyle.FontSizePx.ToString("0.0", CultureInfo.InvariantCulture)).Append('\t').Append(rawStyle.IsBold ? 1 : 0).Append('\t').Append(Hex(rawStyle.Foreground));
                sb.Append('\t').Append(s == null || s.FontSizePx <= 0f ? "" : (s.StemPx / s.FontSizePx).ToString("0.000", CultureInfo.InvariantCulture))
                    .Append('\t').Append(s == null ? "" : s.MeasuredSizePx.ToString("0.0", CultureInfo.InvariantCulture));
                sb.Append("\r\n");
            }
            File.WriteAllText(Path.Combine(outDir, page.Id + "." + tag + ".patches.tsv"), sb.ToString(), new UTF8Encoding(false));
        }

        private static string Hex(Color c)
        {
            return c.R.ToString("X2") + c.G.ToString("X2") + c.B.ToString("X2");
        }

        private static string Flat(string s)
        {
            return (s ?? "").Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
        }
    }
}
