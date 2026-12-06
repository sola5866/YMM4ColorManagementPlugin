using YMM4ColorManagementPlugin.Preview.FrameInputs;
using YMM4ColorManagementPlugin.PluginApi.Preview;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using Vortice;
using Vortice.D3DCompiler;
using Vortice.Direct2D1;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YMM4ColorManagementPlugin.Preview.Planning.ScRgb;
using YMM4ColorManagementPlugin.Preview.Planning.ToneMapping;

namespace YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.CustomEffects
{
    internal sealed class WindowsManagedPreviewShader : D2D1CustomShaderEffectBase
    {
        private static readonly byte[] ShaderBytes = CompileShader();

        [CustomEffect(1, null, null, null, null)]
        private sealed class EffectImpl : D2D1CustomShaderEffectImplBase<EffectImpl>
        {
            private struct Constants
            {
                public float ApplyTransform;
                public float ProjectOutputGamut;
                public float PreserveExtendedScRgb;
                public float MaxSceneValue;
                public float ScRgbScale;
                public float ClearOutput;
                public float ApplyToneMapping;
                public float InputMaxSceneValue;
                public float SourceBlackPq;
                public float SourcePeakPq;
                public float MinimumLuminance;
                public float MaximumLuminance;
                public float CompressionDelta;
                public float TargetBlackNits;
                public float TargetPeakNits;
                public float DisplayM11;
                public float DisplayM12;
                public float DisplayM13;
                public float DisplayM21;
                public float DisplayM22;
                public float DisplayM23;
                public float DisplayM31;
                public float DisplayM32;
                public float DisplayM33;
                public float SourcePeakNits;
                public float ToneMappingAlgorithm;
                public float DeliveredToneMapped;
                public float Padding2;
                public float ApplyDeliveryTransform;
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
                    UpdateConstants();
                }
            }

            [CustomEffectProperty(PropertyType.Float, 1)]
            public float ProjectOutputGamut
            {
                get => constants.ProjectOutputGamut;
                set
                {
                    constants.ProjectOutputGamut = value;
                    UpdateConstants();
                }
            }

            [CustomEffectProperty(PropertyType.Float, 2)]
            public float PreserveExtendedScRgb
            {
                get => constants.PreserveExtendedScRgb;
                set
                {
                    constants.PreserveExtendedScRgb = value > 0 ? 1f : 0f;
                    UpdateConstants();
                }
            }

            [CustomEffectProperty(PropertyType.Float, 3)]
            public float MaxSceneValue
            {
                get => constants.MaxSceneValue;
                set
                {
                    constants.MaxSceneValue = value;
                    UpdateConstants();
                }
            }

            [CustomEffectProperty(PropertyType.Float, 4)]
            public float ScRgbScale
            {
                get => constants.ScRgbScale;
                set
                {
                    constants.ScRgbScale = value;
                    UpdateConstants();
                }
            }

            [CustomEffectProperty(PropertyType.Float, 5)]
            public float ClearOutput
            {
                get => constants.ClearOutput;
                set
                {
                    constants.ClearOutput = value > 0 ? 1f : 0f;
                    UpdateConstants();
                }
            }

