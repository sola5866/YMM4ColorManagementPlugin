using YMM4ColorManagementPlugin.PluginApi.Frames;
using System.Diagnostics;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using System.Numerics;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Presentation;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Retirement;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Memory;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Writers
{
    /// <summary>対応する完了済みのルートを、独立した FP32 作業キャンバスへ一回だけ実体化します。
    /// 元の提示側が登録した消費処理と実際のクエリで、素材グラフの Draw の完了を確認します。
    /// 完了が確認できないネイティブストレージは隔離し、公開やプールへの返却は行いません。</summary>
    internal static class DirectXWriterFrameCapture
    {
        internal static Action<ICompositeFrameSubmission>? BeforePollForTests;
        internal static IColorFrame Capture(ICompositeFramePresenter presenter, HostObjectId source, CompositeFrameInfo info,
            TimelineFrameBounds canvas, DirectXFrameIdentityOwner identity, ID2D1DeviceContext context, CancellationToken cancellation,
            DirectXWriterCapturePool? pool = null, DirectXCompositeFrameAcquire? nativeAcquire = null,
            RgbColorDescription? projectOutputColor = null)
        {
            if (!canvas.IsValid)
            {
                throw new ArgumentOutOfRangeException(nameof(canvas));
            }

            if (info.Info.Stage != FrameStage.WorkingRgb || info.ProcessingGeneration <= 0)
            {
                throw new NotSupportedException("Writer working RGB unavailable.");
            }

            if (info.Info.Context != identity.Stamp || !identity.IsCurrent(context))
            {
                throw new InvalidOperationException("Writer capture context differs from root.");
            }

            ID2D1Bitmap1? target = null;
            ICompositeFrameSubmission? submission = null;
            var submitted = false;
            var proven = false;
            DirectXBitmapAllocation? ownedBitmap = null;
            using var factory = context.Factory;
            using var protection = factory.QueryInterface<ID2D1Multithread>();
            using var d2d = context.Device;
            using var d2d2 = d2d.QueryInterface<ID2D1Device2>();
            using var dxgi = d2d2.DxgiDevice;
            using var device = dxgi.QueryInterface<ID3D11Device>();
            using var immediate = device.ImmediateContext.QueryInterface<ID3D11DeviceContext>();
            using var queueLock = immediate.QueryInterface<ID3D11Multithread>();
            queueLock.SetMultithreadProtected(true);
            protection.Enter();
            try
            {
                queueLock.Enter();
                try
                {
                    // ルートの Update はこのスレッドですでに GPU 作業を送信している。
                    // キャンセル時も、ネイティブの後片付けが UI スレッドへ移る前に、
                    // 下の実際のキャプチャとクエリで元の Update の完了を確認する。
                    // 完了確認後に、画素を公開せずキャンセルを通知する。
                    if (pool is not null)
                    {
                        target = pool.Rent(context, canvas.Width, canvas.Height, info.Info.Context, identity.MemoryBudget);
                    }
                    else
                    {
                        ownedBitmap = DirectXBitmapAllocation.Create(context, canvas.Width, canvas.Height, Format.R32G32B32A32_Float, capacity: identity.MemoryBudget);
                        target = ownedBitmap.Bitmap;
                    }
                    CompositeFrameStatus Acquire(Action<ICompositeFrameReadScope> callback, out ICompositeFrameSubmission? value)
                        => nativeAcquire is null ? presenter.TryUseCurrentFrame(source, info.Info.Frame, info.Info.Context, callback, out value)
                            : nativeAcquire(callback, out value);
                    var status = Acquire(scope =>
                    {
                        if (!ReferenceEquals(scope.Info, info))
                        {
                            throw new InvalidOperationException("Writer root changed before capture.");
                        }

                        if (projectOutputColor is null)
                        {
                            DirectXFrameAccess.BorrowComposite(scope, context, (image, _) => Draw(image));
                        }
                        else if (FrameRasterGeometry.IsEmpty(CompositeRgbRequests.ProjectIntersection(info, canvas)))
                        {
                            Draw(null);
                        }
                        else
                        {
                            if (scope is not IRgbFrameAccess access)
                            {
                                throw new InvalidOperationException("Writer project-output RGB access is unavailable.");
                            }

                            if (!access.TryAcquireFrame(CompositeRgbRequests.ProjectOutput(info, canvas), out var encoded, out var acceptance, out var reason))
                            {
                                throw new InvalidOperationException("Writer project-output RGB was rejected: " + reason);
                            }

                            using (encoded)
                            {
                                if (!acceptance!.Matches(encoded!) || !RgbFrameDescriptionResolver.HasSameFrozenColor(encoded!.Info.Color, projectOutputColor))
                                {
                                    throw new InvalidOperationException("Writer project-output RGB differs from the attached color.");
                                }

                                DirectXRgbFrames.BorrowImage(scope, encoded, context, Draw);
                            }
                        }

                        void Draw(ID2D1Image? image)
                        {
                            using var previous = context.Target;
                            var transform = context.Transform;
                            var unit = context.UnitMode;
                            var controls = context.RenderingControls;
                            var blend = context.PrimitiveBlend;
                            context.GetDpi(out var dpiX, out var dpiY);
                            Exception? failure = null;
                            try
                            {
                                context.Target = target;
                                context.Transform = Matrix3x2.Identity;
                                context.UnitMode = UnitMode.Pixels;
                                context.SetDpi(96, 96);
                                context.RenderingControls = new()
                                {
                                    BufferPrecision = BufferPrecision.PerChannel32Float,
                                    TileSize = controls.TileSize
                                };
                                context.PrimitiveBlend = PrimitiveBlend.Copy;
                                submitted = true;
                                context.BeginDraw();
                                try
                                {
                                    context.Clear(new Color4(0, 0, 0, 0));
                                    if (image is not null)
                                    {
                                        context.DrawImage(image, new Vector2(canvas.Width / 2f, canvas.Height / 2f));
                                    }
                                }
                                catch (Exception draw) { failure = draw; }
                                try
                                {
                                    context.EndDraw().CheckError();
                                }
                                catch (Exception end) { failure = failure is null ? end : new AggregateException(failure, end); }
                                if (failure is not null)
                                {
                                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
                                }
                            }
                            catch (Exception draw) { failure = draw; }
                            RestoreState([() => context.Target = previous, () => context.Transform = transform, () => context.UnitMode = unit, () => context.SetDpi(dpiX, dpiY), () => context.RenderingControls = controls, () => context.PrimitiveBlend = blend], failure);
                        }
                    }, out submission);
                    if (status != CompositeFrameStatus.Success || submission is null)
                    {
                        throw new InvalidOperationException("Writer capture rejected: " + status);
                    }

                    status = submission.EndDraw(true, true);
                    if (status != CompositeFrameStatus.Success)
                    {
                        throw new InvalidOperationException("Writer capture marker rejected: " + status);
                    }

                    BeforePollForTests?.Invoke(submission);
                    var clock = Stopwatch.StartNew();
                    while ((status = submission.GpuUse.ReportCompleted(info.Info.Context)) == CompositeFrameStatus.Busy)
                    {
                        if (clock.Elapsed > TimeSpan.FromSeconds(10))
                        {
                            throw new TimeoutException("Writer RGB capture completion timed out.");
                        }

                        Thread.Yield();
                    }
                    if (status != CompositeFrameStatus.Success)
                    {
                        throw new InvalidOperationException("Writer capture GPU completion failed: " + status);
                    }

                    proven = true;
                    cancellation.ThrowIfCancellationRequested();
                    var payload = identity.Issue(target, target);
                    var resource = payload.Resource;
                    payload.Dispose();
                    var bounds = new FrameBounds(0, 0, canvas.Width, canvas.Height);
                    var h = info.Info;
                    var actual = projectOutputColor ?? h.Color;
                    var stage = projectOutputColor is null ? FrameStage.WorkingRgb : FrameStage.RequestedRgb;
                    var provenance = projectOutputColor is null ? "writer-working-rgb-canvas" : "writer-project-output-rgb-canvas";
                    var header = new ColorFrameInfo(actual.Semantics, h.Frame, h.Binding, h.Context, resource, stage, actual.Pixels,
                        PixelFormat.Rgba32Float, ImageTransport.MaterializedSurface, DrawPrecision.Float32, SurfaceFormat.R32G32B32A32Float, true,
                        false, false, bounds, bounds, bounds, bounds, new(canvas.Width, canvas.Height), provenance, h.Metadata, pixelEncoding: actual.Encoding, color: actual);
                    var result = new DirectXWriterFrameLease(target, header, pool is null ? null : pool.Return, ownedBitmap);
                    ownedBitmap = null;
                    target = null;
                    return result;
                }
                catch (Exception primary)
                {
                    var errors = new List<Exception> { primary };
                    if (submitted && !proven)
                    {
                        if (target is not null)
                        {
                            if (pool is null)
                            {
                                ownedBitmap!.Isolate();
                            }
                            else
                            {
                                pool.Return(target, true);
                            }

                            ownedBitmap = null;
                            target = null;
                        }
                        try
                        {
                            submission?.GpuUse.ReportCompletionUnknown(CompositeFrameStatus.DeviceLost);
                        }
                        catch (Exception cleanup) { errors.Add(cleanup); }
                    }
                    if (target is not null)
                    {
                        try
                        {
                            if (pool is null)
                            {
                                ownedBitmap!.Dispose();
                            }
                            else
                            {
                                pool.Return(target, false);
                            }
                        }
                        catch (Exception cleanup) { errors.Add(cleanup); }
                    }

                    if (errors.Count > 1)
                    {
                        throw new AggregateException(errors);
                    }

                    throw;
                }
                finally { queueLock.Leave(); }
            }
            finally { protection.Leave(); }
        }
        internal static void RestoreState(Action[] restore, Exception? primary)
        {
            var errors = new List<Exception>();
            if (primary is not null)
            {
                errors.Add(primary);
            }

            foreach (var action in restore)
            {
                try
                {
                    action();
                }
                catch (Exception cleanup) { errors.Add(cleanup); }
            }

            if (errors.Count == 1)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(errors[0]).Throw();
            }

            if (errors.Count > 1)
            {
                throw new AggregateException("Writer capture and state restoration failed.", errors);
            }
        }
    }
}
