using YMM4ColorManagementPlugin.Integration.Composition.Timeline.Brushes;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.FileSources;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using SharpGen.Runtime;
using Vortice.Direct2D1;
using Vortice.DXGI;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.Brush;
using YukkuriMovieMaker.Plugin.FileSource;

namespace YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.Brushes
{
    internal sealed partial class BrushCompositionConnection
    {
        private MethodInfo? bitmapUpdate;
        private MethodInfo? bitmapDispose;
        private static FieldInfo? bitmapImageSource;
        [ThreadStatic] private static BitmapUpdate? activeBitmapBrush;
        private readonly ConditionalWeakTable<IBrushSource, BitmapSelection> bitmapSelections = new();
        internal Func<ID2D1Bitmap, Target, NativeBitmapBrushVideoFrame?>? PrepareStandardFileImage
        {
            get; init;
        }

        private sealed class BitmapSelection : IDisposable
        {
            internal Target? Target;
            internal BitmapSurface? Surface;
            private object? selected;
            private IDisposable? reader;

            internal T? Select<T>(object source, Func<T?> attach) where T : class, IDisposable
            {
                if (!ReferenceEquals(selected, source))
                {
                    Dispose();
                    reader = attach();
                    selected = source;
                }
                return (T?)reader;
            }

            internal void ReturnReaderFor(object? source)
            {
                if (ReferenceEquals(selected, source))
                {
                    Dispose();
                }
            }

            public void Dispose()
            {
                selected = null;
                var returned = reader;
                reader = null;
                returned?.Dispose();
            }
        }

        private sealed class BitmapSurface(ID2D1Bitmap1 bitmap, NativeBitmapBrushVideoFrame completed)
        {
            private readonly object gate = new();
            private NativeBitmapBrushVideoFrame? image = completed;
            internal ID2D1Bitmap1 Bitmap { get; } = bitmap;

            internal void Attach() => Bitmap.Disposed += Released;
            internal NativeBitmapBrushVideoFrame? Retain()
            {
                lock (gate)
                {
                    return image?.Retain();
                }
            }
            private void Released(DisposeBase owner, bool disposing)
            {
                owner.Disposed -= Released;
                NativeBitmapBrushVideoFrame? returned;
                lock (gate)
                {
                    returned = image;
                    image = null;
                }
                returned?.Dispose();
            }
        }

