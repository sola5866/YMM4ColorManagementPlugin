using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    /// <summary>更新をまたいで保持できる GPU 面と、その格納条件および色情報です。</summary>
    public sealed class ColorSurface : IDisposable
    {
        private readonly Lock gate = new();
        private readonly IColorSurfaceOwner identity;
        private IColorSurfaceStorage? storage;

        internal ColorSurface(IColorSurfaceOwner identity, IColorSurfaceStorage ownedStorage,
            ColorSurfaceDescription description, ColorGraphInfo info)
        {
            this.identity = identity;
            storage = ownedStorage;
            Description = description;
            Info = info;
        }

        /// <summary>面が所有する読取り専用の借用です。描画には UseGraph を使用します。</summary>
        /// <remarks>画素のアルファの意味は Description.Alpha で確認します。</remarks>
        public ID2D1Bitmap1 Bitmap => (ID2D1Bitmap1)(Volatile.Read(ref storage)?.Image ??
            throw new ObjectDisposedException(nameof(ColorSurface)));

        public ColorSurfaceDescription Description { get; }
        public ColorGraphInfo Info { get; }

        internal ColorResult<IColorSurfaceStorage> Retain(IColorSurfaceOwner expected, ID2D1DeviceContext context)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(storage is null, this);
                return ReferenceEquals(identity, expected) && identity.IsCurrent(context)
                    ? ColorResult<IColorSurfaceStorage>.Ok(storage.Retain())
                    : ColorResult<IColorSurfaceStorage>.FromStatus(ColorStatus.WrongDevice);
            }
        }

        public void Dispose()
        {
            IColorSurfaceStorage? released;
            lock (gate)
            {
                released = storage;
                storage = null;
            }
            released?.Dispose();
        }
    }

    internal interface IColorSurfaceOwner
    {
        bool IsCurrent(ID2D1DeviceContext context);
    }

    internal interface IColorSurfaceStorage : IDisposable
    {
        ID2D1Image Image { get; }
        IColorSurfaceStorage Retain();
        void Isolate();
    }
}
