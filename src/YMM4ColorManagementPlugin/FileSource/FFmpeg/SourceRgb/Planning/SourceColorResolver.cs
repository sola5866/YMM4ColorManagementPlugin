// 復号フレームの色メタデータから入力色の意味を解決する。
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Planning
{
    internal enum SourceColorAssignmentMode
    {
        Unsupported = -1,
        Auto = 0,
        Override = 1,
    }

    internal enum SourceColorProvenance
    {
        Unknown = 0,
        ReliableFrameMetadata = 1,
        CodecContainerInference = 2,
        UserOverride = 3,
        AssumedFallback = 4,
    }

    internal enum SourceColorResolutionStatus
    {
        Resolved = 0,
        ContextUnavailable,
        Conflict,
        InvalidAssignment,
    }

    internal sealed record SourceColorAssignmentRequest(
        SourceColorAssignmentMode Mode,
        long Generation,
        DecodedColorPrimaries OverridePrimaries,
        DecodedColorTransfer OverrideTransfer,
        DecodedColorMatrix OverrideMatrix,
        DecodedColorRange OverrideRange,
        bool AllowReliableFrameMetadata,
        bool AllowCodecContainerInference,
        bool AllowAssumedColorFallback = false);

    internal readonly record struct SourceColorAxisResolution<T>(
        T FrameValue,
        T CodecValue,
        T ContainerValue,
        T EffectiveValue,
        SourceColorProvenance Provenance,
        bool HasConflict,
        bool IsResolved) where T : struct, Enum;

    internal sealed record ResolvedSourceColor(
        DecodedColorPrimaries Primaries,
        DecodedColorTransfer Transfer,
        DecodedColorMatrix Matrix,
        DecodedColorRange Range,
        bool IsOpaque);

    internal sealed record SourceColorResolution(
        SourceColorAxisResolution<DecodedColorPrimaries> Primaries,
        SourceColorAxisResolution<DecodedColorTransfer> Transfer,
        SourceColorAxisResolution<DecodedColorMatrix> Matrix,
        SourceColorAxisResolution<DecodedColorRange> Range,
        ResolvedSourceColor? Effective,
        SourceColorResolutionStatus Status,
        string FailureReason)
    {
        internal bool IsResolved => Status == SourceColorResolutionStatus.Resolved && Effective is not null;
    }

    internal static class SourceColorResolver
    {
        internal static SourceColorResolution AssumeUnsupportedCombination(
            SourceColorResolution source, DecodedPixelStorage storage)
        {
            ArgumentNullException.ThrowIfNull(source);
            var rgbStorage = DecodedStorageIdentity.GetColorFamily(storage) == DecodedColorFamily.Rgb;
            var primaries = Assume(source.Primaries, DecodedColorPrimaries.Bt709);
            var transfer = Assume(source.Transfer, DecodedColorTransfer.Bt709);
            var matrix = Assume(source.Matrix,
                rgbStorage ? DecodedColorMatrix.IdentityRgb : DecodedColorMatrix.Bt709Ncl);
            var range = Assume(source.Range,
                rgbStorage ? DecodedColorRange.Full : DecodedColorRange.Limited);
            return new(primaries, transfer, matrix, range,
                new ResolvedSourceColor(primaries.EffectiveValue, transfer.EffectiveValue,
                    matrix.EffectiveValue, range.EffectiveValue, source.Effective!.IsOpaque),
                SourceColorResolutionStatus.Resolved, "unsupported-color-combination");
        }

        private static SourceColorAxisResolution<T> Assume<T>(
            SourceColorAxisResolution<T> source, T value) where T : struct, Enum =>
            source with
            {
                EffectiveValue = value,
                Provenance = SourceColorProvenance.AssumedFallback,
                IsResolved = true
            };

        internal static SourceColorResolution Resolve(
            DecodedSourceColorEvidence evidence,
            SourceColorAssignmentRequest request,
            DecodedPixelStorage storage = DecodedPixelStorage.Unknown)
        {
            ArgumentNullException.ThrowIfNull(evidence);
            ArgumentNullException.ThrowIfNull(request);
            if (!IsValid(request))
            {
                return Invalid(evidence, "assignment-contract-invalid");
            }

            var useOverride = request.Mode == SourceColorAssignmentMode.Override;
            var rgbStorage = DecodedStorageIdentity.GetColorFamily(storage) == DecodedColorFamily.Rgb;
            var primaries = ResolveAxis(evidence.Frame.Primaries, evidence.Codec.Primaries,
                evidence.Container.Primaries, request.OverridePrimaries, DecodedColorPrimaries.Unknown,
                useOverride, request.AllowReliableFrameMetadata, request.AllowCodecContainerInference,
                request.AllowAssumedColorFallback, DecodedColorPrimaries.Bt709);
            var transfer = ResolveAxis(evidence.Frame.Transfer, evidence.Codec.Transfer,
                evidence.Container.Transfer, request.OverrideTransfer, DecodedColorTransfer.Unknown,
                useOverride, request.AllowReliableFrameMetadata, request.AllowCodecContainerInference,
                request.AllowAssumedColorFallback, DecodedColorTransfer.Bt709);
            var matrix = ResolveAxis(evidence.Frame.Matrix, evidence.Codec.Matrix,
                evidence.Container.Matrix, request.OverrideMatrix, DecodedColorMatrix.Unknown,
                useOverride, request.AllowReliableFrameMetadata, request.AllowCodecContainerInference,
                request.AllowAssumedColorFallback,
                rgbStorage ? DecodedColorMatrix.IdentityRgb : DecodedColorMatrix.Bt709Ncl);
            var range = ResolveAxis(evidence.Frame.Range, evidence.Codec.Range,
                evidence.Container.Range, request.OverrideRange, DecodedColorRange.Unknown,
                useOverride, request.AllowReliableFrameMetadata, request.AllowCodecContainerInference,
                request.AllowAssumedColorFallback,
                rgbStorage ? DecodedColorRange.Full : DecodedColorRange.Limited);
            var resolved = primaries.IsResolved && transfer.IsResolved && matrix.IsResolved && range.IsResolved;
            var conflict = primaries.HasConflict || transfer.HasConflict || matrix.HasConflict || range.HasConflict;
            return new SourceColorResolution(
                primaries,
                transfer,
                matrix,
                range,
                resolved
                    ? new ResolvedSourceColor(primaries.EffectiveValue, transfer.EffectiveValue,
                        matrix.EffectiveValue, range.EffectiveValue, evidence.IsOpaque)
                    : null,
                resolved ? SourceColorResolutionStatus.Resolved
                    : conflict ? SourceColorResolutionStatus.Conflict
                    : SourceColorResolutionStatus.ContextUnavailable,
                resolved ? (primaries.Provenance == SourceColorProvenance.AssumedFallback
                    || transfer.Provenance == SourceColorProvenance.AssumedFallback
                    || matrix.Provenance == SourceColorProvenance.AssumedFallback
                    || range.Provenance == SourceColorProvenance.AssumedFallback
                        ? "source-color-assumed-fallback" : "") : conflict
                    ? "source-color-axis-conflict"
                    : "source-color-axis-unresolved");
        }

        private static bool IsValid(SourceColorAssignmentRequest request) =>
            request.Mode is SourceColorAssignmentMode.Auto or SourceColorAssignmentMode.Override
            && request.Generation > 0
            && (request.Mode != SourceColorAssignmentMode.Auto
                || request.OverridePrimaries == DecodedColorPrimaries.Unknown
                    && request.OverrideTransfer == DecodedColorTransfer.Unknown
                    && request.OverrideMatrix == DecodedColorMatrix.Unknown
                    && request.OverrideRange == DecodedColorRange.Unknown)
            && (request.Mode != SourceColorAssignmentMode.Override
                || request.OverridePrimaries != DecodedColorPrimaries.Unknown
                    || request.OverrideTransfer != DecodedColorTransfer.Unknown
                    || request.OverrideMatrix != DecodedColorMatrix.Unknown
                    || request.OverrideRange != DecodedColorRange.Unknown);

        private static SourceColorAxisResolution<T> ResolveAxis<T>(
            T frame,
            T codec,
            T container,
            T overrideValue,
            T unknown,
            bool useOverride,
            bool allowFrame,
            bool allowCodecContainer,
            bool allowAssumedFallback,
            T fallbackValue) where T : struct, Enum
        {
            var comparer = EqualityComparer<T>.Default;
            if (allowAssumedFallback)
            {
                static bool IsSupported(T value, T unknownValue) =>
                    !EqualityComparer<T>.Default.Equals(value, unknownValue)
                    && Convert.ToInt32(value) != -1;
                var supported = new[] { frame, codec, container }
                    .Where(value => IsSupported(value, unknown))
                    .Distinct()
                    .ToArray();
                var supportedConflict = supported.Length > 1;
                if (useOverride && !comparer.Equals(overrideValue, unknown))
                {
                    return new(frame, codec, container, overrideValue,
                        SourceColorProvenance.UserOverride, supportedConflict, true);
                }

                if (supportedConflict)
                {
                    return new(frame, codec, container, unknown,
                        SourceColorProvenance.Unknown, true, false);
                }

                if (allowFrame && IsSupported(frame, unknown))
                {
                    return new(frame, codec, container, frame,
                        SourceColorProvenance.ReliableFrameMetadata, false, true);
                }

                if (allowCodecContainer && IsSupported(codec, unknown))
                {
                    return new(frame, codec, container, codec,
                        SourceColorProvenance.CodecContainerInference, false, true);
                }

                if (allowCodecContainer && IsSupported(container, unknown))
                {
                    return new(frame, codec, container, container,
                        SourceColorProvenance.CodecContainerInference, false, true);
                }

                return new(frame, codec, container, fallbackValue,
                    SourceColorProvenance.AssumedFallback, false, true);
            }
            var known = new[] { frame, codec, container }
                .Where(value => !comparer.Equals(value, unknown))
                .Distinct()
                .ToArray();
            var conflict = known.Length > 1;
            if (useOverride && !comparer.Equals(overrideValue, unknown))
            {
                return new(frame, codec, container, overrideValue,
                    SourceColorProvenance.UserOverride, conflict, true);
            }

            if (conflict)
            {
                return new(frame, codec, container, unknown, SourceColorProvenance.Unknown, true, false);
            }

            if (allowFrame && !comparer.Equals(frame, unknown))
            {
                return new(frame, codec, container, frame,
                    SourceColorProvenance.ReliableFrameMetadata, false, true);
            }

            if (allowCodecContainer && !comparer.Equals(codec, unknown))
            {
                return new(frame, codec, container, codec,
                    SourceColorProvenance.CodecContainerInference, false, true);
            }

            if (allowCodecContainer && !comparer.Equals(container, unknown))
            {
                return new(frame, codec, container, container,
                    SourceColorProvenance.CodecContainerInference, false, true);
            }

            return new(frame, codec, container, unknown, SourceColorProvenance.Unknown, false, false);
        }

        private static SourceColorResolution Invalid(
            DecodedSourceColorEvidence evidence,
            string reason) => new(
                Unresolved(evidence.Frame.Primaries, evidence.Codec.Primaries, evidence.Container.Primaries,
                    DecodedColorPrimaries.Unknown),
                Unresolved(evidence.Frame.Transfer, evidence.Codec.Transfer, evidence.Container.Transfer,
                    DecodedColorTransfer.Unknown),
                Unresolved(evidence.Frame.Matrix, evidence.Codec.Matrix, evidence.Container.Matrix,
                    DecodedColorMatrix.Unknown),
                Unresolved(evidence.Frame.Range, evidence.Codec.Range, evidence.Container.Range,
                    DecodedColorRange.Unknown),
                null,
                SourceColorResolutionStatus.InvalidAssignment,
                reason);

        private static SourceColorAxisResolution<T> Unresolved<T>(
            T frame, T codec, T container, T unknown) where T : struct, Enum =>
            new(frame, codec, container, unknown, SourceColorProvenance.Unknown, false, false);
    }
}
