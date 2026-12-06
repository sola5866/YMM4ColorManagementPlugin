using System.ComponentModel;
using System.Globalization;
using System.Windows.Threading;
using YMM4ColorManagementPlugin.ColorPipeline.Projects;
using YMM4ColorManagementPlugin.Integration.Composition;
using YMM4ColorManagementPlugin.Integration.Localization;
using YMM4ColorManagementPlugin.Integration.Projects;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Project;

namespace YMM4ColorManagementPlugin.Integration.Tools.ProjectColorSettings
{
    /// <summary>シーンごとの下書きと一覧の購読を管理します。</summary>
    public sealed partial class ProjectColorSettingsViewModel : Bindable, ITimelineToolViewModel
    {
        public sealed record SceneOption(Timeline Timeline, string DisplayName);

        private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
        private readonly HashSet<Timeline> observed = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<Timeline, SceneInput> texts = new(ReferenceEqualityComparer.Instance);
        private TimelineToolInfo? info;
        private Timeline? selected;
        private ProjectColorSettingsEditContext? context;
        private Ymm4ProjectAdapter? observedProjects;
        private bool attached;
        private string status = string.Empty;

        public IReadOnlyList<SceneOption> SceneOptions { get; private set; } = [];
        public Timeline? SelectedScene
        {
            get => selected;
            set
            {
                if (value is not null && observed.Contains(value) && !ReferenceEquals(selected, value))
                {
                    selected = value;
                    NotifyScene();
                }
            }
        }

        private bool HasRemovedInvalidInput => texts.Any(pair => !observed.Contains(pair.Key) && pair.Value.Invalid);
        public bool IsAvailable => selected is not null && context?.IsCurrent == true && !HasRemovedInvalidInput;
        public bool CanDiscardChanges => context is not null && (context.HasChanges || HasInvalidInputs || !context.IsCurrent);
        public string StatusText
        {
            get
            {
                if (context?.HasRemovedSceneChanges == true || HasRemovedInvalidInput)
                {
                    return IntegrationResources.ProjectOutputSceneRemoved;
                }

                return IsAvailable ? status : UnavailableMessage();
            }
        }
        public bool HasStatusText => StatusText.Length != 0;

        public void SetTimelineToolInfo(TimelineToolInfo value)
        {
            ArgumentNullException.ThrowIfNull(value);
            if (attached && info is not null && ReferenceEquals(info.Scenes, value.Scenes) && context?.Includes(value) == true)
            {
                info = value;
                UpdateScenes();
                return;
            }

            Detach();
            info = value;
            Attach();
        }

        internal void Attach()
        {
            if (attached || info is null)
            {
                return;
            }

            attached = true;
            info.Scenes.PropertyChanged += ScenesChanged;
            info.UndoRedoManager.Undoed += HistoryChanged;
            info.UndoRedoManager.Redoed += HistoryChanged;
            HostComposition.ToolAvailabilityChanged += HostChanged;
            Refresh();
        }

        internal void Detach()
        {
            if (attached && info is not null)
            {
                info.Scenes.PropertyChanged -= ScenesChanged;
                info.UndoRedoManager.Undoed -= HistoryChanged;
                info.UndoRedoManager.Redoed -= HistoryChanged;
                HostComposition.ToolAvailabilityChanged -= HostChanged;
            }

            foreach (var timeline in observed)
            {
                timeline.PropertyChanged -= TimelineNameChanged;
            }
            ObserveProjects(null);
            observed.Clear();
            SceneOptions = [];
            selected = null;
            attached = false;
            context = null;
            texts.Clear();
            status = string.Empty;
            NotifyList();
        }

