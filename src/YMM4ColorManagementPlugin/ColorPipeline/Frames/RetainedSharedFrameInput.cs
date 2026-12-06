using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Frames
{
    /// <summary>上流の独立した参照を一つ保持し、受け入れ条件を固定します。
    /// ネイティブ資源の有効性は描画側が検証し、TakeLease が所有権を一度だけ移します。</summary>
    internal sealed class RetainedSharedFrameInput : IDisposable
    {
        private static readonly object failureGate = new();
        private static readonly HashSet<IColorFrame> failedReturns = [];
        private IColorFrame? owned;
        private RetainedSharedFrameInput(IColorFrame lease, ColorFrameInfo header, IFrameUse use)
        {
            owned = lease;
            Snapshot = header;
            Use = use;
        }
        internal ColorFrameInfo Snapshot
        {
            get;
        }
        internal IFrameUse Use
        {
            get;
        }
        internal IColorFrame Lease => Volatile.Read(ref owned) ?? throw new ObjectDisposedException(nameof(RetainedSharedFrameInput));
        internal IColorFrame TakeLease() => Interlocked.Exchange(ref owned, null)
            ?? throw new ObjectDisposedException(nameof(RetainedSharedFrameInput));
        public void Dispose() => Return(Interlocked.Exchange(ref owned, null));
        private static void Return(IColorFrame? reference)
        {
            if (reference is null)
            {
                return;
            }

            try
            {
                reference.Dispose();
            }
            catch { lock (failureGate) { failedReturns.Add(reference); } throw; }
        }

        internal static RetainedSharedFrameInput Acquire(ITransformOutputLease source, ColorFrameInfo baseline, IFrameUse exactUse)
        {
            if (!FrameBorrow.Matches(baseline, source.Info) || !ReferenceEquals(source.Use, exactUse))
            {
                throw new InvalidOperationException("Root input stage header changed.");
            }

            IColorFrame? retained = null;
            try
            {
                retained = source.Retain() ?? throw new InvalidOperationException("Root input Retain returned no reference.");
                if (ReferenceEquals(retained, source))
                {
                    retained = null;
                    throw new InvalidOperationException("Root input Retain must return an independent reference.");
                }
                if (retained is not ITransformOutputLease output || !ReferenceEquals(output.Use, exactUse)
                    || !ReferenceEquals(source.Use, exactUse) || !FrameBorrow.Matches(baseline, source.Info)
                    || !FrameBorrow.Matches(baseline, retained.Info))
                {
                    throw new InvalidOperationException("Root input retained lifetime or header changed.");
                }

                return new(retained, baseline, exactUse);
            }
            catch (Exception failure)
            {
                try
                {
                    Return(retained);
                }
                catch (Exception cleanup) { throw new AggregateException("Root input admission and clone cleanup failed.", failure, cleanup); }
                throw;
            }
        }
    }
}
