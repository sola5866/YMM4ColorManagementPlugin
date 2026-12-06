using YMM4ColorManagementPlugin.ColorModel.Mathematics;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Projection
{
    // 設定の改訂ごとに本体の計画を束縛する。更新中の呼出しに探索や反射は不要。
    internal sealed class CstPlanningEndpoint
    {
        internal bool InheritInput
        {
            get;
        }
        internal bool TimelineOutput
        {
            get;
        }
        internal bool AutomaticTone
        {
            get;
        }
        internal bool MapsAreSupported
        {
            get;
        }
        internal Func<double?, double?, CstScenePlacement?> PlaceScene
        {
            get;
        }
        internal Func<CstInputFacts, CstScenePlacement?, CstInputEncoding> ChooseInput
        {
            get;
        }
        internal Func<CstInputFacts, double?> InputWhite
        {
            get;
        }
        internal Func<CstInputFacts, CstScenePlacement?, double> InputPeak
        {
            get;
        }
        internal Func<double?, double> InputPqPeak
        {
            get;
        }
        internal Func<double, double?, CstOutputEncoding> ChooseOutput
        {
            get;
        }
        internal Func<CstOutputFacts, double> OutputPeak
        {
            get;
        }
        private readonly Func<CstPreparedTone?, (int Mode, double StartPercent, float RelativePeak)?> chooseGamut;
        internal string? Lut
        {
            get;
        }

        private readonly Func<CstPreparedTone?> manualTone;
        private readonly Func<Func<double>, Func<double>, CstPreparedTone> automaticTone;

        internal CstPlanningEndpoint(Func<string, object?> resolve)
        {
            T Require<T>(string operation) => resolve(operation) is T value ? value
                : throw new NotSupportedException("cst-plan-operation:" + operation);

            (InheritInput, TimelineOutput, AutomaticTone, MapsAreSupported) = Require<(bool, bool, bool, bool)>("routes");
            PlaceScene = Require<Func<double?, double?, CstScenePlacement?>>("scene-placement");
            ChooseInput = Require<Func<CstInputFacts, CstScenePlacement?, CstInputEncoding>>("input-encoding");
            InputWhite = Require<Func<CstInputFacts, double?>>("input-white");
            InputPeak = Require<Func<CstInputFacts, CstScenePlacement?, double>>("input-peak");
            InputPqPeak = Require<Func<double?, double>>("input-pq-peak");
            ChooseOutput = Require<Func<double, double?, CstOutputEncoding>>("output-encoding");
            OutputPeak = Require<Func<CstOutputFacts, double>>("output-peak");
            manualTone = Require<Func<CstPreparedTone?>>("manual-tone");
            automaticTone = Require<Func<Func<double>, Func<double>, CstPreparedTone>>("automatic-tone");
            chooseGamut = Require<Func<CstPreparedTone?, (int, double, float)?>>("gamut");
            Lut = (string?)resolve("lut");
        }

        internal MobiusToneMappingPlan? ManualTone()
            => manualTone() is { } values ? Restore(values) : null;

        internal MobiusToneMappingPlan AutomaticToneFor(Func<double> readOutputPeak, Func<double> readInputPeak)
            => Restore(automaticTone(readOutputPeak, readInputPeak));

        internal (int Mode, double StartPercent, float RelativePeak)? Gamut(MobiusToneMappingPlan? tone)
            => chooseGamut(tone is null ? null : (tone.Peak, tone.Output, tone.Knee, tone.Scale, tone.Coefficient, tone.ChannelMix, tone.Mode));

        private static MobiusToneMappingPlan Restore(CstPreparedTone values)
            => MobiusToneMappingPlan.Restore(values.Peak, values.Output, values.Knee, values.Scale, values.Coefficient, values.Mix, values.Mode);
    }
}
