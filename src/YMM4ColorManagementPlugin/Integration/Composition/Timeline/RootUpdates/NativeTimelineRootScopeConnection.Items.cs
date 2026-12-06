// 親の Update 内に項目のネイティブ資源を登録し、消えた項目は子孫も含めて閉じ、返却の完了を待つ。
using System.Reflection;
using YMM4ColorManagementPlugin.ColorPipeline.Frames.State;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Project.Items;
using YMM4ColorManagementPlugin.ColorPipeline.Frames;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;

using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.HostLifecycle;

namespace YMM4ColorManagementPlugin.Integration.Composition.Timeline.RootUpdates
{
    internal sealed partial class NativeTimelineRootScopeConnection
    {
        private static readonly Type itemResourceType = resourcesField.FieldType.GetGenericArguments()[1];
        private static readonly FieldInfo itemDevices = itemResourceType.GetField("devices", BindingFlags.Instance | BindingFlags.NonPublic) is { IsInitOnly: true } field
            && field.FieldType == typeof(IGraphicsDevicesAndContext) ? field : throw new NotSupportedException("Standard item context observation unavailable.");
        private sealed record ItemRegistration(WeakReference<object> Native, FrameSourceHandle Source, ExecutionContextStamp Context, HostObjectId Timeline, HostObjectId ParentSource);
        private readonly Dictionary<HostObjectId, ItemRegistration> itemSources = [];
        internal Action<FrameSourceHandle>? ItemRetiring;
        internal Action<FrameSourceHandle>? ItemOpenedForTests, ItemRetiredForTests;
        internal Scope BeginItem(Scope parent, FrameItemUpdateBatch permit, IVideoItem item, object nativeResource)
        {
            if (!itemResourceType.IsInstanceOfType(nativeResource))
            {
                throw new InvalidOperationException("Standard item resource differs from the admitted type.");
            }

            var graphics = itemDevices.GetValue(nativeResource) as IGraphicsDevicesAndContext
                ?? throw new InvalidOperationException("Standard item context absent.");
            return BeginItemOperation(parent, permit, item, nativeResource, graphics, identities.Get(parent.Native));
        }
        internal Scope BeginTransitionBranch(Scope parent, FrameItemUpdateBatch permit, IVideoItem item,
            object branch, IGraphicsDevicesAndContext graphics)
            // 分岐の登録を通常のタイムライン資源一覧とは照合せず、親の項目またはルートと一緒に閉じる。
            => BeginItemOperation(parent, permit, item, branch, graphics, identities.Get(branch));

