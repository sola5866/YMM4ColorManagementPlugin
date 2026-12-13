using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;

internal static partial class BuildVerification
{
    private const string NeutralSdk = ProductIdentityPrefix + ".PluginApi";
    private const string DirectXSdk = ProductIdentityPrefix + ".Rendering.DirectX";
    private const string FileSourceSdk = NeutralSdk + ".FileSource";

    private static readonly HashSet<string> RetiredSdkTypes = new(StringComparer.Ordinal)
    {
        "FrameLease", "ColorManagedFrame", "PixelImage", "PixelImageDescription", "ImageTransport",
        "ColorConversionPlan", "FrameColorConversionPlan", "BitmapConversionPlan", "ColorEffectUpdate",
        "IColorManagedVideoEffectProcessor", "IIccRgbVideoEffectProcessor", "IColorFrameReader", "ITimelineColorReader",
        "ColorDrawScope", "IFrameColorGraphicsSession", "IFrameColorTransforms", "IColorGeneratedImageSource",
        "GeneratedColorImageOutput", "IDirectXEffectGraphConversion", "DirectXEffectGraphConversionPlan",
        "DirectXEffectGraphUpdate", "NativeEffectGraph", "DirectXEffectGraphConversionRenderer",
        "IStableColorManagedEffectInput", "IEffectFramePlanningParticipant", "IColorManagedTimelineDrawReads",
        "UpdatedTimelineDrawFrame", "TypedVideoEffectParticipant", "TypedTimelineReader", "TypedVideoReader",
        "CstAdapterProvider", "CstHostConnection", "CstStartupPlugin",
        "WindowsManagedPreviewShaderSource", "WindowsProjectPreviewAppearanceShaderSource",
        "PreviewSrgbEncodingShaderSource", "ControllerShadowShaderSource",
        "IPreviewHost", "IPreviewSettingsService", "PreviewGlobalPolicy", "PreviewOwnerCoordinator",
        "PreviewSettingsBinding", "ScopedCompositeFramePresenter", "PreviewOwnerActivation", "IPreparedColorPreview",
        "IColorManagedPreview", "IPreviewFrameAccess", "PreviewColorDescription", "DirectXPreviewFrameAccess",
        "PreviewAdapterProvider", "PreviewDisplayConnection", "DirectPreviewCallbacks", "EmbeddedAdapterLoader",
        "EmbeddedAdapterProvider", "ColorManagedAdapterDispatcher", "SelectedVideoEffectAdapter",
        "OptionalColorManagementFeature`1", "ColorManagementFeatureResolver", "FeatureTransformEndpoints",
        "IColorManagedVideoEffectAdapter`1", "IColorManagedVideoEffectPlacementAdapter`1",
        "IColorManagedTransitionSource", "IColorManagedBrushSource", "IColorManagedImageFileRgbSource",
        "WriterAdapterProvider", "IWriterHostServices", "FFmpegVideoFileWriterAdapter",
        "VideoSourceAdapterProvider", "FfmpegVideoSourceAdapter", "FFmpegFileRgbAdapter",
        "ImageSourceAdapterProvider", "WicOriginalImageSourceAdapter", "ITrustedOriginalImageLease",
        "IColorManagedVideoFileSourceAdapter`1", "IColorManagedStandardVideoFileSourceAdapter`1",
        "IColorManagedVideoFileRgbAdapter`1", "IColorManagedOriginalImageFileSourceAdapter`1",
        "TypedImageReader", "TimelineSnapshot",
    };

    private static readonly HashSet<string> RetiredSdkMembers = new(StringComparer.Ordinal)
    {
        "TryAcquireUpdated", "TryAttachTimeline", "TryAttachVideo", "TryAttachImage", "TryAdoptImage",
        "TryAdoptImageWithColor", "TryBorrowWriterFrame", "TryBeginDraw", "TryGetTransforms", "get_DrawingFrame",
        "AllowQueuedTimelineDraw", "PrepareInternalManagedInput", "get_PreferCaptureQuery", "TryConnectVideoEffect",
        "PrepareIcc", "get_SelectRenderRoute", "get_OriginalImageReaderContract", "CreateOriginalImageReader",
        "ResolveBundledColorConnection", "ResolveFeature",
    };

