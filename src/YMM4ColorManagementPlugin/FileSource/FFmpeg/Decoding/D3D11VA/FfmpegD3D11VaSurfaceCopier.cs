using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.Submission;
// D3D11VAの復号表面から対応するGPU入力形式を安全にコピーする。
using System.IO;
using FFmpeg.AutoGen;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Gpu.D3D11
{
    internal enum D3D11VaCopyState
    {
        BeforeSubmission,
        SubmissionUnknown,
        CompletionConfirmed,
    }

    internal sealed class FfmpegD3D11VaCopyException(string message, Exception innerException)
        : IOException(message, innerException);

    // 選択した AVFrame は復号側で扱う。GPU コピーを発行するときは、
    // 呼び出しがタイムアウトし得る前に FfmpegD3D11VaPendingCopy にコピー元の参照を引き渡す。
    internal static unsafe class FfmpegD3D11VaSurfaceCopier
    {
        private static Action? beforeSubmitForTests;
        private static Action? afterSubmitForTests;
        private static Func<bool?>? completionProbeForTests;
        private static long completionTimeoutMilliseconds = 10_000;
        private static long completedCopyCount;
        private static long completedCopyBytes;

        internal static long CompletedCopyCount => Interlocked.Read(ref completedCopyCount);
        internal static long CompletedCopyBytes => Interlocked.Read(ref completedCopyBytes);
        internal static void RecordCompletedCopy(long bytes)
        {
            Interlocked.Increment(ref completedCopyCount);
            Interlocked.Add(ref completedCopyBytes, bytes);
        }

        internal static Func<bool?>? CompletionProbeForTests => Volatile.Read(ref completionProbeForTests);

        internal static void SetBeforeSubmitForTests(Action? action) =>
            Volatile.Write(ref beforeSubmitForTests, action);

        internal static void SetAfterSubmitForTests(Action? action) =>
            Volatile.Write(ref afterSubmitForTests, action);

        internal static void SetCompletionProbeForTests(Func<bool?>? probe) =>
            Volatile.Write(ref completionProbeForTests, probe);

        internal static void SetCompletionTimeoutForTests(TimeSpan? timeout)
        {
            var milliseconds = timeout is null ? 10_000L : checked((long)timeout.Value.TotalMilliseconds);
            if (milliseconds <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(timeout));
            }

            Interlocked.Exchange(ref completionTimeoutMilliseconds, milliseconds);
        }

        internal static IDecodedGpuInput Copy(AVFrame* frame, CancellationToken cancellationToken,
            Action<D3D11VaCopyState>? observeState = null, FfmpegD3D11VaCopyDeviceResourcePool? pool = null,
            DeferredGpuCopyRequest? deferred = null, IDisposable? pendingLifetime = null)
        {
            FfmpegD3D11VaPendingCopy pending;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!FfmpegD3D11VaDecoder.IsHardwareFrame(frame))
                {
                    throw new NotSupportedException("GPU surface copy requires a D3D11VA decoder frame.");
                }

                var ownedLifetime = pendingLifetime;
                pendingLifetime = null;
                var merge = deferred is not null && Volatile.Read(ref afterSubmitForTests) is null
                    && CompletionProbeForTests is null;
                pending = new FfmpegD3D11VaPendingCopy(frame, pool, ownedLifetime, merge);
            }
            catch (Exception primary)
            {
                try
                {
                    pendingLifetime?.Dispose();
                }
                catch (Exception cleanup) { throw new FfmpegD3D11VaCopyException("Decoder copy admission cleanup failed.", new AggregateException(primary, cleanup)); }
                throw;
            }
            var handedOff = false;
            var copyState = D3D11VaCopyState.BeforeSubmission;
            Exception? failure = null;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                Volatile.Read(ref beforeSubmitForTests)?.Invoke();
                cancellationToken.ThrowIfCancellationRequested();
                pending.Submit(state =>
                {
                    copyState = state;
                    observeState?.Invoke(state);
                });

                // 発行後に試験用の異常を発生させても、コピー側の完了確認は省略しない。
                Exception? postSubmitFault = null;
                try
                {
                    Volatile.Read(ref afterSubmitForTests)?.Invoke();
                }
                catch (Exception error) { postSubmitFault = error; }

                var timeout = TimeSpan.FromMilliseconds(Interlocked.Read(ref completionTimeoutMilliseconds));
                if (deferred is not null && postSubmitFault is null)
                {
                    var input = new FfmpegQueuedGpuInput(pending, frame->width, frame->height, timeout, deferred);
                    handedOff = true;
                    return input;
                }
                pending.WaitForCompletion(new D3D11CompletionDeadline(timeout));
                copyState = D3D11VaCopyState.CompletionConfirmed;
                observeState?.Invoke(copyState);
                RecordCompletedCopy(pending.CopiedByteCount);
                if (postSubmitFault is not null)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(postSubmitFault).Throw();
                }

                cancellationToken.ThrowIfCancellationRequested();
                return pending.TakeCompletedTexture();
            }
            catch (Exception error) when (copyState == D3D11VaCopyState.SubmissionUnknown)
            {
                failure = error;
                throw new FfmpegD3D11VaCopyException(
                    "The D3D11VA input copy has an unconfirmed submission; the decoder generation must stop.",
                    error);
            }
            catch (Exception error) { failure = error; throw; }
            finally
            {
                if (!handedOff)
                {
                    try
                    {
                        pending.Dispose();
                    }
                    catch (Exception cleanup)
                    {
                        throw new FfmpegD3D11VaCopyException("Decoder copy resource return failed.",
                        failure is null ? cleanup : new AggregateException(failure, cleanup));
                    }
                }
            }
        }
    }
}
