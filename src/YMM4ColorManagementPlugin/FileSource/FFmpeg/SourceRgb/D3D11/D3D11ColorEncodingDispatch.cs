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
    // Source RGB の再構成コマンドを提出し、画素検査を指定された場合は結果を読み戻す。
    // 提出側の完了追跡が、GPU の完了まで入力・出力と必要な作業資源を保持する。
    internal static class D3D11ColorEncodingDispatch
    {
        internal static Action<ID3D11DeviceChild>? BeforePhysicalReturnForTests;
        internal static long ValidationReadbacksForTests;

        // 公開面の作成時に形状と書き込みビューの対応を確定し、再利用時はその組を照合する。
        internal sealed class ValidatedOutput
        {
            internal ID3D11Texture2D Texture { get; }
            internal ID3D11UnorderedAccessView View { get; }
            internal InputMemoryShare? Memory { get; }
            private readonly nint device;
            private readonly int width;
            private readonly int height;

            internal ValidatedOutput(ID3D11Texture2D texture, ID3D11UnorderedAccessView view,
                InputMemoryShare? memory, nint device, int width, int height, Format targetFormat)
            {
                if (targetFormat != Format.R32G32B32A32_Float)
                {
                    throw new ArgumentException("raw-rgb-target-format-invalid", nameof(targetFormat));
                }

                ValidateTarget(device, texture, width, height);
                ValidateOutputView(texture, view);
                Texture = texture;
                View = view;
                Memory = memory;
                this.device = device;
                this.width = width;
                this.height = height;
            }

            internal bool Matches(ID3D11Texture2D texture, ID3D11UnorderedAccessView? view, nint device, int width, int height)
                => ReferenceEquals(Texture, texture) && ReferenceEquals(View, view)
                    && this.device == device && this.width == width && this.height == height;
        }

        internal static void Execute(D3D11DeviceSubmissionOwner owner, int width, int height,
            ID3D11Texture2D target, byte[] bytecode, ID3D11ShaderResourceView[] sources,
            ID3D11DeviceChild[] inputResources, D3D11CompletionBudget timeout, Action<D3D11SubmissionState> observe,
            ID3D11Buffer? constants = null, Action<ID3D11DeviceContext>? beforeDispatch = null,
            Action<ID3D11DeviceContext>? afterDispatch = null, Resources? reusable = null, Action? beforeCompletionWait = null,
            InputMemoryShare?[]? physicalMemory = null, IDisposable? ownerLease = null, Action<Task>? trackCleanup = null,
            bool validatePixels = true,
            ID3D11UnorderedAccessView? outputView = null, ValidatedOutput? validatedOutput = null,
            Func<D3D11PendingCanonicalCompletion, Func<bool>?>? prepareCompletion = null, Action<ID3D11DeviceContext>? uploadSources = null,
            CancellationToken cancellationToken = default)
        {
            IDisposable? held = ownerLease;
            try
            {
                owner.VerifyAccess();
                var device = owner.Device;
                if (validatedOutput is null)
                {
                    ValidateTarget(device.NativePointer, target, width, height);
                    if (outputView is not null)
                    {
                        ValidateOutputView(target, outputView);
                    }
                }
                else if (!validatedOutput.Matches(target, outputView, device.NativePointer, width, height))
                {
                    throw new ArgumentException("raw-rgb-validated-target-mismatch", nameof(validatedOutput));
                }

                // 再利用する作業領域は、シェーダーを選ぶ呼び出し元で適合を確認済み。
                using var temporary = reusable is null
                    ? new Resources(device, target, bytecode, owner.Capacity, outputView, validatePixels)
                    : null;
                var workspace = reusable ?? temporary!;
                var shader = workspace.Shader;
                var output = outputView ?? workspace.Output!;
                var validation = workspace.Validation;
                var validationView = workspace.ValidationView;
                var readback = workspace.Readback;
                using var pending = new D3D11PendingCanonicalCompletion(owner.CompletionResources,
                    [.. inputResources, .. (constants is null ? Array.Empty<ID3D11DeviceChild>() : [constants]),
                    shader, target, output, .. workspace.ValidationResources]);
                trackCleanup?.Invoke(pending.Completion);
                pending.RetainMemory([workspace.Memory, .. physicalMemory ?? []]);
                if (held is not null)
                {
                    pending.RetainOwner(held);
                    held = null;
                }
                // 検査結果を CPU で読み取る変換は、従来どおりここで完了を待つ。
                var enqueueConsumer = prepareCompletion?.Invoke(pending);
                owner.RecordSubmitAndWait(context =>
                {
                    uploadSources?.Invoke(context);
                    if (validatePixels)
                    {
                        context.ClearUnorderedAccessView(validationView!, new Int4(0));
                    }

                    context.CSSetShader(shader);
                    context.CSSetConstantBuffer(0, constants!);
                    context.CSSetShaderResources(0, sources);
                    context.CSSetUnorderedAccessView(0, output);
                    if (validatePixels)
                    {
                        context.CSSetUnorderedAccessView(1, validationView!);
                    }

                    beforeDispatch?.Invoke(context);
                    context.Dispatch((width + 7) / 8, (height + 7) / 8, 1);
                    afterDispatch?.Invoke(context);
                    if (validatePixels)
                    {
                        context.CSSetUnorderedAccessView(1, null!);
                        context.CopyResource(readback!, validation!);
                    }

                    // 残りのバインド状態は、記録終了と即時キューへの投入時に復元する。
                }, observe, timeout, pending, beforeCompletionWait, validatePixels ? null : enqueueConsumer, cancellationToken);
                if (!validatePixels)
                {
                    return;
                }
                using var immediate = device.ImmediateContext.QueryInterface<ID3D11DeviceContext>();
                using var protection = immediate.QueryInterface<ID3D11Multithread>();
                protection.Enter();
                try
                {
                    var mapped = immediate.Map(readback!, 0, MapMode.Read, MapFlags.None);
                    Interlocked.Increment(ref ValidationReadbacksForTests);
                    try
                    {
                        var flags = Marshal.ReadInt32(mapped.DataPointer);
                        if (flags != 0)
                        {
                            throw new InvalidDataException($"raw-rgb-gpu-pixels-invalid:0x{flags:X}");
                        }
                    }
                    finally { immediate.Unmap(readback!, 0); }
                }
                finally { protection.Leave(); }
            }
            finally { held?.Dispose(); }
        }

        private static void ValidateTarget(nint device, ID3D11Texture2D target, int width, int height)
        {
            var description = target.Description;
            if (width <= 0 || height <= 0 || description.Width != width || description.Height != height
                || description.Format != Format.R32G32B32A32_Float || description.ArraySize != 1
                || description.MipLevels != 1 || description.SampleDescription.Count != 1
                || (description.BindFlags & BindFlags.UnorderedAccess) == 0)
            {
                throw new ArgumentException("raw-rgb-target-invalid", nameof(target));
            }

            // Device は Vortice がテクスチャに保持する借用参照。
            using var targetDevice = target.Device.QueryInterface<ID3D11Device>();
            if (targetDevice.NativePointer != device)
            {
                throw new ArgumentException("raw-rgb-device-mismatch", nameof(target));
            }
        }

        private static void ValidateOutputView(ID3D11Texture2D target, ID3D11UnorderedAccessView outputView)
        {
            var description = outputView.Description;
            using var resource = outputView.Resource;
            using var texture = resource.QueryInterface<ID3D11Texture2D>();
            if (texture.NativePointer != target.NativePointer || description.Format != Format.R32G32B32A32_Float
                || description.ViewDimension != UnorderedAccessViewDimension.Texture2D || description.Texture2D.MipSlice != 0)
            {
                throw new ArgumentException("raw-rgb-output-view-invalid", nameof(outputView));
            }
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

        // デバイスが同じワーカーに、同じバイトコードの不変の計算シェーダーを貸し出す。
        // 各作業領域はシェーダーを借り、提出済みの変換は GPU 完了まで独立した COM 参照を保持する。
        internal sealed class SharedShaders(ID3D11Device device) : IDisposable
        {
            private readonly object gate = new();
            private readonly Dictionary<byte[], ID3D11ComputeShader> shaders = new();

            internal int Count
            {
                get
                {
                    lock (gate)
                    {
                        return shaders.Count;
                    }
                }
            }

            internal ID3D11ComputeShader GetOrCreate(byte[] bytecode)
            {
                lock (gate)
                {
                    if (shaders.TryGetValue(bytecode, out var cached))
                    {
                        return cached;
                    }

                    var shader = device.CreateComputeShader(bytecode);
                    try
                    {
                        shaders.Add(bytecode, shader);
                        return shader;
                    }
                    catch
                    {
                        shader.Dispose();
                        throw;
                    }
                }
            }

            public void Dispose()
            {
                lock (gate)
                {
                    try
                    {
                        DisposePhysical(null, shaders.Values);
                    }
                    finally
                    {
                        shaders.Clear();
                    }
                }
            }
        }

        // 完了済みの変換スロット一つがこの作業領域を所有する。
        // タイムアウト時も、処理中の各コマンドは作業領域を含むネイティブ資源の独立参照を保持する。
        internal sealed class Resources : IDisposable
        {
            private readonly nint deviceIdentity;
            private readonly nint outputIdentity;
            private readonly byte[] program;
            private ID3D11ComputeShader? ownedShader;
            private int disposed;
            internal InputMemoryShare? Memory;
            private static long creations;
            internal static long CreationCount => Interlocked.Read(ref creations);
            internal ID3D11ComputeShader Shader { get; private set; } = null!;
            internal ID3D11UnorderedAccessView? Output { get; private set; }
            internal ID3D11Texture2D? Validation { get; }
            internal ID3D11UnorderedAccessView? ValidationView { get; }
            internal ID3D11Texture2D? Readback { get; }
            internal ID3D11DeviceChild[] ValidationResources { get; } = [];

            internal Resources(ID3D11Device device, ID3D11Texture2D target, byte[] bytecode, InputGpuMemoryBudget? capacity,
                ID3D11UnorderedAccessView? outputView, bool validatePixels, SharedShaders? sharedShaders = null)
            {
                deviceIdentity = device.NativePointer;
                // 公開面の UAV は呼出し側から借りる。作業領域は公開面の入れ替えや寿命に依存しない。
                outputIdentity = outputView is null ? target.NativePointer : 0;
                program = bytecode;
                try
                {
                    Shader = sharedShaders is null
                        ? (ownedShader = device.CreateComputeShader(bytecode))
                        : sharedShaders.GetOrCreate(bytecode);
                    if (outputView is null)
                    {
                        Output = device.CreateUnorderedAccessView(target);
                    }
                    if (validatePixels)
                    {
                        Memory = InputMemoryShare.Own(InputResourceMemory.Reserve(capacity, 4, 4, "video-validation"));
                        Validation = device.CreateTexture2D(new Texture2DDescription(Format.R32_UInt, 1, 1,
                            mipLevels: 1, bindFlags: BindFlags.UnorderedAccess));
                        ValidationView = device.CreateUnorderedAccessView(Validation);
                        Readback = device.CreateTexture2D(new Texture2DDescription(Format.R32_UInt, 1, 1,
                            mipLevels: 1, bindFlags: BindFlags.None, usage: ResourceUsage.Staging, cpuAccessFlags: CpuAccessFlags.Read));
                        ValidationResources = [Validation, ValidationView, Readback];
                    }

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
            internal bool Matches(ID3D11Device device, ID3D11Texture2D target, byte[] bytecode, bool externalOutput,
                bool validatePixels) =>
                deviceIdentity == device.NativePointer
                && outputIdentity == (externalOutput ? 0 : target.NativePointer)
                && ReferenceEquals(program, bytecode)
                && (Validation is not null) == validatePixels;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) != 0)
                {
                    return;
                }

                try
                {
                    DisposeAll(() => Readback?.Dispose(), () => ValidationView?.Dispose(),
                    () => Validation?.Dispose(), () => Output?.Dispose(), () => ownedShader?.Dispose());
                }
                catch { Memory?.Isolate(); NativeResourceIsolation.Retain(new SharpGen.Runtime.ComObject?[] { Readback, ValidationView, Validation, Output, ownedShader }.OfType<SharpGen.Runtime.ComObject>().Where(r => r.NativePointer != 0)); throw; }
                finally { Memory?.Dispose(); Memory = null; }
            }
        }

    }
}