        private readonly struct BitmapUpdate(BrushCompositionConnection connection, IBrushSource owner,
            Target? target, BitmapSelection selection)
        {
            internal IBrushSource Owner => owner;
            internal bool NeedsRefresh => !ReferenceEquals(selection.Target, target)
                && bitmapImageSource?.GetValue(owner) is IImageFileSource;
            internal BitmapSurface? Current => selection.Surface;

            internal ID2D1Bitmap1? UpdateVideo(IVideoFileSource source, TimeSpan position)
            {
                selection.Surface = null;
                var service = connection.fileReaderService!;
                var reader = target is null ? null : selection.Select(source,
                    () => service.AttachVideoRead(source, out var attached) ? attached : null);
                if (reader is null)
                {
                    source.Update(position);
                    return null;
                }
                NativeBitmapBrushVideoFrame? completed = null;
                ID2D1Bitmap1? image = null;
                try
                {
                    using (var read = reader.UpdateAndAcquire(position))
                    {
                        if (read is null)
                        {
                            return null;
                        }

                        completed = connection.prepareFileImage!(read, target!);
                    }
                    image = completed.Bitmap.QueryInterface<ID2D1Bitmap1>();
                    connection.retainFileImage!(completed);
                    completed = null;
                    var result = image;
                    image = null;
                    return result;
                }
                finally { try { image?.Dispose(); } finally { completed?.Dispose(); } }
            }

            internal ID2D1Bitmap1? Prepare(IImageFileSource source, IGraphicsDevicesAndContext graphics, int width, int height)
            {
                selection.Surface = null;
                if (target is null)
                {
                    return null;
                }

                var service = connection.fileReaderService!;
                var reader = selection.Select(source, () => service.AttachImageRead(source, graphics, out var attached) ? attached : null);
                if (reader is null)
                {
                    return null;
                }

                NativeBitmapBrushVideoFrame? completed = null;
                ID2D1Bitmap1? image = null;
                try
                {
                    using (var read = reader.Acquire())
                    {
                        completed = connection.prepareFileImage!(read, target);
                    }

                    var size = completed.Bitmap.PixelSize;
                    if (size.Width != width || size.Height != height)
                    {
                        throw new InvalidOperationException("The file image does not match the standard bitmap dimensions.");
                    }

                    image = completed.Bitmap.QueryInterface<ID2D1Bitmap1>();
                    var surface = new BitmapSurface(image, completed);
                    surface.Attach();
                    selection.Surface = surface;
                    var result = image;
                    image = null;
                    completed = null;
                    return result;
                }
                finally
                {
                    try
                    {
                        image?.Dispose();
                    }
                    finally { completed?.Dispose(); }
                }
            }

            internal void CompleteStandard(Result result, DisposeCollector disposer, ref ID2D1Bitmap? bitmap)
            {
                if (target is null || connection.PrepareStandardFileImage is not { } prepare ||
                    selection.Surface is { } current && ReferenceEquals(current.Bitmap, bitmap))
                {
                    return;
                }

                // 標準側の配置と補間が完了したビットマップを、登録済みの塗り先にそろえる。
                result.CheckError();
                if (bitmap is null)
                {
                    throw new InvalidOperationException("The standard bitmap brush did not complete its bitmap.");
                }

                var completed = prepare(bitmap, target);
                if (completed is null)
                {
                    return;
                }

                ID2D1Bitmap1? replacement = null;
                try
                {
                    replacement = completed.Bitmap.QueryInterface<ID2D1Bitmap1>();
                    var surface = new BitmapSurface(replacement, completed);
                    surface.Attach();
                    completed = null;
                    disposer.RemoveAndDispose(ref bitmap);
                    disposer.Collect(replacement);
                    bitmap = replacement;
                    selection.Surface = surface;
                    replacement = null;
                }
                finally
                {
                    try
                    {
                        replacement?.Dispose();
                    }
                    finally { completed?.Dispose(); }
                }
            }

            internal void Complete()
            {
                // 標準ブラシが記録した描画を親が評価するまで、物理面と予算を保持する。
                if (selection.Surface?.Retain() is { } retained)
                {
                    connection.retainFileImage!(retained);
                }

                selection.Target = target;
            }
        }

        private void InstallBitmapBrush()
        {
            var update = VideoSourceFactoryConnection.ResolveBitmapBrushUpdate();
            if (Harmony.GetPatchInfo(update)?.Owners.Any(id => id != VideoSourceFactoryConnection.HarmonyId) == true)
            {
                throw new NotSupportedException("Foreign bitmap brush update patch.");
            }

            var dispose = update.DeclaringType!.GetMethod("Dispose", BindingFlags.Instance | BindingFlags.NonPublic, [typeof(bool)]);
            if (dispose?.ReturnType != typeof(void))
            {
                throw new NotSupportedException("Native bitmap brush Dispose signature changed.");
            }

            NativeDelegateResolver.RequireUnpatched(dispose);
            bitmapUpdate = update;
            bitmapDispose = dispose;
            harmony.Patch(update, transpiler: new(Method(nameof(RewriteBitmapImage))));
            harmony.Patch(dispose, prefix: new(Method(nameof(ReturnBitmapReader))),
                finalizer: new(Method(nameof(ReportBitmapDisposal))));
        }

        private bool CanReadBitmapBrush(IBrushSource source) => source.GetType() == bitmapUpdate?.DeclaringType;

        private bool UpdateBitmapBrush(Func<IBrushSource, bool> update, IBrushSource source, Target? target)
        {
            if (drawingScopeAvailable?.Invoke() != true)
            {
                return update(source);
            }

            var selection = bitmapSelections.GetOrCreateValue(source);
            var request = new BitmapUpdate(this, source, target, selection);
            var previous = activeBitmapBrush;
            activeBitmapBrush = request;
            try
            {
                var changed = update(source);
                request.Complete();
                return changed;
            }
            finally { activeBitmapBrush = previous; }
        }

        private static void ReturnBitmapReader(IBrushSource __instance, out Exception? __state)
        {
            __state = null;
            BrushCompositionConnection? connection;
            lock (bindingGate)
            {
                connection = active;
            }

            if (connection is null || !connection.bitmapSelections.TryGetValue(__instance, out var selected))
            {
                return;
            }

            connection.bitmapSelections.Remove(__instance);
            try
            {
                selected.Dispose();
            }
            catch (Exception cleanup) { __state = cleanup; }
        }

        private static Exception? ReportBitmapDisposal(Exception? __exception, Exception? __state)
            => __state is null ? __exception : CombineCleanup(__state, __exception);

