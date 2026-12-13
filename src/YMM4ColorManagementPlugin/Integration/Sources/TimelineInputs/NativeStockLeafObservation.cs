using YMM4ColorManagementPlugin.Integration.Composition.Timeline.RootUpdates;
using YMM4ColorManagementPlugin.Integration.Sources.FileInputs;
using YMM4ColorManagementPlugin.Integration.Sources.GeneratedInputs;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using System.Reflection;
using System.Runtime.CompilerServices;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.Tachie;
using YukkuriMovieMaker.Plugin.Shape;
using YukkuriMovieMaker.Project.Items;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Integration.Sources.TimelineInputs
{
    /// <summary>ネイティブルートのコールバック中に完成した、一つの標準入力の実際の状態を観測します。
    /// フレームの登録、画素の借用、キャッシュ、ICC 適用の成否は、この観測で確定しません。</summary>
    internal sealed class NativeStockLeafObservation
    {
        internal sealed class Boundary(Type type, Type itemType, Type providerType)
        {
            internal Type Type { get; } = type;
            internal FieldInfo Item { get; } = Field(type, "item", itemType);
            internal FieldInfo Source { get; } = Field(type, "source", providerType);
            internal FieldInfo Output { get; } = Field(type, "output", typeof(ISourceOutput));
            internal FieldInfo Devices { get; } = Field(type, "devices", typeof(IGraphicsDevicesAndContext));
            internal FieldInfo Disposed { get; } = Field(type, "disposedValue", typeof(bool));
            internal FieldInfo? Empty { get; } = itemType == typeof(TachieItem) ? Field(type, "isEmptyOutput", typeof(bool)) : null;
            internal FieldInfo? ShapeImage { get; } = itemType == typeof(ShapeItem) ? Field(type, "currentSourceOutput", typeof(ID2D1Image)) : null;
            internal FieldInfo? Path { get; } = itemType == typeof(ImageItem) ? Field(type, "filePath", typeof(string)) : null;
            internal FieldInfo? ImageCommands { get; } = itemType == typeof(ImageItem) ? Field(type, "commandList", typeof(ID2D1CommandList)) : null;
            internal MethodInfo Update { get; } = Method(type, "Update", typeof(TimelineItemSourceDescription));
            internal MethodInfo Dispose { get; } = Method(type, "Dispose", typeof(bool));
        }
        private static readonly Lazy<Boundary[]> boundaries = new(() =>
        {
            var assembly = typeof(ImageItem).Assembly;
            return [new(assembly.GetType("YukkuriMovieMaker.Player.Video.Items.ImageSource",true)!,typeof(ImageItem),typeof(IImageFileSource)),
                new(assembly.GetType("YukkuriMovieMaker.Player.Video.Items.TachieSource",true)!,typeof(TachieItem),typeof(ITachieSource)),
                new(assembly.GetType("YukkuriMovieMaker.Player.Video.Items.ShapeSource",true)!,typeof(ShapeItem),typeof(IShapeSource))];
        });
        internal static IReadOnlyList<Boundary> Boundaries => boundaries.Value;
        private static FieldInfo Field(Type type, string name, Type expected)
        {
            var field = type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            return field is { IsPrivate: true } && field.FieldType == expected ? field : throw new NotSupportedException("Stock leaf native field changed: " + name);
        }
        private static MethodInfo Method(Type type, string name, Type parameter)
        {
            var method = type.GetMethod(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, [parameter], null);
            return method is not null && method.ReturnType == typeof(void) ? method : throw new NotSupportedException("Stock leaf method changed: " + name);
        }
        private readonly object owner, provider;
        private readonly Boundary boundary;
        private readonly NativeTimelineRootScopeConnection.Scope root;
        private readonly nint image;
        private readonly ExecutionContextStamp context;
        private readonly DirectXFrameIdentityOwner sourceIdentity;
        private readonly IGeneratedRgbSource? directPublicationSource;
        private static readonly ConditionalWeakTable<IGeneratedRgbSource, object> compatibleSources = new();
        private static readonly ConditionalWeakTable<IColorGeneratedSource, TypedGeneratedSource> typedSources = new();
        private volatile bool invalid;
        internal IVideoItem Item
        {
            get;
        }
        internal ISourceOutput Output
        {
            get;
        }
        internal IGraphicsDevicesAndContext Devices
        {
            get;
        }
        internal object NativeOwner => owner;
        internal bool IsTachie => boundary.Empty is not null;
        internal GeneratedRgbSourceOutput? GeneratedRgb
        {
            get;
        }
        internal ID2D1Image? RgbDrawing
        {
            get;
        }

        internal ID2D1Image ReadRgbDrawing()
        {
            RequireCurrent();
            return RgbDrawing ?? throw new InvalidOperationException("The stock leaf has no encoded drawing.");
        }
        internal Type ProviderType => provider.GetType();
        internal IImageFileSource ImageProvider
        {
            get
            {
                RequireCurrent();
                return provider as IImageFileSource ?? throw new InvalidOperationException("native-image-provider-required");
            }
        }
        internal string? NativeImagePath
        {
            get;
        }
        internal ID2D1Bitmap RequirePublishedFileBitmap()
        {
            RequireCurrent();
            // ImageSource は選択したビットマップを原点調整付きで記録し、その命令リストを標準出力にする。
            if (boundary.ImageCommands?.GetValue(owner) is not ID2D1CommandList commands || commands.NativePointer != image)
            {
                throw new InvalidOperationException("The published file image does not belong to the native image drawing.");
            }

            return ImageProvider.Output;
        }

        // 対応を確認済みの ImageSource は、CreateEmptyBitmap を呼ぶときだけ非キャッシュ型を使用する。
        internal bool IsEmptyImage => !IsTachie && provider.GetType() == typeof(ImageFileSource)
            && provider is IImageFileSource source && source.Output.PixelSize.Width == 1 && source.Output.PixelSize.Height == 1;
        internal Vortice.Mathematics.Size ImageSize
        {
            get
            {
                RequireCurrent();
                return provider is IImageFileSource image ? image.Output.Size : throw new InvalidOperationException("native-image-provider-required");
            }
        }
        internal bool IsObservedStockImage(StockBitmapProvenance provenance)
        {
            RequireCurrent();
            return IsEmptyImage || !IsTachie && provider is IImageFileSource source && provenance.IsObservedStock(source, Devices);
        }
        private NativeStockLeafObservation(object owner, Boundary boundary, NativeTimelineRootScopeConnection.Scope root,
            IVideoItem item, object provider, ISourceOutput output, IGraphicsDevicesAndContext devices,
            GeneratedRgbSourceOutput? generatedRgb, IGeneratedRgbSource? directPublicationSource, ID2D1Image? rgbDrawing)
        {
            this.owner = owner;
            this.boundary = boundary;
            this.root = root;
            Item = item;
            this.provider = provider;
            Output = output;
            Devices = devices;
            GeneratedRgb = generatedRgb;
            RgbDrawing = rgbDrawing;
            this.directPublicationSource = directPublicationSource;
            NativeImagePath = boundary.Path?.GetValue(owner) as string;
            image = output.Output?.NativePointer ?? 0;
            // エフェクト付きソースの観測と同様、ルーターが独立して保持するネイティブのデバイスとキューを借りる。
            // その解放はルーターが担当する。
            sourceIdentity = root.ObserveInputIdentity(devices);
            var physical = sourceIdentity.Stamp;
            context = new(physical.ContextId, physical.DeviceId, physical.QueueId, root.Token.Context.DeviceGeneration);
            RequireCurrent();
        }
        internal static Boundary For(object native) => Boundaries.Single(boundary => native.GetType() == boundary.Type);
        internal readonly record struct GeneratedUpdate(IGeneratedRgbSource? Provider, long Revision);
        internal sealed record SpectrumPublication(IShapeSource Wrapper, GeneratedRgbSourceOutput Output);
        internal static GeneratedUpdate BeginGeneratedUpdate(object owner, Boundary boundary)
        {
            if (boundary.Empty is null && boundary.ShapeImage is null)
            {
                return default;
            }

            return BeginGeneratedSourceUpdate(boundary.Source.GetValue(owner));
        }

        internal static GeneratedUpdate BeginGeneratedSourceUpdate(object? source)
        {
            var provider = RequireCompatibleGeneratedSource(source);
            return new(provider, provider?.CurrentRgbOutput?.Revision ?? 0);
        }

        internal static SpectrumPublication CompleteSpectrumUpdate(IShapeSource wrapper, IAudioSpectrumSource source,
            GeneratedUpdate previous)
        {
            if (RequireCompatibleGeneratedSource(source) is not { } provider || !ReferenceEquals(previous.Provider, provider))
            {
                throw new InvalidOperationException("Native spectrum source changed during Update.");
            }

            return new(wrapper, ReadCompletedGenerated(provider, previous.Revision, source.Output, suppressed: false));
        }

        internal static NativeStockLeafObservation? Capture(object owner, NativeTimelineRootScopeConnection.Scope root,
            GeneratedUpdate previous = default, SpectrumPublication? spectrum = null, SourceRgbDescription? fanColor = null,
            long fanRevision = 0, Func<ID2D1Image, ID2D1Image>? encodeFanDrawing = null)
        {
            var boundary = For(owner);
            root.RequireCurrent();
            if (boundary.Item.GetValue(owner) is not IVideoItem item || !root.ContainsItem(item))
            {
                throw new InvalidOperationException("Stock leaf item differs from its native root.");
            }

            if (boundary.Source.GetValue(owner) is not { } source)
            {
                return null;
            }

            var suppressed = boundary.Empty?.GetValue(owner) is true;
            GeneratedRgbSourceOutput? generated = null;
            ID2D1Image? rgbDrawing = null;
            IGeneratedRgbSource? directSource = null;
            if (spectrum is not null)
            {
                if (!ReferenceEquals(source, spectrum.Wrapper) || !MatchesGeneratedImage(spectrum.Output, spectrum.Wrapper.Output))
                {
                    throw new InvalidOperationException("Native spectrum output does not match the current Shape output.");
                }

                generated = spectrum.Output;
            }
            else if (fanColor is not null)
            {
                if (boundary.ShapeImage is null || source is not IShapeSource shape ||
                    source.GetType().FullName != "YukkuriMovieMaker.Player.Video.Items.ShapeGeometry.FanShapeSource" || shape.Output is not { } drawing)
                {
                    throw new InvalidOperationException("The file RGB publication did not match the selected fan source.");
                }

                rgbDrawing = encodeFanDrawing?.Invoke(drawing);
                generated = new(fanRevision, new DirectXGeneratedRgbImageIdentity(rgbDrawing ?? drawing), fanColor);
            }
            else if (boundary.Empty is not null || boundary.ShapeImage is not null)
            {
                directSource = RequireCompatibleGeneratedSource(source);
                if (directSource is not null)
                {
                    var minimumRevision = ReferenceEquals(previous.Provider, directSource) ? previous.Revision : 0;
                    generated = ReadCompletedGenerated(directSource, minimumRevision, ReadGeneratedImage(source), suppressed);
                }
            }
            if (suppressed || boundary.ShapeImage is not null && generated is null)
            {
                return null;
            }

            if (boundary.Output.GetValue(owner) is not ISourceOutput output)
            {
                if (generated is { IsEmpty: false })
                {
                    throw new InvalidOperationException("generated-rgb-output-not-observed");
                }

                return null;
            }
            if (boundary.Devices.GetValue(owner) is not IGraphicsDevicesAndContext devices)
            {
                throw new InvalidOperationException("Stock leaf graphics absent.");
            }

            return new(owner, boundary, root, item, source, output, devices, generated, directSource, rgbDrawing);
        }

        internal static GeneratedRgbSourceOutput ReadCompletedGenerated(IGeneratedRgbSource provider, long minimumRevision,
            ID2D1Image? image, bool suppressed)
        {
            if (provider is TypedGeneratedSource typed)
            {
                typed.Complete(image, suppressed);
            }

            return RequireCompletedGenerated(provider.CurrentRgbOutput, minimumRevision, image, suppressed);
        }

        private static GeneratedRgbSourceOutput RequireCompletedGenerated(GeneratedRgbSourceOutput? generated, long minimumRevision,
            ID2D1Image? image, bool suppressed)
        {
            if (generated is null || generated.Revision <= minimumRevision || !MatchesGeneratedImage(generated, image)
                || suppressed && !generated.IsEmpty || !generated.IsEmpty && generated.Color is null
                || !suppressed && image?.NativePointer is null or 0)
            {
                throw new InvalidOperationException("generated-rgb-output-not-current");
            }

            return generated;
        }

        private static IGeneratedRgbSource? RequireCompatibleGeneratedSource(object? source)
        {
            if (source is IColorGeneratedSource typed)
            {
                return typedSources.GetValue(typed, static selected => new TypedGeneratedSource(selected));
            }

            if (source is not IGeneratedRgbSource provider)
            {
                return null;
            }

            _ = compatibleSources.GetValue(provider, static selected =>
            {
                PluginApiContract.RequireCompatibleAssembly(selected.GetType());
                return new object();
            });
            return provider;
        }
        internal void Invalidate(object exact)
        {
            if (ReferenceEquals(owner, exact))
            {
                invalid = true;
            }
        }
        internal void RequireCurrent()
        {
            root.RequireCurrent();
            if (invalid || (bool)boundary.Disposed.GetValue(owner)! || boundary.Empty?.GetValue(owner) is true ||
                !ReferenceEquals(boundary.Item.GetValue(owner), Item) || !ReferenceEquals(boundary.Source.GetValue(owner), provider) ||
                !ReferenceEquals(boundary.Output.GetValue(owner), Output) || !ReferenceEquals(boundary.Devices.GetValue(owner), Devices) ||
                boundary.Path is not null && (string?)boundary.Path.GetValue(owner) != NativeImagePath ||
                !root.ContainsItem(Item))
            {
                throw new InvalidOperationException("Stock leaf completed output changed during its native root callback.");
            }
            // 所有者を破棄するとネイティブコンテキストと出力の取得処理が無効になる。
            // ネイティブ資源を参照する前に、所有者が有効か確認する。
            var current = Devices.DeviceContext;
            if (image == 0 || Output.Output?.NativePointer != image || !sourceIdentity.IsCurrent(current) ||
                context.DeviceGeneration != root.Token.Context.DeviceGeneration ||
                context.DeviceId != root.Token.Context.DeviceId || context.QueueId != root.Token.Context.QueueId ||
                sourceIdentity.NativeD2dDeviceIdentity != root.Identity.NativeD2dDeviceIdentity ||
                IsTachie && ReadGeneratedImage(provider)?.NativePointer != image
                || boundary.ShapeImage is not null && (boundary.ShapeImage.GetValue(owner) as ID2D1Image)?.NativePointer != image
                || GeneratedRgb is not null && (!MatchesGeneratedImage(GeneratedRgb, RgbDrawing ?? Output.Output)
                    || directPublicationSource is not null && (!ReferenceEquals(directPublicationSource.CurrentRgbOutput, GeneratedRgb)
                        || ReadGeneratedImage(provider)?.NativePointer != image)))
            {
                throw new InvalidOperationException("Stock leaf completed output changed during its native root callback.");
            }

            root.RequireCurrent();
        }

        internal static bool MatchesGeneratedImage(GeneratedRgbSourceOutput publication, ID2D1Image? image)
            => publication.ImageIdentity is DirectXGeneratedRgbImageIdentity identity ? identity.Matches(image)
                : publication.IsEmpty && publication.ImageIdentity is null && image?.NativePointer is null or 0;

        private static ID2D1Image? ReadGeneratedImage(object source) => source switch
        {
            IShapeSource shape => shape.Output,
            ITachieSource tachie => tachie.Output,
            IAudioSpectrumSource spectrum => spectrum.Output,
            _ => null
        };
    }
}
