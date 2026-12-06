using YMM4ColorManagementPlugin.Integration.Composition;
using YMM4ColorManagementPlugin.Integration.Settings;
using YMM4ColorManagementPlugin.ColorPipeline.Projects.Serialization;
using YMM4ColorManagementPlugin.Integration.VideoEffects.Adapters;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using System.Runtime.CompilerServices;
using YMM4ColorManagementPlugin.ColorModel.Catalog;
using YMM4ColorManagementPlugin.ColorModel.Presets;
using YMM4ColorManagementPlugin.ColorPipeline.Projects;
using YMM4ColorManagementPlugin.Integration.VideoEffects;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using YMM4ColorManagementPlugin.PluginApi;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;
using YukkuriMovieMaker.Plugin.Effects;
using System.Windows.Threading;

namespace YMM4ColorManagementPlugin.Integration.Projects
{
    /// <summary>観測したネイティブ Project と VideoInfo を、合成が持つ一つの設定所有者に対応付けます。
    /// 現在値を別の表に持たず、エディターから所属を推定しません。</summary>
    internal sealed partial class Ymm4ProjectAdapter(ProjectColorPolicyStore store, HostObjectIdentityMap identities) : IDisposable
    {
        internal sealed class Registration(ProjectOwnerHandle owner, IReadOnlyList<Timeline> timelines, SerializableToolState? unreadableColor)
        {
            internal readonly ProjectOwnerHandle Owner = owner;
            internal readonly SceneMembership Membership = new(timelines);
            internal readonly SerializableToolState? UnreadableColor = unreadableColor;
            internal bool Replaced, Closed;
            internal bool PreparedOnly;
            internal int PendingLoads;
        }
        private readonly object gate = new();
        private readonly ConditionalWeakTable<Project, Registration> projects = new();
        private readonly Dictionary<HostObjectId, (WeakReference<Project> Native, ProjectOwnerHandle Owner)> nativeProjects = [];
        private sealed record ModelBinding(Project Anchor, ProjectOwnerHandle Owner, Scenes Scenes, Dispatcher? UiDispatcher)
        {
            internal EffectContextObserver? Observer;
        }
        private readonly ConditionalWeakTable<object, ModelBinding> models = new();
        private readonly ConditionalWeakTable<object, object> closedModels = new();
        private readonly Dictionary<HostObjectId, (WeakReference<object> Native, WeakReference<Project> Anchor, ProjectOwnerHandle Owner, WeakReference<EffectContextObserver> Observer)> nativeModels = [];
        private readonly HashSet<PreparedLoad> preparedLoads = [];
        private static readonly System.Reflection.PropertyInfo modelScenes = typeof(Project).Assembly.GetType("YukkuriMovieMaker.Project.MainModel", true)!
            .GetProperty("Scenes", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public)
            ?? throw new NotSupportedException("Native MainModel Scenes unavailable.");
        private static readonly System.Reflection.PropertyInfo modelTimeline = modelScenes.DeclaringType!
            .GetProperty("Timeline", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public)
            ?? throw new NotSupportedException("Native MainModel Timeline unavailable.");
        private bool closed;
        internal event Action<Scenes, Timeline?>? ProjectBound;

