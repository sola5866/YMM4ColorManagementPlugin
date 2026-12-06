using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.TimelineUpdate;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.ExceptionServices;
using HarmonyLib;
using Vortice.Direct2D1;
using Vortice.Mathematics;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Project;
using YMM4ColorManagementPlugin.Integration.Composition;
using YMM4ColorManagementPlugin.Integration.Composition.Timeline;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Retirement;

namespace YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.FrameCapture
{
    /// <summary>標準の静止画描画をプロジェクト出力色の 8 bit 画像へ接続します。
    /// フレーム選択、ビットマップ生成、エンコード、ソース破棄はネイティブ側が担当します。
    /// 同期利用側がすべて戻ってから、パッチへの接続を解放します。</summary>
    internal sealed class NativeSnapshotConnection(HostComposition host, NativeTimelineCompositionConnection generated) : IDisposable
    {
        private readonly HostComposition host = host;
        private readonly NativeTimelineCompositionConnection generated = generated;
        private static readonly object ownersGate = new();
        private static readonly Dictionary<long, NativeSnapshotConnection> owners = [];
        private static NativeSnapshotConnection? active; private static long next;
        private readonly object gate = new();
        private readonly Harmony harmony = new("YMM4ColorManagementPlugin.Integration.Snapshot");
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long binding; private int calls; private bool closing, installing, unpatched;
        internal Task CpuClosure => completion.Task;
        internal static Action? BeforeDrawForTests
        {
            get; set;
        }
        internal static Action? BeforeGpuPollForTests
        {
            get; set;
        }
        internal static MethodInfo ResolveTarget()
        {
            // バージョンとハッシュを照合済みの、ネイティブルートの境界を再利用する。
            _ = TimelineRootUpdateConnection.ResolveTargets();
            var player = typeof(Project).Assembly.GetType("YukkuriMovieMaker.Player.TimelineVideoPlayer", true)!;
            var method = player.GetMethod("RenderCurrentFrameBitmap", BindingFlags.Instance | BindingFlags.NonPublic, null, [typeof(IGraphicsDevicesAndContext), typeof(bool)], null);
            if (method?.ReturnType != typeof(ID2D1Bitmap1) || !method.IsPrivate)
            {
                throw new NotSupportedException("Native snapshot boundary changed.");
            }

            return method;
        }
        internal void Install()
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closing, this);
                if (installing || binding != 0)
                {
                    throw new InvalidOperationException("Snapshot already installed.");
                }