    internal static void VerifySdkSurface(string? candidateDirectory = null)
    {
        string SdkPath(string component) => candidateDirectory is null ? ProductOutput(component)
            : Path.Combine(candidateDirectory, $"{ProductIdentityPrefix}.{component}.dll");

        var neutralPath = SdkPath("PluginApi");
        CheckExports(neutralPath, [
            .. Qualified(NeutralSdk,
                "Chromaticity", "ColorBitmapOptions", "ColorConversionConditions", "ColorDpi", "ColorEffectContext",
                "ColorEffectOwnerId", "ColorEffectPreviewFrame", "ColorEffectEncoding", "ColorEffectProject",
                "ColorEffectPlacement", "ColorEffectInputAvailability", "ColorEffectInputOrigin", "ColorEffectSource",
                "ColorEffectInput", "ColorEffectPreviewInput", "IColorEffectPlacementObserver",
                "IColorEffectPreviewInputSource", "IColorEffectPreviewInputObserver",
                "ColorFeature", "ColorGraphInfo", "ColorTimelineInfo", "ColorImageInfo", "ColorInputKinds", "ColorMapping", "ColorOutputInfo",
                "ColorOutputKind", "ColorResult`1", "ColorSpace", "ColorStatus", "ColorSurfaceDescription",
                "ColorSurfaceOptions", "ColorTransformPlan", "ColorUpdateId", "FrameColor", "GamutMapping",
                "GamutMappingKind", "IccRgbFrameColor", "IccRgbProfile", "LuminanceDefinition", "RgbFrameColor",
                "RgbGamut", "RgbPrimaries", "SceneDrawingColor", "SourcePrecision", "SourceReadRequest",
                "TimelineRgbSpace", "ToneMapping", "ToneMappingKind", "TransferFunction", "TransferFunctionKind",
                "TransferSample", "WhitePoint"),
            .. Qualified(NeutralSdk + ".Frames", "AlphaMode", "BitmapBackground", "ColorOrigin", "DrawPrecision",
                "FrameBounds", "PixelFormat", "ColorPrimaries", "ColorTransfer", "ColorMatrix", "ColorRange"),
            .. Qualified(FileSourceSdk, "VideoInputSourceSignal", "SourceColorAxisProvenance", "VideoColorAxis`1",
                "VideoSourceColorInfo", "VideoFrameTiming", "VideoFrameGeometry", "VideoFrameRequest"),
            .. Qualified(FileSourceSdk, "OriginalImageReadRequest", "IOriginalImageLease", "OriginalImageDescription",
                "OriginalImageSourceColor", "OriginalImageColorKind", "ImageDeviceColorModel", "OriginalImageRequiresStandardDecoderException"),
            .. Qualified(NeutralSdk + ".FileWriter", "ColorWriterSessionInfo", "ProjectOutputIntent"),
            .. Qualified(NeutralSdk + ".Color", "PluginApiContract"),
        ]);
        RequireNeutral(References(neutralPath));
        CheckNeutralGraphProperties(neutralPath);

        var directXPath = SdkPath("Rendering.DirectX");
        var directXReferences = References(directXPath);
        RequireProductReferences("Rendering.DirectX", directXReferences);
        foreach (var reference in directXReferences)
        {
            Check(Framework(reference) || reference is NeutralSdk or "YukkuriMovieMaker.Plugin" or "Vortice.Direct2D1" or
                "Vortice.Direct3D11" or "Vortice.DirectX" or "Vortice.DXGI" or "Vortice.Mathematics" or
                "SharpGen.Runtime" or "SharpGen.Runtime.COM");
        }
        foreach (var path in new[] { neutralPath, directXPath })
        {
            Check(AssemblyName.GetAssemblyName(path).Version == Sdk.GetName().Version);
            using var sdk = new PEReader(File.OpenRead(path));
            Check(sdk.GetMetadataReader().ManifestResources.Count == 0);
            RequireCurrentSdkReferences(sdk.GetMetadataReader());
            CheckNoParticipantInternals(sdk.GetMetadataReader());
            CheckSdkMembers(sdk.GetMetadataReader());
        }
        CheckExports(directXPath, Qualified(DirectXSdk,
            "ColorBitmapView", "ColorDrawAction", "ColorDrawContext", "ColorDrawOptions", "ColorDrawTarget",
            "ColorGraphDrawAction", "ColorGraphView", "ColorManagedBitmap", "ColorManagement", "ColorOutputAction",
            "ColorSurface", "GeneratedColorOutput", "IColorBrushSource", "IColorGeneratedSource", "IColorGraphicsSession",
            "IColorImageOutput", "IColorManagementHost", "IColorSourceOutput", "IColorTransformNode", "IColorTransforms",
            "IColorTransitionSource", "IColorVideoEffectProcessor", "IColorVideoFileWriter",
            "IOriginalImageFileSource", "IStandardWicOriginalImageSource", "IVideoColorInputPlugin", "IVideoColorSource", "VideoRgbFrame", "IVideoRgbLease",
            "IExternalColorDrawing", "IExternalColorDrawScope", "IColorTimelineUpdates",
            "IProjectOutputReader", "IColorTextureTransforms", "IColorTextureTransform"));

        using var stream = File.OpenRead(directXPath);
        using var pe = new PEReader(stream);
        var metadata = pe.GetMetadataReader();
        CheckPublicMethods(metadata, "ColorManagement", "TryGetHost");
        CheckPublicMethods(metadata, "IColorManagementHost", "get_ConnectionStatus", "GetFeatureStatus", "TryBind");
        CheckPublicMethods(metadata, "IColorGraphicsSession", "get_Transforms", "Attach", "Attach", "Attach",
            "GetDrawingBounds", "UseGraph", "UseBrushInput", "Materialize", "Materialize", "RenderBitmap", "RenderBitmap",
            "RunDraw", "RunDraw");
        CheckPublicMethods(metadata, "IColorTransforms", "CreateGraphTransform");
        CheckPublicMethods(metadata, "IColorTransformNode", "get_Output", "Update", "ClearInput");
        CheckPublicMethods(metadata, "IColorSourceOutput", "UseOutput");
        CheckPublicMethods(metadata, "IColorImageOutput", "get_OutputColor");
        CheckFileSources(metadata);
        CheckExternalDrawing(metadata);
        CheckPublicMethods(metadata, "IColorVideoEffectProcessor", "get_InputKinds", "set_ColorContext");
        CheckPublicMethods(metadata, "IColorBrushSource", "SetDrawingColorSpace");
        CheckPublicMethods(metadata, "IColorTransitionSource", "SetWorkingColorSpace");
        CheckPublicMethods(metadata, "ColorGraphView", "get_Image", "get_Info", "get_Timeline");
        CheckPublicMethods(metadata, "ColorDrawContext", "get_DeviceContext", "DrawImage", "DrawImage", "DrawImage");
        CheckPublicMethods(metadata, "ColorSurface", "get_Bitmap", "get_Description", "get_Info", "Dispose");
        CheckPublicMethods(metadata, "ColorBitmapView", "get_Bitmap", "get_Description", "get_Info", "get_GraphicsDevices");
        CheckPublicMethods(metadata, "ColorManagedBitmap", "get_Description", "get_Info", "CopyPixels", "Dispose");
        CheckPublicMethods(metadata, "IColorGeneratedSource", "get_ColorOutputs");
        CheckPublicMethods(metadata, "IColorVideoFileWriter", "get_VideoInput", "PrepareColor", "WriteColorManagedVideo",
            "CompleteInput", "CommitOutput", "AbortOutput", "get_Completion");
        CheckPublicMethods(metadata, "IProjectOutputReader", "BindProjectOutput");
        CheckPublicMethods(metadata, "IColorTextureTransforms", "Prepare");
        CheckPublicMethods(metadata, "IColorTextureTransform", "get_EncodedTexture", "get_EncodedView", "Dispatch", "IsolateMemory");
        CheckDirectXInterfaces(metadata, "IColorTextureTransform", "System.IDisposable");
        CheckPublicSignature(metadata, "IProjectOutputReader", "BindProjectOutput",
            NeutralSdk + ".ColorResult`1<System.Func`1<" + NeutralSdk + ".ColorResult`1<" + NeutralSdk + ".FileWriter.ProjectOutputIntent>>>",
            "YukkuriMovieMaker.Plugin.FileWriter.IVideoFileWriterPlugin", "YukkuriMovieMaker.Project.VideoInfo");
        const string d3d = "Vortice.Direct3D11.";
        CheckPublicSignature(metadata, "IColorTextureTransforms", "Prepare", DirectXSdk + ".IColorTextureTransform",
            d3d + "ID3D11Device", "System.Int32", "System.Int32", NeutralSdk + ".ColorSpace", NeutralSdk + ".ColorSpace",
            NeutralSdk + ".ColorMapping", "System.Double", "System.Double");
        CheckPublicSignature(metadata, "IColorTextureTransform", "get_EncodedTexture", d3d + "ID3D11Texture2D");
        CheckPublicSignature(metadata, "IColorTextureTransform", "get_EncodedView", d3d + "ID3D11ShaderResourceView");
        CheckPublicSignature(metadata, "IColorTextureTransform", "Dispatch", "System.Void",
            d3d + "ID3D11DeviceContext", d3d + "ID3D11ShaderResourceView", "System.Boolean&");
        CheckPublicSignature(metadata, "IColorTextureTransform", "IsolateMemory", "System.Void");

        const string image = "Vortice.Direct2D1.ID2D1Image";
        const string imageInfo = NeutralSdk + ".ColorImageInfo";
        const string surfaceDescription = NeutralSdk + ".ColorSurfaceDescription";
        const string graphInfo = NeutralSdk + ".ColorGraphInfo";
        CheckPublicSignature(metadata, "GeneratedColorOutput", ".ctor", "System.Void", image, imageInfo);
        CheckPublicSignature(metadata, "GeneratedColorOutput", "get_StandardImage", image);
        CheckPublicSignature(metadata, "GeneratedColorOutput", "get_ImageInfo", imageInfo);
        CheckPublicSignature(metadata, "ColorGraphView", "get_Info", graphInfo);
        CheckPublicSignature(metadata, "ColorSurface", "get_Description", surfaceDescription);
        CheckPublicSignature(metadata, "ColorBitmapView", "get_Description", surfaceDescription);
        CheckPublicSignature(metadata, "ColorManagedBitmap", "get_Description", surfaceDescription);
        CheckPublicSignature(metadata, "ColorManagedBitmap", "CopyPixels", NeutralSdk + ".ColorStatus",
            "System.Span`1<System.Byte>", "System.Int32");
        CheckPublicSignature(metadata, "IColorTransformNode", "Update", NeutralSdk + ".ColorResult`1<" + imageInfo + ">",
            image, graphInfo + "&", NeutralSdk + ".ColorTransformPlan", NeutralSdk + ".ColorConversionConditions");
        CheckDirectXInterfaces(metadata, "IColorBrushSource", "YukkuriMovieMaker.Plugin.Brush.IBrushSource", "System.IDisposable");
        CheckDirectXInterfaces(metadata, "IColorTransitionSource", "YukkuriMovieMaker.Player.Video.ITransitionSource",
            "YukkuriMovieMaker.Player.Video.IDrawable", "System.IDisposable");

        if (candidateDirectory is null)
        {
            CheckExports(ProductOutput("ColorModel"), []);
            CheckExports(ProductOutput("ColorPipeline"), []);
            CheckExports(ProductOutput("Rendering.DirectX.Runtime"), []);
        }
        else
        {
            VerifyCutoverReferences(neutralPath);
            VerifyCutoverReferences(directXPath);
        }
    }

