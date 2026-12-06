using YMM4ColorManagementPlugin.PluginApi.Frames;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.DXGI;
using YukkuriMovieMaker.Commons;
using PixelFormat = Vortice.DCommon.PixelFormat;
using AlphaMode = Vortice.DCommon.AlphaMode;

namespace YMM4ColorManagementPlugin.Preview.Ymm4Connections.InternalHooks.RenderTargets
{
    internal static class PreviewNativeTargetContract
    {
        internal sealed record Inspection(string? Failure, IReadOnlyList<int> FormatLoads)
        {
            internal bool Available => Failure is null;
        }
        private static readonly Type? Target = typeof(YukkuriMovieMaker.Project.Project).Assembly.GetType(
            "YukkuriMovieMaker.Player.TimelineVideoPlayerRenderTargetResources", false);
        internal static readonly ConstructorInfo? Constructor = AccessTools.Constructor(Target,
            [typeof(IGraphicsDevicesAndContext), typeof(IntPtr), typeof(int), typeof(int)]);
        internal static readonly MethodInfo? Resize = AccessTools.Method(Target, "Resize", [typeof(int), typeof(int)]);
        private static readonly Lazy<Inspection> ConstructorResult = new(() => Read(Constructor));
        private static readonly Lazy<Inspection> ResizeResult = new(() => Read(Resize));
        internal static Inspection CachedConstructor => ConstructorResult.Value;
        internal static Inspection CachedResize => ResizeResult.Value;

        private static Inspection Read(MethodBase? method)
        {
            try
            {
                return Inspect(method!, PatchProcessor.GetOriginalInstructions(method!).ToArray());
            }
            catch (Exception error) { return Failed("Native target inspection failed: " + error.Message); }
        }
        internal static IReadOnlyList<int> Require(MethodBase original, IReadOnlyList<CodeInstruction> codes)
        {
            var cached = original == Constructor ? CachedConstructor : original == Resize ? CachedResize
                : Failed("Native target method identity changed.");
            if (!cached.Available)
            {
                throw new NotSupportedException(cached.Failure);
            }

            var actual = Inspect(original, codes);
            if (!actual.Available)
            {
                throw new NotSupportedException(actual.Failure);
            }

            return actual.FormatLoads;
        }
        private static Inspection Failed(string reason) => new(reason, Array.Empty<int>());

