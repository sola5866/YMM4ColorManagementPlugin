using YMM4ColorManagementPlugin.PluginApi.FileWriter;
using YMM4ColorManagementPlugin.PluginApi.Frames;

namespace YMM4ColorManagementPlugin.PluginApi
{

    public enum ColorFeature
    {
        Frames,
        Transforms,
    }

    /// <summary>ラスタの水平方向と垂直方向の DPI です。</summary>
    public readonly record struct ColorDpi(float X, float Y);

    /// <summary>グラフまたは面に含まれる画素の意味です。</summary>
    /// <param name="Color">画素の色定義です。不明なときは null です。</param>
    /// <param name="Origin">色定義がどのように決まったかを示します。</param>
    /// <param name="Alpha">画素のアルファの意味です。</param>
    /// <param name="Precision">グラフで保持される描画精度です。不明なときは null です。</param>
    /// <param name="SourceDpi">元ラスタの DPI です。グラフ全体で単一の DPI を示せないときは null です。</param>
    /// <param name="ToneOutputPeakNits">トーンマッピング後のピーク輝度を nit で示します。不明なときは null です。</param>
    public readonly record struct ColorImageInfo(
        FrameColor? Color,
        ColorOrigin Origin,
        AlphaMode Alpha,
        DrawPrecision? Precision,
        ColorDpi? SourceDpi = null,
        double? ToneOutputPeakNits = null)
    {
        /// <summary>画像の参照ピーク輝度を nit で示します。不明なときは null です。</summary>
        public double? ReferencePeakNits { get; init; }
    }

    /// <summary>画像情報と、ホストが発行した更新 ID の組です。</summary>
    public readonly record struct ColorGraphInfo(ColorImageInfo ImageInfo, ColorUpdateId UpdateId);

    /// <summary>変換先、マッピング、必要に応じた入力色の再解釈を指定します。</summary>
    public sealed record ColorTransformPlan(
        FrameColor Target,
        ColorMapping? Mapping = null,
        FrameColor? InterpretInputAs = null);

    /// <summary>GPU 面の画素形式、アルファ、DIP での範囲、および出力 DPI を指定します。</summary>
    public readonly record struct ColorSurfaceOptions(
        PixelFormat Format,
        AlphaMode Alpha,
        FrameBounds? Bounds = null,
        ColorDpi? Dpi = null);

    /// <summary>CPU に読み戻す画素の格納条件と背景を指定します。</summary>
    public readonly record struct ColorBitmapOptions(
        ColorSurfaceOptions Surface,
        BitmapBackground Background = BitmapBackground.Transparent);

    /// <summary>実体化した画像の格納形式、物理画素数、DPI、DIP での描画範囲です。</summary>
    public readonly record struct ColorSurfaceDescription(
        PixelFormat Format,
        AlphaMode Alpha,
        int Width,
        int Height,
        ColorDpi Dpi,
        FrameBounds DrawingBounds);

    /// <summary>エフェクトが受け付ける色定義の種類です。</summary>
    [Flags]
    public enum ColorInputKinds
    {
        NumericRgb = 1,
        IccRgb = 2,
        Unknown = 4,
    }

    /// <summary>今回の更新で発行された出力の状態です。</summary>
    public enum ColorOutputKind
    {
        Unpublished,
        Image,
        Empty,
    }

    /// <summary>有効な画像、明示的な描画なし、または未発行を表します。既定値は未発行です。</summary>
    public readonly struct ColorOutputInfo
    {
        private ColorOutputInfo(ColorOutputKind kind, ColorImageInfo? imageInfo)
        {
            Kind = kind;
            ImageInfo = imageInfo;
        }

        public ColorOutputKind Kind { get; }
        public ColorImageInfo? ImageInfo { get; }

        public static ColorOutputInfo FromImage(ColorImageInfo info) => new(ColorOutputKind.Image, info);

        public static ColorOutputInfo Empty => new(ColorOutputKind.Empty, null);
    }

    /// <summary>ホストが標準 Update の直前に渡す入力色、配置先の描画色、および変換条件です。</summary>
    public readonly record struct ColorEffectContext(
        ColorGraphInfo Input,
        SceneDrawingColor DrawingColor,
        ColorConversionConditions Conditions)
    {
        /// <summary>配置先シーンの納品色と輝度設定です。取得できないときは null です。</summary>
        public ProjectOutputIntent? ProjectOutput { get; internal init; }

        /// <summary>配置先タイムラインに設定された HDR ピーク輝度を nit で示します。未指定時は null です。</summary>
        public double? TimelineHdrTargetPeakNits { get; internal init; }

        /// <summary>入力コンテンツが報告する参照ピーク輝度を nit で示します。不明なときは null です。</summary>
        public double? InputReferencePeakNits { get; internal init; }

        /// <summary>上流から伝播したエフェクト入力の SDR 白を nit で示します。未指定時は null です。</summary>
        public double? InputSdrWhiteNits { get; internal init; }
    }
}
