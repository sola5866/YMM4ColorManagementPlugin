using SceneRgb = YMM4ColorManagementPlugin.Integration.Composition.Timeline.NativeTimelineCompositionConnection.SceneRgb;
using System.Reflection;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YukkuriMovieMaker.ItemEditor;
using YukkuriMovieMaker.Player.Video;

namespace YMM4ColorManagementPlugin.Integration.Sources.TimelineReads
{
    internal sealed class SourceReadLease : IGpuRgbRead
    {
        private readonly int thread = Environment.CurrentManagedThreadId;
        private DirectXCompositeRgbRead? independent;
        private ISourceReadParent? parent;
        private SceneRgb? scene;
        private volatile bool returned;

        internal SourceReadLease(DirectXCompositeRgbRead independent) => this.independent = independent;
        internal SourceReadLease(ISourceReadParent parent, SceneRgb scene)
        {
            this.parent = parent;
            this.scene = scene;
        }

        internal bool IsOpen => !returned;
        public ID2D1Image Image
        {
            get
            {
                RequireCurrent();
                return independent?.Image ?? scene!.Image;
            }
        }
        public ResolvedRgbColor Color
        {
            get
            {
                RequireCurrent();
                return independent?.Color ?? scene!.Color;
            }
        }

        public void Dispose()
        {
            RequireThread();
            if (returned)
            {
                return;
            }
            // 親の描画で必要な参照は UpdateSceneChild が保持する。
            try
            {
                independent?.Dispose();
            }
            finally
            {
                independent = null;
                parent = null;
                scene = null;
                returned = true;
            }
        }

        internal void RequireThread()
        {
            if (thread != Environment.CurrentManagedThreadId)
            {
                throw new InvalidOperationException("The source RGB read belongs to its acquiring thread.");
            }
        }

        private void RequireCurrent()
        {
            RequireThread();
            ObjectDisposedException.ThrowIf(returned, this);
            parent?.RequireCurrent();
        }
    }
}
