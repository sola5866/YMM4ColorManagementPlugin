using System.ComponentModel;
using System.Windows.Threading;
using YMM4ColorManagementPlugin.ColorPipeline.Projects;
using YMM4ColorManagementPlugin.Integration.Composition;
using YMM4ColorManagementPlugin.Integration.VideoEffects;
using YMM4ColorManagementPlugin.Integration.VideoEffects.Updates;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YukkuriMovieMaker.Plugin.Effects;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;

namespace YMM4ColorManagementPlugin.Integration.Projects
{
    internal sealed partial class Ymm4ProjectAdapter
    {
        private enum EffectListKind
        {
            Item, TransitionBefore, TransitionAfter, Face
        }
        private sealed record EffectPlacement(Timeline Timeline, IItem Item, EffectListKind List,
            IVideoEffect[] Preceding, bool HasWorkingInput, Guid? ReferencedScene)
        {
            internal bool Matches(EffectPlacement other) => ReferenceEquals(Timeline, other.Timeline)
                && ReferenceEquals(Item, other.Item) && List == other.List && HasWorkingInput == other.HasWorkingInput
                && ReferencedScene == other.ReferencedScene
                && Preceding.SequenceEqual(other.Preceding, ReferenceEqualityComparer.Instance);
        }
        private sealed record PlacementColors(ProjectColorContext Project, RgbColorDescription? Input, bool Mixed)
        {
            internal bool SameInput(PlacementColors other) => Input is null || other.Input is null
                ? Input is null && other.Input is null : SameRgb(Input, other.Input);

            internal VideoEffectPlacementContext Create(long revision, EffectPlacement[] placements)
                => new(Project, revision, !Mixed && placements.All(row => row.HasWorkingInput),
                    placements.Any(row => row.List == EffectListKind.Face))
                {
                    KnownInputColor = Input,
                    HasMixedTimelineSettings = Mixed
                };
        }
        private static bool SameRgb(RgbColorDescription a, RgbColorDescription b)
            => a.Encoding.Equals(b.Encoding) && a.Pixels == b.Pixels && a.Semantics == b.Semantics;

        private static PlacementColors ResolvePlacementColors(EffectPlacement[] placements, ProjectColorContext common,
            IReadOnlyDictionary<Guid, ProjectColorContext> timelines)
        {
            var project = timelines[placements[0].Timeline.ID];
            var mixed = placements.Any(row =>
            {
                var current = timelines[row.Timeline.ID];
                return !SameRgb(project.WorkingColor, current.WorkingColor)
                    || project.InputSdrWhiteNits != current.InputSdrWhiteNits
                    || project.TimelineHdrTargetPeakNits != current.TimelineHdrTargetPeakNits;
            });
            RgbColorDescription? ReadInput(EffectPlacement row)
            {
                if (row.HasWorkingInput)
                {
                    return timelines[row.Timeline.ID].WorkingColor;
                }
                return row.ReferencedScene is { } id && row.Preceding.All(effect => !effect.IsEnabled)
                    && timelines.TryGetValue(id, out var child) ? child.WorkingColor : null;
            }

            var input = ReadInput(placements[0]);
            if (input is not null && placements.Skip(1).Any(row => ReadInput(row) is not { } other || !SameRgb(input, other)))
            {
                input = null;
            }
            return new(mixed ? common : project, input, mixed);
        }
        private Dictionary<Guid, ProjectColorContext> CaptureTimelineEffectColors(ProjectOwnerHandle owner, IEnumerable<Timeline> timelines)
            => timelines.DistinctBy(timeline => timeline.ID).ToDictionary(timeline => timeline.ID,
                timeline => store.CaptureEffectColorContext(owner, timeline.ID));
        private static long effectPlacementRevision;
        internal static long CurrentEffectPlacementRevision => Volatile.Read(ref effectPlacementRevision);

