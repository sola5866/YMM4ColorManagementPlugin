using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform
{
    // 独立エフェクトは、自分の設定だけを公開し、CST と同じマッピング処理を使う。
    internal interface IMappingVideoEffect : IColorEffectPlacementObserver
    {
        ColorSpaceTransformVideoEffect Mapping { get; }

        bool IColorEffectPlacementObserver.MayChangeOutput(string propertyName)
            => ((IColorEffectPlacementObserver)Mapping).MayChangeOutput(propertyName);

        void IColorEffectPlacementObserver.OnPlacementChanged(ColorEffectPlacement? placement)
            => ((IColorEffectPlacementObserver)Mapping).OnPlacementChanged(placement);
    }
}
