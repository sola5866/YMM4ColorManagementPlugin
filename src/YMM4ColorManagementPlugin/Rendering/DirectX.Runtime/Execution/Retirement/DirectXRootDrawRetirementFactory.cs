using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Retirement
{
    /// <summary>ルートの消費だけを受け付けます。ネイティブの所有者から識別情報とコンテキストを借用します。
    /// 出力の後片付けを伴う処理は、この境界を利用する DirectXFrameDrawRetirementFactory が担当します。</summary>
    internal sealed class DirectXRootDrawRetirementFactory(DirectXFrameIdentityOwner owner, ID2D1DeviceContext context) : IFrameDrawRetirementFactory
    {
        private readonly int thread = Environment.CurrentManagedThreadId;
        public IFrameDrawRetirement Create(FrameDrawBatch borrowed)
        {
            ArgumentNullException.ThrowIfNull(borrowed);
            if (Environment.CurrentManagedThreadId != thread)
            {
                throw new InvalidOperationException("Native draw factory belongs to its issuing thread.");
            }

            if (borrowed.Outputs.Count != 0)
            {
                throw new NotSupportedException("Native output draw retirement is not connected yet.");
            }

            if (borrowed.Context != owner.Stamp || !IsIssued(borrowed.Root)
                || borrowed.ReadAuthority.Frame != borrowed.Frame || borrowed.ReadAuthority.Context != borrowed.Context || !borrowed.ReadAuthority.IsCurrent)
            {
                throw new InvalidOperationException("Draw factory requires its issued live native root and exact current CPU reader.");
            }

            borrowed.RevalidateBorrowedFacts();
            DirectXCompletionMarker? marker = null;
            DirectXNativeConsumerHold? hold = null;
            DirectXFrameInputLease? ownedInput = null;
            try
            {
                var input = borrowed.Root is DirectXFrameInputLease existing ? existing :
                    ownedInput = ((DirectXTransformOutputLease)borrowed.Root).AcquireInput(context);
                marker = DirectXCompletionMarker.Acquire(owner, context, reuseResources: true);
                hold = DirectXNativeConsumerHold.Acquire(input, marker, borrowed.ReadAuthority);
                marker = null;
                // 次に素材の受付が閉じても、取得済みの参照の所有権が一致すれば引き渡しできる。
                // この再検証では新たなネイティブ評価を許可しない。
                borrowed.RevalidateBorrowedFacts();
                if (!FrameBorrow.Matches(borrowed.RootHeader, hold.Info) || !input.IsIssuedBy(owner, context))
                {
                    throw new InvalidOperationException("Native root ownership changed during draw acquisition.");
                }

                ownedInput?.Dispose();
                ownedInput = null;
                return new DirectXRootDrawRetirement(borrowed.Frame, borrowed.Context, hold);
            }
            catch (Exception failure)
            {
                var errors = new List<Exception> { failure };
                try
                {
                    hold?.Dispose();
                }
                catch (Exception cleanup) { errors.Add(cleanup); }
                try
                {
                    marker?.Dispose();
                }
                catch (Exception cleanup) { errors.Add(cleanup); }
                try
                {
                    ownedInput?.Dispose();
                }
                catch (Exception cleanup) { errors.Add(cleanup); }
                if (errors.Count > 1)
                {
                    throw new AggregateException("Native draw acquisition and cleanup failed.", errors);
                }

                throw;
            }
            bool IsIssued(IColorFrame root) => root is DirectXFrameInputLease native ? native.IsIssuedBy(owner, context) :
                root is DirectXTransformOutputLease output && output.IsIssuedBy(owner, context) &&
                    FrameDrawBatch.AdmitsRootStage(output.Info, borrowed.SelectedItem) &&
                    (output.Info.Stage != FrameStage.CanonicalWorking || output.Info.PixelEncoding.IsCanonical);
        }
    }

    internal sealed class DirectXRootDrawRetirement(FrameStamp frame, ExecutionContextStamp context, DirectXNativeConsumerHold hold) : IFrameDrawRetirement
    {
        public FrameStamp Frame { get; } = frame;
        public ExecutionContextStamp Context { get; } = context;
        internal DirectXNativeConsumerHold NativeHold { get; } = hold;
        public Task CpuClosure => NativeHold.CpuClosure;
        public Task HandoffCompletion => NativeHold.HandoffCompletion;
        public CompositeFrameStatus EnqueueCompletionMarker(ExecutionContextStamp exactContext) => NativeHold.Enqueue(exactContext);
        public CompositeFrameStatus ReportCompleted(ExecutionContextStamp ownerDrawContext) => NativeHold.Poll(ownerDrawContext);
        public void ReportCompletionUnknown(CompositeFrameStatus reason) => RequestHandoff();
        public void RequestHandoff() => NativeHold.RequestHandoff();
        public void Dispose() => NativeHold.Dispose();
    }
}
