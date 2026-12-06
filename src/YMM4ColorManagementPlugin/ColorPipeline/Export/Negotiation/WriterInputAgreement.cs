using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.FileWriter;
using YMM4ColorManagementPlugin.ColorPipeline.Projects;
using YMM4ColorManagementPlugin.ColorPipeline.Effects;

namespace YMM4ColorManagementPlugin.ColorPipeline.Export.Negotiation
{
    // 書き出し開始時に固定したプロジェクトから出力色を取得し、受信側に渡す解像度・識別子と組み合わせる。
    internal static class WriterInputAgreement
    {
        internal static ProjectColorContext CreateProjectColorContext(ProjectColorOperationSnapshot operation)
        {
            ArgumentNullException.ThrowIfNull(operation);
            operation.RequireExportSettings();
            var project = operation.ProjectOwner ?? throw new ArgumentException("A store-issued Project operation is required.");
            return EffectProcessingProjection.GetFrameColorContext(operation.GetEffectColor(project))
                ?? throw new InvalidOperationException("The writer's frozen project output color is unavailable.");
        }
        internal static VideoFileWriterColorContext CreateContext(ProjectColorOperationSnapshot operation, string token,
            int width, int height, IResourceMemoryHost? resourceMemory = null)
            => new(token, CreateProjectColorContext(operation), width, height, resourceMemory);
    }
}
