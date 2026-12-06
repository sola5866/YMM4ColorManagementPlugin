
namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Plans
{
    /// <summary>選択された納品用の色変換方針を、Writer が使う変更不可の値として保持します。</summary>
    internal sealed class WriterColorTransformPlan
    {
        internal const string ContractId = BoundedOutputColorDescription.ContractId;
        internal BoundedOutputColorDescription Description
        {
            get;
        }
        internal string Profile => Description.Profile;
        internal double White => Description.White;
        internal double Peak => Description.Peak;
        internal double Knee => Description.Knee;
        internal double HlgGamma => Description.HlgGamma;
        internal string Tone => Description.Tone;
        internal string Gamut => Description.Gamut;
        internal string Identity => Description.Identity;
        internal WriterColorTransformPlan(string profile, double white, double? peak, OutputMappingSettings mapping)
        {
            double deliveryPeak = profile.StartsWith("hdr-", StringComparison.Ordinal) ? peak ?? white : white;
            Description = new(profile, white, peak, mapping.Effective().ResolveOutputMapping(deliveryPeak));
        }
    }
}
