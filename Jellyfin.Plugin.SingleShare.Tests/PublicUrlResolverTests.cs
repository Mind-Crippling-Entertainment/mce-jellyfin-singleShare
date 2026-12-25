using System.Net;
using Jellyfin.Plugin.SingleShare.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.SingleShare.Tests;

public class PublicUrlResolverTests
{
    private sealed class ManualTimeProvider(DateTimeOffset startUtc) : TimeProvider
    {
        private DateTimeOffset _now = startUtc;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private static HttpRequest CreateRequest(
        string scheme = "http",
        string host = "192.168.1.50:8096",
        string? pathBase = null,
        Dictionary<string, string>? headers = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = scheme;
        context.Request.Host = new HostString(host);
        if (!string.IsNullOrEmpty(pathBase))
        {
            context.Request.PathBase = new PathString(pathBase);
        }

        if (headers is not null)
        {
            foreach (var (key, value) in headers)
            {
                context.Request.Headers[key] = value;
            }
        }

        return context.Request;
    }

    private static ServerNetworkSnapshot MakeNetworkSnapshot(
        bool enableRemoteAccess = true,
        bool enableHttps = false,
        bool requireHttps = false,
        bool listenWithHttps = false,
        int publicHttpPort = 8096,
        int publicHttpsPort = 8920,
        string? baseUrl = null,
        string[]? publishedUris = null) => new(
        EnableRemoteAccess: enableRemoteAccess,
        EnableHttps: enableHttps,
        RequireHttps: requireHttps,
        ListenWithHttps: listenWithHttps,
        PublicHttpPort: publicHttpPort,
        PublicHttpsPort: publicHttpsPort,
        HttpPort: 8096,
        HttpsPort: 8920,
        BaseUrl: baseUrl,
        PublishedServerUriBySubnet: publishedUris ?? []);

    private static (PublicUrlResolver Resolver, ManualTimeProvider Time) CreateResolver(
        PublicUrlOptions? options = null,
        ServerNetworkSnapshot? networkSnapshot = null,
        Func<IPAddress, string?>? smartApiUrlProvider = null,
        Func<IPAddress, bool>? isInLocalNetworkProvider = null,
        Func<CancellationToken, Task<IPAddress?>>? publicIpFetcher = null)
    {
        var opts = options ?? new PublicUrlOptions(string.Empty, AutoDetectPublicIp: true);
        var net = networkSnapshot ?? MakeNetworkSnapshot();
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 12, 24, 18, 0, 0, TimeSpan.Zero));

        var resolver = new PublicUrlResolver(
            () => net,
            smartApiUrlProvider ?? (_ => "http://192.168.1.50:8096"),
            isInLocalNetworkProvider ?? (_ => false),
            () => opts,
            publicIpFetcher ?? (_ => Task.FromResult<IPAddress?>(IPAddress.Parse("203.0.113.42"))),
            time,
            NullLogger<PublicUrlResolver>.Instance);

