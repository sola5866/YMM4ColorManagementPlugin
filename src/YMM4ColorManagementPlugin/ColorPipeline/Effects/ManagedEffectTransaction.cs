using YMM4ColorManagementPlugin.ColorPipeline.Frames.State;
using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.ColorPipeline.Frames;
using YMM4ColorManagementPlugin.ColorPipeline.Projects;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Effects
{
    /// <summary>一回のルート Update を同期的に扱います。中核はネイティブの DrawDescription を DrawResult に保持します。
    /// このレコードには独立して保持した入力と、固定した観測値を格納します。</summary>
    internal sealed class ManagedEffectTransaction(FrameStateOwner owner, FrameSourceHandle source, FrameExecutionToken token,
        EffectExecutionStamp effect, EffectColorState color, ColorEncoding? processing,
        ProjectColorDefinitionSnapshot definitions, CancellationToken cancellation,
        ManagedEffectProcessingSemantics? projectSemantics = null, HostDrawResultId drawResult = default, double? projectInputWhiteNits = null, ManagedEffectProjectColorContext? projectOutputContext = null) : IManagedEffectTransaction, IFrameUpdateReadAuthority
    {
        internal FrameSourceHandle Source { get; } = source;
        internal FrameExecutionToken Token { get; } = token;
        internal int Thread { get; } = Environment.CurrentManagedThreadId;
        internal bool Closing;
        internal IColorFrame? OwnedInput;
        internal IManagedEffectUpdateScope? OwnedScope;
        internal ManagedEffectResult? OwnedResult;
        internal IColorFrame? OwnedResultOutput;
        internal ColorFrameInfo? CandidateHeader;
        private ColorFrameInfo? inputHeader;
        public FrameStamp Frame => Token.Frame;
        public EffectExecutionStamp Effect { get; } = effect;
        public ExecutionContextStamp Context => Token.Context;
        public IColorFrame Input => !Closing && OwnedInput is { } input ? input : throw new ObjectDisposedException(nameof(ManagedEffectTransaction));
        public EffectColorState CurrentColorState { get; } = color;
        public ColorEncoding? ProjectProcessingEncoding { get; } = processing;
        public ManagedEffectProcessingSemantics? ProjectProcessingSemantics { get; } = projectSemantics;
        public double? ProjectInputWhiteNits { get; } = projectInputWhiteNits;
        public ManagedEffectProjectColorContext? ProjectOutputContext { get; } = projectOutputContext;
        public HostDrawResultId DrawResult { get; } = drawResult;
        public IColorDefinitionView Definitions { get; } = definitions.View;
        public bool IsCurrent => !Closing && !Cancellation.IsCancellationRequested && owner.IsManagedEffectCurrent(this);
        public CancellationToken Cancellation { get; } = cancellation;
        internal void Acquire(IColorFrame borrowed)
        {
            Validate();
            inputHeader = borrowed.Info;
            if (inputHeader.Frame != Frame || inputHeader.Context != Context)
            {
                throw new InvalidOperationException("Managed input differs from its exact root frame.");
            }

            OwnedInput = FrameBorrow.RetainExact(borrowed);
            Validate();
            if (!FrameBorrow.Matches(inputHeader, OwnedInput.Info))
            {
                throw new InvalidOperationException("Managed input changed across retain.");
            }

            Validate();
        }
        internal void Validate()
        {
            Cancellation.ThrowIfCancellationRequested();
            if (!IsCurrent)
            {
                throw new InvalidOperationException("Managed effect transaction is stale.");
            }
        }
        internal void ValidateResult(ManagedEffectResult result)
        {
            Validate();
            var header = result.Output.Info;
            if (header.Frame != Frame || header.Context != Context || header.Effect != Effect
                || result.DrawResult.HostGeneration != Effect.HostGeneration || result.DrawResult.OperationGeneration != Effect.OperationGeneration
                || result.ColorState.ContextGeneration != Effect.ContextGeneration || DrawResult.IsValid && result.DrawResult != DrawResult)
            {
                throw new InvalidOperationException("Managed result differs from its exact transaction.");
            }

            if (!FrameBorrow.Matches(inputHeader!, OwnedInput!.Info) || !FrameBorrow.Matches(header, result.Output.Info))
            {
                throw new InvalidOperationException("Managed facts changed during result validation.");
            }

            Validate();
            CandidateHeader = header;
        }
    }
}
