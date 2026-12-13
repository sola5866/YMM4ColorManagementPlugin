using YMM4ColorManagementPlugin.Integration.Composition.Timeline.RootUpdates;
using System.Diagnostics.CodeAnalysis;
using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YMM4ColorManagementPlugin.ColorPipeline.Projects;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.FileSource;
using YukkuriMovieMaker.Project.Items;
using YMM4ColorManagementPlugin.ColorPipeline.Composition;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorPipeline.Input.Assignment;
using YMM4ColorManagementPlugin.ColorPipeline.Input.Sessions.Video;
using YMM4ColorManagementPlugin.Integration.Composition;
using YMM4ColorManagementPlugin.Integration.Sources.FileReads;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.FileSources;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.TimelineUpdate;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.PublicApi;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Integration.Sources.FileInputs
{
    /// <summary>実際の動画バックエンドとの対応を確認し、利用側を不可分に決めます。
    /// セッション、色割り当て、公開中の参照は Pipeline が所有します。
    /// キャッシュされたネイティブバックエンドは、前回の接続の後片付けが済んでから再利用できます。</summary>
    internal sealed class NativeVideoInputConnection : IItemSourceColorStatusHost, IItemSourceColorRefreshHost
    {
        private readonly HostComposition host;
        private readonly Func<NativeTimelineRootScopeConnection.Scope?> root;
        private readonly Func<VideoInputPolicy> policy;
        private readonly object gate = new();
        private readonly Dictionary<object, Attachment> native = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<ISourceOutput, Attachment> outputs = new(ReferenceEqualityComparer.Instance);
        private readonly AsyncLocal<VideoCall?> call = new();
        private readonly VideoSourceUpdateConnection hooks;
        private readonly FileSourceAccess fileReads;
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly HashSet<Task> sourceClosures = [];
        private readonly List<Exception> failures = [];
        private long nextSession;
        private bool closing, closeStarted;
        internal Task CpuClosure => completion.Task;
        /// <summary>標準動画が更新した画像を通知します。公開色に対応しないソースは色情報に null を渡します。</summary>
        internal Action<VideoItem, ISourceOutput, ColorOutputInfo?>? StandardInputCompleted
        {
            get; set;
        }
        internal NativeVideoInputConnection(HostComposition host, Func<NativeTimelineRootScopeConnection.Scope?> root,
            Func<VideoInputPolicy> policy, FileSourceAccess fileReads)
        {
            this.host = host;
            this.root = root;
            this.policy = policy;
            this.fileReads = fileReads;
            hooks = new(BeginVideo, BeginCached, value =>
            {
                fileReads.CloseVideoRead(value);
                CloseNative(value);
            });
        }
        internal void Install()
        {
            hooks.Install();
            host.WatchNativeConnection(hooks.CpuClosure);
            host.WatchNativeConnection(CpuClosure);
        }
        internal Action<ColorFrameInfo, DecodedVideoFrame>? BeforePublicationForTests;
        public VideoInputPolicy GetPolicy() => NativePrefetchPreparationConnection.PreparedVideoPolicy ?? policy();
        private sealed class Attachment(object video, object cached, IVideoFileSource backend, IColorManagedVideoFileSource receiver,
            IGraphicsDevicesAndContext graphics, VideoItem item, HostObjectId source, HostObjectId itemId, string key, VideoInputSourceSignal signal)
        {
            internal readonly object Video = video, Cached = cached;
            internal readonly IVideoFileSource Backend = backend;
            internal readonly IColorManagedVideoFileSource Receiver = receiver;
            internal readonly IGraphicsDevicesAndContext Graphics = graphics;
            internal readonly VideoItem Item = item;
            internal readonly HostObjectId Source = source, ItemId = itemId;
            internal readonly string Key = key;
            internal readonly VideoInputSourceSignal Signal = signal;
            // 組み込みの変換計画だけを先に準備する。フレーム、公開、ネイティブ資源の検証は毎回行う。
            internal readonly ColorEncodingPlanCache PlacementPlans = new();
            internal readonly DirectXCanonicalSurfaceCopy.VideoSamplingPreparation Sampling = new();
            internal VideoFileSourceBinding? Binding;
            internal VideoInputSession? Session;
            internal VideoCall? Current;
            internal VideoInputResolutionSnapshot? Resolution;
            internal ISourceOutput? Output;
            internal bool Attached, Closed, Disconnected;
            internal long LastUpdate, Publication;
        }
        private VideoInputResolutionSnapshot Capture(Attachment entry)
        {
            if (!IsCurrent(entry))
            {
                throw new VideoInputResolutionSnapshotStaleException();
            }

            var frozen = entry.Resolution ?? throw new VideoInputResolutionSnapshotStaleException();
            return host.Assignments.Capture(entry.ItemId, entry.Source, entry.Key, frozen.Request.PresentationKey, frozen.Request.ExecutionDomain);
        }
        private bool IsCurrent(Attachment entry)
        {
            lock (gate)
            {
                return !closing && !entry.Closed && native.TryGetValue(entry.Video, out var exact) && ReferenceEquals(exact, entry);
            }
        }
        private long nextSourceBinding;
        private bool TryManagedObserved(object cached)
        {
            var observed = NativeVideoSourceBoundary.ObserveCached(cached);
            return TryManaged(observed.Source, observed.Graphics, out _, out _);
        }
        private bool TryManaged(IVideoFileSource source, IGraphicsDevicesAndContext graphics, [NotNullWhen(true)] out IColorManagedVideoFileSource? receiver, [NotNullWhen(true)] out VideoSourceFactoryConnection.Origin? origin)
        {
            receiver = null;
            VideoSourceFactoryConnection.TryGetOrigin(source, out origin);
            if (origin is { Managed: false })
            {
                return false;
            }

            if (source is not IColorManagedVideoFileSource managed)
            {
                if (origin is { Managed: true })
                {
                    throw new InvalidOperationException("Observed video source lost its managed contract.");
                }

                return false;
            }
            if (origin is null || !origin.Managed || origin.HostGeneration != host.Generation || !ReferenceEquals(origin.Graphics, graphics)
                || origin.SourceContext != managed.SourceContext || origin.Signal is null)
            {
                throw new InvalidOperationException("Managed video source has no current factory/context correspondence.");
            }

            receiver = managed;
            return true;
        }
        private INativeVideoUpdateScope? BeginVideo(object video, TimelineItemSourceDescription description)
        {
            if (NativePrefetchPreparationConnection.EnterVideo(video) is { } preparation)
            {
                return new PreparedVideoCall(preparation);
            }

            var scope = root();
            if (scope is null)
            {
                return null;
            }

            scope.RequireCurrent();
            var item = (VideoItem)NativeVideoSourceBoundary.Item.GetValue(video)!;
            if (!scope.ContainsItem(item) || call.Value is not null)
            {
                throw new InvalidOperationException("Native video is outside its idle root Update.");
            }

            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closing, this);
            }

            var entered = new VideoCall(this, video, item, scope);
            call.Value = entered;
            return entered;
        }
        private INativeVideoUpdateScope? BeginCached(object cached, TimeSpan position)
        {
            if (NativePrefetchPreparationConnection.OwnsCachedVideo(cached))
            {
                var raw = NativeVideoSourceBoundary.ObserveCached(cached);
                if (TryManaged(raw.Source, raw.Graphics, out _, out _))
                {
                    var cancellation = NativePrefetchPreparationConnection.PreparedCancellation;
                    if (raw.Source is IVideoSourcePrefetch prefetch)
                    {
                        prefetch.PrefetchFrameIndex(position, cancellation, NativePrefetchPreparationConnection.IsPreviewPreparation);
                    }
                    else
                    {
                        _ = raw.Source.GetFrameIndex(position);
                    }

                    NativePrefetchPreparationConnection.RecordRawVideo();
                    return new PreparedRawCall();
                }
            }
            var current = call.Value;
            if (current is null)
            {
                return fileReads.BeginVideoRead(cached, position);
            }

            current.RequireCurrent();
            current.SourcePosition = position;
            if (!ReferenceEquals(NativeVideoSourceBoundary.Source.GetValue(current.Video), cached))
            {
                throw new InvalidOperationException("Cached Update is not the containing VideoSource's backend.");
            }

            var observed = NativeVideoSourceBoundary.ObserveCached(cached);
            if (!TryManaged(observed.Source, observed.Graphics, out var receiver, out var origin))
            {
                if (observed.Source is IColorImageOutput publisher)
                {
                    if (origin is not { Managed: false } || origin.HostGeneration != host.Generation
                        || !ReferenceEquals(origin.Graphics, observed.Graphics))
                    {
                        throw new InvalidOperationException("Standard video color publisher has no current factory/context correspondence.");
                    }

                    var standardIdentity = current.Root.ObserveInputIdentity(observed.Graphics);
                    var standardStamp = standardIdentity.Stamp;
                    var rootContext = current.Root.Token.Context;
                    if (standardStamp.DeviceId != rootContext.DeviceId || standardStamp.QueueId != rootContext.QueueId
                        || standardIdentity.NativeD2dDeviceIdentity != current.Root.Identity.NativeD2dDeviceIdentity)
                    {
                        throw new InvalidOperationException("Standard video color publisher is outside the actual root device and queue.");
                    }

                    current.StandardColorSource = ((IVideoFileSource)cached, publisher);
                }

                return fileReads.BeginVideoRead(cached, position);
            }
            // 項目のコンテキストはルートと異なるため、既存のルーターが
            // それぞれの不変のデバイスとキューの組を保持して検証する。
            var physical = current.Root.ObserveInputIdentity(observed.Graphics).Stamp;
            var stamp = new ExecutionContextStamp(physical.ContextId, physical.DeviceId, physical.QueueId, receiver.SourceContext.DeviceGeneration);
            if (stamp != receiver.SourceContext || stamp.DeviceId != current.Root.Token.Context.DeviceId || stamp.QueueId != current.Root.Token.Context.QueueId)
            {
                throw new InvalidOperationException("Video receiver context differs from the actual factory/root device and queue.");
            }

            Attachment? entry;
            lock (gate)
            {
                native.TryGetValue(current.Video, out entry);
            }

            if (entry is not null && entry.Closed)
            {
                throw new VideoInputResolutionSnapshotStaleException();
            }

            if (entry is not null && (!ReferenceEquals(entry.Cached, cached) || !ReferenceEquals(entry.Backend, observed.Source)))
            {
                CloseNative(current.Video);
                entry = null;
            }
            if (entry is null)
            {
                entry = new(current.Video, cached, observed.Source, receiver, observed.Graphics, current.Item, host.Identities.Get(observed.Source), host.Identities.Get(current.Item), "native-video:" + Interlocked.Increment(ref nextSession), origin!.Signal!);
                try
                {
                    host.Assignments.ObserveAssignment(entry.ItemId, SourceColorAssignment.Auto);
                    host.Assignments.AttachSource(entry.ItemId, entry.Source, entry.Key);
                    entry.Resolution = host.Assignments.Capture(entry.ItemId, entry.Source, entry.Key, current.Presentation, current.Domain);
                    lock (gate)
                    {
                        ObjectDisposedException.ThrowIf(closing, this);
                        native.Add(current.Video, entry);
                        native.Add(cached, entry);
                        entry.Current = current;
                    }
                    var bindingStamp = new BindingStamp(host.Generation, host.Generation, Interlocked.Increment(ref nextSourceBinding),
                        origin!.SourceContext!.Value.DeviceGeneration, origin.Plugin.GetType().AssemblyQualifiedName!, 1);
                    entry.Session = host.VideoSessions.Open(entry.Source, entry.Key, bindingStamp, entry.Signal, () => Capture(entry), () => IsCurrent(entry), () => Disconnect(entry));
                    var binding = new VideoFileSourceBinding(bindingStamp, entry.Source, entry.Key, () => IsCurrent(entry), () => Capture(entry));
                    entry.Binding = binding;
                    using (entry.Session!.BeginAttachmentCall())
                    {
                        // Attach が不明な理由で失敗しても、候補が借用済みの可能性がある。
                        // 終了時に Detach を試み、返却を確認できない候補を保持する。
                        entry.Attached = true;
                        receiver!.Attach(binding);
                        if (!IsCurrent(entry) || !binding!.IsCurrent)
                        {
                            throw new VideoInputResolutionSnapshotStaleException();
                        }
                    }
                }
                catch (Exception error)
                {
                    try
                    {
                        if (entry.Session is null)
                        {
                            Disconnect(entry);
                        }
                        else
                        {
                            CloseNative(current.Video);
                        }
                    }
                    catch (Exception cleanup) { throw new AggregateException("Native video attach and rollback failed.", error, cleanup); }
                    throw;
                }
            }
            lock (gate)
            {
                if (entry.Closed)
                {
                    throw new VideoInputResolutionSnapshotStaleException();
                }

                entry.Current = current;
            }
            host.Assignments.ObserveAssignment(entry.ItemId, SourceColorAssignment.Auto);
            entry.Resolution = host.Assignments.Capture(entry.ItemId, entry.Source, entry.Key, current.Presentation, current.Domain);
            current.Entry = entry;
            if (!entry.Binding!.IsCurrent)
            {
                throw new VideoInputResolutionSnapshotStaleException();
            }

            // コピー配置でもグラフ配置でも、素材の最初の読取りは照合済みの描画キューに積む。
            var update = entry.Session!.BeginSourceUpdate(receiver.SourceContext, position, allowConsumerOrderedGpuInput: true);
            entry.LastUpdate = update.Context.Frame.UpdateSequence;
            host.Assignments.ObserveUpdate(entry.ItemId, entry.Source, entry.Key, current.Presentation, entry.LastUpdate);
            try
            {
                return new CachedCall(this, current, entry, update, receiver.BeginUpdate(update.Context));
            }
            catch { update.Dispose(); throw; }
        }
        private sealed class PreparedVideoCall(IDisposable preparation) : INativeVideoUpdateScope
        {
            public void Complete()
            {
            }
            public void Fault(Exception error)
            {
            }
            public void Dispose() => preparation.Dispose();
        }
        private sealed class PreparedRawCall : INativeVideoUpdateScope
        {
            public bool InvokeOriginal => false; public void Complete()
            {
            }
            public void Fault(Exception error)
            {
            }
            public void Dispose()
            {
            }
        }
        private sealed class VideoCall(NativeVideoInputConnection owner, object video, VideoItem item, NativeTimelineRootScopeConnection.Scope root) : INativeVideoUpdateScope
        {
            internal readonly object Video = video; internal readonly VideoItem Item = item; internal readonly NativeTimelineRootScopeConnection.Scope Root = root;
            internal Attachment? Entry;
            internal (IVideoFileSource Cached, IColorImageOutput Publisher)? StandardColorSource;
            internal TimeSpan SourcePosition = root.Token.Frame.Position;
            internal string Presentation => "video-position:" + SourcePosition.Ticks;
            internal SourceExecutionDomain Domain => Root.Token.Frame.Domain == ExecutionDomain.Export ? SourceExecutionDomain.Export : SourceExecutionDomain.Preview;
            private readonly int thread = Environment.CurrentManagedThreadId; private bool closed;
            internal void RequireCurrent()
            {
                ObjectDisposedException.ThrowIf(closed, this);
                Root.RequireCurrent();
                if (thread != Environment.CurrentManagedThreadId || !ReferenceEquals(owner.call.Value, this) || !ReferenceEquals(NativeVideoSourceBoundary.Item.GetValue(Video), Item) || (bool)NativeVideoSourceBoundary.VideoDisposed.GetValue(Video)!)
                {
                    throw new VideoInputResolutionSnapshotStaleException();
                }
            }
            public void Complete()
            {
                RequireCurrent();
                if (Entry is not null || NativeVideoSourceBoundary.Output.GetValue(Video) is not ISourceOutput output)
                {
                    return;
                }

                // VideoSource は素材を開いた時の画像を使い続け、選択済みキャッシュに Update を委譲する。
                // この更新でキャッシュを通った発行元に限り、標準出力に対応する色情報を読む。
                var cached = NativeVideoSourceBoundary.Source.GetValue(Video);
                if (StandardColorSource is { } standard)
                {
                    if (!ReferenceEquals(cached, standard.Cached) || (bool)NativeVideoSourceBoundary.CachedDisposed.GetValue(cached)!)
                    {
                        throw new InvalidOperationException("Standard video color publisher changed during Update.");
                    }

                    var publication = standard.Publisher.OutputColor;
                    if (publication.Kind == ColorOutputKind.Image
                        && (output.Output is not { NativePointer: not 0 } image
                            || standard.Cached.Output?.NativePointer != image.NativePointer))
                    {
                        throw new InvalidOperationException("Published video color does not describe the image in the native output.");
                    }

                    RequireCurrent();
                    owner.StandardInputCompleted?.Invoke(Item, output, publication);
                }
                else if (cached is null || !owner.TryManagedObserved(cached))
                {
                    // 成功した標準動画のうち、公開色を持たない出力だけを従来の互換経路へ渡す。
                    owner.StandardInputCompleted?.Invoke(Item, output, null);
                }
            }
            public void Fault(Exception error)
            {
                Root.Fault(error);
                if (Entry is { } entry)
                {
                    owner.FailRefresh(entry, "native-video-update-failed");
                }
            }
            public void Dispose()
            {
                if (closed)
                {
                    return;
                }

                closed = true;
                if (Entry is { } entry)
                {
                    entry.Current = null;
                }

                owner.call.Value = null;
            }
        }
        private sealed class CachedCall(NativeVideoInputConnection owner, VideoCall parent, Attachment entry, VideoInputSession.SourceUpdate update, IDisposable receiverScope) : INativeVideoUpdateScope
        {
            private bool closed;
            public void Complete()
            {
                parent.RequireCurrent();
                update.Context.RequireCurrent();
                if (!entry.Receiver.TryAcquireFrame(update.Context, out var decoded))
                {
                    if (decoded is not null)
                    {
                        decoded.Dispose();
                        throw new InvalidOperationException("Rejected native video acquisition returned a frame.");
                    }
                    owner.FailRefresh(entry, "native-video-frame-unavailable");
                    throw new InvalidOperationException("native-rgb-video-publication-unavailable");
                }
                using (decoded)
                {
                    if (decoded is null || decoded.Pixels is not DirectXTransformOutputLease direct)
                    {
                        throw new InvalidOperationException("Native video requires its actual Rendering producer.");
                    }

                    decoded.RequireCurrent(update.Context);
                    owner.BeforePublicationForTests?.Invoke(direct.Info, decoded);
                    using var transaction = entry.Session!.PrepareFrame(decoded);
                    if (transaction.Result != VideoInputCommitResult.AppliedCanonical)
                    {
                        throw new InvalidOperationException("Native video transaction rejected: " + transaction.Result);
                    }

                    using var placed = DirectXCanonicalSurfaceCopy.TryPlaceAcceptedIntegerRgb(
                        direct, entry.Graphics.DeviceContext, update.Context, decoded.Geometry.Transform)
                        ?? DirectXCanonicalSurfaceCopy.PlaceNativeRgb(direct, entry.Graphics.DeviceContext, update.Context,
                        decoded.Geometry.Transform, PipelineComposition.CreateFrameUseFactory(), entry.Sampling);
                    var output = (ISourceOutput?)NativeVideoSourceBoundary.Output.GetValue(parent.Video) ?? throw new InvalidOperationException("Native video output absent.");
                    var previous = entry.Output;
                    transaction.CommitOutputAtomic(placed, () => owner.Connect(entry, output), () => owner.Restore(entry, output, previous));
                    var publication = entry.Session!.ReadPublication() ?? throw new InvalidOperationException("Committed native video publication absent.");
                    owner.host.Assignments.ObserveCommit(entry.ItemId, entry.Source, entry.Key, parent.Presentation, ++entry.Publication, publication.Frame.Frame.UpdateSequence, publication.Resolution.Request,
                        new()
                        {
                            DetectedSignal = entry.Signal,
                            EffectiveSemantics = decoded.SourceColor,
                            Reason = "source-rgb-frame-committed"
                        });
                    parent.RequireCurrent();
                }
            }
            public void Fault(Exception error)
            {
                parent.Fault(error);
            }
            public void Dispose()
            {
                if (closed)
                {
                    return;
                }

                closed = true;
                var errors = new List<Exception>();
                try
                {
                    receiverScope.Dispose();
                }
                catch (Exception error) { errors.Add(error); }
                try
                {
                    update.Dispose();
                }
                catch (Exception error) { errors.Add(error); }
                if (errors.Count != 0)
                {
                    throw new AggregateException("Native video Update return failed.", errors);
                }
            }
        }
        private void Connect(Attachment entry, ISourceOutput output)
        {
            entry.Current!.RequireCurrent();
            lock (gate)
            {
                if (!IsCurrent(entry))
                {
                    throw new VideoInputResolutionSnapshotStaleException();
                }

                if (entry.Output is { } old)
                {
                    outputs.Remove(old);
                }

                outputs[output] = entry;
                entry.Output = output;
            }
        }
        private void Restore(Attachment entry, ISourceOutput candidate, ISourceOutput? previous)
        {
            lock (gate)
            {
                if (outputs.TryGetValue(candidate, out var found) && ReferenceEquals(found, entry))
                {
                    outputs.Remove(candidate);
                }

                entry.Output = previous;
                if (previous is not null && !entry.Closed)
                {
                    outputs[previous] = entry;
                }
            }
        }
        internal DirectXTransformOutputLease? Import(ISourceOutput output, NativeTimelineRootScopeConnection.Scope destination)
            => Import(output, destination, out _);
        internal DirectXTransformOutputLease? Import(ISourceOutput output, NativeTimelineRootScopeConnection.Scope destination,
            out ManagedInputInterpretation interpretation)
            => Import(output, destination, out interpretation, out _);
        internal DirectXTransformOutputLease? Import(ISourceOutput output, NativeTimelineRootScopeConnection.Scope destination,
            out ManagedInputInterpretation interpretation, out EffectColorDescription? actual)
        {
            interpretation = ManagedInputInterpretation.Unavailable;
            actual = null;
            Attachment? entry;
            lock (gate)
            {
                outputs.TryGetValue(output, out entry);
            }

            if (entry is null)
            {
                return null;
            }

            destination.RequireCurrent();
            if (!IsCurrent(entry) || !destination.ContainsItem(entry.Item))
            {
                throw new VideoInputResolutionSnapshotStaleException();
            }
            // Pipeline の公開用ロックを取得する前に、ホストのロックを解放する。
            var publication = entry.Session!.ReadPublication() ?? throw new VideoInputResolutionSnapshotStaleException();
            using var read = entry.Session.AcquirePublication(publication);
            lock (gate)
            {
                if (!outputs.TryGetValue(output, out var exact) || !ReferenceEquals(exact, entry))
                {
                    throw new VideoInputResolutionSnapshotStaleException();
                }
            }

            var placement = destination.ColorOperation.InputPlacement;
            var rgb = read.Publication.Frame.Color;
            lock (entry.PlacementPlans)
            {
                actual = SourceRgbDescriptionResolver.BindVideoPlacement(rgb, placement.SdrWhiteNits,
                entry.PlacementPlans);
            }

            var capturedInterpretation = YMM4ColorManagementPlugin.ColorPipeline.Effects.EffectInputInterpretationFactory.FromVideo(entry.Key, read.Publication.Input.SourceColor, placement, actual);
            var imported = DirectXCanonicalSurfaceCopy.ImportPublication((DirectXTransformOutputLease)read.Output, entry.Graphics.DeviceContext, read.ReadTicket, destination.Identity, destination.Context,
                host.Frames.AcquireUpdateReadAuthority(destination.Source, destination.Token), PipelineComposition.CreateFrameUseFactory(), () => { read.RequireCurrent(); destination.RequireCurrent(); if (!IsCurrent(entry)) { throw new VideoInputResolutionSnapshotStaleException(); } }, actual);
            interpretation = capturedInterpretation;
            return imported;
        }
        private void CloseNative(object value)
        {
            Attachment? entry;
            lock (gate)
            {
                if (!native.TryGetValue(value, out entry) || entry.Closed)
                {
                    return;
                }

                entry.Closed = true;
                if (entry.Output is { } output)
                {
                    outputs.Remove(output);
                }
            }
            var errors = new List<Exception>();
            try
            {
                FailRefresh(entry, "source-session-closed");
            }
            catch (Exception error) { errors.Add(error); }
            Task proof;
            try
            {
                proof = host.VideoSessions.CloseSource(entry.Source, entry.Key, "native-video-disposed");
            }
            catch (Exception error) { errors.Add(error); proof = Task.FromException(error); }
            lock (gate)
            {
                sourceClosures.Add(proof);
                failures.AddRange(errors);
            }
            _ = ObserveClose(proof);
            if (errors.Count != 0)
            {
                completion.TrySetException(new AggregateException("Native video source stop failed.", errors));
                throw new AggregateException(errors);
            }
        }
        private async Task ObserveClose(Task proof)
        {
            try
            {
                await proof.ConfigureAwait(false);
                lock (gate)
                {
                    sourceClosures.Remove(proof);
                }
            }
            catch (Exception error) { lock (gate) { failures.Add(error); } completion.TrySetException(error); }
        }
        private void Disconnect(Attachment entry)
        {
            lock (gate)
            {
                if (entry.Disconnected)
                {
                    return;
                }
            }
            if (entry.Attached)
            {
                entry.Receiver.Detach(entry.Binding!);
                entry.Attached = false;
            }
            // ネイティブのコールバックの終了を待つ間に、HostComposition が Pipeline のセッションを閉じる場合もある。
            // その処理が FinishClose より先に対応表の項目を除いた場合も、
            // ホストが所有するこの接続は返却する。
            host.Assignments.DetachSource(entry.ItemId, entry.Source, entry.Key);
            lock (entry.PlacementPlans)
            {
                entry.PlacementPlans.Clear();
            }

            lock (gate)
            {
                entry.Disconnected = true;
                foreach (var key in new[] { entry.Video, entry.Cached })
                {
                    if (native.TryGetValue(key, out var exact) && ReferenceEquals(exact, entry))
                    {
                        native.Remove(key);
                    }
                }
            }
        }
        private void FailRefresh(Attachment entry, string reason)
        {
            var refresh = host.Assignments.GetRefresh(entry.ItemId);
            if (refresh is not null)
            {
                host.Assignments.FailRefresh(entry.ItemId, refresh.AssignmentGeneration, refresh.AssignmentFingerprint, reason);
            }
        }
        internal Task Close()
        {
            lock (gate)
            {
                closing = true;
                if (closeStarted)
                {
                    return CpuClosure;
                }

                closeStarted = true;
            }
            _ = FinishClose();
            return CpuClosure;
        }
        private async Task FinishClose()
        {
            try
            {
                await hooks.Close().ConfigureAwait(false);
                object[] sources;
                lock (gate)
                {
                    sources = native.Values.Distinct().Select(value => value.Video).ToArray();
                }

                foreach (var source in sources)
                {
                    try
                    {
                        CloseNative(source);
                    }
                    catch (Exception error)
                    {
                        lock (gate)
                        {
                            failures.Add(error);
                        }
                    }
                }

                Task[] proofs;
                lock (gate)
                {
                    proofs = sourceClosures.ToArray();
                }

                await Task.WhenAll(proofs).ConfigureAwait(false);
                Exception[] errors;
                lock (gate)
                {
                    errors = failures.ToArray();
                }

                if (errors.Length != 0)
                {
                    throw new AggregateException("Native video connection closure failed.", errors);
                }

                completion.TrySetResult();
            }
            catch (Exception error) { lock (gate) { failures.Add(error); } completion.TrySetException(error); }
        }
        public bool TryGetItemSourceColorStatus(HostObjectId item, out ItemSourceColorStatus? status)
        {
            status = host.Assignments.GetStatus(item);
            return status is not null;
        }
        public ItemSourceColorRefreshResult RequestItemSourceColorRefresh(ItemSourceColorRefreshRequest request)
        {
            Attachment? entry;
            lock (gate)
            {
                entry = native.Values.FirstOrDefault(value => value.ItemId == request.Item && !value.Closed);
            }

            if (entry is null)
            {
                return Result(ItemSourceColorRefreshDisposition.ItemNotSupported, ItemSourceColorRefreshState.None, "source-item-unavailable");
            }

            try
            {
                host.Assignments.BeginRefresh(request.Item, request.ExpectedAssignmentGeneration, request.ExpectedAssignmentFingerprint, entry.LastUpdate);
                entry.Session!.RequestRefresh();
                if (host.Reprocess.Request() == 0)
                {
                    host.Assignments.FailRefresh(request.Item, request.ExpectedAssignmentGeneration, request.ExpectedAssignmentFingerprint, "source-wake-unavailable");
                    return Result(ItemSourceColorRefreshDisposition.RefreshBoundaryUnavailable, ItemSourceColorRefreshState.Failed, "source-wake-unavailable");
                }
                return Result(ItemSourceColorRefreshDisposition.Accepted, ItemSourceColorRefreshState.Pending, "source-reprocess-requested");
            }
            catch (Exception error) { FailRefresh(entry, "source-refresh-failed"); return Result(ItemSourceColorRefreshDisposition.Failed, ItemSourceColorRefreshState.Failed, error.Message); }
            ItemSourceColorRefreshResult Result(ItemSourceColorRefreshDisposition disposition, ItemSourceColorRefreshState state, string reason) => new()
            {
                Disposition = disposition,
                State = state,
                ExpectedAssignmentGeneration = request.ExpectedAssignmentGeneration,
                ExpectedAssignmentFingerprint = request.ExpectedAssignmentFingerprint,
                Reason = reason
            };
        }
        public bool TryGetItemSourceColorRefreshStatus(HostObjectId item, out ItemSourceColorRefreshStatus? status)
        {
            var value = host.Assignments.GetRefresh(item);
            status = value is null ? null : new()
            {
                State = value.State,
                ExpectedAssignmentGeneration = value.AssignmentGeneration,
                ExpectedAssignmentFingerprint = value.AssignmentFingerprint,
                CommittedAssignmentGeneration = value.State == ItemSourceColorRefreshState.Committed ? value.AssignmentGeneration : null,
                CommittedAssignmentFingerprint = value.State == ItemSourceColorRefreshState.Committed ? value.AssignmentFingerprint : null,
                Reason = value.Reason
            };
            return status is not null;
        }
    }
}
