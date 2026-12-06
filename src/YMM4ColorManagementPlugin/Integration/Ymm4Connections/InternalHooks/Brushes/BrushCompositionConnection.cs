// YMM4 が選択したブラシの更新を使い、親の描画で求められた色と配置白を対応付ける。
using YMM4ColorManagementPlugin.Integration.Composition.Timeline.Brushes;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.Brush;
using YukkuriMovieMaker.Plugin.FileSource;
using YukkuriMovieMaker.Project.Items;
using YukkuriMovieMaker.Player.Video;

namespace YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.Brushes
{
    internal sealed partial class BrushCompositionConnection(Func<BrushCompositionConnection.Target?, BrushCompositionConnection.Target?> getFanTarget,
        Func<ITimelineSource, TimeSpan, TimelineSourceUsage, BrushCompositionConnection.Target, ID2D1Image?>? readScene = null,
        IColorManagedFileSourceReads? fileReads = null,
        Func<IGpuRgbRead, BrushCompositionConnection.Target, NativeBitmapBrushVideoFrame>? prepareFileBitmap = null,
        Action<NativeBitmapBrushVideoFrame>? holdFileBitmap = null,
        Func<bool>? hasDrawingScope = null,
        Action<FrameLease>? holdDrawingFrame = null)
        : IColorManagedBrushTargets, IDisposable
    {
        internal sealed record Target(ResolvedRgbColor Color, double PlacementWhite, bool UseFanFileColor = false,
            SceneDrawingColor? PublicTarget = null);
        private sealed class Selection
        {
            internal Target? ParentTarget;
            internal Target? NotifiedTarget;
            internal IBrushSource? NotifiedSource;
            internal Target? StockFanTarget;
        }

        private static readonly object bindingGate = new();
        private static BrushCompositionConnection? active;
        [ThreadStatic] private static IBrushSource? fanWrapper;
        private static readonly Type wrapperType = typeof(IBrushSource).Assembly.GetType(
            "YukkuriMovieMaker.Plugin.Brush.BrushWrapperSource", throwOnError: true)!;
        private static readonly MethodInfo selectUpdate = typeof(Func<IBrushSource, bool>).GetMethod("Invoke")!;
        private static readonly MethodInfo fanBrushUpdate = typeof(BrushSourceExtensions).GetMethod(nameof(BrushSourceExtensions.Update),
            [typeof(IBrushSource), typeof(BrushSourceDescription)])!;
        private readonly Harmony harmony = new("YMM4ColorManagementPlugin.Integration.Brush");
        private readonly ConditionalWeakTable<IBrushSource, Selection> selections = new();
        private readonly ConditionalWeakTable<IBrushSource, object> compatibleSources = new();
        private readonly ColorEncodingPlanCache brushPlans = new();
        private readonly IColorManagedFileSourceReads? fileReaderService = fileReads;
        private readonly Func<IGpuRgbRead, Target, NativeBitmapBrushVideoFrame>? prepareFileImage = prepareFileBitmap;
        private readonly Action<NativeBitmapBrushVideoFrame>? retainFileImage = holdFileBitmap;
        private readonly Func<bool>? drawingScopeAvailable = hasDrawingScope;
        private readonly Action<FrameLease>? retainDrawingFrame = holdDrawingFrame;
        private (MethodInfo Wrapper, MethodInfo Fan)? patches;
        private bool closed;

        internal static (MethodInfo Wrapper, MethodInfo Fan) ResolveTargets()
        {
            var wrapper = wrapperType.GetMethod("UpdateCore", BindingFlags.Instance | BindingFlags.NonPublic,
                [typeof(Func<IBrushSource, bool>)]);
            var fanType = typeof(ShapeItem).Assembly.GetType(
                "YukkuriMovieMaker.Player.Video.Items.ShapeGeometry.FanShapeSource", throwOnError: true)!;
            var fan = fanType.GetMethod("Update", [typeof(YukkuriMovieMaker.Player.Video.TimelineItemSourceDescription)]);
            if (wrapper?.ReturnType != typeof(bool) || fan?.ReturnType != typeof(void))
            {
                throw new NotSupportedException("Native brush update signatures changed.");
            }

            return (wrapper, fan);
        }

        internal void Install()
        {
            lock (bindingGate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                if (active is not null)
                {
                    throw new InvalidOperationException("Another Host owns the brush connection.");
                }

                var targets = ResolveTargets();
                NativeDelegateResolver.RequireUnpatched(targets.Wrapper);
                NativeDelegateResolver.RequireUnpatched(targets.Fan);
                patches = targets;
                harmony.Patch(targets.Wrapper, transpiler: new(Method(nameof(RewriteWrapper))));
                harmony.Patch(targets.Fan, transpiler: new(Method(nameof(RewriteFan))));
                if (readScene is not null)
                {
                    InstallSceneBrush();
                }

                if (fileReaderService is not null && prepareFileImage is not null && retainFileImage is not null && drawingScopeAvailable is not null)
                {
                    InstallBitmapBrush();
                }

                active = this;
            }
        }

        private static MethodInfo Method(string name) => typeof(BrushCompositionConnection).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)!;

