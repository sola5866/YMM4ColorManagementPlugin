using System.Diagnostics;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    /// <summary>一つの D2D 描画が使う画像を、GPU の利用が終わるまで保持します。</summary>
    public sealed class ColorDrawScope : IDisposable
    {
        private static readonly TimeSpan completionTimeout = TimeSpan.FromSeconds(10);
        private readonly ColorGraphicsSession session;
        private readonly DirectXCompletionMarker marker;
        private readonly object gate = new();
        private readonly TaskCompletionSource<ColorStatus> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private List<FrameImageHold>? tracked = [];
        private bool disposed;

        internal ColorDrawScope(ColorGraphicsSession session, DirectXCompletionMarker marker)
        {
            this.session = session;
            this.marker = marker;
        }

        /// <summary>描画と保持の最終結果です。完了が確認できた画像だけを返却します。</summary>
        public Task<ColorStatus> Completion => completion.Task;

        /// <summary>BeginDraw の前に、その描画が使う借用を登録します。</summary>
        public ColorStatus Track(FrameLease lease)
        {
            ArgumentNullException.ThrowIfNull(lease);
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (tracked is null)
                {
                    return ColorStatus.StaleUpdate;
                }

                var status = session.CheckAccess();
                if (status != ColorStatus.Success)
                {
                    return status;
                }

                if (lease.IsWriterBorrow)
                {
                    return ColorStatus.Unsupported;
                }

                var result = lease.TryRetain(session);
                if (result.TryGet(out var hold))
                {
                    if (!lease.DrawsWithDirect2D)
                    {
                        hold.Dispose();
                        return ColorStatus.Unsupported;
                    }

                    if (tracked.Contains(hold))
                    {
                        hold.Dispose();
                    }
                    else
                    {
                        tracked.Add(hold);
                    }
                }

                return result.Status;
            }
        }

        /// <summary>成功した EndDraw の直後に呼び、保持を非同期の GPU 完了監視に渡します。</summary>
        public ColorStatus CompleteDraw()
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (!session.IsDrawingThread)
                {
                    return ColorStatus.WrongThread;
                }

                if (tracked is not { } holds)
                {
                    return ColorStatus.StaleUpdate;
                }

                tracked = null;
                try
                {
                    if (holds.Count == 0)
                    {
                        marker.DisposeImagePreparation();
                        Finish(holds, ColorStatus.Success, submitted: false);
                        return ColorStatus.Success;
                    }

                    var result = marker.Enqueue(marker.Stamp);
                    if (result == CompositeFrameStatus.Success)
                    {
                        _ = Task.Run(() => ObserveCompletion(holds));
                        return ColorStatus.Success;
                    }

                    var status = Result(result);
                    marker.Abandon();
                    Finish(holds, status, submitted: true);
                    return status;
                }
                catch (Exception error)
                {
                    AbandonMarker();
                    Finish(holds, ColorStatus.Failed, submitted: true);
                    Trace.TraceError("Color draw submission could not be confirmed. {0}", error);
                    return ColorStatus.Failed;
                }
                finally
                {
                    session.EndDrawScope();
                }
            }
        }

        /// <summary>試みた EndDraw の失敗など、提出の有無を確認できない場合に保持を隔離します。</summary>
        public void AbortDraw()
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                CloseOpenScope(ColorStatus.Failed, mayBeSubmitted: true);
            }
        }

        /// <summary>提出前の登録を取り消します。提出済みの保持は完了監視に残ります。</summary>
        public void Dispose()
        {
            lock (gate)
            {
                if (disposed)
                {
                    return;
                }

                disposed = true;
                CloseOpenScope(ColorStatus.Cancelled, mayBeSubmitted: false);
            }
        }

        private void CloseOpenScope(ColorStatus status, bool mayBeSubmitted)
        {
            if (tracked is not { } holds)
            {
                return;
            }

            tracked = null;
            try
            {
                marker.DisposeImagePreparation();
            }
            catch (Exception error)
            {
                status = ColorStatus.Failed;
                Trace.TraceError("Color draw marker cleanup failed. {0}", error);
            }
            finally
            {
                Finish(holds, status, mayBeSubmitted);
                session.EndDrawScope();
            }
        }

        private async Task ObserveCompletion(List<FrameImageHold> holds)
        {
            var elapsed = Stopwatch.StartNew();
            var status = ColorStatus.Failed;
            try
            {
                while (true)
                {
                    var result = marker.PollPublicDraw();
                    if (result != CompositeFrameStatus.Busy)
                    {
                        status = Result(result);
                        break;
                    }

                    if (elapsed.Elapsed >= completionTimeout)
                    {
                        status = ColorStatus.TimedOut;
                        break;
                    }

                    await Task.Delay(1).ConfigureAwait(false);
                }
            }
            catch (Exception error)
            {
                Trace.TraceError("Color draw completion check failed. {0}", error);
            }

            try
            {
                marker.Dispose();
            }
            catch (Exception error)
            {
                Trace.TraceError("Color draw marker cleanup failed. {0}", error);
            }

            Finish(holds, status, submitted: true);
        }

        private void AbandonMarker()
        {
            try
            {
                marker.Abandon();
            }
            catch (Exception error)
            {
                Trace.TraceError("Color draw marker isolation failed. {0}", error);
            }
        }

        private void Finish(List<FrameImageHold> holds, ColorStatus status, bool submitted)
        {
            try
            {
                bool isolate = submitted && status is not (ColorStatus.Success or ColorStatus.DeviceLost);
                foreach (var hold in holds)
                {
                    if (isolate)
                    {
                        hold.Isolate();
                    }
                    else
                    {
                        hold.Dispose();
                    }
                }
            }
            catch (Exception error)
            {
                status = ColorStatus.Failed;
                Trace.TraceError("Color draw cleanup failed. {0}", error);
            }
            finally
            {
                session.ReleaseDrawSlot(submitted && status != ColorStatus.Success ? status : null);
                completion.TrySetResult(status);
            }
        }

        internal static ColorStatus Result(CompositeFrameStatus status) => status switch
        {
            CompositeFrameStatus.Success => ColorStatus.Success,
            CompositeFrameStatus.WrongThread => ColorStatus.WrongThread,
            CompositeFrameStatus.WrongDevice => ColorStatus.WrongDevice,
            CompositeFrameStatus.DeviceLost => ColorStatus.DeviceLost,
            CompositeFrameStatus.UnsupportedStage => ColorStatus.Unsupported,
            CompositeFrameStatus.ProviderStopped => ColorStatus.Stopped,
            _ => ColorStatus.Failed,
        };
    }
}
