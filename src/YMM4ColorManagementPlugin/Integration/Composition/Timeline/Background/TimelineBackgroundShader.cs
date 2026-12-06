using YMM4ColorManagementPlugin.ColorModel.Compilation.Scalar;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using YMM4ColorManagementPlugin.ColorPipeline.Input.Placement;
using YMM4ColorManagementPlugin.PluginApi;
using System.Numerics;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorPipeline.Projects;
using YMM4ColorManagementPlugin.PluginApi.Color;
using Vortice;
using Vortice.D3DCompiler;
using Vortice.Direct2D1;
using Vortice.Mathematics;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;

namespace YMM4ColorManagementPlugin.Integration.Composition.Timeline.Background
{
    // 不変の背景マテリアルは、標準のネイティブブラシと描画コマンドのグラフが保持する。
    // 描画範囲の被覆と合成は、中核が呼び出す既存の FillRectangle が担当する。
    internal sealed class TimelineBackgroundShader : D2D1CustomShaderEffectBase
    {
        private static readonly byte[] ShaderBytes = Compile();
        private static readonly ColorEncodingPlanCache backgroundPlans = new();

        [CustomEffect(0, null, null, null, null)]
        private sealed class EffectImpl : D2D1CustomShaderEffectImplBase<EffectImpl>
        {
            private struct Constants
            {
                public Vector4 Color, Parameters;
            }
            private Constants constants;
            public EffectImpl() : base(ShaderBytes) { }
            [CustomEffectProperty(PropertyType.Vector4, 0)]
            public Vector4 Color
            {
                get => constants.Color;
                set
                {
                    constants.Color = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Vector4, 1)]
            public Vector4 Parameters
            {
                get => constants.Parameters;
                set
                {
                    constants.Parameters = value;
                    UpdateConstants();
                }
            }
            protected override void UpdateConstants() => drawInformation?.SetPixelShaderConstantBuffer(in constants);
            public override void MapInputRectsToOutputRect(RawRect[] inputs, RawRect[] opaque,
                out RawRect output, out RawRect outputOpaque)
            {
                output = new(0, 0, 1, 1);
                outputOpaque = constants.Color.W == 1 ? output : default;
            }
            public override void MapOutputRectToInputRects(RawRect output, RawRect[] inputs)
            {
            }
            public override void SetDrawInfo(ID2D1DrawInfo info)
            {
                base.SetDrawInfo(info);
                // 標準の矩形描画で被覆率を適用する前に、追加の Half への丸めを入れない。
                info.SetOutputBuffer(BufferPrecision.PerChannel32Float, ChannelDepth.Four);
            }
        }

        internal TimelineBackgroundShader(IGraphicsDevicesAndContext graphics, Color4 color,
            string profile, double whiteNits)
            : this(graphics, FixedMaterial(color, profile, whiteNits)) { }

        internal TimelineBackgroundShader(IGraphicsDevicesAndContext graphics, Color4 color,
            ProjectColorSettings settings, ProjectColorDefinitionSnapshot definitions)
            : this(graphics, ResolveMaterial(color, settings, definitions)) { }

        private TimelineBackgroundShader(IGraphicsDevicesAndContext graphics, (Vector4 Color, Vector4 Parameters) material)
            : base(Create<EffectImpl>(graphics))
        {
            try
            {
                if (!graphics.DeviceContext.IsBufferPrecisionSupported(BufferPrecision.PerChannel32Float))
                {
                    throw new NotSupportedException("Background material requires FP32 before rectangle coverage.");
                }

                SetValue((int)Property.Precision, BufferPrecision.PerChannel32Float);
                SetValue(0, material.Color);
                SetValue(1, material.Parameters);
            }
            catch (Exception failure)
            {
                try
                {
                    Dispose();
                }
                catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
                throw;
            }
        }

        private static (Vector4, Vector4) FixedMaterial(Color4 color, string profile, double whiteNits)
        {
            ValidateInput(color, whiteNits);
            return CreateFixedMaterial(color, profile, whiteNits);
        }

        private static (Vector4, Vector4) CreateFixedMaterial(Color4 color, string profile, double whiteNits)
        {
            var index = ProfileIndex(profile);
            return (new(color.R, color.G, color.B, color.A), new(index < 3 ? (float)(whiteNits / 100) : 1, index, 0, 0));
        }

