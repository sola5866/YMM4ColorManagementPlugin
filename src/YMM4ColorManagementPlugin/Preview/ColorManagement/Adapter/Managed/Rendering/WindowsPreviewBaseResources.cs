using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Preview;
using System.Collections.Concurrent;
using SharpGen.Runtime;
using Vortice.Direct2D1;
using Vortice.Direct2D1.Effects;

using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.FrameInputs;
using YMM4ColorManagementPlugin.Preview.FrameInputs;
using YukkuriMovieMaker.Commons;
using YMM4ColorManagementPlugin.Preview.Planning.MonitorIcc;
using YMM4ColorManagementPlugin.Preview.Planning.ToneMapping;

namespace YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.Rendering
{
    // 表示所有者の描画資源を保持する。入力の登録や中核への問い合わせは行わない。
    // 所有者は Draw と EndDraw、完了マーカーの投入後に EndFrame を呼ぶ。
    // 最後の GPU 利用の完了を確認してからこれらの資源を破棄し、ネイティブ入力の処理を再実行することはない。
    internal sealed class WindowsPreviewBaseResources : IDisposable
    {
        private static readonly ConcurrentBag<ComObject[]> Quarantine = [];
        private readonly int thread = Environment.CurrentManagedThreadId;
        private readonly TimelineFrameBounds bounds;
        private readonly Action<Crop> detachInput;
        private Crop? crop;
        private ID2D1Image? cropOutput, appearanceOutput, output;
        private WindowsProjectPreviewAppearanceShader? appearance;
        private PreviewSrgbEncodingShader? srgbEncoding;
        private readonly BufferPrecision? cropPrecision, appearancePrecision, srgbPrecision;
        private long generation;
        private bool active, disposed, faulted;

        internal WindowsPreviewBaseResources(IGraphicsDevicesAndContext devices, int width, int height,
            Action<Crop>? detachInput = null, Action<Crop>? afterCropCreated = null)
        {
            this.detachInput = detachInput ?? (value => value.SetInput(0, null, true));
            bounds = TimelineFrameBoundsResolver.Resolve(width, height);
            if (!bounds.IsValid)
            {
                throw new ArgumentOutOfRangeException(nameof(width));
            }

            try
            {
                crop = new Crop(devices.DeviceContext);
                afterCropCreated?.Invoke(crop);
                crop.BorderMode = BorderMode.Hard;
                crop.Rectangle = TimelineFrameBoundsResolver.DeliveryCrop(bounds);
                cropPrecision = WindowsD2D1FloatPrecision.SetHighestSupported(crop, devices.DeviceContext);
                cropOutput = crop.Output;
                appearance = new WindowsProjectPreviewAppearanceShader(devices);
                appearancePrecision = WindowsD2D1FloatPrecision.SetHighestSupported(appearance, devices.DeviceContext);
                appearanceOutput = appearance.Output;
                appearance.SetInput(0, cropOutput, true);
                srgbEncoding = new PreviewSrgbEncodingShader(devices);
                srgbPrecision = WindowsD2D1FloatPrecision.SetHighestSupported(srgbEncoding, devices.DeviceContext);
                output = srgbEncoding.Output;
                srgbEncoding.SetInput(0, appearanceOutput, true);
            }
            catch (Exception original)
            {
                try
                {
                    Dispose();
                }
                catch (Exception cleanup) { throw new AggregateException(original, cleanup); }
                throw;
            }
        }

        internal INativePreviewFrameTransform BeginFrame(PreviewFrameContext context)
        {
            CheckThread();
            ObjectDisposedException.ThrowIf(disposed, this);
            if (faulted)
            {
                throw new InvalidOperationException("Display base resources require retirement after a failure.");
            }

            ArgumentNullException.ThrowIfNull(context);
            if (active)
            {
                throw new InvalidOperationException("The previous display frame has not ended.");
            }

            if (!context.IsWorkingRgb)
            {
                throw new NotSupportedException("Canonical composition required.");
            }

            var transform = new FrameTransform(this, checked(++generation), context);
            active = true;
            return transform;
        }

