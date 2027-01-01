using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using LeanSteady.Sdk.Oci;

internal static class RegistryTests
{
    internal static IEnumerable<(string Name, Func<Task> Run)> Cases()
    {
        yield return (nameof(PinnedColdPullAndOfflineReuse), PinnedColdPullAndOfflineReuse);
        yield return (nameof(RefreshesExpiredTokenForFailedBlobOnly), RefreshesExpiredTokenForFailedBlobOnly);
        yield return (nameof(RefreshIsBoundedAndOnlyForRegistryUnauthorized), RefreshIsBoundedAndOnlyForRegistryUnauthorized);
        yield return (nameof(CancelledPullStopsBeforeTokenRefresh), CancelledPullStopsBeforeTokenRefresh);
        yield return (nameof(RepairsCorruptCacheOnlyOnline), RepairsCorruptCacheOnlyOnline);
        yield return (nameof(InvalidDownloadsNeverPublish), InvalidDownloadsNeverPublish);
        yield return (nameof(ResolveRequiresDigestHeader), ResolveRequiresDigestHeader);
        yield return (nameof(ResolveAndSavePins), ResolveAndSavePins);
        yield return (nameof(InvalidPinsNeverUseMutableTags), InvalidPinsNeverUseMutableTags);
        yield return (nameof(RejectsWrongArchitectureBeforeDownloadingLayers), RejectsWrongArchitectureBeforeDownloadingLayers);
        yield return (nameof(RequiresOneArm64Manifest), RequiresOneArm64Manifest);
        yield return (nameof(RejectsPathlikeDigestAndReference), RejectsPathlikeDigestAndReference);
        yield return (nameof(RedirectsStripAuthorizationAndRequireHttps), RedirectsStripAuthorizationAndRequireHttps);
        yield return (nameof(CancelledStreamingDownloadRemovesTemporaryFile), CancelledStreamingDownloadRemovesTemporaryFile);
        yield return (nameof(RejectsInvalidDiffIdsAndUnsupportedMediaTypes), RejectsInvalidDiffIdsAndUnsupportedMediaTypes);
        yield return (nameof(ConcurrentPullsLeaveVerifiedCache), ConcurrentPullsLeaveVerifiedCache);
        yield return (nameof(NormalizesDockerHubReferences), NormalizesDockerHubReferences);
        yield return (nameof(StoreReadsReferencesWithoutNetwork), StoreReadsReferencesWithoutNetwork);
        yield return (nameof(StoreRefreshesTagsAndKeepsLastSuccessfulPull), StoreRefreshesTagsAndKeepsLastSuccessfulPull);
        yield return (nameof(StoreResolvesSingleManifestByDigest), StoreResolvesSingleManifestByDigest);
        yield return (nameof(StoreConcurrentPullsKeepIndependentReferences), StoreConcurrentPullsKeepIndependentReferences);
    }

    private static async Task PinnedColdPullAndOfflineReuse()
    {
        using var fixture = new Fixture();
        var image = await fixture.Client.PullAsync(fixture.Pin);
        Check.Equal(4, image.Downloads);
        Check.Equal(0, image.CacheHits);
        Check.Equal(fixture.Pin.Manifest.Digest, image.Manifest.Digest);
        Check.Equal(fixture.DiffId, image.Layers.Single().DiffId);
        Check.SequenceEqual(fixture.Layer, File.ReadAllBytes(image.Layers.Single().Path));
        Check.SequenceEqual(new[] { "/entrypoint" }, image.RuntimeConfig.Entrypoint);
        Check.SequenceEqual(new[] { "serve", "" }, image.RuntimeConfig.Cmd);
        Check.SequenceEqual(new[] { "VALUE=hello world" }, image.RuntimeConfig.Env);
        Check.Equal("/work", image.RuntimeConfig.WorkingDir);
        Check.Equal("123:456", image.RuntimeConfig.User);
        Check.Equal("SIGQUIT", image.RuntimeConfig.StopSignal);
        Check.True(fixture.Handler.Calls.All(request => request.Uri.AbsolutePath != "/v2/library/redis/manifests/alpine"));
        var auth = fixture.Handler.Calls.Single(request => request.Uri.Host == "auth.docker.io");
        Check.Equal("?service=registry.docker.io&scope=repository%3Alibrary%2Fredis%3Apull", auth.Uri.Query);
        Check.Equal<string?>(null, auth.Bearer);
        Check.True(fixture.Handler.Calls.Where(request => request.Uri.Host != "auth.docker.io")
            .All(request => request.Bearer == "fixture-token"));

        using var denied = new FakeHandler((_, _) => throw new InvalidOperationException("Used the network offline."));
        using var offlineClient = new OciRegistryClient(fixture.Cache, denied);
        var cached = await offlineClient.PullAsync(fixture.Pin, offline: true);
        Check.Equal(4, cached.CacheHits);
        Check.Equal(0, cached.Downloads);
        Check.Equal(0L, cached.DownloadBytes);
        Check.Equal(0, denied.Calls.Count);
    }

