using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.Shaders;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.Submission;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Planning;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.InputFormats
{
    // 排他的に借りたワーカーでアップロードと変換を同じコマンドリストに記録する。
    // 前回の変換が面を読み終えた順に、即時キューが次の書き込みを実行する。
    internal sealed class D3D11CpuInputToSourceRgbConverter(
        D3D11DeviceSubmissionOwner owner, D3D11ColorEncodingDispatch.SharedShaders shaders) : IDisposable
    {
        private D3D11ColorEncodingDispatch.Resources? workspace;
        private D3D11SourceRgbConstantBuffer? constants;
        private UploadSurfaces? uploads;

        internal static bool Supports(SourceRgbReconstructionPlan plan) =>
            plan.IntegerConstruction.Layout != IntegerSourceRgbLayout.PackedYuv;

        internal (string Reason, bool CreatedUploads, bool CreatedWorkspace) Convert(
            DecodedFrame frame, SourceRgbReconstructionPlan plan, D3D11ColorEncodingDispatch.ValidatedOutput output,
            TimeSpan timeout, Action<D3D11SubmissionState> observe,
            Func<string, D3D11PendingCanonicalCompletion, bool>? enqueuePublication = null)
        {
            owner.VerifyAccess();
            var construction = plan.IntegerConstruction;
            var reason = construction.Layout switch
            {
                IntegerSourceRgbLayout.PackedRgb => "gpu-uploaded-packed-rgb-canonical-selected",
                IntegerSourceRgbLayout.PlanarRgb => "gpu-uploaded-planar-rgb-canonical-selected",
                IntegerSourceRgbLayout.PlanarYuv => "gpu-uploaded-planar-yuv-canonical-selected",
                IntegerSourceRgbLayout.SemiPlanarYuv => "gpu-uploaded-semiplanar-yuv-canonical-selected",
                _ => throw new NotSupportedException("cpu-video-gpu-plan-unsupported"),
            };
            var program = D3D11VideoInputShaderBytecode.Get(D3D11SourceRgbBindings.GetShaderKey(construction));
            var validatePixels = D3D11DecodedInputToSourceRgbShader.PixelValidationEnabled;
            var options = D3D11SourceRgbReconstructionOptions.Create(plan).WithPixelValidation(validatePixels);
            if (!frame.Storage.HasSameVisibleStorageAs(plan.Source))
            {
                throw new ArgumentException("The upload storage does not match the integer construction.", nameof(frame));
            }

            var constantBuffer = constants ??= new(owner.Device, owner.Capacity);
            var createdUploads = uploads is null || !uploads.Matches(frame.Storage);
            if (createdUploads)
            {
                ReleaseUploads();
                uploads = new(owner.Device, owner.Capacity, frame, construction);
            }

            var createdWorkspace = workspace is null || !workspace.Matches(owner.Device, output.Texture, program,
                externalOutput: true, validatePixels: validatePixels);
            if (createdWorkspace)
            {
                ReleaseWorkspace();
                workspace = new(owner.Device, output.Texture, program, owner.Capacity, output.View,
                    validatePixels: validatePixels, sharedShaders: shaders);
            }

            if (System.Runtime.InteropServices.MemoryMarshal.TryGetArray(frame.Payload.Data, out var payload)
                && payload.Array is { } array)
            {
                owner.Capacity?.Cpu.AdoptBytes(array, "video-cpu-input-payload");
            }

            var currentUploads = uploads!;
            D3D11ColorEncodingDispatch.Execute(owner, frame.Storage.Width, frame.Storage.Height, output.Texture, program,
                currentUploads.Views, currentUploads.Resources, timeout, observe, constantBuffer.Buffer,
                context => constantBuffer.Update(context, in options), reusable: workspace,
                physicalMemory: [currentUploads.Memory, constantBuffer.Memory], outputView: output.View, validatedOutput: output,
                validatePixels: validatePixels,
                prepareCompletion: enqueuePublication is null ? null : pending => () => enqueuePublication(reason, pending),
                uploadSources: context => currentUploads.Update(context, frame.Payload));
            return (reason, createdUploads, createdWorkspace);
        }

        public void Dispose() => D3D11ColorEncodingDispatch.DisposeAll(ReleaseWorkspace, ReleaseUploads, () => constants?.Dispose());

        private void ReleaseWorkspace()
        {
            var previous = workspace;
            workspace = null;
            previous?.Dispose();
        }

        private void ReleaseUploads()
        {
            var previous = uploads;
            uploads = null;
            previous?.Dispose();
        }

        private sealed class UploadSurfaces : IDisposable
        {
            private readonly DecodedStorageDescriptor storage;
            private readonly DecodedPlaneComponent[] components;
            internal ID3D11ShaderResourceView[] Views
            {
                get;
            }
            internal ID3D11DeviceChild[] Resources
            {
                get;
            }
            internal InputMemoryShare? Memory
            {
                get;
            }

            internal UploadSurfaces(ID3D11Device device, InputGpuMemoryBudget? budget, DecodedFrame frame,
                IntegerSourceRgbConstruction construction)
            {
                storage = frame.Storage;
                components = new DecodedPlaneComponent[construction.PlaneCount];
                Views = new ID3D11ShaderResourceView[components.Length];
                Resources = new ID3D11DeviceChild[2 * components.Length];
                var bytes = frame.Payload.Planes.Sum(plane => checked((long)plane.RowBytes * plane.Rows));
                Memory = InputMemoryShare.Own(InputResourceMemory.Reserve(budget, bytes, 0, "video-cpu-upload"));
                try
                {
                    for (var index = 0; index < components.Length; index++)
                    {
                        var plane = construction.GetPlane(index);
                        components[index] = plane.Component;
                        var format = D3D11SourceRgbBindings.GetSeparatePlaneFormat(construction, index);
                        var texture = device.CreateTexture2D(new Texture2DDescription(format, plane.Width,
                            plane.Height, mipLevels: 1, bindFlags: BindFlags.ShaderResource));
                        Resources[2 * index] = texture;
                        Resources[2 * index + 1] = Views[index] = device.CreateShaderResourceView(texture);
                    }

                    D3D11SourceRgbBindings.ValidateSeparatePlaneViews(device, construction, Views, Resources);
                    Memory?.Commit();
                }
                catch (Exception error)
                {
                    try
                    {
                        Dispose();
                    }
                    catch (Exception cleanup) { error.Data["CPU upload cleanup"] = cleanup; }
                    throw;
                }
            }

            internal bool Matches(DecodedStorageDescriptor source) =>
                storage.Storage == source.Storage && storage.Width == source.Width && storage.Height == source.Height;

            internal unsafe void Update(ID3D11DeviceContext context, DecodedCpuFramePayload payload)
            {
                // UpdateSubresource は記録時に入力をコピーする。ピン留めはこの呼び出し中だけ行う。
                using var bytes = payload.Data.Pin();
                for (var index = 0; index < components.Length; index++)
                {
                    var plane = payload.GetPlane(components[index]);
                    context.UpdateSubresource((ID3D11Texture2D)Resources[2 * index], 0, null,
                        (nint)((byte*)bytes.Pointer + plane.Offset), plane.Stride, 0);
                }
            }

            public void Dispose()
            {
                try
                {
                    D3D11ColorEncodingDispatch.DisposePhysical(Memory, Resources.Reverse());
                }
                finally { Memory?.Dispose(); }
            }
        }
    }
}
