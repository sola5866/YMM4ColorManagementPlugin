using YMM4ColorManagementPlugin.Integration.FileWriter.Adapters;
using YMM4ColorManagementPlugin.PluginApi.FileWriter;
using System.ComponentModel;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Resources.Localization;
using YMM4ColorManagementPlugin.Integration.Localization;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.FileWriter
{
    internal sealed partial class NativeWriterConnection
    {
        private static ProgressMessage AttachProgress(object? state, object native, ProgressMessage output)
        {
            if (state is not Invocation invocation)
            {
                return output;
            }

            var plugin = type.GetField("plugin", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(native);
            if (plugin is not YukkuriMovieMaker.Plugin.FileWriter.IVideoFileWriterPlugin writer)
            {
                return output;
            }

            var selected = SelectedWriterAdapter.FindWriter(writer.GetType());
            if (selected is null || !SelectedWriterAdapter.UseHostProgress(selected, writer))
            {
                return output;
            }

            invocation.Progress = new(output);
            return invocation.Progress.Input;
        }
        // 一回のネイティブ呼び出しが、カラーマネジメント側の後片付けが終わるまで通知を転送する購読を保持する。
        internal sealed class ProgressScope : IDisposable
        {
            private readonly ProgressMessage output;
            private readonly object gate = new();
            private bool disposed;
            internal ProgressMessage Input { get; } = new();
            internal ProgressScope(ProgressMessage output)
            {
                this.output = output;
                Input.PropertyChanged += Forward;
            }
            private void Forward(object? sender, PropertyChangedEventArgs args)
            {
                lock (gate)
                {
                    if (disposed)
                    {
                        return;
                    }

                    if (Input.Message == Texts.CompletedMessage)
                    {
                        Finalizing();
                    }
                    else
                    {
                        output.Report(Input.Rate < 0 ? -1 : Math.Min(Input.Rate, .99), Input.Message);
                    }
                }
            }
            internal void Finalizing()
            {
                lock (gate)
                {
                    if (!disposed)
                    {
                        output.Report(-1, IntegrationResources.WriterFinalizing);
                    }
                }
            }
            internal void Success()
            {
                lock (gate)
                {
                    Dispose();
                    output.Report(1, Texts.CompletedMessage);
                }
            }
            internal void Fail(Exception error)
            {
                lock (gate)
                {
                    Dispose();
                    output.Report(-1, error is OperationCanceledException ? IntegrationResources.WriterCancelled : IntegrationResources.WriterFailed);
                }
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
                    Input.PropertyChanged -= Forward;
                }
            }
        }
    }
}
