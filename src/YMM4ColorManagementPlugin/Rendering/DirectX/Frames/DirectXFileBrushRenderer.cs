using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using SharpGen.Runtime;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.DXGI;
using Vortice.Mathematics;
using YMM4ColorManagementPlugin.ColorModel.Catalog;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorModel.Presets;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Retirement;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Frames
{
    /// <summary>ファイル画像を標準 BitmapBrush が使う不変の FP32 ビットマップにそろえます。</summary>
    internal sealed class DirectXFileBrushRenderer
    {
        private static class StandardColor
        {
            private static readonly ColorDefinitionCatalog Catalog = SharedColorPresetCatalog.GetBuiltIn();
            internal static readonly ColorDefinitionView Definitions = new(Catalog);
            internal static readonly EncodingReference Srgb = Catalog.GetDocument("bt709-d65-srgb").Reference(DefinitionScope.Catalog);
            internal static readonly ResolvedRgbColor LinearBt2020 = ResolvedRgbEncodingPlan.Create(Definitions,
                Catalog.GetDocument("bt2020-d65-linear").Reference(DefinitionScope.Catalog), new(100), 100, 100, requireInverse: true)
                .DescribeResolved(EffectReferenceKind.DisplayReferred);
        }
        private readonly DirectXImageMemoryBudget memory = new();
        private readonly GpuEncodingProgramCache programs = new();
        private readonly ColorEncodingPlanCache standardPlans = new();
        private ColorEncodingPlan? sourcePlan, placedPlan;
        private double sourceWhite;

        internal IRetainedFileRgbBitmap PrepareFanVideo(DirectXFrameIdentityOwner destination, ID2D1DeviceContext parent,
            IGpuRgbRead input, out GpuEncodingProgram drawingEncoder)
        {
            // 図形の補間と被覆は 100 nit 単位の線形 BT.2020 で行う。描画後の色は素材と同じ符号化に戻す。
            var linear = StandardColor.LinearBt2020;
            lock (programs)
            {
                drawingEncoder = programs.Get(linear.Plan, input.Color.Plan, input.Color.Pixels, false, null)
                    ?? throw new NotSupportedException("The fan video drawing encoder is unavailable.");
            }

            return Prepare(destination, parent, input, linear, 100);
        }

        internal IRetainedFileRgbBitmap Prepare(DirectXFrameIdentityOwner destination, ID2D1DeviceContext parent,
            IGpuRgbRead input, ResolvedRgbColor target, double whiteNits)
        {
            var source = input.Color;
            if (source.Pixels.Alpha != YMM4ColorManagementPlugin.PluginApi.Frames.AlphaMode.Premultiplied)
            {
                throw new NotSupportedException("A color-managed file brush requires premultiplied RGB and an absolute drawing target.");
            }

            RequireDrawingTarget(target);

            GpuEncodingProgram? conversion;
            lock (programs)
            {
                var before = Place(source, whiteNits);
                conversion = PrepareConversion(before, source.Semantics.ReferenceKind, target);
                if (conversion is null && input is IRetainableFileRgbRead stable)
                {
                    return stable.RetainBitmap();
                }
            }

            if (input is not IRetainableFileRgbRead retainedSource)
            {
                return Render(destination, parent, input.Image, conversion, null);
            }

            var borrowed = retainedSource.RetainBitmap();
            try
            {
                return Render(destination, parent, borrowed.Bitmap, conversion, () =>
                {
                    var unconfirmed = borrowed;
                    borrowed = null!;
                    unconfirmed.Abandon();
                });
            }
            finally { borrowed?.Dispose(); }
        }

        internal IRetainedFileRgbBitmap? PrepareStandard(DirectXFrameIdentityOwner destination, ID2D1DeviceContext parent,
            ID2D1Bitmap bitmap, ResolvedRgbColor target, double placementWhiteNits)
        {
            var format = bitmap.PixelFormat;
            if (format.Format != Format.B8G8R8A8_UNorm || format.AlphaMode != Vortice.DCommon.AlphaMode.Premultiplied)
            {
                throw new NotSupportedException("The standard file brush did not produce premultiplied BGRA8.");
            }

            var conversion = PrepareStandardConversion(target, placementWhiteNits);
            return conversion is null ? null : Render(destination, parent, bitmap, conversion, null);
        }

        internal GpuEncodingProgram? PrepareStandardConversion(ResolvedRgbColor target, double placementWhiteNits)
        {
            RequireDrawingTarget(target);
            lock (programs)
            {
                // 標準ブラシが作った SDR ラスターの既定色です。素材の符号化や HDR メタデータは再適用しません。
                var before = standardPlans.Compile(StandardColor.Definitions, StandardColor.Srgb, new(placementWhiteNits), requireInverse: false);
                return PrepareConversion(before, EffectReferenceKind.DisplayReferred, target);
            }
        }

        private static void RequireDrawingTarget(ResolvedRgbColor target)
        {
            if (target.Pixels.Alpha != YMM4ColorManagementPlugin.PluginApi.Frames.AlphaMode.Premultiplied ||
                target.Semantics.Luminance != RgbLuminanceState.Absolute)
            {
                throw new NotSupportedException("A color-managed file brush requires premultiplied RGB and an absolute drawing target.");
            }
        }

        private GpuEncodingProgram? PrepareConversion(ColorEncodingPlan source, EffectReferenceKind referenceKind, ResolvedRgbColor target)
            => source.MatchesPreparation(target.Plan) && referenceKind == target.Semantics.ReferenceKind
                ? null
                : programs.Get(source, target.Plan, target.Pixels, false, null)
                    ?? throw new NotSupportedException("The drawing conversion is unavailable.");

        private ColorEncodingPlan Place(ResolvedRgbColor source, double whiteNits)
        {
            var plan = source.Plan;
            if (source.Semantics.Luminance != RgbLuminanceState.RelativeWhite || plan.Parameters.SdrWhiteNits == whiteNits)
            {
                return plan;
            }

            if (ReferenceEquals(sourcePlan, plan) && sourceWhite == whiteNits)
            {
                return placedPlan!;
            }

            // 相対白では伝達関数と原色を保ち、配置白を絶対輝度への倍率に適用する。
            var parameters = plan.Parameters;
            var placed = new ColorEncodingPlan(plan.Encoding,
                new EncodingParameters(whiteNits, parameters.TransferParameters, parameters.SceneUnitNits,
                    parameters.HlgPeakNits, parameters.HlgSystemGamma),
                new Lazy<string>(() => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
                    FormattableString.Invariant($"{plan.PlanIdentity}/file-brush-placement/{whiteNits:R}"))))),
                plan.HasInverse, plan.RgbToCanonical, plan.CanonicalToRgb, (float)(whiteNits / 100), plan.Transfer);
            sourcePlan = plan;
            sourceWhite = whiteNits;
            placedPlan = placed;
            return placed;
        }

        private IRetainedFileRgbBitmap Render(DirectXFrameIdentityOwner destination, ID2D1DeviceContext parent,
            ID2D1Image image, GpuEncodingProgram? conversion, Action? abandonInput)
        {
            destination.RequireHealthyDevice(parent);
            using var device = parent.Device;
            using var context = device.CreateDeviceContext();
            using var identity = new DirectXFrameIdentityOwner(context, destination.MemoryBudget);
            var bounds = context.GetImageLocalBounds(image);
            var geometry = new FrameRasterGeometry(new(0, 0, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top),
                new(0, 0, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top));
            var width = geometry.StorageWidth;
            var height = geometry.StorageHeight;
            var claim = memory.Allocate(checked((long)width * height * 16), 0, source: true, capacity: identity.MemoryBudget);
            ID2D1Bitmap1? bitmap = null;
            DirectXWorkingGraphNode? node = null;
            ID2D1Image? converted = null;
            var submitted = false;
            var complete = false;
            try
            {
                if (conversion is not null)
                {
                    node = DirectXWorkingGraphNode.Create(identity, context, conversion, image);
                    converted = node.RetainImage();
                }
                bitmap = context.CreateBitmap(new SizeI(width, height),
                    new BitmapProperties1(new Vortice.DCommon.PixelFormat(Format.R32G32B32A32_Float, Vortice.DCommon.AlphaMode.Premultiplied),
                        96, 96, BitmapOptions.Target));
                claim.Token.CommitPhysical();
                using var marker = DirectXCompletionMarker.Acquire(identity, context);
                context.Target = bitmap;
                context.BeginDraw();
                submitted = true;
                try
                {
                    context.Clear(new Color4());
                    context.DrawImage(converted ?? image, new Vector2(-bounds.Left, -bounds.Top),
                        InterpolationMode.NearestNeighbor, CompositeMode.SourceCopy);
                }
                finally { context.EndDraw().CheckError(); }
                context.Target = null;
                DirectXFileBitmapRead.WaitForRead(marker, identity.Stamp);
                complete = true;
                var result = new BitmapRetention(bitmap, claim);
                bitmap = null;
                claim = null!;
                return result;
            }
            finally
            {
                try
                {
                    if (submitted && !complete)
                    {
                        claim?.Token.Isolate();
                        node?.Isolate();
                        NativeResourceIsolation.Retain([image.QueryInterface<ID2D1Image>(), bitmap!.QueryInterface<ID2D1Bitmap1>()]);
                        abandonInput?.Invoke();
                    }
                }
                finally
                {
                    try
                    {
                        converted?.Dispose();
                    }
                    finally
                    {
                        try
                        {
                            node?.Dispose();
                        }
                        finally { try { bitmap?.Dispose(); } finally { claim?.Dispose(); } }
                    }
                }
            }
        }

        private sealed class BitmapRetention(ID2D1Bitmap1 bitmap, DirectXImageMemoryBudget.Hold claim) : IRetainedFileRgbBitmap
        {
            public ID2D1Bitmap1 Bitmap { get; } = bitmap;
            public void Dispose()
            {
                try
                {
                    Bitmap.Dispose();
                }
                finally { claim.Dispose(); }
            }
            public void Abandon()
            {
                claim.Token.Isolate();
                try
                {
                    NativeResourceIsolation.Retain([Bitmap.QueryInterface<ID2D1Bitmap1>()]);
                }
                finally { Dispose(); }
            }
        }
    }
}
