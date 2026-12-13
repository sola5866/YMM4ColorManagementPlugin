using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Bindings.ImageAcquisition;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YMM4ColorManagementPlugin.PluginApi.Registration;
using System.Runtime.CompilerServices;
using System.Reflection;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Acquisition;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Integration.Sources.FileInputs
{
    /// <summary>実際に作られたビットマップの由来と、元画像の取得結果の寿命を管理します。
    /// 完成した素材面がある場合は、画像の取り込み側へ一度だけ引き渡せます。
    /// 対応は実際の資源で確認し、パスやフレームを索引にはしません。</summary>
    internal sealed class StockBitmapProvenance : IDisposable
    {
        private static readonly Type cached = typeof(IImageFileSource).Assembly.GetType("YukkuriMovieMaker.Plugin.CachedImageFileSource", true)!;
        private static readonly FieldInfo cachedDisposed = cached.GetField("disposedValue", BindingFlags.Instance | BindingFlags.NonPublic)
            is { FieldType: var type } field && type == typeof(bool)
            ? field : throw new NotSupportedException("The standard image cache disposal state is unavailable.");
        internal enum InputKind
        {
            Unobserved, OriginalRequired, StandardCompleted
        }
        private sealed record Facts(nint Pointer, IGraphicsDevicesAndContext Devices, ExecutionContextStamp Context, nint D2DDevice, InputKind Kind,
            string? Path, string? StandardWicReason, ColorOutputInfo? OutputColor);
        private readonly ConditionalWeakTable<ID2D1Bitmap, Facts> bitmaps = new();
        private sealed record Original(OriginalImageAcquisition? Image, string? Failure)
        {
            internal PreparedOriginal? Prepared;
        }
        internal sealed class PreparedOriginal(DirectXCompletedOriginalImage image,
            DirectXStaticEffectOutputCache.Budget.Claim claim) : IDisposable
        {
            private DirectXCompletedOriginalImage? surface = image;

            internal DirectXCompletedOriginalImage Take()
            {
                var value = Interlocked.Exchange(ref surface, null)
                    ?? throw new InvalidOperationException("prepared-original-already-returned");
                claim.Complete();
                return value;
            }

            public void Dispose()
            {
                var value = Interlocked.Exchange(ref surface, null);
                if (value is null)
                {
                    return;
                }

                try
                {
                    value.Dispose();
                }
                finally { claim.Complete(); }
            }
        }

        private readonly DirectXStaticEffectOutputCache.Budget preparedBudget = new(maximumOwners: int.MaxValue);
        internal bool TryReservePreparedOriginal(OriginalImageDescription image, IGpuResourceMemoryBudget? capacity,
            out DirectXStaticEffectOutputCache.Budget.Claim? claim)
        {
            claim = null;
            return DirectXImageFrameFactory.CanShareStandardRgbInput(image)
                && preparedBudget.TryAcquireBytes(checked((long)image.Width * image.Height * 16), out claim, capacity);
        }
        private readonly object gate = new();
        private readonly ConditionalWeakTable<ID2D1Bitmap, Original> originals = new();
        private readonly HashSet<OriginalImageAcquisition> owned = [];
        private readonly HashSet<PreparedOriginal> offered = [];
        private bool closed;
        internal Action<ID2D1Bitmap>? OriginalRetired;
        internal bool HasOriginal(ID2D1Bitmap bitmap)
        {
            lock (gate)
            {
                return !closed && originals.TryGetValue(bitmap, out _);
            }
        }
        internal bool RequiresFreshRead(ID2D1Bitmap bitmap)
        {
            lock (gate)
            {
                return !closed && (originals.TryGetValue(bitmap, out _) ||
                    bitmaps.TryGetValue(bitmap, out var facts) && facts.StandardWicReason is not null);
            }
        }

        internal int OriginalCountForTests
        {
            get
            {
                lock (gate)
                {
                    return owned.Count;
                }
            }
        }
        internal void ObserveOriginal(ID2D1Bitmap bitmap, OriginalImageAcquisition? original, string? failure,
            PreparedOriginal? prepared = null)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                if (originals.TryGetValue(bitmap, out _))
                {
                    throw new InvalidOperationException("Stock bitmap already owns an original acquisition.");
                }

                originals.Add(bitmap, new(original, failure)
                {
                    Prepared = prepared
                });
                if (original is not null)
                {
                    owned.Add(original);
                }

                if (prepared is not null)
                {
                    offered.Add(prepared);
                }
            }
        }
        internal OriginalImageReadScope BorrowOriginal(IImageFileSource source, IGraphicsDevicesAndContext devices,
            ParticipantRegistry registry, ParticipantSnapshot snapshot, ImageSourceAttachRequest request)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                if (GetInputKind(source, devices) != InputKind.OriginalRequired)
                {
                    throw new InvalidOperationException("original-image-stock-acquisition-unavailable");
                }

                return RequireOriginalLocked(source.Output).Bind(registry, snapshot, request);
            }
        }
        internal OriginalImageReadScope? TryBorrowOriginal(IImageFileSource source, IGraphicsDevicesAndContext devices,
            ParticipantRegistry registry, ParticipantSnapshot snapshot, ImageSourceAttachRequest request)
        {
            lock (gate)
            {
                if (GetInputKind(source, devices) != InputKind.OriginalRequired
                    || !originals.TryGetValue(source.Output, out var original) || original.Image is null)
                {
                    return null;
                }

                return original.Image.Bind(registry, snapshot, request);
            }
        }
        internal OriginalImageAcquisition RequireOriginal(ID2D1Bitmap bitmap)
        {
            lock (gate)
            {
                return RequireOriginalLocked(bitmap);
            }
        }
        private OriginalImageAcquisition RequireOriginalLocked(ID2D1Bitmap bitmap)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (!originals.TryGetValue(bitmap, out var original))
            {
                throw new InvalidOperationException("original-image-stock-acquisition-unavailable");
            }

            return original.Image ?? throw new InvalidOperationException("original-image-stock-acquisition-failed:" + original.Failure);
        }
        internal bool IsCurrentOriginal(ID2D1Bitmap bitmap, OriginalImageAcquisition acquisition)
        {
            lock (gate)
            {
                return !closed && originals.TryGetValue(bitmap, out var original) && ReferenceEquals(original.Image, acquisition);
            }
        }
        internal DirectXCompletedOriginalImage? TakePreparedOriginal(ID2D1Bitmap bitmap)
        {
            lock (gate)
            {
                if (closed || !originals.TryGetValue(bitmap, out var original))
                {
                    return null;
                }

                var prepared = original.Prepared;
                original.Prepared = null;
                if (prepared is not null)
                {
                    offered.Remove(prepared);
                }

                return prepared?.Take();
            }
        }

        internal void ReleaseOriginal(ID2D1Bitmap bitmap)
        {
            Original? returned = null;
            Action<ID2D1Bitmap>? notify = null;
            lock (gate)
            {
                if (originals.TryGetValue(bitmap, out var original))
                {
                    originals.Remove(bitmap);
                    returned = original;
                    if (original.Image is not null)
                    {
                        owned.Remove(original.Image);
                    }

                    if (original.Prepared is not null)
                    {
                        offered.Remove(original.Prepared);
                    }

                    notify = OriginalRetired;
                }
            }
            var errors = new List<Exception>();
            try
            {
                notify?.Invoke(bitmap);
            }
            catch (Exception error) { errors.Add(error); }
            try
            {
                returned?.Prepared?.Dispose();
            }
            catch (Exception error) { errors.Add(error); }
            try
            {
                returned?.Image?.Dispose();
            }
            catch (Exception error) { errors.Add(error); }
            if (errors.Count != 0)
            {
                throw new AggregateException("stock-original-retirement-failed", errors);
            }
        }
        public void Dispose()
        {
            OriginalImageAcquisition[] returned;
            ID2D1Bitmap[] bitmaps;
            Action<ID2D1Bitmap>? notify;
            PreparedOriginal[] prepared;
            lock (gate)
            {
                if (closed)
                {
                    return;
                }

                closed = true;
                returned = owned.ToArray();
                bitmaps = originals.Select(x => x.Key).ToArray();
                prepared = offered.ToArray();
                offered.Clear();
                notify = OriginalRetired;
                OriginalRetired = null;
                owned.Clear();
                originals.Clear();
            }
            preparedBudget.Close();
            var errors = new List<Exception>();
            foreach (var bitmap in bitmaps)
            {
                try
                {
                    notify?.Invoke(bitmap);
                }
                catch (Exception error) { errors.Add(error); }
            }

            foreach (var surface in prepared)
            {
                try
                {
                    surface.Dispose();
                }
                catch (Exception error) { errors.Add(error); }
            }

            foreach (var original in returned)
            {
                try
                {
                    original.Dispose();
                }
                catch (Exception error) { errors.Add(error); }
            }

            if (errors.Count != 0)
            {
                throw new AggregateException("stock-original-acquisition-return-failed", errors);
            }
        }
        internal void Observe(ID2D1Bitmap bitmap, IGraphicsDevicesAndContext devices, InputKind kind,
            string? path = null, string? standardWicReason = null,
            ColorOutputInfo? outputColor = null)
        {
            ArgumentNullException.ThrowIfNull(bitmap);
            ArgumentNullException.ThrowIfNull(devices);
            if (bitmap.NativePointer == 0)
            {
                throw new InvalidOperationException("Stock image factory returned a disposed bitmap.");
            }

            var context = DirectXFrameInputLease.ContextStamp(devices.DeviceContext, 1);
            using var device = devices.DeviceContext.Device;
            var facts = new Facts(bitmap.NativePointer, devices, context, device.NativePointer, kind, path, standardWicReason, outputColor);
            if (bitmaps.TryGetValue(bitmap, out var previous) && previous != facts)
            {
                throw new InvalidOperationException("Stock bitmap changed its physical creation domain.");
            }

            bitmaps.GetValue(bitmap, _ => facts);
        }

        internal (ID2D1Bitmap Bitmap, string Path)? GetFileOriginal(IImageFileSource source, IGraphicsDevicesAndContext devices)
        {
            lock (gate)
            {
                if (closed || !IsObservedStock(source, devices) || source.Output is not { } current
                    || !bitmaps.TryGetValue(current, out var facts) || facts.Kind != InputKind.OriginalRequired
                    || facts.Path is null || !originals.TryGetValue(current, out var original) || original.Image is null)
                {
                    return null;
                }

                return (current, facts.Path);
            }
        }

        internal string? GetFileRgbFailure(IImageFileSource source, IGraphicsDevicesAndContext devices)
        {
            lock (gate)
            {
                if (closed || !IsObservedStock(source, devices) || source.Output is not { } bitmap)
                {
                    return null;
                }

                return originals.TryGetValue(bitmap, out var original)
                    ? original.Failure
                    : bitmaps.TryGetValue(bitmap, out var facts) ? facts.StandardWicReason : null;
            }
        }

        internal bool TryGetStandardFileColor(IImageFileSource source, IGraphicsDevicesAndContext devices, out ColorOutputInfo? publication)
        {
            lock (gate)
            {
                publication = null;
                if (!closed && ObserveInput(source, devices) is { Kind: InputKind.StandardCompleted } facts)
                {
                    publication = facts.OutputColor;
                    return true;
                }

                return false;
            }
        }

        internal InputKind GetInputKind(IImageFileSource source, IGraphicsDevicesAndContext consumer)
            => GetInputKind(source, consumer, out _);

        internal InputKind GetInputKind(IImageFileSource source, IGraphicsDevicesAndContext consumer, out ColorOutputInfo? publication)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                var facts = ObserveInput(source, consumer);
                publication = facts?.OutputColor;
                return facts?.Kind ?? InputKind.Unobserved;
            }
        }
        internal bool IsObservedStock(IImageFileSource source, IGraphicsDevicesAndContext consumer)
            => ObserveInput(source, consumer) is not null;

        private Facts? ObserveInput(IImageFileSource source, IGraphicsDevicesAndContext consumer)
        {
            if (source.GetType() != cached || (bool)cachedDisposed.GetValue(source)!
                || source.Output is not { } bitmap || !bitmaps.TryGetValue(bitmap, out var facts))
            {
                return null;
            }
            // ネイティブのコンストラクターは、BitmapResource にも同じマネージドのビットマップを保持する。
            // 利用のたびに、このビットマップが作られた領域と現在の利用側の両方を照合する。
            var creation = DirectXFrameInputLease.ContextStamp(facts.Devices.DeviceContext, 1);
            var current = DirectXFrameInputLease.ContextStamp(consumer.DeviceContext, 1);
            using var original = facts.Devices.DeviceContext.Device;
            using var device = consumer.DeviceContext.Device;
            return bitmap.NativePointer != 0 && bitmap.NativePointer == facts.Pointer && creation == facts.Context &&
                current.DeviceId == creation.DeviceId && current.QueueId == creation.QueueId && original.NativePointer == facts.D2DDevice && device.NativePointer == facts.D2DDevice
                ? facts : null;
        }
    }
}
