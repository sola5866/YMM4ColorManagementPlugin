using Vortice.Direct2D1;
using System.Reflection;
using System.Runtime.ExceptionServices;
using YukkuriMovieMaker.Plugin.FileSource;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using YMM4ColorManagementPlugin.Integration.Sources.FileInputs;
using YMM4ColorManagementPlugin.PluginApi.Bindings.ImageAcquisition;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Acquisition;
using YukkuriMovieMaker.Commons;
using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Memory;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;

namespace YMM4ColorManagementPlugin.Integration.Composition.Timeline
{
    internal sealed partial class NativeTimelineCompositionConnection
    {
        internal (int Video, bool Image) StartupInputConnections
        {
            get; private set;
        }

        internal void PrepareInputAdapters(IEnumerable<YukkuriMovieMaker.Plugin.IPlugin> plugins)
        {
            var stable = plugins.ToArray();
            StartupInputConnections = (videoFactories.PrepareAdapters(stable), SelectedOriginalImageSource.Prepare(stable));
        }

        private bool CanStartNativeInput() => host.FeatureAdmissionOpen || host.Exports.HasAdmittedOperation;

        private ID2D1Bitmap? TryCreatePublicOriginal(IImageFileSourcePlugin plugin, IGraphicsDevicesAndContext devices, string path)
        {
            if (SelectedOriginalImageSource.Find(plugin) is not { } selected)
            {
                return null;
            }

            var admitted = Image.CaptureOriginalBinding();
            var request = new OriginalImageReadRequest(path, CancellationToken.None) { CpuMemory = host.CpuMemory };
            BeforeWicOriginalReadForTests?.Invoke();
            IOriginalImageLease? original = SelectedOriginalImageSource.Acquire(plugin, selected, request);
            if (original is null)
            {
                return null;
            }

            try
            {
                if (original is not ITrustedOriginalImageLease)
                {
                    var snapshot = ImageSourceBinding.SnapshotOriginal(original.Description, original.Samples, original.SeparateAlpha, host.CpuMemory);
                    var raw = original;
                    original = snapshot;
                    raw.Dispose();
                }

                return (ID2D1Bitmap)wic.CreateMain(plugin, devices, path, () =>
                {
                    var capacity = DirectXResourceMemory.For(devices.DeviceContext, host: (IResourceMemoryHost)host.Api!);
                    return () =>
                    {
                        var owned = original!;
                        original = null;
                        return CreateAdmittedImage(owned, devices, admitted, capacity);
                    };
                });
            }
            finally { original?.Dispose(); }
        }

        internal Action? BeforeWicOriginalReadForTests
        {
            get; set;
        }

        private (ID2D1Bitmap, OriginalImageAcquisition, StockBitmapProvenance.PreparedOriginal?) CreateAdmittedImage(
            IOriginalImageLease ownedOriginal, IGraphicsDevicesAndContext devices, PluginApi.Frames.BindingStamp admitted, IGpuResourceMemoryBudget? capacity)
        {
            IOriginalImageLease? original = ownedOriginal;
            DirectXCompletedOriginalImage? completed = null, source = null;
            ID2D1Bitmap? bitmap = null;
            StockBitmapProvenance.PreparedOriginal? prepared = null;
            DirectXStaticEffectOutputCache.Budget.Claim? claim = null;
            OriginalImageAcquisition? adopted = null;
            try
            {
                using var factory = new DirectXImageFrameFactory(devices.DeviceContext, new(), capacity);
                if (bitmapProvenance.TryReservePreparedOriginal(original.Description, capacity, out claim))
                {
                    (completed, source) = factory.CreateStandardImageWithOriginal(original);
                    prepared = new StockBitmapProvenance.PreparedOriginal(source!, claim!);
                    source = null;
                    claim = null;
                }
                else
                {
                    completed = factory.CreateStandardImage(original);
                }

                bitmap = completed.BorrowBitmap().QueryInterface<ID2D1Bitmap>();
                _ = new NativeBitmapLifetime(bitmap, completed);
                completed = null;
                adopted = Image.AdoptOriginal(original, admitted);
                original = null;
                var result = (bitmap, adopted, prepared);
                bitmap = null;
                adopted = null;
                prepared = null;
                return result;
            }
            finally
            {
                try
                {
                    bitmap?.Dispose();
                }
                finally
                {
                    try
                    {
                        adopted?.Dispose();
                    }
                    finally
                    {
                        try
                        {
                            prepared?.Dispose();
                        }
                        finally
                        {
                            try
                            {
                                source?.Dispose();
                            }
                            finally
                            {
                                try
                                {
                                    claim?.Complete();
                                }
                                finally { try { completed?.Dispose(); } finally { original?.Dispose(); } }
                            }
                        }
                    }
                }
            }
        }

        // 呼び出したタイムラインと Direct2D コンテキストを生成の受け取り側として保持する。
        private Func<bool> CaptureInputReceiver(IGraphicsDevicesAndContext devices)
        {
            var scope = correspondence.Current;
            var context = devices.DeviceContext;
            var pointer = context.NativePointer;
            return () => pointer != 0 && context.NativePointer == pointer &&
                devices.DeviceContext.NativePointer == pointer && (scope?.CanAcceptInputResult() ?? true);
        }

        // YMM4 はこのラッパーを BitmapResource に保持し、ネイティブ資源の解放後に Disposed を通知する。
        // 中核や出所追跡の終了とは独立して通知されるので、新しい寿命監視は不要。
        private sealed class NativeBitmapLifetime
        {
            private DirectXCompletedOriginalImage? completed;
            internal NativeBitmapLifetime(ID2D1Bitmap bitmap, DirectXCompletedOriginalImage completed)
            {
                this.completed = completed;
                bitmap.Disposed += Released;
            }
            private void Released(SharpGen.Runtime.DisposeBase bitmap, bool disposing)
            {
                bitmap.Disposed -= Released;
                Interlocked.Exchange(ref completed, null)?.Dispose();
            }
        }
    }
}
