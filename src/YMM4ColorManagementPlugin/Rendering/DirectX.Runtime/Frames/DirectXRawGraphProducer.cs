using YMM4ColorManagementPlugin.PluginApi.Frames;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Retirement;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Frames
{
    /// <summary>カラーマネジメントの各段へ渡す前に、素材の初期グラフの参照を所有します。
    /// CPU 側を閉じる処理とネイティブ参照の隔離は別に扱い、GPU の完了は別途確認します。</summary>
    internal sealed class DirectXRawGraphProducer : IColorFrame, IRetirementHandoff
    {
        private readonly Owner owner;
        private bool disposed;
        private DirectXRawGraphProducer(Owner owner) => this.owner = owner;
        public ColorFrameInfo Info
        {
            get
            {
                lock (owner.Gate)
                {
                    ObjectDisposedException.ThrowIf(disposed, this);
                    return owner.Info;
                }
            }
        }
        internal static DirectXRawGraphProducer Acquire(ColorFrameInfo header, DirectXFramePayload payload, ID2D1DeviceContext context)
        {
            ArgumentNullException.ThrowIfNull(header);
            ArgumentNullException.ThrowIfNull(payload);
            ArgumentNullException.ThrowIfNull(context);
            if (header.Stage is not (FrameStage.DecodedSourceRgb or FrameStage.DecodedSourceRgbFloat32 or FrameStage.SourceRgb) || header.Context != payload.Owner.Stamp || header.Resource != payload.Resource || !payload.IsCurrent(context))
            {
                throw new InvalidOperationException("Initial source input requires its exact live native payload and decoded RGB stage.");
            }

            var owner = new Owner(header);
            try
            {
                payload.RetainNative(context, out owner.Image, out owner.Layout);
                if (!payload.IsCurrent(context))
                {
                    throw new InvalidOperationException("Initial source changed during retention.");
                }

                return new(owner);
            }
            catch (Exception original)
            {
                var failures = new List<Exception>() { original };
                owner.ReturnNative(failures);
                if (failures.Count > 1)
                {
                    owner.Fail(new AggregateException(failures));
                    throw new AggregateException(failures);
                }
                throw;
            }
        }
        public IColorFrame Retain()
        {
            lock (owner.Gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                owner.RequireRetain();
                var retained = new DirectXRawGraphProducer(owner);
                owner.References = checked(owner.References + 1);
                return retained;
            }
        }
        internal void CloseCpu() => owner.CloseCpu();
        internal bool IsIsolated
        {
            get
            {
                lock (owner.Gate)
                {
                    return owner.Isolated;
                }
            }
        }
        public Task CpuClosure => owner.Cpu.Task;
        public Task HandoffCompletion => owner.Handoff.Task;
        public void RequestHandoff()
        {
            lock (owner.Gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                owner.Request();
            }
            owner.TryTransfer();
        }
        public void Dispose()
        {
            bool final;
            lock (owner.Gate)
            {
                if (disposed)
                {
                    return;
                }

                disposed = true;
                final = --owner.References == 0;
            }
            if (final)
            {
                owner.Release();
            }
        }
        private sealed class Owner(ColorFrameInfo header)
        {
            private static readonly object retentionGate = new();
            private static readonly HashSet<Owner> retained = [];
            internal readonly object Gate = new();
            internal readonly ColorFrameInfo Info = header;
            internal readonly TaskCompletionSource Cpu = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal readonly TaskCompletionSource Handoff = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal ID2D1Image? Image, Layout;
            internal int References = 1;
            private readonly int thread = Environment.CurrentManagedThreadId;
            private bool cpuClosed, unknown, returning, transferring, faulted;
            internal bool Isolated;
            internal void RequireRetain()
            {
                if (unknown || faulted || returning || References == 0)
                {
                    throw new ObjectDisposedException(nameof(DirectXRawGraphProducer));
                }
            }
            private void RetainFailure()
            {
                lock (retentionGate)
                {
                    retained.Add(this);
                }
            }
            internal void Fail(Exception error)
            {
                lock (Gate)
                {
                    faulted = true;
                    Cpu.TrySetException(error);
                    if (unknown)
                    {
                        Handoff.TrySetException(error);
                    }
                }
                RetainFailure();
            }
            internal void CloseCpu()
            {
                lock (Gate)
                {
                    if (cpuClosed)
                    {
                        return;
                    }
                }

                if (Environment.CurrentManagedThreadId != thread)
                {
                    var failure = new SynchronizationLockException("Initial native source CPU closure requires its Update thread.");
                    Fail(failure);
                    throw failure;
                }
                lock (Gate)
                {
                    cpuClosed = true;
                    if (!faulted)
                    {
                        Cpu.TrySetResult();
                    }
                }
                TryTransfer();
            }
            internal void Request()
            {
                if (returning || References == 0)
                {
                    throw new ObjectDisposedException(nameof(DirectXRawGraphProducer));
                }

                unknown = true;
                RetainFailure();
                if (faulted)
                {
                    Handoff.TrySetException((Exception?)Cpu.Task.Exception ?? new InvalidOperationException("Initial input ownership faulted."));
                }
            }
            internal void TryTransfer()
            {
                lock (Gate)
                {
                    if (!unknown || !cpuClosed || faulted || transferring)
                    {
                        return;
                    }

                    transferring = true;
                }
                try
                {
                    // 出力元からの引き渡しが成立する前に、独立したネイティブ参照を恒久的な隔離先へ移す。
                    // メタデータを借りている側が引き続き参照を保持している場合がある。
                    // その Dispose を待つと、下流への受け渡しがデッドロックする。
                    NativeResourceIsolation.Retain(new[] { Image!, Layout! });
                    lock (Gate)
                    {
                        Isolated = true;
                        Image = null;
                        Layout = null;
                        Handoff.TrySetResult();
                    }
                    lock (retentionGate)
                    {
                        retained.Remove(this);
                    }
                }
                catch (Exception failure) { Fail(failure); }
            }
            internal void Release()
            {
                lock (Gate)
                {
                    if (unknown)
                    {
                        TryTransfer();
                        return;
                    }
                    if (!cpuClosed || faulted)
                    {
                        var failure = new InvalidOperationException("Initial source reference returned without proven CPU closure.");
                        Fail(failure);
                        throw failure;
                    }
                    returning = true;
                }
                var failures = new List<Exception>();
                ReturnNative(failures);
                if (failures.Count != 0)
                {
                    var failure = new AggregateException("Initial native source reference return failed.", failures);
                    Fail(failure);
                    throw failure;
                }
            }
            internal void ReturnNative(List<Exception> failures)
            {
                try
                {
                    Image?.Dispose();
                    Image = null;
                }
                catch (Exception error) { failures.Add(error); }
                try
                {
                    Layout?.Dispose();
                    Layout = null;
                }
                catch (Exception error) { failures.Add(error); }
            }
        }
    }
}
