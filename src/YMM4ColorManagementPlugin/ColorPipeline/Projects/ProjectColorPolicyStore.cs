using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.FileWriter;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.ColorModel.Presets;
using YMM4ColorManagementPlugin.ColorModel.Catalog;
using YMM4ColorManagementPlugin.ColorPipeline.Effects;
using YMM4ColorManagementPlugin.ColorPipeline.Input.Placement;
using YMM4ColorManagementPlugin.PluginApi.Effects;

namespace YMM4ColorManagementPlugin.ColorPipeline.Projects
{
    /// <summary>中核の合成につき一つのストアです。プロジェクトとシーンの識別情報は中核が観測して渡します。
    /// 設定、編集中のエディター、ネイティブオブジェクトから所属を探索しません。</summary>
    internal sealed class ProjectColorPolicyStore : IDisposable
    {
        private static bool SameEffectiveProcessing(ProjectColorSettings a, ProjectColorSettings b) =>
            ProjectTimelineColorSettings.SameValues(a.Timeline, b.Timeline) && ProjectColorSettings.SameScenes(a, b) &&
            (!a.Timeline.FollowsOutput || (ProjectRgbSelection.SameValues(a.Output.Color, b.Output.Color) &&
                a.DefaultSdrWhiteNits == b.DefaultSdrWhiteNits && a.DefaultHdrPeakNits == b.DefaultHdrPeakNits));
        private sealed class Holder
        {
            internal readonly ProjectOwnerHandle Handle;
            internal ProjectColorOperationSnapshot.AcceptedColors Accepted = null!;
            internal ProjectColorSettings Settings => Accepted.Common;
            internal ProjectColorPolicyState State;
            internal readonly ProjectColorDefinitionOwner Definitions;
            internal readonly HashSet<HostObjectId> Scenes = [];
            internal Holder(ProjectColorPolicyStore store, HostObjectId project, ProjectColorSettings settings,
                ProjectColorDefinitionSnapshot definitions, ProjectColorPolicyState? savedState = null)
            {
                State = savedState?.Clone() ?? ProjectColorPolicyState.From(settings);
                var current = savedState is not null ? State.ApplyTo(settings) : settings;
                current.ValidateColorSpaces(definitions);
                Handle = new(store, project);
                Definitions = new(definitions);
                ReplaceSettings(current, State);
            }
            // 新しい設定の公開はストアのロックで保護する。
            // 確定済みの操作は、その後の編集や終了にかかわらず操作時点の値と準備結果を保持する。
            internal void ReplaceSettings(ProjectColorSettings settings, ProjectColorPolicyState state)
            {
                Accepted = new(settings, Definitions.Snapshot, Handle);
                State = state;
            }
        }
        private readonly object gate = new();
        private readonly Dictionary<HostObjectId, Holder> projects = [];
        private readonly Dictionary<HostObjectId, Holder> scenes = [];
        private ProjectColorSettings defaults;
        private readonly ProjectColorDefinitionSnapshot defaultDefinitions;
        private bool closed;
        internal ProjectColorPolicyStore(ProjectColorSettings? defaults = null, ProjectColorDefinitionSnapshot? defaultDefinitions = null)
        {
            this.defaults = Snapshot(defaults ?? new());
            this.defaultDefinitions = defaultDefinitions ?? new(SharedColorPresetCatalog.GetBuiltIn(), new ColorDefinitionCatalog(DefinitionScope.Project, []));
            this.defaults.ValidateColorSpaces(this.defaultDefinitions);
        }
        internal int ProjectCount
        {
            get
            {
                lock (gate)
                {
                    return projects.Count;
                }
            }
        }
        internal int SceneCount
        {
            get
            {
                lock (gate)
                {
                    return scenes.Count;
                }
            }
        }
        internal bool TryGetProjectOwner(HostObjectId member, out ProjectOwnerHandle? owner)
        {
            lock (gate)
            {
                RequireOpen();
                owner = scenes.TryGetValue(member, out var holder) ? holder.Handle : null;
                return owner is not null;
            }
        }
        internal void WithCurrentProject(HostObjectId member, ProjectOwnerHandle expected, Action accept)
        {
            lock (gate)
            {
                RequireOpen();
                if (!scenes.TryGetValue(member, out var holder) || !ReferenceEquals(holder.Handle, expected))
                {
                    throw new InvalidOperationException("Writer project closed before accepting the output.");
                }

                accept();
            }
        }

