using YMM4ColorManagementPlugin.PluginApi;
using YukkuriMovieMaker.Player.Video;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    /// <summary>YMM4 の標準更新に先立ち、その更新で使う色付き入力を受け取ります。</summary>
    public interface IColorManagedVideoEffectProcessor : IVideoEffectProcessor
    {
        void SetColorManagedInput(ColorEffectUpdate update);
    }

    /// <summary>元の RGB 符号値と RGB ICC を持つフレームを受け付ける標準処理器です。</summary>
    public interface IIccRgbVideoEffectProcessor : IColorManagedVideoEffectProcessor
    {
    }

    /// <summary>標準更新と色付き出力を一度だけ対応付けます。</summary>
    public sealed class ColorEffectUpdate
    {
        private readonly ColorGraphicsSession session;
        private readonly FrameLease input;
        private readonly Func<ColorManagedFrame, ColorStatus> admitFrame;
        private FrameLease? candidate;
        private bool published;
        private bool closed;

        internal ColorEffectUpdate(ColorGraphicsSession session, ColorUpdateId updateId, FrameLease ownedInput,
            ColorSpace timelineColorSpace, double sdrWhiteNits, Func<ColorManagedFrame, ColorStatus> admitFrame)
        {
            this.session = session;
            input = ownedInput;
            this.admitFrame = admitFrame;
            UpdateId = updateId;
            TimelineColorSpace = timelineColorSpace;
            SdrWhiteNits = sdrWhiteNits;
        }

        public ColorUpdateId UpdateId { get; }

        public FrameLease Input
        {
            get
            {
                var status = Status();
                if (status != ColorStatus.Success)
                {
                    throw new InvalidOperationException($"カラーマネジメントエフェクトの入力を利用できません ({status})。");
                }

                return input;
            }
        }

        public ColorSpace TimelineColorSpace { get; }

        public double SdrWhiteNits { get; }

        public ColorStatus Publish(FrameLease output)
        {
            ArgumentNullException.ThrowIfNull(output);
            var status = Admission();
            if (status != ColorStatus.Success)
            {
                return status;
            }

            var retained = output.TryRetainPublication(session, UpdateId);
            if (retained.TryGet(out var frame))
            {
                try
                {
                    status = admitFrame(frame.Frame);
                    if (status != ColorStatus.Success)
                    {
                        return status;
                    }

                    candidate = frame;
                    published = true;
                    frame = null;
                }
                finally
                {
                    frame?.Dispose();
                }
            }

            return retained.Status;
        }

        public ColorStatus PublishEmpty()
        {
            var status = Admission();
            if (status == ColorStatus.Success)
            {
                published = true;
            }

            return status;
        }

        internal ColorResult<FrameLease> CloseAndTakePublished()
        {
            var status = Status();
            if (status != ColorStatus.Success)
            {
                return ColorResult<FrameLease>.FromStatus(status);
            }

            Volatile.Write(ref closed, true);
            var output = candidate;
            candidate = null;
            try
            {
                input.Dispose();
            }
            catch
            {
                output?.Dispose();
                throw;
            }

            if (output is not null)
            {
                return ColorResult<FrameLease>.Ok(output);
            }

            return ColorResult<FrameLease>.FromStatus(published ? ColorStatus.NoOutput : ColorStatus.NotUpdated);
        }

        internal void Abort()
        {
            if (closed)
            {
                return;
            }

            Volatile.Write(ref closed, true);
            try
            {
                candidate?.Dispose();
            }
            finally
            {
                candidate = null;
                input.Dispose();
            }
        }

        private ColorStatus Admission()
        {
            var status = Status();
            return status == ColorStatus.Success && published ? ColorStatus.Busy : status;
        }

        private ColorStatus Status() => Volatile.Read(ref closed) ? ColorStatus.StaleUpdate
            : !session.IsDrawingThread ? ColorStatus.WrongThread : session.CheckAccess();
    }
}
