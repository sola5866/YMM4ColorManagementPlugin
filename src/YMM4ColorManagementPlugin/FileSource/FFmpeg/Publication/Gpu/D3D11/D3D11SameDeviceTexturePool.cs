// 同じD3D11デバイスで使う公開用テクスチャーを再利用する。
using Vortice.DCommon;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Retirement;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Contracts;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Diagnostics;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Gpu.Direct2D;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Gpu.D3D11
{
    internal enum D3D11PublicationSlotState
    {
        Available,
        ProducerWriting,
        ProducerComplete,
        Quarantined,
    }

    internal sealed record D3D11PublicationRetirementSnapshot(
        D3D11PublicationSlotState State,
        bool ProducerCompleted,
        bool LocalGraphDisconnected,
        bool HostLeaseReturned,
        long ResourceGeneration,
        long FrameSequence);

    internal sealed class D3D11SameDeviceTexturePool : IDisposable
    {
        internal static Action<int, int>? BeforeTextureAllocationForTests;
        private const int SlotCount = 2;
        private readonly object gate = new();
        private readonly ID3D11Device device;
        private readonly InputGpuMemoryBudget? capacity;
        private readonly ID2D1DeviceContext d2dContext;
        private readonly long adapterLuid;
        private readonly long deviceGeneration;
        private readonly long publicationDevice, publicationQueue;
        private readonly D3D11GpuPublicationSnapshotValidator validator;
        private Slot[]? slots;
        private readonly List<Slot> retiredSlots = [];
        private int nextSlot;
        private long resourceGeneration;
        private long frameSequence;
        private bool disposed;

        internal long AdapterLuid => adapterLuid;
        internal long DeviceGeneration => deviceGeneration;

        internal D3D11SameDeviceTexturePool(
            ID3D11Device device,
            ID2D1DeviceContext d2dContext,
            long adapterLuid,
            long deviceGeneration, InputMemoryHost? memoryHost = null)
        {
            capacity = memoryHost is null ? null : InputResourceMemory.For(device, host: memoryHost);
            this.device = device ?? throw new ArgumentNullException(nameof(device));
            this.d2dContext = d2dContext ?? throw new ArgumentNullException(nameof(d2dContext));
            this.adapterLuid = adapterLuid;
            this.deviceGeneration = deviceGeneration > 0
                ? deviceGeneration : throw new ArgumentOutOfRangeException(nameof(deviceGeneration));
            validator = new(adapterLuid, deviceGeneration);
            using var nativeDevice = device.QueryInterface<ID3D11Device1>();
            using var immediate = nativeDevice.ImmediateContext;
            using var queue = immediate.QueryInterface<ID3D11DeviceContext>();
            publicationDevice = nativeDevice.NativePointer.ToInt64();
            publicationQueue = queue.NativePointer.ToInt64();
        }

        internal D3D11PublicationTargetLease Acquire(int width, int height, Format format = Format.R32G32B32A32_Float)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                EnsureSlots(width, height, format);
                for (var offset = 0; offset < slots!.Length; offset++)
                {
                    var index = (nextSlot + offset) % slots.Length;
                    if (slots[index].State != D3D11PublicationSlotState.Available)
                    {
                        continue;
                    }

                    return Begin(index);
                }
                if (slots.Length < SlotCount)
                {
                    // 既存の出力がまだ使われている場合だけ、二枚目のフルサイズサーフェスを確保する。
                    // 確保できない場合は、既存の添字と状態を保持する。
                    var index = slots.Length;
                    var expanded = new Slot[index + 1];
                    slots.CopyTo(expanded, 0);
                    expanded[index] = CreateSlot(width, height, format);
                    slots = expanded;
                    return Begin(index);
                }
                throw new InvalidOperationException("The G2 GPU publication texture pool is exhausted.");
                D3D11PublicationTargetLease Begin(int index)
                {
                    var target = new D3D11PublicationTargetLease(this, index, slots[index].Texture);
                    slots[index].State = D3D11PublicationSlotState.ProducerWriting;
                    slots[index].ProducerCompleted = false;
                    slots[index].HostLeaseReturned = false;
                    slots[index].LocalGraphDisconnected = false;
                    nextSlot = (index + 1) % slots.Length;
                    return target;
                }
            }
        }

        internal SourceRgbPublicationCandidate Complete(
            int index,
            string providerId,
            string selectionReason)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                var slot = GetWritingSlot(index);
                var resource = checked(++resourceGeneration);
                var sequence = checked(++frameSequence);
                slot.ResourceGeneration = resource;
                slot.FrameSequence = sequence;
                var snapshot = new CanonicalNativeResourceSnapshot(
                    CanonicalNativeResourceKind.Direct2DBitmap,
                    slot.Bitmap.NativePointer.ToInt64(),
                    CanonicalNativeSynchronization.SameDeviceSynchronous,
                    ProducerCompleted: true,
                    adapterLuid,
                    deviceGeneration,
                    resource,
                    Subresource: 0,
                    FrameSequence: sequence,
                    PublicationDevice: publicationDevice,
                    PublicationQueue: publicationQueue);
                if (!validator.TryAccept(snapshot, out var reason))
                {
                    slot.State = D3D11PublicationSlotState.Quarantined;
                    VideoInputResourceInventory.GpuSlotQuarantined();
                    throw new InvalidOperationException($"The G2 GPU publication snapshot was rejected: {reason}.");
                }

                ID2D1Bitmap1? leasedBitmap = null;
                try
                {
                    leasedBitmap = slot.Bitmap.QueryInterface<ID2D1Bitmap1>();
                    slot.State = D3D11PublicationSlotState.ProducerComplete;
                    slot.ProducerCompleted = true;
                    D3D11GpuRetirementEventSource.Log.ProducerCompleted(
                        sequence,
                        slot.Bitmap.NativePointer.ToInt64(),
                        deviceGeneration,
                        resource);
                    var candidate = new SourceRgbPublicationCandidate(
                        leasedBitmap,
                        slot.Width,
                        slot.Height,
                        CanonicalExecutionBackend.GpuCanonical,
                        providerId,
                        selectionReason,
                        snapshot,
                        () => ReturnHostLease(slot, resource, leasedBitmap),
                        () => DisconnectLocalGraph(slot, resource));
                    CanonicalPublicationMetrics.RecordGpuPublication();
                    VideoInputResourceInventory.GpuLeaseStarted();
                    return candidate;
                }
                catch
                {
                    leasedBitmap?.Dispose();
                    slot.State = D3D11PublicationSlotState.Quarantined;
                    VideoInputResourceInventory.GpuSlotQuarantined();
                    throw;
                }
            }
        }

        internal void Abandon(int index)
        {
            lock (gate)
            {
                if (disposed)
                {
                    return;
                }

                var slot = GetWritingSlot(index);
                slot.State = D3D11PublicationSlotState.Available;
            }
        }

        internal void Quarantine(int index)
        {
            lock (gate)
            {
                if (disposed)
                {
                    return;
                }

                if (slots is null || (uint)index >= (uint)slots.Length)
                {
                    throw new InvalidOperationException("The G2 GPU publication target does not exist.");
                }

                var slot = slots[index];
                if (slot.State == D3D11PublicationSlotState.Quarantined)
                {
                    return;
                }

                if (slot.State != D3D11PublicationSlotState.ProducerWriting)
                {
                    throw new InvalidOperationException("The G2 GPU publication target is no longer writable.");
                }

                slot.State = D3D11PublicationSlotState.Quarantined;
                VideoInputResourceInventory.GpuSlotQuarantined();
            }
        }

        internal IReadOnlyList<D3D11PublicationSlotState> CaptureStates()
        {
            lock (gate)
            {
                return slots is null ? [] : slots.Select(static slot => slot.State).ToArray();
            }
        }

        internal IReadOnlyList<D3D11PublicationRetirementSnapshot> CaptureRetirementSnapshots()
        {
            lock (gate)
            {
                return (slots ?? []).Concat(retiredSlots).Select(static slot => new D3D11PublicationRetirementSnapshot(
                        slot.State,
                        slot.ProducerCompleted,
                        slot.LocalGraphDisconnected,
                        slot.HostLeaseReturned,
                        slot.ResourceGeneration,
                        slot.FrameSequence)).ToArray();
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed)
                {
                    return;
                }

                disposed = true;
                var owned = slots ?? [];
                slots = null;
                for (var index = owned.Length - 1; index >= 0; index--)
                {
                    Retire(owned[index]);
                }

                VideoInputResourceInventory.GpuQuarantinedSlotsDisposed(
                    owned.Count(static slot => slot.State == D3D11PublicationSlotState.Quarantined));
            }
        }

        private void ReturnHostLease(Slot slot, long generation, ID2D1Bitmap1 bitmap)
        {
            bitmap.Dispose();
            lock (gate)
            {
                if (slot.State != D3D11PublicationSlotState.ProducerComplete
                    || slot.ResourceGeneration != generation)
                {
                    return;
                }

                slot.HostLeaseReturned = true;
                D3D11GpuRetirementEventSource.Log.HostLeaseReturned(
                    slot.FrameSequence,
                    slot.Bitmap.NativePointer.ToInt64(),
                    deviceGeneration,
                    generation);
                TryRelease(slot);
            }
        }

        private void DisconnectLocalGraph(Slot slot, long generation)
        {
            lock (gate)
            {
                if (slot.State != D3D11PublicationSlotState.ProducerComplete
                    || slot.ResourceGeneration != generation)
                {
                    return;
                }

                slot.LocalGraphDisconnected = true;
                D3D11GpuRetirementEventSource.Log.LocalGraphDisconnected(
                    slot.FrameSequence,
                    slot.Bitmap.NativePointer.ToInt64(),
                    deviceGeneration,
                    generation);
                TryRelease(slot);
            }
        }

        private void TryRelease(Slot slot)
        {
            if (slot.HostLeaseReturned && slot.LocalGraphDisconnected)
            {
                slot.State = D3D11PublicationSlotState.Available;
                if (slot.Retired)
                {
                    retiredSlots.Remove(slot);
                    slot.Dispose();
                }
                else
                {
                    D3D11GpuRetirementEventSource.Log.SlotAvailable(
                    slot.FrameSequence,
                    slot.Bitmap.NativePointer.ToInt64(),
                    deviceGeneration,
                    slot.ResourceGeneration);
                }

                VideoInputResourceInventory.GpuLeaseStopped();
            }
        }

        private void Retire(Slot slot)
        {
            if (slot.State == D3D11PublicationSlotState.ProducerComplete)
            {
                // ホストとローカル描画グラフの返却通知がそろうまで、以前のネイティブ画像を保持する。
                // 画像サイズの変更や Dispose 後も、同じ条件で保持する。
                slot.Retired = true;
                retiredSlots.Add(slot);
            }
            else
            {
                slot.Dispose();
            }
        }

        private Slot GetWritingSlot(int index)
        {
            if (slots is null || (uint)index >= (uint)slots.Length
                || slots[index].State != D3D11PublicationSlotState.ProducerWriting)
            {
                throw new InvalidOperationException("The G2 GPU publication target lease is no longer writable.");
            }

            return slots[index];
        }

        private void EnsureSlots(int width, int height, Format format)
        {
            if (width <= 0 || height <= 0 || format != Format.R32G32B32A32_Float)
            {
                throw new ArgumentOutOfRangeException(nameof(width));
            }

            if (slots is not null)
            {
                if (slots[0].Width == width && slots[0].Height == height && slots[0].Texture.Description.Format == format)
                {
                    return;
                }

                if (slots.Any(static slot => slot.State is D3D11PublicationSlotState.ProducerWriting or D3D11PublicationSlotState.Quarantined))
                {
                    throw new InvalidOperationException("The G2 GPU publication pool cannot resize uncompleted or quarantined slots.");
                }
            }

            var replacement = new Slot[1];
            replacement[0] = CreateSlot(width, height, format);
            var previous = slots;
            slots = replacement;
            nextSlot = 0;
            if (previous is not null)
            {
                for (var index = previous.Length - 1; index >= 0; index--)
                {
                    Retire(previous[index]);
                }
            }
        }

        private Slot CreateSlot(int width, int height, Format format)
        {
            var memory = InputResourceMemory.Reserve(capacity, checked((long)width * height * 16), 0, "video-publication-slot");
            ID3D11Texture2D? texture = null;
            try
            {
                BeforeTextureAllocationForTests?.Invoke(width, height);
                texture = device.CreateTexture2D(new Texture2DDescription(
                    format,
                    width,
                    height,
                    mipLevels: 1,
                    bindFlags: BindFlags.ShaderResource | BindFlags.UnorderedAccess | BindFlags.RenderTarget));
                memory?.Commit();
                using var surface = texture.QueryInterface<IDXGISurface>();
                var bitmap = d2dContext.CreateBitmapFromDxgiSurface(
                    surface,
                    CanonicalDirect2DBitmapFormat.CreateProperties(format));
                return new Slot(texture, bitmap, width, height, memory);
            }
            catch
            {
                try
                {
                    texture?.Dispose();
                }
                catch { memory?.Isolate(); if (texture is { NativePointer: not 0 }) { NativeResourceIsolation.Retain([texture]); } throw; }
                memory?.Dispose();
                throw;
            }
        }

        private sealed class Slot(
            ID3D11Texture2D texture,
            ID2D1Bitmap1 bitmap,
            int width,
            int height, InputMemoryAllocation? memory) : IDisposable
        {
            internal ID3D11Texture2D Texture { get; } = texture;
            internal ID2D1Bitmap1 Bitmap { get; } = bitmap;
            internal int Width { get; } = width;
            internal int Height { get; } = height;
            internal D3D11PublicationSlotState State
            {
                get; set;
            }
            internal long ResourceGeneration
            {
                get; set;
            }
            internal long FrameSequence
            {
                get; set;
            }
            internal bool ProducerCompleted
            {
                get; set;
            }
            internal bool HostLeaseReturned
            {
                get; set;
            }
            internal bool LocalGraphDisconnected
            {
                get; set;
            }
            internal bool Retired
            {
                get; set;
            }
            public void Dispose()
            {
                if (State is D3D11PublicationSlotState.Quarantined or D3D11PublicationSlotState.ProducerWriting)
                {
                    memory?.Isolate();
                    NativeResourceIsolation.Retain([Bitmap, Texture]);
                    return;
                }
                try
                {
                    Bitmap.Dispose();
                    Texture.Dispose();
                }
                catch { memory?.Isolate(); NativeResourceIsolation.Retain(new SharpGen.Runtime.ComObject[] { Bitmap, Texture }.Where(r => r.NativePointer != 0)); throw; }
                memory?.Dispose();
            }
        }
    }

    internal sealed class D3D11PublicationTargetLease : IDisposable
    {
        private D3D11SameDeviceTexturePool? owner;
        private readonly int index;

        internal D3D11PublicationTargetLease(
            D3D11SameDeviceTexturePool owner,
            int index,
            ID3D11Texture2D texture)
        {
            this.owner = owner;
            this.index = index;
            Texture = texture;
        }

        internal ID3D11Texture2D Texture
        {
            get;
        }

        internal SourceRgbPublicationCandidate Complete(
            string providerId,
            string selectionReason)
        {
            var current = owner ?? throw new InvalidOperationException("The G2 target lease is closed.");
            var candidate = current.Complete(index, providerId, selectionReason);
            owner = null;
            return candidate;
        }

        internal void Quarantine()
        {
            var current = Interlocked.Exchange(ref owner, null);
            current?.Quarantine(index);
        }

        public void Dispose()
        {
            var current = Interlocked.Exchange(ref owner, null);
            current?.Abandon(index);
        }
    }
}
