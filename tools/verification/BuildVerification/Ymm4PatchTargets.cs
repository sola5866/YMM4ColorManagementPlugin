using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

internal static class Ymm4PatchTargets
{
    private const string Player = "YukkuriMovieMaker.Player.";
    private const string Video = Player + "Video.";
    private const string Items = Video + "Items.";
    private const string Project = "YukkuriMovieMaker.Project.";
    private const string Plugin = "YukkuriMovieMaker.Plugin.";
    private const string Commons = "YukkuriMovieMaker.Commons.";
    private const string Effects = Plugin + "Effects.";
    private const string ItemEditor = "YukkuriMovieMaker.ItemEditor.";

    private const string Graphics = Commons + "IGraphicsDevices";
    private const string GraphicsContext = Commons + "IGraphicsDevicesAndContext";
    private const string ItemDescription = Video + "TimelineItemSourceDescription";
    private const string TimelineUsage = Video + "TimelineSourceUsage";
    private const string TimelineSource = Video + "TimelineSource";
    private const string Bitmap = "Vortice.Direct2D1.ID2D1Bitmap";
    private const string Bitmap1 = "Vortice.Direct2D1.ID2D1Bitmap1";
    private const string Image = "Vortice.Direct2D1.ID2D1Image";
    private const string Void = "System.Void";
    private const string Bool = "System.Boolean";
    private const string Int = "System.Int32";
    private const string String = "System.String";
    private const string Time = "System.TimeSpan";
    private const string Task = "System.Threading.Tasks.Task";
    private const BindingFlags Public = BindingFlags.Public;
    private const BindingFlags NonPublic = BindingFlags.NonPublic;
    private const BindingFlags Either = Public | NonPublic;

    // SceneComposition は .Scene と .Composite、Preview の Target は個別の GUID を実行時に付ける。
    private static readonly Dictionary<string, string[]> patchOwners = new(StringComparer.Ordinal)
    {
        ["Integration"] =
        [
            "EffectFactories", "SourceInput", "Transition", "TimelineRoot", "TimelineReprocess", "TimelineItems",
            "TimelineBackground", "SceneComposition", "NativePrefetchPreparation", "StandardTimelineImage",
            "NativeTimelineOutput", "StockLeaves", "SelectedItemRead", "FrameBufferInput", "ProjectSave",
            "ProjectModel", "Terminal", "Snapshot", "Writer", "VideoSourceUpdates", "VideoSourceFactory", "StockWic", "Brush",
        ],
        ["Preview"] = ["Bootstrap", "Draw", "Retirement", "Target."],
    };

    internal static void VerifyOwners(string component, MetadataReader reader)
    {
        var owners = patchOwners.GetValueOrDefault(component, []);
        var harmony = reader.AssemblyReferences.Select(reader.GetAssemblyReference)
            .Any(reference => reader.GetString(reference.Name) == "0Harmony");
        if (harmony != (owners.Length != 0))
        {
            throw new InvalidOperationException($"Unexpected Harmony dependency in {component}.");
        }

        var literals = new HashSet<string>(StringComparer.Ordinal);
        for (var handle = reader.GetNextHandle(default(UserStringHandle)); !handle.IsNil; handle = reader.GetNextHandle(handle))
        {
            literals.Add(reader.GetUserString(handle));
        }

        foreach (var (product, ids) in patchOwners)
        {
            foreach (var id in ids)
            {
                var owner = $"YMM4ColorManagementPlugin.{product}.{id}";
                if (literals.Contains(owner) != (component == product))
                {
                    throw new InvalidOperationException($"Incorrect Harmony owner in {component}: {owner}.");
                }
            }
        }

        if (component == "Integration" && (!literals.Contains(".Scene") || !literals.Contains(".Composite")))
        {
            throw new InvalidOperationException("Missing scene or composite Harmony owner suffix.");
        }
    }

