using System.Globalization;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Configuration.Commands
{
    /// <summary>コマンドの編集中の値を、GUI と同じ型付き設定に解決します。入力文字列をそのまま実行することはありません。</summary>
    internal static class WriterCommands
    {
        // 明示的に保存された libaom 設定を、エンコード条件を保ったまま編集できるようにする。
        internal static WriterConfiguration ForEditor(WriterConfiguration c)
        {
            if (c.CommandOnly || !EncoderControl.IsAom(c))
            {
                return c;
            }

            var text = FromSettings(c);
            return c with
            {
                CommandOnly = true,
                VideoCommand = text.Video,
                AudioCommand = text.Audio
            };
        }

        internal static string Join(IEnumerable<string> tokens) => string.Join(" ", tokens.Select(x => x.Any(char.IsWhiteSpace) ? "\"" + x + "\"" : x));
        private static string N(object value) => Convert.ToString(value, CultureInfo.InvariantCulture)!;
        private static string GeometryPart(int? value) => value is int number ? N(number) : "project";
        private static int? ReadGeometryPart(string value) => value == "project" ? null : Int(value);

        internal static (string Video, string Audio) FromSettings(WriterConfiguration c)
        {
            var v = new List<string>();
            var a = new List<string>();
            string format = WriterCommandFormatProjection.ContainerMuxer(c.Container);
            if (!c.VideoEnabled)
            {
                v.Add("-vn");
            }
            else
            {
                string encoder = WriterCommandFormatProjection.EncoderName(c);
                string pixel = WriterCommandFormatProjection.CommandPixel(c);
                v.AddRange(["-c:v", encoder, "-f", format, "-pix_fmt", "+" + pixel, "-color_range", c.Range == "full" ? "pc" : "tv", "--cm-speed", EncoderControl.Speed(c), "--cm-rate-control", EncoderControl.Mode(c)]);
                v.AddRange(EncoderControl.IsBitrate(c) ? ["-b:v", N(c.VideoBitrate)] : [c.EncodingMode == "software" ? "-crf" : encoder.EndsWith("_nvenc", StringComparison.Ordinal) ? "-cq" : encoder.EndsWith("_qsv", StringComparison.Ordinal) ? "-global_quality" : "--cm-qp", N(c.Crf)]);
                if (EncoderControl.Mode(c) == "vbr")
                {
                    v.AddRange(["-maxrate", N(c.MaximumVideoBitrate)]);
                }

                if (EncoderControl.Mode(c) is "vbr" or "cbr" && c.VbvBufferBits is { } buffer)
                {
                    v.AddRange(["-bufsize", N(buffer)]);
                }

                if (c.GopFrames is { } gop)
                {
                    v.AddRange(["-g", N(gop)]);
                }

                if (c.BFrames is { } bf)
                {
                    v.AddRange(["-bf", N(bf)]);
                }

                if (!c.UseProjectResolution)
                {
                    v.AddRange(["-s", $"{GeometryPart(c.OutputWidth)}x{GeometryPart(c.OutputHeight)}"]);
                }

                if (!c.UseProjectFrameRate)
                {
                    v.AddRange(["-r", $"{GeometryPart(c.OutputFpsNumerator)}/{GeometryPart(c.OutputFpsDenominator)}"]);
                }

                v.AddRange(["--cm-color-space", c.UseProjectOutput ? "project" : c.OutputColorSpace,
                    "--cm-reference-white", c.ReferenceWhiteNits is double white ? N(white) : "project",
                    "--cm-target-peak", c.TargetPeakNits is double peak ? N(peak) : "project",
                    "--cm-tone", c.OutputMapping.Tone.Method, "--cm-gamut", c.OutputMapping.Gamut.Method]);
                var mapping = c.OutputMapping;
                var tone = mapping.Tone;
                bool automatic = tone.Method == "clip" ? tone.Clip.Automatic : tone.Mobius.Automatic;
                v.AddRange(["--cm-output-auto", automatic ? "on" : "off"]);
                if (tone.Method == "mobius")
                {
                    v.AddRange(["--cm-input-peak", N(tone.Mobius.InputPeakNits)]);
                }

                if (!automatic)
                {
                    if (tone.Method == "clip")
                    {
                        v.AddRange(["--cm-clip-nits", N(tone.Clip.ClippingLuminanceNits)]);
                    }
                    else
                    {
                        static string MappingNumber(double? value) => value is double number ? N(number) : "auto";
                        v.AddRange(["--cm-output-peak", MappingNumber(tone.Mobius.TargetPeakNits),
                            "--cm-knee", MappingNumber(tone.Mobius.Knee), "--cm-exposure", MappingNumber(tone.Mobius.ExposureEv),
                            "--cm-highlight-saturation", MappingNumber(tone.Mobius.HighlightSaturation)]);
                    }
                }
                if (mapping.Gamut.Method == "luminance-soft")
                {
                    v.AddRange(["--cm-gamut-start", N(mapping.Gamut.SoftCompression.StartPercent)]);
                }

                if (c.Metadata.Mastering is { } m)
                {
                    v.AddRange(["--cm-mastering", string.Join(",", new[] { m.Red.X, m.Red.Y, m.Green.X, m.Green.Y, m.Blue.X, m.Blue.Y, m.White.X, m.White.Y, m.MinimumNits, m.MaximumNits }.Select(x => N(x)))]);
                }

                if (c.Metadata.MaxCll is { } cll)
                {
                    v.AddRange(["--cm-max-cll", $"{cll},{c.Metadata.MaxFall}"]);
                }

                v.AddRange(EncoderOptions.Tokenize(c.VideoOptions));
            }
            if (!c.AudioEnabled)
            {
                a.Add("-an");
            }
            else
            {
                a.AddRange(["-c:a",AudioControl.Encoder(c),"-f",format,"-ac",N(c.AudioChannels),"--cm-audio-rate",c.AudioRateControl,
                    "--cm-audio-hz",N(c.AudioSampleRate),"--cm-audio-compression",N(c.AudioCompressionLevel),"--cm-audio-dither",c.AudioDither]);
                if (c.AudioCodec != "pcm")
                {
                    a.AddRange(["--cm-audio-format", c.AudioSampleFormat]);
                }

                if (c.AudioCodec is "aac" or "opus")
                {
                    a.AddRange(["-b:a", N(c.AudioBitrate)]);
                }

                a.AddRange(EncoderOptions.Tokenize(c.AudioOptions));
            }
            (c.VideoEnabled ? v : a).AddRange(EncoderOptions.Tokenize(c.ContainerOptions));
            return (Join(v), Join(a));
        }

        // コマンドは今回有効な出力条件を表す。使用していない手動値は編集画面が保持する。
        internal static WriterConfiguration ResolveEditor(WriterConfiguration source)
        {
            var c = Resolve(source);
            var video = Pairs(source.VideoCommand, true);
            c = c with
            {
                OutputWidth = c.UseProjectResolution ? source.OutputWidth : c.OutputWidth,
                OutputHeight = c.UseProjectResolution ? source.OutputHeight : c.OutputHeight,
                OutputFpsNumerator = c.UseProjectFrameRate ? source.OutputFpsNumerator : c.OutputFpsNumerator,
                OutputFpsDenominator = c.UseProjectFrameRate ? source.OutputFpsDenominator : c.OutputFpsDenominator,
                OutputColorSpace = c.UseProjectOutput ? source.OutputColorSpace : c.OutputColorSpace,
                ReferenceWhiteNits = c.UseProjectOutput && !video.ContainsKey("cm-reference-white") ? source.ReferenceWhiteNits : c.ReferenceWhiteNits,
                TargetPeakNits = c.UseProjectOutput && !video.ContainsKey("cm-target-peak") ? source.TargetPeakNits : c.TargetPeakNits,
                OutputMapping = source.OutputMapping.WithSelected(c.OutputMapping),
                MetadataValues = c.Metadata.IsSet ? c.Metadata : source.MetadataValues,
                MetadataInput = c.Metadata.IsSet && c.Metadata != source.MetadataValues ? null : source.MetadataInput,
            };
            if (!c.VideoEnabled)
            {
                c = c with
                {
                    Codec = source.Codec,
                    EncodingMode = source.EncodingMode,
                    HardwareEncoder = source.HardwareEncoder,
                    Av1SoftwareEncoder = source.Av1SoftwareEncoder,
                    RateControl = source.RateControl,
                    Speed = source.Speed,
                    BitDepth = source.BitDepth,
                    PixelFormat = source.PixelFormat,
                    Range = source.Range,
                    GopFrames = source.GopFrames,
                    BFrames = source.BFrames,
                    Crf = source.Crf,
                    VideoBitrate = source.VideoBitrate,
                    MaximumVideoBitrate = source.MaximumVideoBitrate,
                    VbvBufferBits = source.VbvBufferBits,
                    UseProjectResolution = source.UseProjectResolution,
                    UseProjectFrameRate = source.UseProjectFrameRate,
                    UseProjectOutput = source.UseProjectOutput,
                    OutputColorSpace = source.OutputColorSpace,
                    ReferenceWhiteNits = source.ReferenceWhiteNits,
                    TargetPeakNits = source.TargetPeakNits,
                    OutputMapping = source.OutputMapping,
                    VideoOptions = source.VideoOptions,
                    Metadata = source.Metadata,
                    MetadataValues = source.MetadataValues,
                    MetadataInput = source.MetadataInput,
                };
            }

            if (!c.AudioEnabled)
            {
                c = c with
                {
                    AudioCodec = source.AudioCodec,
                    AudioRateControl = source.AudioRateControl,
                    AudioChannels = source.AudioChannels,
                    AudioBitrate = source.AudioBitrate,
                    AudioSampleRate = source.AudioSampleRate,
                    AudioSampleFormat = source.AudioSampleFormat,
                    AudioCompressionLevel = source.AudioCompressionLevel,
                    AudioDither = source.AudioDither,
                    AudioOptions = source.AudioOptions,
                };
            }

            return c;
        }

        internal static WriterConfiguration Resolve(WriterConfiguration source)
        {
            // コマンドで省略された項目には、GUI に残っている値に関係なく以下の既定値を使う。
            var c = new WriterConfiguration { FfmpegPath = source.FfmpegPath, CommandOnly = true, VideoCommand = source.VideoCommand, AudioCommand = source.AudioCommand };
            var video = Pairs(source.VideoCommand, true);
            var audio = Pairs(source.AudioCommand, false);
            c = c with
            {
                VideoEnabled = !video.ContainsKey("vn"),
                AudioEnabled = !audio.ContainsKey("an")
            };
            if (!c.VideoEnabled && video.Count != 1)
            {
                throw new FormatException("-vn cannot be combined with video settings.");
            }

            if (!c.AudioEnabled && audio.Count != 1)
            {
                throw new FormatException("-an cannot be combined with audio settings.");
            }

            string? vf = Take(video, "f"), af = Take(audio, "f");
            if (vf is not null && af is not null && WriterCommandFormatProjection.ContainerTokenFromMuxer(vf) != WriterCommandFormatProjection.ContainerTokenFromMuxer(af))
            {
                throw new FormatException("Video and audio container commands conflict.");
            }

            if ((vf ?? af) is { } format)
            {
                c = c with
                {
                    Container = WriterCommandFormatProjection.ContainerTokenFromMuxer(format)
                };
            }

            video.Remove("vn");
            audio.Remove("an");
            if (Take(video, "c:v") is { } codec)
            {
                var selected = WriterCommandFormatProjection.CommandEncoder(codec);
                c = c with
                {
                    Codec = selected.Codec,
                    PixelFormat = selected.PixelFormat ?? c.PixelFormat,
                    EncodingMode = selected.EncodingMode,
                    HardwareEncoder = selected.HardwareEncoder,
                    Av1SoftwareEncoder = selected.Av1SoftwareEncoder
                };
                if (EncoderControl.Modern(c.Codec))
                {
                    c = c with
                    {
                        Crf = EncoderControl.DefaultQuality(EncoderControl.Backend(c), c.Codec)
                    };
                }

                if (codec == "libx264rgb" && video.TryGetValue("pix_fmt", out var requested) && requested.TrimStart('+') != "rgb24")
                {
                    throw new FormatException("libx264rgb requires rgb24.");
                }
            }
            if (Take(video, "pix_fmt") is { } pixel)
            {
                var selection = WriterCommandFormatProjection.CommandPixel(pixel);
                var chroma = selection.PixelFormat;
                var depth = selection.BitDepth;
                c = c with
                {
                    PixelFormat = chroma,
                    BitDepth = depth
                };
                string exact = WriterCommandFormatProjection.CommandPixel(c);
                if (pixel.TrimStart('+') != exact)
                {
                    throw new FormatException("The selected encoder requires pixel format " + exact + ". Specify it explicitly.");
                }
            }
            if (c.Codec == "libx264" && c.PixelFormat == "rgb" && !EncoderOptions.Tokenize(source.VideoCommand).Contains("libx264rgb"))
            {
                throw new FormatException("RGB H.264 requires an explicit -c:v libx264rgb.");
            }

            if (Take(video, "color_range") is { } range)
            {
                c = c with
                {
                    Range = range switch
                    {
                        "pc" or "full" => "full",
                        "tv" or "limited" => "limited",
                        _ => throw new FormatException("Unsupported color range.")
                    }
                };
            }

            if (Take(video, "s") is { } size)
            {
                var p = size.Split('x');
                if (p.Length != 2)
                {
                    throw new FormatException("Use WIDTHxHEIGHT for -s.");
                }

                c = c with
                {
                    UseProjectResolution = false,
                    OutputWidth = ReadGeometryPart(p[0]),
                    OutputHeight = ReadGeometryPart(p[1])
                };
            }
            if (Take(video, "r") is { } fps)
            {
                var p = fps.Split('/');
                if (p.Length > 2)
                {
                    throw new FormatException("Use an integer or NUMERATOR/DENOMINATOR for -r.");
                }

                int? numerator = ReadGeometryPart(p[0]), denominator = p.Length == 2 ? ReadGeometryPart(p[1]) : 1;
                if (numerator is int n && denominator is int d)
                {
                    var frameRate = new RationalFrameRate(n, d);
                    numerator = frameRate.Numerator;
                    denominator = frameRate.Denominator;
                }

                c = c with
                {
                    UseProjectFrameRate = false,
                    OutputFpsNumerator = numerator,
                    OutputFpsDenominator = denominator
                };
            }
            string? speed = Take(video, "cm-speed"), preset = Take(video, "preset");
            if (speed is not null && preset is not null)
            {
                throw new FormatException("Specify --cm-speed or -preset, not both.");
            }

            if (preset is not null && c.EncodingMode != "software")
            {
                throw new FormatException("Use --cm-speed for hardware speed selection.");
            }

            c = c with
            {
                Speed = (speed ?? preset) is { } selectedSpeed ? selectedSpeed : EncoderControl.DefaultSpeed(EncoderControl.Backend(c), c.Codec, c.Av1SoftwareEncoder)
            };
            string? mode = Take(video, "cm-rate-control");
            var qualityKeys = new[] { "crf", "cq", "global_quality", "cm-qp", "b:v" }.Where(video.ContainsKey).ToArray();
            if (qualityKeys.Length > 1)
            {
                throw new FormatException("Specify only one video quality or bitrate option.");
            }

            if (qualityKeys.Length == 1)
            {
                string key = qualityKeys[0], value = Take(video, key)!;
                string expected = c.EncodingMode == "software" ? "crf" : c.HardwareEncoder.EndsWith("_nvenc", StringComparison.Ordinal) ? "cq" : c.HardwareEncoder.EndsWith("_qsv", StringComparison.Ordinal) ? "global_quality" : "cm-qp";
                if (key != "b:v" && key != expected)
                {
                    throw new FormatException("The selected backend requires -" + expected + " for quality.");
                }

                c = key == "b:v" ? c with
                {
                    VideoBitrate = EncoderOptions.Bitrate(value)
                } : c with
                {
                    Crf = EncoderOptions.Number(value, 0, EncoderControl.Modern(c.Codec) ? EncoderControl.Backend(c) == "amf" ? 255 : 63 : 51)
                };
            }
            c = c with
            {
                RateControl = mode ?? (qualityKeys.Contains("b:v") ? EncoderControl.Backend(c) == "software" ? "abr" : "vbr" : EncoderControl.DefaultMode(EncoderControl.Backend(c), c.Codec))
            };
            if (qualityKeys.Length > 0 && EncoderControl.IsBitrate(c) != (qualityKeys[0] == "b:v"))
            {
                throw new FormatException("Quality and bitrate options conflict with rate control.");
            }

            if (Take(video, "maxrate") is { } maximum)
            {
                if (EncoderControl.Mode(c) != "vbr" && !(EncoderControl.Mode(c) == "cbr" && EncoderOptions.Bitrate(maximum) == c.VideoBitrate))
                {
                    throw new FormatException("Maximum bitrate conflicts with rate control.");
                }

                c = c with
                {
                    MaximumVideoBitrate = EncoderOptions.Bitrate(maximum)
                };
            }
            if (Take(video, "bufsize") is { } vbv)
            {
                if (EncoderControl.Mode(c) is not "vbr" and not "cbr")
                {
                    throw new FormatException("VBV requires VBR or CBR.");
                }

                c = c with
                {
                    VbvBufferBits = long.TryParse(vbv, NumberStyles.None, CultureInfo.InvariantCulture, out var bits) && bits > 0 && bits <= int.MaxValue ? bits : throw new FormatException("VBV must be a positive 32-bit bit count.")
                };
            }
            if (Take(video, "g") is { } gop)
            {
                c = c with
                {
                    GopFrames = Int(gop)
                };
            }

            if (Take(video, "bf") is { } bf)
            {
                c = c with
                {
                    BFrames = Int(bf)
                };
            }

            if (Take(video, "cm-color-space") is { } space)
            {
                c = c with
                {
                    UseProjectOutput = space == "project",
                    OutputColorSpace = space == "project" ? "sdr-bt709" : space
                };
            }

            if (Take(video, "cm-reference-white") is { } white)
            {
                c = c with
                {
                    ReferenceWhiteNits = white == "project" ? null : EncoderOptions.Number(white, .00001, 10000)
                };
            }

            if (Take(video, "cm-target-peak") is { } peak)
            {
                c = c with
                {
                    TargetPeakNits = peak == "project" ? null : EncoderOptions.Number(peak, .00001, 10000)
                };
            }

            var mapping = new OutputMappingSettings();
            string tone = Take(video, "cm-tone") ?? "clip", gamut = Take(video, "cm-gamut") ?? "clip";
            string automatic = Take(video, "cm-output-auto") ?? "on";
            if (automatic is not "on" and not "off")
            {
                throw new FormatException("--cm-output-auto requires on or off.");
            }

            double? Parameter(string key, double fallback, double min, double max, bool allowed, bool allowAuto = false)
            {
                var text = Take(video, key);
                if (text is null)
                {
                    return fallback;
                }

                if (!allowed)
                {
                    throw new FormatException("Mapping parameter is not active: --" + key);
                }

                if (allowAuto && text == "auto")
                {
                    return null;
                }

                if (!double.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out double number) || !double.IsFinite(number) || number < min || number > max)
                {
                    throw new FormatException("Invalid output mapping parameter: --" + key);
                }

                return number;
            }
            bool mobius = tone == "mobius", manual = automatic == "off";
            mapping = mapping with
            {
                Tone = new()
                {
                    Method = tone,
                    Clip = new()
                    {
                        Automatic = automatic == "on",
                        ClippingLuminanceNits = Parameter("cm-clip-nits", 100, 0, 10000, !mobius && manual)!.Value
                    },
                    Mobius = new()
                    {
                        Automatic = automatic == "on",
                        InputPeakNits = Parameter("cm-input-peak", 1000, .001, 10000, mobius)!.Value,
                        TargetPeakNits = Parameter("cm-output-peak", 100, 0, 10000, mobius && manual, allowAuto: true),
                        Knee = Parameter("cm-knee", 50, 0, 10000, mobius && manual, allowAuto: true),
                        ExposureEv = Parameter("cm-exposure", 0, -16, 16, mobius && manual, allowAuto: true),
                        HighlightSaturation = Parameter("cm-highlight-saturation", 100, 0, 100, mobius && manual, allowAuto: true)
                    }
                },
                Gamut = new()
                {
                    Method = gamut,
                    SoftCompression = new()
                    {
                        StartPercent = Parameter("cm-gamut-start", SoftCompressionSettings.DefaultStartPercent, 0, 99, gamut == "luminance-soft")!.Value
                    }
                }
            };
            mapping.Validate();
            c = c with
            {
                OutputMapping = mapping
            };
            MasteringDisplay? mastering = null;
            int? cll = null, fall = null;
            if (Take(video, "cm-mastering") is { } md)
            {
                var p = md.Split(',');
                if (p.Length != 10)
                {
                    throw new FormatException("--cm-mastering requires Rx,Ry,Gx,Gy,Bx,By,Wx,Wy,minNits,maxNits.");
                }

                var n = p.Select(x => EncoderOptions.Number(x, 0, 10000)).ToArray();
                mastering = new(new(n[0], n[1]), new(n[2], n[3]), new(n[4], n[5]), new(n[6], n[7]), n[8], n[9]);
            }
            if (Take(video, "cm-max-cll") is { } light)
            {
                var p = light.Split(',');
                if (p.Length != 2)
                {
                    throw new FormatException("--cm-max-cll requires MaxCLL,MaxFALL.");
                }

                cll = Int(p[0]);
                fall = Int(p[1]);
            }
            c = c with
            {
                Metadata = new(mastering, cll, fall),
                MetadataValues = new(mastering, cll, fall)
            };
            string? audioEncoder = Take(audio, "c:a");
            if (audioEncoder is { } ac)
            {
                c = ac switch
                {
                    "aac" => c,
                    "libopus" => c with { AudioCodec = "opus", AudioRateControl = "vbr", AudioBitrate = 128000 },
                    "flac" => c with { AudioCodec = "flac", AudioSampleFormat = "s24" },
                    "pcm_s16le" => c with { AudioCodec = "pcm", AudioSampleFormat = "s16" },
                    "pcm_s24le" => c with { AudioCodec = "pcm", AudioSampleFormat = "s24" },
                    "pcm_f32le" => c with { AudioCodec = "pcm", AudioSampleFormat = "f32" },
                    _ => throw new FormatException("Unsupported audio encoder: " + ac),
                };
            }

            if (Take(audio, "b:a") is { } ab)
            {
                c = c with
                {
                    AudioBitrate = checked((int)EncoderOptions.Bitrate(ab))
                };
            }

            if (Take(audio, "ac") is { } channels)
            {
                c = c with
                {
                    AudioChannels = Int(channels)
                };
            }

            string? hz = Take(audio, "cm-audio-hz"), ar = Take(audio, "ar");
            if (hz is not null && ar is not null)
            {
                throw new FormatException("Duplicate audio sample rate.");
            }

            if ((hz ?? ar) is { } rate)
            {
                c = c with
                {
                    AudioSampleRate = Int(rate)
                };
            }

            if (Take(audio, "cm-audio-rate") is { } amode)
            {
                c = c with
                {
                    AudioRateControl = amode
                };
            }

            if (Take(audio, "cm-audio-format") is { } sample)
            {
                if (audioEncoder?.StartsWith("pcm_", StringComparison.Ordinal) == true)
                {
                    throw new FormatException("PCM encoder already specifies the sample format; do not duplicate it.");
                }

                c = c with
                {
                    AudioSampleFormat = sample
                };
            }
            if (Take(audio, "cm-audio-compression") is { } compression)
            {
                c = c with
                {
                    AudioCompressionLevel = Int(compression)
                };
            }

            if (Take(audio, "cm-audio-dither") is { } dither)
            {
                c = c with
                {
                    AudioDither = dither
                };
            }

            return Additional(c, Format(video), Format(audio)) with
            {
                CommandOnly = true,
                VideoCommand = source.VideoCommand,
                AudioCommand = source.AudioCommand
            };
        }

        internal static WriterConfiguration Additional(WriterConfiguration c, string video, string audio)
        {
            var v = Pairs(video, true);
            var a = Pairs(audio, false);
            string? vm = Take(v, "movflags"), am = Take(a, "movflags");
            if (vm is not null && am is not null)
            {
                throw new FormatException("Specify container flags in only one command.");
            }

            string vo = Format(v), ao = Format(a), co = (vm ?? am) is { } flags ? "-movflags " + flags : "";
            var vp = EncoderOptions.Parse(vo, OptionStream.Video, c.Codec == "libx265");
            var ap = EncoderOptions.Parse(ao, OptionStream.Audio, false);
            if (vp.Values.Keys.Any(x => x is "crf" or "b:v" or "preset") || ap.Values.ContainsKey("b:a")
                || (vp.Values.Keys.Any(x => x is "g" or "bf") || vp.Values.TryGetValue("x265-params", out var xp) && xp.Split(':').Any(p => p.StartsWith("bframes=", StringComparison.Ordinal))))
            {
                throw new FormatException("Command additions cannot override GUI settings. Select Commands only to specify these options.");
            }

            _ = EncoderOptions.Parse(co, OptionStream.Container, false);
            return c with
            {
                VideoOptions = vo,
                AudioOptions = ao,
                ContainerOptions = co
            };
        }
        internal static (string Video, string Audio) Additions(WriterConfiguration c)
            => (string.Join(" ", new[] { c.VideoOptions, c.VideoEnabled ? c.ContainerOptions : "" }.Where(x => x.Length > 0)), string.Join(" ", new[] { c.AudioOptions, !c.VideoEnabled ? c.ContainerOptions : "" }.Where(x => x.Length > 0)));
        internal static WriterConfiguration WithoutMetadata(WriterConfiguration c)
        {
            // 次の出力への適用を切り、編集欄の値と入力文字列をそのまま保持する。
            var clean = c with
            {
                Metadata = new(),
                MetadataValues = c.MetadataValues.IsSet ? c.MetadataValues : c.Metadata
            };
            if (!c.CommandOnly)
            {
                return clean;
            }

            var values = Pairs(c.VideoCommand, true);
            values.Remove("cm-mastering");
            values.Remove("cm-max-cll");
            // -vn は値を取らないフラグなので、コマンドに戻すときも値を付けない。
            return Resolve(clean with
            {
                VideoCommand = values.Count == 1 && values.ContainsKey("vn") ? "-vn" : Format(values)
            })
                with
            {
                OutputMapping = clean.OutputMapping,
                MetadataValues = clean.MetadataValues,
                MetadataInput = clean.MetadataInput
            };
        }
        private static int Int(string value) => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : throw new FormatException("Expected a positive integer: " + value);
        private static string? Take(Dictionary<string, string> values, string key) => values.Remove(key, out var value) ? value : null;
        private static string Format(Dictionary<string, string> values) => Join(values.SelectMany(x => new[] { x.Key.StartsWith("cm-", StringComparison.Ordinal) ? "--" + x.Key : "-" + x.Key, x.Value }));
        private static Dictionary<string, string> Pairs(string text, bool video)
        {
            var tokens = EncoderOptions.Tokenize(text);
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 0; i < tokens.Count; i++)
            {
                string raw = tokens[i];
                if (!raw.StartsWith('-'))
                {
                    throw new FormatException("Expected an option: " + raw);
                }

                string key = raw switch
                {
                    "-g:v" or "-g:v:0" => "g",
                    "-bf:v" or "-bf:v:0" => "bf",
                    "-vcodec" or "-c:v:0" => "c:v",
                    "-acodec" or "-c:a:0" => "c:a",
                    "-crf:v" or "-crf:v:0" => "crf",
                    "-b:v:0" or "-vb" => "b:v",
                    "-b:a:0" or "-ab" => "b:a",
                    "-preset:v" or "-preset:v:0" => "preset",
                    "-x265-params:v" or "-x265-params:v:0" => "x265-params",
                    _ => raw.StartsWith("--cm-", StringComparison.Ordinal) ? raw[2..] : raw[1..]
                };
                if (key is "vn" or "an")
                {
                    if ((key == "vn") != video)
                    {
                        throw new FormatException("Stream disable option belongs in the other command.");
                    }

                    if (!values.TryAdd(key, ""))
                    {
                        throw new FormatException("Duplicate option: " + raw);
                    }

                    continue;
                }
                if (++i == tokens.Count)
                {
                    throw new FormatException("Missing value: " + raw);
                }

                if (!values.TryAdd(key, tokens[i]))
                {
                    throw new FormatException("Duplicate option: " + raw);
                }
            }
            return values;
        }
    }
}