                installing = true;
            }
            try
            {
                var target = ResolveTarget();
                lock (ownersGate)
                {
                    if (active is not null || Harmony.GetPatchInfo(target)?.Owners.Count > 0)
                    {
                        throw new NotSupportedException("Foreign native snapshot connection.");
                    }

                    binding = ++next;
                    owners.Add(binding, this);
                    active = this;
                }
                harmony.Patch(target, transpiler: new HarmonyMethod(typeof(NativeSnapshotConnection), nameof(Rewrite)));
            }
            catch { Close(); throw; }
            finally { lock (gate) { installing = false; } FinishClose(); }
        }
        private static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions)
        {
            var codes = instructions.Select(c => new CodeInstruction(c)).ToArray();
            var root = TimelineRootUpdateConnection.ResolveTargets().Update;
            var segment = codes.Skip(54).Take(51).ToArray();
            if (codes.Length <= 105 || !Equals(codes[53].operand, root) || codes[54].opcode != OpCodes.Ldarg_1 || codes[105].opcode != OpCodes.Ldloc_2
                || segment.Any(c => c.labels.Count != 0 || c.blocks.Count != 0)
                || segment.Count(c => c.operand is MethodInfo m && m.Name == "BeginDraw") != 1
                || segment.Count(c => c.operand is MethodInfo m && m.Name == "EndDraw") != 1
                || segment.Count(c => c.operand is MethodInfo m && m.Name == "get_Output") != 1
                || segment.Count(c => c.operand is MethodInfo m && m.Name == "set_Target") != 2)
            {
                throw new NotSupportedException("Native snapshot drawing interval changed.");
            }

            long exact;
            lock (ownersGate)
            {
                exact = (active ?? throw new InvalidOperationException("Snapshot owner absent.")).binding;
            }

            var wrapper = new DynamicMethod("SnapshotDraw_" + exact, typeof(void), [typeof(IGraphicsDevicesAndContext), typeof(object), typeof(ID2D1Bitmap1), typeof(bool)], typeof(NativeSnapshotConnection), true);
            var il = wrapper.GetILGenerator();
            il.Emit(OpCodes.Ldc_I8, exact);
            for (short i = 0; i < 4; i++)
            {
                il.Emit(OpCodes.Ldarg, i);
            }

            il.Emit(OpCodes.Call, typeof(NativeSnapshotConnection).GetMethod(nameof(Render), BindingFlags.Static | BindingFlags.NonPublic)!);
            il.Emit(OpCodes.Ret);
            return codes.Take(54).Concat(new[] { new CodeInstruction(OpCodes.Ldarg_1), new(OpCodes.Ldloc_1), new(OpCodes.Ldloc_2), new(OpCodes.Ldarg_2), new(OpCodes.Call, wrapper) }).Concat(codes.Skip(105));
        }
        private static void Render(long exact, IGraphicsDevicesAndContext devices, object source, ID2D1Bitmap1 bitmap, bool alpha)
        {
            NativeSnapshotConnection? owner = null;
            var entered = false;
            var submitted = false;
            var completed = false;
            try
            {
                lock (ownersGate)
                {
                    owner = owners.TryGetValue(exact, out var value) ? value : throw new ObjectDisposedException(nameof(NativeSnapshotConnection));
                }

                lock (owner.gate)
                {
                    ObjectDisposedException.ThrowIf(owner.closing, owner);
                    owner.calls++;
                    entered = true;
                }
                var id = owner.host.Identities.Get(source);
                var status = owner.host.Presenter.TryGetCurrentFrame(id, out var info);
                void Draw(ID2D1Image image)
                {
                    var context = devices.DeviceContext;
                    using var previous = context.Target;
                    try
                    {
                        context.Target = bitmap;
                        context.BeginDraw();
                        submitted = true;
                        try
                        {
                            BeforeDrawForTests?.Invoke();
                            context.Clear(new Color4(0, 0, 0, alpha ? 0 : 1));
                            context.DrawImage(image, new Vector2(bitmap.PixelSize.Width / 2f, bitmap.PixelSize.Height / 2f));
                        }
                        finally { context.EndDraw().CheckError(); }
                    }
                    finally { context.Target = previous; }
                }
                if (status != CompositeFrameStatus.Success)
                {
                    if (!owner.generated.AllowsNativeOutput(source))
                    {
                        throw new InvalidOperationException("Snapshot publication unavailable: " + status);
                    }

                    var getter = TimelineRootUpdateConnection.ResolveTargets().Update.DeclaringType!.GetProperty("Output")!;
                    Draw((ID2D1Image)getter.GetValue(source)!);
                    return;
                }
                if (!owner.generated.TryGetCanvas(source, info!.Info.Frame, out var canvas))
                {
                    throw new InvalidOperationException("Snapshot canvas changed.");
                }

                status = owner.host.StandardSdr!.TryDraw(id, canvas, devices, Draw, out var submission, snapshotTarget: bitmap);
                if (status != CompositeFrameStatus.Success || submission is null)
                {
                    throw new InvalidOperationException("Snapshot standard SDR rejected: " + status);
                }

                try
                {
                    BeforeGpuPollForTests?.Invoke();
                    var timer = Stopwatch.StartNew();
                    while ((status = submission.Poll()) == CompositeFrameStatus.Busy)
                    {
                        if (timer.Elapsed.TotalSeconds > 10)
                        {
                            throw new TimeoutException("Snapshot GPU query pending.");
                        }

                        Thread.Yield();
                    }
                    if (status != CompositeFrameStatus.Success)
                    {
                        throw new InvalidOperationException("Snapshot GPU query failed: " + status);
                    }

                    completed = true;
                }
                catch (Exception primary) { try { submission.Dispose(); } catch (Exception cleanup) { throw new AggregateException(primary, cleanup); } throw; }
            }
            catch (Exception primary)
            {
                // この時点では、ネイティブ側がビットマップをまだ呼び出し元へ渡していない。
                try
                {
                    if (submitted && !completed)
                    {
                        NativeResourceIsolation.Retain([bitmap]);
                    }
                    else
                    {
                        bitmap.Dispose();
                    }
                }
                catch (Exception cleanup) { throw new AggregateException(primary, cleanup); }
                ExceptionDispatchInfo.Capture(primary).Throw();
                throw;
            }
            finally { if (entered) { lock (owner!.gate) { owner.calls--; } owner.FinishClose(); } }
        }
        internal Task Close()
        {
            lock (gate)
            {
                closing = true;
            }

            FinishClose();
            return completion.Task;
        }
        private void FinishClose()
        {
            lock (gate)
            {
                if (!closing || installing || calls != 0 || unpatched)
                {
                    return;
                }

                unpatched = true;
                try
                {
                    if (binding != 0)
                    {
                        harmony.UnpatchAll(harmony.Id);
                    }

                    lock (ownersGate)
                    {
                        owners.Remove(binding);
                        if (ReferenceEquals(active, this))
                        {
                            active = null;
                        }
                    }
                    completion.TrySetResult();
                }
                catch (Exception error) { completion.TrySetException(error); }
            }
        }
        public void Dispose() => Close();
    }
}
