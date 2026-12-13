using System.Numerics;
using System.Runtime.ExceptionServices;
using SharpGen.Runtime;
using Vortice.Direct2D1;
using Vortice.Mathematics;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Preview.Rendering;
using YMM4ColorManagementPlugin.Rendering.DirectX;

namespace YMM4ColorManagementPlugin.Preview.Presentation
{
    internal sealed partial class WindowsPreviewOwner
    {
        internal readonly record struct NativeManagedDraw(ID2D1Image Output, IExternalColorDrawScope Scope,
            Action<bool, Result?, bool> Finish);

        private NativeManagedDraw PrepareNativeManagedDraw(IExternalColorDrawScope scope,
            YukkuriMovieMaker.Commons.IGraphicsDevicesAndContext devices, NativeDisplayTargets.Binding binding,
            object target, WindowsManagedPreviewTargetDescriptor descriptor, ManagedPreviewFrameFacts context,
            PreviewToneMappingState settings, bool drawDirectly, IDisposable use, Action confirm)
        {
            var dc = devices.DeviceContext;
            FrameResources? resources = null;
            ID2D1CommandList? stagedOutput = null;
            bool registered = false, closed = false;

            void Retire(bool isolate)
            {
                if (resources is null)
                {
                    return;
                }

                Exception? failure = null;
                if (isolate)
                {
                    if (stagedOutput is not null)
                    {
                        PreviewNativeIsolation.Retain([stagedOutput], "display-staging-proof-failed");
                    }

                    if (!resources.IsolateAfterFailedProof(ref failure))
                    {
                        RetainUnconfirmed(resources.Base, resources.Owner, resources.Native.Shadow);
                    }
                }
                else
                {
                    FrameResources.Cleanup(() => stagedOutput?.Dispose(), ref failure);
                    binding.ReturnCompletedResources(resources, ref failure);
                }

                if (failure is not null)
                {
                    ExceptionDispatchInfo.Capture(failure).Throw();
                }
            }

            void Finish(bool submitted, Result? nativeResult, bool succeeded)
            {
                if (closed)
                {
                    return;
                }

                closed = true;
                if (resources is not null && ReferenceEquals(nativeFrame, resources.Native))
                {
                    nativeFrame = null;
                }

                var status = ColorStatus.NotReady;
                try
                {
                    try
                    {
                        if (submitted && nativeResult.HasValue)
                        {
                            scope.ReportEndDraw(nativeResult.Value);
                        }
                    }
                    finally
                    {
                        // オーバーレイの例外と EndDraw の成否を区別する。未報告の提出は SDK が隔離する。
                        status = scope.Finish();
                    }

                    if (status is not (ColorStatus.Success or ColorStatus.Cancelled))
                    {
                        if (status is ColorStatus.DeviceLost or ColorStatus.WrongDevice)
                        {
                            // 失効したセッションは次回の接続時に破棄する。他のプレーヤーの所有者は終了しない。
                            Volatile.Write(ref binding.Confirmation, null);
                            nativeResult?.CheckError();
                        }
                        throw new InvalidOperationException("Display consumer submission failed: " + status);
                    }

                    if (submitted && succeeded && status == ColorStatus.Success)
                    {
                        confirm();
                    }
                }
                catch (Exception failure) when (status is not (ColorStatus.DeviceLost or ColorStatus.WrongDevice))
                {
                    Fail(failure);
                    throw;
                }
                finally
                {
                    try
                    {
                        if (!registered)
                        {
                            Retire(isolate: false);
                        }
                    }
                    finally { use.Dispose(); }
                }
            }

            try
            {
                if (nativeFrame is not null)
                {
                    throw new InvalidOperationException("Display frame reentered.");
                }

                resources = binding.TakeResources(devices, context.Width, context.Height,
                    binding.Actual!.TargetGeneration, scope.Timeline.Graph.UpdateId.SourceId);
                scope.TrackRetirement(Retire);
                registered = true;
                nativeFrame = resources.Native;
                var transform = resources.BeginFrame(context);
                var linear = scope.DecodeLinearBt2020();
                var display = WindowsDisplayTransform.Transform(resources.Owner, linear, target, devices,
                    descriptor, context, settings, transform);
                var image = scope.TrackImage(display);
                if (!drawDirectly)
                {
                    // モニター ICC 用の中間面では 1 を超える成分も残し、最終面で BGRA8 に量子化する。
                    var intermediate = scope.AcquireIntermediateTarget(PixelFormat.Rgba32Float);
                    stagedOutput = dc.CreateCommandList();
                    StageDisplay(dc, intermediate, stagedOutput, image, new(context.Width, context.Height), scope);
                    image = scope.TrackImage(stagedOutput);
                }

                return new(image, scope, Finish);
            }
            catch (Exception failure)
            {
                // 作成中のデバイス喪失は、YMM4 が再作成する次のデバイスで再接続できる。
                if (unchecked((uint)failure.HResult) is not (0x887A0005 or 0x887A0006 or 0x887A0007 or 0x88990012 or 0x88990015))
                {
                    Fail(failure);
                }
                try { Finish(false, null, false); }
                catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
                throw;
            }
        }

        private static void StageDisplay(ID2D1DeviceContext context, ID2D1Bitmap1 target, ID2D1CommandList output,
            ID2D1Image image, TimelineFrameBounds bounds, IExternalColorDrawScope scope)
        {
            using var previous = context.Target;
            var transform = context.Transform;
            var unit = context.UnitMode;
            var controls = context.RenderingControls;
            var blend = context.PrimitiveBlend;
            context.GetDpi(out var dpiX, out var dpiY);
            var center = new Vector2(bounds.Width / 2f, bounds.Height / 2f);
            try
            {
                context.Target = target;
                context.Transform = Matrix3x2.Identity;
                context.UnitMode = UnitMode.Pixels;
                context.SetDpi(96, 96);
                context.PrimitiveBlend = PrimitiveBlend.Copy;
                context.RenderingControls = new() { BufferPrecision = BufferPrecision.PerChannel32Float, TileSize = controls.TileSize };
                context.BeginDraw();
                try
                {
                    scope.BeginSubmission(context);
                    context.Clear(new Color4(0, 0, 0, 0));
                    context.DrawImage(image, center);
                }
                finally
                {
                    var end = context.EndDraw();
                    scope.ReportEndDraw(end);
                    end.CheckError();
                }

                // YMM4 は中央原点の画像を受け取り、既存のビューポート変換で配置する。
                context.Target = output;
                context.BeginDraw();
                try
                {
                    scope.BeginSubmission(context);
                    context.DrawImage(target, -center);
                }
                finally
                {
                    var end = context.EndDraw();
                    scope.ReportEndDraw(end);
                    end.CheckError();
                }
                output.Close();
            }
            finally
            {
                context.Target = previous;
                context.Transform = transform;
                context.UnitMode = unit;
                context.SetDpi(dpiX, dpiY);
                context.RenderingControls = controls;
                context.PrimitiveBlend = blend;
            }
        }
    }
}
