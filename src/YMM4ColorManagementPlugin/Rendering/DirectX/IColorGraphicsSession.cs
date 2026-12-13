using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.FileSource;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    /// <summary>ホストと一つの YMM4 描画コンテキストを結びます。</summary>
    public interface IColorGraphicsSession : IDisposable
    {
        /// <summary>このセッションで使う色変換の入口です。</summary>
        IColorTransforms Transforms { get; }

        /// <summary>指定したビットマップへの描画を一括で提出します。Present は呼び出し側で行います。</summary>
        ColorStatus RunDraw(ColorDrawTarget target, ColorDrawAction action);

        /// <summary>借用中のグラフを描画コールバックへ渡し、一括で提出します。</summary>
        ColorStatus RunDraw(ColorDrawTarget target, scoped ColorGraphView frame, ColorGraphDrawAction action);

        /// <summary>標準 Update が発行するタイムライン RGB またはプロジェクト出力 RGB を読み取ります。</summary>
        ColorResult<IColorSourceOutput> Attach(ITimelineSource source, TimelineRgbSpace space = TimelineRgbSpace.Timeline);

        /// <summary>画像を評価する描画座標系での DIP 範囲を取得します。</summary>
        ColorResult<FrameBounds> GetDrawingBounds(scoped ColorGraphView frame);

        /// <summary>所有面を配置元の座標でグラフとして借ります。</summary>
        ColorStatus UseGraph(ColorSurface surface, ColorOutputAction action);

        /// <summary>グラフを、更新をまたいで保持できる独立した GPU 面に描画します。</summary>
        ColorResult<ColorSurface> Materialize(scoped ColorGraphView source, ColorSurfaceOptions options,
            ColorTransformPlan? plan = null, ColorConversionConditions conditions = default);

        /// <summary>所有面を指定の画素形式と範囲で実体化します。</summary>
        ColorResult<ColorSurface> Materialize(ColorSurface source, ColorSurfaceOptions options,
            ColorTransformPlan? plan = null, ColorConversionConditions conditions = default);

        /// <summary>グラフを評価して CPU から読み取れる画像にします。</summary>
        ColorResult<ColorManagedBitmap> RenderBitmap(scoped ColorGraphView source, ColorBitmapOptions options,
            ColorTransformPlan? plan = null, ColorConversionConditions conditions = default);

        /// <summary>所有面を CPU から読み取れる画像にします。</summary>
        ColorResult<ColorManagedBitmap> RenderBitmap(ColorSurface source, ColorBitmapOptions options,
            ColorTransformPlan? plan = null, ColorConversionConditions conditions = default);

        /// <summary>標準 Update が完了した動画フレームを読み取ります。</summary>
        ColorResult<IColorSourceOutput> Attach(IVideoFileSource source, SourceReadRequest request = default);

        /// <summary>標準ファクトリーで読込み済みの静止画を読み取ります。</summary>
        ColorResult<IColorSourceOutput> Attach(IImageFileSource source, SourceReadRequest request = default);

        /// <summary>色付きブラシの標準 Update で子画像を接続し、親の描画完了まで保持します。</summary>
        /// <remarks>コールバックでは画像を接続してください。独立した描画や子ソースの再更新は、接続の前後に行います。</remarks>
        ColorStatus UseBrushInput(IColorSourceOutput source, ColorOutputAction bind, ColorUpdateId? expected = null);
    }
}
