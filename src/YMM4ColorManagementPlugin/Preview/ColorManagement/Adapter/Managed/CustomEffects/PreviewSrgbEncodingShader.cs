using YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.Rendering;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using Vortice;
using Vortice.D3DCompiler;
using Vortice.Direct2D1;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;

namespace YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.CustomEffects
{
    internal sealed class PreviewSrgbEncodingShader : D2D1CustomShaderEffectBase
    {
        private static readonly byte[] ShaderBytes = CompileShader();

        [CustomEffect(1, null, null, null, null)]
        private sealed class EffectImpl : D2D1CustomShaderEffectImplBase<EffectImpl>
        {
            private struct Constants
            {
                public float ApplyTransform;
                public float SceneWhiteScale;
                public float Padding1;
                public float Padding2;
            }

            private Constants constants;

            public EffectImpl() : base(ShaderBytes) { }

            [CustomEffectProperty(PropertyType.Float, 0)]
            public float ApplyTransform
            {
                get => constants.ApplyTransform;
                set
                {
                    constants.ApplyTransform = value > 0 ? 1f : 0f;
                    constants.Padding1 = constants.Padding2 = 0;
                    UpdateConstants();
                }
            }

            [CustomEffectProperty(PropertyType.Float, 1)]
            public float SceneWhiteScale
            {
                get => constants.SceneWhiteScale;
                set
                {
                    constants.SceneWhiteScale = value;
                    constants.Padding1 = constants.Padding2 = 0;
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

        public PreviewSrgbEncodingShader(IGraphicsDevicesAndContext devices)
            : base(Create<EffectImpl>(devices))
        {
            ApplyTransform = false;
            SceneWhiteScale = 1f;
        }

        public bool ApplyTransform
        {
            get => GetFloatValue(0) > 0;
            set => SetValue(0, value ? 1f : 0f);
        }

        public float SceneWhiteScale
        {
            get => GetFloatValue(1);
            set => SetValue(1, value);
        }

        private static byte[] CompileShader()
        {
            using var blob = Compiler.Compile(
                PreviewSrgbEncodingShaderSource.Source,
                "main",
                "YMM4Hdr.PreviewSrgbEncodingShader.hlsl",
                "ps_5_0");
            return blob.AsBytes();
        }
    }
}
