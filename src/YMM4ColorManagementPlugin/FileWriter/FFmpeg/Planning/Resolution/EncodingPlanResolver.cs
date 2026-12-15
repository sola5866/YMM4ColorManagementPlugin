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
            var encoder = BackendCatalog.Resolve(c);
            encoder.ValidateFormat(c.PixelFormat, c.BitDepth);
            WriterConfigurationValidator.ValidateMetadataSupport(c);

            var delivery = WriterFormatCatalog.DeliveryProfile(colorSpace);
            bool rgb = c.PixelFormat == "rgb";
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
            if (encoder.IsHardware
                && EncoderOptions.Parse(c.VideoOptions, OptionStream.Video, codec.IsHevc).Values.ContainsKey("x265-params"))
            {
                throw new FormatException("Software encoder options cannot be applied to a hardware encoder.");
            }

            string pixel = encoder.PixelName(c.PixelFormat, c.BitDepth);
            string profile = ResolveProfile(codec, c.PixelFormat, c.BitDepth);
            string ffmpegProfile = encoder.ProfileFormat switch
            {
                EncoderProfileFormat.Standard => profile,
                EncoderProfileFormat.Av1Numeric => "0",
                EncoderProfileFormat.Vp9Named => "profile" + profile,
                _ => throw new ArgumentOutOfRangeException(nameof(encoder.ProfileFormat))
            };
            var target = ResolveOutputTarget(c);
            string range = layout.Range == "full" ? "pc" : "tv";
            var finalization = OutputFinalizationPlan.ForVideo(c, target, encoder.Filter, delivery, range);
            var sourceRate = new RationalFrameRate(media.FpsNumerator, media.FpsDenominator);
            return new(c, media, delivery, range, encoder, codec, profile, ffmpegProfile, layout, pixel, pixel,
                sourceRate, c.ExplicitOutputFrameRate ?? sourceRate, target, finalization);
        }

        private static string ResolveProfile(CodecDescriptor codec, string pixelFormat, int bitDepth) => codec.Token switch
        {
            "av1" => pixelFormat switch
            {
                "yuv420" => "main",
                "yuv422" => "professional",
                _ => "high"
            },
            "vp9" => pixelFormat == "yuv420" ? bitDepth == 10 ? "2" : "0" : bitDepth == 10 ? "3" : "1",
            "libx265" => pixelFormat switch
            {
                "yuv420" => bitDepth == 10 ? "main10" : "main",
                "yuv422" => "main422-10",
                _ => bitDepth == 10 ? "main444-10" : "main444-8"
            },
            _ => pixelFormat switch
            {
                "yuv420" => bitDepth == 10 ? "high10" : "high",
                "yuv422" => "high422",
                _ => "high444"
            }
        };

        internal static ResolvedOutputTarget ResolveOutputTarget(WriterConfiguration configuration) =>
            new(WriterFormatCatalog.Container(configuration.Container), EncoderOptions.Parse(configuration.ContainerOptions, OptionStream.Container, false).Values.Count > 0);
    }
}
