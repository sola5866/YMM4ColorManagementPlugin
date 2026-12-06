
namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Configuration
{
    /// <summary>コーデックごとの音声設定履歴です。設定側が保存世代を管理し、編集中の入力は画面側が保持します。</summary>
    internal static class WriterAudioHistory
    {
        internal static Dictionary<string, AudioEncoderSettings> Read(WriterAudioHistoryValues history)
        {
            var entries = history.Encoders.ToDictionary(p => p.Key, p => p.Value is { } v ? v with { RateControl = v.RateControl == "" ? p.Key == "opus" ? "vbr" : p.Key is "flac" or "pcm" ? "lossless" : "abr" : v.RateControl, SampleFormat = v.SampleFormat == "" ? p.Key == "flac" ? "s24" : "f32" : v.SampleFormat, Bitrates = v.Bitrates ?? new() } : throw new FormatException("Missing audio history entry."), StringComparer.Ordinal);
            foreach (var pair in entries)
            {
                var m = pair.Value ?? throw new FormatException("Missing audio history entry.");
                var c = Apply(new()
                {
                    Container = "mkv"
                }, pair.Key, m);
                AudioControl.Validate(c);
                if (m.Bitrates is null)
                {
                    throw new FormatException("Missing audio rate history.");
                }

                foreach (var rate in m.Bitrates)
                {
                    var key = rate.Key.Split('/');
                    if (key.Length != 2 || !int.TryParse(key[1], out int channels))
                    {
                        throw new FormatException("Invalid audio rate history key.");
                    }

                    AudioControl.Validate(c with
                    {
                        AudioRateControl = key[0],
                        AudioChannels = channels,
                        AudioBitrate = rate.Value
                    });
                }
            }
            return entries;
        }
        internal static WriterAudioHistoryValues Remember(WriterAudioHistoryValues history, WriterConfiguration c)
        {
            if (!c.AudioEnabled && history.Encoders.ContainsKey(c.AudioCodec))
            {
                var copy = history.Copy();
                if (c.Container != "mp4" || c.AudioCodec == "aac")
                {
                    copy.LastByContainer[c.Container] = c.AudioCodec;
                }

                return copy;
            }
            AudioControl.Validate(c with
            {
                AudioEnabled = true,
                Container = "mkv"
            });
            history = new(Read(history), new(history.LastByContainer, StringComparer.Ordinal));
            var entries = history.Encoders;
            var rates = entries.TryGetValue(c.AudioCodec, out var old) ? new Dictionary<string, int>(old.Bitrates, StringComparer.Ordinal) : new(StringComparer.Ordinal);
            rates[c.AudioRateControl + "/" + c.AudioChannels] = c.AudioBitrate;
            entries[c.AudioCodec] = new(c.AudioRateControl, c.AudioChannels, c.AudioSampleRate, c.AudioSampleFormat, c.AudioCompressionLevel, c.AudioDither, c.AudioOptions, rates);
            if (c.Container != "mp4" || c.AudioCodec == "aac")
            {
                history.LastByContainer[c.Container] = c.AudioCodec;
            }

            return history;
        }
        internal static WriterConfiguration Restore(WriterAudioHistoryValues history, WriterConfiguration common, string codec, string? mode = null, int? channels = null)
        {
            var entries = Read(history);
            var memory = entries.GetValueOrDefault(codec) ?? new AudioEncoderSettings(codec == "opus" ? "vbr" : codec is "flac" or "pcm" ? "lossless" : "abr", 2, 0, codec == "flac" ? "s24" : "f32", WriterConfiguration.DefaultAudioCompressionLevel, "auto", "", new());
            var c = Apply(common, codec, memory);
            mode ??= memory.RateControl;
            channels ??= memory.Channels;
            int bitrate = memory.Bitrates.GetValueOrDefault(mode + "/" + channels, DefaultBitrate(codec, channels.Value));
            return c with
            {
                AudioRateControl = mode,
                AudioChannels = channels.Value,
                AudioBitrate = bitrate
            };
        }
        internal static string LastCodec(WriterAudioHistoryValues history, string container) => container == "mp4" ? "aac" : history.LastByContainer.GetValueOrDefault(container, "aac");
        internal static int DefaultBitrate(string codec, int channels)
            => codec == "opus" ? channels == 1 ? 64000 : 128000 : channels == 1 ? 96000 : 192000;

        private static WriterConfiguration Apply(WriterConfiguration c, string codec, AudioEncoderSettings m) => c with
        {
            AudioCodec = codec,
            AudioRateControl = m.RateControl,
            AudioChannels = m.Channels,
            AudioSampleRate = m.SampleRate,
            AudioSampleFormat = m.SampleFormat,
            AudioCompressionLevel = m.CompressionLevel,
            AudioDither = m.Dither,
            AudioOptions = m.AdditionalArguments,
            AudioBitrate = m.Bitrates?.GetValueOrDefault(m.RateControl + "/" + m.Channels, DefaultBitrate(codec, m.Channels)) ?? 192000
        };
        internal static WriterAudioHistoryValues Target(WriterAudioHistoryValues history, WriterConfiguration c)
        {
            var entries = Read(Remember(history, c));
            return new(new(StringComparer.Ordinal) { { c.AudioCodec, entries[c.AudioCodec] } }, new(StringComparer.Ordinal) { { c.Container, c.AudioCodec } });
        }
        internal static WriterAudioHistoryValues ReplaceTarget(WriterAudioHistoryValues history, WriterAudioHistoryValues selected, WriterConfiguration c)
        {
            var copy = history.Copy();
            if (selected.Encoders.Keys.Any(k => k != c.AudioCodec))
            {
                throw new FormatException("Preset contains unrelated audio history.");
            }

            copy.Encoders.Remove(c.AudioCodec);
            if (selected.Encoders.TryGetValue(c.AudioCodec, out var value))
            {
                copy.Encoders.Add(c.AudioCodec, value);
            }

            return Remember(copy, c);
        }
    }
}
