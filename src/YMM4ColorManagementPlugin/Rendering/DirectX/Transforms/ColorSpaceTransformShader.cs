using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using Vortice;
using Vortice.D3DCompiler;
using Vortice.Direct2D1;

using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Transforms
{
    internal sealed class ColorSpaceTransformShader : D2D1CustomShaderEffectBase
    {
        private static readonly byte[] ShaderBytes = CompileShader();

        [CustomEffect(2, null, null, null, null)]
        private sealed class EffectImpl : D2D1CustomShaderEffectImplBase<EffectImpl>
        {
            private struct Constants
            {
                public float SourceCurve;
                public float DestinationCurve;
                public float SourceGamma;
                public float DestinationGamma;
                public float SourceScale;
                public float DestinationScale;
                public float ToneMapping;
                public float GamutMapping;
                public float M11;
                public float M12;
                public float M13;
                public float M21;
                public float M22;
                public float M23;
                public float M31;
                public float M32;
                public float M33;
                public float P11;
                public float P12;
                public float P13;
                public float P21;
                public float P22;
                public float P23;
                public float P31;
                public float P32;
                public float P33;
                public float MappingPeakScale;
                public float SourceHlgGamma;
                public float DestinationHlgGamma;
                public float FailClosed;
                public float PassThrough;
                public float Padding;
            }

            private Constants constants;

            public EffectImpl() : base(ShaderBytes) { }

            [CustomEffectProperty(PropertyType.Float, 0)]
            public float SourceCurve
            {
                get => constants.SourceCurve; set
                {
                    constants.SourceCurve = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 1)]
            public float DestinationCurve
            {
                get => constants.DestinationCurve; set
                {
                    constants.DestinationCurve = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 2)]
            public float SourceGamma
            {
                get => constants.SourceGamma; set
                {
                    constants.SourceGamma = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 3)]
            public float DestinationGamma
            {
                get => constants.DestinationGamma; set
                {
                    constants.DestinationGamma = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 4)]
            public float SourceScale
            {
                get => constants.SourceScale; set
                {
                    constants.SourceScale = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 5)]
            public float DestinationScale
            {
                get => constants.DestinationScale; set
                {
                    constants.DestinationScale = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 6)]
            public float ToneMapping
            {
                get => constants.ToneMapping; set
                {
                    constants.ToneMapping = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 7)]
            public float GamutMapping
            {
                get => constants.GamutMapping; set
                {
                    constants.GamutMapping = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 8)]
            public float M11
            {
                get => constants.M11; set
                {
                    constants.M11 = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 9)]
            public float M12
            {
                get => constants.M12; set
                {
                    constants.M12 = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 10)]
            public float M13
            {
                get => constants.M13; set
                {
                    constants.M13 = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 11)]
            public float M21
            {
                get => constants.M21; set
                {
                    constants.M21 = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 12)]
            public float M22
            {
                get => constants.M22; set
                {
                    constants.M22 = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 13)]
            public float M23
            {
                get => constants.M23; set
                {
                    constants.M23 = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 14)]
            public float M31
            {
                get => constants.M31; set
                {
                    constants.M31 = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 15)]
            public float M32
            {
                get => constants.M32; set
                {
                    constants.M32 = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 16)]
            public float M33
            {
                get => constants.M33; set
                {
                    constants.M33 = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 17)]
            public float P11
            {
                get => constants.P11; set
                {
                    constants.P11 = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 18)]
            public float P12
            {
                get => constants.P12; set
                {
                    constants.P12 = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 19)]
            public float P13
            {
                get => constants.P13; set
                {
                    constants.P13 = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 20)]
            public float P21
            {
                get => constants.P21; set
                {
                    constants.P21 = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 21)]
            public float P22
            {
                get => constants.P22; set
                {
                    constants.P22 = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 22)]
            public float P23
            {
                get => constants.P23; set
                {
                    constants.P23 = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 23)]
            public float P31
            {
                get => constants.P31; set
                {
                    constants.P31 = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 24)]
            public float P32
            {
                get => constants.P32; set
                {
                    constants.P32 = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 25)]
            public float P33
            {
                get => constants.P33; set
                {
                    constants.P33 = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 26)]
            public float MappingPeakScale
            {
                get => constants.MappingPeakScale; set
                {
                    constants.MappingPeakScale = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 27)]
            public float SourceHlgGamma
            {
                get => constants.SourceHlgGamma; set
                {
                    constants.SourceHlgGamma = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 28)]
            public float DestinationHlgGamma
            {
                get => constants.DestinationHlgGamma; set
                {
                    constants.DestinationHlgGamma = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 29)]
            public float FailClosed
            {
                get => constants.FailClosed; set
                {
                    constants.FailClosed = value;
                    constants.Padding = 0;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 30)]
            public float PassThrough
            {
                get => constants.PassThrough; set
                {
                    constants.PassThrough = value;
                    constants.Padding = 0;
                    UpdateConstants();
                }
            }

            protected override void UpdateConstants() => drawInformation?.SetPixelShaderConstantBuffer(in constants);

            public override void MapInputRectsToOutputRect(RawRect[] inputRects, RawRect[] inputOpaqueSubRects, out RawRect outputRect, out RawRect outputOpaqueSubRect)
            {
                outputRect = constants.PassThrough > 1.5f ? inputRects[1] : inputRects[0];
                outputOpaqueSubRect = constants.PassThrough > 1.5f
                    ? inputOpaqueSubRects[1]
                    : inputOpaqueSubRects[0];
            }

            // 画素単位の演算は入力の座標系を維持する。4096 を超える有限の描画範囲もそのまま使う。
            public override RawRect MapInvalidRect(int inputIndex, RawRect invalidInputRect) => invalidInputRect;
            public override void MapOutputRectToInputRects(RawRect outputRect, RawRect[] inputRects)
            {
                inputRects[0] = outputRect;
                inputRects[1] = outputRect;
            }
        }

        public ColorSpaceTransformShader(IGraphicsDevicesAndContext devices)
            : base(Create<EffectImpl>(devices))
        {
            for (var index = 0; index <= 30; index++)
            {
                SetValue(index, 0f);
            }

            foreach (var index in new[] { 2, 3, 4, 5, 8, 12, 16, 17, 21, 25, 26 })
            {
                SetValue(index, 1f);
            }

            SetValue(27, 1.2f);
            SetValue(28, 1.2f);
        }

        internal void RequireFloat32(IGraphicsDevicesAndContext graphics)
        {
            if (!graphics.DeviceContext.IsBufferPrecisionSupported(BufferPrecision.PerChannel32Float))
            {
                throw new NotSupportedException("The shared effect transform requires FP32.");
            }

            SetValue((int)Property.Precision, BufferPrecision.PerChannel32Float);
        }

        internal void Configure(AnalyticTransformParameters parameters)
        {
            var values = AnalyticTransformConstants.Create(parameters);
            for (var index = 0; index <= 30; index++)
            {
                SetValue(index, values[index]);
            }
        }

        public void SetFailClosed(bool value) => SetValue(29, value ? 1f : 0f);

        public void SetPassThrough(bool value) => SetValue(30, value ? 1f : 0f);

        public void SetPassThroughInput(int inputIndex) => SetValue(
            30,
            inputIndex switch
            {
                0 => 1f,
                1 => 2f,
                _ => 0f,
            });

        private static byte[] CompileShader()
        {
            using var blob = Compiler.Compile(AnalyticTransformShaderSource.Source, "main", "YMM4Hdr.ColorSpaceTransformShader.hlsl", "ps_5_0");
            return blob.AsBytes();
        }
    }

}
