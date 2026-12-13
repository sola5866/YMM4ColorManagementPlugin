using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin.FileSource;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    /// <summary>標準動画ファクトリーが選んだプラグインの任意の高精度入力です。</summary>
    public interface IVideoColorInputPlugin : IVideoFileSourcePlugin
    {
        /// <summary>標準出力が必要なら Update と Output を、タイムラインでは ReadFrame を使用します。
        /// 未対応なら null を返します。失敗時も含め、残る後片付けは戻る前に trackCleanup に渡します。</summary>
        IVideoColorSource? OpenVideo(IGraphicsDevicesAndContext devices, string path, bool standardOutput,
            CancellationToken cancellation, Action<Task> trackCleanup);
    }

    /// <summary>動画の素材色と、指定に基づいて再構成した量子化前 RGB を提供します。</summary>
    public interface IVideoColorSource : IVideoFileSource
    {
        VideoInputSourceSignal SourceSignal { get; }
        /// <summary>Dispose 後、GPU を含む所有資源の返却が完了したことを示します。</summary>
        Task Completion { get; }
        /// <summary>同期更新の間だけ要求を借用します。画素の所有権を呼び出し側へ移します。
        /// AllowQueuedRead が true の場合のみ、生成時のデバイスの即時キューで読める面を GPU 完了前に返せます。</summary>
        VideoRgbFrame ReadFrame(VideoFrameRequest request);
        /// <summary>次の標準 Update の同じ時刻に一度だけ発行します。sourceRgb は素材の原画、
        /// false は標準ブラシで扱える向きの画素です。空出力は null を発行します。
        /// コールバックは例外時も所有権を受け取り、戻り値の Dispose で観測を終了します。</summary>
        IDisposable ObserveUpdate(bool sourceRgb, Action<TimeSpan, IVideoRgbLease?> publish);
        /// <summary>素材指定の接続解除時に更新状態を破棄します。</summary>
        void Reset();
        int PrefetchFrameIndex(TimeSpan position, CancellationToken cancellation, bool preview)
        {
            cancellation.ThrowIfCancellationRequested();
            return GetFrameIndex(position);
        }
    }

    /// <summary>指定した更新の素材情報と、その時刻の FP32 画素です。Pixels は受取側が返却します。</summary>
    public sealed record VideoRgbFrame(VideoFrameRequest Request, IVideoRgbLease Pixels, VideoFrameTiming Timing,
        VideoFrameGeometry Geometry, VideoSourceColorInfo SourceColor);

    /// <summary>同じデバイス上で描画可能な乗算済み R32G32B32A32_FLOAT 画像を不変に保ちます。
    /// ReadFrame の面は 96 DPI とし、1 画素を 1 DIP として配置します。
    /// GPU 完了後の Dispose は別スレッドでも受け付けます。完了不明時は Abandon で再利用を止めて返却します。</summary>
    public interface IVideoRgbLease : IDisposable
    {
        ID2D1Bitmap1 Bitmap { get; }
        ColorPrimaries Primaries { get; }
        ColorTransfer Transfer { get; }
        ColorOrigin Origin { get; }
        IVideoRgbLease Retain();
        void Abandon();
    }
}
