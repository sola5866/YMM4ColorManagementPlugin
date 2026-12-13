using YMM4ColorManagementPlugin.Integration.Composition.Timeline.RootUpdates;
using YMM4ColorManagementPlugin.Integration.Sources.FileInputs;
using YMM4ColorManagementPlugin.Integration.Sources.GeneratedInputs;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using IColorGeneratedSource = YMM4ColorManagementPlugin.Rendering.DirectX.IColorGeneratedSource;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YMM4ColorManagementPlugin.PluginApi.Color;
using System.Reflection;
using System.Runtime.CompilerServices;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.Shape;
using YukkuriMovieMaker.Project.Items;
using YMM4ColorManagementPlugin.ColorPipeline.Input.Interpretation;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.VideoEffects;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Integration.Sources.TimelineInputs
{
    /// <summary>現在のコールバックにおけるネイティブ項目、入力プロバイダー、コンテキストの事実と不変の項目定義を保持します。
    /// ソース、フレーム、方針の登録はそれぞれの所有者が担当します。
    /// 数値計画や Pipeline には、ネイティブオブジェクトから読み出した事実を渡します。</summary>
    internal sealed class NativeSourceInputObservation
    {
        private static readonly Type nativeType = EffectedSourceInputConnection.ResolveTarget().DeclaringType!;
        private static readonly FieldInfo itemField = Field("<item>P", typeof(IVideoItem)), devicesField = Field("<devices>P", typeof(IGraphicsDevicesAndContext)), disposedField = Field("disposedValue", typeof(bool));
        private readonly object native; private readonly NativeTimelineRootScopeConnection.Scope scope; private readonly IGraphicsDevicesAndContext graphics;
        private readonly object? provider;
        private readonly ISourceOutput input;
        private readonly object? shapeOwner;
        private readonly IShapeSource? shapeSource;
        private readonly nint generatedImage;
        private static readonly Type shapeType = typeof(ShapeItem).Assembly.GetType("YukkuriMovieMaker.Player.Video.Items.ShapeSource", true)!;
        private static readonly FieldInfo shapeParameter = Field("parameter", typeof(IShapeParameter), shapeType);
        private static readonly FieldInfo shapeSourceField = Field("source", typeof(IShapeSource), shapeType);
        private static readonly FieldInfo shapeOutput = Field("output", typeof(ISourceOutput), shapeType);
        private static readonly FieldInfo shapeCurrentImage = Field("currentSourceOutput", typeof(ID2D1Image), shapeType);
        private static readonly FieldInfo shapeDisposed = Field("disposedValue", typeof(bool), shapeType);
        private readonly NativeStockLeafObservation? leaf;
        private readonly NativeGeneratedTextObservation? generatedText;
        private readonly StockBitmapProvenance? bitmaps;
        private readonly ExecutionContextStamp nativeContext;
        private readonly DirectXFrameIdentityOwner sourceIdentity;
        private sealed class AssemblyAttestation(Assembly assembly)
        {
            internal readonly Lazy<bool> IsBuiltIn = new(() =>
            {
                if (assembly == typeof(ShapeItem).Assembly)
                {
                    return true;
                }

                return YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.NativeDelegateResolver.IsDefaultAssembly(assembly, "YukkuriMovieMaker.Plugin.Community");
            });
        }
        private static readonly ConditionalWeakTable<Assembly, AssemblyAttestation> attestations = new();
        internal IVideoItem Item
        {
            get;
        }
        internal IGraphicsDevicesAndContext Devices
        {
            get
            {
                RequireCurrent();
                return graphics;
            }
        }
        internal Type? ProviderType => leaf?.ProviderType ?? provider?.GetType();
        internal GeneratedRgbSourceOutput? GeneratedRgb
        {
            get
            {
                if (generatedText is not null)
                {
                    RequireCurrent();
                    return generatedText.Publication;
                }
                var publishesGeneratedColor = shapeSource is IGeneratedRgbSource or IColorGeneratedSource;
                if (leaf?.GeneratedRgb is null && !publishesGeneratedColor)
                {
                    return null;
                }

                RequireCurrent();
                if (publishesGeneratedColor && leaf?.GeneratedRgb is null)
                {
                    throw new InvalidOperationException("generated-rgb-output-not-observed");
                }

                return leaf?.GeneratedRgb;
            }
        }
        // 既存の非公開の描画経路には、カラーマネジメント側の受付より狭い利用条件がある。
        internal bool CanDrawGeneratedInputDirectly => Item is TextItem
            || Item is ShapeItem && provider is not null
                && shapeSource is not null
                && attestations.GetValue(provider.GetType().Assembly, static assembly => new(assembly)).IsBuiltIn.Value
                && attestations.GetValue(shapeSource.GetType().Assembly, static assembly => new(assembly)).IsBuiltIn.Value;
        private static FieldInfo Field(string name, Type type, Type? declaringType = null)
        {
            var field = (declaringType ?? nativeType).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            return field is { IsPrivate: true } && field.FieldType == type ? field : throw new NotSupportedException("Native source observation changed: " + name);
        }
        private NativeSourceInputObservation(object native, NativeTimelineRootScopeConnection.Scope scope, IVideoItem item, IGraphicsDevicesAndContext graphics, ISourceOutput input, NativeStockLeafObservation? leaf, StockBitmapProvenance? bitmaps, NativeGeneratedTextObservation? generatedText)
        {
            this.native = native;
            this.scope = scope;
            Item = item;
            this.graphics = graphics;
            this.input = input;
            this.leaf = leaf;
            this.bitmaps = bitmaps;
            this.generatedText = generatedText;
            if (item is ShapeItem)
            {
                shapeOwner = scope.ObserveItemSource(item);
                if (shapeOwner.GetType() != shapeType)
                {
                    throw new NotSupportedException("Native Shape source changed.");
                }

                provider = shapeParameter.GetValue(shapeOwner);
                shapeSource = (IShapeSource?)shapeSourceField.GetValue(shapeOwner);
                if (ReferenceEquals(shapeOutput.GetValue(shapeOwner), input) && shapeCurrentImage.GetValue(shapeOwner) is ID2D1Image selected)
                {
                    generatedImage = selected.NativePointer;
                }
            }
            else if (item is TextItem or VoiceItem)
            {
                generatedImage = input.Output?.NativePointer ?? 0;
            }

            if (leaf is not null && (!ReferenceEquals(leaf.Item, item) || !ReferenceEquals(leaf.Output, input)))
            {
                throw new InvalidOperationException("Completed stock leaf differs from its effected native item.");
            }
            // 各ネイティブ項目のコンテキストはルートとは別なので、
            // 安定して保持されているデバイスとキューの組を記録する。フレーム処理の権限はルートだけが発行する。
            // ルーターが独自に保持しているデバイスとキューの組を借りる。
            // このコールバックより長く生存するため、コンテキストの変更時に差し替えたりここで解放したりしない。
            sourceIdentity = scope.ObserveInputIdentity(graphics);
            var physical = sourceIdentity.Stamp;
            nativeContext = new(physical.ContextId, physical.DeviceId, physical.QueueId, scope.Token.Context.DeviceGeneration);
            RequireCurrent();
        }
        internal static NativeSourceInputObservation Capture(object native, NativeTimelineRootScopeConnection.Scope scope, ISourceOutput input, NativeStockLeafObservation? leaf = null, StockBitmapProvenance? bitmaps = null,
            IReadOnlyDictionary<TextItem, NativeGeneratedTextObservation>? generatedTexts = null)
        {
            scope.RequireCurrent();
            if (native.GetType() != nativeType)
            {
                throw new ArgumentException("Exact native effected source required.");
            }

            var item = itemField.GetValue(native) as IVideoItem ?? throw new InvalidOperationException("Native source item absent.");
            var graphics = devicesField.GetValue(native) as IGraphicsDevicesAndContext ?? throw new InvalidOperationException("Native source devices absent.");
            if (!scope.ContainsItem(item))
            {
                throw new InvalidOperationException("Native source item is outside the observed root Timeline.");
            }

            NativeGeneratedTextObservation? generatedText = null;
            if (item is TextItem text)
            {
                generatedTexts?.TryGetValue(text, out generatedText);
            }

            return new(native, scope, item, graphics, input, leaf, bitmaps, generatedText);
        }
        internal void RequireCurrent()
        {
            scope.RequireCurrent();
            leaf?.RequireCurrent();
            var context = graphics.DeviceContext;
            if ((bool)disposedField.GetValue(native)! || !ReferenceEquals(itemField.GetValue(native), Item) || !ReferenceEquals(devicesField.GetValue(native), graphics)
                || !scope.ContainsItem(Item) || !sourceIdentity.IsCurrent(context) || nativeContext.DeviceGeneration != scope.Token.Context.DeviceGeneration
                || nativeContext.DeviceId != scope.Token.Context.DeviceId || nativeContext.QueueId != scope.Token.Context.QueueId
                || sourceIdentity.NativeD2dDeviceIdentity != scope.Identity.NativeD2dDeviceIdentity
                || shapeOwner is not null && (!ReferenceEquals(scope.ObserveItemSource(Item), shapeOwner)
                    || (bool)shapeDisposed.GetValue(shapeOwner)!
                    || !ReferenceEquals(shapeParameter.GetValue(shapeOwner), provider) || !ReferenceEquals(shapeSourceField.GetValue(shapeOwner), shapeSource)
                    || generatedImage != 0 && (!ReferenceEquals(shapeOutput.GetValue(shapeOwner), input)
                        || (shapeCurrentImage.GetValue(shapeOwner) as ID2D1Image)?.NativePointer != generatedImage))
                || generatedImage != 0 && input.Output?.NativePointer != generatedImage)
            {
                throw new InvalidOperationException("Native source membership, provider or device/queue correspondence changed during its operation.");
            }

            generatedText?.RequireCurrent(input);
            scope.RequireCurrent();
        }
        internal bool TrySelectStockSrgb(out string reason, bool assumeStandardVideo)
        {
            RequireCurrent();
            // 観測したソースとプロバイダーが実際に出した画素を解釈する。
            // 旧版の項目別上書き値は保存できるが、入力計画の選択には使わない。
            if (assumeStandardVideo && Item is VideoItem)
            {
                // 受け渡し機能に対応していない動画バックエンドと確認できた場合は、
                // 復号済みの乗算済みアルファ付き RGB を互換の前提で扱う。
                // 素材メタデータを再適用せず、YCbCr 行列変換やリミテッドレンジ展開も繰り返さない。
                reason = "assumed-standard-video-sdr-bt709-srgb";
                return true;
            }
            if (leaf is { Item: ImageItem })
            {
                var stock = leaf.IsEmptyImage
                    || bitmaps?.GetInputKind(leaf.ImageProvider, leaf.Devices) == StockBitmapProvenance.InputKind.StandardCompleted;
                if (!stock)
                {
                    reason = "stock-leaf-provider-provenance-required";
                    return false;
                }
                reason = "stock-image-srgb-source-encoding";
                return true;
            }
            if (Item is TextItem && Item.GetType() != typeof(TextItem))
            {
                // 明示された透明出力だけを色のない入力として標準の基準へ通す。
                if (generatedText?.Publication is { IsEmpty: true })
                {
                    reason = "generated-rgb-empty";
                    return true;
                }
                reason = "not-a-generated-leaf";
                return false;
            }
            var hasCurrentStandardOutput = Item switch
            {
                ShapeItem => shapeSource is not null && generatedImage != 0,
                TachieItem => leaf is { IsTachie: true },
                TextItem or VoiceItem => generatedImage != 0,
                _ => false,
            };
            var selection = LeafSourceInputSelection.Resolve(Item.GetType().Name, ProviderType?.FullName, hasCurrentStandardOutput);
            reason = selection.Descriptor.Provenance;
            return selection.Descriptor.IsKnown;
        }
    }
}
