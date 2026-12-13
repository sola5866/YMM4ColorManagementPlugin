@{
    Sdk = @('PluginApi', 'Rendering/DirectX')
    Participants = @(
        'FileSource/FFmpeg'
        'FileSource/WIC'
        'FileWriter/FFmpeg'
        'VideoEffect/ColorSpaceTransform'
        'Preview'
    )
    Core = @(
        'ColorModel'
        'ColorPipeline'
        'Rendering/DirectX.Runtime'
        'Integration'
    )
    # 中核と SDK の参照は製品名で照合する。参加 DLL の参照先には Sdk だけを許可する。
    References = @{
        PluginApi = @()
        'Rendering.DirectX' = @('PluginApi')
        ColorModel = @('PluginApi')
        ColorPipeline = @('PluginApi', 'ColorModel')
        'Rendering.DirectX.Runtime' = @('PluginApi', 'Rendering.DirectX', 'ColorModel')
        Integration = @('PluginApi', 'Rendering.DirectX', 'ColorModel', 'ColorPipeline', 'Rendering.DirectX.Runtime')
    }
    Harmony = @('Integration', 'Preview')
    Neutral = @('PluginApi', 'ColorModel', 'ColorPipeline')
}
