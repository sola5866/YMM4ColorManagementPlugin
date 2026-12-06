using System.Diagnostics;
using System.Text;
using DiagnosticsProcess = System.Diagnostics.Process;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Process
{
    /// <summary>自分が起動した子プロセスを管理します。シェルは経由せず、標準入力は引き継がず、出力の保持量を制限します。</summary>
    internal sealed class FfmpegProcess : IDisposable
    {
        private static readonly object RegistryGate = new();
        private static readonly HashSet<FfmpegProcess> ActiveProcesses = [];
        private static readonly bool processExitSubscribed;
        private static bool processExiting;
        private readonly DiagnosticsProcess process;
        private readonly StringBuilder tail = new();
        private readonly StringBuilder outputTail = new();
        private readonly Task stderr = Task.CompletedTask, stdout = Task.CompletedTask;
        private bool disposed;
        private readonly CancellationToken cancellation;
        private readonly CancellationTokenRegistration registration;
        private readonly object lifetimeGate = new();
        private Exception? killFailure;
        internal const int TimeoutSeconds = 120;
        static FfmpegProcess()
        {
            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
            processExitSubscribed = true;
        }
        internal static void InitializeProcessLifetime()
        {
        }
        internal static bool HasProcessExitFallbackForTests => processExitSubscribed;
        internal static string Capture(string executable, IEnumerable<string> arguments, CancellationToken cancellation = default)
        {
            using var process = new FfmpegProcess(executable, arguments, cancellation);
            process.Complete();
            return process.StandardOutput;
        }
        internal FfmpegProcess(string executable, IEnumerable<string> arguments, CancellationToken cancellation = default, Action<string>? initializationProbe = null, Action<string>? stdoutLineObserver = null, Action<string>? stderrLineObserver = null, Action<Stream>? outputReader = null)
        {
            this.cancellation = cancellation;
            cancellation.ThrowIfCancellationRequested();
            var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardError = true, RedirectStandardOutput = true };
            foreach (var arg in arguments)
            {
                start.ArgumentList.Add(arg);
            }

            process = new DiagnosticsProcess { StartInfo = start };
            bool started = false;
            try
            {
                initializationProbe?.Invoke("before-start");
                cancellation.ThrowIfCancellationRequested();
                {
                    initializationProbe?.Invoke("start-admitted");
                    lock (RegistryGate)
                    {
                        // 終了処理が走る前に、新しい子プロセスを管理対象として登録する。
                        // 中核側もこの起動処理が受理されるまで待機する。
                        if (processExiting)
                        {
                            throw new InvalidOperationException("The host process is shutting down.");
                        }

                        if (!process.Start())
                        {
                            throw new IOException("FFmpeg did not start.");
                        }

                        started = true;
                        if (!RegisterActive(this))
                        {
                            throw new InvalidOperationException("The host process is shutting down.");
                        }
                    }
                }
                initializationProbe?.Invoke("after-start");
                stderr = stderrLineObserver is null ? Drain(process.StandardError, false) : DrainLines(process.StandardError, stderrLineObserver, 512, true);
                stdout = outputReader is not null ? Task.Run(() =>
                {
                    using var source = process.StandardOutput.BaseStream;
                    try
                    {
                        outputReader(source);
                    }
                    catch (OperationCanceledException error) when (cancellation.IsCancellationRequested && error.CancellationToken == cancellation && error.InnerException is null) { }
                }) : stdoutLineObserver is null ? Drain(process.StandardOutput, true) : DrainLines(process.StandardOutput, stdoutLineObserver);
                // 起動と Abort が競合した場合、所有者を公開する前に登録した中止処理が直ちに呼ばれる。
                initializationProbe?.Invoke("before-registration");
                registration = cancellation.Register(Kill);
                cancellation.ThrowIfCancellationRequested();
            }
            catch
            {
                var terminationConfirmed = !started;
                try
                {
                    registration.Dispose();
                    if (started)
                    {
                        Kill();
                        if (!process.WaitForExit(10000))
                        {
                            throw new IOException("Failed process initialization did not terminate.", killFailure);
                        }
                    }
                    terminationConfirmed = true;
                }
                finally
                {
                    if (terminationConfirmed)
                    {
                        UnregisterActive(this);
                        process.Dispose();
                    }
                    else
                    {
                        RetainFailedCleanup(this);
                    }
                }
                throw;
            }
        }
        private async Task Drain(StreamReader reader, bool isOutput)
        {
            var buffer = new char[2048];
            int count;
            while ((count = await reader.ReadAsync(buffer).ConfigureAwait(false)) != 0)
            {
                lock (tail)
                {
                    tail.Append(buffer, 0, count);
                    if (tail.Length > 32768)
                    {
                        tail.Remove(0, tail.Length - 32768);
                    }
                }
                if (isOutput)
                {
                    lock (outputTail)
                    {
                        outputTail.Append(buffer, 0, count);
                        if (outputTail.Length > 32768)
                        {
                            outputTail.Remove(0, outputTail.Length - 32768);
                        }
                    }
                }
            }
        }
        internal static void ObserveLines(string executable, IEnumerable<string> arguments, Action<string> observer, CancellationToken cancellation)
        {
            using var owner = new FfmpegProcess(executable, arguments, cancellation, stdoutLineObserver: observer);
            owner.Complete();
        }
        internal static void ObserveErrorLines(string executable, IEnumerable<string> arguments, Action<string> observer, CancellationToken cancellation)
        {
            using var owner = new FfmpegProcess(executable, arguments, cancellation, stderrLineObserver: observer);
            owner.Complete();
        }
        private async Task DrainLines(StreamReader reader, Action<string> observer, int maximum = 64, bool retainTail = false)
        {
            // 行が上限を超える場合は invalid-line を通知する。処理を止めずに読み取りを続け、
            // 子プロセスの出力が詰まらないようにする。監視側は例外を投げずに失敗を記録する。
            var buffer = new char[2048];
            var line = new StringBuilder(maximum);
            bool overflow = false;
            int count;
            while ((count = await reader.ReadAsync(buffer).ConfigureAwait(false)) != 0)
            {
                if (retainTail)
                {
                    lock (tail)
                    {
                        tail.Append(buffer, 0, count);
                        if (tail.Length > 32768)
                        {
                            tail.Remove(0, tail.Length - 32768);
                        }
                    }
                }

                for (int i = 0; i < count; i++)
                {
                    char c = buffer[i];
                    if (c == '\r')
                    {
                        continue;
                    }

                    if (c == '\n')
                    {
                        observer(overflow ? "invalid-line" : line.ToString());
                        line.Clear();
                        overflow = false;
                    }
                    else if (line.Length < maximum)
                    {
                        line.Append(c);
                    }
                    else
                    {
                        overflow = true;
                    }
                }
            }
            if (overflow || line.Length != 0)
            {
                observer(overflow ? "invalid-line" : line.ToString());
            }
        }
        private async Task Drain(StreamReader reader)
        {
            var buffer = new char[2048];
            int count;
            while ((count = await reader.ReadAsync(buffer).ConfigureAwait(false)) != 0)
            {
                lock (tail)
                {
                    tail.Append(buffer, 0, count);
                    if (tail.Length > 32768)
                    {
                        tail.Remove(0, tail.Length - 32768);
                    }
                }
            }
        }
        internal string ErrorTail
        {
            get
            {
                lock (tail)
                {
                    return tail.ToString();
                }
            }
        }
        internal string StandardOutput
        {
            get
            {
                lock (outputTail)
                {
                    return outputTail.ToString();
                }
            }
        }
        internal int ProcessId => process.Id;
        internal static int ActiveProcessCountForTests
        {
            get
            {
                lock (RegistryGate)
                {
                    return ActiveProcesses.Count;
                }
            }
        }
        internal void Write(byte[] bytes)
        {
            try
            {
                cancellation.ThrowIfCancellationRequested();
                process.StandardInput.BaseStream.WriteAsync(bytes, cancellation).AsTask().WaitAsync(TimeSpan.FromSeconds(TimeoutSeconds), cancellation).GetAwaiter().GetResult();
            }
            catch (Exception ex) { Stop(); cancellation.ThrowIfCancellationRequested(); throw new IOException("FFmpeg input failed: " + ErrorTail, ex); }
        }
        internal void Complete()
        {
            try
            {
                process.StandardInput.Close();
                process.WaitForExitAsync(cancellation).WaitAsync(TimeSpan.FromSeconds(TimeoutSeconds), cancellation).GetAwaiter().GetResult();
                Task.WhenAll(stderr, stdout).WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
                if (process.ExitCode != 0)
                {
                    cancellation.ThrowIfCancellationRequested();
                    throw new IOException($"FFmpeg exited with {process.ExitCode}: {ErrorTail}");
                }
            }
            catch { Stop(); throw; }
        }
        internal void Stop()
        {
            Kill();
            if (!process.WaitForExit(10000))
            {
                throw new IOException("FFmpeg termination was not confirmed.", killFailure);
            }
        }
        private void Kill()
        {
            lock (lifetimeGate)
            {
                if (disposed)
                {
                    return;
                }

                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception ex) { killFailure = ex; } // キャンセル時のコールバックに失敗しても、所有者の後片付けを続ける。
            }
        }
        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

            registration.Dispose();
            var terminationConfirmed = false;
            try
            {
                Stop();
                terminationConfirmed = true;
                Task.WhenAll(stderr, stdout).WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            }
            finally
            {
                if (terminationConfirmed)
                {
                    UnregisterActive(this);
                    lock (lifetimeGate)
                    {
                        disposed = true;
                        process.Dispose();
                    }
                }
                else
                {
                    RetainFailedCleanup(this);
                }
            }
        }
        private static void RetainFailedCleanup(FfmpegProcess owner)
        {
            // 停止に失敗した子プロセスはハンドルと共に管理対象に残す。
            // 明示的な再試行や、プロセス終了時の予備処理で再び停止できるようにする。
            lock (RegistryGate)
            {
                ActiveProcesses.Add(owner);
            }
        }
        private static bool RegisterActive(FfmpegProcess owner)
        {
            lock (RegistryGate)
            {
                if (processExiting)
                {
                    return false;
                }

                return ActiveProcesses.Add(owner);
            }
        }
        private static void UnregisterActive(FfmpegProcess owner)
        {
            lock (RegistryGate)
            {
                ActiveProcesses.Remove(owner);
                // ジョブがない間も終了時の予備処理を登録したままにし、後続のジョブで再利用する。
            }
        }
        private static void OnProcessExit(object? sender, EventArgs args)
        {
            FfmpegProcess[] snapshot;
            lock (RegistryGate)
            {
                processExiting = true;
                snapshot = [.. ActiveProcesses];
            }
            foreach (var owner in snapshot)
            {
                try
                {
                    owner.Kill();
                    if (owner.process.WaitForExit(10000))
                    {
                        UnregisterActive(owner);
                    }
                }
                catch { }
            }
        }
    }
}
