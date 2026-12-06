using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Frames.State
{
    /// <summary>処理中に変わるルート Update の成否を、パイプラインが発行した不変のスタンプと対応付けます。
    /// 終了通知は Update の結果を示します。GPU 処理の完了は描画側で確認します。</summary>
    internal sealed class FrameExecutionToken(FrameStamp frame, ExecutionContextStamp context, string usage)
    {
        private int faulted, publicationState, publicationThreadId, participantFailures, lateFaults;
        private readonly object publicationSync = new();
        private readonly List<Action<bool>> participants = [];
        internal FrameStamp Frame { get; } = frame;
        internal ExecutionContextStamp Context { get; } = context;
        internal string Usage { get; } = usage;
        internal int ThreadIdentity { get; } = Environment.CurrentManagedThreadId;
        internal bool IsFaulted => Volatile.Read(ref faulted) != 0;
        internal string? FaultReason
        {
            get; private set;
        }
        internal int RetirementParticipantFailureCount => Volatile.Read(ref participantFailures);
        internal int LateFaultCount => Volatile.Read(ref lateFaults);
        internal bool? RetirementSucceeded
        {
            get
            {
                lock (publicationSync)
                {
                    return publicationState switch
                    {
                        1 => true,
                        2 => false,
                        _ => null
                    };
                }
            }
        }
        internal static ExecutionDomain? ResolveDomain(string usage) => usage switch
        {
            "Playing" or "Paused" => ExecutionDomain.Preview,
            "Exporting" => ExecutionDomain.Export,
            _ => null
        };
        internal void Fault(string reason)
        {
            var normalized = string.IsNullOrWhiteSpace(reason) ? "unspecified-frame-fault" : reason;
            lock (publicationSync)
            {
                if (publicationState != 0)
                {
                    Interlocked.Increment(ref lateFaults);
                }

                if (faulted == 0)
                {
                    FaultReason = normalized;
                    Volatile.Write(ref faulted, 1);
                }
            }
        }
        internal void RegisterRetirementParticipant(Action<bool> publish)
        {
            ArgumentNullException.ThrowIfNull(publish);
            bool? completed = null;
            lock (publicationSync)
            {
                while (publicationState == 3)
                {
                    if (publicationThreadId == Environment.CurrentManagedThreadId)
                    {
                        throw new InvalidOperationException("Retirement participant cannot register reentrantly.");
                    }

                    Monitor.Wait(publicationSync);
                }
                if (publicationState == 0)
                {
                    participants.Add(publish);
                }
                else
                {
                    completed = publicationState == 1;
                }
            }
            if (completed is { } value)
            {
                publish(value);
            }
        }
        internal void PublishRetirement(bool updateSucceeded)
        {
            Action<bool>[] snapshot;
            bool success;
            lock (publicationSync)
            {
                if (publicationState != 0)
                {
                    return;
                }

                snapshot = participants.ToArray();
                participants.Clear();
                publicationState = 3;
                publicationThreadId = Environment.CurrentManagedThreadId;
            }
            // 終了通知の開始後に起きた障害も、この時点までに発生していれば今回の成否に反映する。
            // 参加者への通知は、ここで確定した共通の結果を使う。
            success = updateSucceeded && !IsFaulted;
            foreach (var participant in snapshot)
            {
                try
                {
                    participant(success);
                }
                catch { Interlocked.Increment(ref participantFailures); }
            }

            lock (publicationSync)
            {
                publicationThreadId = 0;
                publicationState = success ? 1 : 2;
                Monitor.PulseAll(publicationSync);
            }
        }
    }
}
