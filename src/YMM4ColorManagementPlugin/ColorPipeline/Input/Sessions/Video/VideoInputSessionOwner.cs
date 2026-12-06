using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Input.Sessions.Video
{
    /// <summary>合成が所有する動画セッション表を一つにまとめ、終了結果を報告します。
    /// ネイティブのアイテムとソースの対応は中核が保持し、セッションには処理に必要な値だけを渡します。</summary>
    internal sealed class VideoInputSessionOwner
    {
        private static readonly object retentionGate = new(); private static readonly HashSet<VideoInputSessionOwner> retained = [];
        private readonly object gate = new();
        private readonly Dictionary<HostObjectId, (string Key, VideoInputSession Session)> sessions = [];
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<Exception> failures = [];
        private bool closing;
        internal Task Completion => completion.Task;
        internal VideoInputSession Open(HostObjectId source, string key, BindingStamp binding, VideoInputSourceSignal signal,
            Func<VideoInputResolutionSnapshot> resolution, Func<bool> current, Action disconnect)
        {
            var session = new VideoInputSession(source, key, binding, signal, resolution, current, disconnect);
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closing, this);
                if (sessions.ContainsKey(source))
                {
                    throw new InvalidOperationException("Actual video source already has a session.");
                }

                sessions.Add(source, (key, session));
                return session;
            }
        }
        internal VideoInputSession Require(HostObjectId source, string key)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closing, this);
                if (!sessions.TryGetValue(source, out var found) || found.Key != key)
                {
                    throw new VideoInputResolutionSnapshotStaleException();
                }

                return found.Session;
            }
        }
        internal Task CloseSource(HostObjectId source, string key, string reason)
        {
            VideoInputSession? session;
            lock (gate)
            {
                session = sessions.TryGetValue(source, out var found) && found.Key == key ? found.Session : null;
            }

            if (session is null)
            {
                return Task.CompletedTask;
            }

            var errors = new List<Exception>();
            try
            {
                session.BeginSourceTeardown(reason);
            }
            catch (Exception error) { errors.Add(error); }
            try
            {
                session.Dispose();
            }
            catch (Exception error) { errors.Add(error); }
            return RemoveAfter(source, key, session, errors);
        }
        private async Task RemoveAfter(HostObjectId source, string key, VideoInputSession session, List<Exception> errors)
        {
            try
            {
                await session.Completion.ConfigureAwait(false);
            }
            catch (Exception error) { errors.Add(error); }
            if (errors.Count != 0)
            {
                lock (gate)
                {
                    failures.AddRange(errors);
                }

                lock (retentionGate)
                {
                    retained.Add(this);
                }

                throw new AggregateException("Video source terminal failed.", errors);
            }
            lock (gate)
            {
                if (sessions.TryGetValue(source, out var found) && found.Key == key && ReferenceEquals(found.Session, session))
                {
                    sessions.Remove(source);
                }
            }
        }
        internal Task Close()
        {
            KeyValuePair<HostObjectId, (string Key, VideoInputSession Session)>[] snapshot;
            lock (gate)
            {
                if (closing)
                {
                    return Completion;
                }

                closing = true;
                snapshot = sessions.ToArray();
            }
            lock (retentionGate)
            {
                retained.Add(this);
            }

            _ = CloseAll(snapshot);
            return Completion;
        }
        private async Task CloseAll(KeyValuePair<HostObjectId, (string Key, VideoInputSession Session)>[] snapshot)
        {
            var proofs = snapshot.Select(pair => CloseSource(pair.Key, pair.Value.Key, "video-owner-closed")).ToArray();
            try
            {
                await Task.WhenAll(proofs).ConfigureAwait(false);
            }
            catch {/* CloseSource は終了タスクが失敗を返す前に、所有者へ原因を記録する。 */}
            Exception[] errors;
            lock (gate)
            {
                errors = failures.ToArray();
            }

            if (errors.Length != 0)
            {
                completion.TrySetException(new AggregateException("Video session owner closure failed.", errors));
                return;
            }
            lock (retentionGate)
            {
                retained.Remove(this);
            }

            completion.TrySetResult();
        }
    }
}
