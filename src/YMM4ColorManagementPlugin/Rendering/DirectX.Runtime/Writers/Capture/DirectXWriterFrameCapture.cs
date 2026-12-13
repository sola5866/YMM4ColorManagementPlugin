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
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Writers
{
    /// <summary>書き出し元の連番と記録先を、同じフレームの描画と完了待ちに引き継ぎます。</summary>
    internal readonly struct WriterFrameTiming(long sequence, Action<long, string, long, long> record)
    {
        internal Interval Measure(string stage) => new(sequence, stage, record);

        internal readonly struct Interval(long sequence, string stage, Action<long, string, long, long> record) : IDisposable
        {
            private readonly long start = Stopwatch.GetTimestamp();

            public void Dispose() => record(sequence, stage, start, Stopwatch.GetTimestamp());
        }
    }

    /// <summary>対応する完了済みのルートを、独立した FP32 作業キャンバスへ一回だけ実体化します。
    /// 元の提示側が登録した消費処理と実際の完了マーカーで、素材グラフの Draw の完了を確認します。
    /// 完了が確認できないネイティブストレージは隔離し、公開やプールへの返却は行いません。</summary>
    internal static class DirectXWriterFrameCapture
    {
        internal static Action<ICompositeFrameSubmission, bool>? BeforePollForTests;
        internal static IColorFrame Capture(ICompositeFramePresenter presenter, HostObjectId source, CompositeFrameInfo info,
            TimelineFrameBounds canvas, DirectXFrameIdentityOwner identity, ID2D1DeviceContext context, CancellationToken cancellation,
            DirectXWriterCapturePool? pool = null, DirectXCompositeFrameAcquire? nativeAcquire = null,
            RgbColorDescription? projectOutputColor = null, WriterFrameTiming? timing = null, bool preferQuery = false)
        {
            using var capture = timing?.Measure("capture");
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
            DirectXWorkingGraphNode? outputGraph = null;
            using var temporaryGraph = pool is null && projectOutputColor is not null ? new DirectXWriterOutputGraph() : null;
            var outputGraphFactory = pool?.OutputGraph ?? temporaryGraph;
            using var factory = context.Factory;
            using var protection = factory.QueryInterface<ID2D1Multithread>();
            using var immediate = identity.RetainEncodingQueue(context, out var device);
            using var retainedDevice = device;
            using var queueLock = immediate.QueryInterface<ID3D11Multithread>();
            queueLock.SetMultithreadProtected(true);
            DirectXProducerCompletion? notification = null;
            try
            {
                CompositeFrameStatus status;
                using (new CaptureLock(protection, queueLock))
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

                    // 同一デバイスで直接符号化中は追加の Fence 通知を省き、提出済みの全 Query で確認する。
                    if (!preferQuery)
                    {
                        notification = pool?.TakeNotification() ?? DirectXProducerCompletion.TryCreate(device, immediate);
                    }

                    CompositeFrameStatus Acquire(Action<ICompositeFrameReadScope> callback, out ICompositeFrameSubmission? value)
                        => nativeAcquire is null ? presenter.TryUseCurrentFrame(source, info.Info.Frame, info.Info.Context, callback, out value)
                            : nativeAcquire(callback, out value);
                    status = Acquire(scope =>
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
                        else if (outputGraphFactory!.Prepare(info, projectOutputColor, canvas) is { } program)
                        {
                            // 同じ画素格子で作業色のグラフを出力色へ変換し、Writer の入力面に直接描く。
                            DirectXFrameAccess.BorrowComposite(scope, context, (image, _) =>
                            {
                                outputGraph = outputGraphFactory.Create(identity, context, program, image);
                                using var converted = outputGraph.RetainImage();
                                Draw(converted);
                            });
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

                    // Draw と全更新の Query を登録した同じキューの末尾で、待機スレッドにだけ通知する。
                    notification?.SignalAndFlush(immediate);
                }

                BeforePollForTests?.Invoke(submission, outputGraph is not null);
                // この待機時間はキャプチャ全体の内数として記録する。
                using (timing?.Measure("capture.wait"))
                {
                    var clock = Stopwatch.StartNew();
                    var timeout = TimeSpan.FromSeconds(10);
                    notification?.Wait(timeout);
                    using var delay = new QueryPollDelay();
                    while (true)
                    {
                        // 通知自体は返却の証明にならない。受付競合でも Busy になる。
                        // 照合と依存資源の返却だけを保護し、次の確認まで両ロックを解放する。
                        using (new CaptureLock(protection, queueLock))
                        {
                            status = submission.GpuUse.ReportCompleted(info.Info.Context);
                        }

                        if (status != CompositeFrameStatus.Busy)
                        {
                            break;
                        }

                        if (clock.Elapsed >= timeout)
                        {
                            throw new TimeoutException("Writer RGB capture completion timed out.");
                        }

                        delay.Pause();
                    }
                }
                if (status != CompositeFrameStatus.Success)
                {
                    throw new InvalidOperationException("Writer capture GPU completion failed: " + status);
                }

                proven = true;
                if (notification is not null)
                {
                    if (pool is null)
                    {
                        notification.Dispose();
                    }
                    else
                    {
                        pool.ReturnNotification(notification);
                    }
                    notification = null;
                }

                outputGraph?.Dispose();
                outputGraph = null;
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
                    PixelFormat.Rgba32Float, FrameStorageKind.MaterializedSurface, DrawPrecision.Float32, SurfaceFormat.R32G32B32A32Float, true,
                    false, false, bounds, bounds, bounds, bounds, new(canvas.Width, canvas.Height), provenance, h.Metadata, pixelEncoding: actual.Encoding, color: actual);
                var result = new DirectXWriterFrameLease(target, header, pool is null ? null : pool.Return, ownedBitmap);
                ownedBitmap = null;
                target = null;
                return result;
            }
            catch (Exception primary)
            {
                using var cleanupLock = new CaptureLock(protection, queueLock);
                var errors = new List<Exception> { primary };
                try { notification?.DisposeOrIsolate(); }
                catch (Exception cleanup) { errors.Add(cleanup); }

                if (outputGraph is not null)
                {
                    try
                    {
                        if (submitted && !proven)
                        {
                            outputGraph.Isolate();
                        }
                        else
                        {
                            outputGraph.Dispose();
                        }
                    }
                    catch (Exception cleanup) { errors.Add(cleanup); }
                }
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
        }

        private readonly ref struct CaptureLock
        {
            private readonly ID2D1Multithread protection;
            private readonly ID3D11Multithread queueLock;

            internal CaptureLock(ID2D1Multithread protection, ID3D11Multithread queueLock)
            {
                this.protection = protection;
                this.queueLock = queueLock;
                protection.Enter();
                try
                {
                    queueLock.Enter();
                }
                catch
                {
                    protection.Leave();
                    throw;
                }
            }

            public void Dispose()
            {
                try { queueLock.Leave(); }
                finally { protection.Leave(); }
            }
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
