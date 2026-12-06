namespace YMM4ColorManagementPlugin.PluginApi.Color
{
    internal enum ColorTransformOperation
    {
        EffectTransform,
        InputToCanonical,
        PreviewCommonTransform,
        PreviewDisplayTransform,
        ExportOutputTransform,
    }

    internal enum ColorTransformDirection
    {
        Forward,
        Inverse,
    }

    internal enum ColorTransformBackendResultCode
    {
        Supported,
        Unsupported,
        Unavailable,
        Invalid,
        Faulted,
    }

    /// <summary>変換の片側で使う色域と白色点、伝達、コード範囲、輝度の単位を指定します。</summary>
    internal sealed record ColorTransformColorDescriptor(
        string GamutId,
        string WhitePointId,
        string TransferId,
        double Gamma,
        double ReferenceWhiteNits,
        double NominalPeakNits,
        string MatrixId,
        string RangeId,
        string ReferenceKind,
        double UnitNits);

    internal sealed record ColorTransformNumericDomain(
        bool AllowsNegative,
        bool AllowsOverRange,
        bool RejectsNonFinite);

    internal sealed record ColorTransformAlphaContract(
        bool IsPremultiplied,
        bool RejectsInvalidPremultiplication);

    internal sealed record ColorTransformSelection(
        string ConfigBundleId,
        string ConfigContentHash,
        string TransformId,
        string ProviderVersionPolicy);

}
