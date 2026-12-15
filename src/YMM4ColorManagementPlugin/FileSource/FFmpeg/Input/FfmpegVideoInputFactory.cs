using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Contracts;
// 候補動画の採用可否を確認し、入力セッションを生成する。
using Vortice.Direct2D1;
using YukkuriMovieMaker.Commons;
using System.IO;
using System.Diagnostics;
using FFmpeg.AutoGen;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.FileSource;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Planning;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;

using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Session;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Diagnostics;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Routing;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.D3D11;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Opening
{
    internal enum FfmpegVideoInputCreationStage
    {
        None = 0,
        SourceEligibility,
        CandidateOpen,
        SourceObservation,
        CanonicalPlanning,
        SourceCreation,
        UnexpectedFailure,
        ResourceLimit,
    }

    internal sealed record FfmpegVideoInputCreationFailure(
        FfmpegVideoInputCreationStage Stage,
        FfmpegOpenFailure OpenFailure = FfmpegOpenFailure.None,
        FfmpegObservationFailure ObservationFailure = FfmpegObservationFailure.None,
        CanonicalPlanFailure PlanFailure = CanonicalPlanFailure.None,
        string Detail = "")
    {
        internal static FfmpegVideoInputCreationFailure None { get; } = new(FfmpegVideoInputCreationStage.None);
    }

    internal static class FfmpegVideoInputFactory
    {
        internal static FfmpegVideoSource? OpenInput(IGraphicsDevicesAndContext devices, string path, CancellationToken cancellation,
            Action<Task> trackCleanup, bool standardOutput)
        {
            var creation = new InputCreationContext(new InputMemoryHost(), cancellation, trackCleanup);
            return TryCreate(devices, path, creation, standardOutput);
        }

        internal static IVideoFileSource? CreateStandard(IGraphicsDevicesAndContext devices, string path)
        {
            var cleanup = new List<Task>();
            var accepted = false;
            var creation = new InputCreationContext(new InputMemoryHost(), CancellationToken.None, task => { lock (cleanup) { if (!accepted) { cleanup.Add(task); } } });
            var source = TryCreate(devices, path, creation, standardOutput: true);
            lock (cleanup)
            {
                if (source is not null)
                {
                    accepted = true;
                    cleanup.Clear();
                    return source;
                }
                if (cleanup.Any(task => !task.IsCompletedSuccessfully))
                {
                    throw new InvalidOperationException("Standalone video rejection has unfinished or failed native cleanup.");
                }
            }
            return null;
        }

        private static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(10);

        private sealed class ActivationTrace
        {
            internal string? InitialBackend { get; set; }
            internal FfmpegObservationFailure? InitialObservationFailure { get; set; }
            internal bool SoftwareReopened { get; set; }
            internal List<ActivationAttempt> Attempts { get; } = [];
        }

        private sealed class ActivationAttempt(FfmpegOpenMode mode)
        {
            public string Mode { get; } = mode.ToString();
            public string? Backend { get; set; }
            public string? Tiling { get; set; }
            public string? NativeOperation { get; set; }
            public int? NativeResult { get; set; }
            public string? Sharing { get; set; }
            public long? SharedAdapterLuid { get; set; }
            public string? SharedHandleType { get; set; }
            public string Stage { get; set; } = "open";
            public string? Detail { get; set; }
        }

        internal static Action? BeforeSourceWrapperCreationForTests;
        internal static Action? BeforeFileOpenForTests;
        internal static Action? BeforeVulkanSharingForTests;

        internal const string ActivationDiagnosticsEnvironmentVariable =
            "YMM4_VIDEO_INPUT_ACTIVATION_DIAGNOSTICS";

        internal static FfmpegVideoSource? TryCreate(
            IGraphicsDevicesAndContext devices,
            string filePath,
            InputCreationContext creation,
            bool standardOutput = false,
            string? runtimeRoot = null) =>
            TryCreate(devices, filePath, creation, out _, standardOutput, runtimeRoot);

        internal static FfmpegVideoSource? TryCreate(
            IGraphicsDevicesAndContext devices,
            string filePath,
            InputCreationContext creation,
            out FfmpegVideoInputCreationFailure failure,
            bool standardOutput = false,
            string? runtimeRoot = null)
        {
            ArgumentNullException.ThrowIfNull(creation);
            creation.CancellationToken.ThrowIfCancellationRequested();
            failure = FfmpegVideoInputCreationFailure.None;
            var trace = new ActivationTrace();
            var eligibilityFailure = GetEligibilityFailure(devices, filePath);
            if (eligibilityFailure.Stage != FfmpegVideoInputCreationStage.None)
            {
                failure = eligibilityFailure;
                ReportActivation("rejected", filePath, failure, trace);
                return null;
            }

            using var ownership = new CreationOwnership(creation);
            var memoryHost = creation.ResourceMemory;
            try
            {
                BeforeFileOpenForTests?.Invoke();
                var started = Stopwatch.GetTimestamp();
                var displayAdapter = GetDisplayAdapter(devices.DeviceContext);
                FfmpegOpenCandidate? candidate;
                DecodedSourceObservation? observation;
                var mode = FfmpegOpenMode.Default;
                var limitVulkanRetries = false;
                while (true)
                {
                    var timeout = Remaining();
                    var attempt = new ActivationAttempt(mode);
                    trace.Attempts.Add(attempt);
                    candidate = FfmpegOpenCandidate.TryOpen(
                        filePath, runtimeRoot, out var openFailure, out var openDetail,
                        cancellationToken: creation.CancellationToken, timeout: timeout, trackLateCleanup: creation.TrackCleanup,
                        mode: mode, memoryHost: memoryHost, displayAdapter: displayAdapter);
                    if (candidate is null)
                    {
                        attempt.Detail = $"{openFailure}:{openDetail}";
                        ThrowTerminalOpenFailure(openFailure, creation.CancellationToken);
                        if (mode == FfmpegOpenMode.VulkanLinear)
                        {
                            mode = FfmpegOpenMode.Software;
                            continue;
                        }
                        failure = new(FfmpegVideoInputCreationStage.CandidateOpen, OpenFailure: openFailure, Detail: openDetail);
                        ReportActivation("rejected", filePath, failure, trace);
                        return null;
                    }

                    ownership.OwnCandidate(candidate);
                    trace.SoftwareReopened = mode == FfmpegOpenMode.Software;
                    var vulkan = candidate.IsVulkanProResConfigured;
                    limitVulkanRetries |= vulkan;
                    attempt.Backend = vulkan ? "Vulkan" : candidate.IsHardwareConfigured ? "D3D11VA" : "Cpu";
                    attempt.Stage = "observation";
                    Exception? sharingError = null;
                    var observed = FfmpegCandidateObserver.TryObserve(candidate, out observation, out var observationFailure,
                        out var nativeError, creation.CancellationToken, Remaining(),
                        prepareVulkan: (frame, source) =>
                        {
                            attempt.Tiling = frame.IsLinear ? "Linear" : "Optimal";
                            if (IsUnsupportedHardwareObservation(source))
                            {
                                return;
                            }
                            try
                            {
                                if (mode == FfmpegOpenMode.VulkanLinear && !frame.IsLinear)
                                {
                                    throw new NotSupportedException("FFmpeg did not allocate linear Vulkan frames.");
                                }
                                BeforeVulkanSharingForTests?.Invoke();
                                ownership.GetOrCreateRoutes(devices.DeviceContext).Route.PrepareVulkanSharing(frame);
                                attempt.Sharing = "prepared";
                                // PrepareVulkanSharing は両 API の LUID と3面の取込を検査済み。
                                attempt.SharedAdapterLuid = displayAdapter.Luid;
                                attempt.SharedHandleType = "D3D11_TEXTURE_NT";
                            }
                            catch (Exception error)
                            {
                                sharingError = error;
                                attempt.Stage = "sharing";
                                attempt.Sharing = "failed";
                                attempt.Detail = FormatExceptionDetail(error);
                            }
                        });
                    candidate.ThrowMemoryFailure();
                    _ = Remaining();
                    attempt.NativeOperation = nativeError?.Operation.ToString();
                    attempt.NativeResult = nativeError?.NativeResult;
                    attempt.Detail ??= observationFailure.ToString();
                    if (sharingError is not null && IsTerminalSharingFailure(sharingError))
                    {
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(sharingError);
                    }

                    if ((vulkan || candidate.IsHardwareConfigured)
                        && (!observed || observation is null || sharingError is not null
                            || (candidate.IsHardwareConfigured && !candidate.HasObservedHardwareFrame)
                            || IsUnsupportedHardwareObservation(observation)))
                    {
                        if (vulkan)
                        {
                            ThrowIfDisplayDeviceLost(devices.DeviceContext);
                        }
                        trace.InitialBackend ??= attempt.Backend;
                        trace.InitialObservationFailure ??= observationFailure;
                        // 前の候補と共有準備を回収してから、同じ期限・台帳を使って開き直す。
                        ownership.ReleaseCandidate();
                        mode = vulkan && ShouldRetryLinear(mode, nativeError)
                            ? FfmpegOpenMode.VulkanLinear
                            : FfmpegOpenMode.Software;
                        continue;
                    }

                    if (!observed || observation is null)
                    {
                        failure = new(FfmpegVideoInputCreationStage.SourceObservation,
                            ObservationFailure: observationFailure, Detail: attempt.Detail);
                        ReportActivation("rejected", filePath, failure, trace);
                        return null;
                    }
                    attempt.Stage = "accepted";
                    break;
                }

                var storageFailure = SourceRgbReconstructionPlanner.ValidateStorage(observation.Storage);
                if (storageFailure != CanonicalPlanFailure.None)
                {
                    failure = new(FfmpegVideoInputCreationStage.CanonicalPlanning, PlanFailure: storageFailure);
                    ReportActivation("rejected", filePath, failure, trace);
                    return null;
                }
                if (standardOutput)
                {
                    var automatic = new SourceColorAssignmentRequest(SourceColorAssignmentMode.Auto, 1,
                        DecodedColorPrimaries.Unknown, DecodedColorTransfer.Unknown, DecodedColorMatrix.Unknown, DecodedColorRange.Unknown, true, true);
                    var preparation = new CanonicalPlanPreparationRequest(null, automatic);
                    if (!preparation.TryPrepare(observation.Storage, observation.ColorEvidence, out _, out var colorFailure))
                    {
                        failure = new(FfmpegVideoInputCreationStage.CanonicalPlanning, PlanFailure: colorFailure, Detail: "standalone-source-color-unresolved");
                        ReportActivation("rejected", filePath, failure, trace);
                        return null;
                    }
                }
                var sourceSignal = new RawVideoFacts(
                    observation.Storage, observation.ColorEvidence);
                var decodeBackend = candidate.IsVulkanProResConfigured ? "Vulkan"
                    : candidate.HasObservedHardwareFrame ? "D3D11VA" : "Cpu";
                var decodeSession = FfmpegDecodeSession.CreateTakingCandidate(
                    ownership.TakeCandidate(), observation, filePath, runtimeRoot, creation.CancellationToken, creation.TrackCleanup);
                ownership.OwnDecodeSession(decodeSession);

                FfmpegVideoInputSession source;
                try
                {
                    source = FfmpegVideoInputSession.CreateTakingDecodeSession(
                        devices.DeviceContext,
                        ownership.TakeDecodeSession(),
                        filePath,
                        creation,
                        ownership.TakePreparedRoutes());
                    ownership.OwnInputSession(source);
                    creation.TrackCleanup(source.Completion);
                }
                catch (Exception exception) when (exception is not (InputMemoryLimitException or OperationCanceledException))
                {
                    failure = new(FfmpegVideoInputCreationStage.SourceCreation,
                        Detail: FormatExceptionDetail(exception));
                    throw;
                }
                creation.CancellationToken.ThrowIfCancellationRequested();
                BeforeSourceWrapperCreationForTests?.Invoke();
                var videoSource = new FfmpegVideoSource(source, sourceSignal);
                ownership.OwnSource(videoSource);

                VideoInputRuntimeDiagnostics.RuntimeAttestation(
                    typeof(FfmpegVideoSource).FullName
                        ?? "YMM4ColorManagementPlugin.FileSource.FFmpeg.FfmpegVideoSource",
                    VideoInputResourceInventory.CaptureCurrent().LiveSources);
                ReportActivation("accepted", filePath, failure, trace, decodeBackend);
                return ownership.TakeCompletedSource();

                TimeSpan Remaining()
                {
                    creation.CancellationToken.ThrowIfCancellationRequested();
                    if (!limitVulkanRetries)
                    {
                        return OpenTimeout;
                    }
                    // 既存の開く時間・観測時間を上限とし、その枠内で ProRes の候補を開き直す。
                    var remaining = OpenTimeout + OpenTimeout - Stopwatch.GetElapsedTime(started);
                    if (remaining <= TimeSpan.Zero)
                    {
                        throw new TimeoutException("FFmpeg ProRes activation exceeded its deadline.");
                    }
                    return remaining < OpenTimeout ? remaining : OpenTimeout;
                }
            }
            catch (OperationCanceledException) when (creation.CancellationToken.IsCancellationRequested)
            {
                failure = new(FfmpegVideoInputCreationStage.CandidateOpen, OpenFailure: FfmpegOpenFailure.Cancelled);
                ReportActivation("rejected", filePath, failure, trace);
                throw;
            }
            catch (InputMemoryLimitException error)
            {
                failure = new(FfmpegVideoInputCreationStage.ResourceLimit, OpenFailure: FfmpegOpenFailure.ResourceLimit, Detail: error.Message);
                ReportActivation("rejected", filePath, failure, trace);
                throw;
            }
            catch (TimeoutException error)
            {
                failure = new(FfmpegVideoInputCreationStage.CandidateOpen, OpenFailure: FfmpegOpenFailure.TimedOut, Detail: FormatExceptionDetail(error));
                ReportActivation("rejected", filePath, failure, trace);
                throw;
            }
            catch (Exception exception)
            {
                if (failure.Stage == FfmpegVideoInputCreationStage.None)
                {
                    failure = new(FfmpegVideoInputCreationStage.UnexpectedFailure,
                        Detail: FormatExceptionDetail(exception));
                }
                ReportActivation("rejected", filePath, failure, trace);
                throw;
            }
        }

        internal static bool ShouldRetryLinear(FfmpegOpenMode mode, FfmpegObservationError? error) =>
            mode == FfmpegOpenMode.Default && error is
            {
                Operation: FfmpegObservationOperation.SendPacket or FfmpegObservationOperation.ReceiveFrame,
                CorruptPacket: false,
            } native && native.NativeResult == ffmpeg.AVERROR(ffmpeg.ENOMEM);

        private static bool IsUnsupportedHardwareObservation(DecodedSourceObservation source) =>
            !source.ColorEvidence.IsOpaque && DecodedStorageIdentity.GetStraightAlphaBitDepth(source.Storage.Storage) == 0
            || SourceRgbReconstructionPlanner.ValidateStorage(source.Storage) != CanonicalPlanFailure.None;

        private static bool IsTerminalSharingFailure(Exception error) =>
            error is OperationCanceledException or TimeoutException
            || FfmpegVideoInputSession.IsMemoryCapacityFailure(error)
            || D3D11SourceRgbVideoInputRoute.IsVulkanSharingDeviceLoss(error)
            || error.InnerException is { } inner && IsTerminalSharingFailure(inner);

        private static void ThrowIfDisplayDeviceLost(ID2D1DeviceContext context)
        {
            using var d2d = context.Device;
            using var d2d2 = d2d.QueryInterface<ID2D1Device2>();
            using var dxgi = d2d2.DxgiDevice;
            using var device = dxgi.QueryInterface<Vortice.Direct3D11.ID3D11Device>();
            device.DeviceRemovedReason.CheckError();
        }

        private static void ThrowTerminalOpenFailure(FfmpegOpenFailure failure, CancellationToken cancellation)
        {
            if (failure == FfmpegOpenFailure.Cancelled)
            {
                throw new OperationCanceledException(cancellation);
            }

            if (failure == FfmpegOpenFailure.TimedOut)
            {
                throw new TimeoutException("FFmpeg open cleanup remains owned by its creation scope.");
            }

            if (failure == FfmpegOpenFailure.ResourceLimit)
            {
                throw new InputMemoryLimitException("ffmpeg-open-resource-limit");
            }
        }
        private static FfmpegVideoInputCreationFailure GetEligibilityFailure(
            IGraphicsDevicesAndContext devices,
            string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return new(FfmpegVideoInputCreationStage.SourceEligibility, Detail: "file-path-empty");
            }

            if (!File.Exists(filePath))
            {
                return new(FfmpegVideoInputCreationStage.SourceEligibility, Detail: "file-unavailable");
            }

            ArgumentNullException.ThrowIfNull(devices);
            // 設定された入力ソースの優先順に従い、YMM4 は既にこのプラグインを選択している。
            return FfmpegVideoInputCreationFailure.None;
        }

        private static (string Name, long Luid, uint VendorId, uint DeviceId) GetDisplayAdapter(ID2D1DeviceContext context)
        {
            using var d2d = context.Device;
            using var d2d2 = d2d.QueryInterface<ID2D1Device2>();
            using var dxgi = d2d2.DxgiDevice;
            dxgi.GetAdapter(out var adapter).CheckError();
            using (adapter)
            {
                var description = adapter.Description;
                return (description.Description, description.Luid, (uint)description.VendorId, (uint)description.DeviceId);
            }
        }

        private static void ReportActivation(
            string result,
            string filePath,
            FfmpegVideoInputCreationFailure failure, ActivationTrace trace, string? decodeBackend = null)
        {
            if (VideoInputRuntimeDiagnostics.IsEnabled)
            {
                VideoInputRuntimeDiagnostics.Write(new
                {
                    timestamp = DateTimeOffset.Now,
                    plugin = "YMM4ColorManagementPlugin.FileSource.FFmpeg",
                    kind = "video-input-source-activation",
                    processId = Environment.ProcessId,
                    sourceIdentity = VideoInputRuntimeDiagnostics.NormalizeSourcePath(filePath),
                    result,
                    initialBackend = trace.InitialBackend,
                    initialObservationFailure = trace.InitialObservationFailure?.ToString(),
                    softwareReopened = trace.SoftwareReopened,
                    decodeBackend,
                    attempts = trace.Attempts,
                    stage = failure.Stage.ToString(),
                    openFailure = failure.OpenFailure.ToString(),
                    observationFailure = failure.ObservationFailure.ToString(),
                    planFailure = failure.PlanFailure.ToString(),
                    detail = failure.Detail,
                });
            }

            if (!string.Equals(Environment.GetEnvironmentVariable(ActivationDiagnosticsEnvironmentVariable),
                    "1", StringComparison.Ordinal))
            {
                return;
            }

            try
            {
                Console.WriteLine(
                    "YMM4 Video Input activation: "
                    + $"result={result};stage={failure.Stage};open={failure.OpenFailure};"
                    + $"observation={failure.ObservationFailure};plan={failure.PlanFailure};"
                    + $"initial={trace.InitialBackend};initialObservation={trace.InitialObservationFailure};softwareReopened={trace.SoftwareReopened};"
                    + $"attempts={string.Join(',', trace.Attempts.Select(attempt => $"{attempt.Mode}/{attempt.Backend}/{attempt.Tiling}/{attempt.Stage}/{attempt.NativeOperation}/{attempt.NativeResult}/{attempt.Sharing}"))};"
                    + $"detail={failure.Detail};decoder={decodeBackend};file={Path.GetFileName(filePath)}");
            }
            catch
            {
                // 診断の成否が入力ソースの選択に影響しないようにする。
            }
        }

        internal static string FormatExceptionDetail(Exception exception)
        {
            ArgumentNullException.ThrowIfNull(exception);
            var typeName = exception.GetType().FullName ?? exception.GetType().Name;
            var message = exception.Message
                .Replace(';', ',')
                .Replace('\r', ' ')
                .Replace('\n', ' ');
            return $"{typeName}:{message}";
        }

        private sealed class CreationOwnership(InputCreationContext creation) : IDisposable
        {
            private FfmpegOpenCandidate? candidate;
            private FfmpegDecodeSession? decodeSession;
            private FfmpegVideoInputSession? inputSession;
            private FfmpegVideoSource? source;
            private VideoInputRouteResolver? routes;

            internal void OwnCandidate(FfmpegOpenCandidate value) => candidate = value;

            internal VideoInputRouteResolver GetOrCreateRoutes(ID2D1DeviceContext context) =>
                routes ??= VideoInputRouteResolver.ResolveCurrent(context, memoryHost: creation.ResourceMemory);

            internal VideoInputRouteResolver? TakePreparedRoutes()
            {
                var prepared = routes;
                routes = null;
                return prepared;
            }

            internal void ReleaseCandidate()
            {
                var old = TakeCandidate();
                try
                {
                    try { TakePreparedRoutes()?.Dispose(); }
                    finally { old.Dispose(); }
                }
                catch (Exception error) { creation.TrackCleanup(Task.FromException(error)); throw; }
            }

            internal FfmpegOpenCandidate TakeCandidate()
            {
                var value = candidate ?? throw new InvalidOperationException("No FFmpeg candidate is owned.");
                candidate = null;
                return value;
            }

            internal void OwnDecodeSession(FfmpegDecodeSession value) => decodeSession = value;

            internal FfmpegDecodeSession TakeDecodeSession()
            {
                var value = decodeSession ?? throw new InvalidOperationException("No decode session is owned.");
                decodeSession = null;
                return value;
            }

            internal void OwnInputSession(FfmpegVideoInputSession value) => inputSession = value;

            internal void OwnSource(FfmpegVideoSource value)
            {
                source = value;
                inputSession = null;
            }

            internal FfmpegVideoSource TakeCompletedSource()
            {
                var value = source ?? throw new InvalidOperationException("No completed video source is owned.");
                source = null;
                return value;
            }

            public void Dispose()
            {
                List<Exception> errors = [];
                void Free(Action action)
                {
                    try
                    {
                        action();
                    }
                    catch (Exception error) { errors.Add(error); }
                }
                Free(() => source?.Dispose());
                Free(() => inputSession?.Dispose());
                Free(() => decodeSession?.Dispose());
                Free(() => routes?.Dispose());
                Free(() => candidate?.Dispose());
                if (decodeSession is not null)
                {
                    creation.TrackCleanup(decodeSession.CleanupCompletion);
                }

                if (errors.Count != 0)
                {
                    var failure = new AggregateException("FFmpeg creation cleanup failed.", errors);
                    creation.TrackCleanup(Task.FromException(failure));
                    throw failure;
                }
            }
        }
    }
}
