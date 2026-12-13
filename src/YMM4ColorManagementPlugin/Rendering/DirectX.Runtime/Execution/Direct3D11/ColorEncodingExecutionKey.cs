using System.Numerics;
using System.Runtime.InteropServices;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11
{
    // 実行時の資源の組み合わせを識別する。色定義の ID や成果物のダイジェストとは別に扱う。
    // 変更不可の CPU 値だけを保持する。フレーム・作業領域・ネイティブ資源はスロットが所有する。
    internal sealed class ColorEncodingExecutionKey : IEquatable<ColorEncodingExecutionKey>
    {
        internal string Source
        {
            get;
        }
        internal string? DrawingSource
        {
            get;
        }
        internal ColorEncodingResources.ExecutionOptions Options
        {
            get;
        }
        internal nint Device
        {
            get;
        }
        internal long Generation
        {
            get;
        }
        private readonly GpuCurveTableLayout? table;
        private readonly PqIndexedRgbToneLut? toneLut;
        private readonly bool initialDecode, staged;
        // 作業色の係数と区間表は変更不可の準備結果。使用中のスロットの値は書き換えない。
        private readonly Vector4[]? constants;
        internal ReadOnlySpan<Vector4> Constants => constants;
        internal FixedGraphCurves.Tables? Curves { get; }
        internal ColorEncodingExecutionKey(GpuEncodingProgram program, string source, string? drawingSource,
            ColorEncodingResources.ExecutionOptions options, nint device, long generation, WorkingTransfer? working = null)
        {
            Source = source;
            DrawingSource = drawingSource;
            Options = options;
            Device = device;
            Generation = generation;
            table = program.TableLayout;
            toneLut = program.ToneLut;
            initialDecode = program.InitialDecoder is not null;
            staged = program.HasStagedValidation;
            constants = working?.Constants;
            Curves = working?.Curves;
        }

        // カーネルが所有するのはシェーダーと従来のテーブル・LUT。作業色の b0、t1、t3 は各スロットが所有する。
        internal bool SameKernel(ColorEncodingExecutionKey other) => ReferenceEquals(this, other)
            || Device == other.Device && Generation == other.Generation && Options == other.Options
            && initialDecode == other.initialDecode && staged == other.staged && Source == other.Source && DrawingSource == other.DrawingSource
            && ReferenceEquals(toneLut, other.toneLut)
            && (ReferenceEquals(table, other.table) || table is not null && other.table is not null && table.SameValues(other.table));

        public bool Equals(ColorEncodingExecutionKey? other) => ReferenceEquals(this, other) || other is not null
            && SameKernel(other)
            && (ReferenceEquals(constants, other.constants) || MemoryMarshal.AsBytes(Constants).SequenceEqual(MemoryMarshal.AsBytes(other.Constants)))
            && SameCurve(Curves?.Source, other.Curves?.Source)
            && SameCurve(Curves?.Target, other.Curves?.Target);

        private static bool SameCurve(FixedGraphCurveTable? left, FixedGraphCurveTable? right) =>
            ReferenceEquals(left, right) || left is not null && right is not null && left.Count == right.Count
            && left.Texels.AsSpan().SequenceEqual(right.Texels);
        public override bool Equals(object? value) => value is ColorEncodingExecutionKey key && Equals(key);
        public override int GetHashCode() => HashCode.Combine(Source, DrawingSource, Options, Device, Generation);
        public static bool operator ==(ColorEncodingExecutionKey? a, ColorEncodingExecutionKey? b) => Equals(a, b);
        public static bool operator !=(ColorEncodingExecutionKey? a, ColorEncodingExecutionKey? b) => !Equals(a, b);
    }
}
