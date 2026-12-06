using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YMM4ColorManagementPlugin.PluginApi.Color;
namespace YMM4ColorManagementPlugin.PluginApi.Effects
{
    internal enum EffectFrameRepresentation
    {
        Inherited, Canonical, Explicit
    }
    internal enum EffectSignalKind
    {
        Unknown, Other, Sdr, Hlg, Pq
    }
    internal enum EffectFrameStatus
    {
        Success, Unsupported, Unavailable, Busy, Faulted
    }
    internal enum EffectOutputRepresentation
    {
        PreserveInherited, UseOutputEncoding, Explicit
    }
    internal enum EffectContentChange
    {
        Modified, ColorConverted
    }

    /// <summary>画素の表現と輝度の意味を厳密に指定します。素材のファイル名からは推定しません。</summary>
    internal sealed record EffectColorTarget(ColorEncoding Encoding, ManagedEffectProcessingSemantics Semantics);

    /// <summary>表現の変換によって確定し、後続のエフェクトが使用する参照値です。</summary>
    internal sealed record EffectOutputReference
    {
        public EffectOutputReference(double? sdrWhiteNits, double? peakNits)
        {
            if (sdrWhiteNits is { } white && (!double.IsFinite(white) || white <= 0))
            {
                throw new ArgumentOutOfRangeException(nameof(sdrWhiteNits));
            }

            if (peakNits is { } peak && (!double.IsFinite(peak) || peak < 0))
            {
                throw new ArgumentOutOfRangeException(nameof(peakNits));
            }

            SdrWhiteNits = sdrWhiteNits;
            PeakNits = peakNits;
        }

        public double? SdrWhiteNits
        {
            get;
        }
        /// <summary>後段のマッピングに使う基準です。現在の画像はこの値を超える画素を含み得ます。</summary>
        public double? PeakNits
        {
            get;
        }
    }

    internal sealed record EffectFrameRequest
    {
        private EffectFrameRequest(EffectFrameRepresentation representation, EffectColorTarget? target)
        {
            Representation = representation;
            Target = target;
        }
        public EffectFrameRepresentation Representation
        {
            get;
        }
        public EffectColorTarget? Target
        {
            get;
        }
        public static EffectFrameRequest Inherited { get; } = new(EffectFrameRepresentation.Inherited, null);
        public static EffectFrameRequest Canonical { get; } = new(EffectFrameRepresentation.Canonical, null);
        public static EffectFrameRequest Explicit(EffectColorTarget target)
        {
            ArgumentNullException.ThrowIfNull(target);
            return new(EffectFrameRepresentation.Explicit, target);
        }
    }

    /// <summary>数値変換の計画と一緒に解決した、実際の画素に関する情報です。</summary>
    internal sealed record EffectColorDescription(ColorEncoding Encoding, PixelEncoding Pixels,
        ManagedEffectProcessingSemantics Semantics, EffectSignalKind SignalKind)
    {
        /// <summary>オプションの FP32 RGB 経路でだけ設定します。従来の記述は従来の契約に従います。</summary>
        public RgbColorSemantics? RgbSemantics
        {
            get; init;
        }
        internal RgbColorDescription? FrozenColor
        {
            get; init;
        }
        private IReadOnlyList<DefinitionSource> definitions = Array.Empty<DefinitionSource>();
        public IReadOnlyList<DefinitionSource> Definitions
        {
            get => definitions;
            init
            {
                ArgumentNullException.ThrowIfNull(value);
                var copy = value.ToArray();
                if (copy.Length > 128 || copy.Any(x => x is null) || copy.Select(x => x.Reference).Distinct().Count() != copy.Length)
                {
                    throw new ArgumentException("effect-rgb-definition-sources-invalid");
                }

                definitions = Array.AsReadOnly(copy);
            }
        }
    }

    /// <summary>現在の信号の解釈です。ビューの格納形式や画素輝度の上限は示しません。</summary>
    internal sealed record EffectSignalDescription(ColorEncoding Encoding,
        ManagedEffectProcessingSemantics Semantics, EffectSignalKind SignalKind);

    /// <summary>継承した信号の意味は、要求したビューが実際に持つ画素とは独立しています。</summary>
    internal sealed record EffectInputDescription(EffectColorDescription? Inherited, EffectColorState ColorState)
    {
        /// <summary>HDR／SDR の経路選択に使います。null は未解決を表し、元の素材タグで補いません。</summary>
        public EffectSignalDescription? CurrentSignal
        {
            get; init;
        }
    }

    internal interface IEffectFrameView : IDisposable
    {
        /// <summary>このビューから借用した参照です。独立した参照を所有する場合は Retain を呼び出します。</summary>
        IColorFrame Frame
        {
            get;
        }
        EffectColorDescription Color
        {
            get;
        }
    }

