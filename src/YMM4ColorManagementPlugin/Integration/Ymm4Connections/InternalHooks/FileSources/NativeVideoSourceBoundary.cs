using System.Reflection;
using System.Security.Cryptography;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.FileSource;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;

namespace YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.FileSources
{
    /// <summary>実際のネイティブ動画ソースとキャッシュの対応を、識別子とフィールドから観測します。
    /// ソースセッションは Pipeline が、発行元は Rendering が所有します。</summary>
    internal static class NativeVideoSourceBoundary
    {
        internal static readonly Type Video = typeof(Project).Assembly.GetType("YukkuriMovieMaker.Player.Video.Items.VideoSource", true)!;
        internal static readonly Type Cached = typeof(IVideoFileSource).Assembly.GetType("YukkuriMovieMaker.Plugin.CachedVideoFileSource", true)!;
        private static readonly Type resource = typeof(IVideoFileSource).Assembly.GetType("YukkuriMovieMaker.Plugin.VideoResource", true)!;
        internal static readonly FieldInfo Item = Field(Video, "item", typeof(VideoItem)), Source = Field(Video, "source", typeof(IVideoFileSource)),
            Graphics = Field(Video, "devices", typeof(IGraphicsDevicesAndContext)), Output = Field(Video, "output", typeof(ISourceOutput)),
            VideoDisposed = Field(Video, "disposedValue", typeof(bool)), CachedDisposed = Field(Cached, "disposedValue", typeof(bool));
        private static readonly FieldInfo cachedResource = Field(Cached, "resource", resource);
        private static readonly PropertyInfo resourceSource = Property(resource, "Source", typeof(IVideoFileSource)), resourceGraphics = Property(resource, "DevicesAndContext", typeof(IGraphicsDevicesAndContext));
        internal static readonly MethodInfo VideoUpdate = Method(Video, "Update", BindingFlags.Instance | BindingFlags.Public, typeof(TimelineItemSourceDescription)),
            CachedUpdate = Method(Cached, "Update", BindingFlags.Instance | BindingFlags.Public, typeof(TimeSpan)),
            VideoDispose = Method(Video, "Dispose", BindingFlags.Instance | BindingFlags.NonPublic, typeof(bool)),
            CachedDispose = Method(Cached, "Dispose", BindingFlags.Instance | BindingFlags.NonPublic, typeof(bool));
        internal static (IVideoFileSource Source, IGraphicsDevicesAndContext Graphics) ObserveCached(object cached)
        {
            if (cached.GetType() != Cached || (bool)CachedDisposed.GetValue(cached)!)
            {
                throw new InvalidOperationException("Exact live cached video source required.");
            }

            var value = cachedResource.GetValue(cached) ?? throw new InvalidOperationException("Cached video resource absent.");
            if (value.GetType() != resource)
            {
                throw new InvalidOperationException("Video resource type changed.");
            }

            return ((IVideoFileSource)resourceSource.GetValue(value)!, (IGraphicsDevicesAndContext)resourceGraphics.GetValue(value)!);
        }
        private static FieldInfo Field(Type type, string name, Type expected)
        {
            var field = type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
            return field is { IsPrivate: true } && field.FieldType == expected ? field : throw new NotSupportedException("Native video field changed: " + name);
        }
        private static PropertyInfo Property(Type type, string name, Type expected)
        {
            var value = type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public);
            return value?.PropertyType == expected && value.GetMethod is { IsPublic: true } ? value : throw new NotSupportedException("Native video property changed: " + name);
        }
        private static MethodInfo Method(Type type, string name, BindingFlags flags, Type argument)
        {
            var value = type.GetMethod(name, flags, null, [argument], null);
            return value?.ReturnType == typeof(void) ? value : throw new NotSupportedException("Native video method changed: " + name);
        }
    }
}
