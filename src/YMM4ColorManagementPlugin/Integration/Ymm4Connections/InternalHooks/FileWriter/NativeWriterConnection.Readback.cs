using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using SharpGen.Runtime;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Presentation;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin.FileWriter;

namespace YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.FileWriter
{
    internal sealed partial class NativeWriterConnection
    {
        [ThreadStatic] private static StandardVideoFrame? standardVideoFrame;
        internal static Func<bool>? AllowLegacyReadbackForTests { get; set; }
        internal static Action<string>? LegacyReadbackForTests { get; set; }
        private bool nativeLegacyReadbackInstalled;

        private void InstallVideoReadback(MethodInfo video)
        {
            try
            {
                _ = RewriteVideoReadback(NativeDelegateResolver.Instructions(video));
            }
            catch (NotSupportedException unsupported)
            {
                // 別の YMM4 版で読み戻しの対応を証明できない場合は、描画直後に完了を確認する。
                Debug.WriteLine(unsupported.Message);
                return;
            }

            Patch(video, ReadbackCallback(nameof(RewriteVideoReadback)), "transpiler");
            nativeLegacyReadbackInstalled = true;
        }

        private sealed class StandardVideoFrame(NativeWriterConnection owner)
        {
            internal readonly NativeWriterConnection Owner = owner;
            internal bool Legacy;
            internal ID2D1Bitmap? Target;
            internal ID2D1Bitmap1? Readable;
            internal DirectXStandardBgra8Submission? Submission;

            internal void Complete(bool readback)
            {
                var submission = Submission;
                Submission = null;
                if (submission is not null)
                {
                    Owner.CompleteStandardDelivery(submission, readback);
                }
            }
        }

        // byte[] 用のコピー先、元の描画先、Map を行う ToBytes、Writer の引数が
        // 同じ標準フレームの参照を使うことを確かめてから、その経路だけを接続する。
        private static IEnumerable<CodeInstruction> RewriteVideoReadback(IEnumerable<CodeInstruction> instructions)
        {
            var codes = instructions.Select(code => new CodeInstruction(code)).ToList();
            var render = UniqueCall(ResolveTargets().Render);
            var readback = UniqueCall(typeof(ID2D1Bitmap1Ex).GetMethod(nameof(ID2D1Bitmap1Ex.ToBytes), [typeof(ID2D1Bitmap1), typeof(byte[]).MakeByRefType()])!);
            var write = UniqueCall(typeof(IVideoFileWriter).GetMethod(nameof(IVideoFileWriter.WriteVideo), [typeof(byte[])])!);
            var copies = codes.Select((code, index) => (code, index)).Where(pair => pair.code.Calls(
                typeof(ID2D1Bitmap).GetMethod(nameof(ID2D1Bitmap.CopyFromBitmap), [typeof(ID2D1Bitmap)])!)).Select(pair => pair.index).ToArray();

            if (render < 11 || render + 3 >= codes.Count || copies is not [var bitmapCopy, var legacyCopy]
                || bitmapCopy <= render || legacyCopy < bitmapCopy + 9 || readback != legacyCopy + 8 || write != readback + 6
                || !LoadFields(render + 1, 2) || !LoadFields(write - 5, 2)
                || codes[render + 3].operand is not FieldInfo writer || writer.FieldType != typeof(IVideoFileWriter)
                || !LoadFields(render - 11, 3) || codes[render - 8].operand is not FieldInfo target || target.FieldType != typeof(ID2D1Bitmap1)
                || !LoadFields(legacyCopy - 8, 3) || codes[legacyCopy - 5].operand is not FieldInfo readable || readable.FieldType != typeof(ID2D1Bitmap1)
                || readable == target || !LoadFields(legacyCopy - 4, 3) || !LoadFields(readback - 6, 3)
                || !Same(legacyCopy - 8, render - 11, 3) || !Same(legacyCopy - 8, readback - 6, 4)
                || !Same(legacyCopy - 4, render - 11, 4)
                || !Same(render + 1, write - 5, 3) || codes[legacyCopy + 1].opcode != OpCodes.Pop
                || codes[readback - 2].opcode != OpCodes.Ldarg_0 || codes[readback - 1].opcode != OpCodes.Ldflda
                || codes[readback - 1].operand is not FieldInfo bytes || bytes.FieldType != typeof(byte[])
                || !LoadFields(write - 2, 1) || !Equals(codes[write - 1].operand, bytes)
                || codes[render].labels.Count != 0 || codes[render].blocks.Count != 0)
            {
                throw new NotSupportedException("Native legacy Writer readback data flow changed.");
            }

            var legacyBranches = codes.Select((code, index) => (code, index)).Where(pair =>
                (pair.code.opcode == OpCodes.Brfalse || pair.code.opcode == OpCodes.Brfalse_S)
                && pair.code.operand is Label label && codes[legacyCopy - 8].labels.Contains(label)).ToArray();
            if (legacyBranches is not [var legacyBranch] || legacyBranch.index <= render || legacyBranch.index >= bitmapCopy
                || codes[legacyBranch.index - 3].opcode != OpCodes.Isinst
                || !Equals(codes[legacyBranch.index - 3].operand, typeof(IVideoFileWriter2))
                || !Same(legacyBranch.index - 6, render + 1, 3))
            {
                throw new NotSupportedException("Native legacy Writer is no longer selected by its bitmap-writer check.");
            }

            codes[legacyCopy].opcode = OpCodes.Call;
            codes[legacyCopy].operand = ReadbackCallback(nameof(CopyForLegacyReadback));
            codes[readback].operand = ReadbackCallback(nameof(ReadLegacyBytes));
            codes.InsertRange(render, codes.Skip(render + 1).Take(3)
                .Select(code => new CodeInstruction(code.opcode, code.operand))
                .Append(new CodeInstruction(OpCodes.Call, ReadbackCallback(nameof(SelectStandardVideoWriter)))).ToArray());
            return codes;

            int UniqueCall(MethodInfo method)
            {
                var matches = codes.Select((code, index) => (code, index)).Where(pair => pair.code.Calls(method)).ToArray();
                return matches is [var match] ? match.index : throw new NotSupportedException("Native Writer readback call changed: " + method.Name);
            }
            bool LoadFields(int start, int fields) => start >= 0 && start + fields < codes.Count
                && codes[start].opcode == OpCodes.Ldarg_0
                && Enumerable.Range(start + 1, fields).All(index => codes[index].opcode == OpCodes.Ldfld);
            bool Same(int left, int right, int count) => left >= 0 && right >= 0 && left + count <= codes.Count && right + count <= codes.Count
                && Enumerable.Range(0, count).All(offset => codes[left + offset].opcode == codes[right + offset].opcode
                    && Equals(codes[left + offset].operand, codes[right + offset].operand));
        }

