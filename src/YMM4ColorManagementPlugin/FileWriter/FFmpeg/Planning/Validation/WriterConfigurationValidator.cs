namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Validation
{
    /// <summary>媒体ごとの出力設定と組み合わせを検証します。プロジェクトに依存する出力色は解決後に検証します。</summary>
    internal static class WriterConfigurationValidator
    {
        internal static void ValidateCombination(WriterConfiguration c)
        {
            if (!c.VideoEnabled)
            {
                return;
            }

            bool hevc = WriterFormatCatalog.Codec(c.Codec).IsHevc;
            if (c.EncodingMode == "hardware" && (c.PixelFormat != "yuv420" || c.Codec == "libx264" && c.BitDepth != 8))
            {
                throw new FormatException("Hardware H.264 requires 8-bit YUV 4:2:0; other hardware codecs require YUV 4:2:0.");
            }

            if (c.EncodingMode == "software" && c.Codec == "libx264" && c.PixelFormat == "rgb" && c.BitDepth != 8)
            {
                throw new FormatException("H.264 RGB output supports 8-bit only; choose HEVC for 10-bit RGB.");
            }

            if (EncoderControl.Modern(c.Codec) && c.PixelFormat == "rgb")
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

            if (!c.UseProjectResolution && c.OutputWidth is int width && c.OutputHeight is int height)
            {
                new PackedFrameLayout(width, height, c.BitDepth, c.PixelFormat, c.Range, c.PixelFormat == "rgb" ? "gbr" : "bt709").Validate();
            }
        }
        internal static void Validate(WriterConfiguration value)
        {
            if (value.CommandOnly && !WriterCommands.ResolveEditor(value).HasSameEffectiveValues(value))
            {
                throw new FormatException("Command text and resolved settings do not match. Reopen the settings and correct the commands.");
            }

            if (!value.VideoEnabled && !value.AudioEnabled)
            {
                throw new FormatException("Enable video or audio output.");
            }

            AudioControl.Validate(value);
            if (!value.VideoEnabled)
            {
                if (!WriterFormatCatalog.Containers.Any(x => x.Token == value.Container))
                {
                    throw new FormatException("Unsupported audio output configuration.");
                }

                if (EncoderOptions.Parse(value.AudioOptions, OptionStream.Audio, false).Values.ContainsKey("b:a"))
                {
                    throw new FormatException("Audio options cannot override audio bitrate.");
                }

                if (value.Container == "mkv" && EncoderOptions.Parse(value.ContainerOptions, OptionStream.Container, false).Values.Count != 0)
                {
                    throw new FormatException("MP4 options cannot be applied to MKV.");
                }

                _ = EncoderOptions.Parse(value.ContainerOptions, OptionStream.Container, false);
                return;
            }
            ValidateGeometry(value.OutputWidth, value.OutputHeight, value.OutputFpsNumerator, value.OutputFpsDenominator);
            _ = WriterFormatCatalog.Container(value.Container);
            var codec = WriterFormatCatalog.Codec(value.Codec);
            if (!WriterFormatCatalog.BitDepths.Contains(value.BitDepth) || !WriterFormatCatalog.PixelFormats.Any(x => x.Token == value.PixelFormat)
                || !WriterFormatCatalog.Ranges.Contains(value.Range) || !WriterFormatCatalog.Backends.Any(x => x.Token == value.EncodingMode))
            {
                throw new FormatException("Unsupported output format or encoding mode.");
            }

            _ = EncodingPlanResolver.ResolveEncoder(value, codec);
            _ = WriterFormatCatalog.DeliveryProfile(value.OutputColorSpace);
            ValidateOutputLuminance(value.ReferenceWhiteNits, value.TargetPeakNits);

            if (value.OutputMapping is null)
            {
                throw new FormatException("Missing output mapping settings.");
            }

            value.OutputMapping.Validate();
            EncoderControl.Validate(value);
            var video = EncoderOptions.Parse(value.VideoOptions, OptionStream.Video, value.Codec == "libx265");
            var audio = EncoderOptions.Parse(value.AudioOptions, OptionStream.Audio, false);
            if (video.Values.Keys.Any(k => k is "preset" or "crf" or "b:v" or "g" or "bf") || audio.Values.ContainsKey("b:a"))
            {
                throw new FormatException("Additional options cannot override the quality, bitrate or speed controls.");
            }

            var container = EncoderOptions.Parse(value.ContainerOptions, OptionStream.Container, false);
            if (value.Container == "mkv" && container.Values.Count != 0)
            {
                throw new FormatException("MP4 options cannot be applied to MKV.");
            }

            if (value.UseBitrate && video.Values.ContainsKey("crf") || !value.UseBitrate && video.Values.ContainsKey("b:v"))
            {
                throw new FormatException("Additional options conflict with the selected quality mode.");
            }

            if (value.Metadata is null || value.MetadataValues is null)
            {
                throw new FormatException("Metadata configuration is missing.");
            }

            value.MetadataValues.Validate(true);
            value.MetadataInput?.Validate();
            if (video.Values.TryGetValue("x265-params", out var parameters) && parameters.Split(':').Any(p => p.StartsWith("bframes=", StringComparison.Ordinal)))
            {
                throw new FormatException("x265 parameters cannot override the B-frame control.");
            }

            if (!value.UseProjectOutput)
            {
                ValidateResolvedProfile(value, value.OutputColorSpace);
            }
        }

        internal static void ValidateGeometry(int? width, int? height, int? fpsNumerator, int? fpsDenominator)
        {
            if (width is < 1 or > 16384 || height is < 1 or > 16384)
            {
                throw new FormatException("Output dimensions must be between 1 and 16384 pixels per side.");
            }

            if (fpsNumerator is <= 0 || fpsDenominator is <= 0)
            {
                throw new FormatException("Frame rate must be positive.");
            }
        }

        internal static void ValidateOutputLuminance(double? white, double? peak)
        {
            if (white is double whiteNits && (!double.IsFinite(whiteNits) || whiteNits <= 0 || whiteNits > 10000)
                || peak is double peakNits && (!double.IsFinite(peakNits) || peakNits <= 0 || peakNits > 10000))
            {
                throw new FormatException("Invalid reference white or output peak.");
            }
        }

        internal static void ValidateResolvedProfile(WriterConfiguration value, string profile)
        {
            if (!value.VideoEnabled)
            {
                return;
            }

            _ = WriterFormatCatalog.DeliveryProfile(profile, "Unsupported effective output profile.");
            value.Metadata.Validate(profile == "hdr-bt2100-pq");
            if (EncoderControl.Modern(value.Codec) && profile.StartsWith("hdr-", StringComparison.Ordinal) && value.BitDepth != 10)
            {
                throw new FormatException("HDR AV1/VP9 requires 10-bit output; change bit depth explicitly.");
            }
        }
    }
}
