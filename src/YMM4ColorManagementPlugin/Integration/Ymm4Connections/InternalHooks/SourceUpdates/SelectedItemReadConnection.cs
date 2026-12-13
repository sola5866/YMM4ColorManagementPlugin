// YMM4 が選んだアイテムの内部ソースを、標準 Update が使用した描画条件と一緒に取得する。
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using YukkuriMovieMaker.ItemEditor;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;

namespace YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.SourceUpdates
{
    internal sealed class SelectedItemReadConnection(
        Func<EffectedItemSourceAndDevices, object, TimelineItemSourceDescription, bool> update,
        Func<EffectedItemSourceAndDevices, Action?> beginUpdate, Func<EffectedItemSourceAndDevices, bool> close,
        Action<EffectedItemSourceAndDevices, Exception?> finishClose) : IDisposable
    {
        private static readonly Type wrapper = typeof(EffectedItemSourceAndDevices);
        private static readonly Type effected = wrapper.Assembly.GetType("YukkuriMovieMaker.Player.Video.EffectedItemSource", throwOnError: true)!;
        private static readonly Type timeline = wrapper.Assembly.GetType("YukkuriMovieMaker.Player.Video.TimelineSource", throwOnError: true)!;
        private static readonly FieldInfo selectedSource = Field(wrapper, "source", effected);
        private static readonly FieldInfo frameBufferInputSource = Field(wrapper, "frameBufferInputSource", timeline);
        private static readonly ConditionalWeakTable<object, object> selectedTimelines = new();
        private static readonly FieldInfo scene = Field(wrapper, "scene", typeof(Scene));
        private static readonly FieldInfo original = Field(wrapper, "item", typeof(IVideoItem));
        private static readonly FieldInfo selectedItem = Field(effected, "item", typeof(IVideoItem));
        private static readonly FieldInfo disposed = wrapper.GetField("disposedValue", BindingFlags.Instance | BindingFlags.NonPublic)
            is { FieldType: var valueType } field && valueType == typeof(bool)
            ? field : throw new NotSupportedException("Selected item source disposal boundary changed.");
        private static readonly MethodInfo standardUpdate = effected.GetMethod("Update", [typeof(TimelineItemSourceDescription)])
            ?? throw new NotSupportedException("Selected item source Update is unavailable.");
        private static readonly MethodInfo wrapperUpdate = wrapper.GetMethod("Update", [typeof(TimeSpan), typeof(TimelineSourceUsage)])!;
        private static readonly MethodInfo wrapperDispose = wrapper.GetMethod("Dispose", BindingFlags.Instance | BindingFlags.NonPublic, [typeof(bool)])!;
        private static readonly Action<object, TimelineItemSourceDescription> nativeUpdate = CreateNativeUpdate();
        private static readonly object gate = new();
        private static SelectedItemReadConnection? active;
        private readonly Harmony harmony = new("YMM4ColorManagementPlugin.Integration.SelectedItemRead");
        private bool claimed;

        private static FieldInfo Field(Type type, string name, Type valueType)
            => type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic) is { IsInitOnly: true } field && field.FieldType == valueType
                ? field : throw new NotSupportedException("Selected item source boundary changed: " + name);

        internal static (Scene Scene, IVideoItem Original, IVideoItem Selected) Observe(EffectedItemSourceAndDevices source, object inner)
        {
            if (!ReferenceEquals(selectedSource.GetValue(source), inner))
            {
                throw new InvalidOperationException("The selected item source changed before its Update.");
            }

            return ((Scene)scene.GetValue(source)!, (IVideoItem)original.GetValue(source)!, (IVideoItem)selectedItem.GetValue(inner)!);
        }

        internal static bool IsDisposed(EffectedItemSourceAndDevices source) => (bool)disposed.GetValue(source)!;

        internal static bool IsFrameBufferInputSource(object native) => selectedTimelines.TryGetValue(native, out _);