    private static async Task RefreshesExpiredTokenForFailedBlobOnly()
    {
        using var fixture = new Fixture();
        int tokens = 0, blobs = 0;
        fixture.Override = uri =>
        {
            if (uri.Host == "auth.docker.io" && ++tokens == 2)
                return Content("""{"token":"renewed"}"""u8.ToArray(), "application/json");
            if (uri.AbsolutePath.Contains("/blobs/") && ++blobs == 1)
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            return null;
        };
        var image = await fixture.Client.PullAsync(fixture.Pin);
        Check.Equal(4, image.Downloads);
        Check.Equal(2, tokens);
        var calls = fixture.Handler.Calls.Where(call => call.Uri.Host == "registry-1.docker.io").ToArray();
        Check.SequenceEqual(new[] { "fixture-token", "fixture-token", "fixture-token", "renewed", "renewed" },
            calls.Select(call => call.Bearer));
        Check.Equal(calls[2].Uri, calls[3].Uri);
        Check.Equal(fixture.LayerEndpoint, calls[4].Uri.AbsolutePath);
        Check.SequenceEqual(fixture.Layer, File.ReadAllBytes(fixture.LayerCachePath));
    }

    private static async Task RefreshIsBoundedAndOnlyForRegistryUnauthorized()
    {
        foreach (var (site, status, expectedCalls) in new[]
        {
            ("registry", HttpStatusCode.Unauthorized, 4),
            ("registry", HttpStatusCode.Forbidden, 2),
            ("auth", HttpStatusCode.Unauthorized, 1),
            ("redirect", HttpStatusCode.Unauthorized, 3),
        })
        {
            using var fixture = new Fixture();
            fixture.Override = uri =>
            {
                if (uri.Host == "auth.docker.io" && site != "auth")
                    return null;
                if (site == "redirect" && uri.Host != "cdn.example")
                    return Redirect("https://cdn.example/blob");
                return new HttpResponseMessage(status);
            };
            await Check.ThrowsAsync<HttpRequestException>(() => fixture.Client.PullAsync(fixture.Pin), $"HTTP {(int)status}");
            Check.Equal(expectedCalls, fixture.Handler.Calls.Count);
            Check.True(fixture.Handler.Calls.All(call => call.Uri.Host != "cdn.example" || call.Bearer is null));
            Check.True(!File.Exists(fixture.LayerCachePath));
        }
    }

    private static async Task CancelledPullStopsBeforeTokenRefresh()
    {
        using var fixture = new Fixture();
        using var cancellation = new CancellationTokenSource();
        fixture.Override = uri =>
        {
            if (uri.AbsolutePath != fixture.LayerEndpoint)
                return null;
            cancellation.Cancel();
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        };
        await Check.ThrowsAsync<OperationCanceledException>(() =>
            fixture.Client.PullAsync(fixture.Pin, cancellationToken: cancellation.Token));
        Check.Equal(1, fixture.Handler.Calls.Count(call => call.Uri.Host == "auth.docker.io"));
        Check.True(!File.Exists(fixture.LayerCachePath));
        Check.Equal(0, Directory.GetFiles(fixture.ShaDirectory, "*.part").Length);
    }