    private static void CheckExternalDrawing(MetadataReader metadata)
    {
        const string source = "YukkuriMovieMaker.Player.Video.ITimelineSource";
        const string context = "Vortice.Direct2D1.ID2D1DeviceContext";
        CheckPublicMethods(metadata, "IColorTimelineUpdates", "RegisterPreDrawReader", "IsCurrentSrgb");
        CheckPublicSignature(metadata, "IColorTimelineUpdates", "RegisterPreDrawReader", "System.IDisposable",
            "System.Func`3<" + source + ", YukkuriMovieMaker.Commons.IGraphicsDevicesAndContext, System.Boolean>",
            "System.Action`1<" + source + ">", "System.Action`1<System.Object>", "System.Boolean");
        CheckPublicSignature(metadata, "IColorTimelineUpdates", "IsCurrentSrgb", "System.Boolean", source, context);

        const string timeline = NeutralSdk + ".ColorTimelineInfo";
        const string status = NeutralSdk + ".ColorStatus";
        const string image = "Vortice.Direct2D1.ID2D1Image";
        const string scope = "IExternalColorDrawScope";
        CheckPublicSignature(metadata, "ColorGraphView", "get_Timeline", timeline);
        CheckPublicMethods(metadata, "IExternalColorDrawing", "CheckAccess", "OpenExternalDraw");
        CheckPublicSignature(metadata, "IExternalColorDrawing", "CheckAccess", status);
        CheckPublicSignature(metadata, "IExternalColorDrawing", "OpenExternalDraw",
            NeutralSdk + ".ColorResult`1<" + DirectXSdk + "." + scope + ">", "System.Nullable`1<" + NeutralSdk + ".ColorUpdateId>");
        CheckDirectXInterfaces(metadata, scope, "System.IDisposable");
        CheckPublicMethods(metadata, scope, "get_Timeline", "UseOutput", "TrackImage", "TrackImage", "DecodeLinearBt2020",
            "AcquireIntermediateTarget", "TrackRetirement", "BeginSubmission", "ReportEndDraw", "Finish");
        CheckPublicSignature(metadata, scope, "get_Timeline", timeline);
        CheckPublicSignature(metadata, scope, "UseOutput", status, DirectXSdk + ".ColorOutputAction");
        CheckPublicSignature(metadata, scope, "TrackImage", image, DirectXSdk + ".IColorTransformNode");
        CheckPublicSignature(metadata, scope, "TrackImage", image, image);
        CheckPublicSignature(metadata, scope, "DecodeLinearBt2020", image);
        CheckPublicSignature(metadata, scope, "AcquireIntermediateTarget", "Vortice.Direct2D1.ID2D1Bitmap1", NeutralSdk + ".Frames.PixelFormat");
        CheckPublicSignature(metadata, scope, "TrackRetirement", "System.Void", "System.Action`1<System.Boolean>");
        CheckPublicSignature(metadata, scope, "BeginSubmission", "System.Void", context);
        CheckPublicSignature(metadata, scope, "ReportEndDraw", "System.Void", "SharpGen.Runtime.Result");
        CheckPublicSignature(metadata, scope, "Finish", status);
    }

