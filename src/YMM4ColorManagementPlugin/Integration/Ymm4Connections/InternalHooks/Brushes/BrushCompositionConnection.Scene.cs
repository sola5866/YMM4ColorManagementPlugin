// 標準シーンブラシが更新した子シーンから、同じ更新の画像と色を親の描画へ渡す。
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Vortice.Direct2D1;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.Brush;

namespace YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.Brushes
{
    internal sealed partial class BrushCompositionConnection
    {
        private const string CommunityAssembly = "YukkuriMovieMaker.Plugin.Community";
        private MethodInfo? sceneUpdate;
        [ThreadStatic] private static SceneBrushUpdate? activeSceneBrush;

        private sealed class SceneBrushUpdate(IBrushSource owner,
            Func<ITimelineSource, TimeSpan, TimelineSourceUsage, Target, ID2D1Image?> read, Target target)
        {
            internal IBrushSource Owner { get; } = owner;
            internal ITimelineSource? Source
            {
                get; private set;
            }
            internal ID2D1Image? Image
            {
                get; private set;
            }

            internal void Update(ITimelineSource source, TimeSpan time, TimelineSourceUsage usage)
            {
                if (Source is not null)
                {
                    throw new InvalidOperationException("The selected Scene brush repeated its source Update.");
                }

                Source = source;
                Image = read(source, time, usage, target);
            }
        }

        private static MethodInfo? ResolveSceneBrush()
        {
            var assembly = PluginAssemblyLoader.Assemblies.SingleOrDefault(candidate =>
                NativeDelegateResolver.IsDefaultAssembly(candidate, CommunityAssembly));
            if (assembly is null)
            {
                return null;
            }

            var type = assembly.GetType(CommunityAssembly + ".Brush.Scene.SceneBrushSource");
            return type?.GetMethod(nameof(IBrushSource.Update), [typeof(TimelineItemSourceDescription)]);
        }

        private void InstallSceneBrush()
        {
            sceneUpdate = ResolveSceneBrush();
            if (sceneUpdate is null)
            {
                return;
            }

            NativeDelegateResolver.RequireUnpatched(sceneUpdate);
            harmony.Patch(sceneUpdate, transpiler: new(Method(nameof(RewriteSceneBrush))));
        }

        private bool CanReadSceneBrush(IBrushSource source) => source.GetType() == sceneUpdate?.DeclaringType;

        private bool UpdateSceneBrush(Func<IBrushSource, bool> update, IBrushSource source, Target target)
        {
            var previous = activeSceneBrush;
            activeSceneBrush = new(source, readScene!, target);
            try
            {
                return update(source);
            }
            finally { activeSceneBrush = previous; }
        }

        private static IEnumerable<CodeInstruction> RewriteSceneBrush(IEnumerable<CodeInstruction> instructions)
        {
            var codes = instructions.Select(code => new CodeInstruction(code)).ToList();
            var update = typeof(ITimelineSource).GetMethod(nameof(ITimelineSource.Update), [typeof(TimeSpan), typeof(TimelineSourceUsage)])!;
            var output = typeof(IDrawable).GetProperty(nameof(IDrawable.Output))!.GetMethod!;
            Replace(update, nameof(UpdateScene), 1);
            Replace(output, nameof(ReadSceneImage), 4);
            return codes;

            void Replace(MethodInfo original, string replacement, int count)
            {
                if (codes.Count(code => code.Calls(original)) != count)
                {
                    throw new NotSupportedException("The standard Scene brush changed its source call sites.");
                }

                for (var index = codes.Count - 1; index >= 0; index--)
                {
                    var call = codes[index];
                    if (!call.Calls(original))
                    {
                        continue;
                    }

                    if (call.blocks.Count != 0)
                    {
                        throw new NotSupportedException("A Scene brush source call changed its exception scope.");
                    }

                    var loadOwner = new CodeInstruction(OpCodes.Ldarg_0);
                    loadOwner.labels.AddRange(call.labels);
                    call.labels.Clear();
                    codes.Insert(index, loadOwner);
                    call.opcode = OpCodes.Call;
                    call.operand = Method(replacement);
                }
            }
        }

        private static void UpdateScene(ITimelineSource source, TimeSpan time, TimelineSourceUsage usage, IBrushSource owner)
        {
            if (activeSceneBrush is { } selected && ReferenceEquals(selected.Owner, owner))
            {
                selected.Update(source, time, usage);
            }
            else
            {
                source.Update(time, usage);
            }
        }

        private static ID2D1Image? ReadSceneImage(IDrawable source, IBrushSource owner)
            => activeSceneBrush is { Image: { } image } selected && ReferenceEquals(selected.Owner, owner)
                && ReferenceEquals(selected.Source, source) ? image : source.Output;
    }
}
