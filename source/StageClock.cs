using System;
using System.Globalization;

namespace Lumi
{
    // v6.0.3 번역에 걸린 시간: 1차 번역과 2차 번역을 따로 재고, 다 끝나면 둘을 더해 '최종'으로 보여 준다.
    //  1차와 2차 사이에 화면이 멈추기를 기다리는 시간(기본 1초)은 번역하는 시간이 아니므로 넣지 않는다.
    internal sealed class StageClock
    {
        private int stage1Ms = -1; // -1 = 아직 재지 않음
        private int stage2Ms = -1;

        internal int Stage1Ms { get { return stage1Ms; } }
        internal int Stage2Ms { get { return stage2Ms; } }

        internal void Reset()
        {
            stage1Ms = -1;
            stage2Ms = -1;
        }

        // 1차가 새로 끝나면 예전 2차 시간은 지난 화면 것이므로 버린다
        internal void SetStage1(int ms)
        {
            stage1Ms = Math.Max(0, ms);
            stage2Ms = -1;
        }

        internal void SetStage2(int ms)
        {
            stage2Ms = Math.Max(0, ms);
        }

        // 0.1초 단위. 끝난 단계는 아무리 빨라도 0.1초로 적는다('0.0초'로 보이지 않게)
        private static int Tenths(int ms)
        {
            return Math.Max(1, (int)Math.Round(ms / 100.0, MidpointRounding.AwayFromZero));
        }

        private static string FormatTenths(int tenths)
        {
            return (tenths / 10.0).ToString("0.0", CultureInfo.InvariantCulture) + "초";
        }

        internal static string Format(int ms) { return FormatTenths(Tenths(ms)); }

        // 지금 올라가는 중인 숫자 (0.0초부터)
        internal static string FormatLive(int ms)
        {
            return FormatTenths(Math.Max(0, ms) / 100);
        }

        // 진행 글 앞부분. 뒤에 올라가는 숫자를 붙여 쓴다
        internal string Stage1LivePrefix { get { return "1차 번역 "; } }
        internal string Stage2LivePrefix
        {
            get { return stage1Ms >= 0 ? "1차 " + Format(stage1Ms) + " · 2차 번역 " : "2차 번역 "; }
        }

        internal string WaitingText { get { return "1차 " + Format(Math.Max(0, stage1Ms)) + " · 2차 대기"; } }

        // 화면에 보인 1차·2차 숫자를 그대로 더한 값 (0.4초 + 1.2초 = 1.6초 로 딱 맞게)
        internal string TotalText
        {
            get
            {
                int total = 0;
                if (stage1Ms >= 0) total += Tenths(stage1Ms);
                if (stage2Ms >= 0) total += Tenths(stage2Ms);
                return total > 0 ? "최종 " + FormatTenths(total) : "";
            }
        }
    }
}
