using YMM4ColorManagementPlugin.Preview.Ymm4Connections.InternalHooks.PlayerDraw;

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
        internal static WindowsPreviewFeatureState Read()
        {
            var color = PreviewPlayerDrawHooks.Startup;
            if (color is null)
            {
                return new(PreviewCoreAvailability.Unavailable, false, PreviewEffectiveBehavior.NativeStandard,
                    "core-unavailable", "core-unavailable") { ColorControlsAvailable = false };
            }

            if (!PreviewSettingsService.Current.Snapshot.Features.ColorDisplayEnabled)
            {
                color = color with { Requested = false, Reason = "disabled-in-settings" };
            }
            else if (!color.Requested)
            {
                color = color with { Requested = true, Reason = "color-next-start-required" };
            }

            return Resolve(PreviewCoreAvailability.Available, WindowsPreviewOwner.HasAvailableTarget(),
                WindowsPreviewOwner.Status, color, "host-available");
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
    }
}
