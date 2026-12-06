using YMM4ColorManagementPlugin.PluginApi.Frames;

namespace YMM4ColorManagementPlugin.PluginApi.Color
{
    /// <summary>画像の RGB を解釈するために、受付時に解決した不変の色記述です。</summary>
    internal sealed class ResolvedRgbColor
    {
        internal ResolvedRgbColor(TransformPrimaries primaries, ColorEncodingPlan plan,
            PixelEncoding pixels, RgbColorSemantics semantics)
        {
            Primaries = primaries;
            Plan = plan;
            Pixels = pixels;
            Semantics = semantics;
        }

        /// <summary>線形 RGB の原色と白色点の xy 色度です。</summary>
        public TransformPrimaries Primaries
        {
            get;
        }
        internal ColorEncodingPlan Plan
        {
            get;
        }
        /// <summary>成分別の伝達関数と、必要な場合に適用する HLG OOTF です。</summary>
        public TransferPlan Transfer => Plan.Transfer;
        /// <summary>線形 RGB を D65 に色順応し、BT.2020 原色の座標に変換する行列です。</summary>
        public Matrix3x3Values RgbToCanonical => Plan.RgbToCanonical;
        /// <summary>復号後の線形値を、1 が 100 nit の単位に換算する倍率です。相対白では null です。</summary>
        public float? ScaleTo100Nits => Semantics.Luminance == RgbLuminanceState.Absolute ? Plan.ScaleTo100Nits : null;
        public PixelEncoding Pixels
        {
            get;
        }
        public RgbColorSemantics Semantics
        {
            get;
        }
    }
}
