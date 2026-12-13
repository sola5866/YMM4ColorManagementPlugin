using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.Direct3D11;
using Vortice.DXGI;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Memory;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Retirement;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using YMM4ColorManagementPlugin.PluginApi.Color;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11
{
    // 保持するのは変更不可のネイティブシェーダーと LUT への参照だけ。キャッシュと借用側は独立した COM ラッパーを所有する。
    // 容量の参照が指す実際の LUT 割り当ては一つ。
    internal sealed class ColorEncodingKernel : IDisposable
    {
        private ID3D11ComputeShader? shader;
        private ID3D11Texture2D? table;
        private ID3D11ShaderResourceView? view;
        private SharedResourceMemoryAllocation? memory;
        private ID3D11ShaderResourceView? toneLutView;
        private ID3D11SamplerState? toneLutSampler;
        private SharedResourceMemoryAllocation? lutMemory;
        private readonly Action<ComObject> release;
        private bool closed;
        internal ColorEncodingExecutionKey Key
        {
            get;
        }
        internal ID3D11ComputeShader Shader => !closed ? shader! : throw new ObjectDisposedException(nameof(ColorEncodingKernel));
        internal ID3D11ShaderResourceView? TableView => !closed ? view : throw new ObjectDisposedException(nameof(ColorEncodingKernel));
        internal ID3D11ShaderResourceView? ToneLutView => !closed ? toneLutView : throw new ObjectDisposedException(nameof(ColorEncodingKernel));
        internal ID3D11SamplerState? ToneLutSampler => !closed ? toneLutSampler : throw new ObjectDisposedException(nameof(ColorEncodingKernel));
        private ColorEncodingKernel(ColorEncodingExecutionKey key, Action<ComObject>? release = null)
        {
            Key = key;
            this.release = release ?? (value => value.Dispose());
        }
        internal static ColorEncodingKernel Create(ID3D11Device1 device, ColorEncodingResources.PreparedExecution prepared,
            Action<string>? probe = null, Action<ComObject>? release = null, IGpuResourceMemoryBudget? budget = null)
        {
            var value = new ColorEncodingKernel(prepared.Key, release);
            try
            {
                value.shader = device.CreateComputeShader(prepared.Compute!.Bytecode.ToArray());
                probe?.Invoke("shader");
                if (prepared.Program.TableLayout is { } layout)
                {
                    var capacity = DirectXResourceMemory.For(device, capacity: budget);
                    var bytes = checked((long)layout.TextureWidth * layout.TextureHeight * 16);
                    value.memory = SharedResourceMemoryAllocation.Own(DirectXResourceMemory.Reserve(capacity, bytes, 0, "color-table-texture"));
                    using var staging = capacity?.Cpu.Reserve(bytes, "color-table-upload");
                    var pixels = layout.Values.ToArray();
                    staging?.Commit();
                    var pinned = GCHandle.Alloc(pixels, GCHandleType.Pinned);
                    try
                    {
                        value.table = device.CreateTexture2D(new Texture2DDescription(Format.R32G32B32A32_Float,
                        layout.TextureWidth, layout.TextureHeight, mipLevels: 1, bindFlags: BindFlags.ShaderResource, usage: ResourceUsage.Immutable),
                        [new SubresourceData(pinned.AddrOfPinnedObject(), layout.TextureWidth * 16)]);
                    }
                    finally { pinned.Free(); }
                    value.memory?.Commit();
                    probe?.Invoke("table-texture");
                    value.view = device.CreateShaderResourceView(value.table);
                    probe?.Invoke("table-view");
                }
                if (prepared.Program.ToneLut is { } lut)
                {
                    var capacity = DirectXResourceMemory.For(device, capacity: budget);
                    value.lutMemory = SharedResourceMemoryAllocation.Own(DirectXResourceMemory.Reserve(capacity, lut.ByteCount, 0, "cst-tone-lut-texture"));
                    value.toneLutView = PqIndexedRgbToneLutTexture.CreateView(device, lut);
                    value.lutMemory?.Commit();
                    probe?.Invoke("cst-tone-lut-view");
                    value.toneLutSampler = PqIndexedRgbToneLutTexture.CreateSampler(device);
                    probe?.Invoke("cst-tone-lut-sampler");
                }
                return value;
            }
            catch (Exception primary) { CleanupFailed(value, primary); throw; }
        }
        internal ColorEncodingKernel Retain(Action<string>? probe = null, Action<ComObject>? release = null)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            var copy = new ColorEncodingKernel(Key, release);
            try
            {
                copy.shader = shader!.QueryInterface<ID3D11ComputeShader>();
                probe?.Invoke("shader");
                // QueryInterface や後片付けの失敗で LUT ラッパーを隔離する場合に備え、
                // どのラッパーも引き渡す前に実割り当ての容量を確保する。
                if (table is not null)
                {
                    copy.memory = memory?.Share();
                    copy.table = table.QueryInterface<ID3D11Texture2D>();
                    probe?.Invoke("table-texture");
                }
                if (view is not null)
                {
                    copy.view = view.QueryInterface<ID3D11ShaderResourceView>();
                    probe?.Invoke("table-view");
                }
                if (toneLutView is not null)
                {
                    copy.lutMemory = lutMemory?.Share();
                    copy.toneLutView = toneLutView.QueryInterface<ID3D11ShaderResourceView>();
                    probe?.Invoke("cst-tone-lut-view");
                }
                if (toneLutSampler is not null)
                {
                    copy.toneLutSampler = toneLutSampler.QueryInterface<ID3D11SamplerState>();
                    probe?.Invoke("cst-tone-lut-sampler");
                }
                return copy;
            }
            catch (Exception primary) { CleanupFailed(copy, primary); throw; }
        }
        private static void CleanupFailed(ColorEncodingKernel value, Exception primary)
        {
            try
            {
                value.Dispose();
            }
            catch (Exception cleanup) { value.Isolate(); throw new AggregateException(primary, cleanup); }
        }
        internal ComObject[] NativeReferences() => new ComObject?[] { shader, view, table, toneLutView, toneLutSampler }.OfType<ComObject>().Where(x => x.NativePointer != 0).ToArray();
        internal void IsolateMemory()
        {
            memory?.Isolate();
            lutMemory?.Isolate();
        }
        internal void DetachAfterIsolation()
        {
            IsolateMemory();
            memory = null;
            lutMemory = null;
            shader = null;
            view = null;
            table = null;
            toneLutView = null;
            toneLutSampler = null;
            closed = true;
        }
        internal void Isolate()
        {
            var live = NativeReferences();
            if (live.Length != 0)
            {
                NativeResourceIsolation.Retain(live);
            }

            DetachAfterIsolation();
        }
        public void Dispose()
        {
            if (closed)
            {
                return;
            }

            List<Exception>? errors = null;
            foreach (var value in new ComObject?[] { toneLutSampler, toneLutView, view, table, shader })
            {
                if (value is { NativePointer: not 0 })
                {
                    try
                    {
                        release(value);
                    }
                    catch (Exception error) { (errors ??= []).Add(error); }
                }
            }

            if (errors is not null)
            {
                // 解放に失敗したと報告された場合も、参照自体は解放済みのことがある。
                // LUT の実割り当ての容量は、生存中の LUT 参照に合わせて保持する。
                if (table is not { NativePointer: not 0 } && view is not { NativePointer: not 0 })
                {
                    try
                    {
                        memory?.Dispose();
                        memory = null;
                    }
                    catch (Exception error) { errors.Add(error); }
                }

                if (toneLutView is not { NativePointer: not 0 })
                {
                    try
                    {
                        lutMemory?.Dispose();
                        lutMemory = null;
                    }
                    catch (Exception error) { errors.Add(error); }
                }

                throw new AggregateException("color-kernel-cleanup", errors);
            }
            memory?.Dispose();
            lutMemory?.Dispose();
            memory = null;
            lutMemory = null;
            shader = null;
            view = null;
            table = null;
            toneLutView = null;
            toneLutSampler = null;
            closed = true;
        }
    }

    // 既存の識別情報のゲート内でのみアクセスする。待機中の要素は識別情報をネイティブ用途で保持しないため、
    // 識別情報の終了時に循環参照を残さずキャッシュを破棄できる。
    internal sealed class ColorEncodingKernelCache(IGpuResourceMemoryBudget? budget, Action<ComObject>? cacheRelease = null) : IDisposable
    {
        private readonly List<ColorEncodingKernel> kernels = [];
        private bool faulted, closed;
        internal int CreationCount
        {
            get; private set;
        }
        internal int Count => kernels.Count;
        internal ColorEncodingKernel Acquire(ID3D11Device1 device, ColorEncodingResources.PreparedExecution prepared,
            Action<string>? creationProbe = null, Action<string>? borrowProbe = null, Action<ComObject>? release = null)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (faulted)
            {
                throw new InvalidOperationException("color-kernel-cache-cleanup-unknown");
            }

            foreach (var kernel in kernels)
            {
                if (kernel.Key.SameKernel(prepared.Key))
                {
                    return kernel.Retain(borrowProbe, release);
                }
            }

            if (kernels.Count == 8)
            {
                var retired = kernels[0];
                kernels.RemoveAt(0);
                try
                {
                    retired.Dispose();
                }
                catch { faulted = true; retired.Isolate(); throw; }
            }
            var created = ColorEncodingKernel.Create(device, prepared, creationProbe, cacheRelease, budget);
            ColorEncodingKernel? borrowed = null;
            try
            {
                borrowed = created.Retain(borrowProbe, release);
                kernels.Add(created);
                CreationCount++;
                return borrowed;
            }
            catch (Exception primary)
            {
                var errors = new List<Exception> { primary };
                foreach (var value in new[] { borrowed, created })
                {
                    if (value is not null)
                    {
                        try
                        {
                            value.Dispose();
                        }
                        catch (Exception cleanup) { faulted = true; value.Isolate(); errors.Add(cleanup); }
                    }
                }

                if (errors.Count > 1)
                {
                    throw new AggregateException(errors);
                }

                throw;
            }
        }
        public void Dispose()
        {
            if (closed)
            {
                return;
            }

            closed = true;
            List<Exception>? errors = null;
            foreach (var kernel in kernels)
            {
                try
                {
                    kernel.Dispose();
                }
                catch (Exception error) { kernel.Isolate(); (errors ??= []).Add(error); }
            }

            kernels.Clear();
            if (errors is not null)
            {
                throw new AggregateException("color-kernel-cache-cleanup", errors);
            }
        }
    }
}
