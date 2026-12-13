using SharpGen.Runtime;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Retirement;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.InputFormats;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.Submission;
using AlphaMode = Vortice.DCommon.AlphaMode;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.VideoOutput
{
    internal sealed partial class StandardSrgbVideoFrame
    {
        internal sealed partial class Worker
        {
            private enum SurfaceKind { Rounded, Brush, OutputBgra, OutputFloat }

            private sealed class Generation : IDisposable
            {
                private readonly Worker owner;
                private readonly Dictionary<byte[], D3D11ColorEncodingDispatch.Resources> workspaces = [];
                private readonly Dictionary<SurfaceKind, List<Surface>> surfaces = [];
                internal readonly ID3D11Device Device;
                internal readonly nint DrawingDevice;
                internal readonly ID2D1DeviceContext Render;
                internal readonly D3D11DeviceSubmissionOwner Submission;
                internal SizeI Size { get; private set; }

                internal Generation(Worker owner, ID3D11Device device, ID2D1Device drawingDevice)
                {
                    this.owner = owner;
                    DrawingDevice = drawingDevice.NativePointer;
                    Device = device.QueryInterface<ID3D11Device>();
                    try
                    {
                        Render = drawingDevice.CreateDeviceContext();
                        try
                        {
                            Submission = new(Device, owner.memoryHost, reuseDeferredContext: true, useExclusiveLease: true);
                        }
                        catch { Render.Dispose(); throw; }
                    }
                    catch { Device.Dispose(); throw; }
                }

                internal void SetSize(SizeI size)
                {
                    if (Size != size)
                    {
                        RetireSurfaces();
                        Size = size;
                    }
                }

                internal Surface Rent(SurfaceKind kind)
                {
                    if (!surfaces.TryGetValue(kind, out var pool))
                    {
                        pool = new List<Surface>(2);
                        surfaces.Add(kind, pool);
                    }

                    pool.RemoveAll(static entry => entry.IsRetired);
                    foreach (var surface in pool)
                    {
                        if (surface.TryRent())
                        {
                            return surface;
                        }
                    }

                    // 次の面と公開中の面を保持する。追加の読取り借用で両方が塞がれば一時面を返す。
                    var cached = pool.Count < (kind == SurfaceKind.Rounded ? 1 : 2);
                    var created = CreateSurface(kind, cached);
                    if (cached)
                    {
                        pool.Add(created);
                    }
                    owner.SurfaceCreationCount++;
                    return created;
                }

                private Surface CreateSurface(SurfaceKind kind, bool cached)
                {
                    var format = kind == SurfaceKind.OutputBgra ? Format.B8G8R8A8_UNorm : Format.R32G32B32A32_Float;
                    var bytes = (long)Size.Width * Size.Height * (kind == SurfaceKind.OutputBgra ? 4 : 16);
                    var properties = new BitmapProperties1(new PixelFormat(format, AlphaMode.Premultiplied), 96, 96,
                        kind is SurfaceKind.Rounded or SurfaceKind.Brush ? BitmapOptions.None : BitmapOptions.Target);
                    var memory = InputMemoryShare.Own(InputResourceMemory.Reserve(Submission.Capacity, bytes, 0,
                        "video-standard-output-" + kind));
                    ID3D11Texture2D? texture = null;
                    ID2D1Bitmap1? bitmap = null;
                    ID3D11UnorderedAccessView? outputView = null;
                    try
                    {
                        if (kind is SurfaceKind.Rounded or SurfaceKind.Brush)
                        {
                            var bind = BindFlags.UnorderedAccess | BindFlags.ShaderResource;
                            if (kind == SurfaceKind.Brush)
                            {
                                bind |= BindFlags.RenderTarget;
                            }
                            texture = Device.CreateTexture2D(new Texture2DDescription(format, Size.Width, Size.Height,
                                mipLevels: 1, bindFlags: bind));
                            using var surface = texture.QueryInterface<IDXGISurface>();
                            bitmap = Render.CreateBitmapFromDxgiSurface(surface, properties);
                            outputView = Device.CreateUnorderedAccessView(texture);
                        }
                        else
                        {
                            bitmap = Render.CreateBitmap(Size, properties);
                            using var surface = bitmap.Surface;
                            texture = surface.QueryInterface<ID3D11Texture2D>();
                        }

                        memory?.Commit();
                        return new Surface(texture, bitmap, outputView, memory, cached);
                    }
                    catch
                    {
                        D3D11ColorEncodingDispatch.DisposeAll(() => outputView?.Dispose(), () => bitmap?.Dispose(),
                            () => texture?.Dispose(), () => memory?.Dispose());
                        throw;
                    }
                }

                internal D3D11ColorEncodingDispatch.Resources GetWorkspace(Surface surface, byte[] program, bool validatePixels)
                {
                    if (!workspaces.TryGetValue(program, out var workspace))
                    {
                        workspace = new(Device, surface.Texture, program, Submission.Capacity, surface.OutputView,
                            validatePixels);
                        try
                        {
                            workspaces.Add(program, workspace);
                        }
                        catch
                        {
                            workspace.Dispose();
                            throw;
                        }
                        owner.ShaderCreationCount++;
                    }

                    return workspace;
                }

                private void RetireSurfaces()
                {
                    try
                    {
                        D3D11ColorEncodingDispatch.DisposeAll([.. surfaces.Values.SelectMany(static pool => pool)
                            .Select(static surface => (Action)surface.Retire)]);
                    }
                    finally { surfaces.Clear(); }
                }

                public void Dispose() => D3D11ColorEncodingDispatch.DisposeAll(RetireSurfaces,
                    () => D3D11ColorEncodingDispatch.DisposeAll([.. workspaces.Values.Select(static workspace => (Action)workspace.Dispose)]),
                    Submission.Dispose, Render.Dispose, Device.Dispose);
            }

            internal sealed class Surface(ID3D11Texture2D texture, ID2D1Bitmap1 bitmap,
                ID3D11UnorderedAccessView? outputView, InputMemoryShare? memory, bool cached)
            {
                private readonly object gate = new();
                private int leases = 1;
                private bool retired = !cached;
                private bool quarantined;
                internal readonly ID3D11Texture2D Texture = texture;
                internal readonly ID2D1Bitmap1 Bitmap = bitmap;
                internal readonly ID3D11UnorderedAccessView? OutputView = outputView;
                internal readonly InputMemoryShare? Memory = memory;

                internal bool IsRetired
                {
                    get { lock (gate) { return retired; } }
                }

                internal bool TryRent()
                {
                    lock (gate)
                    {
                        if (retired || leases != 0)
                        {
                            return false;
                        }

                        leases = 1;
                        return true;
                    }
                }

                internal void Retain(StandardSrgbVideoFrame frame)
                {
                    lock (gate)
                    {
                        // 同じフレームの返却と競合した場合、再貸出し済みの画素に保持を付けない。
                        if (!ReferenceEquals(Volatile.Read(ref frame.surface), this) || quarantined)
                        {
                            throw new ObjectDisposedException(nameof(StandardSrgbVideoFrame));
                        }

                        leases = checked(leases + 1);
                    }
                }

                internal void Quarantine(StandardSrgbVideoFrame? frame = null)
                {
                    lock (gate)
                    {
                        if (frame is not null && !ReferenceEquals(Volatile.Read(ref frame.surface), this))
                        {
                            return;
                        }

                        quarantined = true;
                        retired = true;
                    }
                }

                internal void Release()
                {
                    lock (gate)
                    {
                        if (--leases == 0 && retired)
                        {
                            ReleasePhysical();
                        }
                    }
                }

                internal void Retire()
                {
                    lock (gate)
                    {
                        if (!retired)
                        {
                            retired = true;
                            if (leases == 0)
                            {
                                ReleasePhysical();
                            }
                        }
                    }
                }

                private void ReleasePhysical()
                {
                    try
                    {
                        if (quarantined)
                        {
                            Isolate();
                        }
                        else
                        {
                            D3D11ColorEncodingDispatch.DisposeAll(() => OutputView?.Dispose(), Bitmap.Dispose, Texture.Dispose);
                        }
                    }
                    catch
                    {
                        Isolate();
                        throw;
                    }
                    finally { Memory?.Dispose(); }
                }

                private void Isolate()
                {
                    Memory?.Isolate();
                    var live = new ComObject?[] { Bitmap, OutputView, Texture }.OfType<ComObject>()
                        .Where(static resource => resource.NativePointer != 0).ToArray();
                    if (live.Length != 0)
                    {
                        NativeResourceIsolation.Retain(live);
                    }
                }
            }
        }
    }
}