        private static Exception CombineCleanup(Exception first, Exception? second)
            => second is null ? first : new AggregateException(first, second);

        private void CloseBitmapBrushes()
        {
            var errors = new List<Exception>();
            if (bitmapUpdate is { } bitmap)
            {
                try
                {
                    harmony.Unpatch(bitmap, Method(nameof(RewriteBitmapImage)));
                }
                catch (Exception failure) { errors.Add(failure); }
            }

            if (bitmapDispose is { } dispose)
            {
                try
                {
                    harmony.Unpatch(dispose, Method(nameof(ReturnBitmapReader)));
                    harmony.Unpatch(dispose, Method(nameof(ReportBitmapDisposal)));
                }
                catch (Exception failure) { errors.Add(failure); }
            }

            foreach (var selected in bitmapSelections)
            {
                try
                {
                    selected.Value.Dispose();
                }
                catch (Exception failure) { errors.Add(failure); }
            }
            bitmapSelections.Clear();
            if (errors.Count != 0)
            {
                throw new AggregateException("Bitmap brush readers could not be returned.", errors);
            }
        }

        private static IEnumerable<CodeInstruction> RewriteBitmapImage(IEnumerable<CodeInstruction> instructions, MethodBase original,
            ILGenerator generator)
        {
            var type = original.DeclaringType!;
            var image = RequireField(type, "imageFileSource", typeof(IImageFileSource));
            var video = RequireField(type, "videoFileSource", typeof(IVideoFileSource));
            var bitmap = RequireField(type, "bitmap", typeof(ID2D1Bitmap));
            var disposer = RequireField(type, "disposer", typeof(DisposeCollector));
            var first = RequireField(type, "isFirst", typeof(bool));
            var graphics = RequireField(type, "<devices>P", typeof(IGraphicsDevicesAndContext));
            var allocate = typeof(ID2D1DeviceContextEx).GetMethod(nameof(ID2D1DeviceContextEx.CreateEmptyBitmap),
                [typeof(ID2D1DeviceContext), typeof(int), typeof(int), typeof(BitmapOptions), typeof(Format), typeof(int)])!;
            var copy = typeof(ID2D1Bitmap).GetMethod(nameof(ID2D1Bitmap.CopyFromBitmap), [typeof(ID2D1Bitmap)])!;
            var codes = instructions.Select(code => new CodeInstruction(code)).ToList();
            var allocations = codes.Where(code => code.Calls(allocate)).ToArray();
            var copies = codes.Where(code => code.Calls(copy)).ToArray();
            var refresh = codes.Where((code, index) => index + 5 < codes.Count && code.LoadsField(video)
                && (codes[index + 1].opcode == OpCodes.Brfalse_S || codes[index + 1].opcode == OpCodes.Brfalse)
                && codes[index + 2].opcode == OpCodes.Ldc_I4_1 && codes[index + 3].opcode == OpCodes.Stloc_1
                && codes[index + 4].opcode == OpCodes.Ldarg_0 && codes[index + 5].LoadsField(first)).ToArray();
            if (allocations is not [var imageAllocation, var videoAllocation, _] || copies is not [var imageCopy]
                || refresh is not [var refreshSource] || codes.IndexOf(imageAllocation) >= codes.IndexOf(imageCopy)
                || codes.IndexOf(imageCopy) >= codes.IndexOf(videoAllocation)
                || imageAllocation.labels.Count != 0 || imageAllocation.blocks.Count != 0)
            {
                throw new NotSupportedException("Native bitmap brush image allocation or refresh boundary changed.");
            }

            var copyResult = codes.IndexOf(imageCopy) + 1;
            if (copyResult >= codes.Count || codes[copyResult].opcode != OpCodes.Pop ||
                codes[copyResult].labels.Count != 0 || codes[copyResult].blocks.Count != 0)
            {
                throw new NotSupportedException("Native bitmap brush image completion changed.");
            }

            bitmapImageSource = image;
            var result = generator.DeclareLocal(typeof(Result));
            RewriteBitmapVideo(codes, video, videoAllocation, bitmap, disposer, result, generator);
            RewriteStandardCompletion(codes, codes.IndexOf(imageCopy) + 1, codes.IndexOf(imageCopy) + 2,
                bitmap, disposer, result);
            RewriteSourceReturn(codes, image);
            RewriteSourceReturn(codes, video);
            codes.InsertRange(codes.IndexOf(imageAllocation),
                [new(OpCodes.Ldarg_0), new(OpCodes.Ldfld, image), new(OpCodes.Ldarg_0), new(OpCodes.Ldfld, graphics),
                 new(OpCodes.Ldarg_0)]);
            imageAllocation.operand = Method(nameof(PrepareBitmap));
            imageCopy.opcode = OpCodes.Call;
            imageCopy.operand = Method(nameof(CopyStandardBitmap));
            codes.InsertRange(codes.IndexOf(refreshSource) + 1, [new(OpCodes.Ldarg_0), new(OpCodes.Call, Method(nameof(RefreshBitmap)))]);
            return codes;
        }

