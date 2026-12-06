using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace YMM4ColorManagementPlugin.Preview.Diagnostics
{
    internal static class WindowsProbeLog
    {
        private static readonly object ShutdownGate = new();
        private static readonly string SessionId = Guid.NewGuid().ToString("N");
        private static int shutdownEvents;
        private static bool identitiesWritten;

        public static void Info(string message) => Trace.WriteLine(message, "YMM4ColorManagementPlugin.Preview.ColorManagement");

        // 設定で有効にした場合に限り、上限を設けて識別値や診断文字列を記録する。
        // ホストオブジェクトや COM ラッパーの参照を保持せず、診断が失敗してもネイティブ資源の後片付けを続ける。
        internal static void Shutdown(string stage, object? owner = null, string? detail = null)
        {
            var directory = Environment.GetEnvironmentVariable("YMM4_SHUTDOWN_DIAGNOSTICS_DIRECTORY");
            if (string.IsNullOrWhiteSpace(directory))
            {
                return;
            }

            try
            {
                lock (ShutdownGate)
                {
                    if (shutdownEvents++ >= 4096)
                    {
                        return;
                    }

                    Directory.CreateDirectory(directory);
                    var path = Path.Combine(directory, $"preview-shutdown-{Environment.ProcessId}-{SessionId}.jsonl");
                    void Write(object entry) => File.AppendAllText(path, JsonSerializer.Serialize(entry) + Environment.NewLine);
                    if (!identitiesWritten)
                    {
                        identitiesWritten = true;
                        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies()
                            .Where(value => !value.IsDynamic && value.GetName().Name?.StartsWith("YMM4ColorManagementPlugin", StringComparison.Ordinal) == true))
                        {
                            var location = assembly.Location;
                            using var stream = location.Length == 0 ? null : File.OpenRead(location);
                            Write(new
                            {
                                stage = "loaded-assembly",
                                processId = Environment.ProcessId,
                                sessionId = SessionId,
                                location,
                                version = assembly.GetName().Version?.ToString(),
                                mvid = assembly.ManifestModule.ModuleVersionId,
                                sha256 = stream is null ? null : Convert.ToHexString(SHA256.HashData(stream))
                            });
                        }
                    }
                    Write(new
                    {
                        timestamp = DateTimeOffset.UtcNow,
                        ticks = Stopwatch.GetTimestamp(),
                        processId = Environment.ProcessId,
                        sessionId = SessionId,
                        threadId = Environment.CurrentManagedThreadId,
                        stage,
                        ownerType = owner?.GetType().FullName,
                        ownerId = owner is null ? 0 : RuntimeHelpers.GetHashCode(owner),
                        detail
                    });
                }
            }
            catch (Exception error) { Trace.WriteLine("Shutdown observation failed: " + error.Message); }
        }
    }
}
