global using CstInputFacts = (string? Transfer, double? ReferenceWhiteNits, double? NominalPeakNits,
    double? HlgPeakNits, double? SourcePeakNits, double? EffectWhiteNits, double? ProjectInputWhiteNits);
global using CstScenePlacement = (double WhiteNits, double UnitNits, double PeakNits);
global using CstInputEncoding = (string Gamut, string Transfer, double Gamma, bool Scene, double White, double Peak,
    double? HlgGamma, double? SceneUnitNits);
global using CstOutputEncoding = (string Gamut, string Transfer, double Gamma, bool Scene, double White, double Peak, double? HlgGamma);
global using CstOutputFacts = (string Transfer, double ReferenceWhiteNits, double NominalPeakNits, double? ProjectHdrPeakNits, double? TimelineHdrTargetPeakNits);
global using CstPreparedTone = (float Peak, float Output, float Knee, float Scale, float Coefficient, float Mix, int Mode);
// 入力ピークがない要求は RGB クリップ。マッピング方式を選ぶ前の値を保持する。
global using CstToneRequest = (double? InputNits, double OutputNits, double KneeNits, double Scale, double MixPercent);