    private static void CheckFileSources(MetadataReader metadata)
    {
        const string plugin = "YukkuriMovieMaker.Plugin.";
        const string file = plugin + "FileSource.";
        CheckDirectXInterfaces(metadata, "IOriginalImageFileSource", file + "IImageFileSourcePlugin", plugin + "IPlugin");
        CheckDirectXInterfaces(metadata, "IStandardWicOriginalImageSource", DirectXSdk + ".IOriginalImageFileSource",
            file + "IImageFileSourcePlugin", plugin + "IPlugin");
        CheckPublicMethods(metadata, "IOriginalImageFileSource", "TryAcquireOriginalImage");
        CheckPublicSignature(metadata, "IOriginalImageFileSource", "TryAcquireOriginalImage", "System.Boolean",
            FileSourceSdk + ".OriginalImageReadRequest", FileSourceSdk + ".IOriginalImageLease&");

        CheckDirectXInterfaces(metadata, "IVideoColorInputPlugin", file + "IVideoFileSourcePlugin", plugin + "IPlugin");
        CheckPublicMethods(metadata, "IVideoColorInputPlugin", "OpenVideo");
        CheckPublicSignature(metadata, "IVideoColorInputPlugin", "OpenVideo", DirectXSdk + ".IVideoColorSource",
            "YukkuriMovieMaker.Commons.IGraphicsDevicesAndContext", "System.String", "System.Boolean",
            "System.Threading.CancellationToken", "System.Action`1<System.Threading.Tasks.Task>");
        CheckDirectXInterfaces(metadata, "IVideoColorSource", file + "IVideoFileSource", "System.IDisposable");
        CheckPublicMethods(metadata, "IVideoColorSource", "get_SourceSignal", "get_Completion", "ReadFrame",
            "ObserveUpdate", "Reset", "PrefetchFrameIndex");
        CheckPublicSignature(metadata, "IVideoColorSource", "get_SourceSignal", FileSourceSdk + ".VideoInputSourceSignal");
        CheckPublicSignature(metadata, "IVideoColorSource", "ReadFrame", DirectXSdk + ".VideoRgbFrame", FileSourceSdk + ".VideoFrameRequest");
        CheckPublicSignature(metadata, "IVideoColorSource", "ObserveUpdate", "System.IDisposable", "System.Boolean",
            "System.Action`2<System.TimeSpan, " + DirectXSdk + ".IVideoRgbLease>");
        CheckPublicSignature(metadata, "VideoRgbFrame", ".ctor", "System.Void", FileSourceSdk + ".VideoFrameRequest",
            DirectXSdk + ".IVideoRgbLease", FileSourceSdk + ".VideoFrameTiming", FileSourceSdk + ".VideoFrameGeometry",
            FileSourceSdk + ".VideoSourceColorInfo");
        CheckDirectXInterfaces(metadata, "IVideoRgbLease", "System.IDisposable");
        CheckPublicMethods(metadata, "IVideoRgbLease", "get_Bitmap", "get_Primaries", "get_Transfer", "get_Origin", "Retain", "Abandon");
        CheckPublicSignature(metadata, "IVideoRgbLease", "get_Bitmap", "Vortice.Direct2D1.ID2D1Bitmap1");
        CheckPublicSignature(metadata, "IVideoRgbLease", "Retain", DirectXSdk + ".IVideoRgbLease");
    }

