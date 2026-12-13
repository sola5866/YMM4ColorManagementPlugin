using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Frames;
namespace YMM4ColorManagementPlugin.PluginApi.Frames
{
    /// <summary>一回のルート Update に対して確定した借用情報です。同期でファクトリーを構築する間、
    /// 呼び出し元がリースと保持参照を所有します。スナップショットだけではネイティブ資源の有効性や GPU 完了は保証しません。</summary>
    internal sealed class FrameUpdateBatch
    {
        internal const int MaximumOutputs = 256;
        private FrameUpdateBatch(FrameStamp frame, ExecutionContextStamp context, FrameUpdateReference[] outputs)
        {
            Frame = frame;
            Context = context;
            Outputs = Array.AsReadOnly(outputs);
        }
        internal FrameStamp Frame
        {
            get;
        }
        internal ExecutionContextStamp Context
        {
            get;
        }
        internal IReadOnlyList<FrameUpdateReference> Outputs
        {
            get;
        }
        internal static FrameUpdateBatch Capture(FrameStamp frame, ExecutionContextStamp context,
            IReadOnlyList<(ITransformOutputLease Output, IFrameUpdateHold Hold)> borrowed)
        {
            ArgumentNullException.ThrowIfNull(borrowed);
            if (!frame.IsValid || !context.IsValid)
            {
                throw new ArgumentException("Invalid batch identity.");
            }

            var inputs = borrowed.ToArray();
            if (inputs.Length is < 1 or > MaximumOutputs)
            {
                throw new ArgumentException("Invalid Update output count.");
            }

            var outputs = new FrameUpdateReference[inputs.Length];
            var uses = new HashSet<IFrameUse>(ReferenceEqualityComparer.Instance);
            for (var i = 0; i < inputs.Length; i++)
            {
                var (output, hold) = inputs[i];
                ArgumentNullException.ThrowIfNull(output);
                ArgumentNullException.ThrowIfNull(hold);
                if (output.Use is not IFrameUseOwner owner || owner.Frame != frame || owner.Context != context
                    || hold.Frame != frame || hold.Context != context || !owner.IsUpdateHoldOpen(hold))
                {
                    throw new InvalidOperationException("Update batch requires an exact open owner ticket.");
                }

                var header = output.Info ?? throw new InvalidOperationException("Missing Update header.");
                if (header.Frame != frame || header.Context != context || !uses.Add(owner))
                {
                    throw new InvalidOperationException("Update output identity differs or repeats its lifetime owner.");
                }

                var after = output.Info;
                if (!FrameBorrow.Matches(header, after) || !ReferenceEquals(output.Use, owner) || !owner.IsUpdateHoldOpen(hold))
                {
                    throw new InvalidOperationException("Update facts changed during capture.");
                }

                outputs[i] = new(output, hold, header, owner);
            }
            // 後から呼ばれた供給側の getter が、先に確認した読取り許可を閉じる場合がある。この最終確認では
            // 外部のリースの getter を呼ばず、拒否時も借用中の読取り許可は引き取らない。
            foreach (var output in outputs)
            {
                if (!output.Owner.IsUpdateHoldOpen(output.Hold))
                {
                    throw new InvalidOperationException("Update ticket closed during batch capture.");
                }
            }

            return new(frame, context, outputs);
        }
    }
    internal sealed record FrameUpdateReference(ITransformOutputLease Output, IFrameUpdateHold Hold,
        ColorFrameInfo Info, IFrameUseOwner Owner);

    /// <summary>最終描画で実際に観測した GPU 完了と、その描画が借りた更新を結び付けます。</summary>
    internal readonly record struct GraphDrawCompletion(FrameStamp Frame, ExecutionContextStamp IssuedContext,
        ExecutionContextStamp CompletedQueue)
    {
        internal bool Matches(FrameStamp frame, ExecutionContextStamp context) =>
            Frame == frame && IssuedContext == context && CompletedQueue.IsValid
            // 描画と更新は独立した所有者から発行されるため、実際の COM インターフェースを照合する。
            && CompletedQueue.ContextId == context.ContextId && CompletedQueue.DeviceId == context.DeviceId
            && CompletedQueue.QueueId == context.QueueId;
    }

    /// <summary>Rendering が実装し、ホストが渡します。Create はネイティブ資源と供給元の所有権を独立して保持し、
    /// 借用が終わる前に Info、Use、対応する読取り許可を再確認します。
    /// 失敗時は取得した参照を後片付けするか安全に引き渡します。呼び出し元の借用は引き取りません。</summary>
    internal interface IFrameUpdateRetirementFactory
    {
        IFrameUpdateRetirement Create(FrameUpdateBatch borrowed);
    }

    /// <summary>Rendering が管理する保持参照と確定済みのキュー進行位置です。呼び出し元の真偽値だけで
    /// 完了とは判定しません。完了不明や失敗の場合は受付を閉じてネイティブ状態を隔離し、HandoffCompletion が成功するまで
    /// 上流の所有権を保持します。タスクが失敗またはキャンセルされた場合は参照を安全に解放できません。</summary>
    internal interface IFrameUpdateRetirement : IRetirementHandoff, IDisposable
    {
        FrameStamp Frame
        {
            get;
        }
        ExecutionContextStamp Context
        {
            get;
        }
        /// <summary>対応する EndDraw または素材の読取り終了を待ってから呼びます。成功はマーカーを登録できたことだけを表します。
        /// 同じ操作の登録を繰り返しても、確定済みのキュー進行位置は置き換えません。</summary>
        CompositeFrameStatus EnqueueCompletionMarker(ExecutionContextStamp exactContext);
        /// <summary>この処理口に対応する実際のクエリで完了を確認した場合だけ成功を返します。Busy は保留中です。
        /// 登録前や、コンテキストまたはデバイスの世代が違う場合は成功を返しません。</summary>
        CompositeFrameStatus PollCompletion(ExecutionContextStamp exactContext);
        /// <summary>全借用を閉じ、確認済みの描画完了点で返却します。対象外なら Unavailable を返します。</summary>
        CompositeFrameStatus TryCompleteFromDraw(GraphDrawCompletion completion) => CompositeFrameStatus.Unavailable;
        // 完了を証明した後の Dispose では通常どおりネイティブ参照を解放する。作成直後や完了待ちの Dispose は
        // 完了不明として引き渡しを始める。通常のプール返却や上流の Dispose は行わない。
    }
}
