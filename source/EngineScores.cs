using System;
using System.Drawing;
using System.Windows.Forms;

namespace Lumi
{
    // v5.3.33 엔진 점수표: 사용자가 고르기 쉽게 속도·정확도를 별 5개로 보여 준다.
    // 숫자는 2026-11-29 개발 PC 실측값이다(다른 PC 에서는 속도가 다를 수 있음).
    // v6.0.1: 글자 읽기 엔진 설명에 2026-12-03 실측값(실제 웹 화면 65개, 엣지 1920×1040, 글자 기준)을 넣음.
    //  PP-OCRv4 는 v6.0.0 에서 엔진을 손질해 2026-11 값이 맞지 않게 되어 새 값으로 바꾸고, 기본 내장은 같은 날 값을 덧붙임.
    //  - 글자 읽기: 정답을 아는 실제 사이트 10곳(낱말 519개)의 맞은 비율, FHD 화면 25장 평균 읽기 시간
    //  - 번역: 시험 문장 100개(메뉴 20·일반 글 30·기술 글 20·항만 30), 뜻이 틀린 문장 수(눈 검토), 100문장 번역 시간
    internal sealed class EngineScore
    {
        internal int Speed;        // 1~5, 0 = 측정 안 함
        internal int Accuracy;     // 1~5, 0 = 측정 안 함
        internal bool External;    // 화면 글이 PC 밖 AI 로 나감
        internal string Detail;    // 마우스를 올리면 보이는 실측 숫자
        internal string BadgeText; // 별 대신 보일 짧은 글(있을 때만)

        internal bool Measured { get { return Speed > 0 && Accuracy > 0; } }
    }

    internal sealed class StyleInfo
    {
        internal string Name;
        internal string Good;
        internal string Bad;
        internal string When;

        internal string ToolTip
        {
            get { return Name + "\n좋은 점: " + Good + "\n아쉬운 점: " + Bad + "\n이럴 때: " + When; }
        }
    }

    internal static class EngineScores
    {
        internal const string MeasuredOn = "2026-11 실측";
        internal const string MeasuredOnV6 = "2026-12-03 실측(65화면, 1920×1040)";
        // v6.0.1: '1단계 · 빠르게' 탭의 글자 읽기 상태 줄에 보이는 짧은 글(칸 너비 464 안에 다 들어가야 함 — 자체 점검 0b 가 잼).
        //  전체 측정값(ForOcr 의 Detail)은 그 줄에 마우스를 올리면 풍선 설명으로 보인다
        internal const string TesseractStatusLine = "2026-12 실측: 초고속 읽기 0.24초 · 영어 글자 97.5% 맞음 / 정밀 읽기 1.21초 · 98.1%";

        // 별점 기준 (숫자 → 별)
        //  글자 읽기 속도(FHD 한 장): 0.3초 이하 5, 0.6초 이하 4, 1.0초 이하 3, 2.0초 이하 2, 그 위 1
        //  글자 읽기 정확도(낱말): 98.5% 이상 5, 97.0% 이상 4, 95.0% 이상 3, 90.0% 이상 2, 그 아래 1
        //  번역 속도(100문장): 1.0초 이하 5, 2.0초 이하 4, 3.0초 이하 3, 4.5초 이하 2, 그 위 1
        //  번역 정확도(100문장 중 뜻 틀림): 2개 이하 5, 6개 이하 4, 12개 이하 3, 20개 이하 2, 그 위 1
        internal static int OcrSpeedStars(double seconds)
        {
            return seconds <= 0.3 ? 5 : seconds <= 0.6 ? 4 : seconds <= 1.0 ? 3 : seconds <= 2.0 ? 2 : 1;
        }

        internal static int OcrAccuracyStars(double percent)
        {
            return percent >= 98.5 ? 5 : percent >= 97.0 ? 4 : percent >= 95.0 ? 3 : percent >= 90.0 ? 2 : 1;
        }

