using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.FileWriter;
namespace YMM4ColorManagementPlugin.PluginApi.Frames
{
    internal enum CompositeFrameStatus
    {
        Unavailable, Success, StaleFrame, WrongSource, WrongDevice, WrongThread, Busy, UnsupportedStage,
        ResourceLimit, Cancelled, Timeout, SourceDisposed, ProviderStopped, DeviceLost, InvalidPixels,
    }
    internal sealed record CompositeFrameInputInfo
    {
        public CompositeFrameInputInfo(string sourceSessionToken, string publishedPresentation,
            string activePresentation, string requestedPresentation, bool connectedPublicationRetained)
        {
            SourceSessionToken = sourceSessionToken ?? throw new ArgumentNullException(nameof(sourceSessionToken));
            PublishedPresentation = publishedPresentation ?? throw new ArgumentNullException(nameof(publishedPresentation));
            ActivePresentation = activePresentation ?? throw new ArgumentNullException(nameof(activePresentation));
            RequestedPresentation = requestedPresentation ?? throw new ArgumentNullException(nameof(requestedPresentation));
            ConnectedPublicationRetained = connectedPublicationRetained;
        }
        public string SourceSessionToken
        {
            get;
        }
        public string PublishedPresentation
        {
            get;
        }
        public string ActivePresentation
        {
            get;
        }
        public string RequestedPresentation
        {
            get;
        }
        public bool ConnectedPublicationRetained
        {
            get;
        }
    }

    /// <summary>確定した合成情報とプロジェクト情報です。モニターの表示方針とは独立しています。</summary>
    internal sealed class CompositeFrameInfo
    {
        public CompositeFrameInfo(ColorFrameInfo header, string usage, long outputIntentGeneration,
            double projectSdrWhiteNits, string projectOutputProfile, string contentFingerprint,
            bool mustNotReExpand, double? contentPeakNits, string contentPeakProvenance,
            IReadOnlyList<CompositeFrameInputInfo> inputs, double? projectHdrPeakNits)
        {
            ArgumentNullException.ThrowIfNull(header);
            ArgumentNullException.ThrowIfNull(inputs);
            if (!double.IsFinite(projectSdrWhiteNits) || projectSdrWhiteNits <= 0 ||
                contentPeakNits is { } peak && (!double.IsFinite(peak) || peak <= 0) ||
                projectHdrPeakNits is { } hdr && (!double.IsFinite(hdr) || hdr <= 0))
            {
                throw new ArgumentOutOfRangeException(nameof(projectSdrWhiteNits));
            }

            Info = header;
            Usage = usage ?? throw new ArgumentNullException(nameof(usage));
            OutputIntentGeneration = outputIntentGeneration;
            ProjectSdrWhiteNits = projectSdrWhiteNits;
            ProjectOutputProfile = projectOutputProfile ?? throw new ArgumentNullException(nameof(projectOutputProfile));
            ContentFingerprint = contentFingerprint ?? throw new ArgumentNullException(nameof(contentFingerprint));
            MustNotReExpand = mustNotReExpand;
            ContentPeakNits = contentPeakNits;
            ContentPeakProvenance = contentPeakProvenance ?? throw new ArgumentNullException(nameof(contentPeakProvenance));
            Inputs = Array.AsReadOnly(inputs.Select(input => input is null
                ? throw new ArgumentException("composite-input-missing") : input with
                {
                }).ToArray());
            ProjectHdrPeakNits = projectHdrPeakNits;
        }
        public long ProcessingGeneration
        {
            get; init;
        }
        internal IColorDefinitionView Definitions => Info.Color.Definitions;
        internal string OperationToken => "composite-rgb:" + Info.Frame;
        internal CompositeFrameInfo WithHeader(ColorFrameInfo header) => new(header, Usage, OutputIntentGeneration, ProjectSdrWhiteNits, ProjectOutputProfile, ContentFingerprint, MustNotReExpand, ContentPeakNits, ContentPeakProvenance, Inputs, ProjectHdrPeakNits)
        {
            ProjectColor = ProjectColor,
            ProjectOutput = ProjectOutput,
            ProjectDefinitions = ProjectDefinitions,
            ProcessingGeneration = ProcessingGeneration
        };
        internal ProjectOutputIntent? ProjectOutput { get; init; }
        public CompositeColorDescription? ProjectColor
        {
            get; init;
        }
        public IColorDefinitionView? ProjectDefinitions
        {
            get; init;
        }
        public ColorFrameInfo Info
        {
            get;
        }
        public TimeSpan Time => Info.Frame.Position;
        public long RootUpdateSequence => Info.Frame.UpdateSequence;
        public string Usage
        {
            get;
        }
        public long OutputIntentGeneration
        {
            get;
        }
        public double ProjectSdrWhiteNits
        {
            get;
        }
        public double? ProjectHdrPeakNits
        {
            get;
        }
        public string ProjectOutputProfile
        {
            get;
        }
        public string ContentFingerprint
        {
            get;
        }
        public bool MustNotReExpand
        {
            get;
        }
        public double? ContentPeakNits
        {
            get;
        }
        public string ContentPeakProvenance
        {
            get;
        }
        public IReadOnlyList<CompositeFrameInputInfo> Inputs
        {
            get;
        }
    }

