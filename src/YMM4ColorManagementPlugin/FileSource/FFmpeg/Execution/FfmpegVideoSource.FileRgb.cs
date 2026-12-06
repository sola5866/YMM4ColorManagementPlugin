using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Contracts;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Planning;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution
{
    internal sealed partial class FfmpegVideoSource
    {
        // 中核へ渡す境界は .NET と Direct2D の型で構成する。保持を取得した側が返却する。
        public IDisposable ObserveFileRgbUpdate(Action<TimeSpan, object?> publish)
            => session.ObserveBitmapBrushUpdate((time, frame) => publish(time, frame?.Retain()), keepSourceColor: true);

        public IDisposable ObserveSourceRgbUpdate(Action<TimeSpan, object?> publish) => session.ObserveSourceRgbUpdate(publish);

        public (ID2D1Bitmap1 Bitmap, Func<object> Retain, Action Abandon, int Primaries, int Transfer, bool Assumed)
            DescribeFileRgbFrame(object retained)
        {
            if (retained is RawVideoFrame raw)
            {
                var resolution = raw.Resolution;
                var color = resolution.Effective ?? throw new NotSupportedException("The decoded color is unresolved.");
                var assumed = resolution.Primaries.Provenance == SourceColorProvenance.AssumedFallback ||
                    resolution.Transfer.Provenance == SourceColorProvenance.AssumedFallback ||
                    resolution.Matrix.Provenance == SourceColorProvenance.AssumedFallback ||
                    resolution.Range.Provenance == SourceColorProvenance.AssumedFallback;
                return ((ID2D1Bitmap1)raw.Pixels, raw.Retain, raw.Quarantine, (int)color.Primaries, (int)color.Transfer, assumed);
            }

            var frame = (Publication.VideoOutput.StandardSrgbVideoFrame)retained;
            return (frame.Bitmap, frame.Retain, frame.Quarantine, frame.SourceColor.Primaries, frame.SourceColor.Transfer, false);
        }
    }
}