        internal static int TranslateSpeedStars(double secondsPer100)
        {
            return secondsPer100 <= 1.0 ? 5 : secondsPer100 <= 2.0 ? 4 : secondsPer100 <= 3.0 ? 3 : secondsPer100 <= 4.5 ? 2 : 1;
        }

        internal static int TranslateAccuracyStars(int wrongPer100)
        {
            return wrongPer100 <= 2 ? 5 : wrongPer100 <= 6 ? 4 : wrongPer100 <= 12 ? 3 : wrongPer100 <= 20 ? 2 : 1;
        }

        private static EngineScore Ocr(double seconds, double percentAll, double percentNormal, string note)
        {
            return new EngineScore
            {
                Speed = OcrSpeedStars(seconds),
                Accuracy = OcrAccuracyStars(percentAll),
                Detail = string.Format("{0}: 화면 한 장 {1:0.00}초 · 낱말 {2:0.0}% 맞음(보통 크기 {3:0.0}%){4}",
                    MeasuredOn, seconds, percentAll, percentNormal, string.IsNullOrEmpty(note) ? "" : " · " + note)
            };
        }

        private static EngineScore Mt(double secondsPer100, int wrongPer100, string note)
        {
            return new EngineScore
            {
                Speed = TranslateSpeedStars(secondsPer100),
                Accuracy = TranslateAccuracyStars(wrongPer100),
                Detail = string.Format("{0}: 시험 문장 100개 번역 {1:0.0}초 · 뜻이 틀린 문장 {2}개{3}",
                    MeasuredOn, secondsPer100, wrongPer100, string.IsNullOrEmpty(note) ? "" : " · " + note)
            };
        }

        private static EngineScore ExternalAi(string name)
        {
            return new EngineScore
            {
                External = true,
                Detail = name + ": PC 밖 AI 로 화면 글을 보내 번역합니다(API 키·요금 필요). 점수는 재지 않았습니다."
            };
        }

        internal static EngineScore ForOcr(OcrEngineMode mode)
        {
            switch (mode)
            {
                case OcrEngineMode.PaddleXLocal:
                    // 영어 58화면 102,702자 가운데 틀린 글자 1,446자 → 98.6%(손질 전 2,811자 → 97.3%). 읽는 시간 평균 0.90초(손질 전 1.56초).
                    // 글자 기준 값이지만 별 문턱은 그대로 쓴다: 0.90초 = 별 3, 98.6% = 별 5(2026-11 값 0.95초 · 낱말 98.8% 로 매긴 별과 같음).
                    return new EngineScore
                    {
                        Speed = OcrSpeedStars(0.90),
                        Accuracy = OcrAccuracyStars(98.6),
                        Detail = MeasuredOnV6 + ": 화면 한 장 평균 0.90초 · 영어 58화면 글자 98.6% 맞음 · 영어가 아닌 줄은 읽지 못해 빠짐 " +
                            "(v6.0.0 손질 전 1.56초 · 97.3%)"
                    };
                default:
                    {
                        // 별은 2026-11 값 그대로 둔다. 같은 날·같은 화면으로 PP-OCRv4 와 견줄 수 있게 2026-12-03 값을 덧붙인다
                        // (영어 58화면 틀린 글자: 초고속 읽기 2,561자 → 97.5%, 정밀 읽기 1,958자 → 98.1%)
                        EngineScore tess = Ocr(0.57, 97.5, 98.5, "");
                        tess.Detail += " / " + MeasuredOnV6 + ": 초고속 읽기 평균 0.24초 · 영어 58화면 글자 97.5% 맞음, " +
                            "정밀 읽기(PP-OCR 과 맞춰 봄) 평균 1.21초 · 98.1%";
                        return tess;
                    }
            }
        }

