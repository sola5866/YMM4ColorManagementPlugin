// 動画入力経路と実行結果の受け渡し契約を定義する。
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Planning;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Contracts;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Routing
{
    internal enum VideoInputExecutionRouteKind
    {
        GpuCanonical = 2,
    }

    internal enum VideoInputExecutionContext
    {
        Preview = 0,
        Export,
        Unspecified,
    }

    internal enum VideoInputDecodeKind
    {
        Software = 1,
        Hardware,
    }

    internal enum VideoInputPublicationTransfer
    {
        SameDeviceTexture = 2,
        CrossDeviceCopy,
    }

    internal sealed record ResolvedInputExecutionRoute(
        VideoInputDecodeKind Decode,
        VideoInputExecutionRouteKind Canonicalization,
        VideoInputPublicationTransfer Publication,
        string ProviderId,
        SourceRgbReconstructionPlan Plan)
    {
        internal string RouteId => $"{Decode}/{Canonicalization}/{Publication}/{ProviderId}";
    }

    internal enum VideoInputExecutionStatus
    {
        Completed = 0,
        Unsupported,
        FailedBeforeSubmission,
        FailedAfterSubmission,
        SubmissionStateUnknown,
        Busy,
    }

    internal enum VideoInputRouteDecision
    {
        Completed = 0,
        AbortFrame,
    }

    internal sealed class VideoInputRouteCapability
    {
        private readonly Func<SourceRgbReconstructionPlan, bool> supports;

        internal VideoInputRouteCapability(
            VideoInputExecutionRouteKind kind,
            Func<SourceRgbReconstructionPlan, bool> supports)
        {
            Kind = kind;
            this.supports = supports ?? throw new ArgumentNullException(nameof(supports));
        }

        internal VideoInputExecutionRouteKind Kind
        {
            get;
        }

        internal bool Supports(SourceRgbReconstructionPlan plan) =>
            supports(plan ?? throw new ArgumentNullException(nameof(plan)));

    }

    internal sealed record VideoInputRouteSelection(
        VideoInputExecutionRouteKind Kind,
        CanonicalExecutionBackend Backend,
        string ProviderId,
        string Reason);

    internal sealed record VideoInputExecutionResult
    {
        internal VideoInputExecutionResult(
            VideoInputExecutionStatus status,
            VideoInputRouteDecision decision,
            SourceRgbPublicationCandidate? candidate,
            string reason,
            Exception? error = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(reason);
            if ((status == VideoInputExecutionStatus.Completed) != (candidate is not null))
            {
                throw new ArgumentException(
                    "A completed execution must carry exactly one publication candidate.", nameof(candidate));
            }

            if (!IsValidDecision(status, decision))
            {
                throw new ArgumentException(
                    $"Execution status {status} cannot request route decision {decision}.", nameof(decision));
            }

            Status = status;
            Decision = decision;
            Candidate = candidate;
            Reason = reason;
            Error = error;
        }

        internal VideoInputExecutionStatus Status
        {
            get;
        }
        internal VideoInputRouteDecision Decision
        {
            get;
        }
        internal SourceRgbPublicationCandidate? Candidate
        {
            get;
        }
        internal string Reason
        {
            get;
        }
        internal Exception? Error
        {
            get;
        }

        internal static VideoInputExecutionResult Completed(SourceRgbPublicationCandidate candidate) =>
            new(VideoInputExecutionStatus.Completed,
                VideoInputRouteDecision.Completed,
                candidate ?? throw new ArgumentNullException(nameof(candidate)), "completed");

        internal static VideoInputExecutionResult PublicationBusy(Exception error) =>
            new(VideoInputExecutionStatus.Busy, VideoInputRouteDecision.AbortFrame, null, "video-publication-surfaces-busy", error);

        private static bool IsValidDecision(VideoInputExecutionStatus status, VideoInputRouteDecision decision) =>
            (status, decision) is
                (VideoInputExecutionStatus.Completed, VideoInputRouteDecision.Completed)
                or (VideoInputExecutionStatus.Unsupported, VideoInputRouteDecision.AbortFrame)
                or (VideoInputExecutionStatus.FailedBeforeSubmission, VideoInputRouteDecision.AbortFrame)
                or (VideoInputExecutionStatus.FailedAfterSubmission, VideoInputRouteDecision.AbortFrame)
                or (VideoInputExecutionStatus.Busy, VideoInputRouteDecision.AbortFrame)
                or (VideoInputExecutionStatus.SubmissionStateUnknown, VideoInputRouteDecision.AbortFrame);
    }

    internal interface IVideoInputExecutionRoute : IDisposable
    {
        VideoInputRouteCapability Capability
        {
            get;
        }
        VideoInputRouteSelection Selection
        {
            get;
        }
        VideoInputExecutionResult Execute(
            DecodedFrame frame, SourceRgbReconstructionPlan plan,
            VideoInputExecutionContext context = VideoInputExecutionContext.Preview);
    }
}
