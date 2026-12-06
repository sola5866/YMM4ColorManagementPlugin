using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
namespace YMM4ColorManagementPlugin.PluginApi.Effects
{
    internal interface IManagedEffectParticipant
    {
        /// <summary>ネイティブ Dispose の後で読み取り、所有するフレームとネイティブ資源の後片付けを待ちます。
        /// 同期処理だけの参加側には追加の終了処理がありません。</summary>
        Task TerminalCompletion => Task.CompletedTask;
        IManagedEffectUpdateScope BeginManagedUpdate(IManagedEffectTransaction transaction);
    }

    internal interface IManagedEffectUpdateScope : IDisposable
    {
        /// <summary>標準のネイティブ Update 後に一度呼びます。成功時は候補一つの所有権を返します。</summary>
        ManagedEffectResult TakeResult();
    }

    /// <summary>パイプラインが所有する同期借用です。機能側は Input やトランザクションを破棄しません。
    /// 実際のネイティブ EffectDescription／DrawDescription はネイティブアダプターが保持します。</summary>
    internal interface IManagedEffectTransaction
    {
        FrameStamp Frame
        {
            get;
        }
        EffectExecutionStamp Effect
        {
            get;
        }
        ExecutionContextStamp Context
        {
            get;
        }
        IColorFrame Input
        {
            get;
        }
        EffectColorState CurrentColorState
        {
            get;
        }
        ColorEncoding? ProjectProcessingEncoding
        {
            get;
        }
        /// <summary>プロジェクト出力色で選んだ現在の SDR 基準白です。素材の配置白や通常のエフェクト処理白とは独立しています。</summary>
        double? ProjectInputWhiteNits => null;
        /// <summary>確定した出力色の設定です。通常の処理に使う色設定とは独立しています。</summary>
        ManagedEffectProjectColorContext? ProjectOutputContext => null;
        /// <summary>ProjectProcessingEncoding とともに確定した、明示的な処理の意味です。null は取得できない状態を表します。</summary>
        ManagedEffectProcessingSemantics? ProjectProcessingSemantics => null;
        /// <summary>実際に行う一回のネイティブ Update にホストが発行した識別情報です。既定値は取得できない状態を表します。</summary>
        HostDrawResultId DrawResult => default;
        IColorDefinitionView Definitions
        {
            get;
        }
        bool IsCurrent
        {
            get;
        }
        CancellationToken Cancellation
        {
            get;
        }
    }