        internal static EngineScore ForBackend(TranslationBackendMode mode, bool highQuality)
        {
            switch (mode)
            {
                case TranslationBackendMode.OfflineBergamot:
                    return highQuality
                        ? Mt(3.7, 6, "기본보다 느리고 정확도는 비슷함")
                        : Mt(2.8, 5, "");
                case TranslationBackendMode.ArgosLocal:
                    return highQuality
                        ? Mt(1.2, 28, "빠르지만 뜻·숫자가 틀리는 일이 많음")
                        : Mt(0.7, 28, "빠르지만 뜻·숫자가 틀리는 일이 많음");
                case TranslationBackendMode.OllamaLocal:
                    return new EngineScore { BadgeText = "점수 측정 안 함", Detail = "로컬 AI(Ollama): 시험한 PC 에 설치돼 있지 않아 점수를 재지 못했습니다. PC 안에서 동작하지만 사양에 따라 느릴 수 있습니다." };
                case TranslationBackendMode.ClaudeApi: return ExternalAi("Claude");
                case TranslationBackendMode.GeminiApi: return ExternalAi("Gemini");
                case TranslationBackendMode.DeepLApi: return ExternalAi("DeepL");
                default: return null;
            }
        }

        internal static EngineScore ForRefine(DwellRefineEngineMode mode)
        {
            switch (mode)
            {
                case DwellRefineEngineMode.OfflineHighQuality: return ForBackend(TranslationBackendMode.OfflineBergamot, true);
                case DwellRefineEngineMode.OllamaLocal: return ForBackend(TranslationBackendMode.OllamaLocal, false);
                case DwellRefineEngineMode.ClaudeApi: return ExternalAi("Claude");
                case DwellRefineEngineMode.GeminiApi: return ExternalAi("Gemini");
                case DwellRefineEngineMode.DeepLApi: return ExternalAi("DeepL");
                case DwellRefineEngineMode.AutoBest:
                    return new EngineScore { BadgeText = "연결 상태에 따라 다름", Detail = "AI 가 연결돼 있으면 PC 밖 AI, 없으면 PC 안 정밀 번역(Bergamot 고품질)을 씁니다." };
                default: return null;
            }
        }

        internal static StyleInfo ForStyle(OverlayStyleMode mode)
        {
            switch (mode)
            {
                case OverlayStyleMode.UnifiedReading:
                    return new StyleInfo
                    {
                        Name = "읽기 편하게",
                        Good = "글자 크기를 본문·작은 글·소제목·제목 4단계로 맞추고 색을 단순하게 해 읽기 쉬움",
                        Bad = "원래 화면과 모양이 달라 보임(특이한 크기·강조 색이 줄어듦)",
                        When = "긴 기사·설명서처럼 글을 읽는 화면"
                    };
                case OverlayStyleMode.StrictOriginal:
                    return new StyleInfo
                    {
                        Name = "원본 그대로",
                        Good = "줄마다 원래 글자 크기·색을 그대로 따름",
                        Bad = "같은 목록인데 줄마다 글자 크기가 들쭉날쭉할 수 있음",
                        When = "디자인·도면 설명처럼 원래 모양이 중요한 화면"
                    };
                default:
                    return new StyleInfo
                    {
                        Name = "원본처럼 (추천)",
                        Good = "원래 크기·색을 따르면서 같은 줄·같은 목록은 크기를 맞춰 깔끔함",
                        Bad = "아주 특이한 글자 크기·색은 비슷한 것으로 바뀔 수 있음",
                        When = "대부분의 화면(기본값, 175곳 시험에 쓴 설정)"
                    };
            }
        }

        internal static string Stars(int n)
        {
            if (n < 0) n = 0;
            if (n > 5) n = 5;
            return new string('★', n) + new string('☆', 5 - n);
        }

