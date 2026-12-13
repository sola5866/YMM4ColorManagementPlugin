using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using Vortice.Direct2D1;
using Vortice.DXGI;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Retirement;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Memory;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Presentation
{
    // セッションが保持し、同じコンテキストで一度に一つの借用だけがアクセスする。
    internal sealed class LinearGraphResources : IDisposable
    {
        private DirectXBitmapAllocation? target;
        private (int Width, int Height, PixelFormat Format) targetKey;
        private ColorEncodingDrawing? drawing;
        private ID2D1Image? output;
        private ExecutionContextStamp drawingStamp;
        private readonly ColorEncodingPlanCache workingPlans = new();
        private ColorEncodingDrawing.Registration? workingRegistration;
        private ColorEncodingPlan? preparedWorkingPlan;
        private ColorEncodingDrawing.PreparedProgram? preparedWorkingProgram;
        internal int WorkingProgramPreparationsForTests
        {
            get; private set;
        }
        internal ColorEncodingDrawing.Registration? RegistrationForTests => workingRegistration;
        internal int WorkingPlansForTests => workingPlans.CountForTests;
        internal ID2D1Bitmap1 AcquireTarget(ID2D1DeviceContext dc, int width, int height, PixelFormat format)
        {
            if (target is null || targetKey != (width, height, format))
            {
                var storage = format switch
                {
                    PixelFormat.Rgba16Float => Format.R16G16B16A16_Float,
                    PixelFormat.Rgba32Float => Format.R32G32B32A32_Float,
                    _ => throw new ArgumentOutOfRangeException(nameof(format)),
                };
                target?.Dispose();
                target = null;
                target = DirectXBitmapAllocation.Create(dc, width, height, storage);
                targetKey = (width, height, format);
            }
            return target.Bitmap;
        }

        internal ID2D1Image Decode(ID2D1DeviceContext dc, ColorFrameInfo header, ID2D1Image input)
        {
            var plan = header.ColorOrNull?.Resolved?.Plan ??
                workingPlans.Prepare(header.Color.Definitions, header.PixelEncoding.Definition!, header.PixelEncoding.Parameters,
                    header.Encoding.ReferenceWhite, header.Encoding.NominalPeak, requireInverse: false).Plan;
            if (drawing is null || drawingStamp != header.Context || plan.PlanIdentity != preparedWorkingPlan?.PlanIdentity)
            {
                ReleaseDrawing();
                drawing = AcquireWorkingDrawing(dc, header.Context, plan, "linear-bt2020");
                drawingStamp = header.Context;
            }

            drawing.Effect.SetInput(0, input, true);
            return output ??= drawing.Effect.Output;
        }

        // 計画キャッシュは変更不可の解決済み計画を返す。
        // このターゲット所有者には現在の計画で準備したシェーダーと係数を保持する。診断キーからは再使用可否を決めない。
        internal ColorEncodingDrawing AcquireWorkingDrawing(ID2D1DeviceContext dc, ExecutionContextStamp stamp, ColorEncodingPlan plan, string key)
        {
            ArgumentNullException.ThrowIfNull(plan);
            var changed = !ReferenceEquals(preparedWorkingPlan, plan);
            var prepared = changed ? ColorEncodingDrawing.PreparedProgram.ForLinearDecode(plan) : preparedWorkingProgram!;
            var previous = workingRegistration;
            var reuse = previous is not null && previous.Matches(dc, stamp, prepared);
            var candidate = reuse ? previous! : prepared.Register(dc, stamp, workerNeutral: true);
            ColorEncodingDrawing? drawing = null;
            try
            {
                drawing = prepared.CreateDrawing(dc, key, candidate);
                if (!reuse)
                {
                    previous?.Close();
                    workingRegistration = candidate;
                }
            }
            catch (Exception failure)
            {
                if (!reuse)
                {
                    try { candidate.Close(); }
                    catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
                }
                drawing?.DiscardUnsubmitted(failure);
                throw;
            }
            if (changed)
            {
                preparedWorkingProgram = prepared;
                preparedWorkingPlan = plan;
                WorkingProgramPreparationsForTests++;
            }
            return drawing;
        }
        internal void Retire(bool isolate)
        {
            if (!isolate)
            {
                drawing?.ClearInput();
                return;
            }

            try
            {
                if (drawing is not null)
                {
                    drawing.IsolateRegistration();
                    var resources = drawing.GetNativeForIsolation();
                    NativeResourceIsolation.Retain(output is null ? resources : [.. resources, output]);
                }
            }
            finally
            {
                drawing = null;
                output = null;
                workingRegistration = null;
                target?.Isolate();
                target = null;
            }
        }

        private void ReleaseDrawing()
        {
            output?.Dispose();
            output = null;
            drawing?.Dispose();
            drawing?.ReturnRegistration();
            drawing = null;
        }

        public void Dispose()
        {
            try { ReleaseDrawing(); }
            finally
            {
                try { workingRegistration?.Close(); }
                finally { target?.Dispose(); }
            }
        }
    }
}
