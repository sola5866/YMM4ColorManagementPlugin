using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Input.Sessions.Video
{
    internal sealed partial class VideoInputSession
    {
        private static long nextSourceGeneration;
        private readonly long sourceGeneration = Interlocked.Increment(ref nextSourceGeneration);
        private long nextSourceSequence;
        private SourceUpdate? sourceUpdate;
        // ソース更新ごとに入力色の解決結果を固定し、発行元スレッドにひも付く更新へフレーム識別子を割り当てる。
        internal SourceUpdate BeginSourceUpdate(ExecutionContextStamp context, TimeSpan position, bool allowConsumerOrderedGpuInput = false)
        {
            if (!context.IsValid)
            {
                throw new InvalidOperationException("Native source session and issued context required.");
            }

            var generation = Enter();
            try
            {
                var snapshot = Observe(generation);
                if (snapshot.Request.ExecutionDomain is not (SourceExecutionDomain.Preview or SourceExecutionDomain.Export))
                {
                    throw new VideoInputResolutionSnapshotStaleException();
                }

                lock (gate)
                {
                    if (closed || faulted || epoch != generation || sourceUpdate is not null || pending is not null)
                    {
                        throw new VideoInputResolutionSnapshotStaleException();
                    }

                    var frame = new FrameStamp(SourceToken, SourceToken, ExecutionDomain.Input, sourceGeneration, checked(++nextSourceSequence), position);
                    sourceUpdate = new(this, frame, context, snapshot, generation, allowConsumerOrderedGpuInput);
                    return sourceUpdate;
                }
            }
            catch (Exception error)
            {
                try
                {
                    Exit();
                }
                catch (Exception cleanup) { throw new AggregateException(error, cleanup); }
                throw;
            }
        }
        private void RequireIssuedUpdate(ColorFrameInfo header, VideoInputResolutionSnapshot snapshot, SourceUpdate? expected = null)
        {
            SourceUpdate? update;
            lock (gate)
            {
                update = sourceUpdate;
            }

            if (update is null || expected is not null && !ReferenceEquals(expected, update) || !update.IsCurrent ||
                header.Frame != update.Context.Frame || header.Context != update.Context.Context || header.Binding != binding || !Matches(update.Context.Resolution, snapshot))
            {
                throw new VideoInputResolutionSnapshotStaleException();
            }
        }
        internal sealed class SourceUpdate : IDisposable
        {
            private readonly VideoInputSession owner;
            private readonly long epoch;
            private readonly int thread = Environment.CurrentManagedThreadId;
            private int closed;
            internal VideoFileSourceUpdateContext Context
            {
                get;
            }
            internal SourceUpdate(VideoInputSession owner, FrameStamp frame, ExecutionContextStamp native, VideoInputResolutionSnapshot snapshot,
                long epoch, bool allowConsumerOrderedGpuInput)
            {
                this.owner = owner;
                this.epoch = epoch;
                Context = new(frame, native, owner.binding, snapshot, () => IsCurrent, new YMM4ColorManagementPlugin.ColorPipeline.Frames.Use.FrameUseFactory(),
                (info, source) => owner.ValidateAcceptedColor(info, source, snapshot), allowConsumerOrderedGpuInput);
            }
            internal bool IsCurrent
            {
                get
                {
                    if (Volatile.Read(ref closed) != 0 || thread != Environment.CurrentManagedThreadId || !owner.bindingCurrent())
                    {
                        return false;
                    }

                    try
                    {
                        if (!Matches(Context.Resolution, owner.Observe(epoch)))
                        {
                            return false;
                        }
                    }
                    catch (VideoInputResolutionSnapshotStaleException) { return false; }
                    lock (owner.gate)
                    {
                        return !owner.closed && !owner.faulted && owner.epoch == epoch && ReferenceEquals(owner.sourceUpdate, this);
                    }
                }
            }
            public void Dispose()
            {
                if (thread != Environment.CurrentManagedThreadId)
                {
                    throw new InvalidOperationException("Source Update must return on its issuing thread.");
                }

                if (Interlocked.Exchange(ref closed, 1) != 0)
                {
                    return;
                }

                Transaction? pending;
                lock (owner.gate)
                {
                    if (!ReferenceEquals(owner.sourceUpdate, this))
                    {
                        throw new InvalidOperationException("Source Update stack changed.");
                    }

                    pending = owner.pending;
                    owner.sourceUpdate = null;
                }
                var errors = new List<Exception>();
                // 更新中に確定されなかった出力は中止し、中止に失敗した場合もセッションの受付枠を返す。
                try
                {
                    pending?.Abort("source-update-ended");
                }
                catch (Exception error) { errors.Add(error); }
                try
                {
                    owner.Exit();
                }
                catch (Exception error) { errors.Add(error); }
                if (errors.Count == 1)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(errors[0]).Throw();
                }

                if (errors.Count > 1)
                {
                    throw new AggregateException("Source Update return failed.", errors);
                }
            }
        }
    }
}
