using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Vortice;
using Vortice.Direct2D1;
using YukkuriMovieMaker.Commons;

namespace YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.TimelineUpdate
{
    /// <summary>ネイティブ側で表示される背景の塗りつぶしだけを置き換えます。
    /// 現行の設定と有効性は既存のルートスコープで確認し、この接続は CPU コールバックを所有します。</summary>
    internal sealed class TimelineBackgroundConnection : IDisposable
    {
        private static readonly object connectionGate = new();
        private static readonly Dictionary<long, TimelineBackgroundConnection> bindings = [];
        private static TimelineBackgroundConnection? current;
        private static long nextBinding;
        private readonly object gate = new();
        private readonly Harmony harmony = new("YMM4ColorManagementPlugin.Integration.TimelineBackground");
        private readonly Action<ID2D1DeviceContext, RawRectF, ID2D1Brush, System.Windows.Media.Color, object> fill;
        private readonly Action? afterPatch;
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long binding;
        private int calls;
        private bool installing, installed, claimed, closing, closeStarted, unpatched;
        private MethodInfo? transpiler;
        internal Task CpuClosure => completion.Task;
        internal TimelineBackgroundConnection(Action<ID2D1DeviceContext, RawRectF, ID2D1Brush, System.Windows.Media.Color, object> fill, Action? afterPatch = null)
        {
            this.fill = fill ?? throw new ArgumentNullException(nameof(fill));
            this.afterPatch = afterPatch;
        }

        internal void Install()
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closing, this);
                if (installing || installed)
                {
                    throw new InvalidOperationException("Background connection already active.");
                }

