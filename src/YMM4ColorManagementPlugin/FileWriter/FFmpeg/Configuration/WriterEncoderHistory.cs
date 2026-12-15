
namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Configuration
{
    /// <summary>保存された設定値です。各呼び出しは独立したマップを返し、設定の保存は Settings の共有インスタンスが担当します。</summary>
    internal static class WriterEncoderHistory
    {
        internal static string Key(WriterConfiguration c) => BackendCatalog.Resolve(c).HistoryKey;

        internal static Dictionary<string, VideoEncoderSettings> Read(WriterVideoHistory history)
        {
            var entries = new Dictionary<string, VideoEncoderSettings>(StringComparer.Ordinal);
            foreach (var p in history.Encoders)
            {
                entries.Add(p.Key, Normalize(p.Key, p.Value));
            }

            foreach (var pair in entries)
            {
                if (pair.Value is null)
                {
                    throw new FormatException("Missing encoder history entry.");
                }

                var encoder = BackendCatalog.FromHistory(pair.Key);
                if (!encoder.Modes.Contains(pair.Value.RateControl))
                {
                    throw new FormatException("Invalid encoder history key or mode.");
                }

                if (!encoder.Speeds.Contains(pair.Value.Speed) || pair.Value.Modes is null)
                {
                    throw new FormatException("Invalid saved encoder speed/history.");
                }

                if (!WriterFormatCatalog.BitDepths.Contains(pair.Value.BitDepth)
                    || !WriterFormatCatalog.PixelFormats.Any(p => p.Token == pair.Value.PixelFormat))
                {
                    throw new FormatException("Invalid saved encoder format.");
                }

                if (!pair.Value.Modes.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(encoder.Modes))
                {
                    throw new FormatException("Saved encoder modes are incomplete.");
                }

                foreach (var mode in pair.Value.Modes)
                {
                    if (!encoder.Modes.Contains(mode.Key) || mode.Value is null)
                    {
                        throw new FormatException("Invalid saved rate control history.");
                    }

                    if (mode.Value.RememberedVbvBufferBits is <= 0 or > int.MaxValue)
                    {
                        throw new FormatException("Invalid remembered VBV buffer.");
                    }

                    var c = Select(new(), encoder) with
                    {
                        RateControl = mode.Key,
                        Speed = pair.Value.Speed,
                        GopFrames = pair.Value.GopFrames,
                        BFrames = pair.Value.BFrames,
                        Crf = mode.Value.Quality!.Value,
                        VideoBitrate = mode.Value.Bitrate,
                        MaximumVideoBitrate = mode.Value.MaximumBitrate,
                        VbvBufferBits = mode.Value.VbvBufferBits
                    };
                    EncoderControl.Validate(c);
                }
            }
            return entries;
        }
        internal static WriterConfiguration Select(WriterConfiguration c, string backend, string codec, string? av1Encoder = null) =>
            Select(c, BackendCatalog.Select(backend, codec, av1Encoder));

        internal static WriterConfiguration Select(WriterConfiguration c, EncoderDescriptor encoder) => c with
        {
            Codec = encoder.Codec,
            EncodingMode = encoder.IsHardware ? "hardware" : "software",
            HardwareEncoder = encoder.IsHardware ? encoder.Name : "",
            Av1SoftwareEncoder = encoder.SoftwareVariant
        };

        internal static WriterVideoHistory Remember(WriterVideoHistory history, WriterConfiguration c)
        {
            c.Validate();
            if (!c.VideoEnabled && history.Encoders.ContainsKey(Key(c)))
            {
                var copy = history.Copy();
                copy.LastByBackend[EncoderControl.Backend(c)] = Key(c);
                return copy;
            }
            history = new(Read(history), new(history.LastByBackend, StringComparer.Ordinal));
            var entries = history.Encoders;
            string backend = EncoderControl.Backend(c), key = Key(c), mode = EncoderControl.Mode(c);
            var modes = entries.TryGetValue(key, out var before) ? new Dictionary<string, RateControlSettings>(before.Modes, StringComparer.Ordinal) : Defaults(BackendCatalog.Resolve(c));
            // モードごとに検証済みの値だけを保存し、別モードの無効な入力を持ち込まない。
            var previous = modes[mode];
            modes[mode] = EncoderControl.IsBitrate(c) ? previous with
            {
                Bitrate = c.VideoBitrate,
                MaximumBitrate = mode == "vbr" ? c.MaximumVideoBitrate : previous.MaximumBitrate,
                VbvBufferBits = mode is "vbr" or "cbr" ? c.VbvBufferBits : null,
                RememberedVbvBufferBits = mode is "vbr" or "cbr" ? c.VbvBufferBits ?? previous.RememberedVbvBufferBits ?? previous.VbvBufferBits : previous.RememberedVbvBufferBits
            } : previous with
            {
                Quality = c.Crf
            };
            entries[key] = new(mode, EncoderControl.Speed(c), c.GopFrames, c.BFrames, c.BitDepth, c.PixelFormat, modes);
            history.LastByBackend[backend] = key;
            return history;
        }
        internal static WriterConfiguration Restore(WriterVideoHistory history, WriterConfiguration common, string backend, string codec, string? requestedMode = null, string? av1Encoder = null)
        {
            var entries = Read(history);
            var encoder = BackendCatalog.Select(backend, codec, av1Encoder);
            var c = Select(common, encoder);
            var entry = entries.TryGetValue(encoder.HistoryKey, out var found) ? found
                : new VideoEncoderSettings(encoder.DefaultMode, encoder.DefaultSpeed, null, null, 8, "yuv420", Defaults(encoder));
            string mode = requestedMode ?? entry.RateControl;
            if (!entry.Modes.TryGetValue(mode, out var values))
            {
                throw new FormatException("Rate control is unavailable for this encoder.");
            }

            return c with
            {
                RateControl = mode,
                Speed = entry.Speed,
                GopFrames = entry.GopFrames,
                BFrames = entry.BFrames,
                BitDepth = entry.BitDepth,
                PixelFormat = entry.PixelFormat,
                Crf = values.Quality!.Value,
                VideoBitrate = values.Bitrate,
                MaximumVideoBitrate = values.MaximumBitrate,
                VbvBufferBits = values.VbvBufferBits
            };
        }
        internal static string LastCodec(WriterVideoHistory history, string backend, string fallback = "libx264") => history.LastByBackend.TryGetValue(backend, out var key) ? key.Split('/')[1] : fallback;
        internal static WriterVideoHistory ReplaceTarget(WriterVideoHistory history, WriterVideoHistory presetHistory, WriterConfiguration preset)
        {
            var copy = history.Copy();
            string key = Key(preset);
            if (presetHistory.Encoders.Keys.Any(k => k != key))
            {
                throw new FormatException("Preset contains unrelated encoder history.");
            }

            copy.Encoders.Remove(key);
            if (presetHistory.Encoders.TryGetValue(key, out var value))
            {
                copy.Encoders.Add(key, value);
            }

            return Remember(copy, preset);
        }
        internal static WriterVideoHistory Target(WriterVideoHistory history, WriterConfiguration c)
        {
            var entries = Read(Remember(history, c));
            return new(new(StringComparer.Ordinal) { { Key(c), entries[Key(c)] } }, new(StringComparer.Ordinal) { { EncoderControl.Backend(c), Key(c) } });
        }
        private static VideoEncoderSettings Normalize(string key, VideoEncoderSettings value)
        {
            if (value is null)
            {
                throw new FormatException("Missing video encoder settings.");
            }

            var encoder = BackendCatalog.FromHistory(key);
            var modes = Defaults(encoder);
            foreach (var p in value.Modes ?? [])
            {
                modes[p.Key] = p.Value is { } v ? v with
                {
                    Quality = v.Quality ?? encoder.Quality.Default
                } : throw new FormatException("Missing rate control values.");
            }

            return value with
            {
                RateControl = value.RateControl == "" ? encoder.DefaultMode : value.RateControl,
                Speed = value.Speed == "" ? encoder.DefaultSpeed : value.Speed,
                Modes = modes
            };
        }
        private static Dictionary<string, RateControlSettings> Defaults(EncoderDescriptor encoder) =>
            encoder.Modes.ToDictionary(m => m, _ => new RateControlSettings(Quality: encoder.Quality.Default), StringComparer.Ordinal);
    }
}
