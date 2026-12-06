using YMM4ColorManagementPlugin.PluginApi.Frames;

namespace YMM4ColorManagementPlugin.PluginApi.FileSource
{
    // 素材色を四つの軸で検証する。作成側が付けた競合フラグや成立の証明は判定に使わない。
    internal static class VideoSourceColorValidation
    {
        internal static bool TryValidate(VideoSourceColorInfo source, VideoInputResolutionRequest request, out string reason)
        {
            reason = "source-resolution-storage-invalid";
            if (source is null || request is null || string.IsNullOrWhiteSpace(source.StorageId) || source.BitDepth is < 8 or > 32
                || source.Primaries is null || source.Transfer is null || source.Matrix is null || source.Range is null
                || !Peak(source.MaxCllNits) || !Peak(source.MasteringDisplayPeakNits))
            {
                return false;
            }

            if (source.Primaries.Frame == ColorPrimaries.DefinitionBased || source.Primaries.Codec == ColorPrimaries.DefinitionBased
                || source.Primaries.Effective == ColorPrimaries.DefinitionBased || request.OverridePrimaries == ColorPrimaries.DefinitionBased
                || source.Transfer.Frame == ColorTransfer.DefinitionBased || source.Transfer.Codec == ColorTransfer.DefinitionBased
                || source.Transfer.Effective == ColorTransfer.DefinitionBased || request.OverrideTransfer == ColorTransfer.DefinitionBased)
            {
                reason = "source-resolution-definition-based-signal-invalid";
                return false;
            }
            var failure = "";
            var valid = Validate(source.Primaries, request.OverridePrimaries, ColorPrimaries.Bt709)
                && Validate(source.Transfer, request.OverrideTransfer, ColorTransfer.Bt709)
                && Validate(source.Matrix, request.OverrideMatrix, source.StorageId is "bgra" or "rgba" ? ColorMatrix.IdentityRgb : ColorMatrix.Bt709Ncl)
                && Validate(source.Range, request.OverrideRange, source.StorageId is "bgra" or "rgba" ? ColorRange.Full : ColorRange.Limited);
            reason = failure;
            return valid;
            bool Validate<T>(VideoColorAxis<T> axis, T specified, T assumed) where T : struct, Enum
                => ValidateAxis(axis.Frame, axis.Codec, axis.Effective, axis.Provenance, specified, assumed, request, out failure);
        }
        private static bool Peak(double? value) => value is null || double.IsFinite(value.Value) && value.Value > 0;
        private static bool ValidateAxis<T>(
            T frame,
            T codec,
            T effective,
            SourceColorAxisProvenance provenance,
            T overrideValue,
            T assumedValue,
            VideoInputResolutionRequest request,
            out string reason)
            where T : struct, Enum
        {
            var comparer = EqualityComparer<T>.Default;
            var unknown = (T)Enum.ToObject(typeof(T), 0);
            if (!Enum.IsDefined(frame)
                || !Enum.IsDefined(codec)
                || !Enum.IsDefined(effective)
                || !Enum.IsDefined(provenance)
                || comparer.Equals(effective, unknown)
                || provenance == SourceColorAxisProvenance.Unknown)
            {
                reason = "source-resolution-axis-enum-invalid";
                return false;
            }
            var frameKnown = !comparer.Equals(frame, unknown);
            var codecKnown = !comparer.Equals(codec, unknown);
            var actualConflict = frameKnown && codecKnown && !comparer.Equals(frame, codec);
            var hasOverride = request.AssignmentMode == InputColorAssignmentMode.Override
                && !comparer.Equals(overrideValue, unknown);
            if (hasOverride)
            {
                if (provenance != SourceColorAxisProvenance.UserOverride
                    || !comparer.Equals(effective, overrideValue))
                {
                    reason = "source-resolution-axis-override-mismatch";
                    return false;
                }
                reason = "";
                return true;
            }
            if (provenance == SourceColorAxisProvenance.AssumedFallback)
            {
                if (!request.AllowAssumedColorFallback || !comparer.Equals(effective, assumedValue))
                {
                    reason = "source-resolution-axis-assumption-mismatch";
                    return false;
                }
                reason = "";
                return true;
            }
            if (provenance == SourceColorAxisProvenance.UserOverride || actualConflict)
            {
                reason = "source-resolution-axis-unoverridden-conflict";
                return false;
            }
            if (frameKnown && codecKnown && comparer.Equals(frame, codec))
            {
                if (request.AllowCodecContainerInference
                    && provenance == SourceColorAxisProvenance.CodecContainerInference
                    && comparer.Equals(effective, codec))
                {
                    reason = "";
                    return true;
                }
                if (request.AllowReliableEmbeddedMetadata
                    && provenance == SourceColorAxisProvenance.ReliableEmbeddedMetadata
                    && comparer.Equals(effective, frame))
                {
                    reason = "";
                    return true;
                }
                reason = "source-resolution-axis-equal-evidence-mismatch";
                return false;
            }
            if (request.AllowReliableEmbeddedMetadata && frameKnown)
            {
                if (provenance != SourceColorAxisProvenance.ReliableEmbeddedMetadata
                    || !comparer.Equals(effective, frame))
                {
                    reason = "source-resolution-axis-frame-mismatch";
                    return false;
                }
                reason = "";
                return true;
            }
            if (request.AllowCodecContainerInference && codecKnown)
            {
                if (provenance != SourceColorAxisProvenance.CodecContainerInference
                    || !comparer.Equals(effective, codec))
                {
                    reason = "source-resolution-axis-codec-mismatch";
                    return false;
                }
                reason = "";
                return true;
            }
            reason = "source-resolution-axis-unresolved";
            return false;
        }
    }
}
