using Newtonsoft.Json;
using System.Diagnostics;
using System.Runtime.Serialization;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Settings
{
    [JsonObject(MemberSerialization.OptIn)]
    public sealed class FFmpegVideoFileWriterSettings : SettingsBase<FFmpegVideoFileWriterSettings>
    {
        private readonly object gate = new();
        private WriterSavedSnapshot saved = new();
        private bool hasSavedSettings;
        private bool amfBFrameRecoveryPending;
        private readonly AsyncLocal<WriterSavedSnapshot?> serializing = new();
        private WriterSavedSnapshot SavedValues => serializing.Value ?? saved;
        [JsonProperty("Options")]
        private FFmpegWriterOptions Options
        {
            get => SavedValues.Options; set => saved = saved with { Options = value };
        }
        [JsonProperty("VideoEncoders")]
        private Dictionary<string, VideoEncoderSettings> VideoEncoders
        {
            get => SavedValues.Video.Encoders; set => saved = saved with { Video = new(value, saved.Video.LastByBackend) };
        }
        [JsonProperty("AudioEncoders")]
        private Dictionary<string, AudioEncoderSettings> AudioEncoders
        {
            get => SavedValues.Audio.Encoders; set => saved = saved with { Audio = new(value, saved.Audio.LastByContainer) };
        }
        [JsonProperty("LastVideoEncoderByBackend")]
        private Dictionary<string, string> LastVideoEncoderByBackend
        {
            get => SavedValues.Video.LastByBackend; set => saved = saved with { Video = saved.Video with { LastByBackend = value } };
        }
        [JsonProperty("LastAudioEncoderByContainer")]
        private Dictionary<string, string> LastAudioEncoderByContainer
        {
            get => SavedValues.Audio.LastByContainer; set => saved = saved with { Audio = saved.Audio with { LastByContainer = value } };
        }
        [JsonProperty("Presets")]
        private Dictionary<string, FFmpegWriterPreset> Presets
        {
            get => SavedValues.Presets; set => saved = saved with { Presets = value };
        }
        [JsonIgnore] public override SettingsCategory Category => SettingsCategory.None;
        [JsonIgnore] public override string Name => Localization.WriterResources.Get("PluginName");
        [JsonIgnore] public override bool HasSettingView => false;
        [JsonIgnore] public override object SettingView => throw new NotSupportedException("Use the video output configuration view.");
        [JsonIgnore]
        internal long Generation
        {
            get; private set;
        }
        [JsonIgnore]
        internal WriterVideoHistory History
        {
            get
            {
                lock (gate)
                {
                    return saved.Video.Copy();
                }
            }
        }
        [JsonIgnore]
        internal WriterAudioHistoryValues AudioHistory
        {
            get
            {
                lock (gate)
                {
                    return saved.Audio.Copy();
                }
            }
        }
        [JsonIgnore]
        internal string[] PresetNames
        {
            get
            {
                lock (gate)
                {
                    return saved.Presets.Keys.ToArray();
                }
            }
        }
        [OnSerializing]
        private void CaptureSavedValues(StreamingContext _)
        {
            lock (gate)
            {
                serializing.Value = saved;
            }
        }
        [OnSerialized] private void ReleaseSavedValues(StreamingContext _) => serializing.Value = null;
        [OnDeserialized] private void MarkSettingsLoaded(StreamingContext _) => hasSavedSettings = true;

        public override void Initialize()
        {
            lock (gate)
            {
                var video = saved.Video.Encoders ?? new(StringComparer.Ordinal);
                var audio = saved.Audio.Encoders ?? new(StringComparer.Ordinal);
                string amfKey = AmfEncoderSpecs.H264.HistoryKey;
                amfBFrameRecoveryPending = false;
                if (video.TryGetValue(amfKey, out var amf) && HasLegacyBFrames(amf))
                {
                    video[amfKey] = amf with { BFrames = null };
                    amfBFrameRecoveryPending = true;
                }

                foreach (var key in video.Keys.ToArray())
                {
                    try
                    {
                        video[key] = WriterEncoderHistory.Read(new(new(StringComparer.Ordinal) { { key, video[key] } }, new()))[key];
                    }
                    catch (Exception e) { video.Remove(key); Recovery("video history " + key, e); }
                }

                foreach (var key in audio.Keys.ToArray())
                {
                    try
                    {
                        audio[key] = WriterAudioHistory.Read(new(new(StringComparer.Ordinal) { { key, audio[key] } }, new()))[key];
                    }
                    catch (Exception e) { audio.Remove(key); Recovery("audio history " + key, e); }
                }

                var lastVideo = saved.Video.LastByBackend ?? new(StringComparer.Ordinal);
                foreach (var key in lastVideo.Keys.ToArray())
                {
                    if (!video.ContainsKey(lastVideo[key] ?? "") || !lastVideo[key].StartsWith(key + "/", StringComparison.Ordinal))
                    {
                        lastVideo.Remove(key);
                        Recovery("last video selection", new FormatException("Invalid encoder selection."));
                    }
                }

                var lastAudio = saved.Audio.LastByContainer ?? new(StringComparer.Ordinal);
                foreach (var key in lastAudio.Keys.ToArray())
                {
                    if (key is not "mp4" and not "mkv" || !audio.ContainsKey(lastAudio[key] ?? "") || key == "mp4" && lastAudio[key] != "aac")
                    {
                        lastAudio.Remove(key);
                        Recovery("last audio selection", new FormatException("Invalid audio selection."));
                    }
                }

                saved = saved with
                {
                    Video = new(video, lastVideo),
                    Audio = new(audio, lastAudio),
                    Presets = saved.Presets ?? new(StringComparer.Ordinal)
                };
                try
                {
                    if (amfBFrameRecoveryPending && saved.Options.VideoEncoder == amfKey)
                    {
                        saved = saved with { Options = RecoverBFrameCommand(saved.Options) };
                    }

                    _ = WriterSettingsProjection.Restore(saved.Options, saved.Video, saved.Audio);
                }
                catch (Exception e) { saved = saved with { Options = new() }; Recovery("options", e); }
                foreach (var key in saved.Presets.Keys.ToArray())
                {
                    try
                    {
                        var preset = saved.Presets[key];
                        if (preset.Options.VideoEncoder == amfKey && HasLegacyBFrames(preset.VideoEncoder))
                        {
                            preset = preset with
                            {
                                VideoEncoder = preset.VideoEncoder with { BFrames = null },
                                Options = RecoverBFrameCommand(preset.Options)
                            };
                            amfBFrameRecoveryPending = true;
                        }

                        saved.Presets[key] = ValidatePreset(preset);
                    }
                    catch (Exception e) { saved.Presets.Remove(key); Recovery("preset " + key, e); }
                }

                Generation = 0;
            }
        }
        internal bool TakeAmfBFrameRecoveryNotice()
        {
            lock (gate)
            {
                bool pending = amfBFrameRecoveryPending;
                amfBFrameRecoveryPending = false;
                return pending;
            }
        }

        // 旧版が許可した範囲だけを自動に戻す。履歴とコマンドをそろえてから通常の検証を通す。
        private static bool HasLegacyBFrames(VideoEncoderSettings value)
            => AmfEncoderSpecs.H264.BFrames.RecoverAsAutomatic(value?.BFrames);

        private static FFmpegWriterOptions RecoverBFrameCommand(FFmpegWriterOptions options)
            => options.VideoEnabled && options.Commands.Mode == "Commands"
                ? options with { Commands = options.Commands with { Video = WriterCommands.WithoutBFrames(options.Commands.Video) } }
                : options;

        private static void Recovery(string owner, Exception error)
        {
            try
            {
                Log.Default.Write("FFmpeg Writer invalid " + owner + " was reset to defaults.", error);
            }
            catch (Exception logError) { Debug.WriteLine(logError); }
        }
        internal WriterConfiguration Read() => Read(out _);
        internal WriterConfiguration Read(out bool needsInitialEncoder)
        {
            lock (gate)
            {
                needsInitialEncoder = !hasSavedSettings;
                return WriterSettingsProjection.Restore(WriterSettingsProjection.Copy(saved.Options), saved.Video, saved.Audio);
            }
        }
        internal long Store(WriterConfiguration configuration, long? expectedGeneration = null, WriterVideoHistory? history = null, WriterAudioHistoryValues? audioHistory = null)
        {
            configuration.Validate();
            WriterConfigurationValidator.ValidateCombination(configuration);
            WriterHdrMetadataSettings.Capture(configuration).Validate();
            long generation;
            lock (gate)
            {
                RequireGeneration(expectedGeneration);
                var video = WriterEncoderHistory.Remember(history ?? saved.Video, configuration);
                var audio = WriterAudioHistory.Remember(audioHistory ?? saved.Audio, configuration);
                var options = WriterSettingsProjection.Copy(WriterSettingsProjection.Capture(configuration));
                var cleaned = WriterCommands.WithoutMetadata(configuration);
                options = options with
                {
                    Commands = options.Commands with
                    {
                        Video = configuration.CommandOnly ? cleaned.VideoCommand : "",
                        Audio = configuration.CommandOnly ? cleaned.AudioCommand : ""
                    }
                };
                // 通常の再表示ではメタデータの適用をオフに戻し、手動値と入力文字列を保持する。
                options = options with
                {
                    HdrMetadata = options.HdrMetadata with
                    {
                        Mastering = options.HdrMetadata.Mastering with
                        {
                            Enabled = false
                        },
                        ContentLight = options.HdrMetadata.ContentLight with
                        {
                            Enabled = false
                        }
                    }
                };
                _ = WriterSettingsProjection.Restore(options, video, audio);
                saved = saved with
                {
                    Options = options,
                    Video = video,
                    Audio = audio
                };
                hasSavedSettings = true;
                generation = ++Generation;
            }
            Save();
            return generation;
        }
        private void RequireGeneration(long? expected)
        {
            if (expected is { } value && value != Generation)
            {
                throw new InvalidOperationException("This settings view is stale. Reopen the output settings.");
            }
        }
        internal (WriterConfiguration Configuration, WriterVideoHistory History) ReadPreset(string name)
        {
            lock (gate)
            {
                var p = saved.Presets[name];
                var video = PresetVideo(p);
                return (WriterSettingsProjection.Restore(WriterSettingsProjection.Copy(p.Options), video, PresetAudio(p)), video.Copy());
            }
        }
        internal WriterAudioHistoryValues ReadPresetAudioHistory(string name)
        {
            lock (gate)
            {
                return PresetAudio(saved.Presets[name]).Copy();
            }
        }
        internal long AddPreset(string name, WriterConfiguration configuration, long? expectedGeneration = null, WriterVideoHistory? history = null, WriterAudioHistoryValues? audioHistory = null)
        {
            configuration.Validate();
            WriterConfigurationValidator.ValidateCombination(configuration);
            WriterHdrMetadataSettings.Capture(configuration).Validate();
            long generation;
            lock (gate)
            {
                RequireGeneration(expectedGeneration);
                if (name.Length is < 1 or > 80)
                {
                    throw new FormatException("Preset name must contain 1 to 80 characters.");
                }

                var video = WriterEncoderHistory.Target(history ?? saved.Video, configuration);
                var audio = WriterAudioHistory.Target(audioHistory ?? saved.Audio, configuration);
                var p = new FFmpegWriterPreset(WriterSettingsProjection.Copy(WriterSettingsProjection.Capture(configuration)), video.Encoders[WriterEncoderHistory.Key(configuration)], audio.Encoders[configuration.AudioCodec]);
                ValidatePreset(p);
                var presets = new Dictionary<string, FFmpegWriterPreset>(saved.Presets, StringComparer.Ordinal);
                presets.Add(name, p);
                saved = saved with
                {
                    Presets = presets
                };
                generation = ++Generation;
            }
            Save();
            return generation;
        }
        internal long DeletePreset(string name, long? expectedGeneration = null)
        {
            long generation;
            lock (gate)
            {
                RequireGeneration(expectedGeneration);
                var presets = new Dictionary<string, FFmpegWriterPreset>(saved.Presets, StringComparer.Ordinal);
                presets.Remove(name);
                saved = saved with
                {
                    Presets = presets
                };
                generation = ++Generation;
            }
            Save();
            return generation;
        }
        private static WriterVideoHistory PresetVideo(FFmpegWriterPreset p) => new(new(StringComparer.Ordinal) { { p.Options.VideoEncoder, p.VideoEncoder } }, new());
        private static WriterAudioHistoryValues PresetAudio(FFmpegWriterPreset p) => new(new(StringComparer.Ordinal) { { p.Options.AudioEncoder, p.AudioEncoder } }, new());
        private static FFmpegWriterPreset ValidatePreset(FFmpegWriterPreset p)
        {
            if (p is null || p.Options is null)
            {
                throw new FormatException("Missing preset.");
            }

            var v = PresetVideo(p);
            var a = PresetAudio(p);
            v = new(WriterEncoderHistory.Read(v), v.LastByBackend);
            a = new(WriterAudioHistory.Read(a), a.LastByContainer);
            _ = WriterSettingsProjection.Restore(p.Options, v, a);
            return p with
            {
                VideoEncoder = v.Encoders[p.Options.VideoEncoder],
                AudioEncoder = a.Encoders[p.Options.AudioEncoder]
            };
        }
    }
    internal sealed record WriterSavedSnapshot
    {
        internal FFmpegWriterOptions Options { get; init; } = new();
        internal WriterVideoHistory Video { get; init; } = WriterVideoHistory.Empty;
        internal WriterAudioHistoryValues Audio { get; init; } = WriterAudioHistoryValues.Empty;
        internal Dictionary<string, FFmpegWriterPreset> Presets { get; init; } = new(StringComparer.Ordinal);
    }
}
