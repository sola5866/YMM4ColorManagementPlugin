using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Frames.Updates
{
    internal sealed partial class FrameUpdateClaim
    {
        // EndDraw には呼び出し側の実際の CPU・ネイティブ描画結果を渡す。
        // GPU 完了は、独立して保持した利用側とすべての Update 端点で確認する。
        internal CompositeFrameStatus EndDraw(bool imageSubmitted, bool endDrawSucceeded)
        {
            if (Read.Thread != Environment.CurrentManagedThreadId)
            {
                return CompositeFrameStatus.WrongThread;
            }

            if (!imageSubmitted || !endDrawSucceeded)
            {
                Abort();
                return CompositeFrameStatus.Cancelled;
            }
            return EnqueueNativeCompletion();
        }

        // コピーせずに公開した画像とは別に、先行する Update の GPU 完了を記録する。

        private CompositeFrameStatus EnqueueNativeCompletion()
        {
            if (Read.Thread != Environment.CurrentManagedThreadId)
            {
                return CompositeFrameStatus.WrongThread;
            }
            lock (gate)
            {
                if (unknownRequested || phase is Phase.Unknown or Phase.Ending)
                {
                    return CompositeFrameStatus.ProviderStopped;
                }

                if (phase == Phase.Completed)
                {
                    return Read.Thread == Environment.CurrentManagedThreadId ? CompositeFrameStatus.Success : CompositeFrameStatus.WrongThread;
                }

                EnsureThread();
                if (phase == Phase.NativeHold || phase == Phase.Completed)
                {
                    return CompositeFrameStatus.Success;
                }

                if (phase != Phase.ConsumerStarted || nativeCalls != 0 || DrawAttachment is not { Validated: true, Failure: null })
                {
                    return CompositeFrameStatus.Unavailable;
                }

                nativeCalls++;
            }
            var reserved = false;
            try
            {
                var admission = owner.BeginClaimNativeOperation(this, requireRead: true);
                if (admission == CompositeFrameStatus.Busy)
                {
                    return admission;
                }

                if (admission != CompositeFrameStatus.Success)
                {
                    Abort();
                    Read.Dispose();
                    return admission;
                }
                reserved = true;
                Read.Dispose(); // マーカーのコールバックを呼ぶ前に、変更可能なグラフの評価権限を閉じる。
                if (!CanContinueNative())
                {
                    Abort();
                    return CompositeFrameStatus.ProviderStopped;
                }
                var status = DrawAttachment!.Enqueue(Context);
                if (status == CompositeFrameStatus.Success)
                {
                    foreach (var batch in Batches)
                    {
                        if (!CanContinueNative())
                        {
                            Abort();
                            return CompositeFrameStatus.ProviderStopped;
                        }
                        status = batch.EnqueueCompletionMarker(Context, deferUnknown: true);
                        if (status != CompositeFrameStatus.Success)
                        {
                            break;
                        }
                    }
                }

                if (status != CompositeFrameStatus.Success)
                {
                    Abort();
                    return status;
                }
                lock (gate)
                {
                    if (unknownRequested || !owner.CanFinishClaimNativeOperation(this))
                    {
                        Abort();
                        return CompositeFrameStatus.ProviderStopped;
                    }
                    phase = Phase.NativeHold;
                }
                return CompositeFrameStatus.Success; // ここで分かるのはマーカーを受理したことまで。Completion は未完了。
            }
            catch (Exception failure)
            {
                owner.FaultClaimNativeOperation(this, failure);
                Abort();
                throw;
            }
            finally
            {
                lock (gate)
                {
                    nativeCalls--;
                }

                if (reserved)
                {
                    owner.EndClaimNativeOperation(this);
                }
            }
        }
        internal CompositeFrameStatus PollCompletion(ExecutionContextStamp exactContext)
        {
            if (exactContext != Context)
            {
                return CompositeFrameStatus.WrongDevice;
            }

            if (Read.Thread != Environment.CurrentManagedThreadId)
            {
                return CompositeFrameStatus.WrongThread;
            }

            lock (gate)
            {
                if (phase == Phase.Completed)
                {
                    return CompositeFrameStatus.Success;
                }

                if (unknownRequested || phase == Phase.Unknown)
                {
                    return CompositeFrameStatus.ProviderStopped;
                }

                if (phase != Phase.NativeHold || nativeCalls != 0)
                {
                    return CompositeFrameStatus.Unavailable;
                }

                nativeCalls++;
            }
            var reserved = false;
            try
            {
                var admission = owner.BeginClaimNativeOperation(this, requireRead: false);
                if (admission == CompositeFrameStatus.Busy)
                {
                    return admission;
                }

                if (admission != CompositeFrameStatus.Success)
                {
                    Abort();
                    return admission;
                }
                reserved = true;
                var status = DrawAttachment!.Poll(Context);
                if (status == CompositeFrameStatus.Success)
                {
                    foreach (var batch in Batches)
                    {
                        if (!CanContinueNative())
                        {
                            Abort();
                            return CompositeFrameStatus.ProviderStopped;
                        }
                        status = batch.PollCompletion(Context, deferUnknown: true);
                        if (status != CompositeFrameStatus.Success)
                        {
                            break;
                        }
                    }
                }

                if (status is not (CompositeFrameStatus.Success or CompositeFrameStatus.Busy))
                {
                    Abort();
                    return status;
                }
                lock (gate)
                {
                    if (unknownRequested || !owner.CanFinishClaimNativeOperation(this))
                    {
                        Abort();
                        return CompositeFrameStatus.ProviderStopped;
                    }
                }

                if (status == CompositeFrameStatus.Busy)
                {
                    return status;
                }

                DrawAttachment.ReleaseProven();
                lock (gate)
                {
                    if (unknownRequested || !owner.CanFinishClaimNativeOperation(this))
                    {
                        Abort();
                        return CompositeFrameStatus.ProviderStopped;
                    }
                    phase = Phase.Completed;
                    terminal.TrySetResult();
                }
                return CompositeFrameStatus.Success;
            }
            catch (Exception failure)
            {
                owner.FaultClaimNativeOperation(this, failure);
                Abort();
                throw;
            }
            finally
            {
                lock (gate)
                {
                    nativeCalls--;
                }

                if (reserved)
                {
                    owner.EndClaimNativeOperation(this);
                }
            }
        }
        private bool CanContinueNative()
        {
            lock (gate)
            {
                return !unknownRequested && owner.CanFinishClaimNativeOperation(this);
            }
        }
    }
}
