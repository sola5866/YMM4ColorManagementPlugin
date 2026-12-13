// コピー用の変換スロットは、その処理を発行する Update が所有する。
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.ColorPipeline.Composition;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms.Encoding;

namespace YMM4ColorManagementPlugin.Integration.Composition.Timeline
{
    internal sealed partial class NativeTimelineCompositionConnection
    {
        private static readonly IFrameUseFactory CopyFrameUses = PipelineComposition.CreateFrameUseFactory();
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
            }

            // 同じ Update のスレッドがスロットを返却する。ネイティブ参照の取得中は合成全体のロックを保持しない。
            call.Slots.EnsureCapacity(checked(call.Slots.Count + 1));
            var factory = new DirectXColorEncodingFrameFactory(scope.Identity, scope.Context, CopyFrameUses, static (_, image) => image.QueryInterface<ID2D1Image>());
            call.Slots.Add(factory);
            lock (gate)
            {
                // 取得中に終了が始まった場合も、登録したスロットは Update の既存の返却処理が引き取る。
                ObjectDisposedException.ThrowIf(closing, this);
            }

            CopySlotCreatedForTests?.Invoke(factory, false);
            return factory;
        }
    }
}