    internal static void Verify(string directory)
    {
        var errors = new List<string>();
        int targetCount = 0;
        int anchorCount = 0;
        Inspect("YukkuriMovieMaker.dll", CheckApplication);
        Inspect("YukkuriMovieMaker.Plugin.dll", CheckPlugin);

        // Scene ブラシは標準 Community DLL がある構成だけで取り付ける。
        const string community = "YukkuriMovieMaker.Plugin.Community.dll";
        if (File.Exists(Path.Combine(directory, community)))
        {
            Inspect(community, check => check.Method(
                "YukkuriMovieMaker.Plugin.Community.Brush.Scene.SceneBrushSource", "Update", Public, Bool, ItemDescription));
        }
        else
        {
            Console.WriteLine($"OPTIONAL {community} is absent; Scene brush patch is unavailable.");
        }

        if (errors.Count != 0)
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, errors));
        }

        Console.WriteLine($"YMM4 metadata: {targetCount} patch targets, {anchorCount} additional dynamic entry points.");

        void Inspect(string file, Action<Ymm4PatchMetadata> inspect)
        {
            using var pe = new PEReader(File.OpenRead(Path.Combine(directory, file)));
            var check = new Ymm4PatchMetadata(file, pe.GetMetadataReader(), errors);
            inspect(check);
            targetCount += check.TargetCount;
            anchorCount += check.AnchorCount;
        }
    }

    // Integration と Preview で同じメソッドを使う箇所は、共通の対象を一度だけ照合する。
    private static void CheckApplication(Ymm4PatchMetadata check)
    {
        // ProjectModelConnection / ProjectSnapshotSaveConnection
        const string mainModel = Project + "MainModel";
        check.Method(mainModel, "CreateNewProject", Public, Void, Project + "VideoInfo", Project + "TimelineVerticalLine");
        check.Method(mainModel, "OpenProjectAsync", Public, Task, String, Project + "Project", Commons + "ProgressMessage");
        check.Method(mainModel, "DisposeCore", NonPublic, Void);
        check.Method("YukkuriMovieMaker.ViewModels.MainViewModel", "Dispose", Public, Void);
        check.Method(Project + "Project", ".ctor", Public, Void,
            Int, Project + "Scenes", String, String, "System.Collections.Generic.Dictionary`2<" + String + ", " + Plugin + "SerializableToolState>");

        // TimelineRootUpdateConnection / TimelineItemUpdateConnection / TimelineBackgroundConnection /
        // NativeTimelineOutputConnection / NativePrefetchPreparationConnection
        check.SinglePublicConstructor(TimelineSource, [GraphicsContext, Project + "Scene", Video + "IItemPicker"]);
        check.Method(TimelineSource, "Update", Public, Void, Time, TimelineUsage);
        check.Method(TimelineSource, "Dispose", Either, Void, Bool);
        check.Method(TimelineSource, "get_Output", Public, Image);
        // Prefetch は本体をパッチする。準備用デリゲートは本体の IL 中の参照から実行時に特定する。
        check.Method(TimelineSource, "PrefetchResources", NonPublic, Void, Int, TimelineUsage);

        // SelectedItemReadConnection / StandardTimelineImageConnection
        const string editedItem = ItemEditor + "EffectedItemSourceAndDevices";
        const string editedTimeline = ItemEditor + "TimelineSourceAndDevices";
        check.Method(editedItem, "Update", Public, Void, Time, TimelineUsage);
        check.Method(editedItem, "Dispose", NonPublic, Void, Bool);
        check.Method(editedTimeline, "RenderD2D1Bitmap", Public, Bitmap1, "Vortice.RawRectF&");
        check.Method(editedTimeline, "get_Output", Public, Image);
        check.Method(editedTimeline, "Update", Public, Void, Time, TimelineUsage);
        check.Method(editedTimeline, "Dispose", NonPublic, Void, Bool);

        // StockLeafUpdateConnection とその Spectrum / Text 分岐
        foreach (var leaf in new[] { "ImageSource", "TachieSource", "ShapeSource" })
        {
            check.Method(Items + leaf, "Update", Either, Void, ItemDescription);
            check.Method(Items + leaf, "Dispose", Either, Void, Bool);
        }

        check.Method(Items + "ShapeGeometry.AudioSpectrumShapeSource", "Update", Public, Void, ItemDescription);
        check.Method(Video + "EffectedItemSource", "UpdateSource", NonPublic, Void, ItemDescription);

        // EffectedSourceInputConnection / NativePrefetchPreparationConnection / FrameBufferInputConnection
        const string effectedOutput = Video + "EffectedSourceOutput";
        check.Method(effectedOutput, "Update", Public, Void, Int, Int, Video + "ISourceOutput", ItemDescription,
            "System.Collections.Generic.List`1<" + Video + "TimeSourceAndEffectPair>", Bool);
        check.UniqueMethodName(effectedOutput, "Update", Public);
        check.Method(Video + "EffectedItemSource", "UpdateEffects", NonPublic, Void, ItemDescription);
        check.Method(Video + "EffectedItemSource", "Update", Public, Void, ItemDescription);
        check.Method(Items + "FrameBufferSource", "Update", Public, Void, ItemDescription);

        // SceneCompositionConnection / TransitionCompositionConnection
        check.Method(Items + "SceneSource", "Update", Public, Void, ItemDescription);
        check.Method(Items + "CompositeSource", "Update", Public, Void, ItemDescription);
        check.Method(Items + "TransitionSource", "Update", Public, Void, ItemDescription);
        check.Method(Items + "TransitionSource+EffectedTimelineSource", "Update", Public, Void, ItemDescription,
            "System.Collections.Generic.IEnumerable`1<" + Effects + "IVideoEffect>");

        // VideoSourceUpdateConnection / VideoSourceFactoryConnection / BrushCompositionConnection
        check.Method(Items + "VideoSource", "Update", Public, Void, ItemDescription);
        check.Method(Items + "VideoSource", "Dispose", NonPublic, Void, Bool);
        check.Method(Items + "ShapeGeometry.FanShapeSource", "Update", Public, Void, ItemDescription);
        const string bitmapBrush = "YukkuriMovieMaker.Brush.BitmapBrushSource";
        check.Method(bitmapBrush, "Update", Public, Bool, ItemDescription);
        check.Method(bitmapBrush, "Dispose", NonPublic, Void, Bool);

        // PreviewPlayerDrawHooks / NativePreviewTargetConnection / TimelineReprocessConnection / NativeSnapshotConnection
        const string player = Player + "TimelineVideoPlayer";
        check.SinglePublicConstructor(player);
        check.Method(player, "Draw", NonPublic, Void);
        check.Method(player, "Edit", NonPublic, Void);
        check.Method(player, "Dispose", NonPublic, Void, Bool);
        check.Method(player, "BeginVideoTask", Public, Void);
        check.Method(player, "RenderCurrentFrameBitmap", NonPublic, Bitmap1, GraphicsContext, Bool);
        // 単体 Preview は timelineVideo の宣言型で Dispose を解決する。管理時は中核から終了通知を受ける。
        check.FieldType(player, "timelineVideo", TimelineSource);
        const string audioPlayer = Player + "TimelineAudioPlayer";
        check.BaseType(player, audioPlayer);
        check.Method(audioPlayer, "OnExceptionThrown", Either, Void, Player + "TimelinePlayerExceptionThrownEventArgs+SourceThread", "System.Exception");

        const string renderTargets = Player + "TimelineVideoPlayerRenderTargetResources";
        check.Method(renderTargets, ".ctor", Either, Void, GraphicsContext, "System.IntPtr", Int, Int);
        check.Method(renderTargets, "Resize", Either, Void, Int, Int);
        check.Method(renderTargets, "Dispose", NonPublic, Void, Bool);

        // NativeWriterConnection: CreateFileAsync 本体の非同期状態機械、そこから辿るタスク起動と映像処理は
        // 属性と IL の呼出し関係で実行時に選ぶ。普段のパッチ対象でもある CreateFileAsync と Render を照合する。
        const string writer = "YukkuriMovieMaker.VideoFileWriter.VideoFileWriter";
        check.Method(writer, "CreateFileAsync", Public, Task, Commons + "ProgressMessage", "System.Threading.CancellationToken");
        check.Method(writer, "Render", NonPublic, Void, TimelineSource, Bitmap, Int);
        check.Method("YukkuriMovieMaker.CommandLine.CommandLineEncoder", "PrepareScenesAsync", NonPublic | BindingFlags.Static,
            Task + "`1<" + Project + "Scenes>", Project + "Project");

        // Writer 設定画面のデリゲートは、唯一の公開コンストラクターから IL を追って選ぶ。
        check.SinglePublicConstructor("YukkuriMovieMaker.ViewModels.Mp4ConfigViewModel", anchor: true);
        // HostTerminalConnection は Window.Closed へ登録されるハンドラーを CreateNewWindow の IL から選ぶ。
        check.Anchor("YukkuriMovieMaker.App", "CreateNewWindow", NonPublic, "YukkuriMovieMaker.Views.MainView", Int);
    }

    private static void CheckPlugin(Ymm4PatchMetadata check)
    {
        // StockWicBitmapConnection はプロバイダーを実行時の一覧から探す。パッチは共通のファクトリーと資源破棄に適用する。
        check.Method(Plugin + "ImageFileSourceFactory", "Create", Public | BindingFlags.Static, Plugin + "IImageFileSource", Graphics, String);
        check.Method(Plugin + "BitmapResource", "Dispose", NonPublic, Void, Bool);

        // VideoSourceFactoryConnection / VideoSourceUpdateConnection / BrushCompositionConnection
        check.Method(Plugin + "VideoFileSourceFactory", "Create", Public | BindingFlags.Static, Plugin + "FileSource.IVideoFileSource", Graphics, String);
        check.Method(Plugin + "CachedVideoFileSource", "Update", Public, Void, Time);
        check.Method(Plugin + "CachedVideoFileSource", "Dispose", NonPublic, Void, Bool);
        check.Method(Plugin + "Brush.BrushWrapperSource", "UpdateCore", NonPublic, Bool,
            "System.Func`2<" + Plugin + "Brush.IBrushSource, " + Bool + ">");

        // EffectedSourceInputConnection。EffectFactoryConnection の GetRegisteredEffects は Vortice のメソッド。
        check.Method(Video + "Effects.VideoEffectProcessorBase", "Dispose", NonPublic, Void, Bool);
    }
}
