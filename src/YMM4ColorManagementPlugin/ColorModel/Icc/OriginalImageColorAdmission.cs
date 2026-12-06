using System.Runtime.CompilerServices;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.FileSource;

namespace YMM4ColorManagementPlugin.ColorModel.Icc
{
    /// <summary>固定された原画の画像モデルと ICC の組を、最初の受付で検証します。</summary>
    internal static class OriginalImageColorAdmission
    {
        private sealed class Admission
        {
            internal bool Validated;
        }

        private static readonly ConditionalWeakTable<OriginalImageDescription, Admission> admissions = new();

        internal static void RequireIcc(OriginalImageDescription description, bool providerValidatedIcc,
            ICpuResourceMemoryBudget? budget = null)
        {
            if (description.OriginalGray)
            {
                throw new NotSupportedException("gray-image-icc-model-unsupported");
            }

            if (providerValidatedIcc)
            {
                return;
            }

            var admission = admissions.GetOrCreateValue(description);
            lock (admission)
            {
                if (admission.Validated)
                {
                    return;
                }

                var color = description.SourceColor;
                using var workspace = budget?.Reserve(checked(color.IccByteLength * 3L + 4L * 1024 * 1024), "original-provider-icc-validation");
                workspace?.Commit();
                IccInputProfileValidator.ValidateDirect2DImageProfile(color.CopyIccBytes(), description.Model);
                admission.Validated = true;
            }
        }
    }
}
