using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using YMM4ColorManagementPlugin.Preview.FrameInputs;
using System.Numerics;
using Vortice;
using Vortice.D3DCompiler;
using Vortice.Direct2D1;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YMM4ColorManagementPlugin.ColorModel.Catalog;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorModel.Presets;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Preview.Planning.MonitorIcc;

namespace YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.CustomEffects
{
    internal sealed class WindowsProjectPreviewAppearanceShader : D2D1CustomShaderEffectBase
    {
        private static readonly byte[] ShaderBytes = CompileShader();

        [CustomEffect(1, null, null, null, null)]
        private sealed class EffectImpl : D2D1CustomShaderEffectImplBase<EffectImpl>
        {
            private struct Constants
            {
                public float ApplyTransform;
                public float OutputGamut;
                public float SceneWhiteScale;
                public float Padding;
            }

            private Constants constants;
            public EffectImpl() : base(ShaderBytes) { }

            [CustomEffectProperty(PropertyType.Float, 0)]
            public float ApplyTransform
            {
                get => constants.ApplyTransform;
                set
                {
                    constants.ApplyTransform = value > 0 ? 1 : 0;
                    constants.Padding = 0;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 1)]
            public float OutputGamut
            {
                get => constants.OutputGamut;
                set
                {
                    constants.OutputGamut = value;
                    constants.Padding = 0;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 2)]
            public float SceneWhiteScale
            {
                get => constants.SceneWhiteScale;
                set
                {
                    constants.SceneWhiteScale = value;
                    constants.Padding = 0;
                    UpdateConstants();
                }
            }
            protected override void UpdateConstants() => drawInformation?.SetPixelShaderConstantBuffer(in constants);
            public override void MapInputRectsToOutputRect(RawRect[] inputRects, RawRect[] inputOpaqueSubRects, out RawRect outputRect, out RawRect outputOpaqueSubRect)
            {
                outputRect = inputRects[0];
                outputOpaqueSubRect = inputOpaqueSubRects[0];
            }
            // 画素ごとの処理なので、4096 を超える有限の境界も含めて入力座標をそのまま使う。
            public override RawRect MapInvalidRect(int inputIndex, RawRect invalidInputRect) => invalidInputRect;
            public override void MapOutputRectToInputRects(RawRect outputRect, RawRect[] inputRects) => inputRects[0] = outputRect;
        }

        public WindowsProjectPreviewAppearanceShader(IGraphicsDevicesAndContext devices) : base(Create<EffectImpl>(devices)) { }

        public void Configure(ProjectPreviewAppearancePlan plan)
        {
            SetValue(1, plan.OutputGamut == ProjectPreviewPixelGamut.LinearBt709 ? 0f : 1f);
            SetValue(2, plan.SceneWhiteScale);
            SetValue(0, plan.ApplyPixels ? 1f : 0f);
        }

        private static byte[] CompileShader()
        {
            using var blob = Compiler.Compile(WindowsProjectPreviewAppearanceShaderSource.Source, "main", "YMM4ColorManagementPlugin.WindowsAppearance.hlsl", "ps_5_0");
            return blob.AsBytes();
        }
    }
}
