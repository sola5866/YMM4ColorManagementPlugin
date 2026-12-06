
namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Validation
{
    internal static class WriterConfigurationPlanningExtensions
    {
        internal static void Validate(this WriterConfiguration value) => WriterConfigurationValidator.Validate(value);

        internal static void ValidateResolvedProfile(this WriterConfiguration value, string profile)
            => WriterConfigurationValidator.ValidateResolvedProfile(value, profile);

        /// <summary>配信用プリセットへ切り替えます。コマンドのみモードでは入力コマンドも生成し直して設定と揃えます。</summary>
        internal static WriterConfiguration SelectPreset(this WriterConfiguration value, string profile)
        {
            var descriptor = WriterFormatCatalog.DeliveryProfile(profile);
            var selected = value with
            {
                UseProjectOutput = false,
                OutputColorSpace = profile,
                Codec = descriptor.DefaultCodec,
                BitDepth = descriptor.DefaultBitDepth,
                Metadata = new(),
                MetadataValues = new(),
                MetadataInput = null,
                VideoOptions = "",
            };
            if (!value.CommandOnly)
            {
                return selected;
            }

            var text = WriterCommands.FromSettings(selected);
            return WriterCommands.Resolve(selected with
            {
                VideoCommand = text.Video,
                AudioCommand = text.Audio
            });
        }

    }
}
