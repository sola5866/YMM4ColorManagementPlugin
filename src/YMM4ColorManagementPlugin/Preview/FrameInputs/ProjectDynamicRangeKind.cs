// 保存されたプロファイル ID が PQ または HLG の場合に、プロジェクトを HDR として扱う。
namespace YMM4ColorManagementPlugin.Preview.FrameInputs
{
    internal enum ProjectDynamicRangeKind
    {
        Sdr,
        Hdr,
    }

    internal static class ProjectDynamicRangeClassifier
    {
        public static ProjectDynamicRangeKind Classify(string? outputProfile) =>
            outputProfile?.Trim().ToLowerInvariant() is "hdr-bt2100-pq" or "pq"
                or "hdr-bt2100-hlg" or "hlg"
                    ? ProjectDynamicRangeKind.Hdr
                    : ProjectDynamicRangeKind.Sdr;
    }
}