        internal ProjectColorSettings CaptureDefaults()
        {
            lock (gate)
            {
                RequireOpen();
                return Snapshot(defaults);
            }
        }
        internal (ProjectColorSettings Settings, ProjectColorDefinitionSnapshot Definitions) CaptureDefaultSnapshot()
        {
            lock (gate)
            {
                RequireOpen();
                return (Snapshot(defaults), defaultDefinitions);
            }
        }
        internal void ConfigureDefaults(ProjectColorSettings value)
        {
            ArgumentNullException.ThrowIfNull(value);
            var snapshot = Snapshot(value);
            lock (gate)
            {
                RequireOpen();
                snapshot.ValidateColorSpaces(defaultDefinitions);
                defaults = snapshot;
            }
        }
        internal ProjectOwnerHandle OpenProject(HostObjectId project, IReadOnlyList<HostObjectId> observedScenes,
            ProjectColorSettings settings, ProjectColorDefinitionSnapshot definitions, ProjectColorPolicyState? savedState = null)
        {
            ArgumentNullException.ThrowIfNull(settings);
            ArgumentNullException.ThrowIfNull(definitions);
            var members = ValidateMembers(project, observedScenes);
            var holder = new Holder(this, project, Snapshot(settings), definitions, savedState);
            lock (gate)
            {
                RequireOpen();
                if (projects.ContainsKey(project) || members.Any(scenes.ContainsKey))
                {
                    throw new InvalidOperationException("project-membership-already-owned");
                }

                projects.Add(project, holder);
                foreach (var scene in members)
                {
                    holder.Scenes.Add(scene);
                    scenes.Add(scene, holder);
                }
                return holder.Handle;
            }
        }
        // シーンの関連付けを追加する前に、中核が観測した一覧を全件検証する。
        internal bool AssociateMembers(ProjectOwnerHandle owner, IReadOnlyList<HostObjectId> observedScenes)
        {
            ArgumentNullException.ThrowIfNull(owner);
            var members = ValidateMembers(owner.Project, observedScenes);
            lock (gate)
            {
                RequireOpen();
                var holder = RequireOwner(owner);
                if (members.Any(scene => scenes.TryGetValue(scene, out var existing) && !ReferenceEquals(existing, holder)))
                {
                    return false;
                }

                foreach (var scene in members)
                {
                    if (holder.Scenes.Add(scene))
                    {
                        scenes.Add(scene, holder);
                    }
                }

                return true;
            }
        }
        internal bool TryCapture(HostObjectId scene, out ProjectColorSettings settings, out ProjectColorDefinitionOwner definitions)
        {
            lock (gate)
            {
                RequireOpen();
                if (scenes.TryGetValue(scene, out var holder))
                {
                    settings = Snapshot(holder.Settings);
                    definitions = holder.Definitions;
                    return true;
                }
                settings = null!;
                definitions = null!;
                return false;
            }
        }
        private bool TryReplaceSettingsCore(HostObjectId scene, ProjectColorSettings settings)
        {
            ArgumentNullException.ThrowIfNull(settings);
            var candidate = Snapshot(settings);
            lock (gate)
            {
                RequireOpen();
                if (!scenes.TryGetValue(scene, out var holder))
                {
                    return false;
                }

                candidate.ValidateColorSpaces(holder.Definitions.Snapshot);
                var previous = holder.Settings.Timeline;
                if (!SameEffectiveProcessing(candidate, holder.Settings))
                {
                    if (candidate.Timeline.Generation != previous.Generation)
                    {
                        return false;
                    }

                    candidate.Timeline.Generation = checked(previous.Generation + 1);
                }
                else if (candidate.Timeline.Generation != previous.Generation)
                {
                    return false;
                }

                var state = holder.State.UpdateKnownValues(candidate);
                candidate.Timeline = state.Timeline?.Clone() ?? new();
                holder.ReplaceSettings(candidate, state);
                return true;
            }
        }
        internal (ProjectColorSettings Settings, ProjectColorPolicyState State, ProjectColorDefinitionSnapshot Definitions)
            CaptureSaveSnapshot(ProjectOwnerHandle owner)
        {
            ArgumentNullException.ThrowIfNull(owner);
            lock (gate)
            {
                RequireOpen();
                var holder = RequireOwner(owner);
                var settings = Snapshot(holder.Settings);
                return (settings, holder.State.UpdateKnownValues(settings), holder.Definitions.Snapshot);
            }
        }