            [CustomEffectProperty(PropertyType.Float, 6)]
            public float ApplyToneMapping
            {
                get => constants.ApplyToneMapping; set
                {
                    constants.ApplyToneMapping = value > 0 ? 1f : 0f;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 7)]
            public float InputMaxSceneValue
            {
                get => constants.InputMaxSceneValue; set
                {
                    constants.InputMaxSceneValue = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 8)]
            public float SourceBlackPq
            {
                get => constants.SourceBlackPq; set
                {
                    constants.SourceBlackPq = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 9)]
            public float SourcePeakPq
            {
                get => constants.SourcePeakPq; set
                {
                    constants.SourcePeakPq = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 10)]
            public float MinimumLuminance
            {
                get => constants.MinimumLuminance; set
                {
                    constants.MinimumLuminance = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 11)]
            public float MaximumLuminance
            {
                get => constants.MaximumLuminance; set
                {
                    constants.MaximumLuminance = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 12)]
            public float CompressionDelta
            {
                get => constants.CompressionDelta; set
                {
                    constants.CompressionDelta = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 13)]
            public float TargetBlackNits
            {
                get => constants.TargetBlackNits; set
                {
                    constants.TargetBlackNits = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 14)]
            public float TargetPeakNits
            {
                get => constants.TargetPeakNits; set
                {
                    constants.TargetPeakNits = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 15)]
            public float DisplayM11
            {
                get => constants.DisplayM11; set
                {
                    constants.DisplayM11 = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 16)]
            public float DisplayM12
            {
                get => constants.DisplayM12; set
                {
                    constants.DisplayM12 = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 17)]
            public float DisplayM13
            {
                get => constants.DisplayM13; set
                {
                    constants.DisplayM13 = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 18)]
            public float DisplayM21
            {
                get => constants.DisplayM21; set
                {
                    constants.DisplayM21 = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 19)]
            public float DisplayM22
            {
                get => constants.DisplayM22; set
                {
                    constants.DisplayM22 = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 20)]
            public float DisplayM23
            {
                get => constants.DisplayM23; set
                {
                    constants.DisplayM23 = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 21)]
            public float DisplayM31
            {
                get => constants.DisplayM31; set
                {
                    constants.DisplayM31 = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 22)]
            public float DisplayM32
            {
                get => constants.DisplayM32; set
                {
                    constants.DisplayM32 = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 23)]
            public float DisplayM33
            {
                get => constants.DisplayM33; set
                {
                    constants.DisplayM33 = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 24)]
            public float SourcePeakNits
            {
                get => constants.SourcePeakNits; set
                {
                    constants.SourcePeakNits = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 25)]
            public float ToneMappingAlgorithm
            {
                get => constants.ToneMappingAlgorithm; set
                {
                    constants.ToneMappingAlgorithm = value;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 26)]
            public float ApplyDeliveryTransform
            {
                get => constants.ApplyDeliveryTransform; set
                {
                    constants.ApplyDeliveryTransform = value > 0 ? 1f : 0f;
                    UpdateConstants();
                }
            }
            [CustomEffectProperty(PropertyType.Float, 27)]
            public float DeliveredToneMapped
            {
                get => constants.DeliveredToneMapped; set
                {
                    constants.DeliveredToneMapped = value;
                    UpdateConstants();
                }
            }

            protected override void UpdateConstants()
            {
                constants.Padding2 = 0;
                drawInformation?.SetPixelShaderConstantBuffer(in constants);
            }

            public override void MapInputRectsToOutputRect(RawRect[] inputRects, RawRect[] inputOpaqueSubRects, out RawRect outputRect, out RawRect outputOpaqueSubRect)
            {
                outputRect = inputRects[0];
                outputOpaqueSubRect = inputOpaqueSubRects[0];
            }

            // 画素ごとの処理なので、4096 を超える有限の境界も含めて入力座標をそのまま使う。
            public override RawRect MapInvalidRect(int inputIndex, RawRect invalidInputRect) => invalidInputRect;
            public override void MapOutputRectToInputRects(RawRect outputRect, RawRect[] inputRects) => inputRects[0] = outputRect;

        }

        // 型付きプロパティを通じてシェーダー定数を書き込むのはこの所有者だけ。
        // ネイティブへの書き込みが成功したときに限り、比較用に定数のビット列を保持する。フレームは保持しない。
        private readonly int[] configuredBits = new int[28];
        private uint configuredMask;
        internal int ConfigurationWritesForTests
        {
            get; private set;
        }
        private void SetConfiguredValue(int index, float value)
        {
            var bits = BitConverter.SingleToInt32Bits(value);
            var mask = 1u << index;
            if ((configuredMask & mask) != 0 && configuredBits[index] == bits)
            {
                return;
            }

            SetValue(index, value);
            configuredBits[index] = bits;
            configuredMask |= mask;
            ConfigurationWritesForTests++;
        }

        public WindowsManagedPreviewShader(IGraphicsDevicesAndContext devices)
            : base(Create<EffectImpl>(devices))
        {
            ApplyTransform = false;
            ProjectOutputGamut = ProjectPreviewPixelGamut.LinearBt709;
            PreserveExtendedScRgb = false;
            MaxSceneValue = 1f;
            ScRgbScale = 1f;
            ClearOutput = false;
            ApplyToneMapping = false;
            InputMaxSceneValue = 1f;
            ApplyDeliveryTransform = true;
        }

        public bool ApplyTransform
        {
            get => GetFloatValue(0) > 0;
            set => SetConfiguredValue(0, value ? 1f : 0f);
        }