        private static MethodInfo ReadbackCallback(string name) =>
            typeof(NativeWriterConnection).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)!;

        private static void SelectStandardVideoWriter(IVideoFileWriter writer)
        {
            if (standardVideoFrame is { } frame)
            {
                frame.Legacy = writer is not null and not IVideoFileWriter2 && (AllowLegacyReadbackForTests?.Invoke() ?? true);
            }
        }

        private bool TryRetainForLegacyReadback(ID2D1Bitmap target, DirectXStandardBgra8Submission submission)
        {
            if (standardVideoFrame is not { Legacy: true, Submission: null } frame || !ReferenceEquals(frame.Owner, this))
            {
                return false;
            }

            frame.Target = target;
            frame.Submission = submission;
            LegacyReadbackForTests?.Invoke("retained");
            return true;
        }

        private static Result CopyForLegacyReadback(ID2D1Bitmap1 readable, ID2D1Bitmap1 target)
        {
            var frame = standardVideoFrame;
            if (frame?.Submission is null)
            {
                return readable.CopyFromBitmap(target);
            }

            if (!ReferenceEquals(frame.Target, target) || readable.NativePointer == 0 || target.NativePointer == 0
                || (readable.Options & BitmapOptions.CpuRead) == 0)
            {
                throw new InvalidOperationException("Legacy Writer readback does not match its submitted drawing target.");
            }

            var result = readable.CopyFromBitmap(target);
            result.CheckError();
            frame.Readable = readable;
            LegacyReadbackForTests?.Invoke("copied");
            return result;
        }

        private static void ReadLegacyBytes(ID2D1Bitmap1 readable, ref byte[] bytes)
        {
            var frame = standardVideoFrame;
            if (frame?.Submission is null)
            {
                readable.ToBytes(ref bytes);
                return;
            }

            if (!ReferenceEquals(frame.Readable, readable))
            {
                throw new InvalidOperationException("Legacy Writer readback does not match its CPU-readable copy.");
            }

            // YMM4 の ToBytes は CPU 読取り用ビットマップを Map(Read) する。
            // ここまで描画の参照を保持し、成功後に既存マーカーで返却を確認する。
            readable.ToBytes(ref bytes);
            LegacyReadbackForTests?.Invoke("mapped");
            frame.Complete(readback: true);
        }

        private void RunStandardVideo(Action video)
        {
            var previous = standardVideoFrame;
            var current = new StandardVideoFrame(this);
            standardVideoFrame = current;
            Exception? primary = null;
            try
            {
                video();
                if (current.Submission is not null)
                {
                    throw new InvalidOperationException("Legacy Writer returned without reading its submitted frame.");
                }
            }
            catch (Exception error)
            {
                primary = error;
                throw;
            }
            finally
            {
                standardVideoFrame = previous;
                // コピーや Map が失敗した場合も、書き出し側が描画先を破棄する前に完了を確認する。
                try { current.Complete(readback: false); }
                catch (Exception cleanup) when (primary is not null) { throw new AggregateException(primary, cleanup); }
            }
        }

        private void CompleteStandardDelivery(DirectXStandardBgra8Submission submission, bool afterReadback = false)
        {
            try
            {
                BeforeGpuPollForTests?.Invoke();
                var clock = Stopwatch.StartNew();
                var status = submission.Poll();
                if (afterReadback)
                {
                    LegacyReadbackForTests?.Invoke(status == CompositeFrameStatus.Success ? "proof-ready" : "proof-" + status);
                }
                while (status == CompositeFrameStatus.Busy)
                {
                    if (clock.Elapsed > TimeSpan.FromSeconds(10))
                    {
                        throw new TimeoutException("Writer actual GPU query pending.");
                    }

                    Thread.Yield();
                    status = submission.Poll();
                }
                if (status != CompositeFrameStatus.Success)
                {
                    throw new InvalidOperationException("Writer actual GPU query failed: " + status);
                }
            }
            catch (Exception primary)
            {
                lock (gate)
                {
                    failures.Add(primary);
                }

                try { submission.Dispose(); }
                catch (Exception cleanup) { lock (gate) { failures.Add(cleanup); } throw new AggregateException(primary, cleanup); }
                throw;
            }
        }
    }
}
