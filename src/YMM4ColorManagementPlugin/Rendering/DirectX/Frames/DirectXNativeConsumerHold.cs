using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Frames
{
    /// <summary>ネイティブ利用一件のルート参照と、実際の完了クエリを保持します。CPU 権限は借用します。
    /// 完了不明時はルートで直ちに新規受付を閉じ、コールバックを終えてからマーカーを隔離します。</summary>
    internal sealed class DirectXNativeConsumerHold : IRetirementHandoff, IDisposable
    {
        private static readonly object retentionGate = new();
        private static readonly HashSet<DirectXNativeConsumerHold> retained = [];
        private readonly object gate = new();
        private readonly int thread = Environment.CurrentManagedThreadId;
        private readonly DirectXFrameInputLease input;
        private readonly DirectXCompletionMarker marker;
        private readonly IFrameNativeReadAuthority authority;
        private readonly object registration;
        private readonly CancellationToken cancellation;
        private readonly TaskCompletionSource cpu = new(TaskCreationOptions.RunContinuationsAsynchronously), handoff = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int calls;
        private bool graphClosed, unknown, proven, cleanupStarted, disposed, terminationBarrier;
        private DirectXNativeConsumerHold(DirectXFrameInputLease input, DirectXCompletionMarker marker, IFrameNativeReadAuthority authority, CancellationToken cancellation)
        {
            this.input = input;
            this.marker = marker;
            this.authority = authority;
            this.cancellation = cancellation;
            registration = input.RegisterNativeConsumer();
        }
        internal ColorFrameInfo Info => input.Info;
        internal DirectXCompletionMarker Marker => marker;
        internal Action? AfterMarkerDisposeForTests
        {
            get; set;
        }
        internal DirectXFrameInputLease Input => input;
        internal bool Matches(IColorFrame borrowed, IFrameNativeReadAuthority borrowedAuthority) => ReferenceEquals(authority, borrowedAuthority)
            && (borrowed is DirectXFrameInputLease native ? input.SharesAggregate(native) : borrowed is DirectXTransformOutputLease output && input.IsProducedBy(output));
        internal bool Matches(DirectXFrameInputLease borrowed, IFrameNativeReadAuthority borrowedAuthority) => input.SharesAggregate(borrowed) && ReferenceEquals(authority, borrowedAuthority);
        public Task CpuClosure => cpu.Task;
        public Task HandoffCompletion => handoff.Task;
        /// <summary>受理に成功した場合だけマーカーの所有権を引き取ります。拒否時は呼び出し側に残ります。</summary>
        internal static DirectXNativeConsumerHold Acquire(DirectXFrameInputLease borrowed, DirectXCompletionMarker ownedMarker, IFrameDrawReadAuthority borrowedAuthority)
            => AcquireCore(borrowed, ownedMarker, borrowedAuthority);
        internal static DirectXNativeConsumerHold AcquireManagedInput(IManagedEffectTransaction borrowed, DirectXCompletionMarker ownedMarker)
        {
            ArgumentNullException.ThrowIfNull(borrowed);
            borrowed.Cancellation.ThrowIfCancellationRequested();
            if (borrowed is not IFrameUpdateReadAuthority authority || borrowed.Input is not DirectXFrameInputLease input)
            {
                throw new InvalidOperationException("Managed native input requires Pipeline-issued Update authority and Rendering payload.");
            }

            return AcquireCore(input, ownedMarker, authority, borrowed.Cancellation);
        }
        internal static DirectXNativeConsumerHold AcquireImage(DirectXFrameInputLease input, DirectXCompletionMarker marker, IFrameNativeReadAuthority authority, CancellationToken cancellation = default)
            => AcquireCore(input, marker, authority, cancellation);
        private static DirectXNativeConsumerHold AcquireCore(DirectXFrameInputLease borrowed, DirectXCompletionMarker ownedMarker, IFrameNativeReadAuthority borrowedAuthority, CancellationToken cancellation = default)
        {
            ArgumentNullException.ThrowIfNull(borrowed);
            ArgumentNullException.ThrowIfNull(ownedMarker);
            ArgumentNullException.ThrowIfNull(borrowedAuthority);
            var header = borrowed.Info;
            var valid = borrowedAuthority.Frame == header.Frame && borrowedAuthority.Context == header.Context && borrowedAuthority.IsCurrent
                && ownedMarker.Stamp == header.Context && ownedMarker.MarkerEnqueues == 0 && ownedMarker.Poll(header.Context) == CompositeFrameStatus.Busy;
            cancellation.ThrowIfCancellationRequested();
            if (!valid)
            {
                throw new InvalidOperationException("Native consumer requires exact CPU authority and a fresh matching query.");
            }

            var held = (DirectXFrameInputLease)FrameBorrow.RetainExact(borrowed);
            try
            {
                valid = FrameBorrow.Matches(header, held.Info) && borrowedAuthority.Frame == header.Frame
                    && borrowedAuthority.Context == header.Context && borrowedAuthority.IsCurrent;
                cancellation.ThrowIfCancellationRequested();
                if (!valid)
                {
                    throw new InvalidOperationException("Native consumer authority changed during acquisition.");
                }

                return new(held, ownedMarker, borrowedAuthority, cancellation);
            }
            catch (Exception failure)
            {
                try
                {
                    held.Dispose();
                }
                catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
                throw;
            }
        }
        internal void Borrow(ID2D1DeviceContext context, Action<ID2D1Image, ID2D1Image> callback)
        {
            lock (gate)
            {
                if (Environment.CurrentManagedThreadId != thread)
                {
                    throw new InvalidOperationException("Native consumer belongs to its issuing thread.");
                }

                if (graphClosed || disposed)
                {
                    throw new InvalidOperationException("Consumer native evaluation closed.");
                }

                input.BeginConsumerCall();
                calls++;
            }
            try
            {
                input.Borrow(context, authority, callback, registration, cancellation);
            }
            catch { RequestHandoff(); throw; }
            finally { EndCall(); }
        }
        internal void BorrowValidated(ID2D1DeviceContext context, Action<ID2D1Image, ID2D1Image, DirectXValidatedSurface?> callback)
            => Borrow(context, (image, layout) => callback(image, layout, input.GetValidatedSurface(context, image)));
        // 評価は元の権限とトークンの下で失敗する。
        // その借用が終わってから、コマンド発行の所有者が登録済みのネイティブ利用を完了として処理できる。
        // ここで評価権限を再発行しない。
        internal void BorrowValidatedRetiringFailure(ID2D1DeviceContext context,
            Action<ID2D1Image, ID2D1Image, DirectXValidatedSurface?> callback, Action retireFailedSubmission)
        {
            lock (gate)
            {
                if (Environment.CurrentManagedThreadId != thread)
                {
                    throw new InvalidOperationException("Native consumer belongs to its issuing thread.");
                }

                if (graphClosed || disposed)
                {
                    throw new InvalidOperationException("Consumer native evaluation closed.");
                }

                input.BeginConsumerCall();
                calls++;
            }
            Exception? failure = null;
            try
            {
                input.Borrow(context, authority, (image, layout) => callback(image, layout, input.GetValidatedSurface(context, image)), registration, cancellation);
            }
            catch (Exception error) { failure = error; }
            finally { EndCall(); }
            if (failure is null)
            {
                return;
            }

            try
            {
                retireFailedSubmission();
            }
            catch (Exception cleanup) { RequestHandoff(); throw new AggregateException(failure, cleanup); }
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
        internal CompositeFrameStatus Enqueue(ExecutionContextStamp exact, DirectXCompletionMarker.SubmissionBatch? batch = null)
        {
            bool admitted;
            lock (gate)
            {
                if (unknown || disposed)
                {
                    return CompositeFrameStatus.ProviderStopped;
                }

                if (Environment.CurrentManagedThreadId != thread)
                {
                    return CompositeFrameStatus.WrongThread;
                }

                if (calls != 0)
                {
                    return CompositeFrameStatus.Busy;
                }

                if (exact != marker.Stamp)
                {
                    return CompositeFrameStatus.WrongDevice;
                }

                admitted = input.TryBeginConsumerCall();
                if (admitted)
                {
                    graphClosed = true;
                    calls++;
                }
            }
            if (!admitted)
            {
                RequestHandoff();
                return CompositeFrameStatus.ProviderStopped;
            }
            try
            {
                var status = marker.Enqueue(exact, batch);
                if (input.HandoffRequested)
                {
                    RequestHandoff();
                    return CompositeFrameStatus.ProviderStopped;
                }
                if (status is not (CompositeFrameStatus.Success or CompositeFrameStatus.WrongThread or CompositeFrameStatus.WrongDevice))
                {
                    RequestHandoff();
                }

                return status;
            }
            finally { EndCall(); }
        }
        internal CompositeFrameStatus Poll(ExecutionContextStamp exact)
        {
            bool admitted;
            lock (gate)
            {
                if (unknown || disposed)
                {
                    return CompositeFrameStatus.ProviderStopped;
                }

                if (Environment.CurrentManagedThreadId != thread)
                {
                    return CompositeFrameStatus.WrongThread;
                }

                if (calls != 0)
                {
                    return CompositeFrameStatus.Busy;
                }

                if (exact != marker.Stamp)
                {
                    return CompositeFrameStatus.WrongDevice;
                }

                admitted = input.TryBeginConsumerCall();
                if (admitted)
                {
                    calls++;
                }
            }
            if (!admitted)
            {
                RequestHandoff();
                return CompositeFrameStatus.ProviderStopped;
            }
            try
            {
                var status = marker.Poll(exact);
                if (status == CompositeFrameStatus.Success)
                {
                    if (!input.ProveNativeConsumer(registration, marker))
                    {
                        RequestHandoff();
                        return CompositeFrameStatus.ProviderStopped;
                    }
                    lock (gate)
                    {
                        proven = true;
                    }
                }
                else if (status is not (CompositeFrameStatus.Busy or CompositeFrameStatus.WrongThread or CompositeFrameStatus.WrongDevice))
                {
                    RequestHandoff();
                }

                return status;
            }
            catch { RequestHandoff(); throw; }
            finally { EndCall(); }
        }
        public void RequestHandoff()
        {
            lock (gate)
            {
                if (unknown || disposed)
                {
                    return;
                }
                // 利用側が待機中でも、ルートが上流資源の返却を始める前にマーカーを隔離する。
                // この保持は完了処理を待たせるためにあり、評価権限は付与しない。
                terminationBarrier = input.TryBeginConsumerCall();
                unknown = true;
                graphClosed = true;
            }
            lock (retentionGate)
            {
                retained.Add(this);
            }

            try
            {
                input.RequestHandoff();
            }
            catch (Exception failure) { cpu.TrySetException(failure); handoff.TrySetException(failure); return; }
            StartUnknownIfDrained();
        }
        private void EndCall()
        {
            lock (gate)
            {
                calls--;
            }
            // 集約側はクエリを含むすべての利用側処理が終わるまで待つ。
            // このマーカーを隔離してから保持を解き、上流資源の返却を許可する。
            try
            {
                if (input.HandoffRequested)
                {
                    RequestHandoff();
                }

                StartUnknownIfDrained();
            }
            finally { input.EndConsumerCall(); }
        }
        private void StartUnknownIfDrained()
        {
            lock (gate)
            {
                if (!unknown || calls != 0 || cleanupStarted)
                {
                    return;
                }

                cleanupStarted = true;
            }
            try
            {
                marker.Abandon();
                cpu.TrySetResult();
                bool releaseBarrier;
                lock (gate)
                {
                    releaseBarrier = terminationBarrier;
                    terminationBarrier = false;
                }
                if (releaseBarrier)
                {
                    input.EndConsumerCall();
                }

                _ = TransferAsync();
            }
            catch (Exception failure) { cpu.TrySetException(failure); handoff.TrySetException(failure); }
        }
        private async Task TransferAsync(bool releaseAfterProof = true)
        {
            try
            {
                await input.CpuClosure.ConfigureAwait(false);
                await input.HandoffCompletion.ConfigureAwait(false);
                if (releaseAfterProof)
                {
                    input.Dispose();
                }

                handoff.TrySetResult();
                lock (retentionGate)
                {
                    retained.Remove(this);
                }
            }
            catch (Exception failure) { handoff.TrySetException(failure); }
        }
        public void Dispose()
        {
            bool ordinary;
            lock (gate)
            {
                if (disposed || unknown)
                {
                    return;
                }

                ordinary = proven && calls == 0;
                if (ordinary)
                {
                    disposed = true;
                }
            }
            if (!ordinary)
            {
                RequestHandoff();
                return;
            }
            var errors = new List<Exception>();
            var requiresHandoff = false;
            try
            {
                marker.Dispose();
                AfterMarkerDisposeForTests?.Invoke();
            }
            catch (Exception failure) { errors.Add(failure); }
            try
            {
                requiresHandoff = input.DisposeAndRequiresHandoff();
            }
            catch (Exception failure) { errors.Add(failure); }
            if (errors.Count != 0)
            {
                var failure = new AggregateException("Native consumer cleanup failed.", errors);
                lock (retentionGate)
                {
                    retained.Add(this);
                }

                cpu.TrySetException(failure);
                handoff.TrySetException(failure);
                throw failure;
            }
            cpu.TrySetResult();
            if (requiresHandoff)
            {
                lock (retentionGate)
                {
                    retained.Add(this);
                }

                _ = TransferAsync(false);
            }
            else
            {
                handoff.TrySetResult();
            }
        }
    }
}
