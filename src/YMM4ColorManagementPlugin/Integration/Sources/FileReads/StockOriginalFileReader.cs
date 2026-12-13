using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.Integration.Composition;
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
    internal sealed class StockOriginalFileReader(HostComposition host, StockBitmapProvenance bitmapProvenance, IImageFileSource selected,
        IGraphicsDevicesAndContext devices, ID2D1Bitmap bitmap, string path) : IColorManagedImageFileReader
    {
        // 取得後に受付が閉じても、接続時に使えた ICC 変換は完了させる。
        private readonly bool canConvertIcc = host.Api?.Transform is not null;
        private DirectXCompletedOriginalImage? original;
        private ResolvedRgbColor? color;

        public IGpuRgbRead Acquire()
        {
            RequireCurrent();
            if (original is null)
            {
                var context = devices.DeviceContext;
                var request = new ImageSourceAttachRequest(host.Identities.Get(selected), path, 1,
                    DirectXFrameInputLease.ContextStamp(context, 1), CancellationToken.None)
                {
                    CpuMemory = host.CpuMemory
                };
                using var read = bitmapProvenance.BorrowOriginal(selected, devices, host.Registry,
                    host.Registry.CaptureSnapshot(), request);
                if (!canConvertIcc && read.Description.SourceColor.Kind == OriginalImageColorKind.EmbeddedIcc)
                {
                    throw new NotSupportedException("feature-disabled");
                }

                using var factory = new DirectXImageFrameFactory(context);
                using var prepared = bitmapProvenance.TakePreparedOriginal(bitmap);
                using var identity = new DirectXFrameIdentityOwner(context);
                var completed = prepared?.MatchesPreparedInput(identity, context, read.Description) == true
                    ? prepared.Retain() : factory.CreateOriginalImage(read.Storage, request.Cancellation, RequireBorrow);
                try
                {
                    var description = completed.Description;
                    var plan = ResolvedRgbEncodingPlan.Create(SourceRgbDescriptionResolver.View(description), description.Encoding.Definition!,
                        new EncodingParameters(description.Pixels.ReferenceWhite), description.Pixels.ReferenceWhite, description.Pixels.NominalPeak);
                    var resultColor = plan.DescribeResolved(description.Semantics.ReferenceKind, description.Semantics.Luminance, description.Pixels.Alpha);
                    RequireBorrow();
                    if (!read.TryCommit())
                    {
                        throw new InvalidOperationException("The original file image read could not be committed.");
                    }

                    color = resultColor;
                    original = completed;
                    completed = null;
                }
                finally { completed?.Dispose(); }

                void RequireBorrow()
                {
                    RequireCurrent();
                    read.RequireCurrent();
                }
            }
            return original.CreateFileRead(color!);
        }

        private void RequireCurrent()
        {
            if (!bitmapProvenance.IsObservedStock(selected, devices) || !ReferenceEquals(selected.Output, bitmap))
            {
                throw new InvalidOperationException("The standard file image changed after the reader was attached.");
            }
        }

        public void Dispose()
        {
            var returned = original;
            original = null;
            returned?.Dispose();
        }
    }
}