        return (resolver, time);
    }

    [Fact]
    public async Task LocalNetworkUser_AutoDetectsPublicIpAndPublicPort()
    {
        var (resolver, _) = CreateResolver(
            networkSnapshot: MakeNetworkSnapshot(publicHttpPort: 8096, baseUrl: "/jellyfin"),
            publicIpFetcher: _ => Task.FromResult<IPAddress?>(IPAddress.Parse("203.0.113.42")));

        var request = CreateRequest("http", "192.168.1.50:8096");
        var resolved = await resolver.ResolvePublicBaseUrlAsync(request);

        Assert.Equal("http://203.0.113.42:8096/jellyfin", resolved.BaseUrl);
        Assert.Equal(PublicUrlSource.DetectedPublicIp, resolved.Source);
        Assert.False(resolved.IsLocalAddress);
        Assert.Equal("http://192.168.1.50:8096/jellyfin", resolved.LocalFallbackUrl);
    }

    [Fact]
    public async Task LocalNetworkUser_UsesHttpsAndOmitsDefaultPort443WhenConfigured()
    {
        var (resolver, _) = CreateResolver(
            networkSnapshot: MakeNetworkSnapshot(
                enableHttps: true,
                requireHttps: true,
                listenWithHttps: true,
                publicHttpsPort: 443),
            publicIpFetcher: _ => Task.FromResult<IPAddress?>(IPAddress.Parse("198.51.100.25")));

        var request = CreateRequest("http", "localhost:8096");
        var resolved = await resolver.ResolvePublicBaseUrlAsync(request);

        Assert.Equal("https://198.51.100.25", resolved.BaseUrl);
        Assert.Equal(PublicUrlSource.DetectedPublicIp, resolved.Source);
        Assert.False(resolved.IsLocalAddress);
    }

    [Fact]
    public async Task ExplicitPublicBaseUrl_OverridesAllOtherSources()
    {
        var (resolver, _) = CreateResolver(
            options: new PublicUrlOptions("https://watch.example.com/media/", AutoDetectPublicIp: true),
            networkSnapshot: MakeNetworkSnapshot(publishedUris: ["all=https://other.example.com"]),
            publicIpFetcher: _ => Task.FromResult<IPAddress?>(IPAddress.Parse("203.0.113.42")));

        var request = CreateRequest("http", "192.168.1.50:8096");
        var resolved = await resolver.ResolvePublicBaseUrlAsync(request);

        Assert.Equal("https://watch.example.com/media", resolved.BaseUrl);
        Assert.Equal(PublicUrlSource.Configured, resolved.Source);
        Assert.False(resolved.IsLocalAddress);
        Assert.Equal("http://192.168.1.50:8096", resolved.LocalFallbackUrl);
    }

    [Fact]
    public async Task JellyfinPublishedServerUri_PrefersExternalOverLanSubnetEntries()
    {
        var (resolver, _) = CreateResolver(
            networkSnapshot: MakeNetworkSnapshot(
                publishedUris:
                [
                    "192.168.1.0/24=http://192.168.1.50:8096",
                    "all=https://all.example.com",
                    "external=https://stream.example.com/"
                ]));

        var request = CreateRequest("http", "192.168.1.50:8096");
        var resolved = await resolver.ResolvePublicBaseUrlAsync(request);

        Assert.Equal("https://stream.example.com", resolved.BaseUrl);
        Assert.Equal(PublicUrlSource.JellyfinNetworkConfig, resolved.Source);
        Assert.False(resolved.IsLocalAddress);
    }

    [Fact]
    public async Task JellyfinSmartApiUrl_UsedWhenPublicAndNotLocal()
    {
        var (resolver, _) = CreateResolver(
            smartApiUrlProvider: _ => "https://jellyfin.example.org/jf");

        var request = CreateRequest("http", "10.0.0.15:8096");
        var resolved = await resolver.ResolvePublicBaseUrlAsync(request);

        Assert.Equal("https://jellyfin.example.org/jf", resolved.BaseUrl);
        Assert.Equal(PublicUrlSource.JellyfinNetworkConfig, resolved.Source);
        Assert.False(resolved.IsLocalAddress);
    }

    [Fact]
    public async Task ReverseProxyForwardedHeaders_ResolvePublicHostEvenWhenRequestHostIsLocalhost()
    {
        var (resolver, _) = CreateResolver();

        var request = CreateRequest(
            scheme: "http",
            host: "127.0.0.1:8096",
            headers: new Dictionary<string, string>
            {
                ["X-Forwarded-Proto"] = "https",
                ["X-Forwarded-Host"] = "media.example.com",
                ["X-Forwarded-Prefix"] = "/jellyfin"
            });

        var resolved = await resolver.ResolvePublicBaseUrlAsync(request);

        Assert.Equal("https://media.example.com/jellyfin", resolved.BaseUrl);
        Assert.Equal(PublicUrlSource.ForwardedHeaders, resolved.Source);
        Assert.False(resolved.IsLocalAddress);
    }

    [Fact]
    public async Task Rfc7239ForwardedHeader_ResolvesPublicHost()
    {
        var (resolver, _) = CreateResolver();

        var request = CreateRequest(
            scheme: "http",
            host: "localhost:8096",
            headers: new Dictionary<string, string>
            {
                ["Forwarded"] = "for=198.51.100.1;host=\"cinema.example.net\";proto=https"
            });

        var resolved = await resolver.ResolvePublicBaseUrlAsync(request);

        Assert.Equal("https://cinema.example.net", resolved.BaseUrl);
        Assert.Equal(PublicUrlSource.ForwardedHeaders, resolved.Source);
        Assert.False(resolved.IsLocalAddress);
    }

    [Fact]
    public async Task PublicRequestHost_UsedDirectlyAndRememberedForSubsequentLanRequests()
    {
        var ipFetchCalls = 0;
        var (resolver, _) = CreateResolver(
            publicIpFetcher: _ =>
            {
                ipFetchCalls++;
                return Task.FromResult<IPAddress?>(IPAddress.Parse("203.0.113.42"));
            });

        var publicRequest = CreateRequest("https", "media.myhome.org");
        var first = await resolver.ResolvePublicBaseUrlAsync(publicRequest);
        Assert.Equal("https://media.myhome.org", first.BaseUrl);
        Assert.Equal(PublicUrlSource.Request, first.Source);
        Assert.Equal(0, ipFetchCalls);

        var lanRequest = CreateRequest("http", "192.168.1.50:8096");
        var second = await resolver.ResolvePublicBaseUrlAsync(lanRequest);
        Assert.Equal("https://media.myhome.org", second.BaseUrl);
        Assert.Equal(PublicUrlSource.RememberedPublicOrigin, second.Source);
        Assert.Equal("http://192.168.1.50:8096", second.LocalFallbackUrl);
        Assert.Equal(0, ipFetchCalls);
    }

    [Fact]
    public async Task AutoDetectDisabledOrOffline_FallsBackToLocalAndFlagsIsLocalAddress()
    {
        var (resolver, _) = CreateResolver(
            options: new PublicUrlOptions(string.Empty, AutoDetectPublicIp: false));

        var request = CreateRequest("http", "192.168.1.50:8096");
        var resolved = await resolver.ResolvePublicBaseUrlAsync(request);

        Assert.Equal("http://192.168.1.50:8096", resolved.BaseUrl);
        Assert.Equal(PublicUrlSource.LocalFallback, resolved.Source);
        Assert.True(resolved.IsLocalAddress);
    }

    [Fact]
    public async Task DetectedPublicIp_IsCachedUntilTtlExpires()
    {
        var calls = 0;
        var (resolver, time) = CreateResolver(
            publicIpFetcher: _ =>
            {
                calls++;
                return Task.FromResult<IPAddress?>(IPAddress.Parse(calls == 1 ? "203.0.113.10" : "203.0.113.20"));
            });

        var request = CreateRequest("http", "192.168.1.50:8096");

        var r1 = await resolver.ResolvePublicBaseUrlAsync(request);
        var r2 = await resolver.ResolvePublicBaseUrlAsync(request);
        Assert.Equal("http://203.0.113.10:8096", r1.BaseUrl);
        Assert.Equal("http://203.0.113.10:8096", r2.BaseUrl);
        Assert.Equal(1, calls);

        time.Advance(TimeSpan.FromMinutes(16));
        var r3 = await resolver.ResolvePublicBaseUrlAsync(request);
        Assert.Equal("http://203.0.113.20:8096", r3.BaseUrl);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData("localhost", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("10.0.0.5", true)]
    [InlineData("172.16.0.10", true)]
    [InlineData("192.168.1.50", true)]
    [InlineData("169.254.1.1", true)]
    [InlineData("100.64.0.1", true)]
    [InlineData("fd12:3456:789a::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("mediaserver", true)]
    [InlineData("jellyfin.local", true)]
    [InlineData("server.lan", true)]
    [InlineData("box.home.arpa", true)]
    [InlineData("203.0.113.42", false)]
    [InlineData("2606:4700:4700::1111", false)]
    [InlineData("jellyfin.example.com", false)]
    [InlineData("myhome.duckdns.org", false)]
    public void IsLocalOrPrivateHost_ClassifiesAddressesAccurately(string host, bool expectedLocal)
    {
        var (resolver, _) = CreateResolver();
        Assert.Equal(expectedLocal, resolver.IsLocalOrPrivateHost(host));
    }
}
