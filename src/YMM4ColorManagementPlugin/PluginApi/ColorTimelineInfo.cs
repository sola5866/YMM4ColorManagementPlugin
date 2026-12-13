using YMM4ColorManagementPlugin.PluginApi.FileWriter;

namespace YMM4ColorManagementPlugin.PluginApi
{
    /// <summary>同じ更新から取得した作業色のグラフ、キャンバスの画素数、出力意図と輝度条件です。</summary>
    /// <remarks>MustNotReExpand は上流で圧縮済みの輝度を再拡張しない指定です。
    /// 輝度の単位は nit です。未指定のピークや取得できなかった出力意図は null です。</remarks>
    public sealed record ColorTimelineInfo(ColorGraphInfo Graph, int Width, int Height,
        ProjectOutputIntent? ProjectOutput, double? TimelineHdrTargetPeakNits,
        string ProjectOutputProfile, double ProjectSdrWhiteNits, double? ProjectHdrPeakNits,
        bool MustNotReExpand, string ContentFingerprint, double? ContentPeakNits, bool IsSrgb, TimeSpan Position);
}