        private static IEnumerable<(IItem Item, EffectListKind Kind, IReadOnlyList<IVideoEffect> Effects)> EnumerateEffectLists(Timeline timeline)
        {
            foreach (var item in timeline.Items)
            {
                if (item is IVideoItem video)
                {
                    yield return (item, EffectListKind.Item, video.VideoEffects);
                }

                if (item is TransitionItem transition)
                {
                    yield return (item, EffectListKind.TransitionBefore, transition.BeforeVideoEffects);
                    yield return (item, EffectListKind.TransitionAfter, transition.AfterVideoEffects);
                }
                var faceEffects = item switch
                {
                    TachieFaceItem face => face.TachieFaceEffects,
                    VoiceItem voice => voice.TachieFaceEffects,
                    _ => null,
                };
                if (faceEffects is not null)
                {
                    yield return (item, EffectListKind.Face, faceEffects);
                }
            }
        }
        private static IEnumerable<(IVideoEffect Effect, EffectPlacement Placement)> EnumerateEffectPlacements(Timeline timeline)
        {
            foreach (var (item, list, effects) in EnumerateEffectLists(timeline))
            {
                var working = list is EffectListKind.TransitionBefore or EffectListKind.TransitionAfter
                    || list == EffectListKind.Item && item is GroupItem;
                for (var i = 0; i < effects.Count; i++)
                {
                    var effect = effects[i];
                    var child = list == EffectListKind.Item && item is SceneItem scene ? scene.SceneId : (Guid?)null;
                    yield return (effect, new(timeline, item, list, effects.Take(i).ToArray(), working, child));
                    if (working && effect.IsEnabled
                        && effect is IColorEffectPlacementObserver)
                    {
                        working = false;
                    }
                }
            }
        }
        private static bool MayChangeEffectOutput(IVideoEffect effect, string propertyName)
        {
            if (effect is not IColorEffectPlacementObserver observer)
            {
                return false;
            }

            try
            {
                PluginApiContract.RequireCompatibleAssembly(effect.GetType());
                return observer.MayChangeOutput(propertyName);
            }
            catch (Exception error)
            {
                YukkuriMovieMaker.Commons.Log.Default.Write("Color Management: effect edit classification failed; refreshing its successors.", error);
                return true;
            }
        }

        private static void NotifyEffectPlacement(IVideoEffect effect, VideoEffectPlacementContext? placement)
        {
            if (effect is IColorEffectPlacementObserver observer)
            {
                PluginApiContract.RequireCompatibleAssembly(effect.GetType());
                observer.OnPlacementChanged(placement is null ? null : ColorEffectObservation.Placement(placement));
            }
        }

        private static bool ContainsEffect(Timeline timeline, IVideoEffect effect)
            => EnumerateEffectLists(timeline).Any(row => row.Effects.Contains(effect, ReferenceEqualityComparer.Instance));

