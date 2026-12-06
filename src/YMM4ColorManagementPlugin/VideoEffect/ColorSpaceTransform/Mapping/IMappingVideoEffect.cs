namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform
{
    // 独立エフェクトは、自分の設定だけを公開し、CST と同じマッピング処理を使う。
    internal interface IMappingVideoEffect
    {
        ColorSpaceTransformVideoEffect Mapping { get; }
    }
}