        internal static Inspection Inspect(MethodBase original, IReadOnlyList<CodeInstruction> codes)
        {
            bool constructor = original is not null && original == Constructor;
            if (Target is null || (!constructor && (original != Resize || Resize?.ReturnType != typeof(void)))
                || original!.IsStatic || !original.IsPublic || original.IsGenericMethod)
            {
                return Failed("Native target signature changed.");
            }

            var props = AccessTools.Field(Target, "backBufferProp");
            var surface = AccessTools.Field(Target, "surface");
            var buffer = AccessTools.Field(Target, "backBuffer");
            var chainField = AccessTools.Field(Target, "<SwapChain>k__BackingField");
            var chain = AccessTools.PropertyGetter(Target, "SwapChain");
            if (props?.FieldType != typeof(BitmapProperties1) || surface?.FieldType != typeof(IDXGISurface2)
                || buffer?.FieldType != typeof(ID2D1Bitmap1) || chainField?.FieldType != typeof(IDXGISwapChain1)
                || chain?.ReturnType != typeof(IDXGISwapChain1))
            {
                return Failed("Native target ownership members changed.");
            }

            int surfaceStore = Unique(codes, c => Field(c, OpCodes.Stfld, surface));
            int bufferStore = Unique(codes, c => Field(c, OpCodes.Stfld, buffer));
            int bitmap = Unique(codes, c => c.Calls(AccessTools.Method(typeof(ID2D1DeviceContext),
                nameof(ID2D1DeviceContext.CreateBitmapFromDxgiSurface), [typeof(IDXGISurface), typeof(BitmapProperties1?)])));
            int getBuffer = Unique(codes, c => c.operand is MethodInfo method && method.DeclaringType == typeof(IDXGISwapChain)
                && method.Name == "GetBuffer" && method.ReturnType == typeof(IDXGISurface2)
                && method.GetParameters() is [{ ParameterType: var type }] && type == typeof(int));
            int bitmapOwner = bitmap - (constructor ? 8 : 9);
            if (getBuffer < 4 || surfaceStore != getBuffer + 1 || bitmap < surfaceStore + 7 || bufferStore != bitmap + 1
                || bitmapOwner < 0 || codes[bitmapOwner].opcode != OpCodes.Ldarg_0
                || !KeepsFirstArgument(codes, bitmapOwner, bitmap, 4)
                || codes[getBuffer - 4].opcode != OpCodes.Ldarg_0 || codes[getBuffer - 3].opcode != OpCodes.Ldarg_0
                || !codes[getBuffer - 2].Calls(chain) || !codes[getBuffer - 1].LoadsConstant(0)
                || !StraightLine(codes, getBuffer - 4, surfaceStore)
                || !codes[bitmap - 6].Calls(AccessTools.PropertyGetter(typeof(IGraphicsDevicesAndContext), "DeviceContext"))
                || codes[bitmap - 5].opcode != OpCodes.Ldarg_0 || !Field(codes[bitmap - 4], OpCodes.Ldfld, surface)
                || codes[bitmap - 3].opcode != OpCodes.Ldarg_0 || !Field(codes[bitmap - 2], OpCodes.Ldfld, props)
                || codes[bitmap - 1].opcode != OpCodes.Newobj
                || !Equals(codes[bitmap - 1].operand, AccessTools.Constructor(typeof(BitmapProperties1?), [typeof(BitmapProperties1)]))
                || !StraightLine(codes, bitmapOwner, bufferStore)
                || Enumerable.Range(surfaceStore + 1, bitmap - surfaceStore - 1).Any(i => Field(codes[i], OpCodes.Ldflda, surface)))
            {
                return Failed("Native target must create its back buffer from its own swap-chain surface and bitmap properties.");
            }

            if (codes.Any(c => Field(c, OpCodes.Ldflda, chainField)))
            {
                return Failed("Native target swap-chain ownership escapes by reference.");
            }

            if (!constructor)
            {
                int resize = Unique(codes, c => c.Calls(AccessTools.Method(typeof(IDXGISwapChain), nameof(IDXGISwapChain.ResizeBuffers),
                    [typeof(int), typeof(int), typeof(int), typeof(Format), typeof(SwapChainFlags)])));
                if (resize < 10 || getBuffer <= resize || codes[resize - 10].opcode != OpCodes.Ldarg_0
                    || !codes[resize - 9].Calls(chain) || !codes[resize - 8].LoadsConstant(2)
                    || codes[resize - 7].opcode != OpCodes.Ldarg_1 || codes[resize - 6].opcode != OpCodes.Ldarg_2
                    || !codes[resize - 5].LoadsConstant((int)Format.B8G8R8A8_UNorm)
                    || codes[resize - 4].opcode != OpCodes.Ldarg_0 || !codes[resize - 3].Calls(chain)
                    || !codes[resize - 2].Calls(AccessTools.PropertyGetter(typeof(IDXGISwapChain), "Description"))
                    || !Field(codes[resize - 1], OpCodes.Ldfld, AccessTools.Field(typeof(SwapChainDescription), "Flags"))
                    || !StraightLine(codes, resize - 10, surfaceStore)
                    || codes.Any(c => Field(c, OpCodes.Stfld, props) || Field(c, OpCodes.Ldflda, props)
                        || Field(c, OpCodes.Stfld, chainField)))
                {
                    return Failed("Native target ResizeBuffers format/size/flags or retained bitmap properties changed.");
                }

                return new(null, Array.AsReadOnly(new[] { resize - 5 }));
            }

            var formatField = AccessTools.Field(typeof(SwapChainDescription1), "Format");
            int formatStore = Unique(codes, c => Field(c, OpCodes.Stfld, formatField));
            int create = Unique(codes, c => c.operand is MethodInfo method && method.DeclaringType == typeof(IDXGIFactory2)
                && method.Name == "CreateSwapChainForHwnd" && method.ReturnType == typeof(IDXGISwapChain1)
                && method.GetParameters().Select(p => p.ParameterType).SequenceEqual(
                    [typeof(SharpGen.Runtime.IUnknown), typeof(IntPtr), typeof(SwapChainDescription1), typeof(SwapChainFullscreenDescription?), typeof(IDXGIOutput)]));
            int description = formatStore < 2 ? -1 : Local(codes[formatStore - 2], address: true);
            var locals = original.GetMethodBody()?.LocalVariables;
            int chainOwner = Enumerable.Range(0, Math.Max(0, formatStore - 2))
                .Where(i => codes[i].opcode == OpCodes.Ldarg_0).DefaultIfEmpty(-1).Last();
            if (description < 0 || create < formatStore + 6 || create >= getBuffer
                || chainOwner < 0 || !KeepsFirstArgument(codes, chainOwner, create, 7)
                || locals is null || description >= locals.Count || locals[description].LocalType != typeof(SwapChainDescription1)
                || !codes[formatStore - 1].LoadsConstant((int)Format.B8G8R8A8_UNorm)
                || Local(codes[create - 5]) != description
                || Unique(codes, c => Field(c, OpCodes.Stfld, chainField)) != create + 1
                || !StraightLine(codes, chainOwner, create + 1)
                || Enumerable.Range(formatStore + 1, create - formatStore - 1).Any(i => StoredLocal(codes[i]) == description
                    || Field(codes[i], OpCodes.Ldflda, formatField)
                    || ((codes[i].opcode == OpCodes.Initobj || codes[i].opcode == OpCodes.Stobj || codes[i].opcode == OpCodes.Cpobj)
                        && Equals(codes[i].operand, typeof(SwapChainDescription1)))
                    || codes[i].operand is MethodBase method && method.GetParameters().Any(p => p.ParameterType == typeof(SwapChainDescription1).MakeByRefType())))
            {
                return Failed("Native target swap-chain format must reach CreateSwapChainForHwnd through the same description.");
            }

            int pixel = Unique(codes, c => c.opcode == OpCodes.Newobj && Equals(c.operand,
                AccessTools.Constructor(typeof(PixelFormat), [typeof(Format), typeof(AlphaMode)])));
            int properties = Unique(codes, c => c.opcode == OpCodes.Newobj && Equals(c.operand,
                AccessTools.Constructor(typeof(BitmapProperties1), [typeof(PixelFormat), typeof(float), typeof(float), typeof(BitmapOptions)])));
            int propsStore = Unique(codes, c => Field(c, OpCodes.Stfld, props));
            if (pixel < surfaceStore + 3 || properties <= pixel || propsStore != properties + 1 || propsStore >= bitmap
                || codes[pixel - 3].opcode != OpCodes.Ldarg_0 || !KeepsFirstArgument(codes, pixel - 3, properties, 5)
                || !codes[pixel - 2].LoadsConstant((int)Format.B8G8R8A8_UNorm)
                || !codes[pixel - 1].LoadsConstant((int)AlphaMode.Premultiplied)
                || !codes[properties - 1].LoadsConstant((int)(BitmapOptions.Target | BitmapOptions.CannotDraw))
                || !StraightLine(codes, pixel - 2, propsStore) || !KeepsFirstArgument(codes, pixel, properties, 4)
                || Enumerable.Range(propsStore + 1, bitmap - propsStore - 1).Any(i => Field(codes[i], OpCodes.Ldflda, props)))
            {
                return Failed("Native target pixel format/alpha must reach the owned bitmap properties.");
            }

            return new(null, Array.AsReadOnly(new[] { formatStore - 1, pixel - 2 }));
        }

