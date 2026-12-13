using YMM4ColorManagementPlugin.ColorModel.Compilation;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration
{
    /// <summary>既存の効果プロパティ 31 個分と、末尾の cbuffer 用のゼロパディング 1 要素です。
    /// SDK のラッパーはこの配置を使い、数値変換の準備は別の処理が担当します。</summary>
    internal static class AnalyticTransformConstants
    {
        public static IReadOnlyList<float> Create(AnalyticTransformParameters parameters)
        {
            ArgumentNullException.ThrowIfNull(parameters);
            float[] values = new float[32];
            values[0] = (float)parameters.SourceCurve;
            values[1] = (float)parameters.DestinationCurve;
            values[2] = (float)parameters.SourceGamma;
            values[3] = (float)parameters.DestinationGamma;
            values[4] = (float)parameters.SourceScaleTo100Nits;
            values[5] = (float)parameters.DestinationScaleTo100Nits;
            values[6] = (float)parameters.ToneMapping;
            values[7] = (float)parameters.GamutMapping;
            for (var index = 0; index < 9; index++)
            {
                values[index + 8] = (float)parameters.GamutMatrix[index];
                values[index + 17] = (float)parameters.PostGamutMatrix[index];
            }
            values[26] = (float)parameters.MappingPeakScaleTo100Nits;
            values[27] = (float)parameters.SourceHlgSystemGamma;
            values[28] = (float)parameters.DestinationHlgSystemGamma;
            return Array.AsReadOnly(values);
        }
    }
}
