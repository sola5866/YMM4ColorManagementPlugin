using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Effects;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Transforms
{
    /// <summary>現在のプレビューグラフに対し、中間サーフェスを使わずに選択できる変換です。</summary>
    internal interface IDirectXEffectGraphConversion
    {
        /// <summary>
        /// 同じ画素格子上で RGB の表現を変更する内容を記述します。通常の色フレーム Update に
        /// 委ねる場合は null を返します。準備段階では処理器を実行しません。
        /// </summary>
        DirectXEffectGraphConversionPlan? PrepareGraphConversion(EffectColorDescription input, EffectColorState color,
            ProjectColorContext project, IColorDefinitionView definitions);

        /// <summary>
        /// 受け入れ済みの変換を、標準の SetInput、Update、Output の一連の呼び出しで借用します。
        /// 処理器は <see cref="DirectXEffectGraphUpdate.CreateOutput"/> の画像をネイティブの Output として返します。
        /// </summary>
        IDisposable BeginGraphConversion(DirectXEffectGraphConversionPlan plan, DirectXEffectGraphUpdate update);
    }

    internal abstract class DirectXEffectGraphConversionPlan
    {
        protected DirectXEffectGraphConversionPlan(EffectColorTarget target, EffectOutputReference outputReference)
            : this(target, outputReference, null)
        {
        }

        /// <summary>変換前に RGB 値を保ったまま入力の色を再解釈します。</summary>
        protected DirectXEffectGraphConversionPlan(EffectColorTarget target, EffectOutputReference outputReference,
            EffectColorTarget? reinterpretInput)
        {
            Target = target ?? throw new ArgumentNullException(nameof(target));
            OutputReference = outputReference ?? throw new ArgumentNullException(nameof(outputReference));
            ReinterpretInput = reinterpretInput;
        }

        internal EffectColorTarget? ReinterpretInput
        {
            get;
        }

        public EffectColorTarget Target
        {
            get;
        }
        public EffectOutputReference OutputReference
        {
            get;
        }
    }

    /// <summary>ホストが発行した変換です。現在のネイティブ Update のスレッドでのみ有効です。</summary>
    internal sealed class DirectXEffectGraphUpdate
    {
        private readonly int thread = Environment.CurrentManagedThreadId;
        private readonly nint inputPointer;
        private Func<ID2D1Image, ID2D1Image>? create;
        private nint outputPointer;
        private bool open, taken;

        internal DirectXEffectGraphUpdate(nint inputPointer, Func<ID2D1Image, ID2D1Image> create)
        {
            this.inputPointer = inputPointer;
            this.create = create;
        }

        /// <summary>ホストから直前に受け取った画像に対し、所有権付きのネイティブ参照を一つ返します。</summary>
        public ID2D1Image CreateOutput(ID2D1Image input)
        {
            ArgumentNullException.ThrowIfNull(input);
            var build = create;
            if (Environment.CurrentManagedThreadId != thread || build is null || !open || taken
                || input.NativePointer == 0 || input.NativePointer != inputPointer)
            {
                throw new InvalidOperationException("Direct effect graph input or Update is not current.");
            }

            taken = true;
            var result = build(input);
            outputPointer = result.NativePointer;
            return result;
        }

        internal void RequireOutput(ID2D1Image? output)
        {
            if (Environment.CurrentManagedThreadId != thread || outputPointer == 0
                || output?.NativePointer != outputPointer)
            {
                throw new InvalidOperationException("The processor did not return its admitted direct graph output.");
            }
        }

        internal void Open() => open = true;
        internal void Close()
        {
            open = false;
            create = null;
        }
    }
}
