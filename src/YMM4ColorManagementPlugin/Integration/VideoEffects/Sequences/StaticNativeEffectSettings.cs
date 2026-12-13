using System.Reflection;
using Color = System.Windows.Media.Color;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin.Brush;
using YukkuriMovieMaker.Plugin.Effects;
using YukkuriMovieMaker.Project.Effects;
using YukkuriMovieMaker.Project.Items;

namespace YMM4ColorManagementPlugin.Integration.VideoEffects.Sequences
{
    // 標準処理器の公開設定から、時間に依存しないと確認できる構成だけを受け付ける。
    internal static class StaticNativeEffectSettings
    {
        // YMM4 4.58.0.0 の通常版と Lite で、標準エフェクトと単色ブラシの実装を照合した。
        private static readonly Guid movieMakerBuild = new("67d4951f-148c-4231-9e19-c59a0e74edf5");
        private static readonly Guid movieMakerLiteBuild = new("cfc2efd4-8de1-427a-ac3b-29a043ed0f90");
        private static readonly Guid communityBuild = new("7527d18f-cb87-47b0-9bf0-b2df877a17b6");
        private static readonly Guid communityLiteBuild = new("fdc173a8-eac1-4d36-a9b2-c65d5b1fa294");
        private const string ColorCorrectionType =
            "YukkuriMovieMaker.Plugin.Community.Effect.Video.ColorCorrection.ColorCorrectionEffect";
        private static readonly string[] colorProperties = ["Lightness", "Contrast", "HueRotation", "Brightness", "Saturation"];

        internal abstract record State;
        internal sealed record Step(NativeEffectSequence.Entry Entry, State Settings);

        // 4.58.0.0 の合成オフグループは、この処理器で DrawDescription の配置を更新する。
        // 画素については呼び出し元が今回の入力と出力が同じ画像であることも照合する。
        internal static bool IsGroupPlacement(NativeEffectSequence.Entry entry, Type processorType)
            => entry.IsNonCompositeGroup
                && processorType == typeof(YukkuriMovieMaker.Player.Video.Effects.GroupedDrawingEffect)
                && IsVerifiedMovieMakerModule(processorType.Module)
                && entry.Effect.GetType().FullName == "YukkuriMovieMaker.Project.Effects.GroupedDrawingEffect"
                && entry.Effect.GetType().Module == processorType.Module;
        private sealed record OutlineState(double Thickness, double Blur, double Quality, double Smoothness,
            double X, double Y, double Opacity, double Zoom, double Rotation, bool OutlineOnly, bool Angular, Color Color) : State;
        private sealed record ShadowState(double X, double Y, double Opacity, double Zoom, double Angle, double Blur,
            bool RotateAtCenter, Color Color) : State;
        private sealed record CorrectionState(double Lightness, double Contrast, double Hue, double Brightness,
            double Saturation) : State;

        internal static State? Observe(IVideoEffect effect)
        {
            if (!effect.IsEnabled)
            {
                return null;
            }

            var type = effect.GetType();
            if (type == typeof(OutlineEffect) && IsVerifiedMovieMakerModule(type.Module))
            {
                var outline = (OutlineEffect)effect;
                if (SolidColor(outline.StrokeBrush) is { } color &&
                    Read([outline.StrokeThickness, outline.Blur, outline.Quality, outline.Smoothness, outline.X,
                        outline.Y, outline.Opacity, outline.Zoom, outline.Rotation]) is { } values)
                {
                    return new OutlineState(values[0], values[1], values[2], values[3], values[4], values[5],
                        values[6], values[7], values[8], outline.IsOutlineOnly, outline.IsAngular, color);
                }
            }
            if (type == typeof(ShadowEffect) && IsVerifiedMovieMakerModule(type.Module))
            {
                var shadow = (ShadowEffect)effect;
                if (SolidColor(shadow.Brush) is { } color &&
                    Read([shadow.X, shadow.Y, shadow.Opacity, shadow.Zoom, shadow.Angle, shadow.Blur]) is { } values)
                {
                    return new ShadowState(values[0], values[1], values[2], values[3], values[4], values[5],
                        shadow.IsRotateAtCenter, color);
                }
            }
            if (type.FullName == ColorCorrectionType && IsVerifiedCommunityModule(type.Module) &&
                Read(colorProperties.Select(name => type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance)
                    ?.GetValue(effect) as Animation).ToArray()) is { } correction)
            {
                return new CorrectionState(correction[0], correction[1], correction[2], correction[3], correction[4]);
            }

            return null;
        }

        internal static Step[] ReadPrefix(IItem item, IReadOnlyList<NativeEffectSequence.Entry> entries)
        {
            var steps = new List<Step>();
            var spatial = false;
            foreach (var entry in entries)
            {
                if (!ReferenceEquals(entry.TimeSource, item) || Observe(entry.Effect) is not { } state)
                {
                    break;
                }

                steps.Add(new(entry, state));
                spatial |= state is OutlineState or ShadowState;
            }
            return spatial ? [.. steps] : [];
        }

        private static Color? SolidColor(Brush? brush)
            => brush is { Type: { } type, Parameter: SolidColorBrushParameter color } &&
                type.FullName == "YukkuriMovieMaker.Plugin.Brush.SolidColorBrushPlugin" &&
                IsVerifiedMovieMakerModule(type.Module) &&
                color.GetType() == typeof(SolidColorBrushParameter) ? color.Color : null;

        private static bool IsVerifiedMovieMakerModule(Module module)
        {
            var id = module.ModuleVersionId;
            return id == movieMakerBuild || id == movieMakerLiteBuild;
        }

        private static bool IsVerifiedCommunityModule(Module module)
        {
            var id = module.ModuleVersionId;
            return id == communityBuild || id == communityLiteBuild;
        }

        private static double[]? Read(Animation?[] animations)
        {
            var values = new double[animations.Length];
            for (var index = 0; index < values.Length; index++)
            {
                var animation = animations[index];
                if (animation is not { AnimationType: AnimationType.なし, Values.Count: 1, HasErrors: false })
                {
                    return null;
                }

                var value = animation.GetFirstValue();
                if (!double.IsFinite(value))
                {
                    return null;
                }

                values[index] = value;
            }
            return values;
        }
    }
}
