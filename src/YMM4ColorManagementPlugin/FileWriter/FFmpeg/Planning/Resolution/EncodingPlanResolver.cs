namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Resolution
{
    /// <summary>設定と出力色を検証し、エンコーダーとパック済み入力の寸法・格納形式を確定します。</summary>
    internal static class EncodingPlanResolver
    {
        internal static ResolvedEncodingPlan Resolve(WriterConfiguration c, WriterMedia media, string colorSpace)
        {
            WriterConfigurationValidator.Validate(c);
            WriterConfigurationValidator.ValidateResolvedProfile(c, colorSpace);
            media.Validate();
            if (!c.VideoEnabled)
            {
                throw new FormatException("Audio-only output has no video encoding plan.");
            }

            var codec = WriterFormatCatalog.Codec(c.Codec);
            if (codec.IsModern && c.PixelFormat == "rgb")
            {
                throw new FormatException("AV1 and VP9 output requires YUV.");
            }

            if (c.Codec == "av1" && c.EncodingMode == "software" && !EncoderControl.IsAom(c) && c.PixelFormat != "yuv420")
            {
                throw new FormatException("SVT-AV1 requires YUV 4:2:0. For 4:2:2 or 4:4:4, use libaom in Commands only.");
            }

            if (c.Metadata.IsSet && (c.Codec == "libx264" || c.Codec == "vp9" && c.Container != "mkv"))
            {
                throw new FormatException("Static HDR metadata is unavailable for this codec/container.");
            }

            var delivery = WriterFormatCatalog.DeliveryProfile(colorSpace);
            bool hevc = codec.IsHevc, rgb = c.PixelFormat == "rgb";
            string encoder = ResolveEncoder(c, codec);
            int width = c.UseProjectResolution ? media.Width : c.OutputWidth ?? media.Width;
            int height = c.UseProjectResolution ? media.Height : c.OutputHeight ?? media.Height;
            var layout = new PackedFrameLayout(width, height, c.BitDepth, c.PixelFormat, c.Range, rgb ? "gbr" : delivery.Matrix);
            if (c.PixelFormat == "yuv420")
            {
                layout = layout with
                {
                    ChromaSiting = codec.Token == "vp9" ? "topleft" : "left"
                };
            }

            layout.Validate();
            string input = layout.PlanarPixelFormat;
            string profile = ResolveProfile(codec, c.PixelFormat, c.BitDepth);
            if (encoder == "libx264rgb")
            {
                if (c.BitDepth != 8)
                {
                    throw new FormatException("H.264 RGB output supports 8-bit only; choose HEVC for 10-bit RGB.");
                }

                input = "rgb24";
            }
            string output = input;
            if (c.EncodingMode == "hardware")
            {
                if (rgb)
                {
                    throw new FormatException("RGB-coded output is not supported by the hardware backends. Select software encoding for RGB output.");
                }

                if (c.PixelFormat != "yuv420")
                {
                    throw new FormatException("This hardware backend supports 4:2:0 output only. Select software encoding for 4:2:2 or 4:4:4.");
                }

                if (codec.Token == "libx264" && c.BitDepth != 8)
                {
                    throw new FormatException("Hardware H.264 output supports 8-bit only.");
                }

                input = c.BitDepth == 10 ? "p010le" : "nv12";
                output = input;
                if (EncoderOptions.Parse(c.VideoOptions, OptionStream.Video, hevc).Values.ContainsKey("x265-params"))
                {
                    throw new FormatException("Software encoder options cannot be applied to a hardware encoder.");
                }
            }
            var sourceRate = new RationalFrameRate(media.FpsNumerator, media.FpsDenominator);
            return new(c, media, colorSpace, encoder, profile, layout, input, output, sourceRate, c.ExplicitOutputFrameRate ?? sourceRate)
            {
                OutputTarget = ResolveOutputTarget(c),
                IsHevc = codec.IsHevc,
                DeliveryPrimaries = delivery.Primaries,
                DeliveryTransfer = delivery.Transfer,
                DeliveryMatrix = delivery.Matrix,
                AllowsStaticHdrMetadata = delivery.AllowsStaticHdrMetadata,
            };
        }

        internal static string ResolveEncoder(WriterConfiguration configuration, CodecDescriptor codec)
        {
            if (configuration.EncodingMode == "software")
            {
                return EncoderControl.IsAom(configuration) ? "libaom-av1" : configuration.PixelFormat == "rgb" ? codec.RgbSoftwareEncoder : codec.SoftwareEncoder;
            }

            var hardware = WriterFormatCatalog.Backend("hardware");
            if (!hardware.Encoders.Values.Contains(configuration.HardwareEncoder, StringComparer.Ordinal))
            {
                throw new FormatException("Select a hardware encoder.");
            }

            if (!WriterFormatCatalog.HardwareEncoders(codec.Token).Contains(configuration.HardwareEncoder, StringComparer.Ordinal))
            {
                throw new FormatException("Hardware encoder and codec do not match.");
            }

            return configuration.HardwareEncoder;
        }

        internal static string ResolveProfile(CodecDescriptor codec, string pixelFormat, int bitDepth) => codec.Token == "av1" ? pixelFormat == "yuv420" ? "main" : pixelFormat == "yuv422" ? "professional" : "high" : codec.Token == "vp9" ? pixelFormat == "yuv420" ? bitDepth == 10 ? "2" : "0" : bitDepth == 10 ? "3" : "1" : codec.IsHevc
            ? pixelFormat switch
            {
                "yuv420" => bitDepth == 10 ? "main10" : "main",
                "yuv422" => "main422-10",
                _ => bitDepth == 10 ? "main444-10" : "main444-8"
            }
            : pixelFormat switch
            {
                "yuv420" => bitDepth == 10 ? "high10" : "high",
                "yuv422" => "high422",
                _ => "high444"
            };

        internal static ResolvedOutputTarget ResolveOutputTarget(WriterConfiguration configuration) =>
            new(WriterFormatCatalog.Container(configuration.Container), EncoderOptions.Parse(configuration.ContainerOptions, OptionStream.Container, false).Values.Count > 0);
    }
}
