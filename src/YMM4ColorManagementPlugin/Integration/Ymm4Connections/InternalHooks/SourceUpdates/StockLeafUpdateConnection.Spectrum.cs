using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.Shape;
using YukkuriMovieMaker.Project.Items;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX;

namespace YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.SourceUpdates
{
    internal sealed partial class StockLeafUpdateConnection
    {
        private readonly Action<IShapeSource, IAudioSpectrumSource, TimelineItemSourceDescription, float[]>? updateSpectrum;

        internal StockLeafUpdateConnection(Func<object, IStockLeafUpdateScope?> begin, Action<object> closingLeaf,
            Action<IShapeSource, IAudioSpectrumSource, TimelineItemSourceDescription, float[]> updateSpectrum)
            : this(begin, closingLeaf)
        {
            this.updateSpectrum = updateSpectrum;
        }

        private static MethodInfo ResolveSpectrumUpdate()
        {
            var wrapper = typeof(ShapeItem).Assembly.GetType(
                "YukkuriMovieMaker.Player.Video.Items.ShapeGeometry.AudioSpectrumShapeSource", throwOnError: true)!;
            var update = wrapper.GetMethod(nameof(IShapeSource.Update), [typeof(TimelineItemSourceDescription)]);
            return typeof(IShapeSource).IsAssignableFrom(wrapper) && update is { IsStatic: false } && update.ReturnType == typeof(void)
                ? update : throw new NotSupportedException("Native spectrum wrapper Update is unavailable.");
        }

        private static IEnumerable<CodeInstruction> RewriteSpectrumUpdate(IEnumerable<CodeInstruction> instructions)
        {
            var selectedUpdate = typeof(IAudioSpectrumSource).GetMethod(nameof(IAudioSpectrumSource.Update),
                [typeof(TimelineItemSourceDescription), typeof(float[])])!;
            var codes = instructions.Select(instruction => new CodeInstruction(instruction)).ToList();
            var calls = codes.Select((code, index) => (code, index)).Where(pair => pair.code.Calls(selectedUpdate)).ToArray();
            if (calls is not [var selected] || selected.code.blocks.Count != 0)
            {
                throw new NotSupportedException("Native spectrum did not select exactly one drawing Update.");
            }

            // 元の呼出しと同じ FFT 配列を渡し、外側のソースを今回の図形入力に対応付ける。
            var wrapper = new CodeInstruction(OpCodes.Ldarg_0);
            wrapper.labels.AddRange(selected.code.labels);
            selected.code.labels.Clear();
            selected.code.opcode = OpCodes.Call;
            selected.code.operand = typeof(StockLeafUpdateConnection).GetMethod(nameof(UpdateSelectedSpectrum),
                BindingFlags.Static | BindingFlags.NonPublic);
            codes.Insert(selected.index, wrapper);
            return codes;
        }

        private static void UpdateSelectedSpectrum(IAudioSpectrumSource source, TimelineItemSourceDescription description,
            float[] spectrum, IShapeSource wrapper)
        {
            if (source is IGeneratedRgbSource or IColorGeneratedSource)
            {
                Action<IShapeSource, IAudioSpectrumSource, TimelineItemSourceDescription, float[]>? update;
                lock (bindingGate)
                {
                    update = active?.updateSpectrum;
                }

                if (update is not null)
                {
                    update(wrapper, source, description, spectrum);
                    return;
                }
            }
            source.Update(description, spectrum);
        }
    }
}
