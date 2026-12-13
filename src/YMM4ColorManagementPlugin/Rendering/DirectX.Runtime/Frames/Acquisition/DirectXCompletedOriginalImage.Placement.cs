using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using System.Numerics;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Retirement;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Acquisition
{
    internal sealed partial class DirectXCompletedOriginalImage
    {
        private sealed record PlacementColor(double White, EffectColorDescription Actual, RgbColorDescription Frozen);
        internal static long PlacementColorResolutionsForTests, PlacementColorReusesForTests;

        internal EffectColorDescription DescribePlacement(double white) => ResolvePlacementColor(white).Actual;

        private PlacementColor ResolvePlacementColor(double white)
        {
            var source = Current;
            lock (source.Gate)
            {
                if (source.ColorPlacement is { } cached && cached.White == white)
                {
                    Interlocked.Increment(ref PlacementColorReusesForTests);
                    return cached;
                }
                var actual = SourceRgbDescriptionResolver.BindPlacement(Description, white);
                var frozen = RgbFrameDescriptionResolver.Freeze(SourceRgbDescriptionResolver.View(Description),
                    actual.Encoding, actual.Pixels, actual.RgbSemantics!);
                Interlocked.Increment(ref PlacementColorResolutionsForTests);
                return source.ColorPlacement = new(white, actual, frozen);
            }
        }

        internal static Action<string, IDisposable?>? BeforePlacementForTests;
        private static void QuarantinePlacement(ID2D1Image image, List<Exception> errors)
        {
            if (image.NativePointer != 0)
            {
                try
                {
                    NativeResourceIsolation.Retain([image]);
                }
                catch (Exception error) { errors.Add(error); }
            }
        }
        private static ID2D1Image RecordPlacement(Storage source, ID2D1DeviceContext context, ID2D1Bitmap1 bitmap, int x, int y)
        {
            ID2D1CommandList? next = null;
            ID2D1Image? target = null;
            var captured = false;
            var begun = false;
            var errors = new List<Exception>();
            try
            {
                next = context.CreateCommandList();
                BeforePlacementForTests?.Invoke("before-target", next);
                target = context.Target;
                captured = true;
                BeforePlacementForTests?.Invoke("target-acquired", target);
                context.Target = next;
                context.BeginDraw();
                begun = true;
                context.DrawImage(bitmap, new Vector2(x, y));
                var end = context.EndDraw();
                begun = false;
                end.CheckError();
                context.Target = null;
                next.Close().CheckError();
            }
            catch (Exception error) { errors.Add(error); }
            finally
            {
                if (begun)
                {
                    try
                    {
                        context.EndDraw().CheckError();
                    }
                    catch (Exception error) { errors.Add(error); }
                }

                if (captured)
                {
                    try
                    {
                        BeforePlacementForTests?.Invoke("before-restore", next);
                        context.Target = target;
                    }
                    catch (Exception error) { errors.Add(error); }
                }

                if (target is not null)
                {
                    try
                    {
                        BeforePlacementForTests?.Invoke("target-return", target);
                        target.Dispose();
                    }
                    catch (Exception error) { errors.Add(error); QuarantinePlacement(target, errors); }
                }
            }
            if (errors.Count == 0)
            {
                return next!;
            }

            source.Memory.Token.Isolate();
            if (next is not null)
            {
                try
                {
                    BeforePlacementForTests?.Invoke("new-return", next);
                    next.Dispose();
                }
                catch (Exception error) { errors.Add(error); QuarantinePlacement(next, errors); }
            }

            throw new AggregateException("Original placement recording or return failed", errors);
        }
        // 完了済みの面そのものにフレームの評価権限はない。
        // 取り込むたびに現在のルート、コンテキスト、読み取り権限を受け取り、独立したグラフと利用枠を作る。
        internal DirectXTransformOutputLease ImportOriginal(BindingStamp binding,
            DirectXFrameIdentityOwner root, ID2D1DeviceContext rootContext, IFrameUpdateReadAuthority destination,
            IFrameUseFactory uses, EffectColorDescription actual, Action requireCurrent)
        {
            // この利用枠が元画像の資源を保持する。
            // コールバックが配置を生成している間にキャッシュや変換器が閉じても、元画像は有効。
            using var completed = Retain();
            var source = completed.Current;
            {
                void Check()
                {
                    requireCurrent();
                    if (source.Memory.Token.Isolated || !destination.IsCurrent || destination.Context != root.Stamp || completed.Context != source.Identity.Stamp
                        || source.Identity.NativeD2dDeviceIdentity != root.NativeD2dDeviceIdentity || !source.Identity.IsCurrent(source.Context)
                        || destination.Frame.Domain is not (ExecutionDomain.Preview or ExecutionDomain.Export))
                    {
                        throw new InvalidOperationException("original-image-placement-authority-changed");
                    }

                    root.RequireHealthyDevice(rootContext);
                }
                Check();
                var placementColor = completed.ResolvePlacementColor(actual.Pixels.ReferenceWhite);
                var expected = placementColor.Actual;
                if (!expected.Encoding.Equals(actual.Encoding) || expected.Pixels != actual.Pixels || expected.RgbSemantics != actual.RgbSemantics)
                {
                    throw new ArgumentException("original-image-placement-color-mismatch");
                }

                var x = (int)(-completed.Width / 2f);
                var y = (int)(-completed.Height / 2f);
                ID2D1Image graph;
                lock (source.Gate)
                {
                    Check();
                    if (source.Placement is null || !ReferenceEquals(source.PlacementOwner, root) || source.PlacementContext != destination.Context)
                    {
                        // 先に作った出力が使っている可能性がある配置は変更しない。
                        // SDK の ImageSource と同じ記録境界を使う。
                        // アフィン変換で平行移動を記録すると、標準の DrawImage コマンドリストによる配置と
                        // サブピクセルや拡大縮小のサンプリング結果が変わる。
                        var next = RecordPlacement(source, rootContext, completed.BorrowBitmap(), x, y);
                        var previous = source.Placement;
                        source.Placement = next;
                        source.PlacementOwner = root;
                        source.PlacementContext = destination.Context;
                        if (previous is not null)
                        {
                            try
                            {
                                BeforePlacementForTests?.Invoke("previous-return", previous);
                                previous.Dispose();
                            }
                            catch (Exception error) { source.Memory.Token.Isolate(); var errors = new List<Exception> { error }; QuarantinePlacement(previous, errors); throw new AggregateException("Original previous placement return failed", errors); }
                        }
                    }
                    graph = source.Placement.QueryInterface<ID2D1Image>();
                }
                using var ownedGraph = graph;
                var bounds = new FrameBounds(x, y, x + completed.Width, y + completed.Height);
                OriginalGraphStorage? storage = new(completed.Retain());
                DirectXTransformOutputLease? result = null;
                try
                {
                    result = DirectXTransformOutputLease.CreateCompletedOriginal(root, rootContext, graph, resource =>
                    {
                        Check();
                        return new ColorFrameInfo(actual.RgbSemantics!, destination.Frame, binding, destination.Context, resource,
                            FrameStage.ProcessedRgb, actual.Pixels, PixelFormat.Rgba32Float, FrameStorageKind.DeferredGraph, DrawPrecision.Float32,
                            null, true, false, false, bounds, bounds, bounds, bounds, new(completed.Width, completed.Height),
                            "native-original-image-placement", pixelEncoding: actual.Encoding,
                            color: placementColor.Frozen)
                        {
                            IccColor = completed.Profile is { } profile
                                ? new(profile, LuminanceDefinition.ReferenceWhite(actual.Semantics.ReferenceWhiteNits))
                                : null
                        };
                    }, uses, completed, storage);
                    storage = null;
                    Check();
                    return result;
                }
                catch { result?.Dispose(); throw; }
                finally { storage?.Dispose(); }
            }
        }
        private sealed class OriginalGraphStorage(DirectXCompletedOriginalImage held) : IDirectXFrameNativeStorage, IDirectXFrameMemoryAccounting
        {
            public void NativeReturnFailed() => held.Allocation.Isolate();
            public void Isolate() => held.Isolate();
            public void Dispose() => held.Dispose();
        }
    }
}
