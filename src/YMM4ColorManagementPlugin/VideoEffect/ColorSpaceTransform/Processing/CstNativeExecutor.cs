using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Planning;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Execution.Memory;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Execution.Retirement;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;
using NativeFormat = Vortice.DCommon.PixelFormat;
using NativeAlpha = Vortice.DCommon.AlphaMode;
using MapFlags = Vortice.Direct3D11.MapFlags;
namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Processing
{
    // 標準 SDK 経路はコンテキストとプログラムを保持し、描画済みの各不変出力に専用の所有者を割り当てる。
    // カラーマネジメント経路の実行には Rendering の共通処理を使う。
    internal sealed class CstNativeExecutor : IDisposable
    {
        private ID2D1DeviceContext? render;
        private ID3D11Device? device;
        private ID3D11DeviceContext? queue;
        private ID3D11Multithread? protection;
        private ID3D11ComputeShader? shader;
        private InputMemoryAllocation? shaderClaim;
        private PqIndexedRgbToneLut? toneLut;
        private ID3D11ShaderResourceView? toneLutView;
        private ID3D11SamplerState? toneLutSampler;
        private InputMemoryAllocation? toneLutClaim;
        private readonly InputMemoryHost host;
        private readonly InputGpuMemoryBudget? capacity;
        private bool closed, stopped;
        private Task completion = Task.CompletedTask;
        private static readonly object isolationGate = new();
        private static readonly HashSet<nint> isolatedDevices = [];
        private static readonly Lazy<byte[]> program = new(ReadProgram);
        internal static Action<string>? ProbeForTests;
        internal static bool CompletionUnknownForTests;
        internal static bool RetirementUnknownForTests;
        internal static TimeSpan TimeoutForTests = TimeSpan.FromSeconds(10);
        internal Task Completion => completion;
        internal ID2D1DeviceContext Context => render ?? throw new ObjectDisposedException(nameof(CstNativeExecutor));
        internal CstNativeExecutor(ID2D1DeviceContext borrowed, InputMemoryHost? host = null)
        {
            this.host = host ?? new();
            try
            {
                using var d2d = borrowed.Device;
                render = d2d.CreateDeviceContext();
                render.SetDpi(96, 96);
                using var factory = render.Factory;
                using var d2dProtection = factory.QueryInterface<ID2D1Multithread>();
                using var modern = d2d.QueryInterface<ID2D1Device2>();
                using var dxgi = modern.DxgiDevice;
                device = dxgi.QueryInterface<ID3D11Device>();
                using var immediate = device.ImmediateContext;
                queue = immediate.QueryInterface<ID3D11DeviceContext>();
                protection = queue.QueryInterface<ID3D11Multithread>();
                if (!d2dProtection.MultithreadProtected || !protection.GetMultithreadProtected() || !render.IsBufferPrecisionSupported(BufferPrecision.PerChannel32Float))
                {
                    throw new NotSupportedException("cst-native-fp32-or-protection-unavailable");
                }

                var controls = render.RenderingControls;
                controls.BufferPrecision = BufferPrecision.PerChannel32Float;
                render.RenderingControls = controls;
                RequireHealthy();
                capacity = InputResourceMemory.For(device, host: this.host);
                ProbeForTests?.Invoke("initialized");
            }
            catch (Exception primary)
            {
                try
                {
                    Dispose();
                }
                catch (Exception cleanup) { throw new AggregateException(primary, cleanup); }
                throw;
            }
        }
        private static byte[] ReadProgram()
        {
            using var stream = typeof(CstNativeExecutor).Assembly.GetManifestResourceStream("YMM4ColorManagementPlugin.Cst.Bytecode") ?? throw new InvalidOperationException("CST bytecode missing");
            using var output = new MemoryStream();
            stream.CopyTo(output);
            return output.ToArray();
        }
        internal void RequireUsable() => RequireHealthy();
        private void RequireHealthy()
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (stopped)
            {
                throw new InvalidOperationException("cst-native-owner-stopped");
            }

            lock (isolationGate)
            {
                if (isolatedDevices.Contains(device!.NativePointer))
                {
                    throw new InvalidOperationException("cst-native-device-isolated");
                }
            }

            device!.DeviceRemovedReason.CheckError();
        }
        private void EnsureProgram()
        {
            if (shader is not null)
            {
                return;
            }

            var bytes = program.Value;
            host.CpuMemory.AdoptBytes(bytes, "cst-embedded-bytecode");
            var claim = InputResourceMemory.Reserve(capacity, bytes.LongLength, 0, "cst-shader");
            try
            {
                shader = device!.CreateComputeShader(bytes);
                claim?.Commit();
                shaderClaim = claim;
            }
            catch { claim?.Dispose(); throw; }
        }
        private void EnsureToneLut(PqIndexedRgbToneLut lut)
        {
            if (ReferenceEquals(toneLut, lut))
            {
                return;
            }

            toneLutView?.Dispose();
            toneLutView = null;
            toneLut = null;
            toneLutClaim?.Dispose();
            toneLutClaim = null;
            toneLutSampler ??= PqIndexedRgbToneLutTexture.CreateSampler(device!);
            var claim = InputResourceMemory.Reserve(capacity, lut.ByteCount, 0, "cst-tone-lut");
            try
            {
                toneLutView = PqIndexedRgbToneLutTexture.CreateView(device!, lut);
                claim?.Commit();
                toneLutClaim = claim;
                toneLut = lut;
            }
            catch
            {
                toneLutView?.Dispose();
                toneLutView = null;
                claim?.Dispose();
                throw;
            }
        }
        internal static (int Left, int Top, int Width, int Height) Raster(ID2D1DeviceContext context, ID2D1Image image)
        {
            var b = context.GetImageLocalBounds(image);
            if (!float.IsFinite(b.Left) || !float.IsFinite(b.Top) || !float.IsFinite(b.Right) || !float.IsFinite(b.Bottom))
            {
                throw new NotSupportedException("cst-finite-input-bounds-required");
            }

            var left = checked((int)Math.Floor(b.Left));
            var top = checked((int)Math.Floor(b.Top));
            return (left, top, checked((int)Math.Ceiling(b.Right) - left), checked((int)Math.Ceiling(b.Bottom) - top));
        }
        internal CstNativeOutput Execute(ID2D1Image input, CstNumericPlan plan)
        {
            RequireHealthy();
            EnsureProgram();
            if (plan.Lut is { } lut)
            {
                EnsureToneLut(lut.Data);
            }

            var geometry = Raster(Context, input);
            var width = geometry.Width;
            var height = geometry.Height;
            if (width < 1 || height < 1)
            {
                throw new NotSupportedException("cst-empty-raster");
            }

            var bytes = checked((long)width * height * 16);
            var resources = new List<ComObject>();
            T Own<T>(T value) where T : ComObject
            {
                resources.Add(value);
                return value;
            }
            InputMemoryAllocation? final = null, temporary = null;
            CstNativeOutput? result = null;
            bool submitted = false, complete = false, unknown = false;
            var failures = new List<Exception>();
            ID3D11Query? marker = null;
            try
            {
                final = InputResourceMemory.Reserve(capacity, bytes, 0, "cst-standard-output");
                temporary = InputResourceMemory.Reserve(capacity, checked(bytes + 560 + 4), 4, "cst-standard-workspace");
                var source = Own(input.QueryInterface<ID2D1Image>());
                var capture = Own(device!.CreateTexture2D(new Texture2DDescription(Format.R32G32B32A32_Float, width, height, mipLevels: 1, bindFlags: BindFlags.ShaderResource | BindFlags.RenderTarget)));
                var captured = Own(device.CreateShaderResourceView(capture));
                using var captureSurface = capture.QueryInterface<IDXGISurface>();
                var target = Own(Context.CreateBitmapFromDxgiSurface(captureSurface, new BitmapProperties1(new NativeFormat(Format.R32G32B32A32_Float, NativeAlpha.Premultiplied), 96, 96, BitmapOptions.Target | BitmapOptions.CannotDraw)));
                var output = Own(device.CreateTexture2D(new Texture2DDescription(Format.R32G32B32A32_Float, width, height, mipLevels: 1, bindFlags: BindFlags.UnorderedAccess | BindFlags.ShaderResource | BindFlags.RenderTarget)));
                var outputView = Own(device.CreateUnorderedAccessView(output));
                var validation = Own(device.CreateTexture2D(new Texture2DDescription(Format.R32_UInt, 1, 1, mipLevels: 1, bindFlags: BindFlags.UnorderedAccess)));
                var validationView = Own(device.CreateUnorderedAccessView(validation));
                var readback = Own(device.CreateTexture2D(new Texture2DDescription(Format.R32_UInt, 1, 1, mipLevels: 1, bindFlags: BindFlags.None, usage: ResourceUsage.Staging, cpuAccessFlags: CpuAccessFlags.Read)));
                var constants = Own(device.CreateBuffer(BindFlags.ConstantBuffer, plan.Constants(), usage: ResourceUsage.Immutable));
                marker = Own(device.CreateQuery(QueryType.Event));
                var deferred = Own(device.CreateDeferredContext());
                final?.Commit();
                temporary?.Commit();
                ProbeForTests?.Invoke("before-capture");
                Context.Transform = Matrix3x2.CreateTranslation(-geometry.Left, -geometry.Top);
                Context.Target = target;
                submitted = true;
                Context.BeginDraw();
                try
                {
                    Context.Clear(new Color4());
                    Context.DrawImage(source, Vortice.Direct2D1.InterpolationMode.NearestNeighbor, CompositeMode.SourceCopy);
                    ProbeForTests?.Invoke("before-enddraw");
                }
                catch (Exception error) { failures.Add(error); }
                finally { try { Context.EndDraw().CheckError(); } catch (Exception error) { failures.Add(error); } Context.Target = null; Context.Transform = Matrix3x2.Identity; }
                if (failures.Count == 0)
                {
                    deferred.ClearUnorderedAccessView(validationView, new Int4(0));
                    deferred.CSSetShader(shader);
                    deferred.CSSetConstantBuffer(0, constants);
                    deferred.CSSetShaderResource(0, captured);
                    deferred.CSSetUnorderedAccessViews(0, [outputView, validationView]);
                    if (plan.Lut is not null)
                    {
                        deferred.CSSetShaderResource(2, toneLutView);
                        deferred.CSSetSampler(0, toneLutSampler);
                    }
                    deferred.Dispatch((width + 7) / 8, (height + 7) / 8, 1);
                    deferred.CSSetShaderResource(0, null);
                    deferred.CSSetUnorderedAccessViews(0, [null!, null!]);
                    deferred.CSSetConstantBuffer(0, null!);
                    deferred.CSSetShader(null);
                    deferred.CopyResource(readback, validation);
                    if (plan.Lut is not null)
                    {
                        deferred.CSSetShaderResource(2, null);
                        deferred.CSSetSampler(0, null);
                    }
                    var commands = Own(deferred.FinishCommandList(false));
                    ProbeForTests?.Invoke("before-submit");
                    protection!.Enter();
                    try
                    {
                        queue!.ExecuteCommandList(commands, true);
                    }
                    finally { protection.Leave(); }
                }
                Wait(queue!, device, marker, TimeoutForTests, CompletionUnknownForTests);
                complete = true;
                if (failures.Count == 0)
                {
                    protection!.Enter();
                    try
                    {
                        var mapped = queue!.Map(readback, 0, MapMode.Read, MapFlags.None);
                        try
                        {
                            var flags = Marshal.ReadInt32(mapped.DataPointer);
                            if (flags != 0)
                            {
                                throw new InvalidDataException("cst-gpu-pixels-invalid:0x" + flags.ToString("X"));
                            }
                        }
                        finally { queue.Unmap(readback, 0); }
                    }
                    finally { protection.Leave(); }
                    RequireHealthy();
                    ProbeForTests?.Invoke("before-output-return");
                    using var surface = output.QueryInterface<IDXGISurface>();
                    var bitmap = Own(Context.CreateBitmapFromDxgiSurface(surface, new BitmapProperties1(new NativeFormat(Format.R32G32B32A32_Float, NativeAlpha.Premultiplied), 96, 96)));
                    result = new(bitmap, output, marker, device, queue!, final!, geometry.Left, geometry.Top, StopForUnknownCompletion);
                    resources.Remove(bitmap);
                    resources.Remove(output);
                    resources.Remove(marker);
                    final = null;
                }
            }
            catch (Exception error) { failures.Add(error); }
            finally
            {
                if (submitted && !complete)
                {
                    try
                    {
                        if (marker is null)
                        {
                            throw new InvalidOperationException("cst-submission-marker-unavailable");
                        }

                        Wait(queue!, device!, marker, TimeoutForTests, CompletionUnknownForTests);
                        complete = true;
                    }
                    catch (Exception error) { unknown = true; failures.Add(error); }
                }
                if (unknown)
                {
                    final?.Isolate();
                    temporary?.Isolate();
                    shaderClaim?.Isolate();
                    StopForUnknownCompletion(device!.NativePointer, new AggregateException(failures));
                    var live = resources.Where(v => v.NativePointer != 0).ToList();
                    live.Add(Context.QueryInterface<ID2D1DeviceContext>());
                    live.Add(device!.QueryInterface<ID3D11Device>());
                    live.Add(queue!.QueryInterface<ID3D11DeviceContext>());
                    if (shader is not null)
                    {
                        live.Add(shader.QueryInterface<ID3D11ComputeShader>());
                    }

                    if (plan.Lut is not null)
                    {
                        toneLutClaim?.Isolate();
                        if (toneLutView is not null)
                        {
                            live.Add(toneLutView);
                        }

                        if (toneLutSampler is not null)
                        {
                            live.Add(toneLutSampler);
                        }

                        toneLutView = null;
                        toneLutSampler = null;
                        toneLut = null;
                    }
                    NativeResourceIsolation.Retain(live);
                    resources.Clear();
                }
                var releaseErrors = new List<Exception>();
                for (int i = resources.Count - 1; i >= 0; i--)
                {
                    try
                    {
                        resources[i].Dispose();
                    }
                    catch (Exception error) { releaseErrors.Add(error); }
                }

                if (releaseErrors.Count != 0)
                {
                    stopped = true;
                    final?.Isolate();
                    temporary?.Isolate();
                    var live = resources.Where(v => v.NativePointer != 0).ToArray();
                    if (live.Length > 0)
                    {
                        NativeResourceIsolation.Retain(live);
                    }

                    failures.AddRange(releaseErrors);
                }
                try
                {
                    temporary?.Dispose();
                }
                catch (Exception error) { failures.Add(error); }
                try
                {
                    final?.Dispose();
                }
                catch (Exception error) { failures.Add(error); }
            }
            if (failures.Count == 0)
            {
                return result!;
            }

            try
            {
                result?.Dispose();
            }
            catch (Exception error) { failures.Add(error); }
            if (failures.Count == 1)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
            }

            throw new AggregateException("cst-native-execution-failed", failures);
        }
        private void StopForUnknownCompletion(nint deviceIdentity, Exception error)
        {
            stopped = true;
            lock (isolationGate)
            {
                isolatedDevices.Add(deviceIdentity);
            }

            completion = Task.FromException(new InvalidOperationException("cst-native-gpu-completion-unknown", error));
            _ = completion.Exception;
        }
        internal static void Wait(ID3D11DeviceContext queue, ID3D11Device device, ID3D11Query marker, TimeSpan timeout, bool forceUnknown = false)
        {
            using var guard = queue.QueryInterface<ID3D11Multithread>();
            guard.Enter();
            try
            {
                queue.End(marker);
                queue.Flush();
            }
            finally { guard.Leave(); }
            var timer = Stopwatch.StartNew();
            while (true)
            {
                bool complete;
                guard.Enter();
                try
                {
                    device.DeviceRemovedReason.CheckError();
                    complete = !forceUnknown && queue.GetData(marker, out int done) && done != 0;
                }
                finally { guard.Leave(); }
                if (complete)
                {
                    return;
                }

                if (timer.Elapsed >= timeout)
                {
                    throw new TimeoutException("cst-native-gpu-completion-unknown");
                }

                Thread.Yield();
            }
        }
        public void Dispose()
        {
            if (closed)
            {
                return;
            }

            closed = true;
            var values = new ComObject?[] { toneLutView, toneLutSampler, shader, protection, queue, device, render };
            var failures = new List<Exception>();
            foreach (var value in values)
            {
                try
                {
                    value?.Dispose();
                }
                catch (Exception error) { failures.Add(error); }
            }

            if (failures.Count != 0)
            {
                shaderClaim?.Isolate();
                var live = values.OfType<ComObject>().Where(v => v.NativePointer != 0).ToArray();
                if (live.Length > 0)
                {
                    NativeResourceIsolation.Retain(live);
                }
            }
            try
            {
                shaderClaim?.Dispose();
            }
            catch (Exception error) { failures.Add(error); }
            shaderClaim = null;
            shader = null;
            protection = null;
            queue = null;
            device = null;
            render = null;
            if (toneLutView is { NativePointer: not 0 })
            {
                toneLutClaim?.Isolate();
            }

            try
            {
                toneLutClaim?.Dispose();
            }
            catch (Exception error) { failures.Add(error); }
            toneLutClaim = null;
            toneLutView = null;
            toneLutSampler = null;
            toneLut = null;
            if (failures.Count != 0)
            {
                throw new AggregateException("cst-native-program-cleanup-failed", failures);
            }
        }
    }

    internal sealed class CstNativeOutput : IDisposable
    {
        private readonly ID2D1Bitmap1 bitmap;
        private readonly ID3D11Texture2D texture;
        private readonly ID3D11Query marker;
        private readonly ID3D11Device device;
        private readonly ID3D11DeviceContext queue;
        private readonly InputMemoryAllocation memory;
        private int closed;
        private readonly Action<nint, Exception> unknown;
        internal int Left
        {
            get;
        }
        internal int Top
        {
            get;
        }
        internal ID2D1Bitmap1 Bitmap => Volatile.Read(ref closed) == 0 ? bitmap : throw new ObjectDisposedException(nameof(CstNativeOutput));
        internal CstNativeOutput(ID2D1Bitmap1 bitmap, ID3D11Texture2D texture, ID3D11Query marker, ID3D11Device device, ID3D11DeviceContext queue, InputMemoryAllocation memory, int left, int top, Action<nint, Exception> unknown)
        {
            var held = device.QueryInterface<ID3D11Device>();
            try
            {
                this.queue = queue.QueryInterface<ID3D11DeviceContext>();
            }
            catch { held.Dispose(); throw; }
            this.unknown = unknown;
            this.device = held;
            this.bitmap = bitmap;
            this.texture = texture;
            this.marker = marker;
            this.memory = memory;
            Left = left;
            Top = top;
        }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref closed, 1) != 0)
            {
                return;
            }

            var values = new ComObject[] { bitmap, texture, marker, queue, device };
            var errors = new List<Exception>();
            try
            {
                CstNativeExecutor.Wait(queue, device, marker, CstNativeExecutor.TimeoutForTests, CstNativeExecutor.RetirementUnknownForTests);
            }
            catch (Exception error) { unknown(device.NativePointer, error); errors.Add(error); }
            if (errors.Count == 0)
            {
                foreach (var value in values)
                {
                    try
                    {
                        value.Dispose();
                    }
                    catch (Exception error) { errors.Add(error); }
                }
            }

            if (errors.Count != 0)
            {
                memory.Isolate();
                var live = values.Where(v => v.NativePointer != 0).ToArray();
                if (live.Length > 0)
                {
                    NativeResourceIsolation.Retain(live);
                }
            }
            memory.Dispose();
            if (errors.Count != 0)
            {
                throw new AggregateException("cst-native-output-retirement-failed", errors);
            }
        }
    }
}
