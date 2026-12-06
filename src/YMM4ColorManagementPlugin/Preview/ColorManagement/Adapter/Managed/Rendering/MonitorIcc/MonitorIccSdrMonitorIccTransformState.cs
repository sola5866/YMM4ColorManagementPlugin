using YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.FrameInputs;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.ColorModel.Icc;
using Vortice.Direct2D1;
using Vortice.Direct2D1.Effects;
using Vortice.WIC;
using YukkuriMovieMaker.Commons;
using YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.Rendering;
using YMM4ColorManagementPlugin.Preview.DisplayState.MonitorIcc;
using YMM4ColorManagementPlugin.Preview.Planning.MonitorIcc;
using ColorSpace = Vortice.Direct2D1.ColorSpace;

namespace YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.Rendering.MonitorIcc
{
    // パッチのヘルパーから戻った後も Direct2D が使う遅延評価用の資源を保持する。
    // YMM4 の入力画像はグラフに接続するだけで、ここでは解放しない。
    internal sealed class MonitorIccSdrMonitorIccTransformState : IDisposable
    {
        private readonly MonitorColorProfileDescriptor profile;
        private readonly MonitorIccSdrMonitorSourceProfile sourceProfile;
        private readonly ProjectPreviewAppearancePlan? appearancePlan;
        private readonly TimelineFrameBounds frameBounds;
        private readonly nint resourceContext;
        private readonly bool requiresFloat32;
        private readonly Crop frameCrop;
        private readonly ID2D1Image frameCropOutput;
        private readonly Vortice.Direct2D1.Effects.ColorManagement effect;
        private readonly ID2D1ColorContext sourceContext;
        private readonly ID2D1ColorContext destinationMonitor;
        private readonly ID2D1Image output;
        private readonly WindowsProjectPreviewAppearanceShader? appearanceShader;
        private readonly ID2D1Image? appearanceOutput;
        private readonly BufferPrecision? frameCropPrecision;
        private readonly BufferPrecision intermediatePrecision;
        private readonly ColormanagementQuality colorManagementQuality;
        private bool disposed;
        private int nativeTransferred;

        public MonitorIccSdrMonitorIccTransformState(
            IGraphicsDevicesAndContext devices,
            ID2D1DeviceContext6 deviceContext,
            MonitorColorProfileDescriptor profile,
            MonitorIccSdrMonitorSourceProfile sourceProfile,
            ProjectPreviewAppearancePlan? appearancePlan,
            TimelineFrameBounds frameBounds,
            bool requiresFloat32)
        {
            this.profile = profile;
            this.sourceProfile = sourceProfile;
            this.appearancePlan = appearancePlan;
            this.frameBounds = frameBounds;
            resourceContext = deviceContext.NativePointer;
            this.requiresFloat32 = requiresFloat32;
            if (!frameBounds.IsValid)
            {
                throw new ArgumentOutOfRangeException(nameof(frameBounds), "Timeline frame bounds must be positive.");
            }

            ID2D1ColorContext? source = null;
            ID2D1ColorContext? destination = null;
            Vortice.Direct2D1.Effects.ColorManagement? createdEffect = null;
            ID2D1Image? createdOutput = null;
            WindowsProjectPreviewAppearanceShader? createdAppearance = null;
            ID2D1Image? createdAppearanceOutput = null;
            Crop? createdFrameCrop = null;
            ID2D1Image? createdFrameCropOutput = null;
            var creationStage = "frame-crop";
            try
            {
                createdFrameCrop = new Crop(deviceContext);
                createdFrameCrop.Rectangle = TimelineFrameBoundsResolver.DeliveryCrop(frameBounds);
                createdFrameCrop.BorderMode = BorderMode.Hard;
                // モニター ICC 経路のスワップチェーンは BGRA8 だが、HDR プロジェクトのシーン値は
                // 次のシェーダーでプロジェクトの SDR 白を表示白に移すまで、1.0 を超える範囲を保持する必要がある。
                // この上流の Crop に浮動小数点精度を指定しないと、Direct2D が出力先の精度で実体化し、
                // 100 nit からプロジェクトの SDR 白までの値をクリップすることがある。
                // その場合、後段で白を調整しても失った階調は復元できない。
                frameCropPrecision = WindowsD2D1FloatPrecision.SetHighestSupported(createdFrameCrop, deviceContext);
                if (appearancePlan?.ApplyPixels == true
                    && appearancePlan.SceneWhiteScale > 1f
                    && frameCropPrecision is null)
                {
                    throw new NotSupportedException(
                        "HDR-project legacy appearance requires a floating-point frame crop.");
                }
                createdFrameCropOutput = createdFrameCrop.Output;
                creationStage = "source-color-context";
                source = sourceProfile switch
                {
                    MonitorIccSdrMonitorSourceProfile.LinearBt2020 => CreateLinearBt2020ColorContext(deviceContext),
                    MonitorIccSdrMonitorSourceProfile.LinearBt709 => deviceContext.CreateColorContext(ColorSpace.ScRgb, []),
                    _ => deviceContext.CreateColorContext(ColorSpace.Srgb, []),
                };
                creationStage = "destination-monitor-context";
                destination = CreateMonitorColorContext(deviceContext, profile);
                creationStage = "color-management-effect";
                createdEffect = new Vortice.Direct2D1.Effects.ColorManagement(deviceContext);
                createdEffect.SourceColorContext = source;
                createdEffect.DestinationColorContext = destination;
                createdEffect.SourceRenderingIntent = ColorManagementRenderingIntent.RelativeColorimetric;
                createdEffect.DestinationRenderingIntent = ColorManagementRenderingIntent.RelativeColorimetric;
                createdEffect.AlphaMode = ColorManagementAlphaMode.Premultiplied;
                creationStage = "color-management-precision";
                (intermediatePrecision, colorManagementQuality) =
                    ConfigureColorManagementPrecision(createdEffect, deviceContext);
                if (requiresFloat32 &&
                    (intermediatePrecision != BufferPrecision.PerChannel32Float || frameCropPrecision != BufferPrecision.PerChannel32Float))
                {
                    throw new NotSupportedException("Working RGB ICC display requires actual FP32 intermediate precision.");
                }

                creationStage = "color-management-output";
                createdOutput = createdEffect.Output;
                if (appearancePlan?.ApplyPixels == true)
                {
                    creationStage = "project-appearance";
                    createdAppearance = new WindowsProjectPreviewAppearanceShader(devices);
                    ConfigureShaderPrecision(createdAppearance);
                    createdAppearance.Configure(appearancePlan);
                    createdAppearanceOutput = createdAppearance.Output;
                }
            }
            catch (Exception ex)
            {
                throw RollbackInitialization(ex, creationStage,
                    [createdFrameCropOutput, createdFrameCrop, createdAppearanceOutput, createdAppearance,
                     createdOutput, createdEffect, destination, source]);
            }

            sourceContext = source;
            destinationMonitor = destination;
            effect = createdEffect;
            output = createdOutput;
            appearanceShader = createdAppearance;
            appearanceOutput = createdAppearanceOutput;
            frameCrop = createdFrameCrop;
            frameCropOutput = createdFrameCropOutput;

            void ConfigureShaderPrecision(ID2D1Effect shader)
            {
                if (requiresFloat32)
                {
                    WindowsD2D1FloatPrecision.RequireFloat32(shader, deviceContext);
                }
                else
                {
                    WindowsD2D1FloatPrecision.SetHighestSupported(shader, deviceContext);
                }
            }
        }

