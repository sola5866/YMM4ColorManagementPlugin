namespace YMM4ColorManagementPlugin.PluginApi.Preview
{
    /// <summary>プレビュー用のトーンマッピング方式と、表示先のピーク輝度を nit で保持します。</summary>
    internal sealed record PreviewToneMappingSettings(string Method, double DisplayPeakLuminanceNits);
    internal sealed record PreviewToneMappingSnapshot(PreviewToneMappingSettings Settings, long Generation);
}
