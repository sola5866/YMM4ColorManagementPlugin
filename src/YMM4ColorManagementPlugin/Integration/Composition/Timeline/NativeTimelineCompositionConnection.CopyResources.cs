// コピー用の変換スロットは入力元にひも付け、対象の Update と描画コンテキストで再利用する。
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.ColorPipeline.Composition;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms.Encoding;

namespace YMM4ColorManagementPlugin.Integration.Composition.Timeline
{
    internal sealed partial class NativeTimelineCompositionConnection
    {
        internal Action<DirectXColorEncodingFrameFactory, bool>? CopySlotCreatedForTests
        {
            get; set;
        }
        private DirectXColorEncodingFrameFactory AcquireCopySlot(TimelineUpdateScope call, object origin)
        {
            var scope = call.Scope;
            scope.RequireCurrent();
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closing, this);
                var factory = new DirectXColorEncodingFrameFactory(scope.Identity, scope.Context, PipelineComposition.CreateFrameUseFactory(), (_, image) => image.QueryInterface<ID2D1Image>());
                call.Slots.Add(factory);
                CopySlotCreatedForTests?.Invoke(factory, false);
                return factory;
            }
        }
    }
}
