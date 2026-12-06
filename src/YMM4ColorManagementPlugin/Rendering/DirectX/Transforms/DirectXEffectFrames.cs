using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms.Effects;
using YukkuriMovieMaker.Commons;
using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorModel.Mathematics;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.PluginApi;
using YukkuriMovieMaker.Player.Video;
using EffectInputDescription = YMM4ColorManagementPlugin.PluginApi.Effects.EffectInputDescription;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Transforms
{
    /// <summary>Direct2D グラフの構築を仲介します。返す画像は所有権付きの COM 参照です。評価は現在の Update が認める範囲で行います。</summary>
    internal static class DirectXEffectFrames
    {
        public static YukkuriMovieMaker.Player.Video.DrawDescription AttachUpdate(VideoEffectColorContext context, YukkuriMovieMaker.Player.Video.DrawDescription description)
        {
            ArgumentNullException.ThrowIfNull(context);
            ArgumentNullException.ThrowIfNull(description);
            context.RequireCurrent();
            return description.SetCustomValue(context.UpdateId, HostDrawResultId.NativeDescriptionKey);
        }
        /// <summary>この更新で DirectX の RGB 処理を利用できるかを返します。</summary>
        public static bool SupportsRgbFrames(IVideoEffectColorFrames access) => access is DirectXColorFrameAccess native && native.UsesNativeRgb;
        /// <summary>同じコード値に別の色の解釈を与えた、所有権付きの RGB フレームを発行します。
        /// アルファ、入力ビュー、入力が持つ処理履歴を維持します。</summary>
        public static IColorFrame ReinterpretFrame(IVideoEffectColorFrames access, IEffectFrameView input, EffectColorTarget interpretation)
            => Require(access).ReinterpretFrame(input, interpretation);
        /// <summary>現在の RGB を線形光でマッピングし、指定の符号化で所有権付きのフレームを返します。
        /// 再解釈した入力を渡す場合は、同じ Update の同じ入力から発行されたものに限ります。いずれの入力も借用します。</summary>
        public static IColorFrame ProcessRgbMapping(IVideoEffectColorFrames access, IEffectFrameView input, EffectColorTarget target,
            DirectXRgbMapping mapping, IColorFrame? reinterpretedInput = null)
            => Require(access).ProcessRgbMapping(input, target, mapping, reinterpretedInput);
        /// <summary>この Update の画素単位演算を実行し、所有権付きの出力候補を一つ返します。
        /// 互換性のあるホストは事前計算済みの画素を使うことがあります。画素と宣言した色履歴を
        /// 一緒に受理できるよう、候補の所有権を TakeOutput に移してください。</summary>
        public static VideoEffectOutput ProcessPointMapping(IVideoEffectColorFrames access, IEffectFrameView input,
            EffectFrameFormatSelection selection, DirectXRgbPointMapping mapping)
            => Require(access).ProcessPointMapping(input, selection, mapping);
        public static ID2D1Image RetainImage(IVideoEffectColorFrames access, IEffectFrameView view)
            => Require(access).RetainImage(view);
        public static ID2D1Image RetainImage(IVideoEffectColorFrames access, IColorFrame frame)
            => Require(access).RetainImage(frame);
        public static IColorFrame CreateGraph(IVideoEffectColorFrames access, IEffectFrameView input,
            EffectColorTarget output, Func<ID2D1Image, ID2D1Image> createOwnedGraph)
            => Require(access).CreateGraph(input, output, createOwnedGraph);
        /// <summary>見た目を保つ変換で発行された出力を公開します。
        /// 選択したフレームの符号化を使い、内容とマッピングの履歴はホストが保持します。
        /// 引数の出力フレームは成否を問わず消費します。</summary>
        public static VideoEffectOutput CreateColorConversionOutput(IVideoEffectColorFrames access,
            EffectFrameFormatSelection selection, IColorFrame output, EffectOutputReference reference)
        {
            ArgumentNullException.ThrowIfNull(output);
            DirectXColorFrameAccess native;
            try
            {
                ArgumentNullException.ThrowIfNull(reference);
                native = Require(access);
            }
            catch { output.Dispose(); throw; }
            var candidate = native.CreateOutput(selection, output, EffectOutputIntent.UseOutputEncoding);
            candidate.ConversionReference = reference;
            return candidate;
        }
        /// <summary>入力の再解釈、または順序付きの線形色マッピングの結果を公開します。
        /// 実際の表現は出力から取得し、ホストがこの Update にマッピング履歴を付け足します。
        /// 出力フレームは成否を問わず消費し、任意の入力フレームは ReinterpretFrame の結果を借用します。</summary>
        public static VideoEffectOutput CreateRgbProcessingOutput(IVideoEffectColorFrames access, EffectFrameFormatSelection selection,
            IColorFrame output, EffectOutputReference reference, IColorFrame? reinterpretedInput, IReadOnlyList<EffectOutputMapping> mappings)
        {
            DirectXColorFrameAccess native;
            try
            {
                native = Require(access);
            }
            catch { output.Dispose(); throw; }
            return native.CreateRgbProcessingOutput(selection, output, reference, reinterpretedInput, mappings);
        }
        /// <summary>現在のホストの準備結果を使い、所有権付き FP32 グラフを作ります。
        /// <see cref="CreateGraph"/> から呼ぶと、現在の Update が GPU の完了まで入力を保持します。
        /// 入力には準備済みの素材の符号化と、乗算済みアルファが必要です。</summary>
        public static ID2D1Image BuildPreparedEffectGraph(IGraphicsDevicesAndContext graphics,
            IPreparedTransform preparation, ID2D1Image input)
        {
            ArgumentNullException.ThrowIfNull(graphics);
            ArgumentNullException.ThrowIfNull(preparation);
            ArgumentNullException.ThrowIfNull(input);
            return PreparedTransformBinding.UseCurrentProvider<AnalyticPreparedTransform, ID2D1Image>(preparation, analytic =>
            {
                using var transform = new ColorSpaceTransformShader(graphics);
                transform.RequireFloat32(graphics);
                transform.Configure(analytic.Parameters);
                transform.SetInput(0, input, true);
                transform.SetInput(1, input, true);
                return transform.Output;
            });
        }

        private static DirectXColorFrameAccess Require(IVideoEffectColorFrames access)
            => access as DirectXColorFrameAccess ?? throw new NotSupportedException("DirectX color frame access unavailable.");
    }
}
