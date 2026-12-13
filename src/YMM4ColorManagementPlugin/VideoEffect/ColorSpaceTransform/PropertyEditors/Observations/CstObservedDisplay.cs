// 入力色情報欄とトーン警告欄が参照する観測値を、保存設定から独立した値として保持する。
namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.PropertyEditors.Observations
{

    internal sealed record CstInputDisplay(string Availability, string SourceLines, string? Recorded,
        string? Applied, string Current, double? White, double? Peak, double? HlgGamma,
        bool Modified, double? MaxCll, double? ReferencePeak);

    internal sealed record CstToneDisplay(string? Error, bool HasAccepted, bool InvalidSaved, bool PreviewRejected);
}
