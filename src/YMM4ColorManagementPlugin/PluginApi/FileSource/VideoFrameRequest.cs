using YMM4ColorManagementPlugin.PluginApi.Frames;

namespace YMM4ColorManagementPlugin.PluginApi.FileSource
{
    /// <summary>一回の動画更新に限り有効な復号条件です。指定が Unknown の軸は素材から解決します。
    /// 同じ時刻を再要求しても別の要求です。発行するフレームにはこのインスタンスを添えます。</summary>
    public sealed record VideoFrameRequest(TimeSpan Position, string AssignmentId, long AssignmentGeneration,
        ColorPrimaries OverridePrimaries, ColorTransfer OverrideTransfer, ColorMatrix OverrideMatrix, ColorRange OverrideRange,
        bool AllowReliableEmbeddedMetadata, bool AllowCodecContainerInference, bool AllowAssumedColorFallback,
        bool IsExport, bool AllowQueuedRead, CancellationToken CancellationToken, Action RequireCurrent);
}
