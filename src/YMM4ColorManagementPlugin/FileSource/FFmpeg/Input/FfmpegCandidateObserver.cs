using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;

// FFmpegの候補フレームを観測し、入力採用に必要な情報を集める。
using FFmpeg.AutoGen;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Gpu.Vulkan;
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

    internal enum FfmpegObservationOperation
    {
        ReadPacket,
        SendPacket,
        ReceiveFrame,
        FlushDecoder,
    }

    internal readonly record struct FfmpegObservationError(FfmpegObservationOperation Operation, int NativeResult, bool CorruptPacket);

    internal static unsafe class FfmpegCandidateObserver
    {
        private static readonly TimeSpan NativeOperationTimeout = TimeSpan.FromSeconds(10);

        internal static Action? BeforeObservationForTests;
        internal static Func<FfmpegOpenMode, FfmpegObservationError?>? VulkanErrorForTests;

        internal static bool TryObserve(
            FfmpegOpenCandidate candidate,
            out DecodedSourceObservation? observation,
            out FfmpegObservationFailure failure, CancellationToken cancellationToken = default) =>
            TryObserve(candidate, out observation, out failure, out _, cancellationToken);

        internal static bool TryObserve(
            FfmpegOpenCandidate candidate,
            out DecodedSourceObservation? observation,
            out FfmpegObservationFailure failure,
            out FfmpegObservationError? nativeError,
            CancellationToken cancellationToken = default,
            TimeSpan? timeout = null,
            Action<FfmpegVulkanFrame, DecodedSourceObservation>? prepareVulkan = null)
        {
            ArgumentNullException.ThrowIfNull(candidate);
            cancellationToken.ThrowIfCancellationRequested();
            var resources = candidate.BorrowDecodeResourcesForObservation();
            observation = null;
            failure = FfmpegObservationFailure.None;
            nativeError = null;
            try
            {
                BeforeObservationForTests?.Invoke();
                cancellationToken.ThrowIfCancellationRequested();
                resources.AllocateFrameWorkspace();
                resources.Interrupt.BeginRequest(cancellationToken, timeout ?? NativeOperationTimeout);
                if (resources.IsVulkanProResConfigured && VulkanErrorForTests?.Invoke(candidate.Mode) is { } injected)
                {
                    throw new NativeObservationException(injected);
                }
                var received = TryReceiveFirstFrame(resources, cancellationToken);
                ThrowIfInterrupted(resources, cancellationToken);
                if (!received)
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
                observation = new DecodedSourceObservation(
                    storage,
                    colorEvidence,
                    timing,
                    durationTicks,
                    geometry,
                    hardwareAdapterLuid);
                if (resources.IsVulkanProResConfigured && prepareVulkan is not null)
                {
                    using var frame = FfmpegVulkanFrame.Retain(resources.Frame);
                    prepareVulkan(frame, observation);
                }
                resources.UnrefDecodedFrame();
                return true;
            }
            catch (InputMemoryLimitException) { throw; }
            catch (OutOfMemoryException) { throw; }
            catch (OperationCanceledException) { throw; }
            catch (TimeoutException) { throw; }
            catch (NativeObservationException error)
            {
                ThrowIfInterrupted(resources, cancellationToken);
                failure = FfmpegObservationFailure.DecodeFailed;
                nativeError = error.Observation;
                return false;
            }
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

        private static bool TryReceiveFirstFrame(FfmpegDecodeResources resources, CancellationToken cancellationToken)
        {
            var packet = resources.Packet;
            var corrupt = false;
            while (true)
            {
                ThrowIfInterrupted(resources, cancellationToken);
                var read = ffmpeg.av_read_frame(resources.Format, packet);
                if (read < 0)
                {
                    if (read != ffmpeg.AVERROR_EOF)
                    {
                        throw new NativeObservationException(new(FfmpegObservationOperation.ReadPacket, read, corrupt));
                    }

                    while (true)
                    {
                        var flush = ffmpeg.avcodec_send_packet(resources.Decoder, null);
                        resources.ThrowMemoryFailure();
                        ThrowIfInterrupted(resources, cancellationToken);
                        if (flush >= 0 || flush == ffmpeg.AVERROR_EOF)
                        {
                            return ReceiveOne(resources, corrupt);
                        }

                        if (flush != ffmpeg.AVERROR(ffmpeg.EAGAIN))
                        {
                            throw new NativeObservationException(new(FfmpegObservationOperation.FlushDecoder, flush, corrupt));
                        }

                        if (ReceiveOne(resources, corrupt))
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

                    corrupt |= (packet->flags & ffmpeg.AV_PKT_FLAG_CORRUPT) != 0;
                    while (true)
                    {
                        var sent = ffmpeg.avcodec_send_packet(resources.Decoder, packet);
                        resources.ThrowMemoryFailure();
                        ThrowIfInterrupted(resources, cancellationToken);
                        if (sent >= 0)
                        {
                            resources.TrackSubmittedPacket(packet);
                            break;
                        }
                        if (sent != ffmpeg.AVERROR(ffmpeg.EAGAIN))
                        {
                            throw new NativeObservationException(new(FfmpegObservationOperation.SendPacket, sent, corrupt));
                        }

                        if (ReceiveOne(resources, corrupt))
                        {
                            return true;
                        }
                    }
                    if (ReceiveOne(resources, corrupt))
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

        private static bool ReceiveOne(FfmpegDecodeResources resources, bool corrupt)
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

            throw new NativeObservationException(new(FfmpegObservationOperation.ReceiveFrame, received, corrupt));
        }

        private static void ThrowIfInterrupted(FfmpegDecodeResources resources, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (resources.Interrupt.ShouldInterrupt())
            {
                throw new TimeoutException("FFmpeg first-frame observation exceeded its deadline.");
            }
        }

        private sealed class NativeObservationException(FfmpegObservationError observation) : Exception
        {
            internal FfmpegObservationError Observation { get; } = observation;
        }
    }
}
