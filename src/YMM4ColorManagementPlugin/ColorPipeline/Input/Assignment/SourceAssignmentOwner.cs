using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Input.Assignment
{
    /// <summary>合成処理が所有する一つのアイテム表です。ネイティブの識別情報は中核が観測し、不変の値として渡します。
    /// アイテム本体は保持せず、ファイルパスによる照合やネイティブの検索も行いません。</summary>
    internal sealed class SourceAssignmentOwner : IDisposable
    {
        private sealed class Entry(SourceColorAssignment assignment)
        {
            internal SourceColorAssignment Assignment { get; private set; } = assignment;
            internal Lazy<string> LegacyFingerprint { get; private set; } = new(assignment.CreateLegacyFingerprint);
            internal readonly Dictionary<HostObjectId, (string Session, long Publication, long Update, ItemSourceColorStatus? Status, long Order,
                VideoInputResolutionSnapshot? Snapshot)> Sources = [];
            internal Refresh? Pending;

            internal void ReplaceAssignment(SourceColorAssignment value)
            {
                LegacyFingerprint = new(value.CreateLegacyFingerprint);
                Assignment = value;
                Pending = null;
            }
        }
        internal sealed record Refresh(long Sequence, long ScheduledUpdate, long DispatchedUpdate, HostObjectId Source, string Session, string Presentation,
            long BaselinePublication, long AssignmentGeneration, string AssignmentFingerprint, ItemSourceColorRefreshState State, string Reason);
        private readonly object gate = new();
        private readonly long generation;
        private readonly Dictionary<HostObjectId, Entry> entries = [];
        private long nextSequence;
        private long nextStatusOrder;
        private bool closed;
        internal SourceAssignmentOwner(long generation)
        {
            if (generation <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(generation));
            }

            this.generation = generation;
        }
        private void Validate(HostObjectId id)
        {
            if (!id.IsValid || id.HostGeneration != generation)
            {
                throw new ArgumentException("Foreign input identity.");
            }
        }
        // 入力色の割り当てが変わった時点で、パイプラインが新しい観測世代を発行する。
        internal void ObserveAssignment(HostObjectId item, SourceColorAssignment observed)
        {
            Validate(item);
            ArgumentNullException.ThrowIfNull(observed);
            if (!InputColorAssignmentContract.IsValid(observed.Mode, observed.Primaries, observed.Transfer, observed.Matrix, observed.Range, observed.Generation))
            {
                throw new ArgumentException("The source color assignment is invalid.", nameof(observed));
            }

            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                if (!entries.TryGetValue(item, out var entry))
                {
                    entries.Add(item, new(observed with
                    {
                        Generation = 1
                    }));
                    return;
                }
                if ((observed with
                {
                    Generation = entry.Assignment.Generation
                }) == entry.Assignment)
                {
                    return;
                }

                entry.ReplaceAssignment(observed with
                {
                    Generation = checked(entry.Assignment.Generation + 1)
                });
            }
        }
        internal void AttachSource(HostObjectId item, HostObjectId source, string session)
        {
            Validate(item);
            Validate(source);
            ArgumentException.ThrowIfNullOrWhiteSpace(session);
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                if (entries.Any(pair => pair.Key != item && pair.Value.Sources.ContainsKey(source)))
                {
                    throw new InvalidOperationException("Source already belongs to another item.");
                }

                var entry = entries.TryGetValue(item, out var found) ? found : throw new InvalidOperationException("Item assignment absent.");
                if (entry.Sources.TryGetValue(source, out var previous) && previous.Session == session)
                {
                    return;
                }

                entry.Sources[source] = (session, 0, 0, null, 0, null);
                entry.Pending = null;
            }
        }
        internal VideoInputResolutionSnapshot Capture(HostObjectId item, HostObjectId source, string session, string presentation, SourceExecutionDomain domain)
        {
            Validate(item);
            Validate(source);
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                var entry = RequireSource(item, source, session);
                var observed = entry.Sources[source];
                if (observed.Snapshot is { } cached
                    && cached.Request.AssignmentGeneration == entry.Assignment.Generation
                    && cached.Request.PresentationKey == presentation && cached.Request.ExecutionDomain == domain)
                {
                    return cached;
                }

                var request = entry.Assignment.CreateRequest(session, presentation, domain, entry.LegacyFingerprint);
                var snapshot = new VideoInputResolutionSnapshot
                {
                    SnapshotId = FormattableString.Invariant($"assignment:{item.LocalId}:{source.LocalId}:{request.AssignmentGeneration}:{session}/source-rgb-v1"),
                    Request = request,
                };
                observed.Snapshot = snapshot;
                entry.Sources[source] = observed;
                return snapshot;
            }
        }
        private Entry RequireSource(HostObjectId item, HostObjectId source, string session)
        {
            if (!entries.TryGetValue(item, out var entry) || !entry.Sources.TryGetValue(source, out var observed) || observed.Session != session)
            {
                throw new InvalidOperationException("Source session is stale or unassociated.");
            }

            return entry;
        }
        internal Refresh BeginRefresh(HostObjectId item, long assignmentGeneration, string fingerprint, long update)
        {
            Validate(item);
            if (update < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(update));
            }

            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                var entry = entries.TryGetValue(item, out var found) ? found : throw new InvalidOperationException("Item absent.");
                if (entry.Assignment.Generation != assignmentGeneration || entry.LegacyFingerprint.Value != fingerprint)
                {
                    throw new InvalidOperationException("Refresh assignment is stale.");
                }

                return entry.Pending = new(checked(++nextSequence), update, 0, default, "", "", 0, assignmentGeneration, fingerprint, ItemSourceColorRefreshState.Pending, "source-reprocess-requested");
            }
        }
        internal Refresh? ObserveUpdate(HostObjectId item, HostObjectId source, string session, string presentation, long update)
        {
            Validate(item);
            Validate(source);
            ArgumentException.ThrowIfNullOrWhiteSpace(presentation);
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                var entry = RequireSource(item, source, session);
                var current = entry.Pending;
                if (current is null || current.State != ItemSourceColorRefreshState.Pending || update <= current.ScheduledUpdate || update < current.DispatchedUpdate)
                {
                    return current;
                }

                return entry.Pending = current with
                {
                    DispatchedUpdate = update,
                    Source = source,
                    Session = session,
                    Presentation = presentation,
                    BaselinePublication = entry.Sources[source].Publication,
                    Reason = "video-source-update-dispatched"
                };
            }
        }
        internal bool ObserveCommit(HostObjectId item, HostObjectId source, string session, string presentation, long publication, long updateSequence, VideoInputResolutionRequest request, ItemSourceColorStatus? status = null)
        {
            Validate(item);
            Validate(source);
            ArgumentNullException.ThrowIfNull(request);
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                var entry = RequireSource(item, source, session);
                var previous = entry.Sources[source];
                if (publication <= previous.Publication || updateSequence < previous.Update || !entry.Assignment.Matches(request)
                    || request.SourceSessionToken != session || request.PresentationKey != presentation)
                {
                    return false;
                }

                if (entry.Pending is { State: ItemSourceColorRefreshState.Pending, DispatchedUpdate: > 0 } dispatched && dispatched.Source == source && updateSequence < dispatched.DispatchedUpdate)
                {
                    return false;
                }

                entry.Sources[source] = (session, publication, updateSequence, status ?? previous.Status, status is null ? previous.Order : checked(++nextStatusOrder), previous.Snapshot);
                if (entry.Pending is not { State: ItemSourceColorRefreshState.Pending, DispatchedUpdate: > 0 } pending || pending.Source != source || pending.Session != session
                    || pending.Presentation != presentation || publication <= pending.BaselinePublication || updateSequence != pending.DispatchedUpdate || pending.AssignmentGeneration != request.AssignmentGeneration)
                {
                    return false;
                }

                entry.Pending = pending with
                {
                    State = ItemSourceColorRefreshState.Committed,
                    Reason = "canonical-frame-committed"
                };
                return true;
            }
        }
        internal Refresh? GetRefresh(HostObjectId item)
        {
            Validate(item);
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                return entries.GetValueOrDefault(item)?.Pending;
            }
        }
        internal void FailRefresh(HostObjectId item, long assignmentGeneration, string fingerprint, string reason)
        {
            Validate(item);
            ArgumentException.ThrowIfNullOrWhiteSpace(reason);
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                if (entries.TryGetValue(item, out var entry) && entry.Pending is { State: ItemSourceColorRefreshState.Pending } pending
                && pending.AssignmentGeneration == assignmentGeneration && pending.AssignmentFingerprint == fingerprint)
                {
                    entry.Pending = pending with
                    {
                        State = ItemSourceColorRefreshState.Failed,
                        Reason = reason
                    };
                }
            }
        }
        internal ItemSourceColorStatus? GetStatus(HostObjectId item)
        {
            Validate(item);
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                return entries.GetValueOrDefault(item)?.Sources.Values.Where(s => s.Status is not null).OrderByDescending(s => s.Order).FirstOrDefault().Status;
            }
        }
        internal void DetachSource(HostObjectId item, HostObjectId source, string session)
        {
            lock (gate)
            {
                if (entries.TryGetValue(item, out var entry) && entry.Sources.TryGetValue(source, out var observed) && observed.Session == session)
                {
                    entry.Sources.Remove(source);
                    if (entry.Pending?.Source == source)
                    {
                        entry.Pending = entry.Pending with
                        {
                            State = ItemSourceColorRefreshState.Failed,
                            Reason = "source-session-closed"
                        };
                    }
                }
            }
        }
        internal void RemoveItem(HostObjectId item)
        {
            Validate(item);
            lock (gate)
            {
                entries.Remove(item);
            }
        }
        public void Dispose()
        {
            lock (gate)
            {
                closed = true;
                entries.Clear();
            }
        }
    }
}
