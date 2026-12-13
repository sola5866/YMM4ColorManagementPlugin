using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
// FFmpegソフトウェア復号フレームからCPU画素payloadとplaneを構築する。
using FFmpeg.AutoGen;
using System.IO;
using System.Runtime.InteropServices;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Mapping;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Cpu
{
    internal static unsafe class FfmpegCpuFrameCopier
    {
        internal static DecodedFrame CopyFrame(
            AVFrame* source,
            DecodedStorageDescriptor storage,
            DecodedSourceColorEvidence colorEvidence,
            DecodedFrameTiming timing,
            int index, InputCpuMemoryBudget? memory = null)
        {
            byte[] Allocate(int length) => memory?.AllocateBytes(length, "video-decoded-cpu-payload") ?? new byte[length];
            ArgumentNullException.ThrowIfNull(storage);
            ArgumentNullException.ThrowIfNull(colorEvidence);
            var format = (AVPixelFormat)source->format;
            var formatInfo = FfmpegFrameContractMapper.MapPixelFormat(format, hardwareFrame: false);
            if (formatInfo is not { CpuReadable: true } mapped || mapped.Storage != storage.Storage
                || source->width != storage.Width || source->height != storage.Height
                || storage.Width <= 0 || storage.Height <= 0)
            {
                throw new InvalidDataException($"The decoded pixel format {format} has no CPU payload mapper.");
            }

            if (format is AVPixelFormat.AV_PIX_FMT_BGRA or AVPixelFormat.AV_PIX_FMT_RGBA or AVPixelFormat.AV_PIX_FMT_X2BGR10LE)
            {
                var x2bgr = format == AVPixelFormat.AV_PIX_FMT_X2BGR10LE;
                var rowBytes = checked(source->width * 4);
                var packedData = Allocate(checked(rowBytes * source->height));
                CopyPlane(source->data[0], source->linesize[0], rowBytes, source->height, packedData, 0);
                DecodedCpuPlaneDescriptor[] packedPlanes =
                [
                    CreatePlane(DecodedPlaneComponent.PackedColor, x2bgr ? 10 : 8, x2bgr ? 32 : 8,
                        DecodedSampleAlignment.LeastSignificantBits, 1, 1, 0, rowBytes, source->height),
                ];
                var packed = new DecodedFrame(storage, colorEvidence,
                    new DecodedCpuFramePayload(packedData, Array.AsReadOnly(packedPlanes)), timing, index);
                var packedFailure = packed.Validate();
                if (packedFailure != DecodedFrameValidationFailure.None)
                {
                    throw new InvalidDataException($"The decoded packed payload is invalid: {packedFailure}.");
                }

                return packed;
            }
            if (format is AVPixelFormat.AV_PIX_FMT_GBRP or AVPixelFormat.AV_PIX_FMT_GBRP10LE
                or AVPixelFormat.AV_PIX_FMT_GBRP12LE)
            {
                var bits = format == AVPixelFormat.AV_PIX_FMT_GBRP ? 8
                    : format == AVPixelFormat.AV_PIX_FMT_GBRP10LE ? 10 : 12;
                var rgbContainerBits = bits == 8 ? 8 : 16;
                var rowBytes = checked(source->width * (rgbContainerBits / 8));
                var planeLength = checked(rowBytes * source->height);
                var rgbData = Allocate(checked(planeLength * 3));
                var components = new[] { DecodedPlaneComponent.Green,
                    DecodedPlaneComponent.Blue, DecodedPlaneComponent.Red };
                var rgbPlanes = new DecodedCpuPlaneDescriptor[3];
                for (var i = 0; i < 3; i++)
                {
                    CopyPlane(source->data[checked((uint)i)], source->linesize[checked((uint)i)], rowBytes,
                        source->height, rgbData, i * planeLength);
                    rgbPlanes[i] = CreatePlane(components[i], bits, rgbContainerBits,
                        DecodedSampleAlignment.LeastSignificantBits, 1, 1,
                        i * planeLength, rowBytes, source->height);
                }
                var rgb = new DecodedFrame(storage, colorEvidence,
                    new DecodedCpuFramePayload(rgbData, Array.AsReadOnly(rgbPlanes)), timing, index);
                var rgbFailure = rgb.Validate();
                if (rgbFailure != DecodedFrameValidationFailure.None)
                {
                    throw new InvalidDataException($"The decoded RGB payload is invalid: {rgbFailure}.");
                }

                return rgb;
            }
            var sampleBits = DecodedStorageIdentity.GetBitDepth(mapped.Storage)!.Value;
            var containerBits = sampleBits == 8 ? 8 : 16;
            var bytesPerSample = containerBits / 8;
            var yRowBytes = checked(source->width * bytesPerSample);
            var yLength = checked(yRowBytes * source->height);
            var semiPlanar = DecodedStorageIdentity.IsSemiPlanar(mapped.Storage);
            var hasAlpha = DecodedStorageIdentity.HasPlanarAlpha(mapped.Storage);
            var subsampling = DecodedStorageIdentity.GetChromaSubsampling(storage.Storage)
                ?? throw new InvalidDataException("The decoded planar subsampling is unsupported.");
            var chromaWidth = source->width / subsampling.Horizontal
                + (source->width % subsampling.Horizontal == 0 ? 0 : 1);
            var chromaHeight = source->height / subsampling.Vertical
                + (source->height % subsampling.Vertical == 0 ? 0 : 1);
            var chromaRowBytes = semiPlanar
                ? checked(chromaWidth * 2 * bytesPerSample)
                : checked(chromaWidth * bytesPerSample);
            var chromaLength = checked(chromaRowBytes * chromaHeight);
            var colorLength = checked(yLength + chromaLength * (semiPlanar ? 1 : 2));
            var data = Allocate(checked(colorLength + (hasAlpha ? yLength : 0)));
            CopyPlane(source->data[0], source->linesize[0], yRowBytes, source->height, data, 0);
            CopyPlane(source->data[1], source->linesize[1], chromaRowBytes, chromaHeight, data, yLength);
            DecodedCpuPlaneDescriptor[] planes;
            var alignment = semiPlanar && sampleBits > 8
                ? DecodedSampleAlignment.MostSignificantBits
                : DecodedSampleAlignment.LeastSignificantBits;
            if (semiPlanar)
            {
                planes =
                [
                    CreatePlane(DecodedPlaneComponent.Luma, sampleBits, containerBits, alignment, 1, 1,
                        0, yRowBytes, source->height),
                    CreatePlane(DecodedPlaneComponent.ChromaBlueRedInterleaved, sampleBits, containerBits, alignment,
                        subsampling.Horizontal, subsampling.Vertical,
                        yLength, chromaRowBytes, chromaHeight),
                ];
            }
            else
            {
                CopyPlane(source->data[2], source->linesize[2], chromaRowBytes, chromaHeight,
                    data, yLength + chromaLength);
                planes =
                [
                    CreatePlane(DecodedPlaneComponent.Luma, sampleBits, containerBits, alignment, 1, 1,
                        0, yRowBytes, source->height),
                    CreatePlane(DecodedPlaneComponent.ChromaBlueDifference, sampleBits, containerBits, alignment,
                        subsampling.Horizontal, subsampling.Vertical,
                        yLength, chromaRowBytes, chromaHeight),
                    CreatePlane(DecodedPlaneComponent.ChromaRedDifference, sampleBits, containerBits, alignment,
                        subsampling.Horizontal, subsampling.Vertical,
                        yLength + chromaLength, chromaRowBytes, chromaHeight),
                ];
            }

            if (hasAlpha)
            {
                // YUVA444 のアルファは t3 に対応する独立面。輝度と同じ寸法で全コード域を保持する。
                CopyPlane(source->data[3], source->linesize[3], yRowBytes, source->height, data, colorLength);
                var alphaBits = DecodedStorageIdentity.GetStraightAlphaBitDepth(mapped.Storage);
                planes = [.. planes, CreatePlane(DecodedPlaneComponent.Alpha, alphaBits, containerBits,
                    DecodedSampleAlignment.LeastSignificantBits, 1, 1, colorLength, yRowBytes, source->height)];
            }

            var payload = new DecodedCpuFramePayload(data, Array.AsReadOnly(planes));
            var result = new DecodedFrame(storage, colorEvidence, payload, timing, index);
            var failure = result.Validate();
            if (failure != DecodedFrameValidationFailure.None)
            {
                throw new InvalidDataException($"The decoded CPU payload is invalid: {failure}.");
            }

            return result;
        }

        private static DecodedCpuPlaneDescriptor CreatePlane(
            DecodedPlaneComponent component,
            int sampleBits,
            int containerBits,
            DecodedSampleAlignment alignment,
            int horizontalSubsampling,
            int verticalSubsampling,
            int offset,
            int rowBytes,
            int rows) => new(
                component,
            SampleBits: sampleBits,
            ContainerBits: containerBits,
                alignment,
                horizontalSubsampling,
                verticalSubsampling,
                offset,
                Stride: rowBytes,
                RowBytes: rowBytes,
                Rows: rows,
                Length: checked(rowBytes * rows));

        private static void CopyPlane(
            byte* source, int stride, int width, int height, byte[] destination, int offset)
        {
            if (source is null || stride < width)
            {
                throw new InvalidDataException("The decoded plane is unavailable or has an unsupported stride.");
            }

            for (var row = 0; row < height; row++)
            {
                Marshal.Copy((nint)(source + (nint)row * stride), destination, offset + row * width, width);
            }
        }

    }
}
