using SharpGen.Runtime;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using YukkuriMovieMaker.Player.Video;

namespace YMM4ColorManagementPlugin.Integration.Sources.TimelineReads
{
    internal sealed class TimelineSourceOutput(ColorGraphicsSession session, ITimelineSource source,
        UpdatedTimelineSourceAccess access, TimelineRgbSpace space) : IColorSourceOutput, IExternalColorDrawing
    {
        private IDisposable? registration = access.RegisterGraphReader(source, session, space);
        private int disposed;

        public ColorStatus UseOutput(ColorOutputAction action, ColorUpdateId? expected = null)
        {
            ArgumentNullException.ThrowIfNull(action);

            try
            {
                if (space == TimelineRgbSpace.Timeline)
                {
                    var result = TryBorrow(expected, externalDraw: false, out var borrow);
                    using (borrow)
                    {
                        return result == ColorStatus.Success ? action(borrow!.View) : result;
                    }
                }

                var status = CheckBorrowAccess();
                if (status != ColorStatus.Success)
                {
                    return status;
                }

                return access.UseOutput(source, session, space, expected, action);
            }
            catch (SharpGenException error)
            {
                return ColorGraphicsSession.FromNativeError(error.HResult);
            }
            catch (TimeoutException)
            {
                return ColorStatus.TimedOut;
            }
        }

        public ColorStatus CheckAccess() => CheckBorrowAccess();

        public ColorResult<IExternalColorDrawScope> OpenExternalDraw(ColorUpdateId? expected = null)
        {
            var status = TryBorrow(expected, externalDraw: true, out var borrow);
            return status == ColorStatus.Success
                ? session.OpenExternalDraw(borrow!)
                : ColorResult<IExternalColorDrawScope>.FromStatus(status);
        }

        private ColorStatus TryBorrow(ColorUpdateId? expected, bool externalDraw, out ColorDrawSourceBorrow? borrow)
        {
            borrow = null;
            var status = CheckBorrowAccess();
            if (status != ColorStatus.Success)
            {
                return status;
            }

            if (space != TimelineRgbSpace.Timeline)
            {
                return ColorStatus.Unsupported;
            }

            try
            {
                return access.TryBorrowForDraw(source, session, expected, externalDraw, out borrow);
            }
            catch (SharpGenException error)
            {
                return ColorGraphicsSession.FromNativeError(error.HResult);
            }
            catch (TimeoutException)
            {
                return ColorStatus.TimedOut;
            }
        }

        private ColorStatus CheckBorrowAccess()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            var status = session.CheckAccess();
            return status == ColorStatus.Success && session.IsDrawOpen ? ColorStatus.Busy : status;
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref disposed, 1);
            Interlocked.Exchange(ref registration, null)?.Dispose();
        }
    }
}
