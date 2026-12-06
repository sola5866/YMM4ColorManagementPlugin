// 同梱 CST の標準処理器から入出力と終了通知の接続を取得し、カラーマネジメント側の出力を標準の描画先へ渡す。
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Processing;
using YukkuriMovieMaker.Player.Video;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Projection
{
    internal sealed class CstStandardProcessorEndpoint
    {
        private readonly IVideoEffectProcessor processor;
        private readonly Func<Task> completion;
        internal CstStandardProcessorEndpoint(IVideoEffectProcessor processor)
        {
            if (processor is not ColorSpaceTransformStandardProcessor standard)
            {
                throw new NotSupportedException("cst-standard-processor-identity");
            }

            this.processor = standard;
            (completion, GetInput, SetManagedRoute, SetManagedOutput, ClearManagedOutput) =
                (GetCompletion, standard.GetInput, standard.SetManagedRoute, standard.SetManagedOutput, standard.ClearManagedOutput);
            Task GetCompletion() => standard.Completion;
        }

        internal Task Completion => completion();
        internal ID2D1Image Output => processor.Output;
        internal Func<ID2D1Image?> GetInput
        {
            get;
        }
        internal Action<bool> SetManagedRoute
        {
            get;
        }
        internal Action<ID2D1Image> SetManagedOutput
        {
            get;
        }
        internal Action ClearManagedOutput
        {
            get;
        }
        internal void SetInput(ID2D1Image? image) => processor.SetInput(image);
        internal void ClearInput() => processor.ClearInput();
        internal void Dispose() => processor.Dispose();
    }
}
