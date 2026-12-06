namespace YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Presentation
{
    // 同じ Draw のスレッドと借用期間を使い、必要な共通処理の後に提示画像を一度だけ作る。
    internal sealed class PreviewTransformDrawScope<TImage> : IDisposable where TImage : class
    {
        private readonly int thread = Environment.CurrentManagedThreadId;
        private readonly bool commonRequired;
        private TImage? input;
        private Func<TImage, TImage?>? common;
        private Func<TImage, bool, TImage>? display;
        private bool commonComplete;

        internal PreviewTransformDrawScope(TImage input, bool commonRequired, Func<TImage, TImage?> common,
            Func<TImage, bool, TImage> display)
        {
            this.input = input;
            this.commonRequired = commonRequired;
            this.common = commonRequired ? common : null;
            this.display = display;
        }

        internal void ExecuteCommon()
        {
            var source = RequireInput();
            var run = Interlocked.Exchange(ref common, null)
                ?? throw new InvalidOperationException("No common stage is pending for this Draw.");
            input = run(source)
                ?? throw new InvalidOperationException("The required common preview transform did not produce an output.");
            commonComplete = true;
        }

        internal TImage ExecuteDisplay()
        {
            var source = RequireInput();
            if (commonRequired != commonComplete)
            {
                throw new InvalidOperationException("The common preview stage did not finish before display delivery.");
            }

            var run = Interlocked.Exchange(ref display, null)
                ?? throw new InvalidOperationException("No display stage is pending for this Draw.");
            return run(source, commonComplete);
        }

        private TImage RequireInput()
        {
            if (thread != Environment.CurrentManagedThreadId)
            {
                throw new InvalidOperationException("Preview Draw changed thread.");
            }

            return input ?? throw new ObjectDisposedException(nameof(PreviewTransformDrawScope<TImage>));
        }

        public void Dispose()
        {
            input = null;
            common = null;
            display = null;
        }
    }
}
