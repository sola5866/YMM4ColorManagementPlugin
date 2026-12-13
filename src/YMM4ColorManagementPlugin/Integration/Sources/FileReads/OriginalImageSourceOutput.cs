using System.IO;
using SharpGen.Runtime;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using YukkuriMovieMaker.Plugin;

namespace YMM4ColorManagementPlugin.Integration.Sources.FileReads
{
    internal sealed class OriginalImageSourceOutput(ColorGraphicsSession session, IImageFileSource source,
        IColorManagedImageFileReader reader, SourceReadRequest request, ColorUpdateId update) : IColorSourceOutput
    {
        private readonly ID2D1Bitmap? selected = source.Output;
        private RetainedFileGraph? snapshot;
        private bool disposed;

        public ColorStatus UseOutput(ColorOutputAction action, ColorUpdateId? expected = null)
        {
            ArgumentNullException.ThrowIfNull(action);
            ObjectDisposedException.ThrowIf(disposed, this);
            var status = session.CheckAccess();
            if (status != ColorStatus.Success)
            {
                return status;
            }
            if (session.IsDrawOpen)
            {
                return ColorStatus.Busy;
            }
            if (expected is { } exact && exact != update)
            {
                return exact.SourceId == update.SourceId ? ColorStatus.StaleUpdate : ColorStatus.WrongSource;
            }
            if (selected is null || selected.NativePointer == 0 || !ReferenceEquals(selected, source.Output))
            {
                return ColorStatus.StaleUpdate;
            }
            if (snapshot is not null)
            {
                return snapshot.Use(session, action);
            }

            try
            {
                using var read = reader.Acquire();
                var result = RetainedFileGraph.TryRetain(session, read, request, update);
                if (!result.TryGet(out snapshot))
                {
                    return result.Status;
                }

            }
            catch (SharpGenException error)
            {
                return ColorGraphicsSession.FromNativeError(error.HResult);
            }
            catch (Exception error) when (error is NotSupportedException or InvalidDataException)
            {
                return ColorStatus.Unsupported;
            }
            return snapshot.Use(session, action);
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