        internal void Install()
        {
            lock (gate)
            {
                if (active is not null)
                {
                    throw new InvalidOperationException("Another Host owns selected item reading.");
                }

                NativeDelegateResolver.RequireUnpatched(wrapperUpdate);
                NativeDelegateResolver.RequireUnpatched(wrapperDispose);
                active = this;
                claimed = true;
                harmony.Patch(wrapperUpdate, prefix: new(Method(nameof(CheckUpdate))), transpiler: new(Method(nameof(Rewrite))),
                    finalizer: new(Method(nameof(FinishUpdate))));
                harmony.Patch(wrapperDispose, prefix: new(Method(nameof(CheckDispose))), finalizer: new(Method(nameof(FinishDispose))));
            }
        }

        private static MethodInfo Method(string name) => typeof(SelectedItemReadConnection).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)!;

        private static Action<object, TimelineItemSourceDescription> CreateNativeUpdate()
        {
            var method = new DynamicMethod("UpdateSelectedItem", typeof(void), [typeof(object), typeof(TimelineItemSourceDescription)], typeof(SelectedItemReadConnection), true);
            var il = method.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, effected);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Callvirt, standardUpdate);
            il.Emit(OpCodes.Ret);
            return method.CreateDelegate<Action<object, TimelineItemSourceDescription>>();
        }

        internal static void UpdateStandard(object inner, TimelineItemSourceDescription description) => nativeUpdate(inner, description);

        private static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions)
        {
            var codes = instructions.Select(instruction => new CodeInstruction(instruction)).ToList();
            var calls = codes.Select((code, index) => (code, index)).Where(entry => entry.code.Calls(standardUpdate)).ToArray();
            if (calls is not [var call] || call.code.blocks.Count != 0)
            {
                throw new NotSupportedException("The selected item wrapper did not invoke exactly one source Update.");
            }

            var wrapperLoad = new CodeInstruction(OpCodes.Ldarg_0);
            wrapperLoad.labels.AddRange(call.code.labels);
            call.code.labels.Clear();
            codes.Insert(call.index, wrapperLoad);
            call.code.opcode = OpCodes.Call;
            call.code.operand = Method(nameof(UpdateItem));
            return codes;
        }

        private static void UpdateItem(object inner, TimelineItemSourceDescription description, EffectedItemSourceAndDevices wrapper)
        {
            SelectedItemReadConnection? owner;
            lock (gate)
            {
                owner = active;
            }

            if (owner?.TryUpdate(wrapper, inner, description) != true)
            {
                UpdateStandard(inner, description);
            }
        }

        private bool TryUpdate(EffectedItemSourceAndDevices source, object inner, TimelineItemSourceDescription description)
            => update(source, inner, description);

        private Action? BeginUpdate(EffectedItemSourceAndDevices source) => beginUpdate(source);
        private bool Closing(EffectedItemSourceAndDevices source) => close(source);
        private void Closed(EffectedItemSourceAndDevices source, Exception? failure) => finishClose(source, failure);

        private static void CheckUpdate(EffectedItemSourceAndDevices __instance, out Action? __state)
        {
            SelectedItemReadConnection? owner;
            lock (gate)
            {
                owner = active;
            }

            __state = null;
            if (frameBufferInputSource.GetValue(__instance) is { } native)
            {
                // 標準 Update はこのタイムラインの Update 後に GetFrameBufferState で画像を受け取る。
                // 内部タイムラインだけでは親の評価終了が分からないため、固定ノードの差替えを許可しない。
                selectedTimelines.GetValue(native, static _ => new object());
            }

            __state = owner?.BeginUpdate(__instance);
        }

        private static void FinishUpdate(Action? __state) => __state?.Invoke();

        private static void CheckDispose(EffectedItemSourceAndDevices __instance, bool disposing, out SelectedItemReadConnection? __state)
        {
            __state = null;
            if (!disposing)
            {
                return;
            }

            SelectedItemReadConnection? owner;
            lock (gate)
            {
                owner = active;
            }

            if (owner?.Closing(__instance) == true)
            {
                __state = owner;
            }
        }

        private static Exception? FinishDispose(EffectedItemSourceAndDevices __instance,
            SelectedItemReadConnection? __state, Exception? __exception)
        {
            try
            {
                __state?.Closed(__instance, __exception);
            }
            catch (Exception cleanup) { return __exception is null ? cleanup : new AggregateException(__exception, cleanup); }
            return __exception;
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (!claimed)
                {
                    return;
                }

                claimed = false;
                active = null;
                harmony.UnpatchAll(harmony.Id);
            }
        }
    }
}
