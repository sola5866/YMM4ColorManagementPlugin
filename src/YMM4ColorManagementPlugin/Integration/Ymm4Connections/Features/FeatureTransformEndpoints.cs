using System.Text.Json;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Icc;
using YMM4ColorManagementPlugin.Rendering.DirectX.Writers.ColorTransform;
using YMM4ColorManagementPlugin.Rendering.DirectX.Writers.ColorTransform.Direct3D11;

namespace YMM4ColorManagementPlugin.Integration.Ymm4Connections.Features
{
    // v2 は用途ごとの準備口を返します。借用と返却は元の用途の契約に従います。
    internal static partial class FeatureTransformEndpoints
    {
        internal static object? Resolve(string purpose) => purpose switch
        {
            "input-to-canonical" => (Func<string, int, string, (object? Execute, string? Reason)>)PrepareIcc,
            "export-output" => (Func<ID3D11Device, int, int, string, object, object[]>)PrepareExport,
            _ => null,
        };

        private static (object? Execute, string? Reason) PrepareIcc(string model, int sampleDepth, string destination)
        {
            if (model is not ("Rgb" or "Cmyk") || sampleDepth is not (8 or 16) ||
                !Enum.TryParse<OriginalImageRenderTarget>(destination, out var target) || target == OriginalImageRenderTarget.StandardBgra ||
                !Enum.IsDefined(target))
            {
                return (null, "input-icc-format-unsupported");
            }

            void Execute(ID2D1DeviceContext device, object state, ReadOnlyMemory<ushort> samples,
                ReadOnlyMemory<ushort> separateAlpha, CancellationToken token)
            {
                if (state is not ValueTuple<Direct2DOriginalImageConversion, OriginalImageDescription> input ||
                    input.Item2.SourceColor.Kind != OriginalImageColorKind.EmbeddedIcc || input.Item2.Model.ToString() != model ||
                    input.Item2.SampleDepth != sampleDepth)
                {
                    throw new ArgumentException("input-icc-request-differs", nameof(state));
                }

                input.Item1.ExecuteAccepted(device, input.Item2, samples, separateAlpha, token, target);
            }

            return ((Action<ID2D1DeviceContext, object, ReadOnlyMemory<ushort>, ReadOnlyMemory<ushort>, CancellationToken>)Execute, null);
        }

        internal static object[] PrepareExport(ID3D11Device device, int width, int height, string request, object leasedInput)
        {
            if (leasedInput is not ValueTuple<ColorFrameInfo, IGpuResourceMemoryBudget> input)
            {
                throw new ArgumentException("writer-transform-input-invalid", nameof(leasedInput));
            }

            var (info, budget) = input;
            using var document = JsonDocument.Parse(request);
            var values = document.RootElement;
            var description = new BoundedOutputColorDescription(values.GetProperty("Profile").GetString()!,
                values.GetProperty("White").GetDouble(), values.GetProperty("Peak").GetDouble(),
                values.GetProperty("Mapping").Deserialize<OutputMappingRequest>()!);
            var stage = new BoundedOutputColorTransform(device, width, height, description, info, info.Color.Definitions, false, budget);
            void Dispatch(ID3D11DeviceContext context, ID3D11ShaderResourceView source, Action submitted)
            {
                var issued = false;
                try
                {
                    stage.Dispatch(context, source, ref issued);
                }
                finally
                {
                    if (issued)
                    {
                        submitted();
                    }
                }
            }

            return [(Action<ID3D11DeviceContext, ID3D11ShaderResourceView, Action>)Dispatch,
                (Func<ID3D11Texture2D>)(() => stage.EncodedTexture), (Func<ID3D11ShaderResourceView>)(() => stage.EncodedView),
                (Func<ID3D11Texture2D>)(() => stage.ValidationTexture), (Action)stage.IsolateMemory, stage];
        }
    }
}
