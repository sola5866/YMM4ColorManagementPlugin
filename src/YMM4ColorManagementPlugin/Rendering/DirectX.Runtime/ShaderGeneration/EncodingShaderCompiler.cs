using YMM4ColorManagementPlugin.PluginApi.Color;
using System.Security.Cryptography;
using System.Text;
using Vortice.D3DCompiler;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration
{
    /// <summary>SM5 のバイトコードをコンパイルし、変更不可の準備結果を上限付きで保持します。デバイス、画素、ネイティブラッパーは保持しません。</summary>
    internal static class EncodingShaderCompiler
    {
        // プロセスが所有するキャッシュには変更不可の準備結果だけを保持する。デバイス、COM オブジェクト、画素のストレージ、
        // プログラムやテーブルの所有権、可変なコンテキスト状態は保持しない。
        private static readonly Lazy<CompiledComputeShader> drawingScan = new(() => new(
            ShaderBytecodeResource.Read(typeof(EncodingShaderCompiler).Assembly,
                "YMM4ColorManagementPlugin.Rendering.DirectX.Shaders.DrawingScan.cso"), FixedComputeSources.DrawingScanShader));
        private static readonly Lazy<CompiledComputeShader> canonicalRgbCopy = new(() => new(
            ShaderBytecodeResource.Read(typeof(EncodingShaderCompiler).Assembly,
                "YMM4ColorManagementPlugin.Rendering.DirectX.Shaders.CanonicalRgbCopy.cso"), FixedComputeSources.CanonicalRgbCopy));

        private const int PreparedCapacity = 8;
        private static readonly object preparationGate = new();
        // キャッシュにあれば、別のネイティブコンパイルの完了を待たずに返す。
        // 未登録なら直列化した範囲で再確認してから、最大一件ずつコンパイルする。
        private static readonly object compilationGate = new();
        internal static Action<string>? BeforePreparationCompileForTests;
        internal static Action<string>? BeforePreparationWaitForTests;
        private static readonly Dictionary<string, CompiledComputeShader> prepared = new(StringComparer.Ordinal);
        private static readonly Queue<string> preparationOrder = new();
        private static long nativeCompilations;
        internal static long NativeCompilationCount => Interlocked.Read(ref nativeCompilations);
        internal static int PreparedCount
        {
            get
            {
                lock (preparationGate)
                {
                    return prepared.Count;
                }
            }
        }

        private static readonly Dictionary<string, PreparedDrawingShader> preparedDrawings = new(StringComparer.Ordinal);
        private static readonly Queue<string> drawingPreparationOrder = new();
        private static long drawingNativeCompilations;
        internal static long DrawingNativeCompilationCount => Interlocked.Read(ref drawingNativeCompilations);
        internal static int PreparedDrawingCount
        {
            get
            {
                lock (preparationGate)
                {
                    return preparedDrawings.Count;
                }
            }
        }
        internal static IReadOnlyList<byte> PrepareDrawingSource(string pixel, bool inlineRecovery = false,
            CancellationToken cancellation = default, bool linkable = true, ShaderFlags flags = ShaderFlags.None)
            => PrepareDrawingShader(pixel, inlineRecovery, cancellation, linkable, flags).Bytecode;

        internal static PreparedDrawingShader PrepareDrawingShader(string pixel, bool inlineRecovery = false,
            CancellationToken cancellation = default, bool linkable = true, ShaderFlags flags = ShaderFlags.None)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(pixel);
            if (Encoding.UTF8.GetByteCount(pixel) > 1024 * 1024)
            {
                throw new ArgumentException("color-program-source-limit");
            }

            var key = (inlineRecovery, linkable, flags) + "\n" + pixel;
            return GetOrPrepare(preparedDrawings, drawingPreparationOrder, key, () =>
            {
                // 負のアルファを保持できるのは未公開の面だけ。本番の検査では、元の理由を保って拒否する。
                var source = pixel + """

Texture2D<float4> InputTexture : register(t0);
float4 main(float4 pos:SV_POSITION,float4 scene:SCENE_POSITION,float4 uv:TEXCOORD0):SV_Target
{
uint width,height;InputTexture.GetDimensions(width,height);
precise float4 result;
uint reason=Ymm4EncodingApply(InputTexture.Load(int3(int2(floor(uv.xy*float2(width,height))),0)),result);

return reason!=0u?float4(0,0,0,-float(reason)):result;
}
""";
                if (inlineRecovery)
                {
                    source = source.Replace("return reason!=0u?float4(0,0,0,-float(reason)):result;", "return result;", StringComparison.Ordinal);
                }

                Interlocked.Increment(ref drawingNativeCompilations);
                // 文字列オーバーロードは ANSI に変換して文字数を渡すため、生成する HLSL は ASCII に保つ。
                using var blob = Compiler.Compile(source, "main", "OrdinaryEncodingDrawing.hlsl", "ps_5_0", flags);
                if (!linkable)
                {
                    return new PreparedDrawingShader(blob.AsBytes());
                }

                var export = pixel + """

export float4 main_Function(float4 d2d_input0:INPUT0)
{
precise float4 result;
uint reason=Ymm4EncodingApply(d2d_input0,result);
return reason!=0u?float4(0,0,0,-float(reason)):result;
}
""";
                if (inlineRecovery)
                {
                    export = export.Replace("return reason!=0u?float4(0,0,0,-float(reason)):result;", "return result;", StringComparison.Ordinal);
                }

                Interlocked.Increment(ref drawingNativeCompilations);
                using var library = Compiler.Compile(export, null!, "OrdinaryEncodingDrawing.hlsl", "lib_5_0", flags);
                using var combined = Compiler.SetBlobPart(blob.BufferPointer, blob.BufferSize, ShaderBytecodePart.PrivateData, 0, library.BufferPointer, library.BufferSize);
                return new PreparedDrawingShader(combined.AsBytes());
            }, cancellation);
        }

        // このキャッシュと Vortice のコンパイラーは同じロードコンテキストに属する。
        // エントリーポイントとコンパイル条件は CompileSource で固定する。
        internal static CompiledComputeShader PrepareSource(string source, CancellationToken cancellation = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(source);
            if (source == FixedComputeSources.DrawingScanShader)
            {
                cancellation.ThrowIfCancellationRequested();
                return drawingScan.Value;
            }
            if (source == FixedComputeSources.CanonicalRgbCopy)
            {
                cancellation.ThrowIfCancellationRequested();
                return canonicalRgbCopy.Value;
            }
            return GetOrPrepare(prepared, preparationOrder, source, () => CompileSource(source), cancellation);
        }

        private static T GetOrPrepare<T>(Dictionary<string, T> cache, Queue<string> order, string key, Func<T> compile, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            lock (preparationGate)
            {
                if (cache.TryGetValue(key, out var hit))
                {
                    return hit;
                }
            }

            BeforePreparationWaitForTests?.Invoke(key);
            lock (compilationGate)
            {
                cancellation.ThrowIfCancellationRequested();
                lock (preparationGate)
                {
                    if (cache.TryGetValue(key, out var hit))
                    {
                        return hit;
                    }
                }

                BeforePreparationCompileForTests?.Invoke(key);
                var value = compile();
                lock (preparationGate)
                {
                    if (cache.Count == PreparedCapacity)
                    {
                        cache.Remove(order.Dequeue());
                    }

                    cache.Add(key, value);
                    order.Enqueue(key);
                }
                return value;
            }
        }

        public static CompiledComputeShader Compile(GpuEncodingProgram program, ColorEncodingDirection direction, bool identity = false) =>
            CompileSource(ColorEncodingGpuProgramBuilder.BuildComputeShader(program, direction, identity));

        /// <summary>バックエンドが生成したソースを、既存のエントリー名、プロファイル、既定のコンパイラーフラグでコンパイルします。</summary>
        public static CompiledComputeShader CompileSource(string source)
            => CompileSourceCore(source, "ColorEncoding.hlsl");

        private static CompiledComputeShader CompileSourceCore(string source, string sourceName)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(source);
            if (Encoding.UTF8.GetByteCount(source) > 1024 * 1024)
            {
                throw new ArgumentException("color-program-source-limit");
            }

            Interlocked.Increment(ref nativeCompilations);
            using var blob = Compiler.Compile(source, "Ymm4EncodingMain", sourceName, "cs_5_0");
            return new(blob.AsBytes(), source);
        }
    }

    // 同一のコンパイル結果に同じ ID を使い、デバイス上での読込みは Direct2D に任せる。
    internal sealed class PreparedDrawingShader(byte[] bytes)
    {
        // Direct2D の LoadPixelShader は byte[] を受け取る。描画側は共有配列を読み取り専用で渡す。
        internal byte[] DrawingBytes { get; } = bytes;
        internal IReadOnlyList<byte> Bytecode { get; } = Array.AsReadOnly(bytes);
        internal Guid ShaderId { get; } = Guid.NewGuid();
    }

    /// <summary>ネイティブコンパイラーの Blob を解放した後も独立して保持できる、変更不可のバイトコードです。</summary>
    internal sealed class CompiledComputeShader
    {
        private readonly string source;
        private string? sourceHash;
        internal CompiledComputeShader(byte[] bytes, string source)
        {
            Bytecode = Array.AsReadOnly((byte[])bytes.Clone());
            this.source = source;
        }
        public IReadOnlyList<byte> Bytecode
        {
            get;
        }
        /// <summary>診断や生成結果の照合で読み出した場合に、ソースの SHA-256 を求めます。</summary>
        public string SourceHash => Volatile.Read(ref sourceHash) ?? LazyInitializer.EnsureInitialized(ref sourceHash,
            () => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(source))));
    }
}
