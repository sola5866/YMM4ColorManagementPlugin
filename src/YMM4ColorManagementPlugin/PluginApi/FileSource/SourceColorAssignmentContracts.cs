using YMM4ColorManagementPlugin.PluginApi.Frames;
using System.Security.Cryptography;
using System.Text;

namespace YMM4ColorManagementPlugin.PluginApi.FileSource
{
    internal enum InputColorAssignmentMode
    {
        Auto = 0,
        Override = 1,
    }

    /// <summary>保存する素材色の割り当てを検証します。自動モードでは色の四軸をすべて Unknown にします。</summary>
    internal static class InputColorAssignmentContract
    {
        public const int SchemaVersion = 2;

        public static bool IsValid(
            InputColorAssignmentMode mode,
            ColorPrimaries primaries,
            ColorTransfer transfer,
            ColorMatrix matrix,
            ColorRange range,
            long generation) =>
            mode is InputColorAssignmentMode.Auto or InputColorAssignmentMode.Override
            && generation > 0
            && primaries is ColorPrimaries.Unknown or ColorPrimaries.Bt709 or ColorPrimaries.Bt2020
                or ColorPrimaries.Smpte170M or ColorPrimaries.Bt470Bg
            && transfer is ColorTransfer.Unknown
                or ColorTransfer.Linear
                or ColorTransfer.Srgb
                or ColorTransfer.Bt709
                or ColorTransfer.Bt1886
                or ColorTransfer.Pq
                or ColorTransfer.Hlg
                or ColorTransfer.Smpte170M
            && matrix is ColorMatrix.Unknown
                or ColorMatrix.IdentityRgb
                or ColorMatrix.Bt709Ncl
                or ColorMatrix.Bt2020Ncl
                or ColorMatrix.Bt2020Cl
                or ColorMatrix.Bt601
            && range is ColorRange.Unknown or ColorRange.Full or ColorRange.Limited
            && (mode != InputColorAssignmentMode.Auto
                || primaries == ColorPrimaries.Unknown
                    && transfer == ColorTransfer.Unknown
                    && matrix == ColorMatrix.Unknown
                    && range == ColorRange.Unknown)
            && (mode != InputColorAssignmentMode.Override
                || primaries != ColorPrimaries.Unknown
                    || transfer != ColorTransfer.Unknown
                    || matrix != ColorMatrix.Unknown
                    || range != ColorRange.Unknown);

        public static string ComputeResolutionFingerprint(
            InputColorAssignmentMode mode,
            ColorPrimaries primaries,
            ColorTransfer transfer,
            ColorMatrix matrix,
            ColorRange range,
            long generation)
        {
            if (!IsValid(mode, primaries, transfer, matrix, range, generation))
            {
                throw new ArgumentException("The source color assignment is invalid.", nameof(mode));
            }

            var canonical = string.Join(
                "|",
                mode,
                generation,
                primaries,
                transfer,
                matrix,
                range,
                "embedded=true",
                "inference=true",
                "unresolved=context-unavailable");
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
        }
    }

    internal sealed class ItemSourceColorStatus
    {
        public required VideoInputSourceSignal DetectedSignal
        {
            get; init;
        }
        public VideoSourceColorInfo? EffectiveSemantics
        {
            get; init;
        }
        public required string Reason
        {
            get; init;
        }
        public DateTimeOffset UpdatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    }

    internal interface IItemSourceColorStatusHost
    {
        bool TryGetItemSourceColorStatus(HostObjectId item, out ItemSourceColorStatus? status);
    }

    internal enum ItemSourceColorRefreshState
    {
        None = 0,
        Pending = 1,
        Committed = 2,
        Failed = 3,
    }

    internal enum ItemSourceColorRefreshDisposition
    {
        Accepted = 0,
        ItemNotSupported = 1,
        AssignmentVersionUnsupported = 2,
        AssignmentGenerationConflict = 3,
        RefreshBoundaryUnavailable = 4,
        Failed = 5,
    }

    internal sealed class ItemSourceColorRefreshRequest
    {
        public required HostObjectId Item
        {
            get; init;
        }
        public required long ExpectedAssignmentGeneration
        {
            get; init;
        }
        public required string ExpectedAssignmentFingerprint
        {
            get; init;
        }
    }

    internal sealed class ItemSourceColorRefreshResult
    {
        public required ItemSourceColorRefreshDisposition Disposition
        {
            get; init;
        }
        public required ItemSourceColorRefreshState State
        {
            get; init;
        }
        public required long ExpectedAssignmentGeneration
        {
            get; init;
        }
        public required string ExpectedAssignmentFingerprint
        {
            get; init;
        }
        public string? CanonicalAssignmentFingerprint
        {
            get; init;
        }
        public required string Reason
        {
            get; init;
        }
        public DateTimeOffset UpdatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
        public bool IsAccepted => Disposition == ItemSourceColorRefreshDisposition.Accepted;
    }

    internal sealed class ItemSourceColorRefreshStatus
    {
        public required ItemSourceColorRefreshState State
        {
            get; init;
        }
        public required long ExpectedAssignmentGeneration
        {
            get; init;
        }
        public required string ExpectedAssignmentFingerprint
        {
            get; init;
        }
        public long? CommittedAssignmentGeneration
        {
            get; init;
        }
        public string? CommittedAssignmentFingerprint
        {
            get; init;
        }
        public required string Reason
        {
            get; init;
        }
        public DateTimeOffset UpdatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    }

    internal interface IItemSourceColorRefreshHost
    {
        ItemSourceColorRefreshResult RequestItemSourceColorRefresh(
            ItemSourceColorRefreshRequest request);
        bool TryGetItemSourceColorRefreshStatus(
            HostObjectId item,
            out ItemSourceColorRefreshStatus? status);
    }

}
