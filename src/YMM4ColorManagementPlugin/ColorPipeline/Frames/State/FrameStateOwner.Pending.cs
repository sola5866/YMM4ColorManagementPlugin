using YMM4ColorManagementPlugin.ColorPipeline.Frames.Updates;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using System.Diagnostics;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Frames.State
{
    internal sealed partial class FrameStateOwner
    {
        internal const int MaximumPendingBatches = 3;
        internal TimeSpan CloseDrainTimeoutForTests { get; set; } = TimeSpan.FromSeconds(10);

        internal void RecordGraphDrawCompletion(FrameSourceRead read, ExecutionContextStamp completedQueue)
        {
            lock (gate)
            {
                var token = read.Token;
                var completion = new GraphDrawCompletion(token.Frame, token.Context, completedQueue);
                if (sources.TryGetValue(read.Source.Source, out var holder) && ReferenceEquals(holder.GraphDrawRead, read)
                    && CanCommitRead(holder, read) && completion.Matches(token.Frame, token.Context))
                {
                    holder.DrawCompletion = completion;
                }
            }
        }

        // 標準プレーヤーは前回のフレームを描かずに次の Update へ進むことがある。
        // 実際に保留された処理だけを完了させ、描画は発行しない。
        internal CompositeFrameStatus DrainNativeGraphUpdates(HostObjectId source, FrameStamp? queuedRoot = null,
            bool allowDrawCompletion = false)
        {
            Holder holder;
            FrameExecutionToken token;
            PendingFrameUpdateBatch[] batches;
            FrameUpdateClaim[] claims;
            GraphDrawCompletion? drawCompletion;
            lock (gate)
            {
                // 同じキュー用に公開した独立キャプチャにも、対応する更新の完了記録がある。
                if (disposed || !sources.TryGetValue(source, out holder!) ||
                    (!holder.NativeGraphComposite && (queuedRoot is null || holder.SetToken?.Frame != queuedRoot)))
                {
                    return CompositeFrameStatus.Success;
                }

                CloseOnPendingFailure(holder);
                if (holder.Closing)
                {
                    return CompositeFrameStatus.SourceDisposed;
                }

                if (holder.Updating || holder.InFlight != 0 || holder.Readers.Count != 0)
                {
                    return CompositeFrameStatus.Busy;
                }

                if (holder.CompositeThread != Environment.CurrentManagedThreadId)
                {
                    return CompositeFrameStatus.WrongThread;
                }

                token = holder.SetToken ?? throw new InvalidOperationException("Native graph token absent.");
                batches = AllPending(holder);
                claims = holder.Claims.ToArray();
            }
            // ネイティブ呼び出しは要求、ソースの順にロックを取得する。
            // 完了済みの監視タスクが一覧に残っていることがあるため、残件はタスクの状態で判定する。
            var timer = Stopwatch.StartNew();
            var spin = new SpinWait();
            foreach (var claim in claims)
            {
                if (claim.IsNormallyCompleted)
                {
                    continue;
                }
                // 要求時の CPU キャプチャーでは返却前に Draw をキューへ登録し、通常は次の Draw で完了を調べる。
                // ネイティブの Update がグラフを変更する前に、その描画に対応するクエリーの完了を確認する。
                // Poll はソースのロックを自身で取得する。
                CompositeFrameStatus status;
                while ((status = claim.PollCompletion(token.Context)) == CompositeFrameStatus.Busy)
                {
                    if (timer.Elapsed >= CloseDrainTimeoutForTests)
                    {
                        return CompositeFrameStatus.Timeout;
                    }

                    spin.SpinOnce();
                }
                if (status != CompositeFrameStatus.Success)
                {
                    return status;
                }

                if (!claim.IsNormallyCompleted)
                {
                    return CompositeFrameStatus.Busy;
                }
            }
            batches = batches.Where(batch => !batch.IsNormallyCompleted).ToArray();
            lock (gate)
            {
                if (disposed || !IsRegistered(holder) || holder.Closing || holder.Updating || !ReferenceEquals(holder.SetToken, token) || token.IsFaulted)
                {
                    return CompositeFrameStatus.StaleFrame;
                }

                if (holder.InFlight != 0 || holder.Readers.Count != 0 || holder.Claims.Any(claim => !claims.Contains(claim)))
                {
                    return CompositeFrameStatus.Busy;
                }

                if (batches.Length == 0)
                {
                    // 隔離への引き渡しで監視が終わっても、発行済みの更新は正常返却できない。
                    return holder.Publication is { IsEmpty: false, IsNormallyCompleted: false }
                        ? CompositeFrameStatus.ProviderStopped
                        : CompositeFrameStatus.Success;
                }

                // ここから退役まで、この更新への新しい読取りや提出を受け付けない。
                drawCompletion = allowDrawCompletion ? holder.DrawCompletion : null;
                holder.DrawCompletion = null;
                holder.InFlight++;
            }
            bool Current()
            {
                lock (gate)
                {
                    return !disposed && IsRegistered(holder) && !holder.Closing && !holder.Updating
                    && holder.InFlight == 1 && holder.Readers.Count == 0
                    && ReferenceEquals(holder.SetToken, token) && !token.IsFaulted;
                }
            }
            try
            {
                foreach (var batch in batches)
                {
                    if (!Current())
                    {
                        return CompositeFrameStatus.StaleFrame;
                    }

                    var status = drawCompletion is { } completion
                        ? batch.TryCompleteFromDraw(completion)
                        : CompositeFrameStatus.Unavailable;
                    if (status == CompositeFrameStatus.Unavailable)
                    {
                        status = batch.EnqueueCompletionMarker(batch.Context);
                        if (status != CompositeFrameStatus.Success)
                        {
                            return status;
                        }

                        while ((status = batch.PollCompletion(batch.Context)) == CompositeFrameStatus.Busy)
                        {
                            if (!Current())
                            {
                                return CompositeFrameStatus.StaleFrame;
                            }

                            if (timer.Elapsed >= CloseDrainTimeoutForTests)
                            {
                                return CompositeFrameStatus.Timeout;
                            }

                            spin.SpinOnce();
                        }
                    }
                    if (status != CompositeFrameStatus.Success)
                    {
                        return status;
                    }

                    if (!Current() || !batch.IsNormallyCompleted)
                    {
                        return CompositeFrameStatus.StaleFrame;
                    }
                }
                return CompositeFrameStatus.Success;
            }
            finally { EndOperation(holder); }
        }

        internal CompositeFrameStatus EndNativeReaderGraph(CompositeFrameInfo expected)
        {
            ArgumentNullException.ThrowIfNull(expected);
            var frame = expected.Info.Frame;
            if (frame.Domain != ExecutionDomain.Export && expected.Info.Stage != FrameStage.ProcessedRgb)
            {
                return CompositeFrameStatus.StaleFrame;
            }

            var drained = DrainNativeGraphUpdates(frame.Source);
            if (drained != CompositeFrameStatus.Success)
            {
                return drained;
            }

            lock (gate)
            {
                if (disposed || !sources.TryGetValue(frame.Source, out var holder) ||
                    !ReferenceEquals(holder.CompositeInfo, expected) || !holder.NativeGraphComposite)
                {
                    return CompositeFrameStatus.StaleFrame;
                }

                if (!IsCompositeAvailable(holder) || holder.Readers.Count != 0)
                {
                    return CompositeFrameStatus.Busy;
                }

                if (holder.CompositeThread != Environment.CurrentManagedThreadId)
                {
                    return CompositeFrameStatus.WrongThread;
                }

                // 同期の読取りが退役した時点で、新規の読取りを閉じる。
                // 面の参照は引き続き発行済みセットが所有し、次の更新か標準破棄で返す。
                holder.CompositeInfo = null;
                holder.CompositeUse = null;
                holder.NativeGraphComposite = false;
                return CompositeFrameStatus.Success;
            }
        }
        // 強参照は寿命の維持にだけ使う。ソースとフレームの状態は引き続きこの所有者の表にある。
        private static readonly object closingGate = new();
        private static readonly HashSet<FrameStateOwner> closingOwners = new(ReferenceEqualityComparer.Instance);

        /// <summary>成功した場合だけ、バッチの所有権を受け取ります。拒否された場合は呼び出し側が引き渡しを行います。</summary>
        internal void TrackPending(FrameSourceHandle handle, FrameExecutionToken token, PendingFrameUpdateBatch owned)
        {
            ArgumentNullException.ThrowIfNull(token);
            ArgumentNullException.ThrowIfNull(owned);
            Holder holder;
            lock (gate)
            {
                holder = Require(handle);
                if (holder.InFlight != 0 || !holder.Updating || holder.Thread != Environment.CurrentManagedThreadId || !ReferenceEquals(holder.Active, token)
                    || token.Frame.Root != handle.Root || token.Frame.Source != handle.Source || token.IsFaulted || token.RetirementSucceeded is not null
                    || owned.Frame != token.Frame || owned.Context != token.Context || owned.Completion.IsCompleted)
                {
                    throw new InvalidOperationException("Pending batch differs from the exact active root Update.");
                }

                holder.Pending.RemoveAll(value => value.Completion.IsCompletedSuccessfully);
                var pending = AllPending(holder).Where(batch => !batch.Completion.IsCompletedSuccessfully).ToArray();
                if (pending.Contains(owned) || pending.Length >= MaximumPendingBatches
                    || pending.Any(value => value.Context != owned.Context))
                {
                    throw new InvalidOperationException("Pending batch is duplicated, full, or belongs to another context.");
                }

                holder.Pending.Add(owned);
            }
            _ = ObservePendingAsync(holder, owned);
        }
        private async Task ObservePendingAsync(Holder holder, PendingFrameUpdateBatch batch)
        {
            try
            {
                await batch.Completion.ConfigureAwait(false);
                lock (gate)
                {
                    if (!IsRegistered(holder))
                    {
                        return;
                    }

                    holder.Pending.Remove(batch);
                }
            }
            catch (Exception)
            {
                // DrainClosingAsync は全バッチの例外を観測し、Closure にすべての原因を記録する。
                // 失敗時はソース保持元を残し、そのソースに新しい世代を受け入れない。
                lock (gate)
                {
                    if (!IsRegistered(holder))
                    {
                        return;
                    }

                    MarkClosing(holder, "pending-retirement-failed");
                }
            }
            StartClosing(holder);
        }
        private bool IsRegistered(Holder holder) => sources.TryGetValue(holder.Handle.Source, out var current) && ReferenceEquals(current, holder);
        private void CloseOnPendingFailure(Holder holder)
        {
            if (holder.Closing)
            {
                return;
            }
            // ポーリングは最新のタスク状態を直接読む。重複排除した所有権一覧は作らない。
            // 両方の一覧を所有者のロックで保護する。タスクの取得から外部の端点は呼び出されない。
            foreach (var batch in holder.Pending)
            {
                if (batch.Completion.IsFaulted || batch.Completion.IsCanceled)
                {
                    MarkClosing(holder, "pending-retirement-failed");
                    return;
                }
            }

            foreach (var claim in holder.Claims)
            {
                for (var i = 0; i < claim.Batches.Count; i++)
                {
                    var completion = claim.Batches[i].Completion;
                    if (completion.IsFaulted || completion.IsCanceled)
                    {
                        MarkClosing(holder, "pending-retirement-failed");
                        return;
                    }
                }
            }
        }
        private void MarkClosing(Holder holder, string reason)
        {
            holder.Closing = true;
            holder.Active?.Fault(reason);
            lock (closingGate)
            {
                closingOwners.Add(this);
            }
        }
        private void StartClosing(Holder holder)
        {
            PendingFrameUpdateBatch[] batches;
            FrameUpdateClaim[] claims;
            lock (gate)
            {
                if (!IsRegistered(holder) || !holder.Closing || holder.Updating || holder.InFlight != 0 || holder.Readers.Count != 0 || holder.MutationGuards.Count != 0 || holder.ItemBatches.Count != 0 || holder.CleanupStarted)
                {
                    return;
                }

                holder.CleanupStarted = true;
                batches = AllPending(holder);
                claims = holder.Claims.ToArray();
            }
            // Draw のないまま Update の後に通常のソース差し替えが起きることがある。
            // CPU 側の受け付けを閉じ、発行したスレッドで既存の処理範囲の終了を確認する。
            // マーカーを新たに登録しただけではネイティブ側の未使用を示せない。実際のクエリーの完了を待つ。
            TryDrainUnpublishedUpdate(holder, batches, claims);
            TryDrainClosingUpdates(holder, batches, claims);
            // ソースの Update の終了後、所有者のロックを保持しない状態で端点を呼び出す。
            foreach (var claim in claims)
            {
                claim.SourceCpuDrained();
            }

            _ = DrainClosingAsync(holder, batches, claims);
        }
        private async Task DrainClosingAsync(Holder holder, PendingFrameUpdateBatch[] batches, FrameUpdateClaim[] claims)
        {
            var tasks = new List<Task>();
            var errors = new List<Exception>();
            lock (gate)
            {
                errors.AddRange(holder.Failures);
                foreach (var record in holder.FailedPublications)
                {
                    errors.Add(record.Failure ?? new InvalidOperationException("Unresolved publication ownership."));
                }
            }
            var normalGpuClosure = CanCloseProven(holder, batches, claims);
            if (!normalGpuClosure && holder.CurrentSet is { } current)
            {
                // 失敗した記録も受け付けを閉じる。取得済みの参照は記録に残す。
                try
                {
                    current.Abandon();
                }
                catch (Exception failure) { errors.Add(failure); }
            }
            foreach (var record in holder.FailedPublications)
            {
                if (record.RetainedFactoryEndpoint is { } endpoint)
                {
                    try
                    {
                        endpoint.RequestHandoff();
                    }
                    catch (Exception failure) { errors.Add(failure); }
                }
            }

            if (holder.UnpublishedCleanup is { } cleanup && !cleanup.Returned)
            {
                try
                {
                    tasks.Add(cleanup.BeginUnknown());
                }
                catch (Exception failure) { errors.Add(failure); }
            }

            foreach (var claim in claims)
            {
                if (claim.DrawAttachment is { } attachment)
                {
                    try
                    {
                        tasks.Add(attachment.CloseUnknownAsync());
                    }
                    catch (Exception failure) { errors.Add(failure); }
                }
            }

            foreach (var batch in batches)
            {
                try
                {
                    tasks.Add(batch.BeginUnknown());
                }
                catch (Exception failure) { errors.Add(failure); }
            }

            try
            {
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch (Exception)
            {
                foreach (var task in tasks)
                {
                    if (task.Exception is { } failures)
                    {
                        errors.AddRange(failures.Flatten().InnerExceptions);
                    }
                    else if (task.IsCanceled)
                    {
                        errors.Add(new TaskCanceledException(task));
                    }
                }
            }
            if (holder.CurrentSet is { } retiring && holder.FailedPublications.Count == 0
                && !claims.Any(claim => claim.DrawAttachment is { Validated: false, Failure: not null }))
            {
                try
                {
                    retiring.RevokeAndDispose();
                }
                catch (Exception failure) { errors.Add(failure); }
            }

            if (errors.Count != 0 || batches.Any(batch => !batch.Completion.IsCompletedSuccessfully))
            {
                if (errors.Count == 0)
                {
                    errors.Add(new InvalidOperationException("Source retirement lacks safe ownership closure."));
                }

                holder.Handle.closed.TrySetException(new AggregateException("Source pending retirement failed; ownership retained.", errors));
                return;
            }
            lock (gate)
            {
                if (!IsRegistered(holder) || !holder.Closing || holder.Updating)
                {
                    return;
                }

                sources.Remove(holder.Handle.Source);
                holder.Pending.Clear();
                holder.Claims.Clear();
                holder.CurrentSet = null;
                holder.Publication = null;
                holder.SetToken = null;
                if (!sources.Values.Any(value => value.Closing))
                {
                    lock (closingGate)
                    {
                        closingOwners.Remove(this);
                    }
                }
            }
            if (normalGpuClosure)
            {
                holder.Handle.RecordNormalGpuClosure();
            }

            holder.Handle.closed.TrySetResult();
        }
        private bool CanCloseProven(Holder holder, PendingFrameUpdateBatch[] batches, FrameUpdateClaim[] claims)
            => CanCloseUnpublished(holder, batches, claims, requireProof: true) || CanCloseCurrent(holder, batches, claims, requireCompletion: true);
        private bool CanCloseUnpublished(Holder holder, PendingFrameUpdateBatch[] batches, FrameUpdateClaim[] claims, bool requireProof)
        {
            lock (gate)
            {
                return IsRegistered(holder) && holder.Closing && holder.CleanupStarted && !holder.Updating && holder.InFlight == 0 && holder.Readers.Count == 0
                    && claims.Length == 0 && batches.Length == 0 && holder.Publication is null && holder.FailedPublications.Count == 0 && holder.Failures.Count == 0
                    && holder.CurrentSet is { } set && holder.SetToken is { } token && token.IsFaulted && set.Frame == token.Frame && set.Context == token.Context
                    && token.Frame.Root == holder.Handle.Root && token.Frame.Source == holder.Handle.Source
                    && holder.UnpublishedCleanup is { } cleanup && cleanup.IsFor(set) && cleanup.Frame == token.Frame && cleanup.Context == token.Context
                    && (!requireProof || cleanup.IsProven && cleanup.Returned);
            }
        }
        private void TryDrainUnpublishedUpdate(Holder holder, PendingFrameUpdateBatch[] batches, FrameUpdateClaim[] claims)
        {
            PreparedTransformFrameSet set;
            FrameExecutionToken token;
            lock (gate)
            {
                if (retirementFactory is null || claims.Length != 0 || batches.Length != 0 || holder.Publication is not null || holder.FailedPublications.Count != 0
                    || holder.Failures.Count != 0 || holder.CurrentSet is not { } current || current.IsPublished || current.IsEmpty || holder.SetToken is null)
                {
                    return;
                }

                set = current;
                token = holder.SetToken;
            }
            try
            {
                var record = set.PrepareUnpublishedCleanup();
                if (record is null)
                {
                    return;
                }

                lock (gate)
                {
                    holder.UnpublishedCleanup = record;
                }

                void Exact()
                {
                    if (!CanCloseUnpublished(holder, batches, claims, requireProof: false)
                        || !ReferenceEquals(holder.CurrentSet, set) || !ReferenceEquals(holder.SetToken, token))
                    {
                        throw new InvalidOperationException("Unpublished cleanup source/set changed.");
                    }
                }
                record.ProveAndReturn(retirementFactory, Exact, CloseDrainTimeoutForTests);
            }
            catch (FrameSetUpdateCleanup.QueryUnavailableException) when (holder.UnpublishedCleanup is { HasPending: true, IsProven: false })
            {
                // 完了を確認できない場合は既存の引き渡し経路を使う。
                // その経路で CPU 側の引き渡しが成功しても、通常のキュー完了としては扱わない。
            }
            catch (Exception failure)
            {
                lock (gate)
                {
                    holder.Failures.Add(failure);
                }
            }
        }
        private void TryDrainClosingUpdates(Holder holder, PendingFrameUpdateBatch[] batches, FrameUpdateClaim[] claims)
        {
            // 終了していない Draw 要求も、完了を確認できない場合の経路に残す。
            // 元のネイティブ処理結果は、CPU 側の終了や別のフレームのクエリーからは復元できない。
            if (claims.Length != 0 || CanCloseProven(holder, batches, claims)
                || !CanCloseCurrent(holder, batches, claims, requireCompletion: false))
            {
                return;
            }

            var watch = Stopwatch.StartNew();
            var wait = new SpinWait();
            try
            {
                foreach (var batch in batches)
                {
                    if (watch.Elapsed >= CloseDrainTimeoutForTests || !CanCloseCurrent(holder, batches, claims, requireCompletion: false))
                    {
                        return;
                    }

                    var status = batch.EnqueueCompletionMarker(batch.Context, deferUnknown: true);
                    if (status != CompositeFrameStatus.Success || !CanCloseCurrent(holder, batches, claims, requireCompletion: false))
                    {
                        return;
                    }

                    do
                    {
                        if (watch.Elapsed >= CloseDrainTimeoutForTests)
                        {
                            return;
                        }

                        status = batch.PollCompletion(batch.Context, deferUnknown: true);
                        if (!CanCloseCurrent(holder, batches, claims, requireCompletion: false)
                            || status is not (CompositeFrameStatus.Success or CompositeFrameStatus.Busy))
                        {
                            return;
                        }

                        if (status == CompositeFrameStatus.Success)
                        {
                            break;
                        }

                        wait.SpinOnce();
                    }
                    while (true);
                    // 期限は待機と新たな端点の受け付けに適用する。
                    // ネイティブの Draw と同様に、実際に得られたクエリーの完了は経過時間で無効にしない。
                    // この箇所から実行中の同期コールバックは中断できない。
                }
            }
            catch (Exception failure)
            {
                // 完了を確認できなかった参照はすべて元の終了処理に残し、そこで失敗理由も収集する。
                // 一部の処理が成功しても、一組全体の終了は確定しない。
                lock (gate)
                {
                    holder.Failures.Add(failure);
                }
            }
        }
        private bool CanCloseCurrent(Holder holder, PendingFrameUpdateBatch[] batches, FrameUpdateClaim[] claims, bool requireCompletion)
        {
            PreparedTransformFrameSet? set;
            FrameSetUpdatePublication? publication;
            FrameExecutionToken? token;
            lock (gate)
            {
                if (!IsRegistered(holder) || !holder.Closing || !holder.CleanupStarted || holder.Updating || holder.InFlight != 0 || holder.Readers.Count != 0
                    || holder.Failures.Count != 0 || holder.FailedPublications.Count != 0)
                {
                    return false;
                }

                set = holder.CurrentSet;
                publication = holder.Publication;
                token = holder.SetToken;
            }
            // 描画要求のネイティブ処理は、要求、ソースの順にロックを取得する。
            // CPU 側の受け付け終了後、ソースのロックの外で、確定後に戻らない終了状態を読む。
            if (set is null || publication is null || token is null || !set.IsPublished || !publication.IsFor(set)
                || publication.Frame != token.Frame || publication.Context != token.Context || set.Frame != token.Frame || set.Context != token.Context
                || requireCompletion && (!publication.IsEmpty && !publication.IsNormallyCompleted || batches.Any(batch => !batch.IsNormallyCompleted) || claims.Any(claim => !claim.IsNormallyCompleted)))
            {
                return false;
            }

            lock (gate)
            {
                return IsRegistered(holder) && holder.Closing && holder.CleanupStarted && !holder.Updating && holder.InFlight == 0 && holder.Readers.Count == 0
                    && ReferenceEquals(holder.CurrentSet, set) && ReferenceEquals(holder.Publication, publication) && ReferenceEquals(holder.SetToken, token)
                    && token.Frame.Root == holder.Handle.Root && token.Frame.Source == holder.Handle.Source && !token.IsFaulted && token.RetirementSucceeded == true
                    && holder.Failures.Count == 0 && holder.FailedPublications.Count == 0;
            }
        }
    }
}
