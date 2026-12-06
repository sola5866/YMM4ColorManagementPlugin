using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Frames;
namespace YMM4ColorManagementPlugin.PluginApi.FileSource
{
    internal enum ImageColorAuthority
    {
        EmbeddedIcc = 1, AssumedSrgb = 2
    }

    // 一回の原画処理とホストとの対応を表す。画像の作成と公開は別の API が担当する。
    internal sealed record ImageSourceAttachRequest(
        HostObjectId SourceToken, string FilePath, long RequestGeneration,
        ExecutionContextStamp Context, CancellationToken Cancellation)
    {
        internal ICpuResourceMemoryBudget? CpuMemory
        {
            get; init;
        }
    }
}
