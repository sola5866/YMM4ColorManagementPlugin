// 復号済み画素の配置、メタデータ、受け渡し形式を定義する。
using System.IO;
using System.Numerics;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts
{
    internal enum DecodedPixelStorage
    {
        Unknown = 0,
        Yuv420P = 1,
        Yuv420P10Le = 2,
        Nv12 = 3,
        P010 = 4,
        Yuv420P12Le = 5,
        Bgra = 6,
        Rgba = 7,
        Yuv422P = 8,
        Yuv422P10Le = 9,
        Yuv422P12Le = 10,
        Yuv444P = 11,
        Yuv444P10Le = 12,
        Yuv444P12Le = 13,
        P012 = 14,
        Yuy2 = 15,
        Y210 = 16,
        Y212 = 17,
        Ayuv = 18,
        Y410 = 19,
        Y412 = 20,
        Gbrp = 21,
        Gbrp10Le = 22,
        Gbrp12Le = 23,
        X2Bgr10Le = 24,
    }

    internal enum DecodedColorFamily
    {
        Unknown = 0,
        Yuv,
        Rgb,
    }

    internal static class DecodedStorageIdentity
    {
        internal static int? GetBitDepth(DecodedPixelStorage storage) => storage switch
        {
            DecodedPixelStorage.Yuv420P or DecodedPixelStorage.Nv12
                or DecodedPixelStorage.Bgra or DecodedPixelStorage.Rgba
                or DecodedPixelStorage.Yuv422P or DecodedPixelStorage.Yuv444P
                or DecodedPixelStorage.Yuy2 or DecodedPixelStorage.Ayuv
                or DecodedPixelStorage.Gbrp => 8,
            DecodedPixelStorage.Yuv420P10Le or DecodedPixelStorage.P010
                or DecodedPixelStorage.Yuv422P10Le or DecodedPixelStorage.Yuv444P10Le
                or DecodedPixelStorage.Y210 or DecodedPixelStorage.Y410
                or DecodedPixelStorage.Gbrp10Le or DecodedPixelStorage.X2Bgr10Le => 10,
            DecodedPixelStorage.Yuv420P12Le or DecodedPixelStorage.P012
                or DecodedPixelStorage.Yuv422P12Le or DecodedPixelStorage.Yuv444P12Le
                or DecodedPixelStorage.Y212 or DecodedPixelStorage.Y412
                or DecodedPixelStorage.Gbrp12Le => 12,
            _ => null,
        };

        internal static DecodedColorFamily GetColorFamily(DecodedPixelStorage storage) => storage switch
        {
            DecodedPixelStorage.Bgra or DecodedPixelStorage.Rgba
                or DecodedPixelStorage.Gbrp or DecodedPixelStorage.Gbrp10Le
                or DecodedPixelStorage.Gbrp12Le or DecodedPixelStorage.X2Bgr10Le => DecodedColorFamily.Rgb,
            _ when GetBitDepth(storage) is not null => DecodedColorFamily.Yuv,
            _ => DecodedColorFamily.Unknown,
        };

        internal static string GetStableId(DecodedPixelStorage storage) =>
            storage switch
            {
                DecodedPixelStorage.Yuv420P => "yuv420p",
                DecodedPixelStorage.Yuv420P10Le => "yuv420p10le",
                DecodedPixelStorage.Nv12 => "nv12",
                DecodedPixelStorage.P010 => "p010",
                DecodedPixelStorage.Yuv420P12Le => "yuv420p12le",
                DecodedPixelStorage.Bgra => "bgra",
                DecodedPixelStorage.Rgba => "rgba",
                DecodedPixelStorage.Yuv422P => "yuv422p",
                DecodedPixelStorage.Yuv422P10Le => "yuv422p10le",
                DecodedPixelStorage.Yuv422P12Le => "yuv422p12le",
                DecodedPixelStorage.Yuv444P => "yuv444p",
                DecodedPixelStorage.Yuv444P10Le => "yuv444p10le",
                DecodedPixelStorage.Yuv444P12Le => "yuv444p12le",
                DecodedPixelStorage.P012 => "p012",
                DecodedPixelStorage.Yuy2 => "yuy2",
                DecodedPixelStorage.Y210 => "y210",
                DecodedPixelStorage.Y212 => "y212",
                DecodedPixelStorage.Ayuv => "ayuv",
                DecodedPixelStorage.Y410 => "y410",
                DecodedPixelStorage.Y412 => "y412",
                DecodedPixelStorage.Gbrp => "gbrp",
                DecodedPixelStorage.Gbrp10Le => "gbrp10le",
                DecodedPixelStorage.Gbrp12Le => "gbrp12le",
                DecodedPixelStorage.X2Bgr10Le => "x2bgr10le",
                _ => throw new InvalidOperationException("Unsupported source storage."),
            };

        internal static (int Horizontal, int Vertical)? GetChromaSubsampling(DecodedPixelStorage storage) =>
            storage switch
            {
                DecodedPixelStorage.Yuv420P or DecodedPixelStorage.Yuv420P10Le
                    or DecodedPixelStorage.Yuv420P12Le or DecodedPixelStorage.Nv12
                    or DecodedPixelStorage.P010 or DecodedPixelStorage.P012 => (2, 2),
                DecodedPixelStorage.Yuv422P or DecodedPixelStorage.Yuv422P10Le
                    or DecodedPixelStorage.Yuv422P12Le or DecodedPixelStorage.Yuy2
                    or DecodedPixelStorage.Y210 or DecodedPixelStorage.Y212 => (2, 1),
                DecodedPixelStorage.Yuv444P or DecodedPixelStorage.Yuv444P10Le
                    or DecodedPixelStorage.Yuv444P12Le or DecodedPixelStorage.Ayuv
                    or DecodedPixelStorage.Y410 or DecodedPixelStorage.Y412 => (1, 1),
                _ => null,
            };
    }

    internal enum ChromaLocation
    {
        Unknown = 0,
        Center = 1,
        Left = 2,
        TopLeft = 3,
        Top = 4,
        BottomLeft = 5,
        Bottom = 6,
    }

    internal enum ChromaLocationOrigin
    {
        Unresolved,
        Frame,
        Stream,
        Decoder,
        CodecDefault,
        ApplicationAssumption,
        Jfif,
    }

    internal enum DecodedColorPrimaries
    {
        Unsupported = -1,
        Unknown = 0,
        Bt709 = 1,
        Bt2020 = 2,
        Smpte170M = 3,
        Bt470Bg = 4,
    }

    internal enum DecodedColorTransfer
    {
        Unsupported = -1,
        Unknown = 0,
        Bt709 = 1,
        Pq = 2,
        Hlg = 3,
        Smpte170M = 4,
        Srgb = 5,
    }

    internal enum DecodedColorMatrix
    {
        Unsupported = -1,
        Unknown = 0,
        Bt709Ncl = 1,
        Bt2020Ncl = 2,
        IdentityRgb = 3,
        Bt601 = 4,
    }

    internal enum DecodedColorRange
    {
        Unsupported = -1,
        Unknown = 0,
        Limited = 1,
        Full = 2,
    }

    internal sealed record DecodedColorSignal(
        DecodedColorPrimaries Primaries,
        DecodedColorTransfer Transfer,
        DecodedColorMatrix Matrix,
        DecodedColorRange Range)
    {
        internal static DecodedColorSignal Unknown
        {
            get;
        } = new(
            DecodedColorPrimaries.Unknown,
            DecodedColorTransfer.Unknown,
            DecodedColorMatrix.Unknown,
            DecodedColorRange.Unknown);
    }

    internal sealed record DecodedSourceColorEvidence(
        DecodedColorSignal Frame,
        DecodedColorSignal Codec,
        DecodedColorSignal Container,
        bool IsOpaque)
    {
        internal double? DeclaredMaxCllNits
        {
            get; init;
        }
    }

    internal sealed record DecodedStorageDescriptor(
        DecodedPixelStorage Storage,
        int BitDepth,
        ChromaLocation ChromaLocation,
        int Width,
        int Height)
    {
        // 観測した時刻は、再構成で採用する時刻と分けて保持する。
        internal ChromaLocation FrameChromaLocation { get; init; } = ChromaLocation.Unknown;
        internal ChromaLocation StreamChromaLocation { get; init; } = ChromaLocation.Unknown;
        internal ChromaLocation DecoderChromaLocation { get; init; } = ChromaLocation.Unknown;
        internal bool IsAv1ChromaLocationAssumedCenter
        {
            get; init;
        }
        internal ChromaLocationOrigin ChromaLocationOrigin
        {
            get; init;
        }
        internal string? ChromaLocationRule
        {
            get; init;
        }
        internal bool IsInterlaced
        {
            get; init;
        }

        internal bool HasSameVisibleStorageAs(DecodedStorageDescriptor other) =>
            other is not null
            && Storage == other.Storage
            && BitDepth == other.BitDepth
            && ChromaLocation == other.ChromaLocation
            && Width == other.Width
            && Height == other.Height;
    }

    internal readonly record struct DecodedFrameTiming(
        long RawTimestamp,
        long TimelineTicks,
        long DurationTicks)
    {
        internal long EndTicks => checked(TimelineTicks + DurationTicks);
        internal bool Covers(long ticks) => ticks >= TimelineTicks && ticks < EndTicks;

        internal bool IsValid =>
            RawTimestamp != long.MinValue
            && TimelineTicks >= 0
            && DurationTicks > 0;
    }

    internal sealed record DecodedSourceObservation(
        DecodedStorageDescriptor Storage,
        DecodedSourceColorEvidence ColorEvidence,
        DecodedFrameTiming FirstFrameTiming,
        long DurationTicks,
        DecodedVideoGeometry? Geometry = null,
        long? HardwareAdapterLuid = null);

    internal readonly record struct DecodedVideoGeometry(
        int CodedWidth,
        int CodedHeight,
        int SampleAspectRatioNumerator,
        int SampleAspectRatioDenominator,
        double ClockwiseRotationDegrees,
        Matrix3x2 Transform)
    {
        internal static DecodedVideoGeometry Create(
            int width, int height, int sarNumerator, int sarDenominator, double clockwiseRotationDegrees)
        {
            if (width <= 0 || height <= 0)
            {
                throw new InvalidDataException("Video geometry dimensions are invalid.");
            }

            if (sarNumerator == 0)
            {
                (sarNumerator, sarDenominator) = (1, 1);
            }

            if (sarNumerator < 0 || sarDenominator <= 0)
            {
                throw new InvalidDataException("Video sample aspect ratio is invalid.");
            }

            var pixelAspect = (double)sarNumerator / sarDenominator;
            if (!double.IsFinite(pixelAspect) || pixelAspect is <= 0 or > 64)
            {
                throw new InvalidDataException("Video sample aspect ratio is unsupported.");
            }

            if (!double.IsFinite(clockwiseRotationDegrees))
            {
                throw new InvalidDataException("Video rotation is invalid.");
            }

            var rotation = Math.IEEERemainder(clockwiseRotationDegrees, 360);
            if (Math.Abs(rotation) < 0.0001)
            {
                rotation = 0;
            }

            var radians = rotation * Math.PI / 180;
            var scaledWidth = width * pixelAspect;
            var cos = Math.Abs(Math.Cos(radians));
            var sin = Math.Abs(Math.Sin(radians));
            var displayWidth = scaledWidth * cos + height * sin;
            var displayHeight = scaledWidth * sin + height * cos;
            if (!double.IsFinite(displayWidth)
                || !double.IsFinite(displayHeight)
                || displayWidth is <= 0 or > float.MaxValue
                || displayHeight is <= 0 or > float.MaxValue)
            {
                throw new InvalidDataException("Video display geometry is unsupported.");
            }

            var transform = Matrix3x2.CreateTranslation(-width / 2f, -height / 2f)
                * Matrix3x2.CreateScale((float)pixelAspect, 1f)
                * Matrix3x2.CreateRotation((float)radians);
            if (!float.IsFinite(transform.GetDeterminant()) || transform.GetDeterminant() == 0)
            {
                throw new InvalidDataException("Video geometry transform is invalid.");
            }

            return new(width, height, sarNumerator, sarDenominator, rotation, transform);
        }
    }

    internal enum DecodedPlaneComponent
    {
        Unknown = 0,
        Luma,
        ChromaBlueDifference,
        ChromaRedDifference,
        ChromaBlueRedInterleaved,
        Alpha,
        PackedColor,
        Green,
        Blue,
        Red,
    }

    internal enum DecodedSampleAlignment
    {
        Unknown = 0,
        LeastSignificantBits,
        MostSignificantBits,
    }

    internal enum DecodedFrameValidationFailure
    {
        None = 0,
        StorageMismatch,
        InvalidPlaneCount,
        InvalidPlaneComponent,
        InvalidSampleLayout,
        InvalidSubsampling,
        InvalidOffset,
        InvalidStride,
        InvalidRowBytes,
        InvalidRows,
        InvalidPlaneLength,
        InvalidPayloadLength,
        InvalidSampleValue,
        InvalidTiming,
        NonOpaqueAlpha,
    }

    internal sealed record DecodedCpuPlaneDescriptor(
        DecodedPlaneComponent Component,
        int SampleBits,
        int ContainerBits,
        DecodedSampleAlignment Alignment,
        int HorizontalSubsampling,
        int VerticalSubsampling,
        int Offset,
        int Stride,
        int RowBytes,
        int Rows,
        int Length);

    internal sealed record DecodedCpuFramePayload(
        ReadOnlyMemory<byte> Data,
        IReadOnlyList<DecodedCpuPlaneDescriptor> Planes)
    {
        internal DecodedCpuPlaneDescriptor GetPlane(DecodedPlaneComponent component) =>
            Planes.Single(value => value.Component == component);

        internal ReadOnlyMemory<byte> GetPlaneData(DecodedPlaneComponent component)
        {
            var plane = GetPlane(component);
            return Data.Slice(plane.Offset, plane.Length);
        }

        internal DecodedFrameValidationFailure Validate(DecodedStorageDescriptor storage)
        {
            ArgumentNullException.ThrowIfNull(storage);
            if (storage.Storage is DecodedPixelStorage.Bgra or DecodedPixelStorage.Rgba)
            {
                return ValidatePackedColor(storage);
            }

            if (storage.Storage is DecodedPixelStorage.Gbrp or DecodedPixelStorage.Gbrp10Le
                or DecodedPixelStorage.Gbrp12Le)
            {
                return ValidatePlanarRgb(storage);
            }

            if (storage.Storage is DecodedPixelStorage.Nv12 or DecodedPixelStorage.P010)
            {
                return ValidateSemiPlanar(storage);
            }

            var (sampleBits, containerBits, bytesPerSample) = (storage.Storage, storage.BitDepth) switch
            {
                (DecodedPixelStorage.Yuv420P, 8) => (8, 8, 1),
                (DecodedPixelStorage.Yuv420P10Le, 10) => (10, 16, 2),
                (DecodedPixelStorage.Yuv420P12Le, 12) => (12, 16, 2),
                (DecodedPixelStorage.Yuv422P, 8) => (8, 8, 1),
                (DecodedPixelStorage.Yuv422P10Le, 10) => (10, 16, 2),
                (DecodedPixelStorage.Yuv422P12Le, 12) => (12, 16, 2),
                (DecodedPixelStorage.Yuv444P, 8) => (8, 8, 1),
                (DecodedPixelStorage.Yuv444P10Le, 10) => (10, 16, 2),
                (DecodedPixelStorage.Yuv444P12Le, 12) => (12, 16, 2),
                _ => (0, 0, 0),
            };
            var chromaSubsampling = DecodedStorageIdentity.GetChromaSubsampling(storage.Storage);
            if (sampleBits == 0 || chromaSubsampling is null)
            {
                return DecodedFrameValidationFailure.StorageMismatch;
            }

            if (Planes.Count != 3)
            {
                return DecodedFrameValidationFailure.InvalidPlaneCount;
            }

            var expectedComponents = new[]
            {
                DecodedPlaneComponent.Luma,
                DecodedPlaneComponent.ChromaBlueDifference,
                DecodedPlaneComponent.ChromaRedDifference,
            };
            long expectedOffset = 0;
            for (var index = 0; index < Planes.Count; index++)
            {
                var plane = Planes[index];
                var horizontal = index == 0 ? 1 : chromaSubsampling.Value.Horizontal;
                var vertical = index == 0 ? 1 : chromaSubsampling.Value.Vertical;
                var rowBytes = checked((storage.Width / horizontal
                    + (storage.Width % horizontal == 0 ? 0 : 1)) * bytesPerSample);
                var rows = storage.Height / vertical + (storage.Height % vertical == 0 ? 0 : 1);
                if (plane.Component != expectedComponents[index])
                {
                    return DecodedFrameValidationFailure.InvalidPlaneComponent;
                }

                if (plane.SampleBits != sampleBits || plane.ContainerBits != containerBits
                    || plane.Alignment != DecodedSampleAlignment.LeastSignificantBits)
                {
                    return DecodedFrameValidationFailure.InvalidSampleLayout;
                }

                if (plane.HorizontalSubsampling != horizontal || plane.VerticalSubsampling != vertical)
                {
                    return DecodedFrameValidationFailure.InvalidSubsampling;
                }

                if (plane.Offset < 0 || plane.Offset != expectedOffset)
                {
                    return DecodedFrameValidationFailure.InvalidOffset;
                }

                if (plane.Stride <= 0 || plane.Stride < rowBytes)
                {
                    return DecodedFrameValidationFailure.InvalidStride;
                }

                if (plane.RowBytes <= 0 || plane.RowBytes != rowBytes || plane.RowBytes > plane.Stride)
                {
                    return DecodedFrameValidationFailure.InvalidRowBytes;
                }

                if (plane.Rows <= 0 || plane.Rows != rows)
                {
                    return DecodedFrameValidationFailure.InvalidRows;
                }

                if (plane.Length <= 0 || plane.Length != (long)plane.Stride * plane.Rows)
                {
                    return DecodedFrameValidationFailure.InvalidPlaneLength;
                }

                if ((long)plane.Offset + plane.Length > Data.Length)
                {
                    return DecodedFrameValidationFailure.InvalidPayloadLength;
                }

                if (sampleBits < containerBits)
                {
                    var activeSamples = plane.RowBytes / bytesPerSample;
                    var planeData = Data.Span.Slice(plane.Offset, plane.Length);
                    var maximum = (1 << sampleBits) - 1;
                    for (var row = 0; row < plane.Rows; row++)
                    {
                        for (var sample = 0; sample < activeSamples; sample++)
                        {
                            var value = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(
                                planeData.Slice(row * plane.Stride + sample * bytesPerSample, bytesPerSample));
                            if (value > maximum)
                            {
                                return DecodedFrameValidationFailure.InvalidSampleValue;
                            }
                        }
                    }
                }
                expectedOffset += plane.Length;
                if (expectedOffset > int.MaxValue)
                {
                    return DecodedFrameValidationFailure.InvalidPayloadLength;
                }
            }
            return Data.Length == expectedOffset
                ? DecodedFrameValidationFailure.None
                : DecodedFrameValidationFailure.InvalidPayloadLength;
        }

        private DecodedFrameValidationFailure ValidatePackedColor(DecodedStorageDescriptor storage)
        {
            if (storage.BitDepth != 8 || storage.Width <= 0 || storage.Height <= 0)
            {
                return DecodedFrameValidationFailure.StorageMismatch;
            }

            if (Planes.Count != 1)
            {
                return DecodedFrameValidationFailure.InvalidPlaneCount;
            }

            var plane = Planes[0];
            var rowBytes = checked(storage.Width * 4);
            if (plane.Component != DecodedPlaneComponent.PackedColor)
            {
                return DecodedFrameValidationFailure.InvalidPlaneComponent;
            }

            if (plane.SampleBits != 8 || plane.ContainerBits != 8
                || plane.Alignment != DecodedSampleAlignment.LeastSignificantBits)
            {
                return DecodedFrameValidationFailure.InvalidSampleLayout;
            }

            if (plane.HorizontalSubsampling != 1 || plane.VerticalSubsampling != 1)
            {
                return DecodedFrameValidationFailure.InvalidSubsampling;
            }

            if (plane.Offset != 0)
            {
                return DecodedFrameValidationFailure.InvalidOffset;
            }

            if (plane.Stride < rowBytes)
            {
                return DecodedFrameValidationFailure.InvalidStride;
            }

            if (plane.RowBytes != rowBytes)
            {
                return DecodedFrameValidationFailure.InvalidRowBytes;
            }

            if (plane.Rows != storage.Height)
            {
                return DecodedFrameValidationFailure.InvalidRows;
            }

            if (plane.Length != (long)plane.Stride * plane.Rows)
            {
                return DecodedFrameValidationFailure.InvalidPlaneLength;
            }

            if (Data.Length != plane.Length)
            {
                return DecodedFrameValidationFailure.InvalidPayloadLength;
            }

            var pixels = Data.Span;
            for (var row = 0; row < storage.Height; row++)
            {
                for (var x = 0; x < storage.Width; x++)
                {
                    if (pixels[row * plane.Stride + x * 4 + 3] != byte.MaxValue)
                    {
                        return DecodedFrameValidationFailure.NonOpaqueAlpha;
                    }
                }
            }

            return DecodedFrameValidationFailure.None;
        }

        private DecodedFrameValidationFailure ValidatePlanarRgb(DecodedStorageDescriptor storage)
        {
            var (sampleBits, containerBits) = storage.Storage switch
            {
                DecodedPixelStorage.Gbrp => (8, 8),
                DecodedPixelStorage.Gbrp10Le => (10, 16),
                DecodedPixelStorage.Gbrp12Le => (12, 16),
                _ => (0, 0),
            };
            if (storage.BitDepth != sampleBits || storage.Width <= 0 || storage.Height <= 0)
            {
                return DecodedFrameValidationFailure.StorageMismatch;
            }

            if (Planes.Count != 3)
            {
                return DecodedFrameValidationFailure.InvalidPlaneCount;
            }

            var bytesPerSample = containerBits / 8;
            var rowBytes = checked(storage.Width * bytesPerSample);
            long offset = 0;
            var components = new[] { DecodedPlaneComponent.Green, DecodedPlaneComponent.Blue,
                DecodedPlaneComponent.Red };
            for (var index = 0; index < 3; index++)
            {
                var plane = Planes[index];
                if (plane.Component != components[index])
                {
                    return DecodedFrameValidationFailure.InvalidPlaneComponent;
                }

                if (plane.SampleBits != sampleBits || plane.ContainerBits != containerBits
                    || plane.Alignment != DecodedSampleAlignment.LeastSignificantBits)
                {
                    return DecodedFrameValidationFailure.InvalidSampleLayout;
                }

                if (plane.HorizontalSubsampling != 1 || plane.VerticalSubsampling != 1)
                {
                    return DecodedFrameValidationFailure.InvalidSubsampling;
                }

                if (plane.Offset != offset)
                {
                    return DecodedFrameValidationFailure.InvalidOffset;
                }

                if (plane.Stride < rowBytes)
                {
                    return DecodedFrameValidationFailure.InvalidStride;
                }

                if (plane.RowBytes != rowBytes)
                {
                    return DecodedFrameValidationFailure.InvalidRowBytes;
                }

                if (plane.Rows != storage.Height)
                {
                    return DecodedFrameValidationFailure.InvalidRows;
                }

                if (plane.Length != (long)plane.Stride * plane.Rows)
                {
                    return DecodedFrameValidationFailure.InvalidPlaneLength;
                }

                if (offset + plane.Length > Data.Length)
                {
                    return DecodedFrameValidationFailure.InvalidPayloadLength;
                }

                if (sampleBits < containerBits)
                {
                    var data = Data.Span.Slice(plane.Offset, plane.Length);
                    for (var y = 0; y < plane.Rows; y++)
                    {
                        for (var x = 0; x < storage.Width; x++)
                        {
                            var value = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(
                                data.Slice(y * plane.Stride + x * 2, 2));
                            if (value >= 1 << sampleBits)
                            {
                                return DecodedFrameValidationFailure.InvalidSampleValue;
                            }
                        }
                    }
                }
                offset += plane.Length;
            }
            return offset == Data.Length ? DecodedFrameValidationFailure.None
                : DecodedFrameValidationFailure.InvalidPayloadLength;
        }

        private DecodedFrameValidationFailure ValidateSemiPlanar(DecodedStorageDescriptor storage)
        {
            var (sampleBits, containerBits, bytesPerSample, alignment) =
                (storage.Storage, storage.BitDepth) switch
                {
                    (DecodedPixelStorage.Nv12, 8) =>
                        (8, 8, 1, DecodedSampleAlignment.LeastSignificantBits),
                    (DecodedPixelStorage.P010, 10) =>
                        (10, 16, 2, DecodedSampleAlignment.MostSignificantBits),
                    _ => (0, 0, 0, DecodedSampleAlignment.Unknown),
                };
            if (sampleBits == 0)
            {
                return DecodedFrameValidationFailure.StorageMismatch;
            }

            if (Planes.Count != 2)
            {
                return DecodedFrameValidationFailure.InvalidPlaneCount;
            }

            var expectedComponents = new[]
            {
                DecodedPlaneComponent.Luma,
                DecodedPlaneComponent.ChromaBlueRedInterleaved,
            };
            long expectedOffset = 0;
            for (var index = 0; index < Planes.Count; index++)
            {
                var plane = Planes[index];
                var subsampling = index == 0 ? 1 : 2;
                var rowBytes = checked((index == 0
                    ? storage.Width
                    : (storage.Width / 2 + storage.Width % 2) * 2) * bytesPerSample);
                var rows = index == 0 ? storage.Height : storage.Height / 2 + storage.Height % 2;
                if (plane.Component != expectedComponents[index])
                {
                    return DecodedFrameValidationFailure.InvalidPlaneComponent;
                }

                if (plane.SampleBits != sampleBits || plane.ContainerBits != containerBits
                    || plane.Alignment != alignment)
                {
                    return DecodedFrameValidationFailure.InvalidSampleLayout;
                }

                if (plane.HorizontalSubsampling != subsampling || plane.VerticalSubsampling != subsampling)
                {
                    return DecodedFrameValidationFailure.InvalidSubsampling;
                }

                if (plane.Offset < 0 || plane.Offset != expectedOffset)
                {
                    return DecodedFrameValidationFailure.InvalidOffset;
                }

                if (plane.Stride <= 0 || plane.Stride < rowBytes)
                {
                    return DecodedFrameValidationFailure.InvalidStride;
                }

                if (plane.RowBytes != rowBytes || plane.RowBytes > plane.Stride)
                {
                    return DecodedFrameValidationFailure.InvalidRowBytes;
                }

                if (plane.Rows <= 0 || plane.Rows != rows)
                {
                    return DecodedFrameValidationFailure.InvalidRows;
                }

                if (plane.Length <= 0 || plane.Length != (long)plane.Stride * plane.Rows)
                {
                    return DecodedFrameValidationFailure.InvalidPlaneLength;
                }

                if ((long)plane.Offset + plane.Length > Data.Length)
                {
                    return DecodedFrameValidationFailure.InvalidPayloadLength;
                }

                if (alignment == DecodedSampleAlignment.MostSignificantBits)
                {
                    var planeData = Data.Span.Slice(plane.Offset, plane.Length);
                    var activeSamples = plane.RowBytes / bytesPerSample;
                    var unusedLowBitMask = (1 << (containerBits - sampleBits)) - 1;
                    for (var row = 0; row < plane.Rows; row++)
                    {
                        for (var sample = 0; sample < activeSamples; sample++)
                        {
                            var value = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(
                                planeData.Slice(row * plane.Stride + sample * bytesPerSample, bytesPerSample));
                            if ((value & unusedLowBitMask) != 0)
                            {
                                return DecodedFrameValidationFailure.InvalidSampleValue;
                            }
                        }
                    }
                }
                expectedOffset += plane.Length;
            }
            return Data.Length == expectedOffset
                ? DecodedFrameValidationFailure.None
                : DecodedFrameValidationFailure.InvalidPayloadLength;
        }
    }

    internal sealed record DecodedFrame(
        DecodedStorageDescriptor Storage,
        DecodedSourceColorEvidence ColorEvidence,
        DecodedCpuFramePayload Payload,
        DecodedFrameTiming Timing,
        int PresentationIndex)
    {
        internal DecodedFrameValidationFailure Validate()
        {
            if (!Timing.IsValid)
            {
                return DecodedFrameValidationFailure.InvalidTiming;
            }

            return Payload.Validate(Storage);
        }
    }
}