        private static void RewriteSourceReturn(List<CodeInstruction> codes, FieldInfo field)
        {
            var returns = codes.Select((code, index) => (code, index)).Where(site => site.index > 0 &&
                site.code.operand is MethodInfo method && method.DeclaringType == typeof(DisposeCollector)
                && method.Name == nameof(DisposeCollector.RemoveAndDispose) && method.IsGenericMethod
                && method.GetGenericArguments().Single() == field.FieldType
                && codes[site.index - 1].opcode == OpCodes.Ldflda && Equals(codes[site.index - 1].operand, field)).ToArray();
            if (returns is not [var site] || site.code.labels.Count != 0 || site.code.blocks.Count != 0)
            {
                throw new NotSupportedException("Native bitmap brush source disposal boundary changed.");
            }

            codes.Insert(site.index, new(OpCodes.Ldarg_0));
            site.code.opcode = OpCodes.Call;
            site.code.operand = Method(nameof(ReturnReplacedSource)).MakeGenericMethod(field.FieldType);
        }

        private static void ReturnReplacedSource<T>(DisposeCollector disposer, ref T? source, IBrushSource owner)
            where T : class, IDisposable
        {
            BrushCompositionConnection? connection;
            lock (bindingGate)
            {
                connection = active;
            }

            if (connection is not null && connection.bitmapSelections.TryGetValue(owner, out var selection))
            {
                try
                {
                    selection.ReturnReaderFor(source);
                }
                catch (Exception readerFailure)
                {
                    try
                    {
                        disposer.RemoveAndDispose(ref source);
                    }
                    catch (Exception sourceFailure) { throw new AggregateException(readerFailure, sourceFailure); }
                    throw;
                }
            }
            disposer.RemoveAndDispose(ref source);
        }

        private static void RewriteBitmapVideo(List<CodeInstruction> codes, FieldInfo video, CodeInstruction videoAllocation,
            FieldInfo bitmap, FieldInfo disposer, LocalBuilder result, ILGenerator generator)
        {
            var update = typeof(IVideoFileSource).GetMethod(nameof(IVideoFileSource.Update), [typeof(TimeSpan)])!;
            var getOutput = typeof(IVideoFileSource).GetProperty(nameof(IVideoFileSource.Output))!.GetMethod!;
            var endDraw = typeof(ID2D1RenderTarget).GetMethod(nameof(ID2D1RenderTarget.EndDraw), Type.EmptyTypes)!;
            var setTarget = typeof(ID2D1DeviceContext).GetProperty(nameof(ID2D1DeviceContext.Target))!.SetMethod!;
            var collect = typeof(DisposeCollector).GetMethod(nameof(DisposeCollector.Collect), [typeof(IDisposable)])!;
            var allocation = codes.IndexOf(videoAllocation);
            var updates = codes.Select((code, index) => (code, index)).Where(site => site.code.Calls(update)).ToArray();
            var ends = codes.Select((code, index) => (code, index)).Where(site => site.code.Calls(endDraw)).ToArray();
            if (updates is not [var videoUpdate] || ends is not [var end] || videoUpdate.index + 5 >= allocation
                || !codes[videoUpdate.index + 3].LoadsField(video) || !codes[videoUpdate.index + 4].Calls(getOutput)
                || end.index <= allocation + 6 || end.index + 5 >= codes.Count
                || !codes[allocation + 1].StoresField(bitmap) || !codes[allocation + 6].Calls(collect)
                || codes[end.index + 1].opcode != OpCodes.Pop || codes[end.index + 3].opcode != OpCodes.Ldnull
                || !codes[end.index + 4].Calls(setTarget) || codes[end.index + 5].operand is not Label done
                || codes[end.index + 1].labels.Count != 0 || codes[end.index + 1].blocks.Count != 0
                || codes[end.index + 5].labels.Count != 0 || codes[end.index + 5].blocks.Count != 0
                || (codes[end.index + 5].opcode != OpCodes.Br && codes[end.index + 5].opcode != OpCodes.Br_S)
                || videoUpdate.code.labels.Count != 0 || videoUpdate.code.blocks.Count != 0
                || codes[videoUpdate.index + 1].blocks.Count != 0)
            {
                throw new NotSupportedException("Native bitmap brush video update or capture boundary changed.");
            }

            RewriteStandardCompletion(codes, end.index + 1, end.index + 5, bitmap, disposer, result);
            var ready = generator.DeclareLocal(typeof(ID2D1Bitmap1));
            var stock = generator.DefineLabel();
            codes[videoUpdate.index + 1].labels.Add(stock);
            videoUpdate.code.opcode = OpCodes.Call;
            videoUpdate.code.operand = Method(nameof(UpdateBitmapVideo));
            codes.Insert(videoUpdate.index, new(OpCodes.Ldarg_0));
            // 標準経路のキャプチャーと同様に、ビットマップ欄と破棄処理へ所有付きのネイティブ参照を渡す。
            // ブラシの中央揃えと拡張モードは引き続きネイティブ側が処理する。
            codes.InsertRange(videoUpdate.index + 2,
            [
                new(OpCodes.Stloc, ready), new(OpCodes.Ldloc, ready), new(OpCodes.Brfalse, stock),
                new(OpCodes.Ldarg_0), new(OpCodes.Ldloc, ready), new(OpCodes.Stfld, bitmap),
                new(OpCodes.Ldarg_0), new(OpCodes.Ldfld, disposer), new(OpCodes.Ldloc, ready), new(OpCodes.Callvirt, collect),
                new(OpCodes.Br, done)
            ]);
        }

