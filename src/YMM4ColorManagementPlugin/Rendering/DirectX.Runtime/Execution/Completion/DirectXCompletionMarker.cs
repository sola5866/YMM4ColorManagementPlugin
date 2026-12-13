using YMM4ColorManagementPlugin.PluginApi.Frames;
using SharpGen.Runtime;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Retirement;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion
{
    /// <summary>一つの実際のキュー進行位置を固定して保持します。登録・Flush・CPU 側の閉鎖とは独立して、クエリで完了を確認します。</summary>
    internal sealed class DirectXCompletionMarker : IDisposable
    {
        private enum Phase
        {
            Created, Enqueued, Completed, Unknown, Disposed
        }
        private static readonly object retentionGate = new();
        private static readonly HashSet<DirectXCompletionMarker> failed = [];
        private readonly object gate = new();
        private readonly DirectXFrameIdentityOwner owner;
        private readonly int thread = Environment.CurrentManagedThreadId;
        private DirectXCompletionResources? resources;
        private readonly bool reuseResources;
        private IDisposable? nativeUse;
        private ID2D1DeviceContext? context => resources?.Context;
        private ID3D11Device1? device => resources?.Device;
        private ID3D11DeviceContext? queue => resources?.Queue;
        private ID3D11Query? query => resources?.Query;
        private Phase phase;
        private bool nativePollStarted;
        private SubmissionBatch? submissionBatch;
        private Func<bool>? acceptedSubmission;
        internal bool ReusedAcceptedSubmissionForTests => acceptedSubmission is not null;
        // 変換処理自身のキュー進行位置を記録するのは、新しいマーカーだけ。
        // キャッシュにある完了済みの証明を新しい送信には使わない。
        internal bool MatchesFreshImageSubmission(ID2D1DeviceContext exactContext, ID3D11DeviceContext1 exactQueue)
        {
            lock (gate)
            {
                if (phase != Phase.Created || Guard(Stamp) != CompositeFrameStatus.Success
                    || context!.NativePointer != exactContext.NativePointer)
                {
                    return false;
                }

                using var normalized = exactQueue.QueryInterface<ID3D11DeviceContext>();
                return normalized.NativePointer == queue!.NativePointer;
            }
        }
        // 発行前のクエリには隔離すべき GPU 作業がない。コマンドリストを送信する前に
        // 失敗することがある画像の準備に限って使う。
        internal void DisposeImagePreparation()
        {
            lock (gate)
            {
                if (phase == Phase.Created)
                {
                    CleanupUnsubmitted();
                }
                else
                {
                    Dispose();
                }
            }
        }
        internal bool TryCompleteAcceptedSubmission(ID3D11DeviceContext1 exactQueue, ColorEncodingCandidate candidate, ColorEncodingInputCapture capture)
        {
            lock (gate)
            {
                if (Guard(Stamp) != CompositeFrameStatus.Success || phase != Phase.Created)
                {
                    return false;
                }

                using var native = exactQueue.QueryInterface<ID3D11DeviceContext>();
                if (native.NativePointer != queue!.NativePointer)
                {
                    return false;
                }

                var epoch = candidate.ValidationEpoch;
                var captureEpoch = capture.SubmissionEpoch;
                var pointer = exactQueue.NativePointer;
                bool Current() => candidate.ProvesAcceptedSubmission(pointer, epoch, capture, captureEpoch);
                if (!Current())
                {
                    return false;
                }

                acceptedSubmission = Current;
                phase = Phase.Completed;
                return true;
            }
        }
        internal bool TryCompleteCapturedSubmission(ID3D11DeviceContext1 exactQueue, ColorEncodingInputCapture capture)
        {
            lock (gate)
            {
                if (Guard(Stamp) != CompositeFrameStatus.Success || phase != Phase.Created)
                {
                    return false;
                }

                using var native = exactQueue.QueryInterface<ID3D11DeviceContext>();
                if (native.NativePointer != queue!.NativePointer)
                {
                    return false;
                }

                var epoch = capture.SubmissionEpoch;
                var pointer = exactQueue.NativePointer;
                var d2d = context!.NativePointer;
                bool Current() => capture.ProvesCompletedSubmission(d2d, pointer, epoch);
                if (!Current())
                {
                    return false;
                }

                acceptedSubmission = Current;
                phase = Phase.Completed;
                return true;
            }
        }
        // 可能なら、受理済みの同じコピー送信を再利用する。再利用の可否の検査と通常の登録は、
        // 失敗を同じステータス経路に返す。
        internal CompositeFrameStatus EnqueueAcceptedSubmission(ExecutionContextStamp exact, ID3D11DeviceContext1 exactQueue,
            ColorEncodingCandidate candidate, ColorEncodingInputCapture capture)
        {
            lock (gate)
            {
                try
                {
                    if (exact == Stamp)
                    {
                        TryCompleteAcceptedSubmission(exactQueue, candidate, capture);
                    }

                    return Enqueue(exact);
                }
                catch (Exception failure) { Failure = failure; Isolate(); return CompositeFrameStatus.Unavailable; }
            }
        }
        internal ExecutionContextStamp Stamp
        {
            get;
        }
        internal Exception? Failure
        {
            get; private set;
        }
        internal int MarkerEnqueues
        {
            get; private set;
        }
        internal int NativeMarkerEnqueues { get; private set; }
        internal int NativeCompletionSuccesses { get; private set; }
        internal Action? BeforeNativeValidationForTests
        {
            get; set;
        }
        internal Action? BeforeBatchFlushForTests
        {
            get; set;
        }
        private DirectXCompletionMarker(DirectXFrameIdentityOwner owner, bool reuseResources)
        {
            this.owner = owner;
            this.reuseResources = reuseResources;
            Stamp = owner.Stamp;
        }
        internal static DirectXCompletionMarker Acquire(DirectXFrameIdentityOwner owner, ID2D1DeviceContext borrowed,
            Action<DirectXCompletionMarker, string>? acquisitionProbeForTests = null)
            => AcquireCore(owner, borrowed, acquisitionProbeForTests, false);
        internal static DirectXCompletionMarker Acquire(DirectXFrameIdentityOwner owner, ID2D1DeviceContext borrowed, bool reuseResources)
            => AcquireCore(owner, borrowed, null, reuseResources);
        private static DirectXCompletionMarker AcquireCore(DirectXFrameIdentityOwner owner, ID2D1DeviceContext borrowed,
            Action<DirectXCompletionMarker, string>? acquisitionProbeForTests, bool reuseResources)
        {
            ArgumentNullException.ThrowIfNull(owner);
            ArgumentNullException.ThrowIfNull(borrowed);
            if (!owner.IsCurrent(borrowed))
            {
                throw new InvalidOperationException("Native query requires the issued live context.");
            }

            var value = new DirectXCompletionMarker(owner, reuseResources && acquisitionProbeForTests is null);
            try
            {
                value.nativeUse = owner.RetainUse();
                if (value.reuseResources)
                {
                    value.resources = owner.AcquireCompletionResources(borrowed);
                }
                else
                {
                    value.resources = new();
                    value.resources.Initialize(owner, borrowed, () => acquisitionProbeForTests?.Invoke(value, "queue"));
                }
                if (value.Guard(value.Stamp) != CompositeFrameStatus.Success)
                {
                    throw new InvalidOperationException("Native queue changed during query acquisition.");
                }

                return value;
            }
            catch (Exception failure)
            {
                value.Failure = failure;
                try
                {
                    value.CleanupUnsubmitted();
                }
                catch (Exception cleanup) { value.Failure = new AggregateException(failure, cleanup); throw value.Failure; }
                throw;
            }
        }
        internal SubmissionBatch BeginSubmissionBatch(ExecutionContextStamp exact)
        {
            lock (gate)
            {
                if (Guard(exact) != CompositeFrameStatus.Success || phase != Phase.Created)
                {
                    throw new InvalidOperationException("Submission batch requires a fresh matching tail marker.");
                }

                return new(this, queue!.NativePointer);
            }
        }
        // 同じ描画または更新から登録を受け、最後の提出より後に一つの Event Query を置く。
        // 各マーカーは自身の保持権を持ち、完了を確認した後に個別に返却する。
        internal sealed class SubmissionBatch(DirectXCompletionMarker seed, nint queuePointer) : IDisposable
        {
            private readonly int thread = Environment.CurrentManagedThreadId;
            private DirectXCompletionMarker? tail;
            private bool closed, proven, failed;
            internal bool Submitted { get; private set; }
            internal int FlushesForTests { get; private set; }

            internal void Record(DirectXCompletionMarker marker, ExecutionContextStamp exact)
            {
                if (closed || Submitted || thread != Environment.CurrentManagedThreadId || exact != seed.Stamp
                    || marker.Stamp != seed.Stamp || !ReferenceEquals(marker.owner, seed.owner)
                    || marker.queue?.NativePointer != queuePointer)
                {
                    throw new InvalidOperationException("Submission batch differs from the issuing thread/context/queue.");
                }

                tail = marker;
            }

            internal void Submit()
            {
                ObjectDisposedException.ThrowIf(closed, this);
                if (thread != Environment.CurrentManagedThreadId)
                {
                    throw new InvalidOperationException("Submission batch thread changed.");
                }

                if (Submitted)
                {
                    return;
                }

                if (failed)
                {
                    throw new InvalidOperationException("Submission batch tail previously failed.", tail!.Failure);
                }

                try
                {
                    if (tail is not null)
                    {
                        tail.SubmitBatchTail(seed.BeforeBatchFlushForTests);
                        FlushesForTests++;
                    }

                    Submitted = true;
                }
                catch
                {
                    failed = true;
                    throw;
                }
            }

            internal CompositeFrameStatus Poll(ExecutionContextStamp exact)
            {
                if (failed)
                {
                    return CompositeFrameStatus.ProviderStopped;
                }

                if (!Submitted)
                {
                    return CompositeFrameStatus.Busy;
                }

                if (proven)
                {
                    return CompositeFrameStatus.Success;
                }

                // 完了結果はバッチに保持する。末尾側が先に返却されても在庫へ戻ったクエリを読み直さない。
                var status = tail!.Poll(exact, useSharedPoint: false);
                proven = status == CompositeFrameStatus.Success;
                return status;
            }

            public void Dispose()
            {
                if (closed)
                {
                    return;
                }

                if (thread != Environment.CurrentManagedThreadId)
                {
                    throw new InvalidOperationException("Submission batch thread changed.");
                }

                try
                {
                    if (!failed)
                    {
                        Submit();
                    }
                }
                finally { closed = true; }
            }
        }

        private void SubmitBatchTail(Action? beforeFlush)
        {
            lock (gate)
            {
                try
                {
                    var status = Guard(Stamp);
                    if (status != CompositeFrameStatus.Success || phase != Phase.Enqueued)
                    {
                        throw new InvalidOperationException($"Submission batch tail is unavailable: {status}.");
                    }

                    IssueNativeMarker();
                    beforeFlush?.Invoke();
                    queue!.Flush();
                }
                catch (Exception failure)
                {
                    Failure = failure;
                    if (phase is not (Phase.Unknown or Phase.Disposed))
                    {
                        Isolate();
                    }
                    throw;
                }
            }
        }

        private void IssueNativeMarker()
        {
            queue!.End(query!);
            NativeMarkerEnqueues++;
        }

        internal CompositeFrameStatus Enqueue(ExecutionContextStamp exact, SubmissionBatch? batch = null)
        {
            lock (gate)
            {
                try
                {
                    var status = Guard(exact);
                    if (status != CompositeFrameStatus.Success)
                    {
                        CloseFailedGuard(status);
                        return status;
                    }
                    if (phase is Phase.Enqueued or Phase.Completed)
                    {
                        return CompositeFrameStatus.Success;
                    }

                    batch?.Record(this, exact);
                    submissionBatch = batch;
                    phase = Phase.Enqueued;
                    MarkerEnqueues++;
                    if (batch is null)
                    {
                        IssueNativeMarker();
                        queue!.Flush();
                    }

                    status = Guard(exact);
                    if (status != CompositeFrameStatus.Success)
                    {
                        Isolate();
                    }

                    return status;
                }
                catch (Exception failure) { Failure = failure; Isolate(); return CompositeFrameStatus.Unavailable; }
            }
        }
        internal CompositeFrameStatus AcceptDrawCompletion(ExecutionContextStamp exact)
        {
            lock (gate)
            {
                if (phase != Phase.Created)
                {
                    return CompositeFrameStatus.Unavailable;
                }

                var status = Guard(exact);
                if (status == CompositeFrameStatus.Success)
                {
                    // クエリは未提出のまま。検証済みの描画完了点で、このマーカーの返却を許可する。
                    phase = Phase.Completed;
                }

                return status;
            }
        }

        internal CompositeFrameStatus Poll(ExecutionContextStamp exact) => Poll(exact, useSharedPoint: true);

        private CompositeFrameStatus Poll(ExecutionContextStamp exact, bool useSharedPoint)
        {
            lock (gate)
            {
                try
                {
                    var status = Guard(exact);
                    if (status != CompositeFrameStatus.Success)
                    {
                        CloseFailedGuard(status);
                        return status;
                    }
                    if (phase == Phase.Completed)
                    {
                        return CompositeFrameStatus.Success;
                    }

                    if (phase == Phase.Created)
                    {
                        return CompositeFrameStatus.Busy;
                    }

                    status = useSharedPoint && submissionBatch is { } batch ? batch.Poll(exact) : PollNativePoint(exact);
                    if (status == CompositeFrameStatus.Success)
                    {
                        phase = Phase.Completed;
                    }

                    return status;
                }
                catch (Exception failure) { Failure = failure; Isolate(); return CompositeFrameStatus.Unavailable; }
            }
        }

        private CompositeFrameStatus PollNativePoint(ExecutionContextStamp exact)
        {
            // 最初の GetData は必要な場合にキューを送信する。以後の確認では再送信しない。
            var flags = nativePollStarted ? AsyncGetDataFlags.DoNotFlush : AsyncGetDataFlags.None;
            nativePollStarted = true;
            if (!queue!.GetData(query!, flags, out int value) || value == 0)
            {
                return CompositeFrameStatus.Busy;
            }

            var status = Guard(exact);
            if (status == CompositeFrameStatus.Success)
            {
                NativeCompletionSuccesses++;
            }
            else
            {
                Isolate();
            }
            return status;
        }

        private CompositeFrameStatus Guard(ExecutionContextStamp exact)
        {
            if (phase is Phase.Unknown or Phase.Disposed)
            {
                return CompositeFrameStatus.ProviderStopped;
            }

            if (Environment.CurrentManagedThreadId != thread)
            {
                return CompositeFrameStatus.WrongThread;
            }

            if (exact != Stamp)
            {
                return CompositeFrameStatus.WrongDevice;
            }

            BeforeNativeValidationForTests?.Invoke(); // テストで失敗を注入するだけで、成功を示す完了結果は返せない。
            if (context is null || !owner.IsCurrent(context))
            {
                return CompositeFrameStatus.ProviderStopped;
            }

            if (device is null || queue is null || query is null || device.NativePointer.ToInt64() != Stamp.DeviceId
                || queue.NativePointer.ToInt64() != Stamp.QueueId || query.NativePointer == 0)
            {
                return CompositeFrameStatus.WrongDevice;
            }

            if (device.DeviceRemovedReason.Failure)
            {
                return CompositeFrameStatus.DeviceLost;
            }

            if (acceptedSubmission is not null && !acceptedSubmission())
            {
                return CompositeFrameStatus.ProviderStopped;
            }

            return CompositeFrameStatus.Success;
        }
        private void CloseFailedGuard(CompositeFrameStatus status)
        {
            if (phase is not (Phase.Unknown or Phase.Disposed) && status is CompositeFrameStatus.ProviderStopped or CompositeFrameStatus.DeviceLost)
            {
                Isolate();
            }
        }
        internal ComObject[] NativeReferencesForTests()
        {
            lock (gate)
            {
                return new ComObject?[] { query, queue, device, context }.Where(value => value is { NativePointer: not 0 }).Cast<ComObject>().ToArray();
            }
        }
        internal void Abandon()
        {
            lock (gate)
            {
                if (phase is Phase.Unknown or Phase.Disposed)
                {
                    return;
                }

                Isolate();
            }
        }
        private void Isolate()
        {
            phase = Phase.Unknown;
            try
            {
                resources?.Isolate();
                resources = null;
                nativeUse?.Dispose();
                nativeUse = null;
            }
            catch (Exception failure) { Failure = Failure is null ? failure : new AggregateException(Failure, failure); lock (retentionGate) { failed.Add(this); } throw; }
        }
        private void CleanupUnsubmitted()
        {
            try
            {
                resources?.Dispose();
            }
            catch (Exception failure)
            {
                phase = Phase.Unknown;
                Failure = Failure is null ? failure : new AggregateException(Failure, failure);
                lock (retentionGate)
                {
                    failed.Add(this);
                }

                throw;
            }
            resources = null;
            phase = Phase.Disposed;
            nativeUse?.Dispose();
            nativeUse = null;
        }
        public void Dispose()
        {
            lock (gate)
            {
                if (phase is Phase.Unknown or Phase.Disposed)
                {
                    return;
                }

                if (phase != Phase.Completed)
                {
                    Isolate();
                    return;
                }
                if (reuseResources)
                {
                    var retired = resources!;
                    resources = null;
                    phase = Phase.Disposed;
                    // クエリを新しいマーカーへ発行する前に、古い完了証明との紐付けを外す。
                    owner.ReturnCompletionResources(retired);
                    nativeUse?.Dispose();
                    nativeUse = null;
                }
                else
                {
                    CleanupUnsubmitted();
                }
            }
        }
    }
}
