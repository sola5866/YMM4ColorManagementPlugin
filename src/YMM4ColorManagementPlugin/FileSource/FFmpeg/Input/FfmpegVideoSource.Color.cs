using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Planning;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Contracts;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution
{
    internal sealed partial class FfmpegVideoSource
    {
        private (long Device, long Queue)? publicationQueue;
        public VideoInputSourceSignal SourceSignal { get; } = new Facts(signal).Signal();
        public int PrefetchFrameIndex(TimeSpan position, CancellationToken cancellation, bool preview)
            => preview ? PrefetchPreviewFrame(position, cancellation) : PrefetchFrameIndex(position, cancellation);

        public VideoRgbFrame ReadFrame(VideoFrameRequest request)
        {
            request.RequireCurrent();
            var automatic = request.OverridePrimaries == ColorPrimaries.Unknown && request.OverrideTransfer == ColorTransfer.Unknown
                && request.OverrideMatrix == ColorMatrix.Unknown && request.OverrideRange == ColorRange.Unknown;
            var assignment = new SourceColorAssignmentRequest(automatic ? SourceColorAssignmentMode.Auto : SourceColorAssignmentMode.Override,
                request.AssignmentGeneration, Primaries(request.OverridePrimaries),
                Transfer(request.OverrideTransfer), Matrix(request.OverrideMatrix), Range(request.OverrideRange),
                request.AllowReliableEmbeddedMetadata, request.AllowCodecContainerInference, request.AllowAssumedColorFallback);
            var queue = publicationQueue ??= session.PublicationQueue;
            var raw = session.PrepareFrame(request.Position, new(request.AssignmentId, assignment, request.IsExport ? 2 : 1,
                request.CancellationToken, request.RequireCurrent)
            {
                OrderedDestination = request.AllowQueuedRead ? queue : null
            });
            try
            {
                request.RequireCurrent();
                var accepted = raw.GetAcceptedPixels();
                var ordered = raw.GetConsumerOrderedPixels();
                var ready = ordered.Bitmap == 0 ? raw.GetCompletedPixels() : ordered;
                if (ordered.Bitmap != 0 && !request.AllowQueuedRead
                    || ready.Bitmap == 0 || ready.Bitmap != accepted.Bitmap || ready.Device != queue.Device || ready.Queue != queue.Queue
                    || ready.DeviceGeneration != accepted.DeviceGeneration || ready.ResourceGeneration != accepted.ResourceGeneration
                    || ready.FrameSequence != accepted.FrameSequence)
                {
                    throw new InvalidOperationException("Video frame does not match its publication queue.");
                }

                var timing = new VideoFrameTiming(raw.Timestamp, raw.Position, raw.Duration);
                var geometry = new VideoFrameGeometry(raw.Width, raw.Height, raw.Transform);
                var color = new Facts(raw.Facts).Color();
                return new(request, new RawLease(raw, raw.BeginConsumerRead()), timing, geometry, color);
            }
            catch
            {
                raw.Dispose();
                throw;
            }
        }

        private sealed class Facts(RawVideoFacts value)
        {
            internal VideoInputSourceSignal Signal()
            {
                static int First((int Frame, int Codec, int Container, int, int) v) => v.Frame > 0 ? v.Frame : v.Codec > 0 ? v.Codec : v.Container > 0 ? v.Container : 0;
                var transfer = FfmpegFileRgbColor.ReadTransfer(First(value.GetTransfer()));
                return new()
                {
                    StorageId = value.StorageId,
                    BitDepth = value.BitDepth,
                    Primaries = FfmpegFileRgbColor.ReadPrimaries(First(value.GetPrimaries())),
                    Transfer = transfer,
                    Matrix = ReadMatrix(First(value.GetMatrix())),
                    Range = ReadRange(First(value.GetRange())),
                    ReferenceWhiteNits = 100,
                    NominalPeakNits = transfer == ColorTransfer.Pq ? 10000 : transfer == ColorTransfer.Hlg ? 1000 : 100
                };
            }
            private static VideoColorAxis<T> Map<T>((int Frame, int Codec, int Container, int Effective, int Provenance) axis, Func<int, T> map) where T : struct, Enum
                => new(map(axis.Frame), map(axis.Codec != 0 ? axis.Codec : axis.Container), map(axis.Effective), axis.Provenance switch
                {
                    1 => SourceColorAxisProvenance.ReliableEmbeddedMetadata,
                    2 => SourceColorAxisProvenance.CodecContainerInference,
                    3 => SourceColorAxisProvenance.UserOverride,
                    4 => SourceColorAxisProvenance.AssumedFallback,
                    _ => SourceColorAxisProvenance.Unknown
                });
            internal VideoSourceColorInfo Color() => new(value.StorageId, value.BitDepth, Map(value.GetPrimaries(), FfmpegFileRgbColor.ReadPrimaries), Map(value.GetTransfer(), FfmpegFileRgbColor.ReadTransfer), Map(value.GetMatrix(), ReadMatrix), Map(value.GetRange(), ReadRange), value.MaxCll);
        }
        private static ColorMatrix ReadMatrix(int v) => v switch { 1 => ColorMatrix.Bt709Ncl, 2 => ColorMatrix.Bt2020Ncl, 3 => ColorMatrix.IdentityRgb, 4 => ColorMatrix.Bt601, _ => ColorMatrix.Unknown };
        private static ColorRange ReadRange(int v) => v switch { 1 => ColorRange.Limited, 2 => ColorRange.Full, _ => ColorRange.Unknown };

        private static DecodedColorPrimaries Primaries(ColorPrimaries value) => value switch
        {
            ColorPrimaries.Unknown => DecodedColorPrimaries.Unknown,
            ColorPrimaries.Bt709 => DecodedColorPrimaries.Bt709,
            ColorPrimaries.Bt2020 => DecodedColorPrimaries.Bt2020,
            ColorPrimaries.Smpte170M => DecodedColorPrimaries.Smpte170M,
            ColorPrimaries.Bt470Bg => DecodedColorPrimaries.Bt470Bg,
            _ => DecodedColorPrimaries.Unsupported,
        };

        private static DecodedColorTransfer Transfer(ColorTransfer value) => value switch
        {
            ColorTransfer.Unknown => DecodedColorTransfer.Unknown,
            ColorTransfer.Bt709 => DecodedColorTransfer.Bt709,
            ColorTransfer.Pq => DecodedColorTransfer.Pq,
            ColorTransfer.Hlg => DecodedColorTransfer.Hlg,
            ColorTransfer.Smpte170M => DecodedColorTransfer.Smpte170M,
            ColorTransfer.Srgb => DecodedColorTransfer.Srgb,
            _ => DecodedColorTransfer.Unsupported,
        };

        private static DecodedColorMatrix Matrix(ColorMatrix value) => value switch
        {
            ColorMatrix.Unknown => DecodedColorMatrix.Unknown,
            ColorMatrix.Bt709Ncl => DecodedColorMatrix.Bt709Ncl,
            ColorMatrix.Bt2020Ncl => DecodedColorMatrix.Bt2020Ncl,
            ColorMatrix.IdentityRgb => DecodedColorMatrix.IdentityRgb,
            ColorMatrix.Bt601 => DecodedColorMatrix.Bt601,
            _ => DecodedColorMatrix.Unsupported,
        };

        private static DecodedColorRange Range(ColorRange value) => value switch
        {
            ColorRange.Unknown => DecodedColorRange.Unknown,
            ColorRange.Limited => DecodedColorRange.Limited,
            ColorRange.Full => DecodedColorRange.Full,
            _ => DecodedColorRange.Unsupported,
        };
    }
}
