using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.Integration.Composition.Timeline;
using YMM4ColorManagementPlugin.Integration.Sources;
using YMM4ColorManagementPlugin.Integration.Sources.FileInputs;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Acquisition;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.FileSource;

namespace YMM4ColorManagementPlugin.Integration.Sources.FileReads
{
    internal sealed class AdmittedImageFileReader(Func<bool> tryEnter, Action exit, IColorManagedImageFileReader reader)
        : IColorManagedImageFileReader
    {
        private readonly object readGate = new();
        private IColorManagedImageFileReader? attached = reader;

        public IGpuRgbRead Acquire()
        {
            if (!tryEnter())
            {
                throw new ObjectDisposedException(nameof(NativeTimelineCompositionConnection));
            }

            try
            {
                lock (readGate)
                {
                    return (attached ?? throw new ObjectDisposedException(nameof(AdmittedImageFileReader))).Acquire();
                }
            }
            finally { exit(); }
        }

        public void Dispose()
        {
            lock (readGate)
            {
                var returned = attached;
                attached = null;
                returned?.Dispose();
            }
        }
    }
}
