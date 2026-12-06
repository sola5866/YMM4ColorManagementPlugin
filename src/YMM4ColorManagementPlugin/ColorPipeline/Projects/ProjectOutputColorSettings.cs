using System.IO;

namespace YMM4ColorManagementPlugin.ColorPipeline.Projects
{
    internal sealed record ProjectOutputColorSettings
    {
        internal ProjectRgbSelection Color { get; set; } = new("bt709-d65", "gamma-2.4");
        internal string EncodingId
        {
            get => Color.EncodingId;
            set => Color = ProjectRgbSelection.FromEncodingId(value);
        }

        // 保存する符号化 ID と画面・出力で使うプロファイル ID を相互に変換する。
        internal string ProfileId
        {
            get => EncodingId switch
            {
                "bt709-d65-srgb" => "srgb",
                "bt709-d65-gamma-2.4" => "sdr-bt709",
                "bt2020-d65-gamma-2.4" => "sdr-bt2020",
                "bt2020-d65-hlg" => "hdr-bt2100-hlg",
                "bt2020-d65-pq" => "hdr-bt2100-pq",
                _ => EncodingId
            };
            set => EncodingId = value?.Trim().ToLowerInvariant() switch
            {
                "srgb" => "bt709-d65-srgb",
                "sdr-bt709" => "bt709-d65-gamma-2.4",
                "sdr-bt2020" => "bt2020-d65-gamma-2.4",
                "hdr-bt2100-hlg" or "hlg" => "bt2020-d65-hlg",
                "hdr-bt2100-pq" or "pq" => "bt2020-d65-pq",
                null => "bt709-d65-gamma-2.4",
                _ => value
            };
        }

        internal void Validate()
            => _ = Color.CreateColorSpace(100);
    }
}
