using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Settings;
namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Resolution
{
    internal sealed record WriterResolvedOutput(WriterEditorOutput Display, WriterColorTransformPlan Transform);
    /// <summary>プロジェクト出力と手動値の選択を解決し、画面と実行に同じ有効値を渡します。</summary>
    internal static class OutputColorPlanResolver
    {
        internal static WriterResolvedOutput Resolve(string profile, double white, double? peak, WriterConfiguration c)
        {
            profile = c.UseProjectOutput ? profile : c.OutputColorSpace;
            white = c.UseProjectOutput ? white : c.ReferenceWhiteNits ?? white;
            bool hdr = profile.StartsWith("hdr-", StringComparison.Ordinal);
            peak = hdr ? c.UseProjectOutput ? peak : c.TargetPeakNits ?? peak : null;
            _ = WriterFormatCatalog.DeliveryProfile(profile);
            c.ValidateResolvedProfile(profile);
            WriterConfigurationValidator.ValidateOutputLuminance(white, peak);
            if (hdr && peak is null)
            {
                throw new FormatException("Missing project HDR target peak.");
            }

            return new(new(profile, white, peak), new(profile, white, peak, c.OutputMapping));
        }
    }
}
