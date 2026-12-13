using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Contracts;
// 候補動画の採用可否を確認し、入力セッションを生成する。
using Vortice.Direct2D1;
using YukkuriMovieMaker.Commons;
using System.IO;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.FileSource;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Planning;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;

using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Session;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Diagnostics;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Routing;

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

        internal static Action? BeforeSourceWrapperCreationForTests;
        internal static Action? BeforeFileOpenForTests;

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
            var eligibilityFailure = GetEligibilityFailure(devices, filePath);
            if (eligibilityFailure.Stage != FfmpegVideoInputCreationStage.None)
            {
                failure = eligibilityFailure;
                ReportActivation("rejected", filePath, failure);
                return null;
            }

            using var ownership = new CreationOwnership(creation);
            var memoryHost = creation.ResourceMemory;
            try
            {
                BeforeFileOpenForTests?.Invoke();
                var displayAdapter = GetDisplayAdapter(devices.DeviceContext);
                var candidate = FfmpegOpenCandidate.TryOpen(
                    filePath, runtimeRoot, out var openFailure, out var openFailureDetail,
                    cancellationToken: creation.CancellationToken, trackLateCleanup: creation.TrackCleanup,
                    memoryHost: memoryHost, displayAdapter: displayAdapter);
                if (candidate is null)
                {
                    failure = new(FfmpegVideoInputCreationStage.CandidateOpen,
                        OpenFailure: openFailure,
                        Detail: openFailureDetail);
                    ReportActivation("rejected", filePath, failure);
                    ThrowTerminalOpenFailure(openFailure, creation.CancellationToken);
                    return null;
                }
                ownership.OwnCandidate(candidate);

                var observed = FfmpegCandidateObserver.TryObserve(
                    candidate, out var observation, out var observationFailure, creation.CancellationToken);
                candidate.ThrowMemoryFailure();
                if ((candidate.IsHardwareConfigured || candidate.IsVulkanProResConfigured)
                    && (!observed || observation is null
                        || (candidate.IsHardwareConfigured && !candidate.HasObservedHardwareFrame)
                        || (!observation.ColorEvidence.IsOpaque
                            && DecodedStorageIdentity.GetStraightAlphaBitDepth(observation.Storage.Storage) == 0)
                        || SourceRgbReconstructionPlanner.ValidateStorage(observation.Storage)
                            != CanonicalPlanFailure.None))
                {
                    var software = FfmpegOpenCandidate.TryOpen(
                        filePath, runtimeRoot, out openFailure, out openFailureDetail,
                        cancellationToken: creation.CancellationToken, trackLateCleanup: creation.TrackCleanup, forceSoftware: true, memoryHost: memoryHost);
                    if (software is null)
                    {
                        failure = new(FfmpegVideoInputCreationStage.CandidateOpen,
                            OpenFailure: openFailure, Detail: openFailureDetail);
                        ReportActivation("rejected", filePath, failure);
                        ThrowTerminalOpenFailure(openFailure, creation.CancellationToken);
                        return null;
                    }
                    ownership.OwnCandidate(software);
                    candidate = software;
                    observed = FfmpegCandidateObserver.TryObserve(
                        candidate, out observation, out observationFailure, creation.CancellationToken);
                }
                if (!observed || observation is null)
                {
                    failure = new(FfmpegVideoInputCreationStage.SourceObservation,
                        ObservationFailure: observationFailure);
                    ReportActivation("rejected", filePath, failure);
                    return null;
                }

                var storageFailure = SourceRgbReconstructionPlanner.ValidateStorage(observation.Storage);
                if (storageFailure != CanonicalPlanFailure.None)
                {
                    failure = new(FfmpegVideoInputCreationStage.CanonicalPlanning, PlanFailure: storageFailure);
                    ReportActivation("rejected", filePath, failure);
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
                        ReportActivation("rejected", filePath, failure);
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
                        creation);
                    ownership.OwnInputSession(source);
                    creation.TrackCleanup(source.Completion);
                }
                catch (InputMemoryLimitException error)
                {
                    failure = new(FfmpegVideoInputCreationStage.ResourceLimit, OpenFailure: FfmpegOpenFailure.ResourceLimit, Detail: error.Message);
                    ReportActivation("rejected", filePath, failure);
                    throw;
                }
                catch (Exception exception)
                {
                    failure = new(FfmpegVideoInputCreationStage.SourceCreation,
                        Detail: FormatExceptionDetail(exception));
                    ReportActivation("rejected", filePath, failure);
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
                ReportActivation("accepted", filePath, failure, decodeBackend);
                return ownership.TakeCompletedSource();
            }
            catch (InputMemoryLimitException error)
            {
                failure = new(FfmpegVideoInputCreationStage.ResourceLimit, OpenFailure: FfmpegOpenFailure.ResourceLimit, Detail: error.Message);
                ReportActivation("rejected", filePath, failure);
                throw;
            }
            catch (Exception exception)
            {
                failure = new(FfmpegVideoInputCreationStage.UnexpectedFailure,
                    Detail: FormatExceptionDetail(exception));
                ReportActivation("rejected", filePath, failure);
                throw;
            }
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
            FfmpegVideoInputCreationFailure failure, string? decodeBackend = null)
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
                    decodeBackend,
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

            internal void OwnCandidate(FfmpegOpenCandidate value)
            {
                var old = candidate;
                candidate = value;
                try
                {
                    old?.Dispose();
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
