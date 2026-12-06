#if !UNIFIED_PREVIEW
using YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Presentation;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Registration;
using YMM4ColorManagementPlugin.PluginApi;
#else
using YMM4ColorManagementPlugin.Preview.Connection;
#endif

namespace YMM4ColorManagementPlugin.Preview.Settings
{
    internal enum PreviewCoreAvailability
    {
        Unavailable, Unconfirmed, Available
    }
    internal enum PreviewEffectiveBehavior
    {
        ColorStandard, CoreSdrStandard, NativeStandard,
        AwaitingDisplay, Restoring, RestartRequired,
    }

    // 確認済みの機能の利用可否を設定画面に伝える。
    // 画素をどの経路で渡すかは中核の公開 Output と描画先の所有者が決める。
    internal sealed record WindowsPreviewFeatureState(PreviewCoreAvailability Core, bool ColorAvailable,
        PreviewEffectiveBehavior Behavior, string CoreReason, string ColorReason)
    {
        internal bool? ColorControlsAvailable
        {
            get; init;
        }
#if UNIFIED_PREVIEW
        internal static WindowsPreviewFeatureState Read()
        {
            var current = PreviewDisplayConnection.ReadStatus();
            if (!Enum.TryParse<PreviewEffectiveBehavior>(current.Behavior, out var behavior))
            {
                behavior = PreviewEffectiveBehavior.NativeStandard;
            }

            return new(current.CoreAvailable ? PreviewCoreAvailability.Available : PreviewCoreAvailability.Unavailable,
                current.ColorAvailable, behavior, current.CoreReason, current.ColorReason)
                { ColorControlsAvailable = current.ControlsAvailable };
        }
#else
#if !INTEGRATION_PREVIEW
        internal static WindowsPreviewFeatureState Read(ColorManagedPreviewStartup startup)
        {
            var snapshot = ParticipantRegistry.Process.CaptureSnapshot();
            var host = snapshot.Host;
            // 設定画面の利用可否は現在の描画先の所有状態から判定するため、フレームごとの確認を待たない。
            var core = host?.Preview?.GetPolicy().ManagedPipelineEnabled == true ? PreviewCoreAvailability.Available : PreviewCoreAvailability.Unavailable;
            return Resolve(core, WindowsPreviewOwner.HasAvailableTarget(host),
                WindowsPreviewOwner.Status, startup.Color, core == PreviewCoreAvailability.Available ? "host-available" : "core-unavailable");
        }

#endif

        // 利用側から明示的に更新を求められた場合だけ、フレームのメタデータを照会する。
        // 画素の借用やコピー、アセンブリや Harmony の検査は伴わない。
        internal static PreviewCoreAvailability ProbeCore(IColorManagementHost? host, out string reason) =>
            ProbeCore(host, out reason, out _);

        private static PreviewCoreAvailability ProbeCore(IColorManagementHost? host, out string reason,
            out IReadOnlyList<FrameStamp> tokens)
        {
            var available = new List<FrameStamp>();
            tokens = available;
            reason = "core-unavailable";
            if (host is null)
            {
                return PreviewCoreAvailability.Unavailable;
            }

            try
            {
                if (host.Preview?.GetPolicy().ManagedPipelineEnabled != true)
                {
                    return PreviewCoreAvailability.Unavailable;
                }

                reason = "core-current-frame-unconfirmed";
                if ((host.Frames is { } frames)
                    && frames!.TryGetSources(out var sources) == CompositeFrameStatus.Success)
                {
                    foreach (var source in sources)
                    {
                        if (frames.TryGetCurrentFrame(source, out var frame) == CompositeFrameStatus.Success && frame is not null)
                        {
                            available.Add(frame.Info.Frame);
                        }
                    }
                }

                if (available.Count != 0)
                {
                    reason = "core-current-frame-available";
                    return PreviewCoreAvailability.Available;
                }
                return PreviewCoreAvailability.Unconfirmed;
            }
            catch (Exception error)
            {
                reason = "core-capability-unconfirmed:" + error.GetType().Name;
                return PreviewCoreAvailability.Unconfirmed;
            }
        }

        internal static WindowsPreviewFeatureState Resolve(PreviewCoreAvailability core, bool colorDrawConfirmed,
            WindowsPreviewOwnerStatus owner, PreviewFeatureStartupStatus color,
            string coreReason)
        {
            var colorAvailable = core == PreviewCoreAvailability.Available && color.Requested && color.Started
                && owner == WindowsPreviewOwnerStatus.Active && colorDrawConfirmed;
            var behavior = owner switch
            {
                WindowsPreviewOwnerStatus.RestartRequired => PreviewEffectiveBehavior.RestartRequired,
                WindowsPreviewOwnerStatus.Restoring => PreviewEffectiveBehavior.Restoring,
                _ when core == PreviewCoreAvailability.Unconfirmed => PreviewEffectiveBehavior.AwaitingDisplay,
                _ when color.Requested && owner == WindowsPreviewOwnerStatus.Active && !colorAvailable => PreviewEffectiveBehavior.AwaitingDisplay,
                _ when colorAvailable => PreviewEffectiveBehavior.ColorStandard,
                _ when core == PreviewCoreAvailability.Available => PreviewEffectiveBehavior.CoreSdrStandard,
                _ => PreviewEffectiveBehavior.NativeStandard,
            };
            var colorReason = !color.Requested || !color.Started ? color.Reason :
                owner == WindowsPreviewOwnerStatus.RestartToActivate ? "color-next-start-required" :
                colorAvailable ? "color-draw-confirmed" : "color-current-display-unconfirmed";
            return new(core, colorAvailable, behavior, coreReason, colorReason)
            {
                ColorControlsAvailable = core == PreviewCoreAvailability.Available && color.Started && owner == WindowsPreviewOwnerStatus.Active && colorDrawConfirmed
            };
        }
#endif
    }
}
