using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    /// <summary>描画セッションのコールバック中に借用する Direct2D グラフと色情報です。</summary>
    /// <remarks>Image を保持または解放せず、借用が有効な区間に同じ描画環境で評価します。</remarks>
    public readonly ref struct ColorGraphView
    {
        private readonly ID2D1Image image;
        private readonly Action? onImageAccess;

        internal ColorGraphView(ID2D1Image image, ColorGraphInfo info, Action? onUnprovenSubmission = null,
            FrameBounds? surfaceBounds = null, IColorGraphicsSession? drawSession = null,
            Action? onSubmitted = null, bool requiresGpuCompletion = false, Action? onDrawCancelled = null,
            Action? onImageAccess = null, Func<IDisposable>? retainForBrush = null, ColorTimelineInfo? timeline = null)
        {
            this.image = image;
            this.onImageAccess = onImageAccess;
            Info = info;
            Timeline = timeline;
            OnUnprovenSubmission = onUnprovenSubmission;
            SurfaceBounds = surfaceBounds;
            DrawSession = drawSession;
            OnSubmitted = onSubmitted;
            RequiresGpuCompletion = requiresGpuCompletion;
            OnDrawCancelled = onDrawCancelled;
            RetainForBrush = retainForBrush;
        }

        public ID2D1Image Image
        {
            get
            {
                onImageAccess?.Invoke();
                return image;
            }
        }
        public ColorGraphInfo Info { get; }
        /// <summary>更新済みタイムラインの作業色を借りている場合、その更新の描画条件を返します。</summary>
        public ColorTimelineInfo? Timeline { get; }
        internal ID2D1Image BorrowedImage => image;
        internal Action? OnUnprovenSubmission { get; }
        internal FrameBounds? SurfaceBounds { get; }
        internal IColorGraphicsSession? DrawSession { get; }
        internal Action? OnSubmitted { get; }
        internal bool RequiresGpuCompletion { get; }
        internal Action? OnDrawCancelled { get; }
        internal Func<IDisposable>? RetainForBrush { get; }
    }
}
