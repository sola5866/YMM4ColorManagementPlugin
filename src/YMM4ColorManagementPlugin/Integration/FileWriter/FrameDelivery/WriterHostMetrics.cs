using System.Diagnostics;
using System.IO;
using System.Text.Json;
using YMM4ColorManagementPlugin.ColorPipeline.Export.Execution;
using YMM4ColorManagementPlugin.Rendering.DirectX.Writers;

namespace YMM4ColorManagementPlugin.Integration.FileWriter.FrameDelivery
{
    /// <summary>管理接続した Writer の更新とキャプチャを、書き出し操作ごとに記録します。</summary>
    internal sealed class WriterHostMetrics
    {
        private readonly record struct Interval(long Seq, string Stage, long Start, long End, int Thread);

        private readonly string directory;
        private readonly Interval[] events = new Interval[65536];
        private readonly Action<long, string, long, long> record;
        private long count;

        private WriterHostMetrics(string directory)
        {
            this.directory = directory;
            record = Record;
        }

        internal static WriterHostMetrics? TryCreate()
        {
            try
            {
                var directory = Environment.GetEnvironmentVariable("YMM4_CM_WRITER_METRICS_DIRECTORY");
                return string.IsNullOrWhiteSpace(directory) ? null : new(Path.GetFullPath(directory));
            }
            catch
            {
                // 診断用の設定やバッファ確保の失敗で書き出しを中断しない。
                return null;
            }
        }

        internal WriterFrameTiming Observe(long sequence) => new(sequence, record);

        private void Record(long sequence, string stage, long start, long end)
        {
            var index = Interlocked.Increment(ref count) - 1;
            if (index < events.Length)
            {
                events[index] = new(sequence, stage, start, end, Environment.CurrentManagedThreadId);
            }
        }

        // 映像の受付と Writer の終了処理が完了してから、描画ロックの外でまとめて保存する。
        internal void Finish(WriterSession session, Exception? failure)
        {
            try
            {
                // 同梱 Writer も接続時に受け取る操作 ID で、別々のファイルを突き合わせる。
                var context = session.Context;
                var job = context.OperationToken;
                Directory.CreateDirectory(directory);
                using var file = new FileStream(Path.Combine(directory, $"host-{job}.jsonl"), FileMode.CreateNew, FileAccess.Write);
                using var output = new StreamWriter(file);
                output.WriteLine(JsonSerializer.Serialize(new
                {
                    kind = "session",
                    version = 1,
                    job,
                    source = "integration",
                    clockHz = Stopwatch.Frequency,
                    width = context.Width,
                    height = context.Height,
                }));
                var recorded = Math.Min(count, events.Length);
                for (var i = 0; i < recorded; i++)
                {
                    var span = events[i];
                    output.WriteLine(JsonSerializer.Serialize(new
                    {
                        kind = "span",
                        job,
                        seq = span.Seq,
                        stage = span.Stage,
                        start = span.Start,
                        end = span.End,
                        thread = span.Thread,
                    }));
                }
                output.WriteLine(JsonSerializer.Serialize(new
                {
                    kind = "end",
                    job,
                    result = failure is null ? "completed" : failure is OperationCanceledException ? "cancelled" : "failed",
                    inputFrames = session.NextSequence,
                    droppedEvents = count - recorded,
                }));
            }
            catch
            {
                // ログの保存先に書けなくても、確定した出力や元の例外はそのまま返す。
            }
        }
    }
}
