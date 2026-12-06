using System.Runtime.CompilerServices;
using YMM4ColorManagementPlugin.ColorPipeline.Projects;
using YukkuriMovieMaker.Project;

namespace YMM4ColorManagementPlugin.Integration.Projects
{
    internal sealed partial class Ymm4ProjectAdapter
    {
        internal sealed class SceneMembership(IReadOnlyList<Timeline> initial)
        {
            private readonly ConditionalWeakTable<Timeline, ProjectSceneColorSettings> detached = new();
            private IReadOnlyList<Timeline> observed = initial;
            internal IReadOnlyList<Timeline> Timelines => observed;

            internal void Update(ProjectColorPolicyStore store, ProjectOwnerHandle owner, IReadOnlyList<Timeline> next, Timeline? source = null)
            {
                if (ReferenceEquals(observed, next))
                {
                    return;
                }

                var current = next.ToHashSet(ReferenceEqualityComparer.Instance);
                var previous = observed.ToHashSet(ReferenceEqualityComparer.Instance);
                var removed = observed.Where(old => !current.Contains(old)).ToArray();
                var added = next.Where(timeline => !previous.Contains(timeline)).ToArray();
                if (removed.Length != 0 || added.Length != 0)
                {
                    var restored = new Dictionary<Guid, ProjectSceneColorSettings>();
                    foreach (var timeline in added)
                    {
                        if (detached.TryGetValue(timeline, out var value))
                        {
                            restored.Add(timeline.ID, value);
                        }
                    }

                    var values = store.ReconcileScenes(owner, removed.Select(timeline => timeline.ID).Distinct().ToArray(),
                        restored, added.Select(timeline => timeline.ID).ToArray(),
                        source is not null && previous.Contains(source) ? source.ID : null);
                    foreach (var timeline in added)
                    {
                        detached.Remove(timeline);
                    }
                    foreach (var timeline in removed)
                    {
                        if (values.TryGetValue(timeline.ID, out var value))
                        {
                            detached.AddOrUpdate(timeline, value);
                        }
                    }
                }
                observed = next;
            }
        }

        // ネイティブ一覧の差し替えを観測した時点で、GUIDが同じ別の実体への設定の流出を防ぐ。
        private void UpdateSceneMembership(ModelBinding binding, object model)
        {
            if (projects.TryGetValue(binding.Anchor, out var registration) && ReferenceEquals(registration.Owner, binding.Owner)
                && !ReferenceEquals(registration.Membership.Timelines, binding.Scenes.Timelines))
            {
                registration.Membership.Update(store, binding.Owner, binding.Scenes.Timelines, modelTimeline.GetValue(model) as Timeline);
            }
        }
    }
}
