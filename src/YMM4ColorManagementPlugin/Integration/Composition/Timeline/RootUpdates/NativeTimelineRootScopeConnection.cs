using YMM4ColorManagementPlugin.ColorPipeline.Frames.State;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using System.Reflection;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;
using Ymm4Timeline = YukkuriMovieMaker.Project.Timeline;
using YMM4ColorManagementPlugin.ColorPipeline.Frames;
using YMM4ColorManagementPlugin.ColorPipeline.Projects;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.HostLifecycle;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.TimelineUpdate;
using YMM4ColorManagementPlugin.Integration.Projects;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Integration.Composition.Timeline.RootUpdates
{
    /// <summary>ネイティブルートとシーン、コンテキストの対応を確認し、借用した処理スコープの寿命を管理します。
    /// プロジェクトとフレームの状態は Pipeline が所有します。</summary>
    internal sealed partial class NativeTimelineRootScopeConnection
    {
        private static readonly Type nativeType = TimelineRootUpdateConnection.ResolveTargets().Update.DeclaringType!;
        private static readonly FieldInfo sceneField = Field("scene", "YukkuriMovieMaker.Project.Scene");
        private static readonly FieldInfo devicesField = Field("devices", typeof(IGraphicsDevicesAndContext).FullName!);
        private static readonly FieldInfo resourcesField = Field("timelineResources", typeof(Dictionary<,>).MakeGenericType(
            typeof(YukkuriMovieMaker.Project.Items.IVideoItem), nativeType.Assembly.GetType("YukkuriMovieMaker.Player.Video.EffectedItemSource", true)!).FullName!);
        private static readonly PropertyInfo timelineProperty = sceneField.FieldType.GetProperty("Timeline")!;
        private static readonly PropertyInfo itemSourceProperty = resourcesField.FieldType.GetGenericArguments()[1].GetProperty("Source")!;
        private readonly FrameStateOwner frames; private readonly FrameExecutionScope scopes;
        private readonly ProjectColorPolicyRenderScope policies; private readonly Ymm4ProjectAdapter projects; private readonly HostObjectIdentityMap identities;
        private readonly Func<HostObjectId, IGraphicsDevicesAndContext, DirectXFrameIdentityOwner> observeIdentity;
        private readonly Action<Scope> completed;
        private readonly ConditionalWeakTable<object, Registration> roots = new();
        private readonly ConditionalWeakTable<object, object> closedRoots = new();
        private readonly ConditionalWeakTable<object, Registration> suspendedRoots = new();
        private readonly Dictionary<HostObjectId, (WeakReference<object> Native, Registration Binding)> weakRoots = [];
        private readonly object gate = new(); private readonly ThreadLocal<Scope?> current = new();
        private static readonly object failureGate = new(); private static readonly HashSet<object> failedAdmissions = [];
        private bool rollbackFailed;
        private long nextNativeUpdate;
        internal Scope? Current => current.Value;
        internal Action<object>? RootFrameRetired;
        internal Func<object, bool>? RequiresGraphRetirement;
        internal static VideoInfo ObserveMember(object native) => ((Ymm4Timeline)timelineProperty.GetValue(sceneField.GetValue(native))!).VideoInfo;
        private sealed record Registration(FrameSourceHandle Source, HostObjectId Member, ExecutionContextStamp Context);
        internal NativeTimelineRootScopeConnection(FrameStateOwner frames, FrameExecutionScope scopes, ProjectColorPolicyRenderScope policies,
            Ymm4ProjectAdapter projects, HostObjectIdentityMap identities, Func<HostObjectId, IGraphicsDevicesAndContext, DirectXFrameIdentityOwner> observeIdentity, Action<Scope> completed)
        {
            this.frames = frames;
            this.scopes = scopes;
            this.policies = policies;
            this.projects = projects;
            this.identities = identities;
            this.observeIdentity = observeIdentity;
            this.completed = completed;
        }
        private static FieldInfo Field(string name, string type)
        {
            var field = nativeType.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
            return field is { IsInitOnly: true } && field.FieldType.FullName == type ? field : throw new NotSupportedException("Native root observation field changed: " + name);
        }
        internal Scope? Begin(object native, TimeSpan position, TimelineSourceUsage usage, out bool skipPreview)
        {
            if (!nativeType.IsInstanceOfType(native))
            {
                throw new ArgumentException("Native Timeline root required.");
            }

            var scene = sceneField.GetValue(native) ?? throw new InvalidOperationException("Native root Scene absent.");
            var timeline = timelineProperty.GetValue(scene) as Ymm4Timeline ?? throw new InvalidOperationException("Native Scene Timeline absent.");
            var graphics = devicesField.GetValue(native) as IGraphicsDevicesAndContext ?? throw new InvalidOperationException("Native root graphics absent.");
            return BeginRoot(native, timeline, graphics, position, usage, selectedItem: null, selectedResource: null, out skipPreview);
        }

        internal Scope? BeginSelectedItem(object native, Ymm4Timeline timeline, IGraphicsDevicesAndContext graphics,
            TimeSpan position, TimelineSourceUsage usage, IVideoItem original, IVideoItem selectedItem, object selectedResource)
        {
            if (!timeline.Items.Any(item => ReferenceEquals(item, original)))
            {
                return null;
            }

            return BeginRoot(native, timeline, graphics, position, usage, selectedItem, selectedResource, out _);
        }

        private Scope? BeginRoot(object native, Ymm4Timeline timeline, IGraphicsDevicesAndContext graphics,
            TimeSpan position, TimelineSourceUsage usage, IVideoItem? selectedItem, object? selectedResource, out bool skipPreview)
        {
            skipPreview = false;
            if (current.Value is not null)
            {
                throw new NotSupportedException("Nested native root adoption requires its explicit composition connection.");
            }

            var rootId = identities.Get(native);
            var member = identities.Get(timeline.VideoInfo);
            FrameSourceHandle[] dead;
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(rollbackFailed || closedRoots.TryGetValue(native, out _), this);
                dead = Sweep();
            }
            foreach (var source in dead)
            {
                frames.CloseSource(source);
            }

            if (!projects.TryBeginRender(timeline.VideoInfo, out var admission, timeline.ID))
            {
                // 切替後も旧プレビューには停止位置の更新が届く。既存の管理入力を
                // スコープのない標準更新で呼ばない。初めから標準のルートはそのまま通す。
                var previous = Suspend(native);
                skipPreview = previous?.Member == member && usage is TimelineSourceUsage.Playing or TimelineSourceUsage.Paused;
                return null;
            }
            var project = admission!.Project;
            IRenderPolicyScope? policy = null;
            FrameExecutionScope.Handle? handle = null;
            Scope? acquired = null;
            try
            {
                policy = policies.BeginRenderWithFallback(rootId, member, admission.Operation);
                if (!policies.TryGetExact(rootId, out var settings, out var exactMember) || exactMember != member || !policies.TryGetDefinitions(out var definitions)
                    || !policies.TryGetDefinitionOwner(out var definitionOwner) || !ReferenceEquals(definitionOwner.Snapshot, definitions)
                    || !policies.TryGetOperation(out var colorOperation) || !ReferenceEquals(colorOperation.Owner, definitionOwner))
                {
                    throw new InvalidOperationException("Native root policy membership differs.");
                }

                if (settings.ParticipationMode != "managed" || FrameExecutionToken.ResolveDomain(usage.ToString()) is null)
                {
                    Suspend(native);
                    policy.Dispose();
                    admission.Dispose();
                    return null;
                }
                var identity = observeIdentity(rootId, graphics) ?? throw new InvalidOperationException("Native root context identity absent.");
                var context = graphics.DeviceContext;
                if (!identity.IsCurrent(context))
                {
                    throw new InvalidOperationException("Native root graphics differs from issued context.");
                }

                Registration registration;
                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(closedRoots.TryGetValue(native, out _), this);
                    if (suspendedRoots.TryGetValue(native, out var suspended))
                    {
                        if (!suspended.Source.Closure.IsCompletedSuccessfully)
                        {
                            throw new InvalidOperationException("Suspended native root has not completed retirement.");
                        }

                        suspendedRoots.Remove(native);
                    }
                    if (roots.TryGetValue(native, out var known))
                    {
                        if (known.Member != member || known.Context != identity.Stamp)
                        {
                            throw new InvalidOperationException("Native root Scene or context changed before retirement.");
                        }

                        registration = known;
                    }
                    else
                    {
                        registration = new(frames.OpenSource(rootId, rootId), member, identity.Stamp);
                        roots.Add(native, registration);
                        weakRoots.Add(rootId, (new(native), registration));
                    }
                }
                handle = scopes.Begin(registration.Source, usage.ToString(), Interlocked.Increment(ref nextNativeUpdate), position, identity.Stamp);
                acquired = new Scope(this, native, timeline.VideoInfo, registration.Source, handle, policy, project, admission, colorOperation, settings, definitions, definitionOwner, identity, context, graphics,
                    selectedItem: selectedItem, selectedTimelineId: selectedItem is null ? null : timeline.ID, selectedResource: selectedResource);
                current.Value = acquired;
                acquired.RequireCurrent();
                return acquired;
            }
            catch (Exception failure)
            {
                var errors = new List<Exception> { failure };
                if (acquired is not null)
                {
                    try
                    {
                        acquired.Fault(failure);
                        acquired.Dispose();
                    }
                    catch (Exception cleanup) { Failed(acquired, cleanup); }
                }
                else
                {
                    try
                    {
                        handle?.Token?.Fault("native-root-admission-failed");
                        handle?.Complete();
                    }
                    catch (Exception cleanup) { Failed(handle!, cleanup); }
                    try
                    {
                        policy?.Dispose();
                    }
                    catch (Exception cleanup) { Failed(policy!, cleanup); }
                    admission.Dispose();
                }
                if (errors.Count > 1)
                {
                    throw new AggregateException(errors);
                }

                throw;
                void Failed(object resource, Exception cleanup)
                {
                    errors.Add(cleanup);
                    lock (gate)
                    {
                        rollbackFailed = true;
                    }

                    lock (failureGate)
                    {
                        failedAdmissions.Add(this);
                        failedAdmissions.Add(resource);
                    }
                }
            }
        }
        // 明示的に受理した入れ子シーンは、外側の GPU 処理の権限を借用する。
        // 子シーンについて別の FrameSource とトークンを登録したり、公開・終了したりしない。
        internal Scope BeginNested(object native, TimelineSourceUsage usage, Scope parent)
        {
            parent.RequireCurrent();
            if (!nativeType.IsInstanceOfType(native) || ReferenceEquals(native, parent.Native))
            {
                throw new InvalidOperationException("Nested Scene root identity is recursive or unknown.");
            }

            if (parent.NativeAncestry.Any(ancestor => ReferenceEquals(ancestor, native)))
            {
                throw new InvalidOperationException("Recursive native Scene composition.");
            }

            if (FrameExecutionToken.ResolveDomain(usage.ToString()) != parent.Token.Frame.Domain)
            {
                throw new InvalidOperationException("Nested Scene usage differs from its parent frame.");
            }

            var scene = sceneField.GetValue(native) ?? throw new InvalidOperationException("Nested Scene absent.");
            var timeline = timelineProperty.GetValue(scene) as Ymm4Timeline ?? throw new InvalidOperationException("Nested Timeline absent.");
            var graphics = devicesField.GetValue(native) as IGraphicsDevicesAndContext ?? throw new InvalidOperationException("Nested graphics absent.");
            if (!parent.Admission.IsCurrent(timeline.VideoInfo, out _))
            {
                throw new InvalidOperationException("Nested Scene belongs to another or unknown Project.");
            }

            lock (gate)
            {
                ObjectDisposedException.ThrowIf(rollbackFailed || closedRoots.TryGetValue(native, out _), this);
                if (roots.TryGetValue(native, out _) || suspendedRoots.TryGetValue(native, out _))
                {
                    throw new NotSupportedException("A previously independent native root cannot be adopted as a Scene subgraph.");
                }
            }
            var identity = observeIdentity(parent.Source.Root, graphics);
            var context = graphics.DeviceContext;
            using (var childDevice = context.Device)
            using (var outerDevice = parent.Context.Device)
            {
                if (!identity.IsCurrent(context) || identity.Stamp.DeviceId != parent.Token.Context.DeviceId || identity.Stamp.QueueId != parent.Token.Context.QueueId
                    || childDevice.NativePointer != outerDevice.NativePointer)
                {
                    throw new InvalidOperationException("Nested Scene device/queue correspondence differs.");
                }
            }

            var operation = parent.ColorOperation.ForTimeline(timeline.ID);
            var scope = new Scope(this, native, timeline.VideoInfo, parent.Source, parent.FrameHandle, null, parent.Project, parent.Admission,
                operation, ReferenceEquals(operation, parent.ColorOperation) ? parent.Settings : operation.CaptureRenderSettings(),
                parent.Definitions, parent.DefinitionOwner,
                parent.Identity, parent.Context, graphics, parent, identity, context, parent.ExecutionGraphics);
            scope.SetNativeAncestry(parent.NativeAncestry.Add(native));
            parent.Children = checked(parent.Children + 1);
            current.Value = scope;
            try
            {
                scope.RequireCurrent();
                return scope;
            }
            catch { current.Value = parent; parent.Children--; throw; }
        }
        internal Task CloseSource(object native)
        {
            Registration? registration;
            lock (gate)
            {
                closedRoots.GetValue(native, _ => new());
                if (!roots.TryGetValue(native, out registration))
                {
                    suspendedRoots.TryGetValue(native, out registration);
                }

                roots.Remove(native);
                suspendedRoots.Remove(native);
                weakRoots.Remove(identities.Get(native));
            }
            if (registration is null)
            {
                return RetireTimelineItems(identities.Get(native));
            }

            var itemSources = CloseItemRegistrations(registration.Source.Root);
            frames.CloseSource(registration.Source);
            RetirePublishedRootGraph(native, registration.Source);
            foreach (var itemSource in itemSources)
            {
                frames.CloseSource(itemSource);
            }

            return Task.WhenAll(itemSources.Select(value => value.Closure).Append(registration.Source.Closure));
        }
        private Registration? Suspend(object native)
        {
            Registration? registration;
            lock (gate)
            {
                if (!roots.TryGetValue(native, out registration))
                {
                    suspendedRoots.TryGetValue(native, out var previous);
                    return previous;
                }

                roots.Remove(native);
                weakRoots.Remove(identities.Get(native));
                suspendedRoots.Add(native, registration);
            }
            frames.CloseSource(registration.Source);
            RetirePublishedRootGraph(native, registration.Source);
            return registration;
        }

        private void RetirePublishedRootGraph(object native, FrameSourceHandle source)
        {
            if (RequiresGraphRetirement?.Invoke(native) == true)
            {
                source.Closure.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
                RootFrameRetired?.Invoke(native);
            }
        }

        private FrameSourceHandle[] Sweep()
        {
            var dead = new List<FrameSourceHandle>();
            foreach (var pair in weakRoots.ToArray())
            {
                if (!pair.Value.Native.TryGetTarget(out _))
                {
                    weakRoots.Remove(pair.Key);
                    dead.Add(pair.Value.Binding.Source);
                }
            }

            return dead.ToArray();
        }
        internal sealed partial class Scope(NativeTimelineRootScopeConnection owner, object native, VideoInfo member, FrameSourceHandle source, FrameExecutionScope.Handle? handle, IRenderPolicyScope? policy,
            ProjectOwnerHandle project, Ymm4ProjectAdapter.RenderAdmission admission, ProjectColorOperationSnapshot colorOperation, ProjectColorSettings settings, ProjectColorDefinitionSnapshot definitions, ProjectColorDefinitionOwner definitionOwner, DirectXFrameIdentityOwner identity, ID2D1DeviceContext context, IGraphicsDevicesAndContext graphics,
            Scope? parent = null, DirectXFrameIdentityOwner? observedNativeIdentity = null, ID2D1DeviceContext? observedNativeContext = null, IGraphicsDevicesAndContext? executionGraphics = null,
            TimelineFrameBounds? inheritedCanvas = null, System.Windows.Media.Color? inheritedBackground = null,
            IVideoItem? selectedItem = null, Guid? selectedTimelineId = null, object? selectedResource = null) : INativeRootUpdateScope
        {
            private readonly int thread = Environment.CurrentManagedThreadId; private bool closed; internal int Children;
            internal FrameExecutionScope.Handle? FrameHandle => handle;
            internal ImmutableArray<object> NativeAncestry { get; private set; } = [native];
            internal void SetNativeAncestry(ImmutableArray<object> ancestry) => NativeAncestry = ancestry;
            internal Scope? Parent => parent; internal bool IsNested => parent is not null;
            internal Ymm4ProjectAdapter.RenderAdmission Admission => admission;
            internal ProjectColorOperationSnapshot ColorOperation => colorOperation;
            internal ManagedEffectProjectColorContext ProjectEffectColor => colorOperation.GetEffectColor(project);
            private NativeRootInputBatch? inputs;
            internal NativeRootInputBatch Inputs
            {
                get
                {
                    RequireCurrent();
                    return inputs ??= new(owner.frames, source, Token, identity, context, RequireCurrent);
                }
            }
            internal TimelineFrameBounds Canvas { get; } = inheritedCanvas ?? new(member.Width, member.Height);
            internal System.Windows.Media.Color BackgroundColor { get; } = inheritedBackground ?? member.BackgroundColor;
            internal object Native => native; internal FrameSourceHandle Source => source; internal FrameExecutionToken Token => itemOperation?.Token ?? parent?.Token ?? handle?.Token ?? throw new NotSupportedException("Native root usage has no managed frame token.");
            internal Guid TimelineId => selectedTimelineId ?? (timelineProperty.GetValue(sceneField.GetValue(native)) as Ymm4Timeline)?.ID ?? throw new InvalidOperationException("Native Timeline identity absent.");
            internal bool IsSelectedItem => selectedItem is not null;
            internal ProjectOwnerHandle Project => project; internal ProjectColorSettings Settings => settings; internal ProjectColorDefinitionSnapshot Definitions => definitions;
            internal ProjectColorDefinitionOwner DefinitionOwner => definitionOwner;
            internal bool ContainsItem(YukkuriMovieMaker.Project.Items.IVideoItem item)
            {
                RequireCurrent();
                // ItemBatch.Begin で、この更新の作業一覧にあるアイテムとリソースの参照を照合済み。
                if (admittedItem is not null && ReferenceEquals(admittedItem, item))
                {
                    return true;
                }

                if (selectedItem is not null)
                {
                    return ReferenceEquals(selectedItem, item);
                }

                var timeline = timelineProperty.GetValue(sceneField.GetValue(native)) as Ymm4Timeline;
                // UpdateResources が Update／Draw の対象を先に確定し、
                // 削除された項目の資源は次の Update で返す。
                // 実行中に画面から Timeline.Items が入れ替わることがあるため、
                // FrameBuffer 項目も含め、現在のネイティブルートが保持する資源を確認する。
                return timeline is not null && ReferenceEquals(timeline.VideoInfo, member)
                    && ((System.Collections.IDictionary)resourcesField.GetValue(native)!).Keys.Cast<object>().Any(candidate => ReferenceEquals(candidate, item));
            }
            internal object ObserveItemResource(YukkuriMovieMaker.Project.Items.IVideoItem item)
            {
                RequireCurrent();
                var resource = selectedItem is null ? ((System.Collections.IDictionary)resourcesField.GetValue(native)!)[item]
                    : ReferenceEquals(item, selectedItem) ? selectedResource : null;
                return resource ?? throw new InvalidOperationException("Native item resource absent.");
            }
            internal object ObserveItemSource(YukkuriMovieMaker.Project.Items.IVideoItem item) =>
                itemSourceProperty.GetValue(ObserveItemResource(item)) ?? throw new InvalidOperationException("Native item source absent.");
            internal DirectXFrameIdentityOwner Identity => identity; internal ID2D1DeviceContext Context => context; internal IGraphicsDevicesAndContext Graphics => graphics;
            internal ID2D1DeviceContext NativeContext => observedNativeContext ?? context;
            internal IGraphicsDevicesAndContext ExecutionGraphics => executionGraphics ?? graphics;
            internal DirectXFrameIdentityOwner ObserveInputIdentity(IGraphicsDevicesAndContext inputGraphics)
            {
                RequireCurrent();
                var observed = owner.observeIdentity(source.Root, inputGraphics) ?? throw new InvalidOperationException("Native input context identity absent.");
                RequireCurrent();
                if (!observed.IsCurrent(inputGraphics.DeviceContext))
                {
                    throw new InvalidOperationException("Native input context changed during observation.");
                }

                return observed;
            }
            internal void RequireCurrent()
            {
                ObjectDisposedException.ThrowIf(closed, this);
                if (thread != Environment.CurrentManagedThreadId || !ReferenceEquals(owner.current.Value, this)
                    || parent is null && !IsItem && (!owner.scopes.TryGetCurrent(out var exact) || !ReferenceEquals(exact, handle?.Token)))
                {
                    throw new InvalidOperationException("Native root scope or thread changed.");
                }

                RequireLive(checkThread: false);
                for (var scope = Parent; scope is not null; scope = scope.Parent)
                {
                    scope.RequireLive(checkThread: true);
                }
            }
            // 生成を受け付けた後は Host の新規受付状態やフレーム世代を寿命として使わない。
            internal bool CanAcceptInputResult()
            {
                lock (owner.gate)
                {
                    return !closed && !owner.closedRoots.TryGetValue(native, out _) && !admission.IsOwnerRetired;
                }
            }

            private void RequireLive(bool checkThread)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                lock (owner.gate)
                {
                    if (owner.closedRoots.TryGetValue(native, out _))
                    {
                        throw new NativeOwnerRetiredException("The timeline source closed before publishing its frame.");
                    }
                }
                // 元の条件式と同じ順序でネイティブ情報を確認し、最初に不一致となった理由を報告する。
                // 通常の差し替えを GPU の喪失と誤認しないため、以降の条件は評価しない。
                if (checkThread && thread != Environment.CurrentManagedThreadId)
                {
                    RejectCurrentness("thread");
                }

                if (IsItem)
                {
                    RequireItemCurrent();
                }
                // VideoInfo の編集は次の Update に反映する。
                // Canvas には、現在実行中のネイティブフレームの取得時の寸法を使う。
                if (!admission.IsCurrent(member, out var ownerReason))
                {
                    if (admission.IsOwnerRetired)
                    {
                        throw new NativeOwnerRetiredException("The project owner closed before the preview frame was published.");
                    }

                    RejectCurrentness(ownerReason);
                }
                var observed = graphics.DeviceContext;
                var nativeIdentity = observedNativeIdentity ?? identity;
                if (observed.NativePointer != NativeContext.NativePointer)
                {
                    RejectCurrentness("native-context");
                }

                if (!nativeIdentity.IsCurrent(observed))
                {
                    RejectCurrentness("native-identity");
                }

                if (!identity.IsCurrent(context))
                {
                    RejectCurrentness("execution-identity");
                }

                if (owner.frames.GetUpdateRejection(source, Token) is { } reason)
                {
                    RejectCurrentness($"{reason}; FrameFault={Token.FaultReason ?? "none"}");
                }
            }
            private static void RejectCurrentness(string reason)
                => throw new InvalidOperationException("Native Scene Project, context or shared frame is no longer current. Reason=" + reason + ".");
            public void Complete()
            {
                RequireCurrent();
                Inputs.CompleteNativeUpdate();
                owner.completed(this);
            }
            public void Fault(Exception cause) => Token.Fault("native-root-update-failed");
            public void Dispose()
            {
                if (closed)
                {
                    return;
                }

                RequireThread();
                if (Children != 0 || inputs?.IsExecuting == true)
                {
                    throw new InvalidOperationException("Native root scope cannot close during its input or child operation.");
                }

                var errors = new List<Exception>();
                try
                {
                    inputs?.Dispose();
                }
                catch (Exception error) { errors.Add(error); }
                if (errors.Count != 0)
                {
                    Token.Fault("native-root-input-cleanup-failed");
                }

                if (parent is null)
                {
                    try
                    {
                        if (IsItem)
                        {
                            itemOperation!.Dispose();
                        }
                        else
                        {
                            var finished = handle!.Complete();
                            if (handle.OwnsToken && handle.Token is not null && !ReferenceEquals(finished, handle.Token))
                            {
                                throw new InvalidOperationException("Native root scope failed to end its exact CPU operation.");
                            }
                        }
                    }
                    catch (Exception error) { errors.Add(error); }
                }

                try
                {
                    policy?.Dispose();
                }
                catch (Exception error) { errors.Add(error); }
                if (errors.Count != 0)
                {
                    throw new AggregateException("Native root borrowed scopes failed to close.", errors);
                }

                if (parent is null && !IsItem)
                {
                    admission.Dispose();
                }

                closed = true;
                owner.current.Value = IsItem ? itemRestore : parent;
                if (parent is not null)
                {
                    parent.Children--;
                }
            }
            private void RequireThread()
            {
                if (thread != Environment.CurrentManagedThreadId || !ReferenceEquals(owner.current.Value, this))
                {
                    throw new InvalidOperationException("Native root scope closure changed thread or stack.");
                }
            }
        }
    }
}
