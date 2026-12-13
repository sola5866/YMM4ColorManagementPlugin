using System.Numerics;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    /// <summary>描画先のビットマップと、必要に応じて上書きする論理座標の DPI です。</summary>
    public readonly record struct ColorDrawTarget(ID2D1Bitmap1 Bitmap, ColorDpi? Dpi = null);

    /// <summary>画像の配置、描画範囲、補間、合成方法です。矩形は元画像の DIP 座標で指定します。</summary>
    public sealed record ColorDrawOptions(
        Matrix3x2? ImageToTarget = null,
        Vector2? TargetOffset = null,
        FrameBounds? SourceRectangle = null,
        InterpolationMode Interpolation = InterpolationMode.Linear,
        CompositeMode Composite = CompositeMode.SourceOver);

    public delegate void ColorDrawAction(scoped ColorDrawContext draw);
    public delegate void ColorGraphDrawAction(scoped ColorDrawContext draw, scoped ColorGraphView frame);

    /// <summary>一回の実ターゲットへの描画を記録します。</summary>
    public readonly ref struct ColorDrawContext
    {
        private readonly IColorDrawBatch batch;

        internal ColorDrawContext(IColorDrawBatch batch) => this.batch = batch;

        /// <summary>オーバーレイなどを描くための借用です。描画先の設定と BeginDraw / EndDraw はセッションが行います。</summary>
        public ID2D1DeviceContext DeviceContext => batch.DeviceContext;

        /// <summary>借用したグラフをそのまま描画します。</summary>
        public void DrawImage(scoped ColorGraphView source, ColorDrawOptions? options = null)
            => batch.DrawImage(source, source.BorrowedImage, options);

        /// <summary>このセッションで作り、このグラフで更新した色変換ノードの出力を描画します。</summary>
        public void DrawImage(scoped ColorGraphView source, IColorTransformNode transform, ColorDrawOptions? options = null)
            => batch.DrawImage(source, transform, options);

        /// <summary>このグラフに依存する描画画像を提出します。</summary>
        /// <remarks>画像を構成する可変ノードと資源を呼び出し側で提出まで保持します。提出結果が不明な場合はその資源を再利用しないでください。</remarks>
        public void DrawImage(scoped ColorGraphView source, ID2D1Image derivedImage, ColorDrawOptions? options = null)
            => batch.DrawImage(source, derivedImage, options);
    }

    internal interface IColorDrawBatch
    {
        ID2D1DeviceContext DeviceContext { get; }
        void DrawImage(scoped ColorGraphView source, IColorTransformNode transform, ColorDrawOptions? options);
        void DrawImage(scoped ColorGraphView source, ID2D1Image image, ColorDrawOptions? options);
    }
}