        // 칸이 좁을 때 쓰는 더 짧은 점수 글
        internal static string CompactBadge(EngineScore score)
        {
            if (score == null) return "";
            if (score.BadgeText != null) return score.BadgeText;
            if (score.External) return "PC 밖 AI";
            if (!score.Measured) return "측정 못 함";
            return "속도★" + score.Speed + " 정확★" + score.Accuracy;
        }

        // 고르기 칸 오른쪽에 붙는 짧은 점수 글
        internal static string Badge(EngineScore score)
        {
            if (score == null) return "";
            if (score.BadgeText != null) return score.BadgeText;
            if (score.External) return "PC 밖 AI · 점수 없음";
            if (!score.Measured) return "측정 못 함";
            return "속도 " + Stars(score.Speed) + "  정확도 " + Stars(score.Accuracy);
        }

        // 고르기 칸(ComboBox)의 각 줄에 이름은 왼쪽, 점수는 오른쪽에 그린다. 고른 항목의 실측 숫자는 말풍선으로 보인다.
        internal static void AttachScoreDrawing(ComboBox box, Func<object, EngineScore> scoreOf, ToolTip tip)
        {
            box.DrawMode = DrawMode.OwnerDrawFixed;
            box.ItemHeight = Math.Max(box.ItemHeight, box.Font.Height + 4);
            // v6.0.2 배율을 바꿔 글자가 커지면 칸 높이도 같이 키운다(150%·175% 화면에서 글자 아래가 잘리던 문제)
            box.FontChanged += delegate { box.ItemHeight = Math.Max(1, box.Font.Height + 4); };
            box.DrawItem += delegate(object sender, DrawItemEventArgs e)
            {
                e.DrawBackground();
                if (e.Index < 0 || e.Index >= box.Items.Count) return;
                object item = box.Items[e.Index];
                bool selected = (e.State & DrawItemState.Selected) == DrawItemState.Selected;
                Color fore = selected ? SystemColors.HighlightText : box.ForeColor;
                Color muted = selected ? SystemColors.HighlightText : Color.FromArgb(178, 112, 0);
                EngineScore sc = scoreOf(item);
                string badge = Badge(sc);
                Rectangle r = e.Bounds;
                int badgeW = 0;
                if (badge.Length > 0)
                {
                    badgeW = TextRenderer.MeasureText(e.Graphics, badge, box.Font, r.Size, TextFormatFlags.NoPadding).Width + 6;
                    int nameW = TextRenderer.MeasureText(e.Graphics, item.ToString(), box.Font, r.Size, TextFormatFlags.NoPadding).Width;
                    if (r.Width - badgeW - 8 < nameW)
                    {
                        // 이름이 잘릴 만큼 좁으면 별점을 짧게(예: 속도★3 정확★4) 줄인다
                        badge = CompactBadge(sc);
                        badgeW = TextRenderer.MeasureText(e.Graphics, badge, box.Font, r.Size, TextFormatFlags.NoPadding).Width + 6;
                    }
                    var br = new Rectangle(r.Right - badgeW - 2, r.Top, badgeW, r.Height);
                    TextRenderer.DrawText(e.Graphics, badge, box.Font, br, muted,
                        TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
                }
                var nr = new Rectangle(r.Left + 3, r.Top, Math.Max(10, r.Width - badgeW - 8), r.Height);
                TextRenderer.DrawText(e.Graphics, item.ToString(), box.Font, nr, fore,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
                e.DrawFocusRectangle();
            };
            if (tip != null)
            {
                EventHandler refreshTip = delegate
                {
                    EngineScore s = box.SelectedItem != null ? scoreOf(box.SelectedItem) : null;
                    tip.SetToolTip(box, s != null && !string.IsNullOrEmpty(s.Detail) ? s.Detail : "");
                };
                box.SelectedIndexChanged += refreshTip;
                refreshTip(box, EventArgs.Empty);
            }
        }

        // 스타일 고르기 칸: 펼치면 각 줄 아래에 좋은 점·아쉬운 점을 작은 글씨로 보여 준다.
        internal static void AttachStyleDrawing(ComboBox box, Func<object, StyleInfo> infoOf, ToolTip tip)
        {
            box.DrawMode = DrawMode.OwnerDrawVariable;
            // v6.0.2 줄 높이·작은 글자를 지금 글꼴에서 그때그때 계산한다(창 배율을 바꾼 뒤에도 줄이 겹치지 않게)
            Font small = null;
            Font smallFor = null;
            Func<Font> smallFont = delegate
            {
                if (small == null || !ReferenceEquals(smallFor, box.Font))
                {
                    if (small != null) small.Dispose();
                    smallFor = box.Font;
                    float minSize = box.Font.Unit == GraphicsUnit.Pixel ? 10f : 7.5f;
                    small = new Font(box.Font.FontFamily, Math.Max(minSize, box.Font.Size * 0.91f), FontStyle.Regular, box.Font.Unit);
                }
                return small;
            };
            Func<int> singleH = delegate { return box.Font.Height + 4; };
            Func<int> rowHeight = delegate { return singleH() + smallFont().Height * 2 + 6; };
            box.ItemHeight = singleH();
            box.FontChanged += delegate { box.ItemHeight = singleH(); };
            box.MeasureItem += delegate(object sender, MeasureItemEventArgs e)
            {
                e.ItemHeight = rowHeight();
            };
            // v5.3.36 펼치면 세 가지가 한 번에 다 보이게: 목록 높이 = 항목 수 × 한 칸 높이 (기본 106px 이면 한 개만 보였음)
            box.IntegralHeight = false;
            EventHandler fitHeight = delegate
            {
                int count = Math.Max(1, Math.Min(box.Items.Count, 8));
                box.DropDownHeight = count * rowHeight() + 4;
            };
            box.DropDown += fitHeight;
            fitHeight(box, EventArgs.Empty);
            box.DrawItem += delegate(object sender, DrawItemEventArgs e)
            {
                e.DrawBackground();
                if (e.Index < 0 || e.Index >= box.Items.Count) return;
                object item = box.Items[e.Index];
                StyleInfo info = infoOf(item);
                bool selected = (e.State & DrawItemState.Selected) == DrawItemState.Selected;
                bool inEdit = (e.State & DrawItemState.ComboBoxEdit) == DrawItemState.ComboBoxEdit;
                Color fore = selected ? SystemColors.HighlightText : box.ForeColor;
                Color muted = selected ? SystemColors.HighlightText : Color.FromArgb(96, 106, 116);
                Rectangle r = e.Bounds;
                int single = singleH();
                Font smallNow = smallFont();
                var nameRect = new Rectangle(r.Left + 3, r.Top, r.Width - 6, inEdit ? r.Height : single);
                TextRenderer.DrawText(e.Graphics, item.ToString(), box.Font, nameRect, fore,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
                if (!inEdit && info != null)
                {
                    var l1 = new Rectangle(r.Left + 10, r.Top + single, r.Width - 14, smallNow.Height + 2);
                    var l2 = new Rectangle(r.Left + 10, r.Top + single + smallNow.Height + 2, r.Width - 14, smallNow.Height + 2);
                    TextRenderer.DrawText(e.Graphics, "좋은 점: " + info.Good, smallNow, l1, muted,
                        TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
                    TextRenderer.DrawText(e.Graphics, "아쉬운 점: " + info.Bad, smallNow, l2, muted,
                        TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
                }
                e.DrawFocusRectangle();
            };
            if (tip != null)
            {
                EventHandler refreshTip = delegate
                {
                    StyleInfo s = box.SelectedItem != null ? infoOf(box.SelectedItem) : null;
                    tip.SetToolTip(box, s != null ? s.ToolTip : "");
                };
                box.SelectedIndexChanged += refreshTip;
                refreshTip(box, EventArgs.Empty);
            }
        }
    }
}
