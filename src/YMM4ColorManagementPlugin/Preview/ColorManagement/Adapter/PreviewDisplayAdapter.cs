using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.ColorModel.Presets;
using YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Presentation;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Preview;
using YMM4ColorManagementPlugin.Preview.Settings;
using YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.Delivery;
using YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.ToneMapping;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using IColorManagementHost = YMM4ColorManagementPlugin.PluginApi.Color.IColorManagementHost;

namespace YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter
{
    // Preview 本体が保持する設定を読み取り、中核の借用・描画・資源返却契約へ接続する。
    internal sealed class PreviewDisplayAdapter(PreviewDisplaySettingsRead read,
        PreviewDisplayToneWrite write, PreviewDisplaySettingsSubscribe subscribe, Func<PreviewDisplayFeature> displays) : IColorManagedNativePreviewPlugin
    {
        private static readonly EncodingReference stockSrgb = SharedColorPresetCatalog.GetBuiltIn()
            .GetDocument("bt709-d65-srgb").Reference(DefinitionScope.Catalog);
        private PreviewFeatureStartupStatus startup = new(true, false, "not-initialized");
        public string Name => "Color Management Preview";

        public bool TryPrepare(IColorManagementHost host, PreviewOwnerActivation activation,
            out IPreparedColorPreview? owner, out string reason)
        {
            owner = null;
            if (!read().ColorEnabled)
            {
                reason = "disabled-in-settings";
                Volatile.Write(ref startup, new(false, false, reason));
                return false;
            }

            if (host.Transform is null)
            {
                reason = "preview-common-transform-unavailable:feature-disabled";
                Volatile.Write(ref startup, new(true, false, reason));
                return false;
            }

            var observations = new PreviewDisplayObservations(displays());
            var settings = new PreviewSettingsService();
            settings.ConnectToneWriter(write);
            void Refresh()
            {
                var snapshot = read();
                settings.ObserveRemoteSettings(snapshot.Method, snapshot.Peak, snapshot.ColorEnabled, snapshot.Generation);
            }

            IDisposable? subscription = subscribe(Refresh);
            try
            {
                Refresh();
                var candidate = new WindowsPreviewOwner(host, activation,
                    snapshots: observations, settings: settings);
                owner = new Prepared(candidate, subscription);
                subscription = null;
                var accepted = candidate.Prepare(out reason);
                Volatile.Write(ref startup, new(true, accepted, reason));
                return accepted;
            }
            finally { subscription?.Dispose(); }
        }

        // 非SDKの本体は YMM4 型と CLR デリゲートだけでこの入口を呼ぶ。
        public object? OpenDirect(object endpoint, Action refresh, Func<ITimelineSource, bool> trackSource)
        {
            if (endpoint is not IColorManagementHost host || endpoint is not IColorManagedTimelineDrawReads frames)
            {
                return null;
            }

            WindowsPreviewOwner? owner = null;
            Prepared? prepared = null;
            var enabled = read().ColorEnabled;
            if (enabled && host.Transform is not null)
            {
                var observations = new PreviewDisplayObservations(displays());
                var settings = new PreviewSettingsService();
                settings.ConnectToneWriter(write);
                void Refresh()
                {
                    var state = read();
                    settings.ObserveRemoteSettings(state.Method, state.Peak, state.ColorEnabled, state.Generation);
                }

                IDisposable? subscription = subscribe(Refresh);
                try
                {
                    Refresh();
                    owner = new WindowsPreviewOwner(host, null, observations, settings, directRefresh: refresh);
                    prepared = new Prepared(owner, subscription);
                    subscription = null;
                }
                finally { subscription?.Dispose(); }
                if (!owner.Prepare(out var reason) || !owner.Commit(out reason))
                {
                    Volatile.Write(ref startup, new(true, false, reason));
                    prepared.Abort();
                    (owner, prepared) = (null, null);
                }
                else
                {
                    Volatile.Write(ref startup, new(true, true, reason));
                }
            }
            else
            {
                Volatile.Write(ref startup, new(enabled, false,
                    enabled ? "preview-common-transform-unavailable:feature-disabled" : "disabled-in-settings"));
            }

            bool DisplayActive() => owner is { IsClosing: false } && read().ColorEnabled;
            Func<bool> displayActive = DisplayActive;
            var updateBoundary = owner is null ? null : NativePreviewUpdateBoundary.Register(
                frames.HostGeneration, source => DisplayActive() && trackSource(source));
            (ID2D1Image? Output, Action<bool, bool>? Finish, bool CorrectStockSrgb) Prepare(
                object player, ITimelineSource source, IGraphicsDevicesAndContext graphics)
            {
                ID2D1Image? image = null;
                Action<bool, bool>? finish = null;
                IColorGraphicsSession? opened = null;
                try
                {
                    var status = frames.TryGetUpdatedDrawFrame(source, graphics.DeviceContext, out var published);
                    using var input = published;
                    if (status != CompositeFrameStatus.Success || input is null)
                    {
                        if (owner is not null)
                        {
                            WindowsPreviewOwner.EnsureStockFallback(player);
                        }

                        return (null, null, false);
                    }

                    // 中核の標準 Output はタイムライン色の BGRA8。sRGB 固定の ICC 補正には、
                    // 同じ更新の定義が組み込み sRGB の場合だけ通す。
                    var correctStockSrgb = input.Frame.Info.Color.Encoding.Definition == stockSrgb;
                    if (owner is null)
                    {
                        return (null, null, correctStockSrgb);
                    }

                    if (owner.IsClosing)
                    {
                        WindowsPreviewOwner.Pulse(player);
                        return (null, null, correctStockSrgb);
                    }
                    if (!YMM4ColorManagementPlugin.Rendering.DirectX.ColorManagement.TryGetHost().TryGet(out var typedHost) ||
                        !typedHost.TryBind(graphics).TryGet(out opened) ||
                        !opened.TryAttachTimeline(source).TryGet(out var reader))
                    {
                        WindowsPreviewOwner.EnsureStockFallback(player);
                        return (null, null, correctStockSrgb);
                    }

                    using var timeline = reader;
                    if (!timeline.TryAcquireUpdated(TimelineRgbSpace.Timeline, input.PublicUpdateId).TryGet(out var lease))
                    {
                        WindowsPreviewOwner.EnsureStockFallback(player);
                        return (null, null, correctStockSrgb);
                    }

                    using var pixels = lease;
                    var drawSession = opened;
                    var deferStandardOutput = input.DeferStandardOutputForNextUpdate;
                    WindowsPreviewOwner.DeferPendingObservation(player);
                    WindowsPreviewOwner.PrepareUpdated(input, graphics, player, drawSession, pixels, (result, complete, abort) =>
                    {
                        image = result;
                        finish = (submitted, succeeded) =>
                        {
                            try
                            {
                                if (submitted && succeeded)
                                {
                                    complete();
                                    deferStandardOutput?.Invoke(displayActive);
                                }
                                else
                                {
                                    abort();
                                }
                            }
                            finally { drawSession.Dispose(); }
                        };
                        opened = null;
                    });
                    return (image, finish, correctStockSrgb);
                }
                catch (Exception failure)
                {
                    try
                    {
                        finish?.Invoke(false, false);
                    }
                    catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
                    throw;
                }
                finally { opened?.Dispose(); }
            }
            async Task Close()
            {
                updateBoundary?.Dispose();
                if (prepared is null)
                {
                    return;
                }

                prepared.Revoke();
                await prepared.TerminalCompletion.ConfigureAwait(false);
            }
            return (DirectPreviewCallbacks)((DirectPreviewPrepare)Prepare, WindowsPreviewOwner.Pulse,
                WindowsPreviewOwner.DrawShadow, () => ReadDisplayStatus(host), Close);
        }

        public (bool, bool, string, string, string, bool?, string, bool, bool, string) ReadDisplayStatus(IColorManagementHost? host)
        {
            var policy = host?.Preview?.GetPolicy();
            var core = policy?.ManagedPipelineEnabled == true || host is IColorManagedTimelineDrawReads;
            var color = Volatile.Read(ref startup);
            var requested = read().ColorEnabled;
            if (!requested)
            {
                color = color with
                {
                    Requested = false,
                    Reason = "disabled-in-settings"
                };
            }
            else if (!color.Requested)
            {
                color = color with
                {
                    Requested = true,
                    Reason = "color-next-start-required"
                };
            }

            var owner = WindowsPreviewOwner.Status;
            var status = WindowsPreviewFeatureState.Resolve(core ? PreviewCoreAvailability.Available : PreviewCoreAvailability.Unavailable,
                WindowsPreviewOwner.HasAvailableTarget(host), owner, color, core ? "host-available" : "core-unavailable");
            var tone = owner == WindowsPreviewOwnerStatus.Active
                ? PreviewToneMappingRuntimeStatus.Current : PreviewToneMappingRuntimeStatusSnapshot.Unavailable;
            return (core, status.ColorAvailable, status.Behavior.ToString(), status.CoreReason, status.ColorReason,
                status.ColorControlsAvailable, owner.ToString(), policy?.PreviewImageFailed == true, tone.Apply, tone.Reason);
        }

        private sealed class Prepared(IPreparedColorPreview owner, IDisposable settings) : IPreparedColorPreview
        {
            public IPreviewSettingsService Settings => owner.Settings;
            public Task Completion => owner.Completion;
            public Task<PreviewOwnerTerminalResult> TerminalCompletion { get; } = CloseSettings(owner.TerminalCompletion, settings);
            public bool Commit(out string reason) => owner.Commit(out reason);
            public void Abort() => owner.Abort();
            public void Revoke() => owner.Revoke();

            private static async Task<PreviewOwnerTerminalResult> CloseSettings(Task<PreviewOwnerTerminalResult> terminal, IDisposable settings)
            {
                try
                {
                    return await terminal.ConfigureAwait(false);
                }
                finally { settings.Dispose(); }
            }
        }
    }
}
