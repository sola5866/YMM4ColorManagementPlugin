using SharpGen.Runtime;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.FileSources;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using YukkuriMovieMaker.Plugin.FileSource;

namespace YMM4ColorManagementPlugin.Integration.Sources.FileReads
{
    // キャッシュを共有する別のラッパーからの Update も、同じ画像を変更する処理として扱う。
    internal sealed class StandardVideoSourceOutput(ColorGraphicsSession session, IVideoFileSource selected, IVideoFileSource backend,
        SourceReadRequest request, ulong sourceId, Func<bool> tryEnter, Action exit, Action<StandardVideoSourceOutput> detach) : IColorSourceOutput
    {
        private readonly object gate = new();
        private ColorResult<ColorImageInfo> latest = ColorResult<ColorImageInfo>.FromStatus(ColorStatus.NotUpdated);
        private ColorUpdateId? update;
        private nint publishedImage;
        private bool updating;
        private bool evaluating;
        private bool disposed;
        private bool isolated;

        public ColorStatus UseOutput(ColorOutputAction action, ColorUpdateId? expected = null)
        {
            ArgumentNullException.ThrowIfNull(action);
            if (!tryEnter())
            {
                return ColorStatus.Stopped;
            }

            try { return UseCurrentOutput(action, expected); }
            finally { exit(); }
        }

        private ColorStatus UseCurrentOutput(ColorOutputAction action, ColorUpdateId? expected)
        {
            var access = session.CheckAccess();
            if (access != ColorStatus.Success || session.IsDrawOpen)
            {
                return access == ColorStatus.Success ? ColorStatus.Busy : access;
            }

            lock (gate)
            {
                if (disposed || isolated)
                {
                    return ColorStatus.Stopped;
                }

                if (updating || evaluating)
                {
                    return ColorStatus.Busy;
                }

                if (expected is { } exact && exact.SourceId != sourceId)
                {
                    return ColorStatus.WrongSource;
                }

                if (update is not { } current)
                {
                    return ColorStatus.NotUpdated;
                }

                if (expected is { } expectedUpdate && expectedUpdate != current)
                {
                    return ColorStatus.StaleUpdate;
                }

                if (!latest.TryGet(out var imageInfo))
                {
                    return latest.Status;
                }

                try
                {
                    var image = selected.Output;
                    if (image is null || image.NativePointer == 0 || image.NativePointer != publishedImage)
                    {
                        return ColorStatus.StaleUpdate;
                    }

                    using var retained = new FrameImageHold(image.QueryInterface<ID2D1Image>(), []);
                    evaluating = true;
                    try
                    {
                        // 可変な標準動画は、この評価区間にだけ借り出し、後段への保持を許可しない。
                        return FileGraphBorrow.Use(session, retained, new(imageInfo, current), action,
                            isolateSource: () => isolated = true);
                    }
                    finally { evaluating = false; }
                }
                catch (SharpGenException error)
                {
                    return ColorGraphicsSession.FromNativeError(error.HResult);
                }
            }
        }

        internal INativeVideoUpdateScope? Begin(object caller, ulong revision, Action exitRead)
        {
            lock (gate)
            {
                if (isolated || evaluating || updating)
                {
                    throw new InvalidOperationException("Video Update would overwrite a borrowed or isolated output.");
                }

                if (disposed)
                {
                    return null;
                }

                publishedImage = 0;
                latest = ColorResult<ColorImageInfo>.FromStatus(ColorStatus.NotUpdated);
                update = new(sourceId, revision);
                updating = true;
                return new UpdateObservation(this, ReferenceEquals(selected, caller), exitRead);
            }
        }

        private void Capture()
        {
            if (disposed)
            {
                return;
            }

            var access = session.CheckAccess();
            if (access != ColorStatus.Success)
            {
                latest = ColorResult<ColorImageInfo>.FromStatus(access);
                return;
            }

            var image = selected.Output;
            var publication = (backend as IColorImageOutput)?.OutputColor;
            latest = StandardFileGraph.Describe(session, image, publication, request);
            publishedImage = image?.NativePointer ?? 0;
        }

        internal void CloseIfSelected(object wrapper)
        {
            if (ReferenceEquals(selected, wrapper))
            {
                Dispose();
            }
        }

        public void Dispose()
        {
            bool detachNow;
            lock (gate)
            {
                if (disposed)
                {
                    return;
                }

                if (evaluating)
                {
                    throw new NativeVideoOutputBorrowedException();
                }

                disposed = true;
                detachNow = !updating && !isolated;
            }

            if (detachNow)
            {
                detach(this);
            }
        }

        private sealed class UpdateObservation(StandardVideoSourceOutput owner, bool publish, Action exitRead) : INativeVideoUpdateScope
        {
            public void Complete()
            {
                if (publish)
                {
                    lock (owner.gate)
                    {
                        owner.Capture();
                    }
                }
            }

            public void Fault(Exception error)
            {
                lock (owner.gate)
                {
                    owner.latest = ColorResult<ColorImageInfo>.FromStatus(ColorStatus.Failed, error.Message);
                }
            }

            public void Dispose()
            {
                try
                {
                    bool detachNow;
                    lock (owner.gate)
                    {
                        owner.updating = false;
                        detachNow = owner.disposed && !owner.isolated;
                    }

                    if (detachNow)
                    {
                        owner.RemoveRegistration();
                    }
                }
                finally { exitRead(); }
            }
        }

        private void RemoveRegistration() => detach(this);
    }
}