    private static async Task RepairsCorruptCacheOnlyOnline()
    {
        using var fixture = new Fixture();
        var pulled = await fixture.Client.PullAsync(fixture.Pin);
        string path = pulled.Layers.Single().Path;
        File.WriteAllBytes(path, new byte[fixture.Layer.Length]);
        fixture.Handler.Calls.Clear();
        await Check.ThrowsAsync<InvalidDataException>(() => fixture.Client.PullAsync(fixture.Pin, offline: true),
            "Missing or corrupt cache entry");
        Check.Equal(0, fixture.Handler.Calls.Count);

        var repaired = await fixture.Client.PullAsync(fixture.Pin);
        Check.Equal(3, repaired.CacheHits);
        Check.Equal(1, repaired.Downloads);
        Check.SequenceEqual(fixture.Layer, File.ReadAllBytes(path));
        Check.Equal(fixture.LayerEndpoint, fixture.Handler.Calls.Single(call => call.Uri.Host == "registry-1.docker.io")
            .Uri.AbsolutePath);
    }

    private static async Task InvalidDownloadsNeverPublish()
    {
        using var fixture = new Fixture();
        foreach (byte[] body in new[] { Array.Empty<byte>(), [.. fixture.Layer, 33], new byte[fixture.Layer.Length] })
        {
            fixture.Override = uri => uri.AbsolutePath == fixture.LayerEndpoint
                ? Content(body, OciFormats.OciLayerGzip) : null;
            await Check.ThrowsAsync<InvalidDataException>(() => fixture.Client.PullAsync(fixture.Pin), "Size");
            Check.True(!File.Exists(fixture.LayerCachePath));
            Check.Equal(0, Directory.GetFiles(fixture.ShaDirectory, "*.part").Length);
        }
    }

    private static async Task ResolveRequiresDigestHeader()
    {
        using var fixture = new Fixture();
        string pins = Path.Combine(fixture.Directory, "pins.json");
        await OciImagePin.SaveAsync(pins, new Dictionary<string, OciImagePin> { ["redis"] = fixture.Pin });
        var baseline = File.ReadAllBytes(pins);
        foreach (string? digest in new[] { null, Digest("wrong bytes"u8) })
        {
            fixture.Override = uri => uri.AbsolutePath.EndsWith("/manifests/alpine", StringComparison.Ordinal)
                ? Content(fixture.Index, OciFormats.OciIndex, digest) : null;
            await Check.ThrowsAsync<InvalidDataException>(() => fixture.Client.ResolveAsync(fixture.Pin.Reference),
                "Docker-Content-Digest");
            Check.SequenceEqual(baseline, File.ReadAllBytes(pins));
        }
    }

    private static async Task ResolveAndSavePins()
    {
        using var fixture = new Fixture();
        var pins = new Dictionary<string, OciImagePin>();
        foreach (string alias in new[] { "redis", "nginx", "postgres" })
        {
            string reference = $"docker.io/library/{alias}:alpine";
            var pin = await fixture.Client.ResolveAsync(reference);
            Check.Equal(reference, pin.Reference);
            Check.Equal(fixture.Pin.Manifest, pin.Manifest);
            var pulled = await fixture.Client.PullAsync(pin);
            Check.Equal(pin.Manifest, pulled.Manifest);
            pins.Add(alias, pin);
        }
        string output = Path.Combine(fixture.Directory, "pins.json");
        await OciImagePin.SaveAsync(output, pins);
        Check.SequenceEqual(pins, await OciImagePin.LoadAsync(output));
        Check.Equal(0, Directory.GetFiles(fixture.Directory, "*.part").Length);
    }

    private static async Task InvalidPinsNeverUseMutableTags()
    {
        using var fixture = new Fixture();
        string path = Path.Combine(fixture.Directory, "pins.json");
        File.WriteAllText(path, """{"schemaVersion":1,"images":{"redis":null}}""");
        await Check.ThrowsAsync<InvalidDataException>(() => OciImagePin.LoadAsync(path), "no valid entry");
        Check.Equal(0, fixture.Handler.Calls.Count);
        var wrong = fixture.Pin with { Manifest = fixture.Pin.Manifest with { Digest = Digest("wrong"u8) } };
        await Check.ThrowsAsync<InvalidDataException>(() => fixture.Client.PullAsync(wrong), "does not match the pin");
        Check.SequenceEqual(new[] { $"/v2/library/redis/manifests/{fixture.Pin.Index.Digest}" },
            fixture.Handler.Calls.Where(request => request.Uri.Host == "registry-1.docker.io")
                .Select(request => request.Uri.AbsolutePath));
    }