        internal ProjectColorContext CaptureEffectColorContext(ProjectOwnerHandle owner, Guid? timelineId = null)
        {
            ArgumentNullException.ThrowIfNull(owner);
            Lazy<ManagedEffectProjectColorContext> accepted;
            lock (gate)
            {
                RequireOpen();
                accepted = RequireOwner(owner).Accepted.ForTimeline(timelineId).EffectColor!;
            }
            return EffectProcessingProjection.GetFrameColorContext(accepted.Value)
                ?? throw new InvalidOperationException("The accepted project RGB context is unavailable.");
        }
        // 元に戻す操作、変更済み表示、再描画は中核が管理する。ここから返すのは編集結果と背景変更フラグ。
        private bool CommitOutputIntentCore(ProjectOwnerHandle owner, HostObjectId member, ProjectOutputIntent draft, out bool backgroundChanged)
        {
            ArgumentNullException.ThrowIfNull(owner);
            ArgumentNullException.ThrowIfNull(draft);
            lock (gate)
            {
                RequireOpen();
                var holder = RequireOwner(owner);
                backgroundChanged = false;
                if (!scenes.TryGetValue(member, out var actual) || !ReferenceEquals(actual, holder) || !draft.Background.IsValid)
                {
                    return false;
                }

                draft = ProjectOutputIntentEditing.FreezeValidated(draft);
                var current = holder.Settings;
                var candidate = ProjectOutputIntentEditing.Apply(current, draft);
                if (ProjectOutputIntentEditing.Equals(candidate, current))
                {
                    return false;
                }

                var changed = !ProjectBackgroundColorSettings.SameValues(candidate.Background, current.Background) || candidate.DefaultSdrWhiteNits != current.DefaultSdrWhiteNits;
                candidate.OutputIntentGeneration = checked(Math.Max(1, current.OutputIntentGeneration) + 1);
                var processingChanged = !SameEffectiveProcessing(candidate, current);
                candidate.ValidateColorSpaces(holder.Definitions.Snapshot);
                if (processingChanged)
                {
                    candidate.Timeline.Generation = checked(current.Timeline.Generation + 1);
                }

                var state = holder.State.UpdateKnownValues(candidate);
                holder.ReplaceSettings(candidate, state);
                backgroundChanged = changed || processingChanged;
                return true;
            }
        }
        // 共通値とシーンごとの上書きを一つの履歴として確定する。
        internal bool CommitProjectColor(ProjectOwnerHandle owner, HostObjectId member, ProjectColorSettings draft,
            ProjectColorSettings expected, out bool backgroundChanged)
        {
            ArgumentNullException.ThrowIfNull(owner);
            ArgumentNullException.ThrowIfNull(draft);
            ArgumentNullException.ThrowIfNull(expected);
            var candidate = ProjectColorSettingsNormalizer.Clone(draft);
            lock (gate)
            {
                RequireOpen();
                var holder = RequireOwner(owner);
                backgroundChanged = false;
                if (!scenes.TryGetValue(member, out var actual) || !ReferenceEquals(actual, holder))
                {
                    return false;
                }

                var current = holder.Settings;
                if (current.OutputIntentGeneration != expected.OutputIntentGeneration || current.Timeline.Generation != expected.Timeline.Generation ||
                    !ProjectOutputIntentEditing.EqualsProjectColor(current, expected))
                {
                    return false;
                }

                candidate.ValidateColorSpaces(holder.Definitions.Snapshot);
                bool outputChanged = !ProjectOutputIntentEditing.Equals(candidate, current) || !ProjectColorSettings.SameScenes(candidate, current);
                bool processingChanged = !SameEffectiveProcessing(candidate, current);
                if (!outputChanged && !processingChanged)
                {
                    return false;
                }

                candidate.OutputIntentGeneration = outputChanged ? checked(Math.Max(1, current.OutputIntentGeneration) + 1) : current.OutputIntentGeneration;
                candidate.Timeline.Generation = processingChanged ? checked(current.Timeline.Generation + 1) : current.Timeline.Generation;
                var state = holder.State.UpdateKnownValues(candidate);
                backgroundChanged = processingChanged || !ProjectBackgroundColorSettings.SameValues(candidate.Background, current.Background) || candidate.DefaultSdrWhiteNits != current.DefaultSdrWhiteNits;
                holder.ReplaceSettings(candidate, state);
                return true;
            }
        }
        internal bool TryReplaceSettings(HostObjectId scene, ProjectColorSettings settings)
            => TryReplaceSettingsCore(scene, settings);
        internal bool CommitOutputIntent(ProjectOwnerHandle owner, HostObjectId member, ProjectOutputIntent draft, out bool backgroundChanged)
            => CommitOutputIntentCore(owner, member, draft, out backgroundChanged);
        internal bool CommitProjectColor(ProjectOwnerHandle owner, HostObjectId member, ProjectOutputIntent draft, ProjectTimelineColorSettings processing, ProjectColorSettings expected, out bool backgroundChanged)
            => CommitProjectColor(owner, member,
                ProjectOutputIntentEditing.Apply(expected, ProjectOutputIntentEditing.FreezeValidated(draft), processing),
                expected, out backgroundChanged);

