using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
namespace YMM4ColorManagementPlugin.PluginApi.Bindings.Effects
{
    /// <summary>オプションのスコープ管理です。機能の処理器ごとに所有し、プロセス全体に登録しません。
    /// 機能は標準のネイティブ Update が済んでから Complete を呼び、ネイティブの結果を自分で保持します。</summary>
    internal sealed class ManagedEffectUpdateGate
    {
        private readonly object gate = new();
        private ManagedEffectUpdateScope? current;
        private bool beginning;

        public ManagedEffectUpdateScope Begin(IManagedEffectTransaction transaction)
        {
            ArgumentNullException.ThrowIfNull(transaction);
            lock (gate)
            {
                if (beginning || current is not null)
                {
                    throw new InvalidOperationException("Managed effect update reentry.");
                }

                beginning = true;
            }
            try
            {
                transaction.Cancellation.ThrowIfCancellationRequested();
                if (!transaction.IsCurrent || !transaction.Frame.IsValid || !transaction.Effect.IsValid || !transaction.Context.IsValid ||
                    transaction.Effect.HostGeneration != transaction.Frame.Root.HostGeneration)
                {
                    throw new InvalidOperationException("Stale managed effect transaction.");
                }

                var scope = new ManagedEffectUpdateScope(this, transaction);
                lock (gate)
                {
                    current = scope;
                }
                return scope;
            }
            finally { lock (gate) { beginning = false; } }
        }
        internal void End(ManagedEffectUpdateScope scope)
        {
            lock (gate)
            {
                if (ReferenceEquals(current, scope))
                {
                    current = null;
                }
            }
        }
    }

    internal sealed class ManagedEffectUpdateScope : IManagedEffectUpdateScope
    {
        private readonly object gate = new();
        private readonly ManagedEffectUpdateGate owner;
        private readonly IManagedEffectTransaction transaction;
        private readonly IColorFrame input;
        private ManagedEffectResult? candidate;
        private bool completed, completing, taken, taking, disposed;
        internal ManagedEffectUpdateScope(ManagedEffectUpdateGate owner, IManagedEffectTransaction transaction)
        {
            this.owner = owner;
            this.transaction = transaction;
            input = FrameBorrow.RetainExact(transaction.Input);
            try
            {
                Validate();
                if (input.Info.Frame != transaction.Frame || input.Info.Context != transaction.Context)
                {
                    throw new InvalidOperationException("Input does not match the exact transaction.");
                }
            }
            catch (Exception original)
            {
                try
                {
                    input.Dispose();
                }
                catch (Exception cleanup) { throw new AggregateException(original, cleanup); }
                throw;
            }
        }
        /// <summary>失敗した場合も含め、渡された候補の所有権を引き取ります。Complete は一度だけ呼び出せます。</summary>
        public void Complete(ManagedEffectResult result)
        {
            ArgumentNullException.ThrowIfNull(result);
            try
            {
                lock (gate)
                {
                    if (disposed || completing || taking || completed || taken)
                    {
                        throw new InvalidOperationException("Managed effect update already completed or reentered.");
                    }

                    completing = true;
                    try
                    {
                        Validate();
                        var header = result.Output.Info;
                        if (header.Frame != transaction.Frame || header.Context != transaction.Context ||
                        header.Effect != transaction.Effect ||
                        result.DrawResult.HostGeneration != transaction.Effect.HostGeneration ||
                        result.DrawResult.OperationGeneration != transaction.Effect.OperationGeneration ||
                        transaction.DrawResult.IsValid && result.DrawResult != transaction.DrawResult)
                        {
                            throw new InvalidOperationException("Candidate does not match the exact transaction.");
                        }

                        Validate();
                        candidate = result;
                        completed = true;
                    }
                    finally { completing = false; }
                }
            }
            catch (Exception original)
            {
                try
                {
                    result.Dispose();
                }
                catch (Exception cleanup) { throw new AggregateException(original, cleanup); }
                throw;
            }
        }
        public ManagedEffectResult TakeResult()
        {
            lock (gate)
            {
                if (completing || taking || !completed || taken || candidate is null)
                {
                    throw new InvalidOperationException("No untaken managed effect result or reentry.");
                }

                taking = true;
                try
                {
                    Validate();
                    taken = true;
                    var result = candidate;
                    candidate = null;
                    return result!;
                }
                finally { taking = false; }
            }
        }
        private void Validate()
        {
            if (disposed)
            {
                throw new ObjectDisposedException(nameof(ManagedEffectUpdateScope));
            }

            transaction.Cancellation.ThrowIfCancellationRequested();
            var isCurrent = transaction.IsCurrent;
            if (disposed)
            {
                throw new ObjectDisposedException(nameof(ManagedEffectUpdateScope));
            }

            transaction.Cancellation.ThrowIfCancellationRequested();
            if (!isCurrent)
            {
                throw new InvalidOperationException("Stale managed effect transaction.");
            }
        }
        public void Dispose()
        {
            ManagedEffectResult? pending;
            lock (gate)
            {
                if (disposed)
                {
                    return;
                }

                disposed = true;
                pending = candidate;
                candidate = null;
            }
            Exception? failure = null;
            try
            {
                pending?.Dispose();
            }
            catch (Exception error) { failure = error; }
            try
            {
                input.Dispose();
            }
            catch (Exception error) { failure = failure is null ? error : new AggregateException(failure, error); }
            finally { owner.End(this); }
            if (failure is not null)
            {
                throw failure;
            }
        }
    }
}
