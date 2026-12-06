
namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Plans
{
    /// <summary>エンコーダーに渡す画像の条件です。確定後は変更せず、実行資源は保持しません。</summary>
    internal sealed record ResolvedOutputImagePlan(
        string WhitePoint,
        int SourceWidth,
        int SourceHeight,
        string Profile,
        string Primaries,
        string Transfer,
        bool AllowsStaticHdrMetadata,
        double ReferenceWhiteNits,
        double TargetPeakNits,
        WriterColorTransformPlan ColorTransform,
        WriterOutputMappingPlan Mapping,
        bool RequiresResize,
        ResolvedOutputLayout Layout,
        string ColorTransformIdentity)
    {
        internal static ResolvedOutputImagePlan Resolve(ResolvedEncodingPlan plan, WriterColorTransformPlan transform)
        {
            ArgumentNullException.ThrowIfNull(plan);
            ArgumentNullException.ThrowIfNull(transform);
            if (transform.Profile != plan.ColorSpace)
            {
                throw new InvalidDataException("The output color transform does not match the resolved delivery profile.");
            }

            return new(
                "D65",
                plan.Media.Width,
                plan.Media.Height,
                plan.ColorSpace,
                plan.DeliveryPrimaries,
                plan.DeliveryTransfer,
                plan.AllowsStaticHdrMetadata,
                transform.White,
                transform.Peak,
                transform,
                WriterOutputMappingPlan.Resolve(transform),
                plan.Media.Width != plan.Layout.Width || plan.Media.Height != plan.Layout.Height,
                ResolvedOutputLayout.Resolve(plan),
                transform.Identity);
        }
    }
}
