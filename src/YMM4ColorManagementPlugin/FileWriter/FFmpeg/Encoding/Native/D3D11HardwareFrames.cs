using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using Vortice.Direct3D11;
using Vortice.DXGI;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Runtime;
using static FFmpeg.AutoGen.ffmpeg;
using Device = Vortice.Direct3D11.ID3D11Device;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Native
{
    /// <summary>ジョブの開始時に個別の P010 面を確保し、エンコーダーが参照を返した面だけを再利用します。</summary>
    internal sealed unsafe class D3D11HardwareFrames : IDisposable
    {
        private readonly AVFrame*[] surfaces;
        private readonly NativeTextureTarget[] targets;
        private AVBufferRef* deviceContext;
        private AVBufferRef* frameContext;
        private AVFrame* input;
        private int next;

        internal D3D11HardwareFrames(Device device, int width, int height, int limit)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
            surfaces = new AVFrame*[limit];
            targets = new NativeTextureTarget[limit];
            try
            {
                deviceContext = av_hwdevice_ctx_alloc(AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA);
                if (deviceContext == null)
                {
                    throw new OutOfMemoryException();
                }

                // FFmpeg に渡す参照はホストが所有する参照と分け、AVHWDeviceContext の解放時に返す。
                var nativeDevice = (AVD3D11VADeviceContext*)((AVHWDeviceContext*)deviceContext->data)->hwctx;
                Marshal.AddRef(device.NativePointer);
                nativeDevice->device = (global::FFmpeg.AutoGen.ID3D11Device*)device.NativePointer;
                NativeEncodingError.CheckD3D11DeviceInitialization(av_hwdevice_ctx_init(deviceContext));

                frameContext = av_hwframe_ctx_alloc(deviceContext);
                if (frameContext == null)
                {
                    throw new OutOfMemoryException();
                }

                var frames = (AVHWFramesContext*)frameContext->data;
                frames->format = AVPixelFormat.AV_PIX_FMT_D3D11;
                frames->sw_format = AVPixelFormat.AV_PIX_FMT_P010LE;
                frames->width = width;
                frames->height = height;
                frames->initial_pool_size = 0;
                ((AVD3D11VAFramesContext*)frames->hwctx)->BindFlags = (uint)BindFlags.UnorderedAccess;
                NativeEncodingError.CheckCapability(av_hwframe_ctx_init(frameContext), "D3D11VA P010 frames");

                input = AllocateFrame();
                for (int i = 0; i < limit; i++)
                {
                    surfaces[i] = AllocateFrame();
                    NativeEncodingError.CheckCapability(av_hwframe_get_buffer(frameContext, surfaces[i], 0), "P010 surface");
                    targets[i] = CreateViews(device, surfaces[i], width, height);
                }
            }
            catch (Exception primary)
            {
                NativeEncodingError.Rollback(primary, Dispose);
                throw;
            }
        }

        internal AVBufferRef* Context => frameContext;
        internal AVFrame* Input => input;
        internal bool HasInput => input->buf[0] != null;

        internal bool TryAcquire(out NativeTextureTarget target)
        {
            // 各面を所有する参照が1本だけになった時点で書き込める。送信用の参照は受理まで維持する。
            for (int i = 0; i < surfaces.Length; i++)
            {
                int slot = next;
                next = (next + 1) % surfaces.Length;
                if (av_frame_is_writable(surfaces[slot]) == 0)
                {
                    continue;
                }

                NativeEncodingError.CheckCapability(av_frame_ref(input, surfaces[slot]), "P010 frame reference");
                target = targets[slot];
                return true;
            }
            target = default;
            return false;
        }

        private static AVFrame* AllocateFrame()
        {
            var frame = av_frame_alloc();
            return frame != null ? frame : throw new OutOfMemoryException();
        }

        private static NativeTextureTarget CreateViews(Device device, AVFrame* surface, int width, int height)
        {
            nint pointer = (nint)surface->data[0];
            if (pointer == 0 || surface->data[1] != null)
            {
                throw new NotSupportedException("Expected an individual D3D11 texture.");
            }

            Marshal.AddRef(pointer);
            using var texture = new Vortice.Direct3D11.ID3D11Texture2D(pointer);
            var description = texture.Description;
            if (description.Width != width || description.Height != height || description.ArraySize != 1 || description.Format != Format.P010)
            {
                throw new NotSupportedException("Unexpected D3D11VA P010 surface layout.");
            }

            ID3D11UnorderedAccessView Create(Format format) => device.CreateUnorderedAccessView(texture,
                new UnorderedAccessViewDescription(UnorderedAccessViewDimension.Texture2DArray, format, firstArraySlice: 0, arraySize: 1));
            var luma = Create(Format.R16_UNorm);
            try
            {
                return new(luma, Create(Format.R16G16_UNorm));
            }
            catch
            {
                luma.Dispose();
                throw;
            }
        }

        internal int SurfaceCount => surfaces.Length;
        internal nint DeviceReference => (nint)deviceContext;
        internal int AvailableSurfaces
        {
            get
            {
                int count = 0;
                foreach (var frame in surfaces)
                {
                    if (frame != null && av_frame_is_writable(frame) != 0)
                    {
                        count++;
                    }
                }
                return count;
            }
        }

        internal nint[] GetSurfacePointers()
        {
            var pointers = new nint[surfaces.Length];
            for (int i = 0; i < surfaces.Length; i++)
            {
                pointers[i] = (nint)surfaces[i]->data[0];
            }
            return pointers;
        }

        public void Dispose()
        {
            var pending = input;
            input = null;
            av_frame_free(&pending);
            for (int i = surfaces.Length - 1; i >= 0; i--)
            {
                targets[i].Chroma?.Dispose();
                targets[i].Luma?.Dispose();
                targets[i] = default;
                var frame = surfaces[i];
                surfaces[i] = null;
                av_frame_free(&frame);
            }
            var frames = frameContext;
            frameContext = null;
            av_buffer_unref(&frames);
            var device = deviceContext;
            deviceContext = null;
            av_buffer_unref(&device);
        }
    }
}