        internal Dictionary<Guid, ProjectSceneColorSettings> ReconcileScenes(ProjectOwnerHandle owner,
            IReadOnlyCollection<Guid> removed, IReadOnlyDictionary<Guid, ProjectSceneColorSettings> restored,
            IReadOnlyCollection<Guid> added, Guid? source)
        {
            lock (gate)
            {
                RequireOpen();
                var holder = RequireOwner(owner);
                var current = holder.Settings;
                var detached = new Dictionary<Guid, ProjectSceneColorSettings>();
                if (added.Count == 0 && !removed.Any(current.Scenes.ContainsKey))
                {
                    return detached;
                }

                var candidate = Snapshot(current);
                foreach (var id in removed)
                {
                    if (candidate.Scenes.Remove(id, out var value))
                    {
                        detached.Add(id, value);
                    }
                }
                var initial = source is { } sourceId ? current.SceneValue(sourceId) : ProjectSceneColorSettings.Capture(current);
                foreach (var id in added)
                {
                    candidate.Scenes[id] = restored.GetValueOrDefault(id, initial).Copy();
                }

                candidate.ValidateColorSpaces(holder.Definitions.Snapshot);
                candidate.Timeline.Generation = checked(current.Timeline.Generation + 1);
                holder.ReplaceSettings(candidate, holder.State.UpdateKnownValues(candidate));
                return detached;
            }
        }
        internal void CloseProject(ProjectOwnerHandle owner)
            => CloseProjectCore(owner);
        internal ProjectColorOperationSnapshot CaptureOperation(ProjectOwnerHandle owner, HostObjectId root, IReadOnlyList<HostObjectId> observedAliases, Guid? timelineId = null)
        {
            ArgumentNullException.ThrowIfNull(owner);
            var members = ValidateMembers(root, observedAliases);
            lock (gate)
            {
                RequireOpen();
                var holder = RequireOwner(owner);
                if (!members.Contains(root) || members.Any(scene => !scenes.TryGetValue(scene, out var owner) || !ReferenceEquals(owner, holder)))
                {
                    throw new InvalidOperationException("operation-scene-membership-mismatch");
                }

                return new(this, root, holder.Accepted, holder.Definitions, members, holder.Handle, timelineId);
            }
        }
        private void CloseProjectCore(ProjectOwnerHandle owner)
        {
            ArgumentNullException.ThrowIfNull(owner);
            lock (gate)
            {
                RequireOpen();
                if (!ReferenceEquals(owner.Store, this))
                {
                    throw new InvalidOperationException("project-owner-foreign-store");
                }

                if (!projects.TryGetValue(owner.Project, out var holder) || !ReferenceEquals(holder.Handle, owner))
                {
                    return;
                }

                projects.Remove(owner.Project);
                foreach (var scene in holder.Scenes)
                {
                    scenes.Remove(scene);
                }

                holder.Scenes.Clear();
            }
        }
        private static HashSet<HostObjectId> ValidateMembers(HostObjectId owner, IEnumerable<HostObjectId> identities)
        {
            if (!owner.IsValid)
            {
                throw new ArgumentException("Invalid membership owner.", nameof(owner));
            }

            ArgumentNullException.ThrowIfNull(identities);
            var values = new HashSet<HostObjectId>(identities);
            if (values.Count == 0 || values.Any(value => !value.IsValid || value.HostGeneration != owner.HostGeneration))
            {
                throw new ArgumentException("Invalid or foreign membership.", nameof(identities));
            }

            return values;
        }
        private static bool SameProcessing(ProjectTimelineColorSettings left, ProjectTimelineColorSettings right)
            => ProjectTimelineColorSettings.SameValues(left, right);
        private static ProjectColorSettings Snapshot(ProjectColorSettings value) => ProjectColorSettingsNormalizer.Normalize(ProjectColorSettingsNormalizer.Clone(value));
        private Holder RequireOwner(ProjectOwnerHandle owner)
        {
            if (!ReferenceEquals(owner.Store, this))
            {
                throw new InvalidOperationException("project-owner-foreign-store");
            }

            if (!projects.TryGetValue(owner.Project, out var holder) || !ReferenceEquals(holder.Handle, owner))
            {
                throw new InvalidOperationException("project-owner-closed-or-stale");
            }

            return holder;
        }
        private void RequireOpen() => ObjectDisposedException.ThrowIf(closed, this);
        public void Dispose()
        {
            lock (gate)
            {
                if (closed)
                {
                    return;
                }

                closed = true;
                scenes.Clear();
                projects.Clear();
            }
        }
    }
}
