using System.Numerics;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Planning;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Contracts
{
    // 選択した一枚の変更不可フレーム。画素用のネイティブ資源と、同じフレームの観測情報を一緒に保持する。
    internal sealed class RawVideoFrame : IDisposable
    {
        private sealed class Storage(SourceRgbPublicationCandidate pixels)
        {
            internal readonly SourceRgbPublicationCandidate Pixels = pixels;
            internal int References = 1;
            internal bool Quarantined;
        }

        private static readonly System.Collections.Concurrent.ConcurrentBag<Storage> quarantined = [];
        private readonly DecodedFrameSelection selected;
        private Storage? owner;

        internal RawVideoFrame(SourceRgbPublicationCandidate pixels, DecodedFrameSelection selected,
            SourceColorResolution resolution, Matrix3x2 transform) : this(new Storage(pixels), selected, resolution, transform)
        {
        }

        private RawVideoFrame(Storage owner, DecodedFrameSelection selected, SourceColorResolution resolution, Matrix3x2 transform)
        {
            this.owner = owner;
            this.selected = selected;
            Resolution = resolution;
            Transform = transform;
            Width = owner.Pixels.Width;
            Height = owner.Pixels.Height;
            Facts = new RawVideoFacts(selected.Storage, selected.ColorEvidence, resolution);
        }

        public object Pixels => owner?.Pixels.Resource ?? throw new ObjectDisposedException(nameof(RawVideoFrame));
        public int Width { get; }
        public int Height { get; }
        internal bool BitmapDescriptionValidated => owner?.Pixels.NativeResource.BitmapDescriptionValidated == true;
        internal bool IntegerConstructionValidated => owner?.Pixels.NativeResource.IntegerConstructionValidated == true;
        public long Timestamp => selected.Timing.RawTimestamp;
        public TimeSpan Position => TimeSpan.FromTicks(selected.Timing.TimelineTicks);
        public TimeSpan Duration => TimeSpan.FromTicks(selected.Timing.DurationTicks);
        public Matrix3x2 Transform { get; }

        internal RawVideoFrame Retain()
        {
            var current = Volatile.Read(ref owner) ?? throw new ObjectDisposedException(nameof(RawVideoFrame));
            lock (current)
            {
                ObjectDisposedException.ThrowIf(current.References == 0 || current.Quarantined, this);
                var clone = new RawVideoFrame(current, selected, Resolution, Transform);
                current.References = checked(current.References + 1);
                return clone;
            }
        }

        internal void Quarantine()
        {
            if (Interlocked.Exchange(ref owner, null) is { } current)
            {
                lock (current)
                {
                    // 同じ公開面を保持する別の読み手からも、新規の保持を受け付けない。
                    Volatile.Write(ref current.Quarantined, true);
                }

                quarantined.Add(current);
                current.Pixels.MarkConsumerReadUnknown();
            }
        }

        internal Action<bool> BeginConsumerRead()
        {
            var current = Volatile.Read(ref owner) ?? throw new ObjectDisposedException(nameof(RawVideoFrame));
            return current.Pixels.BeginConsumerRead();
        }
        // 描画先から安全に読み取れるようになった面だけを渡す。
        // 入力ソースを閉じた後も、フレームの所有者がスロットの再使用を防ぐ。
        public (long Bitmap, long DeviceGeneration, long ResourceGeneration, long FrameSequence) GetAcceptedPixels()
        {
            var current = owner;
            if (current is null || Volatile.Read(ref current.Quarantined) || current.Pixels.IsConsumerReadFailed)
            {
                return default;
            }

            var resource = current.Pixels.NativeResource;
            return (resource.ProducerCompleted || current.Pixels.IsConsumerOrderingCurrent)
                && resource.ResourceGeneration > 0 && resource.FrameSequence > 0
                ? (resource.ResourceIdentity, resource.DeviceGeneration, resource.ResourceGeneration, resource.FrameSequence) : default;
        }
        public (long Bitmap, long Device, long Queue, long DeviceGeneration, long ResourceGeneration, long FrameSequence) GetCompletedPixels()
        {
            var current = Volatile.Read(ref owner);
            var candidate = current is not null && !Volatile.Read(ref current.Quarantined) ? current.Pixels : null;
            var resource = candidate?.IsConsumerReadFailed == false ? candidate.NativeResource : null;
            return resource is
            {
                Kind: CanonicalNativeResourceKind.Direct2DBitmap,
                Synchronization: CanonicalNativeSynchronization.SameDeviceSynchronous or CanonicalNativeSynchronization.SharedSurfaceSynchronous,
                ProducerCompleted: true,
                Subresource: 0, DeviceGeneration: > 0, ResourceGeneration: > 0, FrameSequence: > 0,
                ResourceIdentity: not 0, PublicationDevice: not 0, PublicationQueue: not 0
            }
                ? (resource.ResourceIdentity, resource.PublicationDevice, resource.PublicationQueue,
                    resource.DeviceGeneration, resource.ResourceGeneration, resource.FrameSequence)
                : default;
        }

        public (long Bitmap, long Device, long Queue, long DeviceGeneration, long ResourceGeneration, long FrameSequence) GetConsumerOrderedPixels()
        {
            var current = Volatile.Read(ref owner);
            var candidate = current is not null && !Volatile.Read(ref current.Quarantined) ? current.Pixels : null;
            var resource = candidate?.NativeResource;
            return candidate is { IsConsumerOrderingCurrent: true, IsConsumerReadFailed: false } && resource is
            {
                Kind: CanonicalNativeResourceKind.Direct2DBitmap,
                Synchronization: CanonicalNativeSynchronization.SharedSurfaceConsumerOrdered
                    or CanonicalNativeSynchronization.SameDeviceConsumerOrdered,
                Subresource: 0, DeviceGeneration: > 0, ResourceGeneration: > 0, FrameSequence: > 0,
                ResourceIdentity: not 0, PublicationDevice: not 0, PublicationQueue: not 0
            }
                ? (resource.ResourceIdentity, resource.PublicationDevice, resource.PublicationQueue,
                    resource.DeviceGeneration, resource.ResourceGeneration, resource.FrameSequence)
                : default;
        }
        internal RawVideoFacts Facts { get; }
        internal SourceColorResolution Resolution { get; }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref owner, null) is { } current)
            {
                lock (current)
                {
                    if (--current.References == 0)
                    {
                        current.Pixels.Dispose();
                    }
                }
            }
        }
    }

    internal sealed class RawVideoFacts(DecodedStorageDescriptor storage, DecodedSourceColorEvidence evidence, SourceColorResolution? resolution = null)
    {
        public string StorageId => DecodedStorageIdentity.GetStableId(storage.Storage);
        public int BitDepth => storage.BitDepth;
        public double? MaxCll => evidence.DeclaredMaxCllNits;
        public (int, int, int, int, int) GetPrimaries() => Axis(evidence.Frame.Primaries, evidence.Codec.Primaries, evidence.Container.Primaries, resolution?.Primaries);
        public (int, int, int, int, int) GetTransfer() => Axis(evidence.Frame.Transfer, evidence.Codec.Transfer, evidence.Container.Transfer, resolution?.Transfer);
        public (int, int, int, int, int) GetMatrix() => Axis(evidence.Frame.Matrix, evidence.Codec.Matrix, evidence.Container.Matrix, resolution?.Matrix);
        public (int, int, int, int, int) GetRange() => Axis(evidence.Frame.Range, evidence.Codec.Range, evidence.Container.Range, resolution?.Range);
        private static (int, int, int, int, int) Axis<T>(T frame, T codec, T container, SourceColorAxisResolution<T>? resolved) where T : struct, Enum
            => (Convert.ToInt32(frame), Convert.ToInt32(codec), Convert.ToInt32(container), resolved is { } value ? Convert.ToInt32(value.EffectiveValue) : 0, resolved is { } result ? (int)result.Provenance : 0);
    }
}
