using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using YMM4ColorManagementPlugin.ColorPipeline.Projects;
using YMM4ColorManagementPlugin.Integration.Composition;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.UndoRedo;
using ColorSettings = YMM4ColorManagementPlugin.ColorPipeline.Projects.ProjectColorSettings;

namespace YMM4ColorManagementPlugin.Integration.Tools.ProjectColorSettings
{
    /// <summary>既存プロジェクトの出力設定を編集する一回分の下書きです。
    /// パイプラインから同じ所有者を借り、エディターだけを根拠に所属を判断しません。</summary>
    internal sealed class ProjectColorSettingsEditContext : IProjectColorSettingsEditContext
    {
        private static readonly PropertyInfo saved = typeof(Project).Assembly.GetType("YukkuriMovieMaker.Project.MainModel", true)!
            .GetProperty("IsProjectFileSaved", BindingFlags.Instance | BindingFlags.Public) ?? throw new NotSupportedException("Native dirty service absent.");
        private readonly HostComposition host;
        private readonly Scenes projectScenes;
        private readonly Dictionary<Guid, Timeline> editedSceneIdentities;
        private readonly ProjectOwnerHandle owner;
        private readonly object model;
        private readonly UndoRedoManager history;
        private ColorSettings baseline;
        private Timeline[] baselineTimelines;
        internal Action? AfterHostObservedForTests
        {
            get; set;
        }
        public YMM4ColorManagementPlugin.ColorPipeline.Projects.ProjectColorSettings Draft
        {
            get;
        }
        public ProjectTimelineColorSettings TimelineDraft => Draft.Timeline;
        public ProjectColorDefinitionSnapshot Definitions
        {
            get;
        }
        public bool HasChanges => !ProjectOutputIntentEditing.EqualsProjectColor(Draft, baseline);
        internal int ChangedSceneCount => editedSceneIdentities.Keys.Count(SceneHasChanges);
        internal bool HasRemovedSceneChanges => editedSceneIdentities.Any(pair => SceneHasChanges(pair.Key)
            && !projectScenes.Timelines.Contains(pair.Value, ReferenceEqualityComparer.Instance));

        private bool SceneHasChanges(Guid id) =>
            !ProjectSceneColorSettings.SameValues(Draft.Scenes.GetValueOrDefault(id), baseline.Scenes.GetValueOrDefault(id));
        private ProjectColorSettingsEditContext(HostComposition host, Scenes scenes, ProjectOwnerHandle owner, object model,
            UndoRedoManager history, ColorSettings settings, ProjectColorDefinitionSnapshot definitions)
        {
            this.host = host;
            projectScenes = scenes;
            editedSceneIdentities = [];
            this.owner = owner;
            this.model = model;
            this.history = history;
            baseline = settings;
            baselineTimelines = scenes.Timelines.ToArray();
            Definitions = definitions;
            Draft = ProjectColorSettingsNormalizer.Clone(settings);
        }
        internal static ProjectColorSettingsEditContext? Capture(HostComposition host, VideoInfo scene, UndoRedoManager history, Action? afterHostObservedForTests = null)
        {
            try
            {
                if (!ReferenceEquals(host, HostComposition.CurrentForTools))
                {
                    return null;
                }

                afterHostObservedForTests?.Invoke();
                if (!host.Projects.TryGetOwner(scene, out var owner) || owner is null
                    || !host.Projects.TryGetEditingModel(owner, scene, out var model, out var scenes) || model is null
                    || !ReferenceEquals(scenes!.UndoRedoManager, history)
                    || !host.Policies.TryCapture(host.Identities.Get(scene), out _, out _))
                {
                    return null;
                }
                // モデルはネイティブ側が所有する。このアダプターが使うのは対象モデルの変更状態セッターだけ。
                if (saved.PropertyType != typeof(bool) || saved.SetMethod is not { IsPrivate: true } || !saved.DeclaringType!.IsInstanceOfType(model))
                {
                    return null;
                }

                var snapshot = host.Policies.CaptureSaveSnapshot(owner);
                return new(host, scenes!, owner, model, history, snapshot.Settings, snapshot.Definitions);
            }
            catch (ObjectDisposedException) { return null; }
        }
        public bool IsCurrent
        {
            get
            {
                try
                {
                    if (!ReferenceEquals(host, HostComposition.CurrentForTools))
                    {
                        return false;
                    }

                    AfterHostObservedForTests?.Invoke();
                    return TryGetCurrent(out _, out var settings) && Matches(settings, baseline)
                        && !HasRemovedSceneChanges;
                }
                catch (ObjectDisposedException) { return false; }
            }
        }
        internal bool Includes(TimelineToolInfo info) => ReferenceEquals(info.Scenes, projectScenes)
            && ReferenceEquals(info.UndoRedoManager, history)
            && projectScenes.Timelines.Contains(info.Timeline, ReferenceEqualityComparer.Instance)
            && TryGetCurrent(out _, out _);

        internal void EditScene(Timeline timeline, ProjectSceneColorSettings value)
        {
            if (ProjectSceneColorSettings.SameValues(value, baseline.SceneValue(timeline.ID))
                && !baseline.Scenes.ContainsKey(timeline.ID))
            {
                Draft.Scenes.Remove(timeline.ID);
            }
            else
            {
                Draft.Scenes[timeline.ID] = value;
            }

            if (SceneHasChanges(timeline.ID))
            {
                editedSceneIdentities.TryAdd(timeline.ID, timeline);
            }
            else
            {
                // 値を元に戻したシーンの実体を、次の編集に持ち越さない。
                editedSceneIdentities.Remove(timeline.ID);
            }
        }

