using System.Buffers;
using System.Diagnostics;
using System.Text.Json;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Instrumentation
{
    /// <summary>ジョブ単位の診断です。ワーカー停止後に記録をまとめて出力します。</summary>
    internal sealed class WriterPipelineMetrics
    {
        private const string DirectoryVariable = "YMM4_CM_WRITER_METRICS_DIRECTORY";
        private readonly string directory;
        // Query の発行が待機時間に及ぼす影響を分けるため、GPU の時計は別走行でのみ使う。
        private readonly bool gpuTimestamps = Environment.GetEnvironmentVariable("YMM4_CM_WRITER_GPU_TIMESTAMPS") == "1";
        private readonly string job = Guid.NewGuid().ToString("N");
        private readonly long start = Stopwatch.GetTimestamp();
        private readonly Entry[] entries = new Entry[65536];
        private readonly Lock gate = new();
        private int count;
        private long droppedEvents;
        private bool finished;
        private ResolvedEncodingPlan? plan;
        internal FramePipelinePlan Depths { get; set; }
        internal bool NativeVideo { get; set; }
        internal string? NativeCandidate { get; set; }
        internal string? NativeDecision { get; set; }
        internal string? NativeDetail { get; set; }
        internal NativeRuntimeCheck? NativeRuntime { get; set; }
        internal string? NativeInputCapability { get; set; }
        internal string? NativeAdapter { get; set; }
        internal bool NativeInitQuarantined { get; set; }
        internal long? NativeAcceptedFrames { get; set; }
        private string? audioEncoder;
        private string? adapter;
        private long? adapterLuid;

        private readonly record struct Entry(long Sequence, int Slot, WriterStage Stage, long Start, long End,
            int Thread, int Bytes, int QueueDepth, double? GpuMilliseconds);

        private WriterPipelineMetrics(string directory)
        {
            this.directory = Path.GetFullPath(directory);
        }

        internal static WriterPipelineMetrics? TryCreate()
        {
            try
            {
                var directory = Environment.GetEnvironmentVariable(DirectoryVariable);
                return string.IsNullOrWhiteSpace(directory) ? null : new WriterPipelineMetrics(directory);
            }
            catch
            {
                // 環境変数の参照やバッファーの確保に失敗しても書き出しは続ける。
                return null;
            }
        }

        internal void Configure(ResolvedEncodingPlan? video, string? audio)
        {
            plan = video;
            audioEncoder = audio;
        }

        internal IWriterPipelineStageObserver Frame(long sequence) => new FrameObserver(this, sequence);

        private sealed class FrameObserver(WriterPipelineMetrics owner, long sequence) : IWriterPipelineStageObserver
        {
            private int slot = -1;

            public bool MeasureGpuTime => owner.gpuTimestamps;

            public void SetSlot(int index) => slot = index;

            public void SetGpuIdentity(long declaredLuid, string? description, int vendorId, int deviceId, long? actualLuid)
            {
                owner.adapter = description;
                owner.adapterLuid = actualLuid ?? declaredLuid;
            }

            public WriterStageScope Measure(WriterStage stage, int bytes = 0, int queueDepth = -1, double? gpuMilliseconds = null)
                => new(owner, sequence, slot, stage, bytes, queueDepth, gpuMilliseconds);
        }

        internal WriterStageScope Measure(WriterStage stage, long sequence = -1, int bytes = 0)
            => new(this, sequence, -1, stage, bytes, -1);

        internal void Record(long sequence, int slot, WriterStage stage, long from, long to, int bytes, int queueDepth, double? gpuMilliseconds)
        {
            lock (gate)
            {
                // 長時間の出力でも上限を超えて確保しない。欠落のあるログは集計側で除外できる。
                if (count == entries.Length || finished)
                {
                    droppedEvents++;
                    return;
                }

                entries[count++] = new(sequence, slot, stage, from, to, Environment.CurrentManagedThreadId, bytes, queueDepth, gpuMilliseconds);
            }
        }

        internal void Finish(string result, long inputFrames, long outputFrames, int quarantined)
        {
            lock (gate)
            {
                if (finished)
                {
                    return;
                }

                finished = true;
            }

            try
            {
                long end = Stopwatch.GetTimestamp();
                Directory.CreateDirectory(directory);
                using var file = new FileStream(Path.Combine(directory, $"writer-{job}.jsonl"), FileMode.CreateNew,
                    FileAccess.Write, FileShare.Read, 65536);
                var line = new ArrayBufferWriter<byte>(512);
                using var json = new Utf8JsonWriter(line);
                JsonSerializer.Serialize(json, new
                {
                    kind = "session",
                    version = 1,
                    job,
                    clockHz = Stopwatch.Frequency,
                    start,
                    width = plan?.Layout.Width ?? 0,
                    height = plan?.Layout.Height ?? 0,
                    fps = plan?.OutputRate.ToString() ?? "0/1",
                    format = plan?.InputPixelFormat ?? "none",
                    encoder = plan?.Encoder ?? audioEncoder ?? "none",
                    nativeVideo = NativeVideo,
                    ffmpegExecutable = plan?.Configuration.FfmpegPath,
                    nativeCandidate = NativeCandidate,
                    nativeDecision = NativeDecision,
                    nativeDetail = NativeDetail,
                    nativeRuntime = NativeRuntime,
                    nativeInputCapability = NativeInputCapability,
                    nativeAdapter = NativeAdapter,
                    gpuDepth = Depths.InputDepth,
                    readbackDepth = Depths.ReadbackDepth,
                    pipeDepth = Depths.PackedDepth,
                    adapter,
                    adapterLuid,
                    gpuTimestamps,
                });
                EndLine(json, line, file);
                foreach (ref readonly var entry in entries.AsSpan(0, count))
                {
                    json.WriteStartObject();
                    json.WriteString("kind", "span");
                    json.WriteString("job", job);
                    json.WriteNumber("seq", entry.Sequence);
                    json.WriteString("stage", StageName(entry.Stage));
                    json.WriteNumber("start", entry.Start);
                    json.WriteNumber("end", entry.End);
                    json.WriteNumber("thread", entry.Thread);
                    json.WriteNumber("slot", entry.Slot);
                    json.WriteNumber("bytes", entry.Bytes);
                    json.WriteNumber("queueDepth", entry.QueueDepth);
                    if (entry.GpuMilliseconds is { } elapsed)
                    {
                        json.WriteNumber("gpuOutputMs", elapsed);
                    }

                    json.WriteEndObject();
                    EndLine(json, line, file);
                }

                JsonSerializer.Serialize(json, new
                {
                    kind = "end", job, end, result, inputFrames, outputFrames,
                    nativeAcceptedFrames = NativeAcceptedFrames, quarantined, droppedEvents
                });
                EndLine(json, line, file);
            }
            catch
            {
                // 診断先の異常で確定済みの動画や、本来の失敗理由を変えない。
            }
        }

        private static void EndLine(Utf8JsonWriter json, ArrayBufferWriter<byte> line, Stream file)
        {
            json.Flush();
            file.Write(line.WrittenSpan);
            line.ResetWrittenCount();
            file.WriteByte((byte)'\n');
            json.Reset();
        }

        private static string StageName(WriterStage stage) => stage switch
        {
            WriterStage.Preflight => "preflight",
            WriterStage.Upload => "upload",
            WriterStage.Initialize => "initialize",
            WriterStage.QueueWait => "queue.wait",
            WriterStage.HandoffWait => "handoff.wait",
            WriterStage.HandoffCopy => "handoff.copy",
            WriterStage.HandoffGpuWait => "handoff.gpu.wait",
            WriterStage.OutputWait => "output.wait",
            WriterStage.Color => "color",
            WriterStage.Resize => "resize",
            WriterStage.PackSubmit => "pack.submit",
            WriterStage.PackGpu => "pack.gpu",
            WriterStage.GpuWait => "readback.wait",
            WriterStage.Map => "readback.map",
            WriterStage.CpuCopy => "readback.copy",
            WriterStage.EncoderStart => "encoder.start",
            WriterStage.PipeWrite => "pipe.write",
            WriterStage.NativeWait => "native.wait",
            WriterStage.NativeSend => "native.send",
            WriterStage.NativeFlush => "native.flush",
            WriterStage.AudioWrite => "audio.write",
            WriterStage.Drain => "drain",
            WriterStage.AudioFlush => "audio.flush",
            WriterStage.FinalizeVideo => "finalize",
            WriterStage.Hdr => "hdr",
            WriterStage.Mux => "mux",
            WriterStage.Commit => "commit",
            WriterStage.Cleanup => "cleanup",
            _ => "unknown",
        };
    }
}
