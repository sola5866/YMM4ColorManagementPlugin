using System.IO;
using System.Security.Cryptography;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using YMM4ColorManagementPlugin.Integration.Localization;
using YMM4ColorManagementPlugin.Integration.Settings;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.HostLifecycle;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Integration.Composition
{
    internal sealed class HostLifecycle
    {
        private static readonly object gate = new();
        private enum State
        {
            NotStarted, Initializing, Active, Unavailable, Terminal
        }
        private static State state;
        private static HostLifecycle? owner;
        private readonly HostProductComposition? product;
        private readonly HostTerminalConnection? terminal;
        private readonly Task? startupCleanup;
        internal bool IsActive
        {
            get
            {
                lock (gate)
                {
                    return ReferenceEquals(owner, this) && state == State.Active;
                }
            }
        }
        internal string? UnavailableReason
        {
            get; private set;
        }

        internal Task StartupCleanup
        {
            get
            {
                lock (gate)
                {
                    return startupCleanup ?? Task.CompletedTask;
                }
            }
        }
        internal static HostProductComposition? ProductForTests
        {
            get
            {
                lock (gate)
                {
                    return owner?.product;
                }
            }
        }
        // 接続の一部を利用できない場合を、隔離した試験から再現する。
        internal static (bool FileReadsEnabled, bool CommonColorTransformsEnabled)? FeatureAvailabilityForTests { get; set; }

        internal HostLifecycle()
        {
            lock (gate)
            {
                if (state != State.NotStarted)
                {
                    UnavailableReason = "Host entry already initialized or terminal; restart required.";
                    return;
                }
                state = State.Initializing;
                owner = this;
            }
            try
            {
                CheckSdkCopies();
                var availability = FeatureAvailabilityForTests;
                product = new(NewProjectColorSettings.Default,
                    fileReadsEnabled: availability?.FileReadsEnabled ?? true,
                    commonColorTransformsEnabled: availability?.CommonColorTransformsEnabled ?? true);
                terminal = new(BeginTerminal, () => product?.Host.BeginVideoInputTerminal() ?? Task.CompletedTask);
                terminal.Install();
                product.Publish();
                lock (gate)
                {
                    state = State.Active;
                }

                if (Environment.GetEnvironmentVariable("YMM4_FEATURE_STARTUP_TRACE") == "1")
                {
                    System.Diagnostics.Trace.WriteLine("feature-startup host-active");
                }
            }
            catch (Exception error)
            {
                UnavailableReason = error.GetBaseException().Message;
                var cleanup = RollbackStartup();
                lock (gate)
                {
                    startupCleanup = cleanup;
                    state = State.Unavailable;
                }
                YukkuriMovieMaker.Commons.Log.Default.Write("Color Management connection unavailable: " + UnavailableReason, error);
                if (System.Windows.Application.Current is { } app)
                {
                    _ = NotifyUnavailable(app);
                }
            }
        }

        // YMM4 が同名 DLL を同じ Assembly に解決すると、ロード一覧には別世代のコピーが現れない。
        // フックを登録する前に SDK の重複分だけ内容を照合する。
        private static void CheckSdkCopies()
        {
            var root = YukkuriMovieMaker.Commons.AppDirectories.PluginDirectory;
            if (!Directory.Exists(root))
            {
                return;
            }

            foreach (var sdk in new[] { typeof(ColorStatus).Assembly, typeof(IColorManagementHost).Assembly })
            {
                var loaded = sdk.Location;
                byte[]? expected = null;
                foreach (var path in Directory.EnumerateFiles(root, Path.GetFileName(loaded), SearchOption.AllDirectories))
                {
                    if (string.Equals(path, loaded, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    expected ??= Hash(loaded);
                    if (!Hash(path).AsSpan().SequenceEqual(expected))
                    {
                        throw new InvalidOperationException($"Conflicting color management SDK copies: {loaded} / {path}");
                    }
                }
            }

            static byte[] Hash(string path)
            {
                using var stream = File.OpenRead(path);
                return SHA256.HashData(stream);
            }
        }

        internal ColorStatus GetConnectionStatus(Func<HostProductComposition, bool>? isAvailable = null)
        {
            lock (gate)
            {
                if (!ReferenceEquals(owner, this))
                {
                    return ColorStatus.Unavailable;
                }

                if (state == State.Initializing || state == State.Unavailable && startupCleanup is { IsCompleted: false })
                {
                    return ColorStatus.NotReady;
                }

                if (state == State.Unavailable)
                {
                    return startupCleanup is { IsCompletedSuccessfully: true } ? ColorStatus.Unavailable : ColorStatus.Stopped;
                }

                if (product is not { } current || !AllowsActiveFeature(current, allowsAdmittedExport: false))
                {
                    return ColorStatus.Stopped;
                }

                return isAvailable?.Invoke(current) is false ? ColorStatus.Unavailable : ColorStatus.Success;
            }
        }

        private static bool AllowsActiveFeature(HostProductComposition current, bool allowsAdmittedExport)
            => state == State.Active && current.Host.FeatureAdmissionOpen ||
                allowsAdmittedExport && (state is State.Active or State.Terminal) && current.Host.Exports.HasAdmittedOperation;

        internal HostProductComposition RequireActiveFeatureHost(bool allowsAdmittedExport = false)
        {
            lock (gate)
            {
                if (product is not { } current || !AllowsActiveFeature(current, allowsAdmittedExport))
                {
                    throw new ObjectDisposedException(nameof(ColorManagementPlugin));
                }

                return current;
            }
        }

        private async Task RollbackStartup()
        {
            if (product is not null)
            {
                _ = product.BeginTerminal();
                await product.Host.RollbackCompletion.ConfigureAwait(false);
            }
            terminal?.Dispose();
        }
        private async Task NotifyUnavailable(System.Windows.Application app)
        {
            var clean = true;
            try
            {
                await StartupCleanup.ConfigureAwait(false);
            }
            catch (Exception cleanup)
            {
                clean = false;
                YukkuriMovieMaker.Commons.Log.Default.Write("Color Management startup rollback remains unproven.", cleanup);
            }
            try
            {
                await app.Dispatcher.InvokeAsync(() => System.Windows.MessageBox.Show(
                    (clean ? IntegrationResources.HostConnectionUnavailable : IntegrationResources.HostConnectionCleanupFailed) + "\n\n" + UnavailableReason, IntegrationResources.PluginName,
                    System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning)).Task.ConfigureAwait(false);
            }
            catch (TaskCanceledException) { System.Diagnostics.Trace.WriteLine("Host unavailable notice cancelled during application exit."); }
        }
        internal Task BeginTerminal()
        {
            lock (gate)
            {
                if (state == State.Unavailable)
                {
                    return startupCleanup ?? Task.CompletedTask;
                }

                if (state == State.Initializing)
                {
                    throw new InvalidOperationException("Host startup has not drained.");
                }

                state = State.Terminal;
            }
            return product?.BeginTerminal() ?? Task.CompletedTask;
        }
    }
}
