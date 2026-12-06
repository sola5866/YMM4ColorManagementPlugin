using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using HarmonyLib;
using YukkuriMovieMaker.Project;

namespace YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.HostLifecycle
{
    /// <summary>ネイティブの設定、キャッシュ、Media Foundation の終了を監視する、GUI プロセス共通のガードです。
    /// YMM4 がプレーヤーの破棄を待った後に中核の受付を閉じます。
    /// 描画キャッシュと Media Foundation の解放前に、動画部品と GPU 資源の終了も待ちます。
    /// 待機するコールバック自体は、待機対象の終了確認に含まれません。</summary>
    internal sealed class HostTerminalConnection : IDisposable
    {
        private static readonly object gate = new(); private static HostTerminalConnection? current;
        private readonly Func<Task> beginTerminal;
        private readonly Func<Task> videoTerminal;
        private readonly Harmony harmony = new("YMM4ColorManagementPlugin.Integration.Terminal");
        private MethodInfo? callback, videoCallback, transpiler;
        private bool installed, closed; private int calls;
        internal HostTerminalConnection(Func<Task> beginTerminal, Func<Task>? videoTerminal = null)
        {
            this.beginTerminal = beginTerminal;
            this.videoTerminal = videoTerminal ?? (() => Task.CompletedTask);
        }
        internal static MethodInfo ResolveTarget()
        {
            var assembly = typeof(Project).Assembly;
            var app = assembly.GetType("YukkuriMovieMaker.App", true)!;
            var create = app.GetMethod("CreateNewWindow", BindingFlags.Instance | BindingFlags.NonPublic, null, [typeof(int)], null)
                ?? throw new NotSupportedException("Native window factory unavailable.");
            NativeDelegateResolver.RequireUnpatched(create);
            var codes = NativeDelegateResolver.Instructions(create);
            var eventCtor = typeof(EventHandler).GetConstructor([typeof(object), typeof(IntPtr)])!;
            var closed = typeof(System.Windows.Window).GetEvent("Closed")!.AddMethod!;
            var matches = codes.Select((c, i) => (c, i)).Where(x => x.c.Calls(closed)).ToArray();
            if (matches.Length != 1 || matches[0].i < 2)
            {
                throw new NotSupportedException("Native Closed registration ambiguous.");
            }

            var at = matches[0].i;
            if (codes[at - 1].opcode != OpCodes.Newobj || !Equals(codes[at - 1].operand, eventCtor)
                || codes[at - 2].opcode != OpCodes.Ldftn || codes[at - 2].operand is not MethodInfo target
                || target.IsStatic || target.ReturnType != typeof(void)
                || target.GetParameters() is not [{ ParameterType: var sender }, { ParameterType: var args }]
                || sender != typeof(object) || args != typeof(EventArgs))
            {
                throw new NotSupportedException("Native Closed delegate shape changed.");
            }

            return target;
        }
        internal void Install()
        {
            lock (gate)
            {
                if (installed || closed || current is not null || Harmony.GetPatchInfo(ResolveTarget())?.Owners.Count > 0)
                {
                    throw new NotSupportedException("Native terminal boundary unavailable.");
                }

                current = this;
                // 導入単位でコールバックを固定する。
                // 試験でガードを外した後も、以前の生成コードから別の中核へは接続できない。
                var holder = AssemblyBuilder.DefineDynamicAssembly(new("HostTerminal_" + Guid.NewGuid().ToString("N")), AssemblyBuilderAccess.Run)
                    .DefineDynamicModule("Callbacks").DefineType("Callbacks", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
                var field = holder.DefineField("Wait", typeof(Action), FieldAttributes.Public | FieldAttributes.Static);
                var method = holder.DefineMethod("BeforeNativeTeardown", MethodAttributes.Public | MethodAttributes.Static, typeof(void), Type.EmptyTypes);
                var il = method.GetILGenerator();
                il.Emit(OpCodes.Ldsfld, field);
                il.Emit(OpCodes.Callvirt, typeof(Action).GetMethod("Invoke")!);
                il.Emit(OpCodes.Ret);
                var type = holder.CreateType()!;
                type.GetField("Wait")!.SetValue(null, new Action(Wait));
                callback = type.GetMethod("BeforeNativeTeardown")!;
                var videoHolder = AssemblyBuilder.DefineDynamicAssembly(new("HostVideoTerminal_" + Guid.NewGuid().ToString("N")), AssemblyBuilderAccess.Run)
                    .DefineDynamicModule("Callbacks").DefineType("Callbacks", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
                var videoField = videoHolder.DefineField("Wait", typeof(Action), FieldAttributes.Public | FieldAttributes.Static);
                var videoMethod = videoHolder.DefineMethod("BeforeVideoDeviceTeardown", MethodAttributes.Public | MethodAttributes.Static, typeof(void), Type.EmptyTypes);
                var videoIl = videoMethod.GetILGenerator();
                videoIl.Emit(OpCodes.Ldsfld, videoField);
                videoIl.Emit(OpCodes.Callvirt, typeof(Action).GetMethod("Invoke")!);
                videoIl.Emit(OpCodes.Ret);
                var videoType = videoHolder.CreateType()!;
                videoType.GetField("Wait")!.SetValue(null, new Action(WaitVideo));
                videoCallback = videoType.GetMethod("BeforeVideoDeviceTeardown")!;
                transpiler = typeof(HostTerminalConnection).GetMethod(nameof(Transpile), BindingFlags.Static | BindingFlags.NonPublic)!;
                try
                {
                    installed = true;
                    harmony.Patch(ResolveTarget(), transpiler: new HarmonyMethod(transpiler));
                    NativePreviewOwnerRetirement.Install(harmony);
                }
                catch (Exception error)
                {
                    closed = true;
                    try
                    {
                        RemoveIfReady();
                    }
                    catch (Exception cleanup) { throw new AggregateException(error, cleanup); }
                    throw;
                }
            }
        }
        private static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions)
        {
            MethodInfo callback, videoCallback;
            lock (gate)
            {
                callback = current?.callback ?? throw new InvalidOperationException("Terminal callback owner absent.");
                videoCallback = current.videoCallback!;
            }
            var code = instructions.Select(value => new CodeInstruction(value)).ToList();
            var saveMethods = code.Select(c => c.operand).OfType<MethodInfo>().Where(method => method.DeclaringType?.FullName == "YukkuriMovieMaker.Plugin.SettingManager"
                && method.Module == ResolveTarget().Module && method.Name == "SaveAll" && method.IsStatic && method.ReturnType == typeof(void) && method.GetParameters().Length == 0).Distinct().ToArray();
            if (saveMethods.Length != 1)
            {
                throw new NotSupportedException("Native settings save boundary unavailable.");
            }

            var saveAll = saveMethods[0];
            var candidates = code.Select((instruction, index) => (instruction, index)).Where(pair => pair.instruction.opcode == OpCodes.Call
                && pair.instruction.operand is MethodInfo method && method == saveAll).Select(pair => pair.index).ToArray();
            if (candidates.Length != 2)
            {
                throw new NotSupportedException("Native terminal SaveAll boundary changed.");
            }

            var device = code.Select((instruction, index) => (instruction, index)).Where(pair => pair.instruction.opcode == OpCodes.Call
                && pair.instruction.operand is MethodInfo method && method.Module == ResolveTarget().Module && method.IsStatic && method.ReturnType == typeof(void) && method.GetParameters().Length == 0
                && method.DeclaringType?.FullName == "YukkuriMovieMaker.ItemEditor.ItemEditorGraphicsDevicesCache" && method.Name == "Shutdown").Select(pair => pair.index).ToArray();
            var source = code.Select((instruction, index) => (instruction, index)).Where(pair => pair.instruction.operand is MethodInfo method
                && method.DeclaringType?.FullName == "YukkuriMovieMaker.ViewModels.MainViewModel" && method.Name == "Dispose" && method.GetParameters().Length == 0).Select(pair => pair.index).ToArray();
            var playerWait = code.Select((instruction, index) => (instruction, index)).Where(pair => pair.instruction.opcode == OpCodes.Call
                && pair.instruction.operand is MethodInfo method && method.Module == saveAll.Module && method.IsStatic
                && method.DeclaringType?.FullName == "YukkuriMovieMaker.App" && method.Name == "WaitForPlayerDisposal"
                && method.ReturnType == typeof(bool) && method.GetParameters() is [{ ParameterType: var timeout }]
                && timeout == typeof(TimeSpan)).Select(pair => pair.index).ToArray();
            var media = code.Select((instruction, index) => (instruction, index)).Where(pair => pair.instruction.operand is MethodInfo method
                && method.DeclaringType?.FullName == "Vortice.MediaFoundation.MediaFactory" && method.Name == "MFShutdown").Select(pair => pair.index).ToArray();
            if (device.Length != 1 || source.Length != 1 || playerWait.Length != 1 || media.Length != 1
                || source[0] >= candidates[0] || candidates[0] >= playerWait[0] || playerWait[0] >= device[0] || device[0] >= media[0])
            {
                throw new NotSupportedException("Native source, player and device terminal ordering changed.");
            }

            // 描画中のプレーヤーが借りている GPU 資源を返せるよう、本体の破棄待ちまで中核を使える状態に保つ。
            var at = device[0];
            var call = new CodeInstruction(OpCodes.Call, callback);
            call.labels.AddRange(code[at].labels);
            call.blocks.AddRange(code[at].blocks);
            code[at].labels.Clear();
            code[at].blocks.Clear();
            code.InsertRange(at, [call, new CodeInstruction(OpCodes.Call, videoCallback)]);
            return code;
        }
        internal void Wait()
            => Wait(beginTerminal);
        private void WaitVideo() => Wait(videoTerminal);
        private void Wait(Func<Task> proof)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                calls++;
            }
            try
            {
                // Completion の失敗は早期の障害通知であり、CPU と GPU の処理終了を示さない。
                // ネイティブキャッシュと Media Foundation を破棄する前に、その失敗を伝える。
                (proof() ?? throw new InvalidOperationException("Host terminal proof absent.")).GetAwaiter().GetResult();
            }
            finally { lock (gate) { calls--; RemoveIfReady(); } }
        }
        public void Dispose()
        {
            lock (gate)
            {
                closed = true;
                RemoveIfReady();
            }
        }
        private void RemoveIfReady()
        {
            if (!closed || calls != 0)
            {
                return;
            }

            if (installed)
            {
                harmony.UnpatchAll(harmony.Id);
                installed = false;
            }
            if (ReferenceEquals(current, this))
            {
                current = null;
            }
        }
    }
}
