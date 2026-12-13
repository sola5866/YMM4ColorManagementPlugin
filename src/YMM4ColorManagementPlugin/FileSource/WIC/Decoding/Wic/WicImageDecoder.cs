using YMM4ColorManagementPlugin.FileSource.WIC.Execution.Memory;
using PixelFormat = Vortice.WIC.PixelFormat;
using System.IO;
using System.Runtime.InteropServices;
using Vortice.WIC;
using YMM4ColorManagementPlugin.FileSource.WIC.Decoding.Contracts;

namespace YMM4ColorManagementPlugin.FileSource.WIC.Decoding.Wic
{
    internal static class WicImageDecoder
    {
        internal static long DecodeAttemptsForTests;
        internal static Action? BeforePixelsAllocationForTests;

        internal static DecodedImage Decode(string filePath, CancellationToken cancellation = default)
            => Decode(ReadFile(filePath, cancellation), cancellation);

        // 並行するファイル書き込みを禁止した状態で、一回分の入力を読み取る。
        internal static byte[] ReadFile(string filePath, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            byte[] bytes;
            using (var file = OpenRead(filePath))
            {
                bytes = new byte[checked((int)file.Length)];
                file.ReadExactly(bytes);
            }
            cancellation.ThrowIfCancellationRequested();
            return bytes;
        }

        internal static FileStream OpenRead(string filePath, InputCpuMemoryBudget? budget = null)
        {
            var file = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                if (file.Length < 1 || file.Length > Array.MaxLength)
                {
                    throw new NotSupportedException("image-file-size");
                }

                return file;
            }
            catch { file.Dispose(); throw; }
        }

