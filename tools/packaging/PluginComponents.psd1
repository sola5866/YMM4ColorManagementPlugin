@{
    Standalone = @(
        'FileSource/FFmpeg'
        'FileSource/WIC'
        'FileWriter/FFmpeg'
        'VideoEffect/ColorSpaceTransform'
        'Preview'
    )
    ManagedOnly = @(
        'PluginApi'
        'ColorModel'
        'ColorPipeline'
        'Rendering/DirectX'
        'Integration'
    )
    Neutral = @('PluginApi', 'ColorModel', 'ColorPipeline')
}
