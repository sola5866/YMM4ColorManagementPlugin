namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.ColorSettings
{
    public enum ColorSpaceTransformToneMappingMode
    {
        None,

        Clip,
        Mobius,
        Ymm4Hlg,
        Ymm4Pq,
    }

    public enum ColorSpaceTransformGamutMappingMode
    {
        None,

        Clip,

        LuminancePreservingSoftCompression,
    }
}
