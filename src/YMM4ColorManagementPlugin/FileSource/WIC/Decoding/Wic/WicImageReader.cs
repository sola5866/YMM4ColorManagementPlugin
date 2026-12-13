using System.IO;
using YMM4ColorManagementPlugin.FileSource.WIC.Decoding.Contracts;
using YMM4ColorManagementPlugin.FileSource.WIC.Execution.Memory;
using YMM4ColorManagementPlugin.FileSource.WIC.Planning;

namespace YMM4ColorManagementPlugin.FileSource.WIC.Decoding.Wic
{
    // 読み取りごとに独立した変更不可のストレージを作る。標準の BitmapResource と
    // その借用者が取得結果の寿命を決める。リーダーは未使用の画像を保持しない。
    internal sealed class WicImageReader(Func<byte[], CancellationToken, DecodedImage>? decode = null) : IDisposable
    {
        private readonly object gate = new();
        private bool closed;
        private int acquisitions;
        private long residentBytes;
        internal Action? BeforePublicationForTests;
        internal int Count
        {
            get
            {
                lock (gate)
                {
                    return acquisitions;
                }
            }
        }
        internal long ResidentBytes
        {
            get
            {
                lock (gate)
                {
                    return residentBytes;
                }
            }
        }
        internal void RequireOpen()
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
            }
        }

        internal Lease AcquireFile(string path, CancellationToken cancellation = default, InputCpuMemoryBudget? budget = null)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
            }

            cancellation.ThrowIfCancellationRequested();
            using var file = WicImageDecoder.OpenRead(path, budget);
            using var encodedRead = budget?.Reserve(file.Length, "wic-encoded-file-read");
            var bytes = new byte[checked((int)file.Length)];
            encodedRead?.Commit();
            file.ReadExactly(bytes);
            file.Dispose();
            return Acquire(bytes, cancellation, budget);
        }
        internal Lease Acquire(byte[] bytes, CancellationToken cancellation = default, InputCpuMemoryBudget? budget = null)
        {
            ArgumentNullException.ThrowIfNull(bytes);
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
            }

            cancellation.ThrowIfCancellationRequested();
            using var decoded = decode is null ? WicImageDecoder.Decode(bytes, cancellation, budget) : decode(bytes, cancellation);
            cancellation.ThrowIfCancellationRequested();
            if (decoded.Width < 1 || decoded.Height < 1 || decoded.Samples.LongLength != (long)decoded.Width * decoded.Height * 4
                || decoded.Facts.AcquisitionId == Guid.Empty)
            {
                throw new InvalidDataException("image-acquisition-storage-mismatch");
            }

            var entry = new Entry(decoded, budget);
            var accepted = false;
            try
            {
                BeforePublicationForTests?.Invoke();
                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(closed, this);
                    cancellation.ThrowIfCancellationRequested();
                    var nextBytes = checked(residentBytes + entry.Bytes);
                    var nextCount = checked(acquisitions + 1);
                    var lease = new Lease(this, entry);
                    entry.References = 1;
                    acquisitions = nextCount;
                    residentBytes = nextBytes;
                    accepted = true;
                    return lease;
                }
            }
            finally
            {
                if (!accepted)
                {
                    entry.ReleasePhysical();
                }
            }
        }
        private Lease Retain(Entry entry)
        {
            lock (gate)
            {
                if (entry.References <= 0)
                {
                    throw new ObjectDisposedException(nameof(Lease));
                }

                var lease = new Lease(this, entry);
                entry.References = checked(entry.References + 1);
                return lease;
            }
        }
        private void Release(Entry entry)
        {
            lock (gate)
            {
                if (--entry.References < 0)
                {
                    throw new InvalidOperationException("image-acquisition-double-release");
                }

                if (entry.References == 0)
                {
                    acquisitions--;
                    residentBytes -= entry.Bytes;
                    entry.ReleasePhysical();
                }
            }
        }
        public void Dispose()
        {
            lock (gate)
            {
                closed = true;
            }
        }

        internal sealed class Entry
        {
            internal readonly int Width, Height;
            internal readonly ushort[] Pixels;
            internal readonly ushort[]? SeparateAlpha;
            internal readonly DecodedImageColorFacts Facts;
            internal readonly long Bytes;
            internal int References;
            private InputMemoryAllocation? claim;
            private readonly InputCpuMemoryBudget? budget;
            private readonly object descriptionGate = new();
            private DecodedImageColorFacts? validatedFacts;
            internal Entry(DecodedImage decoded, InputCpuMemoryBudget? budget)
            {
                this.budget = budget;
                Width = decoded.Width;
                Height = decoded.Height;
                Pixels = decoded.Samples;
                SeparateAlpha = decoded.SeparateAlpha;
                Facts = decoded.Facts;
                var arrays = new HashSet<ushort[]>(ReferenceEqualityComparer.Instance) { Pixels };
                if (SeparateAlpha is not null)
                {
                    arrays.Add(SeparateAlpha);
                }

                Bytes = checked(arrays.Sum(value => value.LongLength * 2) + Facts.IccProfile.LongLength);
                claim = decoded.TakeMemoryClaim();
                if (claim is null)
                {
                    var created = budget?.Reserve(Bytes, "wic-owned-original", alreadyAllocated: true);
                    try
                    {
                        created?.Commit();
                        claim = created;
                        created = null;
                    }
                    finally { created?.Dispose(); }
                }
            }
            internal void ReleasePhysical() => Interlocked.Exchange(ref claim, null)?.Dispose();
            internal DecodedImageColorFacts ResolveOriginalFacts()
            {
                lock (descriptionGate)
                {
                    if (validatedFacts is not null)
                    {
                        return validatedFacts;
                    }

                    using var workspace = Facts.IccProfile.Length > 0 ? budget?.Reserve(checked(Facts.IccProfile.LongLength * 3 + 4L * 1024 * 1024), "original-image-icc-validation") : null;
                    workspace?.Commit();
                    return validatedFacts = ImageColorInterpretation.ResolveOriginal(Facts);
                }
            }
        }
        internal sealed class Lease : IDisposable
        {
            private WicImageReader? owner;
            private Entry? entry;
            private Entry Current => Volatile.Read(ref entry) ?? throw new ObjectDisposedException(nameof(Lease));
            internal Lease(WicImageReader owner, Entry entry)
            {
                this.owner = owner;
                this.entry = entry;
            }
            internal int Width => Current.Width;
            internal int Height => Current.Height;
            internal ReadOnlyMemory<ushort> Samples => Current.Pixels;
            internal ReadOnlyMemory<ushort> SeparateAlpha => Current.SeparateAlpha ?? ReadOnlyMemory<ushort>.Empty;
            internal AlphaMode SampleAlpha => Current.Facts.SourceAlphaMode == AlphaMode.Premultiplied ? AlphaMode.Premultiplied :
                Current.Facts.ColorModel == ImageDeviceColorModel.Cmyk ? Current.Facts.SourceAlphaMode : AlphaMode.Straight;
            // 標準生成と管理描画に同じ配列を渡す。呼び出し側は譲渡後にこの借用を返す。
            internal PluginApi.FileSource.IOriginalImageLease TransferOriginal(PluginApi.FileSource.OriginalImageReadRequest request)
            {
                var storage = Current;
                var facts = storage.ResolveOriginalFacts();
                var color = facts.Authority == ImageColorAuthority.AssumedSrgb
                    ? PluginApi.FileSource.OriginalImageSourceColor.AssumedSrgb
                    : new PluginApi.FileSource.OriginalImageSourceColor(facts.IccProfile);
                var description = new PluginApi.FileSource.OriginalImageDescription(Width, Height,
                    (PluginApi.FileSource.ImageDeviceColorModel)facts.ColorModel, facts.SampleDepth, facts.OriginalIndexDepth,
                    facts.OriginalGray, (PluginApi.Frames.AlphaMode)SampleAlpha, facts.AcquisitionId, color)
                {
                    OriginalAlpha = (PluginApi.Frames.AlphaMode)facts.SourceAlphaMode,
                    Dpi = facts.Dpi,
                };
                return request.TransferOwnership(description, storage.Pixels, storage.SeparateAlpha);
            }

            internal OriginalImagePixels AcquireOriginal()
            {
                var facts = Current.ResolveOriginalFacts();
                var retained = Retain();
                try
                {
                    return new(retained, facts);
                }
                catch { retained.Dispose(); throw; }
            }
            internal DecodedImageColorFacts ResolveOriginal()
            {
                var facts = ImageColorInterpretation.ResolveOriginal(Current.Facts);
                return facts with
                {
                    IccProfile = (byte[])facts.IccProfile.Clone()
                };
            }
            internal DecodedImageColorFacts Facts
            {
                get
                {
                    var facts = Current.Facts;
                    return facts with
                    {
                        IccProfile = (byte[])facts.IccProfile.Clone()
                    };
                }
            }
            internal Lease Retain() => (Volatile.Read(ref owner) ?? throw new ObjectDisposedException(nameof(Lease))).Retain(Current);
            public void Dispose()
            {
                var previous = Interlocked.Exchange(ref entry, null);
                if (previous is not null)
                {
                    Interlocked.Exchange(ref owner, null)!.Release(previous);
                }
            }
        }
    }
}