        // 生成した PixelFormat をコンストラクターの先頭引数としてスタックに残す。
        // ネイティブの DPI とオプションの引数をその上で評価する。
        private static bool KeepsFirstArgument(IReadOnlyList<CodeInstruction> codes, int producer, int consumer, int arguments)
        {
            int depth = 1;
            for (int i = producer + 1; i < consumer; i++)
            {
                var code = codes[i];
                int pop, push;
                if (code.operand is MethodBase method && code.opcode.FlowControl == FlowControl.Call)
                {
                    pop = method.GetParameters().Length + (code.opcode != OpCodes.Newobj && !method.IsStatic ? 1 : 0);
                    push = code.opcode == OpCodes.Newobj || method is MethodInfo { ReturnType: var type } && type != typeof(void) ? 1 : 0;
                }
                else
                {
                    pop = code.opcode.StackBehaviourPop switch
                    {
                        StackBehaviour.Pop0 => 0,
                        StackBehaviour.Pop1 or StackBehaviour.Popi or StackBehaviour.Popref => 1,
                        StackBehaviour.Pop1_pop1 or StackBehaviour.Popi_pop1 or StackBehaviour.Popi_popi or StackBehaviour.Popref_pop1 or StackBehaviour.Popref_popi => 2,
                        _ => -1
                    };
                    push = code.opcode.StackBehaviourPush switch
                    {
                        StackBehaviour.Push0 => 0,
                        StackBehaviour.Push1 or StackBehaviour.Pushi or StackBehaviour.Pushi8 or StackBehaviour.Pushr4 or StackBehaviour.Pushr8 or StackBehaviour.Pushref => 1,
                        StackBehaviour.Push1_push1 => 2,
                        _ => -1
                    };
                }
                if (pop < 0 || push < 0 || pop >= depth)
                {
                    return false;
                }

                depth += push - pop;
            }
            return depth == arguments;
        }
        private static bool Field(CodeInstruction code, OpCode opcode, FieldInfo? field) =>
            field is not null && code.opcode == opcode && Equals(code.operand, field);
        private static bool StraightLine(IReadOnlyList<CodeInstruction> codes, int first, int last) =>
            Enumerable.Range(first, last - first + 1).All(i =>
                codes[i].opcode.FlowControl is not (FlowControl.Branch or FlowControl.Cond_Branch or FlowControl.Return or FlowControl.Throw)
                && (i == first || codes[i].labels.Count == 0 && codes[i].blocks.Count == 0));
        private static int Unique(IReadOnlyList<CodeInstruction> codes, Func<CodeInstruction, bool> predicate)
        {
            int result = -1;
            for (int i = 0; i < codes.Count; i++)
            {
                if (predicate(codes[i]))
                {
                    if (result >= 0)
                    {
                        return -1;
                    }

                    result = i;
                }
            }

            return result;
        }
        private static int Local(CodeInstruction code, bool address = false)
        {
            if (!address)
            {
                if (code.opcode == OpCodes.Ldloc_0)
                {
                    return 0;
                }

                if (code.opcode == OpCodes.Ldloc_1)
                {
                    return 1;
                }

                if (code.opcode == OpCodes.Ldloc_2)
                {
                    return 2;
                }

                if (code.opcode == OpCodes.Ldloc_3)
                {
                    return 3;
                }
            }
            if (address ? code.opcode != OpCodes.Ldloca && code.opcode != OpCodes.Ldloca_S : code.opcode != OpCodes.Ldloc && code.opcode != OpCodes.Ldloc_S)
            {
                return -1;
            }

            return code.operand switch
            {
                LocalVariableInfo local => local.LocalIndex,
                byte index => index,
                short index => index,
                int index => index,
                _ => -1
            };
        }
        private static int StoredLocal(CodeInstruction code)
        {
            if (code.opcode == OpCodes.Stloc_0)
            {
                return 0;
            }

            if (code.opcode == OpCodes.Stloc_1)
            {
                return 1;
            }

            if (code.opcode == OpCodes.Stloc_2)
            {
                return 2;
            }

            if (code.opcode == OpCodes.Stloc_3)
            {
                return 3;
            }

            return code.opcode == OpCodes.Stloc || code.opcode == OpCodes.Stloc_S
                ? Local(new CodeInstruction(OpCodes.Ldloc, code.operand)) : -1;
        }
    }
}
