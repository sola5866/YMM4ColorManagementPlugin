using YMM4ColorManagementPlugin.PluginApi.Frames;

namespace YMM4ColorManagementPlugin.Preview.Presentation
{
    internal enum PreviewTargetColorSpace
    {
        Srgb = 0,
        ScRgbLinear = 1,
    }

    internal sealed class PreviewTargetRequest
    {
        public required PixelFormat PixelFormat
        {
            get; init;
        }
        public required AlphaMode AlphaMode
        {
            get; init;
        }
        public required PreviewTargetColorSpace ColorSpace
        {
            get; init;
        }
        public required long RequestRevision
        {
            get; init;
        }
        public required bool DeliveryAllowed
        {
            get; init;
        }
        public required string Reason
        {
            get; init;
        }
    }

    internal sealed class PreviewTargetActualDescriptor
    {
        public required PixelFormat PixelFormat
        {
            get; init;
        }
        public required AlphaMode AlphaMode
        {
            get; init;
        }
        public required PreviewTargetColorSpace ColorSpace
        {
            get; init;
        }
        public required long TargetGeneration
        {
            get; init;
        }
        public required int Width
        {
            get; init;
        }
        public required int Height
        {
            get; init;
        }
        public required bool ColorSpaceTagged
        {
            get; init;
        }
        public required bool FactoryCurrent
        {
            get; init;
        }
        public required bool GpuRetirementSupported
        {
            get; init;
        }
    }

    /// <summary>提示面はホストが所有します。登録を保持し、既存の提示面を復元または終了した後に破棄します。</summary>
    internal interface INativePreviewTargetRegistration : IDisposable
    {
        void Install();
        object? TryGetTarget(object player);
        PreviewTargetActualDescriptor ReadActual(object target, PreviewTargetRequest request);
        bool ReadFactoryCurrent(object target);
        void Resize(object target, int width, int height);
        /// <summary>描画スレッドで標準形式に戻します。変更が必要なら既存の借用を開き、標準形式で確定した記述子を返します。</summary>
        void RestoreStandard(object target);
    }

    /// <summary>ネイティブ描画スレッドが渡す提示面の通知です。要求内容の決定は表示担当が行います。</summary>
    internal interface INativePreviewTargetCallbacks
    {
        INativePreviewTargetChange? BeginCreate(nint window);
        INativePreviewTargetChange? BeginResize(object target);
        /// <summary>終了の通知を受ける間に保持する参照を返します。通知が不要なら null を返します。</summary>
        IDisposable? BeginDispose(object target);
        void EndDispose(object target, Exception? error);
    }

    /// <summary>生成・変更一回の借用です。ホストが確定または失敗を通知し、同じスレッドで返却します。</summary>
    internal interface INativePreviewTargetChange : IDisposable
    {
        PreviewTargetRequest Request
        {
            get;
        }
        void Commit(object target, PreviewTargetActualDescriptor actual);
        void Fail(object target, Exception error);
    }
}
