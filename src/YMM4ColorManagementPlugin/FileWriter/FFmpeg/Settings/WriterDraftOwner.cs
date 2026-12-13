using System.Windows;
using System.Windows.Controls;
using YukkuriMovieMaker.Project;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Settings
{
    internal sealed record WriterEditorCallbacks(Func<WriterConfiguration, WriterEditorOutput> Resolve, Func<WriterPreviewRequest, WriterCommandPreview> BuildPreview, Func<WriterConfiguration, string, bool> EncoderAvailable, Action<WriterConfiguration, string> ValidateBinary,
        Func<(string Profile, double White, double? Peak)?>? ReadProjectColor = null);

    // どちらのファクトリーモードでも、一つのプラグインが編集中の設定と、遅れて届くコールバックを判定する世代を所有する。
    internal sealed class WriterDraftOwner : IDisposable
    {
        private readonly object gate = new();
        private readonly FFmpegVideoFileWriterSettings settings;
        private WriterConfiguration? current;
        private Action? commit;
        private string? error;
        private long viewGeneration;
        private bool disposed;
        internal WriterDraftOwner(FFmpegVideoFileWriterSettings settings) => this.settings = settings;
        internal WriterConfiguration Current
        {
            get
            {
                lock (gate)
                {
                    RequireAlive();
                    return current ?? settings.Read();
                }
            }
        }
        private void RequireAlive() => ObjectDisposedException.ThrowIf(disposed, this);
        internal UIElement CreateView(VideoInfo info, int length, WriterEditorCallbacks callbacks)
        {
            long view, settingsGeneration;
            bool chooseInitialEncoder;
            WriterConfiguration initial;
            lock (gate)
            {
                RequireAlive();
                view = ++viewGeneration;
                initial = settings.Read(out chooseInitialEncoder);
                settingsGeneration = settings.Generation;
                error = null;
                commit = null;
            }
            // 初回だけ、YMM4が選んだFFmpegにH.264がなければ、利用できるVP9を初期値にする。
            if (chooseInitialEncoder && !callbacks.EncoderAvailable(initial, "libx264") && callbacks.EncoderAvailable(initial, "libvpx-vp9"))
            {
                initial = WriterEncoderHistory.Restore(WriterVideoHistory.Empty, initial, "software", "vp9");
            }

            void RequireView()
            {
                RequireAlive();
                if (view != viewGeneration)
                {
                    throw new InvalidOperationException("This settings view is stale. Reopen the output settings.");
                }
            }
            WriterSettingsEditor? editor = null;
            editor = new(initial, info, length, value =>
            {
                lock (gate)
                {
                    RequireView();
                    value.Validate();
                    settingsGeneration = settings.Store(value, settingsGeneration, editor?.History ?? settings.History, editor?.AudioHistory ?? settings.AudioHistory);
                    current = value;
                    error = null;
                }
            }, reason => { lock (gate) { if (!disposed && view == viewGeneration) { error = reason; } } }, callbacks.Resolve, callbacks.BuildPreview, callbacks.EncoderAvailable, callbacks.ValidateBinary,
                value => settingsGeneration = value, () => { lock (gate) { RequireView(); return settingsGeneration; } }, settings.History, settings.AudioHistory, settingsOwner: settings, readProjectColor: callbacks.ReadProjectColor);
            Action finalize = () => editor.Dispatcher.Invoke(editor.CommitForOutput);
            lock (gate)
            {
                RequireView();
                current = initial;
                commit = finalize;
            }
            editor.Loaded += (_, _) => { lock (gate) { if (!disposed && view == viewGeneration) { commit = finalize; } } };
            editor.Unloaded += (_, _) =>
            {
                lock (gate)
                {
                    if (disposed || view != viewGeneration)
                    {
                        return;
                    }
                }
                try
                {
                    editor.CommitForOutput();
                }
                catch (Exception failure) { lock (gate) { if (!disposed && view == viewGeneration) { error = failure.Message; } } }
                finally { lock (gate) { if (view == viewGeneration) { commit = null; } } }
            };
            var result = new Expander { Name = "WriterEncodingSettings", Header = Localization.WriterResources.Get("EncodingSettings"), IsExpanded = true, Content = editor };
            System.Windows.Automation.AutomationProperties.SetName(result, Localization.WriterResources.Get("EncodingSettings"));
            return result;
        }
        internal void Apply(WriterConfiguration value)
        {
            lock (gate)
            {
                RequireAlive();
                value.Validate();
                settings.Store(value);
                current = value;
                error = null;
                viewGeneration++;
                commit = null;
            }
        }
        internal WriterFactoryOptions Capture(string outputPath, WriterInputVideoInfo input)
        {
            var job = FFmpegWriterJob.ReadCommandLine(Environment.GetCommandLineArgs(), outputPath, input);
            if (job is not null)
            {
                return new(job);
            }

            Action? finalize;
            lock (gate)
            {
                RequireAlive();
                finalize = commit;
            }
            finalize?.Invoke();
            lock (gate)
            {
                RequireAlive();
                if (error is not null)
                {
                    throw new InvalidOperationException(error);
                }

                return CaptureDraft(outputPath, input, current ?? settings.Read());
            }
        }

        internal static WriterFactoryOptions CaptureDraft(string outputPath, WriterInputVideoInfo input, WriterConfiguration draft)
        {
            var origin = string.IsNullOrWhiteSpace(draft.FfmpegPath)
                ? WriterExecutionOrigin.DefaultExecutable : WriterExecutionOrigin.ExplicitExecutable;
            if (draft.CommandOnly)
            {
                origin |= WriterExecutionOrigin.CommandOnly;
            }
            if (draft.VideoOptions.Length != 0 || draft.AudioOptions.Length != 0 || draft.ContainerOptions.Length != 0)
            {
                origin |= WriterExecutionOrigin.AdditionalArguments;
            }

            var options = FFmpegWriterExecutionOptions.Capture(WriterFfmpegRuntime.Resolve(draft));
            return new(Path.GetFullPath(outputPath), input, options, origin);
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed)
                {
                    return;
                }

                disposed = true;
                viewGeneration++;
                commit = null;
                current = null;
            }
        }
    }
}