        private bool effectNotificationsClosed;
        // アダプターのロック中に呼ばれる。モデルが回収された後も、外部が保持するシーンを弱参照の行で扱える。
        private EffectContextObserver[] CaptureEffectObservers() => models.Select(pair => pair.Value.Observer!)
            .Concat(nativeModels.Values.Select(value => value.Observer.TryGetTarget(out var observer) ? observer : null).OfType<EffectContextObserver>())
            .Distinct(ReferenceEqualityComparer.Instance).Cast<EffectContextObserver>().ToArray();
        internal void StopEffectNotifications()
        {
            EffectContextObserver[] observers;
            lock (gate)
            {
                if (effectNotificationsClosed)
                {
                    return;
                }

                effectNotificationsClosed = true;
                observers = CaptureEffectObservers();
            }
            foreach (var observer in observers)
            {
                observer.Close();
            }
        }
        private bool ObserveEffects(object model, ModelBinding binding,
            out Dictionary<IVideoEffect, (EffectPlacement[] Rows, PlacementColors Color)> effects,
            out INotifyPropertyChanged[] sources, out ProjectColorContext? context)
        {
            lock (gate)
            {
                effects = new(ReferenceEqualityComparer.Instance);
                sources = [];
                context = null;
                if (closed || effectNotificationsClosed || !IsLiveNotificationBinding(model, binding))
                {
                    return false;
                }

                var timelines = binding.Scenes.Timelines.ToArray();
                UpdateSceneMembership(binding, model);
                var members = timelines.Where(value => IsNotificationMember(binding, value)).ToArray();
                context = store.CaptureEffectColorContext(binding.Owner);
                var colors = CaptureTimelineEffectColors(binding.Owner, members);
                foreach (var group in members.SelectMany(EnumerateEffectPlacements).GroupBy(row => row.Effect,
                    (IEqualityComparer<IVideoEffect>)ReferenceEqualityComparer.Instance))
                {
                    var rows = group.Select(row => row.Placement).ToArray();
                    effects.Add(group.Key, (rows, ResolvePlacementColors(rows, context, colors)));
                }

                sources = new object[] { model, binding.Scenes }.Concat(timelines).Concat(timelines.SelectMany(value => value.Items))
                    .Concat(effects.Keys).OfType<INotifyPropertyChanged>()
                    .Distinct(ReferenceEqualityComparer.Instance).Cast<INotifyPropertyChanged>().ToArray();
                return true;
            }
        }
        private bool IsLiveNotificationBinding(object model, ModelBinding binding) => models.TryGetValue(model, out var current) && ReferenceEquals(current, binding)
            && ReferenceEquals(ObserveModelScenes(model), binding.Scenes) && projects.TryGetValue(binding.Anchor, out var registration)
            && !registration.Closed && !registration.Replaced && ReferenceEquals(registration.Owner, binding.Owner);
        private bool IsNotificationMember(ModelBinding binding, Timeline timeline) => store.TryGetProjectOwner(identities.Get(timeline.VideoInfo), out var owner)
            ? ReferenceEquals(owner, binding.Owner) : ReferenceEquals(ObserveUnassociatedMember(timeline.VideoInfo), binding);
        private bool IsObservedEffect(object model, ModelBinding binding, IVideoEffect effect)
        {
            lock (gate)
            {
                return !closed && !effectNotificationsClosed && IsLiveNotificationBinding(model, binding)
                && binding.Scenes.Timelines.Any(timeline => IsNotificationMember(binding, timeline)
                    && ContainsEffect(timeline, effect));
            }
        }
        private bool IsEffectObservedElsewhere(IVideoEffect effect)
        {
            var published = HostComposition.CurrentForTools;
            if (published is not null && !ReferenceEquals(published.Projects, this))
            {
                return true;
            }

            lock (gate)
            {
                return !closed && !effectNotificationsClosed && models.Any(pair => IsLiveNotificationBinding(pair.Key, pair.Value)
                && pair.Value.Scenes.Timelines.Any(timeline => IsNotificationMember(pair.Value, timeline)
                    && ContainsEffect(timeline, effect)));
            }
        }

        // 購読の寿命は既存のモデル接続に合わせる。描画側や別のエフェクト登録表からは管理しない。
        private sealed class EffectContextObserver
        {
            private readonly Ymm4ProjectAdapter adapter;
            private readonly WeakReference<object> model;
            private readonly ModelBinding binding;
            private readonly Dispatcher? dispatcher;
            private readonly object gate = new();
            private WeakReference<INotifyPropertyChanged>[] subscriptions = [];
            private sealed record PlacementState(EffectPlacement[] Placements, PlacementColors Color, long Revision);
            private readonly record struct Notification(VideoEffectPlacementContext? Placement, long Generation);
            private readonly record struct SubscriptionChange(EffectContextObserver Observer, object? Sender, PropertyChangedEventArgs Args);
            [ThreadStatic] private static int subscriptionUpdateDepth;
            [ThreadStatic] private static List<SubscriptionChange>? subscriptionChanges;
            private Dictionary<IVideoEffect, PlacementState> seen = new(ReferenceEqualityComparer.Instance);
            private readonly Dictionary<IVideoEffect, Notification> pending = new(ReferenceEqualityComparer.Instance);
            private readonly Dictionary<IVideoEffect, long> latest = new(ReferenceEqualityComparer.Instance);
            private readonly Dictionary<IVideoEffect, bool> classifyingEdits = new(ReferenceEqualityComparer.Instance);
            private ProjectColorContext? lastContext;
            private long generation;
            private bool closed, publishing;
            internal EffectContextObserver(Ymm4ProjectAdapter adapter, object model, ModelBinding binding)
            {
                this.adapter = adapter;
                this.model = new(model);
                this.binding = binding;
                dispatcher = binding.UiDispatcher;
            }
            private void Changed(object? sender, PropertyChangedEventArgs args)
            {
                // 共有エフェクトの別の監視者に届く通知も、購読更新を終えてから処理する。
                if (subscriptionUpdateDepth != 0)
                {
                    (subscriptionChanges ??= []).Add(new(this, sender, args));
                    return;
                }

                if (sender is IVideoEffect effect)
                {
                    RefreshAfterEdit(effect, args.PropertyName);
                }
                else if (args.PropertyName is null or "" or nameof(Scenes.Timelines) or nameof(Timeline.Items) or "Scenes"
                    or nameof(IVideoItem.VideoEffects) or nameof(TransitionItem.BeforeVideoEffects) or nameof(TransitionItem.AfterVideoEffects)
                    or nameof(TachieFaceItem.TachieFaceEffects) or nameof(SceneItem.SceneId))
                {
                    Refresh();
                }
            }

