using YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Contracts;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Diagnostics;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.VideoOutput;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution
{
    internal sealed partial class FfmpegVideoInputSession
    {
        /// <summary>フレーム要求を取り消し、所有する資源の解放を開始する。</summary>
        internal void Dispose()
        {
            lock (requestGate)
            {
                latestUpdateGeneration++;
                activePreviewDecode?.Cancel();
            }
            lock (gate)
            {
                if (Interlocked.Exchange(ref disposed, 1) != 0)
                {
                    return;
                }

                preparedPreviewCursor = null;

                var errors = new List<Exception>();
                InputResourceCleanup.TryDispose(() => pendingFrame?.Dispose(), errors);
                pendingFrame = null;
                InputResourceCleanup.TryDispose(outputGraph.Dispose, errors);
                if (errors.Count != 0)
                {
                    InputResourceCleanup.TryDispose(() => standardFrame?.Quarantine(), errors);
                }

                InputResourceCleanup.TryDispose(() => standardFrame?.Dispose(), errors);
                standardFrame = null;
                InputResourceCleanup.TryDispose(standardOutput.Dispose, errors);
                InputResourceCleanup.TryDispose(executionRoutes.Dispose, errors);
                InputResourceCleanup.TryDispose(outputContext.Dispose, errors);
                preparedPlan = null;
                prefetchedPlan = null;
                InputResourceCleanup.TryDispose(() => resolvedFrame?.Dispose(), errors);
                InputResourceCleanup.TryDispose(decoder.Dispose, errors);
                _ = FinishCompletionAsync(CompleteCleanupAsync(Task.WhenAll(standardCleanup),
                    decoder.CleanupCompletion, errors.ToArray(), resourceInventoryLease));
                if (errors.Count != 0)
                {
                    throw new AggregateException("The FFmpeg video input session could not be fully disposed.", errors);
                }
            }
        }

        private async Task FinishCompletionAsync(Task cleanup)
        {
            try
            {
                await cleanup.ConfigureAwait(false);
                completion.TrySetResult();
            }
            catch (Exception error) { completion.TrySetException(error); }
        }
        private static async Task CompleteCleanupAsync(Task frameCompletion, Task decoderCompletion, Exception[] errors,
            VideoInputResourceInventory.SourceLease? diagnosticLease)
        {
            var failures = new List<Exception>(errors);
            foreach (var task in new[] { frameCompletion, decoderCompletion })
            {
                try
                {
                    await task.ConfigureAwait(false);
                }
                catch (Exception error) { failures.Add(error); }
            }
            // 診断スコープを閉じても、片付けの失敗を成功として扱わない。
            // 診断用 COM と隔離中の GPU 資源には、それぞれ独立した寿命がある。
            if (diagnosticLease is not null)
            {
                InputResourceCleanup.TryDispose(diagnosticLease.Dispose, failures);
            }

            if (failures.Count != 0)
            {
                throw new AggregateException("Video source cleanup failed.", failures);
            }
        }

        private void TrackStandardCleanup(Task task)
        {
            standardCleanup.RemoveAll(static previous => previous.IsCompletedSuccessfully);
            if (!task.IsCompletedSuccessfully)
            {
                standardCleanup.Add(task);
            }
        }

        private sealed class BitmapBrushUpdate(FfmpegVideoInputSession owner,
            Action<TimeSpan, StandardSrgbVideoFrame?> publish, bool keepSourceColor, Action<TimeSpan, RawVideoFrame?>? publishSource) : IDisposable
        {
            private bool closed;
            internal readonly int Thread = Environment.CurrentManagedThreadId;
            internal bool KeepSourceColor { get; } = keepSourceColor;
            internal Action<TimeSpan, RawVideoFrame?>? PublishSource { get; } = publishSource;
            internal void Publish(TimeSpan time, StandardSrgbVideoFrame? frame) => publish(time, frame);
            public void Dispose()
            {
                lock (owner.gate)
                {
                    if (closed)
                    {
                        return;
                    }

                    if (Thread != Environment.CurrentManagedThreadId || !ReferenceEquals(owner.bitmapBrush, this))
                    {
                        throw new InvalidOperationException("Bitmap brush video update scope changed.");
                    }

                    owner.bitmapBrush = null;
                    closed = true;
                }
            }
        }
    }
}
