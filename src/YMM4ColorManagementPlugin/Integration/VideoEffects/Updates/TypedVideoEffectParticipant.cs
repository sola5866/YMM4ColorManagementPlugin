using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms.Effects;
using YukkuriMovieMaker.Commons;
using ColorSpace = YMM4ColorManagementPlugin.PluginApi.ColorSpace;
using Processor = YMM4ColorManagementPlugin.Rendering.DirectX.IColorManagedVideoEffectProcessor;

namespace YMM4ColorManagementPlugin.Integration.VideoEffects.Updates
{
    /// <summary>標準 Update の前に色付きの入力を渡し、成功後に発行を既存の描画取引へ渡します。</summary>
    internal sealed class TypedVideoEffectParticipant(Processor processor, IGraphicsDevicesAndContext graphics)
        : IColorFrameEffectParticipant, IEffectFrameFormatParticipant, IRgbFrameCapability
    {
        internal bool AcceptsIcc => processor is IIccRgbVideoEffectProcessor;

        public Task TerminalCompletion => Task.CompletedTask;

        public RgbFrameCapabilities RgbFrameCapabilities { get; } =
            new(RgbFrameContract.ContractId, [PixelFormat.Rgba32Float], [DrawPrecision.Float32]);

        public IColorFrameEffectUpdateScope BeginColorFrameUpdate(IManagedEffectTransaction transaction, IVideoEffectColorFrames frames)
        {
            if (frames is not DirectXColorFrameAccess access || !ColorManagement.TryGetHost().TryGet(out var host) ||
                !host.TryBind(graphics).TryGet(out var bound))
            {
                throw new NotSupportedException("公開エフェクトに必要な描画セッションを取得できません。");
            }

            if (bound is not ColorGraphicsSession session)
            {
                bound.Dispose();
                throw new NotSupportedException("公開エフェクトの描画セッションを中核に結び付けられません。");
            }

            IEffectFrameView? view = null;
            ColorEffectUpdate? update = null;
            try
            {
                var project = VideoEffectParticipantBridge.CaptureProject(transaction.ProjectOutputContext);
                var workingColor = PublicRgbDescription.TryDescribe(project.WorkingColor) ??
                    throw new NotSupportedException("タイムラインの作業色を公開カラースペースとして表現できません。");
                var acquired = access.AcquireInput(EffectFrameRequest.Inherited);
                view = acquired.View ?? throw new InvalidOperationException($"エフェクトの入力を取得できません ({acquired.Diagnostic})。");
                var header = view.Frame.Info;
                var numericInput = header.ColorOrNull is { } color ? PublicRgbDescription.TryDescribe(color) : null;
                FrameColor? inputColor = header.IccColor ?? (FrameColor?)FrameLease.AsFrameColor(numericInput);
                var workingTarget = new EffectColorTarget(project.WorkingColor.Encoding,
                    new(project.WorkingColor.Semantics.ReferenceKind, project.WorkingColor.Pixels.ReferenceWhite,
                        project.WorkingColor.Pixels.NominalPeak));
                var targets = new OutputColors(inputColor, view.Color, workingColor, workingTarget, access, project.InputSdrWhiteNits);
                var id = new ColorUpdateId((ulong)transaction.Effect.ProcessorId, (ulong)transaction.DrawResult.LocalId);
                var description = DescribeImage(graphics.DeviceContext, header);
                var hold = new FrameImageHold(access.RetainImage(view), []);
                var input = FrameLease.FromFrameColor(session, hold, description, inputColor,
                    inputColor is null ? ColorOrigin.Unknown : header.PublishedColorOrigin ?? ColorOrigin.Known, id, toneOutputPeakNits: null);
                update = new(session, id, input, workingColor, project.InputSdrWhiteNits, targets.Admit);
                processor.SetColorManagedInput(update);
                return new Scope(session, view, update, access, targets);
            }
            catch
            {
                try
                {
                    update?.Abort();
                }
                finally
                {
                    view?.Dispose();
                    session.Dispose();
                }

                throw;
            }
        }

        private static PixelImageDescription DescribeImage(ID2D1DeviceContext context, ColorFrameInfo header)
        {
            var surface = header.SurfaceFormat switch
            {
                SurfaceFormat.B8G8R8A8Unorm => PixelFormat.Bgra8Unorm,
                SurfaceFormat.R16G16B16A16Float => PixelFormat.Rgba16Float,
                SurfaceFormat.R32G32B32A32Float => PixelFormat.Rgba32Float,
                _ => (PixelFormat?)null,
            };
            context.GetDpi(out float dpiX, out float dpiY);
            return new(header.PixelFormat, header.Encoding.Alpha, header.DrawingBounds, header.Transport, header.Precision,
                surface, dpiX, dpiY);
        }

        private sealed class OutputColors(FrameColor? input, EffectColorDescription inputDescription, ColorSpace working,
            EffectColorTarget workingTarget, DirectXColorFrameAccess access, double white)
        {
            private FrameColor? admittedColor;
            private EffectColorDescription? admittedDescription;

            internal EffectColorTarget EmptyTarget => input is null ? workingTarget : new(inputDescription.Encoding, inputDescription.Semantics);

            internal EffectColorDescription? Resolve(FrameColor? color)
            {
                if (color is null)
                {
                    return null;
                }

                if (color == input)
                {
                    return inputDescription;
                }

                if (color is RgbFrameColor rgbWorking && rgbWorking.ColorSpace == working)
                {
                    return access.DescribePublicationTarget(workingTarget);
                }

                if (color == admittedColor)
                {
                    return admittedDescription;
                }

                var numerical = color switch
                {
                    RgbFrameColor rgb => rgb.ColorSpace,
                    IccRgbFrameColor icc => PublicRgbImageExecution.LinearBt2020(icc.Luminance),
                    _ => throw new NotSupportedException("effect-public-output-color")
                };
                var source = PublicSourceColor.Describe(numerical, AlphaMode.Premultiplied);
                var actual = SourceRgbDescriptionResolver.BindPlacement(source, white);
                var frozen = RgbFrameDescriptionResolver.Freeze(SourceRgbDescriptionResolver.View(source), actual.Encoding,
                    actual.Pixels, actual.RgbSemantics!);
                admittedDescription = actual with { FrozenColor = frozen };
                admittedColor = color;
                return admittedDescription;
            }

            internal ColorStatus Admit(ColorManagedFrame frame)
            {
                var description = frame.Pixels.Description;
                if (description.PixelFormat != PixelFormat.Rgba32Float || description.DrawPrecision != DrawPrecision.Float32 ||
                    description.AlphaMode != AlphaMode.Premultiplied)
                {
                    return ColorStatus.Unsupported;
                }

                if (frame.Color is null)
                {
                    return ColorStatus.UnknownColor;
                }

                try
                {
                    return Resolve(frame.Color) is null ? ColorStatus.Unsupported : ColorStatus.Success;
                }
                catch (Exception error) when (error is ArgumentException or NotSupportedException or InvalidOperationException)
                {
                    return ColorStatus.Unsupported;
                }
            }
        }

        private sealed class Scope(ColorGraphicsSession session, IEffectFrameView view, ColorEffectUpdate update,
            DirectXColorFrameAccess access, OutputColors targets) : IColorFrameEffectUpdateScope
        {
            public VideoEffectOutput TakeCandidate()
            {
                var result = update.CloseAndTakePublished();
                if (result.Status == ColorStatus.NoOutput)
                {
                    return access.AcceptEmptyPublication(view, targets.EmptyTarget);
                }

                if (!result.TryGet(out var frame))
                {
                    throw new InvalidOperationException($"エフェクトの発行を取得できません ({result.Status})。");
                }

                using (frame)
                {
                    return access.AcceptPublication(view, frame, targets.Resolve(frame.Frame.Color) ??
                        throw new InvalidOperationException("受理済み出力の表示色が変わりました。"));
                }
            }

            public void Dispose()
            {
                try
                {
                    update.Abort();
                }
                finally
                {
                    try
                    {
                        view.Dispose();
                    }
                    finally
                    {
                        session.Dispose();
                    }
                }
            }
        }
    }
}
