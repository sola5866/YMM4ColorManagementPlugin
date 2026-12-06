using System.Collections.Concurrent;
using System.Diagnostics;

namespace YMM4ColorManagementPlugin.Preview.Diagnostics
{
    internal static class WindowsDisplayPerformanceDiagnostics
    {
        internal const string EnvironmentVariable = "YMM4_WINDOWS_DISPLAY_PERFORMANCE";
        private static readonly WindowsDisplayPerformanceCollector Collector = new(string.Equals(
            Environment.GetEnvironmentVariable(EnvironmentVariable), "1", StringComparison.Ordinal), Publish);

        internal static bool Enabled => Collector.Enabled;
        internal static long StartTimestamp() => Enabled ? Stopwatch.GetTimestamp() : 0;
        internal static void Record(string stage, long startTimestamp, bool succeeded)
        {
            if (startTimestamp != 0 && Enabled)
            {
                Collector.RecordMilliseconds(stage, Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds, succeeded);
            }
        }
        internal static void RecordInstant(string stage, bool succeeded = true) => Collector.RecordInstant(stage, succeeded);

        private static void Publish(WindowsDisplayPerformanceSnapshot snapshot) => WindowsPipelineDiagnosticLog.Write(new
        {
            timestamp = DateTimeOffset.Now,
            plugin = "YMM4ColorManagementPlugin.Preview.ColorManagement",
            kind = "windows-display-performance-window",
            stage = snapshot.Stage,
            sampleCount = snapshot.SampleCount,
            successCount = snapshot.SuccessCount,
            averageMilliseconds = snapshot.AverageMilliseconds,
            p95Milliseconds = snapshot.P95Milliseconds,
            maximumMilliseconds = snapshot.MaximumMilliseconds,
        });
    }

    // インスタンスが保持する観測件数には上限を設ける。試験は独自の通知先を渡すため、
    // 本番のプロセス全体で使う収集器の設定とは独立する。
    internal sealed class WindowsDisplayPerformanceCollector(bool enabled, Action<WindowsDisplayPerformanceSnapshot> observer)
    {
        private const int WindowSize = 120;

        private sealed class Window
        {
            private readonly object gate = new();
            private readonly double[] elapsed = new double[WindowSize];
            private int count;
            private int successes;

            internal bool Record(
                string stage,
                double milliseconds,
                bool succeeded,
                out WindowsDisplayPerformanceSnapshot snapshot)
            {
                lock (gate)
                {
                    elapsed[count++] = Math.Max(0, milliseconds);
                    if (succeeded)
                    {
                        successes++;
                    }

                    if (count < WindowSize)
                    {
                        snapshot = default;
                        return false;
                    }

                    var sorted = elapsed.ToArray();
                    Array.Sort(sorted);
                    snapshot = new(
                        stage,
                        count,
                        successes,
                        elapsed.Average(),
                        sorted[(int)Math.Ceiling(sorted.Length * 0.95) - 1],
                        sorted[^1]);
                    count = 0;
                    successes = 0;
                    return true;
                }
            }
        }

        private readonly ConcurrentDictionary<string, Window> windows = new(StringComparer.Ordinal);
        internal bool Enabled { get; } = enabled;
        internal void RecordInstant(string stage, bool succeeded = true)
        {
            if (Enabled)
            {
                RecordMilliseconds(stage, 0, succeeded);
            }
        }

        internal void RecordMilliseconds(string stage, double milliseconds, bool succeeded)
        {
            if (!Enabled)
            {
                return;
            }

            var window = windows.GetOrAdd(stage, static _ => new Window());
            if (!window.Record(stage, milliseconds, succeeded, out var snapshot))
            {
                return;
            }

            try
            {
                observer(snapshot);
            }
            catch (Exception) { /* 診断通知に失敗してもプレビューの結果を保つ。 */ }
        }
    }
}