    /// <summary>合成フレームの色定義と画素の表現を対応付けます。</summary>
    internal sealed record CompositeColorDescription(ColorEncoding Encoding, PixelEncoding Pixels);
    /// <summary>合成フレームを読み取るスコープのオプション機能です。所有者のスレッドでだけ使えます。</summary>
    internal interface ICompositeFrameAccess
    {
        /// <summary>null は同時参照数に固定の上限がない状態を表します。正の値は発行元バックエンドの上限で、
        /// ゼロと負の値は無効です。
        /// この値によってバックエンドの可用性が保証されたり、発行元のスコープが延長されたりすることはありません。</summary>
        int? MaximumInputViews
        {
            get;
        }
    }

    internal interface ICompositeFrameProvider
    {
        CompositeFrameStatus TryGetSources(out IReadOnlyList<HostObjectId> sources);
        CompositeFrameStatus TryGetCurrentFrame(HostObjectId source, out CompositeFrameInfo? frame);
        CompositeFrameStatus TryRegisterReader(out ICompositeFrameSnapshotReader? reader);
    }
    internal interface ICompositeFrameSnapshotReader : IDisposable
    {
        CompositeFrameStatus RequestLatest(HostObjectId source);
        CompositeFrameStatus TryTakeLatest(out CompositeFrameCpuSnapshot? snapshot);
        void Cancel();
    }
    internal interface ICompositeFramePresenter
    {
        CompositeFrameStatus TryGetCurrentFrame(HostObjectId exactSource, out CompositeFrameInfo? frame);
        CompositeFrameStatus TryUseCurrentFrame(HostObjectId exactSource, FrameStamp expectedFrame,
            ExecutionContextStamp ownerDrawContext, Action<ICompositeFrameReadScope> consumer,
            out ICompositeFrameSubmission? submission);
    }
    /// <summary>提示コールバックの間だけ借用できます。Retain だけでは読取り許可の期間は延びません。</summary>
    internal interface ICompositeFrameReadScope
    {
        CompositeFrameInfo Info
        {
            get;
        }
        IColorFrame Input
        {
            get;
        }
        ExecutionContextStamp Context
        {
            get;
        }
    }
    internal interface ICompositeFrameSubmission
    {
        ICompositeFrameGpuUse GpuUse
        {
            get;
        }
        /// <summary>所有者のスレッドから、対応する EndDraw の後で GPU マーカーの登録に成功した場合にだけ呼びます。
        /// 登録に失敗した場合は中止します。CPU 側の保護終了と GPU 側の後片付けは別に扱い、保持したグラフを再実行しません。</summary>
        CompositeFrameStatus EndDraw(bool imageSubmitted, bool endDrawSucceeded);
        CompositeFrameStatus Abort();
    }
    // パイプラインが発行したコールバックスコープだけが、既存のネイティブ消費口を公開する。
    // ここでは新しい読取り許可、状態所有者、ネイティブ型のインスタンス、完了証明を作らない。
    internal interface ICompositeFrameNativeReadScope : ICompositeFrameReadScope, IFrameDrawReadAuthority
    {
        IFrameDrawRetirement NativeRetirement
        {
            get;
        }
    }
    internal interface ICompositeFrameGpuUse
    {
        CompositeFrameStatus ReportCompleted(ExecutionContextStamp ownerDrawContext);
        void ReportCompletionUnknown(CompositeFrameStatus reason);
    }
    internal interface ICompositeFrameRootRegistrar
    {
        CompositeFrameStatus TryRegisterRoot(HostObjectId exactSource, Func<bool> requestDraw,
            out ICompositeFrameRootRegistration? registration);
    }
    internal interface ICompositeFrameRootRegistration : IDisposable
    {
        CompositeFrameStatus SubmitCpuReads(ExecutionContextStamp ownerContext);
        CompositeFrameStatus CompleteCpuReads(ExecutionContextStamp ownerContext);
    }
}
