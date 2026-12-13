using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using YMM4ColorManagementPlugin.ColorPipeline.Export.Execution;
using YukkuriMovieMaker.Player.Audio;
using YukkuriMovieMaker.Plugin.FileWriter;

namespace YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.FileWriter
{
    internal sealed partial class NativeWriterConnection
    {
        private readonly Dictionary<ExportOperationCoordinator.Operation, VideoThread> videoThreads = [];

        private static IEnumerable<CodeInstruction> RewriteLoop(IEnumerable<CodeInstruction> instructions)
        {
            var codes = instructions.Select(c => new CodeInstruction(c)).ToArray();
            var run = typeof(Task).GetMethod(nameof(Task.Run), [typeof(Action)])!;
            var calls = codes.Select((code, index) => (code, index)).Where(x => Equals(x.code.operand, run)).ToArray();
            _ = ValidateVideoLaunch(codes, ResolveTargets().Render);
            long exact;
            lock (ownersGate)
            {
                exact = active?.binding ?? throw new InvalidOperationException("Writer loop owner absent.");
            }

            var call = new DynamicMethod("WriterVideoTask_" + exact, typeof(Task), [typeof(Action)], typeof(NativeWriterConnection), true);
            var il = call.GetILGenerator();
            il.Emit(OpCodes.Ldc_I8, exact);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, typeof(NativeWriterConnection).GetMethod(nameof(RunVideo), BindingFlags.Static | BindingFlags.NonPublic)!);
            il.Emit(OpCodes.Ret);
            calls[0].code.operand = call;
            return codes;
        }

        internal static MethodInfo ResolveVideoLoop()
        {
            var targets = ResolveTargets();
            return NativeDelegateResolver.UniqueTarget(targets.Create, candidate =>
                NativeDelegateResolver.Instructions(candidate).Count(c => c.Calls(typeof(Task).GetMethod(nameof(Task.Run), [typeof(Action)])!)) == 2
                && NativeDelegateResolver.Targets(candidate).Any(child => NativeDelegateResolver.Instructions(child).Any(c => c.Calls(targets.Render))), "Writer video/audio launch");
        }

        internal static MethodInfo ValidateVideoLaunch(IReadOnlyList<CodeInstruction> codes, MethodInfo render)
        {
            var run = typeof(Task).GetMethod(nameof(Task.Run), [typeof(Action)])!;
            var calls = codes.Select((c, i) => (c, i)).Where(x => x.c.Calls(run)).ToArray();
            if (calls.Length != 2 || calls[0].i < 19 || calls[1].i != calls[0].i + 21 || calls[1].i + 1 >= codes.Count)
            {
                throw new NotSupportedException("Native Writer task launch count changed.");
            }

            var videoAt = calls[0].i;
            var audioAt = calls[1].i;
            var video = ValidateAction(codes, videoAt);
            var audio = ValidateAction(codes, audioAt);
            var owner = LocalIndex(codes[videoAt - 13], false);
            if (video.DeclaringType != audio.DeclaringType || owner != LocalIndex(codes[audioAt - 13], false)
                || Equals(codes[videoAt - 2].operand, codes[audioAt - 2].operand)
                || !HasSourceBranch(videoAt, render.GetParameters()[0].ParameterType)
                || !HasSourceBranch(audioAt, typeof(AudioStreamBase)))
            {
                throw new NotSupportedException("Native Writer video/audio branches changed.");
            }

            var frame = ValidateFrameBarrier(codes, videoAt, audioAt, owner);
            var picture = NativeDelegateResolver.Instructions(video);
            var sound = NativeDelegateResolver.Instructions(audio);
            var draw = UniqueCall(picture, render);
            var read = UniqueCall(sound, typeof(AudioStreamBase).GetMethod(nameof(AudioStreamBase.Read), [typeof(float[]), typeof(int), typeof(int)])!);
            var end = UniqueCall(sound, typeof(Range).GetMethod(nameof(Range.EndAt), [typeof(Index)])!);
            var write = UniqueCall(sound, typeof(IVideoFileWriter).GetMethod(nameof(IVideoFileWriter.WriteAudio), [typeof(float[])])!);
            if (draw < 2 || !picture[draw - 2].LoadsField(frame) || picture[draw - 1].opcode != OpCodes.Add
                || sound.Count(c => c.LoadsField(frame)) != 2 || read >= end || end >= write
                || sound.Any(c => c.Calls(render)) || picture.Concat(sound).Any(c => c.StoresField(frame)))
            {
                throw new NotSupportedException("Native Writer frame consumers changed.");
            }

            NativeDelegateResolver.RequireUnpatched(audio);
            return video;

            // 入力がない側は CompletedTask を同じローカル変数に格納して待ち合わせに加える。
            bool HasSourceBranch(int at, Type source) =>
                codes[at - 17].opcode == OpCodes.Ldfld && codes[at - 17].operand is FieldInfo field && field.FieldType == source
                && (codes[at - 16].opcode == OpCodes.Brtrue || codes[at - 16].opcode == OpCodes.Brtrue_S)
                && codes[at - 16].operand is Label enabled && codes[at - 13].labels.Contains(enabled)
                && codes[at - 15].Calls(typeof(Task).GetProperty(nameof(Task.CompletedTask))!.GetMethod!)
                && (codes[at - 14].opcode == OpCodes.Br || codes[at - 14].opcode == OpCodes.Br_S)
                && codes[at - 14].operand is Label disabled && codes[at + 1].labels.Contains(disabled);
        }

