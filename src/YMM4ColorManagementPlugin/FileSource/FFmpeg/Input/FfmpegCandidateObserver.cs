using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;

// FFmpegの候補フレームを観測し、入力採用に必要な情報を集める。
using FFmpeg.AutoGen;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Gpu.Vulkan;
using System.IO;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Gpu.D3D11;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Runtime;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Mapping;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Opening
{
    internal enum FfmpegObservationFailure
    {
        None = 0,
        DecodeFailed,
        NoDecodedFrame,
        InvalidTiming,
    }

    internal static unsafe class FfmpegCandidateObserver
    {
        private static readonly TimeSpan NativeOperationTimeout = TimeSpan.FromSeconds(10);

        internal static bool TryObserve(
            FfmpegOpenCandidate candidate,
            out DecodedSourceObservation? observation,
            out FfmpegObservationFailure failure, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(candidate);
            cancellationToken.ThrowIfCancellationRequested();
            var resources = candidate.BorrowDecodeResourcesForObservation();
            observation = null;
            failure = FfmpegObservationFailure.None;
            try
            {
                resources.AllocateFrameWorkspace();
                resources.Interrupt.BeginRequest(cancellationToken, NativeOperationTimeout);
                if (!TryReceiveFirstFrame(resources))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    failure = FfmpegObservationFailure.NoDecodedFrame;
                    return false;
                }
                resources.SetObservedHardwareFrame(FfmpegD3D11VaDecoder.IsHardwareFrame(resources.Frame));
                if (resources.IsVulkanProResConfigured && !FfmpegVulkanFrame.Supports(resources.Frame))
                {
                    failure = FfmpegObservationFailure.DecodeFailed;
                    return false;
                }

                var storage = FfmpegFrameContractMapper.CreateStorage(resources.Frame, resources);
                var geometry = FfmpegGeometryMetadataReader.Read(resources, storage.Width, storage.Height);
                if (!FfmpegFrameContractMapper.TryCreateTiming(resources.Stream, resources.Frame, out var timing)
                    || (!FfmpegFrameContractMapper.TryCreateStreamDuration(resources.Stream, out var durationTicks)
                        && !FfmpegFrameContractMapper.TryCreateFormatDuration(resources.Format, out durationTicks)))
                {
                    failure = FfmpegObservationFailure.InvalidTiming;
                    return false;
                }
                var colorEvidence = FfmpegFrameContractMapper.CreateColorEvidence(resources, resources.Frame);
                var hardwareAdapterLuid = FfmpegD3D11VaDecoder.GetAdapterLuid(resources.Frame);
                resources.UnrefDecodedFrame();
                observation = new DecodedSourceObservation(
                    storage,
                    colorEvidence,
                    timing,
                    durationTicks,
                    geometry,
                    hardwareAdapterLuid);
                return true;
            }
            catch (InputMemoryLimitException) { throw; }
            catch (OutOfMemoryException) { throw; }
            catch (OperationCanceledException) { throw; }
            catch
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (failure == FfmpegObservationFailure.None)
                {
                    failure = FfmpegObservationFailure.DecodeFailed;
                }

                return false;
            }
            finally
            {
                resources.Interrupt.EndRequest();
            }
        }

        private static bool TryReceiveFirstFrame(FfmpegDecodeResources resources)
        {
            var packet = resources.Packet;
            while (true)
            {
                var read = ffmpeg.av_read_frame(resources.Format, packet);
                if (read < 0)
                {
                    if (read != ffmpeg.AVERROR_EOF)
                    {
                        throw new InvalidDataException("FFmpeg packet read failed.");
                    }

                    while (true)
                    {
                        var flush = ffmpeg.avcodec_send_packet(resources.Decoder, null);
                        resources.ThrowMemoryFailure();
                        if (flush >= 0 || flush == ffmpeg.AVERROR_EOF)
                        {
                            return ReceiveOne(resources);
                        }

                        if (flush != ffmpeg.AVERROR(ffmpeg.EAGAIN))
                        {
                            return false;
                        }

                        if (ReceiveOne(resources))
                        {
                            return true;
                        }
                    }
                }
                try
                {
                    if (packet->stream_index != resources.StreamIndex)
                    {
                        continue;
                    }

                    while (true)
                    {
                        var sent = ffmpeg.avcodec_send_packet(resources.Decoder, packet);
                        resources.ThrowMemoryFailure();
                        if (sent >= 0)
                        {
                            resources.TrackSubmittedPacket(packet);
                            break;
                        }
                        if (sent != ffmpeg.AVERROR(ffmpeg.EAGAIN))
                        {
                            throw new InvalidDataException("FFmpeg packet submission failed.");
                        }

                        if (ReceiveOne(resources))
                        {
                            return true;
                        }
                    }
                    if (ReceiveOne(resources))
                    {
                        return true;
                    }
                }
                finally
                {
                    ffmpeg.av_packet_unref(packet);
                }
            }
        }

        private static bool ReceiveOne(FfmpegDecodeResources resources)
        {
            var received = ffmpeg.avcodec_receive_frame(resources.Decoder, resources.Frame);
            resources.ThrowMemoryFailure();
            if (received >= 0)
            {
                resources.TrackDecodedFrame();
                return true;
            }
            if (received == ffmpeg.AVERROR(ffmpeg.EAGAIN) || received == ffmpeg.AVERROR_EOF)
            {
                return false;
            }

            throw new InvalidDataException("FFmpeg frame receive failed.");
        }
    }
}
