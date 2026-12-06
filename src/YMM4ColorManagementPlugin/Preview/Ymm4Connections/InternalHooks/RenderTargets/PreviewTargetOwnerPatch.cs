using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Preview;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Vortice.Direct2D1;
using Vortice.DXGI;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Preview.Ymm4Connections.InternalHooks.RenderTargets
{
    /// <summary>
    /// ネイティブの表示先を作成・変更する箇所にフックを適用します。
    /// 準備済みの所有者が提示用の記述子を渡し、フックの解除も担当します。
    /// </summary>
    internal static class PreviewTargetOwnerPatch
    {
        private static readonly MethodInfo ConstructorFormatResolver =
            AccessTools.Method(typeof(PreviewTargetOwnerPatch), nameof(ResolveConstructorFormat));
        private static readonly MethodInfo ResizeFormatResolver =
            AccessTools.Method(typeof(PreviewTargetOwnerPatch), nameof(ResolveResizeFormat));
        private static readonly FieldInfo? BackBufferPropertiesField =
            AccessTools.Field("YukkuriMovieMaker.Player.TimelineVideoPlayerRenderTargetResources:backBufferProp");
        private static readonly PropertyInfo? SwapChainProperty =
            AccessTools.Property("YukkuriMovieMaker.Player.TimelineVideoPlayerRenderTargetResources:SwapChain");
        private static readonly PropertyInfo? BackBufferProperty =
            AccessTools.Property("YukkuriMovieMaker.Player.TimelineVideoPlayerRenderTargetResources:BackBuffer");
        private static long targetGeneration;
        private static readonly PreviewTargetRequest StockRequest = new()
        {
            PixelFormat = PixelFormat.Bgra8Unorm,
            AlphaMode = YMM4ColorManagementPlugin.PluginApi.Frames.AlphaMode.Premultiplied,
            ColorSpace = PreviewTargetColorSpace.Srgb,
            RequestRevision = 0,
            DeliveryAllowed = false,
            Reason = "host-restores-standard-target",
        };

        // 管理側のコールバックを排出してから、ネイティブの映像所有スレッドで呼び出す。
        // Resize が途中で失敗した場合に備え、保存済みの記述子と実際の描画先を照合する。
        internal static bool ConfirmStockTarget(object target)
        {
            if (SwapChainProperty?.DeclaringType?.IsInstanceOfType(target) != true ||
                SwapChainProperty.GetValue(target) is not IDXGISwapChain1 chain ||
                BackBufferProperty?.GetValue(target) is not ID2D1Bitmap1 bitmap ||
                chain.NativePointer == IntPtr.Zero || bitmap.NativePointer == IntPtr.Zero)
            {
                return false;
            }

            var description = chain.Description1;
            if (description.Format != Format.B8G8R8A8_UNorm || description.Width <= 0 || description.Height <= 0 ||
                bitmap.PixelSize.Width != description.Width || bitmap.PixelSize.Height != description.Height ||
                bitmap.PixelFormat.Format != Format.B8G8R8A8_UNorm ||
                bitmap.PixelFormat.AlphaMode != Vortice.DCommon.AlphaMode.Premultiplied)
            {
                return false;
            }

            RestoreStockColorSpace(chain);
            return true;
        }

        // 終了する所有者は通常の受付を閉じ、旧描画先の完了マーカーを回収してから、映像スレッドでこの処理を呼ぶ。
        // そのためフックされた Resize は標準の条件で実行される。
        // スワップチェーンの所有権は YMM4 が引き続き保持する。
        internal static void RestoreStockTarget(object target)
        {
            if (ConfirmStockTarget(target))
            {
                return;
            }

            if (SwapChainProperty?.DeclaringType?.IsInstanceOfType(target) != true ||
                SwapChainProperty.GetValue(target) is not IDXGISwapChain1 chain || chain.NativePointer == IntPtr.Zero ||
                BackBufferPropertiesField?.GetValue(target) is not BitmapProperties1)
            {
                throw new InvalidOperationException("The native target cannot be restored.");
            }

            var description = chain.Description1;
            if (description.Width <= 0 || description.Height <= 0)
            {
                throw new InvalidOperationException("The native target dimensions are unavailable.");
            }

            var resize = AccessTools.Method(target.GetType(), "Resize", [typeof(int), typeof(int)])
                ?? throw new MissingMethodException(target.GetType().FullName, "Resize");
            if (restoring is not null)
            {
                throw new InvalidOperationException("Nested native target restoration.");
            }

            restoring = target;
            try
            {
                resize.Invoke(target, [description.Width, description.Height]);
            }
            catch (TargetInvocationException error) when (error.InnerException is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException).Throw();
            }
            finally { restoring = null; }
            if (!ConfirmStockTarget(target))
            {
                throw new InvalidOperationException("Native Resize did not restore a stock target.");
            }
        }

        private static void RestoreStockColorSpace(IDXGISwapChain1 chain)
        {
            using var chain3 = chain.QueryInterfaceOrNull<IDXGISwapChain3>();
            // 古いインターフェースには、このプラグインが scRGB の色タグを設定したことがない。
            // 対応インターフェースの既存チェーンを再利用するときは、Resize 後に標準 SDR の色タグを設定する。
            if (chain3 is not null)
            {
                if ((chain3.CheckColorSpaceSupport(ColorSpaceType.RgbFullG22NoneP709) & SwapChainColorSpaceSupportFlags.Present) == 0)
                {
                    throw new NotSupportedException("The stock swap-chain color space is unavailable.");
                }

                chain3.SetColorSpace1(ColorSpaceType.RgbFullG22NoneP709);
            }
        }

        public static IEnumerable<CodeInstruction> ConstructorTranspiler(
            IEnumerable<CodeInstruction> instructions,
            MethodBase __originalMethod) =>
            ReplaceLegacyFormat(
                instructions,
                __originalMethod,
                expectedMatches: 2,
                OpCodes.Ldarg_2,
                ConstructorFormatResolver,
                "constructor");

        public static IEnumerable<CodeInstruction> ResizeTranspiler(
            IEnumerable<CodeInstruction> instructions,
            MethodBase __originalMethod) =>
            ReplaceLegacyFormat(
                instructions,
                __originalMethod,
                expectedMatches: 1,
                OpCodes.Ldarg_0,
                ResizeFormatResolver,
                "resize");

        [ThreadStatic] private static ChangeCall? constructing;
        [ThreadStatic] private static ChangeCall? resizing;
        [ThreadStatic] private static object? restoring;
        private sealed record ChangeCall(NativePreviewTargetConnection Connection, INativePreviewTargetChange Operation,
            nint Window = 0, object? Target = null);
        private sealed record DisposeCall(NativePreviewTargetConnection Connection, IDisposable? Use);

        public static void TargetDisposePrefix(object __instance, bool __0, out object? __state)
        {
            __state = null;
            if (__0 && NativePreviewTargetConnection.Current is { } connection && connection.Contains(__instance))
            {
                __state = new DisposeCall(connection, connection.Callbacks.BeginDispose(__instance));
            }
        }

        public static Exception? TargetDisposeFinalizer(object __instance, object? __state, Exception? __exception)
        {
            if (__state is not DisposeCall call)
            {
                return __exception;
            }

            try
            {
                if (__exception is null)
                {
                    call.Connection.Remove(__instance);
                }

                if (call.Use is not null)
                {
                    call.Connection.Callbacks.EndDispose(__instance, __exception);
                }
            }
            finally { call.Use?.Dispose(); }
            return __exception;
        }

        public static void ConstructorPrefix(IntPtr hwnd, out object? __state)
        {
            __state = null;
            if (constructing is not null)
            {
                throw new InvalidOperationException("Nested native target construction.");
            }

            if (NativePreviewTargetConnection.Current is { } connection && connection.Callbacks.BeginCreate(hwnd) is { } operation)
            {
                __state = constructing = new(connection, operation, Window: hwnd);
            }
        }

        public static void ResizePrefix(object __instance, out object? __state)
        {
            __state = null;
            if (resizing is not null)
            {
                throw new InvalidOperationException("Nested native target resize.");
            }

            if (NativePreviewTargetConnection.Current is { } connection && connection.Contains(__instance)
                && connection.Callbacks.BeginResize(__instance) is { } operation)
            {
                __state = resizing = new(connection, operation, Target: __instance);
            }

            if (BackBufferPropertiesField?.GetValue(__instance) is not BitmapProperties1 properties)
            {
                throw new InvalidOperationException("Preview target bitmap properties are unavailable.");
            }

            properties.PixelFormat = new Vortice.DCommon.PixelFormat(ResolveResizeFormat(__instance),
                Vortice.DCommon.AlphaMode.Premultiplied);
            BackBufferPropertiesField.SetValue(__instance, properties);
        }

        public static void ConstructorPostfix(object __instance, object? __state) => Commit(__instance, __state);
        public static void ResizePostfix(object __instance, object? __state) => Commit(__instance, __state);

        public static Exception? ConstructorFinalizer(object __instance, object? __state, Exception? __exception) =>
            FailNativeChange(__instance, __state, __exception);
        public static Exception? ResizeFinalizer(object __instance, object? __state, Exception? __exception) =>
            FailNativeChange(__instance, __state, __exception);

        public static Format ResolveConstructorFormat(IntPtr hwnd) =>
            ToDxgiFormat(constructing is { } call && call.Window == hwnd
                ? call.Operation.Request.PixelFormat : PixelFormat.Bgra8Unorm);

        public static Format ResolveResizeFormat(object renderTarget) =>
            ToDxgiFormat(ReferenceEquals(restoring, renderTarget) ? StockRequest.PixelFormat
                : resizing is { } call && ReferenceEquals(call.Target, renderTarget)
                    ? call.Operation.Request.PixelFormat : PixelFormat.Bgra8Unorm);

        private static void Commit(object target, object? state)
        {
            if (state is not ChangeCall call || !IsOpen(call))
            {
                return;
            }

            try
            {
                call.Connection.Track(target);
                var request = ReferenceEquals(restoring, target) ? StockRequest : call.Operation.Request;
                var actual = ReadActual(target, request);
                Validate(request, actual);
                call.Connection.SetGeneration(target, actual.TargetGeneration);
                call.Operation.Commit(target, actual);
            }
            catch (Exception error)
            {
                call.Operation.Fail(target, error);
            }
            finally { End(call); }
        }

        private static Exception? FailNativeChange(object target, object? state, Exception? error)
        {
            if (error is null || state is not ChangeCall call || !IsOpen(call))
            {
                return error;
            }

            try
            {
                call.Connection.Track(target);
                call.Operation.Fail(target, error);
                return error;
            }
            finally { End(call); }
        }

        private static bool IsOpen(ChangeCall call)
            => ReferenceEquals(constructing, call) || ReferenceEquals(resizing, call);

        private static void End(ChangeCall call)
        {
            if (ReferenceEquals(constructing, call))
            {
                constructing = null;
            }

            if (ReferenceEquals(resizing, call))
            {
                resizing = null;
            }

            call.Operation.Dispose();
        }

        private static void Validate(PreviewTargetRequest request, PreviewTargetActualDescriptor actual)
        {
            if (request.PixelFormat != actual.PixelFormat || request.AlphaMode != actual.AlphaMode ||
                request.ColorSpace != actual.ColorSpace || actual.Width <= 0 || actual.Height <= 0 ||
                request.ColorSpace == PreviewTargetColorSpace.ScRgbLinear && !actual.ColorSpaceTagged)
            {
                throw new InvalidOperationException("Native target does not satisfy the requested display contract.");
            }
        }

        internal static PreviewTargetActualDescriptor ReadActual(
            object renderTarget,
            PreviewTargetRequest requested, long? generation = null)
        {
            if (SwapChainProperty?.GetValue(renderTarget) is not IDXGISwapChain1 swapChain)
            {
                throw new InvalidOperationException("Preview target swap chain is unavailable.");
            }

            var description = swapChain.Description1;
            if (requested.ColorSpace == PreviewTargetColorSpace.Srgb &&
                description.Format == Format.B8G8R8A8_UNorm)
            {
                RestoreStockColorSpace(swapChain);
            }

            var tagged = false;
            if (requested.ColorSpace == PreviewTargetColorSpace.ScRgbLinear
                && description.Format == Format.R16G16B16A16_Float)
            {
                using var swapChain3 = swapChain.QueryInterfaceOrNull<IDXGISwapChain3>();
                if (swapChain3 is not null)
                {
                    var support = swapChain3.CheckColorSpaceSupport(
                        ColorSpaceType.RgbFullG10NoneP709);
                    if ((support & SwapChainColorSpaceSupportFlags.Present) != 0)
                    {
                        swapChain3.SetColorSpace1(ColorSpaceType.RgbFullG10NoneP709);
                        tagged = true;
                    }
                }
            }

            return new PreviewTargetActualDescriptor
            {
                PixelFormat = FromDxgiFormat(description.Format),
                AlphaMode = YMM4ColorManagementPlugin.PluginApi.Frames.AlphaMode.Premultiplied,
                ColorSpace = requested.ColorSpace,
                TargetGeneration = generation ?? Interlocked.Increment(ref targetGeneration),
                Width = description.Width,
                Height = description.Height,
                ColorSpaceTagged = tagged,
                FactoryCurrent = false, // ターゲットを拒否する場合にだけ、診断用に取得する。
                GpuRetirementSupported = CanRetire(renderTarget),
            };
        }

        private static bool CanRetire(object target)
        {
            try
            {
                var bitmap = target.GetType().GetProperty("BackBuffer")?.GetValue(target) as Vortice.Direct2D1.ID2D1Bitmap1;
                if (bitmap is null)
                {
                    return false;
                }

                using var surface = bitmap.Surface;
                using var texture = surface.QueryInterface<Vortice.Direct3D11.ID3D11Texture2D>();
                using var device = texture.Device;
                using var immediate = device.ImmediateContext;
                using var multithread = immediate.QueryInterface<Vortice.Direct3D11.ID3D11Multithread>();
                if (!multithread.GetMultithreadProtected())
                {
                    return false;
                }

                using var query = device.CreateQuery(Vortice.Direct3D11.QueryType.Event);
                return query.NativePointer != 0;
            }
            catch (Exception error) { System.Diagnostics.Trace.WriteLine("Display retirement capability unavailable: " + error.GetType().Name); return false; }
        }
        internal static bool ReadFactoryCurrentForDiagnostics(object renderTarget)
        {
            try
            {
                if (SwapChainProperty?.GetValue(renderTarget) is not IDXGISwapChain1 swapChain)
                {
                    return false;
                }

                using var factory = swapChain.GetParent<IDXGIFactory1>();
                return factory.IsCurrent;
            }
            catch (Exception error)
            {
                System.Diagnostics.Debug.WriteLine(error);
                return false;
            }
        }

        private static Format ToDxgiFormat(YMM4ColorManagementPlugin.PluginApi.Frames.PixelFormat format) => format switch
        {
            YMM4ColorManagementPlugin.PluginApi.Frames.PixelFormat.Rgba16Float => Format.R16G16B16A16_Float,
            _ => Format.B8G8R8A8_UNorm,
        };

        private static YMM4ColorManagementPlugin.PluginApi.Frames.PixelFormat FromDxgiFormat(Format format) => format switch
        {
            Format.R16G16B16A16_Float => YMM4ColorManagementPlugin.PluginApi.Frames.PixelFormat.Rgba16Float,
            Format.B8G8R8A8_UNorm => YMM4ColorManagementPlugin.PluginApi.Frames.PixelFormat.Bgra8Unorm,
            _ => throw new NotSupportedException("Unsupported native display target format."),
        };

        private static IEnumerable<CodeInstruction> ReplaceLegacyFormat(
            IEnumerable<CodeInstruction> instructions,
            MethodBase originalMethod,
            int expectedMatches,
            OpCode loadContext,
            MethodInfo resolver,
            string stage)
        {
            var result = instructions.Select(x => new CodeInstruction(x)).ToList();
            var matches = PreviewNativeTargetContract.Require(originalMethod, result);
            if (matches.Count != expectedMatches)
            {
                throw new InvalidOperationException(
                    $"Preview target {stage} IL shape changed (matches={matches.Count}, expected={expectedMatches}).");
            }
            foreach (var index in matches.Reverse())
            {
                var original = result[index];
                var load = new CodeInstruction(loadContext);
                load.labels.AddRange(original.labels);
                load.blocks.AddRange(original.blocks);
                result[index] = load;
                result.Insert(index + 1, new CodeInstruction(OpCodes.Call, resolver));
            }
            return result;
        }

    }
}
