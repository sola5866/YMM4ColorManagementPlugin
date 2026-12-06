using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.ExceptionServices;
using HarmonyLib;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.Shape;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX;

namespace YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.SourceUpdates
{
    internal sealed partial class StockLeafUpdateConnection
    {
        private readonly Func<object, ISource, IStockLeafUpdateScope?>? beginText;

        internal StockLeafUpdateConnection(Func<object, IStockLeafUpdateScope?> begin, Action<object> closingLeaf,
            Action<IShapeSource, IAudioSpectrumSource, TimelineItemSourceDescription, float[]> updateSpectrum,
            Func<object, ISource, IStockLeafUpdateScope?> beginText)
            : this(begin, closingLeaf, updateSpectrum)
        {
            this.beginText = beginText;
        }

        private static IEnumerable<CodeInstruction> RewriteTextSourceUpdate(IEnumerable<CodeInstruction> instructions)
        {
            long exact;
            lock (bindingGate)
            {
                exact = active?.binding ?? throw new InvalidOperationException("Text source hook has no owner.");
            }

            var update = typeof(ISource).GetMethod(nameof(ISource.Update), [typeof(TimelineItemSourceDescription)])!;
            var codes = instructions.Select(instruction => new CodeInstruction(instruction)).ToList();
            var calls = codes.Select((code, index) => (code, index)).Where(pair => pair.code.Calls(update)).ToArray();
            if (calls is not [var selected] || selected.code.opcode != OpCodes.Callvirt || selected.code.blocks.Count != 0)
            {
                throw new NotSupportedException("Native item source did not select exactly one Update.");
            }

            // YMM4が呼んだソースをそのまま更新し、フックの世代を呼出しに固定する。
            var native = new CodeInstruction(OpCodes.Ldarg_0);
            native.labels.AddRange(selected.code.labels);
            selected.code.labels.Clear();
            selected.code.opcode = OpCodes.Call;
            selected.code.operand = typeof(StockLeafUpdateConnection).GetMethod(nameof(UpdateSelectedText),
                BindingFlags.Static | BindingFlags.NonPublic);
            codes.Insert(selected.index, native);
            codes.Insert(selected.index + 1, new CodeInstruction(OpCodes.Ldc_I8, exact));
            return codes;
        }

        private static void UpdateSelectedText(ISource source, TimelineItemSourceDescription description, object native, long exact)
        {
            if (source is not (IGeneratedRgbSource or IColorGeneratedSource))
            {
                source.Update(description);
                return;
            }

            var state = Begin(exact, native, source);
            Exception? failure = null;
            try
            {
                source.Update(description);
            }
            catch (Exception error) { failure = error; }
            if (Finalizer(state, failure) is { } completedFailure)
            {
                ExceptionDispatchInfo.Capture(completedFailure).Throw();
            }
        }
    }
}
