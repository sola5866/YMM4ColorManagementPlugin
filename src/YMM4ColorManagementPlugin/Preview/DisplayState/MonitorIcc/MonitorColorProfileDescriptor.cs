using System.IO;
using System.Globalization;

namespace YMM4ColorManagementPlugin.Preview.DisplayState.MonitorIcc
{
    internal sealed class MonitorColorProfileDescriptor
    {
        private static long nextGeneration;
        private readonly byte[] bytes;
        private readonly FileStamp stamp;

        private MonitorColorProfileDescriptor(string path, string querySource, byte[] bytes, FileStamp stamp, string? generation = null)
        {
            Path = path;
            QuerySource = querySource;
            this.bytes = bytes;
            this.stamp = stamp;
            GenerationKey = generation ?? Interlocked.Increment(ref nextGeneration).ToString(CultureInfo.InvariantCulture);
        }

        public string Path
        {
            get;
        }
        public string GenerationKey
        {
            get;
        }
        public string QuerySource
        {
            get;
        }
        internal byte[] CopyBytes() => (byte[])bytes.Clone();

#if INTEGRATION_PREVIEW
        internal static MonitorColorProfileDescriptor FromObservation(string path, string source, string generation, byte[] ownedBytes)
            => new(path, source, ownedBytes, default, generation);
#endif

        internal static bool SameProfile(MonitorColorProfileDescriptor? first, MonitorColorProfileDescriptor? second)
            => ReferenceEquals(first, second) || first is not null && second is not null
                && string.Equals(first.Path, second.Path, StringComparison.OrdinalIgnoreCase)
                && first.QuerySource == second.QuerySource && first.bytes.AsSpan().SequenceEqual(second.bytes);

        public static MonitorColorProfileDescriptor? Create(
            string? profilePath,
            string querySource)
            => Read(profilePath, querySource, previous: null);

        internal static MonitorColorProfileDescriptor? Read(
            string? profilePath, string querySource, MonitorColorProfileDescriptor? previous)
        {
            if (string.IsNullOrWhiteSpace(profilePath))
            {
                return null;
            }

            var resolvedPath = ResolveInstalledProfilePath(profilePath);
            if (resolvedPath is null)
            {
                return null;
            }

            try
            {
                var file = new FileInfo(resolvedPath);
                var before = FileStamp.For(file);
                if (before.Length is < 132 or > 16 * 1024 * 1024)
                {
                    return null;
                }

                if (previous is not null && previous.stamp == before && previous.QuerySource == querySource &&
                    string.Equals(previous.Path, resolvedPath, StringComparison.OrdinalIgnoreCase))
                {
                    return previous;
                }

                using var stream = File.OpenRead(resolvedPath);
                if (stream.Length != before.Length)
                {
                    return null;
                }

                var bytes = new byte[checked((int)before.Length)];
                stream.ReadExactly(bytes);
                file.Refresh();
                return FileStamp.For(file) == before ? new(resolvedPath, querySource, bytes, before) : null;
            }
            catch (IOException)
            {
                return null;
            }
            catch (UnauthorizedAccessException)
            {
                return null;
            }
        }

        // 定期観測では既定プロファイルのパスを照会し、変更済みのファイルだけを読み直す。
        private readonly record struct FileStamp(long Length, DateTime CreationTimeUtc, DateTime LastWriteTimeUtc)
        {
            internal static FileStamp For(FileInfo file) => new(file.Length, file.CreationTimeUtc, file.LastWriteTimeUtc);
        }

        private static string? ResolveInstalledProfilePath(string value)
        {
            var path = value.Trim();
            if (File.Exists(path))
            {
                return System.IO.Path.GetFullPath(path);
            }

            if (System.IO.Path.IsPathRooted(path))
            {
                return null;
            }

            var installed = System.IO.Path.Combine(
                Environment.SystemDirectory,
                "spool",
                "drivers",
                "color",
                path);
            return File.Exists(installed) ? installed : null;
        }
    }
}