        private static void RewriteStandardCompletion(List<CodeInstruction> codes, int resultIndex, int insertion,
            FieldInfo bitmap, FieldInfo disposer, LocalBuilder result)
        {
            codes[resultIndex].opcode = OpCodes.Stloc;
            codes[resultIndex].operand = result;
            codes.InsertRange(insertion,
            [
                new(OpCodes.Ldloc, result), new(OpCodes.Ldarg_0), new(OpCodes.Ldfld, disposer),
                new(OpCodes.Ldarg_0), new(OpCodes.Ldflda, bitmap), new(OpCodes.Ldarg_0),
                new(OpCodes.Call, Method(nameof(CompleteStandardBitmap)))
            ]);
        }

        private static void CompleteStandardBitmap(Result result, DisposeCollector disposer, ref ID2D1Bitmap? bitmap, IBrushSource owner)
        {
            if (activeBitmapBrush is { } current && ReferenceEquals(current.Owner, owner))
            {
                current.CompleteStandard(result, disposer, ref bitmap);
            }
        }

        private static ID2D1Bitmap1? UpdateBitmapVideo(IVideoFileSource source, TimeSpan position, IBrushSource owner)
        {
            if (activeBitmapBrush is { } current && ReferenceEquals(current.Owner, owner))
            {
                return current.UpdateVideo(source, position);
            }

            source.Update(position);
            return null;
        }

        private static FieldInfo RequireField(Type owner, string name, Type expected)
        {
            var field = owner.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
            return field?.FieldType == expected ? field
                : throw new NotSupportedException("Native bitmap brush field changed: " + name);
        }

        private static bool RefreshBitmap(IVideoFileSource? video, IBrushSource owner)
            => video is not null || (activeBitmapBrush is { } current && ReferenceEquals(current.Owner, owner) && current.NeedsRefresh);

        private static ID2D1Bitmap1 PrepareBitmap(ID2D1DeviceContext context, int width, int height, BitmapOptions options,
            Format format, int bytesPerPixel, IImageFileSource source, IGraphicsDevicesAndContext graphics, IBrushSource owner)
            => (activeBitmapBrush is { } current && ReferenceEquals(current.Owner, owner)
                    ? current.Prepare(source, graphics, width, height) : null)
                ?? context.CreateEmptyBitmap(width, height, options, format, bytesPerPixel);

        private static Result CopyStandardBitmap(ID2D1Bitmap destination, ID2D1Bitmap source)
            => ReferenceEquals(activeBitmapBrush?.Current?.Bitmap, destination) ? Result.Ok : destination.CopyFromBitmap(source);
    }
}
