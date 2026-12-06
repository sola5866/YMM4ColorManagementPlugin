using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Transforms.Execution
{
    // API ホストは使用待ちのセッションとキャッシュから外したセッションを含め、受け付けたすべてのセッションを所有する。
    // 予約は生成、実行、通常のキャッシュ解放のいずれも終了まで保護する。
    // 終了タスクは入力から出力への引き渡しの証拠には使わない。
    internal sealed class PreparedTransformSessionTerminalOwner
    {
        private readonly object gate = new();
        private readonly Dictionary<IPreparedTransformSessionTerminal, Record> records = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<CacheRegistration> caches = [];
        private readonly List<(object Resource, Exception Failure)> failures = [];
        private readonly TaskCompletionSource creationDrain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int creations;
        private bool closed, started;

        internal Creation EnterCreation() => EnterOperation();
        internal Creation EnterOperation()
        {
            if (!TryEnterOperation(out var operation))
            {
                throw new ObjectDisposedException(GetType().Name);
            }

            return operation!;
        }

        internal bool TryEnterOperation(out Creation? operation)
        {
            lock (gate)
            {
                operation = null;
                if (closed)
                {
                    return false;
                }

                creations++;
                operation = new(this);
                return true;
            }
        }

        internal void CloseAdmission()
        {
            lock (gate)
            {
                closed = true;
                if (creations == 0)
                {
                    creationDrain.TrySetResult();
                }
            }
        }

        internal Task BeginTerminal()
        {
            lock (gate)
            {
                if (started)
                {
                    return completion.Task;
                }

                started = true;
            }
            CloseAdmission();
            _ = CompleteAsync();
            return completion.Task;
        }

        private async Task CompleteAsync()
        {
            try
            {
                await creationDrain.Task.ConfigureAwait(false);
                CacheRegistration[] cacheSnapshot;
                lock (gate)
                {
                    cacheSnapshot = caches.ToArray();
                }

                foreach (var cache in cacheSnapshot)
                {
                    cache.RunTerminal();
                }

                Record[] snapshot;
                lock (gate)
                {
                    snapshot = records.Values.ToArray();
                }
                // 独立したすべてのプロバイダーへ終了を依頼してから、各完了を待つ。
                foreach (var record in snapshot)
                {
                    if (record.Failure is not null || record.Proof.IsCompletedSuccessfully)
                    {
                        continue;
                    }

                    try
                    {
                        record.Terminal!.BeginTerminal();
                    }
                    catch (Exception error) { record.Failure = error; }
                }
                var waits = snapshot.Select(WaitForRecordAsync).ToArray();
                var all = Task.WhenAll(waits);
                List<Exception> errors = [];
                try
                {
                    await all.ConfigureAwait(false);
                }
                catch (Exception error) { errors.AddRange(all.Exception?.InnerExceptions.AsEnumerable() ?? [error]); }
                lock (gate)
                {
                    errors.AddRange(failures.Select(static entry => entry.Failure));
                }

                if (errors.Count != 0)
                {
                    throw new AggregateException("Session/cache terminal completion failed.", errors);
                }

                completion.TrySetResult();
            }
            catch (Exception error) { completion.TrySetException(error); }
        }

        private async Task WaitForRecordAsync(Record record)
        {
            // BeginTerminal が例外を投げた場合も、終了処理を開始済みの可能性がある。
            // 中核へ失敗を返す前に、取得済みの終了タスクの結果が確定するまで待つ。
            Exception? failure = record.Failure;
            try
            {
                await record.Proof.ConfigureAwait(false);
            }
            catch (Exception error) { failure = failure is null ? error : new AggregateException(failure, error); }
            if (failure is not null)
            {
                throw failure;
            }

            lock (gate)
            {
                records.Remove(record.Session);
            }
        }

        private void Track(Creation creation, IPreparedTransformSessionTerminal session)
        {
            ArgumentNullException.ThrowIfNull(session);
            Record record;
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(creation.Released, creation);
                if (records.ContainsKey(session))
                {
                    return;
                }

                record = new(session);
                records.Add(session, record); // プロバイダーのプロパティーを読む前にセッションを保持する。
                creations++; // プロパティーの取得が済む前に、並行する予約の破棄が終了処理を進めないようにする。
            }
            try
            {
                record.Terminal = session as IPreparedTransformSessionTerminal
                    ?? throw new InvalidOperationException("Prepared session has no terminal capability.");
                record.Proof = record.Terminal.TerminalCompletion
                    ?? throw new InvalidOperationException("Prepared session has no terminal completion.");
                _ = ObserveNormalCompletionAsync(record);
            }
            catch (Exception error) { record.Failure = error; record.Proof = Task.FromException(error); }
            finally
            {
                lock (gate)
                {
                    ExitCreation();
                }
            }
        }

        private async Task ObserveNormalCompletionAsync(Record record)
        {
            try
            {
                await record.Proof.ConfigureAwait(false);
            }
            catch { return; } // 失敗したセッションは中核が所有し続ける。
            lock (gate)
            {
                if (!started)
                {
                    records.Remove(record.Session);
                }
            }
        }

        private void ExitCreation()
        {
            creations--;
            if (closed && creations == 0)
            {
                creationDrain.TrySetResult();
            }
        }

        internal int RetainedCount
        {
            get
            {
                lock (gate)
                {
                    return records.Count;
                }
            }
        }
        internal int FailedResourceCount
        {
            get
            {
                lock (gate)
                {
                    return failures.Count;
                }
            }
        }
        internal int CacheCount
        {
            get
            {
                lock (gate)
                {
                    return caches.Count;
                }
            }
        }

        internal sealed class Creation(PreparedTransformSessionTerminalOwner owner) : IDisposable
        {
            internal bool Released;
            internal void Track(IPreparedTransformSessionTerminal session) => owner.Track(this, session);
            internal CacheRegistration RegisterCache(Action cleanup)
            {
                ArgumentNullException.ThrowIfNull(cleanup);
                lock (owner.gate)
                {
                    ObjectDisposedException.ThrowIf(Released, this);
                    var registration = new CacheRegistration(owner, cleanup);
                    owner.caches.Add(registration);
                    return registration;
                }
            }
            public void Dispose()
            {
                lock (owner.gate)
                {
                    if (Released)
                    {
                        return;
                    }

                    Released = true;
                    owner.ExitCreation();
                }
            }
        }

        // キャッシュは、失敗した部品を個別にここへ移してから自身の参照を外す。
        // コールバックで予期しない失敗があった場合は、キャッシュ全体を保持する。
        internal sealed class CacheRegistration(PreparedTransformSessionTerminalOwner owner, Action cleanup) : IDisposable
        {
            private Action? callback = cleanup;
            private bool running, completed;
            internal void RecordFailure(object resource, Exception error)
            {
                ArgumentNullException.ThrowIfNull(resource);
                ArgumentNullException.ThrowIfNull(error);
                lock (owner.gate)
                {
                    ObjectDisposedException.ThrowIf(completed, this);
                    owner.failures.Add((resource, error));
                }
            }
            internal void RunTerminal()
            {
                Action? accepted;
                lock (owner.gate)
                {
                    if (completed || running)
                    {
                        return;
                    }

                    running = true;
                    accepted = callback;
                }
                try
                {
                    accepted!();
                    Dispose();
                }
                catch (Exception error)
                {
                    // コールバックが自身を登録解除した後に例外を投げた場合も、取得済みのコールバックを保持する。
                    // 実行に失敗した対象が、安全に返却できない資源を保持している可能性がある。
                    lock (owner.gate)
                    {
                        owner.failures.Add((accepted!, error));
                    }
                }
            }
            public void Dispose()
            {
                lock (owner.gate)
                {
                    if (completed)
                    {
                        return;
                    }

                    completed = true;
                    callback = null;
                    owner.caches.Remove(this);
                }
            }
        }

        private sealed class Record(IPreparedTransformSessionTerminal session)
        {
            internal readonly IPreparedTransformSessionTerminal Session = session;
            internal IPreparedTransformSessionTerminal? Terminal;
            internal Task Proof = Task.CompletedTask;
            internal Exception? Failure;
        }
    }
}
