using System.Numerics;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Preview;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Presentation;
using YukkuriMovieMaker.Commons;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Adapters
{
    /// <summary>ネイティブの提示面を選択し、共有 Draw に参加する任意の表示プラグインです。</summary>
    internal interface IColorManagedNativePreviewPlugin : IColorManagedPreviewPlugin
    {
        (bool CoreAvailable, bool ColorAvailable, string Behavior, string CoreReason, string ColorReason,
            bool? ControlsAvailable, string Owner, bool ImageFailure, bool ToneApplied, string ToneReason)
            ReadDisplayStatus(YMM4ColorManagementPlugin.PluginApi.Color.IColorManagementHost? host);
    }

    /// <summary>現在の表示担当がネイティブ提示面で共有 Draw に参加するための任意のホストサービスです。</summary>
    internal interface INativePreviewDrawHost
    {
        INativePreviewDisplayRegistration AttachDisplay(PreviewOwnerActivation activation, INativePreviewDisplay display);
    }

    internal interface INativePreviewDisplayRegistration : IColorManagedPreviewDrawRegistration
    {
    }

    // 標準プレーヤーの描画区間は中核が所有し、表示側がターゲットの変換・復元を担当する。
    internal interface INativePreviewDisplay
    {
        bool IsClosing
        {
            get;
        }
        bool SupportsNativePreview(long hostGeneration);
        bool DeferPendingObservation(object player);
        void RestoreClosingTarget(object player);
        void EnsureStandardTarget(object player);
        bool TryPrepare(HostObjectId source, ICompositeFramePresenter presenter, CompositeFrameInfo frame,
            TimelineFrameBounds bounds, object identity, IGraphicsDevicesAndContext devices, object player,
            Action<ID2D1Image, Action, Action> publish, DirectXCompositeFrameAcquire? nativeAcquire);
        void DrawShadow(ID2D1DeviceContext6 context, ID2D1Bitmap1 target, ID2D1Image shadow,
            Vector2 offset, InterpolationMode interpolation);
    }
}
