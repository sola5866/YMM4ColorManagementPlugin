using System.Numerics;
using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Frames;

namespace YMM4ColorManagementPlugin.PluginApi.FileSource
{
    /// <summary>生成元が終了したため、受付済みの動画更新を取り消しました。</summary>
    internal sealed class VideoSourceOwnerRetiredException(string message, Exception? cause = null)
        : OperationCanceledException(message, cause);

    internal interface IColorManagedVideoFileSource
    {
        VideoInputSourceSignal SourceSignal
        {
            get;
        }
        ExecutionContextStamp SourceContext
        {
            get;
        }
        void Attach(VideoFileSourceBinding binding);
        void Detach(VideoFileSourceBinding binding);
        IDisposable BeginUpdate(VideoFileSourceUpdateContext context);
        bool TryAcquireFrame(VideoFileSourceUpdateContext context, out DecodedVideoFrame? frame);
        Task Completion
        {
            get;
        }
    }

    /// <summary>通常の更新とは別に、取り消せる先読みへ任意で参加します。
    /// 取消時は送信済みの GPU 処理の完了を確かめるか、確認できない記憶領域を再利用から隔離します。
    /// 終了時の残存処理は IColorManagedVideoFileSource.Completion で管理します。</summary>
    internal interface IVideoSourcePrefetch
    {
        int PrefetchFrameIndex(TimeSpan position, CancellationToken cancellation);
        int PrefetchFrameIndex(TimeSpan position, CancellationToken cancellation, bool preview)
            => PrefetchFrameIndex(position, cancellation);
    }

    internal sealed record VideoColorAxis<T>(T Frame, T Codec, T Effective, SourceColorAxisProvenance Provenance)
        where T : struct, Enum
    {
        public bool Conflict => !EqualityComparer<T>.Default.Equals(Frame, default)
            && !EqualityComparer<T>.Default.Equals(Codec, default)
            && !EqualityComparer<T>.Default.Equals(Frame, Codec);
    }

    internal sealed record VideoSourceColorInfo(string StorageId, int BitDepth,
        VideoColorAxis<ColorPrimaries> Primaries, VideoColorAxis<ColorTransfer> Transfer,
        VideoColorAxis<ColorMatrix> Matrix, VideoColorAxis<ColorRange> Range,
        double? MaxCllNits = null, double? MasteringDisplayPeakNits = null);

    internal sealed record VideoFrameTiming(long SourceTimestamp, TimeSpan PresentationTime, TimeSpan Duration);

    internal sealed record VideoFrameGeometry(int CodedWidth, int CodedHeight, Matrix3x2 Transform)
    {
        internal bool IsValid => CodedWidth > 0 && CodedHeight > 0
            && float.IsFinite(Transform.M11) && float.IsFinite(Transform.M12)
            && float.IsFinite(Transform.M21) && float.IsFinite(Transform.M22)
            && float.IsFinite(Transform.M31) && float.IsFinite(Transform.M32)
            && float.IsFinite(Transform.GetDeterminant()) && Transform.GetDeterminant() != 0;
    }

    /// <summary>所有権付きのデコード済みデータの供給元と、変更不可の素材情報を保持します。Create は結果に関わらず画素の所有権を引き取ります。</summary>
    internal sealed class DecodedVideoFrame : IDisposable
    {
        private IColorFrame? pixels;
        private readonly VideoFileSourceUpdateContext update;
        internal ColorFrameInfo CapturedInfo
        {
            get;
        }
        private DecodedVideoFrame(VideoFileSourceUpdateContext update, IColorFrame pixels,
            ColorFrameInfo info, VideoFrameTiming timing, VideoFrameGeometry geometry, VideoSourceColorInfo sourceColor)
        {
            this.update = update;
            this.pixels = pixels;
            CapturedInfo = info;
            Timing = timing;
            Geometry = geometry;
            SourceColor = sourceColor;
        }
        public IColorFrame Pixels => Volatile.Read(ref pixels) ?? throw new ObjectDisposedException(nameof(DecodedVideoFrame));
        public VideoFrameTiming Timing
        {
            get;
        }
        public VideoFrameGeometry Geometry
        {
            get;
        }
        public VideoSourceColorInfo SourceColor
        {
            get;
        }

        public static DecodedVideoFrame Create(VideoFileSourceUpdateContext context, IColorFrame pixels,
            VideoFrameTiming timing, VideoFrameGeometry geometry, VideoSourceColorInfo sourceColor)
        {
            ArgumentNullException.ThrowIfNull(pixels);
            try
            {
                ArgumentNullException.ThrowIfNull(context);
                ArgumentNullException.ThrowIfNull(timing);
                ArgumentNullException.ThrowIfNull(geometry);
                ArgumentNullException.ThrowIfNull(sourceColor);
                context.RequireCurrent();
                var info = pixels.Info;
                if (timing.SourceTimestamp == long.MinValue || timing.PresentationTime.Ticks < 0 || timing.Duration.Ticks <= 0
                    || !geometry.IsValid || geometry.CodedWidth != info.Storage.Width || geometry.CodedHeight != info.Storage.Height
                    || info.Frame != context.Frame || info.Binding != context.Binding || info.Context != context.Context
                    || info.Stage != FrameStage.SourceRgb
                    || info.PixelFormat != PixelFormat.Rgba32Float || info.Precision != DrawPrecision.Float32
                    || info.SurfaceFormat != SurfaceFormat.R32G32B32A32Float || info.Transport != ImageTransport.MaterializedSurface
                    || !info.IsPremultiplied || info.ColorOrNull is null
                    || !VideoSourceColorValidation.TryValidate(sourceColor, context.Resolution.Request, out _)
                    || !context.ValidateColor(info, sourceColor))
                {
                    throw new InvalidOperationException("decoded-video-frame-contract-invalid");
                }

                context.RequireCurrent();
                if (!FrameBorrow.Matches(info, pixels.Info))
                {
                    throw new InvalidOperationException("decoded-video-frame-changed");
                }

                return new(context, pixels, info, timing, geometry, sourceColor);
            }
            catch (Exception error)
            {
                try
                {
                    pixels.Dispose();
                }
                catch (Exception cleanup) { throw new AggregateException(error, cleanup); }
                throw;
            }
        }

        internal void RequireCurrent(VideoFileSourceUpdateContext context)
        {
            if (!ReferenceEquals(context, update))
            {
                throw new VideoInputResolutionSnapshotStaleException();
            }

            context.RequireCurrent();
            if (!FrameBorrow.Matches(CapturedInfo, Pixels.Info))
            {
                throw new InvalidOperationException("decoded-video-frame-changed");
            }
        }
        public void Dispose() => Interlocked.Exchange(ref pixels, null)?.Dispose();
    }
}