    internal sealed class EffectFrameAcquireResult
    {
        private EffectFrameAcquireResult(EffectFrameStatus status, string diagnostic, IEffectFrameView? view)
        {
            Status = status;
            Diagnostic = diagnostic;
            View = view;
        }
        public EffectFrameStatus Status
        {
            get;
        }
        public string Diagnostic
        {
            get;
        }
        /// <summary>成功時だけ、所有するビューを一つ返します。</summary>
        public IEffectFrameView? View
        {
            get;
        }
        public static EffectFrameAcquireResult Success(IEffectFrameView view)
        {
            ArgumentNullException.ThrowIfNull(view);
            return new(EffectFrameStatus.Success, "", view);
        }
        public static EffectFrameAcquireResult Failure(EffectFrameStatus status, string diagnostic)
        {
            if (!Enum.IsDefined(status) || status == EffectFrameStatus.Success)
            {
                throw new ArgumentOutOfRangeException(nameof(status));
            }

            ArgumentException.ThrowIfNullOrWhiteSpace(diagnostic);
            return new(status, diagnostic, null);
        }
    }

    internal sealed record EffectOutputIntent
    {
        private EffectOutputIntent(EffectOutputRepresentation representation, EffectColorTarget? target)
        {
            Representation = representation;
            Target = target;
        }
        public EffectOutputRepresentation Representation
        {
            get;
        }
        public EffectColorTarget? Target
        {
            get;
        }
        public static EffectOutputIntent PreserveInherited { get; } = new(EffectOutputRepresentation.PreserveInherited, null);
        public static EffectOutputIntent UseOutputEncoding { get; } = new(EffectOutputRepresentation.UseOutputEncoding, null);
        public static EffectOutputIntent Explicit(EffectColorTarget target)
        {
            ArgumentNullException.ThrowIfNull(target);
            return new(EffectOutputRepresentation.Explicit, target);
        }
    }

    /// <summary>所有権付きの未正規化候補です。これを発行したアクセス元だけが、作成または正規化できます。</summary>
    internal sealed class VideoEffectOutput : IDisposable
    {
        private IColorFrame? output;
        internal VideoEffectOutput(object issuer, IColorFrame output, EffectColorDescription actual,
            EffectOutputIntent intent, EffectContentChange change, string? mappingId, bool passThrough)
        {
            Issuer = issuer;
            this.output = output;
            Actual = actual;
            Intent = intent;
            Change = change;
            MappingId = mappingId;
            IsPassThrough = passThrough;
        }
        internal object Issuer
        {
            get;
        }
        internal EffectOutputIntent Intent
        {
            get;
        }
        internal EffectContentChange Change
        {
            get;
        }
        internal string? MappingId
        {
            get;
        }
        internal bool IsPassThrough
        {
            get;
        }
        internal EffectOutputReference? ConversionReference
        {
            get; set;
        }
        internal (EffectColorTarget? ReinterpretedInput, IReadOnlyList<EffectOutputMapping> Mappings)? RgbProcessing
        {
            get; set;
        }
        public IColorFrame Output => Volatile.Read(ref output) ?? throw new ObjectDisposedException(nameof(VideoEffectOutput));
        public EffectColorDescription Actual
        {
            get;
        }
        public void Dispose() => Interlocked.Exchange(ref output, null)?.Dispose();
    }

    internal interface IVideoEffectColorFrames
    {
        int MaximumInputViews
        {
            get;
        }
        EffectInputDescription DescribeInput();
        EffectFrameAcquireResult AcquireInput(EffectFrameRequest request);
        /// <summary>発行済みのフレームを借用し、変換結果の所有権を返します。トーンマッピング、色域マッピング、クリッピングは行いません。</summary>
        IColorFrame ConvertFrame(IColorFrame input, EffectColorTarget target);
        /// <summary>変更前の入力の保持参照を取得します。トランザクションから借用した Input の所有権は引き取りません。</summary>
        VideoEffectOutput PassThrough();
        /// <summary>失敗した場合も含め、output の所有権を引き取ります。このアクセス元が発行したフレームが必要です。
        /// 描画接続を通じて作成したグラフも対象です。Info は実際の画素を記述します。</summary>
        VideoEffectOutput CreateOutput(IColorFrame output, EffectOutputIntent intent,
            EffectContentChange change = EffectContentChange.Modified, string? mappingId = null);
    }

    /// <summary>未正規化フレームを渡すオプション機能です。対応していないホストは要求を拒否します。</summary>
    internal interface IColorFrameEffectParticipant : IManagedEffectParticipant
    {
        IColorFrameEffectUpdateScope BeginColorFrameUpdate(IManagedEffectTransaction transaction, IVideoEffectColorFrames frames);
        IManagedEffectUpdateScope IManagedEffectParticipant.BeginManagedUpdate(IManagedEffectTransaction transaction)
            => throw new NotSupportedException("color-frame-effect-host-unavailable");
    }

    internal interface IColorFrameEffectUpdateScope : IDisposable
    {
        /// <summary>ネイティブの Update 後に一度呼びます。未正規化候補一つの所有権をホストへ渡し、正規化を任せます。</summary>
        VideoEffectOutput TakeCandidate();
    }
}
