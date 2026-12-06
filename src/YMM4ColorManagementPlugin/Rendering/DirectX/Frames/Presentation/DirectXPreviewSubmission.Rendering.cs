using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using System.Numerics;
using Vortice.Direct2D1;
using Vortice.Direct2D1.Effects;
using Vortice.DXGI;
using Vortice.Mathematics;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Memory;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Presentation
{
    // 描画コールバックを一つのスコープ内に置き、フレームごとの割り当て挙動を保つ。
    internal sealed partial class DirectXPreviewSubmission
    {
        private static CompositeFrameStatus TryCreate(ICompositeFramePresenter presenter, HostObjectId source, CompositeFrameInfo info, TimelineFrameBounds canvas,
            DirectXFrameIdentityOwner identity, ID2D1DeviceContext context, PixelFormat outputFormat, Action<ID2D1Image, Action<ID2D1Image>> encode, Action<ID2D1Image>? consumer, out DirectXPreviewSubmission? result, DirectXPreviewSurfaceResources? reusableSurfaces, DeliveryMode delivery, DirectXCompositeFrameAcquire? nativeAcquire = null, bool drawDirectly = false, IColorGraphicsSession? typedSession = null, FrameLease? typedInput = null)
        {
            ArgumentNullException.ThrowIfNull(encode);
            if (delivery == DeliveryMode.Immediate)
            {
                ArgumentNullException.ThrowIfNull(consumer);
            }

            result = null;
            if (!canvas.IsValid)
            {
                throw new ArgumentOutOfRangeException(nameof(canvas));
            }

            if (drawDirectly && (delivery != DeliveryMode.NativeDraw || outputFormat != PixelFormat.Rgba16Float))
            {
                throw new InvalidOperationException("Direct display evaluation requires native FP16 Draw completion.");
            }

            var item = new DirectXPreviewSubmission(identity, delivery);
            try
            {
                if (info.Info.Context != identity.Stamp || !identity.IsCurrent(context))
                {
                    item.Release();
                    return CompositeFrameStatus.WrongDevice;
                }
                if (info.Info.Stage != FrameStage.WorkingRgb || info.ProcessingGeneration <= 0)
                {
                    throw new NotSupportedException("Working RGB preview is required.");
                }

                CompositeFrameStatus Acquire(Action<ICompositeFrameReadScope> callback, out ICompositeFrameSubmission? value) =>
                    nativeAcquire is null ? presenter.TryUseCurrentFrame(source, info.Info.Frame, info.Info.Context, callback, out value) : nativeAcquire(callback, out value);
                void Render(ID2D1Image image)
                {
                    item.context = identity.RetainContext(context);
                    // 出力元のルート資源が返却される前に、実際のキューと利用枠を保持する。
                    if (item.IsPrepared && !item.UsesNativeDrawCompletion)
                    {
                        item.consumerMarker = DirectXCompletionMarker.Acquire(identity, context);
                        AfterConsumerMarkerAcquireForTests?.Invoke(item);
                    }
                    if (reusableSurfaces is not null)
                    {
                        if (drawDirectly)
                        {
                            reusableSurfaces.AcquireGraph(context, canvas.Width, canvas.Height, outputFormat);
                        }
                        else
                        {
                            item.target = reusableSurfaces.AcquireTarget(context, canvas.Width, canvas.Height, outputFormat);
                        }

                        item.surfaces = reusableSurfaces;
                    }
                    else if (!drawDirectly)
                    {
                        var target = item.ReserveBitmap(context, canvas, DirectXPreviewSurfaceResources.MaterializationFormat(outputFormat));
                        target.Allocate(context);
                        item.target = target.Bitmap;
                    }
                    if (!drawDirectly)
                    {
                        item.output = context.CreateCommandList();
                    }

                    using var previous = context.Target;
                    var transform = context.Transform;
                    var unit = context.UnitMode;
                    var controls = context.RenderingControls;
                    var blend = context.PrimitiveBlend;
                    context.GetDpi(out var dpiX, out var dpiY);
                    var stagedPrecisionSet = false;
                    try
                    {
                        context.Transform = Matrix3x2.Identity;
                        context.UnitMode = UnitMode.Pixels;
                        context.SetDpi(96, 96);
                        context.PrimitiveBlend = PrimitiveBlend.Copy;
                        var working = info;
                        var h = working.Info;
                        var plan = item.surfaces?.PrepareWorkingPlan(context, h, working.Definitions)
                            ?? h.ColorOrNull?.Resolved?.Plan
                            ?? ResolvedRgbEncodingPlan.Create(working.Definitions, h.PixelEncoding.Definition!, h.PixelEncoding.Parameters,
                                h.Encoding.ReferenceWhite, h.Encoding.NominalPeak).Plan;
                        const string key = "preview-working";
                        item.workingDecode = item.surfaces?.AcquireWorkingDrawing(context, item.stamp, plan, key)
                            ?? ColorEncodingDrawing.PreparedProgram.ForPreviewWorkingDecode(plan).CreateDrawing(context, key);
                        item.workingDecode.Effect.SetInput(0, image, true);
                        item.canonicalView = item.workingDecode.Effect.Output;
                        var encodedOnce = false;
                        var encodeOpen = true;
                        try
                        {
                            encode(item.canonicalView, encoded =>
                            {
                                if (!encodeOpen || encodedOnce || Environment.CurrentManagedThreadId != item.thread)
                                {
                                    throw new InvalidOperationException("Preview display encode borrow escaped, repeated or changed thread.");
                                }

                                encodedOnce = true;
                                if (drawDirectly)
                                {
                                    // 標準の Draw が配置、サンプリング、最終 FP16 描画先を指定する。
                                    item.nativeDrawImage = encoded.QueryInterface<ID2D1Image>();
                                    item.started = true;
                                    return;
                                }
                                // 表示用の符号化はグラフを組み立てる。
                                // 保存された描画コントロールは、グラフを実際に評価する位置で適用する。
                                if (controls.BufferPrecision != BufferPrecision.PerChannel32Float)
                                {
                                    stagedPrecisionSet = true;
                                    context.RenderingControls = new()
                                    {
                                        BufferPrecision = BufferPrecision.PerChannel32Float,
                                        TileSize = controls.TileSize
                                    };
                                }
                                context.Target = item.target;
                                item.started = true;
                                context.BeginDraw();
                                try
                                {
                                    context.Clear(new Color4(0, 0, 0, 0));
                                    context.DrawImage(encoded, new Vector2(canvas.Width / 2f, canvas.Height / 2f));
                                }
                                finally { context.EndDraw().CheckError(); }
                            });
                            if (!encodedOnce)
                            {
                                throw new InvalidOperationException("Preview display encoder did not deliver its graph.");
                            }
                        }
                        finally { encodeOpen = false; }
                        if (!drawDirectly)
                        {
                            context.Target = item.output;
                            context.BeginDraw();
                            try
                            {
                                context.DrawImage(item.target!, new Vector2(-canvas.Width / 2f, -canvas.Height / 2f));
                            }
                            finally { context.EndDraw().CheckError(); item.output!.Close(); }
                        }
                    }
                    finally
                    {
                        context.Target = previous;
                        context.Transform = transform;
                        context.UnitMode = unit;
                        context.SetDpi(dpiX, dpiY);
                        if (stagedPrecisionSet)
                        {
                            context.RenderingControls = controls;
                        }
                        else
                        {
                            var activeControls = context.RenderingControls;
                            if (activeControls.BufferPrecision != controls.BufferPrecision || !activeControls.TileSize.Equals(controls.TileSize))
                            {
                                context.RenderingControls = controls;
                            }
                        }
                        context.PrimitiveBlend = blend;
                    }
                    // 利用側は実際の Draw を終えてから、プレゼンターが完了マーカーを発行する。
                    if (!item.IsPrepared)
                    {
                        consumer!(item.output!);
                    }
                }

                CompositeFrameStatus status;
                if (typedSession is not null && typedInput is not null)
                {
                    var draw = typedSession.TryBeginDraw();
                    status = DrawStatus(draw.Status);
                    if (draw.TryGet(out item.typedDraw))
                    {
                        status = DrawStatus(item.typedDraw.Track(typedInput));
                        if (status == CompositeFrameStatus.Success)
                        {
                            Render(typedInput.Frame.Pixels.Image);
                        }
                    }
                }

                else
                {
                    status = Acquire(scope =>
                    {
                        if (!ReferenceEquals(scope.Info, info))
                        {
                            throw new InvalidOperationException("Preview display delivery metadata changed before exact root claim.");
                        }

                        DirectXFrameAccess.BorrowComposite(scope, context, (image, _) => Render(image));
                    }, out item.submission);
                }

                if (status != CompositeFrameStatus.Success)
                {
                    if (item.started)
                    {
                        item.Abandon(status);
                    }
                    else
                    {
                        item.Release();
                    }

                    return status;
                }
                if (!item.UsesNativeDrawCompletion)
                {
                    status = item.submission!.EndDraw(true, true);
                    if (status != CompositeFrameStatus.Success)
                    {
                        item.Abandon(status);
                        return status;
                    }
                }
                result = item;
                return CompositeFrameStatus.Success;
            }
            catch (Exception primary)
            {
                try
                {
                    if (item.started)
                    {
                        item.Abandon(CompositeFrameStatus.DeviceLost);
                    }
                    else
                    {
                        item.Release();
                    }
                }
                catch (Exception cleanup) { throw new AggregateException(primary, cleanup); }
                throw;
            }
        }
    }
}
