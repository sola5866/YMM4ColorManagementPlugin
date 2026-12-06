using System.IO;
using System.Runtime.InteropServices;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Retirement;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.Submission;
using MapFlags = Vortice.Direct3D11.MapFlags;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.InputFormats
{
    // アップロードされた整数画素は同じ仕組みでコマンドを発行する。
    // 完了を扱う既存の所有者が、完了するまでネイティブ入力と検証用資源を保持する。
    internal static class D3D11ColorEncodingDispatch
    {
        internal static Action<ID3D11DeviceChild>? BeforePhysicalReturnForTests;
        internal static long ValidationReadbacksForTests, ConstructedConversionsForTests;
        internal static void Execute(D3D11DeviceSubmissionOwner owner, int width, int height,
            ID3D11Texture2D target, byte[] bytecode, ID3D11ShaderResourceView[] sources,
            ID3D11DeviceChild[] inputResources, TimeSpan timeout, Action<D3D11SubmissionState> observe,
            ID3D11Buffer? constants = null, Action<ID3D11DeviceContext>? beforeDispatch = null,
            Action<ID3D11DeviceContext>? afterDispatch = null, Resources? reusable = null, Action? beforeCompletionWait = null, InputMemoryShare?[]? physicalMemory = null, IDisposable? ownerLease = null, Action<Task>? trackCleanup = null, bool constructedPixels = false,
            ID3D11UnorderedAccessView? outputView = null)
        {
            IDisposable? held = ownerLease;
            try
            {
                owner.VerifyAccess();
                var description = target.Description;
                if (description.Width != width || description.Height != height || description.Format != (Format.R32G32B32A32_Float)
                    || description.ArraySize != 1 || description.MipLevels != 1 || description.SampleDescription.Count != 1)
                {
                    throw new ArgumentException("raw-rgb-target-invalid", nameof(target));
                }

                using (var targetDevice = target.Device.QueryInterface<ID3D11Device>())
                {
                    if (targetDevice.NativePointer != owner.Device.NativePointer)
                    {
                        throw new ArgumentException("raw-rgb-device-mismatch", nameof(target));
                    }
                }

                var device = owner.Device;
                using var temporary = reusable is null ? new Resources(device, target, bytecode, owner.Capacity, outputView) : null;
                var workspace = reusable ?? temporary!;
                workspace.Validate(device, target, bytecode);
                var shader = workspace.Shader;
                var output = workspace.Output;
                var validation = workspace.Validation;
                var validationView = workspace.ValidationView;
                var readback = workspace.Readback;
                using var pending = new D3D11PendingCanonicalCompletion(owner.CompletionResources, [..inputResources,
                ..(constants is null?Array.Empty<ID3D11DeviceChild>():[constants]),shader,target,output,validation,validationView,readback]);
                trackCleanup?.Invoke(pending.Completion);
                pending.RetainMemory([workspace.Memory, .. physicalMemory ?? []]);
                if (held is not null)
                {
                    pending.RetainOwner(held);
                    held = null;
                }
                owner.RecordSubmitAndWait(context =>
                {
                    try
                    {
                        if (!constructedPixels)
                        {
                            context.ClearUnorderedAccessView(validationView, new Int4(0));
                        }

                        context.CSSetShader(shader);
                        context.CSSetConstantBuffer(0, constants!);
                        for (var slot = 0; slot < sources.Length; slot++)
                        {
                            context.CSSetShaderResource(slot, sources[slot]);
                        }

                        context.CSSetUnorderedAccessViews(0, [output, constructedPixels ? null! : validationView]);
                        beforeDispatch?.Invoke(context);
                        context.Dispatch((width + 7) / 8, (height + 7) / 8, 1);
                        afterDispatch?.Invoke(context);
                    }
                    finally
                    {
                        for (var slot = 0; slot < sources.Length; slot++)
                        {
                            context.CSSetShaderResource(slot, null);
                        }

                        context.CSSetUnorderedAccessViews(0, [null!, null!]);
                        context.CSSetConstantBuffer(0, null!);
                        context.CSSetShader(null);
                    }
                    if (!constructedPixels)
                    {
                        context.CopyResource(readback, validation);
                    }
                }, observe, timeout, pending, beforeCompletionWait);
                if (constructedPixels)
                {
                    Interlocked.Increment(ref ConstructedConversionsForTests);
                    return;
                }
                using var immediate = device.ImmediateContext.QueryInterface<ID3D11DeviceContext>();
                using var protection = immediate.QueryInterface<ID3D11Multithread>();
                protection.Enter();
                try
                {
                    var mapped = immediate.Map(readback, 0, MapMode.Read, MapFlags.None);
                    Interlocked.Increment(ref ValidationReadbacksForTests);
                    try
                    {
                        var flags = Marshal.ReadInt32(mapped.DataPointer);
                        if (flags != 0)
                        {
                            throw new InvalidDataException($"raw-rgb-gpu-pixels-invalid:0x{flags:X}");
                        }
                    }
                    finally { immediate.Unmap(readback, 0); }
                }
                finally { protection.Leave(); }
            }
            finally { held?.Dispose(); }
        }

        internal static void DisposeAll(params Action[] releases)
        {
            List<Exception>? failures = null;
            foreach (var release in releases)
            {
                try
                {
                    release();
                }
                catch (Exception error) { (failures ??= []).Add(error); }
            }

            if (failures is not null)
            {
                throw new AggregateException("Canonical GPU resource cleanup failed.", failures);
            }
        }
        internal static void DisposePhysical(InputMemoryShare? memory, IEnumerable<ID3D11DeviceChild?> resources)
        {
            List<Exception>? errors = null;
            foreach (var resource in resources)
            {
                try
                {
                    if (resource is not null)
                    {
                        BeforePhysicalReturnForTests?.Invoke(resource);
                        resource.Dispose();
                    }
                }
                catch (Exception error) { (errors ??= []).Add(error); }
            }

            if (errors is null)
            {
                return;
            }

            memory?.Isolate();
            NativeResourceIsolation.Retain(resources.OfType<SharpGen.Runtime.ComObject>().Where(r => r.NativePointer != 0));
            throw new AggregateException("Video physical storage cleanup failed.", errors);
        }

        // 完了済みの変換スロット一つがこの作業領域を所有する。
        // タイムアウト時も、処理中の各コマンドは作業領域を含むネイティブ資源の独立参照を保持する。
        internal sealed class Resources : IDisposable
        {
            private readonly nint deviceIdentity;
            private readonly nint outputIdentity;
            private readonly byte[] program;
            private int disposed;
            internal InputMemoryShare? Memory;
            private static long creations;
            internal static long CreationCount => Interlocked.Read(ref creations);
            internal ID3D11ComputeShader Shader { get; private set; } = null!;
            internal ID3D11UnorderedAccessView Output { get; private set; } = null!;
            internal ID3D11Texture2D Validation { get; private set; } = null!;
            internal ID3D11UnorderedAccessView ValidationView { get; private set; } = null!;
            internal ID3D11Texture2D Readback { get; private set; } = null!;
            internal Resources(ID3D11Device device, ID3D11Texture2D target, byte[] bytecode, InputGpuMemoryBudget? capacity = null,
                ID3D11UnorderedAccessView? outputView = null)
            {
                deviceIdentity = device.NativePointer;
                outputIdentity = target.NativePointer;
                program = bytecode;
                try
                {
                    Memory = InputMemoryShare.Own(InputResourceMemory.Reserve(capacity, 4, 4, "video-validation"));
                    Shader = device.CreateComputeShader(bytecode);
                    Output = outputView?.QueryInterface<ID3D11UnorderedAccessView>() ?? device.CreateUnorderedAccessView(target);
                    Validation = device.CreateTexture2D(new Texture2DDescription(Format.R32_UInt, 1, 1,
                        mipLevels: 1, bindFlags: BindFlags.UnorderedAccess));
                    ValidationView = device.CreateUnorderedAccessView(Validation);
                    Readback = device.CreateTexture2D(new Texture2DDescription(Format.R32_UInt, 1, 1,
                        mipLevels: 1, bindFlags: BindFlags.None, usage: ResourceUsage.Staging, cpuAccessFlags: CpuAccessFlags.Read));
                    Interlocked.Increment(ref creations);
                    Memory?.Commit();
                }
                catch (Exception error)
                {
                    try
                    {
                        Dispose();
                    }
                    catch (Exception cleanup) { error.Data["Dispatch workspace cleanup"] = cleanup; }
                    throw;
                }
            }
            internal bool Matches(ID3D11Device device, ID3D11Texture2D target, byte[] bytecode) =>
                deviceIdentity == device.NativePointer && outputIdentity == target.NativePointer && ReferenceEquals(program, bytecode);
            internal void Validate(ID3D11Device device, ID3D11Texture2D target, byte[] bytecode)
            {
                if (!Matches(device, target, bytecode))
                {
                    throw new InvalidOperationException("Canonical dispatch workspace does not match its owner.");
                }
            }
            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) != 0)
                {
                    return;
                }

                try
                {
                    DisposeAll(() => Readback?.Dispose(), () => ValidationView?.Dispose(),
                    () => Validation?.Dispose(), () => Output?.Dispose(), () => Shader?.Dispose());
                }
                catch { Memory?.Isolate(); NativeResourceIsolation.Retain(new SharpGen.Runtime.ComObject?[] { Readback, ValidationView, Validation, Output, Shader }.OfType<SharpGen.Runtime.ComObject>().Where(r => r.NativePointer != 0)); throw; }
                finally { Memory?.Dispose(); Memory = null; }
            }
        }

    }
}
