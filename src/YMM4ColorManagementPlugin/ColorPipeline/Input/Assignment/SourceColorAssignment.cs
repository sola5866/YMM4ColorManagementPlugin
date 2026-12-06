using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Input.Assignment
{
    // 入力素材を解釈する設定と世代を保持する。更新要求では値と世代を照合し、旧方式の指紋は必要なときだけ計算する。
    internal sealed record SourceColorAssignment(InputColorAssignmentMode Mode, ColorPrimaries Primaries,
        ColorTransfer Transfer, ColorMatrix Matrix, ColorRange Range, long Generation)
    {
        internal static SourceColorAssignment Auto { get; } = new(InputColorAssignmentMode.Auto, ColorPrimaries.Unknown, ColorTransfer.Unknown, ColorMatrix.Unknown, ColorRange.Unknown, 1);
        internal string CreateLegacyFingerprint() => InputColorAssignmentContract.ComputeResolutionFingerprint(Mode, Primaries, Transfer, Matrix, Range, Generation);
        internal bool Matches(VideoInputResolutionRequest request)
            => Generation == request.AssignmentGeneration && Mode == request.AssignmentMode
                && Primaries == request.OverridePrimaries && Transfer == request.OverrideTransfer
                && Matrix == request.OverrideMatrix && Range == request.OverrideRange;

        internal VideoInputResolutionRequest CreateRequest(string session, string presentation, SourceExecutionDomain domain, Lazy<string> legacyFingerprint)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(session);
            ArgumentException.ThrowIfNullOrWhiteSpace(presentation);
            if (domain is not (SourceExecutionDomain.Preview or SourceExecutionDomain.Export))
            {
                throw new ArgumentException("Invalid source execution domain.");
            }

            return new()
            {
                AssignmentMode = Mode,
                AssignmentGeneration = Generation,
                OverridePrimaries = Primaries,
                OverrideTransfer = Transfer,
                OverrideMatrix = Matrix,
                OverrideRange = Range,
                AllowReliableEmbeddedMetadata = true,
                AllowCodecContainerInference = true,
                ContextUnavailableWhenUnresolved = true,
                AllowAssumedColorFallback = true,
                LegacyFingerprint = legacyFingerprint,
                SourceSessionToken = session,
                PresentationKey = presentation,
                ExecutionDomain = domain
            };
        }
    }
}
