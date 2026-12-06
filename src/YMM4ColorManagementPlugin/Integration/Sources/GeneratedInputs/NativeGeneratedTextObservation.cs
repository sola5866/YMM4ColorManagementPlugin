using System.Reflection;
using YMM4ColorManagementPlugin.Integration.Sources.TimelineInputs;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Project.Items;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX;

namespace YMM4ColorManagementPlugin.Integration.Sources.GeneratedInputs
{
    /// <summary>YMM4が外部文字ソースを更新したときの、今回の画像と色の対応を保持します。</summary>
    internal sealed class NativeGeneratedTextObservation
    {
        private static readonly Type nativeType = typeof(TextItem).Assembly.GetType(
            "YukkuriMovieMaker.Player.Video.EffectedItemSource", throwOnError: true)!;
        private static readonly PropertyInfo sourceProperty = ResolveSourceProperty();
        private static readonly FieldInfo itemField = ResolveField("item", typeof(IVideoItem), readOnly: true);
        private static readonly FieldInfo disposedField = ResolveField("disposedValue", typeof(bool), readOnly: false);

        private readonly object native;
        private readonly ISource source;
        private readonly NativeStockLeafObservation.GeneratedUpdate before;
        private readonly Func<IVideoItem, object> observeItemResource;

        private NativeGeneratedTextObservation(object native, TextItem item, ISource source,
            NativeStockLeafObservation.GeneratedUpdate before, Func<IVideoItem, object> observeItemResource)
        {
            this.native = native;
            Item = item;
            this.source = source;
            this.before = before;
            this.observeItemResource = observeItemResource;
        }

        internal static MethodInfo ResolveUpdateTarget()
        {
            var method = nativeType.GetMethod("UpdateSource", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                binder: null, [typeof(TimelineItemSourceDescription)], modifiers: null);
            return method is { IsPrivate: true, IsStatic: false } && method.ReturnType == typeof(void)
                ? method : throw new NotSupportedException("Native item source Update target changed.");
        }

        private static PropertyInfo ResolveSourceProperty()
        {
            var property = nativeType.GetProperty("Source", BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly);
            return property is { GetMethod: { IsStatic: false, IsPublic: true }, SetMethod: null } && property.PropertyType == typeof(ISource)
                ? property : throw new NotSupportedException("Native item source selection changed.");
        }

        private static FieldInfo ResolveField(string name, Type type, bool readOnly)
        {
            var field = nativeType.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            return field is { IsPrivate: true } && field.FieldType == type && field.IsInitOnly == readOnly
                ? field : throw new NotSupportedException("Native item source observation changed: " + name);
        }

        internal TextItem Item
        {
            get;
        }
        internal ISourceOutput? Output
        {
            get; private set;
        }
        internal GeneratedRgbSourceOutput? Publication
        {
            get; private set;
        }

        internal static TextItem? ReadItem(object native)
        {
            if (native.GetType() != nativeType)
            {
                throw new ArgumentException("Exact native item source owner required.", nameof(native));
            }

            return itemField.GetValue(native) as TextItem;
        }

        internal static NativeGeneratedTextObservation Begin(object native, TextItem item, ISource source,
            Func<IVideoItem, object> observeItemResource)
        {
            RequireSelected(native, item, source, observeItemResource);
            var before = NativeStockLeafObservation.BeginGeneratedSourceUpdate(source);
            RequireSelected(native, item, source, observeItemResource);
            if (before.Provider is null)
            {
                throw new InvalidOperationException("generated-rgb-text-source-not-current");
            }

            return new(native, item, source, before, observeItemResource);
        }

        internal void Complete(Action<FrameLease>? retain = null)
        {
            RequireSelected();
            var outputs = source.Outputs;
            var output = outputs.Count switch
            {
                0 => null,
                1 => outputs[0] ?? throw new InvalidOperationException("generated-rgb-output-not-observed"),
                _ => throw new InvalidOperationException("generated-rgb-text-output-ambiguous"),
            };
            var publication = NativeStockLeafObservation.ReadCompletedGenerated(before.Provider!, before.Revision,
                output?.Output, suppressed: output is null, retain);
            RequireSelected();
            Output = output;
            Publication = publication;
        }

        internal void RequireCurrent(ISourceOutput input)
        {
            RequireSelected();
            var outputs = source.Outputs;
            if (!ReferenceEquals(Output, input) || outputs.Count != 1 || !ReferenceEquals(outputs[0], input)
                || Publication is not { } publication || !ReferenceEquals(before.Provider!.CurrentRgbOutput, publication)
                || !NativeStockLeafObservation.MatchesGeneratedImage(publication, input.Output))
            {
                throw new InvalidOperationException("generated-rgb-text-output-not-current");
            }

            RequireSelected();
        }

        private void RequireSelected() => RequireSelected(native, Item, source, observeItemResource);

        private static void RequireSelected(object native, TextItem item, ISource source,
            Func<IVideoItem, object> observeItemResource)
        {
            if (!ReferenceEquals(observeItemResource(item), native) || (bool)disposedField.GetValue(native)!
                || !ReferenceEquals(itemField.GetValue(native), item) || !ReferenceEquals(sourceProperty.GetValue(native), source))
            {
                throw new InvalidOperationException("generated-rgb-text-source-not-current");
            }
        }
    }
}
