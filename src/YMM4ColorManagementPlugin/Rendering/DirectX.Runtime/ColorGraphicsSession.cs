using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.FileSource;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    internal sealed partial class ColorGraphicsSession(IColorManagementHost host, IGraphicsDevicesAndContext devices,
        ID2D1DeviceContext context,
        Func<ColorGraphicsSession, ITimelineSource, TimelineRgbSpace, ColorResult<IColorSourceOutput>>? attachTimelineOutput,
        Func<ColorGraphicsSession, IImageFileSource, SourceReadRequest, ColorResult<IColorSourceOutput>>? attachImageOutput,
        Func<ColorGraphicsSession, IVideoFileSource, SourceReadRequest, ColorResult<IColorSourceOutput>>? attachVideoOutput) : IColorGraphicsSession
    {
        private readonly IColorManagementHost owner = host;
        private readonly nint contextPointer = context.NativePointer;
        private readonly int drawingThread = Environment.CurrentManagedThreadId;
        private readonly object drawGate = new();
        private DirectXFrameIdentityOwner? drawIdentity;
        private bool drawOpen;
        private ColorStatus? drawFailure;
        private int disposed;
        private DirectXColorTransforms? transforms;

        internal static ColorResult<IColorGraphicsSession> TryBind(IColorManagementHost host, IGraphicsDevicesAndContext devices,
            Func<ColorGraphicsSession, ITimelineSource, TimelineRgbSpace, ColorResult<IColorSourceOutput>>? attachTimelineOutput = null,
            Func<ColorGraphicsSession, IImageFileSource, SourceReadRequest, ColorResult<IColorSourceOutput>>? attachImageOutput = null,
            Func<ColorGraphicsSession, IVideoFileSource, SourceReadRequest, ColorResult<IColorSourceOutput>>? attachVideoOutput = null)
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

                return ColorResult<IColorGraphicsSession>.Ok(new ColorGraphicsSession(host, devices, context,
                    attachTimelineOutput, attachImageOutput, attachVideoOutput));
            }
            catch (ObjectDisposedException)
            {
                return ColorResult<IColorGraphicsSession>.FromStatus(ColorStatus.WrongDevice);
            }
        }

        internal ID2D1DeviceContext DeviceContext => context;
        internal IGraphicsDevicesAndContext Devices => devices;

        public ColorResult<IColorSourceOutput> Attach(IImageFileSource source, SourceReadRequest request = default)
            => AttachFile(source, request, attachImageOutput);

        public ColorResult<IColorSourceOutput> Attach(IVideoFileSource source, SourceReadRequest request = default)
            => AttachFile(source, request, attachVideoOutput);

        private ColorResult<IColorSourceOutput> AttachFile<T>(T source, SourceReadRequest request,
            Func<ColorGraphicsSession, T, SourceReadRequest, ColorResult<IColorSourceOutput>>? attach)
            where T : class
        {
            ArgumentNullException.ThrowIfNull(source);
            if (!Enum.IsDefined(request.Precision))
            {
                throw new ArgumentOutOfRangeException(nameof(request));
            }

            var status = CheckAccess();
            return status == ColorStatus.Success
                ? attach?.Invoke(this, source, request) ?? ColorResult<IColorSourceOutput>.FromStatus(ColorStatus.Unavailable)
                : ColorResult<IColorSourceOutput>.FromStatus(status);
        }

        public ColorResult<IColorSourceOutput> Attach(ITimelineSource source, TimelineRgbSpace space = TimelineRgbSpace.Timeline)
        {
            ArgumentNullException.ThrowIfNull(source);
            if (!Enum.IsDefined(space))
            {
                throw new ArgumentOutOfRangeException(nameof(space));
            }

            var status = CheckAccess();
            return status == ColorStatus.Success
                ? attachTimelineOutput?.Invoke(this, source, space) ?? ColorResult<IColorSourceOutput>.FromStatus(ColorStatus.Unavailable)
                : ColorResult<IColorSourceOutput>.FromStatus(status);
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

        public IColorTransforms Transforms => transforms ??= new DirectXColorTransforms(this, context);

        // 公開変換機能の有無にかかわらず、合成先が必要とする色を共通ノードで準備する。
        internal ColorResult<IColorTransformNode> CreateCompositionTransform()
            => DirectXColorTransforms.Create(this, context, requireTransformFeature: false);

        internal ColorStatus CheckGraphTransformAccess(bool allowThreadMovement, bool requireTransformFeature)
        {
            var status = CheckAccess(requireDrawingThread: !allowThreadMovement);
            return status == ColorStatus.Success && requireTransformFeature ? owner.GetFeatureStatus(ColorFeature.Transforms) : status;
        }

        internal DirectXFrameIdentityOwner GetOrCreateIdentity()
        {
            lock (drawGate)
            {
                ObjectDisposedException.ThrowIf(disposed != 0, this);
                return drawIdentity ??= new(context);
            }
        }

        internal ColorStatus CheckAccess() => CheckAccess(requireDrawingThread: true);

        private ColorStatus CheckAccess(bool requireDrawingThread)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            if (requireDrawingThread && !IsDrawingThread)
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
                if (Interlocked.Exchange(ref disposed, 1) != 0)
                {
                    return;
                }

                RetireDisposedDrawResources();
            }
        }
    }
}