        private static int UniqueCall(IReadOnlyList<CodeInstruction> codes, MethodInfo method)
        {
            var matches = codes.Select((code, index) => (code, index)).Where(pair => pair.code.Calls(method)).ToArray();
            return matches is [var match] ? match.index : throw new NotSupportedException("Native Writer call changed: " + method.Name);
        }

        private static FieldInfo ValidateFrameBarrier(IReadOnlyList<CodeInstruction> codes, int videoAt, int audioAt, int owner)
        {
            // YMM4 は二つの Task をインライン配列に格納する。この対応が変わると次フレームが
            // 前の描画先を再利用し得るので、待ち合わせとフレーム番号の更新を一緒に照合する。
            var wait = UniqueCall(codes, typeof(Task).GetMethod(nameof(Task.WaitAll), [typeof(ReadOnlySpan<Task>)])!);
            var video = LocalIndex(codes[videoAt + 1], true);
            var audio = LocalIndex(codes[audioAt + 1], true);
            if (wait != audioAt + 17 || wait + 8 >= codes.Count || audio < 0 || video < 0 || audio == video
                || !SameBuffer(wait - 15) || codes[wait - 14].opcode != OpCodes.Initobj
                || !SameBuffer(wait - 13) || codes[wait - 12].opcode != OpCodes.Ldc_I4_0
                || codes[wait - 11].opcode != OpCodes.Call || !Equals(codes[wait - 11].operand, codes[wait - 6].operand)
                || LocalIndex(codes[wait - 10], false) != video || codes[wait - 9].opcode != OpCodes.Stind_Ref
                || !SameBuffer(wait - 8) || codes[wait - 7].opcode != OpCodes.Ldc_I4_1 || codes[wait - 6].opcode != OpCodes.Call
                || LocalIndex(codes[wait - 5], false) != audio || codes[wait - 4].opcode != OpCodes.Stind_Ref
                || codes[wait - 2].opcode != OpCodes.Ldc_I4_2 || codes[wait - 1].opcode != OpCodes.Call
                || LocalIndex(codes[wait + 1], false) != owner || codes[wait + 2].opcode != OpCodes.Ldfld
                || codes[wait + 2].operand is not FieldInfo frame || frame.FieldType != typeof(int)
                || LocalIndex(codes[wait + 3], true) < 0 || LocalIndex(codes[wait + 4], false) != owner
                || LocalIndex(codes[wait + 3], true) != LocalIndex(codes[wait + 5], false)
                || codes[wait + 6].opcode != OpCodes.Ldc_I4_1 || codes[wait + 7].opcode != OpCodes.Add
                || !codes[wait + 8].StoresField(frame)
                || Enumerable.Range(wait - 15, 24).Any(i => codes[i].labels.Count != 0 || codes[i].blocks.Count != 0))
            {
                throw new NotSupportedException("Native Writer WaitAll or frame progression changed.");
            }

            return frame;

            bool SameBuffer(int at) =>
                (codes[at].opcode == OpCodes.Ldloca_S || codes[at].opcode == OpCodes.Ldloca)
                && codes[at].opcode == codes[wait - 3].opcode && Equals(codes[at].operand, codes[wait - 3].operand);
        }

        private static MethodInfo ValidateAction(IReadOnlyList<CodeInstruction> codes, int at)
        {
            var ctor = typeof(Action).GetConstructor([typeof(object), typeof(IntPtr)])!;
            // 各 Task は、同じキャッシュ済み Action か、そこへ新たに代入された Action を実行する。
            // ローカル変数とフィールドは実際の IL から特定する。
            var cache = codes[at - 2].operand as FieldInfo;
            var local = LocalIndex(codes[at - 3], store: true);
            var owner = LocalIndex(codes[at - 13], store: false);
            if (codes[at - 6].opcode != OpCodes.Ldftn || codes[at - 6].operand is not MethodInfo action
                || codes[at - 5].opcode != OpCodes.Newobj || !Equals(codes[at - 5].operand, ctor) || codes[at - 4].opcode != OpCodes.Dup
                || codes[at - 2].opcode != OpCodes.Stfld || cache?.FieldType != typeof(Action) || local < 0 || LocalIndex(codes[at - 1], false) != local
                || codes[at - 12].opcode != OpCodes.Ldfld || !Equals(codes[at - 12].operand, cache) || codes[at - 11].opcode != OpCodes.Dup
                || codes[at - 10].opcode != OpCodes.Brtrue && codes[at - 10].opcode != OpCodes.Brtrue_S
                || codes[at - 10].operand is not Label target || !codes[at].labels.Contains(target) || codes[at - 9].opcode != OpCodes.Pop
                || owner < 0 || LocalIndex(codes[at - 8], false) != owner || LocalIndex(codes[at - 7], false) != owner
                || codes.Count(c => c.opcode == OpCodes.Stfld && Equals(c.operand, cache)) != 1
                || Enumerable.Range(at - 12, 12).Any(i => codes[i].blocks.Count != 0 || codes[i].labels.Count != 0))
            {
                throw new NotSupportedException("Native Writer Action/cache data flow changed.");
            }

            return action;
        }

