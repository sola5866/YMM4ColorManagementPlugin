using YMM4ColorManagementPlugin.ColorPipeline.Frames.State;
using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YukkuriMovieMaker.Player.Video;
using YMM4ColorManagementPlugin.ColorPipeline.Frames;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Integration.VideoEffects.Updates
{
    /// <summary>同じフレームで受理した候補の色情報を、ネイティブ処理の境界で運びます。
    /// 不変の値であり、画像を所有せず Update の権限も延長しません。</summary>
    internal static class NativeEffectColorMetadata
    {
        private const string name = "YMM4ColorManagementPlugin.Integration.AcceptedColor";
        private sealed record Accepted(FrameExecutionToken Token, ColorFrameInfo Info, EffectColorState Color);
        internal static DrawDescription Attach(DrawDescription description, FrameExecutionToken token, ColorFrameInfo header, EffectColorState color,
            bool allowEncoded = false)
        {
            if (!Open(token) || header.Frame != token.Frame || header.Context != token.Context ||
                (!allowEncoded && (!header.PixelEncoding.IsCanonical || header.Stage != FrameStage.CanonicalWorking)) ||
                header.Effect is not { } effect || effect.ContextGeneration != color.ContextGeneration)
            {
                throw new InvalidOperationException("Native color metadata requires the exact accepted canonical candidate.");
            }

            return description.SetCustomValue(new Accepted(token, header, color), name);
        }
        internal static bool TryRead(DrawDescription description, FrameExecutionToken token, ColorFrameInfo actualInput, out EffectColorState? color)
        {
            color = null;
            if (!Open(token) || !description.TryGetCustomValue<Accepted>(out var value, name) || value is null ||
                !ReferenceEquals(value.Token, token) || !FrameBorrow.Matches(value.Info, actualInput))
            {
                return false;
            }

            color = value.Color;
            return true;
        }
        private static bool Open(FrameExecutionToken token) => token.ThreadIdentity == Environment.CurrentManagedThreadId &&
            !token.IsFaulted && token.RetirementSucceeded is null;
    }
}
