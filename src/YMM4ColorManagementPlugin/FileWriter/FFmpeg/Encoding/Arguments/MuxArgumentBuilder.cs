using System.Globalization;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Arguments
{
    internal static class MuxArgumentBuilder
    {
        internal static IReadOnlyList<string> Prepared(WriterConfiguration c, ResolvedOutputTarget target,
            OutputFinalizationPlan finalization, RationalFrameRate? rate,
            ResolvedAudioEncodingPlan? audio, ResolvedAudioSpan? span, string? videoPath, string? audioPath, string output)
        {
            static string N(long n) => n.ToString(CultureInfo.InvariantCulture);
            var args = new List<string> { "-hide_banner", "-loglevel", "warning", "-nostdin", "-n" };
            if (c.VideoEnabled)
            {
                args.AddRange(["-i", videoPath ?? throw new ArgumentNullException(nameof(videoPath))]);
            }

            if (audio is not null)
            {
                args.AddRange(["-f", "f32le", "-ar", N(audio.InputHz), "-ac", "2", "-i", audioPath ?? throw new ArgumentNullException(nameof(audioPath))]);
            }
            // 既に符号化された映像は再エンコードせずコピーする。音声は必要な長さに調整して符号化する。
            if (c.VideoEnabled)
            {
                args.AddRange(["-map", "0:v:0", "-c:v", "copy"]);
                if (finalization.CopyFilter is { } filter)
                {
                    args.AddRange(["-bsf:v", filter]);
                }
            }
            else
            {
                args.Add("-vn");
            }

            if (audio is not null)
            {
                long count = span?.OutputSamples ?? throw new ArgumentNullException(nameof(span));
                args.AddRange(["-map", c.VideoEnabled ? "1:a:0" : "0:a:0", "-af", AudioFilter(audio, span!), "-c:a", audio.Encoder]);
                if (audio.Codec is "aac" or "opus")
                {
                    args.AddRange(["-b:a", N(audio.Bitrate)]);
                }

                switch (audio.Codec)
                {
                    case "aac":
                        args.AddRange(["-profile:a", "aac_low"]);
                        foreach (var option in EncoderOptions.Parse(c.AudioOptions, OptionStream.Audio, false).Values.Where(x => x.Key is "aac_coder" or "cutoff"))
                        {
                            args.AddRange(["-" + option.Key, option.Value]);
                        }

                        break;
                    case "opus":
                        args.AddRange(["-vbr", audio.RateControl switch { "cbr" => "off", "cvbr" => "constrained", _ => "on" }, "-application", "audio", "-frame_duration", "20", "-compression_level", "10"]);
                        break;
                    case "flac":
                        args.AddRange(["-sample_fmt", audio.SignificantBits == 24 ? "s32" : "s16", "-bits_per_raw_sample", N(audio.SignificantBits), "-compression_level", N(audio.CompressionLevel)]);
                        break;
                }
            }
            else
            {
                args.Add("-an");
            }

            if (target.Container.Token == "mp4")
            {
                AppendMp4Options(args, rate, audio?.OutputHz, finalization.FastStart == FastStartStage.Mux);
            }
            args.AddRange(["-f", target.Container.Muxer, output]);
            return args.AsReadOnly();
        }

        // 音声がない MP4 も従来の最終多重化と同じ時刻単位にそろえる。
        internal static void AppendMp4Options(List<string> args, RationalFrameRate? rate, int? audioHz, bool fastStart)
        {
            if (rate is { } videoRate)
            {
                args.AddRange(["-video_track_timescale", videoRate.Numerator.ToString(CultureInfo.InvariantCulture)]);
            }

            args.AddRange(["-movie_timescale", (audioHz ?? 48000).ToString(CultureInfo.InvariantCulture)]);
            string flags = (rate.HasValue ? "+write_colr" : "") + (fastStart ? "+faststart" : "");
            if (flags.Length > 0)
            {
                args.AddRange(["-movflags", flags]);
            }
        }

        private static string AudioFilter(ResolvedAudioEncodingPlan audio, ResolvedAudioSpan span)
        {
            static string N(long n) => n.ToString(CultureInfo.InvariantCulture);
            var filter = $"atrim=end_sample={N(span.InputSamples)},apad=whole_len={N(checked(span.InputSamples + 512))},";
            if (audio.Channels == 1)
            {
                filter += "pan=mono|c0=0.5*c0+0.5*c1,";
            }

            string format = audio.SampleFormat switch
            {
                "s16" => "s16",
                "s24" => "s32",
                _ => "flt"
            };
            string dither = audio.Dither == "tpdf" ? "triangular" : "0";
            filter += $"aresample={audio.OutputHz}:osf={format}:output_sample_bits={audio.SignificantBits}:dither_method={dither},apad,atrim=end_sample={N(span.OutputSamples)}";
            return filter;
        }

        internal static IReadOnlyList<string> AudioOnly(WriterConfiguration configuration, WriterMedia media, ResolvedOutputTarget outputTarget, long samples, string input, string output)
        {
            if (configuration.VideoEnabled || !configuration.AudioEnabled || samples < 1)
            {
                throw new ArgumentException("Expected nonempty audio-only output.");
            }

            var audio = AudioEncodingPlanResolver.Resolve(configuration, media);
            return Prepared(configuration, outputTarget, OutputFinalizationPlan.ForAudioOnly(outputTarget), null, audio,
                ResolvedAudioSpan.Create(audio, media, 0, samples, false), null, input, output);
        }

        internal static IReadOnlyList<string> Build(ResolvedEncodingPlan plan, long frames, long audioSamples, string videoPath, string audioPath, string muxPath, out long targetSamples)
        {
            if (frames < 1 || audioSamples < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(frames));
            }

            var audio = plan.Configuration.AudioEnabled ? AudioEncodingPlanResolver.Resolve(plan.Configuration, plan.Media) : null;
            var span = audio is null ? null : ResolvedAudioSpan.Create(audio, plan.Media, frames, audioSamples, true);
            targetSamples = span?.OutputSamples ?? 0;
            return Prepared(plan.Configuration, plan.OutputTarget, plan.Finalization, plan.OutputRate, audio, span,
                videoPath, audioPath, muxPath);
        }
    }
}
