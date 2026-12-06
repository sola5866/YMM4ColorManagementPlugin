using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi;
using ColorSpace = YMM4ColorManagementPlugin.PluginApi.ColorSpace;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using System.Collections.Concurrent;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    /// <summary>借用中のネイティブ画像とその画素形式です。</summary>
    public sealed class PixelImage
    {
        private readonly FrameLease lease;

        internal PixelImage(FrameLease lease, PixelImageDescription description)
        {
            this.lease = lease;
            Description = description;
        }

        /// <summary>借用が有効な描画スレッドでだけ使用できる描画用画像です。ストレート画素は先に乗算済みへ変換します。</summary>
        public ID2D1Image Image => lease.GetDrawableImage();

        public PixelImageDescription Description { get; }
    }

    /// <summary>画素と、その画素の色および発行更新をまとめた読み取り専用ビューです。</summary>
    public sealed class ColorManagedFrame
    {
        internal ColorManagedFrame(PixelImage pixels, FrameColor? color, ColorOrigin colorOrigin,
            ColorUpdateId? updateId, double? toneOutputPeakNits)
        {
            Pixels = pixels;
            Color = color;
            ColorOrigin = colorOrigin;
            UpdateId = updateId;
            ToneOutputPeakNits = toneOutputPeakNits;
        }

        public PixelImage Pixels { get; }
        public FrameColor? Color { get; }
        public ColorSpace? ColorSpace => (Color as RgbFrameColor)?.ColorSpace;
        public ColorOrigin ColorOrigin { get; }
        public ColorUpdateId? UpdateId { get; }
        public double? ToneOutputPeakNits { get; }
    }

    /// <summary>所有する画像と依存画像を借用中に保持します。</summary>
    public sealed class FrameLease : IDisposable
    {
        private readonly ColorGraphicsSession session;
        private readonly ColorManagedFrame frame;
        private FrameImageHold? hold;

        internal FrameLease(ColorGraphicsSession session, FrameImageHold hold, PixelImageDescription description,
            ColorSpace? space, ColorOrigin origin, ColorUpdateId? updateId, double? toneOutputPeakNits, bool writerBorrow = false)
            : this(AsFrameColor(space), session, hold, description, origin, updateId, toneOutputPeakNits, writerBorrow)
        {
        }

        private FrameLease(FrameColor? color, ColorGraphicsSession session, FrameImageHold hold,
            PixelImageDescription description, ColorOrigin origin, ColorUpdateId? updateId, double? toneOutputPeakNits, bool writerBorrow)
        {
            ValidateFrameColor(color, origin);
            this.session = session;
            this.hold = hold;
            IsWriterBorrow = writerBorrow;
            frame = new(new(this, description), color, origin, updateId, toneOutputPeakNits);
        }

        internal static FrameLease FromFrameColor(ColorGraphicsSession session, FrameImageHold hold, PixelImageDescription description,
            FrameColor? color, ColorOrigin origin, ColorUpdateId? updateId, double? toneOutputPeakNits = null)
            => new(color, session, hold, description, origin, updateId, toneOutputPeakNits, writerBorrow: false);

        internal static RgbFrameColor? AsFrameColor(ColorSpace? space) => space is null ? null : new(space);

        internal bool IsWriterBorrow { get; }

        public ColorManagedFrame Frame
        {
            get
            {
                _ = GetHold();
                return frame;
            }
        }

        /// <summary>画素を変更せず、指定した色で解釈する新しい借用を返します。</summary>
        public FrameLease WithColor(ColorSpace? space, ColorOrigin origin)
        {
            var current = GetHold();
            if (IsWriterBorrow)
            {
                throw new InvalidOperationException("Writer borrow cannot be retained. Use the conversion plan to interpret its color.");
            }

            ValidateColor(space, origin);
            var image = current.Retain();
            try
            {
                return new(session, image, frame.Pixels.Description, space, origin, frame.UpdateId, toneOutputPeakNits: null);
            }
            catch
            {
                image.Dispose();
                throw;
            }
        }

        internal static void ValidateColor(ColorSpace? space, ColorOrigin origin)
            => ValidateFrameColor(AsFrameColor(space), origin);

        internal static void ValidateFrameColor(FrameColor? color, ColorOrigin origin)
        {
            if (!Enum.IsDefined(origin) || (origin == ColorOrigin.Unknown) != (color is null)
                || color is not (null or RgbFrameColor or IccRgbFrameColor))
            {
                throw new ArgumentException("色定義とその由来の組合せが正しくありません。", nameof(origin));
            }
        }

        internal ID2D1Image GetImage() => GetHold().Image;

        internal ID2D1Image GetDrawableImage()
        {
            var image = GetImage();
            return DrawsWithDirect2D ? image :
                throw new InvalidOperationException("ストレート画素は Direct2D で描画できません。");
        }

        internal bool DrawsWithDirect2D => frame.Pixels.Description.AlphaMode != AlphaMode.Straight;

        internal FrameLease Share() => FromFrameColor(session, GetHold().Retain(), frame.Pixels.Description, frame.Color,
            frame.ColorOrigin, frame.UpdateId, frame.ToneOutputPeakNits);

        internal FrameLease ShareWithFrameColor(FrameColor color, ColorOrigin origin, double? toneOutputPeakNits)
            => FromFrameColor(session, GetHold().Retain(), frame.Pixels.Description, color, origin, frame.UpdateId, toneOutputPeakNits);

        internal ColorUpdateId? UpdateId => frame.UpdateId;

        internal IDirectXFrameNativeStorage RetainNativeStorage() => new NativeStorage(GetHold().Retain());

        internal FrameImageHold RetainForDrawingDevice(ID2D1DeviceContext consumer)
        {
            if (IsWriterBorrow)
            {
                throw new InvalidOperationException("Writer borrow cannot be published to a drawing graph.");
            }

            var storage = GetHold();
            using var producer = session.DeviceContext.Device;
            using var destination = consumer.Device;
            if (producer.NativePointer == 0 || producer.NativePointer != destination.NativePointer)
            {
                throw new InvalidOperationException("The generated frame belongs to another drawing device.");
            }

            return storage.Retain();
        }

        internal ColorResult<FrameImageHold> TryRetain(ColorGraphicsSession target)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref hold) is null, this);
            if (!session.Matches(target))
            {
                return ColorResult<FrameImageHold>.FromStatus(ColorStatus.WrongDevice);
            }

            return ColorResult<FrameImageHold>.Ok(GetHold().Retain());
        }

        internal ColorResult<FrameLease> TryRetainPublication(ColorGraphicsSession target, ColorUpdateId updateId)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref hold) is null, this);
            if (IsWriterBorrow)
            {
                return ColorResult<FrameLease>.FromStatus(ColorStatus.Unsupported);
            }
            if (frame.UpdateId is { } source)
            {
                if (source.SourceId != updateId.SourceId)
                {
                    return ColorResult<FrameLease>.FromStatus(ColorStatus.WrongSource);
                }

                if (source.Revision != updateId.Revision)
                {
                    return ColorResult<FrameLease>.FromStatus(ColorStatus.StaleUpdate);
                }
            }

            var result = TryRetain(target);
            if (!result.TryGet(out var image))
            {
                return ColorResult<FrameLease>.FromStatus(result.Status);
            }

            try
            {
                return ColorResult<FrameLease>.Ok(FromFrameColor(target, image, frame.Pixels.Description, frame.Color,
                    frame.ColorOrigin, updateId, frame.ToneOutputPeakNits));
            }
            catch
            {
                image.Dispose();
                throw;
            }
        }

        private FrameImageHold GetHold()
        {
            var value = Volatile.Read(ref hold);
            ObjectDisposedException.ThrowIf(value is null, this);
            session.RequireImageAccess();
            return value;
        }

        public void Dispose() => Interlocked.Exchange(ref hold, null)?.Dispose();

        private sealed class NativeStorage(FrameImageHold owned) : IDirectXFrameNativeStorage
        {
            private FrameImageHold? image = owned;

            public void Isolate() => Interlocked.Exchange(ref image, null)?.Isolate();

            public void Dispose() => Interlocked.Exchange(ref image, null)?.Dispose();
        }
    }

    /// <summary>別々の借用、採用済みグラフ、描画が一つの COM 参照を共有します。</summary>
    internal sealed class FrameImageHold(ID2D1Image ownedImage, FrameImageHold[] ownedDependencies,
        IDisposable? ownedStorage = null) : IDisposable
    {
        // 隔離先にはネイティブ画像と依存だけを残します。セッションや更新に対する権限は保持しません。
        private static readonly ConcurrentBag<FrameImageHold> isolated = [];
        private int references = 1;

        internal ID2D1Image Image { get; } = ownedImage;

        internal void Isolate() => isolated.Add(this);

        internal FrameImageHold Retain()
        {
            int count;
            do
            {
                count = Volatile.Read(ref references);
                ObjectDisposedException.ThrowIf(count == 0, this);
            }
            while (Interlocked.CompareExchange(ref references, checked(count + 1), count) != count);
            return this;
        }

        public void Dispose()
        {
            if (Interlocked.Decrement(ref references) != 0)
            {
                return;
            }

            try
            {
                Image.Dispose();
            }
            finally
            {
                try
                {
                    ownedStorage?.Dispose();
                }
                finally
                {
                    foreach (var dependency in ownedDependencies)
                    {
                        dependency.Dispose();
                    }
                }
            }
        }
    }
}
