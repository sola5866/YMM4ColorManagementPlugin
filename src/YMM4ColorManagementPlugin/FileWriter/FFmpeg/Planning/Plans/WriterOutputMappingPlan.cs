
namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Plans
{
    /// <summary>出力の原色で表した RGB に、伝達関数の符号化前に適用するマッピングを表します。</summary>
    internal sealed record WriterOutputMappingPlan(string Tone, string Gamut, string Domain, string Identity)
    {
        internal const string ProcessingDomain = "writer-output-mapping-v1";

        internal static WriterOutputMappingPlan Resolve(WriterColorTransformPlan transform)
        {
            ArgumentNullException.ThrowIfNull(transform);
            return new(transform.Tone, transform.Gamut, ProcessingDomain, transform.Identity);
        }
    }
}