        public ProjectPreviewPixelGamut ProjectOutputGamut
        {
            get => GetFloatValue(1) < 0.5f ? ProjectPreviewPixelGamut.LinearBt709 : ProjectPreviewPixelGamut.LinearBt2020;
            set => SetConfiguredValue(1, value == ProjectPreviewPixelGamut.LinearBt709 ? 0f : 1f);
        }

        public bool PreserveExtendedScRgb
        {
            get => GetFloatValue(2) > 0;
            set => SetConfiguredValue(2, value ? 1f : 0f);
        }

        public float MaxSceneValue
        {
            get => GetFloatValue(3);
            set => SetConfiguredValue(3, value);
        }

        public float ScRgbScale
        {
            get => GetFloatValue(4);
            set => SetConfiguredValue(4, value);
        }

        public bool ClearOutput
        {
            get => GetFloatValue(5) > 0;
            set => SetConfiguredValue(5, value ? 1f : 0f);
        }

        public bool ApplyToneMapping
        {
            get => GetFloatValue(6) > 0; set => SetConfiguredValue(6, value ? 1f : 0f);
        }
        public float InputMaxSceneValue
        {
            get => GetFloatValue(7); set => SetConfiguredValue(7, value);
        }
        public float SourceBlackPq
        {
            get => GetFloatValue(8); set => SetConfiguredValue(8, value);
        }
        public float SourcePeakPq
        {
            get => GetFloatValue(9); set => SetConfiguredValue(9, value);
        }
        public float MinimumLuminance
        {
            get => GetFloatValue(10); set => SetConfiguredValue(10, value);
        }
        public float MaximumLuminance
        {
            get => GetFloatValue(11); set => SetConfiguredValue(11, value);
        }
        public float CompressionDelta
        {
            get => GetFloatValue(12); set => SetConfiguredValue(12, value);
        }
        public float TargetBlackNits
        {
            get => GetFloatValue(13); set => SetConfiguredValue(13, value);
        }
        public float TargetPeakNits
        {
            get => GetFloatValue(14); set => SetConfiguredValue(14, value);
        }
        public float DisplayM11
        {
            get => GetFloatValue(15); set => SetConfiguredValue(15, value);
        }
        public float DisplayM12
        {
            get => GetFloatValue(16); set => SetConfiguredValue(16, value);
        }
        public float DisplayM13
        {
            get => GetFloatValue(17); set => SetConfiguredValue(17, value);
        }
        public float DisplayM21
        {
            get => GetFloatValue(18); set => SetConfiguredValue(18, value);
        }
        public float DisplayM22
        {
            get => GetFloatValue(19); set => SetConfiguredValue(19, value);
        }
        public float DisplayM23
        {
            get => GetFloatValue(20); set => SetConfiguredValue(20, value);
        }
        public float DisplayM31
        {
            get => GetFloatValue(21); set => SetConfiguredValue(21, value);
        }
        public float DisplayM32
        {
            get => GetFloatValue(22); set => SetConfiguredValue(22, value);
        }
        public float DisplayM33
        {
            get => GetFloatValue(23); set => SetConfiguredValue(23, value);
        }
        public float SourcePeakNits
        {
            get => GetFloatValue(24); set => SetConfiguredValue(24, value);
        }
        public PreviewToneMappingAlgorithmKind ToneMappingAlgorithm
        {
            get => GetFloatValue(25) switch
            {
                < 0.5f => PreviewToneMappingAlgorithmKind.EquivalentWhiteRgbScale,
                < 1.5f => PreviewToneMappingAlgorithmKind.LuminanceIctcpCompression,
                < 2.5f => PreviewToneMappingAlgorithmKind.Bt2020RgbClip,
                _ => PreviewToneMappingAlgorithmKind.HlgReferenceDisplayAdaptation,
            };
            set => SetConfiguredValue(25, value switch
            {
                PreviewToneMappingAlgorithmKind.EquivalentWhiteRgbScale => 0f,
                PreviewToneMappingAlgorithmKind.LuminanceIctcpCompression => 1f,
                PreviewToneMappingAlgorithmKind.Bt2020RgbClip => 2f,
                PreviewToneMappingAlgorithmKind.HlgReferenceDisplayAdaptation => 3f,
                _ => 0f,
            });
        }

        public bool ApplyDeliveryTransform
        {
            get => GetFloatValue(26) > 0; set => SetConfiguredValue(26, value ? 1f : 0f);
        }
        private bool DeliveredToneMapped
        {
            set => SetConfiguredValue(27, value ? 1f : 0f);
        }

