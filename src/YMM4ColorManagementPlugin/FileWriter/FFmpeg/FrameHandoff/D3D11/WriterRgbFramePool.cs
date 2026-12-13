using System.Collections.Concurrent;
using System.Diagnostics;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Execution.Memory;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.OutputProcessing.Gpu.D3D11.Completion;
using System.IO;
using SharpGen.Runtime;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.FrameHandoff.D3D11
{
    /// <summary>管理接続の RGBA32F または単体の BGRA8 を受け取り、出力完了まで入力面を専有します。</summary>
    internal sealed class WriterRgbFramePool : IDisposable
    {
        private readonly BlockingCollection<Slot> available = [];
        private readonly ConcurrentBag<Slot> quarantinedSlots = [];
        private readonly ID3D11Device device;
        private readonly nint deviceIdentity;
        private readonly long adapterLuid;
        private readonly AdapterResourceIdentity adapter;
        private readonly GpuAdapterDiagnostics? adapterDiagnostics;
        private readonly CancellationToken cancellation;
        private readonly int width, height;
        private readonly WriterMemoryServices memoryServices;
        private readonly Format inputFormat;
        private long submittedCopies;
        private int disposed, quarantined, cleanupFailures;

        internal sealed class Slot(int index, ID3D11Texture2D texture, ID3D11ShaderResourceView shaderView,
            GpuCompletionPoint? completion, IResourceMemoryAllocation? memory) : IDisposable
        {
            internal readonly int Index = index;
            internal readonly ID3D11Texture2D Texture = texture;
            internal readonly ID3D11ShaderResourceView ShaderView = shaderView;
            internal readonly GpuCompletionPoint? Completion = completion;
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
                    ComObject[] resources = [ShaderView, Texture];
                    if (resources.Any(r => r.NativePointer != 0))
                    {
                        NativeResourceIsolation.Retain(resources.Where(r => r.NativePointer != 0));
                    }
                    throw new AggregateException("GPU handoff slot cleanup failed.", failures);
                }
                memory?.Dispose();
            }
        }
        internal sealed class Frame : IDisposable
        {
            private readonly WriterRgbFramePool owner;
            private Slot? slot;
            internal readonly long Generation;
            internal Frame(WriterRgbFramePool owner, Slot slot, long generation)
            {
                this.owner = owner;
                this.slot = slot;
                Generation = generation;
            }

            internal Slot RequireSlot(WriterRgbFramePool expectedOwner)
            {
                if (owner != expectedOwner)
                {
                    throw new InvalidOperationException("GPU frame belongs to another writer session.");
                }

                return slot ?? throw new ObjectDisposedException(nameof(Frame));
            }

            internal void Quarantine()
            {
                var value = Interlocked.Exchange(ref slot, null);
                if (value is not null)
                {
                    owner.Quarantine(value);
                }
            }

            public void Dispose()
            {
                var value = Interlocked.Exchange(ref slot, null);
                if (value is not null)
                {
                    owner.Return(value);
                }
            }
        }
        private WriterRgbFramePool(ID3D11Device sourceDevice, AdapterResourceIdentity adapter, GpuAdapterDiagnostics? adapterDiagnostics,
            int width, int height, int capacity, CancellationToken cancellation, WriterMemoryServices? memoryServices,
            Format inputFormat, bool useQuery = false)
        {
            if (adapter.Luid == 0)
            {
                throw WriterFrameTransferRejection.Create(
                WriterFrameTransferRejectionReason.UnknownGpuIdentity, "GPU handoff requires a known adapter.");
            }

            if (capacity is < 1 or > 3)
            {
                throw new ArgumentOutOfRangeException(nameof(capacity), "GPU handoff requires one, two, or three slots.");
            }

            this.memoryServices = memoryServices ?? new WriterMemoryServices();
            device = sourceDevice.QueryInterface<ID3D11Device>();
            deviceIdentity = device.NativePointer;
            this.adapter = adapter;
            this.adapterDiagnostics = adapterDiagnostics;
            adapterLuid = adapter.Luid;
            this.cancellation = cancellation;
            this.width = width;
            this.height = height;
            this.inputFormat = inputFormat;
            int pixelBytes = inputFormat == Format.B8G8R8A8_UNorm ? 4 : 16;
            try
            {
                WriterRgbFramePoolConstructionTestHooks.Inject("before-queue-protection");
                Completions = new(device, forceQuery: useQuery);
                WriterRgbFramePoolConstructionTestHooks.Inject("after-queue-protection");
                for (int i = 0; i < capacity; i++)
                {
                    var common = new Texture2DDescription { Width = width, Height = height, MipLevels = 1, ArraySize = 1, Format = inputFormat, SampleDescription = new(1, 0) };
                    ID3D11Texture2D? texture = null;
                    ID3D11ShaderResourceView? shaderView = null;
                    GpuCompletionPoint? completion = null;
                    var constructionStage = $"slot-{i}-default-texture";
                    IResourceMemoryAllocation? memory = null;
                    try
                    {
                        memory = this.memoryServices.Reserve(checked((long)width * height * pixelBytes), 0, "writer-handoff-slot");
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
                        if (inputFormat == Format.R32G32B32A32_Float)
                        {
                            // 借用元が GPU 面のときだけ、呼び出し元への返却前にコピーの完了を待つ。
                            constructionStage = $"slot-{i}-completion";
                            completion = Completions.CreatePoint();
                            WriterRgbFramePoolConstructionTestHooks.Inject($"slot-{i}-after-completion");
                        }
                        available.Add(new(i, texture, shaderView, completion, memory));
                        texture = null;
                        shaderView = null;
                        completion = null;
                        memory = null;
                    }
                    catch (Exception constructionError)
                    {
                        var primary = constructionError is SharpGenException native && native.HResult == unchecked((int)0x887A0004)
                            ? new WriterRgbFramePoolResourceCapabilityException(constructionStage, native)
                            : constructionError;
                        var failures = new List<Exception> { primary };
                        DisposeOwned(completion, "completion", failures);
                        DisposeOwned(shaderView, "shader-view", failures);
                        DisposeOwned(texture, "default-texture", failures);
                        if (failures.Count > 1)
                        {
                            memory?.Isolate();
                        }

                        memory?.Dispose();
                        if (failures.Count == 1)
                        {
                            if (FrameSlotCapacityException.IsGpuCapacity(primary, device))
                            {
                                throw new FrameSlotCapacityException("GPU input " + constructionStage, i, primary);
                            }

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
        internal static WriterRgbFramePool Create(ID2D1Bitmap1 bitmap, int capacity, CancellationToken cancellation,
            WriterMemoryServices? memory = null, bool useQuery = false)
        {
            using var surface = bitmap.Surface;
            using var texture = surface.QueryInterface<ID3D11Texture2D>();
            using var sourceDevice = texture.Device;
            var actual = D3D11AdapterIdentityReader.TryReadResourceIdentity(sourceDevice)
                ?? throw WriterFrameTransferRejection.Create(WriterFrameTransferRejectionReason.UnknownGpuIdentity, "GPU handoff requires actual adapter identity.");
            return new(sourceDevice, actual, D3D11AdapterIdentityReader.TryReadDiagnostics(sourceDevice),
                bitmap.PixelSize.Width, bitmap.PixelSize.Height, capacity, cancellation, memory, Format.R32G32B32A32_Float, useQuery);
        }

        internal static WriterRgbFramePool CreateStandard(ID3D11Device device, int width, int height, int capacity, CancellationToken cancellation)
        {
            var actual = D3D11AdapterIdentityReader.TryReadResourceIdentity(device)
                ?? throw WriterFrameTransferRejection.Create(WriterFrameTransferRejectionReason.UnknownGpuIdentity, "GPU upload requires actual adapter identity.");
            return new(device, actual, D3D11AdapterIdentityReader.TryReadDiagnostics(device),
                width, height, capacity, cancellation, null, Format.B8G8R8A8_UNorm);
        }

        internal GpuCompletionQueue Completions { get; }
        internal WriterMemoryServices Memory => memoryServices;
        internal long AdapterLuid => adapterLuid;

        /// <summary>出力しない入力も、通常のコピーと同じデバイス・画素形式の条件で検査します。</summary>
        internal void ValidateSource(ID2D1Bitmap1 bitmap)
        {
            using var surface = bitmap.Surface;
            using var source = surface.QueryInterface<ID3D11Texture2D>();
            ValidateSource(source);
        }

        private void ValidateSource(ID3D11Texture2D source)
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);
            ThrowIfQuarantined();
            Completions.ThrowIfStopped();
            cancellation.ThrowIfCancellationRequested();

            using var sourceDevice = source.Device;
            if (sourceDevice.NativePointer != deviceIdentity)
            {
                throw new InvalidDataException("GPU handoff requires the exact same D3D11 device.");
            }

            var desc = source.Description;
            if (inputFormat != Format.R32G32B32A32_Float || desc.Width != width || desc.Height != height || desc.Format != inputFormat
                || desc.MipLevels != 1 || desc.ArraySize != 1 || desc.SampleDescription.Count != 1)
            {
                throw new InvalidDataException("GPU handoff source texture layout is unsupported.");
            }
        }

        internal TimeSpan? SlotWaitTimeout { get; set; }

        private Slot RentSlot()
        {
            Slot slot;
            long blocked = 0;
            while (!available.TryTake(out slot!, 50, cancellation))
            {
                ObjectDisposedException.ThrowIf(disposed != 0, this);
                ThrowIfQuarantined();
                Completions.ThrowIfStopped();
                if (SlotWaitTimeout is { } timeout)
                {
                    // 送信が戻らなくても入力側が停止処理に移れるようにする。実行中の面は解放しない。
                    if (blocked == 0)
                    {
                        blocked = Stopwatch.GetTimestamp();
                    }
                    else if (Stopwatch.GetElapsedTime(blocked) >= timeout)
                    {
                        throw new TimeoutException("The native encoder did not return a frame slot.");
                    }
                }
            }

            if (Interlocked.CompareExchange(ref slot.State, 1, 0) != 0)
            {
                throw new InvalidOperationException("GPU frame slot was not free.");
            }

            return slot;
        }

        private Frame Publish(Slot slot, long generation)
        {
            slot.Generation = generation;
            if (Interlocked.CompareExchange(ref slot.State, 2, 1) != 1)
            {
                throw new InvalidOperationException("GPU frame slot copy state is invalid.");
            }

            return new(this, slot, generation);
        }

        internal Frame Upload(StandardFrameUpload source, long generation, IWriterPipelineStageObserver? timing = null)
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);
            ThrowIfQuarantined();
            Completions.ThrowIfStopped();
            if (inputFormat != Format.B8G8R8A8_UNorm)
            {
                throw new InvalidOperationException("Standard input requires a BGRA8 pool.");
            }

            timing?.SetGpuIdentity(adapterLuid, adapterDiagnostics?.Description, adapterDiagnostics?.VendorId ?? 0, adapterDiagnostics?.DeviceId ?? 0, adapter.Luid);
            Slot slot;
            using (timing?.Measure(WriterStage.HandoffWait))
            {
                slot = RentSlot();
            }

            bool submitted = false;
            try
            {
                timing?.SetSlot(slot.Index);
                using var upload = timing?.Measure(WriterStage.Upload, checked(width * height * 4));
                source.Upload(Completions, slot.Texture, width, height, ref submitted);
                Interlocked.Increment(ref submittedCopies);
                return Publish(slot, generation);
            }
            catch
            {
                if (submitted)
                {
                    Quarantine(slot);
                }
                else
                {
                    ReturnRented(slot);
                }

                throw;
            }
        }

        internal Frame CopyFrom(ID2D1Bitmap1 bitmap, long generation,
            IWriterPipelineStageObserver? timing = null)
        {
            timing?.SetGpuIdentity(adapterLuid, adapterDiagnostics?.Description, adapterDiagnostics?.VendorId ?? 0, adapterDiagnostics?.DeviceId ?? 0, adapter.Luid);
            // 借用元の検査も含め、プールと描画ロックの両方がそろうまでを受け渡しの待ち時間とする。
            var handoffWait = timing?.Measure(WriterStage.HandoffWait);
            using var surface = bitmap.Surface;
            using var source = surface.QueryInterface<ID3D11Texture2D>();
            ValidateSource(source);
            var slot = RentSlot();
            var submitted = false;
            var completed = false;
            ID2D1Bitmap1? sourceRetention = null;
            try
            {
                timing?.SetSlot(slot.Index);
                sourceRetention = bitmap.QueryInterface<ID2D1Bitmap1>();
                using (Completions.EnterContext())
                {
                    handoffWait?.Dispose();
                    cancellation.ThrowIfCancellationRequested();
                    ThrowIfQuarantined();
                    Completions.ThrowIfStopped();
                    using var copy = timing?.Measure(WriterStage.HandoffCopy);
                    submitted = true;
                    Completions.Context.CopyResource(slot.Texture, source);
                    slot.Completion!.Signal(generation, sequence: generation - 1);
                    Interlocked.Increment(ref submittedCopies);
                }

                // 呼び出し元はコールバック終了直後に画像を再利用できるため、借用中に読み取り完了を確認する。
                using (timing?.Measure(WriterStage.HandoffGpuWait))
                {
                    slot.Completion.Wait(cancellation);
                }

                completed = true;
                sourceRetention.Dispose();
                sourceRetention = null;
                return Publish(slot, generation);
            }
            catch
            {
                if (submitted && !completed)
                {
                    // 同期コールバックが失敗しても GPU から参照される可能性がある両面を保持する。
                    Quarantine(slot);
                    NativeResourceIsolation.Retain([sourceRetention!]);
                }
                else
                {
                    ReturnRented(slot);
                    sourceRetention?.Dispose();
                }

                throw;
            }
        }

        internal ID3D11Device Device => device;

        /// <summary>色変換から読み戻し完了点の発行までを直列化します。完了待ちはこの呼び出しの後に行います。</summary>
        internal void Submit(Frame frame, IWriterPipelineStageObserver? timing,
            Action<ID3D11DeviceContext, ID3D11ShaderResourceView, CancellationToken> submit)
        {
            ArgumentNullException.ThrowIfNull(submit);
            var slot = frame.RequireSlot(this);
            if (slot.Generation != frame.Generation || Volatile.Read(ref slot.State) != 2)
            {
                throw new InvalidOperationException("GPU frame generation is stale.");
            }

            var outputWait = timing?.Measure(WriterStage.OutputWait);
            using var scope = Completions.EnterContext();
            outputWait?.Dispose();
            Completions.ThrowIfStopped();
            cancellation.ThrowIfCancellationRequested();
            submit(Completions.Context, slot.ShaderView, cancellation);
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
            if (slot.Completion is { } completion)
            {
                completion.Quarantine();
            }
            else
            {
                Completions.Quarantine();
            }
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

            // 隔離の予算通知が失敗しても、完了不明の全入力面とデバイスを保持する。
            var unknown = new List<Slot>();
            while (quarantinedSlots.TryTake(out var isolated))
            {
                unknown.Add(isolated);
                NativeResourceIsolation.Retain([isolated.Texture, isolated.ShaderView]);
            }
            try
            {
                available.Dispose();
            }
            catch (Exception ex) { failures.Add(ex); }
            try
            {
                Completions?.Dispose();
            }
            catch (Exception ex)
            {
                failures.Add(ex);
            }

            if (unknown.Count != 0)
            {
                NativeResourceIsolation.Retain([device]);
                foreach (var isolated in unknown)
                {
                    try
                    {
                        isolated.IsolateMemory();
                    }
                    catch (Exception error)
                    {
                        failures.Add(error);
                    }
                }
            }
            else
            {
                try
                {
                    device.Dispose();
                }
                catch (Exception ex)
                {
                    failures.Add(ex);
                }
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