            private void RefreshAfterEdit(IVideoEffect effect, string? propertyName)
            {
                lock (gate)
                {
                    if (closed)
                    {
                        return;
                    }

                    if (!classifyingEdits.TryAdd(effect, false))
                    {
                        classifyingEdits[effect] = true;
                        return;
                    }
                }
                bool refresh, anotherEdit;
                try
                {
                    refresh = propertyName is null or "" or nameof(IVideoEffect.IsEnabled)
                        || MayChangeEffectOutput(effect, propertyName);
                }
                finally
                {
                    lock (gate)
                    {
                        classifyingEdits.Remove(effect, out anotherEdit);
                    }
                }
                // 判定中に届いた編集は再分類せず、現在の配置で後続を一度だけ無効化する。
                if (refresh || anotherEdit)
                {
                    Refresh(effect);
                }
            }

            internal void Refresh() => Refresh(null);

            private void Refresh(IVideoEffect? edited)
            {
                if (!model.TryGetTarget(out var native))
                {
                    Close();
                    return;
                }
                List<SubscriptionChange>? deferred;
                lock (gate)
                {
                    if (closed || !adapter.ObserveEffects(native, binding, out var effects, out var sources, out var context))
                    {
                        return;
                    }

                    deferred = UpdateSubscriptions(sources);
                    var changedContext = lastContext is null || context!.Project != lastContext.Project
                        || context.OutputGeneration != lastContext.OutputGeneration
                        || context.ProcessingGeneration != lastContext.ProcessingGeneration;
                    lastContext = context;
                    var next = new Dictionary<IVideoEffect, PlacementState>(ReferenceEqualityComparer.Instance);
                    foreach (var removed in seen.Keys)
                    {
                        if (!effects.ContainsKey(removed))
                        {
                            Queue(removed, null);
                        }
                    }

                    foreach (var (effect, (placements, color)) in effects)
                    {
                        var invalidated = !seen.TryGetValue(effect, out var previous)
                            || previous.Placements.Length != placements.Length
                            || !previous.Placements.Zip(placements).All(pair => pair.First.Matches(pair.Second))
                            || !previous.Color.SameInput(color) || previous.Color.Mixed != color.Mixed
                            || edited is not null && placements.Any(row => row.Preceding.Contains(edited, ReferenceEqualityComparer.Instance));
                        var revision = invalidated ? Interlocked.Increment(ref effectPlacementRevision) : previous!.Revision;
                        next.Add(effect, new(placements, color, revision));
                        if (changedContext || invalidated)
                        {
                            Queue(effect, color.Create(revision, placements));
                        }
                    }
                    seen = next;
                }
                ReplaySubscriptionChanges(deferred);
                Drain();
            }