        public ID2D1Image Output => output;

        internal static Exception RollbackInitialization(Exception primary, string stage,
            SharpGen.Runtime.ComObject?[] resources, Action<SharpGen.Runtime.ComObject>? release = null)
        {
            List<Exception>? failures = null;
            foreach (var resource in resources)
            {
                if (resource is null)
                {
                    continue;
                }

                try
                {
                    if (release is null)
                    {
                        resource.Dispose();
                    }
                    else
                    {
                        release(resource);
                    }
                }
                catch (Exception ex) { (failures ??= []).Add(ex); }
            }
            var message = $"Legacy monitor ICC graph creation failed at {stage}: {primary.Message}";
            if (failures is null)
            {
                return new InvalidOperationException(message, primary);
            }

            PreviewNativeIsolation.Retain(resources.OfType<SharpGen.Runtime.ComObject>(), "icc-construction-rollback-failed");
            return new AggregateException(message, new[] { primary }.Concat(failures));
        }

        public BufferPrecision IntermediatePrecision => intermediatePrecision;
        public string FrameCropPrecision => frameCropPrecision?.ToString() ?? "Default";

        public ColormanagementQuality ColorManagementQuality => colorManagementQuality;

        public bool Matches(
            MonitorColorProfileDescriptor candidateProfile,
            MonitorIccSdrMonitorSourceProfile candidateSourceProfile,
            ProjectPreviewAppearancePlan? candidateAppearancePlan,
            TimelineFrameBounds candidateFrameBounds,
            nint candidateContext,
            bool candidateRequiresFloat32) =>
            resourceContext == candidateContext
            && requiresFloat32 == candidateRequiresFloat32
            && ReferenceEquals(profile, candidateProfile)
            && sourceProfile == candidateSourceProfile
            && string.Equals(appearancePlan?.GenerationKey, candidateAppearancePlan?.GenerationKey, StringComparison.Ordinal)
            && appearancePlan?.ApplyPixels == candidateAppearancePlan?.ApplyPixels
            && appearancePlan?.OutputGamut == candidateAppearancePlan?.OutputGamut
            && appearancePlan?.SceneWhiteScale == candidateAppearancePlan?.SceneWhiteScale
            && frameBounds == candidateFrameBounds;

