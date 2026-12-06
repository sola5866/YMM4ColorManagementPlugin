using YMM4ColorManagementPlugin.ColorModel.Presets;
using YMM4ColorManagementPlugin.FileSource.WIC.Decoding.Wic;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YMM4ColorManagementPlugin.PluginApi.Frames;

namespace YMM4ColorManagementPlugin.FileSource.WIC.ColorManagement.Adapter
{
    internal sealed class WicOriginalImageLease : ITrustedOriginalImageLease
    {
        private OriginalImagePixels? owner;
        private readonly ICpuResourceMemoryAllocation? claim;

        internal WicOriginalImageLease(OriginalImagePixels raw, ICpuResourceMemoryBudget memory)
        {
            var icc = raw.Icc;
            var reservation = icc.IsEmpty ? null : memory.Reserve(checked(2L * icc.Length), "original-image-description");
            try
            {
                var color = icc.IsEmpty
                    ? new OriginalImageSourceColor(new ColorEncoding(SharedColorPresetCatalog.GetBuiltIn().GetDocument("bt709-d65-srgb")
                        .Reference(DefinitionScope.Catalog), new()))
                    : new OriginalImageSourceColor(icc.ToArray());
                Description = new(raw.Width, raw.Height, Enum.Parse<ImageDeviceColorModel>(raw.Model), raw.SampleDepth,
                    raw.OriginalIndexDepth, raw.OriginalGray, Enum.Parse<AlphaMode>(raw.SampleAlpha), raw.AcquisitionId, color)
                {
                    OriginalAlpha = Enum.Parse<AlphaMode>(raw.OriginalAlpha)
                };
                reservation?.Commit();
                claim = reservation;
                owner = raw;
            }
            catch { reservation?.Dispose(); throw; }
        }

        private OriginalImagePixels Current => Volatile.Read(ref owner) ?? throw new ObjectDisposedException(nameof(WicOriginalImageLease));
        public OriginalImageDescription Description
        {
            get;
        }
        public Func<string, (string Route, object? Execute, string? Reason)>? SelectRenderRoute => Current.SelectRenderRoute;
        public ReadOnlyMemory<ushort> Samples => Current.Samples;
        public ReadOnlyMemory<ushort> SeparateAlpha => Current.SeparateAlpha;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref owner, null) is not { } raw)
            {
                return;
            }

            try
            {
                raw.Dispose();
            }
            finally { claim?.Dispose(); }
        }
    }
}
