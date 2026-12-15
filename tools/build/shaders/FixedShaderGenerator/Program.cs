using YMM4ColorManagementPlugin.FileWriter.FFmpeg.OutputProcessing.Gpu.D3D11.Packing;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.OutputProcessing.Gpu.D3D11.Resize;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using YMM4ColorManagementPlugin.FixedShaderGenerator;
using YMM4ColorManagementPlugin.ShaderBuild;

if (args is ["analytic", var analyticDirectory])
{
    Directory.CreateDirectory(analyticDirectory);
    ShaderBytecodeOutput.Compile(Path.Combine(analyticDirectory, "AnalyticTransform.cso"),
        AnalyticTransformShaderSource.Source, "YMM4Hdr.ColorSpaceTransformShader.hlsl", "main", "ps_5_0");
    ShaderBytecodeOutput.Compile(Path.Combine(analyticDirectory, "DrawingScan.cso"),
        FixedComputeSources.DrawingScanShader, "DrawingScan.hlsl", "Ymm4EncodingMain", "cs_5_0");
    ShaderBytecodeOutput.Compile(Path.Combine(analyticDirectory, "CanonicalRgbCopy.cso"),
        FixedComputeSources.CanonicalRgbCopy, "CanonicalRgbCopy.hlsl", "Ymm4EncodingMain", "cs_5_0");
    ShaderBytecodeOutput.Compile(Path.Combine(analyticDirectory, "EncodedValidation.cso"),
        FixedComputeSources.EncodedValidationSource, "EncodedValidation.hlsl", "Transform", "cs_5_0");
    FixedGraphCompiler.Compile(Path.Combine(analyticDirectory, "FixedGraph.cso"));
    FixedGraphCompiler.CompileIccDecode(Path.Combine(analyticDirectory, "IccDecode.cso"));
    return;
}

if (args is ["writer", var writerDirectory])
{
    Directory.CreateDirectory(writerDirectory);
    ShaderBytecodeOutput.Compile(Path.Combine(writerDirectory, "ResizeFp16.cso"),
        GpuResizeShaderSource.Source, "YMM4Hdr.FfmpegWriterResize.hlsl", "Resize", "cs_5_0");
    ShaderBytecodeOutput.Compile(Path.Combine(writerDirectory, "ResizeFp32.cso"),
        GpuResizeShaderSource.Source.Replace("float4(RoundHalfEven(rgb.r),RoundHalfEven(rgb.g),RoundHalfEven(rgb.b),1.0)",
            "float4(rgb,1.0)", StringComparison.Ordinal), "YMM4Rgb.FfmpegWriterResize.hlsl", "Resize", "cs_5_0");
    ShaderBytecodeOutput.Compile(Path.Combine(writerDirectory, "StandardSdr.cso"),
        StandardSdrShader.BuildSource(), "Writer.StandardSdr.hlsl", "Transform", "cs_5_0");
    ShaderBytecodeOutput.Compile(Path.Combine(writerDirectory, "PackGeneral.cso"),
        GpuPackingShaderSource.General, "Writer.Pack.hlsl", "Pack", "cs_5_0");
    ShaderBytecodeOutput.Compile(Path.Combine(writerDirectory, "PackNativeY.cso"),
        GpuPackingShaderSource.NativeY, "Writer.PackNativeY.hlsl", "StorePlane", "cs_5_0");
    ShaderBytecodeOutput.Compile(Path.Combine(writerDirectory, "PackNativeUv.cso"),
        GpuPackingShaderSource.NativeUv, "Writer.PackNativeUv.hlsl", "StorePlane", "cs_5_0");
    ShaderBytecodeOutput.Compile(Path.Combine(writerDirectory, "TieQuant.cso"),
        TieQuantShader.Source, "Writer.Pack.hlsl", "TieQuant", "cs_5_0");
    return;
}

throw new ArgumentException("Expected analytic or writer followed by an output directory.");
