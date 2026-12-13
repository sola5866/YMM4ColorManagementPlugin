// 同じD3D11デバイスで使う公開用テクスチャーを再利用する。
using Vortice.DCommon;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Retirement;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Contracts;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Diagnostics;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.InputFormats;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.Submission;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.VideoOutput;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Gpu.D3D11
{
    internal sealed class D3D11SameDeviceTexturePool : IDisposable
    {
        internal static Action<int, int>? BeforeTextureAllocationForTests;
        private readonly object gate = new();
        private readonly ID3D11Device device;
        private readonly InputGpuMemoryBudget? capacity;
        private readonly ID2D1DeviceContext d2dContext;
        private readonly long adapterLuid;
        private readonly long deviceGeneration;
        private readonly long publicationDevice, publicationQueue;
        internal bool MatchesPublicationQueue(long deviceIdentity, long queueIdentity)
            => deviceIdentity == publicationDevice && queueIdentity == publicationQueue;
        private readonly D3D11GpuPublicationSnapshotValidator validator;
        private readonly D3D11PublicationSurfaceBudget physicalSurfaces;
        private readonly List<Slot> slots = [];
        private readonly List<Slot> retiredSlots = [];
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
            physicalSurfaces = new(deviceGeneration);
            validator = new(adapterLuid, deviceGeneration);
            using var nativeDevice = device.QueryInterface<ID3D11Device1>();
            using var immediate = nativeDevice.ImmediateContext;
            using var queue = immediate.QueryInterface<ID3D11DeviceContext>();
            publicationDevice = nativeDevice.NativePointer.ToInt64();
            publicationQueue = queue.NativePointer.ToInt64();
        }

        /// <summary>公開用テクスチャーへの書き込み権を借りる。呼び出し元は公開または破棄で返却する。</summary>
        internal D3D11PublicationTargetLease Acquire(int width, int height, Format format = Format.R32G32B32A32_Float)
            => AcquireCore(width, height, format, bridge: null)!;

        internal D3D11PublicationTargetLease? TryAcquireShared(D3D11CrossDeviceCanonicalBridge bridge, int width, int height)
            => AcquireCore(width, height, Format.R32G32B32A32_Float, bridge);

        private D3D11PublicationTargetLease? AcquireCore(int width, int height, Format format, D3D11CrossDeviceCanonicalBridge? bridge)
        {
            var checkedCompletions = false;
            while (true)
            {
                (Slot Slot, D3D11PendingCanonicalCompletion Completion)[] pending;
                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(disposed, this);
                    ValidateDimensions(width, height, format);
                    if (bridge is { SupportsDirectPublication: false })
                    {
                        return null;
                    }

                    RetireMismatched(width, height, bridge);
                    foreach (var slot in slots)
                    {
                        if (slot.State == D3D11PublicationSlotState.Available && (slot.Shared is null) == (bridge is null))
                        {
                            return BeginWriting(slot);
                        }
                    }

                    pending = checkedCompletions || physicalSurfaces.HasCapacity ? [] : FindReturnedSlotsWithPendingProducer();
                    if (pending.Length == 0)
                    {
                        var created = bridge is null ? CreateSlot(width, height, format) : TryCreateSharedSlot(bridge, width, height);
                        if (created is null)
                        {
                            return null;
                        }

                        slots.Add(created);
                        return BeginWriting(created);
                    }
                }

                // 枠が埋まったときは、返却済みの面だけ完了を一度確認する。退役が返す資源を
                // ロックの外で解放し、監視タイマーや Task の継続を待たずにプールへ反映する。
                foreach (var (slot, completion) in pending)
                {
                    completion.TryCollectRetirement();
                    lock (gate)
                    {
                        ApplyProducerCompletion(slot, completion, collectedDuringAcquire: true);
                    }
                }
                checkedCompletions = true;
            }
        }

        private (Slot Slot, D3D11PendingCanonicalCompletion Completion)[] FindReturnedSlotsWithPendingProducer() =>
            [.. slots.Concat(retiredSlots)
                .Where(static slot => slot.PendingProducer is not null && slot.LocalGraphDisconnected && slot.HostLeaseReturned
                    && slot.PendingReads == 0 && !slot.ConsumerReadFailed)
                .Select(static slot => (slot, slot.PendingProducer!))];

        private Slot? TryCreateSharedSlot(D3D11CrossDeviceCanonicalBridge bridge, int width, int height)
        {
            var shared = bridge.TryCreateSharedPublicationSurface(this, width, height);
            if (shared is null)
            {
                return null;
            }

            ID2D1Bitmap1? bitmap = null;
            try
            {
                using var surface = shared.ConsumerTexture.QueryInterface<IDXGISurface>();
                bitmap = d2dContext.CreateBitmapFromDxgiSurface(surface,
                    CanonicalDirect2DBitmapFormat.CreateProperties(Format.R32G32B32A32_Float));
                ValidateFp32Bitmap(bitmap, width, height);
            }
            catch (Exception error)
            {
                try
                {
                    bitmap?.Dispose();
                    shared.Dispose();
                }
                catch
                {
                    shared.Isolate();
                    if (bitmap is { NativePointer: not 0 })
                    {
                        NativeResourceIsolation.Retain([bitmap]);
                    }
                    throw;
                }
                if (bridge.TryDisableDirectPublication(error))
                {
                    return null;
                }

                throw;
            }

            return new Slot(shared.ConsumerTexture, bitmap, width, height, memory: null, physicalSurface: null,
                bitmapDescriptionValidated: true, shared);
        }

        private D3D11PublicationTargetLease BeginWriting(Slot slot)
        {
            var target = new D3D11PublicationTargetLease(this, slot);
            slot.State = D3D11PublicationSlotState.ProducerWriting;
            slot.ProducerCompleted = false;
            slot.ProducerFailed = false;
            slot.HostLeaseReturned = false;
            slot.LocalGraphDisconnected = false;
            slot.PendingReads = 0;
            slot.ConsumerReadFailed = false;
            return target;
        }

        internal SourceRgbPublicationCandidate Complete(
            Slot slot,
            string providerId,
            string selectionReason,
            D3D11PendingCanonicalCompletion? pendingProducer = null, Action<Task>? trackOrderedCleanup = null,
            bool integerConstructionValidated = false)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                RequireWritingSlot(slot);
                var resource = checked(++resourceGeneration);
                var sequence = checked(++frameSequence);
                slot.ResourceGeneration = resource;
                slot.FrameSequence = sequence;
                var snapshot = new CanonicalNativeResourceSnapshot(
                    CanonicalNativeResourceKind.Direct2DBitmap,
                    slot.Bitmap.NativePointer.ToInt64(),
                    (pendingProducer is not null, slot.Shared is not null) switch
                    {
                        (true, true) => CanonicalNativeSynchronization.SharedSurfaceConsumerOrdered,
                        (true, false) => CanonicalNativeSynchronization.SameDeviceConsumerOrdered,
                        (false, true) => CanonicalNativeSynchronization.SharedSurfaceSynchronous,
                        _ => CanonicalNativeSynchronization.SameDeviceSynchronous,
                    },
                    ProducerCompleted: pendingProducer is null,
                    adapterLuid,
                    deviceGeneration,
                    resource,
                    Subresource: 0,
                    FrameSequence: sequence,
                    PublicationDevice: publicationDevice,
                    PublicationQueue: publicationQueue,
                    BitmapDescriptionValidated: slot.BitmapDescriptionValidated,
                    IntegerConstructionValidated: integerConstructionValidated);
                if (!validator.TryAccept(snapshot, out var reason, hasConsumerWait: pendingProducer is not null))
                {
                    slot.State = D3D11PublicationSlotState.Quarantined;
                    CountQuarantine(slot);
                    throw new InvalidOperationException($"The G2 GPU publication snapshot was rejected: {reason}.");
                }

                ID2D1Bitmap1? leasedBitmap = null;
                try
                {
                    leasedBitmap = slot.Bitmap.QueryInterface<ID2D1Bitmap1>();
                    slot.State = pendingProducer is null ? D3D11PublicationSlotState.ProducerComplete : D3D11PublicationSlotState.ConsumerOrdered;
                    if (pendingProducer is null)
                    {
                        MarkProducerComplete();
                    }
                    var candidate = new SourceRgbPublicationCandidate(
                        leasedBitmap,
                        slot.Width,
                        slot.Height,
                        CanonicalExecutionBackend.GpuCanonical,
                        providerId,
                        selectionReason,
                        snapshot,
                        () => ReturnHostLease(slot, resource, leasedBitmap),
                        () => DisconnectLocalGraph(slot, resource),
                        pendingProducer is null ? null : () => pendingProducer.IsUsableOnConsumer,
                        () => BeginConsumerRead(slot, resource),
                        () => MarkConsumerReadUnknown(slot, resource),
                        () => IsConsumerReadFailed(slot, resource));
                    CanonicalPublicationMetrics.RecordGpuPublication();
                    VideoInputResourceInventory.GpuLeaseStarted();
                    if (pendingProducer is not null)
                    {
                        slot.PendingProducer = pendingProducer;
                        var producerRetirement = ObserveProducerAsync(slot, pendingProducer);
                        trackOrderedCleanup?.Invoke(producerRetirement);
                    }
                    return candidate;
                }
                catch
                {
                    leasedBitmap?.Dispose();
                    slot.State = D3D11PublicationSlotState.Quarantined;
                    CountQuarantine(slot);
                    throw;
                }

                void MarkProducerComplete()
                {
                    slot.ProducerCompleted = true;
                    D3D11GpuRetirementEventSource.Log.ProducerCompleted(sequence, slot.Bitmap.NativePointer.ToInt64(), deviceGeneration, resource);
                }
            }
        }

        private async Task ObserveProducerAsync(Slot slot, D3D11PendingCanonicalCompletion pending)
        {
            try
            {
                await pending.Completion.ConfigureAwait(false);
            }
            finally
            {
                lock (gate)
                {
                    ApplyProducerCompletion(slot, pending);
                }
            }
        }

        private void ApplyProducerCompletion(Slot slot, D3D11PendingCanonicalCompletion pending, bool collectedDuringAcquire = false)
        {
            if (slot.State != D3D11PublicationSlotState.ConsumerOrdered || !ReferenceEquals(slot.PendingProducer, pending)
                || !pending.Completion.IsCompleted)
            {
                return;
            }

            slot.PendingProducer = null;
            slot.ProducerCompleted = pending.CompletedSuccessfully;
            slot.ProducerFailed = !slot.ProducerCompleted;
            if (slot.ProducerCompleted)
            {
                slot.State = D3D11PublicationSlotState.ProducerComplete;
                D3D11GpuRetirementEventSource.Log.ProducerCompleted(
                    slot.FrameSequence, slot.Bitmap.NativePointer.ToInt64(), deviceGeneration, slot.ResourceGeneration);
                if (collectedDuringAcquire && VideoInputRuntimeDiagnostics.IsEnabled)
                {
                    VideoInputRuntimeDiagnostics.Write(new
                    {
                        kind = "video-input-publication-completion-collected",
                        processId = Environment.ProcessId,
                        deviceGeneration,
                        frameId = GpuWaitProbe.CurrentFrameId,
                        slot.ResourceGeneration,
                        slot.FrameSequence,
                    });
                }
            }
            else
            {
                CountQuarantine(slot);
            }

            TryRelease(slot);
        }

        internal void Abandon(Slot slot)
        {
            lock (gate)
            {
                if (slot.State == D3D11PublicationSlotState.Quarantined)
                {
                    return;
                }

                RequireWritingSlot(slot);
                slot.State = D3D11PublicationSlotState.Available;
                slot.ProducerCompleted = false;
                if (slot.Retired)
                {
                    retiredSlots.Remove(slot);
                    DisposeSlot(slot);
                }
            }
        }

        internal void Quarantine(Slot slot)
        {
            lock (gate)
            {
                if (slot.State == D3D11PublicationSlotState.Quarantined)
                {
                    return;
                }

                RequireWritingSlot(slot);

                slot.State = D3D11PublicationSlotState.Quarantined;
                CountQuarantine(slot);
                if (slot.Retired)
                {
                    // プールを閉じた後は異常な書き込み先を隔離し、物理枠の予約も残す。
                    retiredSlots.Remove(slot);
                    DisposeSlot(slot);
                }
            }
        }

        internal Action QuarantinePendingCompletion(Slot slot)
        {
            lock (gate)
            {
                RequireWritingSlot(slot);
                slot.State = D3D11PublicationSlotState.Quarantined;
                slot.AwaitingQuarantineCompletion = true;
                CountQuarantine(slot);
            }

            return () =>
            {
                lock (gate)
                {
                    if (!slot.AwaitingQuarantineCompletion)
                    {
                        return;
                    }

                    slot.AwaitingQuarantineCompletion = false;
                    slots.Remove(slot);
                    retiredSlots.Remove(slot);
                    // 両側のキューを確認した面は、隔離先へ移さず解放できる。
                    slot.State = D3D11PublicationSlotState.Available;
                    DisposeSlot(slot);
                }
            };
        }

        internal IReadOnlyList<D3D11PublicationSlotState> CaptureStates()
        {
            lock (gate)
            {
                return slots.Concat(retiredSlots).Select(static slot => slot.ReportedState).ToArray();
            }
        }

        internal IReadOnlyList<D3D11PublicationRetirementSnapshot> CaptureRetirementSnapshots()
        {
            lock (gate)
            {
                return slots.Concat(retiredSlots).Select(static slot => new D3D11PublicationRetirementSnapshot(
                        slot.ReportedState,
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
                var owned = slots.ToArray();
                slots.Clear();
                for (var index = owned.Length - 1; index >= 0; index--)
                {
                    Retire(owned[index]);
                }

            }
        }

        private void ReturnHostLease(Slot slot, long generation, ID2D1Bitmap1 bitmap)
        {
            bitmap.Dispose();
            lock (gate)
            {
                if (slot.State is not (D3D11PublicationSlotState.ProducerComplete or D3D11PublicationSlotState.ConsumerOrdered)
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
                if (slot.State is not (D3D11PublicationSlotState.ProducerComplete or D3D11PublicationSlotState.ConsumerOrdered)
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
            if ((slot.ProducerCompleted || slot.ProducerFailed) && slot.HostLeaseReturned
                && slot.LocalGraphDisconnected && slot.PendingReads == 0)
            {
                var isolate = slot.ProducerFailed || slot.ConsumerReadFailed;
                slot.State = isolate ? D3D11PublicationSlotState.Quarantined : D3D11PublicationSlotState.Available;
                if (slot.Retired)
                {
                    retiredSlots.Remove(slot);
                    DisposeSlot(slot);
                }
                else if (!isolate)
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

        private Action<bool> BeginConsumerRead(Slot slot, long generation)
        {
            lock (gate)
            {
                if (slot.State is not (D3D11PublicationSlotState.ProducerComplete or D3D11PublicationSlotState.ConsumerOrdered)
                    || slot.ResourceGeneration != generation || slot.HostLeaseReturned || slot.ConsumerReadFailed || slot.ProducerFailed)
                {
                    throw new InvalidOperationException("The publication is unavailable for a new consumer read.");
                }

                slot.PendingReads = checked(slot.PendingReads + 1);
            }

            var returned = false;
            return completed =>
            {
                lock (gate)
                {
                    if (returned)
                    {
                        return;
                    }

                    returned = true;
                    slot.PendingReads--;
                    if (!completed)
                    {
                        slot.ConsumerReadFailed = true;
                        CountQuarantine(slot);
                    }
                    TryRelease(slot);
                }
            };
        }

        private void MarkConsumerReadUnknown(Slot slot, long generation)
        {
            lock (gate)
            {
                if (slot.State is (D3D11PublicationSlotState.ProducerComplete or D3D11PublicationSlotState.ConsumerOrdered)
                    && slot.ResourceGeneration == generation)
                {
                    slot.ConsumerReadFailed = true;
                    CountQuarantine(slot);
                    TryRelease(slot);
                }
            }
        }

        private bool IsConsumerReadFailed(Slot slot, long generation)
        {
            lock (gate)
            {
                return slot.ResourceGeneration != generation || slot.ConsumerReadFailed || slot.ProducerFailed;
            }
        }

        private static void CountQuarantine(Slot slot)
        {
            if (!slot.CountedQuarantined)
            {
                slot.CountedQuarantined = true;
                VideoInputResourceInventory.GpuSlotQuarantined();
            }
        }

        private static void DisposeSlot(Slot slot)
        {
            try { slot.Dispose(); }
            finally
            {
                if (slot.CountedQuarantined)
                {
                    slot.CountedQuarantined = false;
                    VideoInputResourceInventory.GpuQuarantinedSlotsDisposed(1);
                }
            }
        }

        private void Retire(Slot slot)
        {
            if (slot.State is D3D11PublicationSlotState.ProducerWriting
                or D3D11PublicationSlotState.ProducerComplete or D3D11PublicationSlotState.ConsumerOrdered
                || slot.AwaitingQuarantineCompletion)
            {
                // ホストとローカル描画グラフの返却通知がそろうまで、以前のネイティブ画像を保持する。
                // 画像サイズの変更や Dispose 後も、同じ条件で保持する。
                slot.Retired = true;
                retiredSlots.Add(slot);
            }
            else
            {
                DisposeSlot(slot);
            }
        }

        private void RequireWritingSlot(Slot slot)
        {
            if (slot.State != D3D11PublicationSlotState.ProducerWriting || (!slots.Contains(slot) && !retiredSlots.Contains(slot)))
            {
                throw new InvalidOperationException("The G2 GPU publication target lease is no longer writable.");
            }
        }

        private static void ValidateDimensions(int width, int height, Format format)
        {
            if (width <= 0 || height <= 0 || format != Format.R32G32B32A32_Float)
            {
                throw new ArgumentOutOfRangeException(nameof(width));
            }
        }

        private void RetireMismatched(int width, int height, D3D11CrossDeviceCanonicalBridge? bridge = null)
        {
            for (var index = slots.Count - 1; index >= 0; index--)
            {
                var slot = slots[index];
                if (slot.State is D3D11PublicationSlotState.ProducerWriting or D3D11PublicationSlotState.Quarantined)
                {
                    continue;
                }

                if (slot.Width != width || slot.Height != height
                    || (bridge is not null && slot.Shared is { } shared && !bridge.CanReuseSharedPublicationSurface(shared)))
                {
                    slots.RemoveAt(index);
                    Retire(slot);
                }
            }
        }

        internal (int Live, int Peak, long LiveBytes, long PeakBytes) CapturePhysicalSurfaces() => physicalSurfaces.Capture();

        internal D3D11PublicationSurfaceBudget.Surface ReservePhysicalSurface(int width, int height, string kind)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (!physicalSurfaces.HasCapacity)
                {
                    // 異なる経路の未使用面は、新しい物理面を作る前に解放する。
                    var index = slots.FindIndex(static slot => slot.State == D3D11PublicationSlotState.Available);
                    if (index >= 0)
                    {
                        var available = slots[index];
                        slots.RemoveAt(index);
                        Retire(available);
                    }
                }

                if (!physicalSurfaces.HasCapacity && VideoInputRuntimeDiagnostics.IsEnabled)
                {
                    VideoInputRuntimeDiagnostics.Write(new
                    {
                        kind = "video-input-publication-busy",
                        processId = Environment.ProcessId,
                        deviceGeneration,
                        frameId = GpuWaitProbe.CurrentFrameId,
                        slots = slots.Concat(retiredSlots).Select(static slot => new
                        {
                            state = slot.ReportedState.ToString(),
                            slot.Retired,
                            slot.ProducerCompleted,
                            slot.ProducerFailed,
                            slot.LocalGraphDisconnected,
                            slot.HostLeaseReturned,
                            slot.PendingReads,
                            slot.ConsumerReadFailed,
                            slot.ResourceGeneration,
                            slot.FrameSequence,
                        }).ToArray(),
                    });
                }

                return physicalSurfaces.Reserve(width, height, kind);
            }
        }

        private Slot CreateSlot(int width, int height, Format format)
        {
            var physicalSurface = ReservePhysicalSurface(width, height, "local");
            InputMemoryAllocation? memory = null;
            ID3D11Texture2D? texture = null;
            ID2D1Bitmap1? bitmap = null;
            try
            {
                memory = InputResourceMemory.Reserve(capacity, checked((long)width * height * 16), 0, "video-publication-slot");
                BeforeTextureAllocationForTests?.Invoke(width, height);
                texture = device.CreateTexture2D(new Texture2DDescription(
                    format,
                    width,
                    height,
                    mipLevels: 1,
                    bindFlags: BindFlags.ShaderResource | BindFlags.UnorderedAccess | BindFlags.RenderTarget));
                physicalSurface.Commit();
                memory?.Commit();
                using var surface = texture.QueryInterface<IDXGISurface>();
                bitmap = d2dContext.CreateBitmapFromDxgiSurface(
                    surface,
                    CanonicalDirect2DBitmapFormat.CreateProperties(format));
                var verified = format == Format.R32G32B32A32_Float;
                if (verified)
                {
                    ValidateFp32Bitmap(bitmap, width, height);
                }
                return new Slot(texture, bitmap, width, height, memory, physicalSurface, verified);
            }
            catch
            {
                try
                {
                    try
                    {
                        bitmap?.Dispose();
                    }
                    finally { texture?.Dispose(); }
                }
                catch
                {
                    memory?.Isolate();
                    NativeResourceIsolation.Retain(new SharpGen.Runtime.ComObject?[] { bitmap, texture }
                        .OfType<SharpGen.Runtime.ComObject>().Where(resource => resource.NativePointer != 0));
                    throw;
                }
                memory?.Dispose();
                physicalSurface.Dispose();
                throw;
            }
        }

        // ビットマップの作成時に、不変の寸法・形式と消費側デバイスを確認する。
        // スロットを再利用するときは、同じビットマップの確認結果を公開時の世代・連番に載せる。
        private void ValidateFp32Bitmap(ID2D1Bitmap1 bitmap, int width, int height)
        {
            var size = bitmap.PixelSize;
            var format = bitmap.PixelFormat;
            using var colorContext = bitmap.ColorContext;
            using var surface = bitmap.Surface;
            using var dxgi = surface.GetDevice<IDXGIDevice>();
            using var bitmapDevice = dxgi.QueryInterface<ID3D11Device1>();
            if (bitmap.NativePointer == 0 || size.Width != width || size.Height != height
                || format.Format != Format.R32G32B32A32_Float || format.AlphaMode != Vortice.DCommon.AlphaMode.Premultiplied
                || colorContext is not null || bitmapDevice.NativePointer.ToInt64() != publicationDevice)
            {
                throw new InvalidOperationException("video-publication-bitmap-description-mismatch");
            }
        }

        internal sealed class Slot(
            ID3D11Texture2D texture,
            ID2D1Bitmap1 bitmap,
            int width,
            int height, InputMemoryAllocation? memory, D3D11PublicationSurfaceBudget.Surface? physicalSurface, bool bitmapDescriptionValidated,
            D3D11CrossDeviceCanonicalBridge.SharedPublicationSurface? shared = null) : IDisposable
        {
            internal ID3D11Texture2D Texture { get; } = texture;
            internal ID2D1Bitmap1 Bitmap { get; } = bitmap;
            private D3D11ColorEncodingDispatch.ValidatedOutput? shaderOutput;
            internal D3D11ColorEncodingDispatch.ValidatedOutput GetShaderOutput(ID3D11Device device)
            {
                if (shaderOutput is not null)
                {
                    return shaderOutput;
                }

                var view = device.CreateUnorderedAccessView(Texture);
                try
                {
                    shaderOutput = new(Texture, view, null, device.NativePointer, Width, Height, Format.R32G32B32A32_Float);
                    return shaderOutput;
                }
                catch
                {
                    view.Dispose();
                    throw;
                }
            }
            internal int Width { get; } = width;
            internal int Height { get; } = height;
            internal bool BitmapDescriptionValidated { get; } = bitmapDescriptionValidated;
            internal D3D11CrossDeviceCanonicalBridge.SharedPublicationSurface? Shared { get; } = shared;
            internal D3D11PublicationSlotState State
            {
                get; set;
            }
            internal D3D11PublicationSlotState ReportedState =>
                CountedQuarantined ? D3D11PublicationSlotState.Quarantined : State;
            internal bool CountedQuarantined
            {
                get; set;
            }
            internal bool AwaitingQuarantineCompletion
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
            internal D3D11PendingCanonicalCompletion? PendingProducer
            {
                get; set;
            }
            internal bool ProducerCompleted
            {
                get; set;
            }
            internal bool ProducerFailed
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
            internal int PendingReads
            {
                get; set;
            }
            internal bool ConsumerReadFailed
            {
                get; set;
            }
            internal bool Retired
            {
                get; set;
            }
            public void Dispose()
            {
                var outputView = shaderOutput?.View;
                if (State is D3D11PublicationSlotState.Quarantined or D3D11PublicationSlotState.ProducerWriting)
                {
                    memory?.Isolate();
                    Shared?.Isolate();
                    NativeResourceIsolation.Retain(new SharpGen.Runtime.ComObject?[] { Bitmap, Texture, outputView }
                        .OfType<SharpGen.Runtime.ComObject>());
                    return;
                }
                try
                {
                    try
                    {
                        outputView?.Dispose();
                    }
                    finally { Bitmap.Dispose(); }
                    if (Shared is null)
                    {
                        Texture.Dispose();
                    }
                    else
                    {
                        Shared.Dispose();
                    }
                }
                catch
                {
                    memory?.Isolate();
                    Shared?.Isolate();
                    NativeResourceIsolation.Retain(new SharpGen.Runtime.ComObject?[] { Bitmap, Texture, outputView }
                        .OfType<SharpGen.Runtime.ComObject>().Where(resource => resource.NativePointer != 0));
                    throw;
                }
                memory?.Dispose();
                physicalSurface?.Dispose();
            }
        }
    }
}