                installing = true;
            }
            try
            {
                var target = TimelineRootUpdateConnection.ResolveTargets().Update;
                if (NativeTimelinePatchChecks.HasForeignSourceUpdatePatch(target))
                {
                    throw new NotSupportedException("Foreign Timeline background patch.");
                }

                lock (connectionGate)
                {
                    if (current is not null)
                    {
                        throw new InvalidOperationException("Another Host owns background callbacks.");
                    }

                    binding = checked(++nextBinding);
                    bindings.Add(binding, this);
                    current = this;
                    claimed = true;
                }
                transpiler = CreateTranspiler(target);
                harmony.Patch(target, transpiler: new HarmonyMethod(transpiler));
                afterPatch?.Invoke();
                lock (gate)
                {
                    installed = true;
                    ObjectDisposedException.ThrowIf(closing, this);
                }
            }
            catch { lock (gate) { closing = true; } throw; }
            finally { lock (gate) { installing = false; } StartCloseIfReady(); }
        }

        private static MethodInfo CreateTranspiler(MethodBase originalMethod)
        {
            long exact;
            lock (connectionGate)
            {
                exact = current?.binding ?? throw new InvalidOperationException("Background transpiler has no owner.");
            }

            var assembly = AssemblyBuilder.DefineDynamicAssembly(new("BackgroundTranspiler_" + exact), AssemblyBuilderAccess.RunAndCollect);
            var type = assembly.DefineDynamicModule("Callbacks").DefineType("Transpiler", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
            var callback = typeof(Func<IEnumerable<CodeInstruction>, IEnumerable<CodeInstruction>>);
            var receiver = type.DefineField("Callback", callback, FieldAttributes.Public | FieldAttributes.Static);
            var method = type.DefineMethod("Apply", MethodAttributes.Public | MethodAttributes.Static, typeof(IEnumerable<CodeInstruction>), [typeof(IEnumerable<CodeInstruction>)]);
            method.DefineParameter(1, ParameterAttributes.None, "instructions");
            var il = method.GetILGenerator();
            il.Emit(OpCodes.Ldsfld, receiver);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Callvirt, callback.GetMethod("Invoke")!);
            il.Emit(OpCodes.Ret);
            var created = type.CreateType()!;
            created.GetField("Callback")!.SetValue(null, new Func<IEnumerable<CodeInstruction>, IEnumerable<CodeInstruction>>(instructions => Transpile(exact, instructions)));
            return created.GetMethod("Apply")!;
        }
        internal static bool IsUpdateCallback(MethodBase target, MethodInfo callback, string kind, string owner)
        {
            var update = TimelineRootUpdateConnection.ResolveTargets().Update;
            lock (connectionGate)
            {
                return current is not null && target == update && owner == current.harmony.Id && kind == "Transpiler" &&
                callback == current.transpiler;
            }
        }
        private static IEnumerable<CodeInstruction> Transpile(long exact, IEnumerable<CodeInstruction> instructions)
        {
            var result = instructions.ToList();
            var convert = AccessTools.Method(typeof(ColorEx), nameof(ColorEx.ToColor4), [typeof(System.Windows.Media.Color)]);
            var fill = AccessTools.Method(typeof(ID2D1RenderTarget), nameof(ID2D1RenderTarget.FillRectangle), [typeof(RawRectF), typeof(ID2D1Brush)]);
            var colors = result.Select((instruction, index) => (instruction, index)).Where(pair => pair.instruction.Calls(convert)).ToArray();
            var fills = result.Select((instruction, index) => (instruction, index)).Where(pair => pair.instruction.Calls(fill)).ToArray();
            if (colors.Length != 1 || fills.Length != 3 || colors[0].index == 0 || result[colors[0].index - 1].opcode != OpCodes.Ldloc_3 || fills[0].index <= colors[0].index)
            {
                throw new NotSupportedException("Exact visible-background native fill unavailable.");
            }

            var callback = new DynamicMethod("BackgroundFill_" + exact, typeof(void), [typeof(ID2D1DeviceContext), typeof(RawRectF), typeof(ID2D1Brush), typeof(System.Windows.Media.Color), typeof(object)], typeof(TimelineBackgroundConnection), true);
            var il = callback.GetILGenerator();
            il.Emit(OpCodes.Ldc_I8, exact);
            for (var i = 0; i < 5; i++)
            {
                il.Emit(OpCodes.Ldarg, i);
            }

            il.Emit(OpCodes.Call, typeof(TimelineBackgroundConnection).GetMethod(nameof(Fill), BindingFlags.Static | BindingFlags.NonPublic)!);
            il.Emit(OpCodes.Ret);
            var original = fills[0].instruction;
            var colorLoad = new CodeInstruction(OpCodes.Ldloc_3);
            colorLoad.labels.AddRange(original.labels);
            original.labels.Clear();
            colorLoad.blocks.AddRange(original.blocks);
            original.blocks.Clear();
            original.opcode = OpCodes.Call;
            original.operand = callback;
            result.InsertRange(fills[0].index, [colorLoad, new CodeInstruction(OpCodes.Ldarg_0)]);
            return result;
        }
        private static void Fill(long exact, ID2D1DeviceContext context, RawRectF rectangle, ID2D1Brush brush, System.Windows.Media.Color color, object native)
        {
            TimelineBackgroundConnection owner;
            lock (connectionGate)
            {
                owner = bindings.TryGetValue(exact, out var found) ? found : throw new ObjectDisposedException(nameof(TimelineBackgroundConnection));
            }

            lock (owner.gate)
            {
                ObjectDisposedException.ThrowIf(owner.closing, owner);
                owner.calls++;
            }
            try
            {
                owner.fill(context, rectangle, brush, color, native);
                lock (owner.gate)
                {
                    ObjectDisposedException.ThrowIf(owner.closing, owner);
                }
            }
            finally { lock (owner.gate) { owner.calls--; owner.CompleteIfDrained(); } }
        }
        internal Task Close()
        {
            lock (gate)
            {
                closing = true;
            }

            StartCloseIfReady();
            return CpuClosure;
        }
        private void StartCloseIfReady()
        {
            lock (gate)
            {
                if (!closing || installing || closeStarted)
                {
                    return;
                }

                closeStarted = true;
            }
            try
            {
                if (claimed)
                {
                    harmony.UnpatchAll(harmony.Id);
                }

                lock (gate)
                {
                    unpatched = true;
                    CompleteIfDrained();
                }
            }
            catch (Exception failure) { completion.TrySetException(failure); }
        }
        private void CompleteIfDrained()
        {
            if (!closing || !unpatched || calls != 0)
            {
                return;
            }

            lock (connectionGate)
            {
                bindings.Remove(binding);
                if (ReferenceEquals(current, this))
                {
                    current = null;
                }
            }
            completion.TrySetResult();
        }
        public void Dispose() => Close();
    }
}
