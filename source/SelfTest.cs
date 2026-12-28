using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace Lumi
{
    internal static class SelfTest
    {
        internal static int Run(string appDirectory, string reportPath)
        {
            var log = new StringBuilder();
            int passed = 0;
            int failed = 0;

            Action<string, bool, string> check = delegate(string name, bool ok, string detail)
            {
                if (ok) passed++;
                else failed++;
                log.AppendLine((ok ? "[PASS] " : "[FAIL] ") + name + (string.IsNullOrEmpty(detail) ? "" : " - " + detail));
            };

            string tempDataDir = Path.Combine(Path.GetTempPath(), "LumiSelfTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDataDir);

            try
            {
                // 0. Version 6.1.0 & Startup Default (Auto-Translation OFF)
                Version asmVer = typeof(Program).Assembly.GetName().Version;
                check("Version 6.1.0 & Startup Default (Auto-Translation OFF)",
                    asmVer == new Version(6, 1, 0, 0) && !OverlayApp.DefaultTranslationEnabledOnStartup,
                    string.Format("version={0}, defaultAutoTranslate={1}", asmVer.ToString(3), OverlayApp.DefaultTranslationEnabledOnStartup));

                // 0b. v6.0.1 설정 창 설명 글이 v6.0.0 내용(자리로 묻기 · 2단계 정밀 보정 · PP-OCR 혼자 읽기 · 2026-12 측정값)을 담고 있는가
                {
                    EngineScore tipPaddle = EngineScores.ForOcr(OcrEngineMode.PaddleXLocal);
                    EngineScore tipTess = EngineScores.ForOcr(OcrEngineMode.TesseractBuiltIn);
                    bool tipUiaOk = SettingsWindow.UiaTip.Contains("자리로 묻기") && SettingsWindow.UiaTip.Contains("99.82%");
                    bool tipStageOk = StartWindow.StageCheckTip.Contains("정밀 보정") && StartWindow.StageCheckTip.Contains("둘 다 끌 수는 없음");
                    bool tipPreciseOk = PreciseReader.SettingTip.Contains("혼자 읽음") && !PreciseReader.SettingTip.Contains("87.7%");
                    bool tipPaddleOk = tipPaddle.Detail.Contains("2026-12-03") && tipPaddle.Detail.Contains("0.90초") &&
                        tipPaddle.Detail.Contains("98.6%") && !tipPaddle.Detail.Contains("0.95초") && tipPaddle.Speed == 3 && tipPaddle.Accuracy == 5;
                    bool tipTessOk = tipTess.Detail.Contains("2026-11") && tipTess.Detail.Contains("2026-12-03") && tipTess.Speed == 4 && tipTess.Accuracy == 4;
                    // v6.1.0 외부 AI 주의 글이 칸(358×42) 안에 다 들어가는가
                    bool tipNoticeOk;
                    using (System.Drawing.Graphics noticeG = System.Drawing.Graphics.FromHwnd(IntPtr.Zero))
                    using (var noticeFont = new System.Drawing.Font("Malgun Gothic", 8.1f))
                    {
                        float dpi = noticeG.DpiX / 96f;
                        var noticeBox = new System.Drawing.Size((int)(358 * dpi), 10000);
                        tipNoticeOk = new[] { SettingsWindow.GeminiNotice, SettingsWindow.DeepLNotice }.All(t =>
                            System.Windows.Forms.TextRenderer.MeasureText(noticeG, t, noticeFont, noticeBox, System.Windows.Forms.TextFormatFlags.WordBreak).Height <= 42 * dpi);
                    }
                    // 1단계 탭 상태 줄(짧은 글)이 칸 너비 안에 다 들어가는가 — 넘치면 끝이 "…" 로 잘려 보임
                    bool tipLineOk;
                    int tipLineW, tipLineMax;
                    using (System.Drawing.Graphics tipG = System.Drawing.Graphics.FromHwnd(IntPtr.Zero))
                    using (System.Windows.Forms.Label tipLine = Appearance.Label(EngineScores.TesseractStatusLine, 14, 66, 464, 26, 8.1f, Appearance.Muted))
                    {
                        tipLineW = System.Windows.Forms.TextRenderer.MeasureText(tipG, tipLine.Text, tipLine.Font).Width;
                        tipLineMax = (int)(464 * tipG.DpiX / 96f);
                        tipLineOk = EngineScores.TesseractStatusLine.Contains("0.24초") && EngineScores.TesseractStatusLine.Contains("98.1%") &&
                            tipLineW <= tipLineMax;
                    }
                    check("Settings Window Descriptions (v6.0.1): Point-Ask / Stage 2 Polish / PP-OCR Solo Read / 2026-12 Numbers",
                        tipUiaOk && tipStageOk && tipPreciseOk && tipPaddleOk && tipTessOk && tipLineOk && tipNoticeOk,
                        string.Format("uia={0}, stage={1}, precise={2}, paddle={3}, tess={4}, line={5}({6}/{7}px), notice={8}",
                            tipUiaOk, tipStageOk, tipPreciseOk, tipPaddleOk, tipTessOk, tipLineOk, tipLineW, tipLineMax, tipNoticeOk));
                }

                // v5.3.45 단계별 설정: 2단계 글자 읽기 엔진(기본 = 1단계와 같음 · 옛 파일 · 왕복 · 묶음 설정), 단계별 탭 이름, 단계별 요약
                {
                    var s2def = new Settings();
                    bool defOk = s2def.Stage2OcrMode == Stage2OcrChoice.SameAsStage1 && s2def.EffectiveStage2OcrMode == s2def.OcrMode &&
                        !s2def.UsesPaddleOcr && Settings.FastLocalStage2OcrMode == Stage2OcrChoice.SameAsStage1;
                    // 쓰던 설정 파일(값 없음)은 1단계와 같음으로 읽는다
                    string s2OldPath = Path.Combine(tempDataDir, "stage2ocr_old.txt");
                    File.WriteAllLines(s2OldPath, new[] { "version=win-v5", "ocrMode=PaddleXLocal", "dwellRefineMode=OfflineHighQuality" }, new UTF8Encoding(false));
                    Settings s2Old = Settings.Load(s2OldPath);
                    bool oldFileOk = s2Old.Stage2OcrMode == Stage2OcrChoice.SameAsStage1 && s2Old.EffectiveStage2OcrMode == OcrEngineMode.PaddleXLocal &&
                        s2Old.UsesPaddleOcr;
                    // 따로 고르면 2단계만 그 엔진을 쓴다. 2단계가 꺼져 있으면 PP-OCR 을 미리 켜지 않는다
                    var s2Pick = new Settings
                    {
                        OcrMode = OcrEngineMode.TesseractBuiltIn, Stage2OcrMode = Stage2OcrChoice.PaddleXLocal, ActivePreset = QuickPreset.CustomUser
                    };
                    bool pickOk = s2Pick.EffectiveStage2OcrMode == OcrEngineMode.PaddleXLocal && s2Pick.UsesPaddleOcr &&
                        !new Settings { Stage2OcrMode = Stage2OcrChoice.PaddleXLocal, DwellRefineMode = DwellRefineEngineMode.Off }.UsesPaddleOcr &&
                        new Settings { OcrMode = OcrEngineMode.PaddleXLocal, Stage2OcrMode = Stage2OcrChoice.TesseractBuiltIn }.EffectiveStage2OcrMode == OcrEngineMode.TesseractBuiltIn;
                    string s2NewPath = Path.Combine(tempDataDir, "stage2ocr_new.txt");
                    s2Pick.Save(s2NewPath);
                    Settings s2Back = Settings.Load(s2NewPath);
                    bool roundOk2 = s2Back.Stage2OcrMode == Stage2OcrChoice.PaddleXLocal && s2Back.Clone().Stage2OcrMode == Stage2OcrChoice.PaddleXLocal &&
                        File.ReadAllText(s2NewPath).Contains("stage2OcrMode=PaddleXLocal");
                    // 잘못된 값은 버린다
                    string s2BadPath = Path.Combine(tempDataDir, "stage2ocr_bad.txt");
                    File.WriteAllLines(s2BadPath, new[] { "version=win-v5", "stage2OcrMode=7" }, new UTF8Encoding(false));
                    bool badOk = Settings.Load(s2BadPath).Stage2OcrMode == Stage2OcrChoice.SameAsStage1;
                    // 묶음 설정: 사용자 설정 → 초고속 로컬 → 사용자 설정으로 돌아오면 고른 값 그대로
                    s2Pick.ApplyFastLocalPreset(true, false);
                    bool presetOk2 = s2Pick.Stage2OcrMode == Settings.FastLocalStage2OcrMode;
                    s2Pick.RestoreCustomPresetSnapshot();
                    presetOk2 = presetOk2 && s2Pick.Stage2OcrMode == Stage2OcrChoice.PaddleXLocal;
                    // 설정 창 탭 이름
                    string[] tabNames;
                    using (var stageWin = new SettingsWindow(new Settings(), 0, 0, cfg => null, null, null, null, null))
                        tabNames = stageWin.TabTitlesForTest();
                    bool tabsOk = tabNames.Length == 5 && tabNames[0] == SettingsWindow.Stage1TabTitle &&
                        tabNames[1] == SettingsWindow.Stage2TabTitle && tabNames[2] == SettingsWindow.CommonTabTitle;
                    // 단계별 요약 두 줄
                    string row1, row2, row2Tip, rowOff1, rowOff2, rowOffTip, rowKeep1, rowKeep2, rowKeepTip, rowSw1, rowSw2, rowSwTip;
                    OverlayApp.BuildStageRows(new Settings { DwellRefineDelayMs = 1000 }, "Tesseract 5 (내장 CPU)",
                        "1단계 Bergamot 기본 → 2단계 Bergamot 고품질", out row1, out row2, out row2Tip);
                    OverlayApp.BuildStageRows(new Settings { DwellRefineMode = DwellRefineEngineMode.Off }, "Tesseract 5 (내장 CPU)",
                        "Bergamot 기본 · 준비됨", out rowOff1, out rowOff2, out rowOffTip);
                    OverlayApp.BuildStageRows(new Settings { UltraFastStage1 = false }, "Tesseract 5 (내장 CPU)",
                        "1단계 Bergamot 기본 → 2단계 Bergamot 고품질", out rowKeep1, out rowKeep2, out rowKeepTip);
                    OverlayApp.BuildStageRows(new Settings { UltraFastStage1 = false, PreciseRead = false, Stage2OcrMode = Stage2OcrChoice.PaddleXLocal },
                        "Tesseract 5 (내장 CPU)", "1단계 Bergamot 기본 → 2단계 Bergamot 고품질", out rowSw1, out rowSw2, out rowSwTip);
                    bool rowsOk = row1 == "읽기 Tesseract 5 (내장 CPU)  →  번역 Bergamot 기본" &&
                        row2.StartsWith("다시 읽기 Tesseract 5") && row2.EndsWith("번역 Bergamot 고품질") && row2Tip.Contains("1.0초") &&
                        rowOff1.EndsWith("번역 Bergamot 기본 · 준비됨") && rowOff2.StartsWith("꺼짐") &&
                        rowKeep2.StartsWith("읽기 1단계 결과 사용") &&
                        rowSw2 == "다시 읽기 PP-OCRv4  →  번역 Bergamot 고품질";
                    check("Stage-Grouped Settings (stage 2 OCR choice, stage tabs, stage summary rows)",
                        defOk && oldFileOk && pickOk && roundOk2 && badOk && presetOk2 && tabsOk && rowsOk,
                        string.Format("def={0}, oldFile={1}, pick={2}, round={3}, bad={4}, preset={5}, tabs={6}[{7}], rows={8}['{9}' | '{10}']",
                            defOk, oldFileOk, pickOk, roundOk2, badOk, presetOk2, tabsOk, string.Join(", ", tabNames), rowsOk, row1, row2));
                }

                // v5.3.46 단계 켜고 끄기: 1단계만 / 둘 다 / 2단계만(처음부터 정밀)
                {
                    var enc = new UTF8Encoding(false);
                    // 기본: 둘 다 켬
                    var stDef = new Settings();
                    bool stDefOk = stDef.Stage1Enabled && stDef.Stage2Enabled && !stDef.Stage2Only && stDef.UltraFastActive;
                    // 예전 설정 파일(stage1Enabled 없음): 1단계 켬. '초고속 켬 + 2단계 끔'은 그때처럼 보통 읽기로 남는다
                    string stOldPath = Path.Combine(tempDataDir, "stages_old.txt");
                    File.WriteAllLines(stOldPath, new[] { "version=win-v5", "ultraFastStage1=True", "dwellRefineMode=Off" }, enc);
                    Settings stOld = Settings.Load(stOldPath);
                    bool stOldOk = stOld.Stage1Enabled && !stOld.Stage2Enabled && !stOld.UltraFastStage1 && !stOld.UltraFastActive;
                    string stOld2Path = Path.Combine(tempDataDir, "stages_old2.txt");
                    File.WriteAllLines(stOld2Path, new[] { "version=win-v5", "ultraFastStage1=True", "dwellRefineMode=OfflineHighQuality" }, enc);
                    Settings stOld2 = Settings.Load(stOld2Path);
                    stOldOk = stOldOk && stOld2.Stage1Enabled && stOld2.UltraFastStage1 && stOld2.UltraFastActive && !stOld2.Stage2Only;
                    // 새 파일(stage1Enabled 있음): '초고속 켬 + 2단계 끔' = 1단계만 초고속
                    string stNewPath = Path.Combine(tempDataDir, "stages_new.txt");
                    File.WriteAllLines(stNewPath, new[] { "version=win-v5", "ultraFastStage1=True", "dwellRefineMode=Off", "stage1Enabled=True" }, enc);
                    Settings stNew = Settings.Load(stNewPath);
                    bool stNewOk = stNew.UltraFastStage1 && stNew.UltraFastActive && !stNew.Stage2Enabled;
                    // 체크 바꾸기: 끄기 직전 엔진을 기억했다가 되돌린다. 둘 다 끄기는 받지 않는다
                    var stSet = new Settings { DwellRefineMode = DwellRefineEngineMode.ClaudeApi };
                    bool c1 = stSet.SetStages(true, false);
                    bool setOk = c1 && stSet.DwellRefineMode == DwellRefineEngineMode.Off && stSet.LastDwellRefineMode == DwellRefineEngineMode.ClaudeApi &&
                        stSet.UltraFastActive;
                    bool c0 = stSet.SetStages(false, false);
                    setOk = setOk && !c0 && stSet.Stage1Enabled && !stSet.Stage2Enabled;
                    bool c2 = stSet.SetStages(false, true);
                    setOk = setOk && c2 && stSet.DwellRefineMode == DwellRefineEngineMode.ClaudeApi && stSet.Stage2Only && !stSet.UltraFastActive;
                    bool c3 = stSet.SetStages(true, true);
                    setOk = setOk && c3 && stSet.Stage1Enabled && stSet.Stage2Enabled && !stSet.Stage2Only && !stSet.SetStages(true, true);
                    // 둘 다 꺼진 값은 1단계 켬으로 바로잡는다
                    string stBadPath = Path.Combine(tempDataDir, "stages_bad.txt");
                    File.WriteAllLines(stBadPath, new[] { "version=win-v5", "dwellRefineMode=Off", "stage1Enabled=False" }, enc);
                    bool normOk = Settings.Load(stBadPath).Stage1Enabled;
                    // 저장·읽기 왕복
                    var stSave = new Settings { DwellRefineMode = DwellRefineEngineMode.OfflineHighQuality, ActivePreset = QuickPreset.CustomUser };
                    stSave.SetStages(false, true);
                    stSave.LastDwellRefineMode = DwellRefineEngineMode.OfflineHighQuality;
                    string stRtPath = Path.Combine(tempDataDir, "stages_rt.txt");
                    stSave.Save(stRtPath);
                    Settings stBack = Settings.Load(stRtPath);
                    bool stRoundOk = !stBack.Stage1Enabled && stBack.Stage2Only && stBack.Clone().Stage2Only &&
                        stBack.LastDwellRefineMode == DwellRefineEngineMode.OfflineHighQuality &&
                        File.ReadAllText(stRtPath).Contains("stage1Enabled=False");
                    // 묶음 설정: 초고속 로컬은 둘 다 켬, 사용자 설정으로 돌아오면 2단계만 그대로
                    stBack.ApplyFastLocalPreset(false, false);
                    bool stPresetOk = stBack.Stage1Enabled && stBack.Stage2Enabled;
                    stBack.RestoreCustomPresetSnapshot();
                    stPresetOk = stPresetOk && stBack.Stage2Only;
                    // 요약 줄
                    string o1, o2, oTip, pTxt, pTip, p1Txt, p1Tip;
                    var only2 = new Settings { Stage1Enabled = false, DwellRefineDelayMs = 1000 };
                    OverlayApp.BuildStageRows(only2, "Tesseract 5 (내장 CPU)", "1단계 Bergamot 기본 → 2단계 Bergamot 고품질", out o1, out o2, out oTip);
                    OverlayApp.BuildPrecisionEffectSummary(only2, out pTxt, out pTip);
                    OverlayApp.BuildPrecisionEffectSummary(new Settings { DwellRefineMode = DwellRefineEngineMode.Off }, out p1Txt, out p1Tip);
                    bool stRowsOk = o1.StartsWith("꺼짐") && o2.StartsWith("읽기 Tesseract 5") && o2.EndsWith("번역 Bergamot 고품질") &&
                        oTip.Contains("처음부터") && pTxt.StartsWith("처음부터 정밀") && p1Txt.StartsWith("정밀 꺼짐(초고속 개략)");
                    // 시작 화면 체크 칸: 설정 값과 맞고, 누르면 알리고, 둘 다 끄면 되돌아온다
                    int stCalls = 0; bool lastS1 = true, lastS2 = true;
                    bool stUiOk;
                    using (var sw = new StartWindow(null, null, null, null, null, null, null, null, null, null, null, null,
                        delegate(bool a, bool b) { stCalls++; lastS1 = a; lastS2 = b; }))
                    {
                        sw.UpdateStatus(only2, false, Rectangle.Empty, false, o1, true, "", o2);
                        bool shown = !sw.Stage1CheckedForTest && sw.Stage2CheckedForTest && stCalls == 0;
                        sw.SetStageCheckForTest(2, false);                // 둘 다 끄기 → 되돌아옴, 알리지 않음
                        bool bounce = sw.Stage2CheckedForTest && stCalls == 0;
                        sw.SetStageCheckForTest(1, true);                 // 1단계 켜기 → 알림(true, true)
                        bool told = stCalls == 1 && lastS1 && lastS2;
                        sw.SetStageCheckForTest(2, false);                // 2단계 끄기 → 알림(true, false)
                        told = told && stCalls == 2 && lastS1 && !lastS2;
                        // v6.1.0 창이 뜨자마자 누른 Space·Enter 가 업데이트를 부르지 않게, 업데이트 단추는 탭 순서의 맨 뒤에 있다
                        var updateBtn = sw.Controls.OfType<System.Windows.Forms.Button>().FirstOrDefault(b => b.Text == "업데이트");
                        bool updateLast = updateBtn != null && sw.Controls.Cast<System.Windows.Forms.Control>().All(c => c == updateBtn || c.TabIndex < updateBtn.TabIndex);
                        stUiOk = shown && bounce && told && updateLast;
                    }
                    // 흐름: 새 화면을 1단계 없이 바로 정밀 번역해도 번역이 나오고, 그 뒤 같은 화면을 보통 읽기로 다시 봐도 탈이 없다
                    bool stFlowOk; int stFlowN = -1;
                    using (var sTr = new LocalTranslator(appDirectory, tempDataDir))
                    using (var scene = RenderDarkGitLensScene())
                    {
                        var rOpts = new TranslationOptions
                        {
                            UseOfflineEngine = false, UseUiAutomation = false, SkipCodeAndKorean = true,
                            DisplayMode = TranslationDisplayMode.SinglePassFast, IsStage2Refine = true,
                            TargetWindow = IntPtr.Zero, WindowBounds = new Rectangle(0, 0, scene.Width, scene.Height)
                        };
                        var rFrame = sTr.Translate((Bitmap)scene.Clone(), rOpts, 60, null, CancellationToken.None);
                        stFlowN = rFrame != null && rFrame.Patches != null ? rFrame.Patches.Count : -1;
                        var pOpts = new TranslationOptions
                        {
                            UseOfflineEngine = false, UseUiAutomation = false, SkipCodeAndKorean = true,
                            DisplayMode = TranslationDisplayMode.SinglePassFast,
                            TargetWindow = IntPtr.Zero, WindowBounds = new Rectangle(0, 0, scene.Width, scene.Height)
                        };
                        var again = sTr.Translate((Bitmap)scene.Clone(), pOpts, 60, null, CancellationToken.None);
                        stFlowOk = rFrame != null && rFrame.IsRefined && !rFrame.IsDraft && stFlowN >= 2 && !sTr.DraftPending &&
                            (again == null || (again.Patches != null && again.Patches.Count == stFlowN));
                    }
                    check("Stage Toggles (stage 1 only / both / stage 2 only: settings, old file, remember engine, never both off, rows, start checks, direct precise flow)",
                        stDefOk && stOldOk && stNewOk && setOk && normOk && stRoundOk && stPresetOk && stRowsOk && stUiOk && stFlowOk,
                        string.Format("def={0}, oldFile={1}, newFile={2}, set={3}, norm={4}, round={5}, preset={6}, rows={7}['{8}' | '{9}' | '{10}'], ui={11}, flow={12}({13} patches)",
                            stDefOk, stOldOk, stNewOk, setOk, normOk, stRoundOk, stPresetOk, stRowsOk, o1, o2, pTxt, stUiOk, stFlowOk, stFlowN));
                }

                // 1. WCAG contrast text color
                Color onYellow = OverlayWindow.ChooseTextColor(Color.FromArgb(255, 255, 0));
                Color onCyan = OverlayWindow.ChooseTextColor(Color.FromArgb(0, 255, 255));
                Color onBlueBtn = OverlayWindow.ChooseTextColor(Color.FromArgb(0, 122, 204));
                Color onDark = OverlayWindow.ChooseTextColor(Color.FromArgb(30, 30, 30));
                check("WCAG Contrast Color",
                    onYellow.R < 60 && onCyan.R < 60 && onBlueBtn == Color.White && onDark == Color.White,
                    string.Format("Yellow->{0}, Cyan->{1}, BlueBtn->{2}, Dark->{3}", onYellow.Name, onCyan.Name, onBlueBtn.Name, onDark.Name));

                // 2. 4-edge mode background estimation (resisting underlines/borders)
                using (var bgBmp = new Bitmap(200, 60, PixelFormat.Format32bppRgb))
                {
                    using (Graphics g = Graphics.FromImage(bgBmp))
                    {
                        g.Clear(Color.FromArgb(0, 122, 204));
                        using (var whitePen = new Pen(Color.White, 1))
                            g.DrawLine(whitePen, 20, 40, 180, 40); // underline right under area
                    }
                    Color est = OverlayWindow.EstimateBackground(bgBmp, new Rectangle(20, 15, 160, 25), false);
                    bool bgOk = Math.Abs(est.R - 0) <= 16 && Math.Abs(est.G - 122) <= 16 && Math.Abs(est.B - 204) <= 16;
                    check("4-Edge Mode Background Estimation", bgOk, string.Format("RGB({0},{1},{2})", est.R, est.G, est.B));
                }

                // 3. Dictionary patterns, icon noise stripping, and user dictionary reload
                using (var book = new PhraseBook(appDirectory, tempDataDir))
                {
                    string t1, t2, t3, t4, t5, t6;
                    bool ok1 = book.TryTranslateLabel("> Settings", out t1) && t1 == "설정";
                    bool ok2 = book.TryTranslateLabel("2 hours ago", out t2) && t2 == "2시간 전";
                    bool ok3 = book.TryTranslateLabel("3 warnings remaining", out t3) && t3 == "경고 3개 남음";
                    bool ok4 = book.TryTranslateLabel("Loading 75%", out t4) && t4 == "불러오는 중 75%";
                    bool ok5 = book.TryTranslateLabel("Page 2 of 10", out t5) && t5 == "2 / 10 페이지";
                    bool ok6 = book.TryTranslateLabel("Save (&S)", out t6) && t6 == "저장 (&S)";
                    check("Extended Patterns & Icon Noise", ok1 && ok2 && ok3 && ok4 && ok5 && ok6,
                        string.Format("{0} | {1} | {2} | {3} | {4} | {5}", t1, t2, t3, t4, t5, t6));

                    File.WriteAllText(book.UserPhrasesPath, "# comment\r\nDeploy now\t지금 배포\r\n", Encoding.UTF8);
                    book.Reload();
                    string tUser;
                    bool okUser = book.TryTranslateLabel("Deploy now", out tUser) && tUser == "지금 배포";
                    check("User Dictionary & Hot Reload", okUser, "Deploy now -> " + tUser);

                    // 3b. Expanded dictionary count (1000+), app-specific dict, dynamic templates, and instant user override
                    string tCode, tBrowser, tTpl1, tTpl2, tTpl3, tTpl4, tCaps;
                    bool okCode = book.TryTranslateLabel("Watch", "Code", out tCode) && tCode == "조사식";
                    bool okBrowser = book.TryTranslateLabel("Inspect", "chrome", out tBrowser) && tBrowser == "검사";
                    bool okTpl1 = book.TryTranslateLabel("Sign in to GitHub", out tTpl1) && tTpl1 == "GitHub에 로그인";
                    bool okTpl2 = book.TryTranslateLabel("Updated 5 minutes ago", out tTpl2) && tTpl2 == "5분 전 업데이트됨";
                    bool okTpl3 = book.TryTranslateLabel("2.4 MB remaining", out tTpl3) && tTpl3 == "2.4 MB 남음";
                    bool okTpl4 = book.TryTranslateLabel("Showing 1-20 of 150", out tTpl4) && tTpl4 == "150개 중 1~20 표시";
                    bool okCaps = book.TryTranslateLabel("GET STARTED", out tCaps) && tCaps == "시작하기";
                    bool okAdd = book.AddOrUpdateUserPhrase("Custom Widget", "사용자 위젯");
                    string tAdded;
                    bool okLookupAdd = book.TryTranslateLabel("Custom Widget", out tAdded) && tAdded == "사용자 위젯";
                    check("Expanded Dict (1000+), App Dict & Dynamic Templates",
                        book.PhraseCount >= 800 && okCode && okBrowser && okTpl1 && okTpl2 && okTpl3 && okTpl4 && okCaps && okAdd && okLookupAdd,
                        string.Format("dictCount={0}, code(Watch)={1}, tpl={2} | {3} | {4}",
                            book.PhraseCount, tCode, tTpl1, tTpl2, tTpl3));

                    // 3c. Translation Pre/Post-processing & Backend JSON Array Parser
                    string capsNorm = TranslationPipeline.NormalizeAllCaps("CHECK API SETTINGS NOW");
                    ProtectedText pt = TranslationPipeline.PreprocessForEngine("Press Ctrl+Shift+P in GitLens Pro for v5.2.0", true);
                    string post = TranslationPipeline.PostprocessTranslation(
                        pt.Text.Replace("Press", "누르세요") + " 응용 프로그램을 다시 시작하십시오 설정 설정 설정 지점",
                        pt.Tokens, true, "Press Ctrl+Shift+P to switch branch");
                    string[] parsedJson = TranslationBackends.ExtractJsonStringArray("```json\n[\"첫 번째\", \"두 번째\"]\n```", 2);
                    string parsedErr = TranslationBackends.ExtractApiErrorMessage("{\n  \"error\": {\n    \"code\": 404,\n    \"message\": \"models/gemini-old is not found\"\n  }\n}", 404);
                    string parsedClaudeErr = TranslationBackends.ExtractApiErrorMessage("{\"type\":\"error\",\"error\":{\"type\":\"invalid_request_error\",\"message\":\"Your credit balance is too low\"}}", 400);
                    string prevEnv = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
                    Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", "sk-ant-test-auto-detect");
                    bool envResolved = TranslationBackends.ResolveApiKey("", "ANTHROPIC_API_KEY") == "sk-ant-test-auto-detect" &&
                        TranslationBackends.IsConfigured(new BackendConfig { Mode = TranslationBackendMode.ClaudeApi, ClaudeApiKey = "" });
                    Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", "");
                    // v6.1.0 키가 없으면(사용자·PC 환경변수에도) Claude 를 쓰지 않는다
                    bool keyOnlyOk = TranslationBackends.IsConfigured(new BackendConfig { Mode = TranslationBackendMode.ClaudeApi, ClaudeApiKey = "" }) ==
                        !string.IsNullOrEmpty(TranslationBackends.ReadEnvKey("ANTHROPIC_API_KEY"));
                    Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", prevEnv);
                    bool effortOk = TranslationBackends.NormalizeClaudeEffort("HIGH") == "high" &&
                        TranslationBackends.NormalizeClaudeEffort("xhigh") == "xhigh" &&
                        TranslationBackends.NormalizeClaudeEffort("") == "low";
                    bool pipeOk = capsNorm == "Check API settings now" &&
                        post.Contains("Ctrl+Shift+P") && post.Contains("GitLens Pro") && post.Contains("v5.2.0") &&
                        post.Contains("앱을 다시 시작하세요") && post.Contains("브랜치") && !post.Contains("설정 설정 설정") &&
                        parsedJson.Length == 2 && parsedJson[0] == "첫 번째" && parsedJson[1] == "두 번째" &&
                        parsedErr.Contains("404") && parsedErr.Contains("gemini-old") &&
                        parsedClaudeErr.Contains("크레딧") && envResolved && keyOnlyOk && effortOk;
                    check("Pre/Post-Processing (Caps, Tokens, Glossary, JSON Parse & Claude Key)", pipeOk,
                        string.Format("caps='{0}', restored={1}, keyOnly={2}, effort={3}", capsNorm, post.Contains("GitLens Pro"), keyOnlyOk, effortOk));
                }

                // 3d. TextStyleAnalyzer: typography-calibrated font size, tight InkBounds/CoverArea, alignment, Bold/Color/Underline
                using (var styleBmp = RenderStyleTestCanvas())
                {
                    TextStyle stReg14 = TextStyleAnalyzer.AnalyzeSingle(styleBmp, new Rectangle(20, 18, 220, 26), 1, false, "Regular sample text");
                    TextStyle stBold14 = TextStyleAnalyzer.AnalyzeSingle(styleBmp, new Rectangle(20, 56, 220, 26), 1, false, "Bold heading text");
                    TextStyle stTitle28 = TextStyleAnalyzer.AnalyzeSingle(styleBmp, new Rectangle(20, 96, 300, 44), 1, false, "Large Heading");
                    TextStyle stBtnSmall = TextStyleAnalyzer.AnalyzeSingle(styleBmp, new Rectangle(20, 152, 180, 42), 1, true, "Save changes");
                    TextStyle stBlueUl = TextStyleAnalyzer.AnalyzeSingle(styleBmp, new Rectangle(220, 160, 140, 28), 1, false, "Or sign in");
                    TextStyle stRedErr = TextStyleAnalyzer.AnalyzeSingle(styleBmp, new Rectangle(20, 210, 200, 26), 1, false, "Connection lost");
                    TextStyle stMuted = TextStyleAnalyzer.AnalyzeSingle(styleBmp, new Rectangle(260, 210, 100, 26), 1, false, "8 hours ago");
                    TextStyle stLowerOnly = TextStyleAnalyzer.AnalyzeSingle(styleBmp, new Rectangle(380, 210, 90, 26), 1, false, "more");

                    bool sizeOk = stReg14.FontSizePx >= 11.0f && stReg14.FontSizePx <= 14.5f &&
                        stTitle28.FontSizePx >= 22.0f && stTitle28.FontSizePx <= 28.5f &&
                        stBtnSmall.FontSizePx >= 11.0f && stBtnSmall.FontSizePx <= 14.5f &&
                        stLowerOnly.FontSizePx >= 11.0f && stLowerOnly.FontSizePx <= 14.5f &&
                        Math.Abs(stReg14.FontSizePx - stLowerOnly.FontSizePx) <= 1.5f;
                    bool alignOk = !stReg14.CenterAligned && stBtnSmall.CenterAligned &&
                        stBtnSmall.CoverArea.Width < 160 && stReg14.InkBounds.Width > 40;
                    bool boldOk = !stReg14.IsBold && stBold14.IsBold;
                    bool ulOk = stBlueUl.IsUnderline && !stReg14.IsUnderline;
                    bool colorOk = stBlueUl.Foreground.B > stBlueUl.Foreground.R + 60 &&
                        stRedErr.Foreground.R > stRedErr.Foreground.B + 80 &&
                        stMuted.Foreground.R < 175 && stMuted.Foreground.R > 95;

                    // Verify sibling font-size harmonization snaps menu/row siblings to one uniform median size.
                    var sibList = new List<TextPatch>
                    {
                        new TextPatch(new Rectangle(20, 210, 60, 22), "파일", Color.White, 1, false,
                            new TextStyle(Color.White, Color.Black, 12.0f, false, false, false, new Rectangle(20, 212, 50, 14), new Rectangle(20, 210, 60, 22))),
                        new TextPatch(new Rectangle(100, 210, 70, 22), "편집", Color.White, 1, false,
                            new TextStyle(Color.White, Color.Black, 12.5f, false, false, false, new Rectangle(100, 212, 60, 14), new Rectangle(100, 210, 70, 22))),
                        new TextPatch(new Rectangle(190, 210, 70, 22), "더보기", Color.White, 1, false,
                            new TextStyle(Color.White, Color.Black, 13.5f, false, false, false, new Rectangle(190, 212, 60, 14), new Rectangle(190, 210, 70, 22)))
                    };
                    TextStyleAnalyzer.HarmonizeSiblingFontSizes(sibList);
                    bool sibOk = Math.Abs(sibList[0].Style.FontSizePx - 12.5f) < 0.01f &&
                        Math.Abs(sibList[1].Style.FontSizePx - 12.5f) < 0.01f &&
                        Math.Abs(sibList[2].Style.FontSizePx - 12.5f) < 0.01f;

                    // Benchmark 20-patch single-LockBits batch style analysis + harmonization + smart expansion
                    var benchPatches = new List<TextPatch>(20);
                    for (int i = 0; i < 20; i++)
                        benchPatches.Add(new TextPatch(new Rectangle(20, 18 + (i % 4) * 40, 200, 26), "테스트 문장", Color.Empty, 1, false, null, default(Rectangle), "Regular sample text"));
                    var swStyle = Stopwatch.StartNew();
                    var styledBatch = TextStyleAnalyzer.ApplyStylesAndExpand(styleBmp, benchPatches);
                    swStyle.Stop();

                    check("TextStyleAnalyzer (Optical Hangul 0.5px, Row-Density, Sibling Snap, Bold/Color/UL)",
                        sizeOk && alignOk && boldOk && ulOk && colorOk && sibOk && styledBatch.Count == 20,
                        string.Format("reg14={0:0.#}px(C={1}), lower14={2:0.#}px, title28={3:0.#}px, btn42={4:0.#}px, sibSnap={5}, bold={6}, ul={7}, batch20={8}ms",
                            stReg14.FontSizePx, stReg14.CenterAligned, stLowerOnly.FontSizePx, stTitle28.FontSizePx,
                            stBtnSmall.FontSizePx, sibOk, stBold14.IsBold, stBlueUl.IsUnderline, swStyle.ElapsedMilliseconds));
                }

                // 4. Coding function exclusion vs. ALL regular English words & technical prose inclusion
                string[] codeSamples =
                {
                    "const result = await fetch(url);",
                    "if (user_id != null) return false;",
                    "public static void Main(string[] args)",
                    "calculateTotal(a, b)",
                    "fetchData()",
                    "console.log(msg)",
                    "def parse_json(raw):",
                    "user_id",
                    "handleClick",
                    "Traceback (most recent call last):",
                    "ZeroDivisionError: division by zero",
                    "AAAAA",
                    "NNNN^NN",
                    "이미 한국어 문장입니다"
                };
                string[] englishSamples =
                {
                    "Artifacts",
                    "Latency",
                    "Workflow",
                    "Auto-save",
                    "Import/Export",
                    "1. Overview",
                    "(Beta)",
                    "Settings:",
                    "Pro+",
                    "Delete 3 file(s)",
                    "export data.",
                    "try again.",
                    "Return to home.",
                    "Try GitLens Pro",
                    "Unlock this feature for privately hosted repos with GitLens Pro",
                    "The water() function returns a Schedule which is completed with a Summary object.",
                    "The plan name (<draft> in this sample) and page number are shown so you can find the bed again.",
                    "Restart the app to apply these changes."
                };
                bool allCodeSkipped = codeSamples.All(sample => TextFilters.ShouldSkipPassage(sample, 90, true));
                bool allEnglishKept = englishSamples.All(sample => !TextFilters.ShouldSkipPassage(sample, 60, true));
                var singleWordInputs = new List<DetectedLine>();
                for (int i = 0; i < englishSamples.Length; i++)
                    singleWordInputs.Add(new DetectedLine(englishSamples[i], new Rectangle(20, 20 + i * 32, 180, 14), 60f, 1, false));
                var foundEnglish = TextFilters.FindPassages(singleWordInputs, new List<TextPatch>(), true, Point.Empty);
                bool allEnglishPassages = foundEnglish.Count == englishSamples.Length;
                check("Coding-Function-Only Exclusion & All-English-Word Inclusion",
                    allCodeSkipped && allEnglishKept && allEnglishPassages,
                    string.Format("codeSkipped={0}/{1}, englishKept={2}/{3}, passages={4}/{5}",
                        codeSamples.Count(sample => TextFilters.ShouldSkipPassage(sample, 90, true)), codeSamples.Length,
                        englishSamples.Count(sample => !TextFilters.ShouldSkipPassage(sample, 60, true)), englishSamples.Length,
                        foundEnglish.Count, englishSamples.Length));

                // 5. Centered paragraph merging & numbered list/subtext non-merging
                var centeredLines = new List<DetectedLine>
                {
                    new DetectedLine("Welcome to the new workspace", new Rectangle(100, 100, 260, 20), 92),
                    new DetectedLine("for faster offline work.", new Rectangle(135, 124, 190, 20), 92)
                };
                var passages = TextFilters.FindPassages(centeredLines, new List<TextPatch>(), true, Point.Empty);
                var hnListLines = new List<DetectedLine>
                {
                    new DetectedLine("1. First story headline without period", new Rectangle(40, 40, 280, 18), 95),
                    new DetectedLine("120 points by alice 2 hours ago", new Rectangle(64, 60, 200, 14), 95),
                    new DetectedLine("2. Second story headline without period", new Rectangle(40, 78, 290, 18), 95),
                    new DetectedLine("8.1. Syntax Errors", new Rectangle(20, 160, 150, 16), 95),
                    new DetectedLine("8.2. Exceptions", new Rectangle(20, 178, 140, 16), 95)
                };
                var listPassages = TextFilters.FindPassages(hnListLines, new List<TextPatch>(), true, Point.Empty);
                check("Centered Paragraph Merge & List/Subtext Separation",
                    passages.Count == 1 && passages[0].Text.Contains("Welcome") && passages[0].Text.Contains("offline work") &&
                    listPassages.Count == 5,
                    string.Format("merged='{0}', listDistinct={1}/5",
                        passages.Count > 0 ? passages[0].Text : "(none)", listPassages.Count));

                // 6. Settings v5 save/load + legacy v3 compatibility + Process exclusion
                string v5Path = Path.Combine(tempDataDir, "settings-v5.txt");
                var s = new Settings
                {
                    StartModifiers = ModifierCombo.CtrlShift,
                    StartKey = Keys.T,
                    StopModifiers = ModifierCombo.CtrlShift,
                    StopKey = Keys.None,
                    CaptureModifiers = ModifierCombo.CtrlShift,
                    CaptureKey = Keys.R,
                    PeekModifiers = ModifierCombo.CtrlWin,
                    PeekKey = Keys.Z,
                    Interval = 300,
                    MaxFont = 24,
                    OverlayOpacity = 55,
                    UseOfflineEngine = true,
                    BackendMode = TranslationBackendMode.OfflineBergamot,
                    CodeExplainMode = CodeExplainEngineMode.ClaudeApi,
                    DisplayMode = TranslationDisplayMode.OverviewCardThenRefine,
                    DwellRefineMode = DwellRefineEngineMode.OfflineHighQuality,
                    DwellRefineDelayMs = 1800,
                    IgnoreMicroChangesWhenSettled = true,
                    UseUiAutomation = true,
                    SkipCodeAndKorean = true,
                    StartMinimized = true,
                    ExcludedProcesses = "KakaoTalk, CustomGame.exe"
                };
                s.Save(v5Path);
                Settings loaded = Settings.Load(v5Path);
                bool separateEnginesOk = loaded.ToBackendConfig().Mode == TranslationBackendMode.OfflineBergamot &&
                    loaded.ToCodeExplainBackendConfig().Mode == TranslationBackendMode.ClaudeApi;
                BackendConfig stage1Cfg = loaded.ToStage1BackendConfig(Path.Combine(appDirectory, "engine"));
                BackendConfig stage2Cfg = loaded.ToDwellRefineBackendConfig(Path.Combine(appDirectory, "engine"));
                bool twoStageOk = loaded.DisplayMode == TranslationDisplayMode.OverviewCardThenRefine &&
                    loaded.DwellRefineMode == DwellRefineEngineMode.OfflineHighQuality &&
                    loaded.DwellRefineDelayMs == 1800 &&
                    loaded.IgnoreMicroChangesWhenSettled &&
                    stage1Cfg != null && !stage1Cfg.BergamotHighQuality &&
                    stage2Cfg != null && stage2Cfg.BergamotHighQuality;
                bool settingsOk = loaded.StartModifiers == ModifierCombo.CtrlShift && loaded.StartKey == Keys.T &&
                    loaded.StopKey == Keys.None && loaded.CaptureModifiers == ModifierCombo.CtrlShift && loaded.CaptureKey == Keys.R &&
                    twoStageOk &&
                    loaded.PeekKey == Keys.Z && loaded.Interval == 300 &&
                    loaded.OverlayOpacity == 55 &&
                    loaded.UseUiAutomation && loaded.StartMinimized &&
                    loaded.IsProcessExcluded("KakaoTalk") && loaded.IsProcessExcluded("CustomGame") &&
                    separateEnginesOk;
                check("Settings v5 Persistence, Separate General/Code Engines & Exclusions", settingsOk,
                    string.Format("Start={0}+{1}, Capture={2}+{3}, Opacity={4}%, Gen={5}, Code={6}",
                        loaded.StartModifiers, loaded.StartKey, loaded.CaptureModifiers, loaded.CaptureKey,
                        loaded.OverlayOpacity, loaded.ToBackendConfig().Mode, loaded.ToCodeExplainBackendConfig().Mode));

                // 6c. Region selector normalization (reverse drag + clamping)
                Rectangle rev = RegionSelectorForm.NormalizeSelection(new Point(420, 310), new Point(120, 90), new Size(1920, 1080));
                Rectangle clamped = RegionSelectorForm.NormalizeSelection(new Point(-50, 20), new Point(2500, 1200), new Size(1920, 1080));
                check("Region Selection Normalization",
                    rev == new Rectangle(120, 90, 300, 220) && clamped == new Rectangle(0, 20, 1920, 1060),
                    string.Format("rev={0}, clamped={1}", rev, clamped));

                // 6d. Hotkeys CaptureId dispatch + debounce + ScrollMessage dispatch + KeyboardHook modifier matching
                bool modMatchOk = KeyboardHook.MatchModifierState(ModifierCombo.CtrlWin, true, false, false, true) &&
                    !KeyboardHook.MatchModifierState(ModifierCombo.CtrlWin, true, true, false, true) &&
                    KeyboardHook.MatchModifierState(ModifierCombo.CtrlShift, true, true, false, false);
                int captureHits = 0;
                int scrollHits = 0;
                int lastScrollKind = 0;
                using (var hk = new Hotkeys())
                {
                    hk.CapturePressed += delegate { captureHits++; };
                    hk.ScrollDetected += delegate(int kind) { scrollHits++; lastScrollKind = kind; };
                    Native.PostMessage(hk.Handle, Hotkeys.HotkeyMessage, new IntPtr(Hotkeys.CaptureId), IntPtr.Zero);
                    Native.PostMessage(hk.Handle, Hotkeys.HotkeyMessage, new IntPtr(Hotkeys.CaptureId), IntPtr.Zero); // should be debounced
                    Native.PostMessage(hk.Handle, Hotkeys.ScrollMessage, new IntPtr(0x020A), IntPtr.Zero);
                    Application.DoEvents();
                    Thread.Sleep(50);
                    Application.DoEvents();
                }
                check("Hotkeys Capture, Scroll Dispatch, Debounce & Modifier Match",
                    modMatchOk && captureHits == 1 && scrollHits == 1 && Hotkeys.IsDirectScrollKind(lastScrollKind),
                    string.Format("modMatch={0}, captureHits={1}, scrollHits={2}, directScroll={3}",
                        modMatchOk, captureHits, scrollHits, Hotkeys.IsDirectScrollKind(lastScrollKind)));

                // 6b. Live OverlayWindow Win32 transparency (LWA_COLORKEY | LWA_ALPHA) + WDA_EXCLUDEFROMCAPTURE verification
                using (var ov = new OverlayWindow())
                {
                    ov.SetOpacityPercent(50);
                    ov.Show();
                    Application.DoEvents();
                    uint crKey, lwaFlags, affinity;
                    byte alpha;
                    bool gotLwa = Native.GetLayeredWindowAttributes(ov.Handle, out crKey, out alpha, out lwaFlags);
                    bool gotAff = Native.GetWindowDisplayAffinity(ov.Handle, out affinity);
                    // LWA_COLORKEY = 1, LWA_ALPHA = 2 -> both = 3; alpha for 50% ~ 127..128
                    bool opacityOk = gotLwa && (lwaFlags & 3u) == 3u && alpha >= 120 && alpha <= 135;
                    bool affOk = !ov.ExcludedFromCapture || (gotAff && affinity == Native.WDA_EXCLUDEFROMCAPTURE);
                    ov.Close();
                    check("Overlay Transparency (LWA_COLORKEY+ALPHA) & Capture Exclusion", opacityOk && affOk,
                        string.Format("flags=0x{0:X}, alpha={1}/255, affinity=0x{2:X}", lwaFlags, alpha, affinity));
                }

                // v5.3.41 화면이 바뀌면 옛 번역을 서서히 지우기: 사라지기·도중에 새 번역이 오면 멈춤·페이드 끔이면 바로 지움,
                //  화면 통째 바뀜 알아보기(다른 글 화면 ↔ 한 줄 강조), 바뀐 띠 판정
                {
                    Func<int, List<TextPatch>> fadePatches = delegate(int y0)
                    {
                        var list = new List<TextPatch>();
                        for (int i = 0; i < 3; i++)
                        {
                            var r = new Rectangle(40, y0 + i * 40, 220, 24);
                            list.Add(new TextPatch(r, "시험 문장 " + i, Color.White, 1, false,
                                new TextStyle(Color.White, Color.Black, 14.0f, false, false, false, new Rectangle(r.X, r.Y + 4, 180, 16), r)));
                        }
                        return list;
                    };
                    Action<int> pump = delegate(int ms)
                    {
                        var swPump = Stopwatch.StartNew();
                        while (swPump.ElapsedMilliseconds < ms) { Application.DoEvents(); Thread.Sleep(10); }
                    };
                    var fadeBounds = new Rectangle(60, 60, 360, 220);
                    bool fadeOutOk, cancelOk, offOk;
                    string fadeNote;
                    using (var ov = new OverlayWindow())
                    {
                        ov.SetSmoothFadeEnabled(true);
                        ov.Present(fadeBounds, fadePatches(20), 32, 90);
                        pump(320);
                        double shownOp = ov.Opacity;
                        ov.FadeOutAndClear(160);
                        bool duringOk = ov.IsFadingOut && ov.Visible && !ov.HasContent;
                        pump(90);
                        double midOp = ov.Opacity;
                        pump(260);
                        fadeOutOk = duringOk && midOp < shownOp - 0.05 && midOp > 0.0 && !ov.Visible && !ov.IsFadingOut && !ov.HasContent;

                        ov.Present(fadeBounds, fadePatches(20), 32, 90);
                        pump(320);
                        ov.FadeOutAndClear(400);
                        pump(80);
                        ov.Present(fadeBounds, fadePatches(60), 32, 90); // 사라지는 중에 새 번역
                        bool stopped = !ov.IsFadingOut && ov.Visible && ov.HasContent;
                        pump(450);
                        cancelOk = stopped && ov.Visible && ov.HasContent && Math.Abs(ov.Opacity - 0.90) < 0.03;

                        ov.SetSmoothFadeEnabled(false);
                        ov.FadeOutAndClear(160);
                        offOk = !ov.Visible && !ov.HasContent && !ov.IsFadingOut;
                        fadeNote = string.Format("shown={0:0.00}, mid={1:0.00}", shownOp, midOp);
                        ov.Close();
                    }

                    // 화면 통째 바뀜 알아보기: 흰 바탕 글 화면 A ↔ 다른 글 화면 B 는 바뀜, A ↔ 한 줄만 강조된 A 는 아님
                    Func<int, int, Bitmap> page = delegate(int seed, int highlightRow)
                    {
                        var bmp = new Bitmap(1280, 800, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
                        using (Graphics g = Graphics.FromImage(bmp))
                        using (var f = new Font("Segoe UI", 13f, GraphicsUnit.Pixel))
                        {
                            g.Clear(Color.White);
                            for (int row = 0; row < 30; row++)
                            {
                                if (row == highlightRow) using (var hb = new SolidBrush(Color.FromArgb(225, 235, 250))) g.FillRectangle(hb, 0, 20 + row * 25, 1280, 25);
                                string text = "";
                                for (int w = 0; w < 14; w++) text += (char)('a' + (seed * 7 + row * 3 + w * 5) % 26) + "word" + ((seed + row + w) % 9) + " ";
                                g.DrawString(text, f, Brushes.Black, 30, 24 + row * 25);
                            }
                        }
                        return bmp;
                    };
                    int pctSwitch, pctHover, pctSame;
                    using (Bitmap pa = page(1, -1))
                    using (Bitmap pb = page(2, -1))
                    using (Bitmap ph = page(1, 8))
                    using (Bitmap ps = page(1, -1))
                    {
                        pctSwitch = LocalTranslator.PageChangedPercentForTest(pa, pb);
                        pctHover = LocalTranslator.PageChangedPercentForTest(pa, ph);
                        pctSame = LocalTranslator.PageChangedPercentForTest(pa, ps);
                    }
                    bool probeOk = pctSwitch >= LocalTranslator.PageSwitchPercent && pctHover < LocalTranslator.PageSwitchPercent && pctSame == 0;

                    List<TextPatch> kept;
                    var shownList = fadePatches(100);
                    shownList.Add(new TextPatch(new Rectangle(40, 700, 220, 24), "머리글", Color.White, 1, false,
                        new TextStyle(Color.White, Color.Black, 14.0f, false, false, false, new Rectangle(40, 704, 180, 16), new Rectangle(40, 700, 220, 24))));
                    bool bigOk = LocalTranslator.IsPageSwitchChange(new List<Rectangle> { new Rectangle(0, 80, 1280, 520) }, new Size(1280, 800), shownList, out kept) &&
                        kept != null && kept.Count == 1;
                    List<TextPatch> kept2;
                    bool smallOk = !LocalTranslator.IsPageSwitchChange(new List<Rectangle> { new Rectangle(0, 100, 1280, 30) }, new Size(1280, 800), shownList, out kept2);
                    check("Stale Overlay Fade-Out on Screen Change (fade, cancel on new frame, fade off, page-switch probe)",
                        fadeOutOk && cancelOk && offOk && probeOk && bigOk && smallOk,
                        string.Format("fadeOut={0} ({1}), cancel={2}, off={3}, probe switch={4}% hover={5}% same={6}%, bigChange={7}, smallChange={8}",
                            fadeOutOk, fadeNote, cancelOk, offOk, pctSwitch, pctHover, pctSame, bigOk, smallOk));
                }

                // 6e. Region drag move/resize clamping + live click-through toggle & restore
                var limits = new Rectangle(0, 0, 1920, 1080);
                Rectangle moved = OverlayWindow.ApplyRegionDrag(new Rectangle(100, 100, 300, 120), RegionDragAction.Move, 1800, -200, limits);
                Rectangle resizedMin = OverlayWindow.ApplyRegionDrag(new Rectangle(100, 100, 300, 120), RegionDragAction.ResizeSE, -290, -110, limits);
                Rectangle resizedGrow = OverlayWindow.ApplyRegionDrag(new Rectangle(100, 100, 300, 120), RegionDragAction.ResizeSE, 80, 40, limits);
                bool dragMathOk = moved == new Rectangle(1620, 0, 300, 120) &&
                    resizedMin == new Rectangle(100, 100, 48, 28) &&
                    resizedGrow == new Rectangle(100, 100, 380, 160);
                check("Region Drag Move & Resize Clamping", dragMathOk,
                    string.Format("moved={0}, min={1}, grow={2}", moved, resizedMin, resizedGrow));

                using (var ovEdit = new OverlayWindow())
                {
                    ovEdit.ShowRegionFrame(new Rectangle(80, 80, 260, 100), 85);
                    Application.DoEvents();
                    bool initiallyClickThrough = Native.IsClickThrough(ovEdit.Handle) && ovEdit.ShowingRegionBorder;

                    ovEdit.SetPeekState(true, true);
                    Application.DoEvents();
                    bool editInteractive = ovEdit.IsRegionEditing && !Native.IsClickThrough(ovEdit.Handle) &&
                        ovEdit.TransparencyKey == Color.Empty;

                    ovEdit.SetPeekState(false, false);
                    Application.DoEvents();
                    uint affAfter;
                    bool gotAffAfter = Native.GetWindowDisplayAffinity(ovEdit.Handle, out affAfter);
                    bool restored = !ovEdit.IsRegionEditing && Native.IsClickThrough(ovEdit.Handle) &&
                        ovEdit.TransparencyKey == OverlayWindow.KeyColor &&
                        (!ovEdit.ExcludedFromCapture || (gotAffAfter && affAfter == Native.WDA_EXCLUDEFROMCAPTURE));
                    ovEdit.Close();

                    check("Region Edit Mode Click-Through Toggle & Restore",
                        initiallyClickThrough && editInteractive && restored,
                        string.Format("initCT={0}, editActive={1}, restored={2}", initiallyClickThrough, editInteractive, restored));
                }

                // 7. 64-bit Diff speed, caret filtering, and 1080p two-line incremental OCR benchmark
                using (var frameA = RenderSynthetic1080p("Settings", "Ready to save.", false))
                using (var frameSame = (Bitmap)frameA.Clone())
                using (var frameCaret = RenderSynthetic1080p("Settings", "Ready to save.", true))
                using (var frameTwoLines = RenderSynthetic1080p("Preferences", "Changes saved.", false))
                {
                    var swDiff = Stopwatch.StartNew();
                    var sameBands = Capture.ChangedBands(frameA, frameSame);
                    swDiff.Stop();
                    var caretBands = Capture.ChangedBands(frameA, frameCaret);
                    var changedBands = Capture.ChangedBands(frameA, frameTwoLines);
                    check("64-bit Diff & Caret Blink Filter (1080p)",
                        sameBands.Count == 0 && caretBands.Count == 0 && changedBands.Count == 2,
                        string.Format("same={0} ({1}ms), caret={2}, twoLines={3}",
                            sameBands.Count, swDiff.ElapsedMilliseconds, caretBands.Count, changedBands.Count));

                    // Benchmark incremental 2-line update through LocalTranslator (dictionary-ready latency)
                    using (var translator = new LocalTranslator(appDirectory, tempDataDir))
                    {
                        var opts = new TranslationOptions
                        {
                            UseOfflineEngine = false,
                            UseUiAutomation = false,
                            SkipCodeAndKorean = true,
                            TargetWindow = IntPtr.Zero,
                            WindowBounds = new Rectangle(0, 0, 1920, 1080)
                        };
                        var initial = translator.Translate((Bitmap)frameA.Clone(), opts, 1, null, CancellationToken.None);
                        var swInc = Stopwatch.StartNew();
                        var updated = translator.Translate((Bitmap)frameTwoLines.Clone(), opts, 1, null, CancellationToken.None);
                        swInc.Stop();

                        bool hasPref = updated != null && updated.Patches.Any(p => p.Text == "환경설정");
                        bool hasSaved = updated != null && updated.Patches.Any(p => p.Text == "저장 완료");
                        check("1080p 2-Line Incremental OCR + Dict", hasPref && hasSaved,
                            string.Format("elapsed={0}ms, patches={1}, initial={2}",
                                swInc.ElapsedMilliseconds, updated != null ? updated.Patches.Count : 0,
                                initial != null ? initial.Patches.Count : 0));

                        // 7b. Instant Vertical Scroll Shift Detection + Fixed Sidebar Preservation + Immediate Preview Reposition
                        using (var scrollA = RenderScrollScene(0))
                        using (var scrollB = RenderScrollScene(120))
                        {
                            var scrollChanges = Capture.ChangedBands(scrollA, scrollB);
                            var swDetect = Stopwatch.StartNew();
                            ScrollShift shift = Capture.DetectVerticalScroll(scrollA, scrollB, scrollChanges);
                            swDetect.Stop();

                            var scrollOpts = new TranslationOptions
                            {
                                UseOfflineEngine = false,
                                UseUiAutomation = false,
                                SkipCodeAndKorean = true,
                                TargetWindow = IntPtr.Zero,
                                WindowBounds = new Rectangle(0, 0, 1280, 720)
                            };
                            var baseScrollFrame = translator.Translate((Bitmap)scrollA.Clone(), scrollOpts, 10, null, CancellationToken.None);
                            int baseLangY = baseScrollFrame != null && baseScrollFrame.Patches.Any(p => p.Text == "표시 언어")
                                ? baseScrollFrame.Patches.First(p => p.Text == "표시 언어").Area.Top : -1;
                            int baseSideY = baseScrollFrame != null && baseScrollFrame.Patches.Any(p => p.Text == "설정")
                                ? baseScrollFrame.Patches.First(p => p.Text == "설정").Area.Top : -1;

                            TranslationFrame scrollPreview = null;
                            long previewMs = -1;
                            var swScroll = Stopwatch.StartNew();
                            var afterScrollFrame = translator.Translate((Bitmap)scrollB.Clone(), scrollOpts, 10, delegate(TranslationFrame pf)
                            {
                                if (scrollPreview == null)
                                {
                                    scrollPreview = pf;
                                    previewMs = swScroll.ElapsedMilliseconds;
                                }
                            }, CancellationToken.None);
                            swScroll.Stop();

                            bool previewClearedScrolled = scrollPreview != null && !scrollPreview.Patches.Any(p => p.Text == "표시 언어");
                            int previewSideY = scrollPreview != null && scrollPreview.Patches.Any(p => p.Text == "설정")
                                ? scrollPreview.Patches.First(p => p.Text == "설정").Area.Top : -1;
                            int freshLangY = afterScrollFrame != null && afterScrollFrame.Patches.Any(p => p.Text == "표시 언어")
                                ? afterScrollFrame.Patches.First(p => p.Text == "표시 언어").Area.Top : -1;
                            bool hasNewlyExposed = afterScrollFrame != null && afterScrollFrame.Patches.Any(p => p.Text == "저장 완료");

                            bool shiftOk = shift != null && shift.DeltaY == -120 && shift.Viewport.Left >= 240;
                            bool clearAndFreshOk = previewClearedScrolled && baseLangY > 0 && freshLangY > 0 &&
                                Math.Abs((freshLangY - baseLangY) - (-120)) <= 6 &&
                                baseSideY > 0 && Math.Abs(previewSideY - baseSideY) <= 2;
                            check("Instant Scroll Clear & Fresh Re-Recognition",
                                shiftOk && clearAndFreshOk && hasNewlyExposed,
                                string.Format("detect={0}ms(dy={1},vpX={2}), clearedIn={3}ms(cleared={4}, sideY:{5}->{6}), freshLangY:{7}->{8}, newBottom={9}, total={10}ms",
                                    swDetect.ElapsedMilliseconds, shift != null ? shift.DeltaY : 0, shift != null ? shift.Viewport.Left : -1,
                                    previewMs, previewClearedScrolled, baseSideY, previewSideY, baseLangY, freshLangY, hasNewlyExposed, swScroll.ElapsedMilliseconds));
                        }

                        // 8. Dark-mode + blue CTA button + underlined link OCR test (GitLens-like UI)
                        using (var darkUi = RenderDarkGitLensScene())
                        {
                            var darkOpts = new TranslationOptions
                            {
                                UseOfflineEngine = false,
                                UseUiAutomation = false,
                                SkipCodeAndKorean = true,
                                TargetWindow = IntPtr.Zero,
                                WindowBounds = new Rectangle(0, 0, darkUi.Width, darkUi.Height)
                            };
                            var darkFrame = translator.Translate((Bitmap)darkUi.Clone(), darkOpts, 2, null, CancellationToken.None);
                            var texts = darkFrame != null ? darkFrame.Patches.Select(p => p.Text).ToList() : new List<string>();
                            bool hasTry = texts.Any(t => t.Contains("GitLens Pro 체험"));
                            bool hasSign = texts.Any(t => t.Contains("또는 로그인"));
                            bool hasDesc = texts.Any(t => t.Contains("비공개 호스팅 저장소"));
                            check("Dark Mode + Blue Button + Underlined Link OCR",
                                hasTry && hasSign && hasDesc,
                                "found=[" + string.Join(" | ", texts.ToArray()) + "]");
                        }

                        // 8b. Region Capture mode (cropped small area -> immediate 2x OCR + translation)
                        using (var cropUi = RenderDarkGitLensScene())
                        {
                            var cropRect = new Rectangle(24, 110, 300, 56);
                            using (var cropped = cropUi.Clone(cropRect, PixelFormat.Format32bppRgb))
                            {
                                var regOpts = new TranslationOptions
                                {
                                    UseOfflineEngine = false,
                                    UseUiAutomation = false,
                                    SkipCodeAndKorean = true,
                                    IsRegionCapture = true,
                                    TargetWindow = IntPtr.Zero,
                                    WindowBounds = new Rectangle(100, 200, cropped.Width, cropped.Height)
                                };
                                var swReg = Stopwatch.StartNew();
                                var regFrame = translator.Translate((Bitmap)cropped.Clone(), regOpts, 3, null, CancellationToken.None);
                                swReg.Stop();
                                var regTexts = regFrame != null ? regFrame.Patches.Select(p => p.Text).ToList() : new List<string>();
                                bool regOk = regTexts.Any(t => t.Contains("GitLens Pro 체험")) && regTexts.Any(t => t.Contains("또는 로그인"));
                                check("Region Capture Immediate 2x OCR + Translation", regOk,
                                    string.Format("elapsed={0}ms, found=[{1}]", swReg.ElapsedMilliseconds, string.Join(" | ", regTexts.ToArray())));
                            }
                        }

                        // 8b2. 2-Stage Display Modes: SinglePassFast (zero intermediate preview) + OverviewCardThenRefine + Stage 2 Refine
                        using (var stageScene = RenderDarkGitLensScene())
                        {
                            int singlePassPreviews = 0;
                            var spOpts = new TranslationOptions
                            {
                                UseOfflineEngine = false,
                                UseUiAutomation = false,
                                SkipCodeAndKorean = true,
                                DisplayMode = TranslationDisplayMode.SinglePassFast,
                                TargetWindow = IntPtr.Zero,
                                WindowBounds = new Rectangle(0, 0, stageScene.Width, stageScene.Height)
                            };
                            var spFrame = translator.Translate((Bitmap)stageScene.Clone(), spOpts, 20, delegate { singlePassPreviews++; }, CancellationToken.None);

                            var ovOpts = new TranslationOptions
                            {
                                UseOfflineEngine = false,
                                UseUiAutomation = false,
                                SkipCodeAndKorean = true,
                                DisplayMode = TranslationDisplayMode.OverviewCardThenRefine,
                                TargetWindow = IntPtr.Zero,
                                WindowBounds = new Rectangle(0, 0, stageScene.Width, stageScene.Height)
                            };
                            var ovFrame = translator.Translate((Bitmap)stageScene.Clone(), ovOpts, 21, null, CancellationToken.None);

                            var refOpts = new TranslationOptions
                            {
                                UseOfflineEngine = false,
                                UseUiAutomation = false,
                                SkipCodeAndKorean = true,
                                DisplayMode = TranslationDisplayMode.SinglePassFast,
                                IsStage2Refine = true,
                                TargetWindow = IntPtr.Zero,
                                WindowBounds = new Rectangle(0, 0, stageScene.Width, stageScene.Height)
                            };
                            var refFrame = translator.Translate((Bitmap)stageScene.Clone(), refOpts, 21, null, CancellationToken.None);

                            bool cardOverlayOk = false;
                            using (var card = new PageOverviewOverlayWindow())
                            {
                                card.Present(new Rectangle(100, 100, 640, 260), "테스트 개략 요약",
                                    ovFrame != null ? ovFrame.OverviewSummary : "", "잠시 후 정밀 번역", 90);
                                Application.DoEvents();
                                uint cardAff;
                                bool gotCardAff = Native.GetWindowDisplayAffinity(card.Handle, out cardAff);
                                cardOverlayOk = card.Visible && Native.IsClickThrough(card.Handle) &&
                                    (!card.ExcludedFromCapture || (gotCardAff && cardAff == Native.WDA_EXCLUDEFROMCAPTURE));
                                card.ClearAndHide();
                            }

                            bool stagesOk = spFrame != null && !spFrame.MorePending && singlePassPreviews == 0 && spFrame.Patches.Count >= 2 &&
                                ovFrame != null && !string.IsNullOrWhiteSpace(ovFrame.OverviewSummary) && ovFrame.Patches.Count == 0 &&
                                refFrame != null && refFrame.IsRefined && refFrame.Patches.Count >= 2 && cardOverlayOk;
                            check("2-Stage Zero-Flicker SinglePass, Overview Card & Dwell Refine", stagesOk,
                                string.Format("spPrev={0}, spPatches={1}, ovLen={2}, refPatches={3}, cardCT={4}",
                                    singlePassPreviews,
                                    spFrame != null ? spFrame.Patches.Count : 0,
                                    ovFrame != null && ovFrame.OverviewSummary != null ? ovFrame.OverviewSummary.Length : 0,
                                    refFrame != null ? refFrame.Patches.Count : 0,
                                    cardOverlayOk));
                        }

                        // 8c. Code Explain Overlay: dark-mode code OCR, PNG Vision, offline summary, 4-side auto placement & click-through overlay
                        using (var codeBmp = RenderDarkCodeSnippet())
                        {
                            byte[] png = CodeExplainer.EncodePngForVision(codeBmp);
                            bool pngOk = png != null && png.Length > 100 && png[0] == 0x89 && png[1] == 0x50 && png[2] == 0x4E && png[3] == 0x47;
                            ulong sig1 = Capture.ComputeQuickSignature(codeBmp);
                            ulong sig2 = Capture.ComputeQuickSignature(codeBmp);
                            bool sigOk = sig1 != 0UL && sig1 == sig2;

                            CodeExplainResult expRes = CodeExplainer.Explain(codeBmp, null,
                                new BackendConfig { Mode = TranslationBackendMode.OfflineBergamot },
                                img => translator.ReadCodeFromImage(img), translator.Phrases, CancellationToken.None);

                            bool langOk = CodeExplainer.DetectLanguage("def fetch_user(id):\n  return id") == "Python" &&
                                CodeExplainer.DetectLanguage("const run = async () => await fetch(url);") == "JavaScript" &&
                                CodeExplainer.DetectLanguage("public static void Main(string[] args) { }") == "C#" &&
                                CodeExplainer.DetectLanguage("SELECT id FROM users WHERE active = 1") == "SQL";
                            string idHint = CodeExplainer.DescribeIdentifierKorean("calculateTotalPrice", translator.Phrases);
                            bool explainOk = expRes != null && !string.IsNullOrWhiteSpace(expRes.SourceCode) &&
                                expRes.SourceCode.IndexOf("fetchUserData", StringComparison.OrdinalIgnoreCase) >= 0 &&
                                expRes.Summary.Contains("[한 줄 요약]") &&
                                expRes.Summary.Contains("[핵심 구성 및 동작]") &&
                                TextFilters.HasKoreanChars(expRes.Summary);

                            // Verify 4-side automatic placement (Right, Left, Bottom, Top, Inside fallback, and explicit preference)
                            var work = new Rectangle(0, 0, 1920, 1040);
                            Func<int, int> dummyHeight = w => 220;
                            OverlayPlacement pRight = CodeExplainOverlayWindow.ComputePlacement(new Rectangle(40, 120, 620, 520), work, ExplainDockPreference.Auto, dummyHeight);
                            OverlayPlacement pLeft = CodeExplainOverlayWindow.ComputePlacement(new Rectangle(1260, 120, 620, 520), work, ExplainDockPreference.Auto, dummyHeight);
                            OverlayPlacement pBottom = CodeExplainOverlayWindow.ComputePlacement(new Rectangle(60, 60, 1800, 280), work, ExplainDockPreference.Auto, dummyHeight);
                            OverlayPlacement pTop = CodeExplainOverlayWindow.ComputePlacement(new Rectangle(60, 680, 1800, 320), work, ExplainDockPreference.Auto, dummyHeight);
                            OverlayPlacement pInside = CodeExplainOverlayWindow.ComputePlacement(new Rectangle(0, 0, 1920, 1040), work, ExplainDockPreference.Auto, dummyHeight);
                            OverlayPlacement pForcedLeft = CodeExplainOverlayWindow.ComputePlacement(new Rectangle(500, 120, 500, 420), work, ExplainDockPreference.Left, dummyHeight);

                            bool placeOk = pRight.Side == ExplainDockSide.Right && pRight.Bounds.Left > 660 &&
                                pLeft.Side == ExplainDockSide.Left && pLeft.Bounds.Right < 1260 &&
                                pBottom.Side == ExplainDockSide.Bottom && pBottom.Bounds.Top > 340 &&
                                pTop.Side == ExplainDockSide.Top && pTop.Bounds.Bottom < 680 &&
                                pInside.Side == ExplainDockSide.Inside && work.Contains(pInside.Bounds) &&
                                pForcedLeft.Side == ExplainDockSide.Left && pForcedLeft.Bounds.Right < 500;

                            bool overlayOk = false;
                            using (var ovExp = new CodeExplainOverlayWindow())
                            using (var bar = new RegionToolbarWindow(delegate { }, delegate { }))
                            {
                                ovExp.Present(new Rectangle(100, 120, 400, 260), "JavaScript · 테스트", expRes.Summary, ExplainDockPreference.Auto, 85);
                                bar.UpdateForRegion(new Rectangle(100, 120, 400, 260), true, ExplainDockPreference.Auto, ovExp.ActiveSide);
                                Application.DoEvents();
                                uint aff;
                                bool gotAff = Native.GetWindowDisplayAffinity(ovExp.Handle, out aff);
                                overlayOk = Native.IsClickThrough(ovExp.Handle) &&
                                    (!ovExp.ExcludedFromCapture || (gotAff && aff == Native.WDA_EXCLUDEFROMCAPTURE)) &&
                                    bar.Visible && ovExp.Visible;
                                ovExp.ClearAndHide();
                                bar.ClearAndHide();
                            }

                            check("Code Explain Overlay (4-Side Auto Placement, Click-Through, Vision PNG & Dark OCR)",
                                pngOk && sigOk && langOk && explainOk && idHint.Contains("계산") && placeOk && overlayOk,
                                string.Format("sides=({0},{1},{2},{3},{4},pref={5}), overlayCT={6}, png={7}B, ocrLen={8}",
                                    pRight.Side, pLeft.Side, pBottom.Side, pTop.Side, pInside.Side, pForcedLeft.Side,
                                    overlayOk, png != null ? png.Length : 0, expRes != null ? expRes.SourceCode.Length : 0));
                        }

                        // 9. Bergamot offline engine (ready + seq protocol) + Job Object + persistent LRU cache
                        check("Windows Job Object Active", translator.JobObjectActive, "JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE");
                        if (translator.OfflineAvailable)
                        {
                            using (var eng = new OfflineEngine(Path.Combine(appDirectory, "engine"), tempDataDir))
                            {
                                var swWarm = Stopwatch.StartNew();
                                eng.Prepare(false);
                                bool unavail = eng.Translate(new[] { "Restart the application to finish updating." }, true, CancellationToken.None);
                                swWarm.Stop();
                                string ko;
                                bool gotKo = eng.TryGetCached("Restart the application to finish updating.", out ko) &&
                                    TextFilters.HasKoreanChars(ko);
                                check("Bergamot Offline Worker (ready+seq+glossary)", !unavail && gotKo,
                                    string.Format("elapsed={0}ms, result='{1}'", swWarm.ElapsedMilliseconds, ko));

                                // Verify beam=2 high-quality mode restarts cleanly and translates with separate cache namespace.
                                var hqCfg = new BackendConfig { Mode = TranslationBackendMode.OfflineBergamot, BergamotHighQuality = true };
                                string prov;
                                bool unavailHq = eng.Translate(new[] { "Unlock this feature for private repositories." }, hqCfg, true, true, CancellationToken.None, out prov);
                                string koHq;
                                bool gotHq = eng.TryGetCached("Unlock this feature for private repositories.", hqCfg.CacheNamespace, out koHq) &&
                                    TextFilters.HasKoreanChars(koHq);
                                check("Bergamot High-Quality Mode (beam=2)", !unavailHq && gotHq,
                                    string.Format("provider={0}, result='{1}'", prov, koHq));
                            }

                            // Verify persistent disk cache loads cleanly in a brand-new OfflineEngine instance.
                            using (var eng2 = new OfflineEngine(Path.Combine(appDirectory, "engine"), tempDataDir))
                            {
                                string ko2;
                                bool persisted = eng2.TryGetCached("Restart the application to finish updating.", out ko2) &&
                                    TextFilters.HasKoreanChars(ko2);
                                check("Persistent Disk LRU Cache Reload", persisted, "cached='" + ko2 + "', count=" + eng2.CacheCount);
                            }

                            // v5.3.38 번역기 여러 개로 나눠 번역하기:
                            //  ① 결과가 번역기 하나(모델 하나)로 차례대로 번역한 것과 글자 하나까지 같은지 (기본 beam 1 · 고품질 beam 2)
                            //  ② 묶음을 실제로 나눠 맡겼는지 ③ 보조 번역기 하나가 죽어도 결과가 같은지
                            //  ④ 코어 나누기 계산·자동 개수·설정 저장
                            {
                                string[] mwSubjects =
                                {
                                    "The harbor master", "A young engineer", "The night shift crew", "Our survey team",
                                    "The crane operator", "A visiting inspector", "The project manager", "The ship captain",
                                    "A local contractor", "The safety officer"
                                };
                                string[] mwActions =
                                {
                                    "checked the mooring lines before the storm arrived.",
                                    "wrote a short report about the damaged fender.",
                                    "measured the water depth near the old pier twice.",
                                    "asked for more time to finish the concrete work.",
                                    "moved the heavy equipment to the northern yard.",
                                    "explained the new schedule to every worker on site."
                                };
                                var mwTexts = new List<string>();
                                for (int a = 0; a < mwActions.Length; a++)
                                    for (int b = 0; b < mwSubjects.Length; b++)
                                        mwTexts.Add(mwSubjects[b] + " " + mwActions[a]);

                                var mwBasic = new BackendConfig { Mode = TranslationBackendMode.OfflineBergamot };
                                var mwHq = new BackendConfig { Mode = TranslationBackendMode.OfflineBergamot, BergamotHighQuality = true };
                                string mwProv, mwNs;
                                var refBasic = new List<string>();
                                var refHq = new List<string>();
                                string mwEngineDir = Path.Combine(appDirectory, "engine");

                                // 기준: 예전 방식(번역기 하나). 모델이 섞이지 않게 기본용·고품질용 엔진을 따로 만든다.
                                string mwDir1 = Path.Combine(tempDataDir, "mw-ref1"); Directory.CreateDirectory(mwDir1);
                                using (var ref1 = new OfflineEngine(mwEngineDir, mwDir1))
                                {
                                    ref1.SetWorkerCount(1);
                                    ref1.Translate(mwTexts, mwBasic, null, false, true, CancellationToken.None, out mwProv, out mwNs, true, false);
                                    for (int i = 0; i < mwTexts.Count; i++) { string t; ref1.TryGetCached(mwTexts[i], "", out t); refBasic.Add(t ?? ""); }
                                }
                                string mwDir2 = Path.Combine(tempDataDir, "mw-ref2"); Directory.CreateDirectory(mwDir2);
                                using (var ref2 = new OfflineEngine(mwEngineDir, mwDir2))
                                {
                                    ref2.SetWorkerCount(1);
                                    ref2.Translate(mwTexts, mwHq, null, false, true, CancellationToken.None, out mwProv, out mwNs, true, true);
                                    for (int i = 0; i < mwTexts.Count; i++) { string t; ref2.TryGetCached(mwTexts[i], "bergamot2", out t); refHq.Add(t ?? ""); }
                                }

                                int sameBasic = 0, sameHq = 0, sameAfterKill = 0, parallelCalls = 0, helperChunks = 0, readyOwn = 0, readyOther = 0;
                                bool killed = false;
                                int mwWorkers;
                                var swMw = Stopwatch.StartNew();
                                string mwDir3 = Path.Combine(tempDataDir, "mw-multi"); Directory.CreateDirectory(mwDir3);
                                using (var multi = new OfflineEngine(mwEngineDir, mwDir3))
                                {
                                    multi.SetWorkerCount(2);
                                    mwWorkers = multi.EffectiveWorkerCount;   // 코어가 적은 PC 에서는 1 로 눌릴 수 있음
                                    multi.Translate(new[] { "Open the file menu." }, mwBasic, null, false, true, CancellationToken.None, out mwProv, out mwNs, true, false);
                                    multi.PrepareBeam(true);
                                    if (mwWorkers > 1)
                                    {
                                        var swReady = Stopwatch.StartNew();
                                        while (swReady.ElapsedMilliseconds < 15000 &&
                                            (multi.ReadyHelperCountFor(1) < mwWorkers - 1 || multi.ReadyHelperCountFor(2) < mwWorkers))
                                            Thread.Sleep(50);
                                        Thread.Sleep(300);
                                    }
                                    readyOwn = multi.ReadyHelperCountFor(1);
                                    readyOther = multi.ReadyHelperCountFor(2);

                                    multi.Translate(mwTexts, mwBasic, null, false, true, CancellationToken.None, out mwProv, out mwNs, true, false);
                                    for (int i = 0; i < mwTexts.Count; i++) { string t; multi.TryGetCached(mwTexts[i], "", out t); if ((t ?? "") == refBasic[i] && refBasic[i].Length > 0) sameBasic++; }
                                    multi.Translate(mwTexts, mwHq, null, false, true, CancellationToken.None, out mwProv, out mwNs, true, true);
                                    for (int i = 0; i < mwTexts.Count; i++) { string t; multi.TryGetCached(mwTexts[i], "bergamot2", out t); if ((t ?? "") == refHq[i] && refHq[i].Length > 0) sameHq++; }
                                    parallelCalls = multi.ParallelCallCount;
                                    helperChunks = multi.HelperChunkCount;

                                    // 보조 번역기 하나를 강제로 끝낸 뒤 다시 번역 → 주 번역기가 이어받아 같은 결과
                                    killed = multi.KillOneHelperForTest(1);
                                    multi.ClearCache();
                                    bool unavailAfterKill = multi.Translate(mwTexts, mwBasic, null, false, true, CancellationToken.None, out mwProv, out mwNs, true, false);
                                    for (int i = 0; i < mwTexts.Count; i++) { string t; multi.TryGetCached(mwTexts[i], "", out t); if (!unavailAfterKill && (t ?? "") == refBasic[i] && refBasic[i].Length > 0) sameAfterKill++; }
                                }
                                swMw.Stop();

                                var mwCores = new List<long> { 0x3L, 0xCL, 0x30L, 0xC0L };
                                long laneA = OfflineEngine.LaneAffinityMask(0, 2, mwCores);
                                long laneB = OfflineEngine.LaneAffinityMask(1, 2, mwCores);
                                bool affinityOk = laneA == 0x33L && laneB == 0xCCL && (laneA & laneB) == 0 &&
                                    OfflineEngine.LaneAffinityMask(0, 1, mwCores) == 0 && OfflineEngine.LaneAffinityMask(0, 5, mwCores) == 0;
                                bool autoOk = OfflineEngine.AutoWorkerCount(16, 28000) == 2 && OfflineEngine.AutoWorkerCount(2, 28000) == 1 &&
                                    OfflineEngine.AutoWorkerCount(8, 8000) == 1 && OfflineEngine.WorkerCap(4) == 2 && OfflineEngine.WorkerCap(64) == OfflineEngine.MaxWorkerCount;
                                string mwPath = Path.Combine(tempDataDir, "workers.txt");
                                new Settings { TranslateWorkers = 3 }.Save(mwPath);
                                bool mwSettingOk = Settings.Load(mwPath).TranslateWorkers == 3 && new Settings().TranslateWorkers == 0 &&
                                    new Settings { TranslateWorkers = 2 }.Clone().TranslateWorkers == 2;

                                bool sameOk = sameBasic == mwTexts.Count && sameHq == mwTexts.Count && sameAfterKill == mwTexts.Count;
                                bool sharedOk = mwWorkers <= 1 || (parallelCalls >= 2 && helperChunks >= 2 && readyOwn >= 1 && readyOther >= 2 && killed);
                                check("Multi-Worker Bergamot (same result as single worker, beam-dedicated helpers, helper-kill fallback, core split, setting)",
                                    sameOk && sharedOk && affinityOk && autoOk && mwSettingOk,
                                    string.Format("workers={0}, same basic={1}/{6} hq={2}/{6} afterKill={3}/{6}, parallelCalls={4}, helperChunks={5}, ready={7}+{8}, affinity={9}, auto={10}, setting={11}, {12}ms",
                                        mwWorkers, sameBasic, sameHq, sameAfterKill, parallelCalls, helperChunks, mwTexts.Count,
                                        readyOwn, readyOther, affinityOk, autoOk, mwSettingOk, swMw.ElapsedMilliseconds));
                            }
                        }
                        else
                        {
                            check("Bergamot Offline Worker", false, "engine files missing");
                        }

                        // 9b. PaddleX In-Memory Local OCR Worker (Python stdin/stdout base64 PNG pipe + Job Object)
                        string engineDir = Path.Combine(appDirectory, "engine");
                        string pyExe = PaddleOcrWorker.FindPythonExecutable(engineDir, true);
                        string probeStatus;
                        bool paddleInstalled = PaddleOcrWorker.ProbeAvailability(engineDir, true, out probeStatus);
                        bool connOk;
                        string connMsg = PaddleOcrWorker.TestConnection(engineDir, out connOk);
                        bool connMsgValid = !string.IsNullOrWhiteSpace(connMsg) && (connOk == paddleInstalled);
                        using (var paddleMock = new PaddleOcrWorker(engineDir, true))
                        using (var sampleBmp = new Bitmap(220, 64, PixelFormat.Format32bppRgb))
                        {
                            List<DetectedLine> mockLines = null;
                            bool mockOk = string.IsNullOrEmpty(pyExe) ||
                                (paddleMock.TryRecognize(sampleBmp, new Rectangle(40, 50, 110, 32), 2.0, -1,
                                    CancellationToken.None, out mockLines, "Save changes") &&
                                 mockLines != null && mockLines.Count == 1 &&
                                 mockLines[0].Text == "Save changes" &&
                                 mockLines[0].Area.X >= 40 && mockLines[0].Area.Y >= 50 &&
                                 paddleMock.JobObjectActive);
                            check("PaddleX In-Memory Local OCR Worker (Base64 PNG Pipe, TestConnection & Job Object)",
                                File.Exists(paddleMock.WorkerScriptPath) && File.Exists(paddleMock.InstallerScriptPath) && mockOk && connMsgValid,
                                string.Format("py={0}, installed={1}, pipeOk={2}, testMsgOk={3}",
                                    !string.IsNullOrEmpty(pyExe), paddleInstalled, mockOk, connMsgValid));
                        }

                        // 9c. Argos Translate (CTranslate2 Direct Batch) Local Offline Worker Protocol
                        string argosStatus;
                        bool argosInstalled = OfflineEngine.ProbeArgosAvailability(engineDir, true, out argosStatus);
                        bool argosMockOk = OfflineEngine.TestArgosMockProtocol(engineDir);
                        check("Argos Translate (CTranslate2 Direct Batch) Offline Worker Protocol",
                            File.Exists(Path.Combine(engineDir, "argos_worker.py")) &&
                            File.Exists(Path.Combine(engineDir, "Install-Argos.ps1")) &&
                            argosMockOk,
                            string.Format("installed={0}, batchPipeOk={1}", argosInstalled, argosMockOk));
                    }
                }

                // 10. UI Automation live test against DemoWindow with real WinForms message pump
                UiAutomationReader.Warmup();
                bool uiaOk = false;
                string uiaDetail = "";
                List<DetectedLine> uiaLines = new List<DetectedLine>();
                Rectangle demoBounds = Rectangle.Empty;
                using (var demo = new DemoWindow())
                {
                    demo.StartPosition = FormStartPosition.Manual;
                    demo.Location = new Point(40, 40);
                    demo.Shown += delegate
                    {
                        demo.BeginInvoke(new Action(delegate
                        {
                            IntPtr handle = demo.Handle;
                            demoBounds = Native.VisibleBounds(handle);
                            System.Threading.Tasks.Task.Run(delegate
                            {
                                uiaLines = UiAutomationReader.Read(handle, demoBounds, CancellationToken.None);
                                try { demo.BeginInvoke(new Action(demo.Close)); }
                                catch { }
                            });
                        }));
                    };
                    Application.Run(demo);
                }
                var uiaTexts = uiaLines.Select(l => l.Text).ToList();
                uiaOk = uiaTexts.Any(t => t.Contains("Settings")) &&
                    uiaTexts.Any(t => t.Contains("Save changes")) &&
                    uiaTexts.Any(t => t.Contains("Try GitLens Pro"));
                uiaDetail = string.Format("count={0}, diag={1}, bounds={2}, items=[{3}]",
                    uiaLines.Count, UiAutomationReader.LastDiagnostic, demoBounds, string.Join(" | ", uiaTexts.Take(8).ToArray()));
                check("UI Automation Hybrid Reader (Live WinForms)", uiaOk, uiaDetail);

                // 11. Stage 2 Indexed JSON Object Parser (Partial Key Recovery) & AutoBest Multi-Provider Fallback Chain
                string indexedJson = "{\"0\":\"설정\",\"1\":\"저장\",\"3\":\"취소\"}";
                string[] parsedIndexed = TranslationBackends.ExtractIndexedTranslations(indexedJson, 4);
                string fallbackArrayJson = "[\"설정\",\"저장\"]";
                string[] parsedArrFallback = TranslationBackends.ExtractIndexedTranslations(fallbackArrayJson, 2);
                var chainCfg = new Settings
                {
                    BackendMode = TranslationBackendMode.ArgosLocal,
                    DwellRefineMode = DwellRefineEngineMode.AutoBest,
                    GeminiApiKey = "AQ.dummy-invalid-key",
                    OllamaEndpoint = "http://127.0.0.1:11434",
                    OllamaModel = "qwen2.5:7b"
                };
                List<BackendConfig> cands = chainCfg.GetDwellRefineCandidates(Path.Combine(appDirectory, "engine"));
                bool hasGeminiCand = cands.Any(c => c.Mode == TranslationBackendMode.GeminiApi);
                bool hasOfflineHqTail = cands.Count >= 2 && cands[cands.Count - 1].BergamotHighQuality;
                bool stage2InfraOk = parsedIndexed.Length == 4 && parsedIndexed[0] == "설정" &&
                    parsedIndexed[1] == "저장" && parsedIndexed[2] == "" && parsedIndexed[3] == "취소" &&
                    parsedArrFallback.Length == 2 && parsedArrFallback[1] == "저장" &&
                    hasGeminiCand && hasOfflineHqTail;
                // 11b. 자동 선택은 설정 창에 직접 넣은 키만 인정 (Claude 프로그램 설치·환경변수·Ollama 기본값만으로는 외부 전송 안 함)
                var noKeyCfg = new Settings { BackendMode = TranslationBackendMode.OfflineBergamot, DwellRefineMode = DwellRefineEngineMode.AutoBest };
                List<BackendConfig> noKeyCands = noKeyCfg.GetDwellRefineCandidates(Path.Combine(appDirectory, "engine"));
                bool noExternal = noKeyCands.All(c => c.Mode == TranslationBackendMode.OfflineBergamot || c.Mode == TranslationBackendMode.ArgosLocal);
                bool defaultOffline = new Settings().DwellRefineMode == DwellRefineEngineMode.OfflineHighQuality;
                string ideNoBranch = TranslationPipeline.PostprocessTranslation("중단 지점을 설정합니다", null, true, "Set a breakpoint");
                check("Stage 2 AutoBest stays local without explicit keys", noExternal && defaultOffline && ideNoBranch.Contains("지점"),
                    string.Format("candidates={0}, defaultOffline={1}, ide='{2}'",
                        string.Join("->", noKeyCands.Select(c => c.ProviderTag).ToArray()), defaultOffline, ideNoBranch));

                check("Stage 2 Indexed JSON Recovery & AutoBest Fallback Chain", stage2InfraOk,
                    string.Format("indexed=[{0}], candidates={1} ({2})",
                        string.Join(",", parsedIndexed), cands.Count,
                        string.Join("->", cands.Select(c => c.ProviderTag + (c.BergamotHighQuality ? "(HQ)" : "")).ToArray())));

                // 12. Same-Row Inline <span> Fragment Rejoin, Code-Token Skip & Repetition Hallucination Rejection
                var wordFragments = new List<DetectedLine>
                {
                    new DetectedLine("The", new Rectangle(40, 100, 30, 20), 98f, 1, true, false),
                    new DetectedLine("small", new Rectangle(75, 100, 40, 20), 98f, 1, true, false),
                    new DetectedLine("boat", new Rectangle(120, 100, 38, 20), 98f, 1, true, false),
                    new DetectedLine("is", new Rectangle(163, 100, 14, 20), 98f, 1, true, false),
                    new DetectedLine("a", new Rectangle(182, 100, 10, 20), 98f, 1, true, false),
                    new DetectedLine("toy", new Rectangle(197, 100, 30, 20), 98f, 1, true, false),
                    // Separate tab further right (gap=60px) must NOT merge!
                    new DetectedLine("Summary", new Rectangle(290, 100, 70, 20), 98f, 1, true, true),
                    // Syntax-highlighted code tokens on row 2
                    new DetectedLine("if", new Rectangle(40, 140, 16, 20), 98f, 1, true, false),
                    new DetectedLine("start", new Rectangle(61, 140, 38, 20), 98f, 1, true, false),
                    new DetectedLine("<=", new Rectangle(104, 140, 18, 20), 98f, 1, true, false),
                    new DetectedLine("e.ts", new Rectangle(127, 140, 30, 20), 98f, 1, true, false),
                    new DetectedLine("<", new Rectangle(162, 140, 10, 20), 98f, 1, true, false),
                    new DetectedLine("end:", new Rectangle(177, 140, 32, 20), 98f, 1, true, false)
                };
                List<DetectedLine> rejoined = TextFilters.MergeSameRowFragments(wordFragments);
                bool mergedSentOk = rejoined.Any(l => l.Text == "The small boat is a toy");
                bool tabKeptDistinct = rejoined.Any(l => l.Text == "Summary" && l.IsStandaloneControl);
                DetectedLine codeMerged = rejoined.FirstOrDefault(l => l.Text.StartsWith("if start"));
                bool codeSkippedOk = codeMerged != null && TextFilters.ShouldSkipPassage(codeMerged.Text, 98f, true);
                bool lowerStopSkipped = TextFilters.IsIsolatedLowerStopWord("from") && !TextFilters.IsIsolatedLowerStopWord("From");
                string repCleaned1 = TranslationPipeline.PostprocessTranslation("의 의 의 의 의 의 의 의 의 의 의", null, false);
                string repCleaned2 = TranslationPipeline.PostprocessTranslation("의의의의의의의의의의의", null, false);
                string normalOk = TranslationPipeline.PostprocessTranslation("작은 보트는 지난겨울에 만든 장난감입니다.", null, false);
                bool repGuardOk = repCleaned1 == "" && repCleaned2 == "" && normalOk.Length > 5;
                check("Inline Span Rejoin, Code-Token Skip & Hallucination Guard",
                    mergedSentOk && tabKeptDistinct && codeSkippedOk && lowerStopSkipped && repGuardOk,
                    string.Format("rejoined={0}, sent={1}, tab={2}, codeSkip={3}, repGuard={4}",
                        rejoined.Count, mergedSentOk, tabKeptDistinct, codeSkippedOk, repGuardOk));

                // 13. Full-Screen Micro-Change Cancellation Immunity (12x12px spinner must NOT abort in-flight scan)
                using (var base1080 = new Bitmap(1920, 1080, PixelFormat.Format32bppRgb))
                using (var micro1080 = new Bitmap(1920, 1080, PixelFormat.Format32bppRgb))
                using (var big1080 = new Bitmap(1920, 1080, PixelFormat.Format32bppRgb))
                {
                    using (Graphics g1 = Graphics.FromImage(base1080)) g1.Clear(Color.FromArgb(24, 24, 24));
                    using (Graphics g2 = Graphics.FromImage(micro1080))
                    {
                        g2.Clear(Color.FromArgb(24, 24, 24));
                        g2.FillRectangle(Brushes.Red, 20, 20, 16, 16); // tiny spinner/icon
                    }
                    using (Graphics g3 = Graphics.FromImage(big1080))
                    {
                        g3.Clear(Color.FromArgb(24, 24, 24));
                        g3.FillRectangle(Brushes.White, 100, 100, 900, 500); // major page switch
                    }
                    bool ignoreMicro = !LocalTranslator.IsSignificantScreenChange(base1080, micro1080);
                    bool detectBig = LocalTranslator.IsSignificantScreenChange(base1080, big1080);
                    check("Full-Screen Micro-Change Abort Immunity", ignoreMicro && detectBig,
                        string.Format("ignore16x16={0}, detectMajorChange={1}", ignoreMicro, detectBig));
                }

                // 14. 4K UHD High-DPI UI Scaling & Fast 4K Diff Verification
                float scale4k100 = Native.ComputeUiScale(new Rectangle(0, 0, 3840, 2160), 1.0f);
                float scale4k200 = Native.ComputeUiScale(new Rectangle(0, 0, 3840, 2160), 2.0f);
                float scaleFhd100 = Native.ComputeUiScale(new Rectangle(0, 0, 1920, 1080), 1.0f);
                bool formScaledOk;
                using (var testForm = new Form { ClientSize = new Size(400, 300), Font = new Font("Malgun Gothic", 9.5f) })
                {
                    var tc = new TabControl { Bounds = new Rectangle(10, 10, 360, 260) };
                    var tp = new TabPage("탭");
                    var btn = Appearance.Button("확인", 20, 40, 100, true, 36);
                    var bigLbl = Appearance.Label("제목", 20, 80, 120, 32, 18f, Appearance.Ink);
                    tp.Controls.Add(btn);
                    tp.Controls.Add(bigLbl);
                    tc.TabPages.Add(tp);
                    testForm.Controls.Add(tc);
                    float applied = Appearance.ApplyDpiScale(testForm, 1.5f);
                    // Verify nested TabControl->TabPage->Button font is scaled ONCE (~19px), NOT double/triple-scaled!
                    formScaledOk = applied >= 1.45f && testForm.ClientSize.Width >= 580 &&
                        btn.Width >= 145 && btn.Font.Unit == GraphicsUnit.Pixel &&
                        btn.Font.Size >= 17.5f && btn.Font.Size <= 21.5f &&
                        bigLbl.Font.Unit == GraphicsUnit.Pixel && bigLbl.Font.Size >= 33f && bigLbl.Font.Size <= 39f;
                }
                bool diff4kOk = false;
                long diff4kMs = 0;
                using (var b4k1 = new Bitmap(3840, 2160, PixelFormat.Format32bppRgb))
                using (var b4k2 = new Bitmap(3840, 2160, PixelFormat.Format32bppRgb))
                {
                    using (Graphics g = Graphics.FromImage(b4k2))
                        g.FillRectangle(Brushes.White, 400, 600, 500, 40);
                    var sw4k = Stopwatch.StartNew();
                    List<Rectangle> bands4k = Capture.ChangedBands(b4k1, b4k2);
                    sw4k.Stop();
                    diff4kMs = sw4k.ElapsedMilliseconds;
                    diff4kOk = bands4k.Count == 1 && bands4k[0].Width >= 490;
                }
                check("4K UHD High-DPI UI Scaling & Fast 4K Diff",
                    scale4k100 >= 1.40f && scale4k200 >= 1.99f && Math.Abs(scaleFhd100 - 1.0f) < 0.01f && formScaledOk && diff4kOk,
                    string.Format("4k@100%={0:0.##}x, 4k@200%={1:0.##}x, fhd@100%={2:0.##}x, formScale={3}, diff4k={4}ms",
                        scale4k100, scale4k200, scaleFhd100, formScaledOk, diff4kMs));

                // v6.0.2 작은 화면에 맞춰 줄이기 · 모니터를 옮겼을 때 다시 맞추기 · 고르기 칸 높이
                {
                    bool smallFitOk = false, dpiMoveOk = false, comboOk = false;
                    string fitDetail = "";
                    Rectangle oldWork = Appearance.TestWorkArea;
                    float oldDpi = Appearance.TestDpi, oldUi = Appearance.TestUiScale;
                    try
                    {
                        Appearance.TestWorkArea = new Rectangle(0, 0, 1280, 672);
                        Appearance.TestDpi = 1.0f;
                        using (var f = new Form { ClientSize = new Size(560, 654), Font = new Font("Malgun Gothic", 9.5f) })
                        {
                            var chk = new CheckBox { Text = "아주 긴 체크 글자 보기", Bounds = new Rectangle(20, 20, 60, 26) };
                            f.Controls.Add(chk);
                            float fitS = Appearance.ApplyDpiScale(f, 1.0f);
                            smallFitOk = fitS < 1.0f && fitS >= Appearance.MinFitScale && f.ClientSize.Height + 39 <= 672 && chk.Width > 60 * fitS + 1;
                            fitDetail = string.Format("small={0:0.00} h={1} chkW={2}", fitS, f.ClientSize.Height, chk.Width);
                        }
                        Appearance.TestWorkArea = new Rectangle(0, 0, 3840, 2112);
                        Appearance.TestDpi = 1.0f;
                        using (var f = new Form { ClientSize = new Size(400, 300), Font = new Font("Malgun Gothic", 9.5f) })
                        {
                            var btn = new Button { Text = "확인", Bounds = new Rectangle(20, 20, 100, 30) };
                            var combo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Bounds = new Rectangle(20, 80, 200, 24) };
                            combo.Items.Add("하나");
                            EngineScores.AttachScoreDrawing(combo, o => null, null);
                            f.Controls.Add(btn);
                            f.Controls.Add(combo);
                            Appearance.ApplyDpiScale(f, 1.0f);
                            Appearance.TestDpi = 2.0f;
                            Appearance.TestUiScale = 2.0f;
                            float ns = Appearance.RescaleForDpi(f, 2.0f, new Rectangle(100, 100, 800, 600));
                            dpiMoveOk = Math.Abs(ns - 2.0f) < 0.01f && f.ClientSize.Width >= 790 && btn.Width >= 195 &&
                                btn.Font.Unit == GraphicsUnit.Pixel && Math.Abs(Appearance.CurrentScale(f, 0f) - 2.0f) < 0.01f;
                            comboOk = combo.ItemHeight >= combo.Font.Height + 2;
                            fitDetail += string.Format(", move={0:0.00} w={1} btnW={2} comboH={3}/{4}", ns, f.ClientSize.Width, btn.Width, combo.ItemHeight, combo.Font.Height);
                        }
                    }
                    finally
                    {
                        Appearance.TestWorkArea = oldWork;
                        Appearance.TestDpi = oldDpi;
                        Appearance.TestUiScale = oldUi;
                    }
                    check("v6.0.2 Screen Fit (small screen, monitor DPI move, combo height)", smallFitOk && dpiMoveOk && comboOk, fitDetail);
                }

                // 15. Page-Level Style Harmonizer (Typography Tiers, FG/BG Clustering, Bold Smoothing & UnifiedReading)
                var noisyPatches = new List<TextPatch>
                {
                    // 4 scattered body lines/paragraphs with noisy BG, FG, font size & 1 accidental bold line
                    new TextPatch(new Rectangle(40, 100, 460, 22), "첫 번째 본문 문장입니다.", Color.FromArgb(255, 255, 255), 1, false,
                        new TextStyle(Color.FromArgb(255, 255, 255), Color.FromArgb(28, 32, 38), 13.5f, false, false, false, new Rectangle(40, 102, 420, 15), new Rectangle(40, 100, 460, 22))),
                    new TextPatch(new Rectangle(40, 130, 470, 52), "두 번째 다중 줄 문단입니다.\n크기와 색상이 통일되어야 합니다.", Color.FromArgb(248, 250, 252), 2, false,
                        new TextStyle(Color.FromArgb(248, 250, 252), Color.FromArgb(46, 50, 58), 14.5f, false, false, false, new Rectangle(40, 132, 440, 44), new Rectangle(40, 130, 470, 52))),
                    new TextPatch(new Rectangle(40, 192, 450, 22), "세 번째 본문 문장입니다.", Color.FromArgb(252, 252, 254), 1, false,
                        new TextStyle(Color.FromArgb(252, 252, 254), Color.FromArgb(34, 38, 44), 14.0f, true, false, false, new Rectangle(40, 194, 410, 15), new Rectangle(40, 192, 450, 22))),
                    new TextPatch(new Rectangle(40, 224, 465, 22), "네 번째 본문 문장입니다.", Color.FromArgb(250, 251, 253), 1, false,
                        new TextStyle(Color.FromArgb(250, 251, 253), Color.FromArgb(38, 42, 48), 15.0f, false, false, false, new Rectangle(40, 226, 420, 15), new Rectangle(40, 224, 465, 22))),
                    // Distinct H1 heading & distinct blue link must stay distinct!
                    new TextPatch(new Rectangle(40, 40, 340, 38), "주요 제목 텍스트", Color.FromArgb(254, 254, 255), 1, false,
                        new TextStyle(Color.FromArgb(254, 254, 255), Color.FromArgb(22, 26, 32), 26.0f, true, false, false, new Rectangle(40, 42, 310, 28), new Rectangle(40, 40, 340, 38))),
                    new TextPatch(new Rectangle(40, 260, 160, 22), "자세히 보기 링크", Color.FromArgb(255, 255, 255), 1, false,
                        new TextStyle(Color.FromArgb(255, 255, 255), Color.FromArgb(25, 110, 220), 14.0f, false, true, false, new Rectangle(40, 262, 130, 15), new Rectangle(40, 260, 160, 22)))
                };
                var harmList = new List<TextPatch>(noisyPatches);
                TextStyleAnalyzer.HarmonizePageStyles(harmList, OverlayStyleMode.HarmonizedOriginal);
                bool bodySizesUnified = Math.Abs(harmList[0].Style.FontSizePx - harmList[1].Style.FontSizePx) < 0.01f &&
                    Math.Abs(harmList[0].Style.FontSizePx - harmList[2].Style.FontSizePx) < 0.01f &&
                    Math.Abs(harmList[0].Style.FontSizePx - harmList[3].Style.FontSizePx) < 0.01f;
                bool bodyBgUnified = harmList[0].Background.ToArgb() == harmList[1].Background.ToArgb() &&
                    harmList[0].Background.ToArgb() == harmList[3].Background.ToArgb();
                bool bodyFgUnified = harmList[0].Style.Foreground.ToArgb() == harmList[1].Style.Foreground.ToArgb() &&
                    harmList[0].Style.Foreground.ToArgb() == harmList[3].Style.Foreground.ToArgb();
                bool boldSmoothed = !harmList[2].Style.IsBold && harmList[4].Style.IsBold;
                bool headingAndLinkKept = harmList[4].Style.FontSizePx >= 24.0f &&
                    harmList[5].Style.Foreground.B > harmList[5].Style.Foreground.R + 80;

                var unifiedList = new List<TextPatch>(noisyPatches);
                TextStyleAnalyzer.HarmonizePageStyles(unifiedList, OverlayStyleMode.UnifiedReading);
                bool unifiedClean = Math.Abs(unifiedList[0].Style.FontSizePx - unifiedList[3].Style.FontSizePx) < 0.01f &&
                    unifiedList[0].Style.Foreground.ToArgb() == Color.FromArgb(24, 30, 38).ToArgb() &&
                    unifiedList[4].Style.IsBold && unifiedList[4].Style.FontSizePx > unifiedList[0].Style.FontSizePx * 1.4f &&
                    unifiedList[5].Style.Foreground.B > unifiedList[5].Style.Foreground.R + 100;

                check("Page-Level Style Harmonizer & UnifiedReading Mode",
                    bodySizesUnified && bodyBgUnified && bodyFgUnified && boldSmoothed && headingAndLinkKept && unifiedClean,
                    string.Format("bodySz={0:0.#}px(uni={1}), bgUni={2}, fgUni={3}, boldSmooth={4}, accentKept={5}, unifiedMode={6}",
                        harmList[0].Style.FontSizePx, bodySizesUnified, bodyBgUnified, bodyFgUnified, boldSmoothed, headingAndLinkKept, unifiedClean));

                // 16. Stage 2 Settled Typography Polish (Column Left Snap, Row Baseline Snap & Contrast Lift)
                var s2Patches = new List<TextPatch>
                {
                    // Same column with +-4px OCR left-edge wobble & slightly dim dark-mode body FG (contrast < 6.0)
                    new TextPatch(new Rectangle(40, 100, 440, 48), "첫 번째 정밀 번역 문단입니다.", Color.FromArgb(24, 26, 30), 2, false,
                        new TextStyle(Color.FromArgb(24, 26, 30), Color.FromArgb(135, 138, 144), 14.5f, false, false, false, new Rectangle(46, 102, 410, 40), new Rectangle(40, 100, 440, 48))),
                    new TextPatch(new Rectangle(40, 162, 440, 48), "두 번째 정밀 번역 문단입니다.", Color.FromArgb(24, 26, 30), 2, false,
                        new TextStyle(Color.FromArgb(24, 26, 30), Color.FromArgb(135, 138, 144), 14.5f, false, false, false, new Rectangle(42, 164, 410, 40), new Rectangle(40, 162, 440, 48))),
                    new TextPatch(new Rectangle(40, 224, 440, 24), "세 번째 정밀 번역 줄입니다.", Color.FromArgb(24, 26, 30), 1, false,
                        new TextStyle(Color.FromArgb(24, 26, 30), Color.FromArgb(135, 138, 144), 14.5f, false, false, false, new Rectangle(42, 226, 400, 16), new Rectangle(40, 224, 440, 24))),
                    // Same horizontal nav row with +-3px vertical jitter
                    new TextPatch(new Rectangle(40, 30, 80, 24), "개요", Color.FromArgb(24, 26, 30), 1, false,
                        new TextStyle(Color.FromArgb(24, 26, 30), Color.FromArgb(230, 232, 236), 13.5f, false, false, false, new Rectangle(42, 32, 60, 16), new Rectangle(40, 30, 80, 24))),
                    new TextPatch(new Rectangle(140, 30, 80, 24), "가이드", Color.FromArgb(24, 26, 30), 1, false,
                        new TextStyle(Color.FromArgb(24, 26, 30), Color.FromArgb(230, 232, 236), 13.5f, false, false, false, new Rectangle(142, 35, 60, 16), new Rectangle(140, 30, 80, 24))),
                    new TextPatch(new Rectangle(240, 30, 80, 24), "참조", Color.FromArgb(24, 26, 30), 1, false,
                        new TextStyle(Color.FromArgb(24, 26, 30), Color.FromArgb(230, 232, 236), 13.5f, false, false, false, new Rectangle(242, 32, 60, 16), new Rectangle(240, 30, 80, 24)))
                };
                TextStyleAnalyzer.HarmonizeStage2Typography(s2Patches);
                bool colSnapOk = s2Patches[0].Style.InkBounds.Left == 42 &&
                    s2Patches[1].Style.InkBounds.Left == 42 &&
                    s2Patches[2].Style.InkBounds.Left == 42;
                int cy0 = s2Patches[3].Style.InkBounds.Top + s2Patches[3].Style.InkBounds.Height / 2;
                int cy1 = s2Patches[4].Style.InkBounds.Top + s2Patches[4].Style.InkBounds.Height / 2;
                int cy2 = s2Patches[5].Style.InkBounds.Top + s2Patches[5].Style.InkBounds.Height / 2;
                bool rowSnapOk = cy0 == cy1 && cy1 == cy2;
                bool contrastLiftOk = TextStyleAnalyzer.ContrastRatio(s2Patches[0].Style.Foreground, s2Patches[0].Background) > 6.5;
                check("Stage 2 Settled Typography Polish (Column/Row Grid Snap & Contrast)",
                    colSnapOk && rowSnapOk && contrastLiftOk,
                    string.Format("colLeft=[{0},{1},{2}](ok={3}), rowCy=[{4},{5},{6}](ok={7}), contrast={8:0.0}",
                        s2Patches[0].Style.InkBounds.Left, s2Patches[1].Style.InkBounds.Left, s2Patches[2].Style.InkBounds.Left, colSnapOk,
                        cy0, cy1, cy2, rowSnapOk, TextStyleAnalyzer.ContrastRatio(s2Patches[0].Style.Foreground, s2Patches[0].Background)));

                // 16b. 2단계 정밀 보정: 글 다듬기(아이콘 글자·글머리 기호), 배경 채움(한 색·기울기), 상자 넓히기 판단,
                //      부드럽게 그리기 표시, 그리고 1단계는 이 가운데 아무것도 쓰지 않는다는 것
                {
                    // 시험 그림(640x360): 왼쪽 위 = 흰 바탕, 오른쪽 위 = 위아래로 변하는 바탕, 아래 띠 = 좌우로 변하는 바탕
                    PageBackdrop polBd;
                    using (var polBmp = new Bitmap(640, 360, PixelFormat.Format32bppRgb))
                    {
                        BitmapData polData = polBmp.LockBits(new Rectangle(0, 0, 640, 360), ImageLockMode.ReadWrite, PixelFormat.Format32bppRgb);
                        try
                        {
                            var polRow = new int[640];
                            for (int y = 0; y < 360; y++)
                            {
                                for (int x = 0; x < 640; x++)
                                {
                                    int c;
                                    if (y >= 240) { int v = x / 16; c = ((100 + v) << 16) | ((110 + v) << 8) | (120 + v); }
                                    else if (x >= 320) { int v = y / 4; c = ((120 + v) << 16) | ((130 + v) << 8) | (140 + v); }
                                    else c = 0xFFFFFF;
                                    if (x >= 20 && x < 23 && y >= 200 && y < 203) c = 0;   // 흰 바탕 위의 작은 점
                                    polRow[x] = c;
                                }
                                System.Runtime.InteropServices.Marshal.Copy(polRow, 0, new IntPtr(polData.Scan0.ToInt64() + (long)y * polData.Stride), 640);
                            }
                            polBd = PageBackdrop.FromLocked(polData, 640, 360);
                        }
                        finally { polBmp.UnlockBits(polData); }
                    }

                    // 글 다듬기
                    bool polTextOk = Stage2Polish.DropIconChars("\uE0A1 설정 \uE0A2 열기") == "설정 열기" &&
                        Stage2Polish.DropIconChars("\uE0A1") == "\uE0A1" && Stage2Polish.DropIconChars("그대로") == "그대로" &&
                        Stage2Polish.StartsWithBullet("\u2022 첫째 항목") && !Stage2Polish.StartsWithBullet("첫째 \u2022 항목") &&
                        Stage2Polish.DropBullet("\u2022 첫째 항목") == "첫째 항목" && Stage2Polish.DropBullet("\u2022") == "\u2022";

                    // 배경 채움 ① 한 색: 채움 그림 없이 둘레의 진짜 색을 돌려준다
                    Color polSolid;
                    Bitmap polNone = Stage2Polish.BuildFill(polBd, new Rectangle(40, 40, 200, 30), Color.FromArgb(250, 250, 250), out polSolid);
                    bool polFlatOk = polNone == null && polSolid.ToArgb() == Color.FromArgb(255, 255, 255).ToArgb();
                    if (polNone != null) polNone.Dispose();

                    // 배경 채움 ② 위아래 기울기: 줄마다 한 색이고, 아래로 갈수록 한 단계씩만 밝아진다
                    bool polVertOk = false;
                    Color polTmp;
                    using (Bitmap vFill = Stage2Polish.BuildFill(polBd, new Rectangle(360, 100, 240, 60), Color.FromArgb(152, 162, 172), out polTmp))
                    {
                        if (vFill != null && vFill.Width == 240 && vFill.Height == 60)
                        {
                            polVertOk = Math.Abs(vFill.GetPixel(0, 0).R - 145) <= 2 && Math.Abs(vFill.GetPixel(120, 59).R - 159) <= 2 &&
                                Math.Abs(vFill.GetPixel(120, 59).B - 179) <= 2;
                            for (int y = 0; y < 60 && polVertOk; y++)
                            {
                                if (vFill.GetPixel(0, y).ToArgb() != vFill.GetPixel(239, y).ToArgb() ||
                                    vFill.GetPixel(0, y).ToArgb() != vFill.GetPixel(97, y).ToArgb()) polVertOk = false;
                                int stepV = y > 0 ? vFill.GetPixel(7, y).R - vFill.GetPixel(7, y - 1).R : 0;
                                if (stepV < 0 || stepV > 1) polVertOk = false;
                            }
                        }
                    }

                    // 배경 채움 ③ 좌우 기울기: 칸마다 한 색이고, 오른쪽으로 갈수록 한 단계씩만 밝아진다(구간 채우기가 점마다 셈한 것과 같은지)
                    bool polHorzOk = false;
                    using (Bitmap hFill = Stage2Polish.BuildFill(polBd, new Rectangle(40, 260, 400, 40), Color.FromArgb(115, 125, 135), out polTmp))
                    {
                        if (hFill != null && hFill.Width == 400 && hFill.Height == 40)
                        {
                            polHorzOk = Math.Abs(hFill.GetPixel(0, 10).R - 102) <= 2 && Math.Abs(hFill.GetPixel(399, 10).R - 127) <= 2 &&
                                Math.Abs(hFill.GetPixel(200, 10).G - 125) <= 2;
                            for (int x = 0; x < 400 && polHorzOk; x++)
                            {
                                if (hFill.GetPixel(x, 0).ToArgb() != hFill.GetPixel(x, 39).ToArgb()) polHorzOk = false;
                                int stepH = x > 0 ? hFill.GetPixel(x, 10).R - hFill.GetPixel(x - 1, 10).R : 0;
                                if (stepH < 0 || stepH > 1) polHorzOk = false;
                            }
                        }
                    }

                    // 상자 넓히기 판단: 넓어지는 띠가 배경뿐일 때만 된다(점이 끼거나 화면 밖이면 안 된다)
                    Color polWhite = Color.FromArgb(255, 255, 255);
                    bool polPlainOk = Stage2Polish.IsPlainAround(polBd, new Rectangle(60, 60, 100, 20), new Rectangle(56, 57, 108, 26), polWhite) &&
                        !Stage2Polish.IsPlainAround(polBd, new Rectangle(24, 196, 60, 12), new Rectangle(18, 194, 66, 16), polWhite) &&
                        !Stage2Polish.IsPlainAround(polBd, new Rectangle(0, 60, 100, 20), new Rectangle(-2, 60, 102, 20), polWhite);

                    // 자리 잡기: 2단계는 흰 바탕 글을 부드럽게 그리도록 표시하고 기울기 바탕 글에 채움 그림을 붙인다. 1단계는 둘 다 쓰지 않는다
                    bool polStage2Ok = false, polStage1Ok = false;
                    Color polDark = Color.FromArgb(30, 30, 30), polMid = Color.FromArgb(152, 162, 172);
                    var polStyleA = new TextStyle(polWhite, polDark, 15.0f, false, false, false, new Rectangle(42, 43, 120, 15), new Rectangle(40, 40, 200, 22));
                    var polStyleB = new TextStyle(polMid, polDark, 15.0f, false, false, false, new Rectangle(362, 104, 230, 50), new Rectangle(360, 100, 240, 60), 0, 0, 25, 0);
                    polStyleA.Backdrop = polBd;
                    polStyleB.Backdrop = polBd;
                    var polPatches = new List<TextPatch>
                    {
                        new TextPatch(new Rectangle(40, 40, 200, 22), "설정 열기", polWhite, 1, false, polStyleA),
                        new TextPatch(new Rectangle(360, 100, 240, 60), "기울기 바탕 위에 놓인 두 줄짜리 글입니다.", polMid, 2, false, polStyleB)
                    };
                    using (var polWin = new OverlayWindow())
                    {
                        List<OverlayWindow.RenderItem> polS1 = polWin.BuildLayoutForTest(polPatches, new Size(640, 360), 48, false);
                        List<OverlayWindow.RenderItem> polS2 = polWin.BuildLayoutForTest(polPatches, new Size(640, 360), 48, true);
                        polStage1Ok = polS1.Count == 2 && polS1.All(r => !r.Smooth && r.Fill == null);
                        OverlayWindow.RenderItem polA = polS2.FirstOrDefault(r => r.FallbackText.StartsWith("설정"));
                        OverlayWindow.RenderItem polB = polS2.FirstOrDefault(r => r.FallbackText.StartsWith("기울기"));
                        polStage2Ok = polA != null && polB != null && polA.Smooth && polA.Fill == null && polB.Fill != null;
                        foreach (OverlayWindow.RenderItem r in polS2) if (r.Fill != null) r.Fill.Dispose();
                    }

                    check("Stage 2 Polish (text cleanup, cover fill, plain-margin test, smooth draw; stage 1 untouched)",
                        polTextOk && polFlatOk && polVertOk && polHorzOk && polPlainOk && polStage2Ok && polStage1Ok,
                        string.Format("text={0}, flat={1}, vert={2}, horz={3}, plain={4}, stage2={5}, stage1={6}",
                            polTextOk, polFlatOk, polVertOk, polHorzOk, polPlainOk, polStage2Ok, polStage1Ok));
                }

                // 17. Modern Card UI Instantiation, 1-Click Quick Controls & Live History Search
                bool uiInitOk = false;
                OverlayStyleMode quickStyleCapture = OverlayStyleMode.StrictOriginal;
                QuickPreset quickPresetCapture = QuickPreset.FastLocal;
                var uiHist = new TranslationHistory();
                uiHist.Record("Display language", "표시 언어", "사전");
                uiHist.Record("Connection lost", "연결 끊김", "Claude");
                using (var sw = new StartWindow(null, null, null, null, null, null, null,
                    m => { quickStyleCapture = m; }, null, p => { quickPresetCapture = p; }, null))
                using (var setWin = new SettingsWindow(new Settings(), 12, 2100, cfg => null, null, null, null, null))
                using (var histWin = new TranslationHistoryWindow(() => uiHist.Snapshot(), null))
                {
                    sw.UpdateStatus(new Settings(), false, Rectangle.Empty, false,
                        "UIA + PP-OCRv4 (DirectML GPU)", true, "정밀 완료(Claude) · 표시 18개 · 캐시 42건",
                        "1단계 Argos → 2단계 Claude claude-haiku-5-5");
                    uiInitOk = sw.ClientSize.Width >= 500 && sw.ClientSize.Height >= 430 &&
                        setWin.ClientSize.Width >= 540 && setWin.ClientSize.Height >= 570 &&
                        histWin.ClientSize.Width >= 640 && histWin.ClientSize.Height >= 500;
                }
                check("Modern Card UI, Quick Controls, Preset Strip & History Search",
                    uiInitOk,
                    string.Format("uiInitOk={0}, styleCbReady={1}, presetCbReady={2}", uiInitOk, quickStyleCapture, quickPresetCapture));

                // 18. GitHub Auto-Update Release Parser, Version Compare & Settings Persistence
                const string sampleSha = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
                string sampleReleaseJson = "{\"tag_name\":\"v5.3.19\",\"name\":\"Lumi v5.3.19\",\"body\":\"Test\",\"html_url\":\"https://github.com/example-owner/lumi-overlay/releases/tag/v5.3.19\",\"assets\":[{\"name\":\"Lumi-Overlay-v5.3.19.zip\",\"size\":12345678,\"digest\":\"sha256:" + sampleSha + "\",\"url\":\"https://api.github.com/repos/example-owner/lumi-overlay/releases/assets/999\",\"browser_download_url\":\"https://github.com/example-owner/lumi-overlay/releases/download/v5.3.19/Lumi-Overlay-v5.3.19.zip\"}]}";
                UpdateReleaseInfo parsedRel = UpdateManager.ParseReleaseJson(sampleReleaseJson);
                bool relParseOk = parsedRel != null && parsedRel.TagName == "v5.3.19" &&
                    UpdateManager.IsNewerVersion(parsedRel.ParsedVersion, new Version(5, 3, 18, 0)) &&
                    !UpdateManager.IsNewerVersion(new Version(5, 3, 18, 0), new Version(5, 3, 18, 0)) &&
                    parsedRel.AssetApiUrl.Contains("/releases/assets/999") && parsedRel.AssetSha256 == sampleSha &&
                    UpdateManager.ParseReleaseJson(sampleReleaseJson.Replace("sha256:", "md5:")).AssetSha256 == "" &&
                    UpdateManager.NormalizeRepo("https://github.com/example-owner/lumi-overlay.git") == "example-owner/lumi-overlay";
                string updSettingsPath = Path.Combine(tempDataDir, "upd_settings.txt");
                var updSave = new Settings { GitHubRepo = "example-owner/lumi-overlay", GitHubToken = "ghp_test_token_123", AutoCheckUpdate = false };
                updSave.Save(updSettingsPath);
                Settings updLoaded = Settings.Load(updSettingsPath);
                // v6.1.0 새 설정과 주소를 비워 둔 설정 파일은 공개 저장소를 쓴다. 그 저장소에는 토큰을 보내지 않는다. 빈 주소로는 확인하지 않고 안내만 한다
                string emptyRepoErr;
                string blankRepoPath = Path.Combine(tempDataDir, "upd_blank.txt");
                File.WriteAllLines(blankRepoPath, new[] { "version=win-v5", "gitHubRepo=" }, new UTF8Encoding(false));
                bool defaultRepoOk = new Settings().GitHubRepo == Settings.DefaultGitHubRepo && Settings.Load(blankRepoPath).GitHubRepo == Settings.DefaultGitHubRepo &&
                    UpdateManager.NormalizeRepo(Settings.DefaultGitHubRepo) == Settings.DefaultGitHubRepo &&
                    UpdateManager.TokenFor("https://github.com/" + Settings.DefaultGitHubRepo + "/releases/download/v1/a.zip", "t") == "" &&
                    UpdateManager.TokenFor("example-owner/lumi-overlay", "t") == "t" &&
                    UpdateManager.CheckLatestRelease("", "", out emptyRepoErr) == null && emptyRepoErr.Contains("저장소");
                bool updSettingsOk = updLoaded.GitHubRepo == "example-owner/lumi-overlay" && defaultRepoOk &&
                    updLoaded.GitHubToken == "ghp_test_token_123" && !updLoaded.AutoCheckUpdate;
                check("GitHub Private/Public Auto-Update Parser & Settings Persistence",
                    relParseOk && updSettingsOk,
                    string.Format("tag={0}, newer={1}, assetUrlOk={2}, settingsOk={3}",
                        parsedRel != null ? parsedRel.TagName : "null", relParseOk,
                        parsedRel != null && parsedRel.AssetApiUrl.Length > 0, updSettingsOk));

                // v6.0.0 자리로 묻기: 글 견주기 규칙(띄어쓰기·대소문자 무시, 토막 찾기)과 '잉크 확인'이 맞게 도는가
                int psStart, psEnd;
                int psDist = PointSnapReader.SubstringMatch(PointSnapReader.Fold("Break water"), PointSnapReader.Fold("A breakwater needs two survey boats"), out psStart, out psEnd);
                bool psFoldOk = PointSnapReader.Fold("Wave Attenuator ’s") == "waveattenuator's";
                bool psMatchOk = psDist == 0 && psStart == 1 && psEnd == 11;
                bool psNearOk = PointSnapReader.SubstringDistance("g00sle", "blog.google") == 3 && PointSnapReader.EditDistance("kitten", "sitting") == 3;
                bool psInkOk;
                using (var inkBmp = new Bitmap(120, 40))
                {
                    using (Graphics inkG = Graphics.FromImage(inkBmp))
                    {
                        inkG.Clear(Color.White);
                        inkG.FillRectangle(Brushes.Black, 70, 12, 30, 12);
                    }
                    psInkOk = !PointSnapReader.HasInkAt(inkBmp, 4, 4, 50, 30) && PointSnapReader.HasInkAt(inkBmp, 60, 4, 56, 30);
                }
                // 문서 글을 내주지 않는 창(없는 창)에는 손대지 않고 받은 줄을 그대로 돌려준다
                var psLines = new List<DetectedLine> { new DetectedLine("Hello world", new Rectangle(10, 10, 80, 16), 90f) };
                bool psPassOk = object.ReferenceEquals(PointSnapReader.Snap(IntPtr.Zero, new Rectangle(0, 0, 200, 100), null, psLines, 100, CancellationToken.None), psLines) &&
                    !PointSnapReader.IsTextPatternWindow(IntPtr.Zero);
                // 묻기 시간 한도: 읽기가 빨랐으면 더 쓰고(최대 560), 느렸으면 덜 쓴다(최소 420)
                bool psBudgetOk = PointSnapReader.DraftBudget(100) == 560 && PointSnapReader.DraftBudget(400) == 500 &&
                    PointSnapReader.DraftBudget(455) == 445 && PointSnapReader.DraftBudget(700) == 420;
                check("Point-Ask Time Budget (v6.0.0): Fast Read Gets More / Slow Read Gets Less", psBudgetOk,
                    string.Format("100->{0}, 400->{1}, 455->{2}, 700->{3}", PointSnapReader.DraftBudget(100), PointSnapReader.DraftBudget(400), PointSnapReader.DraftBudget(455), PointSnapReader.DraftBudget(700)));
                check("Point-Ask Real Text (v6.0.0): Fold / Substring Match / Ink Check / Pass-Through",
                    psFoldOk && psMatchOk && psNearOk && psInkOk && psPassOk,
                    string.Format("fold={0}, match={1}({2},{3}-{4}), near={5}, ink={6}, pass={7}", psFoldOk, psMatchOk, psDist, psStart, psEnd, psNearOk, psInkOk, psPassOk));

                // v6.0.0 자리로 묻기: 글 상자에 잉크가 맞게 있는지 보는 규칙, 읽지 못한 잉크 덩어리 찾기, 번호 꼴 글 가리기
                bool piFitOk, piEmptyOk, piWideOk, piRuleOk, piSideOk, piBlobOk, piNumOk;
                using (var fitBmp = new Bitmap(400, 120))
                {
                    using (Graphics fitG = Graphics.FromImage(fitBmp))
                    {
                        fitG.Clear(Color.White);
                        // 글자 흉내: 2px 바둑판 무늬 띠 세 개(가로로도 세로로도 밝기가 변한다)
                        int[][] bands = { new int[] { 40, 30, 200 }, new int[] { 40, 80, 120 }, new int[] { 240, 80, 320 } };
                        foreach (int[] bd in bands)
                            for (int by = bd[1]; by < bd[1] + 12; by += 2)
                                for (int bx = bd[0]; bx < bd[2]; bx += 2)
                                    if (((bx / 2) + (by / 2)) % 2 == 0) fitG.FillRectangle(Brushes.Black, bx, by, 2, 2);
                        fitG.FillRectangle(Brushes.Black, 37, 78, 1, 16);     // 둘째 띠 왼쪽: 높이를 다 채운 세로줄(표의 줄)
                        fitG.FillRectangle(Brushes.Black, 236, 83, 2, 6);     // 셋째 띠 왼쪽: 가운데 높이에 붙은 다른 잉크
                    }
                    PointSnapReader.LumMap fitLum = PointSnapReader.BuildLum(fitBmp, 0, 0, fitBmp.Width, fitBmp.Height);
                    bool piLb, piRb;
                    piFitOk = PointSnapReader.InkFits(fitLum, 40, 28, 200, 44);
                    piEmptyOk = !PointSnapReader.InkFits(fitLum, 240, 28, 380, 44);
                    piWideOk = !PointSnapReader.InkFits(fitLum, 40, 28, 320, 44) && PointSnapReader.InkCheck(fitLum, 40, 28, 320, 44, false, out piLb, out piRb) && !piLb && !piRb;
                    piRuleOk = PointSnapReader.InkCheck(fitLum, 40, 78, 120, 94, true, out piLb, out piRb) && !piLb && !piRb;
                    piSideOk = PointSnapReader.InkCheck(fitLum, 240, 78, 320, 94, true, out piLb, out piRb) && piLb && !piRb;
                    List<Rectangle> fitBlobs = PointSnapReader.FindInkBlobs(fitLum, new List<Rectangle> { new Rectangle(40, 28, 160, 16) });
                    bool hitsKnown = false, hitsSecond = false, hitsThird = false;
                    foreach (Rectangle fb in fitBlobs)
                    {
                        if (fb.IntersectsWith(new Rectangle(40, 28, 160, 16))) hitsKnown = true;
                        if (fb.IntersectsWith(new Rectangle(40, 80, 80, 12))) hitsSecond = true;
                        if (fb.IntersectsWith(new Rectangle(240, 80, 80, 12))) hitsThird = true;
                    }
                    piBlobOk = !hitsKnown && hitsSecond && hitsThird;
                }
                piNumOk = PointSnapReader.IsNumberToken("1.1.") && PointSnapReader.IsNumberToken("0.5%") && PointSnapReader.IsNumberToken("1,234") && PointSnapReader.IsNumberToken("12") &&
                    !PointSnapReader.IsNumberToken("1") && !PointSnapReader.IsNumberToken("v1.2") && !PointSnapReader.IsNumberToken("1..2") && !PointSnapReader.IsNumberToken("%") && !PointSnapReader.IsNumberToken("12a");
                // 영문·숫자끼리 닮은 데가 없으면 '어긋남'. 읽지 못하는 나라 글(영문·숫자 쓰레기 글)과 진짜 글, 조금 틀리게 읽은 글은 어긋남이 아니다.
                piNumOk = piNumOk && PointSnapReader.Contradicts("43,303)", "Appearance") && PointSnapReader.Contradicts("Getting", "Download") &&
                    !PointSnapReader.Contradicts("43,3O3", "43,303") && !PointSnapReader.Contradicts("87171", "숨기기") && !PointSnapReader.Contradicts("74415", "7.4-rc5") && !PointSnapReader.Contradicts("HRIRL RR) CMENST", "一般的には英語と同様") && !PointSnapReader.Contradicts("Breakwatr", "Breakwater");
                check("Point-Ask Ink Fit (v6.0.0): Fits / Empty / Wide Box / Table Rule / Side Ink / Missed Blobs / Number Token",
                    piFitOk && piEmptyOk && piWideOk && piRuleOk && piSideOk && piBlobOk && piNumOk,
                    string.Format("fits={0}, empty={1}, wide={2}, rule={3}, side={4}, blobs={5}, number={6}", piFitOk, piEmptyOk, piWideOk, piRuleOk, piSideOk, piBlobOk, piNumOk));

                // 19. Wrapped Inline Hyperlink Paragraph Protection & Multi-Band Font Blowup Guard
                var ocrProse = new List<DetectedLine>
                {
                    new DetectedLine("Whether this would also be true for older gardens that use a neighbourhood rainwater",
                        new Rectangle(120, 300, 620, 22), 96f, 1, false, false),
                    new DetectedLine("container, and whether we'd like the smaller watering cans to be ready for such plots,",
                        new Rectangle(120, 326, 620, 22), 96f, 1, false, false),
                    new DetectedLine("could form a useful part of the garden plan and give a good starting point for the next",
                        new Rectangle(120, 352, 620, 22), 96f, 1, false, false)
                };
                var uiaWrappedLinks = new List<DetectedLine>
                {
                    // Wrapped 2-line <a href> whose bounding box spans both OCR lines!
                    new DetectedLine("neighbourhood rainwater container",
                        new Rectangle(120, 300, 620, 48), 98f, 1, true, false),
                    // Inline single-line <a href> inside line 3
                    new DetectedLine("garden plan",
                        new Rectangle(310, 352, 90, 22), 98f, 1, true, false)
                };
                List<DetectedLine> mergedProse = LocalTranslator.MergeDetections(null, ocrProse, null, uiaWrappedLinks);
                bool proseIntact = mergedProse.Count == 3 &&
                    mergedProse.Any(l => l.Text.StartsWith("Whether this would")) &&
                    mergedProse.Any(l => l.Text.StartsWith("container, and whether")) &&
                    mergedProse.Any(l => l.Text.StartsWith("could form a useful part of the garden plan"));

                // Also verify TextStyleAnalyzer NEVER blows up a 2-line wrapped ink box passed with LineCount==1!
                bool multiBandGuardOk = false;
                float twoLineBoxSize = 0f;
                using (var linkBmp = new Bitmap(420, 100, PixelFormat.Format32bppRgb))
                {
                    using (Graphics g = Graphics.FromImage(linkBmp))
                    {
                        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                        g.Clear(Color.FromArgb(245, 245, 245));
                        using (var f = new Font("Georgia", 15f, FontStyle.Regular, GraphicsUnit.Pixel))
                        using (var br = new SolidBrush(Color.FromArgb(30, 30, 30)))
                        {
                            g.DrawString("neighbourhood rainwater", f, br, 180, 14);
                            g.DrawString("container", f, br, 16, 40);
                        }
                    }
                    TextStyle stTwoLineAsOne = TextStyleAnalyzer.AnalyzeSingle(linkBmp, new Rectangle(12, 10, 380, 52), 1, false, "neighbourhood rainwater container");
                    twoLineBoxSize = stTwoLineAsOne.FontSizePx;
                    multiBandGuardOk = twoLineBoxSize >= 10.5f && twoLineBoxSize <= 20.0f;
                }
                check("Wrapped Inline Hyperlink Protection & Multi-Band Font Guard",
                    proseIntact && multiBandGuardOk,
                    string.Format("mergedLines={0}(intact={1}), twoLineAsOneSz={2:0.#}px(ok={3})",
                        mergedProse.Count, proseIntact, twoLineBoxSize, multiBandGuardOk));

                // 20. Portrait Monitor Native 1.0x Scale & Ghost Off-Screen UIA Filtering
                double scPortraitFhd = LocalTranslator.ComputePaddleOcrScale(1080, 1920, true, false, false, 1080L * 1920L);
                double scLandscapeFhd = LocalTranslator.ComputePaddleOcrScale(1920, 1080, true, false, false, 1920L * 1080L);
                double scPortrait4k = LocalTranslator.ComputePaddleOcrScale(2160, 3840, true, false, false, 2160L * 3840L);
                var ocrReal = new List<DetectedLine>
                {
                    new DetectedLine("Visible article paragraph on screen", new Rectangle(120, 220, 500, 22), 95f, 1, false, false)
                };
                var uiaWithGhost = new List<DetectedLine>
                {
                    // Ghost scrolled-off DOM text over bookmarks bar (no overlapping OCR pixels!)
                    new DetectedLine("Scrolled off ghost text over bookmarks", new Rectangle(120, 12, 480, 20), 98f, 1, true, false),
                    // Legitimate standalone button in toolbar (must be KEPT!)
                    new DetectedLine("Sign in", new Rectangle(920, 14, 70, 26), 98f, 1, true, true)
                };
                List<DetectedLine> filteredGhost = LocalTranslator.MergeDetections(null, ocrReal, null, uiaWithGhost, true);
                bool ghostDropped = !filteredGhost.Any(l => l.Text.Contains("ghost")) &&
                    filteredGhost.Any(l => l.Text == "Sign in") &&
                    filteredGhost.Any(l => l.Text.StartsWith("Visible article"));
                check("Portrait Monitor Native 1.0x Scale & Ghost Off-Screen DOM Filter",
                    Math.Abs(scPortraitFhd - 1.0) < 0.01 && Math.Abs(scLandscapeFhd - 1.0) < 0.01 &&
                    scPortrait4k >= 0.48 && scPortrait4k <= 0.55 && ghostDropped,
                    string.Format("portrait1080={0:0.##}x, land1080={1:0.##}x, portrait4k={2:0.##}x, ghostDropped={3}",
                        scPortraitFhd, scLandscapeFhd, scPortrait4k, ghostDropped));

                // 21. Full Multi-Sentence Paragraph Merge (10+ Lines Across Periods) & Markdown Asterisk Stripping
                var longArticleLines = new List<DetectedLine>
                {
                    new DetectedLine("This Garden Note describes a few early-season trials from the", new Rectangle(120, 100, 620, 22), 95f),
                    new DetectedLine("Riverside Community Garden group following up on last year's", new Rectangle(120, 126, 610, 22), 95f),
                    new DetectedLine("Winter Seeds booklet. Please read it as a hand-written draft", new Rectangle(120, 152, 620, 22), 95f),
                    new DetectedLine("report, and expect more planting details here than in our usual", new Rectangle(120, 178, 615, 22), 95f),
                    new DetectedLine("monthly newsletter. The trials only needed a few inexpensive", new Rectangle(120, 204, 600, 22), 95f),
                    new DetectedLine("watering techniques, and we plan to publish some further results", new Rectangle(120, 230, 625, 22), 95f),
                    new DetectedLine("from the shared plots tended by our Vegetable and Flower Border", new Rectangle(120, 256, 610, 22), 95f),
                    new DetectedLine("teams soon.", new Rectangle(120, 282, 120, 22), 95f),
                    // Separate second paragraph below after short final line "teams soon."
                    new DetectedLine("On this page we describe rain barrels: wooden containers that", new Rectangle(120, 340, 620, 22), 95f),
                    new DetectedLine("collect water whenever a storm passes.", new Rectangle(120, 366, 380, 22), 95f)
                };
                var mergedArticle = TextFilters.FindPassages(longArticleLines, new List<TextPatch>(), true, Point.Empty);
                bool fullParaOk = mergedArticle.Count == 2 && mergedArticle[0].LineCount == 8 &&
                    mergedArticle[0].Text.EndsWith("teams soon.") && mergedArticle[1].LineCount == 2;
                string mdCleaned = TranslationPipeline.PostprocessTranslation("이것은 *화분 받침대* 와 **접이식 의자** 입니다.", null, false);
                bool mdStripOk = mdCleaned.IndexOf('*') < 0 && mdCleaned.Contains("화분 받침대") && mdCleaned.Contains("접이식 의자");
                check("Full Multi-Sentence Paragraph Merge (18 Lines) & Markdown Strip",
                    fullParaOk && mdStripOk,
                    string.Format("blocks={0} (lines={1},{2}), mdClean='{3}'",
                        mergedArticle.Count,
                        mergedArticle.Count > 0 ? mergedArticle[0].LineCount : 0,
                        mergedArticle.Count > 1 ? mergedArticle[1].LineCount : 0,
                        mdCleaned));

                // 22. StartWindow Capture & Translation Model Summary Formatting
                var sTwoStage = new Settings
                {
                    OcrMode = OcrEngineMode.PaddleXLocal,
                    UseUiAutomation = true,
                    BackendMode = TranslationBackendMode.ArgosLocal,
                    DwellRefineMode = DwellRefineEngineMode.GeminiApi,
                    GeminiApiKey = "AIzaTestKey1234567890",
                    GeminiModel = "gemini-3.5-flash-lite"
                };
                string cap1, tr1, capTip1, trTip1;
                OverlayApp.BuildStatusModelSummary(sTwoStage, Path.Combine(appDirectory, "engine"),
                    true, true, false, true, "Rust-DirectML-GPU", "AMD Radeon 780M Graphics", null,
                    out cap1, out tr1, out capTip1, out trTip1);

                var sSingleLocal = new Settings
                {
                    OcrMode = OcrEngineMode.TesseractBuiltIn,
                    UseUiAutomation = false,
                    BackendMode = TranslationBackendMode.ArgosLocal,
                    DwellRefineMode = DwellRefineEngineMode.Off
                };
                string cap2, tr2, capTip2, trTip2;
                OverlayApp.BuildStatusModelSummary(sSingleLocal, Path.Combine(appDirectory, "engine"),
                    true, true, false, false, "", "", null,
                    out cap2, out tr2, out capTip2, out trTip2);

                // v6.1.0 키가 없는 외부 AI 를 고르면 '준비됨'이 아니라 키가 필요하다고 알린다 (이 PC 의 환경 변수에 키가 있는 것은 뺀다)
                bool keylessOk = true;
                string keylessInfo = "";
                foreach (TranslationBackendMode mode in new[] { TranslationBackendMode.GeminiApi, TranslationBackendMode.DeepLApi, TranslationBackendMode.ClaudeApi })
                {
                    var keyless = new Settings { BackendMode = mode, DwellRefineMode = DwellRefineEngineMode.Off };
                    if (TranslationBackends.IsConfigured(keyless.ToBackendConfig())) continue;
                    string cap3, tr3, capTip3, trTip3;
                    OverlayApp.BuildStatusModelSummary(keyless, Path.Combine(appDirectory, "engine"),
                        true, true, false, false, "", "", null,
                        out cap3, out tr3, out capTip3, out trTip3);
                    keylessOk &= tr3.Contains("키/연결 필요") && !tr3.Contains("준비됨") && trTip3.Contains("PC 안 번역");
                    keylessInfo = tr3;
                }

                bool modelSummaryOk = keylessOk && cap1.Contains("UIA") && cap1.Contains("PP-OCRv4") && cap1.Contains("DirectML GPU") &&
                    capTip1.Contains("AMD Radeon 780M") &&
                    tr1.Contains("1단계 Argos") && tr1.Contains("2단계 Gemini gemini-3.5-flash-lite") &&
                    cap2.Contains("Tesseract 5") && !cap2.Contains("UIA") &&
                    tr2.Contains("Argos CTranslate2") && tr2.Contains("준비됨");
                check("StartWindow Capture & Translation Model Summary Display",
                    modelSummaryOk,
                    string.Format("2stage=[cap:'{0}' | tr:'{1}'], 1stage=[cap:'{2}' | tr:'{3}'], noKey='{4}'", cap1, tr1, cap2, tr2, keylessInfo));

                // 23. 2-Preset Lossless Custom Snapshot (FastLocal <-> CustomUser) & Explicit Bergamot OfflineHQ Respect
                var customCfg = new Settings
                {
                    OcrMode = OcrEngineMode.TesseractBuiltIn,
                    UseUiAutomation = false,
                    BackendMode = TranslationBackendMode.OfflineBergamot,
                    DwellRefineMode = DwellRefineEngineMode.OfflineHighQuality,
                    StyleMode = OverlayStyleMode.UnifiedReading,
                    ActivePreset = QuickPreset.CustomUser
                };
                customCfg.CaptureCustomPresetSnapshot();
                string bergCap, bergTr, bergCapTip, bergTrTip;
                OverlayApp.BuildStatusModelSummary(customCfg, Path.Combine(appDirectory, "engine"),
                    true, true, false, false, "", "", null,
                    out bergCap, out bergTr, out bergCapTip, out bergTrTip);
                // Switch to FastLocal then restore CustomUser -> must restore Tesseract + UnifiedReading + OfflineBergamot!
                customCfg.OcrMode = OcrEngineMode.PaddleXLocal;
                customCfg.BackendMode = TranslationBackendMode.ArgosLocal;
                customCfg.DwellRefineMode = DwellRefineEngineMode.Off;
                customCfg.StyleMode = OverlayStyleMode.HarmonizedOriginal;
                customCfg.ActivePreset = QuickPreset.FastLocal;
                customCfg.RestoreCustomPresetSnapshot();
                string customSavePath = Path.Combine(tempDataDir, "custom_preset_settings.txt");
                customCfg.Save(customSavePath);
                Settings loadedCustom = Settings.Load(customSavePath);
                bool presetRoundTripOk = customCfg.OcrMode == OcrEngineMode.TesseractBuiltIn &&
                    !customCfg.UseUiAutomation &&
                    customCfg.BackendMode == TranslationBackendMode.OfflineBergamot &&
                    customCfg.DwellRefineMode == DwellRefineEngineMode.OfflineHighQuality &&
                    customCfg.StyleMode == OverlayStyleMode.UnifiedReading &&
                    loadedCustom.ActivePreset == QuickPreset.CustomUser &&
                    loadedCustom.HasCustomPreset &&
                    loadedCustom.CustomOcrMode == OcrEngineMode.TesseractBuiltIn &&
                    bergTr.Contains("1단계 Bergamot") && bergTr.Contains("2단계 Bergamot 고품질");
                check("Lossless 2-Preset (FastLocal <-> CustomUser) & Explicit Model Reflection",
                    presetRoundTripOk,
                    string.Format("restoredOcr={0}, restoredStyle={1}, bergTr='{2}'",
                        loadedCustom.OcrMode, loadedCustom.StyleMode, bergTr));

                // 24. Floating Status Pill Anchor Clamping, Smooth Fade Option & Settings Persistence
                Rectangle pillAnchored = TranslationStatusPillWindow.ComputeAnchorBounds(
                    new Rectangle(100, 100, 1000, 800),
                    new Rectangle(0, 0, 1920, 1040),
                    new Size(200, 34), 18);
                Rectangle pillClamped = TranslationStatusPillWindow.ComputeAnchorBounds(
                    new Rectangle(1400, 700, 800, 600),
                    new Rectangle(0, 0, 1920, 1040),
                    new Size(200, 34), 18);
                bool pillWidgetOk = false;
                using (var pillWin = new TranslationStatusPillWindow())
                using (var ovWin = new OverlayWindow())
                {
                    ovWin.SetSmoothFadeEnabled(true);
                    pillWidgetOk = pillAnchored.Right == 1082 && pillAnchored.Bottom == 882 &&
                        pillClamped.Right <= 1911 && pillClamped.Bottom <= 1031 &&
                        pillWin.CurrentKind == StatusPillKind.Hidden;
                }
                var uxCfg = new Settings { ShowStatusWidget = false, SmoothOverlayFade = false };
                string uxPath = Path.Combine(tempDataDir, "ux_settings.txt");
                uxCfg.Save(uxPath);
                Settings uxLoaded = Settings.Load(uxPath);
                bool uxPersistOk = !uxLoaded.ShowStatusWidget && !uxLoaded.SmoothOverlayFade;
                check("Floating Translating Status Widget & Smooth Overlay Fade Settings",
                    pillWidgetOk && uxPersistOk,
                    string.Format("anchored={0}, clamped={1}, persistOk={2}", pillAnchored, pillClamped, uxPersistOk));

                // 25. Stage 2 Post-AI Screen Layout Optimizer (Edge Clamp, Collision Refit, Column Size Unify & Grid Snap)
                bool stage2OptOk = false;
                string stage2OptInfo = "";
                using (var optWin = new OverlayWindow())
                {
                    Color whiteBg = Color.FromArgb(250, 250, 250);
                    Color darkFg = Color.FromArgb(24, 28, 34);
                    var aiPatches = new List<TextPatch>
                    {
                        // Two sibling body paragraphs in same column; 2nd paragraph has longer AI Korean + 32px safe bottom pad
                        new TextPatch(new Rectangle(60, 100, 320, 44), "첫 번째 문단은 깔끔하게 맞습니다.", whiteBg, 2, false,
                            new TextStyle(whiteBg, darkFg, 15.0f, false, false, false, new Rectangle(62, 102, 310, 40), new Rectangle(60, 100, 320, 44), 0, 0, 20, 20)),
                        new TextPatch(new Rectangle(60, 170, 320, 42), "두 번째 문단은 AI 정밀 번역 결과가 조금 더 길어서 원래 박스 높이만으로는 글자가 작아질 수 있지만 하단 여백을 활용해 크기를 유지합니다.", whiteBg, 2, false,
                            new TextStyle(whiteBg, darkFg, 15.0f, false, false, false, new Rectangle(65, 172, 310, 38), new Rectangle(60, 170, 320, 42), 0, 0, 20, 46)),
                        // Two overlapping same-row nav buttons that must split cleanly & re-fit without clipping
                        new TextPatch(new Rectangle(60, 30, 140, 26), "매우 긴 왼쪽 내비게이션 항목", whiteBg, 1, false,
                            new TextStyle(whiteBg, darkFg, 14.0f, false, false, false, new Rectangle(62, 32, 130, 18), new Rectangle(60, 30, 140, 26)),
                            new Rectangle(60, 30, 170, 26)),
                        new TextPatch(new Rectangle(180, 32, 120, 26), "오른쪽 항목", whiteBg, 1, false,
                            new TextStyle(whiteBg, darkFg, 14.0f, false, false, false, new Rectangle(182, 35, 110, 18), new Rectangle(180, 32, 120, 26))),
                        // Edge item extending past 500px window right boundary -> must clamp cleanly inside 500px
                        new TextPatch(new Rectangle(410, 310, 120, 26), "창 끝 버튼 텍스트", whiteBg, 1, false,
                            new TextStyle(whiteBg, darkFg, 14.0f, false, false, false, new Rectangle(412, 312, 110, 18), new Rectangle(410, 310, 120, 26)))
                    };

                    List<OverlayWindow.RenderItem> optLayout = optWin.BuildLayoutForTest(aiPatches, new Size(500, 400), 48, true);
                    OverlayWindow.RenderItem p1 = optLayout.FirstOrDefault(r => r.FallbackText.StartsWith("첫 번째"));
                    OverlayWindow.RenderItem p2 = optLayout.FirstOrDefault(r => r.FallbackText.StartsWith("두 번째"));
                    OverlayWindow.RenderItem navL = optLayout.FirstOrDefault(r => r.FallbackText.StartsWith("매우 긴"));
                    OverlayWindow.RenderItem navR = optLayout.FirstOrDefault(r => r.FallbackText.StartsWith("오른쪽"));
                    OverlayWindow.RenderItem edgeItem = optLayout.FirstOrDefault(r => r.FallbackText.StartsWith("창 끝"));

                    bool colSizeUnified = p1 != null && p2 != null && Math.Abs(p1.Font.Size - p2.Font.Size) <= 0.5f;
                    bool colLeftSnapped = p1 != null && p2 != null && p1.TextOriginX == p2.TextOriginX;
                    bool navNoOverlap = navL != null && navR != null && navL.Area.Right <= navR.Area.Left;
                    bool edgeClamped = edgeItem != null && edgeItem.Area.Right <= 500;
                    stage2OptOk = colSizeUnified && colLeftSnapped && navNoOverlap && edgeClamped;
                    stage2OptInfo = string.Format("colSz=[{0:0.#},{1:0.#}](uni={2}), leftX=[{3},{4}](snap={5}), navSplit={6}, edgeR={7}",
                        p1 != null ? p1.Font.Size : 0f, p2 != null ? p2.Font.Size : 0f, colSizeUnified,
                        p1 != null ? p1.TextOriginX : -1, p2 != null ? p2.TextOriginX : -1, colLeftSnapped,
                        navNoOverlap, edgeItem != null ? edgeItem.Area.Right : -1);
                }
                check("Stage 2 Post-AI Screen Layout Optimizer (Edge, Collision Refit, Column Unify & Grid)",
                    stage2OptOk, stage2OptInfo);

                // 26. 20-Site Real-World Typography Audit Fixes (Zero Heading VClip & Horizontal Card-Grid Row Unify)
                bool audit20Ok = false;
                string audit20Info = "";
                using (var audWin = new OverlayWindow())
                {
                    Color bg = Color.FromArgb(20, 122, 94);
                    Color fg = Color.White;
                    var patches20 = new List<TextPatch>
                    {
                        // Large 42px heading inside 44px tight OCR box -> must expand safely with ZERO vertical clipping!
                        new TextPatch(new Rectangle(60, 40, 240, 44), "빠른 시작", bg, 1, false,
                            new TextStyle(bg, fg, 42.0f, true, false, false, new Rectangle(62, 42, 220, 38), new Rectangle(60, 40, 240, 44))),
                        // 3-column horizontal feature cards at same Y with varying Korean length -> must unify font size!
                        new TextPatch(new Rectangle(60, 200, 320, 110), "Rust는 작은 온실에서도 가볍게 돌아갑니다. 물 주는 시간과 햇빛의 양을 따로 적어 두기 때문에 화분이 많은 정원과 볕이 짧은 베란다에서도 같은 방법으로 쓰며 다른 기록과도 쉽게 합칠 수 있습니다.", bg, 5, false,
                            new TextStyle(bg, fg, 16.5f, false, false, false, new Rectangle(62, 202, 310, 102), new Rectangle(60, 200, 320, 110), 0, 0, 22, 30)),
                        new TextPatch(new Rectangle(420, 200, 320, 110), "Rust의 꼼꼼한 온실 기록과 물 주기 계산은 화분을 옮긴 뒤에도 날짜 정확성과 분량 정확성을 지켜 줍니다.", bg, 4, false,
                            new TextStyle(bg, fg, 16.5f, false, false, false, new Rectangle(422, 202, 310, 88), new Rectangle(420, 200, 320, 110), 0, 0, 22, 30)),
                        new TextPatch(new Rectangle(780, 200, 320, 110), "훌륭한 그림과 친절한 설명서, 손쉬운 화분 이름표 및 기록 도구를 드립니다.", bg, 3, false,
                            new TextStyle(bg, fg, 16.5f, false, false, false, new Rectangle(782, 202, 310, 68), new Rectangle(780, 200, 320, 110), 0, 0, 22, 30))
                    };
                    List<OverlayWindow.RenderItem> res20 = audWin.BuildLayoutForTest(patches20, new Size(1280, 960), 48, true);
                    OverlayWindow.RenderItem h1 = res20.FirstOrDefault(r => r.FallbackText == "빠른 시작");
                    OverlayWindow.RenderItem c1 = res20.FirstOrDefault(r => r.FallbackText.StartsWith("Rust는"));
                    OverlayWindow.RenderItem c2 = res20.FirstOrDefault(r => r.FallbackText.StartsWith("Rust의"));
                    OverlayWindow.RenderItem c3 = res20.FirstOrDefault(r => r.FallbackText.StartsWith("훌륭한"));

                    bool noVClip = h1 != null && h1.LineHeight <= h1.Area.Height + 2;
                    bool cardsUnified = c1 != null && c2 != null && c3 != null &&
                        Math.Abs(c1.Font.Size - c2.Font.Size) <= 0.5f &&
                        Math.Abs(c2.Font.Size - c3.Font.Size) <= 0.5f;
                    audit20Ok = noVClip && cardsUnified;
                    audit20Info = string.Format("h1BoxH={0}, h1Lh={1}(noVClip={2}), cardSz=[{3:0.#},{4:0.#},{5:0.#}](uni={6})",
                        h1 != null ? h1.Area.Height : 0, h1 != null ? h1.LineHeight : 0, noVClip,
                        c1 != null ? c1.Font.Size : 0f, c2 != null ? c2.Font.Size : 0f, c3 != null ? c3.Font.Size : 0f, cardsUnified);
                }
                check("20-Site Typography Audit (Zero Heading VClip & Multi-Column Card Unify)",
                    audit20Ok, audit20Info);

                // 27. StartWindow 3-Row Precision & Visual Effects Summary
                bool precRowOk = false;
                string precRowInfo = "";
                {
                    var sPrecOn = new Settings
                    {
                        DisplayMode = TranslationDisplayMode.SinglePassFast,
                        DwellRefineMode = DwellRefineEngineMode.ClaudeApi,
                        DwellRefineDelayMs = 1200,
                        ShowStatusWidget = true,
                        SmoothOverlayFade = true,
                        IgnoreMicroChangesWhenSettled = true,
                        UltraFastStage1 = false
                    };
                    string pOnTxt, pOnTip;
                    OverlayApp.BuildPrecisionEffectSummary(sPrecOn, out pOnTxt, out pOnTip);

                    var sPrecOff = new Settings
                    {
                        DisplayMode = TranslationDisplayMode.SinglePassFast,
                        DwellRefineMode = DwellRefineEngineMode.Off,
                        ShowStatusWidget = false,
                        SmoothOverlayFade = true,
                        IgnoreMicroChangesWhenSettled = false
                    };
                    string pOffTxt, pOffTip;
                    OverlayApp.BuildPrecisionEffectSummary(sPrecOff, out pOffTxt, out pOffTip);

                    var sOverview = new Settings
                    {
                        DisplayMode = TranslationDisplayMode.OverviewCardThenRefine,
                        DwellRefineMode = DwellRefineEngineMode.AutoBest,
                        DwellRefineDelayMs = 1800,
                        ShowStatusWidget = false,
                        SmoothOverlayFade = false,
                        IgnoreMicroChangesWhenSettled = false
                    };
                    string pOvTxt, pOvTip;
                    OverlayApp.BuildPrecisionEffectSummary(sOverview, out pOvTxt, out pOvTip);

                    bool swUiOk = false;
                    using (var sw = new StartWindow(null, null, null, null, null, null, null))
                    {
                        sw.UpdateStatus(sPrecOn, false, Rectangle.Empty, false,
                            "UIA + PP-OCRv4 (DirectML GPU)", true, "",
                            "1단계 Argos → 2단계 Claude claude-haiku-5-5", null, null, pOnTxt, pOnTip);
                        sw.UpdateStatus(sPrecOff, false, Rectangle.Empty, false,
                            "UIA + PP-OCRv4 (DirectML GPU)", true, "",
                            "Argos CTranslate2 (en→ko)");
                        swUiOk = sw.ClientSize.Height >= 470;
                    }

                    precRowOk = pOnTxt.Contains("빠른 전체(1.2초)") && pOnTxt.Contains("상태위젯") &&
                        pOnTxt.Contains("페이드인") && pOnTxt.Contains("깜빡임방지") &&
                        pOffTxt.Contains("정밀 꺼짐") && pOffTxt.Contains("페이드인") && !pOffTxt.Contains("상태위젯") &&
                        pOvTxt.Contains("개략 요약(1.8초)") && pOvTxt.Contains("연출 꺼짐") &&
                        pOnTip.Contains("화면 연출") && swUiOk;
                    precRowInfo = string.Format("on='{0}', off='{1}', ov='{2}', uiOk={3}", pOnTxt, pOffTxt, pOvTxt, swUiOk);
                }
                check("StartWindow 3-Row Precision & Effect Summary", precRowOk, precRowInfo);

                // 28. 55-Site Typography & Cohesion Audit (Modern Line-Height Merge, Echo/Noise Strip, Balanced Wrap, Hero Ink Sweep)
                bool audit55Ok = false;
                string audit55Info = "";
                {
                    // (a) Modern 1.7x line-height paragraph merge + hanging-indent bullet merge
                    var modernPara = new List<DetectedLine>
                    {
                        new DetectedLine("GardenKit is a small toolbox for drawing planting plans on the screen.", new Rectangle(240, 100, 420, 15), 95),
                        new DetectedLine("You use React Components to arrange the beds and label plants.", new Rectangle(240, 127, 410, 15), 95),
                        new DetectedLine(": Basic understanding of the tools and the weekly water plan.", new Rectangle(240, 175, 420, 15), 95),
                        new DetectedLine("Good working knowledge of the HyperText help pages.", new Rectangle(256, 200, 390, 15), 95)
                    };
                    var mergedModern = TextFilters.FindPassages(modernPara, new List<TextPatch>(), true, Point.Empty);
                    bool mergeOk = mergedModern.Count == 2 &&
                        mergedModern[0].Text.Contains("React Components") &&
                        mergedModern[1].Text.StartsWith("• ") && mergedModern[1].Text.Contains("HyperText");

                    // (b) Argos English echo removal, standalone ASCII particle removal, OCR prefix cleanup
                    string echoClean = TranslationPipeline.PostprocessTranslation("예제 코드 읽기Reading the example code", null, false);
                    string particleClean = TranslationPipeline.PostprocessTranslation("JavaScript는", null, false);
                    string particle2Clean = TranslationPipeline.PostprocessTranslation("DEV Shop은", null, false);
                    string noiseClean = TranslationPipeline.PostprocessTranslation("*A 영어 (미국)", null, false);
                    bool textCleanOk = echoClean == "예제 코드 읽기" && particleClean == "JavaScript" &&
                        particle2Clean == "DEV Shop" && noiseClean == "영어 (미국)";

                    // (c) Giant dark-mode hero heading outward ink sweep (zero peeking white ascender/descender slivers)
                    bool sweepOk = false;
                    using (var heroBmp = new Bitmap(420, 120, PixelFormat.Format32bppRgb))
                    {
                        using (Graphics g = Graphics.FromImage(heroBmp))
                        {
                            g.Clear(Color.FromArgb(10, 11, 14));
                            using (var f = new Font("Segoe UI", 48f, FontStyle.Bold, GraphicsUnit.Pixel))
                            using (var wh = new SolidBrush(Color.White))
                                g.DrawString("The system", f, wh, 20, 20);
                        }
                        // Simulate tight DBNet OCR box (42..76) clipping 6px of top ascenders (36..42) & bottom descenders (76..82)
                        Rectangle tightOcr = new Rectangle(22, 42, 280, 34);
                        TextStyle heroSt = TextStyleAnalyzer.AnalyzeSingle(heroBmp, tightOcr, 1, false, "The system");
                        sweepOk = heroSt.CoverArea.Top <= 36 && heroSt.CoverArea.Bottom >= 82;
                    }

                    audit55Ok = mergeOk && textCleanOk && sweepOk;
                    audit55Info = string.Format("mergeOk={0}(n={1}), echo='{2}', tech='{3}/{4}', noise='{5}', sweep={6}",
                        mergeOk, mergedModern.Count, echoClean, particleClean, particle2Clean, noiseClean, sweepOk);
                }
                check("55-Site Typography Audit (Modern Para Merge, Echo/Particle Clean & Hero Sweep)", audit55Ok, audit55Info);

                // 29. Original-Style Fidelity & Long-Form Article Structure (Bold Headings, Citation Footnotes, Subheading/Bullet Guards)
                bool longFidelityOk = false;
                string longFidelityInfo = "";
                {
                    bool citeKept = !TextFilters.ShouldSkipPassage("of achieving defined goals.[1]", 90f, true) &&
                        !TextFilters.ShouldSkipPassage("and early neural networks.[2][a]", 90f, true);

                    var noteLines = new List<DetectedLine>
                    {
                        new DetectedLine("Local Garden Planting Records", new Rectangle(40, 100, 230, 17), 96),
                        new DetectedLine("Many gardeners' favourite method of keeping notes is to copy pages into another binder", new Rectangle(40, 125, 620, 15), 96),
                        new DetectedLine("with a date on its cover, if they're careful). This habit is very common because it is simple.", new Rectangle(40, 146, 610, 15), 96),
                        new DetectedLine("To deal with this mess, the group long ago started one shared book.", new Rectangle(40, 178, 520, 15), 96)
                    };
                    var gitMerged = TextFilters.FindPassages(noteLines, new List<TextPatch>(), true, Point.Empty);
                    bool subheadingKept = gitMerged.Count == 3 &&
                        gitMerged[0].Text == "Local Garden Planting Records" &&
                        gitMerged[1].Text.Contains("very common") &&
                        gitMerged[2].Text.StartsWith("To deal");

                    var reactBullets = new List<DetectedLine>
                    {
                        new DetectedLine("How to sort the seedlings and pots", new Rectangle(120, 300, 260, 15), 96),
                        new DetectedLine("How to react to frost and protect the seedbeds", new Rectangle(120, 323, 330, 15), 96),
                        new DetectedLine("How to share tools with a neighbour", new Rectangle(120, 346, 285, 15), 96)
                    };
                    var bulletMerged = TextFilters.FindPassages(reactBullets, new List<TextPatch>(), true, Point.Empty);
                    bool bulletsDistinct = bulletMerged.Count == 3;

                    // Verify real Bold H2 (22px) stays Bold while Regular body stays Regular
                    bool boldH2Ok = false;
                    using (var fBmp = new Bitmap(420, 100, PixelFormat.Format32bppRgb))
                    {
                        using (Graphics g = Graphics.FromImage(fBmp))
                        {
                            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                            g.Clear(Color.White);
                            using (var fBold = new Font("Segoe UI", 22f, FontStyle.Bold, GraphicsUnit.Pixel))
                            using (var fReg = new Font("Segoe UI", 16f, FontStyle.Regular, GraphicsUnit.Pixel))
                            using (var ink = new SolidBrush(Color.FromArgb(35, 39, 47)))
                            {
                                g.DrawString("You will learn", fBold, ink, 16, 10);
                                g.DrawString("Garden beds are made out of old planks.", fReg, ink, 16, 56);
                            }
                        }
                        TextStyle stH2 = TextStyleAnalyzer.AnalyzeSingle(fBmp, new Rectangle(14, 8, 220, 34), 1, false, "You will learn");
                        TextStyle stBody = TextStyleAnalyzer.AnalyzeSingle(fBmp, new Rectangle(14, 52, 360, 26), 1, false, "Garden beds are made out of old planks.");
                        boldH2Ok = stH2.IsBold && !stBody.IsBold && stH2.FontSizePx >= 19.0f && stBody.FontSizePx >= 13.5f;
                    }

                    longFidelityOk = citeKept && subheadingKept && bulletsDistinct && boldH2Ok;
                    longFidelityInfo = string.Format("cite={0}, subhead={1}(n={2}), bullets={3}/3, boldH2={4}",
                        citeKept, subheadingKept, gitMerged.Count, bulletMerged.Count, boldH2Ok);
                }
                check("Original-Style Fidelity & Long-Form Structure (Bold H2, Citations, Subhead/Bullets)",
                    longFidelityOk, longFidelityInfo);

                // v5.3.32 항만·토목 용어집: 이름표 숨기기 → 한글 용어 끼우기 → 조사 고치기, 통째 용어, 번역 기억 열쇠, AI 지시문
                {
                    Glossary.Load(appDirectory, tempDataDir);
                    int gCount = Glossary.Count;

                    ProtectedText gp = TranslationPipeline.PreprocessForEngine(
                        "A small change in the slope can affect the armor stones weight. Check the quay wall.", true);
                    bool gHidden = gp.Text.IndexOf("armor", StringComparison.OrdinalIgnoreCase) < 0 &&
                        gp.Tokens.Contains("피복석") && gp.Tokens.Contains("안벽");

                    // 번역기가 이름표 뒤에 받침과 안 맞는 조사를 붙인 경우를 흉내 낸다
                    string g1 = TranslationPipeline.PostprocessTranslation("LMTK0를 검토하십시오.", new List<string> { "수량산출" }, false, "Review the quantity takeoff.");
                    string g2 = TranslationPipeline.PostprocessTranslation("LMTK0는 바다 쪽에 더 두꺼운 LMTK1이 필요합니다.", new List<string> { "사석 마운드", "필터층" }, false, "x");
                    string g3 = TranslationPipeline.PostprocessTranslation("LMTK0 는 높다. LMTK1로 옮긴다.", new List<string> { "피복석", "안벽" }, false, "x");
                    string g4 = TranslationPipeline.PostprocessTranslation("LMTK0가 바뀌었다.", new List<string> { "파고" }, false, "x");
                    bool gParticles = g1 == "수량산출을 검토하십시오." &&
                        g2 == "사석 마운드는 바다 쪽에 더 두꺼운 필터층이 필요합니다." &&
                        g3 == "피복석은 높다. 안벽으로 옮긴다." &&
                        g4 == "파고가 바뀌었다.";

                    string gExact; string gNone;
                    bool gExactOk = Glossary.TryExact("Breakwater", out gExact) && gExact == "방파제" &&
                        !Glossary.TryExact("Save changes", out gNone);

                    bool gTagOk = Glossary.CacheTag("Wave height data from last winter").Length > 0 &&
                        Glossary.CacheTag("Restart the application to finish updating.").Length == 0;

                    string gHint = Glossary.BuildPromptHint(new[] { "Check the quay wall near the tide table." });
                    bool gHintOk = gHint.IndexOf("'quay wall' -> '안벽'", StringComparison.Ordinal) >= 0 &&
                        gHint.IndexOf("조석표", StringComparison.Ordinal) >= 0 &&
                        gHint.IndexOf("방파제", StringComparison.Ordinal) < 0;

                    // 실제 오프라인 번역기로 한 문장
                    string gLive = "(engine missing)";
                    bool gLiveOk = true;
                    if (File.Exists(Path.Combine(appDirectory, "engine", "translate.cjs")))
                    {
                        using (var geng = new OfflineEngine(Path.Combine(appDirectory, "engine"), tempDataDir))
                        {
                            const string gSrc = "A small change in the slope can affect the armor stone weight.";
                            geng.Prepare(false);
                            geng.Translate(new[] { gSrc }, true, CancellationToken.None);
                            gLiveOk = geng.TryGetCached(gSrc, out gLive) && gLive != null &&
                                gLive.IndexOf("피복석", StringComparison.Ordinal) >= 0 &&
                                gLive.IndexOf("갑옷", StringComparison.Ordinal) < 0;
                        }
                    }

                    // 이름표 빠짐 감지 + 띄어쓰기
                    bool gMissingOk = TranslationPipeline.HasMissingGlossaryToken("경사면의 변화는 무게에 영향을 줍니다.", new List<string> { "피복석" }) &&
                        !TranslationPipeline.HasMissingGlossaryToken("LMTK0 무게", new List<string> { "피복석" }) &&
                        !TranslationPipeline.HasMissingGlossaryToken("Ctrl+P 누르기", new List<string> { "Ctrl+P" });
                    string gSp = TranslationPipeline.PostprocessTranslation("콘크리트 블록은 7 일 동안 LMTK0을해야합니다.", new List<string> { "양생" }, false, "x");
                    bool gSpacingOk = gSp == "콘크리트 블록은 7일 동안 양생을 해야 합니다.";
                    gParticles = gParticles && gMissingOk && gSpacingOk;
                    g4 = g4 + " | " + gSp;

                    check("Harbor/Civil Glossary (Protect, Particle Fix, Exact, Cache Tag, AI Hint, Live Bergamot)",
                        gCount >= 80 && gHidden && gParticles && gExactOk && gTagOk && gHintOk && gLiveOk,
                        string.Format("terms={0}, hidden={1}, particles={2} [{3} | {4} | {5} | {6}], exact={7}, tag={8}, hint={9}, live='{10}'",
                            gCount, gHidden, gParticles, g1, g2, g3, g4, gExactOk, gTagOk, gHintOk, gLive));
                }

                // v5.3.32 한글 화면 오인식 거르기: 엉터리는 거르고 진짜 영어는 남긴다
                {
                    string[] misread =
                    {
                        "SAVIZE ABS BAA Ag", "So AS S AOD HA A7I", "7AAl BB Cl Sala Ba", "Sa SIO| To] MBA A7t AW SB + Roig.",
                        "RQ. AM FOB AM Ae", "At BSIH FSIS v", "AD De eet Ae"
                    };
                    string[] realEnglish =
                    {
                        "Remote Control", "Google Docs", "Save changes", "© This Computer ~", "FIRST STEPS", "TERMS OF SERVICE",
                        "Delete 3 file(s)", "Import/Export", "Windows 11 Pro", "Mr Smith", "120 points by alice 2 hours ago",
                        "The quay wall was inspected.", "iPhone 15 Pro Max", "USB-C port"
                    };
                    int caught = misread.Count(m => TextFilters.ShouldSkipPassage(m, 70f, true));
                    int kept = realEnglish.Count(e => !TextFilters.ShouldSkipPassage(e, 70f, true));
                    bool uiaKept = !TextFilters.ShouldSkipPassage("SAVIZE ABS BAA Ag", 98f, true); // UIA 글자는 거르지 않음
                    check("Hangul-Misread OCR Garbage Filter (garbage dropped, real English kept)",
                        caught == misread.Length && kept == realEnglish.Length && uiaKept,
                        string.Format("caught={0}/{1}, kept={2}/{3}, uiaKept={4}", caught, misread.Length, kept, realEnglish.Length, uiaKept));
                }

                // v5.3.32 글자 없는 아이콘 버튼(숨은 이름표만 있음)은 한글로 덮지 않고, 글자가 보이는 버튼은 그대로 번역
                {
                    using (var iconBmp = new Bitmap(320, 60, PixelFormat.Format32bppRgb))
                    {
                        using (Graphics g = Graphics.FromImage(iconBmp))
                        using (var pen = new Pen(Color.FromArgb(60, 60, 70), 2.5f))
                        using (var font = new Font("Segoe UI", 9f))
                        using (var ink = new SolidBrush(Color.FromArgb(30, 30, 30)))
                        {
                            g.Clear(Color.White);
                            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                            g.DrawEllipse(pen, 14, 14, 16, 16);                 // 톱니바퀴 아이콘 대신 동그라미 (0..44 칸)
                            g.DrawString("Settings", font, ink, 80, 18);        // 글자 버튼 (70..170 칸)
                            g.DrawString("Export", font, ink, 200, 18);         // 작은 글자 버튼 (190..260 칸)
                        }
                        var iconOnly = new DetectedLine("Settings", new Rectangle(2, 2, 40, 40), 98f, 1, true, true);
                        var textBtn = new DetectedLine("Settings", new Rectangle(70, 10, 100, 34), 98f, 1, true, true);
                        var smallBtn = new DetectedLine("Export", new Rectangle(190, 12, 70, 30), 98f, 1, true, true);
                        bool iconSkipped = LocalTranslator.LooksLikeIconOnly(iconBmp, iconOnly);
                        bool textKept = !LocalTranslator.LooksLikeIconOnly(iconBmp, textBtn) && !LocalTranslator.LooksLikeIconOnly(iconBmp, smallBtn);
                        List<DetectedLine> mergedIcons = LocalTranslator.MergeDetections(iconBmp, new List<DetectedLine>(), null,
                            new List<DetectedLine> { iconOnly, textBtn });
                        bool mergeOk = mergedIcons.Count == 1 && mergedIcons[0].Area.X == 70;
                        check("Icon-Only Buttons Not Covered (hidden UIA name), Text Buttons Kept",
                            iconSkipped && textKept && mergeOk,
                            string.Format("iconSkipped={0}, textKept={1}, merged={2}", iconSkipped, textKept, mergedIcons.Count));
                    }
                }

// v5.3.32 OCR line cleanup: strip icon fragments at line start, space out "A"/"I" stuck to the next word, leave compound words alone
                {
                    OcrTextFixer.Init(Path.Combine(appDirectory, "engine"));
                    int vocabCount = OcrTextFixer.VocabCount;
                    string f1 = OcrTextFixer.Fix("4Novana, Streamfield, etc. are examples");
                    string f2 = OcrTextFixer.Fix("Ageneral overview of the garden");
                    string f3 = OcrTextFixer.Fix("“An introduction to gardening");
                    bool fixedOk = f1 == "Novana, Streamfield, etc. are examples" &&
                        f2 == "A general overview of the garden" &&
                        f3 == "An introduction to gardening";
                    string[] keep = { "Logout", "Sidebar", "Breakpoints", "Iframe", "Irate", "4 Ways to improve your code",
                        "4K video at 60fps", "“Hello” she said", "points by leafyteapotclub 13 hours ago", "(thequietlantern.example)" };
                    int kept = keep.Count(k => OcrTextFixer.Fix(k) == k);
                    check("OCR Line Cleanup (Leading Icon Glyph, Stuck A/I Word, Compounds Kept)",
                        vocabCount > 10000 && fixedOk && kept == keep.Length,
                        string.Format("vocab={0}, fixed=[{1} | {2} | {3}], kept={4}/{5}", vocabCount, f1, f2, f3, kept, keep.Length));
                }

                // v5.3.32 문단 묶기(마지막 줄·글머리표)·짧은 이름표 조사·숫자 범위·진행 단계 알림
                {
                    var paraLines = new List<DetectedLine>
                    {
                        new DetectedLine("The cross section of the garden wall shall be drawn again so that every stone layer can be counted and the", new Rectangle(478, 159, 964, 19), 96f),
                        new DetectedLine("number of bricks can be estimated, because the", new Rectangle(478, 182, 964, 20), 95f),
                        new DetectedLine("price of one layer usually depends on the price of the others.", new Rectangle(478, 202, 480, 27), 96f),
                        new DetectedLine("©", new Rectangle(350, 300, 11, 11), 82f),
                        new DetectedLine("Check that the paper size is large enough to show the smallest flower beds.", new Rectangle(368, 296, 634, 22), 96f),
                        new DetectedLine("©", new Rectangle(350, 326, 11, 12), 79f),
                        new DetectedLine("Confirm that the scale matches the drawing board you want to use today.", new Rectangle(368, 322, 526, 21), 96f),
                        new DetectedLine("Wider paragraph line in the same column used only to set the column width for testing.", new Rectangle(330, 380, 965, 20), 96f)
                    };
                    List<DetectedLine> paras = TextFilters.FindPassages(paraLines, new List<TextPatch>(), true, Point.Empty);
                    bool paraMerged = paras.Any(p => p.LineCount == 3 && p.Text.StartsWith("The cross section") && p.Text.EndsWith("the others."));
                    bool bulletsSplit = paras.Count(p => p.Text.StartsWith("Check that") || p.Text.StartsWith("Confirm that")) == 2 &&
                        !paras.Any(p => p.Text.StartsWith("Check that") && p.Text.Contains("Confirm"));
                    string label = TranslationPipeline.PostprocessTranslation("4.2 피복층은", null, false, "4.2 Armour Layer");
                    string sentence = TranslationPipeline.PostprocessTranslation("파고는 높다.", null, false, "The wave height is high.");
                    string range;
                    bool rangeOk = TranslationPipeline.TryTranslateDynamicTemplate("1.5 to 2.0", out range) && range == "1.5~2.0";
                    bool labelOk = label == "4.2 피복층" && sentence == "파고는 높다.";

                    var steps = new List<string>();
                    bool stepsOk = false;
                    using (var stepTr = new LocalTranslator(appDirectory, tempDataDir))
                    {
                        stepTr.StepChanged += (s2, st) => { lock (steps) steps.Add((s2 ? "2:" : "1:") + st); };
                        using (var sbmp = new Bitmap(640, 120, PixelFormat.Format32bppRgb))
                        {
                            using (Graphics g = Graphics.FromImage(sbmp))
                            using (var f = new Font("Segoe UI", 14f, GraphicsUnit.Pixel))
                            {
                                g.Clear(Color.White);
                                g.DrawString("Check the anchor chain length before the crane arrives.", f, Brushes.Black, 10, 40);
                            }
                            var sopt = new TranslationOptions { UseOfflineEngine = true, SkipCodeAndKorean = true, Backend = new BackendConfig() };
                            stepTr.Translate((Bitmap)sbmp.Clone(), sopt, 1, null, CancellationToken.None);
                        }
                        stepsOk = steps.Count >= 2 && steps[0] == "1:" + LocalTranslator.StepReading &&
                            steps.Contains("1:" + LocalTranslator.StepFitting);
                    }

                    check("Readable Layout (Paragraph Last Line, Bullets, Label Particle, Number Range) & Progress Steps",
                        paraMerged && bulletsSplit && labelOk && rangeOk && stepsOk,
                        string.Format("para={0}, bullets={1}, label=[{2}|{3}], range={4}, steps=[{5}]",
                            paraMerged, bulletsSplit, label, sentence, range, string.Join(">", steps)));
                }

                // v5.3.32 키·토큰 암호화 저장 + 업데이트 안전장치 + 자식 프로그램 시간 제한
                {
                    string sealedKey = SecretStore.Protect("sk-test-1234");
                    bool sealedOk = SecretStore.IsProtected(sealedKey) && sealedKey.IndexOf("sk-test", StringComparison.Ordinal) < 0 &&
                        SecretStore.Unprotect(sealedKey) == "sk-test-1234" && SecretStore.Unprotect("legacy-plain") == "legacy-plain" &&
                        SecretStore.Unprotect("dpapi:AAAA") == "";
                    string secPath = Path.Combine(tempDataDir, "secret_settings.txt");
                    var secCfg = new Settings { GeminiApiKey = "gm-key-1", GitHubToken = "ghp_testtoken" };
                    secCfg.Save(secPath);
                    string secRaw = File.ReadAllText(secPath, Encoding.UTF8);
                    Settings secLoaded = Settings.Load(secPath);
                    bool fileOk = secRaw.IndexOf("gm-key-1", StringComparison.Ordinal) < 0 && secRaw.IndexOf("ghp_testtoken", StringComparison.Ordinal) < 0 &&
                        secLoaded.GeminiApiKey == "gm-key-1" && secLoaded.GitHubToken == "ghp_testtoken";

                    string script = UpdateManager.BuildApplyScript(4242, @"C:\t\u.zip", @"C:\t\stage", @"C:\Lumi app");
                    bool scriptOk = script.IndexOf("backup", StringComparison.Ordinal) >= 0 &&
                        script.IndexOf("Lumi.exe 가 없음", StringComparison.Ordinal) >= 0 &&
                        script.IndexOf("user-glossary.tsv", StringComparison.Ordinal) >= 0 &&
                        script.IndexOf("$parentPid = 4242", StringComparison.Ordinal) >= 0;

                    var swTo = Stopwatch.StartNew();
                    string toOut;
                    using (var slow = Process.Start(new ProcessStartInfo
                    {
                        FileName = "powershell.exe",
                        Arguments = "-NoProfile -Command \"Start-Sleep -Seconds 20\"",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true
                    }))
                    {
                        toOut = ProcessTimeout.ReadStdout(slow, 1500);
                    }
                    swTo.Stop();
                    bool timeoutOk = swTo.ElapsedMilliseconds < 6000 && toOut == "";

                    check("Secrets Encrypted at Rest, Safe Update Script & Child Process Timeout",
                        sealedOk && fileOk && scriptOk && timeoutOk,
                        string.Format("sealed={0}, file={1}, script={2}, timeout={3}({4}ms)", sealedOk, fileOk, scriptOk, timeoutOk, swTo.ElapsedMilliseconds));
                }

                // v5.3.33 단축키 맞바꿈(영역 Ctrl+Win+Z · 원문 Ctrl+Win+X) + 옛 기본 설정만 한 번 옮기기
                {
                    var fresh = new Settings();
                    bool defaultsOk = fresh.CaptureModifiers == ModifierCombo.CtrlWin && fresh.CaptureKey == Keys.Z &&
                        fresh.PeekModifiers == ModifierCombo.CtrlWin && fresh.PeekKey == Keys.X;

                    string oldPath = Path.Combine(tempDataDir, "old_hotkeys.txt");
                    File.WriteAllLines(oldPath, new[] { "version=win-v5", "peekModifiers=CtrlWin", "peekKey=Z", "captureModifiers=CtrlWin", "captureKey=X" }, Encoding.UTF8);
                    Settings oldLoaded = Settings.Load(oldPath);
                    bool migratedOk = oldLoaded.CaptureKey == Keys.Z && oldLoaded.PeekKey == Keys.X;

                    string customPath = Path.Combine(tempDataDir, "custom_hotkeys.txt");
                    File.WriteAllLines(customPath, new[] { "version=win-v5", "peekModifiers=CtrlWin", "peekKey=Z", "captureModifiers=CtrlShift", "captureKey=R" }, Encoding.UTF8);
                    Settings customLoaded = Settings.Load(customPath);
                    bool customKeptOk = customLoaded.CaptureModifiers == ModifierCombo.CtrlShift && customLoaded.CaptureKey == Keys.R && customLoaded.PeekKey == Keys.Z;

                    // 새 배치로 저장된 뒤 사용자가 일부러 X/Z 로 되돌린 설정은 다시 바꾸지 않는다
                    string againPath = Path.Combine(tempDataDir, "again_hotkeys.txt");
                    var again = new Settings { CaptureKey = Keys.X, PeekKey = Keys.Z };
                    again.Save(againPath);
                    Settings againLoaded = Settings.Load(againPath);
                    bool userChoiceOk = againLoaded.CaptureKey == Keys.X && againLoaded.PeekKey == Keys.Z;

                    check("Hotkey Swap (Region Ctrl+Win+Z, Peek Ctrl+Win+X) & One-Time Migration of Old Defaults",
                        defaultsOk && migratedOk && customKeptOk && userChoiceOk,
                        string.Format("defaults={0}, migrated={1}, customKept={2}, userChoiceKept={3}", defaultsOk, migratedOk, customKeptOk, userChoiceOk));
                }

                // v5.3.33 영역 도구 막대 [이동] 단추 자리(코드 설명 위치 단추 오른쪽) + 엔진 점수표·스타일 설명
                {
                    bool toolbarOk;
                    string tbDetail;
                    using (var tb = new RegionToolbarWindow(null, null, null))
                    {
                        var region = new Rectangle(400, 300, 700, 400);
                        tb.UpdateForRegion(region, false, ExplainDockPreference.Auto, null);
                        Rectangle moveOff = tb.MoveButtonBounds;
                        bool offOk = moveOff.Left > tb.ExplainButtonBounds.Right && tb.DockButtonBounds.IsEmpty;
                        tb.UpdateForRegion(region, true, ExplainDockPreference.Auto, null);
                        Rectangle moveOn = tb.MoveButtonBounds;
                        Rectangle dock = tb.DockButtonBounds;
                        bool onOk = !dock.IsEmpty && moveOn.Left >= dock.Right && moveOn.Top == dock.Top;
                        tb.SetMoveActive(true);
                        bool activeOk = tb.MoveActive && tb.MoveButtonLabel == "이동 끝";
                        tb.SetMoveActive(false);
                        activeOk = activeOk && !tb.MoveActive && tb.MoveButtonLabel == "이동";

                        // v5.3.42 누른 채 끌기: 4px 안 = 클릭(끌기 아님), 넘으면 끌기 시작·움직인 만큼 알림·떼면 끝, 끈 뒤 클릭은 버림
                        int startedN = 0, endedN = 0; Size lastDelta = Size.Empty;
                        tb.MoveDragStarted += delegate { startedN++; };
                        tb.MoveDragged += delegate(Size d) { lastDelta = d; };
                        tb.MoveDragEnded += delegate { endedN++; };
                        tb.MoveButtonPress(new Point(500, 280));
                        tb.MoveButtonDrag(new Point(502, 281));
                        tb.MoveButtonRelease();
                        bool clickOk = startedN == 0 && endedN == 0 && !tb.MoveClickSuppressed;
                        tb.MoveButtonPress(new Point(500, 280));
                        tb.MoveButtonDrag(new Point(530, 260));
                        tb.MoveButtonDrag(new Point(580, 330));
                        bool midOk = tb.MoveDragging && startedN == 1 && lastDelta == new Size(80, 50);
                        tb.MoveButtonRelease();
                        bool dragOk = midOk && endedN == 1 && !tb.MoveDragging && tb.MoveClickSuppressed;
                        tb.MoveButtonPress(new Point(10, 10)); // 다음 누름에서는 클릭이 다시 살아남
                        tb.MoveButtonRelease();
                        dragOk = dragOk && !tb.MoveClickSuppressed;

                        // 영역 창: 끌기 시작 자리에서 (dx, dy) 만큼 옮기고, 끝내면 새 자리를 알림
                        Rectangle committed = Rectangle.Empty;
                        bool boxOk;
                        using (var ovm = new OverlayWindow())
                        {
                            ovm.RegionBoundsCommitted += delegate(Rectangle r) { committed = r; };
                            ovm.ShowRegionFrame(region, 90);
                            Application.DoEvents();
                            bool began = ovm.BeginButtonRegionEdit();
                            ovm.BeginButtonDrag();
                            ovm.ButtonDragBy(30, -20);
                            ovm.ButtonDragBy(80, 50); // 늘 '끌기 시작 자리' 기준
                            Rectangle during = ovm.Bounds;
                            ovm.EndButtonRegionEdit(true);
                            Rectangle want = new Rectangle(region.X + 80, region.Y + 50, region.Width, region.Height);
                            boxOk = began && during == want && committed == want && !ovm.IsButtonRegionEditing;
                            ovm.Close();
                        }
                        toolbarOk = offOk && onOk && activeOk && clickOk && dragOk && boxOk;
                        tbDetail = string.Format("off={0}, rightOfDock={1}, toggle={2}, shortClick={3}, pressDrag={4}, boxMoved={5} ({6})",
                            offOk, onOk, activeOk, clickOk, dragOk, boxOk, committed);
                    }

                    bool starsOk = EngineScores.Stars(3) == "★★★☆☆" && EngineScores.OcrSpeedStars(0.57) == 4 &&
                        EngineScores.OcrAccuracyStars(98.8) == 5 && EngineScores.TranslateSpeedStars(2.8) == 3 &&
                        EngineScores.TranslateAccuracyStars(28) == 1 && EngineScores.TranslateAccuracyStars(5) == 4;
                    EngineScore berg = EngineScores.ForBackend(TranslationBackendMode.OfflineBergamot, false);
                    EngineScore argos = EngineScores.ForBackend(TranslationBackendMode.ArgosLocal, false);
                    EngineScore claude = EngineScores.ForBackend(TranslationBackendMode.ClaudeApi, false);
                    bool scoresOk = berg.Measured && berg.Accuracy > argos.Accuracy && argos.Speed > berg.Speed &&
                        claude.External && !claude.Measured && EngineScores.Badge(claude).Contains("PC 밖") &&
                        EngineScores.Badge(berg).StartsWith("속도 ") && EngineScores.ForOcr(OcrEngineMode.TesseractBuiltIn).Detail.Contains("실측");
                    bool styleOk = true;
                    foreach (OverlayStyleMode m in new[] { OverlayStyleMode.HarmonizedOriginal, OverlayStyleMode.UnifiedReading, OverlayStyleMode.StrictOriginal })
                    {
                        StyleInfo si = EngineScores.ForStyle(m);
                        styleOk = styleOk && !string.IsNullOrEmpty(si.Name) && !string.IsNullOrEmpty(si.Good) && !string.IsNullOrEmpty(si.Bad) && !string.IsNullOrEmpty(si.When);
                    }
                    check("Region Toolbar Move Button & Engine Score Stars / Style Pros-Cons",
                        toolbarOk && starsOk && scoresOk && styleOk,
                        string.Format("{0}, stars={1}, scores={2}, style={3}", tbDetail, starsOk, scoresOk, styleOk));
                }

                // v5.3.37 흐린·작은 줄만 다시 읽기: 바꿀지 판단(확신도·글자 수·숫자), 진하게 키운 조각 만들기, 설정 저장
                {
                    bool betterOk = WeakLineReader.Better("Viewsource", 60f, "View source", 88f) &&
                        !WeakLineReader.Better("Viewsource", 60f, "View source", 62f) &&
                        !WeakLineReader.Better("50,000 tons", 70f, "1,000 tons", 85f) &&
                        WeakLineReader.Better("4za2 4242", 50f, "4242 4242", 95f) &&
                        !WeakLineReader.Better("Main Tasks", 60f, "M", 90f);
                    bool prepOk;
                    using (var gray = new Bitmap(200, 30, PixelFormat.Format32bppRgb))
                    {
                        using (Graphics g = Graphics.FromImage(gray))
                        {
                            g.Clear(Color.FromArgb(250, 250, 250));
                            using (var f = new Font("Segoe UI", 9f))
                            using (var b = new SolidBrush(Color.FromArgb(170, 170, 170)))
                                g.DrawString("3 hrs ago", f, b, 4, 8);
                        }
                        using (Bitmap prep = WeakLineReader.PrepareLine(gray, new Rectangle(0, 0, 200, 30), 3.0))
                        {
                            int minLum = 255;
                            if (prep != null)
                                for (int y = 0; y < prep.Height; y += 2)
                                    for (int x = 0; x < prep.Width; x += 2) minLum = Math.Min(minLum, prep.GetPixel(x, y).R);
                            prepOk = prep != null && prep.Width == 200 * 3 + 20 && minLum < 60;
                        }
                    }
                    string rrPath = Path.Combine(tempDataDir, "reread.txt");
                    new Settings { RereadWeakLines = false, RereadWithPaddle = true }.Save(rrPath);
                    Settings rr = Settings.Load(rrPath);
                    var rrDefault = new Settings();
                    bool settingOk = !rr.RereadWeakLines && rr.RereadWithPaddle && rrDefault.RereadWeakLines && !rrDefault.RereadWithPaddle;
                    check("Weak/Small Line Re-read (accept rule, contrast+upscale crop, settings)",
                        betterOk && prepOk && settingOk,
                        string.Format("better={0}, prep={1}, setting={2}", betterOk, prepOk, settingOk));
                }

                // v5.3.39 다시 읽기·색 단추 다시 읽기를 Tesseract 엔진 여러 개로 나눠 읽기:
                //  엔진 1개(예전 방식)로 읽은 결과와 줄 수·글자·자리·확신도가 모두 같은지, 자동 개수 규칙, 설정 저장
                {
                    int keepBudget = WeakLineReader.BudgetMs;
                    bool keepEnabled = WeakLineReader.Enabled, keepPaddle = WeakLineReader.UsePaddle, keepFill = WeakLineReader.FillBudget;
                    bool sameOk = false, enginesOk = false, readyOk = false, buttonsOk = false, budgetOk = false;
                    int triedOne = 0, triedMany = 0, engOne = 0, engMany = 0, btnOne = 0, btnMany = 0, lineCount = 0, wantEngines = 0;
                    int triedTight = 0, triedTightFill = 0; long wallTight = 0, workTight = 0;
                    try
                    {
                        WeakLineReader.Enabled = true; WeakLineReader.UsePaddle = false;
                        WeakLineReader.BudgetMs = 1000000; // 시간 제한 없이: 두 방식이 같은 줄을 다시 읽게
                        using (var prTr = new LocalTranslator(appDirectory, tempDataDir))
                        using (Bitmap shot = RenderParallelRereadCanvas())
                        {
                            prTr.SetOcrWorkers(1);
                            List<DetectedLine> one = prTr.ReadLinesForTest(shot, true);
                            triedOne = WeakLineReader.LastTried; engOne = WeakLineReader.LastEngines; btnOne = LocalTranslator.LastButtonEngines;
                            prTr.SetOcrWorkers(3);
                            wantEngines = prTr.OcrWorkerCount;
                            readyOk = wantEngines <= 1 || prTr.WaitRereadHelpers(false, 30000);
                            List<DetectedLine> many = prTr.ReadLinesForTest(shot, true);
                            triedMany = WeakLineReader.LastTried; engMany = WeakLineReader.LastEngines; btnMany = LocalTranslator.LastButtonEngines;
                            lineCount = one.Count;
                            sameOk = one.Count == many.Count && one.Count >= 10;
                            for (int i = 0; sameOk && i < one.Count; i++)
                                sameOk = one[i].Text == many[i].Text && one[i].Area == many[i].Area && one[i].Confidence == many[i].Confidence;
                            enginesOk = triedOne >= 4 && triedMany == triedOne && engOne == 1 && btnOne == 0 && engMany == wantEngines;
                            buttonsOk = wantEngines <= 1 || btnMany >= 2;

                            // 시간 예산: 기본(FillBudget 끔)은 줄별 시간 합으로 따져 예전처럼 일찍 멈추고, 켜면 흐른 시간으로 따져 더 읽는다.
                            // 예산을 아주 작게 주면 기본은 일부 줄만, 켜면 그보다 같거나 많이 읽어야 한다.
                            // 예산 누계(LastWorkMs)는 줄별 시간 합이라 흐른 시간(LastMs)보다 크거나 같다.
                            WeakLineReader.BudgetMs = 13; // Refine 은 남은 예산이 10ms 이하면 아예 읽지 않으므로 그보다 조금 크게
                            WeakLineReader.FillBudget = false;
                            prTr.ReadLinesForTest(shot, false);
                            triedTight = WeakLineReader.LastTried; wallTight = WeakLineReader.LastMs; workTight = WeakLineReader.LastWorkMs;
                            WeakLineReader.FillBudget = true;
                            prTr.ReadLinesForTest(shot, false);
                            triedTightFill = WeakLineReader.LastTried;
                            // 규칙 자체: 100ms 짜리 줄 4개·예산 220ms → 예전처럼 3줄(200ms 에서 셋째 줄을 시작하고 300ms 에서 멈춤)
                            bool prefixOk = WeakLineReader.BudgetPrefix(0, new double[] { 100, 100, 100, 100 }, 220) == 3 &&
                                WeakLineReader.BudgetPrefix(5, new double[] { 50, 50, 50 }, 40) == 1 &&
                                WeakLineReader.BudgetPrefix(0, new double[] { 10, 10, 10 }, 220) == 3 &&
                                WeakLineReader.BudgetPrefix(300, new double[] { 10 }, 220) == 0;
                            budgetOk = prefixOk && (wantEngines <= 1 || (triedTight >= 1 && triedTight <= triedOne && triedTightFill >= triedTight && workTight + 1 >= wallTight));
                        }
                    }
                    finally { WeakLineReader.BudgetMs = keepBudget; WeakLineReader.Enabled = keepEnabled; WeakLineReader.UsePaddle = keepPaddle; WeakLineReader.FillBudget = keepFill; }
                    bool autoOk = LocalTranslator.AutoOcrWorkers(8, 28000) == 4 && LocalTranslator.AutoOcrWorkers(16, 64000) == 4 &&
                        LocalTranslator.AutoOcrWorkers(4, 16000) == 2 && LocalTranslator.AutoOcrWorkers(2, 16000) == 1 && LocalTranslator.AutoOcrWorkers(8, 6000) == 2;
                    // 도우미 스레드 코어 나누기: 주 스레드가 도는 코어는 빼고, 남은 물리 코어를 도우미 수만큼 돌아가며 나눔
                    var pinCores = new List<long> { 0x3L, 0xCL, 0x30L, 0xC0L };
                    long[] pin3 = OcrCorePin.PickMasks(3, pinCores, 0x1L, 0xFFL);
                    long[] pin2 = OcrCorePin.PickMasks(2, pinCores, 0x10L, 0xFFL);
                    bool pinOk = pin3 != null && pin3[0] == 0xCL && pin3[1] == 0x30L && pin3[2] == 0xC0L &&
                        pin2 != null && pin2[0] == (0x3L | 0xC0L) && pin2[1] == 0xCL &&
                        OcrCorePin.PickMasks(4, pinCores, 0x1L, 0xFFL) == null &&   // 남는 코어가 모자라면 손대지 않음
                        OcrCorePin.PickMasks(3, pinCores, 0x1L, 0x3FL) == null &&   // 루미가 못 쓰는 코어는 빼고 셈
                        OcrCorePin.PickMasks(0, pinCores, 0x1L, 0xFFL) == null;
                    autoOk = autoOk && pinOk;
                    string owPath = Path.Combine(tempDataDir, "ocrworkers.txt");
                    new Settings { OcrWorkers = 3, RereadFillBudget = true }.Save(owPath);
                    Settings owLoaded = Settings.Load(owPath);
                    bool owSettingOk = owLoaded.OcrWorkers == 3 && owLoaded.RereadFillBudget && new Settings().OcrWorkers == 0 && !new Settings().RereadFillBudget &&
                        new Settings { OcrWorkers = 2, RereadFillBudget = true }.Clone().OcrWorkers == 2 && new Settings { RereadFillBudget = true }.Clone().RereadFillBudget;
                    check("Parallel Re-read & Button Re-read (same lines as single engine, work-time budget, auto count, setting)",
                        sameOk && enginesOk && readyOk && buttonsOk && budgetOk && autoOk && owSettingOk,
                        string.Format("lines={0}, same={1}, reread tried {2}/{3}, engines {4}->{5} (want {6}), button engines {7}->{8}, helpersReady={9}, tight budget tried {12} (fill {13}), wall {14}ms <= work {15}ms, auto={10}, setting={11}",
                            lineCount, sameOk, triedOne, triedMany, engOne, engMany, wantEngines, btnOne, btnMany, readyOk, autoOk, owSettingOk, triedTight, triedTightFill, wallTight, workTight));
                }

                // v5.3.40 정밀 읽기(두 엔진 맞춰 보기): 글자 단위 맞추기, 고르는 규칙, 통째 바꾸기·놓친 줄 채우기, 기호 낱말 잇기, 설정, 끄면 손대지 않음
                {
                    OcrTextFixer.Init(Path.Combine(appDirectory, "engine"));
                    OcrWords.Init(appDirectory, tempDataDir);
                    // 1) 글자 단위 맞추기: 다른 낱말만 조각으로 나오고, 한쪽에서 끊긴 낱말은 한 조각으로 묶인다
                    List<PreciseReader.Unit> u1 = PreciseReader.AlignUnits("88 points by mapleotter 13 hours ago | 3 cornments", "88 points by mapleotter 13 hours ago | 3 comments");
                    List<PreciseReader.Unit> u1diff = u1.Where(u => u.A != u.B).ToList();
                    List<PreciseReader.Unit> u2 = PreciseReader.AlignUnits("mail jenny. rosen@example.com now", "mail jenny.rosen@example.com now");
                    List<PreciseReader.Unit> u2diff = u2.Where(u => u.A != u.B).ToList();
                    bool alignOk = u1diff.Count == 1 && u1diff[0].A == "cornments" && u1diff[0].B == "comments" &&
                        u2diff.Count == 1 && u2diff[0].A == "jenny. rosen@example.com" && u2diff[0].B == "jenny.rosen@example.com" &&
                        PreciseReader.Project(u1, u1diff[0].AStart, u1diff[0].AEnd) == "comments";
                    // 2) 고르는 규칙
                    string why;
                    bool decideOk =
                        PreciseReader.Decide("cornments", "comments", "comments", null, false, 95f, out why) == "comments" &&          // 계열이 다른 둘이 같게 읽음
                        PreciseReader.Decide("comments", "cornments", "comments", null, false, 95f, out why) == "comments" &&          // 다시 읽어도 처음과 같음 → 그대로
                        PreciseReader.Decide("50,000", "1,000", null, null, false, 99f, out why) == "50,000" &&                        // 숫자는 다시 읽어 확인되지 않으면 그대로
                        PreciseReader.Decide("50,000", "1,000", "1,000", null, false, 99f, out why) == "1,000" &&
                        PreciseReader.Decide("wikipedia", "Wikipedia", null, null, true, 95f, out why) == "Wikipedia" &&               // 대소문자만 다름 → Tesseract 쪽
                        PreciseReader.Decide("Wikipedia", "wikipedia", null, null, false, 95f, out why) == "Wikipedia" &&
                        PreciseReader.Decide("Al", "AI", null, null, false, 95f, out why) == "AI" &&                                   // I/l 만 다름 → 사전에 있는 쪽
                        PreciseReader.Decide("goals.", "goals", null, null, false, 95f, out why) == "goals." &&                        // 문장부호만 다름 → 그대로
                        PreciseReader.Decide("forums.atariage.com", "forums.", null, null, true, 96f, out why) == "forums.atariage.com" && // 잘린 쪽으로는 안 바꿈
                        PreciseReader.Decide("", "comments", null, null, false, 95f, out why) == "comments" &&                         // 빠뜨린 낱말(사전에 있음) 끼워 넣기
                        PreciseReader.Decide("", "xq", null, null, false, 95f, out why) == "" &&
                        // PP-OCR 모드: Tesseract 두 번(처음·고정밀)이 같게 읽었고 PP-OCR 것이 사전에 없을 때만 바꿈
                        PreciseReader.Decide("cornments", "comments", "comments", null, true, 95f, out why) == "comments" &&
                        PreciseReader.Decide("cornments", "comments", "cornrnents", null, true, 95f, out why) == "cornments" &&
                        PreciseReader.Decide("cornments", "comments", null, null, true, 95f, out why) == "cornments" &&
                        PreciseReader.Decide("through", "though", "though", null, true, 95f, out why) == "through" &&
                        PreciseReader.Decide("mapleowl", "mapleow!", "mapleow!", null, true, 95f, out why) == "mapleowl";            // l ↔ ! 는 PP-OCR 쪽
                    // 3) 기호 낱말 잇기(뚜렷한 꼴만)
                    bool joinOk = PreciseReader.JoinSymbolWords("mail jenny.rosen@ example.com now") == "mail jenny.rosen@example.com now" &&
                        PreciseReader.JoinSymbolWords("jenny. rosen@example.com") == "jenny.rosen@example.com" &&
                        PreciseReader.JoinSymbolWords("Image-Text-to- Text models") == "Image-Text-to-Text models" &&
                        PreciseReader.JoinSymbolWords("(github.com/ exampleowner)") == "(github.com/exampleowner)" &&
                        PreciseReader.JoinSymbolWords("pre- and post-processing") == "pre- and post-processing" &&
                        PreciseReader.JoinSymbolWords("read a/ b or c - d") == "read a/ b or c - d" &&
                        PreciseReader.JoinSymbolWords("ask us @ noon") == "ask us @ noon";
                    // 4) 줄 맞추기: 뭉개진 줄은 통째로 바꾸고, 놓친 줄은 채우고, 낱말 하나만 다른 줄은 그 낱말만 고친다
                    bool mergeOk = false; int mergedCount = 0; string mergedDetail = "";
                    using (var blank = new Bitmap(800, 300, System.Drawing.Imaging.PixelFormat.Format32bppRgb))
                    {
                        var baseLines = new List<DetectedLine>
                        {
                            new DetectedLine("g Bella's next ga", new Rectangle(250, 94, 115, 24), 85f),
                            new DetectedLine("The quick brown fox jumps", new Rectangle(20, 20, 300, 20), 95f),
                            new DetectedLine("Open the settings rnenu", new Rectangle(20, 150, 260, 20), 88f),
                            new DetectedLine("Total 1,250 tons", new Rectangle(20, 200, 200, 20), 90f)
                        };
                        var otherLines = new List<DetectedLine>
                        {
                            new DetectedLine("3. Repainting Bella's next garden bench (example.org)", new Rectangle(154, 94, 338, 22), 97f),
                            new DetectedLine("The quick brown fox jumps", new Rectangle(18, 19, 304, 22), 99f),
                            new DetectedLine("Open the settings menu", new Rectangle(18, 149, 262, 22), 99f),
                            new DetectedLine("Total 1,280 tons", new Rectangle(18, 199, 204, 22), 99f),
                            new DetectedLine("Download the latest version", new Rectangle(400, 250, 300, 20), 98f),
                            new DetectedLine("xq zv", new Rectangle(600, 20, 60, 20), 99f)
                        };
                        List<DetectedLine> merged = PreciseReader.Merge(blank, new Rectangle(0, 0, 800, 300), baseLines, otherLines, false, null, null, null, CancellationToken.None);
                        mergedCount = merged.Count;
                        mergedDetail = string.Join(" / ", merged.Select(l => l.Text));
                        mergeOk = merged.Count == 5 &&
                            merged.Any(l => l.Text == "3. Repainting Bella's next garden bench (example.org)") && !merged.Any(l => l.Text.StartsWith("g Bella")) &&
                            merged.Any(l => l.Text == "The quick brown fox jumps") &&
                            merged.Any(l => l.Text == "Open the settings menu" && l.Area == new Rectangle(20, 150, 260, 20)) &&  // 낱말만 고치고 줄 자리는 그대로
                            merged.Any(l => l.Text == "Total 1,250 tons") &&                                                 // 숫자는 확인 없이 안 바꿈
                            merged.Any(l => l.Text == "Download the latest version") && !merged.Any(l => l.Text == "xq zv"); // 사전에 없는 줄은 안 채움
                    }
                    // 5) 설정: 기본값, 저장·읽기·복사, 창에서 다시 저장해도 남음
                    string prPath = Path.Combine(tempDataDir, "preciseread.txt");
                    new Settings { PreciseRead = !Settings.DefaultPreciseRead, BestOcrStage2 = true }.Save(prPath);
                    Settings prLoaded = Settings.Load(prPath);
                    bool prSettingOk = new Settings().PreciseRead == Settings.DefaultPreciseRead && !new Settings().BestOcrStage2 &&
                        prLoaded.PreciseRead == !Settings.DefaultPreciseRead && prLoaded.BestOcrStage2 &&
                        prLoaded.Clone().PreciseRead == prLoaded.PreciseRead && prLoaded.Clone().BestOcrStage2 &&
                        File.ReadAllText(prPath).Contains("preciseRead=") && File.ReadAllText(prPath).Contains("bestOcrStage2=");
                    // 6) 끄면 정밀 읽기 코드가 돌지 않는다(예전 방식 그대로). 켜면(PP-OCR 이 준비되는 PC 에서만) 실제로 맞춰 본다
                    bool offOk = false; string liveNote = "skipped";
                    using (var pcTr = new LocalTranslator(appDirectory, tempDataDir))
                    using (Bitmap shot = RenderParallelRereadCanvas())
                    {
                        PreciseReader.LastStat = "untouched";
                        List<DetectedLine> plain = pcTr.ReadLinesForTest(shot, true);
                        offOk = !pcTr.PreciseRead && PreciseReader.LastStat == "untouched" && plain.Count >= 10;
                        if (PaddleOcrWorker.FindRustWorkerExecutable(Path.Combine(appDirectory, "engine")) != null)
                        {
                            pcTr.SetPreciseRead(true);
                            if (pcTr.WaitPreciseReady(40000))
                            {
                                List<DetectedLine> precise = pcTr.ReadLinesForTest(shot, true);
                                // PP-OCR 이 여러 조각을 한 줄로 읽기도 하므로 줄 수는 줄 수 있다. 맞춰 보기가 실제로 돌았고 읽은 글자가 크게 줄지 않았는지만 본다
                                int plainChars = plain.Sum(l => l.CompactText.Length), preciseChars = precise.Sum(l => l.CompactText.Length);
                                liveNote = PreciseReader.LastStat.StartsWith("[") && precise.Count >= 5 && preciseChars * 10 >= plainChars * 8
                                    ? "ok " + PreciseReader.LastStat + " chars " + plainChars + "->" + preciseChars : "FAILED " + PreciseReader.LastStat + " chars " + plainChars + "->" + preciseChars;
                            }
                            else liveNote = "engine not ready";
                            pcTr.SetPreciseRead(false);
                            PreciseReader.LastStat = "untouched";
                            List<DetectedLine> again = pcTr.ReadLinesForTest(shot, true);
                            bool sameAgain = again.Count == plain.Count;
                            for (int i = 0; sameAgain && i < plain.Count; i++) sameAgain = again[i].Text == plain[i].Text && again[i].Area == plain[i].Area;
                            offOk = offOk && sameAgain && PreciseReader.LastStat == "untouched"; // 켰다 꺼도 예전 결과와 같음
                        }
                    }
                    bool bestModel = File.Exists(Path.Combine(appDirectory, "tessdata", "best", "eng.traineddata"));
                    // PP-OCR 이 CPU 로 도는 PC 에서는 정밀 읽기를 쓰지 않는다
                    bool engineGuardOk = LocalTranslator.PreciseEngineOk("Rust-DirectML-GPU") && !LocalTranslator.PreciseEngineOk("Rust-ONNX-CPU-Parallel") && !LocalTranslator.PreciseEngineOk("");
                    // 메모리 12GB 미만 PC 의 Tesseract 모드에서는 쓰지 않는다(PP-OCR 프로그램이 새로 떠 약 0.95GB 를 더 씀)
                    bool memoryGuardOk = LocalTranslator.PreciseMemoryOk(8000, true) && !LocalTranslator.PreciseMemoryOk(8000, false) &&
                        LocalTranslator.PreciseMemoryOk(16000, false) && LocalTranslator.PreciseMemoryOk(0, false);
                    prSettingOk = prSettingOk && engineGuardOk && memoryGuardOk;
                    check("Precise Read (two-engine alignment, choose rules, whole-line replace, symbol join, setting, off = untouched)",
                        alignOk && decideOk && joinOk && mergeOk && prSettingOk && offOk && !liveNote.StartsWith("FAILED"),
                        string.Format("align={0}, decide={1}, join={2}, merge={3} ({4} lines: {5}), setting={6} (default {7}), off untouched={8}, live={9}, best model file={10}, words={11}+{12}",
                            alignOk, decideOk, joinOk, mergeOk, mergedCount, mergedDetail, prSettingOk, Settings.DefaultPreciseRead, offOk, liveNote, bestModel, OcrTextFixer.VocabCount, OcrWords.ExtraCount));
                }

                // v5.3.33 폴더 창·파일 대화상자의 폴더·파일 이름 자리 빼기
                {
                    var plain = new Settings();
                    string fnPath = Path.Combine(tempDataDir, "skipfilenames.txt");
                    var fnOff = new Settings { SkipFileNames = false };
                    fnOff.Save(fnPath);
                    bool settingOk = plain.SkipFileNames && !Settings.Load(fnPath).SkipFileNames && new TranslationOptions().SkipFileNames;
                    var zones = FileViewZones.ToImage(new List<Rectangle> { new Rectangle(1100, 236, 500, 400), new Rectangle(500, 50, 300, 30) },
                        new Point(1000, 100), new Size(800, 600));
                    bool mapOk = zones.Count == 1 && zones[0] == new Rectangle(100, 136, 500, 400);
                    bool coverOk = FileViewZones.Covers(zones, new Rectangle(150, 200, 120, 18)) &&
                        !FileViewZones.Covers(zones, new Rectangle(10, 10, 120, 18)) && !FileViewZones.Covers(null, new Rectangle(150, 200, 10, 10));
                    bool notFolderOk = FileViewZones.FindScreenZones(IntPtr.Zero).Count == 0;
                    // v5.3.35 트레이 메뉴 '번역 범위' 고르기가 설정에 저장되는지(끔 → 켬 왕복)
                    var scopeCfg = new Settings { SkipFileNames = true };
                    Settings scopeNext = scopeCfg.Clone(); scopeNext.SkipFileNames = false;
                    string scopePath = Path.Combine(tempDataDir, "scope.txt");
                    scopeNext.Save(scopePath);
                    settingOk = settingOk && scopeCfg.Clone().SkipFileNames && !Settings.Load(scopePath).SkipFileNames;
                    check("Folder / File Dialog Names Not Translated (zones, setting)",
                        settingOk && mapOk && coverOk && notFolderOk,
                        string.Format("setting={0}, map={1}, cover={2}, notFolder={3}", settingOk, mapOk, coverOk, notFolderOk));
                }

                // v5.3.44 초고속 1단계: 설정(새 설치 기본·옛 파일·왕복·묶음 설정), 띠 겹쳐 읽기 정리, 개략 읽기, 개략 → 정밀 흐름
                {
                    // 1) 설정: 새로 설치하면 초고속 로컬, 쓰던 파일(값 없음)은 그대로(사용자 설정·끔)
                    var fresh = new Settings();
                    bool freshOk = fresh.UltraFastStage1 && fresh.ActivePreset == QuickPreset.FastLocal && fresh.UltraFastActive &&
                        fresh.OcrMode == OcrEngineMode.TesseractBuiltIn && fresh.DwellRefineMode == DwellRefineEngineMode.OfflineHighQuality &&
                        fresh.BackendMode == TranslationBackendMode.OfflineBergamot && !fresh.BergamotHighQuality;
                    string ufOld = Path.Combine(tempDataDir, "ultrafast_old.txt");
                    File.WriteAllLines(ufOld, new[] { "version=5", "interval=250", "ocrMode=PaddleXLocal", "bergamotHighQuality=True", "dwellRefineMode=OfflineHighQuality" }, new UTF8Encoding(false));
                    Settings oldLoaded = Settings.Load(ufOld);
                    bool oldOk = !oldLoaded.UltraFastStage1 && !oldLoaded.UltraFastActive && oldLoaded.ActivePreset == QuickPreset.CustomUser &&
                        oldLoaded.OcrMode == OcrEngineMode.PaddleXLocal && oldLoaded.BergamotHighQuality;
                    string ufNew = Path.Combine(tempDataDir, "ultrafast_new.txt");
                    fresh.Save(ufNew);
                    Settings newLoaded = Settings.Load(ufNew);
                    bool roundOk = newLoaded.UltraFastStage1 && newLoaded.ActivePreset == QuickPreset.FastLocal && newLoaded.Clone().UltraFastStage1 &&
                        File.ReadAllText(ufNew).Contains("ultraFastStage1=True") &&
                        Settings.Load(Path.Combine(tempDataDir, "ultrafast_missing.txt")).UltraFastStage1; // 파일이 없으면(새 설치) 켜짐
                    // 1단계가 꺼져 있거나 표시 방식이 다르면 돌지 않는다. v5.3.46 2단계가 꺼져 있어도(1단계만) 돈다
                    bool activeOk = new Settings { DwellRefineMode = DwellRefineEngineMode.Off }.UltraFastActive &&
                        !new Settings { Stage1Enabled = false }.UltraFastActive &&
                        !new Settings { DisplayMode = TranslationDisplayMode.ProgressiveStreaming }.UltraFastActive &&
                        !new Settings { UltraFastStage1 = false }.UltraFastActive;
                    // 묶음 설정: 사용자 설정 → 초고속 로컬 → 사용자 설정으로 돌아오면 처음 값 그대로
                    var mine = new Settings
                    {
                        OcrMode = OcrEngineMode.PaddleXLocal, BackendMode = TranslationBackendMode.OfflineBergamot, BergamotHighQuality = true,
                        DwellRefineMode = DwellRefineEngineMode.ClaudeApi, StyleMode = OverlayStyleMode.UnifiedReading,
                        UltraFastStage1 = false, ActivePreset = QuickPreset.CustomUser
                    };
                    mine.ApplyFastLocalPreset(true, true);
                    bool presetOk = mine.ActivePreset == QuickPreset.FastLocal && mine.UltraFastActive && mine.OcrMode == OcrEngineMode.TesseractBuiltIn &&
                        mine.BackendMode == TranslationBackendMode.OfflineBergamot && !mine.BergamotHighQuality &&
                        mine.DwellRefineMode == DwellRefineEngineMode.OfflineHighQuality && mine.HasCustomPreset;
                    mine.RestoreCustomPresetSnapshot();
                    presetOk = presetOk && mine.OcrMode == OcrEngineMode.PaddleXLocal && mine.BergamotHighQuality &&
                        mine.DwellRefineMode == DwellRefineEngineMode.ClaudeApi && mine.StyleMode == OverlayStyleMode.UnifiedReading && !mine.UltraFastStage1;
                    string ufOnTxt, ufOnTip;
                    OverlayApp.BuildPrecisionEffectSummary(new Settings { DwellRefineDelayMs = 1000 }, out ufOnTxt, out ufOnTip);
                    bool summaryOk = ufOnTxt.Contains("초고속 개략(1.0초)");
                    bool settingOk = freshOk && oldOk && roundOk && activeOk && presetOk && summaryOk;

                    // 2) 자동 개수 규칙
                    bool autoOk = LocalTranslator.AutoDraftStrips(8) == 8 && LocalTranslator.AutoDraftStrips(1) == 2 && LocalTranslator.AutoDraftStrips(32) == LocalTranslator.MaxDraftStrips &&
                        OfflineEngine.AutoFastBeamWorkers(8, 28000) == 4 && OfflineEngine.AutoFastBeamWorkers(4, 28000) == 0 && OfflineEngine.AutoFastBeamWorkers(8, 8000) == 0 &&
                        OfflineEngine.AutoFastBeamWorkers(8, 16000) == 0 && OfflineEngine.AutoFastBeamWorkers(16, 24000) == 4;
                    var full = new Rectangle(0, 0, 1000, 800);
                    bool coverOk = LocalTranslator.CoversMostOfScreen(new List<Rectangle> { new Rectangle(0, 0, 1000, 500) }, full) &&
                        !LocalTranslator.CoversMostOfScreen(new List<Rectangle> { new Rectangle(0, 0, 1000, 120) }, full) &&
                        !LocalTranslator.CoversMostOfScreen(new List<Rectangle>(), full) && !LocalTranslator.CoversMostOfScreen(null, full);

                    // 긴 문단 문장 나누기(개략 번역): 문장 끝에서만 나누고 약어·머리글자·번호·소수점에서는 나누지 않는다. 이어 붙이면 원래 글
                    string longPara = "The harbor crane was inspected before the morning shift began. Please review the quantity takeoff for the breakwater section! " +
                        "Wave height data from Dr. J. Smith et al. suggests a 3.5 m design wave, e.g. for the U.S. standard. Is the schedule 18 months? (Yes, it is.) Final cost is 1,250 million won.";
                    string[] sp = OfflineEngine.SplitDraftSentences(longPara);
                    string numbered = "3. Repainting the next garden bench for the evening class in order to reduce waiting times across the whole workshop on Fig. 2 and No. 5 berth";
                    bool splitOk = sp != null && sp.Length == 5 && string.Join(" ", sp) == longPara &&
                        sp[2].StartsWith("Wave height") && sp[2].EndsWith("U.S. standard.") && sp[3] == "Is the schedule 18 months?" &&
                        sp[4].StartsWith("(Yes, it is.) Final") &&
                        OfflineEngine.SplitDraftSentences(numbered) == null && OfflineEngine.SplitDraftSentences("Short one. Two.") == null;

                    // 3) 겹쳐 읽은 띠 정리: 자기 띠 밖의 줄은 버리고, 두 띠에 다 남은 줄은 자신 있는 쪽만
                    var mParts = new[]
                    {
                        new List<DetectedLine>
                        {
                            new DetectedLine("upper own", new Rectangle(10, 100, 300, 20), 0.9f),
                            new DetectedLine("on the cut", new Rectangle(10, 490, 300, 20), 0.9f),
                            new DetectedLine("belongs below", new Rectangle(10, 520, 300, 20), 0.9f)
                        },
                        new List<DetectedLine>
                        {
                            new DetectedLine("on the cut", new Rectangle(11, 489, 300, 20), 0.8f),
                            new DetectedLine("belongs below", new Rectangle(10, 520, 300, 20), 0.7f),
                            new DetectedLine("belongs above", new Rectangle(10, 440, 300, 20), 0.9f)
                        }
                    };
                    LocalTranslator.MergeOverlappedStrips(mParts, new List<int> { 0, 500, 1000 }, new[] { false, true, false }, new Rectangle(0, 0, 1200, 1000), 1.0);
                    bool mergeOk = mParts[0].Count == 2 && mParts[0][0].Text == "upper own" && mParts[0][1].Text == "on the cut" &&
                        mParts[1].Count == 1 && mParts[1][0].Text == "belongs below";

                    // 4) 실제 개략 읽기: 빈 가로줄이 없는 빽빽한 화면도 띠로 나눠 읽고, 같은 줄이 두 번 나오지 않는다
                    int draftLines = 0, foundOnce = 0, foundTwice = 0, draftStrips = 0; bool enginesReady;
                    bool flowOk; string flowNote;
                    using (var dTr = new LocalTranslator(appDirectory, tempDataDir))
                    {
                        dTr.WarmDraftEngines();
                        enginesReady = dTr.WaitDraftEngines(30000);
                        const int denseCount = 32;
                        using (Bitmap dense = RenderDenseDraftCanvas(denseCount))
                        {
                            List<DetectedLine> read = dTr.ReadDraftLinesForTest(dense);
                            draftLines = read.Count;
                            draftStrips = LocalTranslator.LastDraftStrips;
                            for (int n = 1; n <= denseCount; n++)
                            {
                                string key = "note" + n.ToString("00");
                                int hits = read.Count(l => l.CompactText.Replace(" ", "").IndexOf(key, StringComparison.OrdinalIgnoreCase) >= 0);
                                if (hits == 1) foundOnce++; else if (hits >= 2) foundTwice++;
                            }
                        }
                        // 5) 흐름: 개략 읽기로 번역한 화면은 표시가 서고, 2단계(정밀)가 지나가면 풀린다
                        using (var scene = RenderDarkGitLensScene())
                        {
                            var dOpts = new TranslationOptions
                            {
                                UseOfflineEngine = false, UseUiAutomation = false, SkipCodeAndKorean = true,
                                DisplayMode = TranslationDisplayMode.SinglePassFast, UltraFastDraft = true,
                                TargetWindow = IntPtr.Zero, WindowBounds = new Rectangle(0, 0, scene.Width, scene.Height)
                            };
                            var dFrame = dTr.Translate((Bitmap)scene.Clone(), dOpts, 40, delegate { }, CancellationToken.None);
                            // 개략 읽기는 색 단추·밑줄 링크 다시 읽기를 하지 않으므로 번역 개수는 정밀보다 적을 수 있다
                            bool draftMarked = dFrame != null && dFrame.IsDraft && dTr.DraftPending && dFrame.Patches.Count >= 1;
                            dTr.Translate((Bitmap)scene.Clone(), dOpts, 40, null, CancellationToken.None); // 안 바뀐 화면: 표시는 그대로
                            bool stillPending = dTr.DraftPending;
                            var rOpts = new TranslationOptions
                            {
                                UseOfflineEngine = false, UseUiAutomation = false, SkipCodeAndKorean = true,
                                DisplayMode = TranslationDisplayMode.SinglePassFast, IsStage2Refine = true,
                                TargetWindow = IntPtr.Zero, WindowBounds = new Rectangle(0, 0, scene.Width, scene.Height)
                            };
                            var rFrame = dTr.Translate((Bitmap)scene.Clone(), rOpts, 40, null, CancellationToken.None);
                            bool refined = rFrame != null && rFrame.IsRefined && !rFrame.IsDraft && !dTr.DraftPending && rFrame.Patches.Count >= 2;
                            // 개략 읽기를 끈 옵션으로 새 화면을 읽으면 표시가 서지 않는다
                            var pOpts = new TranslationOptions
                            {
                                UseOfflineEngine = false, UseUiAutomation = false, SkipCodeAndKorean = true,
                                DisplayMode = TranslationDisplayMode.SinglePassFast,
                                TargetWindow = IntPtr.Zero, WindowBounds = new Rectangle(0, 0, scene.Width, scene.Height)
                            };
                            var pFrame = dTr.Translate((Bitmap)scene.Clone(), pOpts, 41, null, CancellationToken.None);
                            bool plainOk = pFrame != null && !pFrame.IsDraft && !dTr.DraftPending;
                            flowOk = draftMarked && stillPending && refined && plainOk;
                            flowNote = string.Format("draft={0}({1} patches), stillPending={2}, refined={3}({4} patches), plain={5}",
                                draftMarked, dFrame != null ? dFrame.Patches.Count : -1, stillPending, refined, rFrame != null ? rFrame.Patches.Count : -1, plainOk);
                        }
                    }
                    // 띠 엔진이 준비된 PC 에서는 띠가 2개 이상이어야 한다. 줄은 거의 다(32줄 가운데 29줄 이상) 한 번씩만 읽혀야 한다
                    bool readOk = foundTwice == 0 && foundOnce >= 29 && (!enginesReady || draftStrips >= 2);
                    check("Ultra-Fast Stage 1 (settings & preset, auto counts, overlapped strip merge, sentence split, draft read, draft -> refine flow)",
                        settingOk && autoOk && coverOk && mergeOk && splitOk && readOk && flowOk,
                        string.Format("setting={0} (fresh {1}, old file {2}, round trip {3}, active {4}, preset {5}, summary '{6}'), auto={7}, cover={8}, merge={9}, split={18} ({19} pieces), " +
                            "draft read: engines ready={10}, strips={11}, lines={12}, once={13}/32, twice={14} [{15}], flow={16} [{17}]",
                            settingOk, freshOk, oldOk, roundOk, activeOk, presetOk, ufOnTxt, autoOk, coverOk, mergeOk,
                            enginesReady, draftStrips, draftLines, foundOnce, foundTwice, LocalTranslator.LastDraftProfile, flowOk, flowNote,
                            splitOk, sp == null ? 0 : sp.Length));
                }

                // v5.3.43 흔들린 글자 재번역 막기: 읽기 흔들림만 다른 글은 같은 글, 숫자·부정·진짜 낱말이 바뀐 글은 다른 글
                {
                    OcrTextFixer.Init(Path.Combine(appDirectory, "engine"));
                    string[,] same = {
                        { "06:33Kolkata", "06:33 Kolkata" }, { "Save changes.", "Save changes" }, { "lnbox", "Inbox" },
                        { "SAVE CHANGES", "Save changes" }, { "Fixed 2 cornments today", "Fixed 2 comments today" },
                        { "Page l of 3", "Page 1 of 3" }, { "428 points by mapleotter 18 hours ago 487 comments", "428 points by mapleotter 18 hours ago | 487 comments" }, { "“Hello” world", "Hello world" } };
                    string[,] diff = {
                        { "4 hours ago", "3 hours ago" }, { "35 MB", "3.5 MB" }, { "43 comments", "42 comments" },
                        { "You can't edit", "You can edit" }, { "Modern settings page", "Modem settings page" },
                        { "Sign up", "Sign in" }, { "Page 11 of 11", "Page 1 of 11" }, { "-5 points", "5 points" },
                        { "Show less", "Show more" }, { "Unselected", "Selected" }, { "US", "us" }, { "Up", "up" }, { "I Agree", "Agree" } };
                    int sameOk = 0, diffOk = 0;
                    var bad = new List<string>();
                    for (int i = 0; i < same.GetLength(0); i++)
                    {
                        if (OcrJitter.IsJitterOf(OfflineEngine.NormalizeCacheKey(same[i, 0]), OfflineEngine.NormalizeCacheKey(same[i, 1]))) sameOk++;
                        else bad.Add("same:" + same[i, 0]);
                    }
                    for (int i = 0; i < diff.GetLength(0); i++)
                    {
                        if (!OcrJitter.IsJitterOf(OfflineEngine.NormalizeCacheKey(diff[i, 0]), OfflineEngine.NormalizeCacheKey(diff[i, 1]))) diffOk++;
                        else bad.Add("diff:" + diff[i, 0]);
                    }
                    bool ruleOk = sameOk == same.GetLength(0) && diffOk == diff.GetLength(0);
                    // 더 바르게 읽은 쪽 점수가 높아야 함
                    bool qualOk = OcrJitter.Quality("Ask AI") > OcrJitter.Quality("Ask Al") &&
                        OcrJitter.Quality("Web Content - WCAG 2") > OcrJitter.Quality("Web Content - wcAg 2") &&
                        OcrJitter.Quality("Donate Your account") > OcrJitter.Quality("Donate Youraccount") &&
                        OcrJitter.Quality("Where do I start?") > OcrJitter.Quality("Where do | start?") &&
                        OcrJitter.Quality("Save changes") == OcrJitter.Quality("Save changes.");

                    // 번역 기억에서 꺼내기: 흔들린 글은 예전 번역, 숫자가 바뀐 글은 없음, 끄면 예전처럼 완전히 같을 때만
                    string jDir = Path.Combine(tempDataDir, "jitter");
                    Directory.CreateDirectory(jDir);
                    File.WriteAllText(Path.Combine(jDir, "translation-cache.tsv"),
                        "06:33 Kolkata\t06:33 콜카타\nFixed 2 comments today\t오늘 댓글 2개 수정\n3 hours ago\t3시간 전\nAsk Al Assistant now\t알 도우미에게 지금 묻기\n", new UTF8Encoding(false));
                    bool cacheOk;
                    string cj1, cj2, cj3, cjOff;
                    bool wasOn = OcrJitter.Enabled;
                    using (var jeng = new OfflineEngine(Path.Combine(appDirectory, "engine"), jDir))
                    {
                        OcrJitter.Enabled = true;
                        bool h1 = jeng.TryGetCached("06:33Kolkata", out cj1);
                        bool h2 = jeng.TryGetCached("Fixed 2 cornments today", out cj2);
                        bool h3 = jeng.TryGetCached("4 hours ago", out cj3);
                        // 먼저 흔들려 읽은 "Ask Al" 이 번역돼 있어도, 더 바르게 읽은 "Ask AI" 는 새로 번역하고 그 뒤로는 흔들린 쪽도 바른 번역을 씀
                        string cjA, cjB;
                        bool h5 = jeng.TryGetCached("Ask AI Assistant now", out cjA);
                        var remember = typeof(OfflineEngine).GetMethod("Remember", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                        var scoped = typeof(OfflineEngine).GetMethod("ScopedKey", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                        remember.Invoke(jeng, new object[] { (string)scoped.Invoke(null, new object[] { "Ask AI Assistant now", "" }), "AI 도우미에게 지금 묻기" });
                        bool h6 = jeng.TryGetCached("Ask Al Assistant now", out cjB);
                        bool betterOk = !h5 && h6 && cjB == "AI 도우미에게 지금 묻기";
                        OcrJitter.Enabled = false;
                        bool h4 = jeng.TryGetCached("06:33Kolkata", out cjOff);
                        OcrJitter.Enabled = wasOn;
                        cacheOk = h1 && cj1 == "06:33 콜카타" && h2 && cj2 == "오늘 댓글 2개 수정" && !h3 && !h4 && betterOk && jeng.JitterHits == 3;
                    }
                    var jPlain = new Settings();
                    string jPath = Path.Combine(tempDataDir, "jitterset.txt");
                    new Settings { OcrJitterGuard = false, RememberRegions = false }.Save(jPath);
                    Settings jLoaded = Settings.Load(jPath);
                    bool jSetOk = jPlain.OcrJitterGuard && jPlain.RememberRegions && !jLoaded.OcrJitterGuard && !jLoaded.RememberRegions &&
                        !jLoaded.Clone().OcrJitterGuard;
                    check("OCR Jitter Guard (same text despite OCR noise, numbers/negation/real words still re-translate, better read wins, cache, setting)",
                        ruleOk && qualOk && cacheOk && jSetOk,
                        string.Format("same={0}/{1}, diff={2}/{3}, quality={8}, cache={4}, setting={5}, vocab={6}{7}", sameOk, same.GetLength(0),
                            diffOk, diff.GetLength(0), cacheOk, jSetOk, OcrTextFixer.VocabCount, bad.Count > 0 ? ", bad=" + string.Join("|", bad) : "", qualOk));
                }

                // v5.3.43 앱마다 영역 기억: 프로그램+창 크기로 기억, 창을 옮기면 따라감, 크기가 다르면 안 씀, 최대 20개, 파일 왕복, 지난 영역 고르기
                {
                    string rmPath = Path.Combine(tempDataDir, RegionMemory.FileName);
                    var rm = new RegionMemory(rmPath);
                    bool putOk = rm.Put("Notepad", new Rectangle(100, 100, 800, 600), new Rectangle(150, 200, 300, 120));
                    Rectangle got; string why;
                    bool followOk = rm.TryGet("notepad", new Rectangle(400, 300, 800, 600), out got, out why) && got == new Rectangle(450, 400, 300, 120);
                    bool tolOk = rm.TryGet("NOTEPAD", new Rectangle(0, 0, 801, 599), out got, out why) && got == new Rectangle(50, 100, 300, 120);
                    bool sizeOk = !rm.TryGet("notepad", new Rectangle(0, 0, 900, 600), out got, out why) && why.Contains("창 크기");
                    bool otherOk = !rm.TryGet("chrome", new Rectangle(100, 100, 800, 600), out got, out why) && why == "기억된 영역 없음";
                    rm.Put("notepad", new Rectangle(100, 100, 800, 600), new Rectangle(110, 120, 200, 100)); // 같은 창이면 바꿈
                    bool replaceOk = rm.Count == 1 && rm.TryGet("notepad", new Rectangle(100, 100, 800, 600), out got, out why) && got == new Rectangle(110, 120, 200, 100);
                    rm.Put("notepad", new Rectangle(0, 0, 1200, 900), new Rectangle(10, 10, 100, 50)); // 다른 크기 창은 따로
                    rm.Save();
                    var rm2 = new RegionMemory(rmPath);
                    bool fileOk = rm2.Count == 2 && rm2.TryGet("notepad", new Rectangle(0, 0, 1200, 900), out got, out why) && got == new Rectangle(10, 10, 100, 50);
                    for (int i = 0; i < 25; i++) rm2.Put("app" + i, new Rectangle(0, 0, 640, 480), new Rectangle(5, 5, 50, 50));
                    bool maxOk = rm2.Count == RegionMemory.MaxEntries && rm2.TryGet("app24", new Rectangle(0, 0, 640, 480), out got, out why);
                    bool badOk = !rm.Put("x", new Rectangle(0, 0, 800, 600), new Rectangle(0, 0, 10, 10)) && !rm.Put("", new Rectangle(0, 0, 800, 600), new Rectangle(0, 0, 100, 100));
                    // 지난 영역 → 선택 창 안 좌표, 한 번 누름 = 지난 영역 고르기
                    Rectangle virt = new Rectangle(-1920, 0, 3840, 1080);
                    bool localOk = RegionSelectorForm.SuggestionToLocal(new Rectangle(100, 100, 300, 200), virt) == new Rectangle(2020, 100, 300, 200) &&
                        RegionSelectorForm.SuggestionToLocal(new Rectangle(5000, 100, 300, 200), virt).IsEmpty &&
                        RegionSelectorForm.SuggestionToLocal(Rectangle.Empty, virt).IsEmpty;
                    Rectangle sl = new Rectangle(200, 200, 300, 150);
                    bool pickOk = RegionSelectorForm.IsSuggestionPick(sl, new Point(250, 250), new Point(252, 251)) &&
                        !RegionSelectorForm.IsSuggestionPick(sl, new Point(250, 250), new Point(400, 330)) &&
                        !RegionSelectorForm.IsSuggestionPick(sl, new Point(10, 10), new Point(11, 11)) &&
                        !RegionSelectorForm.IsSuggestionPick(Rectangle.Empty, new Point(250, 250), new Point(250, 250));
                    bool liveOk = RegionMemory.WindowAt(new Point(-99999, -99999)) == IntPtr.Zero;
                    check("Region Memory per App (app+window size, follows window, size mismatch skipped, max 20, file, selector pick)",
                        putOk && followOk && tolOk && sizeOk && otherOk && replaceOk && fileOk && maxOk && badOk && localOk && pickOk && liveOk,
                        string.Format("put={0}, follow={1}, tol={2}, size={3}, other={4}, replace={5}, file={6}, max={7}, bad={8}, local={9}, pick={10}, live={11}",
                            putOk, followOk, tolOk, sizeOk, otherOk, replaceOk, fileOk, maxOk, badOk, localOk, pickOk, liveOk));
                }

                // v6.0.3 번역 시간 표시: 1차·2차·최종 글, 단계마다 다른 색, 완료는 두 줄
                {
                    var clk = new StageClock();
                    string live1 = clk.Stage1LivePrefix + StageClock.FormatLive(349);
                    clk.SetStage1(430);
                    string live2 = clk.Stage2LivePrefix + StageClock.FormatLive(899);
                    string waiting = clk.WaitingText;
                    string only1 = clk.TotalText;
                    clk.SetStage2(1249);
                    string both = clk.TotalText; // 0.4초 + 1.2초 = 1.6초 (화면에 보인 숫자의 합)
                    clk.SetStage1(20);           // 화면이 바뀌어 다시 잼 → 지난 2차 시간은 버림
                    string again = clk.TotalText;
                    clk.Reset();
                    bool textOk = live1 == "1차 번역 0.3초" && live2 == "1차 0.4초 · 2차 번역 0.8초" && waiting == "1차 0.4초 · 2차 대기" &&
                        only1 == "최종 0.4초" && both == "최종 1.6초" && again == "최종 0.1초" && clk.TotalText == "" && clk.Stage2LivePrefix == "2차 번역 ";
                    Color c1 = TranslationStatusPillWindow.TranslatingBg, c2 = TranslationStatusPillWindow.RefiningBg, c3 = TranslationStatusPillWindow.DoneBg;
                    bool colorOk = c1.B > c1.R + 20 && c1.B > c1.G + 20 &&   // 파랑
                        c2.B > c2.G + 20 && c2.R > c2.G + 10 &&              // 보라
                        c3.G > c3.R + 20 && c3.G > c3.B + 10;                // 초록
                    check("Stage Time Pill (live 1st/2nd seconds, total = sum of shown numbers, blue/purple/green)",
                        textOk && colorOk, string.Format("text={0}, color={1}, '{2}' → '{3}' → '{4}'", textOk, colorOk, live1, live2, both));
                }

                // v6.0.3 지난 영역으로 시작한 뒤 끌어서 바꾸기: 시간·끌기 판단, 안내 글 자리, 설정 저장(0.5~5초)
                {
                    var lim = new Rectangle(0, 0, 1920, 1080);
                    int t0 = unchecked(int.MaxValue - 500); // 컴퓨터를 켠 지 오래돼 시계가 한 바퀴 도는 때도 맞아야 함
                    var keep = new RegionAdjustState(lim, 2000, t0);
                    bool timeOk = !keep.Expired(unchecked(t0 + 1999)) && keep.Expired(unchecked(t0 + 2000)) && keep.RemainingMs(unchecked(t0 + 500)) == 1500;
                    keep.Press(new Point(100, 100));
                    bool holdOk = !keep.Expired(unchecked(t0 + 9000)); // 누르고 있으면 시간이 지나도 끝내지 않음
                    bool clickOk = !keep.Move(new Point(103, 104)) && keep.Release(new Point(103, 104)).IsEmpty && !keep.Dragging;
                    var dragSt = new RegionAdjustState(lim, 2000, 0);
                    dragSt.Press(new Point(500, 400));
                    bool began = dragSt.Move(new Point(480, 390)), beganAgain = dragSt.Move(new Point(300, 200));
                    bool dragOk = began && !beganAgain && dragSt.Release(new Point(200, 100)) == new Rectangle(200, 100, 300, 300);
                    var tiny = new RegionAdjustState(lim, 2000, 0);
                    tiny.Press(new Point(10, 10)); tiny.Move(new Point(20, 14));
                    bool tinyOk = tiny.Release(new Point(20, 14)).IsEmpty && tiny.Dragging;
                    var edge = new RegionAdjustState(lim, 2000, 0);
                    edge.Press(new Point(1800, 1000));
                    bool edgeOk = edge.Release(new Point(2500, 1500)) == new Rectangle(1800, 1000, 120, 80);
                    var lbl = new Size(360, 28);
                    Rectangle none = Rectangle.Empty;
                    bool labelOk = RegionAdjustHintWindow.PlaceLabel(new Rectangle(100, 100, 600, 300), lbl, lim, none, 8) == new Rectangle(100, 408, 360, 28) &&
                        lim.Contains(RegionAdjustHintWindow.PlaceLabel(new Rectangle(1800, 700, 120, 380), lbl, lim, none, 8)) &&
                        lim.Contains(RegionAdjustHintWindow.PlaceLabel(lim, lbl, lim, none, 8)) &&
                        !RegionAdjustHintWindow.PlaceLabel(new Rectangle(100, 100, 600, 300), lbl, lim, new Rectangle(400, 404, 300, 26), 8)
                            .IntersectsWith(new Rectangle(400, 404, 300, 26));
                    string raPath = Path.Combine(tempDataDir, "regionadjust.txt");
                    new Settings { RegionAdjustMs = 3500 }.Save(raPath);
                    Settings raSet = Settings.Load(raPath);
                    File.WriteAllText(raPath, "version=5\nregionAdjustMs=99999\n");
                    Settings raHigh = Settings.Load(raPath);
                    File.WriteAllText(raPath, "version=5\nregionAdjustMs=0\n");
                    Settings raLow = Settings.Load(raPath);
                    bool setOk = new Settings().RegionAdjustMs == 2000 && raSet.RegionAdjustMs == 3500 && raSet.Clone().RegionAdjustMs == 3500 &&
                        raHigh.RegionAdjustMs == 5000 && raLow.RegionAdjustMs == 500;
                    check("Region Adjust Window (start on last region, drag to change within 0.5-5s, click keeps, label placement, setting)",
                        timeOk && holdOk && clickOk && dragOk && tinyOk && edgeOk && labelOk && setOk,
                        string.Format("time={0}, hold={1}, click={2}, drag={3}, tiny={4}, edge={5}, label={6}, setting={7}",
                            timeOk, holdOk, clickOk, dragOk, tinyOk, edgeOk, labelOk, setOk));
                }

                // v6.0.4 에서 고친 문제들 (SelfTestFixes.cs)
                SelfTestFixes.Run(appDirectory, tempDataDir, check);
            }
            catch (Exception error)
            {
                failed++;
                log.AppendLine("[ERROR] Unhandled test exception: " + error);
            }
            finally
            {
                try { if (Directory.Exists(tempDataDir)) Directory.Delete(tempDataDir, true); }
                catch { }
            }

            log.AppendLine(string.Format("SUMMARY: passed={0}, failed={1}", passed, failed));
            string output = log.ToString();
            if (!string.IsNullOrEmpty(reportPath))
            {
                try { File.WriteAllText(reportPath, output, Encoding.UTF8); }
                catch { }
            }
            Console.WriteLine(output);
            return failed == 0 ? 0 : 1;
        }

        private static Bitmap RenderSynthetic1080p(string topLabel, string bottomLabel, bool drawCaret)
        {
            var bmp = new Bitmap(1920, 1080, PixelFormat.Format32bppRgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                g.Clear(Color.FromArgb(245, 246, 248));
                using (var font = new Font("Segoe UI", 22f, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var dark = new SolidBrush(Color.FromArgb(30, 34, 40)))
                {
                    g.DrawString(topLabel, font, dark, 120, 48);
                    g.DrawString("Display language", font, dark, 120, 460);
                    g.DrawString(bottomLabel, font, dark, 120, 960);
                }
                if (drawCaret)
                {
                    using (var caretBrush = new SolidBrush(Color.Black))
                        g.FillRectangle(caretBrush, 520, 462, 2, 22);
                }
            }
            return bmp;
        }

        private static Bitmap RenderDarkGitLensScene()
        {
            var bmp = new Bitmap(640, 260, PixelFormat.Format32bppRgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.FromArgb(30, 30, 30));

                using (var bodyFont = new Font("Segoe UI", 16f, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var btnFont = new Font("Segoe UI", 15f, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var white = new SolidBrush(Color.FromArgb(230, 230, 230)))
                using (var blueBrush = new SolidBrush(Color.FromArgb(0, 122, 204)))
                using (var linkBrush = new SolidBrush(Color.FromArgb(75, 165, 245)))
                using (var linkPen = new Pen(Color.FromArgb(75, 165, 245), 1))
                {
                    g.DrawString("Unlock this feature for privately hosted", bodyFont, white, 36, 40);
                    g.DrawString("repos with GitLens Pro", bodyFont, white, 36, 66);

                    var btnRect = new Rectangle(36, 120, 164, 34);
                    g.FillRectangle(blueBrush, btnRect);
                    g.DrawString("Try GitLens Pro", btnFont, Brushes.White, 54, 127);

                    g.DrawString("Or sign in", btnFont, linkBrush, 214, 127);
                    g.DrawLine(linkPen, 214, 148, 286, 148);
                }
            }
            return bmp;
        }

        // v5.3.39 나눠 읽기 점검용 화면: 흐린 작은 글자 여러 줄(다시 읽기 대상) + 보통 글자 + 색 단추 3개
        // v5.3.44 개략 읽기 시험용: 줄이 빽빽하고 오른쪽에 무늬 띠가 있어 '빈 가로줄'이 한 줄도 없는 화면
        private static Bitmap RenderDenseDraftCanvas(int lines)
        {
            var bmp = new Bitmap(1200, 60 + lines * 26, PixelFormat.Format32bppRgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.White);
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                using (var font = new Font("Segoe UI", 11f))
                using (var dark = new SolidBrush(Color.FromArgb(32, 32, 32)))
                {
                    for (int i = 0; i < lines; i++)
                        g.DrawString(string.Format("Harbour note {0:00} breakwater caisson placement schedule", i + 1), font, dark, 40, 30 + i * 26);
                }
            }
            // 오른쪽 무늬 띠: 모든 가로줄에 위아래로 다른 점이 있어서 띠를 자를 빈 줄이 없다
            for (int y = 0; y < bmp.Height; y++)
                for (int x = 1100; x < 1170; x++)
                    if (((x + y * 3) % 7) < 3) bmp.SetPixel(x, y, Color.Black);
            return bmp;
        }

        private static Bitmap RenderParallelRereadCanvas()
        {
            var bmp = new Bitmap(1100, 640, PixelFormat.Format32bppRgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.White);
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                string[] small = {
                    "88 points by mapleotter 13 hours ago", "Updated 3 days ago by the maintainers", "View source and history of this page",
                    "Posted in harbour engineering, 27 comments", "Last edited on 12 June 2017 at 17:57", "Copy link to this section of the guide",
                    "Breakwater caisson placement schedule", "Dredging volume and disposal area notes" };
                string[] body = {
                    "The harbour wall keeps the small boats calm during winter storms.", "A quay wall is built along the shore to berth ships safely.",
                    "Caissons are floated into position and then filled with sand.", "The design wave height is taken from long term records.",
                    "Settlement of the rubble mound is checked after each stage.", "Armour units are placed in two layers on the seaward slope." };
                using (var smallFont = new Font("Segoe UI", 7f))
                using (var bodyFont = new Font("Segoe UI", 11f))
                using (var btnFont = new Font("Segoe UI", 10f, FontStyle.Bold))
                using (var gray = new SolidBrush(Color.FromArgb(150, 150, 150)))
                using (var dark = new SolidBrush(Color.FromArgb(32, 32, 32)))
                using (var blue = new SolidBrush(Color.FromArgb(0, 102, 204)))
                using (var green = new SolidBrush(Color.FromArgb(26, 127, 55)))
                {
                    for (int i = 0; i < body.Length; i++)
                    {
                        g.DrawString(body[i], bodyFont, dark, 40, 30 + i * 62);
                        g.DrawString(small[i], smallFont, gray, 42, 56 + i * 62);
                    }
                    g.DrawString(small[6], smallFont, gray, 620, 40);
                    g.DrawString(small[7], smallFont, gray, 620, 70);
                    string[] labels = { "Download report", "Sign in", "Get started" };
                    for (int i = 0; i < labels.Length; i++)
                    {
                        var btn = new Rectangle(620, 130 + i * 70, 190, 40);
                        g.FillRectangle(i == 1 ? green : blue, btn);
                        g.DrawString(labels[i], btnFont, Brushes.White, btn.X + 22, btn.Y + 10);
                    }
                }
            }
            return bmp;
        }

        private static Bitmap RenderStyleTestCanvas()
        {
            var bmp = new Bitmap(520, 260, PixelFormat.Format32bppRgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.FromArgb(30, 31, 34));

                using (var fReg14 = new Font("Segoe UI", 14f, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var fBold14 = new Font("Segoe UI", 14f, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var fTitle28 = new Font("Segoe UI", 28f, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var fBtn14 = new Font("Segoe UI", 14f, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var white = new SolidBrush(Color.FromArgb(240, 240, 240)))
                using (var blueBtn = new SolidBrush(Color.FromArgb(0, 122, 204)))
                using (var blueLink = new SolidBrush(Color.FromArgb(75, 165, 245)))
                using (var bluePen = new Pen(Color.FromArgb(75, 165, 245), 1))
                using (var redErr = new SolidBrush(Color.FromArgb(244, 100, 90)))
                using (var mutedGray = new SolidBrush(Color.FromArgb(138, 142, 148)))
                {
                    g.DrawString("Regular sample text", fReg14, white, 24, 22);
                    g.DrawString("Bold heading text", fBold14, white, 24, 60);
                    g.DrawString("Large Heading", fTitle28, white, 24, 98);

                    // 42px tall button containing genuinely centered 14px text
                    var btnRect = new Rectangle(20, 152, 180, 42);
                    g.FillRectangle(blueBtn, btnRect);
                    using (var centerFmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                        g.DrawString("Save changes", fBtn14, Brushes.White, btnRect, centerFmt);

                    // Blue underlined link
                    g.DrawString("Or sign in", fReg14, blueLink, 228, 164);
                    g.DrawLine(bluePen, 228, 183, 302, 183);

                    // Red error, muted gray secondary text & lowercase x-height word
                    g.DrawString("Connection lost", fBold14, redErr, 24, 214);
                    g.DrawString("8 hours ago", fReg14, mutedGray, 264, 214);
                    g.DrawString("more", fReg14, white, 388, 214);
                }
            }
            return bmp;
        }

        private static Bitmap RenderScrollScene(int scrollOffset)
        {
            var bmp = new Bitmap(1280, 720, PixelFormat.Format32bppRgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                g.Clear(Color.FromArgb(245, 246, 248));

                // Fixed left sidebar (does not scroll)
                using (var sideBg = new SolidBrush(Color.FromArgb(232, 236, 242)))
                    g.FillRectangle(sideBg, 0, 0, 260, 720);
                // Fixed top header bar (does not scroll)
                using (var headBg = new SolidBrush(Color.FromArgb(224, 229, 236)))
                    g.FillRectangle(headBg, 0, 0, 1280, 64);

                using (var font = new Font("Segoe UI", 20f, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var dark = new SolidBrush(Color.FromArgb(30, 34, 40)))
                {
                    g.DrawString("Workspace", font, dark, 24, 18);
                    g.DrawString("Settings", font, dark, 24, 120);
                    g.DrawString("History", font, dark, 24, 200);

                    // Scrollable main content clipped to [260..1280, 64..720]
                    g.SetClip(new Rectangle(260, 64, 1020, 656));
                    string[] rows =
                    {
                        "General settings",
                        "Account security",
                        "Display language",
                        "Keyboard shortcuts",
                        "Notification center",
                        "Automatic updates",
                        "Privacy policy",
                        "Changes saved."
                    };
                    for (int i = 0; i < rows.Length; i++)
                    {
                        int y = 110 + i * 95 - scrollOffset;
                        g.DrawString(rows[i], font, dark, 340, y);
                        using (var divPen = new Pen(Color.FromArgb(215, 220, 228), 1f))
                            g.DrawLine(divPen, 320, y + 48, 1200, y + 48);
                    }
                    g.ResetClip();
                }
            }
            return bmp;
        }

        private static Bitmap RenderDarkCodeSnippet()
        {
            var bmp = new Bitmap(560, 210, PixelFormat.Format32bppRgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.FromArgb(30, 30, 30));

                using (var font = new Font("Consolas", 16f, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var kw = new SolidBrush(Color.FromArgb(86, 156, 214)))
                using (var fg = new SolidBrush(Color.FromArgb(220, 220, 220)))
                using (var cmt = new SolidBrush(Color.FromArgb(106, 153, 85)))
                {
                    g.DrawString("// Fetch user profile from API", font, cmt, 20, 20);
                    g.DrawString("async function fetchUserData(userId) {", font, kw, 20, 48);
                    g.DrawString("  try {", font, fg, 20, 76);
                    g.DrawString("    const res = await fetch('/api/users/' + userId);", font, fg, 20, 104);
                    g.DrawString("    return await res.json();", font, fg, 20, 132);
                    g.DrawString("  } catch (err) { return null; }", font, fg, 20, 160);
                    g.DrawString("}", font, kw, 20, 184);
                }
            }
            return bmp;
        }
    }
}
