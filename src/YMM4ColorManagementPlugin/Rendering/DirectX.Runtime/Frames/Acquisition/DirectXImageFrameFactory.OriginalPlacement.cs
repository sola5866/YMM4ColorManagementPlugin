using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Bindings.ImageAcquisition;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using System.Numerics;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Retirement;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Icc;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Acquisition
{
    internal sealed partial class DirectXImageFrameFactory
    {
        internal long OriginalConversionsForTests
        {
            get; private set;
        }
        internal long OriginalReusesForTests
        {
            get; private set;
        }
        internal DirectXCompletedOriginalImage AcquireOriginalImage(OriginalImageReadScope original, ImageSourceAttachRequest request, Action requireCurrent)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                requireCurrent();
                original.RequireCurrent();
                var description = original.Description;
                var target = description.SourceColor.Kind != OriginalImageColorKind.EmbeddedIcc ? OriginalImageRenderTarget.OriginalRgb
                    : description.Model == ImageDeviceColorModel.Rgb ? OriginalImageRenderTarget.ProfiledRgb
                    : OriginalImageRenderTarget.BoundedSrgbFloat;
                var completed = CreateImages(original.Storage, request.Cancellation,
                    () => { requireCurrent(); original.RequireCurrent(); }, target).Output;
                OriginalConversionsForTests++;
                return completed;
            }
        }
        // 現在の取得結果は呼び出し側が所有する。このファクトリーは未使用の画像参照を保持しない。
        internal DirectXCompletedOriginalImage RetainOriginalImage(DirectXCompletedOriginalImage completed, Action requireCurrent)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                requireCurrent();
                identity.RequireHealthyDevice(context);
                if (completed.Context != Context)
                {
                    throw new InvalidOperationException("original-image-context-changed");
                }

                var held = completed.Retain();
                OriginalReusesForTests++;
                return held;
            }
        }

        // この変換ファクトリーを明示的に所有する呼び出し側のための互換経路。
        // 配置は変更不可の完了済みサーフェスが所有する。
        internal DirectXTransformOutputLease ImportOriginal(DirectXCompletedOriginalImage completed, BindingStamp binding,
            DirectXFrameIdentityOwner root, ID2D1DeviceContext rootContext, IFrameUpdateReadAuthority destination,
            IFrameUseFactory uses, EffectColorDescription actual, Action requireCurrent)
        {
            lock (gate)
            {
                void Check()
                {
                    requireCurrent();
                    ObjectDisposedException.ThrowIf(closed, this);
                    if (completed.Context != Context)
                    {
                        throw new InvalidOperationException("original-image-placement-authority-changed");
                    }
                }
                return completed.ImportOriginal(binding, root, rootContext, destination, uses, actual, Check);
            }
        }
    }
}
