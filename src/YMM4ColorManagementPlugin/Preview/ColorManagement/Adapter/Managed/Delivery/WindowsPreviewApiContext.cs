using YMM4ColorManagementPlugin.PluginApi.Preview;
using YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.Rendering;
using System.Runtime.CompilerServices;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.Delivery
{
    internal static class WindowsPreviewApiContext
    {
        private static readonly ConditionalWeakTable<object, Holder> Values = [];
        private sealed class Holder(
            PreviewFrameContext value,
            INativePreviewFrameTransform frameTransform)
        {
            public readonly PreviewFrameContext Value = value;
            public readonly INativePreviewFrameTransform FrameTransform = frameTransform;
            public readonly PreviewToneMappingState ToneMapping = CreateToneMapping(value.ToneMapping);

            private static PreviewToneMappingState CreateToneMapping(PreviewToneMappingSnapshot policy) =>
                new(policy.Settings.Method, policy.Settings.DisplayPeakLuminanceNits, policy.Generation);
        }

        public static void Set(
            object timelineSource,
            PreviewFrameContext value,
            INativePreviewFrameTransform frameTransform)
        {
            // フレーム方針は公開 API から読み取り専用で借り受ける。
            // 受け取った値は当該フレームに使い、編集画面と共用する設定ストアには反映しない。
            var holder = new Holder(value, frameTransform);
            Values.Remove(timelineSource);
            Values.Add(timelineSource, holder);
        }

        public static PreviewFrameContext Get(object timelineSource) =>
            Values.TryGetValue(timelineSource, out var value)
                ? value.Value
                : throw new InvalidOperationException("The typed Preview API context is unavailable.");

        public static INativePreviewFrameTransform GetFrameTransform(object timelineSource) =>
            Values.TryGetValue(timelineSource, out var value)
                ? value.FrameTransform
                : throw new InvalidOperationException("The typed Preview API context is unavailable.");

        public static PreviewToneMappingState GetToneMapping(object timelineSource) =>
            Values.TryGetValue(timelineSource, out var value)
                ? value.ToneMapping
                : throw new InvalidOperationException("The typed Preview API context is unavailable.");

        public static void Remove(object timelineSource) => Values.Remove(timelineSource);

    }
}