        private void ScenesChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is null or "" or nameof(Scenes.Timelines))
            {
                var source = info?.Scenes;
                // ネイティブの一覧更新とモデル側の所属確定後に表示へ反映する。
                dispatcher.BeginInvoke(new Action(() =>
                {
                    if (attached && ReferenceEquals(source, info?.Scenes))
                    {
                        UpdateScenes();
                    }
                }));
            }
        }

        private void TimelineNameChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is null or "" or nameof(Timeline.Name))
            {
                ScenesChanged(sender, new(nameof(Scenes.Timelines)));
            }
        }

        private void UpdateScenes()
        {
            var timelines = info!.Scenes.Timelines;
            var live = timelines.ToHashSet(ReferenceEqualityComparer.Instance);
            foreach (var old in observed.Where(timeline => !live.Contains(timeline)).ToArray())
            {
                old.PropertyChanged -= TimelineNameChanged;
                observed.Remove(old);
            }

            foreach (var timeline in timelines)
            {
                if (observed.Add(timeline))
                {
                    timeline.PropertyChanged += TimelineNameChanged;
                }
            }

            var duplicates = timelines.GroupBy(timeline => timeline.Name).Where(group => group.Count() > 1)
                .Select(group => group.Key).ToHashSet();
            SceneOptions = timelines.Select((timeline, index) => new SceneOption(timeline, duplicates.Contains(timeline.Name)
                ? $"{timeline.Name} ({index + 1})" : timeline.Name)).ToArray();
            if (selected is null || !observed.Contains(selected))
            {
                selected = observed.Contains(info.Timeline) ? info.Timeline : timelines.FirstOrDefault();
            }

            context?.RefreshMembership();
            NotifyList();
        }

        private void HistoryChanged(object? sender, EventArgs e)
        {
            if (context?.HasChanges == true || HasInvalidInputs)
            {
                UpdateScenes();
                SetStatus(context?.Draft.SettingsReadError ?? string.Empty);
            }
            else
            {
                Refresh();
            }
        }

        private void HostChanged()
        {
            if (!dispatcher.CheckAccess())
            {
                dispatcher.BeginInvoke(new Action(HostChanged));
                return;
            }
            if (attached)
            {
                Refresh();
            }
        }

        private void ObserveProjects(Ymm4ProjectAdapter? projects)
        {
            if (ReferenceEquals(observedProjects, projects))
            {
                return;
            }
            if (observedProjects is not null)
            {
                observedProjects.ProjectBound -= ProjectBound;
            }
            observedProjects = projects;
            if (observedProjects is not null)
            {
                observedProjects.ProjectBound += ProjectBound;
            }
        }

        private void ProjectBound(Scenes scenes, Timeline? active)
        {
            // YMM4 は読込み完了前にタイムライン切替を通知する。所有者を確定してから編集を始める。
            dispatcher.BeginInvoke(new Action(() =>
            {
                if (attached && ReferenceEquals(info?.Scenes, scenes))
                {
                    selected = active;
                    Refresh();
                }
            }));
        }

        internal void Refresh()
        {
            context = null;
            texts.Clear();
            if (attached && info is not null)
            {
                var host = HostComposition.CurrentForTools;
                ObserveProjects(host?.Projects);
                var member = info.Scenes.Timelines.Contains(info.Timeline, ReferenceEqualityComparer.Instance)
                    ? info.Timeline : info.Scenes.Timelines.FirstOrDefault();
                if (host is not null && member is not null)
                {
                    context = ProjectColorSettingsEditContext.Capture(host, member.VideoInfo, info.UndoRedoManager);
                }
                UpdateScenes();
            }
            SetStatus(context?.Draft.SettingsReadError ?? string.Empty);
            NotifyScene();
        }

        internal bool Apply()
        {
            if (!IsAvailable)
            {
                NotifyScene();
                return false;
            }

            foreach (var option in SceneOptions)
            {
                if (texts.TryGetValue(option.Timeline, out var value) && value.ErrorField is { } label)
                {
                    SetStatus(string.Format(CultureInfo.CurrentCulture, IntegrationResources.SceneFieldInvalid, option.DisplayName, label));
                    return false;
                }
                try { context!.ValidateScene(option.Timeline); }
                catch (Exception error) when (error is ArgumentException or System.IO.InvalidDataException or NotSupportedException)
                {
                    SetStatus(string.Format(CultureInfo.CurrentCulture, IntegrationResources.SceneFieldInvalid, option.DisplayName, error.Message));
                    return false;
                }
            }

            try
            {
                context!.Apply();
                Refresh();
                return true;
            }
            catch (Exception error)
            {
                System.Diagnostics.Trace.WriteLine("Project color tool apply: " + error);
                SetStatus(IntegrationResources.ProjectOutputApplyFailed);
                NotifyScene();
                return false;
            }
        }

        private string UnavailableMessage() => selected is null ? IntegrationResources.ProjectOutputOpenProject
            : context is null ? IntegrationResources.ProjectOutputUnavailable : IntegrationResources.ProjectOutputChanged;

        private void SetStatus(string value)
        {
            status = value;
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(HasStatusText));
        }

        private void NotifyList()
        {
            OnPropertyChanged(nameof(SceneOptions));
            NotifyScene();
        }
    }
}
