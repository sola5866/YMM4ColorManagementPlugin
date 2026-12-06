using YMM4ColorManagementPlugin.FileSource.WIC.Connection;
using YMM4ColorManagementPlugin.FileSource.WIC.Decoding.Contracts;
using YMM4ColorManagementPlugin.FileSource.WIC.Decoding.Wic;
using YMM4ColorManagementPlugin.FileSource.WIC.Execution.Memory;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Memory;

namespace YMM4ColorManagementPlugin.FileSource.WIC.ColorManagement.Adapter
{
    internal sealed class WicOriginalImageSourceAdapter : IColorManagedOriginalImageFileSourceAdapter<WICImageFileSourcePlugin>
    {
        public string Name => "WIC original image";

        public IOriginalImageLease? AcquireOriginal(WICImageFileSourcePlugin plugin, OriginalImageReadRequest request)
        {
            if (!OriginalImageMetadataReader.IsSupportedFile(request.FilePath))
            {
                return null;
            }

            request.Cancellation.ThrowIfCancellationRequested();
            var memory = request.CpuMemory ?? throw new InvalidOperationException("WIC host CPU budget unavailable.");
            var budget = new InputCpuMemoryBudget(InputMemoryEndpoint.ForCpu(memory));
            using var reader = new WicImageReader();
            try
            {
                using var lease = reader.AcquireFile(request.FilePath, request.Cancellation, budget);
                var raw = lease.AcquireOriginal(ImageInputConnection.Plan);
                try
                {
                    return new WicOriginalImageLease(raw, memory);
                }
                catch
                {
                    raw.Dispose();
                    throw;
                }
            }
            catch (Exception error) when (WicImageReadFailure.IsUnavailableFile(error))
            {
                return null;
            }
            catch (Exception error) when (WicImageReadFailure.RequiresStandardWic(error))
            {
                throw new OriginalImageRequiresStandardWicException(error.Message, error);
            }
        }
    }
}
