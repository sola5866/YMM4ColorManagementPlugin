using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Preview;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Retirement;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Memory;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Transforms
{
    /// <summary>Draw 内で使う派生サーフェスを容量制限付きで保持します。既存のルートの完了管理が、ネイティブ資源の寿命を管理します。</summary>
    internal sealed partial class DirectXPreviewFrameAccess : IPreviewFrameAccess, IRgbFrameAccess, IDisposable
    {
        private readonly ICompositeFrameReadScope scope;
        private readonly ICompositeFrameNativeReadScope authority;
        private readonly DirectXFrameIdentityOwner identity;
        private readonly ID2D1DeviceContext context;
        private readonly int thread = Environment.CurrentManagedThreadId;
        private readonly Resources resources = new();
        private ColorEncodingInputCapture? capture;
        private bool closed, faulted;
        private sealed record Entry(ColorFrameInfo Info, ID2D1Image? Image);
        public int? MaximumInputViews => null;
        internal DirectXPreviewFrameAccess(ICompositeFrameReadScope scope, DirectXFrameIdentityOwner identity, ID2D1DeviceContext context)
        {
            this.scope = scope;
            this.identity = identity;
            this.context = context;
            authority = scope as ICompositeFrameNativeReadScope ?? throw new ArgumentException("Issued composite scope required.");
            if (authority.NativeRetirement is not DirectXFrameRetirement retirement || !retirement.MatchesRoot(scope.Input, context))
            {
                throw new InvalidOperationException("Preview access requires the exact root draw retirement.");
            }

            retirement.RetainPreviewResources(resources);
            resources.Add(identity.RetainUse());
        }
        private void Check()
        {
            if (thread != Environment.CurrentManagedThreadId)
            {
                throw new InvalidOperationException("Preview view belongs to its draw thread.");
            }

            ObjectDisposedException.ThrowIf(closed || !authority.IsCurrent, this);
            if (!identity.IsCurrent(context))
            {
                throw new InvalidOperationException("Preview context changed.");
            }
        }
        private sealed class Resources : IDisposable, IDirectXFrameMemoryAccounting
        {
            private readonly List<IDisposable> values = [];
            internal T Add<T>(T value) where T : IDisposable
            {
                values.Add(value);
                return value;
            }
            public void NativeReturnFailed()
            {
                foreach (var value in values)
                {
                    switch (value)
                    {
                        case ColorEncodingCandidate candidate:
                            candidate.IsolateMemory();
                            break;
                        case ColorEncodingInputCapture capture:
                            capture.IsolateMemory();
                            break;
                        case ColorEncodingSlotResources resources:
                            resources.IsolateMemory();
                            break;
                        case DirectXBitmapAllocation bitmap:
                            bitmap.IsolateMemory();
                            break;
                    }
                }
            }
            public void Dispose()
            {
                var errors = new List<Exception>();
                foreach (var value in values.AsEnumerable().Reverse())
                {
                    try
                    {
                        value.Dispose();
                    }
                    catch (Exception error) { errors.Add(error); }
                }

                if (errors.Count != 0)
                {
                    throw new AggregateException(errors);
                }

                values.Clear();
            }
        }
        public void Dispose() => closed = true;
    }
}
