using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
// D3D11のコマンド投入とデバイス単位の資源管理を担う。
using System.Runtime.InteropServices;
using System.Diagnostics;
using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Diagnostics;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.Submission
{
    internal enum D3D11SubmissionState
    {
        BeforeCommandRecording,
        RecordingCommands,
        CommandsRecorded,
        Submitted,
        CompletionConfirmed,
        CompletionUnknown,
    }

    internal sealed class D3D11SubmissionException(
        D3D11SubmissionState state,
        string message,
        Exception innerException) : InvalidOperationException(message, innerException)
    {
        internal D3D11SubmissionState State { get; } = state;

        internal static bool IsDeviceLoss(Exception error)
        {
            ArgumentNullException.ThrowIfNull(error);
            for (Exception? current = error; current is not null; current = current.InnerException)
            {
                if (current.HResult is unchecked((int)0x887A0005) // DXGI_ERROR_DEVICE_REMOVED
                    or unchecked((int)0x887A0006)                 // DXGI_ERROR_DEVICE_HUNG
                    or unchecked((int)0x887A0007)                 // DXGI_ERROR_DEVICE_RESET
                    or unchecked((int)0x887A0020))                // DXGI_ERROR_DRIVER_INTERNAL_ERROR
                {
                    return true;
                }
            }
            return false;
        }
    }

    internal sealed class D3D11DeviceSubmissionOwner : IDisposable
    {
        private readonly object gate = new();
        private readonly ID3D11DeviceContext immediateContext;
        private readonly ID3D11Multithread multithread;
        private readonly int creationThreadId;
        private readonly bool reuseDeferredContext;
        private int exclusiveLeaseHeld;
        private ID3D11DeviceContext? idleDeferredContext;
        private D3D11PendingCanonicalCompletion.DeviceResources? completionResources;
        internal D3D11PendingCanonicalCompletion.DeviceResources CompletionResources
        {
            get
            {
                VerifyAccess();
                return completionResources ??= D3D11PendingCanonicalCompletion.DeviceResources.Rent(Device);
            }
        }
        private Exception? nextCommandRecordingFailureForTests;
        private Exception? nextCompletionFailureForTests;
        private int submissionStopped;
        private int disposed;

        internal InputGpuMemoryBudget? Capacity
        {
            get;
        }
        internal D3D11DeviceSubmissionOwner(ID3D11Device device, InputMemoryHost? memoryHost = null,
            bool reuseDeferredContext = false, bool useExclusiveLease = false)
        {
            Device = device ?? throw new ArgumentNullException(nameof(device));
            Capacity = memoryHost is null ? null : InputResourceMemory.For(device, host: memoryHost);
            creationThreadId = useExclusiveLease ? 0 : Environment.CurrentManagedThreadId;
            this.reuseDeferredContext = reuseDeferredContext;
            // Vortice はこのラッパーを ID3D11Device にキャッシュする。
            // この所有者を破棄してもキャッシュが無効にならないよう、別の COM 参照を保持する。
            var borrowedImmediateContext = device.ImmediateContext;
            var immediateContextPointer = borrowedImmediateContext.NativePointer;
            Marshal.AddRef(immediateContextPointer);
            try
            {
                immediateContext = new ID3D11DeviceContext(immediateContextPointer);
            }
            catch
            {
                Marshal.Release(immediateContextPointer);
                throw;
            }
            try
            {
                multithread = immediateContext.QueryInterface<ID3D11Multithread>();
                multithread.SetMultithreadProtected(true);
            }
            catch
            {
                immediateContext.Dispose();
                throw;
            }
        }

        internal ID3D11Device Device
        {
            get;
        }
        internal nint ImmediateContextIdentity
        {
            get
            {
                VerifyAccess();
                return immediateContext.NativePointer;
            }
        }
        internal bool IsSubmissionStopped => Volatile.Read(ref submissionStopped) != 0;
        internal D3D11SubmissionState LastSubmissionState
        {
            get; private set;
        }

        internal void VerifyAccess()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            if (creationThreadId == 0)
            {
                if (Volatile.Read(ref exclusiveLeaseHeld) == 0)
                {
                    throw new InvalidOperationException("The D3D11 submission owner must be leased before use.");
                }
            }
            else if (Environment.CurrentManagedThreadId != creationThreadId)
            {
                throw new InvalidOperationException(
                    "The G1 D3D11 submission owner can only be used from its creation thread.");
            }
        }

        internal void BeginExclusiveUse()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            if (creationThreadId != 0 || Interlocked.CompareExchange(ref exclusiveLeaseHeld, 1, 0) != 0)
            {
                throw new InvalidOperationException("The D3D11 submission owner cannot be leased.");
            }
        }

        internal void EndExclusiveUse() => Volatile.Write(ref exclusiveLeaseHeld, 0);

        internal void RecordAndSubmit(Action<ID3D11DeviceContext> record)
            => RecordSubmitCore(record, null, waitForCompletion: false, TimeSpan.Zero);

        internal D3D11SubmissionState RecordSubmitAndWait(
            Action<ID3D11DeviceContext> record,
            Action<D3D11SubmissionState> observeState,
            TimeSpan timeout,
            D3D11PendingCanonicalCompletion? pendingCompletion = null, Action? beforeCompletionWait = null,
            Func<bool>? enqueueConsumer = null)
            => RecordSubmitCore(record, observeState, waitForCompletion: true, timeout,
                pendingCompletion, beforeCompletionWait, enqueueConsumer);

        internal void FailNextCompletionForTests(Exception error) =>
            Interlocked.Exchange(
                ref nextCompletionFailureForTests,
                error ?? throw new ArgumentNullException(nameof(error)));

        internal void FailNextCommandRecordingForTests(Exception error) =>
            Interlocked.Exchange(
                ref nextCommandRecordingFailureForTests,
                error ?? throw new ArgumentNullException(nameof(error)));

        internal void StopAfterUnconfirmedSubmission()
        {
            lock (gate)
            {
                StopSubmissionGeneration();
                LastSubmissionState = D3D11SubmissionState.CompletionUnknown;
            }
        }

        private D3D11SubmissionState RecordSubmitCore(
            Action<ID3D11DeviceContext> record,
            Action<D3D11SubmissionState>? observeState,
            bool waitForCompletion,
            TimeSpan timeout,
            D3D11PendingCanonicalCompletion? pendingCompletion = null, Action? beforeCompletionWait = null,
            Func<bool>? enqueueConsumer = null)
        {
            ArgumentNullException.ThrowIfNull(record);
            if (waitForCompletion && timeout <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(timeout));
            }

            VerifyAccess();
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed != 0, this);
                if (submissionStopped != 0)
                {
                    throw new D3D11SubmissionException(
                        D3D11SubmissionState.CompletionUnknown,
                        "The D3D11 device generation is stopped after an unconfirmed submission.",
                        new InvalidOperationException("D3D11 submission is stopped."));
                }
                var state = D3D11SubmissionState.BeforeCommandRecording;
                PublishState(state, observeState);
                var deferredContext = idleDeferredContext ?? Device.CreateDeferredContext();
                idleDeferredContext = null;
                var completed = false;
                try
                {
                    var recordingFailure = Interlocked.Exchange(
                        ref nextCommandRecordingFailureForTests, null);
                    if (recordingFailure is not null)
                    {
                        throw recordingFailure;
                    }

                    state = D3D11SubmissionState.RecordingCommands;
                    PublishState(state, observeState);
                    record(deferredContext);
                    state = D3D11SubmissionState.CommandsRecorded;
                    PublishState(state, observeState);
                    using var commands = deferredContext.FinishCommandList(false);
                    if (commands is null)
                    {
                        throw new InvalidOperationException("The D3D11 deferred context returned no command list.");
                    }

                    pendingCompletion?.Begin();
                    try
                    {
                        // 別の変換のコマンドが今回の完了マーカーより前に割り込まないようにする。
                        // GPU の完了確認はこの即時コンテキストの排他区間を離れてから行う。
                        multithread.Enter();
                        try
                        {
                            immediateContext.ExecuteCommandList(commands, restoreContextState: true);
                            pendingCompletion?.SubmitMarkerUnderProtection();
                        }
                        finally { multithread.Leave(); }
                    }
                    catch (Exception error)
                    {
                        pendingCompletion?.Abandon();
                        StopSubmissionGeneration();
                        state = D3D11SubmissionState.CompletionUnknown;
                        PublishState(state, observeState);
                        throw new D3D11SubmissionException(
                            state,
                            "D3D11 command submission failed with an unknown completion state.",
                            error);
                    }
                    state = D3D11SubmissionState.Submitted;
                    try
                    {
                        PublishState(state, observeState);
                    }
                    catch (Exception error)
                    {
                        pendingCompletion?.Abandon();
                        StopSubmissionGeneration();
                        LastSubmissionState = D3D11SubmissionState.CompletionUnknown;
                        throw new D3D11SubmissionException(
                            D3D11SubmissionState.CompletionUnknown,
                            "D3D11 submitted-state observation failed before completion was confirmed.",
                            error);
                    }
                    if (waitForCompletion)
                    {
                        try
                        {
                            // コマンドと正規化出力の完了マーカーは既に発行済み。
                            // 先行する処理は固有の期限で完了を待ち、この段のタイムアウト計測はその後に始める。
                            beforeCompletionWait?.Invoke();
                            if (enqueueConsumer?.Invoke() == true)
                            {
                                completed = true;
                                return state;
                            }

                            if (pendingCompletion is null)
                            {
                                WaitForCompletion(timeout);
                            }
                            else
                            {
                                pendingCompletion.Wait(timeout,
                                    Interlocked.Exchange(ref nextCompletionFailureForTests, null));
                            }
                        }
                        catch (Exception error)
                        {
                            pendingCompletion?.Abandon();
                            StopSubmissionGeneration();
                            state = D3D11SubmissionState.CompletionUnknown;
                            PublishState(state, observeState);
                            throw new D3D11SubmissionException(
                                state,
                                "D3D11 producer completion could not be confirmed.",
                                error);
                        }
                        state = D3D11SubmissionState.CompletionConfirmed;
                        PublishState(state, observeState);
                    }
                    completed = true;
                    return state;
                }
                catch
                {
                    completed = false;
                    deferredContext.ClearState();
                    throw;
                }
                finally
                {
                    // FinishCommandList(false) で初期状態に戻った記録用コンテキストだけを同じワーカーへ返す。
                    // 失敗した記録はコンテキストごと破棄し、記録途中のコマンドを次の提出へ持ち込まない。
                    if (reuseDeferredContext && completed && !IsSubmissionStopped && disposed == 0 && idleDeferredContext is null)
                    {
                        idleDeferredContext = deferredContext;
                    }
                    else
                    {
                        deferredContext.Dispose();
                    }
                }
            }
        }

        private void WaitForCompletion(TimeSpan timeout)
        {
            var waitTrace = GpuWaitProbe.Begin("canonical-conversion");
            var injectedFailure = Interlocked.Exchange(ref nextCompletionFailureForTests, null);
            if (injectedFailure is not null)
            {
                throw injectedFailure;
            }

            using var query = Device.CreateQuery(QueryType.Event);
            immediateContext.End(query);
            immediateContext.Flush();
            waitTrace?.Submitted();
            var deadline = Environment.TickCount64 + checked((long)timeout.TotalMilliseconds);
            while (Environment.TickCount64 < deadline)
            {
                var pollStart = Stopwatch.GetTimestamp();
                var ready = immediateContext.GetData(
                        query, AsyncGetDataFlags.DoNotFlush, out int complete)
                    && complete != 0;
                waitTrace?.Polled(pollStart, Stopwatch.GetTimestamp(), ready);
                if (ready)
                {
                    waitTrace?.Emit("complete");
                    return;
                }
                var sleepStart = Stopwatch.GetTimestamp();
                Thread.Sleep(1);
                waitTrace?.Slept(sleepStart, Stopwatch.GetTimestamp());
            }
            waitTrace?.Emit("timeout");
            throw new TimeoutException("The G2 D3D11 producer completion marker did not complete in time.");
        }

        private void PublishState(
            D3D11SubmissionState state,
            Action<D3D11SubmissionState>? observeState)
        {
            LastSubmissionState = state;
            observeState?.Invoke(state);
        }

        private void StopSubmissionGeneration() =>
            Interlocked.Exchange(ref submissionStopped, 1);

        public void Dispose()
        {
            lock (gate)
            {
                if (Interlocked.Exchange(ref disposed, 1) != 0)
                {
                    return;
                }

                try
                {
                    try
                    {
                        idleDeferredContext?.Dispose();
                    }
                    finally { completionResources?.Release(); }
                }
                finally { try { multithread.Dispose(); } finally { immediateContext.Dispose(); } }
            }
        }
    }
}
