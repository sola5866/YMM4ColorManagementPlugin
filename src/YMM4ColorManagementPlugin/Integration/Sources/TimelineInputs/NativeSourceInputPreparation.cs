using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;

namespace YMM4ColorManagementPlugin.Integration.Sources.TimelineInputs
{
    // 一回のコールバックで解決した入力の解釈と、必要な作業 RGB 変換の計画を渡す。
    // 定義、キャッシュ、変換ファクトリー、ネイティブ参照はルート側が引き続き保持する。
    internal readonly record struct NativeSourceInputPreparation(
        GpuEncodingProgram Program,
        EffectColorState? Color = null,
        EffectColorDescription? ActualRgb = null,
        RgbColorDescription? ActualColor = null,
        EffectColorDescription? Working = null,
        bool PreferDrawing = false)
    {
        internal bool PollIdentityInputOutsideD2DLock
        {
            get; init;
        }
        internal bool SnapshotSourcePixels
        {
            get; init;
        }
        internal Func<ID2D1Image>? ReadRgbDrawing
        {
            get; init;
        }
    }
}