        internal static DecodedImage Decode(byte[] bytes, CancellationToken cancellation = default)
            => Decode(bytes, cancellation, budget: null);
        internal static DecodedImage Decode(byte[] bytes, CancellationToken cancellation, InputCpuMemoryBudget? budget)
        {
            InputMemoryAllocation? claim = null;
            try
            {
                // WIC オブジェクトと一時領域を解放してから、ピーク時の予約量を
                // 取得結果が保持する不変データの容量まで減らす。
                var result = DecodeCore(bytes, cancellation, budget, out claim);
                var arrays = new HashSet<ushort[]>(ReferenceEqualityComparer.Instance) { result.Samples };
                if (result.SeparateAlpha is not null)
                {
                    arrays.Add(result.SeparateAlpha);
                }

                claim?.ReduceTo(checked(arrays.Sum(x => x.LongLength * 2) + result.Facts.IccProfile.LongLength));
                claim?.Commit();
                result.MemoryClaim = claim;
                claim = null;
                return result;
            }
            finally { claim?.Dispose(); }
        }
        private static DecodedImage DecodeCore(byte[] bytes, CancellationToken cancellation,
            InputCpuMemoryBudget? budget, out InputMemoryAllocation? claim)
        {
            claim = null;
            cancellation.ThrowIfCancellationRequested();
            if (bytes.Length < 1)
            {
                throw new NotSupportedException("image-file-size");
            }

            Interlocked.Increment(ref DecodeAttemptsForTests);
            var storage = OriginalImageMetadataReader.Read(bytes, retrieve: false);
            using var stream = new MemoryStream(bytes, false);
            using var factory = new IWICImagingFactory();
            using var decoder = factory.CreateDecoderFromStream(stream, DecodeOptions.CacheOnDemand);
            if (decoder.FrameCount != 1)
            {
                throw WicImageReadFailure.UseStandardWic(new NotSupportedException("multiple-image-frames"));
            }

            using var frame = decoder.GetFrame(0);
            frame.GetSize(out var width, out var height);
            frame.GetResolution(out var dpiX, out var dpiY);
            PluginApi.ColorDpi? dpi = (float)dpiX > 0 && (float)dpiY > 0 && float.IsFinite((float)dpiX) && float.IsFinite((float)dpiY)
                ? new((float)dpiX, (float)dpiY) : null;
            var count = checked((long)width * height);
            if (width < 1 || height < 1 || count > Array.MaxLength / 4 || (long)width * 8 > int.MaxValue)
            {
                throw new NotSupportedException("image-dimensions");
            }
            // 整数サンプルと変換器・デコーダーの作業領域が同時に必要なときの容量を予約する。
            // 取得後は保存するサンプル配列と ICC の容量に絞る。
            // ICC の形式上限は 16 MiB で、予約には同時に保持するコピーも含める。
            claim = budget?.Reserve(checked(count * 48 + (storage.Declarations.IccState != EmbeddedImageIccState.Absent ? 64L * 1024 * 1024 : 0)), "wic-decode-and-original");
            BeforePixelsAllocationForTests?.Invoke();
            storage = OriginalImageMetadataReader.Read(bytes);
            var sourceFormat = frame.PixelFormat;
            var depth = SampleDepth(sourceFormat, out var alpha);
            var cmyk = sourceFormat == PixelFormat.Format32bppCMYK || sourceFormat == PixelFormat.Format64bppCMYK
                || sourceFormat == PixelFormat.Format40bppCMYKAlpha || sourceFormat == PixelFormat.Format80bppCMYKAlpha;
            var acquisitionId = Guid.NewGuid();
            var declarations = storage.Declarations;
            var profile = storage.Profile;
            var indexed = sourceFormat == PixelFormat.Format1bppIndexed ? 1 : sourceFormat == PixelFormat.Format2bppIndexed ? 2 :
                sourceFormat == PixelFormat.Format4bppIndexed ? 4 : sourceFormat == PixelFormat.Format8bppIndexed ? 8 : 0;
            if (indexed > 0)
            {
                alpha = AlphaMode.Straight;
            }

            if (cmyk)
            {
                // デバイスの成分を直接読み取る。WIC で RGBA に変換すると、
                // ICC を適用する前に素材の CMYK の意味が失われる。
                var channels = alpha == AlphaMode.Opaque ? 4 : 5;
                var raw = new byte[checked(width * height * channels * (depth / 8))];
                frame.CopyPixels(checked(width * channels * (depth / 8)), raw);
                var device = new ushort[checked(width * height * 4)];
                var separate = channels == 5 ? new ushort[width * height] : null;
                ushort Sample(int index) => depth == 8 ? (ushort)(raw[index] * 257) : System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(index * 2, 2));
                for (var p = 0; p < width * height; p++)
                {
                    for (var c = 0; c < 4; c++)
                    {
                        device[p * 4 + c] = Sample(p * channels + c);
                    }

                    if (separate is not null)
                    {
                        separate[p] = Sample(p * channels + 4);
                    }
                }
                cancellation.ThrowIfCancellationRequested();
                return new(width, height, device, new(storage.Container, default,
                    profile, "native CMYK integer components; no RGB storage conversion", sourceFormat, depth, alpha, acquisitionId)
                {
                    Dpi = dpi,
                    ColorModel = ImageDeviceColorModel.Cmyk,
                    Declarations = declarations
                }, separateAlpha: separate);
            }
            using var converter = factory.CreateFormatConverter();
            // 整数形式の変換を一回だけ行い、元のアルファの乗算状態を保持する。
            // 乗算済みの成分をストレートアルファの整数配列に通して再量子化しない。
            converter.Initialize(frame, alpha == AlphaMode.Premultiplied ? PixelFormat.Format64bppPRGBA : PixelFormat.Format64bppRGBA).CheckError();
            var pixels = new ushort[checked(width * height * 4)];
            var pinned = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            try
            {
                converter.CopyPixels(checked(width * 8), checked(pixels.Length * sizeof(ushort)), pinned.AddrOfPinnedObject());
            }
            finally { pinned.Free(); }
            cancellation.ThrowIfCancellationRequested();
            return new(width, height, pixels, new(storage.Container, default, profile,
                "integer-storage;original-container-color-declarations-inspected;ICC-interpretation-pending", sourceFormat, depth, alpha,
                acquisitionId)
            {
                Declarations = declarations,
                Dpi = dpi,
                OriginalIndexDepth = storage.OriginalIndexDepth > 0 ? storage.OriginalIndexDepth : indexed,
                OriginalGray = storage.OriginalGray || sourceFormat == PixelFormat.Format8bppGray || sourceFormat == PixelFormat.Format16bppGray
            });
        }

        private static int SampleDepth(Guid format, out AlphaMode alpha)
        {
            alpha = AlphaMode.Straight;
            if (format == PixelFormat.Format40bppCMYKAlpha)
            {
                return 8;
            }

            if (format == PixelFormat.Format80bppCMYKAlpha)
            {
                return 16;
            }

            if (format == PixelFormat.Format32bppCMYK)
            {
                alpha = AlphaMode.Opaque;
                return 8;
            }
            if (format == PixelFormat.Format64bppCMYK)
            {
                alpha = AlphaMode.Opaque;
                return 16;
            }
            if (format == PixelFormat.Format64bppPRGBA || format == PixelFormat.Format64bppPBGRA)
            {
                alpha = AlphaMode.Premultiplied;
                return 16;
            }
            if (format == PixelFormat.Format32bppPBGRA || format == PixelFormat.Format32bppPRGBA)
            {
                alpha = AlphaMode.Premultiplied;
                return 8;
            }
            if (format == PixelFormat.Format64bppRGBA || format == PixelFormat.Format64bppBGRA)
            {
                return 16;
            }

            if (format == PixelFormat.Format32bppRGBA || format == PixelFormat.Format32bppBGRA)
            {
                return 8;
            }

            alpha = AlphaMode.Opaque;
            if (format == PixelFormat.Format48bppRGB || format == PixelFormat.Format64bppRGB || format == PixelFormat.Format16bppGray)
            {
                return 16;
            }

            if (format == PixelFormat.Format24bppRGB || format == PixelFormat.Format24bppBGR || format == PixelFormat.Format32bppRGB
                || format == PixelFormat.Format32bppBGR || format == PixelFormat.Format8bppGray
                || format == PixelFormat.Format1bppIndexed || format == PixelFormat.Format2bppIndexed
                || format == PixelFormat.Format4bppIndexed || format == PixelFormat.Format8bppIndexed)
            {
                return 8;
            }

            throw new NotSupportedException("image-native-pixel-format-unsupported");
        }
    }
}
