using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Execution.Frames
{
    internal interface IWriterFramePipeline : IDisposable
    {
        Task Completion { get; }
        void CompleteAndWait();
        void CancelAndWait();
    }

    /// <summary>GPU の投入・回収とパイプ送信を分け、両ワーカーの停止を資源解放の条件にします。</summary>
    internal sealed class WriterFramePipeline<T> : IWriterFramePipeline where T : class, IDisposable
    {
        private readonly WriterFrameQueue<T> input;
        private readonly BlockingCollection<PackedFrame>? output;
        private readonly PackedFramePool? pool;
        private readonly CancellationTokenSource stop;
        private readonly CancellationToken stopToken;
        private readonly TimeSpan shutdownTimeout;
        private ExceptionDispatchInfo? failure;
        private int disposed, timedOut;
        private volatile bool finishingStdin;
        private readonly Task? gpu;

        // ネイティブ側では1ワーカーで GPU 面の借用から送信、最後の排出までを直列化する。
        internal WriterFramePipeline(int inputDepth, Action<T, long, long, CancellationToken> encode,
            Action completeEncoder, CancellationToken cancellation)
        {
            shutdownTimeout = TimeSpan.FromSeconds(10);
            input = new(inputDepth);
            stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            stopToken = stop.Token;
            try
            {
                Completion = Start(() =>
                {
                    try
                    {
                        input.ProcessDirect(encode, stopToken);
                        stopToken.ThrowIfCancellationRequested();
                        completeEncoder();
                    }
                    catch (Exception error)
                    {
                        Fail(error);
                    }
                    finally
                    {
                        input.Retire(static frame => frame.Dispose());
                    }
                });
            }
            catch
            {
                DisposeResources();
                throw;
            }
        }

        internal WriterFramePipeline(int readbackDepth, PackedFramePool pool, Action<T, long> submit,
            Action<T, long, byte[], CancellationToken> read, Action<T> quarantine, Action<PackedFrame, int> send,
            CancellationToken cancellation, TimeSpan? shutdownTimeout = null, Action? stopSender = null,
            Action? completeSender = null, Action<long, CancellationToken>? discard = null)
        {
            if (readbackDepth is < 1 or > 3)
            {
                throw new ArgumentOutOfRangeException(nameof(readbackDepth));
            }

            this.pool = pool;
            this.shutdownTimeout = shutdownTimeout ?? TimeSpan.FromSeconds(10);
            input = new(readbackDepth);
            output = [with(pool.Depth)];
            stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            stopToken = stop.Token;
            Task? sender = null;
            try
            {
                sender = Start(() => SendFrames(send, completeSender));
                gpu = Start(() =>
                {
                    // 送信停止後も、進行中の読み戻しと投入済み面の完了確認には共通の猶予を与える。
                    using var retirement = discard is null ? null : new CancellationTokenSource();
                    using var registration = retirement is null ? default :
                        stopToken.Register(() => retirement.CancelAfter(TimeSpan.FromSeconds(5)));
                    var completionToken = retirement?.Token ?? stopToken;
                    try
                    {
                        input.Process(submit, item =>
                        {
                            var bytes = pool.Rent(stopToken);
                            read(item.Frame, item.Sequence, bytes, completionToken);
                            return new(item.Sequence, item.RepeatCount, bytes.Length, bytes);
                        }, frame => output.Add(frame, stopToken), stopToken);
                    }
                    catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
                    {
                        // 送信側は停止済み。入力コピーや音声処理へ取消を伝播させない。
                    }
                    catch (Exception error)
                    {
                        discard = null;
                        Fail(error);
                        // GPU 異常時も、すでに書き込み中のパイプを停止して一次例外を伝える。
                        stopSender?.Invoke();
                    }
                    finally
                    {
                        output.CompleteAdding();
                        input.Retire(quarantine, discard, completionToken);
                    }
                });
                Completion = Task.WhenAll(gpu, sender);
            }
            catch
            {
                stop.Cancel();
                sender?.GetAwaiter().GetResult();
                DisposeResources();
                throw;
            }
        }

        public Task Completion { get; }

        private static Task Start(Action work) =>
            Task.Factory.StartNew(work, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        /// <summary>入口で所有権を引き受け、受付に失敗した場合も入力面を返却します。</summary>
        internal void Enqueue(T frame, long sequence, long repeatCount)
        {
            try
            {
                ThrowIfFaulted();
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(repeatCount);
                input.Add(new(frame, sequence, repeatCount), stopToken);
            }
            catch
            {
                frame.Dispose();
                ThrowIfFaulted();
                throw;
            }
        }

        private void SendFrames(Action<PackedFrame, int> send, Action? completeSender)
        {
            try
            {
                foreach (var frame in output!.GetConsumingEnumerable(stopToken))
                {
                    send(frame, output.Count);
                    // WaitAsync の取消・タイムアウト後も元の I/O が配列を参照し得る。正常終了時だけ返す。
                    pool!.Return(frame.OwnedBuffer);
                }

                stopToken.ThrowIfCancellationRequested();
                finishingStdin = true;
                completeSender?.Invoke();
            }
            catch (Exception error)
            {
                Fail(error);
            }
        }

        private void Fail(Exception error)
        {
            if (error is not OperationCanceledException || !stop.IsCancellationRequested)
            {
                Interlocked.CompareExchange(ref failure, ExceptionDispatchInfo.Capture(error), null);
            }

            stop.Cancel();
        }

        internal Exception? Failure => Volatile.Read(ref failure)?.SourceException;

        internal void ThrowIfFaulted()
        {
            Volatile.Read(ref failure)?.Throw();
            stopToken.ThrowIfCancellationRequested();
        }

        public void CompleteAndWait()
        {
            input.Complete();
            try
            {
                WaitForWorkers();
            }
            catch (Exception error) when (Volatile.Read(ref failure) is { } primary)
            {
                throw new AggregateException("Writer processing and shutdown failed.", primary.SourceException, error);
            }

            ThrowIfFaulted();
        }

        public void CancelAndWait()
        {
            stop.Cancel();
            WaitForWorkers();
        }

        private void WaitForWorkers()
        {
            try
            {
                Completion.WaitAsync(shutdownTimeout).GetAwaiter().GetResult();
            }
            catch (TimeoutException) when (finishingStdin && gpu?.IsCompletedSuccessfully == true && !stop.IsCancellationRequested)
            {
                // 全フレーム送信後の子プロセス終了には FFmpeg 側の期限を適用する。
                Completion.WaitAsync(stopToken).GetAwaiter().GetResult();
            }
            catch (TimeoutException)
            {
                Volatile.Write(ref timedOut, 1);
                throw;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            try
            {
                if (Volatile.Read(ref timedOut) != 0 && !Completion.IsCompleted)
                {
                    throw new TimeoutException("Writer frame workers have not stopped.");
                }

                if (!Completion.IsCompletedSuccessfully)
                {
                    CancelAndWait();
                }
            }
            finally
            {
                if (Completion.IsCompleted)
                {
                    DisposeResources();
                }
                else
                {
                    _ = Completion.ContinueWith(_ => DisposeResources(), CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }
            }
        }

        private void DisposeResources()
        {
            input.Dispose();
            output?.Dispose();
            pool?.Dispose();
            stop.Dispose();
        }
    }
}
