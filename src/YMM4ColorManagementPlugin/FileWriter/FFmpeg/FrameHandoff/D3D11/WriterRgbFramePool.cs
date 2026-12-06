using System.Collections.Concurrent;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Execution.Memory;
using System.Diagnostics;
using System.IO;
using SharpGen.Runtime;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.FrameHandoff.D3D11
{
    /// <summary>借用した Writer 用 RGB フレームを同期コピーする先として、同じデバイス上に固定数の RGBA32F テクスチャを所有します。</summary>
    internal sealed class WriterRgbFramePool : IDisposable
    {
        private readonly object contextGate = new();
        private readonly BlockingCollection<Slot> available = new(new ConcurrentQueue<Slot>());
        private readonly ConcurrentBag<Slot> quarantinedSlots = [];
        private readonly ID3D11Device device;
        private readonly ID3D11DeviceContext context;
        private readonly ID3D11Multithread queueProtection;
        private readonly nint deviceIdentity;
        private readonly long adapterLuid;
        private readonly long deviceGeneration;
        private readonly AdapterResourceIdentity adapter;
        private readonly GpuAdapterDiagnostics? adapterDiagnostics;
        private readonly CancellationToken cancellation;
        private readonly int width, height;
        private readonly WriterMemoryServices memoryServices;
        private readonly Format inputFormat;
        private long submittedCopies;
        private int disposed, quarantined, cleanupFailures;
        internal sealed class Slot(int index, ID3D11Texture2D texture, ID3D11ShaderResourceView shaderView, ID3D11Query completion, IResourceMemoryAllocation? memory) : IDisposable
        {
            internal readonly int Index = index;
            internal readonly ID3D11Texture2D Texture = texture;
            internal readonly ID3D11ShaderResourceView ShaderView = shaderView;
            internal readonly ID3D11Query Completion = completion;
            internal long Generation;
            internal int State;
            internal void IsolateMemory() => memory?.Isolate();
            public void Dispose()
            {
                var failures = new List<Exception>();
                DisposeOwned(Completion, "completion", failures);
                DisposeOwned(ShaderView, "shader-view", failures);
                DisposeOwned(Texture, "default-texture", failures);
                if (failures.Count != 0)
                {
                    IsolateMemory();
                    NativeResourceIsolation.Retain(new ComObject[] { Completion, ShaderView, Texture }.Where(r => r.NativePointer != 0));
                    throw new AggregateException("GPU handoff slot cleanup failed.", failures);
                }
                memory?.Dispose();
            }
        }
        internal sealed class Frame : IDisposable
        {
            private WriterRgbFramePool? owner;
            private Slot? slot;
            internal readonly long Generation;
            internal Frame(WriterRgbFramePool owner, Slot slot, long generation)
            {
                this.owner = owner;
                this.slot = slot;
                Generation = generation;
            }
            internal Slot RequireSlot() => slot ?? throw new ObjectDisposedException(nameof(Frame));
            internal void Quarantine()
            {
                var value = Interlocked.Exchange(ref slot, null);
                var pool = Interlocked.Exchange(ref owner, null);
                if (value is not null && pool is not null)
                {
                    pool.Quarantine(value);
                }
            }
            public void Dispose()
            {
                var value = Interlocked.Exchange(ref slot, null);
                var pool = Interlocked.Exchange(ref owner, null);
                if (value is not null && pool is not null)
                {
                    pool.Return(value);
                }
            }
        }
        private WriterRgbFramePool(ID3D11Device sourceDevice, AdapterResourceIdentity adapter, GpuAdapterDiagnostics? adapterDiagnostics,
            long deviceGeneration, int width, int height, int capacity, CancellationToken cancellation, WriterMemoryServices? memoryServices)
        {
            if (adapter.Luid == 0 || deviceGeneration <= 0)
            {
                throw WriterFrameTransferRejection.Create(
                WriterFrameTransferRejectionReason.UnknownGpuIdentity, "GPU handoff requires known adapter and device generations.");
            }

            if (capacity is < 1 or > 3)
            {
                throw new ArgumentOutOfRangeException(nameof(capacity), "GPU handoff requires one, two, or three slots.");
            }

            this.memoryServices = memoryServices ?? WriterMemoryServices.Standalone(sourceDevice);
            device = sourceDevice.QueryInterface<ID3D11Device>();
            context = null!;
            queueProtection = null!;
            deviceIdentity = device.NativePointer;
            this.adapter = adapter;
            this.adapterDiagnostics = adapterDiagnostics;
            adapterLuid = adapter.Luid;
            this.deviceGeneration = deviceGeneration;
            this.cancellation = cancellation;
            this.width = width;
            this.height = height;
            inputFormat = Format.R32G32B32A32_Float;
            try
            {
                context = device.ImmediateContext.QueryInterface<ID3D11DeviceContext>();
                WriterRgbFramePoolConstructionTestHooks.Inject("before-queue-protection");
                queueProtection = context.QueryInterface<ID3D11Multithread>();
                WriterRgbFramePoolConstructionTestHooks.Inject("after-queue-protection");
                queueProtection.SetMultithreadProtected(true);
                for (int i = 0; i < capacity; i++)
                {
                    var common = new Texture2DDescription { Width = width, Height = height, MipLevels = 1, ArraySize = 1, Format = inputFormat, SampleDescription = new(1, 0) };
                    ID3D11Texture2D? texture = null;
                    ID3D11ShaderResourceView? shaderView = null;
                    ID3D11Query? query = null;
                    var constructionStage = $"slot-{i}-default-texture";
                    IResourceMemoryAllocation? memory = null;
                    try
                    {
                        memory = this.memoryServices.Reserve(checked((long)width * height * 16), 0, "writer-handoff-slot");
                        texture = device.CreateTexture2D(common with
                        {
                            Usage = ResourceUsage.Default,
                            BindFlags = BindFlags.ShaderResource
                        });
                        memory?.Commit();
                        WriterRgbFramePoolConstructionTestHooks.Inject($"slot-{i}-after-default-texture");
                        constructionStage = $"slot-{i}-shader-view";
                        shaderView = device.CreateShaderResourceView(texture);
                        WriterRgbFramePoolConstructionTestHooks.Inject($"slot-{i}-after-shader-view");
                        constructionStage = $"slot-{i}-completion";
                        query = device.CreateQuery(QueryType.Event);
                        WriterRgbFramePoolConstructionTestHooks.Inject($"slot-{i}-after-completion");
                        available.Add(new(i, texture, shaderView, query, memory));
                        texture = null;
                        shaderView = null;
                        query = null;
                        memory = null;
                    }
                    catch (Exception constructionError)
                    {
                        var primary = constructionError is SharpGenException native && native.HResult == unchecked((int)0x887A0004)
                            ? new WriterRgbFramePoolResourceCapabilityException(constructionStage, native)
                            : constructionError;
                        var failures = new List<Exception> { primary };
                        DisposeOwned(query, "completion", failures);
                        DisposeOwned(shaderView, "shader-view", failures);
                        DisposeOwned(texture, "default-texture", failures);
                        if (failures.Count > 1)
                        {
                            memory?.Isolate();
                        }

                        memory?.Dispose();
                        if (failures.Count == 1)
                        {
                            throw primary;
                        }

                        throw new AggregateException("GPU handoff pool construction rollback failed.", failures);
                    }
                }
            }
            catch (Exception constructionError)
            {
                try
                {
                    Dispose();
                }
                catch (Exception cleanupError)
                {
                    throw new AggregateException("GPU handoff pool construction and cleanup failed.", constructionError, cleanupError);
                }
                throw;
            }
        }
        internal static WriterRgbFramePool Create(ID2D1Bitmap1 bitmap, long deviceGeneration, int capacity, CancellationToken cancellation, Func<ID3D11Device, object[]>? createMemory = null)
        {
            using var surface = bitmap.Surface;
            using var texture = surface.QueryInterface<ID3D11Texture2D>();
            using var sourceDevice = texture.Device;
            var actual = D3D11AdapterIdentityReader.TryReadResourceIdentity(sourceDevice)
                ?? throw WriterFrameTransferRejection.Create(WriterFrameTransferRejectionReason.UnknownGpuIdentity, "GPU handoff requires actual adapter identity.");
            var memory = createMemory is null ? null : new WriterMemoryServices(createMemory(sourceDevice));
            return new(sourceDevice, actual, D3D11AdapterIdentityReader.TryReadDiagnostics(sourceDevice), deviceGeneration, bitmap.PixelSize.Width, bitmap.PixelSize.Height, capacity, cancellation, memory);
        }
        internal WriterMemoryServices Memory => memoryServices;
        internal long AdapterLuid => adapterLuid;
        internal Frame CopyFrom(ID2D1Bitmap1 bitmap, long generation, long actualDeviceGeneration, IWriterPipelineStageObserver? timing = null, Action? abandonSource = null)
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);
            ThrowIfQuarantined();
            if (actualDeviceGeneration != deviceGeneration)
            {
                throw new InvalidDataException("GPU handoff device generation changed within the job.");
            }

            Action abandon = abandonSource ?? (() => { });
            timing?.SetGpuIdentity(adapterLuid, adapterDiagnostics?.Description, adapterDiagnostics?.VendorId ?? 0, adapterDiagnostics?.DeviceId ?? 0, adapter.Luid);
            Slot slot;
            while (!available.TryTake(out slot!, 50))
            {
                cancellation.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(disposed != 0, this);
                ThrowIfQuarantined();
            }
            if (Interlocked.CompareExchange(ref slot.State, 1, 0) != 0)
            {
                throw new InvalidOperationException("GPU frame slot was not free.");
            }

            var submitted = false;
            var completed = false;
            ID2D1Bitmap1? sourceRetention = null;
            try
            {
                ThrowIfQuarantined();
                using var surface = bitmap.Surface;
                using var source = surface.QueryInterface<ID3D11Texture2D>();
                using var sourceDevice = source.Device;
                if (sourceDevice.NativePointer != deviceIdentity)
                {
                    throw new InvalidDataException("GPU handoff requires the exact same D3D11 device.");
                }

                var desc = source.Description;
                if (desc.Width != width || desc.Height != height || desc.Format != inputFormat || desc.MipLevels != 1 || desc.ArraySize != 1 || desc.SampleDescription.Count != 1)
                {
                    throw new InvalidDataException("GPU handoff source texture layout is unsupported.");
                }

                lock (contextGate)
                {
                    queueProtection.Enter();
                    try
                    {
                        cancellation.ThrowIfCancellationRequested();
                        timing?.MarkCopyStart();
                        sourceRetention = bitmap.QueryInterface<ID2D1Bitmap1>();
                        submitted = true;
                        context.CopyResource(slot.Texture, source);
                        context.End(slot.Completion);
                        Interlocked.Increment(ref submittedCopies);
                        var watch = Stopwatch.StartNew();
                        while (!context.IsDataAvailable(slot.Completion))
                        {
                            cancellation.ThrowIfCancellationRequested();
                            if (watch.Elapsed > TimeSpan.FromSeconds(10))
                            {
                                throw new TimeoutException("GPU handoff copy completion timed out.");
                            }

                            Thread.Yield();
                        }
                        completed = true;
                        sourceRetention.Dispose();
                        sourceRetention = null;
                        timing?.MarkCopyEnd();
                    }
                    finally { queueProtection.Leave(); }
                }
                slot.Generation = generation;
                if (Interlocked.CompareExchange(ref slot.State, 2, 1) != 1)
                {
                    throw new InvalidOperationException("GPU frame slot copy state is invalid.");
                }

                timing?.SetWriterHandoff("writer-owned-gpu-copy");
                return new(this, slot, generation);
            }
            catch
            {
                if (submitted && !completed)
                {
                    abandon();
                    Quarantine(slot);
                    if (sourceRetention is not null)
                    {
                        NativeResourceIsolation.Retain([sourceRetention]);
                        sourceRetention = null;
                    }
                }
                else
                {
                    ReturnRented(slot);
                }

                sourceRetention?.Dispose();
                throw;
            }
        }
        internal ID3D11Device Device => device;
        internal T UseFrame<T>(Frame frame, Func<ID3D11DeviceContext, ID3D11ShaderResourceView, CancellationToken, T> use)
        {
            ArgumentNullException.ThrowIfNull(use);
            var slot = frame.RequireSlot();
            if (slot.Generation != frame.Generation || Volatile.Read(ref slot.State) != 2)
            {
                throw new InvalidOperationException("GPU frame generation is stale.");
            }

            lock (contextGate)
            {
                queueProtection.Enter();
                try
                {
                    return use(context, slot.ShaderView, cancellation);
                }
                finally { queueProtection.Leave(); }
            }
        }
        private void ReturnRented(Slot slot)
        {
            if (Interlocked.CompareExchange(ref slot.State, 0, 1) != 1)
            {
                throw new InvalidOperationException("GPU rented slot state is invalid.");
            }

            available.Add(slot);
        }
        private void Return(Slot slot)
        {
            if (Interlocked.CompareExchange(ref slot.State, 0, 2) != 2)
            {
                throw new InvalidOperationException("GPU completed slot state is invalid.");
            }

            available.Add(slot);
        }
        private void Quarantine(Slot slot)
        {
            var prior = Interlocked.Exchange(ref slot.State, 3);
            if (prior == 3)
            {
                return;
            }

            Interlocked.Increment(ref quarantined);
            quarantinedSlots.Add(slot);
        }
        private void ThrowIfQuarantined()
        {
            if (Volatile.Read(ref quarantined) != 0)
            {
                throw new InvalidOperationException("GPU frame handoff stopped after a frame's completion became unknown.");
            }
        }
        internal int AvailableCount => available.Count;
        internal int QuarantinedCount => Volatile.Read(ref quarantined);
        internal int CleanupFailureCount => Volatile.Read(ref cleanupFailures);
        internal long SubmittedCopyCount => Volatile.Read(ref submittedCopies);
        private static void DisposeOwned(IDisposable? resource, string owner, List<Exception> failures)
        {
            if (resource is null)
            {
                return;
            }

            try
            {
                resource.Dispose();
            }
            catch (Exception ex) { failures.Add(ex); }
            try
            {
                WriterRgbFramePoolConstructionTestHooks.ObserveDisposed(owner);
            }
            catch (Exception ex) { failures.Add(ex); }
        }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            var failures = new List<Exception>();
            while (available.TryTake(out var slot))
            {
                try
                {
                    slot.Dispose();
                }
                catch (Exception ex) { failures.Add(ex); }
            }

            var unknown = new List<ComObject>();
            while (quarantinedSlots.TryTake(out var isolated))
            {
                isolated.IsolateMemory();
                unknown.Add(isolated.Texture);
                unknown.Add(isolated.ShaderView);
                unknown.Add(isolated.Completion);
            }
            try
            {
                available.Dispose();
            }
            catch (Exception ex) { failures.Add(ex); }
            if (unknown.Count != 0)
            {
                unknown.Add(queueProtection);
                unknown.Add(context);
                unknown.Add(device);
                NativeResourceIsolation.Retain(unknown);
            }
            else
            {
                try
                {
                    queueProtection?.Dispose();
                }
                catch (Exception ex) { failures.Add(ex); }
                try
                {
                    context?.Dispose();
                }
                catch (Exception ex) { failures.Add(ex); }
                try
                {
                    device.Dispose();
                }
                catch (Exception ex) { failures.Add(ex); }
            }
            if (failures.Count != 0)
            {
                Interlocked.Add(ref cleanupFailures, failures.Count);
                throw new AggregateException("GPU frame pool cleanup failed.", failures);
            }
        }
    }

    internal sealed class WriterRgbFramePoolResourceCapabilityException(string stage, SharpGen.Runtime.SharpGenException inner) : NotSupportedException("GPU handoff pool resource creation is unsupported at " + stage + " (dxgi-error-unsupported, 0x887A0004).", inner)
    {
        internal string Stage { get; } = stage;
    }
}