    // 公開型の一覧に加え、全オーバーロード、列挙値を含む定数と各型の継承先も固定する。
    // 更新時は不一致の一覧を前版と照合し、契約変更を確認してから期待値を更新する。
    private static void CheckSdkMembers(MetadataReader metadata)
    {
        var assembly = metadata.GetString(metadata.GetAssemblyDefinition().Name);
        var expected = assembly switch
        {
            NeutralSdk => "572CDB4B2D94C40A24B75D46A7D370ABB331DAB9912C6414838E4519C9D5DAB5",
            DirectXSdk => "121527EFDA32C827A5468B2D68EFC99EB49E3053A0788A927A0427D69135598B",
            _ => throw new InvalidOperationException($"Unknown SDK: {assembly}."),
        };
        var members = string.Join("\n", SdkMembers(metadata).Order(StringComparer.Ordinal));
        var actual = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(members)));
        if (actual != expected)
        {
            throw new InvalidOperationException($"Unexpected {assembly} public signatures ({actual}):\n{members}");
        }
    }

    private static IEnumerable<string> SdkMembers(MetadataReader metadata)
    {
        var names = new Ymm4PatchMetadata.SignatureNames();
        foreach (var handle in metadata.TypeDefinitions)
        {
            if (PublicTypeName(metadata, handle) is not { } owner)
            {
                continue;
            }

            var type = metadata.GetTypeDefinition(handle);
            yield return owner;
            yield return $"{owner} : {names.TypeName(metadata, type.BaseType)}";
            foreach (var implementation in type.GetInterfaceImplementations().Select(metadata.GetInterfaceImplementation))
            {
                yield return $"{owner} implements {names.TypeName(metadata, implementation.Interface)}";
            }

            foreach (var method in type.GetMethods().Select(metadata.GetMethodDefinition).Where(IsPublicMethod))
            {
                yield return MethodKey(owner, metadata.GetString(method.Name), method.DecodeSignature(names, null));
            }

            foreach (var field in type.GetFields().Select(metadata.GetFieldDefinition))
            {
                if ((field.Attributes & FieldAttributes.FieldAccessMask) != FieldAttributes.Public)
                {
                    continue;
                }

                var key = $"{owner}::{metadata.GetString(field.Name)} {field.DecodeSignature(names, null)}";
                yield return key;
                if (!field.GetDefaultValue().IsNil)
                {
                    var constant = metadata.GetConstant(field.GetDefaultValue());
                    yield return $"{key} = {Convert.ToHexString(metadata.GetBlobBytes(constant.Value))}";
                }
            }
        }
    }

    private static string MethodKey(string owner, string method, MethodSignature<string> signature)
        => $"{owner}::{method} {signature.Header.RawValue}/{signature.GenericParameterCount}({string.Join(", ", signature.ParameterTypes)}) -> {signature.ReturnType}";

    private static void PublicSdkReferences()
    {
        var members = new HashSet<string>(StringComparer.Ordinal);
        foreach (var sdk in new[] { "PluginApi", "Rendering.DirectX" })
        {
            using var pe = new PEReader(File.OpenRead(ProductOutput(sdk)));
            members.UnionWith(SdkMembers(pe.GetMetadataReader()));
        }

        var names = new Ymm4PatchMetadata.SignatureNames();
        foreach (var participant in Participants)
        {
            using var pe = new PEReader(File.OpenRead(ProductOutput(participant)));
            var reader = pe.GetMetadataReader();
            foreach (var handle in reader.TypeReferences)
            {
                var scope = reader.GetTypeReference(handle).ResolutionScope;
                while (scope.Kind == HandleKind.TypeReference)
                {
                    scope = reader.GetTypeReference((TypeReferenceHandle)scope).ResolutionScope;
                }
                if (scope.Kind == HandleKind.AssemblyReference
                    && reader.GetString(reader.GetAssemblyReference((AssemblyReferenceHandle)scope).Name) is NeutralSdk or DirectXSdk)
                {
                    RequirePublic(names.GetTypeFromReference(reader, handle, 0));
                }
            }

            foreach (var reference in reader.MemberReferences.Select(reader.GetMemberReference))
            {
                // 構築済みの型でも MemberRef の引数は型定義の !0 などのまま記録される。
                var owner = names.TypeName(reader, reference.Parent)?.Split('<')[0];
                if (owner is null || !members.Contains(owner))
                {
                    continue;
                }

                var name = reader.GetString(reference.Name);
                RequirePublic(reference.GetKind() == MemberReferenceKind.Method
                    ? MethodKey(owner, name, reference.DecodeMethodSignature(names, null))
                    : $"{owner}::{name} {reference.DecodeFieldSignature(names, null)}");
            }

            void RequirePublic(string key)
            {
                if (!members.Contains(key))
                {
                    throw new InvalidOperationException($"{participant} references a non-public SDK contract: {key}.");
                }
            }
        }
    }

    private static void CheckNoParticipantInternals(MetadataReader metadata)
    {
        foreach (var handle in metadata.GetAssemblyDefinition().GetCustomAttributes())
        {
            var attribute = metadata.GetCustomAttribute(handle);
            if (attribute.Constructor.Kind != HandleKind.MemberReference)
            {
                continue;
            }

            var constructor = metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
            if (constructor.Parent.Kind != HandleKind.TypeReference ||
                metadata.GetString(metadata.GetTypeReference((TypeReferenceHandle)constructor.Parent).Name) != "InternalsVisibleToAttribute")
            {
                continue;
            }

            var value = metadata.GetBlobReader(attribute.Value);
            Check(value.ReadUInt16() == 1);
            var friend = new AssemblyName(value.ReadSerializedString()!).Name!;
            Check(!friend.EndsWith(".EmbeddedAdapter", StringComparison.OrdinalIgnoreCase));
            Check(!Participants.Any(name => string.Equals(friend, ProductIdentityPrefix + "." + name, StringComparison.OrdinalIgnoreCase)));
        }
    }

    private static string[] Qualified(string ns, params string[] names) =>
        names.Select(name => ns + "." + name).ToArray();

    private static void CheckNeutralGraphProperties(string path)
    {
        using var stream = File.OpenRead(path);
        using var pe = new PEReader(stream);
        var metadata = pe.GetMetadataReader();
        CheckProperties("FileSource.VideoInputSourceSignal", "StorageId", "BitDepth", "Primaries", "Transfer",
            "Matrix", "Range", "ReferenceWhiteNits", "NominalPeakNits");
        CheckProperties("FileSource.VideoFrameRequest", "Position", "AssignmentId", "AssignmentGeneration",
            "OverridePrimaries", "OverrideTransfer", "OverrideMatrix", "OverrideRange", "AllowReliableEmbeddedMetadata",
            "AllowCodecContainerInference", "AllowAssumedColorFallback", "IsExport", "AllowQueuedRead", "CancellationToken", "RequireCurrent");
        CheckProperties("FileSource.OriginalImageDescription", "Width", "Height", "Model", "SampleDepth", "OriginalIndexDepth",
            "OriginalGray", "SampleAlpha", "AcquisitionId", "SourceColor", "Dpi", "OriginalAlpha");
        CheckPublicMethods(metadata, "FileSource.IOriginalImageLease", "get_Description", "get_Samples", "get_SeparateAlpha");
        CheckPublicSignature(metadata, "FileSource.IOriginalImageLease", "get_Description", FileSourceSdk + ".OriginalImageDescription");
        CheckPublicSignature(metadata, "FileSource.IOriginalImageLease", "get_Samples", "System.ReadOnlyMemory`1<System.UInt16>");
        CheckPublicSignature(metadata, "FileSource.IOriginalImageLease", "get_SeparateAlpha", "System.ReadOnlyMemory`1<System.UInt16>");
        CheckPublicSignature(metadata, "FileSource.OriginalImageReadRequest", "TransferOwnership", FileSourceSdk + ".IOriginalImageLease",
            FileSourceSdk + ".OriginalImageDescription", "System.UInt16[]", "System.UInt16[]");
        CheckPublicSignature(metadata, "FileSource.OriginalImageSourceColor", "CopyIccBytes", "System.Byte[]");
        CheckPublicMethods(metadata, "IColorEffectPlacementObserver", "MayChangeOutput", "OnPlacementChanged");
        CheckPublicMethods(metadata, "IColorEffectPreviewInputSource", "get_PreviewInputObserver");
        CheckPublicMethods(metadata, "IColorEffectPreviewInputObserver", "OnPreviewInputs");
        CheckPublicSignature(metadata, "IColorEffectPlacementObserver", "MayChangeOutput", "System.Boolean", "System.String");
        CheckPublicSignature(metadata, "IColorEffectPlacementObserver", "OnPlacementChanged", "System.Void",
            NeutralSdk + ".ColorEffectPlacement");
        CheckPublicSignature(metadata, "IColorEffectPreviewInputSource", "get_PreviewInputObserver",
            NeutralSdk + ".IColorEffectPreviewInputObserver");
        CheckPublicSignature(metadata, "IColorEffectPreviewInputObserver", "OnPreviewInputs", "System.Void",
            NeutralSdk + ".ColorEffectPreviewFrame", "System.Int64", NeutralSdk + ".ColorEffectPreviewInput");
        CheckProperties("ColorImageInfo", "Color", "Origin", "Alpha", "Precision", "SourceDpi", "ToneOutputPeakNits", "ReferencePeakNits");
        CheckProperties("ColorGraphInfo", "ImageInfo", "UpdateId");
        CheckProperties("ColorTimelineInfo", "Graph", "Width", "Height", "ProjectOutput", "TimelineHdrTargetPeakNits",
            "ProjectOutputProfile", "ProjectSdrWhiteNits", "ProjectHdrPeakNits", "MustNotReExpand", "ContentFingerprint",
            "ContentPeakNits", "IsSrgb", "Position");
        CheckProperties("ColorEffectContext", "Input", "DrawingColor", "Conditions", "ProjectOutput",
            "TimelineHdrTargetPeakNits", "InputReferencePeakNits", "InputSdrWhiteNits");
        foreach (var property in FindType(metadata, NeutralSdk, "ColorEffectContext").GetProperties().Select(metadata.GetPropertyDefinition))
        {
            if (metadata.GetString(property.Name) is "ProjectOutput" or "TimelineHdrTargetPeakNits" or "InputReferencePeakNits" or "InputSdrWhiteNits")
            {
                Check(IsPublic(property.GetAccessors().Getter) && !IsPublic(property.GetAccessors().Setter));
            }
        }
        CheckProperties("ColorSurfaceDescription", "Format", "Alpha", "Width", "Height", "Dpi", "DrawingBounds");

        void CheckProperties(string type, params string[] expected)
        {
            var actual = FindType(metadata, NeutralSdk + "." + type).GetProperties().Select(metadata.GetPropertyDefinition)
                .Where(property => IsPublic(property.GetAccessors().Getter) || IsPublic(property.GetAccessors().Setter))
                .Select(property => metadata.GetString(property.Name)).ToArray();
            RequireSameNames(type, actual, expected);
        }

        bool IsPublic(MethodDefinitionHandle handle) => !handle.IsNil && IsPublicMethod(metadata.GetMethodDefinition(handle));
    }

    private static void CheckExports(string path, string[] expected)
    {
        using var stream = File.OpenRead(path);
        using var pe = new PEReader(stream);
        var metadata = pe.GetMetadataReader();
        var assemblyName = metadata.GetString(metadata.GetAssemblyDefinition().Name);
        Check(Path.GetFileNameWithoutExtension(path) == assemblyName);
        Check(metadata.ExportedTypes.Count == 0);
        var actual = metadata.TypeDefinitions.Select(handle => PublicTypeName(metadata, handle))
            .OfType<string>().Order(StringComparer.Ordinal).ToArray();
        Console.WriteLine($"PUBLIC {assemblyName} ({actual.Length} types)");
        foreach (var name in actual)
        {
            Console.WriteLine("  " + name);
        }
        RequireSameNames(assemblyName, actual, expected);
    }

    private static string? PublicTypeName(MetadataReader metadata, TypeDefinitionHandle handle)
    {
        var type = metadata.GetTypeDefinition(handle);
        var name = metadata.GetString(type.Name);
        return (type.Attributes & TypeAttributes.VisibilityMask) switch
        {
            TypeAttributes.Public => metadata.GetString(type.Namespace) + "." + name,
            TypeAttributes.NestedPublic when PublicTypeName(metadata, type.GetDeclaringType()) is { } parent => parent + "+" + name,
            _ => null,
        };
    }

    private static void CheckPublicMethods(MetadataReader metadata, string type, params string[] expected)
    {
        var actual = PublicMethods(metadata, type).Select(method => metadata.GetString(method.Name)).ToArray();
        RequireSameNames(type, actual, expected);
    }

    private static void CheckPublicSignature(MetadataReader metadata, string type, string methodName,
        string returnType, params string[] parameters)
    {
        var names = new Ymm4PatchMetadata.SignatureNames();
        var matches = PublicMethods(metadata, type).Where(method => metadata.GetString(method.Name) == methodName)
            .Select(method => method.DecodeSignature(names, null))
            .Count(signature => signature.ReturnType == returnType && signature.ParameterTypes.SequenceEqual(parameters));
        if (matches != 1)
        {
            throw new InvalidOperationException($"{type}.{methodName}({string.Join(", ", parameters)}) -> {returnType}: found {matches} matching signatures.");
        }
    }

    private static IEnumerable<MethodDefinition> PublicMethods(MetadataReader metadata, string type)
        => FindType(metadata, metadata.GetString(metadata.GetAssemblyDefinition().Name) + "." + type)
            .GetMethods().Select(metadata.GetMethodDefinition).Where(IsPublicMethod);

    private static bool IsPublicMethod(MethodDefinition method)
        => (method.Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Public;

    private static TypeDefinition FindType(MetadataReader metadata, string ns, string type)
        => metadata.TypeDefinitions.Select(metadata.GetTypeDefinition)
            .Single(definition => metadata.GetString(definition.Name) == type && metadata.GetString(definition.Namespace) == ns);

    private static void CheckDirectXInterfaces(MetadataReader metadata, string type, params string[] expected)
    {
        var names = new Ymm4PatchMetadata.SignatureNames();
        var actual = FindType(metadata, DirectXSdk, type).GetInterfaceImplementations().Select(metadata.GetInterfaceImplementation)
            .Select(implementation => names.TypeName(metadata, implementation.Interface) ?? "").ToArray();
        RequireSameNames(type, actual, expected);
    }

    private static void RequireSameNames(string subject, string[] actual, string[] expected)
    {
        if (!actual.Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal)))
        {
            throw new InvalidOperationException($"{subject}: expected [{string.Join(", ", expected)}], found [{string.Join(", ", actual)}].");
        }
    }

    private static void VerifyCutoverReferences()
    {
        foreach (var component in Products.Keys)
        {
            VerifyCutoverReferences(ProductOutput(component));
        }
    }

    private static void VerifyCutoverReferences(string path)
    {
        using var stream = File.OpenRead(path);
        using var reader = new PEReader(stream);
        VerifyCutoverReferences(reader.GetMetadataReader());
    }

    private static void VerifyCutoverReferences(MetadataReader metadata)
    {
        var typeNames = metadata.TypeDefinitions.Select(handle => metadata.GetTypeDefinition(handle).Name)
            .Concat(metadata.TypeReferences.Select(handle => metadata.GetTypeReference(handle).Name))
            .Select(metadata.GetString);
        var memberNames = metadata.MethodDefinitions.Select(handle => metadata.GetMethodDefinition(handle).Name)
            .Concat(metadata.MemberReferences.Select(handle => metadata.GetMemberReference(handle).Name))
            .Select(metadata.GetString);
        var remaining = typeNames.Where(name => RetiredSdkTypes.Contains(name) || name.StartsWith("PublicRgbImageExecution", StringComparison.Ordinal))
            .Concat(memberNames.Where(RetiredSdkMembers.Contains)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (remaining.Length != 0)
        {
            var component = metadata.GetString(metadata.GetAssemblyDefinition().Name);
            throw new InvalidOperationException($"{component}: retired contracts [{string.Join(", ", remaining)}].");
        }
    }
}
