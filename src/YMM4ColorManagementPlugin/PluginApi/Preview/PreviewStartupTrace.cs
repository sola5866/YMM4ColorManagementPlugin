using System.Diagnostics;

namespace YMM4ColorManagementPlugin.PluginApi.Preview
{
    // 有効化した場合だけ、保持量を制限して起動状況を観測する。選択、ネイティブパッチ、
    // フレーム状態は変更しない。プロセス内の観測順には共有 API アセンブリを使う。
    internal static class PreviewStartupTrace
    {
        private static readonly bool enabled = Environment.GetEnvironmentVariable("YMM4_CM_TRACE_PREVIEW_STARTUP") == "1";
        private static int sequence;
        internal static bool Enabled => enabled;
        internal static void Record(string stage, long host = 0, long owner = 0, string detail = "")
        {
            if (!enabled)
            {
                return;
            }

            var next = Interlocked.Increment(ref sequence);
            if (next > 256)
            {
                return;
            }

            try
            {
                Trace.WriteLine($"CM_PREVIEW_STARTUP|1|{next}|{Stopwatch.GetTimestamp()}|{Environment.CurrentManagedThreadId}|{stage}|{host}|{owner}|{detail}");
            }
            catch (Exception error) { Debug.WriteLine(error); } // 観測に失敗しても、起動結果と後片付けは変えない。
        }
    }
}
