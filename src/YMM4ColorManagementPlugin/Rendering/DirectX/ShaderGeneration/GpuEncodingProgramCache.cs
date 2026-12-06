using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.ColorModel.Mathematics;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration
{
    // 処理器または操作が所有する上限付きキャッシュには、変更不可の準備結果だけを保持する。
    // フレーム、要求、借用中の解決器、デバイス、ネイティブ資源は持ち込まない。
    internal sealed class GpuEncodingProgramCache
    {
        private readonly List<Entry> entries = [];
        private DirectXRgbMapping? selectedMapping;
        private RgbMappingShaderSource.PreparedMapping? currentMapping;
        private (DirectXRgbMapping Choice, ColorEncodingPlan Output)? currentMappedChoice;
        private long mappingPreparations;
        internal long MappingPreparationsForTests
        {
            get
            {
                lock (entries)
                {
                    return mappingPreparations;
                }
            }
        }
        internal RgbMappingShaderSource.PreparedMapping PrepareMapping(DirectXRgbMapping choice, ColorEncodingPlan output)
        {
            lock (entries)
            {
                if (currentMappedChoice is { } found && ReferenceEquals(found.Choice, choice)
                    && ReferenceEquals(found.Output, output))
                {
                    return currentMapping!;
                }

                // 係数が一致した組だけ保持する。次の更新でも同じ計画なら行列の比較を省ける。
                choice.RequireOutputPrimaries(output);
                var previous = currentMapping;
                var equivalent = previous is not null && previous.Matches(choice.Tone, choice.Gamut, output, choice.Lut)
                    ? previous : null;
                var prepared = choice.PrepareShaderSource(equivalent, out var created);
                if (created)
                {
                    mappingPreparations++;
                }

                currentMapping = prepared;
                currentMappedChoice = (choice, output);
                return prepared;
            }
        }

        internal DirectXRgbMapping SelectMapping(ColorEncodingPlan output, MobiusToneMappingPlan? tone,
            GamutMappingPlan? gamut, PqIndexedRgbToneMapping? lut)
        {
            lock (entries)
            {
                if (selectedMapping is { } current && current.Matches(output, tone, gamut, lut))
                {
                    return current;
                }

                return selectedMapping = new(output, tone, gamut, lut);
            }
        }

        internal int CountForTests
        {
            get
            {
                lock (entries)
                {
                    return entries.Count;
                }
            }
        }
        internal GpuEncodingProgram? Get(ColorEncodingPlan before, ColorEncodingPlan after, PixelEncoding target, bool alias, string? mapping, PqIndexedRgbToneLut? lut = null)
        {
            lock (entries)
            {
                foreach (var entry in entries)
                {
                    if (ReferenceEquals(entry.Before, before) && ReferenceEquals(entry.After, after) && entry.Target == target && entry.Alias == alias && entry.Mapping == mapping && ReferenceEquals(entry.Lut, lut))
                    {
                        return entry.Program;
                    }
                }

                var program = alias ? GpuEncodingProgram.GenerateForRuntime(before) : GpuEncodingProgram.GenerateRgbConversion(before, after, target);
                if (program is not null && mapping is not null)
                {
                    program = program.WithLinearMapping(mapping, lut);
                }

                if (entries.Count == 8)
                {
                    entries.RemoveAt(0);
                }

                entries.Add(new(before, after, target, alias, mapping, lut, program));
                return program;
            }
        }
        private sealed record Entry(ColorEncodingPlan Before, ColorEncodingPlan After, PixelEncoding Target, bool Alias, string? Mapping, PqIndexedRgbToneLut? Lut, GpuEncodingProgram? Program);
    }
}