        private static IEnumerable<CodeInstruction> RewriteWrapper(IEnumerable<CodeInstruction> instructions)
            => Rewrite(instructions, selectUpdate, Method(nameof(UpdateSelectedBrush)), loadWrapper: true);

        private static IEnumerable<CodeInstruction> RewriteFan(IEnumerable<CodeInstruction> instructions)
            => Rewrite(instructions, fanBrushUpdate, Method(nameof(UpdateFanBrush)), loadWrapper: false);

        private static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions, MethodInfo original,
            MethodInfo replacement, bool loadWrapper)
        {
            var codes = instructions.Select(code => new CodeInstruction(code)).ToList();
            var matches = codes.Select((code, index) => (code, index)).Where(entry => entry.code.Calls(original)).ToArray();
            if (matches is not [var call] || call.code.blocks.Count != 0)
            {
                throw new NotSupportedException("Native brush update call site changed.");
            }

            if (loadWrapper)
            {
                var wrapper = new CodeInstruction(OpCodes.Ldarg_0);
                wrapper.labels.AddRange(call.code.labels);
                call.code.labels.Clear();
                codes.Insert(call.index, wrapper);
            }
            call.code.opcode = OpCodes.Call;
            call.code.operand = replacement;
            return codes;
        }

        private static bool UpdateFanBrush(IBrushSource wrapper, BrushSourceDescription description)
        {
            var previous = fanWrapper;
            fanWrapper = wrapper;
            try
            {
                return BrushSourceExtensions.Update(wrapper, description);
            }
            finally { fanWrapper = previous; }
        }

        private static bool UpdateSelectedBrush(Func<IBrushSource, bool> update, IBrushSource source, IBrushSource wrapper)
        {
            var isFan = ReferenceEquals(fanWrapper, wrapper);
            BrushCompositionConnection? owner;
            lock (bindingGate)
            {
                owner = active;
            }

            if (owner is null)
            {
                return update(source);
            }

            if (source is IColorBrushSource typed)
            {
                owner.Notify(wrapper, source, isFan);
                var changed = update(source);
                if (owner.drawingScopeAvailable?.Invoke() == true && typed.DrawingFrame is { } borrowed)
                {
                    owner.retainDrawingFrame?.Invoke(borrowed);
                }
                return changed;
            }
            if (source is IColorManagedBrushSource)
            {
                owner.Notify(wrapper, source, isFan);
            }
            else if (owner.CanReadSceneBrush(source))
            {
                if (owner.GetBrushTarget(wrapper, isFan) is { } target)
                {
                    return owner.UpdateSceneBrush(update, source, target);
                }
            }
            else if (owner.CanReadBitmapBrush(source))
            {
                var target = owner.GetBrushTarget(wrapper, isFan);
                if (target is not null || isFan)
                {
                    return owner.UpdateBitmapBrush(update, source, target);
                }
            }
            return update(source);
        }

        private Target? GetBrushTarget(IBrushSource wrapper, bool isFan)
        {
            if (!selections.TryGetValue(wrapper, out var selection))
            {
                if (!isFan)
                {
                    return null;
                }

                selection = selections.GetOrCreateValue(wrapper);
            }
            lock (selection)
            {
                return selection.ParentTarget ?? (isFan
                    ? selection.StockFanTarget = getFanTarget(selection.StockFanTarget) : null);
            }
        }

        internal ColorStatus SetBrushTarget(IBrushSource wrapper, SceneDrawingColor target)
        {
            if (wrapper.GetType() != wrapperType)
            {
                return ColorStatus.WrongSource;
            }

            lock (bindingGate)
            {
                if (!ReferenceEquals(active, this))
                {
                    return ColorStatus.Stopped;
                }
            }

            if (selections.TryGetValue(wrapper, out var previous))
            {
                lock (previous)
                {
                    if (previous.ParentTarget?.PublicTarget == target)
                    {
                        return ColorStatus.Success;
                    }
                }
            }

            try
            {
                var source = PublicSourceColor.Describe(target.Space, PluginApi.Frames.AlphaMode.Premultiplied);
                var placed = SourceRgbDescriptionResolver.BindPlacement(source, target.SdrWhiteNits, brushPlans);
                var plan = brushPlans.Resolve(SourceRgbDescriptionResolver.View(source), new(placed.Encoding, placed.Semantics), requireInverse: false);
                var resolved = plan.DescribeResolved(placed.Semantics.ReferenceKind);
                return SetTarget(wrapper, new(resolved, target.SdrWhiteNits, PublicTarget: target))
                    ? ColorStatus.Success : ColorStatus.Stopped;
            }
            catch (Exception error) when (error is ArgumentException or FormatException or NotSupportedException or InvalidOperationException)
            {
                return ColorStatus.Unsupported;
            }
        }

        public bool SetBrushTarget(IBrushSource wrapper, ResolvedRgbColor targetColor, double sdrPlacementWhiteNits)
        {
            ArgumentNullException.ThrowIfNull(wrapper);
            ArgumentNullException.ThrowIfNull(targetColor);
            if (!double.IsFinite(sdrPlacementWhiteNits) || sdrPlacementWhiteNits <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(sdrPlacementWhiteNits));
            }

            return SetTarget(wrapper, new(targetColor, sdrPlacementWhiteNits));
        }

        private bool SetTarget(IBrushSource wrapper, Target target)
        {
            if (wrapper.GetType() != wrapperType)
            {
                return false;
            }

            Selection selection;
            lock (bindingGate)
            {
                if (!ReferenceEquals(active, this))
                {
                    return false;
                }

                selection = selections.GetOrCreateValue(wrapper);
            }
            lock (selection)
            {
                if (!Matches(selection.ParentTarget, target.Color, target.PlacementWhite) ||
                    selection.ParentTarget?.PublicTarget != target.PublicTarget)
                {
                    selection.ParentTarget = target;
                }
            }
            return true;
        }

        private void Notify(IBrushSource wrapper, IBrushSource source, bool isFan)
        {
            if (!selections.TryGetValue(wrapper, out var selection))
            {
                if (!isFan)
                {
                    return;
                }

                selection = selections.GetOrCreateValue(wrapper);
            }
            lock (selection)
            {
                var target = selection.ParentTarget ?? (isFan ? getFanTarget(selection.NotifiedTarget) : null);
                if (target is null)
                {
                    return;
                }

                if (ReferenceEquals(selection.NotifiedSource, source) && Matches(selection.NotifiedTarget, target.Color, target.PlacementWhite) &&
                    selection.NotifiedTarget?.PublicTarget == target.PublicTarget)
                {
                    return;
                }

                _ = compatibleSources.GetValue(source, static exact =>
                {
                    PluginApiContract.RequireCompatibleAssembly(exact.GetType());
                    return new object();
                });
                if (source is IColorBrushSource typed)
                {
                    var scene = target.PublicTarget ?? new SceneDrawingColor(PublicRgbDescription.TryDescribe(target.Color)
                        ?? throw new InvalidOperationException("The brush drawing color cannot be represented as public RGB."), target.PlacementWhite);
                    typed.SetDrawingColorSpace(scene);
                }
                else
                {
                    ((IColorManagedBrushSource)source).SetDrawingColor(target.Color, target.PlacementWhite);
                }
                selection.NotifiedSource = source;
                selection.NotifiedTarget = target;
            }
        }

        private static bool Matches(Target? existing, ResolvedRgbColor color, double white)
            => existing is { } value && value.PlacementWhite == white && (ReferenceEquals(value.Color, color)
                || value.Color.Pixels == color.Pixels && value.Color.Semantics == color.Semantics
                    && value.Color.Plan.MatchesPreparation(color.Plan));

        public void Dispose()
        {
            lock (bindingGate)
            {
                if (closed)
                {
                    return;
                }

                closed = true;
                if (ReferenceEquals(active, this))
                {
                    active = null;
                }

                if (patches is { } targets)
                {
                    try
                    {
                        harmony.Unpatch(targets.Wrapper, Method(nameof(RewriteWrapper)));
                    }
                    finally
                    {
                        try
                        {
                            harmony.Unpatch(targets.Fan, Method(nameof(RewriteFan)));
                        }
                        finally
                        {
                            try
                            {
                                if (sceneUpdate is { } scene)
                                {
                                    harmony.Unpatch(scene, Method(nameof(RewriteSceneBrush)));
                                }
                            }
                            finally
                            {
                                CloseBitmapBrushes();
                            }
                        }
                    }
                }
            }
        }
    }
}
