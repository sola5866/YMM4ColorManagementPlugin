using YMM4ColorManagementPlugin.ColorPipeline.Frames.State;
using YMM4ColorManagementPlugin.ColorPipeline.Frames.Use;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Frames.Updates
{
    /// <summary>利用側を呼び出す前に取り出した、確定済みの Update の処理範囲を表します。
    /// 取り消しと完了を確認できない場合の終了を扱います。通常のネイティブ完了は別経路で処理します。</summary>
    internal sealed partial class FrameUpdateClaim(FrameStateOwner owner, FrameSourceRead read, PendingFrameUpdateBatch[] batches) : IDisposable
    {
        private enum Phase
        {
            Open, ConsumerStarted, Ending, Returned, Unknown, NativeHold, Completed
        }
        private readonly object gate = new();
        private Phase phase;
        private bool drawCreating;
        private int nativeCalls;
        private bool unknownRequested;
        private readonly TaskCompletionSource terminal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal FrameSourceRead Read { get; } = read;
        internal FrameSourceHandle Source => Read.Source;
        internal FrameStamp Frame => Read.Token.Frame;
        internal ExecutionContextStamp Context => Read.Token.Context;
        internal IReadOnlyList<PendingFrameUpdateBatch> Batches { get; } = Array.AsReadOnly(batches);
        internal IReadOnlyList<IFrameReadTicket> Tickets => Read.Tickets;
        internal Task Completion => terminal.Task;
        internal bool IsNormallyCompleted
        {
            get
            {
                lock (gate)
                {
                    return (phase is Phase.Completed or Phase.Returned) && nativeCalls == 0 && !drawCreating && !unknownRequested;
                }
            }
        }
        internal FrameDrawAttachment? DrawAttachment
        {
            get; private set;
        }
        internal void AttachDraw(IColorFrame borrowedRoot, bool selectedItem = false)
        {
            ArgumentNullException.ThrowIfNull(borrowedRoot);
            FrameDrawAttachment record;
            lock (gate)
            {
                EnsureThread();
                if (phase != Phase.Open || drawCreating || DrawAttachment is not null)
                {
                    throw new InvalidOperationException("Draw factory admission closed.");
                }

                record = new();
                DrawAttachment = record;
                drawCreating = true;
            }
            try
            {
                owner.AttachDraw(this, borrowedRoot, record, selectedItem);
            }
            catch (Exception failure)
            {
                if (!record.Started)
                {
                    lock (gate)
                    {
                        DrawAttachment = null;
                    }
                }
                else if (record.Failure is null)
                {
                    record.Fail(failure);
                }

                throw;
            }
            finally
            {
                lock (gate)
                {
                    drawCreating = false;
                }
            }
        }
        internal bool CanCommitNative => owner.CanStartClaim(this);
        internal void MarkConsumerStarted()
        {
            lock (gate)
            {
                EnsureThread();
                if (phase != Phase.Open || drawCreating || DrawAttachment is { Validated: false }
                    || !owner.CanStartClaim(this))
                {
                    throw new InvalidOperationException("Claim consumer admission closed.");
                }

                phase = Phase.ConsumerStarted;
            }
        }
        internal bool Rollback()
        {
            lock (gate)
            {
                if (phase == Phase.Returned)
                {
                    return true;
                }

                EnsureThread();
                if (phase != Phase.Open || drawCreating)
                {
                    throw new InvalidOperationException("Claim rollback is only legal before the consumer starts.");
                }

                phase = Phase.Ending;
            }
            var returned = owner.TryReturnClaim(this);
            if (!returned)
            {
                owner.CloseSource(Source);
            }

            try
            {
                Read.Dispose();
            }
            catch (Exception failure) { terminal.TrySetException(failure); throw; }
            lock (gate)
            {
                phase = returned ? Phase.Returned : Phase.Unknown;
            }

            if (returned)
            {
                terminal.TrySetResult();
            }
            else
            {
                _ = CompleteUnknownAsync();
            }

            return returned;
        }
        internal Task Abort()
        {
            lock (gate)
            {
                if (phase is Phase.Returned or Phase.Ending or Phase.Unknown or Phase.Completed)
                {
                    return terminal.Task;
                }

                EnsureThread();
                if (drawCreating)
                {
                    throw new InvalidOperationException("Claim factory is still borrowing its reader.");
                }

                if (nativeCalls != 0)
                {
                    unknownRequested = true;
                    phase = Phase.Unknown;
                    owner.CloseSource(Source);
                    _ = CompleteUnknownAsync();
                    return terminal.Task;
                }
                phase = Phase.Ending;
            }
            owner.CloseSource(Source);
            try
            {
                Read.Dispose();
            }
            catch (Exception failure) { terminal.TrySetException(failure); throw; }
            lock (gate)
            {
                phase = Phase.Unknown;
            }

            _ = CompleteUnknownAsync();
            return terminal.Task;
        }
        private async Task CompleteUnknownAsync()
        {
            // CPU 読取りがすべて終了してから、ソースの保持元だけが完了を確認できない場合の終了処理を始める。
            // ソースの Closure が、ルートと要求の全バッチおよび FrameSet の後処理失敗を収集する。
            // 要求が空の場合も、ここで待つだけではプロバイダーの実行や GPU 完了は起きない。
            try
            {
                await Source.Closure.ConfigureAwait(false);
                terminal.TrySetResult();
            }
            catch (Exception failure) { terminal.TrySetException(failure); }
        }
        // すべての CPU 読取りと操作が終了した後、ソース側のロックの外から呼ばれる。
        // ソース主導の終了は NativeHold も閉じる。
        // 取り除いた保持元に対する Abort や、別スレッドで取得したリーダーの解放は行わない。
        internal void SourceCpuDrained()
        {
            lock (gate)
            {
                if (phase is Phase.Returned or Phase.Completed or Phase.Unknown)
                {
                    return;
                }

                unknownRequested = true;
                phase = Phase.Unknown;
            }
            _ = CompleteUnknownAsync();
        }
        private void EnsureThread()
        {
            if (!owner.IsExactClaim(this))
            {
                throw new InvalidOperationException("Foreign, forged or closed claim.");
            }

            if (Read.Thread != Environment.CurrentManagedThreadId)
            {
                // EndRead は受け付けを失敗にするが、元の CPU チケットは取得したスレッドに残す。
                Read.Dispose();
                throw new SynchronizationLockException("Claim must close on its acquiring thread.");
            }
        }
        public void Dispose() => Abort();
    }
}
