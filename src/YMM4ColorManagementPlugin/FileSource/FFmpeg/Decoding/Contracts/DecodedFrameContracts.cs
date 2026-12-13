// 復号フレームの時刻、表示形状、画素データの受け渡しを定義する。
using System.IO;
using System.Numerics;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts
{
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

    /// <summary>
    /// オープン時に確認できた最初のフレームと素材の情報を保持する。
    /// </summary>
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
    }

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
            if (storage.Storage is DecodedPixelStorage.Bgra or DecodedPixelStorage.Rgba or DecodedPixelStorage.X2Bgr10Le)
            {
                return ValidatePackedColor(storage);
            }

            if (storage.Storage is DecodedPixelStorage.Gbrp or DecodedPixelStorage.Gbrp10Le
                or DecodedPixelStorage.Gbrp12Le)
            {
                return ValidatePlanarRgb(storage);
            }

            if (DecodedStorageIdentity.IsSemiPlanar(storage.Storage))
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
                (DecodedPixelStorage.Yuva444P10Le, 10) => (10, 16, 2),
                (DecodedPixelStorage.Yuva444P12Le, 12) => (12, 16, 2),
                _ => (0, 0, 0),
            };
            var chromaSubsampling = DecodedStorageIdentity.GetChromaSubsampling(storage.Storage);
            if (sampleBits == 0 || chromaSubsampling is null)
            {
                return DecodedFrameValidationFailure.StorageMismatch;
            }

            var hasAlpha = DecodedStorageIdentity.HasPlanarAlpha(storage.Storage);
            if (Planes.Count != (hasAlpha ? 4 : 3))
            {
                return DecodedFrameValidationFailure.InvalidPlaneCount;
            }

            var expectedComponents = new[]
            {
                DecodedPlaneComponent.Luma,
                DecodedPlaneComponent.ChromaBlueDifference,
                DecodedPlaneComponent.ChromaRedDifference,
                DecodedPlaneComponent.Alpha,
            };
            long expectedOffset = 0;
            for (var index = 0; index < Planes.Count; index++)
            {
                var plane = Planes[index];
                var component = expectedComponents[index];
                var isChroma = component is DecodedPlaneComponent.ChromaBlueDifference
                    or DecodedPlaneComponent.ChromaRedDifference;
                var horizontal = isChroma ? chromaSubsampling.Value.Horizontal : 1;
                var vertical = isChroma ? chromaSubsampling.Value.Vertical : 1;
                var planeSampleBits = component == DecodedPlaneComponent.Alpha
                    ? DecodedStorageIdentity.GetStraightAlphaBitDepth(storage.Storage) : sampleBits;
                var rowBytes = checked((storage.Width / horizontal
                    + (storage.Width % horizontal == 0 ? 0 : 1)) * bytesPerSample);
                var rows = storage.Height / vertical + (storage.Height % vertical == 0 ? 0 : 1);
                if (plane.Component != component)
                {
                    return DecodedFrameValidationFailure.InvalidPlaneComponent;
                }

                if (plane.SampleBits != planeSampleBits || plane.ContainerBits != containerBits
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

                if (planeSampleBits < containerBits)
                {
                    var activeSamples = plane.RowBytes / bytesPerSample;
                    var planeData = Data.Span.Slice(plane.Offset, plane.Length);
                    var maximum = (1 << planeSampleBits) - 1;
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
            var x2bgr = storage.Storage == DecodedPixelStorage.X2Bgr10Le;
            if (storage.BitDepth != (x2bgr ? 10 : 8) || storage.Width <= 0 || storage.Height <= 0)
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

            if (plane.SampleBits != storage.BitDepth || plane.ContainerBits != (x2bgr ? 32 : 8)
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
                    (DecodedPixelStorage.Nv12 or DecodedPixelStorage.Nv16, 8) =>
                        (8, 8, 1, DecodedSampleAlignment.LeastSignificantBits),
                    (DecodedPixelStorage.P010 or DecodedPixelStorage.P210, 10) =>
                        (10, 16, 2, DecodedSampleAlignment.MostSignificantBits),
                    (DecodedPixelStorage.P012, 12) =>
                        (12, 16, 2, DecodedSampleAlignment.MostSignificantBits),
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

            var chroma = DecodedStorageIdentity.GetChromaSubsampling(storage.Storage)!.Value;
            var expectedComponents = new[]
            {
                DecodedPlaneComponent.Luma,
                DecodedPlaneComponent.ChromaBlueRedInterleaved,
            };
            long expectedOffset = 0;
            for (var index = 0; index < Planes.Count; index++)
            {
                var plane = Planes[index];
                var (horizontal, vertical) = index == 0 ? (1, 1) : chroma;
                var width = storage.Width / horizontal + (storage.Width % horizontal == 0 ? 0 : 1);
                var rowBytes = checked(width * (index == 0 ? 1 : 2) * bytesPerSample);
                var rows = storage.Height / vertical + (storage.Height % vertical == 0 ? 0 : 1);
                if (plane.Component != expectedComponents[index])
                {
                    return DecodedFrameValidationFailure.InvalidPlaneComponent;
                }

                if (plane.SampleBits != sampleBits || plane.ContainerBits != containerBits
                    || plane.Alignment != alignment)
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

    /// <summary>
    /// 復号した一枚の画素データと、再構成に使う色・時刻情報を渡す。
    /// </summary>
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
