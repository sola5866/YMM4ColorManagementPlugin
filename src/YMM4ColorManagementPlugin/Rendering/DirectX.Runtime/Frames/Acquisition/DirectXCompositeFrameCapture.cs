using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.Direct2D1;
using Vortice.DXGI;
using Vortice.Mathematics;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Memory;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using YMM4ColorManagementPlugin.ColorModel.Catalog;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorModel.Presets;

using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Presentation;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Acquisition
{
    /// <summary>所有スレッドで合成用の FP32 を読み戻します。コピー後にプレゼンターが発行した Draw のクエリで、
    /// この読み戻し位置までの完了を確認します。CPU 側の処理が終わっただけでは Map や解放はできません。
    /// 完了を確認できないテクスチャとメモリ予約は、参照を保持したまま隔離します。</summary>
    internal sealed class DirectXCompositeFrameCapture : ICompositeFrameCapture
    {
        private static readonly object retentionGate = new(); private static readonly HashSet<DirectXCompositeFrameCapture> retained = [];
        private readonly object gate = new(); private readonly int thread = Environment.CurrentManagedThreadId;
        private readonly CompositeFrameInfo info; private readonly DirectXFrameIdentityOwner identity;
        private ID2D1DeviceContext? context; private ID2D1Bitmap1? target, staging;
        private DirectXBitmapAllocation? targetAllocation, stagingAllocation;
        private IDisposable? budget; private ICompositeFrameSubmission? submission;
        private bool submitted, terminal, abandoned;
        private ColorEncodingDrawing? recovery;
        private static readonly Lazy<GpuEncodingProgram> identityProgram = new(() => GpuEncodingProgram.GenerateForRuntime(ColorEncodingCompiler.Compile(
            new ColorDefinitionView(SharedColorPresetCatalog.GetBuiltIn()), SharedColorPresetCatalog.GetBuiltIn().GetDocument("bt2020-d65-linear").Reference(DefinitionScope.Catalog))));
        private DirectXCompositeFrameCapture(DirectXFrameIdentityOwner identity, CompositeFrameInfo info, IDisposable budget)
        {
            this.identity = identity;
            this.info = info;
            this.budget = budget;
        }
        // 成否にかかわらずメモリ予約を引き取る。借用するプレゼンターとコンテキストの所有権は呼び出し元に残る。
        internal static CompositeFrameStatus TrySubmit(ICompositeFramePresenter presenter, HostObjectId source, CompositeFrameInfo info,
            DirectXFrameIdentityOwner identity, ID2D1DeviceContext context, IDisposable ownedBudget, out ICompositeFrameCapture? capture, DirectXCompositeFrameAcquire? nativeAcquire = null)
        {
            capture = null;
            var item = new DirectXCompositeFrameCapture(identity, info, ownedBudget);
            try
            {
                if (info.Info.Context != identity.Stamp || !identity.IsCurrent(context))
                {
                    item.Release();
                    return CompositeFrameStatus.WrongDevice;
                }
                item.context = identity.RetainContext(context);
                var size = new SizeI(info.Info.Storage.Width, info.Info.Storage.Height);
                var format = new Vortice.DCommon.PixelFormat(Format.R32G32B32A32_Float, Vortice.DCommon.AlphaMode.Premultiplied);
                item.targetAllocation = DirectXBitmapAllocation.Reserve(context, size.Width, size.Height, Format.R32G32B32A32_Float, capacity: identity.MemoryBudget);
                item.stagingAllocation = DirectXBitmapAllocation.Reserve(context, size.Width, size.Height, Format.R32G32B32A32_Float,
                    BitmapOptions.CpuRead | BitmapOptions.CannotDraw, identity.MemoryBudget);
                item.targetAllocation.Allocate(context);
                item.stagingAllocation.Allocate(context);
                item.target = item.targetAllocation.Bitmap;
                item.staging = item.stagingAllocation.Bitmap;
                CompositeFrameStatus Acquire(Action<ICompositeFrameReadScope> callback, out ICompositeFrameSubmission? value) =>
                    nativeAcquire is null ? presenter.TryUseCurrentFrame(source, info.Info.Frame, info.Info.Context, callback, out value) : nativeAcquire(callback, out value);
                var status = Acquire(scope => DirectXFrameAccess.BorrowComposite(scope, context, (image, _) =>
                {
                    using var previous = context.Target;
                    var transform = context.Transform;
                    var unit = context.UnitMode;
                    var controls = context.RenderingControls;
                    var blend = context.PrimitiveBlend;
                    context.GetDpi(out var dpiX, out var dpiY);
                    try
                    {
                        context.Target = item.target;
                        context.Transform = Matrix3x2.Identity;
                        context.UnitMode = UnitMode.Pixels;
                        context.SetDpi(96, 96);
                        context.RenderingControls = new RenderingControls { BufferPrecision = BufferPrecision.PerChannel32Float, TileSize = controls.TileSize };
                        context.PrimitiveBlend = PrimitiveBlend.Copy;
                        item.submitted = true;
                        context.BeginDraw();
                        try
                        {
                            context.Clear(new Color4(0, 0, 0, 0));
                            if (nativeAcquire is null)
                            {
                                context.DrawImage(image, new Vector2(-info.Info.RasterBounds.Left, -info.Info.RasterBounds.Top), InterpolationMode.NearestNeighbor, CompositeMode.SourceCopy);
                            }
                            else
                            {
                                item.recovery = ColorEncodingDrawing.CreateRgbIdentityRecovery(context, identityProgram.Value);
                                item.recovery.Effect.SetInput(0, image, true);
                                using var recovered = item.recovery.Effect.Output;
                                context.DrawImage(recovered, new Vector2(-info.Info.RasterBounds.Left, -info.Info.RasterBounds.Top), InterpolationMode.NearestNeighbor, CompositeMode.SourceCopy);
                            }
                        }
                        finally { context.EndDraw().CheckError(); }
                        item.staging.CopyFromBitmap(item.target).CheckError();
                    }
                    finally
                    {
                        context.Target = previous;
                        context.Transform = transform;
                        context.UnitMode = unit;
                        context.SetDpi(dpiX, dpiY);
                        context.RenderingControls = controls;
                        context.PrimitiveBlend = blend;
                    }
                }), out item.submission);
                if (status != CompositeFrameStatus.Success)
                {
                    if (item.submitted)
                    {
                        item.Abandon(status);
                    }
                    else
                    {
                        item.Release();
                    }

                    return status;
                }
                status = item.submission!.EndDraw(true, true);
                if (status != CompositeFrameStatus.Success)
                {
                    item.Abandon(status);
                    return status;
                }
                capture = item;
                return CompositeFrameStatus.Success;
            }
            catch (Exception primary)
            {
                try
                {
                    if (item.submitted)
                    {
                        item.Abandon(CompositeFrameStatus.DeviceLost);
                    }
                    else
                    {
                        item.Release();
                    }
                }
                catch (Exception cleanup) { throw new AggregateException("Composite capture submission and cleanup failed.", primary, cleanup); }
                throw;
            }
        }
        public CompositeFrameStatus Poll(bool readPixels, out byte[]? rgba16f)
        {
            rgba16f = null;
            if (Environment.CurrentManagedThreadId != thread)
            {
                return CompositeFrameStatus.WrongThread;
            }

            lock (gate)
            {
                if (terminal)
                {
                    return CompositeFrameStatus.Unavailable;
                }

                try
                {
                    if (context is null || !identity.IsCurrent(context))
                    {
                        Abandon(CompositeFrameStatus.DeviceLost);
                        return CompositeFrameStatus.DeviceLost;
                    }
                    var status = submission!.GpuUse.ReportCompleted(info.Info.Context);
                    if (status == CompositeFrameStatus.Busy)
                    {
                        return status;
                    }

                    if (status != CompositeFrameStatus.Success)
                    {
                        Abandon(status);
                        return status;
                    }
                    terminal = true;
                    try
                    {
                        if (!readPixels)
                        {
                            return CompositeFrameStatus.Cancelled;
                        }

                        var mapped = staging!.Map(MapOptions.Read);
                        try
                        {
                            var stride = checked(info.Info.Storage.Width * 16);
                            var length = checked(stride * info.Info.Storage.Height);
                            if (mapped.Bits == 0 || mapped.Pitch < stride)
                            {
                                return CompositeFrameStatus.InvalidPixels;
                            }

                            var copy = new byte[length];
                            for (var row = 0; row < info.Info.Storage.Height; row++)
                            {
                                Marshal.Copy(mapped.Bits + checked((nint)((long)mapped.Pitch * row)), copy, row * stride, stride);
                            }

                            rgba16f = copy;
                            return CompositeFrameStatus.Success;
                        }
                        finally { staging.Unmap(); }
                    }
                    finally { Release(); }
                }
                catch (Exception primary)
                {
                    if (!terminal)
                    {
                        try
                        {
                            Abandon(CompositeFrameStatus.DeviceLost);
                        }
                        catch (Exception cleanup) { throw new AggregateException(primary, cleanup); }
                    }

                    throw;
                }
            }
        }
        public void Abandon(CompositeFrameStatus reason)
        {
            lock (gate)
            {
                if (abandoned || terminal)
                {
                    return;
                }

                abandoned = terminal = true;
                targetAllocation?.IsolateMemory();
                stagingAllocation?.IsolateMemory();
                lock (retentionGate)
                {
                    retained.Add(this);
                }
                // 所有スレッド以外から停止すれば新規受付を閉じ、すべての資源を保持できる。
                // 発行コールバックの代行やクエリの完了判定は、所有スレッド外では行えない。
                if (Environment.CurrentManagedThreadId == thread)
                {
                    submission?.GpuUse.ReportCompletionUnknown(reason);
                }
            }
        }
        private void Release()
        {
            var errors = new List<Exception>();
            foreach (var resource in new IDisposable?[] { recovery, stagingAllocation, targetAllocation, context })
            {
                try
                {
                    resource?.Dispose();
                }
                catch (Exception error) { errors.Add(error); }
            }

            if (errors.Count != 0)
            {
                lock (retentionGate)
                {
                    retained.Add(this);
                }

                throw new AggregateException("Composite capture native return failed; reservation retained.", errors);
            }
            recovery = null;
            stagingAllocation = null;
            targetAllocation = null;
            staging = null;
            target = null;
            context = null;
            submission = null;
            budget?.Dispose();
            budget = null;
        }
    }
}
