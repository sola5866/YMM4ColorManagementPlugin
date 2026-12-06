using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Acquisition
{
    // 原画変換の所有者一つにつき一つ。完了済みのサーフェスはこのコンテキストの独立参照を保持する。
    internal sealed partial class DirectXImageFrameFactory : IDisposable
    {
        private readonly object gate = new();
        private readonly ID2D1DeviceContext context;
        private readonly DirectXFrameIdentityOwner identity;
        private readonly DirectXImageMemoryBudget memory;
        private int references = 1;
        private bool closed;
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<Exception> returnFailures = [];
        internal Task Completion => completion.Task;
        internal DirectXImageMemoryBudget.Snapshot MemoryForTests => memory.Capture();
        internal ExecutionContextStamp Context => identity.Stamp;
        internal DirectXImageFrameFactory(ID2D1DeviceContext borrowedContext) : this(borrowedContext, new()) { }
        internal DirectXImageFrameFactory(ID2D1DeviceContext borrowedContext, DirectXImageMemoryBudget memory, IGpuResourceMemoryBudget? capacity = null)
        {
            this.memory = memory;
            ArgumentNullException.ThrowIfNull(borrowedContext);
            context = borrowedContext.QueryInterface<ID2D1DeviceContext>();
            DirectXFrameIdentityOwner? created = null;
            try
            {
                identity = created = new(context, capacity);
            }
            catch (Exception failure)
            {
                var errors = new List<Exception> { failure };
                Return(created, errors);
                Return(context, errors);
                if (errors.Count == 1)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
                }

                throw new AggregateException(errors);
            }
        }
        private static void Return(IDisposable? value, List<Exception> failures)
        {
            try
            {
                value?.Dispose();
            }
            catch (Exception error) { failures.Add(error); }
        }
        private static void Throw(List<Exception> failures, CancellationToken cancellation)
        {
            if (failures.Count == 1)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
            }

            var aggregate = new AggregateException("image-frame-creation-fault", failures);
            if (failures[0] is OperationCanceledException cancelled && cancelled.CancellationToken == cancellation)
            {
                throw new OperationCanceledException("Image creation cancelled; cleanup failed.", aggregate, cancellation);
            }

            throw aggregate;
        }
        public void Dispose()
        {
            lock (gate)
            {
                if (closed)
                {
                    return;
                }

                closed = true;
                var failures = new List<Exception>();
                try
                {
                    Release();
                }
                catch (Exception error) { failures.Add(error); }
                if (failures.Count != 0)
                {
                    Throw(failures, CancellationToken.None);
                }
            }
        }
        private void Release() => ReleaseOriginal(null);
        private void ReleaseOriginal(Exception? failure)
        {
            lock (gate)
            {
                if (failure is not null)
                {
                    returnFailures.Add(failure);
                }

                if (--references != 0)
                {
                    return;
                }

                var errors = new List<Exception>();
                Return(identity, errors);
                Return(context, errors);
                returnFailures.AddRange(errors);
                if (returnFailures.Count == 0)
                {
                    completion.TrySetResult();
                }
                else
                {
                    completion.TrySetException(new AggregateException("original-image-resource-return-failed", returnFailures));
                }

                if (errors.Count != 0)
                {
                    Throw(errors, CancellationToken.None);
                }
            }
        }
    }
}
