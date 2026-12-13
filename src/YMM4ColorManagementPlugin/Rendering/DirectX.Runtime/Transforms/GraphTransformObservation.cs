using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    // 同期の標準エフェクト呼び出し中に、共通ノードが発行した変換だけを観測する。
    // 画像とノードの所有権は処理器が持ち、観測は現在のアイテム更新の終了までに使い切る。
    internal sealed class GraphTransformObservation : IDisposable
    {
        [ThreadStatic]
        private static GraphTransformObservation? current;
        private readonly GraphTransformObservation? previous;
        private Publication? publication;
        private bool multiple;

        internal static GraphTransformObservation? Current => current;

        internal GraphTransformObservation()
        {
            previous = current;
            current = this;
        }

        internal sealed record Publication(DirectXColorTransformNode Node, long Revision, nint Context,
            nint Input, nint Output, ColorGraphInfo Info, ColorTransformPlan Plan,
            ColorConversionConditions Conditions, ColorImageInfo Result)
        {
            internal bool IsCurrent => Node.HasPublication(Revision);
        }

        internal void Record(DirectXColorTransformNode node, long revision, nint context, nint input, nint output,
            ColorGraphInfo info, ColorTransformPlan plan, ColorConversionConditions conditions, ColorImageInfo result)
        {
            if (publication is null)
            {
                publication = new(node, revision, context, input, output, info, plan, conditions, result);
            }
            else
            {
                multiple = true;
            }
        }

        internal Publication? SinglePublication => multiple ? null : publication;

        public void Dispose() => current = previous;
    }
}