        // 一覧だけが変わった場合は下書きを維持し、新しいシーンの確定値を取り込む。
        internal void RefreshMembership()
        {
            if (!TryGetCurrent(out _, out var current))
            {
                return;
            }

            var live = projectScenes.Timelines;
            if (baselineTimelines.SequenceEqual(live, ReferenceEqualityComparer.Instance))
            {
                return;
            }

            if (!ProjectOutputIntentEditing.Equals(baseline, current)
                || !ProjectTimelineColorSettings.SameValues(baseline.Timeline, current.Timeline)
                || baselineTimelines.Where(timeline => live.Contains(timeline, ReferenceEqualityComparer.Instance)).Any(timeline =>
                    !ProjectSceneColorSettings.SameValues(baseline.SceneValue(timeline.ID), current.SceneValue(timeline.ID)))
                || HasRemovedSceneChanges)
            {
                return;
            }

            var drafts = editedSceneIdentities.Keys.Where(SceneHasChanges).ToDictionary(id => id, Draft.SceneValue);
            baseline = current;
            baselineTimelines = live.ToArray();
            Draft.Scenes = ProjectColorSettingsNormalizer.CloneScenes(current);
            foreach (var (id, draft) in drafts)
            {
                Draft.Scenes[id] = draft;
            }
        }

        internal void ValidateScene(Timeline timeline)
            => Draft.ForScene(timeline.ID).ValidateColorSpaces(Definitions);

        private static bool Matches(ColorSettings current, ColorSettings expected)
            => current.OutputIntentGeneration == expected.OutputIntentGeneration
            && current.Timeline.Generation == expected.Timeline.Generation
            && ProjectOutputIntentEditing.EqualsProjectColor(current, expected);

        private bool TryGetCurrent(out VideoInfo? member, out ColorSettings settings)
        {
            member = null;
            settings = null!;
            if (!ReferenceEquals(host, HostComposition.CurrentForTools))
            {
                return false;
            }

            foreach (var timeline in projectScenes.Timelines)
            {
                var video = timeline.VideoInfo;
                if (host.Projects.TryGetOwner(video, out var actual) && ReferenceEquals(actual, owner)
                    && host.Projects.TryGetEditingModel(owner, video, out var current, out var scenes)
                    && ReferenceEquals(current, model) && ReferenceEquals(scenes, projectScenes)
                    && host.Policies.TryCapture(host.Identities.Get(video), out settings, out _))
                {
                    member = video;
                    return true;
                }
            }
            return false;
        }

        public bool Apply()
        {
            if (!IsCurrent)
            {
                throw new InvalidOperationException("project-output-editor-stale");
            }

            var applied = ProjectColorSettingsNormalizer.Clone(Draft);
            applied.SettingsReadError = null;
            applied.ValidateColorSpaces(Definitions);
            if (ProjectOutputIntentEditing.EqualsProjectColor(applied, baseline))
            {
                return false;
            }
            // 変更済みの通知はネイティブコールバックを起こす場合があり、失敗することもある。
            // 設定を書き換える前に通知し、その後で所属を照合し直す。
            // 失敗時は変更済み状態が残り得る。確定していない設定を保存済みとして公開しない。
            saved.SetValue(model, false);
            if (!IsCurrent)
            {
                throw new InvalidOperationException("project-output-editor-stale");
            }

            history.Record();
            if (!IsCurrent || !TryGetCurrent(out var member, out _))
            {
                throw new InvalidOperationException("project-output-editor-stale");
            }

            if (!host.Policies.CommitProjectColor(owner, host.Identities.Get(member!), applied, baseline, out _))
            {
                throw new InvalidOperationException("project-output-editor-not-committed");
            }

            var previous = baseline;
            history.AddCommand(new UndoRedoActionCommand(() => Restore(previous, applied), () => Restore(applied, previous)));
            history.Record();
            NotifyEffects();
            _ = host.Reprocess.Request();
            return true;
        }
        private void Restore(ColorSettings value, ColorSettings before)
        {
            if (!TryGetCurrent(out _, out var observed))
            {
                throw new InvalidOperationException("project-output-history-stale");
            }
            saved.SetValue(model, false);
            if (!TryGetCurrent(out var member, out var current) || !Matches(current, observed))
            {
                throw new InvalidOperationException("project-output-history-stale");
            }

            // 履歴の対象になったシーンだけを戻し、後で復元されたシーンの設定を保持する。
            var restored = ProjectColorSettingsNormalizer.Clone(value);
            restored.Scenes = ProjectColorSettingsNormalizer.Clone(current).Scenes;
            foreach (var id in value.Scenes.Keys.Union(before.Scenes.Keys))
            {
                value.Scenes.TryGetValue(id, out var next);
                before.Scenes.TryGetValue(id, out var prior);
                if (!ProjectSceneColorSettings.SameValues(next, prior))
                {
                    if (!editedSceneIdentities.TryGetValue(id, out var timeline)
                        || !projectScenes.Timelines.Contains(timeline, ReferenceEqualityComparer.Instance))
                    {
                        continue;
                    }
                    if (next is null)
                    {
                        restored.Scenes.Remove(id);
                    }
                    else
                    {
                        restored.Scenes[id] = next;
                    }
                }
            }
            if (ProjectOutputIntentEditing.EqualsProjectColor(restored, current))
            {
                return;
            }
            if (!host.Policies.CommitProjectColor(owner, host.Identities.Get(member!), restored, current, out _))
            {
                throw new InvalidOperationException("project-output-history-not-committed");
            }

            NotifyEffects();
            _ = host.Reprocess.Request();
        }
        private void NotifyEffects() => host.Projects.NotifyProjectColorContext(owner);
    }
}
