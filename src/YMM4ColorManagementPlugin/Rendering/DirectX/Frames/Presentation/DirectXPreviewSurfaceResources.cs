using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using Vortice.Direct2D1;
using Vortice.DXGI;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Memory;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Presentation
{
    // 一回の同期 Draw が、ターゲット世代に属する作業領域を排他的に借りる。
    // 記録を閉じたコマンドリストは描画ごとに作り、完了済みビットマップのストレージだけを再使用する。
    internal sealed class DirectXPreviewSurfaceResources : IDisposable
    {
        private readonly nint context;
        private readonly int width, height, thread = Environment.CurrentManagedThreadId;
        private readonly PixelFormat format;
        private DirectXBitmapAllocation? target;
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
        private bool active, closed;
        internal DirectXPreviewSurfaceResources(ID2D1DeviceContext dc, int width, int height, PixelFormat format, bool allocateTarget = true)
        {
            context = dc.NativePointer;
            this.width = width;
            this.height = height;
            this.format = format;
            try
            {
                if (allocateTarget)
                {
                    target = DirectXBitmapAllocation.Create(dc, width, height, MaterializationFormat(format));
                }
            }
            catch (Exception primary) { try { Dispose(); } catch (Exception cleanup) { throw new AggregateException(primary, cleanup); } throw; }
        }
        // BGRA8 はネイティブの描画先形式。評価前の表示グラフは、その精度に制限しない。
        // コマンドリスト入力を先に量子化すると、1 を超える値がクランプされ、
        // プロジェクトの白を表示調整や ICC で正規化できなくなる。
        // 量子化は完了済みビットマップをネイティブの描画先へ描く時点で行う。
        internal static Format MaterializationFormat(PixelFormat consumerFormat) =>
            consumerFormat == PixelFormat.Rgba16Float ? Format.R16G16B16A16_Float : Format.R32G32B32A32_Float;

        internal ID2D1Bitmap1 AcquireTarget(ID2D1DeviceContext dc, int w, int h, PixelFormat f)
        {
            CheckThread();
            ObjectDisposedException.ThrowIf(closed, this);
            if (active || dc.NativePointer != context || w != width || h != height || f != format)
            {
                throw new InvalidOperationException("Preview surface workspace changed or is still in use.");
            }

            target ??= DirectXBitmapAllocation.Create(dc, width, height, MaterializationFormat(format));
            active = true;
            return target.Bitmap;
        }
        internal void AcquireGraph(ID2D1DeviceContext dc, int w, int h, PixelFormat f)
        {
            CheckThread();
            ObjectDisposedException.ThrowIf(closed, this);
            if (active || dc.NativePointer != context || w != width || h != height || f != format)
            {
                throw new InvalidOperationException("Preview surface workspace changed or is still in use.");
            }

            active = true;
        }
        internal ColorEncodingPlan PrepareWorkingPlan(ID2D1DeviceContext dc, ColorFrameInfo header, IColorDefinitionView definitions)
        {
            CheckThread();
            ObjectDisposedException.ThrowIf(closed, this);
            if (!active || dc.NativePointer != context)
            {
                throw new InvalidOperationException("Preview working plan requires its active workspace.");
            }

            return header.ColorOrNull?.Resolved?.Plan ??
                workingPlans.Prepare(definitions, header.PixelEncoding.Definition!, header.PixelEncoding.Parameters,
                    header.Encoding.ReferenceWhite, header.Encoding.NominalPeak, requireInverse: false).Plan;
        }
        internal void Complete()
        {
            CheckThread();
            if (!active || closed)
            {
                throw new InvalidOperationException("Preview surface returned twice.");
            }

            active = false;
        }
        // 計画キャッシュは変更不可の解決済み計画を返す。
        // このターゲット所有者には現在の計画で準備したバイト列だけを保持する。診断キーからは再使用可否を決めない。
        internal ColorEncodingDrawing AcquireWorkingDrawing(ID2D1DeviceContext dc, ExecutionContextStamp stamp, ColorEncodingPlan plan, string key)
        {
            ArgumentNullException.ThrowIfNull(plan);
            CheckThread();
            ObjectDisposedException.ThrowIf(closed, this);
            if (!active || dc.NativePointer != context)
            {
                throw new InvalidOperationException("Preview effect requires its active workspace.");
            }

            if (!ReferenceEquals(preparedWorkingPlan, plan))
            {
                preparedWorkingProgram = ColorEncodingDrawing.PreparedProgram.ForPreviewWorkingDecode(plan);
                preparedWorkingPlan = plan;
                WorkingProgramPreparationsForTests++;
            }
            var prepared = preparedWorkingProgram!;
            if (workingRegistration is null || !workingRegistration.Matches(dc, stamp, prepared))
            {
                workingRegistration?.Close();
                workingRegistration = prepared.Register(dc, stamp);
            }
            return workingRegistration.Lend(dc, key);
        }
        internal void Isolate()
        {
            CheckThread();
            if (closed)
            {
                return;
            }

            var errors = new List<Exception>();
            try
            {
                workingRegistration?.Isolate();
            }
            catch (Exception e) { errors.Add(e); }
            try
            {
                target?.Isolate();
            }
            catch (Exception e) { errors.Add(e); }
            target = null;
            workingPlans.Clear();
            preparedWorkingPlan = null;
            preparedWorkingProgram = null;
            active = false;
            closed = true;
            if (errors.Count != 0)
            {
                throw new AggregateException("Preview surface isolation failed.", errors);
            }
        }
        public void Dispose()
        {
            CheckThread();
            if (closed)
            {
                return;
            }

            var errors = new List<Exception>();
            try
            {
                workingRegistration?.Close();
            }
            catch (Exception e) { errors.Add(e); }
            if (active)
            {
                var busy = new InvalidOperationException("Preview surface GPU use has not retired.");
                if (errors.Count == 0)
                {
                    throw busy;
                }

                errors.Add(busy);
                throw new AggregateException("Preview surface cleanup failed.", errors);
            }
            try
            {
                target?.Dispose();
            }
            catch (Exception e) { errors.Add(e); }
            if (errors.Count != 0)
            {
                try
                {
                    Isolate();
                }
                catch (Exception e) { errors.Add(e); }
                throw new AggregateException("Preview surface cleanup failed.", errors);
            }
            target = null;
            workingPlans.Clear();
            preparedWorkingPlan = null;
            preparedWorkingProgram = null;
            closed = true;
        }
        private void CheckThread()
        {
            if (thread != Environment.CurrentManagedThreadId)
            {
                throw new InvalidOperationException("Preview surface owner thread changed.");
            }
        }
    }
}