        internal ProjectOwnerHandle Open(Project project, bool existingFile = false, ProjectSceneColorSettings? newProjectSeed = null)
        {
            ArgumentNullException.ThrowIfNull(project);
            var timelines = project.Timelines.ToArray();
            var scenes = timelines.Select(t => identities.Get(t.VideoInfo)).Distinct().ToArray();
            if (scenes.Length == 0)
            {
                throw new InvalidOperationException("Project has no observed timelines.");
            }

            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                SweepDeadProjects();
                if (projects.TryGetValue(project, out var previous))
                {
                    if (!previous.Replaced && !previous.Closed)
                    {
                        return previous.Owner;
                    }

                    previous.Closed = true;
                    projects.Remove(project);
                }
                var defaults = store.CaptureDefaultSnapshot();
                var loaded = ProjectToolStateCodec.Read(project.ToolStates, defaults.Settings, defaults.Definitions);
                var sceneIds = timelines.Select(timeline => timeline.ID).ToHashSet();
                foreach (var id in loaded.Settings.Scenes.Keys.Where(id => !sceneIds.Contains(id)).ToArray())
                {
                    loaded.Settings.Scenes.Remove(id);
                }
                if (newProjectSeed is not null)
                {
                    foreach (var timeline in timelines)
                    {
                        loaded.Settings.Scenes.Add(timeline.ID, newProjectSeed.Copy());
                    }
                }
                var owner = store.OpenProject(identities.Get(project), scenes, loaded.Settings, loaded.Definitions);
                var unreadable = loaded.Settings.SettingsReadError is not null
                    && project.ToolStates?.TryGetValue(ProjectToolStateCodec.PolicyKey, out var raw) == true
                    ? raw : null;
                projects.Add(project, new(owner, timelines, unreadable));
                nativeProjects.Add(owner.Project, (new(project), owner));
                return owner;
            }
        }
        internal bool Associate(Project project, Scenes scenes)
        {
            ArgumentNullException.ThrowIfNull(project);
            ArgumentNullException.ThrowIfNull(scenes);
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                SweepDeadProjects();
                if (!projects.TryGetValue(project, out var registration) || registration.Replaced || registration.Closed)
                {
                    return false;
                }

                if (!store.AssociateMembers(registration.Owner, scenes.Timelines.Select(t => identities.Get(t.VideoInfo)).Distinct().ToArray()))
                {
                    return false;
                }
                registration.Membership.Update(store, registration.Owner, scenes.Timelines);
                return true;
            }
        }
        /// <summary>CLI に MainModel は存在しないため、実際に準備したタイムラインだけを受け付けます。
        /// ファイル処理が終了するまでネイティブ Project を保持します。</summary>
        internal IDisposable OpenExportProject(Project project, Scenes scenes)
        {
            ArgumentNullException.ThrowIfNull(project);
            ArgumentNullException.ThrowIfNull(scenes);
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                if (projects.TryGetValue(project, out var existing) && !existing.Closed && !existing.Replaced)
                {
                    throw new InvalidOperationException("CLI Project is already registered.");
                }

                if (project.Timelines.Count != scenes.Timelines.Count || project.Timelines.Count == 0 ||
                    project.Timelines.Zip(scenes.Timelines).Any(pair => !ReferenceEquals(pair.First, pair.Second)))
                {
                    throw new InvalidOperationException("CLI prepared Scenes differ from the loaded Project.");
                }

                Open(project, existingFile: true);
                var registration = projects.GetValue(project, _ => throw new InvalidOperationException("CLI Project registration absent."));
                return new ExportProject(this, project, registration);
            }
        }
        private sealed class ExportProject(Ymm4ProjectAdapter adapter, Project project, Registration registration) : IDisposable
        {
            private bool disposed;
            public void Dispose()
            {
                lock (adapter.gate)
                {
                    if (disposed)
                    {
                        return;
                    }

                    disposed = true;
                    if (adapter.projects.TryGetValue(project, out var current) && ReferenceEquals(current, registration))
                    {
                        adapter.Close(project);
                    }
                }
            }
        }
        private static Scenes ObserveModelScenes(object model)
        {
            ArgumentNullException.ThrowIfNull(model);
            if (!modelScenes.DeclaringType!.IsInstanceOfType(model))
            {
                throw new ArgumentException("Native MainModel identity required.", nameof(model));
            }

            return modelScenes.GetValue(model) as Scenes ?? throw new InvalidOperationException("Native model Scenes unavailable.");
        }
        // タイムライン代入でワーカーが始まる前に、ネイティブの Open に実際に渡された Project だけを公開する。
        // モデルとシーンの関連付けは、ネイティブの Open が成功してから確定する。
        internal IDisposable PrepareLoad(object model, Project project, Func<bool> admission)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                ObjectDisposedException.ThrowIf(closedModels.TryGetValue(model, out _), model);
                if (!admission())
                {
                    throw new InvalidOperationException("Native model callback is no longer current.");
                }

                if (models.Any(pair => !ReferenceEquals(pair.Key, model) && ReferenceEquals(pair.Value.Anchor, project)))
                {
                    throw new InvalidOperationException("Native Project already belongs to another model.");
                }

                var existing = projects.TryGetValue(project, out var previous) && !previous.Closed && !previous.Replaced;
                Open(project, existingFile: true);
                var registration = projects.GetValue(project, _ => throw new InvalidOperationException("Prepared Project registration absent."));
                if (!existing)
                {
                    registration.PreparedOnly = true;
                }

                registration.PendingLoads = checked(registration.PendingLoads + 1);
                var prepared = new PreparedLoad(this, model, project, registration, admission);
                preparedLoads.Add(prepared);
                return prepared;
            }
        }
        private sealed class PreparedLoad(Ymm4ProjectAdapter adapter, object model, Project project, Registration registration, Func<bool> admission) : IDisposable
        {
            internal readonly object Model = model;
            internal readonly Dispatcher? UiDispatcher = Dispatcher.FromThread(Thread.CurrentThread);
            private bool disposed;
            internal bool CanRender(Registration exact) => !disposed && ReferenceEquals(registration, exact) && admission();
            internal bool Matches(object nativeModel, Project nativeProject) => !disposed && ReferenceEquals(Model, nativeModel) && ReferenceEquals(project, nativeProject) && admission();
            public void Dispose()
            {
                lock (adapter.gate)
                {
                    if (disposed)
                    {
                        return;
                    }

                    disposed = true;
                    adapter.preparedLoads.Remove(this);
                    if (!adapter.projects.TryGetValue(project, out var exact) || !ReferenceEquals(exact, registration))
                    {
                        return;
                    }

                    registration.PendingLoads--;
                    if (registration.PendingLoads == 0 && registration.PreparedOnly)
                    {
                        adapter.Close(project);
                    }
                }
            }
        }
        internal ProjectOwnerHandle BindLoadedModel(object model, Project project, Func<bool>? admission = null, NewProjectColorSettings? newProjectSettings = null)
        {
            ArgumentNullException.ThrowIfNull(project);
            var scenes = ObserveModelScenes(model);
            ModelBinding next;
            ModelBinding? retired;
            ProjectOwnerHandle owner;
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                ObjectDisposedException.ThrowIf(closedModels.TryGetValue(model, out _), model);
                if (admission is not null && !admission())
                {
                    throw new InvalidOperationException("Native model callback is no longer current.");
                }

                SweepDeadProjects();
                projects.TryGetValue(project, out var previous);
                owner = Open(project, existingFile: true);
                var alreadyOpen = ReferenceEquals(previous?.Owner, owner);
                try
                {
                    if (models.Any(pair => !ReferenceEquals(pair.Key, model) && ReferenceEquals(pair.Value.Anchor, project)))
                    {
                        throw new InvalidOperationException("Native Project already belongs to another model.");
                    }

                    if (!Associate(project, scenes))
                    {
                        throw new InvalidOperationException("Native model Scenes contain foreign Project membership.");
                    }

                    next = CreateModelBinding(model, project, owner, scenes);
                    retired = ReplaceModel(model, next);
                    projects.GetValue(project, _ => throw new InvalidOperationException("Loaded Project registration absent.")).PreparedOnly = false;
                }
                catch { if (!alreadyOpen) { Close(project); } throw; }
            }
            retired?.Observer?.Close();
            next.Observer!.Refresh();
            if (newProjectSettings is not null && (admission?.Invoke() ?? true)
                && modelTimeline.GetValue(model) is Timeline selected
                && scenes.Timelines.Contains(selected, ReferenceEqualityComparer.Instance))
            {
                var accepted = store.CaptureSaveSnapshot(owner).Settings;
                if (accepted.SettingsReadError is null)
                {
                    newProjectSettings.RememberNewProjectScene(accepted.SceneValue(selected.ID));
                }
            }
            NotifyProjectBound(scenes, modelTimeline.GetValue(model) as Timeline);
            return owner;
        }
        internal ProjectOwnerHandle BindNewModel(object model, Func<bool>? admission = null, NewProjectColorSettings? newProjectSettings = null)
        {
            var scenes = ObserveModelScenes(model);
#pragma warning disable CS0618
            var anchor = new Project() { ToolStates = [] };
#pragma warning restore CS0618
            anchor.Timelines.Clear();
            anchor.Timelines.AddRange(scenes.Timelines);
            ModelBinding next;
            ModelBinding? retired;
            ProjectOwnerHandle owner;
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                ObjectDisposedException.ThrowIf(closedModels.TryGetValue(model, out _), model);
                SweepDeadProjects();
                if (admission is not null && !admission())
                {
                    throw new InvalidOperationException("Native model callback is no longer current.");
                }

                var defaults = store.CaptureDefaultSnapshot();
                var initial = newProjectSettings?.GetNewProjectScene(defaults.Definitions);
                owner = Open(anchor, newProjectSeed: initial);
                next = CreateModelBinding(model, anchor, owner, scenes);
                retired = ReplaceModel(model, next);
            }
            retired?.Observer?.Close();
            next.Observer!.Refresh();
            if (newProjectSettings is not null && (admission?.Invoke() ?? true) && scenes.Timelines.FirstOrDefault() is { } main)
            {
                newProjectSettings.RememberNewProjectScene(store.CaptureSaveSnapshot(owner).Settings.SceneValue(main.ID));
            }
            NotifyProjectBound(scenes, modelTimeline.GetValue(model) as Timeline);
            return owner;
        }
        private void NotifyProjectBound(Scenes scenes, Timeline? active)
        {
            foreach (var observer in ProjectBound?.GetInvocationList() ?? [])
            {
                try { ((Action<Scenes, Timeline?>)observer)(scenes, active); }
                catch (Exception error) { System.Diagnostics.Trace.WriteLine("Project binding notification failed: " + error); }
            }
        }

        private ModelBinding CreateModelBinding(object model, Project project, ProjectOwnerHandle owner, Scenes scenes)
        {
            models.TryGetValue(model, out var previous);
            var dispatcher = previous?.UiDispatcher ?? preparedLoads.FirstOrDefault(value => value.Matches(model, project))?.UiDispatcher
                ?? Dispatcher.FromThread(Thread.CurrentThread);
            return new(project, owner, scenes, dispatcher);
        }
        private ModelBinding? ReplaceModel(object model, ModelBinding next)
        {
            next.Observer = new(this, model, next);
            models.TryGetValue(model, out var previous);
            models.Remove(model);
            models.Add(model, next);
            nativeModels[identities.Get(model)] = (new(model), new(next.Anchor), next.Owner, new(next.Observer));
            if (previous is not null && !ReferenceEquals(previous.Owner, next.Owner))
            {
                RetireBinding(previous.Anchor, previous.Owner);
            }

            return previous;
        }
        internal void CloseModel(object model)
        {
            ArgumentNullException.ThrowIfNull(model);
            EffectContextObserver? observer = null;
            lock (gate)
            {
                if (closed)
                {
                    return;
                }

                _ = closedModels.GetValue(model, _ => new object());
                foreach (var pending in preparedLoads.Where(value => ReferenceEquals(value.Model, model)).ToArray())
                {
                    pending.Dispose();
                }

                if (models.TryGetValue(model, out var previous))
                {
                    observer = previous.Observer;
                    models.Remove(model);
                    nativeModels.Remove(identities.Get(model));
                    CloseBinding(previous.Anchor, previous.Owner);
                }
            }
            observer?.Close();
        }
        private void CloseBinding(Project anchor, ProjectOwnerHandle owner)
        {
            if (projects.TryGetValue(anchor, out var registration) && ReferenceEquals(registration.Owner, owner))
            {
                Close(anchor);
            }
            else
            {
                store.CloseProject(owner);
            }
        }
        private void RetireBinding(Project anchor, ProjectOwnerHandle owner)
        {
            // ネイティブの Open または New が、以前のプレビューワーカーより先に完了する場合がある。
            // 現行の所属からはすぐに外す。差し替え前に受け付けた CPU 操作だけが、
            // 確定済みの値と対応するシーン識別子を使って完了できる。
            if (projects.TryGetValue(anchor, out var registration) && ReferenceEquals(registration.Owner, owner))
            {
                registration.Replaced = true;
                nativeProjects.Remove(owner.Project);
            }
            store.CloseProject(owner);
        }
        private EffectContextObserver? AssociateObservedModels(Scenes saving)
        {
            var saved = saving.Timelines.ToHashSet(ReferenceEqualityComparer.Instance);
            ModelBinding? candidate = null;
            Scenes? candidateScenes = null;
            foreach (var pair in models)
            {
                var observed = ObserveModelScenes(pair.Key);
                var current = observed.Timelines.ToHashSet(ReferenceEqualityComparer.Instance);
                if (saved.Count != 0 && saved.All(current.Contains))
                {
                    if (candidate is not null && !ReferenceEquals(candidate.Owner, pair.Value.Owner))
                    {
                        throw new InvalidOperationException("Save has ambiguous observed model membership.");
                    }

                    candidate = pair.Value;
                    candidateScenes = observed;
                }
            }
            if (candidate is not null && !Associate(candidate.Anchor, candidateScenes!))
            {
                throw new InvalidOperationException("Observed model Scenes contain foreign Project membership.");
            }

            return candidate?.Observer;
        }
        internal bool TryGetOwner(VideoInfo scene, out ProjectOwnerHandle? owner)
        {
            ArgumentNullException.ThrowIfNull(scene);
            owner = null;
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                SweepDeadProjects();
                var member = identities.Get(scene);
                if (store.TryGetProjectOwner(member, out owner))
                {
                    return true;
                }

                var candidate = ObserveUnassociatedMember(scene);
                if (candidate is null || !store.AssociateMembers(candidate.Owner, [member]))
                {
                    return false;
                }

                return store.TryGetProjectOwner(member, out owner);
            }
        }
        // 描画の受け付けと表示通知が共用する、読取り専用の所属判定。
        // 通知からシーン識別子を登録したり、プロジェクトの所有権を変更したりしない。
        private ModelBinding? ObserveUnassociatedMember(VideoInfo scene)
        {
            ModelBinding? candidate = null;
            VideoInfo[]? observed = null;
            foreach (var pair in models)
            {
                var binding = pair.Value;
                if (!ReferenceEquals(ObserveModelScenes(pair.Key), binding.Scenes))
                {
                    continue;
                }

                var current = binding.Scenes.Timelines.Select(t => t.VideoInfo).ToArray();
                if (!current.Any(value => ReferenceEquals(value, scene)))
                {
                    continue;
                }
                // 所属不明のシーンが他のモデルと共有されていれば、現在の関連付けを拒否する。
                // 差し替え中に、そのモデルの既知の所属がなくなっている場合も同じ。
                if (candidate is not null && !ReferenceEquals(candidate.Owner, binding.Owner))
                {
                    return null;
                }

                candidate = binding;
                observed = current;
            }
            if (candidate is null || !projects.TryGetValue(candidate.Anchor, out var registration) ||
                !ReferenceEquals(registration.Owner, candidate.Owner))
            {
                return null;
            }

            var witnessed = false;
            foreach (var value in observed!)
            {
                if (store.TryGetProjectOwner(identities.Get(value), out var existing))
                {
                    if (!ReferenceEquals(existing, candidate.Owner))
                    {
                        return null;
                    }

                    witnessed = true;
                }
            }

            return witnessed ? candidate : null;
        }
        /// <summary>対象シーンを含むことを観測済みのネイティブモデルだけを借ります。
        /// エディターの値や現在のモデルだけでは所属を確定しません。</summary>
        internal bool TryGetEditingModel(ProjectOwnerHandle owner, VideoInfo scene, out object? model)
            => TryGetEditingModel(owner, scene, out model, out _);
        internal bool TryGetEditingModel(ProjectOwnerHandle owner, VideoInfo scene, out object? model, out Scenes? scenes)
        {
            model = null;
            scenes = null;
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                SweepDeadProjects();
                if (!store.TryGetProjectOwner(identities.Get(scene), out var actual) || !ReferenceEquals(actual, owner))
                {
                    return false;
                }

                foreach (var pair in models)
                {
                    if (!ReferenceEquals(pair.Value.Owner, owner))
                    {
                        continue;
                    }

                    var observed = ObserveModelScenes(pair.Key);
                    if (!observed.Timelines.Any(t => ReferenceEquals(t.VideoInfo, scene)))
                    {
                        continue;
                    }

                    if (model is not null && !ReferenceEquals(model, pair.Key))
                    {
                        model = null;
                        scenes = null;
                        return false;
                    }
                    if (ReferenceEquals(observed, pair.Value.Scenes))
                    {
                        UpdateSceneMembership(pair.Value, pair.Key);
                    }
                    model = pair.Key;
                    scenes = observed;
                }
                return model is not null;
            }
        }
        internal void NotifyProjectColorContext(ProjectOwnerHandle owner)
        {
            EffectContextObserver[] observers;
            (IVideoEffect Effect, VideoEffectPlacementContext Placement)[] unbound;
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                if (effectNotificationsClosed)
                {
                    return;
                }

                var bindings = models.Where(pair => ReferenceEquals(pair.Value.Owner, owner)).ToArray();
                observers = bindings.Select(pair => pair.Value.Observer!).ToArray();
                var timelines = bindings.Length != 0 ? [] : nativeProjects.Values.Where(pair => ReferenceEquals(pair.Owner, owner))
                    .SelectMany(pair => pair.Native.TryGetTarget(out var project) ? project.Timelines : Enumerable.Empty<Timeline>())
                    .Where(timeline => store.TryGetProjectOwner(identities.Get(timeline.VideoInfo), out var actual) && ReferenceEquals(actual, owner))
                    .ToArray();
                var current = store.CaptureEffectColorContext(owner);
                var colors = CaptureTimelineEffectColors(owner, timelines);
                unbound = timelines.SelectMany(EnumerateEffectPlacements)
                    .GroupBy(row => row.Effect, (IEqualityComparer<IVideoEffect>)ReferenceEqualityComparer.Instance)
                    .Select(group =>
                    {
                        var rows = group.Select(row => row.Placement).ToArray();
                        return (group.Key, ResolvePlacementColors(rows, current, colors)
                            .Create(Interlocked.Increment(ref effectPlacementRevision), rows));
                    }).ToArray();
            }
            foreach (var observer in observers)
            {
                observer.Refresh();
            }

            foreach (var (effect, placement) in unbound)
            {
                SelectedVideoEffectAdapter.Find(effect)?.Notify(effect, placement);
            }
        }
        internal ProjectColorOperationSnapshot CaptureOperation(ProjectOwnerHandle owner, VideoInfo root, IEnumerable<VideoInfo> observedAliases)
        {
            var aliases = observedAliases.Select(identities.Get).ToArray();
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                SweepDeadProjects();
                Timeline? timeline = null;
                var hasLiveBinding = false;
                foreach (var pair in models)
                {
                    if (!ReferenceEquals(pair.Value.Owner, owner) || !ReferenceEquals(ObserveModelScenes(pair.Key), pair.Value.Scenes))
                    {
                        continue;
                    }
                    hasLiveBinding = true;
                    UpdateSceneMembership(pair.Value, pair.Key);
                    timeline = pair.Value.Scenes.Timelines.FirstOrDefault(candidate => ReferenceEquals(candidate.VideoInfo, root));
                    if (timeline is not null)
                    {
                        break;
                    }
                }
                if (hasLiveBinding && timeline is null)
                {
                    throw new InvalidOperationException("operation-scene-membership-mismatch");
                }
                if (timeline is null && nativeProjects.TryGetValue(owner.Project, out var native)
                    && native.Native.TryGetTarget(out var project) && projects.TryGetValue(project, out var registration))
                {
                    timeline = registration.Membership.Timelines.FirstOrDefault(candidate => ReferenceEquals(candidate.VideoInfo, root));
                }
                if (timeline is null)
                {
                    throw new InvalidOperationException("operation-scene-membership-mismatch");
                }

                return store.CaptureOperation(owner, identities.Get(root), aliases, timeline.ID);
            }
        }
        // 一回のネイティブ Update の CPU 受付を示す。GPU の権限は別に取得する。
        // 通常のモデル差し替え後、ネイティブプレーヤーは非同期に処理を終える。
        // 受付済みグラフは確定値を借り続けるが、新しいルートには現行の所属が必要。
        internal sealed class RenderAdmission : IDisposable
        {
            private readonly Ymm4ProjectAdapter adapter;
            private Project? anchor;
            private Registration? registration;
            private object? model;
            internal ProjectOwnerHandle Project
            {
                get;
            }
            internal ProjectColorOperationSnapshot Operation
            {
                get;
            }
            internal bool IsOwnerRetired
            {
                get
                {
                    lock (adapter.gate)
                    {
                        return adapter.closed || registration?.Closed == true ||
                            model is not null && adapter.closedModels.TryGetValue(model, out _);
                    }
                }
            }
            internal RenderAdmission(Ymm4ProjectAdapter adapter, Project anchor, Registration registration, object? model, ProjectColorOperationSnapshot operation)
            {
                this.adapter = adapter;
                this.anchor = anchor;
                this.registration = registration;
                this.model = model;
                Project = registration.Owner;
                Operation = operation;
            }
            internal bool IsCurrent(VideoInfo member, out string reason)
            {
                lock (adapter.gate)
                {
                    reason = "project-owner-unknown";
                    if (adapter.closed)
                    {
                        return false;
                    }

                    var live = adapter.LookupRenderOwner(member, out var id, out var owner);
                    if (!Operation.Contains(id))
                    {
                        return false;
                    }
                    // 差し替え前のシーン識別子が同じでも、再発行された所有者や別の所有者の借用は認めない。
                    // 既存の受付は同じ所有者に限り継続できる。
                    if (live && !ReferenceEquals(owner, Project))
                    {
                        reason = "project-owner-changed";
                        return false;
                    }
                    if (anchor is null || registration is null || registration.Closed ||
                        !adapter.projects.TryGetValue(anchor, out var exact) || !ReferenceEquals(exact, registration) ||
                        model is not null && adapter.closedModels.TryGetValue(model, out _))
                    {
                        return false;
                    }

                    return live || registration.Replaced;
                }
            }
            public void Dispose()
            {
                lock (adapter.gate)
                {
                    anchor = null;
                    registration = null;
                    model = null;
                }
            }
        }
        private bool LookupRenderOwner(VideoInfo member, out HostObjectId id, out ProjectOwnerHandle? owner)
        {
            id = identities.Get(member);
            return store.TryGetProjectOwner(id, out owner);
        }
        internal bool TryBeginRender(VideoInfo member, out RenderAdmission? admission, Guid? timelineId = null)
        {
            admission = null;
            lock (gate)
            {
                if (!TryGetOwner(member, out var owner) ||
                    !nativeProjects.TryGetValue(owner!.Project, out var native) || !ReferenceEquals(native.Owner, owner) || !native.Native.TryGetTarget(out var anchor) ||
                    !projects.TryGetValue(anchor, out var registration) || registration.Closed || registration.Replaced || !ReferenceEquals(registration.Owner, owner))
                {
                    return false;
                }

                if (registration.PreparedOnly && !preparedLoads.Any(value => value.CanRender(registration)))
                {
                    return false;
                }

                object? model = null;
                foreach (var pair in models)
                {
                    if (!ReferenceEquals(pair.Value.Owner, owner) || !ReferenceEquals(pair.Value.Anchor, anchor))
                    {
                        continue;
                    }

                    if (model is not null)
                    {
                        return false;
                    }

                    model = pair.Key;
                    if (!ReferenceEquals(ObserveModelScenes(model), pair.Value.Scenes))
                    {
                        return false;
                    }
                    UpdateSceneMembership(pair.Value, model);
                }
                var members = registration.Membership.Timelines;
                var timeline = members.FirstOrDefault(candidate => ReferenceEquals(candidate.VideoInfo, member));
                if (timeline is null || timelineId.HasValue && timeline.ID != timelineId.Value)
                {
                    return false;
                }
                var known = members.Select(candidate => identities.Get(candidate.VideoInfo)).Distinct()
                    .Where(id => store.TryGetProjectOwner(id, out var actual) && ReferenceEquals(actual, owner)).ToArray();
                var operation = store.CaptureOperation(owner, identities.Get(member), known, timeline.ID);
                admission = new(this, anchor, registration, model, operation);
                return true;
            }
        }
        private void SweepDeadProjects()
        {
            foreach (var pair in nativeModels.ToArray())
            {
                if (!pair.Value.Native.TryGetTarget(out _))
                {
                    if (pair.Value.Observer.TryGetTarget(out var observer))
                    {
                        observer.ScheduleClose();
                    }

                    if (pair.Value.Anchor.TryGetTarget(out var anchor))
                    {
                        CloseBinding(anchor, pair.Value.Owner);
                    }
                    else
                    {
                        store.CloseProject(pair.Value.Owner);
                        if (nativeProjects.TryGetValue(pair.Value.Owner.Project, out var current) && ReferenceEquals(current.Owner, pair.Value.Owner))
                        {
                            nativeProjects.Remove(pair.Value.Owner.Project);
                        }
                    }
                    nativeModels.Remove(pair.Key);
                }
            }

            foreach (var pair in nativeProjects.ToArray())
            {
                if (!pair.Value.Native.TryGetTarget(out _))
                {
                    store.CloseProject(pair.Value.Owner);
                    nativeProjects.Remove(pair.Key);
                }
            }
        }
        internal Scenes SaveSnapshot(Dictionary<string, SerializableToolState> states, Scenes scenes)
        {
            lock (gate)
            {
                Save(states, scenes);
                return scenes;
            }
        }
        internal void Save(Dictionary<string, SerializableToolState> states, Scenes scenes)
        {
            ArgumentNullException.ThrowIfNull(states);
            ArgumentNullException.ThrowIfNull(scenes);
            EffectContextObserver? observer;
            (ProjectColorSettings Settings, ProjectColorPolicyState State, ProjectColorDefinitionSnapshot Definitions) snapshot;
            var saving = scenes.Timelines;
            SerializableToolState? unreadable;
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                observer = AssociateObservedModels(scenes);
                ProjectOwnerHandle? owner = null;
                foreach (var timeline in saving)
                {
                    if (!TryGetOwner(timeline.VideoInfo, out var current))
                    {
                        throw new InvalidOperationException("Save contains unassociated native scene.");
                    }
                    if (owner is not null && !ReferenceEquals(owner, current))
                    {
                        throw new InvalidOperationException("Save combines different native Projects.");
                    }
                    owner = current;
                }

                if (owner is null || !nativeProjects.TryGetValue(owner.Project, out var native)
                    || !native.Native.TryGetTarget(out var anchor) || !projects.TryGetValue(anchor, out var registration)
                    || saving.Any(timeline => !registration.Membership.Timelines.Contains(timeline, ReferenceEqualityComparer.Instance)))
                {
                    throw new InvalidOperationException("Save has no matching native Project timelines.");
                }
                snapshot = store.CaptureSaveSnapshot(owner);
                unreadable = registration.UnreadableColor;
            }
            if (snapshot.Settings.SettingsReadError is null)
            {
                // 未対応版や不正な原文は、有効な設定を適用するまで保持する。
                var settings = snapshot.Settings;
                var liveTimelines = saving.Select(timeline => timeline.ID).ToHashSet();
                settings.Scenes = settings.Scenes.Where(pair => liveTimelines.Contains(pair.Key))
                    .ToDictionary(pair => pair.Key, pair => pair.Value);
                foreach (var id in liveTimelines)
                {
                    if (!settings.Scenes.ContainsKey(id))
                    {
                        settings.Scenes.Add(id, settings.SceneValue(id));
                    }
                }
                states[ProjectToolStateCodec.PolicyKey] = ProjectToolStateCodec.Prepare(settings, snapshot.Definitions);
            }
            else if (unreadable is not null)
            {
                // YMM4 のツール一覧から再構築した辞書に、読み取れなかった原文を戻す。
                states[ProjectToolStateCodec.PolicyKey] = unreadable;
            }

            observer?.ScheduleRefresh();
        }
        internal void Close(Project project)
        {
            lock (gate)
            {
                if (projects.TryGetValue(project, out var registration))
                {
                    registration.Closed = true;
                    projects.Remove(project);
                    nativeProjects.Remove(registration.Owner.Project);
                    store.CloseProject(registration.Owner);
                }
            }
        }
        public void Dispose()
        {
            EffectContextObserver[] observers;
            lock (gate)
            {
                if (closed)
                {
                    return;
                }

                closed = true;
                observers = CaptureEffectObservers();
                foreach (var pair in nativeProjects.Values)
                {
                    store.CloseProject(pair.Owner);
                }

                projects.Clear();
                nativeProjects.Clear();
                models.Clear();
                nativeModels.Clear();
                closedModels.Clear();
                preparedLoads.Clear();
            }
            foreach (var observer in observers)
            {
                observer.Close();
            }
        }
    }
}
