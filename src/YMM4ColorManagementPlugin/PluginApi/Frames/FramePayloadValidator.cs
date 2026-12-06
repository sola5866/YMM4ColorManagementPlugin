using System.Buffers.Binary;

namespace YMM4ColorManagementPlugin.PluginApi.Frames
{
    internal static class FramePayloadValidator
    {
        /// <summary>余白のないリトルエンディアン RGBA16F を検証します。全成分が有限で、アルファ 0 の RGB は 0 であることを確認します。</summary>
        public static bool TryValidateCanonicalRgba16Float(
            ReadOnlySpan<byte> payload,
            int width,
            int height,
            out string reason)
        {
            if (width <= 0 || height <= 0)
            {
                return Fail("frame-size-invalid", out reason);
            }

            int expectedLength;
            try
            {
                expectedLength = checked(width * height * 8);
            }
            catch (OverflowException)
            {
                return Fail("frame-size-overflow", out reason);
            }
            if (payload.Length != expectedLength)
            {
                return Fail("frame-payload-length-mismatch", out reason);
            }

            for (var offset = 0; offset < payload.Length; offset += 8)
            {
                var r = ReadHalf(payload, offset);
                var g = ReadHalf(payload, offset + 2);
                var b = ReadHalf(payload, offset + 4);
                var a = ReadHalf(payload, offset + 6);
                if (!float.IsFinite(r) || !float.IsFinite(g) || !float.IsFinite(b) || !float.IsFinite(a))
                {
                    return Fail("frame-payload-nonfinite", out reason);
                }

                if (a is < 0 or > 1)
                {
                    return Fail("frame-alpha-out-of-range", out reason);
                }

                if (a == 0 && (r != 0 || g != 0 || b != 0))
                {
                    return Fail("frame-transparent-rgb-nonzero", out reason);
                }
            }

            reason = string.Empty;
            return true;
        }

        private static float ReadHalf(ReadOnlySpan<byte> payload, int offset) =>
            (float)BitConverter.UInt16BitsToHalf(
                BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(offset, 2)));

        private static bool Fail(string value, out string reason)
        {
            reason = value;
            return false;
        }
    }
}
