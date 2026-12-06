using YMM4ColorManagementPlugin.Integration.Composition.Timeline;
using YMM4ColorManagementPlugin.PluginApi.Registration;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.FileWriter;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.FrameCapture;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.HostLifecycle;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.Projects;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.TimelineOutput;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.PublicApi;
using YMM4ColorManagementPlugin.Integration.Settings;

namespace YMM4ColorManagementPlugin.Integration.Composition
{
    /// <summary>製品のネイティブ接続を一か所で所有します。
    /// 設定、フレーム、セッション、書き出しの状態は HostComposition のパイプライン所有者に残します。</summary>
    internal sealed class HostProductComposition
    {
        internal static Action<int>? AfterConnectionForTests
        {
            get; set;
        }
        internal HostComposition Host
        {
            get;
        }
        internal NativeTimelineCompositionConnection? Generated => generated;
        internal NativeWriterConnection? Writers => writer;
        private readonly bool fileReadsEnabled;
        private readonly bool commonColorTransformsEnabled;
        private readonly ProjectModelConnection models;
        private readonly ProjectSnapshotSaveConnection saves;
        private NativeTimelineCompositionConnection? generated;
        private StandardTimelineImageConnection? standardImage;
        private NativeTimelineOutputConnection? nativeOutput;
        private NativeWriterConnection? writer;
        private NativeSnapshotConnection? snapshots;
        private BundledInputStartupConnection? inputStartup;
        internal HostProductComposition(NewProjectColorSettings newProjectSettings, bool fileReadsEnabled = true, bool commonColorTransformsEnabled = true)
        {
            this.fileReadsEnabled = fileReadsEnabled;
            this.commonColorTransformsEnabled = commonColorTransformsEnabled;
            Host = new(ParticipantRegistry.Process);
            models = new(Host.Projects, newProjectSettings);
            saves = new(Host.Projects);
        }
        private HostEndpoints CreateEndpoints(HostComposition host)
        {
            // 中核の初期化に失敗した場合も作成済み接続を CloseConnections で回収する。
            generated = new(host, host.Reprocess.RequestSource, fileReadsEnabled);
            AfterConnectionForTests?.Invoke(0);
            generated.NativeOutput = nativeOutput = new(host, generated);
            standardImage = new(host, generated);
            writer = new(host, generated);
            snapshots = new(host, generated);

            return new(host.CompositeFrames!, generated.Video, generated.Video,
                ManagedWriter: true, ManagedVideoInput: true, OriginalImageInput: true,
                BrushTargets: generated.Brushes, SourceReads: generated,
                FileReads: fileReadsEnabled ? generated.FileReads : null,
                UpdatedTimelineReads: generated.UpdatedTimelineReads);
        }
        internal void Publish()
        {
            Host.Publish(false, CreateEndpoints,
                host =>
                {
                    models.Install();
                    host.WatchNativeConnection(models.CpuClosure);
                    AfterConnectionForTests?.Invoke(1);
                    saves.Install();
                    host.WatchNativeConnection(saves.CpuClosure);
                    AfterConnectionForTests?.Invoke(2);
                    generated?.Install();
                    nativeOutput?.Install();
                    standardImage?.Install();
                    writer?.Install();
                    snapshots?.Install();
                    if (snapshots is not null)
                    {
                        host.WatchNativeConnection(snapshots.CpuClosure);
                    }

                    if (writer is not null)
                    {
                        host.WatchNativeConnection(writer.CpuClosure);
                    }

                    AfterConnectionForTests?.Invoke(3);
                }, CloseConnections, scopedAdmission: true,
                drainUpdates: () => generated?.StopRootUpdates() ?? Task.CompletedTask,
                commonColorTransformsEnabled: commonColorTransformsEnabled);
        }
        internal void InstallInputStartup()
        {
            if (generated is not { } connection)
            {
                return;
            }

            inputStartup = new(connection.PrepareInputAdapters);
            inputStartup.Install();
        }

        private Task CloseConnections()
        {
            // 途中の受付終了処理に失敗しても、残りの受付をすべて閉じる。
            var proofs = new List<Task>();
            try
            {
                inputStartup?.Dispose();
            }
            catch (Exception error) { proofs.Add(Task.FromException(error)); }
            try
            {
                standardImage?.Dispose();
            }
            catch (Exception error) { proofs.Add(Task.FromException(error)); }
            try
            {
                nativeOutput?.Dispose();
            }
            catch (Exception error) { proofs.Add(Task.FromException(error)); }
            foreach (var close in new Func<Task>[]
            {()=>snapshots?.Close()??Task.CompletedTask,()=>writer?.Close()??Task.CompletedTask,()=>generated?.Close()??Task.CompletedTask,saves.Close,models.Close})
            {
                try
                {
                    proofs.Add(close());
                }
                catch (Exception error) { proofs.Add(Task.FromException(error)); }
            }
            return Task.WhenAll(proofs);
        }
        internal Task BeginTerminal()
        {
            _ = generated?.StopFileReads();
            return Host.BeginTerminal();
        }
    }
}