        private static (Vector4, Vector4) ResolveMaterial(Color4 color, ProjectColorSettings settings, ProjectColorDefinitionSnapshot definitions)
        {
            var whiteNits = settings.DefaultSdrWhiteNits;
            ValidateInput(color, whiteNits);
            var background = settings.Background;
            if (background.ColorSpaceMode == ProjectBackgroundColorSettings.Explicit && background.Color.Parameters is null &&
                background.ExplicitEncodingId is "bt709-d65-srgb" or "bt709-d65-bt709" or "bt2020-d65-bt709" or "bt2020-d65-hlg" or "bt2020-d65-pq")
            {
                return CreateFixedMaterial(color, settings.BackgroundProfile, whiteNits);
            }

            if (color.A == 0)
            {
                return (Vector4.Zero, new(1, -1, 0, 0));
            }

            // GPU 用のマテリアルを作る前に、単色ブラシの色を確定する。
            ColorEncodingPlan plan;
            lock (backgroundPlans)
            {
                plan = background.Resolve(settings, definitions, backgroundPlans);
            }

            return (ResolveSolidColor(plan, color), new(1, -1, 0, 0));
        }

        private static Vector4 ResolveSolidColor(ColorEncodingPlan plan, Color4 color)
        {
            var transfer = plan.Transfer;
            if (transfer.RejectOutsideDomain &&
                (!InDomain(color.R) || !InDomain(color.G) || !InDomain(color.B)))
            {
                throw new NotSupportedException("Background RGB is outside the timeline color space domain.");
            }

            var rgb = new Vector3(Decode(transfer.Red, color.R), Decode(transfer.Green, color.G), Decode(transfer.Blue, color.B));
            if (transfer.Hlg is { } hlg)
            {
                var luma = Vector3.Dot(new(hlg.RedLuma, hlg.GreenLuma, hlg.BlueLuma), Vector3.Abs(rgb));
                rgb = luma == 0 ? Vector3.Zero : rgb * (hlg.PeakNits / 100 * MathF.Pow(luma, hlg.SystemGamma - 1));
            }
            else
            {
                rgb *= plan.ScaleTo100Nits;
            }

            var m = plan.RgbToCanonical.Values;
            var canonical = new Vector3(
                Vector3.Dot(new(m[0], m[1], m[2]), rgb),
                Vector3.Dot(new(m[3], m[4], m[5]), rgb),
                Vector3.Dot(new(m[6], m[7], m[8]), rgb));
            return new(canonical * color.A, color.A);

            bool InDomain(float value) => value >= transfer.DomainMinimum && value <= transfer.DomainMaximum;
        }

        private static float Decode(ChannelCurvePlan curve, float value)
        {
            if (curve.Kind == ChannelCurveKind.Identity)
            {
                return value;
            }

            if (curve.Kind != ChannelCurveKind.ScalarAst || curve.DecodeAst is null)
            {
                throw new NotSupportedException("Background transfer requires a scalar curve.");
            }

            ScalarNode Substitute(ScalarAstNode node) => node.Op == "x" ? new("constant", false, value)
                : new(node.Op, node.Boolean, node.Number, node.Children.Select(Substitute).ToArray());
            var folded = ScalarConstantFolder.Fold(Substitute(curve.DecodeAst));
            if (folded.Op != "constant" || !float.IsFinite((float)folded.Number))
            {
                throw new NotSupportedException("Background color is not representable.");
            }

            return (float)folded.Number;
        }

        private static void ValidateInput(Color4 color, double whiteNits)
        {
            if (!double.IsFinite(whiteNits) || whiteNits is < 1 or > 1000
                || !Valid(color.R) || !Valid(color.G) || !Valid(color.B) || !Valid(color.A))
            {
                throw new ArgumentOutOfRangeException(nameof(color), "Invalid background input contract.");
            }
        }
        private static bool Valid(float value) => float.IsFinite(value) && value is >= 0 and <= 1;
        private static int ProfileIndex(string profile) => profile switch
        {
            "srgb" => 0,
            "sdr-bt709" => 1,
            "sdr-bt2020" => 2,
            "hdr-bt2100-pq" => 3,
            "hdr-bt2100-hlg" => 4,
            _ => throw new ArgumentOutOfRangeException(nameof(profile)),
        };

        internal static void Fill(IGraphicsDevicesAndContext graphics, RawRectF rectangle, Color4 color,
            ProjectColorSettings settings, ProjectColorDefinitionSnapshot definitions)
        {
            using var shader = new TimelineBackgroundShader(graphics, color, settings, definitions);
            using var image = shader.Output;
            using var brush = graphics.DeviceContext.CreateImageBrush(image, new ImageBrushProperties
            {
                SourceRectangle = new(0, 0, 1, 1),
                ExtendModeX = ExtendMode.Clamp,
                ExtendModeY = ExtendMode.Clamp,
                InterpolationMode = InterpolationMode.NearestNeighbor,
            });
            graphics.DeviceContext.FillRectangle(rectangle, brush);
        }

        private static byte[] Compile()
        {
            using var blob = Compiler.Compile(TimelineBackgroundShaderSource.Create(), "main", "TimelineBackgroundShader.hlsl", "ps_5_0");
            return blob.AsBytes();
        }
    }

}
