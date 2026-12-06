using System.Diagnostics;
using System.Reflection;
using HarmonyLib;
using YukkuriMovieMaker.Project;

namespace YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.HostLifecycle
{
    /// <summary>受付済みの処理が、所有者の終了で結果を渡せなくなったことを示します。</summary>
    internal sealed class NativeOwnerRetiredException(string message, Exception? cause = null)
        : OperationCanceledException(message, cause)
    {
        internal static bool IsRetirement(Exception? error) => error switch
        {
            NativeOwnerRetiredException or PluginApi.FileSource.VideoSourceOwnerRetiredException => true,
            AggregateException aggregate => aggregate.InnerExceptions.Count > 0 &&
                aggregate.InnerExceptions.All(IsRetirement),
            // YMM4 のアイテム更新は元の例外を System.Exception で包む。
            { } wrapper when wrapper.GetType() == typeof(Exception) => IsRetirement(wrapper.InnerException),
            _ => false,
        };
    }

    internal static class NativePreviewOwnerRetirement
    {
        private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly Type player = typeof(Project).Assembly.GetType("YukkuriMovieMaker.Player.TimelineVideoPlayer", true)!;
        private static readonly FieldInfo? disposeStarted = player.GetField("disposeStarted", Instance | BindingFlags.DeclaredOnly);
        private static readonly Type? sourceThread = player.Assembly.GetType("YukkuriMovieMaker.Player.TimelinePlayerExceptionThrownEventArgs+SourceThread");
        private static readonly object? videoThread = sourceThread?.GetField("Video", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);

        internal static void Install(Harmony harmony)
        {
            var audioPlayer = player.BaseType;
            var report = sourceThread is { IsEnum: true } && audioPlayer?.FullName == "YukkuriMovieMaker.Player.TimelineAudioPlayer"
                ? audioPlayer.GetMethod("OnExceptionThrown", Instance | BindingFlags.DeclaredOnly, [sourceThread, typeof(Exception)])
                : null;
            if (disposeStarted?.FieldType != typeof(int) || report?.ReturnType != typeof(void) || videoThread is null)
            {
                Trace.WriteLine("Color Management: native preview retirement reporting boundary unavailable.");
                return;
            }

            harmony.Patch(report, prefix: new HarmonyMethod(typeof(NativePreviewOwnerRetirement), nameof(ReportFailure)));
        }

        // プレビュータスクが描画資源を返した後に呼び出される報告入口を使う。
        // 破棄中のプレイヤーでも、実際の更新失敗や返却失敗は YMM4 に渡す。
        private static bool ReportFailure(object __instance, object __0, Exception __1)
            => !Equals(__0, videoThread) || !player.IsInstanceOfType(__instance) ||
                !ShouldSkip(__1, (int)disposeStarted!.GetValue(__instance)!);

        internal static bool ShouldSkip(Exception error, int disposeStarted)
            => disposeStarted != 0 && NativeOwnerRetiredException.IsRetirement(error);
    }
}
