using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Writers
{
    // 同じ書き出し操作で数値計画とシェーダー登録を共有する。入力を接続したノードは各フレームが所有する。
    internal sealed class DirectXWriterOutputGraph : IDisposable
    {
        private readonly GpuEncodingProgramCache programs = new();
        private ColorEncodingDrawing.Registration? registration;

        internal GpuEncodingProgram? Prepare(CompositeFrameInfo info, RgbColorDescription target, TimelineFrameBounds canvas)
        {
            // 奇数寸法では確定した出力色の画素を半画素ずらして配置する。従来の補間順を維持する。
            if ((canvas.Width & 1) != 0 || (canvas.Height & 1) != 0 ||
                info.Info.ColorOrNull?.Resolved is not { } before || target.Resolved is not { } after ||
                info.ProjectColor is not { } requested || !requested.Encoding.Equals(target.Encoding) ||
                requested.Pixels != target.Pixels || after.Semantics != target.Semantics)
            {
                return null;
            }

            var program = programs.Get(before.Plan, after.Plan, target.Pixels, alias: false, mapping: null);
            return program is not null && ColorEncodingConversionProgram.CanDraw(program) ? program : null;
        }

        internal DirectXWorkingGraphNode Create(DirectXFrameIdentityOwner identity, ID2D1DeviceContext context,
            GpuEncodingProgram program, ID2D1Image input)
        {
            var prepared = ColorEncodingDrawing.PreparedProgram.ForWorking(program);
            if (registration is null || !registration.MatchesKnownContext(context, identity.Stamp, prepared))
            {
                Dispose();
                registration = prepared.Register(context, identity.Stamp, workerNeutral: true);
            }

            return DirectXWorkingGraphNode.Create(identity, context, program, input, registration);
        }

        public void Dispose()
        {
            var previous = registration;
            registration = null;
            previous?.Close();
        }
    }
}
