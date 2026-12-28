using System;
using System.Diagnostics;
using System.Threading.Tasks;

namespace Lumi
{
    internal static class ProcessTimeout
    {
        // 자식 프로그램의 출력을 '정해진 시간까지만' 읽는다.
        // (예전에는 ReadToEnd 가 먼저 돌아서, 자식이 멈추면 시간 제한 없이 루미도 같이 멈췄다)
        // 시간이 넘으면 자식을 끝내고, 그때까지 읽은 것이 없으면 빈 글자를 돌려준다.
        internal static string ReadStdout(Process proc, int timeoutMs)
        {
            if (proc == null) return "";
            Task<string> reader = proc.StandardOutput.ReadToEndAsync();
            bool finished = false;
            try { finished = reader.Wait(timeoutMs); }
            catch (AggregateException) { }
            if (!finished)
            {
                try { if (!proc.HasExited) proc.Kill(); } catch { }
                try { reader.Wait(1000); } catch { }
                return reader.Status == TaskStatus.RanToCompletion ? (reader.Result ?? "") : "";
            }
            try { proc.WaitForExit(2000); } catch { }
            return reader.Status == TaskStatus.RanToCompletion ? (reader.Result ?? "") : "";
        }
    }
}
