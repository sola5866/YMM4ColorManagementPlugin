using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Transforms.Effects
{
    // 数値計画の準備とシェーダー登録は処理器が所有する。
    // 生成したノードは、現在のルートで GPU 完了を扱う所有者へ直接渡す。
    internal sealed class DirectXEffectGraphConversionRenderer : IDisposable
    {
        internal sealed record Prepared(EffectColorDescription Output, GpuEncodingProgram? Program);
        private readonly ColorEncodingPlanCache colors = new();
        private readonly GpuEncodingProgramCache programs = new();
        private ColorEncodingDrawing.PreparedProgram? bytes;
        private ColorEncodingDrawing.Registration? registration;

        internal Prepared? Prepare(EffectColorDescription input, IColorDefinitionView definitions, EffectColorTarget target,
            EffectColorTarget? reinterpretInput = null)
        {
            if (input.Encoding.Definition is null || target.Encoding?.Definition is not { } to
                || input.Pixels.Alpha != AlphaMode.Premultiplied
                || input.RgbSemantics is not { Luminance: RgbLuminanceState.Absolute } semantics)
            {
                return null;
            }

            try
            {
                if (!colors.MatchesRgb(definitions, input.Encoding, input.Pixels, semantics))
                {
                    return null;
                }

                var source = reinterpretInput is null ? input : colors.DescribeActual(definitions, reinterpretInput, false);
                if (source.Encoding.Definition is not { } from || source.Pixels.Alpha != input.Pixels.Alpha)
                {
                    return null;
                }

                var output = colors.DescribeActual(definitions, target, true);
                if (EffectFrameFormatSelector.Same(source, output))
                {
                    return new(output, null);
                }

                var before = colors.Compile(definitions, from, source.Encoding.Parameters);
                var after = colors.Compile(definitions, to, target.Encoding.Parameters);
                var program = programs.Get(before, after, output.Pixels, false, null);
                return program is not null && ColorEncodingConversionProgram.CanDraw(program) ? new(output, program) : null;
            }
            catch (ArgumentException) { return null; }
            catch (NotSupportedException) { return null; }
        }

        internal DirectXWorkingGraphNode Create(Prepared prepared, DirectXFrameIdentityOwner identity,
            ID2D1DeviceContext context, ID2D1Image input)
        {
            var program = prepared.Program ?? throw new InvalidOperationException("An identity graph has no conversion node.");
            if (bytes is null || !bytes.Matches(program, ColorEncodingDirection.Encode, true, ColorEncodingNumericStorage.Rgb32))
            {
                bytes = new(program, ColorEncodingDirection.Encode, true, ColorEncodingNumericStorage.Rgb32);
            }

            if (registration is null || !registration.Matches(context, identity.Stamp, bytes))
            {
                var previous = registration;
                registration = null;
                previous?.Close();
                registration = bytes.Register(context, identity.Stamp, workerNeutral: true);
            }
            return DirectXWorkingGraphNode.Create(identity, context, program, input, bytes, registration);
        }

        public void Dispose() => registration?.Close();
    }
}
