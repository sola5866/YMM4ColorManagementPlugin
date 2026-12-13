// FFmpegのフレーム情報を復号フレームの共通契約へ写す。
using FFmpeg.AutoGen;
using System.IO;
using System.Runtime.InteropServices;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Runtime;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Mapping
{
    internal static unsafe class FfmpegFrameContractMapper
    {
        // CPU から読み取れるかは、内部の格納形式に加えて FFmpeg が返したフレーム表現で決まる。
        internal static (DecodedPixelStorage Storage, bool CpuReadable)? MapPixelFormat(
            AVPixelFormat format, bool hardwareFrame) => format switch
            {
                AVPixelFormat.AV_PIX_FMT_YUV420P => (DecodedPixelStorage.Yuv420P, true),
                // 旧来のフルレンジ表記でも、面の配置は YUV420P と共通。
                AVPixelFormat.AV_PIX_FMT_YUVJ420P when !hardwareFrame => (DecodedPixelStorage.Yuv420P, true),
                AVPixelFormat.AV_PIX_FMT_YUV420P10LE => (DecodedPixelStorage.Yuv420P10Le, true),
                AVPixelFormat.AV_PIX_FMT_YUV420P12LE => (DecodedPixelStorage.Yuv420P12Le, true),
                AVPixelFormat.AV_PIX_FMT_YUV422P => (DecodedPixelStorage.Yuv422P, true),
                AVPixelFormat.AV_PIX_FMT_YUVJ422P when !hardwareFrame => (DecodedPixelStorage.Yuv422P, true),
                AVPixelFormat.AV_PIX_FMT_YUV422P10LE => (DecodedPixelStorage.Yuv422P10Le, true),
                AVPixelFormat.AV_PIX_FMT_YUV422P12LE => (DecodedPixelStorage.Yuv422P12Le, true),
                AVPixelFormat.AV_PIX_FMT_YUV444P => (DecodedPixelStorage.Yuv444P, true),
                AVPixelFormat.AV_PIX_FMT_YUVJ444P when !hardwareFrame => (DecodedPixelStorage.Yuv444P, true),
                AVPixelFormat.AV_PIX_FMT_YUV444P10LE => (DecodedPixelStorage.Yuv444P10Le, true),
                AVPixelFormat.AV_PIX_FMT_YUV444P12LE => (DecodedPixelStorage.Yuv444P12Le, true),
                AVPixelFormat.AV_PIX_FMT_YUVA444P10LE when !hardwareFrame => (DecodedPixelStorage.Yuva444P10Le, true),
                AVPixelFormat.AV_PIX_FMT_YUVA444P12LE when !hardwareFrame => (DecodedPixelStorage.Yuva444P12Le, true),
                AVPixelFormat.AV_PIX_FMT_NV12 => (DecodedPixelStorage.Nv12, true),
                AVPixelFormat.AV_PIX_FMT_P010LE => (DecodedPixelStorage.P010, true),
                AVPixelFormat.AV_PIX_FMT_P012LE => (DecodedPixelStorage.P012, !hardwareFrame),
                AVPixelFormat.AV_PIX_FMT_NV16 when !hardwareFrame => (DecodedPixelStorage.Nv16, true),
                AVPixelFormat.AV_PIX_FMT_P210LE when !hardwareFrame => (DecodedPixelStorage.P210, true),
                AVPixelFormat.AV_PIX_FMT_BGRA => (DecodedPixelStorage.Bgra, true),
                AVPixelFormat.AV_PIX_FMT_RGBA => (DecodedPixelStorage.Rgba, true),
                AVPixelFormat.AV_PIX_FMT_GBRP => (DecodedPixelStorage.Gbrp, true),
                AVPixelFormat.AV_PIX_FMT_GBRP10LE => (DecodedPixelStorage.Gbrp10Le, true),
                AVPixelFormat.AV_PIX_FMT_GBRP12LE => (DecodedPixelStorage.Gbrp12Le, true),
                AVPixelFormat.AV_PIX_FMT_YUYV422 when hardwareFrame => (DecodedPixelStorage.Yuy2, false),
                AVPixelFormat.AV_PIX_FMT_Y210LE when hardwareFrame => (DecodedPixelStorage.Y210, false),
                AVPixelFormat.AV_PIX_FMT_Y212LE when hardwareFrame => (DecodedPixelStorage.Y212, false),
                AVPixelFormat.AV_PIX_FMT_VUYX when hardwareFrame => (DecodedPixelStorage.Ayuv, false),
                AVPixelFormat.AV_PIX_FMT_XV30LE when hardwareFrame => (DecodedPixelStorage.Y410, false),
                AVPixelFormat.AV_PIX_FMT_XV36LE when hardwareFrame => (DecodedPixelStorage.Y412, false),
                AVPixelFormat.AV_PIX_FMT_X2BGR10LE => (DecodedPixelStorage.X2Bgr10Le, !hardwareFrame),
                _ => null,
            };

        internal static DecodedStorageDescriptor CreateStorage(AVFrame* source,
            FfmpegDecodeResources? resources = null)
        {
            var format = (AVPixelFormat)source->format;
            var hardwareFrame = format == AVPixelFormat.AV_PIX_FMT_D3D11;
            if (hardwareFrame || format == AVPixelFormat.AV_PIX_FMT_VULKAN)
            {
                var context = source->hw_frames_ctx is null
                    ? null : (AVHWFramesContext*)source->hw_frames_ctx->data;
                format = context is not null && context->format == format
                    ? context->sw_format : AVPixelFormat.AV_PIX_FMT_NONE;
            }
            var streamChroma = resources is not null && resources.Stream->codecpar is not null
                ? resources.Stream->codecpar->chroma_location
                : AVChromaLocation.AVCHROMA_LOC_UNSPECIFIED;
            var formatInfo = MapPixelFormat(format, hardwareFrame);
            var decoderChroma = resources is null ? AVChromaLocation.AVCHROMA_LOC_UNSPECIFIED
                : resources.Decoder->chroma_sample_location;
            var codec = resources is null ? AVCodecID.AV_CODEC_ID_NONE : resources.Decoder->codec_id;
            var interlaced = (source->flags & ffmpeg.AV_FRAME_FLAG_INTERLACED) != 0
                || (resources is not null && (IsFieldOrderInterlaced(resources.Decoder->field_order)
                    || (resources.Stream->codecpar is not null
                        && IsFieldOrderInterlaced(resources.Stream->codecpar->field_order))));
            var resolved = ResolveChromaPosition(source->chroma_location, streamChroma,
                decoderChroma, codec, format, interlaced, resources is not null && resources.IsJfifJpegFrame(source));
            return new DecodedStorageDescriptor(
                formatInfo?.Storage ?? DecodedPixelStorage.Unknown,
                formatInfo is null ? 0 : DecodedStorageIdentity.GetBitDepth(formatInfo.Value.Storage)!.Value,
                format is AVPixelFormat.AV_PIX_FMT_BGRA or AVPixelFormat.AV_PIX_FMT_RGBA
                    or AVPixelFormat.AV_PIX_FMT_GBRP or AVPixelFormat.AV_PIX_FMT_GBRP10LE
                    or AVPixelFormat.AV_PIX_FMT_GBRP12LE
                    or AVPixelFormat.AV_PIX_FMT_X2BGR10LE
                    ? ChromaLocation.Unknown
                    : resolved.Location,
                source->width,
                source->height)
            {
                FrameChromaLocation = MapChromaLocation(source->chroma_location),
                StreamChromaLocation = MapChromaLocation(streamChroma),
                DecoderChromaLocation = MapChromaLocation(decoderChroma),
                IsAv1ChromaLocationAssumedCenter = resolved.Origin == ChromaLocationOrigin.ApplicationAssumption,
                ChromaLocationOrigin = resolved.Origin,
                ChromaLocationRule = resolved.Rule,
                IsInterlaced = interlaced,
            };
        }

        internal static ChromaLocation ResolveChromaLocation(AVChromaLocation frame,
            AVChromaLocation stream, AVChromaLocation decoder, AVCodecID codec,
            AVPixelFormat format) => ResolveChromaPosition(frame, stream, decoder, codec, format).Location;

        private static bool IsFieldOrderInterlaced(AVFieldOrder order) =>
            order is not (AVFieldOrder.AV_FIELD_UNKNOWN or AVFieldOrder.AV_FIELD_PROGRESSIVE);

        internal static (ChromaLocation Location, ChromaLocationOrigin Origin, string? Rule) ResolveChromaPosition(
            AVChromaLocation frame, AVChromaLocation stream, AVChromaLocation decoder, AVCodecID codec,
            AVPixelFormat format, bool interlaced = false, bool jfif = false)
        {
            var mapped = MapChromaLocation(frame);
            if (mapped != ChromaLocation.Unknown)
            {
                return (mapped, ChromaLocationOrigin.Frame, null);
            }

            mapped = MapChromaLocation(stream);
            if (mapped != ChromaLocation.Unknown)
            {
                return (mapped, ChromaLocationOrigin.Stream, null);
            }

            mapped = MapChromaLocation(decoder);
            if (mapped != ChromaLocation.Unknown)
            {
                return (mapped, ChromaLocationOrigin.Decoder, null);
            }

            var yuv420 = format is AVPixelFormat.AV_PIX_FMT_YUV420P
                    or AVPixelFormat.AV_PIX_FMT_YUVJ420P
                    or AVPixelFormat.AV_PIX_FMT_YUV420P10LE
                    or AVPixelFormat.AV_PIX_FMT_YUV420P12LE
                    or AVPixelFormat.AV_PIX_FMT_NV12
                    or AVPixelFormat.AV_PIX_FMT_P010LE
                    or AVPixelFormat.AV_PIX_FMT_P012LE;
            var yuv422 = format is AVPixelFormat.AV_PIX_FMT_YUV422P or AVPixelFormat.AV_PIX_FMT_YUVJ422P or AVPixelFormat.AV_PIX_FMT_YUV422P10LE
                or AVPixelFormat.AV_PIX_FMT_YUV422P12LE or AVPixelFormat.AV_PIX_FMT_YUYV422
                or AVPixelFormat.AV_PIX_FMT_NV16 or AVPixelFormat.AV_PIX_FMT_P210LE
                or AVPixelFormat.AV_PIX_FMT_Y210LE or AVPixelFormat.AV_PIX_FMT_Y212LE;
            if ((!yuv420 && !yuv422) || interlaced)
            {
                return (ChromaLocation.Unknown, ChromaLocationOrigin.Unresolved, null);
            }

            if (codec == AVCodecID.AV_CODEC_ID_MJPEG && jfif)
            {
                return (ChromaLocation.Center, ChromaLocationOrigin.Jfif, yuv420 ? "jfif-420-center-v1" : "jfif-422-center-v1");
            }
            // 4:2:2 では垂直方向を間引かない。Left と TopLeft の有効オフセットはどちらも (0, 0)。
            if (yuv422)
            {
                return codec switch
                {
                    AVCodecID.AV_CODEC_ID_H264 => (ChromaLocation.Left, ChromaLocationOrigin.CodecDefault, "h264-422-colocated-v1"),
                    AVCodecID.AV_CODEC_ID_HEVC => (ChromaLocation.Left, ChromaLocationOrigin.CodecDefault, "hevc-422-colocated-v1"),
                    AVCodecID.AV_CODEC_ID_MPEG2VIDEO => (ChromaLocation.Left, ChromaLocationOrigin.CodecDefault, "mpeg2-422-colocated-v1"),
                    AVCodecID.AV_CODEC_ID_VP9 => (ChromaLocation.Left, ChromaLocationOrigin.CodecDefault, "vp9-422-colocated-v1"),
                    // SMPTE RDD 36 の ProRes は 4:2:2 または 4:4:4。4:2:2 は左の輝度サンプルと同じ水平位置を使う。
                    AVCodecID.AV_CODEC_ID_PRORES => (ChromaLocation.Left, ChromaLocationOrigin.CodecDefault, "prores-422-colocated-v1"),
                    _ => (ChromaLocation.Unknown, ChromaLocationOrigin.Unresolved, null),
                };
            }

            return codec switch
            {
                AVCodecID.AV_CODEC_ID_H264 => (ChromaLocation.Left, ChromaLocationOrigin.CodecDefault, "h264-420-left-v1"),
                AVCodecID.AV_CODEC_ID_HEVC => (ChromaLocation.Left, ChromaLocationOrigin.CodecDefault, "hevc-420-left-v1"),
                AVCodecID.AV_CODEC_ID_MPEG2VIDEO => (ChromaLocation.Left, ChromaLocationOrigin.CodecDefault, "mpeg2-420-left-v1"),
                AVCodecID.AV_CODEC_ID_MPEG4 => (ChromaLocation.Left, ChromaLocationOrigin.CodecDefault, "mpeg4-420-left-v1"),
                AVCodecID.AV_CODEC_ID_MPEG1VIDEO => (ChromaLocation.Center, ChromaLocationOrigin.CodecDefault, "mpeg1-420-center-v1"),
                AVCodecID.AV_CODEC_ID_H263 => (ChromaLocation.Center, ChromaLocationOrigin.CodecDefault, "h263-420-center-v1"),
                AVCodecID.AV_CODEC_ID_VP9 => (ChromaLocation.TopLeft, ChromaLocationOrigin.CodecDefault, "vp9-420-colocated-v1"),
                AVCodecID.AV_CODEC_ID_VC1 => (ChromaLocation.Left, ChromaLocationOrigin.CodecDefault, "vc1-420-left-v1"),
                AVCodecID.AV_CODEC_ID_WMV3 => (ChromaLocation.Left, ChromaLocationOrigin.CodecDefault, "wmv3-420-left-v1"),
                // AV1 の Unknown には規格上の位置指定がないため、明示されたアプリ側の仮定を使う。
                AVCodecID.AV_CODEC_ID_AV1 => (ChromaLocation.Center, ChromaLocationOrigin.ApplicationAssumption, "av1-420-center-assumption-v1"),
                _ => (ChromaLocation.Unknown, ChromaLocationOrigin.Unresolved, null),
            };
        }

        // JPEG のヘッダーマーカーだけを調べる。圧縮スキャンのデータへ入らず、パケットのポインターも保持しない。
        internal static bool IsJfifJpeg(ReadOnlySpan<byte> data)
        {
            if (data.Length < 4 || data[0] != 0xff || data[1] != 0xd8)
            {
                return false;
            }

            var position = 2;
            while (position < data.Length)
            {
                if (data[position++] != 0xff)
                {
                    return false;
                }

                while (position < data.Length && data[position] == 0xff)
                {
                    position++;
                }

                if (position >= data.Length)
                {
                    return false;
                }

                var marker = data[position++];
                if (marker is 0 or 0xd8 or 0xd9 or 0xda)
                {
                    return false;
                }

                if (marker is 0x01 or >= 0xd0 and <= 0xd7)
                {
                    continue;
                }

                if (data.Length - position < 2)
                {
                    return false;
                }

                var length = (data[position] << 8) | data[position + 1];
                if (length < 2 || length > data.Length - position)
                {
                    return false;
                }

                if (marker == 0xe0 && length >= 16
                    && data.Slice(position + 2, 5).SequenceEqual("JFIF\0"u8))
                {
                    return true;
                }

                position += length;
            }
            return false;
        }

        internal static ChromaLocation MapChromaLocation(AVChromaLocation value) => value switch
        {
            AVChromaLocation.AVCHROMA_LOC_CENTER => ChromaLocation.Center,
            AVChromaLocation.AVCHROMA_LOC_LEFT => ChromaLocation.Left,
            AVChromaLocation.AVCHROMA_LOC_TOPLEFT => ChromaLocation.TopLeft,
            AVChromaLocation.AVCHROMA_LOC_TOP => ChromaLocation.Top,
            AVChromaLocation.AVCHROMA_LOC_BOTTOMLEFT => ChromaLocation.BottomLeft,
            AVChromaLocation.AVCHROMA_LOC_BOTTOM => ChromaLocation.Bottom,
            _ => ChromaLocation.Unknown,
        };

        internal static DecodedSourceColorEvidence CreateColorEvidence(FfmpegDecodeResources resources, AVFrame* frame)
        {
            var decoder = resources.Decoder;
            var container = resources.Stream->codecpar;
            var evidence = new DecodedSourceColorEvidence(
                CreateSignal(frame->color_primaries, frame->color_trc, frame->colorspace, frame->color_range),
                CreateSignal(decoder->color_primaries, decoder->color_trc, decoder->colorspace, decoder->color_range),
                container is null
                    ? DecodedColorSignal.Unknown
                    : CreateSignal(container->color_primaries, container->color_trc,
                        container->color_space, container->color_range),
                IsOpaque: IsOpaque(frame))
            {
                DeclaredMaxCllNits = ReadMaxCll(frame, container)
            };
            return ApplyLegacyYuvjRange((AVPixelFormat)frame->format, evidence);
        }

        // ネイティブのフレームやコーデックを借用している間に、付随データをコピーする。
        internal static double? ReadMaxCll(AVFrame* frame, AVCodecParameters* codec)
        {
            var frameData = frame is null ? null : ffmpeg.av_frame_get_side_data(frame, AVFrameSideDataType.AV_FRAME_DATA_CONTENT_LIGHT_LEVEL);
            if (frameData is not null && frameData->data is not null && frameData->size >= (ulong)sizeof(AVContentLightMetadata))
            {
                var value = ((AVContentLightMetadata*)frameData->data)->MaxCLL;
                if (value > 0)
                {
                    return value;
                }
            }
            var codecData = codec is null ? null : ffmpeg.av_packet_side_data_get(codec->coded_side_data, codec->nb_coded_side_data, AVPacketSideDataType.AV_PKT_DATA_CONTENT_LIGHT_LEVEL);
            if (codecData is not null && codecData->data is not null && codecData->size >= (ulong)sizeof(AVContentLightMetadata))
            {
                var value = ((AVContentLightMetadata*)codecData->data)->MaxCLL;
                if (value > 0)
                {
                    return value;
                }
            }
            return null;
        }

        internal static DecodedSourceColorEvidence ApplyLegacyYuvjRange(
            AVPixelFormat format, DecodedSourceColorEvidence evidence) =>
            format is AVPixelFormat.AV_PIX_FMT_YUVJ420P or AVPixelFormat.AV_PIX_FMT_YUVJ422P or AVPixelFormat.AV_PIX_FMT_YUVJ444P
            && evidence.Frame.Range == DecodedColorRange.Unknown
            && evidence.Codec.Range == DecodedColorRange.Unknown
            && evidence.Container.Range == DecodedColorRange.Unknown
                ? evidence with
                {
                    Frame = evidence.Frame with
                    {
                        Range = DecodedColorRange.Full
                    }
                }
                : evidence;

        internal static bool TryCreateTiming(AVStream* stream, AVFrame* source, out DecodedFrameTiming timing)
        {
            var timestamp = source->best_effort_timestamp != ffmpeg.AV_NOPTS_VALUE
                ? source->best_effort_timestamp : source->pts;
            return TryCreateTiming(timestamp, source->duration, StreamOrigin(stream), stream->time_base, out timing);
        }

        internal static bool TryCreateTiming(long timestamp, long duration, long origin,
            AVRational timeBase, out DecodedFrameTiming timing)
        {
            timing = default;
            if (timestamp == ffmpeg.AV_NOPTS_VALUE || duration <= 0 || timeBase.num <= 0 || timeBase.den <= 0)
            {
                return false;
            }

            var normalized = checked(timestamp - origin);
            if (normalized < 0)
            {
                return false;
            }

            timing = new DecodedFrameTiming(timestamp, ToTicks(normalized, timeBase), ToTicks(duration, timeBase));
            return timing.IsValid;
        }

        internal static bool TryCreateStreamDuration(AVStream* stream, out long durationTicks)
        {
            var start = stream->start_time == ffmpeg.AV_NOPTS_VALUE ? 0 : stream->start_time;
            return TryCreateVisibleDuration(start, stream->duration, stream->time_base, out durationTicks);
        }

        internal static bool TryCreateFormatDuration(AVFormatContext* format, out long durationTicks)
        {
            durationTicks = 0;
            if (format is null || format->duration == ffmpeg.AV_NOPTS_VALUE || format->duration <= 0)
            {
                return false;
            }

            durationTicks = checked((long)Math.Round(
                format->duration * (double)TimeSpan.TicksPerSecond / ffmpeg.AV_TIME_BASE,
                MidpointRounding.AwayFromZero));
            return durationTicks > 0;
        }

        internal static bool TryCreateVisibleDuration(long start, long duration, AVRational timeBase,
            out long durationTicks)
        {
            durationTicks = 0;
            if (duration == ffmpeg.AV_NOPTS_VALUE || duration <= 0 || timeBase.num <= 0 || timeBase.den <= 0)
            {
                return false;
            }

            var origin = Math.Max(start, 0);
            var visibleDuration = checked(start + duration - origin);
            if (visibleDuration <= 0)
            {
                return false;
            }

            durationTicks = ToTicks(visibleDuration, timeBase);
            return durationTicks > 0;
        }

        internal static long StreamOrigin(AVStream* stream) =>
            stream->start_time == ffmpeg.AV_NOPTS_VALUE ? 0 : Math.Max(stream->start_time, 0);

        internal static long ToTicks(long value, AVRational timeBase) => checked((long)Math.Round(
            value * (double)timeBase.num / timeBase.den * TimeSpan.TicksPerSecond,
            MidpointRounding.AwayFromZero));

        internal static bool IsOpaque(AVFrame* frame)
        {
            var format = (AVPixelFormat)frame->format;
            var hardwareFrame = format == AVPixelFormat.AV_PIX_FMT_D3D11;
            if (hardwareFrame || format == AVPixelFormat.AV_PIX_FMT_VULKAN)
            {
                var context = frame->hw_frames_ctx is null ? null : (AVHWFramesContext*)frame->hw_frames_ctx->data;
                if (context is null || context->format != format)
                {
                    return false;
                }

                format = context->sw_format;
            }

            // 画素を走査せず、アルファを持たないと確定した格納形式だけを不透明として扱う。
            return MapPixelFormat(format, hardwareFrame) is { } mapped
                && DecodedStorageIdentity.GetStraightAlphaBitDepth(mapped.Storage) == 0;
        }

        private static DecodedColorSignal CreateSignal(
            AVColorPrimaries primaries,
            AVColorTransferCharacteristic transfer,
            AVColorSpace matrix,
            AVColorRange range) =>
            new(Map(primaries), Map(transfer), Map(matrix), Map(range));

        internal static DecodedColorPrimaries Map(AVColorPrimaries value) =>
            value == AVColorPrimaries.AVCOL_PRI_BT709 ? DecodedColorPrimaries.Bt709
            : value == AVColorPrimaries.AVCOL_PRI_BT2020 ? DecodedColorPrimaries.Bt2020
            : value == AVColorPrimaries.AVCOL_PRI_SMPTE170M ? DecodedColorPrimaries.Smpte170M
            : value == AVColorPrimaries.AVCOL_PRI_BT470BG ? DecodedColorPrimaries.Bt470Bg
            : value == AVColorPrimaries.AVCOL_PRI_UNSPECIFIED ? DecodedColorPrimaries.Unknown
            : DecodedColorPrimaries.Unsupported;
        internal static DecodedColorTransfer Map(AVColorTransferCharacteristic value) =>
            value is AVColorTransferCharacteristic.AVCOL_TRC_BT709
                or AVColorTransferCharacteristic.AVCOL_TRC_BT2020_10 or AVColorTransferCharacteristic.AVCOL_TRC_BT2020_12
                ? DecodedColorTransfer.Bt709
            : value == AVColorTransferCharacteristic.AVCOL_TRC_IEC61966_2_1 ? DecodedColorTransfer.Srgb
            : value == AVColorTransferCharacteristic.AVCOL_TRC_SMPTE2084 ? DecodedColorTransfer.Pq
            : value == AVColorTransferCharacteristic.AVCOL_TRC_ARIB_STD_B67 ? DecodedColorTransfer.Hlg
            : value == AVColorTransferCharacteristic.AVCOL_TRC_SMPTE170M ? DecodedColorTransfer.Smpte170M
            : value == AVColorTransferCharacteristic.AVCOL_TRC_UNSPECIFIED ? DecodedColorTransfer.Unknown
            : DecodedColorTransfer.Unsupported;
        internal static DecodedColorMatrix Map(AVColorSpace value) =>
            value == AVColorSpace.AVCOL_SPC_RGB ? DecodedColorMatrix.IdentityRgb
            : value == AVColorSpace.AVCOL_SPC_BT709 ? DecodedColorMatrix.Bt709Ncl
            : value == AVColorSpace.AVCOL_SPC_BT2020_NCL ? DecodedColorMatrix.Bt2020Ncl
            : value is AVColorSpace.AVCOL_SPC_SMPTE170M or AVColorSpace.AVCOL_SPC_BT470BG
                ? DecodedColorMatrix.Bt601
            : value == AVColorSpace.AVCOL_SPC_UNSPECIFIED ? DecodedColorMatrix.Unknown
            : DecodedColorMatrix.Unsupported;
        private static DecodedColorRange Map(AVColorRange value) =>
            value == AVColorRange.AVCOL_RANGE_MPEG ? DecodedColorRange.Limited
            : value == AVColorRange.AVCOL_RANGE_JPEG ? DecodedColorRange.Full
            : value == AVColorRange.AVCOL_RANGE_UNSPECIFIED ? DecodedColorRange.Unknown
            : DecodedColorRange.Unsupported;
    }
}
