using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using SharpGen.Runtime;
using Vortice.Direct2D1;

namespace YMM4ColorManagementPlugin.Preview.Ymm4Connections.InternalHooks.PlayerDraw
{
    internal static class PreviewNativeDrawContract
    {
        private static readonly MethodInfo beginDraw = AccessTools.Method(typeof(ID2D1RenderTarget), nameof(ID2D1RenderTarget.BeginDraw), Type.EmptyTypes);
        private static readonly MethodInfo endDraw = AccessTools.Method(typeof(ID2D1RenderTarget), nameof(ID2D1RenderTarget.EndDraw), Type.EmptyTypes);
        private static readonly MethodInfo drawImage = AccessTools.Method(typeof(ID2D1DeviceContext), nameof(ID2D1DeviceContext.DrawImage),
            [typeof(ID2D1Image), typeof(Vector2).MakeByRefType(), typeof(InterpolationMode), typeof(CompositeMode)]);

        internal static CodeInstruction RequireControllerShadow(List<CodeInstruction> code)
        {
            var blend = AccessTools.Method(typeof(ID2D1DeviceContext6), nameof(ID2D1DeviceContext6.BlendImage),
                [typeof(ID2D1Image), typeof(BlendMode), typeof(Vector2?), typeof(Vortice.RawRectF?), typeof(InterpolationMode)]);
            var calls = code.FindAll(instruction => instruction.Calls(blend));
            return calls.Count == 1 ? calls[0] : throw new NotSupportedException("The native controller shadow call changed.");
        }

        internal static (CodeInstruction Output, CodeInstruction DrawImage, CodeInstruction EndDraw) Require(
            List<CodeInstruction> code, MethodInfo output)
        {
            var outputs = code.FindAll(instruction => instruction.Calls(output));
            var begins = code.FindAll(instruction => instruction.Calls(beginDraw));
            var ends = code.FindAll(instruction => instruction.Calls(endDraw));
            if (outputs.Count != 1 || begins.Count != 1 || ends.Count != 1)
            {
                throw new NotSupportedException("The YMM4 preview no longer has one timeline image and one Draw scope.");
            }

            var outputIndex = code.IndexOf(outputs[0]);
            // 同じオーバーロードを使う編集用オーバーレイより先に、タイムライン画像が描かれる。
            var imageIndex = code.FindIndex(outputIndex + 1, instruction => instruction.Calls(drawImage));
            if (code.IndexOf(begins[0]) >= outputIndex || outputIndex >= imageIndex || imageIndex >= code.IndexOf(ends[0]) ||
                !KeepsTimelineImage(code, outputIndex, imageIndex))
            {
                throw new NotSupportedException("The native Output is no longer consumed inside the original Draw scope.");
            }

            return (outputs[0], code[imageIndex], ends[0]);
        }

        private static bool KeepsTimelineImage(List<CodeInstruction> code, int outputIndex, int imageIndex)
        {
            // 画像の上に積まれた値だけを使う観測呼び出しは、元の DrawImage の引数を変えない。
            var argumentsAboveImage = 0;
            for (var index = outputIndex + 1; index < imageIndex; index++)
            {
                var instruction = code[index];
                if (instruction.labels.Count != 0 || instruction.blocks.Count != 0)
                {
                    return false;
                }

                if (instruction.opcode == OpCodes.Call && instruction.operand is MethodInfo { IsStatic: true } observer &&
                    observer.ReturnType == typeof(void))
                {
                    argumentsAboveImage -= observer.GetParameters().Length;
                    if (argumentsAboveImage < 0)
                    {
                        return false;
                    }
                }
                else if (instruction.opcode != OpCodes.Nop)
                {
                    if (instruction.opcode.FlowControl != FlowControl.Next || instruction.opcode.StackBehaviourPop != StackBehaviour.Pop0 ||
                        instruction.opcode.StackBehaviourPush is not (StackBehaviour.Push1 or StackBehaviour.Pushi or StackBehaviour.Pushref))
                    {
                        return false;
                    }

                    argumentsAboveImage++;
                }
            }

            // 次の DrawImage の引数は、画像に続いて座標、補間モード、合成モードを受け取る。
            return argumentsAboveImage == 3 && code[imageIndex].labels.Count == 0 && code[imageIndex].blocks.Count == 0;
        }
    }
}
