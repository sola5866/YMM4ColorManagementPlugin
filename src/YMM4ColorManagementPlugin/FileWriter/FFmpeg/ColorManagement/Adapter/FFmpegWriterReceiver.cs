
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Execution;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.FileWriter;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Memory;
using YMM4ColorManagementPlugin.Rendering.DirectX.Writers;
using YukkuriMovieMaker.Plugin.FileWriter;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.ColorManagement.Adapter
{
    internal sealed class FFmpegWriterReceiver(FfmpegWriterSession session) : IVideoFileWriter3, IColorVideoFileWriter, IWriterHostServices
    {
        private RgbWriterFrameValidation? validator;
        private VideoFileWriterColorContext? hostServices;
        private ColorFrameInfo? first;
        private IResourceMemoryHost? memoryHost;
        private long sequence;

        public VideoFileWriterSupportedStreams SupportedStreams => session.SupportedStreams;
        public bool IsGpuFrameSupported => true;
        public TimelineRgbSpace VideoInput => TimelineRgbSpace.ProjectOutput;
        public Task Completion => session.Completion;

        void IWriterHostServices.UseHostServices(VideoFileWriterColorContext context) => hostServices = context;

        public void PrepareColor(ColorWriterSessionInfo info, CancellationToken token)
        {
            var context = hostServices ?? throw new InvalidOperationException("Writer host services unavailable.");
            var (width, height, fps) = session.GetInputInfo();
            var output = context.ProjectColor.OutputColor;
            validator = new(context, width, height, fps, useProjectOutput: true);
            memoryHost = context.ResourceMemory ?? throw new InvalidOperationException("Writer host memory unavailable.");
            session.Attach(context.Width, context.Height, output.ColorSpaceId, info.ProjectOutput.SdrWhiteNits,
                info.ProjectOutput.TargetPeakNits, token, null, CreateMemory);
        }

        public void WriteColorManagedVideo(ColorBitmapView frame)
        {
            var active = validator ?? throw new InvalidOperationException("Writer input not attached.");
            var borrowed = frame.Borrow;
            var issued = borrowed.Issued;
            active.Validate(issued, borrowed.FrameIndex, borrowed.Sequence, sequence);
            first ??= issued;
            // コピーが完了したことを確認できないときは、コピー元も隔離する。
            session.WriteNativeFrame(frame.Bitmap, borrowed.FrameIndex, borrowed.Sequence,
                issued.Context.DeviceGeneration, borrowed.Quarantine);
            active.Commit(issued, borrowed.FrameIndex);
            sequence++;
        }

        public void CompleteInput() => session.FinalizeOutput();
        public void CommitOutput() => session.CommitOutput();
        public void AbortOutput(Exception? error) => session.AbortOutput(error);
        public void Dispose() => session.DisposeManaged();

        [Obsolete("Use IVideoFileWriter2.WriteVideo(ID2D1Bitmap1) for GPU frames.")]
        public void WriteVideo(byte[] frame) => session.WriteVideo(frame);

        public void WriteVideo(ID2D1Bitmap1 frame) => session.WriteVideo(frame);
        public void WriteAudio(float[] samples) => session.WriteAudio(samples);

        internal object GetTransformInput(ID3D11Device device)
            => (first ?? throw new InvalidOperationException("Writer color input absent."), Capacity(device));

        private IGpuResourceMemoryBudget Capacity(ID3D11Device device)
            => DirectXResourceMemory.For(device, host: memoryHost ?? throw new InvalidOperationException("Writer host memory unavailable."))
                ?? throw new InvalidOperationException("Writer adapter memory unavailable.");

        private object[] CreateMemory(ID3D11Device device)
        {
            var budget = Capacity(device);
            return [
                (Func<long, long, string, (Action, Action, Action)>)((local, staging, purpose) =>
                    Wrap(DirectXResourceMemory.Reserve(budget, local, staging, purpose)!)),
                (Func<long, string, (Action, Action, Action)>)((bytes, purpose) => Wrap(budget.Cpu.Reserve(bytes, purpose))),
                (Func<int, string, byte[]>)budget.Cpu.AllocateBytes,
            ];

            static (Action, Action, Action) Wrap(IResourceMemoryAllocation value) => (value.Commit, value.Isolate, value.Dispose);
        }
    }
}
