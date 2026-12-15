using System.Collections.Immutable;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Catalog
{
    internal enum EncoderArgumentKind { Software, Qsv, Nvenc, Amf }
    internal enum EncoderProfileFormat { Standard, Av1Numeric, Vp9Named }
    internal enum EncoderFilter { None, H264Chroma, HevcChroma, HevcChromaOnCopy, Av1, Vp9 }
    internal enum EncoderPixels { Hardware420, Hardware420EightBit, Yuv, Yuv420, Rgb24, YuvAndRgb }

    internal sealed record QualitySpec(int Minimum, int Maximum, int Default, bool IntegerOnly, bool ExcludeZero = false)
    {
        internal bool Accepts(double value) =>
            double.IsFinite(value) && value >= Minimum && value <= Maximum
            && (!ExcludeZero || value > 0) && (!IntegerOnly || value == Math.Truncate(value));
    }

    /// <summary>空欄は自動選択。手動指定は 0 から上限までで、上限がない方式では指定できません。</summary>
    internal sealed record BFrameSpec(int? ManualMaximum, string Error, int? LegacyMaximum = null, bool ValidateOnParse = false)
    {
        internal const string RangeError = "GOP/B-frame value is outside its supported range.";
        internal const string ModernError = "Manual B control is available only for NVENC AV1 (0–7). SVT, VP9 and other AV1 backends use automatic reference structure.";
        internal const int InputMaximum = 16;
        internal static readonly BFrameSpec Standard = new(InputMaximum, RangeError);
        internal static readonly BFrameSpec Automatic = new(null, ModernError);

        internal bool Accepts(int? value) => value is null || value >= 0 && value <= ManualMaximum;
        internal bool RecoverAsAutomatic(int? value) => value > ManualMaximum && value <= LegacyMaximum;
    }

    /// <summary>エンコーダーごとの固定仕様。速度とレート制御は画面に表示する順序で保持します。</summary>
    internal sealed record EncoderDescriptor(
        string Backend, string Codec, string Name, EncoderArgumentKind Arguments, EncoderPixels Pixels,
        ImmutableArray<string> Modes, QualitySpec Quality, string QualityOption,
        ImmutableArray<string> Speeds, string DefaultSpeed, BFrameSpec BFrames, EncoderFilter Filter,
        EncoderProfileFormat ProfileFormat = EncoderProfileFormat.Standard,
        string? CommandAlias = null, string? SoftwareVariant = null)
    {
        internal bool IsHardware => Arguments != EncoderArgumentKind.Software;
        internal string DefaultMode => Modes[0];
        internal string BitrateMode => IsHardware ? "vbr" : "abr";
        internal string HistoryKey => Backend + "/" + Codec + (SoftwareVariant is null ? "" : "/" + SoftwareVariant);
        internal bool Only420 => Pixels is EncoderPixels.Hardware420 or EncoderPixels.Hardware420EightBit or EncoderPixels.Yuv420;
        internal bool EightBitOnly => Pixels is EncoderPixels.Hardware420EightBit or EncoderPixels.Rgb24;

        internal bool Supports(string pixelFormat, int bitDepth) =>
            (bitDepth == 8 || bitDepth == 10 && !EightBitOnly) && pixelFormat switch
            {
                "rgb" => Pixels is EncoderPixels.Rgb24 or EncoderPixels.YuvAndRgb,
                "yuv420" => Pixels != EncoderPixels.Rgb24,
                "yuv422" or "yuv444" => Pixels is EncoderPixels.Yuv or EncoderPixels.YuvAndRgb,
                _ => false
            };

        internal void ValidateFormat(string pixelFormat, int bitDepth)
        {
            if (Supports(pixelFormat, bitDepth))
            {
                return;
            }

            throw new FormatException(Pixels switch
            {
                EncoderPixels.Rgb24 => "H.264 RGB output supports 8-bit only; choose HEVC for 10-bit RGB.",
                EncoderPixels.Yuv420 when pixelFormat != "rgb" => "SVT-AV1 requires YUV 4:2:0. For 4:2:2 or 4:4:4, use libaom in Commands only.",
                EncoderPixels.Yuv or EncoderPixels.Yuv420 => "AV1 and VP9 output requires YUV.",
                _ when pixelFormat == "rgb" && WriterFormatCatalog.Codec(Codec).IsModern => "AV1 and VP9 output requires YUV.",
                _ when pixelFormat == "rgb" => "RGB-coded output is not supported by the hardware backends. Select software encoding for RGB output.",
                _ when pixelFormat != "yuv420" => "This hardware backend supports 4:2:0 output only. Select software encoding for 4:2:2 or 4:4:4.",
                _ => "Hardware H.264 output supports 8-bit only."
            });
        }

        internal string PixelName(string pixelFormat, int bitDepth) => Pixels switch
        {
            EncoderPixels.Hardware420 or EncoderPixels.Hardware420EightBit => bitDepth == 10 ? "p010le" : "nv12",
            EncoderPixels.Rgb24 => "rgb24",
            _ => (pixelFormat == "rgb" ? "gbr" : pixelFormat) + (bitDepth == 10 ? "p10le" : "p")
        };
    }
}