        internal void EndFrame()
        {
            CheckThread();
            active = false;
            if (!disposed)
            {
                try
                {
                    detachInput(crop!);
                }
                catch
                {
                    faulted = true;
                    Quarantine.Add(TakeNativeResources());
                    throw;
                }
            }
        }

        private bool TryTransform(long expected, PreviewFrameContext context,
            NativePreviewBaseTransformRequest request, out object? result)
        {
            CheckThread();
            result = null;
            if (disposed || faulted || !active || generation != expected || request.NativeInput is not ID2D1Image input)
            {
                return false;
            }

            if (context.RequiresFloat32 && (cropPrecision != BufferPrecision.PerChannel32Float || appearancePrecision != BufferPrecision.PerChannel32Float || srgbPrecision != BufferPrecision.PerChannel32Float))
            {
                throw new NotSupportedException("Working RGB display base requires FP32 intermediates.");
            }

            var project = new WindowsProjectColorSettings
            {
                DefaultOutputProfile = context.ProjectOutputProfile,
                DefaultSdrWhiteNits = context.ProjectSdrWhiteNits,
                DefaultHdrPeakNits = context.ProjectHdrPeakNits,
            };
            var composite = new WindowsTimelineCompositeColorState(true, context.MustNotReExpand,
                context.ContentFingerprint, context.ContentPeakNits);
            var plan = WindowsProjectPreviewAppearanceResolver.Resolve(request.ApplyProjectAppearance && context.AppearanceEnabled, project, new(composite));
            if (plan.ApplyPixels && plan.SceneWhiteScale > 1 && (cropPrecision is null || appearancePrecision is null))
            {
                throw new NotSupportedException("HDR-project display requires floating-point intermediate effects.");
            }

            appearance!.Configure(plan);
            srgbEncoding!.SceneWhiteScale = 1;
            srgbEncoding.ApplyTransform = true;
            crop!.SetInput(0, input, true);
            result = output;
            return true;
        }

        public void Dispose()
        {
            CheckThread();
            if (disposed)
            {
                return;
            }

            disposed = true;
            active = false;
            var errors = new List<Exception>();
            void Release(Action action)
            {
                try
                {
                    action();
                }
                catch (Exception error) { errors.Add(error); }
            }
            Release(() => crop?.SetInput(0, null, true));
            Release(() => appearance?.SetInput(0, null, true));
            Release(() => srgbEncoding?.SetInput(0, null, true));
            foreach (var resource in new IDisposable?[] { output, srgbEncoding, appearanceOutput, appearance, cropOutput, crop })
            {
                if (resource is not null)
                {
                    Release(resource.Dispose);
                }
            }

            if (errors.Count != 0)
            {
                Quarantine.Add(TakeNativeResources());
                throw new AggregateException("Display base resources could not be fully released.", errors);
            }
        }

        // ネイティブ処理を呼び出さずに参照の所有権を移す。
        // 失敗した入力切り離しのコールバックや、以前のフレーム変換そのものは隔離しない。
        internal ComObject[] TakeNativeResources()
        {
            var retained = new ComObject?[] { output, srgbEncoding, appearanceOutput, appearance, cropOutput, crop }
                .OfType<ComObject>().Where(value => value.NativePointer != 0).ToArray();
            output = null;
            srgbEncoding = null;
            appearanceOutput = null;
            appearance = null;
            cropOutput = null;
            crop = null;
            active = false;
            faulted = true;
            disposed = true;
            return retained;
        }

        private void CheckThread()
        {
            if (thread != Environment.CurrentManagedThreadId)
            {
                throw new InvalidOperationException("Wrong display owner thread.");
            }
        }

        private sealed class FrameTransform(WindowsPreviewBaseResources owner, long generation, PreviewFrameContext context)
            : INativePreviewFrameTransform
        {
            public PreviewBaseTransformPlan GetBaseTransformPlan() => new()
            {
                ApplyPixels = true,
                ContextUnavailable = false,
                Reason = "canonical-working-pixels-to-legacy-display"
            };
            public bool TryTransformBase(NativePreviewBaseTransformRequest request, out object? output)
            {
                ArgumentNullException.ThrowIfNull(request);
                return owner.TryTransform(generation, context, request, out output);
            }
        }
    }
}