        private Scope BeginItemOperation(Scope parent, FrameItemUpdateBatch permit, IVideoItem item, object nativeResource,
            IGraphicsDevicesAndContext graphics, HostObjectId timeline)
        {
            if (!ReferenceEquals(permit.Parent, parent.Source) || !ReferenceEquals(permit.ParentToken, parent.Token) || !permit.IsCurrent
                || !parent.Admission.IsCurrent(parent.Member, out _))
            {
                throw new InvalidOperationException("Item callback differs from its admitted parent.");
            }

            var identity = observeIdentity(parent.Source.Root, graphics);
            var context = graphics.DeviceContext;
            var id = identities.Get(nativeResource);
            FrameSourceHandle source;
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(rollbackFailed || closedRoots.TryGetValue(parent.Native, out _), this);
                if (itemSources.TryGetValue(id, out var known))
                {
                    if (known.Source.Root != parent.Source.Root || known.Context != identity.Stamp || known.Timeline != timeline || known.ParentSource != parent.Source.Source
                        || !known.Native.TryGetTarget(out var exact) || !ReferenceEquals(exact, nativeResource))
                    {
                        throw new InvalidOperationException("Standard item/context registration changed before return.");
                    }

                    source = known.Source;
                }
                else
                {
                    source = frames.OpenSource(parent.Source.Root, id);
                    itemSources.Add(id, new(new(nativeResource), source, identity.Stamp, timeline, parent.Source.Source));
                    ItemOpenedForTests?.Invoke(source);
                }
            }
            var layer = item.Layer;
            var operation = permit.Begin(source, identity.Stamp, layer);
            var previous = current.Value;
            var scope = new Scope(this, parent.Native, parent.Member, source, null, null, parent.Project, parent.Admission, parent.ColorOperation, parent.Settings,
                parent.Definitions, parent.DefinitionOwner, identity, context, graphics, inheritedCanvas: parent.Canvas, inheritedBackground: parent.BackgroundColor);
            scope.SetItemOperation(operation, previous, item, layer);
            scope.SetNativeAncestry(parent.NativeAncestry);
            current.Value = scope;
            try
            {
                scope.RequireCurrent();
                return scope;
            }
            catch (Exception primary)
            {
                permit.RecordFirstFailure(primary, layer);
                operation.Token.Fault("item-native-admission-failed");
                current.Value = previous;
                try
                {
                    operation.Dispose();
                }
                catch (Exception cleanup) { throw new AggregateException(primary, cleanup); }
                throw;
            }
        }
        private FrameSourceHandle[] CloseItemRegistrations(HostObjectId root)
        {
            lock (gate)
            {
                var owned = itemSources.Where(pair => pair.Value.Source.Root == root).ToArray();
                foreach (var pair in owned)
                {
                    itemSources.Remove(pair.Key);
                }

                return owned.Select(pair => pair.Value.Source).ToArray();
            }
        }
        internal void RetireMissingItems(Scope scope, Dictionary<object, IVideoItem> resources)
        {
            scope.RequireCurrent();
            var timeline = identities.Get(scope.Native);
            var live = resources.Keys.Select(identities.Get).ToHashSet();
            RetireItems(pair => pair.Value.Timeline == timeline && !live.Contains(pair.Key)).GetAwaiter().GetResult();
        }
        private Task RetireTimelineItems(HostObjectId timeline) => RetireItems(pair => pair.Value.Timeline == timeline);
        private Task RetireItems(Func<KeyValuePair<HostObjectId, ItemRegistration>, bool> select)
        {
            FrameSourceHandle[] retired;
            lock (gate)
            {
                var selected = itemSources.Where(select).Select(pair => pair.Key).ToHashSet();
                int previous;
                do
                {
                    previous = selected.Count;
                    foreach (var pair in itemSources)
                    {
                        if (selected.Contains(pair.Value.ParentSource))
                        {
                            selected.Add(pair.Key);
                        }
                    }
                } while (previous != selected.Count);
                retired = selected.Select(id => itemSources[id].Source).ToArray();
                foreach (var id in selected)
                {
                    itemSources.Remove(id);
                }
            }
            var closures = new List<Task>();
            foreach (var source in retired)
            {
                try
                {
                    ItemRetiring?.Invoke(source);
                }
                catch (Exception error) { closures.Add(Task.FromException(error)); }
                frames.CloseSource(source);
                ItemRetiredForTests?.Invoke(source);
                closures.Add(source.Closure);
            }
            return Task.WhenAll(closures).WaitAsync(TimeSpan.FromSeconds(10));
        }
        internal sealed partial class Scope
        {
            private FrameItemUpdateOperation? itemOperation;
            private Scope? itemRestore;
            private IVideoItem? admittedItem;
            private int itemLayer;
            internal bool IsItem => itemOperation is not null;
            internal YukkuriMovieMaker.Project.VideoInfo Member => member;
            internal void SetItemOperation(FrameItemUpdateOperation operation, Scope? restore, IVideoItem item, int layer)
            {
                itemOperation = operation;
                itemRestore = restore;
                admittedItem = item;
                itemLayer = layer;
            }
            private void RequireItemCurrent()
            {
                var operation = itemOperation!;
                try
                {
                    operation.RequireCurrent();
                }
                catch (InvalidOperationException error)
                {
                    if (admission.IsOwnerRetired)
                    {
                        throw new NativeOwnerRetiredException("The project owner closed before the item update finished.", error);
                    }

                    if (operation.Batch.RecordFirstRejection())
                    {
                        LogItemUpdateFailure("permit rejected", operation.Batch.ParentToken.Frame, itemLayer, error);
                    }

                    throw;
                }
            }
            internal Dictionary<object, IVideoItem> FreezeItemResources()
            {
                RequireCurrent();
                var result = new Dictionary<object, IVideoItem>(ReferenceEqualityComparer.Instance);
                foreach (System.Collections.DictionaryEntry entry in (System.Collections.IDictionary)resourcesField.GetValue(native)!)
                {
                    result.Add(entry.Value!, (IVideoItem)entry.Key);
                }

                return result;
            }
        }

        internal static void LogItemUpdateFailure(string stage, FrameStamp parent, int? layer, Exception error, int? thread = null)
        {
            try
            {
                Log.Default.Write($"Color Management item update {stage}. Root={parent.Root.LocalId}; ParentSource={parent.Source.LocalId}; "
                    + $"Update={parent.UpdateSequence}; Generation={parent.Generation}; Position={parent.Position:c}; Layer={layer?.ToString() ?? "unknown"}; "
                    + $"Thread={thread ?? Environment.CurrentManagedThreadId}; HRESULT=0x{error.GetBaseException().HResult:X8}.", error);
            }
            catch (Exception loggingError) { System.Diagnostics.Debug.WriteLine(loggingError); }
        }
    }
}