    private static async Task RejectsWrongArchitectureBeforeDownloadingLayers()
    {
        using var fixture = new Fixture(architecture: "amd64");
        await Check.ThrowsAsync<InvalidDataException>(() => fixture.Client.PullAsync(fixture.Pin),
            "config does not identify Linux ARM64");
        Check.True(fixture.Handler.Calls.All(call => call.Uri.AbsolutePath != fixture.LayerEndpoint));
    }

    private static async Task RequiresOneArm64Manifest()
    {
        foreach (int matchCount in new[] { 0, 2 })
        {
            using var fixture = new Fixture(arm64Matches: matchCount);
            await Check.ThrowsAsync<InvalidDataException>(() => fixture.Client.PullAsync(fixture.Pin),
                "Expected one Linux ARM64/v8");
        }
    }

    private static async Task RejectsPathlikeDigestAndReference()
    {
        using var fixture = new Fixture();
        var wrong = fixture.Pin with { Manifest = fixture.Pin.Manifest with { Digest = "sha256:../../file" } };
        await Check.ThrowsAsync<InvalidDataException>(() => fixture.Client.PullAsync(wrong), "Invalid digest");
        foreach (string reference in new[] { "docker.io/library/../redis:alpine", "docker.io/library/redis:alpine\r\n",
            "docker.io.evil/library/redis:alpine", "docker.io/library/redis:alpine?extra=yes" })
        {
            await Check.ThrowsAsync<InvalidDataException>(() => fixture.Client.ResolveAsync(reference),
                "Expected a Docker Hub reference");
        }
        Check.Equal(0, fixture.Handler.Calls.Count);
    }

    private static async Task RedirectsStripAuthorizationAndRequireHttps()
    {
        using var fixture = new Fixture();
        fixture.Override = uri => uri.AbsolutePath == fixture.LayerEndpoint
            ? Redirect("https://cdn.example/fixture?key=private") : uri.Host == "cdn.example"
                ? Content(fixture.Layer, OciFormats.OciLayerGzip) : null;
        await fixture.Client.PullAsync(fixture.Pin);
        Check.Equal("fixture-token", fixture.Handler.Calls.Single(call => call.Uri.AbsolutePath == fixture.LayerEndpoint).Bearer);
        Check.Equal<string?>(null, fixture.Handler.Calls.Single(call => call.Uri.Host == "cdn.example").Bearer);
        File.Delete(fixture.LayerCachePath);

        foreach (string uri in new[] { "http://cdn.example/fixture", "https://user@cdn.example/fixture" })
        {
            fixture.Handler.Calls.Clear();
            fixture.Override = current => current.AbsolutePath == fixture.LayerEndpoint ? Redirect(uri) : null;
            await Check.ThrowsAsync<InvalidDataException>(() => fixture.Client.PullAsync(fixture.Pin), "non-HTTPS");
            Check.True(fixture.Handler.Calls.All(call => call.Uri.Host != "cdn.example"));
        }
    }

