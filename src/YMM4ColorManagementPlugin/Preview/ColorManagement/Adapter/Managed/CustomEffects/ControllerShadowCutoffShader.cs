using YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.Rendering;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using Vortice;
using Vortice.D3DCompiler;
using Vortice.Direct2D1;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;

namespace YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.CustomEffects
{
    /// <summary>コントローラーの影専用にアルファの微小値を近似処理します。</summary>
    internal sealed class ControllerShadowCutoffShader : D2D1CustomShaderEffectBase
    {
        internal const float Epsilon = 1f / 65536f;
        private static readonly byte[] ShaderBytes = Compile();

        [CustomEffect(1, null, null, null, null)]
        private sealed class EffectImpl : D2D1CustomShaderEffectImplBase<EffectImpl>
        {
            public EffectImpl() : base(ShaderBytes) { }
            protected override void UpdateConstants()
            {
            }
            public override void MapInputRectsToOutputRect(RawRect[] inputs, RawRect[] opaque,
                out RawRect output, out RawRect outputOpaque)
            {
                output = inputs[0];
                outputOpaque = default;
            }
            // 画素ごとの処理なので、4096 を超える有限の境界も含めて入力座標をそのまま使う。
            public override RawRect MapInvalidRect(int inputIndex, RawRect invalidInputRect) => invalidInputRect;
            public override void MapOutputRectToInputRects(RawRect output, RawRect[] inputs) => inputs[0] = output;
        }

        internal ControllerShadowCutoffShader(IGraphicsDevicesAndContext devices) : base(Create<EffectImpl>(devices)) { }

        private static byte[] Compile()
        {
            const string source = ControllerShadowShaderSource.Cutoff;
            using var blob = Compiler.Compile(source, "main", "ControllerShadowCutoff.hlsl", "ps_5_0");
            return blob.AsBytes();
        }
    }

    /// <summary>コントローラーの最後の合成を、ネイティブのアルファ正規化を通さずに行います。</summary>
    internal sealed class ControllerShadowMultiplyShader : D2D1CustomShaderEffectBase
    {
        private static readonly byte[] ShaderBytes = Compile();
        [CustomEffect(2, null, null, null, null)]
        private sealed class EffectImpl : D2D1CustomShaderEffectImplBase<EffectImpl>
        {
            public EffectImpl() : base(ShaderBytes) { }
            protected override void UpdateConstants()
            {
            }
            public override void SetDrawInfo(ID2D1DrawInfo drawInfo)
            {
                base.SetDrawInfo(drawInfo);
                // 背景には、すでにバックバッファーに描いたシーンを同じ画素格子で複製したものを使う。
                // 線形補間では、本来重みが 0 の隣接画素にある NaN が結果へ伝わることがある。
                drawInfo.SetInputDescription(1, new InputDescription { Filter = Filter.MinMagMipPoint, LevelOfDetailCount = 1 });
            }
            public override void MapInputRectsToOutputRect(RawRect[] inputs, RawRect[] opaque, out RawRect output, out RawRect outputOpaque)
            {
                output = inputs[1];
                outputOpaque = default;
            }
            // 画素ごとの処理なので、4096 を超える有限の境界も含めて入力座標をそのまま使う。
            public override RawRect MapInvalidRect(int inputIndex, RawRect invalidInputRect) => invalidInputRect;
            public override void MapOutputRectToInputRects(RawRect output, RawRect[] inputs)
            {
                inputs[0] = output;
                inputs[1] = output;
            }
        }
        internal ControllerShadowMultiplyShader(IGraphicsDevicesAndContext devices) : base(Create<EffectImpl>(devices)) { }
        private static byte[] Compile()
        {
            const string source = ControllerShadowShaderSource.Multiply;
            using var blob = Compiler.Compile(source, "main", "ControllerShadowMultiply.hlsl", "ps_5_0");
            return blob.AsBytes();
        }
    }
}
