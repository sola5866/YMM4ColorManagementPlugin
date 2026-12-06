using YMM4ColorManagementPlugin.PluginApi.Frames;
using System.Numerics;
using Vortice.Direct2D1;
using Vortice.DXGI;
using Vortice.Mathematics;
using YukkuriMovieMaker.Commons;

namespace YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.Rendering
{
    /// <summary>プレーヤーが所有する、ホストの描画コンテキスト上で画素位置をそろえた影用バッファーです。</summary>
    internal sealed class ControllerShadowResources : IDisposable
    {
        private readonly ID2D1DeviceContext6 context;
        private ControllerShadowCutoffShader? shader;
        private ID2D1Bitmap1? sampled, filtered, background;
        private ControllerShadowMultiplyShader? multiply;
        private SizeI size;
        private float dpiX, dpiY;
        private bool disposed;

        internal ControllerShadowResources(IGraphicsDevicesAndContext devices, ID2D1Bitmap1 target)
        {
            context = devices.DeviceContext; // ホストから借りるコンテキストなので、ここでは解放しない。
            try
            {
                shader = new ControllerShadowCutoffShader(devices);
                shader.SetValue((int)Property.Precision, BufferPrecision.PerChannel32Float);
                CreateBitmaps(target);
                multiply = new ControllerShadowMultiplyShader(devices);
                multiply.SetValue((int)Property.Precision, BufferPrecision.PerChannel32Float);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal void Draw(ID2D1DeviceContext6 dc, ID2D1Bitmap1 target, ID2D1Image shadow,
            Vector2 offset, InterpolationMode interpolation)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (dc.NativePointer != context.NativePointer)
            {
                throw new InvalidOperationException("Controller shadow context changed.");
            }

            if (!Matches(dc, target))
            {
                throw new InvalidOperationException("Controller shadow target changed.");
            }

            using var borrowedTarget = dc.Target;
            var transform = dc.Transform;
            var controls = dc.RenderingControls;
            var blend = dc.PrimitiveBlend;
            var restoreControls = false;
            try
            {
                background!.CopyFromRenderTarget(dc).CheckError();
                // 近似処理に入る前にホストの変換、中心位置の補正、HQC（高品質描画）を保つ。
                dc.Target = sampled;
                dc.Clear(new Color4(0, 0, 0, 0));
                dc.DrawImage(shadow, offset, interpolation, CompositeMode.SourceCopy);
                dc.Transform = Matrix3x2.Identity;
                if (controls.BufferPrecision != BufferPrecision.PerChannel32Float)
                {
                    restoreControls = true;
                    dc.RenderingControls = new RenderingControls { BufferPrecision = BufferPrecision.PerChannel32Float, TileSize = controls.TileSize };
                }
                dc.Target = filtered;
                dc.Clear(new Color4(0, 0, 0, 0));
                shader!.SetInput(0, sampled, true);
                using (var output = shader.Output)
                {
                    dc.DrawImage(output, Vector2.Zero, InterpolationMode.NearestNeighbor, CompositeMode.SourceCopy);
                }

                shader.SetInput(0, null, true);
                dc.Target = borrowedTarget;
                if (restoreControls)
                {
                    dc.RenderingControls = controls;
                    restoreControls = false;
                }
                // 2 枚のビットマップはホストの描画先と DPI、寸法をそろえる。
                // しきい値より小さいアルファを除去した後は座標変換や三次補間を行わず、微小アルファの再発を防ぐ。
                // しきい値処理後の画像をネイティブの Multiply に戻さない。
                // 実際のぼかし入力では、しきい値で正確に除去した後も Multiply の内部出力に非有限値が発生した。
                multiply!.SetInput(0, filtered, true);
                multiply.SetInput(1, background, true);
                using (var output = multiply.Output)
                {
                    dc.DrawImage(output, Vector2.Zero, InterpolationMode.NearestNeighbor, CompositeMode.SourceCopy);
                }
            }
            finally
            {
                try
                {
                    DetachInputs(() => shader!.SetInput(0, null, true), () => multiply!.SetInput(0, null, true), () => multiply!.SetInput(1, null, true));
                }
                finally
                {
                    dc.Target = borrowedTarget;
                    dc.Transform = transform;
                    if (restoreControls)
                    {
                        dc.RenderingControls = controls;
                    }

                    dc.PrimitiveBlend = blend;
                }
            }
        }

        internal static void DetachInputs(Action first, Action second, Action third)
        {
            Exception? failure = null;
            try
            {
                first();
            }
            catch (Exception ex) { failure = ex; }
            try
            {
                second();
            }
            catch (Exception ex) { failure ??= ex; }
            try
            {
                third();
            }
            catch (Exception ex) { failure ??= ex; }
            if (failure is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            }
        }

        internal bool Matches(ID2D1DeviceContext6 dc, ID2D1Bitmap1 target)
        {
            target.GetDpi(out var x, out var y);
            return dc.NativePointer == context.NativePointer && size == target.PixelSize && dpiX == x && dpiY == y;
        }
        private void CreateBitmaps(ID2D1Bitmap1 target)
        {
            target.GetDpi(out var x, out var y);
            var targetSize = target.PixelSize;
            var properties = new BitmapProperties1(new(Format.R32G32B32A32_Float, Vortice.DCommon.AlphaMode.Premultiplied), x, y, BitmapOptions.Target);
            sampled = context.CreateBitmap(targetSize, properties);
            filtered = context.CreateBitmap(targetSize, properties);
            background = context.CreateBitmap(targetSize, new BitmapProperties1(target.PixelFormat, x, y, BitmapOptions.Target));
            size = targetSize;
            dpiX = x;
            dpiY = y;
        }

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            List<Exception>? failures = null;
            foreach (var resource in new SharpGen.Runtime.ComObject?[] { multiply, background, shader, filtered, sampled })
            {
                try
                {
                    resource?.Dispose();
                }
                catch (Exception ex) { (failures ??= []).Add(ex); }
            }
            var remaining = TakeNativeResources();
            if (failures is not null)
            {
                PreviewNativeIsolation.Retain(remaining, "controller-shadow-release-failed");
                throw new AggregateException("Controller shadow cleanup failed.", failures);
            }
        }

        internal SharpGen.Runtime.ComObject[] TakeNativeResources()
        {
            disposed = true;
            var resources = new SharpGen.Runtime.ComObject?[] { multiply, background, shader, filtered, sampled }
                .OfType<SharpGen.Runtime.ComObject>().Where(static value => value.NativePointer != 0).ToArray();
            multiply = null;
            shader = null;
            background = filtered = sampled = null;
            return resources;
        }
    }
}
