using SharpGen.Runtime;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX;

namespace YMM4ColorManagementPlugin.Integration.Sources.FileReads
{
    internal static class FileGraphBorrow
    {
        internal static ColorStatus Use(ColorGraphicsSession session, FrameImageHold storage, ColorGraphInfo info,
            ColorOutputAction action, FrameBounds? bounds = null, bool canRetainForBrush = false, Action? isolateSource = null)
        {
            bool completionRequired = false;
            bool isolated = false;
            var result = ColorStatus.Failed;
            var completion = ColorStatus.Success;
            try
            {
                result = action(new(storage.Image, info, Isolate, bounds, drawSession: session,
                    onSubmitted: Completed, requiresGpuCompletion: true,
                    onImageAccess: () => completionRequired = true,
                    retainForBrush: canRetainForBrush ? storage.Retain : null));
            }
            catch (SharpGenException error)
            {
                result = ColorGraphicsSession.FromNativeError(error.HResult);
            }
            finally
            {
                if (completionRequired && !isolated)
                {
                    completion = session.CompleteGraphRead();
                    if (completion != ColorStatus.Success)
                    {
                        Isolate();
                    }
                }
            }

            return completion == ColorStatus.Success ? result : completion;

            void Completed() => completionRequired = false;

            void Isolate()
            {
                if (isolated)
                {
                    return;
                }

                // 完了を確認できないときは、共有面を再貸出させずに隔離する。
                isolated = true;
                storage.Retain().Isolate();
                isolateSource?.Invoke();
            }
        }
    }
}