    private static async Task CancelledStreamingDownloadRemovesTemporaryFile()
    {
        using var fixture = new Fixture();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var partial = new BlockingStream(fixture.Layer[..5]);
        fixture.Override = uri => uri.AbsolutePath == fixture.LayerEndpoint
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(partial) } : null;
        Task pull = fixture.Client.PullAsync(fixture.Pin, cancellationToken: cancellation.Token);
        await partial.Blocked.Task.WaitAsync(cancellation.Token);
        Check.Equal(1, Directory.GetFiles(fixture.ShaDirectory, "*.part").Length);
        cancellation.Cancel();
        await Check.ThrowsAsync<OperationCanceledException>(() => pull);
        Check.True(!File.Exists(fixture.LayerCachePath));
        Check.Equal(0, Directory.GetFiles(fixture.ShaDirectory, "*.part").Length);
    }

    private static async Task RejectsInvalidDiffIdsAndUnsupportedMediaTypes()
    {
        using var wrongDiff = new Fixture(diffIds: []);
        await Check.ThrowsAsync<InvalidDataException>(() => wrongDiff.Client.PullAsync(wrongDiff.Pin), "diff IDs");
        Check.True(wrongDiff.Handler.Calls.All(call => call.Uri.AbsolutePath != wrongDiff.LayerEndpoint));
        using var unsupported = new Fixture(layerType: "application/vnd.oci.image.layer.v1.tar+zstd");
        await Check.ThrowsAsync<InvalidDataException>(() => unsupported.Client.PullAsync(unsupported.Pin), "unsupported media type");
        Check.True(unsupported.Handler.Calls.All(call => call.Uri.AbsolutePath != unsupported.LayerEndpoint));
    }

    private static async Task ConcurrentPullsLeaveVerifiedCache()
    {
        using var fixture = new Fixture();
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => fixture.Client.PullAsync(fixture.Pin)));
        var cached = await fixture.Client.PullAsync(fixture.Pin, offline: true);
        Check.Equal(4, cached.CacheHits);
        Check.Equal(4, Directory.GetFiles(fixture.ShaDirectory).Length);
        Check.SequenceEqual(fixture.Layer, File.ReadAllBytes(cached.Layers.Single().Path));
    }

    private static async Task NormalizesDockerHubReferences()
    {
        string digest = Digest("fixture"u8);
        Check.Equal("docker.io/library/alpine:latest", DockerHubReference.Parse("alpine").Canonical);
        Check.Equal("docker.io/library/alpine:V1", DockerHubReference.Parse("docker.io/alpine:V1").Canonical);
        Check.Equal("docker.io/namespace/demo:latest", DockerHubReference.Parse("namespace/demo").Canonical);
        Check.Equal($"docker.io/namespace/demo@{digest}",
            DockerHubReference.Parse($"index.docker.io/namespace/demo:V1@{digest}").Canonical);
        await Check.ThrowsAsync<InvalidDataException>(() => Task.FromResult(DockerHubReference.Parse("example.com/demo")),
            "Other registries are unsupported");
    }

    private static async Task StoreReadsReferencesWithoutNetwork()
    {
        using var fixture = new Fixture();
        using var store = new OciImageStore(fixture.Cache, fixture.Client);
        var pulled = await store.GetAsync("redis:alpine");
        fixture.Handler.Calls.Clear();
        using var denied = new FakeHandler((_, _) => throw new InvalidOperationException("Used the network offline."));
        using var offline = new OciImageStore(fixture.Cache, new OciRegistryClient(fixture.Cache, denied));
        var listed = (await offline.ListAsync()).Single();
        Check.Equal("docker.io/library/redis", listed.Repository);
        Check.Equal("alpine", listed.Tag);
        Check.Equal(pulled.Config.Digest, listed.Id);
        Check.Equal(pulled.Config.Size + fixture.Layer.Length, listed.Size);
        var cached = await offline.GetAsync("library/redis:alpine");
        Check.Equal(4, cached.CacheHits);
        var index = await offline.GetAsync($"redis@{pulled.Index.Digest}", offline: true);
        Check.Equal(pulled.Index, index.Index);
        var manifest = await offline.GetAsync($"redis@{pulled.Manifest.Digest}", offline: true);
        Check.Equal(pulled.Manifest, manifest.Index);
        Check.Equal(3, manifest.CacheHits);
        await Check.ThrowsAsync<InvalidDataException>(() => offline.GetAsync("nginx", offline: true), "unavailable");
        Check.Equal(0, denied.Calls.Count);

        File.WriteAllBytes(fixture.LayerCachePath, new byte[fixture.Layer.Length]);
        var repaired = await store.GetAsync("redis:alpine");
        Check.Equal(1, repaired.Downloads);
        Check.Equal(fixture.LayerEndpoint, fixture.Handler.Calls.Single(call => call.Uri.Host == "registry-1.docker.io")
            .Uri.AbsolutePath);
    }

    private static async Task StoreRefreshesTagsAndKeepsLastSuccessfulPull()
    {
        using var fixture = new Fixture();
        using var store = new OciImageStore(fixture.Cache, fixture.Client);
        var first = await store.PullAsync("redis:alpine");
        fixture.Override = uri => uri.AbsolutePath.EndsWith("/manifests/alpine", StringComparison.Ordinal)
            ? Content(fixture.Manifest, OciFormats.OciManifest, fixture.Pin.Manifest.Digest) : null;
        var refreshed = await store.PullAsync("docker.io/redis:alpine");
        Check.Equal(first.Manifest, refreshed.Index);
        Check.Equal(1, (await store.ListAsync()).Count);

        fixture.Override = uri => uri.AbsolutePath.EndsWith("/manifests/alpine", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.NotFound) : null;
        await Check.ThrowsAsync<HttpRequestException>(() => store.PullAsync("redis:alpine"), "HTTP 404");
        var retained = await store.GetAsync("redis:alpine", offline: true);
        Check.Equal(refreshed.Index, retained.Index);
    }

    private static async Task StoreResolvesSingleManifestByDigest()
    {
        using var fixture = new Fixture();
        using var store = new OciImageStore(fixture.Cache, fixture.Client);
        string digest = fixture.Pin.Manifest.Digest;
        fixture.Override = uri => uri.AbsolutePath.EndsWith($"/manifests/{digest}", StringComparison.Ordinal)
            ? Content(fixture.Manifest, OciFormats.OciManifest) : null;
        var pulled = await store.PullAsync($"redis:alpine@{digest}");
        Check.Equal(pulled.Index, pulled.Manifest);
        Check.Equal($"docker.io/library/redis@{digest}", pulled.Reference);
        var listed = (await store.ListAsync()).Single();
        Check.Equal(digest, listed.Digest);
        Check.Equal<string?>(null, listed.Tag);

        string unexpected = Digest("unexpected"u8);
        fixture.Override = uri => uri.AbsolutePath.EndsWith($"/manifests/{unexpected}", StringComparison.Ordinal)
            ? Content(fixture.Manifest, OciFormats.OciManifest, digest) : null;
        await Check.ThrowsAsync<InvalidDataException>(() => store.PullAsync($"redis@{unexpected}"), "does not match");
        Check.Equal(1, (await store.ListAsync()).Count);
    }

    private static async Task StoreConcurrentPullsKeepIndependentReferences()
    {
        using var fixture = new Fixture();
        using var store = new OciImageStore(fixture.Cache, fixture.Client);
        string[] references = ["redis:alpine", "redis:alpine", "arm64v8/redis:alpine", "nginx:alpine"];
        await Task.WhenAll(references.Select(reference => store.PullAsync(reference)));
        Check.SequenceEqual(new[] { "docker.io/arm64v8/redis:alpine", "docker.io/library/nginx:alpine",
            "docker.io/library/redis:alpine" }, (await store.ListAsync()).Select(image => image.Reference));
        Check.Equal(0, Directory.GetFiles(Path.Combine(fixture.Cache, "references"), "*.part").Length);
    }

    private static HttpResponseMessage Redirect(string uri)
    {
        var message = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
        message.Headers.Location = new Uri(uri);
        return message;
    }

    private static HttpResponseMessage Content(byte[] body, string type, string? digest = null)
    {
        var message = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
        message.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(type);
        if (digest is not null)
            message.Headers.TryAddWithoutValidation("Docker-Content-Digest", digest);
        return message;
    }

    private static string Digest(ReadOnlySpan<byte> body) => $"sha256:{Convert.ToHexStringLower(SHA256.HashData(body))}";

    private sealed class Fixture : IDisposable
    {
        private readonly TempDirectory _directory = new();
        private readonly Dictionary<string, (byte[] Bytes, string MediaType, string Digest)> _payloads = new();

        internal Fixture(string architecture = "arm64", int arm64Matches = 1, string[]? diffIds = null,
            string layerType = OciFormats.OciLayerGzip)
        {
            byte[] uncompressed = "synthetic uncompressed layer data"u8.ToArray();
            using var compressed = new MemoryStream();
            using (var gzip = new GZipStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
                gzip.Write(uncompressed);
            Layer = compressed.ToArray();
            DiffId = Digest(uncompressed);
            var layer = AddPayload("blobs", Layer, layerType);
            LayerEndpoint = $"/v2/library/redis/blobs/{layer.Digest}";
            LayerCachePath = Path.Combine(ShaDirectory, layer.Digest[7..]);
            byte[] configBytes = JsonSerializer.SerializeToUtf8Bytes(new
            {
                architecture,
                os = "linux",
                rootfs = new { type = "layers", diff_ids = diffIds ?? [DiffId] },
                config = new
                {
                    Entrypoint = new[] { "/entrypoint" }, Cmd = new[] { "serve", "" }, Env = new[] { "VALUE=hello world" },
                    WorkingDir = "/work", User = "123:456", StopSignal = "SIGQUIT",
                },
            });
            var config = AddPayload("blobs", configBytes, OciFormats.OciConfig);
            Manifest = JsonSerializer.SerializeToUtf8Bytes(new
            {
                schemaVersion = 2, mediaType = OciFormats.OciManifest, config = JsonDescriptor(config),
                layers = new[] { JsonDescriptor(layer) },
            });
            var manifest = AddPayload("manifests", Manifest, OciFormats.OciManifest);
            var platforms = new List<object> { Platform("amd64", null), Platform("unknown", null) };
            for (int i = 0; i < arm64Matches; i++)
                platforms.Add(Platform("arm64", "v8"));
            Index = JsonSerializer.SerializeToUtf8Bytes(new
            {
                schemaVersion = 2, mediaType = OciFormats.OciIndex, manifests = platforms,
            });
            var index = AddPayload("manifests", Index, OciFormats.OciIndex);
            _payloads.Add("manifests/alpine", (Index, index.MediaType, index.Digest));
            Pin = new OciImagePin("docker.io/library/redis:alpine", index, manifest);
            Handler = new FakeHandler((uri, _) => Task.FromResult(Respond(uri)));
            Client = new OciRegistryClient(Cache, Handler);

            object Platform(string arch, string? variant) => new
            {
                digest = manifest.Digest, size = manifest.Size, mediaType = manifest.MediaType,
                platform = new { os = "linux", architecture = arch, variant },
            };
        }

        internal string Directory => _directory.Path;
        internal string Cache => Path.Combine(Directory, "cache");
        internal string ShaDirectory => Path.Combine(Cache, "sha256");
        internal byte[] Index { get; }
        internal byte[] Manifest { get; }
        internal byte[] Layer { get; }
        internal string DiffId { get; }
        internal string LayerEndpoint { get; }
        internal string LayerCachePath { get; }
        internal OciImagePin Pin { get; }
        internal FakeHandler Handler { get; }
        internal OciRegistryClient Client { get; }
        internal Func<Uri, HttpResponseMessage?>? Override { get; set; }

        private OciDescriptor AddPayload(string category, byte[] bytes, string mediaType)
        {
            var descriptor = new OciDescriptor(Digest(bytes), bytes.Length, mediaType);
            _payloads.Add($"{category}/{descriptor.Digest}", (bytes, mediaType, descriptor.Digest));
            return descriptor;
        }

        private static object JsonDescriptor(OciDescriptor descriptor) =>
            new { digest = descriptor.Digest, size = descriptor.Size, mediaType = descriptor.MediaType };

        private HttpResponseMessage Respond(Uri uri)
        {
            if (Override?.Invoke(uri) is { } overridden)
                return overridden;
            if (uri.Host == "auth.docker.io")
                return Content("""{"token":"fixture-token"}"""u8.ToArray(), "application/json");
            Check.Equal("registry-1.docker.io", uri.Host);
            var endpoint = string.Join('/', uri.AbsolutePath.Split('/').Skip(4));
            var response = _payloads[endpoint];
            return Content(response.Bytes, response.MediaType, response.Digest);
        }

        public void Dispose()
        {
            Client.Dispose();
            _directory.Dispose();
        }
    }

    internal sealed class FakeHandler(Func<Uri, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        internal ConcurrentQueue<(Uri Uri, string? Bearer)> Calls { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls.Enqueue((request.RequestUri!, request.Headers.Authorization?.Parameter));
            return respond(request.RequestUri!, cancellationToken);
        }
    }

    private sealed class BlockingStream(byte[] prefix) : Stream
    {
        private bool _readPrefix;
        internal TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_readPrefix)
            {
                prefix.CopyTo(buffer);
                _readPrefix = true;
                return prefix.Length;
            }
            Blocked.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
