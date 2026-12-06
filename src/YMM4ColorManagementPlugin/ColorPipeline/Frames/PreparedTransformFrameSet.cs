using YMM4ColorManagementPlugin.ColorPipeline.Frames.Updates;
using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Frames
{
    /// <summary>ルートの読み書きの排他で、変更と発行を制御します。セットのロックは並行準備の調停だけに使います。
    /// プロバイダーのコールバックと所有者への操作は、セットのロックの外で行います。</summary>
    internal sealed class PreparedTransformFrameSet
    {
        internal const int MaximumOutputs = FrameUpdateBatch.MaximumOutputs;
        private readonly object gate = new();
        private readonly Dictionary<IFrameUse, OutputHold> outputs = new(ReferenceEqualityComparer.Instance);
        private bool sealedSet, published, revoked, abandoned;
        internal PreparedTransformFrameSet(FrameStamp frame, ExecutionContextStamp context)
        {
            if (!frame.IsValid || !context.IsValid)
            {
                throw new ArgumentException("Invalid root identity.");
            }

            Frame = frame;
            Context = context;
        }
        internal FrameStamp Frame
        {
            get;
        }
        internal ExecutionContextStamp Context
        {
            get;
        }
        internal bool IsEmpty
        {
            get
            {
                lock (gate)
                {
                    return outputs.Count == 0;
                }
            }
        }
        internal bool IsPublished
        {
            get
            {
                lock (gate)
                {
                    return published && !revoked && !abandoned;
                }
            }
        }
        internal bool Contains(IFrameUse use)
        {
            lock (gate)
            {
                return !revoked && !abandoned && outputs.ContainsKey(use);
            }
        }
        // ここから得られるのは借用の対応関係だけ。
        // ネイティブの利用側がグラフを評価・保持する前に、Presenter が既存ソースの読み取りか Draw 要求を取得する。
        internal ITransformOutputLease? BorrowPublished(IFrameUse use, ColorFrameInfo header)
        {
            lock (gate)
            {
                return published && !revoked && !abandoned && outputs.TryGetValue(use, out var hold)
                && FrameBorrow.Matches(header, hold.Info) ? hold.Lease : null;
            }
        }

        internal void Stage(ITransformOutputLease output)
        {
            ArgumentNullException.ThrowIfNull(output);
            var header = output.Info;
            var use = output.Use;
            var owner = Validate(header, use);
            if (use.State != FrameUseState.UpdateOpen)
            {
                throw new InvalidOperationException("Borrowed transform stage is closed.");
            }

            var retained = RetainedSharedFrameInput.Acquire(output, header, use);
            try
            {
                // 最後の状態照合より先に、所有する保持権を確定させる。
                // 照合後に StageManagedRetained がプロバイダーのプロパティーを読むと、借用が終了するおそれがある。
                var hold = new OutputHold((ITransformOutputLease)retained.Lease, owner, retained.Snapshot);
                if (use.State != FrameUseState.UpdateOpen)
                {
                    throw new InvalidOperationException("Borrowed transform stage closed during Retain.");
                }

                retained.TakeLease();
                StageHold(hold);
            }
            catch (Exception failure)
            {
                try
                {
                    retained.Dispose();
                }
                catch (Exception cleanup) { throw new AggregateException("Borrowed stage and retained cleanup failed.", failure, cleanup); }
                throw;
            }
            retained.Dispose();
        }

        /// <summary>受け付けた独立参照は成功時と失敗時の両方で引き取ります。追加の Retain は行いません。</summary>
        internal void StageManagedRetained(ITransformOutputLease output, IFrameUse exactUse)
        {
            ArgumentNullException.ThrowIfNull(output);
            var transferred = false;
            try
            {
                ArgumentNullException.ThrowIfNull(exactUse);
                if (!ReferenceEquals(output.Use, exactUse))
                {
                    throw new InvalidOperationException("Managed output lifetime changed.");
                }

                var header = output.Info;
                var owner = Validate(header, exactUse);
                if (!ReferenceEquals(output.Use, exactUse) || !FrameBorrow.Matches(header, output.Info))
                {
                    throw new InvalidOperationException("Managed output header changed during admission.");
                }

                var hold = new OutputHold(output, owner, header);
                transferred = true; // StageHold は拒否時も保持権を引き取る。
                StageHold(hold);
            }
            catch (Exception failure)
            {
                if (!transferred)
                {
                    try
                    {
                        output.Dispose();
                    }
                    catch (Exception cleanup) { throw new AggregateException("Managed stage and hold release failed.", failure, cleanup); }
                }

                throw;
            }
        }
        private IFrameUseOwner Validate(ColorFrameInfo header, IFrameUse use)
        {
            if (header.Frame != Frame || header.Context != Context || use.Frame != Frame || use.Context != Context
                || use is not IFrameUseOwner owner)
            {
                throw new InvalidOperationException("Output does not belong to the exact root frame/context owner.");
            }

            return owner;
        }
        private void StageHold(OutputHold? retained)
        {
            try
            {
                var use = retained!.Owner;
                bool overflow;
                lock (gate)
                {
                    if (sealedSet || revoked || abandoned)
                    {
                        throw new InvalidOperationException("Transform staging is closed.");
                    }

                    overflow = outputs.Count >= MaximumOutputs && !outputs.ContainsKey(use);
                    if (overflow)
                    {
                        sealedSet = true;
                    }
                    else if (outputs.TryAdd(use, retained))
                    {
                        retained = null;
                    }
                }
                if (overflow)
                {
                    Abandon();
                    throw new InvalidOperationException("Root exceeded its bounded transform output capacity.");
                }
            }
            catch (Exception failure)
            {
                try
                {
                    retained?.Dispose();
                }
                catch (Exception cleanup) { throw new AggregateException("Transform stage and hold release failed.", failure, cleanup); }
                throw;
            }
            retained?.Dispose(); // 同じ所有者が既に登録済みなら、ルート参照を増やさない。
        }

        internal RetainedSharedFrameInput RetainSharedInput(IFrameUse use, ColorFrameInfo exactHeader)
        {
            OutputHold hold;
            lock (gate)
            {
                hold = RequireInputOpen(use, exactHeader);
            }
            // セットのロック中はプロバイダーのプロパティー取得や Retain を呼ばない。
            if (use.State != FrameUseState.UpdateOpen)
            {
                throw new InvalidOperationException("Root input lifetime is closed.");
            }

            var retained = RetainedSharedFrameInput.Acquire(hold.Lease, hold.Info, use);
            try
            {
                lock (gate)
                {
                    if (!ReferenceEquals(RequireInputOpen(use, exactHeader), hold))
                    {
                        throw new InvalidOperationException("Root input stage replaced.");
                    }
                }

                if (use.State != FrameUseState.UpdateOpen)
                {
                    throw new InvalidOperationException("Root input lifetime closed during Retain.");
                }

                return retained;
            }
            catch (Exception failure)
            {
                try
                {
                    retained.Dispose();
                }
                catch (Exception cleanup) { throw new AggregateException("Root input final check and cleanup failed.", failure, cleanup); }
                throw;
            }
        }
        private OutputHold RequireInputOpen(IFrameUse use, ColorFrameInfo header)
        {
            if (sealedSet || revoked || abandoned || !outputs.TryGetValue(use, out var hold)
                || !FrameBorrow.Matches(header, hold.Info))
            {
                throw new InvalidOperationException("Root input exact stage is not open.");
            }

            return hold;
        }
        internal void RequireCurrentInputHeader(IFrameUse use, ColorFrameInfo header)
        {
            lock (gate)
            {
                RequireInputOpen(use, header);
            }

            if (use.State != FrameUseState.UpdateOpen)
            {
                throw new InvalidOperationException("Root input lifetime is closed.");
            }
        }

        /// <summary>発行経路は、途中で失敗しても所有済みの試行記録を返します。
        /// ソース側の保持元は、ファクトリーの呼び出しから CPU 処理終了までその記録を保持する必要があります。</summary>
        internal FrameSetUpdatePublication PreparePublication()
        {
            OutputHold[] snapshot;
            lock (gate)
            {
                if (sealedSet || revoked || abandoned)
                {
                    throw new InvalidOperationException("Transform publication is closed.");
                }

                snapshot = outputs.Values.ToArray();
                sealedSet = true;
            }
            var publication = new FrameSetUpdatePublication(this, snapshot.Select(value => (value.Lease, value.Owner, value.Info)).ToArray());
            try
            {
                publication.AcquireAndPublish();
                lock (gate)
                {
                    if (abandoned || revoked)
                    {
                        throw new InvalidOperationException("Transform publication closed.");
                    }

                    published = true;
                }
            }
            catch (Exception failure)
            {
                publication.Fail(failure);
                try
                {
                    Abandon();
                }
                catch (Exception cleanup) { publication.Fail(cleanup); }
            }
            return publication;
        }

        /// <summary>発行前に Update の論理的な保持権をすべて取得します。
        /// 返す保持権はルートの保留キューが所有します。GPU 完了は別に確認します。</summary>
        internal IFrameUpdateHold[] Seal()
        {
            OutputHold[] snapshot;
            lock (gate)
            {
                if (sealedSet || revoked || abandoned)
                {
                    throw new InvalidOperationException("Transform publication is closed.");
                }

                snapshot = outputs.Values.ToArray();
                sealedSet = true;
            }
            var holds = new IFrameUpdateHold[snapshot.Length];
            try
            {
                for (var i = 0; i < snapshot.Length; i++)
                {
                    if (!snapshot[i].Owner.TryHoldUpdate(Frame, Context, out var acquired) || acquired is null)
                    {
                        throw new InvalidOperationException("Transform update hold unavailable.");
                    }

                    holds[i] = acquired;
                }
                foreach (var output in snapshot)
                {
                    output.Owner.Publish();
                }

                lock (gate)
                {
                    if (abandoned || revoked)
                    {
                        throw new InvalidOperationException("Transform publication closed.");
                    }

                    published = true;
                }
                return holds;
            }
            catch (Exception failure)
            {
                var errors = new List<Exception> { failure };
                Try(Abandon, errors);
                foreach (var hold in holds)
                {
                    if (hold is not null)
                    {
                        Try(hold.Dispose, errors);
                    }
                }

                throw new AggregateException("Transform publication failed; staged work quarantined.", errors);
            }
        }
        internal IFrameReadTicket[] BeginDraw(FrameStamp exactFrame, ExecutionContextStamp exactContext)
        {
            var snapshot = ReadOutputs(exactFrame, exactContext);
            var tickets = new List<IFrameReadTicket>();
            try
            {
                AcquireReadTickets(snapshot, tickets.Add);
                return tickets.ToArray();
            }
            catch (Exception failure)
            {
                var errors = new List<Exception> { failure };
                foreach (var ticket in tickets)
                {
                    Try(ticket.Dispose, errors);
                }

                throw new AggregateException("Transform evaluation admission failed.", errors);
            }
        }
        // チケットは検証前にソース保持元が引き取る。
        // 取得途中や後片付けで失敗しても、CPU 処理の終了を管理する所有者が残る。
        internal void AcquireReadTickets(FrameStamp exactFrame, ExecutionContextStamp exactContext, Action<IFrameReadTicket> adopt)
            => AcquireReadTickets(ReadOutputs(exactFrame, exactContext), adopt);
        private OutputHold[] ReadOutputs(FrameStamp exactFrame, ExecutionContextStamp exactContext)
        {
            lock (gate)
            {
                if (!published || revoked || abandoned || exactFrame != Frame || exactContext != Context)
                {
                    throw new InvalidOperationException("Transform frame unavailable for this evaluation.");
                }

                return outputs.Values.ToArray();
            }
        }
        private void AcquireReadTickets(OutputHold[] snapshot, Action<IFrameReadTicket> adopt)
        {
            var tickets = new IFrameReadTicket[snapshot.Length];
            for (var i = 0; i < snapshot.Length; i++)
            {
                IFrameReadTicket? acquired = null;
                bool accepted;
                try
                {
                    accepted = snapshot[i].Owner.TryBeginRead(Frame, Context, out acquired);
                }
                catch { if (acquired is not null) { adopt(acquired); } throw; }
                if (acquired is not null)
                {
                    tickets[i] = acquired;
                    adopt(acquired);
                }
                if (!accepted || acquired is null)
                {
                    throw new InvalidOperationException("Transform evaluation unavailable.");
                }
            }
            for (var i = 0; i < tickets.Length; i++)
            {
                if (tickets[i].Frame != Frame || tickets[i].Context != Context || !snapshot[i].Owner.IsReadTicketOpen(tickets[i]))
                {
                    throw new InvalidOperationException("Transform exact read ticket changed during acquisition.");
                }
            }
        }
        internal FrameDrawBatch CaptureDraw(IColorFrame borrowedRoot, IReadOnlyList<IFrameReadTicket> tickets, IFrameDrawReadAuthority authority, bool selectedItem = false)
        {
            var snapshot = ReadOutputs(Frame, Context);
            var fixedTickets = tickets.ToArray();
            if (fixedTickets.Length != snapshot.Length)
            {
                throw new InvalidOperationException("Draw ticket collection differs from its root set.");
            }

            var batch = FrameDrawBatch.Capture(Frame, Context, borrowedRoot, snapshot.Select((value, index) => (value.Lease, fixedTickets[index])).ToArray(), authority, selectedItem);
            for (var i = 0; i < snapshot.Length; i++)
            {
                if (!ReferenceEquals(batch.Outputs[i].Owner, snapshot[i].Owner) || !FrameBorrow.Matches(batch.Outputs[i].Info, snapshot[i].Info))
                {
                    throw new InvalidOperationException("Draw output differs from its cached stage.");
                }
            }

            return batch;
        }
        internal FrameSetUpdateCleanup? PrepareUnpublishedCleanup()
        {
            OutputHold[] snapshot;
            lock (gate)
            {
                if (sealedSet || published || revoked || abandoned)
                {
                    return null;
                }

                snapshot = outputs.Values.ToArray();
                sealedSet = true;
            }
            // 状態の取得はセットのロックの外で行う。
            // 完了不明の出力は隔離と引き渡しの対象に残す。後からキューが完了しても所有者を復帰させない。
            if (snapshot.Any(o => o.Owner.State == FrameUseState.Abandoned))
            {
                return null;
            }

            return new(this, snapshot.Select(o => (o.Lease, o.Owner, o.Info)).ToArray());
        }
        internal bool IsUnpublishedCleanupOpen
        {
            get
            {
                lock (gate)
                {
                    return sealedSet && !published && !revoked && !abandoned;
                }
            }
        }
        internal bool IsNormallyRevoked
        {
            get
            {
                lock (gate)
                {
                    return revoked && !abandoned && outputs.Count == 0;
                }
            }
        }
        internal void RevokeAndDispose(bool queueCompletionProven = false)
        {
            OutputHold[] snapshot;
            bool unknown;
            lock (gate)
            {
                if (revoked)
                {
                    return;
                }

                snapshot = outputs.Values.ToArray();
                unknown = !published && !queueCompletionProven;
                revoked = true;
            }
            var errors = new List<Exception>();
            if (unknown)
            {
                Try(Abandon, errors);
            }

            foreach (var output in snapshot)
            {
                Try(output.Owner.Revoke, errors);
            }

            if (errors.Count != 0)
            {
                Try(Abandon, errors);
            }

            foreach (var output in snapshot)
            {
                Try(output.Dispose, errors);
            }

            lock (gate)
            {
                outputs.Clear();
            }

            if (errors.Count != 0)
            {
                throw new AggregateException("Transform revocation failed.", errors);
            }
        }
        internal void Abandon()
        {
            OutputHold[] snapshot;
            lock (gate)
            {
                if (abandoned)
                {
                    return;
                }

                snapshot = outputs.Values.ToArray();
                abandoned = true;
            }
            var errors = new List<Exception>();
            foreach (var output in snapshot)
            {
                Try(() => output.Lease.Abandon(CompletionUnknownReason.CompletionUnknown), errors);
            }

            if (errors.Count != 0)
            {
                throw new AggregateException("Transform quarantine handoff failed.", errors);
            }
        }
        private static void Try(Action action, List<Exception> errors)
        {
            try
            {
                action();
            }
            catch (Exception failure) { errors.Add(failure); }
        }
        private sealed class OutputHold(ITransformOutputLease lease, IFrameUseOwner owner, ColorFrameInfo header) : IDisposable
        {
            internal ITransformOutputLease Lease { get; } = lease;
            internal IFrameUseOwner Owner { get; } = owner;
            internal ColorFrameInfo Info { get; } = header;
            public void Dispose() => Lease.Dispose();
        }
    }
}
