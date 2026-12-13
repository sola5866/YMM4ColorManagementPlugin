// FFmpegの動画から表示寸法と幾何メタデータを読み取る。
using System.IO;
using FFmpeg.AutoGen;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Runtime;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Mapping
{
    internal static unsafe class FfmpegGeometryMetadataReader
    {
        internal static DecodedVideoGeometry Read(FfmpegDecodeResources resources, int width, int height)
        {
            var stream = resources.Stream;
            var aspect = ffmpeg.av_guess_sample_aspect_ratio(resources.Format, stream, null);
            return DecodedVideoGeometry.Create(
                width, height, aspect.num, aspect.den, GetClockwiseRotationDegrees(stream));
        }

        private static double GetClockwiseRotationDegrees(AVStream* stream)
        {
            var sideData = ffmpeg.av_packet_side_data_get(
                stream->codecpar->coded_side_data,
                stream->codecpar->nb_coded_side_data,
                AVPacketSideDataType.AV_PKT_DATA_DISPLAYMATRIX);
            if (sideData is null)
            {
                return 0;
            }

            if (sideData->data is null || sideData->size < checked((ulong)(int_array9.Size * sizeof(int))))
            {
                throw new InvalidDataException("Video display matrix is truncated.");
            }

            var matrix = *(int_array9*)sideData->data;
            var rotation = ffmpeg.av_display_rotation_get(in matrix);
            if (!double.IsFinite(rotation))
            {
                throw new InvalidDataException("Video display matrix has no finite rotation.");
            }

            return rotation;
        }
    }
}
