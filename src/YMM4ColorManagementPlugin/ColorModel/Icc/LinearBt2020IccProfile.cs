using YMM4ColorManagementPlugin.ColorModel.Mathematics;
using System.IO;
using System.Reflection;

namespace YMM4ColorManagementPlugin.ColorModel.Icc
{
    /// <summary>線形 BT.2020 の埋め込み ICC を初回取得時に読み込みます。</summary>
    internal static class LinearBt2020IccProfile
    {
        public const string ResourceName = "YMM4ColorManagementPlugin.ColorModel.Assets.Icc.ITU-R_BT2020_D65_linear.icc";
        private static readonly Lazy<byte[]> ProfileBytes = new(Load);

        /// <summary>共有バイト列を返します。呼び出し側は読み取り専用として扱います。</summary>
        public static byte[] Bytes => ProfileBytes.Value;

        private static byte[] Load()
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName)
                ?? throw new InvalidOperationException($"Embedded linear BT.2020 ICC was not found: {ResourceName}");
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            return memory.ToArray();
        }
    }
}
