using YMM4ColorManagementPlugin.Integration.Composition.Timeline.RootUpdates;
using Vortice;
using Vortice.Direct2D1;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin;

namespace YMM4ColorManagementPlugin.Integration.Composition.Timeline.Background
{
    internal static class NativeTimelineBackground
    {
        internal static void Fill(NativeTimelineRootScopeConnection.Scope? scope, ID2D1DeviceContext context,
            RawRectF rectangle, ID2D1Brush originalBrush, System.Windows.Media.Color color, object native)
        {
            if (scope is null)
            {
                context.FillRectangle(rectangle, originalBrush);
                return;
            }
            try
            {
                scope.RequireCurrent();
                if (!ReferenceEquals(scope.Native, native) || context.NativePointer != scope.NativeContext.NativePointer)
                {
                    throw new InvalidOperationException("Visible background differs from its exact native root/context.");
                }

                scope.RequireCurrent();
                // 外部の取得メソッドを呼ぶたびに、借用中のネイティブメンバーが同じであることを確認する。
                // SDK のシェーダーと最終的な FillRectangle は、受理済みの同じ描画コンテキストを使う。
                using var exact = context.QueryInterface<ID2D1DeviceContext6>();
                var graphics = scope.Graphics;
                T Read<T>(Func<T> getter)
                {
                    scope.RequireCurrent();
                    var value = getter();
                    scope.RequireCurrent();
                    return value;
                }
                var frozen = new FrozenGraphics(Read(() => graphics.D3D), Read(() => graphics.DXGI),
                    Read(() => graphics.D2D), Read(() => graphics.MF), Read(() => graphics.CacheProvider), exact);
                scope.RequireCurrent();
                TimelineBackgroundShader.Fill(frozen, rectangle, color.ToColor4(),
                    scope.Settings, scope.Definitions);
                scope.RequireCurrent();
            }
            catch (Exception failure) { scope.Fault(failure); throw; }
        }
        private sealed class FrozenGraphics(D3DDevices d3d, DXGIDevices dxgi, D2DDevices d2d, MFDevices mf,
            CacheProvider cache, ID2D1DeviceContext6 context) : IGraphicsDevicesAndContext
        {
            public D3DDevices D3D => d3d;
            public DXGIDevices DXGI => dxgi;
            public D2DDevices D2D => d2d;
            public MFDevices MF => mf;
            public CacheProvider CacheProvider => cache;
            public ID2D1DeviceContext6 DeviceContext => context;
            public IGraphicsDevicesAndContext CreateContext() => throw new NotSupportedException("Background borrows its exact root context.");
            public void Dispose()
            {
            } // 全てのメンバーを、開いている既存の実行スコープから借用する。
        }
    }
}
