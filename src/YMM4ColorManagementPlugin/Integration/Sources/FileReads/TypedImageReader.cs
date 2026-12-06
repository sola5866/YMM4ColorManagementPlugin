using System.IO;
using SharpGen.Runtime;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using YukkuriMovieMaker.Plugin;

namespace YMM4ColorManagementPlugin.Integration.Sources.FileReads
{
    internal sealed class TypedImageReader(ColorGraphicsSession session, IImageFileSource source,
        IColorManagedImageFileReader reader, SourceReadRequest request, ColorUpdateId update) : IColorFrameReader
    {
        private readonly ID2D1Bitmap? selected = source.Output;
        private FrameLease? snapshot;
        private bool disposed;

        public ColorResult<FrameLease> TryAcquireUpdated(ColorUpdateId? expected = null)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var status = session.CheckAccess();
            if (status != ColorStatus.Success)
            {
                return ColorResult<FrameLease>.FromStatus(status);
            }
            if (expected is { } exact && exact != update)
            {
                return ColorResult<FrameLease>.FromStatus(exact.SourceId == update.SourceId ?
                    ColorStatus.StaleUpdate : ColorStatus.WrongSource);
            }
            if (selected is null || selected.NativePointer == 0 || !ReferenceEquals(selected, source.Output))
            {
                return ColorResult<FrameLease>.FromStatus(ColorStatus.StaleUpdate);
            }
            if (snapshot is not null)
            {
                return ColorResult<FrameLease>.Ok(snapshot.Share());
            }

            try
            {
                using var read = reader.Acquire();
                var result = SourceBitmapFrame.TryRetain(session, read, request, update);
                if (!result.TryGet(out snapshot))
                {
                    return result;
                }

                return ColorResult<FrameLease>.Ok(snapshot.Share());
            }
            catch (SharpGenException error)
            {
                return ColorResult<FrameLease>.FromStatus(ColorGraphicsSession.FromNativeError(error.HResult), error.Message);
            }
            catch (Exception error) when (error is NotSupportedException or InvalidDataException)
            {
                return ColorResult<FrameLease>.FromStatus(ColorStatus.Unsupported, error.Message);
            }
        }

        public void Dispose()
        {
            if (!disposed)
            {
                disposed = true;
                try { snapshot?.Dispose(); }
                finally { reader.Dispose(); }
            }
        }
    }
}
