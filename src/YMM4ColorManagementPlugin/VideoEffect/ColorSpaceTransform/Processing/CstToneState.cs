// 最後に受理したトーン計画と拒否理由を改訂番号で管理し、設定変更や経路変更で必要な項目を無効にする。
namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Processing
{
    internal sealed class CstToneState
    {
        internal long Revision;
        internal bool HasAccepted, InvalidSaved, PreviewRejected;
        internal string? Error;
        internal (float Peak, float Output, float Knee, float Scale, float Coefficient, float Mix, int Mode)? Accepted;
        internal (long Host, long Project)? Project;
        internal void SettingsChanged(bool clear)
        {
            Interlocked.Increment(ref Revision);
            if (clear)
            {
                Accepted = null;
                HasAccepted = false;
            }
            Error = null;
            PreviewRejected = false;
            InvalidSaved = false;
        }
        internal void Reset()
        {
            Interlocked.Increment(ref Revision);
            Accepted = null;
            HasAccepted = false;
            Project = null;
            Error = null;
            PreviewRejected = false;
            InvalidSaved = false;
        }
        internal static MobiusToneMappingPlan? Decode((float Peak, float Output, float Knee, float Scale, float Coefficient, float Mix, int Mode)? value)
            => value is { } v ? new(v.Peak, v.Output, v.Knee, v.Scale, v.Coefficient, v.Mix, v.Mode) : null;
        internal static (float, float, float, float, float, float, int)? Encode(MobiusToneMappingPlan? p) => p is null ? null : (p.Peak, p.Output, p.Knee, p.Scale, p.Coefficient, p.ChannelMix, p.Mode);
    }
}