        private static int LocalIndex(CodeInstruction code, bool store)
        {
            ReadOnlySpan<OpCode> special = store
                ? [OpCodes.Stloc_0, OpCodes.Stloc_1, OpCodes.Stloc_2, OpCodes.Stloc_3]
                : [OpCodes.Ldloc_0, OpCodes.Ldloc_1, OpCodes.Ldloc_2, OpCodes.Ldloc_3];
            for (var i = 0; i < special.Length; i++)
            {
                if (code.opcode == special[i])
                {
                    return i;
                }
            }

            if (code.opcode != (store ? OpCodes.Stloc : OpCodes.Ldloc) && code.opcode != (store ? OpCodes.Stloc_S : OpCodes.Ldloc_S))
            {
                return -1;
            }

            return code.operand switch
            {
                LocalBuilder local => local.LocalIndex,
                LocalVariableInfo local => local.LocalIndex,
                int value => value,
                byte value => value,
                _ => -1
            };
        }

        private static Task RunVideo(long exact, Action video)
        {
            var owner = Enter(exact);
            try
            {
                if (!owner.host.Exports.TryGetCurrent(out _))
                {
                    return Task.Run(video);
                }

                var operation = owner.host.Exports.RequireCurrentOperation();
                lock (owner.gate)
                {
                    // 音声のみの操作ではこの入口を通らない。映像を初めて受けたときだけ起動する。
                    if (!owner.videoThreads.TryGetValue(operation, out var worker))
                    {
                        worker = new VideoThread(owner);
                        owner.videoThreads.Add(operation, worker);
                    }

                    return worker.Post(video);
                }
            }
            catch (Exception error)
            {
                return Task.FromException(error);
            }
            finally
            {
                owner.Exit();
            }
        }

        private async Task DrainVideoAsync(ExportOperationCoordinator.Operation operation, Task native)
        {
            Exception? primary = null;
            try
            {
                await native.ConfigureAwait(false);
            }
            catch (Exception error)
            {
                primary = error;
                throw;
            }
            finally
            {
                VideoThread? worker;
                lock (gate)
                {
                    videoThreads.Remove(operation, out worker);
                }

                // 失敗や取消でも実行中のフレームを返し終えてから、Writer の確定・破棄へ進める。
                try
                {
                    worker?.Dispose();
                }
                catch (Exception cleanup) when (primary is not null)
                {
                    throw new AggregateException(primary, cleanup);
                }
            }
        }

        private sealed class VideoThread : IDisposable
        {
            private readonly NativeWriterConnection owner;
            private readonly BlockingCollection<Frame> frames = [with(boundedCapacity: 1)];
            private readonly Thread thread;

            private sealed record Frame(Action Video, ExecutionContext Context, TaskCompletionSource Completion);

            internal VideoThread(NativeWriterConnection owner)
            {
                this.owner = owner;
                thread = new Thread(Run) { IsBackground = true, Name = "YMM4 Writer Video" };
                thread.SetApartmentState(ApartmentState.MTA);
                thread.UnsafeStart();
            }

            internal Task Post(Action video)
            {
                // 起動元の AsyncLocal はフレームごとに引き継ぎ、描画と読み戻しのスレッドは固定する。
                var context = ExecutionContext.Capture() ?? throw new InvalidOperationException("Writer execution context flow suppressed.");
                var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                if (!frames.TryAdd(new Frame(video, context, completion)))
                {
                    throw new InvalidOperationException("Native Writer submitted another frame before WaitAll.");
                }

                return completion.Task;
            }

            private void Run()
            {
                foreach (var frame in frames.GetConsumingEnumerable())
                {
                    try
                    {
                        ExecutionContext.Run(frame.Context, Execute, frame.Video);
                        frame.Completion.SetResult();
                    }
                    catch (Exception error)
                    {
                        // 元の取消トークンと後片付けの失敗を WaitAll の観測側にそのまま渡す。
                        frame.Completion.SetException(error);
                    }
                }
            }

            private void Execute(object? state)
            {
                var video = (Action)state!;
                if (owner.nativeLegacyReadbackInstalled)
                {
                    owner.RunStandardVideo(video);
                }
                else
                {
                    video();
                }
            }

            public void Dispose()
            {
                frames.CompleteAdding();
                thread.Join();
                frames.Dispose();
            }
        }
    }
}
