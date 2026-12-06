using YukkuriMovieMaker.Player.Video;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Effects;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Transforms
{
    /// <summary>幾何情報やアルファを変えない画素単位の演算を、必要に応じて事前に宣言する入口です。</summary>
    internal interface IDirectXRgbPointMappingEffect
    {
        /// <summary>
        /// 前段からの出力も含め、与えられた入力色に対する演算を宣言します。
        /// 状態を書き換えないため、エフェクトの Update より先に呼ぶことができます。通常処理を使う場合は null を返します。
        /// Update 中は、実際の演算を DirectXEffectFrames.ProcessPointMapping に渡します。
        /// 受け入れ後は、実際の入力に対する宣言と演算を一致させ、
        /// 返された候補の所有権を TakeOutput に移してください。
        /// </summary>
        DirectXRgbPointMapping? DescribePointMapping(EffectColorDescription input, EffectColorState color,
            ProjectColorContext project, IColorDefinitionView definitions, TimelineSourceUsage usage);
    }

    /// <summary>線形 RGB の演算、出力の表現、その処理が追加する色履歴です。</summary>
    internal sealed class DirectXRgbPointMapping
    {
        public DirectXRgbPointMapping(EffectColorTarget target, DirectXRgbMapping mapping,
            EffectOutputReference reference, IReadOnlyList<EffectOutputMapping> mappings)
        {
            ArgumentNullException.ThrowIfNull(target);
            ArgumentNullException.ThrowIfNull(target.Encoding);
            ArgumentNullException.ThrowIfNull(target.Semantics);
            ArgumentNullException.ThrowIfNull(mapping);
            ArgumentNullException.ThrowIfNull(reference);
            ArgumentNullException.ThrowIfNull(mappings);
            if (mappings.Count is < 1 or > 16)
            {
                throw new ArgumentOutOfRangeException(nameof(mappings));
            }

            var entries = mappings.Take(17).ToArray();
            if (entries.Length is < 1 or > 16 || entries.Any(entry => entry is null))
            {
                throw new ArgumentException("Invalid point mapping history.", nameof(mappings));
            }

            Target = target;
            Mapping = mapping;
            Reference = reference;
            Mappings = Array.AsReadOnly(entries);
        }

        public EffectColorTarget Target
        {
            get;
        }
        public DirectXRgbMapping Mapping
        {
            get;
        }
        public EffectOutputReference Reference
        {
            get;
        }
        public IReadOnlyList<EffectOutputMapping> Mappings
        {
            get;
        }
    }
}