        public void Attach(ID2D1Image input)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            try
            {
                frameCrop.SetInput(0, input, true);
                if (appearanceShader is not null && appearanceOutput is not null)
                {
                    appearanceShader.SetInput(0, frameCropOutput, true);
                    effect.SetInput(0, appearanceOutput, true);
                }
                else
                {
                    effect.SetInput(0, frameCropOutput, true);
                }
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"Legacy monitor ICC graph input attachment failed: {ex.Message}",
                    ex);
            }
        }

        public void DetachInput()
        {
            if (disposed)
            {
                return;
            }

            frameCrop.SetInput(0, null, true);
            effect.SetInput(0, null, true);
            appearanceShader?.SetInput(0, null, true);
        }

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            Exception? firstFailure = null;
            TryCleanup(() => frameCrop.SetInput(0, null, true), ref firstFailure);
            TryCleanup(() => effect.SetInput(0, null, true), ref firstFailure);
            if (appearanceShader is not null)
            {
                TryCleanup(() => appearanceShader.SetInput(0, null, true), ref firstFailure);
            }

            TryCleanup(output.Dispose, ref firstFailure);
            TryCleanup(effect.Dispose, ref firstFailure);
            TryCleanup(destinationMonitor.Dispose, ref firstFailure);
            TryCleanup(sourceContext.Dispose, ref firstFailure);
            if (appearanceOutput is not null)
            {
                TryCleanup(appearanceOutput.Dispose, ref firstFailure);
            }

            if (appearanceShader is not null)
            {
                TryCleanup(appearanceShader.Dispose, ref firstFailure);
            }

            TryCleanup(frameCropOutput.Dispose, ref firstFailure);
            TryCleanup(frameCrop.Dispose, ref firstFailure);

            if (firstFailure is not null)
            {
                PreviewNativeIsolation.Retain(TakeNativeResources());
                throw new InvalidOperationException(
                    "Legacy monitor ICC graph cleanup failed.",
                    firstFailure);
            }
        }

        internal SharpGen.Runtime.ComObject[] TakeNativeResources()
        {
            if (Interlocked.Exchange(ref nativeTransferred, 1) != 0)
            {
                return [];
            }

            disposed = true;
            return new SharpGen.Runtime.ComObject?[]
            {
                output, effect, destinationMonitor, sourceContext, appearanceOutput,
                appearanceShader, frameCropOutput, frameCrop,
            }.OfType<SharpGen.Runtime.ComObject>().Where(static value => value.NativePointer != 0).ToArray();
        }

        private static void TryCleanup(Action cleanup, ref Exception? firstFailure)
        {
            try
            {
                cleanup();
            }
            catch (Exception ex)
            {
                firstFailure ??= ex;
            }
        }

        private static ID2D1ColorContext CreateMonitorColorContext(ID2D1DeviceContext deviceContext, MonitorColorProfileDescriptor profile)
        {
            // 取得済みのバイト列を使い、ファイルから作る場合と同じ ICC の扱いを維持する。
            using var factory = new IWICImagingFactory();
            using var colorContext = factory.CreateColorContext();
            var bytes = profile.CopyBytes();
            colorContext.InitializeFromMemory(bytes, bytes.Length).CheckError();
            return deviceContext.CreateColorContextFromWicColorContext(colorContext);
        }

        private static ID2D1ColorContext CreateLinearBt2020ColorContext(ID2D1DeviceContext6 deviceContext) =>
            deviceContext.CreateColorContext(ColorSpace.Custom, LinearBt2020IccProfile.Bytes);

        private static (BufferPrecision Precision, ColormanagementQuality Quality)
            ConfigureColorManagementPrecision(
                Vortice.Direct2D1.Effects.ColorManagement effect,
                ID2D1DeviceContext6 deviceContext)
        {
            if (TryConfigureColorManagementPrecision(
                    effect,
                    deviceContext,
                    BufferPrecision.PerChannel32Float,
                    ColormanagementQuality.Best))
            {
                return (BufferPrecision.PerChannel32Float, ColormanagementQuality.Best);
            }

            if (TryConfigureColorManagementPrecision(
                    effect,
                    deviceContext,
                    BufferPrecision.PerChannel16Float,
                    ColormanagementQuality.Normal))
            {
                return (BufferPrecision.PerChannel16Float, ColormanagementQuality.Normal);
            }

            effect.Quality = ColormanagementQuality.Normal;
            return (BufferPrecision.Unknown, ColormanagementQuality.Normal);
        }

        private static bool TryConfigureColorManagementPrecision(
            Vortice.Direct2D1.Effects.ColorManagement effect,
            ID2D1DeviceContext6 deviceContext,
            BufferPrecision precision,
            ColormanagementQuality quality)
        {
            if (deviceContext.IsBufferPrecisionSupported(precision))
            {
                try
                {
                    effect.SetValue(
                        (int)Property.Precision,
                        precision);
                    effect.Quality = quality;
                    return true;
                }
                catch (SharpGen.Runtime.SharpGenException ex)
                    when (ex.HResult == unchecked((int)0x80070057))
                {
                    // 精度の指定を拒否する互換環境では、エフェクトの既定精度に戻す。
                }
            }

            return false;
        }
    }
}