        public void Configure(WindowsManagedPreviewDeliveryPlan plan)
        {
            ArgumentNullException.ThrowIfNull(plan);
            ProjectOutputGamut = plan.ProjectOutputGamut;
            PreserveExtendedScRgb = plan.PreserveExtendedScRgb;
            MaxSceneValue = plan.MaxSceneValue;
            // 共通変換を適用した場合、すでに変換先の輝度範囲に写像された値を受け取る。
            // HLG の適応では 1000 nit の基準入力より高いピークになることがある。
            InputMaxSceneValue = plan.ToneMapping.Apply
                ? Math.Max(plan.InputMaxSceneValue, plan.MaxSceneValue)
                : plan.InputMaxSceneValue;
            ScRgbScale = plan.ScRgbScale;
            DeliveredToneMapped = plan.ToneMapping.Apply;
            var tone = plan.ToneMapping;
            SourceBlackPq = (float)tone.Parameters.SourceBlackPq;
            SourcePeakPq = (float)tone.Parameters.SourcePeakPq;
            MinimumLuminance = (float)tone.Parameters.MinimumLuminance;
            MaximumLuminance = (float)tone.Parameters.MaximumLuminance;
            CompressionDelta = (float)tone.Parameters.CompressionDelta;
            TargetBlackNits = (float)tone.Parameters.TargetBlackNits;
            TargetPeakNits = (float)tone.TargetPeakNits;
            SourcePeakNits = (float)tone.SourcePeakNits;
            ToneMappingAlgorithm = tone.Algorithm;
            var displayMatrix = tone.TargetColorVolume?.Bt2020ToDisplayNormalized ?? default;
            DisplayM11 = (float)displayMatrix.M11;
            DisplayM12 = (float)displayMatrix.M12;
            DisplayM13 = (float)displayMatrix.M13;
            DisplayM21 = (float)displayMatrix.M21;
            DisplayM22 = (float)displayMatrix.M22;
            DisplayM23 = (float)displayMatrix.M23;
            DisplayM31 = (float)displayMatrix.M31;
            DisplayM32 = (float)displayMatrix.M32;
            DisplayM33 = (float)displayMatrix.M33;
            // トーンマッピングは PreviewPostCompositeToneMappingTransform で済ませる。
            // この設定では、受け取った画素を表示用の scRGB に変換する。
            ApplyToneMapping = false;
            ApplyDeliveryTransform = true;
            ApplyTransform = plan.ApplyPixels;
            ClearOutput = plan.ClearOutput;
        }

        public void ConfigurePostComposite(PreviewToneMappingPlan plan)
        {
            ArgumentNullException.ThrowIfNull(plan);
            ScRgbScale = plan.OutputScale;
            DeliveredToneMapped = false;
            var tone = plan;
            SourceBlackPq = (float)tone.Parameters.SourceBlackPq;
            SourcePeakPq = (float)tone.Parameters.SourcePeakPq;
            MinimumLuminance = (float)tone.Parameters.MinimumLuminance;
            MaximumLuminance = (float)tone.Parameters.MaximumLuminance;
            CompressionDelta = (float)tone.Parameters.CompressionDelta;
            TargetBlackNits = (float)tone.Parameters.TargetBlackNits;
            TargetPeakNits = (float)tone.TargetPeakNits;
            SourcePeakNits = (float)tone.SourcePeakNits;
            ToneMappingAlgorithm = tone.Algorithm;
            var displayMatrix = tone.TargetColorVolume?.Bt2020ToDisplayNormalized ?? default;
            DisplayM11 = (float)displayMatrix.M11;
            DisplayM12 = (float)displayMatrix.M12;
            DisplayM13 = (float)displayMatrix.M13;
            DisplayM21 = (float)displayMatrix.M21;
            DisplayM22 = (float)displayMatrix.M22;
            DisplayM23 = (float)displayMatrix.M23;
            DisplayM31 = (float)displayMatrix.M31;
            DisplayM32 = (float)displayMatrix.M32;
            DisplayM33 = (float)displayMatrix.M33;
            ApplyToneMapping = tone.Apply;
            ApplyDeliveryTransform = false;
            ApplyTransform = tone.Apply;
            ClearOutput = false;
        }

        private static byte[] CompileShader()
        {
            using var blob = Compiler.Compile(
                WindowsManagedPreviewShaderSource.Source,
                "main",
                "YMM4Hdr.WindowsManagedPreviewShader.hlsl",
                "ps_5_0");
            return blob.AsBytes();
        }
    }
}
