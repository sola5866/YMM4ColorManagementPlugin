using System.Text.Json;
using System.Text.Json.Serialization;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Integration.Composition;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.PublicApi;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.FileSource;
using YukkuriMovieMaker.Plugin.Effects;
using YukkuriMovieMaker.Plugin.FileWriter;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Project;

namespace YMM4ColorManagementPlugin.Integration.Ymm4Connections.Features
{
    internal sealed class ColorManagementFeatureResolver(HostLifecycle lifecycle)
    {
        private static readonly JsonSerializerOptions transformRequestFormat = new()
        {
            Converters = { new JsonStringEnumConverter(allowIntegerValues: false) },
        };

        internal (string Status, int Version, string? Transport, object? Endpoint, string? Reason)
            ResolveFeature(string featureId, int version, string transport)
        {
            var supportedContract = featureId switch
            {
                "video-input" => (1, "ymm4"),
                "image-input" => (1, "ymm4"),
                "video-effect" => (1, "ymm4"),
                "writer-output" => (1, "ymm4"),
                "file-rgb-read" or "timeline-rgb-read" => (1, "bundled"),
                "color-transform" when version == 2 => (2, "ymm4"),
                "color-transform" => (1, transport == "ymm4" ? "ymm4" : "bundled"),
                _ => (0, null),
            };

            if (supportedContract.Item2 is null)
            {
                return ("unsupported", 0, null, null, "unknown-feature");
            }

            if ((version, transport) != supportedContract)
            {
                return ("unsupported", 0, null, null, "incompatible-contract");
            }

            return lifecycle.ResolveFeature(featureId, active =>
            {
                var api = (HostApiFacade)active.Host.Api!;
                object? endpoint = featureId switch
                {
                    "video-input" when api.Descriptor.Roles.Contains(PluginRole.VideoInput) =>
                        new Func<IVideoFileSourcePlugin, IGraphicsDevicesAndContext, string, (bool Accepted, IVideoFileSource? Source)>((_, _, _) => (false, null)),
                    "image-input" when api.Descriptor.Roles.Contains(PluginRole.ImageSource) =>
                        new Func<IImageFileSourcePlugin, IGraphicsDevicesAndContext, string, (bool Accepted, ID2D1Bitmap? Bitmap)>((_, _, _) => (false, null)),
                    "video-effect" when active.Generated is not null =>
                        new Func<IVideoEffect, IGraphicsDevicesAndContext, IVideoEffectProcessor, IVideoEffectProcessor?>(ConnectVideoEffectFeature),
                    "writer-output" when active.Writers is not null =>
                        new Func<IVideoFileWriterPlugin, string, VideoInfo, IVideoFileWriter?>(ConnectWriterFeature),
                    "file-rgb-read" when api.HasFileReads => api,
                    "timeline-rgb-read" when api.HasTimelineReads => api,
                    "color-transform" when version == 2 && api.Transform is not null =>
                        (Func<string, object?>)ResolvePurposeTransform,
                    "color-transform" when api.Transform is { } transforms => transport == "bundled"
                        ? transforms
                        : new Func<JsonElement, CancellationToken, (IDisposable? Preparation,
                            Func<IGraphicsDevicesAndContext, ID2D1Image, ID2D1Image>? BuildGraph, string Reason)>(PrepareYmm4Transform),
                    _ => null,
                };
                return endpoint is null
                    ? ("unavailable", 0, null, null, "feature-disabled")
                    : ("ready", version, transport, endpoint, null);
            });
        }

        private object? ResolvePurposeTransform(string purpose)
        {
            var active = lifecycle.RequireActiveFeatureHost(allowsAdmittedExport: true);
            return active.Host.Api?.Transform is null ? null : FeatureTransformEndpoints.Resolve(purpose);
        }

        private (IDisposable? Preparation, Func<IGraphicsDevicesAndContext, ID2D1Image, ID2D1Image>? BuildGraph, string Reason)
            PrepareYmm4Transform(
            JsonElement request, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            var active = lifecycle.RequireActiveFeatureHost(allowsAdmittedExport: true);
            var transforms = active.Host.Api?.Transform;
            if (transforms is null)
            {
                return (null, null, "feature-disabled");
            }

            PreparedTransformRequest? typed;
            try
            {
                typed = request.ValueKind == JsonValueKind.Object
                    ? request.Deserialize<PreparedTransformRequest>(transformRequestFormat) : null;
            }
            catch (JsonException)
            {
                return (null, null, "transform-request-invalid");
            }

            if (typed?.Source?.Description is null || typed.Destination?.Description is null)
            {
                return (null, null, "transform-request-invalid");
            }

            if (!transforms.TryPrepare(typed, cancellation, out var preparation, out var reason))
            {
                return (null, null, reason);
            }

            return (preparation, (graphics, input) =>
                DirectXEffectFrames.BuildPreparedEffectGraph(graphics, preparation!, input), "");
        }

        private IVideoEffectProcessor? ConnectVideoEffectFeature(IVideoEffect effect, IGraphicsDevicesAndContext graphics,
            IVideoEffectProcessor standard)
            => lifecycle.RequireActiveFeatureHost(allowsAdmittedExport: true).Generated!.TryConnectVideoEffect(effect, graphics, standard);

        private IVideoFileWriter? ConnectWriterFeature(IVideoFileWriterPlugin plugin, string path, VideoInfo info)
            => lifecycle.RequireActiveFeatureHost().Writers!.TryCreateManagedWriter(plugin, path, info);
    }
}