    /// <summary>カスタム値を含むネイティブ DrawDescription 全体を、トランザクション内で指す一つの ID です。</summary>
    internal readonly record struct HostDrawResultId
    {
        internal const string NativeDescriptionKey = "YMM4ColorManagementPlugin.ManagedEffect.DrawResult";
        public HostDrawResultId(long hostGeneration, long operationGeneration, long localId)
        {
            if (hostGeneration <= 0 || operationGeneration <= 0 || localId <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(localId));
            }

            HostGeneration = hostGeneration;
            OperationGeneration = operationGeneration;
            LocalId = localId;
        }
        public long HostGeneration
        {
            get;
        }
        public long OperationGeneration
        {
            get;
        }
        public long LocalId
        {
            get;
        }
        public bool IsValid => HostGeneration > 0 && OperationGeneration > 0 && LocalId > 0;
    }

    /// <summary>画像・色・ジオメトリを一体で扱う、所有権付きの候補です。ネイティブのジオメトリは DrawResult が保持します。</summary>
    internal sealed class ManagedEffectResult : IDisposable
    {
        private IColorFrame? output;
        public ManagedEffectResult(IColorFrame output, EffectColorState colorState, HostDrawResultId drawResult)
        {
            ArgumentNullException.ThrowIfNull(output);
            ArgumentNullException.ThrowIfNull(colorState);
            if (!drawResult.IsValid)
            {
                throw new ArgumentException("Invalid draw result identity.", nameof(drawResult));
            }

            this.output = output;
            ColorState = colorState;
            DrawResult = drawResult;
        }
        public IColorFrame Output => Volatile.Read(ref output) ?? throw new ObjectDisposedException(nameof(ManagedEffectResult));
        public EffectColorState ColorState
        {
            get;
        }
        public HostDrawResultId DrawResult
        {
            get;
        }
        public void Dispose() => Interlocked.Exchange(ref output, null)?.Dispose();
    }
    internal enum ContentPeakProvenance
    {
        Declared, DerivedBound, Analyzed
    }
    internal enum EffectReferenceKind
    {
        SceneReferred, DisplayReferred, OpaqueLegacyCodeValue
    }
    internal sealed class MappingHistorySummary
    {
        public MappingHistorySummary(IEnumerable<string> mappingIds, string fingerprint)
        {
            ArgumentNullException.ThrowIfNull(mappingIds);
            ArgumentException.ThrowIfNullOrWhiteSpace(fingerprint);
            MappingIds = Array.AsReadOnly(mappingIds.Where(value => !string.IsNullOrWhiteSpace(value)).ToArray());
            Fingerprint = fingerprint;
        }
        public IReadOnlyList<string> MappingIds
        {
            get;
        }
        public string Fingerprint
        {
            get;
        }
    }
    internal sealed class ManagedEffectContentLuminance
    {
        public ManagedEffectContentLuminance(double referenceWhiteNits, double nominalPeakNits,
            double? currentContentPeakNits = null, ContentPeakProvenance? currentContentPeakProvenance = null)
        {
            RequirePositive(referenceWhiteNits, nameof(referenceWhiteNits));
            RequirePositive(nominalPeakNits, nameof(nominalPeakNits));
            if (currentContentPeakNits is { } peak)
            {
                RequirePositive(peak, nameof(currentContentPeakNits));
            }

            if (currentContentPeakNits.HasValue != currentContentPeakProvenance.HasValue)
            {
                throw new ArgumentException("Current content peak and provenance must be supplied together.");
            }

            if (currentContentPeakProvenance is { } provenance && !Enum.IsDefined(provenance))
            {
                throw new ArgumentOutOfRangeException(nameof(currentContentPeakProvenance));
            }

            ReferenceWhiteNits = referenceWhiteNits;
            NominalPeakNits = nominalPeakNits;
            CurrentContentPeakNits = currentContentPeakNits;
            CurrentContentPeakProvenance = currentContentPeakProvenance;
        }
        public double ReferenceWhiteNits
        {
            get;
        }
        public double NominalPeakNits
        {
            get;
        }
        public double? CurrentContentPeakNits
        {
            get;
        }
        public ContentPeakProvenance? CurrentContentPeakProvenance
        {
            get;
        }
        internal static void RequirePositive(double value, string name)
        {
            if (!double.IsFinite(value) || value <= 0)
            {
                throw new ArgumentOutOfRangeException(name);
            }
        }
    }

    /// <summary>
    /// 数式としての符号化と別に定めた、処理上の意味です。PQ の復号は輝度値を得る際に
    /// 基準白や公称ピークを入力に使いません。解釈できない値を受け取っても変換の根拠にはできません。
    /// </summary>
    internal sealed class ManagedEffectProcessingSemantics
    {
        public ManagedEffectProcessingSemantics(EffectReferenceKind referenceKind,
            double referenceWhiteNits, double nominalPeakNits)
        {
            if (!Enum.IsDefined(referenceKind))
            {
                throw new ArgumentOutOfRangeException(nameof(referenceKind));
            }

            ManagedEffectContentLuminance.RequirePositive(referenceWhiteNits, nameof(referenceWhiteNits));
            ManagedEffectContentLuminance.RequirePositive(nominalPeakNits, nameof(nominalPeakNits));
            ReferenceKind = referenceKind;
            ReferenceWhiteNits = referenceWhiteNits;
            NominalPeakNits = nominalPeakNits;
        }
        public EffectReferenceKind ReferenceKind
        {
            get;
        }
        public double ReferenceWhiteNits
        {
            get;
        }
        public double NominalPeakNits
        {
            get;
        }
    }

    /// <summary>現在の画素や処理時の符号化とは独立したコンテンツの意味です。実行資源を保持しません。</summary>
    internal sealed class ManagedEffectContentState
    {
        public ManagedEffectContentState(string fingerprint, ColorEncoding encoding, bool isBounded, long generation)
            : this(fingerprint, encoding, isBounded, generation, null) { }

        public ManagedEffectContentState(string fingerprint, ColorEncoding encoding, bool isBounded, long generation,
            ManagedEffectContentLuminance? luminance)
        {
            if (string.IsNullOrWhiteSpace(fingerprint))
            {
                throw new ArgumentException("A content fingerprint is required.", nameof(fingerprint));
            }

            ArgumentNullException.ThrowIfNull(encoding);
            if (generation < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(generation));
            }

            Fingerprint = fingerprint;
            Encoding = encoding;
            IsBounded = isBounded;
            Generation = generation;
            Luminance = luminance;
        }
        public string Fingerprint
        {
            get;
        }
        public ColorEncoding Encoding
        {
            get;
        }
        public bool IsBounded
        {
            get;
        }
        public long Generation
        {
            get;
        }
        /// <summary>null は生成側からコンテンツ輝度の情報が供給されなかったことを表します。</summary>
        public ManagedEffectContentLuminance? Luminance
        {
            get;
        }
    }

    /// <summary>
    /// カラーマネジメントされた一回の実行に対して確定する変更不可のメタデータです。実際の画素の符号化は
    /// 画像のリースが保持します。ProcessingEncoding は後続の通常エフェクトに渡す数値表現を選びます。
    /// ContextGeneration は中核ラッパーのスナップショットの世代で、実行操作の世代とは別です。
    /// 中核がルートグラフを受理して処理を完了した時点で、候補値がメタデータとして公開されます。
    /// </summary>
    internal sealed class EffectColorState
    {
        public EffectColorState(ColorEncoding processingEncoding, ManagedEffectContentState content,
            MappingHistorySummary mappingHistory, long contextGeneration)
            : this(processingEncoding, content, mappingHistory, contextGeneration, null) { }

        public EffectColorState(ColorEncoding processingEncoding, ManagedEffectContentState content,
            MappingHistorySummary mappingHistory, long contextGeneration, ManagedEffectProcessingSemantics? processingSemantics)
            : this(processingEncoding, content, mappingHistory, contextGeneration, processingSemantics, ManagedInputInterpretation.Unavailable) { }

        public EffectColorState(ColorEncoding processingEncoding, ManagedEffectContentState content,
            MappingHistorySummary mappingHistory, long contextGeneration, ManagedEffectProcessingSemantics? processingSemantics,
            ManagedInputInterpretation inputInterpretation)
        {
            ArgumentNullException.ThrowIfNull(processingEncoding);
            ArgumentNullException.ThrowIfNull(content);
            ArgumentNullException.ThrowIfNull(mappingHistory);
            if (contextGeneration <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(contextGeneration));
            }

            ProcessingEncoding = processingEncoding;
            Content = content;
            MappingHistory = mappingHistory;
            ContextGeneration = contextGeneration;
            ProcessingSemantics = processingSemantics;
            InputInterpretation = inputInterpretation ?? throw new ArgumentNullException(nameof(inputInterpretation));
        }
        public ColorEncoding ProcessingEncoding
        {
            get;
        }
        public ManagedEffectContentState Content
        {
            get;
        }
        public MappingHistorySummary MappingHistory
        {
            get;
        }
        public long ContextGeneration
        {
            get;
        }
        /// <summary>null は処理上の意味が明示されなかったことを表します。パラメーターから推定しません。</summary>
        public ManagedEffectProcessingSemantics? ProcessingSemantics
        {
            get;
        }
        public ManagedInputInterpretation InputInterpretation
        {
            get;
        }
    }

}