            private List<SubscriptionChange>? UpdateSubscriptions(INotifyPropertyChanged[] sources)
            {
                // 編集やプロジェクト色の変更で監視対象の実体が同じなら、既存の購読を使う。
                if (sources.Length == subscriptions.Length)
                {
                    var index = 0;
                    while (index < sources.Length && subscriptions[index].TryGetTarget(out var current)
                        && ReferenceEquals(sources[index], current))
                    {
                        index++;
                    }

                    if (index == sources.Length)
                    {
                        return null;
                    }
                }

                List<SubscriptionChange>? changes = null;
                subscriptionUpdateDepth++;
                try
                {
                    foreach (var reference in subscriptions)
                    {
                        if (reference.TryGetTarget(out var source))
                        {
                            source.PropertyChanged -= Changed;
                        }
                    }

                    subscriptions = sources.Select(source => new WeakReference<INotifyPropertyChanged>(source)).ToArray();
                    foreach (var source in sources)
                    {
                        source.PropertyChanged += Changed;
                    }
                }
                finally
                {
                    if (--subscriptionUpdateDepth == 0)
                    {
                        changes = subscriptionChanges;
                        subscriptionChanges = null;
                    }
                }
                return changes;
            }

            private static void ReplaySubscriptionChanges(List<SubscriptionChange>? changes)
            {
                if (changes is not null)
                {
                    foreach (var change in changes)
                    {
                        change.Observer.Changed(change.Sender, change.Args);
                    }
                }
            }

            private void Queue(IVideoEffect effect, VideoEffectPlacementContext? placement)
            {
                var version = checked(++generation);
                latest[effect] = version;
                pending[effect] = new(placement, version);
            }
            internal void Close()
            {
                List<SubscriptionChange>? deferred;
                lock (gate)
                {
                    if (closed)
                    {
                        return;
                    }

                    closed = true;
                    deferred = UpdateSubscriptions([]);
                    classifyingEdits.Clear();
                    lastContext = null;
                    foreach (var effect in latest.Keys.ToArray())
                    {
                        Queue(effect, null);
                    }

                    seen.Clear();
                }
                ReplaySubscriptionChanges(deferred);
                Drain();
            }
            // 整理はプロジェクトのロック中に行う。この間は監視側のロックを取らず、アダプターも呼び出さない。
            internal void ScheduleClose()
            {
                if (dispatcher is not null && !dispatcher.HasShutdownStarted)
                {
                    dispatcher.BeginInvoke((Action)Close);
                }
                else
                {
                    ThreadPool.QueueUserWorkItem(static value => ((EffectContextObserver)value!).Close(), this);
                }
            }
            internal void ScheduleRefresh()
            {
                if (dispatcher is not null && !dispatcher.HasShutdownStarted)
                {
                    dispatcher.BeginInvoke((Action)Refresh);
                }
                else
                {
                    ThreadPool.QueueUserWorkItem(static value => ((EffectContextObserver)value!).Refresh(), this);
                }
            }
            private void Drain()
            {
                lock (gate)
                {
                    if (publishing)
                    {
                        return;
                    }

                    publishing = true;
                }
                try
                {
                    while (true)
                    {
                        KeyValuePair<IVideoEffect, Notification> next;
                        lock (gate)
                        {
                            if (pending.Count == 0)
                            {
                                publishing = false;
                                return;
                            }
                            next = pending.First();
                            pending.Remove(next.Key);
                        }
                        void Apply()
                        {
                            lock (gate)
                            {
                                if (!latest.TryGetValue(next.Key, out var version) || next.Value.Generation != version)
                                {
                                    return;
                                }
                            }

                            var valid = next.Value.Placement is null ? !adapter.IsEffectObservedElsewhere(next.Key)
                                : model.TryGetTarget(out var native) && adapter.IsObservedEffect(native, binding, next.Key);
                            if (!valid)
                            {
                                return;
                            }

                            try
                            {
                                NotifyEffectPlacement(next.Key, next.Value.Placement);
                            }
                            catch (Exception error) { YukkuriMovieMaker.Commons.Log.Default.Write("Color Management: effect Project notification failed.", error); }
                            if (next.Value.Placement is null)
                            {
                                lock (gate)
                                {
                                    if (latest.TryGetValue(next.Key, out var lastVersion) && lastVersion == next.Value.Generation)
                                    {
                                        latest.Remove(next.Key);
                                    }
                                }
                            }
                        }
                        if (dispatcher is not null && !dispatcher.CheckAccess())
                        {
                            dispatcher.BeginInvoke(Apply);
                        }
                        else
                        {
                            Apply();
                        }
                    }
                }
                catch { lock (gate) { publishing = false; } throw; }
            }
        }
    }
}
