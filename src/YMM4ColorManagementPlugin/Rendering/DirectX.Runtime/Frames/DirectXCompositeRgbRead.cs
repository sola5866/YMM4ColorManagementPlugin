// 取得したスレッドで Draw を閉じ、GPU 完了を確認してから画像を返す。確認に失敗した場合は完了不明を通知する。
using System.Diagnostics;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Presentation;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Frames
{
    internal sealed class DirectXCompositeRgbRead : IUpdatedTimelineRgbDrawRead
    {
        private readonly int thread = Environment.CurrentManagedThreadId;
        private readonly ICompositeFrameSubmission submission;
        private readonly ExecutionContextStamp context;
        private readonly ColorFrameInfo info;
        private readonly Action? returned;
        private ID2D1Image? image;
        private IDisposable? evaluation, routeUse;
        private bool completionStarted, tailEnqueued;

        internal DirectXCompositeRgbRead(ID2D1Image image, ColorFrameInfo info,
            ExecutionContextStamp context, ICompositeFrameSubmission submission, Action? returned)
        {
            this.image = image;
            this.info = info;
            this.context = context;
            this.submission = submission;
            this.returned = returned;
        }

        // 呼出側が明示的に Draw を終えるまで、ソースとその描画環境を保持する。
        internal void KeepSourceEvaluation(IDisposable acquiredEvaluation, IDisposable acquiredRoute)
        {
            evaluation = acquiredEvaluation;
            routeUse = acquiredRoute;
        }

        public ID2D1Image Image
        {
            get
            {
                RequireThread();
                if (completionStarted)
                {
                    throw new InvalidOperationException("The GPU completion check has started.");
                }

                return image ?? throw new ObjectDisposedException(nameof(DirectXCompositeRgbRead));
            }
        }
        public ResolvedRgbColor Color => Info.Color.Resolved!;

        public ColorFrameInfo Info
        {
            get
            {
                _ = Image;
                return info;
            }
        }

        internal static DirectXCompositeRgbRead Acquire(ICompositeFramePresenter presenter, CompositeFrameInfo expected,
            ID2D1DeviceContext context)
            => Acquire(expected, context, (Action<ICompositeFrameReadScope> consumer, out ICompositeFrameSubmission? submission) =>
                presenter.TryUseCurrentFrame(expected.Info.Frame.Source, expected.Info.Frame, expected.Info.Context, consumer, out submission));

        internal static DirectXCompositeRgbRead Acquire(CompositeFrameInfo expected, ID2D1DeviceContext context,
            DirectXCompositeFrameAcquire acquire, Action? returned = null)
        {
            if (expected.Info.Color.Resolved is null)
            {
                throw new NotSupportedException("The completed source has no resolved RGB color.");
            }

            var status = TryAcquire(expected, context, acquire, TimelineRgbSpace.Timeline, out var read, returned);
            return status == CompositeFrameStatus.Success ? read! :
                throw new InvalidOperationException("The exact source RGB read was rejected: " + status);
        }

        internal static CompositeFrameStatus TryAcquire(CompositeFrameInfo expected, ID2D1DeviceContext context,
            DirectXCompositeFrameAcquire acquire, TimelineRgbSpace space, out DirectXCompositeRgbRead? read, Action? returned = null)
        {
            read = null;
            var header = expected.Info;
            if (header.Color.Resolved is null)
            {
                return CompositeFrameStatus.UnsupportedStage;
            }

            ID2D1Image? image = null;
            ICompositeFrameSubmission? submission = null;
            try
            {
                var status = acquire(scope =>
                {
                    if (!ReferenceEquals(scope.Info, expected))
                    {
                        throw new InvalidOperationException("The source publication changed before the RGB read.");
                    }

                    if (space == TimelineRgbSpace.Timeline)
                    {
                        DirectXFrameAccess.BorrowComposite(scope, context,
                            (root, _) => image = root.QueryInterface<ID2D1Image>());
                        return;
                    }
                    if (scope is not IRgbFrameAccess rgb ||
                        !rgb.TryAcquireFrame(CompositeRgbRequests.ProjectOutput(expected), out var converted, out var acceptance, out _))
                    {
                        return;
                    }

                    using (converted)
                    {
                        if (converted is null || acceptance?.Matches(converted) != true || converted.Info.Color.Resolved is null)
                        {
                            throw new InvalidOperationException("The requested RGB representation changed.");
                        }

                        header = converted.Info;
                        DirectXRgbFrames.BorrowImage(scope, converted, context,
                            source => image = source.QueryInterface<ID2D1Image>());
                    }
                }, out submission);
                if (status != CompositeFrameStatus.Success)
                {
                    return status;
                }

                if (submission is null || image is null)
                {
                    return CompositeFrameStatus.UnsupportedStage;
                }

                read = new(image, header, header.Context, submission, returned);
                image = null;
                submission = null;
                return CompositeFrameStatus.Success;
            }
            finally
            {
                try
                {
                    submission?.Abort();
                }
                finally { image?.Dispose(); }
            }
        }

        public CompositeFrameStatus CompleteDraw()
        {
            RequireThread();
            if (image is null)
            {
                return CompositeFrameStatus.Unavailable;
            }

            try
            {
                completionStarted = true;
                if (!tailEnqueued)
                {
                    var queued = submission.EndDraw(imageSubmitted: true, endDrawSucceeded: true);
                    if (queued == CompositeFrameStatus.Busy)
                    {
                        return queued;
                    }

                    if (queued != CompositeFrameStatus.Success)
                    {
                        FinishUnknown(queued);
                        return queued;
                    }
                    tailEnqueued = true;
                }

                var status = submission.GpuUse.ReportCompleted(context);
                if (status == CompositeFrameStatus.Busy)
                {
                    return status;
                }

                if (status != CompositeFrameStatus.Success)
                {
                    FinishUnknown(status);
                    return status;
                }

                ReleaseImage();
                returned?.Invoke();
                return CompositeFrameStatus.Success;
            }
            catch (Exception failure)
            {
                try
                {
                    FinishUnknown(CompositeFrameStatus.DeviceLost);
                }
                catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
                throw;
            }
        }

        public void AbortDraw()
        {
            RequireThread();
            FinishUnknown(CompositeFrameStatus.Cancelled);
        }

        private void FinishUnknown(CompositeFrameStatus reason)
        {
            if (image is null)
            {
                return;
            }

            Exception? failure = null;
            try
            {
                submission.GpuUse.ReportCompletionUnknown(reason);
            }
            catch (Exception error) { failure = error; throw; }
            finally
            {
                try
                {
                    ReleaseImage();
                }
                catch (Exception cleanup) when (failure is not null) { throw new AggregateException(failure, cleanup); }
            }
        }

        private void ReleaseImage()
        {
            var owned = image;
            image = null;
            completionStarted = false;
            try { owned?.Dispose(); }
            finally
            {
                try { Interlocked.Exchange(ref routeUse, null)?.Dispose(); }
                finally { Interlocked.Exchange(ref evaluation, null)?.Dispose(); }
            }
        }

        public void Dispose()
        {
            RequireThread();
            if (image is null)
            {
                return;
            }

            var started = Stopwatch.GetTimestamp();
            CompositeFrameStatus status;
            while ((status = CompleteDraw()) == CompositeFrameStatus.Busy)
            {
                if (Stopwatch.GetElapsedTime(started) > TimeSpan.FromSeconds(10))
                {
                    FinishUnknown(CompositeFrameStatus.DeviceLost);
                    throw new TimeoutException("The GPU did not finish reading source RGB.");
                }
                Thread.Yield();
            }
            if (status != CompositeFrameStatus.Success)
            {
                throw new InvalidOperationException("The source RGB read could not retire: " + status);
            }
        }

        private void RequireThread()
        {
            if (thread != Environment.CurrentManagedThreadId)
            {
                throw new InvalidOperationException("The source RGB read belongs to its acquiring thread.");
            }
        }
    }
}
