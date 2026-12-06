using SharpGen.Runtime;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;
using YMM4ColorManagementPlugin.PluginApi;
using ColorSpace = YMM4ColorManagementPlugin.PluginApi.ColorSpace;
using AlphaMode = YMM4ColorManagementPlugin.PluginApi.Frames.AlphaMode;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Memory;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.FileSource;
using YukkuriMovieMaker.Plugin.Brush;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    /// <summary>ホストと一つの YMM4 描画コンテキストを結びます。</summary>
    public interface IColorGraphicsSession : IDisposable
    {
        ColorResult<IColorTransforms> TryGetTransforms();

        ColorResult<ColorDrawScope> TryBeginDraw();

        ColorResult<FrameLease> TryAdoptImage(ID2D1Image ownedImage, PixelImageDescription description,
            ColorSpace? space, ColorOrigin origin, IReadOnlyList<FrameLease>? dependencies = null);

        /// <summary>RGBA 順のストレート FP32 画素をコピーし、色処理または読戻しに使う借用を返します。</summary>
        ColorResult<FrameLease> CreateStraightRgba32(ReadOnlySpan<float> rgba, int width, int height,
            ColorSpace? space, ColorOrigin origin);

        ColorResult<ITimelineColorReader> TryAttachTimeline(ITimelineSource source);

        ColorResult<IColorFrameReader> TryAttachImage(IImageFileSource source, SourceReadRequest request = default);

        ColorResult<IColorFrameReader> TryAttachVideo(IVideoFileSource source, SourceReadRequest request = default);

        /// <summary>素材を直接使うため、YMM4 標準ファクトリーの選択結果を所有権付きで開きます。</summary>
        ColorResult<IVideoFileSource> TryOpenVideo(string path);

        ColorStatus SetBrushTarget(IBrushSource wrapper, SceneDrawingColor target);

        /// <summary>現在の Writer コールバック内でだけ色変換と同期読戻しに使える借用を返します。</summary>
        ColorResult<FrameLease> TryBorrowWriterFrame(ColorBitmapView frame);
    }

    public interface IFrameColorGraphicsSession : IColorGraphicsSession
    {
        /// <summary>成功すると画像の所有権を引き取り、依存フレームを保持します。</summary>
        ColorResult<FrameLease> TryAdoptImageWithColor(ID2D1Image ownedImage, PixelImageDescription description,
            FrameColor color, ColorOrigin origin, IReadOnlyList<FrameLease>? dependencies = null);
    }

    internal sealed class ColorGraphicsSession(IColorManagementHost host, IGraphicsDevicesAndContext devices,
        ID2D1DeviceContext context,
        Func<ColorGraphicsSession, ITimelineSource, ColorResult<ITimelineColorReader>>? attachTimeline,
        Func<ColorGraphicsSession, IImageFileSource, SourceReadRequest, ColorResult<IColorFrameReader>>? attachImage,
        Func<ColorGraphicsSession, IVideoFileSource, SourceReadRequest, ColorResult<IColorFrameReader>>? attachVideo,
        Func<ColorGraphicsSession, string, ColorResult<IVideoFileSource>>? openVideo,
        Func<IBrushSource, SceneDrawingColor, ColorStatus>? setBrushTarget) : IFrameColorGraphicsSession
    {
        private readonly IColorManagementHost owner = host;
        private readonly nint contextPointer = context.NativePointer;
        private readonly int drawingThread = Environment.CurrentManagedThreadId;
        private const int MaximumPendingDraws = 8;
        private readonly object drawGate = new();
        private DirectXFrameIdentityOwner? drawIdentity;
        private bool drawOpen;
        private int pendingDraws;
        private ColorStatus? drawFailure;
        private int disposed;

        internal static ColorResult<IColorGraphicsSession> TryBind(IColorManagementHost host, IGraphicsDevicesAndContext devices,
            Func<ColorGraphicsSession, ITimelineSource, ColorResult<ITimelineColorReader>>? attachTimeline = null,
            Func<ColorGraphicsSession, IImageFileSource, SourceReadRequest, ColorResult<IColorFrameReader>>? attachImage = null,
            Func<ColorGraphicsSession, IVideoFileSource, SourceReadRequest, ColorResult<IColorFrameReader>>? attachVideo = null,
            Func<ColorGraphicsSession, string, ColorResult<IVideoFileSource>>? openVideo = null,
            Func<IBrushSource, SceneDrawingColor, ColorStatus>? setBrushTarget = null)
        {
            ArgumentNullException.ThrowIfNull(devices);
            var status = host.ConnectionStatus;
            if (status != ColorStatus.Success)
            {
                return ColorResult<IColorGraphicsSession>.FromStatus(status);
            }

            try
            {
                var context = devices.DeviceContext;
                if (context is null || context.NativePointer == 0)
                {
                    return ColorResult<IColorGraphicsSession>.FromStatus(ColorStatus.WrongDevice);
                }

                return ColorResult<IColorGraphicsSession>.Ok(new ColorGraphicsSession(host, devices, context, attachTimeline, attachImage, attachVideo, openVideo, setBrushTarget));
            }
            catch (ObjectDisposedException)
            {
                return ColorResult<IColorGraphicsSession>.FromStatus(ColorStatus.WrongDevice);
            }
        }

        internal ID2D1DeviceContext DeviceContext => context;
        internal IGraphicsDevicesAndContext Devices => devices;

        public ColorResult<IColorFrameReader> TryAttachImage(IImageFileSource source, SourceReadRequest request = default)
        {
            ArgumentNullException.ThrowIfNull(source);
            if (!Enum.IsDefined(request.Precision))
            {
                throw new ArgumentOutOfRangeException(nameof(request));
            }
            var status = CheckAccess();
            if (status != ColorStatus.Success)
            {
                return ColorResult<IColorFrameReader>.FromStatus(status);
            }

            return attachImage?.Invoke(this, source, request) ?? ColorResult<IColorFrameReader>.FromStatus(ColorStatus.Unavailable);
        }

        public ColorStatus SetBrushTarget(IBrushSource wrapper, SceneDrawingColor target)
        {
            ArgumentNullException.ThrowIfNull(wrapper);
            if (target.Space is null)
            {
                throw new ArgumentException("A drawing color is required.", nameof(target));
            }

            var status = CheckAccess();
            return status == ColorStatus.Success
                ? setBrushTarget?.Invoke(wrapper, target) ?? ColorStatus.Unavailable
                : status;
        }

        public ColorResult<IVideoFileSource> TryOpenVideo(string path)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            var status = CheckAccess();
            return status == ColorStatus.Success
                ? openVideo?.Invoke(this, path) ?? ColorResult<IVideoFileSource>.FromStatus(ColorStatus.Unavailable)
                : ColorResult<IVideoFileSource>.FromStatus(status);
        }

        public ColorResult<IColorFrameReader> TryAttachVideo(IVideoFileSource source, SourceReadRequest request = default)
        {
            ArgumentNullException.ThrowIfNull(source);
            if (!Enum.IsDefined(request.Precision))
            {
                throw new ArgumentOutOfRangeException(nameof(request));
            }
            var status = CheckAccess();
            return status == ColorStatus.Success
                ? attachVideo?.Invoke(this, source, request) ?? ColorResult<IColorFrameReader>.FromStatus(ColorStatus.Unavailable)
                : ColorResult<IColorFrameReader>.FromStatus(status);
        }

        public ColorResult<ITimelineColorReader> TryAttachTimeline(ITimelineSource source)
        {
            ArgumentNullException.ThrowIfNull(source);
            var status = CheckAccess();
            if (status != ColorStatus.Success)
            {
                return ColorResult<ITimelineColorReader>.FromStatus(status);
            }

            return attachTimeline?.Invoke(this, source) ?? ColorResult<ITimelineColorReader>.FromStatus(ColorStatus.Unavailable);
        }

        public ColorResult<FrameLease> TryBorrowWriterFrame(ColorBitmapView frame)
        {
            var status = CheckAccess();
            return status == ColorStatus.Success
                ? frame.Borrow.Acquire(this) : ColorResult<FrameLease>.FromStatus(status);
        }

        internal bool MatchesWriter(IColorManagementHost expected, ID2D1DeviceContext expectedContext)
            => ReferenceEquals(owner, expected) && expectedContext.NativePointer == contextPointer;

        public ColorResult<ColorDrawScope> TryBeginDraw()
        {
            var status = CheckAccess();
            if (status != ColorStatus.Success)
            {
                return ColorResult<ColorDrawScope>.FromStatus(status);
            }

            lock (drawGate)
            {
                ObjectDisposedException.ThrowIf(disposed != 0, this);
                if (drawFailure is { } failure)
                {
                    return ColorResult<ColorDrawScope>.FromStatus(failure);
                }

                if (drawOpen || pendingDraws >= MaximumPendingDraws)
                {
                    return ColorResult<ColorDrawScope>.FromStatus(ColorStatus.Busy);
                }

                DirectXCompletionMarker? marker = null;
                try
                {
                    drawIdentity ??= new(context);
                    marker = DirectXCompletionMarker.Acquire(drawIdentity, context, reuseResources: true);
                    var readiness = marker.EnablePublicDrawPolling();
                    if (readiness != CompositeFrameStatus.Success)
                    {
                        return ColorResult<ColorDrawScope>.FromStatus(ColorDrawScope.Result(readiness));
                    }

                    var scope = new ColorDrawScope(this, marker);
                    marker = null;
                    drawOpen = true;
                    pendingDraws++;
                    return ColorResult<ColorDrawScope>.Ok(scope);
                }
                catch (SharpGenException error)
                {
                    return ColorResult<ColorDrawScope>.FromStatus(FromNativeError(error.HResult));
                }
                finally
                {
                    marker?.DisposeImagePreparation();
                }
            }
        }

        internal bool IsDrawingThread => Environment.CurrentManagedThreadId == drawingThread;

        internal bool IsDrawOpen
        {
            get
            {
                lock (drawGate)
                {
                    return drawOpen;
                }
            }
        }

        internal bool Matches(ColorGraphicsSession other)
            => ReferenceEquals(owner, other.owner) && contextPointer == other.contextPointer && drawingThread == other.drawingThread;

        public ColorResult<IColorTransforms> TryGetTransforms()
        {
            var status = CheckTransformAccess();
            return status == ColorStatus.Success
                ? ColorResult<IColorTransforms>.Ok(new PublicRgbImageExecution(this, context))
                : ColorResult<IColorTransforms>.FromStatus(status);
        }

        internal ColorStatus CheckTransformAccess()
        {
            var status = CheckAccess();
            return status == ColorStatus.Success ? owner.GetFeatureStatus(ColorFeature.Transforms) : status;
        }

        internal DirectXFrameIdentityOwner GetOrCreateIdentity()
        {
            lock (drawGate)
            {
                ObjectDisposedException.ThrowIf(disposed != 0, this);
                return drawIdentity ??= new(context);
            }
        }

        internal void EndDrawScope()
        {
            lock (drawGate)
            {
                drawOpen = false;
            }
        }

        internal void ReleaseDrawSlot(ColorStatus? failure)
        {
            lock (drawGate)
            {
                drawFailure ??= failure;
                pendingDraws--;
            }
        }

        public ColorResult<FrameLease> TryAdoptImage(ID2D1Image ownedImage, PixelImageDescription description,
            ColorSpace? space, ColorOrigin origin, IReadOnlyList<FrameLease>? dependencies)
            => AdoptImage(ownedImage, description, FrameLease.AsFrameColor(space), origin, dependencies);

        public ColorResult<FrameLease> TryAdoptImageWithColor(ID2D1Image ownedImage, PixelImageDescription description,
            FrameColor color, ColorOrigin origin, IReadOnlyList<FrameLease>? dependencies = null)
        {
            ArgumentNullException.ThrowIfNull(color);
            return AdoptImage(ownedImage, description, color, origin, dependencies);
        }

        private ColorResult<FrameLease> AdoptImage(ID2D1Image ownedImage, PixelImageDescription description,
            FrameColor? color, ColorOrigin origin, IReadOnlyList<FrameLease>? dependencies)
        {
            ArgumentNullException.ThrowIfNull(ownedImage);
            FrameLease.ValidateFrameColor(color, origin);
            if (!description.IsInitialized)
            {
                throw new ArgumentException("画像の情報を初期化してください。", nameof(description));
            }

            var status = CheckAccess();
            if (status != ColorStatus.Success)
            {
                return ColorResult<FrameLease>.FromStatus(status);
            }

            status = owner.GetFeatureStatus(ColorFeature.Frames);
            if (status != ColorStatus.Success)
            {
                return ColorResult<FrameLease>.FromStatus(status);
            }

            status = ValidateImage(ownedImage, description);
            if (status != ColorStatus.Success)
            {
                return ColorResult<FrameLease>.FromStatus(status);
            }

            var retained = new FrameImageHold[dependencies?.Count ?? 0];
            int retainedCount = 0;
            ID2D1Image? adopted = null;
            ColorUpdateId? updateId = null;
            try
            {
                for (; retainedCount < retained.Length; retainedCount++)
                {
                    var dependency = dependencies![retainedCount];
                    ArgumentNullException.ThrowIfNull(dependency);
                    if (dependency.IsWriterBorrow)
                    {
                        return ColorResult<FrameLease>.FromStatus(ColorStatus.Unsupported);
                    }
                    if (dependency.UpdateId is { } revision)
                    {
                        if (updateId is { } preceding && preceding != revision)
                        {
                            var mismatch = preceding.SourceId == revision.SourceId ? ColorStatus.StaleUpdate : ColorStatus.WrongSource;
                            return ColorResult<FrameLease>.FromStatus(mismatch);
                        }

                        updateId = revision;
                    }

                    var acquired = dependency.TryRetain(this);
                    if (!acquired.TryGet(out var hold))
                    {
                        return ColorResult<FrameLease>.FromStatus(acquired.Status);
                    }

                    retained[retainedCount] = hold;
                }

                // 独立した COM 参照を確保し、登録に成功した時点で呼出側の参照を受け取ります。
                adopted = ownedImage.QueryInterface<ID2D1Image>();
                status = CheckAccess();
                if (status != ColorStatus.Success)
                {
                    return ColorResult<FrameLease>.FromStatus(status);
                }

                var image = new FrameImageHold(adopted, retained);
                var lease = FrameLease.FromFrameColor(this, image, description, color, origin, updateId);
                ownedImage.Dispose();
                adopted = null;
                retainedCount = 0;
                return ColorResult<FrameLease>.Ok(lease);
            }
            catch (SharpGenException error)
            {
                return ColorResult<FrameLease>.FromStatus(FromNativeError(error.HResult));
            }
            finally
            {
                adopted?.Dispose();
                for (int index = 0; index < retainedCount; index++)
                {
                    retained[index].Dispose();
                }
            }
        }

        public unsafe ColorResult<FrameLease> CreateStraightRgba32(ReadOnlySpan<float> rgba, int width, int height,
            ColorSpace? space, ColorOrigin origin)
        {
            FrameLease.ValidateColor(space, origin);
            if (width is < 1 or > 16384 || height is < 1 or > 16384 || (long)width * height * 4 != rgba.Length)
            {
                return ColorResult<FrameLease>.FromStatus(ColorStatus.InvalidPixels);
            }

            var status = CheckAccess();
            if (status == ColorStatus.Success)
            {
                status = owner.GetFeatureStatus(ColorFeature.Frames);
            }
            if (status != ColorStatus.Success)
            {
                return ColorResult<FrameLease>.FromStatus(status);
            }

            try
            {
                using var graphicsDevice = context.Device;
                using var d2d = graphicsDevice.QueryInterface<ID2D1Device2>();
                using var dxgi = d2d.DxgiDevice;
                using var device = dxgi.QueryInterface<ID3D11Device1>();
                const Format format = Format.R32G32B32A32_Float;
                var byteSize = DirectXResourceMemory.BitmapBytes(context, width, height, format);
                var reservation = DirectXResourceMemory.Reserve(DirectXResourceMemory.For(device, GetOrCreateIdentity()),
                    byteSize, 0, "straight-rgba32");
                ID2D1Bitmap1? bitmap = null;
                try
                {
                    fixed (float* pixels = rgba)
                    {
                        using var texture = device.CreateTexture2D(new Texture2DDescription(format, width, height,
                            mipLevels: 1, bindFlags: BindFlags.ShaderResource, usage: ResourceUsage.Immutable),
                            [new SubresourceData((nint)pixels, width * 16)]);
                        using var surface = texture.QueryInterface<IDXGISurface>();
                        // D2D の面は内部保管に使い、ストレート画素はシェーダーで直接読みます。
                        bitmap = context.CreateBitmapFromDxgiSurface(surface, new BitmapProperties1(
                            new Vortice.DCommon.PixelFormat(format, Vortice.DCommon.AlphaMode.Premultiplied), 96, 96));
                    }
                    var description = new PixelImageDescription(PixelFormat.Rgba32Float, AlphaMode.Straight,
                        new(0, 0, width, height), ImageTransport.MaterializedSurface, DrawPrecision.Float32,
                        PixelFormat.Rgba32Float, 96, 96);
                    reservation?.Commit();
                    var lease = new FrameLease(this, new(bitmap, [], reservation), description, space, origin, null, null);
                    reservation = null;
                    bitmap = null;
                    return ColorResult<FrameLease>.Ok(lease);
                }
                finally
                {
                    try { bitmap?.Dispose(); }
                    finally { reservation?.Dispose(); }
                }
            }
            catch (SharpGenException error)
            {
                return ColorResult<FrameLease>.FromStatus(FromNativeError(error.HResult), error.Message);
            }
            catch (NotSupportedException error)
            {
                return ColorResult<FrameLease>.FromStatus(ColorStatus.Unsupported, error.Message);
            }
            catch (OutOfMemoryException error)
            {
                return ColorResult<FrameLease>.FromStatus(ColorStatus.ResourceLimit, error.Message);
            }
        }

        internal ColorStatus CheckAccess()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            if (!IsDrawingThread)
            {
                return ColorStatus.WrongThread;
            }

            var status = owner.ConnectionStatus;
            if (status != ColorStatus.Success)
            {
                return status;
            }

            try
            {
                if (context.NativePointer == 0 || devices.DeviceContext?.NativePointer != contextPointer)
                {
                    return ColorStatus.WrongDevice;
                }
            }
            catch (ObjectDisposedException)
            {
                return ColorStatus.WrongDevice;
            }

            lock (drawGate)
            {
                return drawFailure ?? ColorStatus.Success;
            }
        }

        internal void RequireImageAccess()
        {
            var status = CheckAccess();
            if (status != ColorStatus.Success)
            {
                throw new InvalidOperationException($"画像の借用に使用できる描画セッションではありません ({status})。");
            }
        }

        private ColorStatus ValidateImage(ID2D1Image image, PixelImageDescription description)
        {
            ObjectDisposedException.ThrowIf(image.NativePointer == 0, image);
            try
            {
                // D2D の資源ドメインと実際の描画範囲を、グラフを提出せずに照合します。
                var nativeBounds = context.GetImageLocalBounds(image);
                var bounds = new FrameBounds(nativeBounds.Left, nativeBounds.Top, nativeBounds.Right, nativeBounds.Bottom);
                if (bounds != description.DrawingBounds)
                {
                    return ColorStatus.InvalidPixels;
                }

                using var bitmap = image.QueryInterfaceOrNull<ID2D1Bitmap>();
                if (bitmap is null)
                {
                    return description.Transport == ImageTransport.DeferredGraph ? ColorStatus.Success : ColorStatus.InvalidPixels;
                }

                if (description.Transport != ImageTransport.MaterializedSurface)
                {
                    return ColorStatus.InvalidPixels;
                }

                using var bitmap1 = bitmap.QueryInterfaceOrNull<ID2D1Bitmap1>();
                if (bitmap1 is not null && (bitmap1.Options & BitmapOptions.CannotDraw) != 0)
                {
                    return ColorStatus.InvalidPixels;
                }

                var pixelFormat = bitmap.PixelFormat;
                var surfaceFormat = pixelFormat.Format switch
                {
                    Format.B8G8R8A8_UNorm => PixelFormat.Bgra8Unorm,
                    Format.R16G16B16A16_Float => PixelFormat.Rgba16Float,
                    Format.R32G32B32A32_Float => PixelFormat.Rgba32Float,
                    _ => (PixelFormat?)null,
                };
                var alphaMode = pixelFormat.AlphaMode switch
                {
                    Vortice.DCommon.AlphaMode.Ignore => AlphaMode.Opaque,
                    Vortice.DCommon.AlphaMode.Straight => AlphaMode.Straight,
                    Vortice.DCommon.AlphaMode.Premultiplied => AlphaMode.Premultiplied,
                    _ => (AlphaMode?)null,
                };
                bitmap.GetDpi(out float dpiX, out float dpiY);
                return surfaceFormat == description.SurfaceFormat && surfaceFormat == description.PixelFormat &&
                    alphaMode == description.AlphaMode && dpiX == description.DpiX && dpiY == description.DpiY
                    ? ColorStatus.Success : ColorStatus.InvalidPixels;
            }
            catch (SharpGenException error)
            {
                return FromNativeError(error.HResult);
            }
        }

        internal static ColorStatus FromNativeError(int hresult) => unchecked((uint)hresult) switch
        {
            0x88990012 or 0x88990015 => ColorStatus.WrongDevice,
            0x88990001 or 0x8899001E or 0x88990020 => ColorStatus.InvalidPixels,
            0x887A0005 or 0x887A0006 or 0x887A0007 => ColorStatus.DeviceLost,
            0x8007000E => ColorStatus.ResourceLimit,
            _ => ColorStatus.Failed,
        };

        public void Dispose()
        {
            lock (drawGate)
            {
                if (Interlocked.Exchange(ref disposed, 1) != 0 || drawIdentity is null)
                {
                    return;
                }

                // 発行済みマーカーの保持がすべて終わった時点でキューとコンテキストを返します。
                _ = drawIdentity.Retire();
                drawIdentity = null;
            }
        }
    }
}
