using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
// 動画をFFmpegで開く候補を作り、採用前の失敗を扱う。
using FFmpeg.AutoGen;
using System.IO;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Gpu.D3D11;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding
{
    internal enum FfmpegOpenFailure
    {
        None = 0,
        FileUnavailable,
        RuntimeUnavailable,
        NativeOpenFailed,
        NoVideoStream,
        UnsupportedCodec,
        Cancelled,
        TimedOut,
        ResourceLimit,
    }

    internal sealed unsafe class FfmpegOpenCandidate : IDisposable
    {
        private readonly object gate = new();
        private FfmpegDecodeResources? resources;
        private int disposed;
        private static Func<int>? decoderOpenOverrideForTests;

        private FfmpegOpenCandidate(FfmpegDecodeResources resources)
        {
            this.resources = resources;
            Interlocked.Increment(ref liveCandidates);
        }

        private static int liveCandidates;
        internal static int LiveCandidates => Volatile.Read(ref liveCandidates);
        private FfmpegDecodeResources Resources => resources ?? throw new ObjectDisposedException(nameof(FfmpegOpenCandidate));
        internal AVFormatContext* Format => Resources.Format;
        internal AVCodecContext* Decoder => Resources.Decoder;
        internal AVStream* Stream => Format->streams[StreamIndex];
        internal int StreamIndex => Resources.StreamIndex;
        internal int Width => Decoder->width;
        internal int Height => Decoder->height;
        internal AVCodecID CodecId => Decoder->codec_id;
        internal bool IsHardwareConfigured => Resources.IsHardwareDecoder;
        internal bool IsVulkanProResConfigured => Resources.IsVulkanProResConfigured;
        internal bool HasObservedHardwareFrame => Resources.HasObservedHardwareFrame;
        internal void ThrowMemoryFailure() => Resources.ThrowMemoryFailure();
        internal static void SetDecoderOpenOverrideForTests(Func<int>? value) =>
            Volatile.Write(ref decoderOpenOverrideForTests, value);

        internal static FfmpegOpenCandidate? TryOpen(
            string filePath,
            string? runtimeRoot,
            out FfmpegOpenFailure failure,
            CancellationToken cancellationToken = default,
            TimeSpan? timeout = null,
            Action<Task>? trackLateCleanup = null) =>
            TryOpen(filePath, runtimeRoot, out failure, out _, cancellationToken, timeout, trackLateCleanup);

        internal static FfmpegOpenCandidate? TryOpen(
            string filePath,
            string? runtimeRoot,
            out FfmpegOpenFailure failure,
            out string failureDetail,
            CancellationToken cancellationToken = default,
            TimeSpan? timeout = null,
            Action<Task>? trackLateCleanup = null,
            bool forceSoftware = false, InputMemoryHost? memoryHost = null,
            (string Name, long Luid, uint VendorId, uint DeviceId)? displayAdapter = null)
        {
            var deadline = timeout ?? TimeSpan.FromSeconds(10);
            if (cancellationToken.IsCancellationRequested)
            {
                failure = FfmpegOpenFailure.Cancelled;
                failureDetail = "request-cancelled-before-open";
                return null;
            }
            using var workerCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var workerToken = workerCancellation.Token;
            var attempt = Task.Factory.StartNew(
                () =>
                {
                    FfmpegNativeOwnership.WorkerStarted();
                    try
                    {
                        var candidate = TryOpenCore(filePath, runtimeRoot, out var innerFailure,
                            out var innerFailureDetail, workerToken, deadline, forceSoftware, memoryHost, displayAdapter);
                        return new OpenAttempt(candidate, innerFailure, innerFailureDetail);
                    }
                    finally
                    {
                        FfmpegNativeOwnership.WorkerStopped();
                    }
                },
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            try
            {
                var result = attempt.WaitAsync(deadline, cancellationToken).GetAwaiter().GetResult();
                failure = result.Failure;
                failureDetail = result.FailureDetail;
                return result.Candidate;
            }
            catch (OperationCanceledException)
            {
                workerCancellation.Cancel();
                var cleanup = ObserveLateOpen(attempt);
                trackLateCleanup?.Invoke(cleanup);
                failure = FfmpegOpenFailure.Cancelled;
                failureDetail = "request-cancelled-while-opening";
                return null;
            }
            catch (TimeoutException)
            {
                workerCancellation.Cancel();
                var cleanup = ObserveLateOpen(attempt);
                trackLateCleanup?.Invoke(cleanup);
                failure = FfmpegOpenFailure.TimedOut;
                failureDetail = "open-deadline-expired";
                return null;
            }
            catch
            {
                trackLateCleanup?.Invoke(attempt);
                throw;
            }
        }

        private static FfmpegOpenCandidate? TryOpenCore(
            string filePath,
            string? runtimeRoot,
            out FfmpegOpenFailure failure,
            out string failureDetail,
            CancellationToken cancellationToken,
            TimeSpan timeout,
            bool forceSoftware, InputMemoryHost? memoryHost, (string Name, long Luid, uint VendorId, uint DeviceId)? displayAdapter)
        {
            failure = FfmpegOpenFailure.None;
            failureDetail = "";
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                failure = FfmpegOpenFailure.FileUnavailable;
                return null;
            }
            try
            {
                FfmpegRuntime.EnsureLoaded(runtimeRoot);
            }
            catch (Exception exception)
            {
                failure = FfmpegOpenFailure.RuntimeUnavailable;
                failureDetail = $"{exception.GetType().FullName ?? exception.GetType().Name}:{exception.Message}";
                return null;
            }

            var shutdown = new CancellationTokenSource();
            FfmpegInterruptState interrupt;
            try
            {
                interrupt = new FfmpegInterruptState(shutdown.Token);
            }
            catch
            {
                shutdown.Dispose();
                throw;
            }
            var transferredInterruptOwnership = false;
            AVFormatContext* format = null;
            AVCodecContext* decoder = null;
            FfmpegD3D11VaDecoder.Configuration? configuration = null;
            var ownsFormatCount = false;
            var ownsDecoderCount = false;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                format = ffmpeg.avformat_alloc_context();
                if (format is null)
                {
                    throw new OutOfMemoryException();
                }

                FfmpegNativeOwnership.FormatAcquired();
                ownsFormatCount = true;
                format->interrupt_callback.callback = interrupt.Callback;
                format->interrupt_callback.opaque = interrupt.Opaque;
                interrupt.BeginRequest(cancellationToken, timeout);
                if (ffmpeg.avformat_open_input(&format, Path.GetFullPath(filePath), null, null) < 0
                    || format is null
                    || ffmpeg.avformat_find_stream_info(format, null) < 0)
                {
                    failure = cancellationToken.IsCancellationRequested
                        ? FfmpegOpenFailure.Cancelled
                        : interrupt.ShouldInterrupt()
                            ? FfmpegOpenFailure.TimedOut
                            : FfmpegOpenFailure.NativeOpenFailed;
                    return null;
                }
                ThrowIfOpenInterrupted(cancellationToken, interrupt);
                // 復号対象ストリームの適格性は FFmpeg の判定に従う。
                // ここで得られる既定デコーダーは、後段の GPU・CPU 経路の選択には使わない。
                AVCodec* availableDecoder = null;
                var streamIndex = ffmpeg.av_find_best_stream(format, AVMediaType.AVMEDIA_TYPE_VIDEO, -1, -1, &availableDecoder, 0);
                if (streamIndex < 0 || availableDecoder is null)
                {
                    failure = FfmpegOpenFailure.NoVideoStream;
                    return null;
                }
                var stream = format->streams[streamIndex];
                if (stream is null)
                {
                    failure = FfmpegOpenFailure.NoVideoStream;
                    return null;
                }
                // 登録済みデコーダーの機能から実行経路を選ぶ。
                // 同じコーデック ID に対する FFmpeg の既定デコーダーには依存しない。
                var softwareCodec = FindDecoder(stream->codecpar->codec_id, hardware: false);
                var codec = forceSoftware ? softwareCodec : FindDecoder(stream->codecpar->codec_id, hardware: true);
                if (codec is null)
                {
                    codec = softwareCodec;
                }

                if (codec is null)
                {
                    failure = FfmpegOpenFailure.UnsupportedCodec;
                    return null;
                }
                decoder = ffmpeg.avcodec_alloc_context3(codec);
                if (decoder is null)
                {
                    throw new OutOfMemoryException();
                }

                FfmpegNativeOwnership.DecoderAcquired();
                ownsDecoderCount = true;
                if (ffmpeg.avcodec_parameters_to_context(decoder, stream->codecpar) < 0)
                {
                    throw new InvalidDataException("FFmpeg codec parameters were rejected.");
                }

                ThrowIfOpenInterrupted(cancellationToken, interrupt);
                decoder->pkt_timebase = stream->time_base;
                decoder->thread_count = 1;
                var vulkanConfigured = !forceSoftware && FfmpegVulkanProResDecoder.TryConfigure(decoder, codec, displayAdapter);
                var hardwareConfigured = !forceSoftware && !vulkanConfigured
                    && FfmpegD3D11VaDecoder.TryConfigure(decoder, codec, out configuration, memoryHost);
                ThrowIfOpenInterrupted(cancellationToken, interrupt);
                var decoderOpenOverride = Volatile.Read(ref decoderOpenOverrideForTests);
                // CPU の代替候補としてハードウェア専用のデコーダーを開かない。
                var decoderOpenResult = !hardwareConfigured && codec != softwareCodec ? -1 : hardwareConfigured
                    && FfmpegD3D11VaDecoder.ConsumeForcedDecoderOpenFailureForTests()
                    ? -1
                    : decoderOpenOverride is null
                    ? ffmpeg.avcodec_open2(decoder, codec, null)
                    : decoderOpenOverride();
                configuration?.ThrowMemoryFailure();
                if (decoderOpenResult < 0 && (hardwareConfigured || vulkanConfigured || codec != softwareCodec))
                {
                    ffmpeg.avcodec_free_context(&decoder);
                    configuration?.Dispose();
                    configuration = null;
                    if (softwareCodec is null)
                    {
                        failure = FfmpegOpenFailure.UnsupportedCodec;
                        return null;
                    }
                    decoder = ffmpeg.avcodec_alloc_context3(softwareCodec);
                    if (decoder is null)
                    {
                        throw new OutOfMemoryException();
                    }

                    if (ffmpeg.avcodec_parameters_to_context(decoder, stream->codecpar) < 0)
                    {
                        throw new InvalidDataException("FFmpeg codec parameters were rejected during software fallback.");
                    }

                    decoder->pkt_timebase = stream->time_base;
                    decoder->thread_count = 1;
                    hardwareConfigured = false;
                    decoderOpenResult = decoderOpenOverride is null
                        ? ffmpeg.avcodec_open2(decoder, softwareCodec, null)
                        : decoderOpenOverride();
                }
                if (decoderOpenResult < 0)
                {
                    throw new InvalidDataException("FFmpeg hardware and software decoders could not be opened.");
                }

                ThrowIfOpenInterrupted(cancellationToken, interrupt);

                var owned = new FfmpegDecodeResources(
                    format, decoder, streamIndex, shutdown, interrupt, hardwareConfigured, configuration, memoryHost);
                configuration = null;
                ownsFormatCount = false;
                ownsDecoderCount = false;
                format = null;
                decoder = null;
                try
                {
                    var candidate = new FfmpegOpenCandidate(owned);
                    transferredInterruptOwnership = true;
                    return candidate;
                }
                catch
                {
                    transferredInterruptOwnership = true;
                    owned.Dispose();
                    throw;
                }
            }
            catch (OperationCanceledException)
            {
                failure = FfmpegOpenFailure.Cancelled;
                return null;
            }
            catch (TimeoutException)
            {
                failure = FfmpegOpenFailure.TimedOut;
                return null;
            }
            catch (InputMemoryLimitException error)
            {
                failure = FfmpegOpenFailure.ResourceLimit;
                failureDetail = error.Message;
                return null;
            }
            catch (OutOfMemoryException) { throw; }
            catch (ObjectDisposedException) { throw; }
            catch (Exception exception)
            {
                failure = FfmpegOpenFailure.NativeOpenFailed;
                failureDetail = exception.GetType().FullName ?? exception.GetType().Name;
                return null;
            }
            finally
            {
                interrupt.EndRequest();
                if (decoder is not null)
                {
                    ffmpeg.avcodec_free_context(&decoder);
                }

                configuration?.Dispose();
                if (ownsDecoderCount)
                {
                    FfmpegNativeOwnership.DecoderReleased();
                }

                if (format is not null)
                {
                    ffmpeg.avformat_close_input(&format);
                }

                if (ownsFormatCount)
                {
                    FfmpegNativeOwnership.FormatReleased();
                }

                if (!transferredInterruptOwnership)
                {
                    interrupt.Dispose();
                    shutdown.Dispose();
                }
            }
        }

        internal static AVCodec* FindDecoder(AVCodecID codecId, bool hardware)
        {
            void* cursor = null;
            AVCodec* candidate;
            while ((candidate = ffmpeg.av_codec_iterate(&cursor)) is not null)
            {
                if (candidate->id != codecId || candidate->type != AVMediaType.AVMEDIA_TYPE_VIDEO
                    || ffmpeg.av_codec_is_decoder(candidate) == 0
                    || (candidate->capabilities & ffmpeg.AV_CODEC_CAP_EXPERIMENTAL) != 0)
                {
                    continue;
                }

                if (hardware ? FfmpegD3D11VaDecoder.HasDeviceContextConfiguration(candidate)
                    : (candidate->capabilities & ffmpeg.AV_CODEC_CAP_HARDWARE) == 0)
                {
                    return candidate;
                }
            }
            return null;
        }

        private static Task ObserveLateOpen(Task<OpenAttempt> attempt)
        {
            return attempt.ContinueWith(
                completed =>
                {
                    completed.GetAwaiter().GetResult().Candidate?.Dispose();
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        private static void ThrowIfOpenInterrupted(CancellationToken token, FfmpegInterruptState interrupt)
        {
            token.ThrowIfCancellationRequested();
            if (interrupt.ShouldInterrupt())
            {
                throw new TimeoutException("FFmpeg open exceeded its deadline.");
            }
        }

        internal FfmpegDecodeResources TakeDecodeResources()
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
                var result = resources ?? throw new ObjectDisposedException(nameof(FfmpegOpenCandidate));
                resources = null;
                Volatile.Write(ref disposed, 1);
                Interlocked.Decrement(ref liveCandidates);
                return result;
            }
        }

        internal FfmpegDecodeResources BorrowDecodeResourcesForObservation()
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
                return resources ?? throw new ObjectDisposedException(nameof(FfmpegOpenCandidate));
            }
        }

        public void Dispose()
        {
            FfmpegDecodeResources? owned;
            lock (gate)
            {
                if (Interlocked.Exchange(ref disposed, 1) != 0)
                {
                    return;
                }

                owned = resources;
                resources = null;
                Interlocked.Decrement(ref liveCandidates);
            }
            owned?.Dispose();
        }

        private sealed record OpenAttempt(
            FfmpegOpenCandidate? Candidate,
            FfmpegOpenFailure Failure,
            string FailureDetail);
    }
}
