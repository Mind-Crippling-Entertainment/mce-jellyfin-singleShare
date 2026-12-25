using System.Net;
using System.Net.Sockets;
using Jellyfin.Plugin.SingleShare.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SingleShare.Services;

/// <summary>
/// Indicates how the public base URL for share links was resolved.
/// </summary>
public enum PublicUrlSource
{
    Configured,
    JellyfinNetworkConfig,
    ForwardedHeaders,
    Request,
    RememberedPublicOrigin,
    DetectedPublicIp,
    LocalFallback
}

/// <summary>
/// Result of resolving the public base URL used to construct shareable watch links.
/// </summary>
public sealed record ResolvedShareBaseUrl(
    string BaseUrl,
    PublicUrlSource Source,
    bool IsLocalAddress,
    string? LocalFallbackUrl = null);

/// <summary>
/// Plugin options relevant to public URL resolution.
/// </summary>
public sealed record PublicUrlOptions(
    string PublicBaseUrl,
    bool AutoDetectPublicIp);

/// <summary>
/// Snapshot of Jellyfin's server network configuration needed to build external share URLs.
/// </summary>
public sealed record ServerNetworkSnapshot(
    bool EnableRemoteAccess,
    bool EnableHttps,
    bool RequireHttps,
    bool ListenWithHttps,
    int PublicHttpPort,
    int PublicHttpsPort,
    int HttpPort,
    int HttpsPort,
    string? BaseUrl,
    string[] PublishedServerUriBySubnet);

/// <summary>
/// Resolves a publicly reachable base URL for single-session share links, even when
/// the share creator is accessing Jellyfin from a local network address.
/// </summary>
public interface IPublicUrlResolver
{
    Task<ResolvedShareBaseUrl> ResolvePublicBaseUrlAsync(
        HttpRequest request,
        CancellationToken cancellationToken = default);

    bool IsRemoteAccessEnabled();
}

/// <summary>
/// Default implementation of <see cref="IPublicUrlResolver"/>.
/// Resolution priority:
/// 1. Plugin's explicit <see cref="PluginConfiguration.PublicBaseUrl"/> setting.
/// 2. Jellyfin's published server URI / network configuration (<c>PublishedServerUriBySubnet</c> and <c>GetSmartApiUrl</c>).
/// 3. Non-local reverse-proxy forwarded headers (<c>Forwarded</c>, <c>X-Forwarded-Host</c>/<c>X-Forwarded-Proto</c>).
/// 4. Non-local incoming request host.
/// 5. Previously observed public origin from an authenticated request.
/// 6. Auto-detected external WAN IP combined with Jellyfin's public port and base URL (when enabled).
/// 7. Fallback to the incoming request URL (flagged with <see cref="ResolvedShareBaseUrl.IsLocalAddress"/>).
/// </summary>
public sealed class PublicUrlResolver : IPublicUrlResolver
{
    private const int DefaultHttpPort = 8096;
    private const int DefaultHttpsPort = 8920;

    private static readonly IPAddress ExternalProbeAddress = IPAddress.Parse("1.1.1.1");

    private static readonly string[] PublicIpEndpoints =
    [
        "https://api.ipify.org",
        "https://icanhazip.com",
        "https://checkip.amazonaws.com"
    ];

    private static readonly string[] LocalHostSuffixes =
    [
        ".localhost",
        ".local",
        ".localdomain",
        ".lan",
        ".home",
        ".home.arpa",
        ".internal",
        ".intranet",
        ".corp",
        ".private"
    ];

    private static readonly TimeSpan PublicIpSuccessCacheTtl = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan PublicIpFailureCacheTtl = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan PublicIpRequestTimeout = TimeSpan.FromSeconds(3);

    private readonly Func<ServerNetworkSnapshot?> _networkSnapshotProvider;
    private readonly Func<IPAddress, string?> _smartApiUrlProvider;
    private readonly Func<IPAddress, bool> _isInLocalNetworkProvider;
    private readonly Func<PublicUrlOptions> _optionsProvider;
    private readonly Func<CancellationToken, Task<IPAddress?>> _publicIpFetcher;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<PublicUrlResolver> _logger;

    private readonly SemaphoreSlim _publicIpLock = new(1, 1);
    private IPAddress? _cachedPublicIp;
    private DateTimeOffset _publicIpCacheExpiresAtUtc = DateTimeOffset.MinValue;
    private volatile string? _lastObservedPublicBaseUrl;

    /// <summary>
    /// Initializes a new instance of the <see cref="PublicUrlResolver"/> class for Jellyfin DI.
    /// </summary>
    public PublicUrlResolver(
        IServerApplicationHost applicationHost,
        IServerConfigurationManager serverConfigurationManager,
        INetworkManager networkManager,
        IHttpClientFactory httpClientFactory,
        ILogger<PublicUrlResolver> logger)
        : this(
            () => ReadNetworkSnapshot(applicationHost, serverConfigurationManager),
            ip => applicationHost.GetSmartApiUrl(ip),
            ip => networkManager.IsInLocalNetwork(ip),
            ReadPluginOptions,
            ct => FetchPublicIpAsync(httpClientFactory, logger, ct),
            TimeProvider.System,
            logger)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="PublicUrlResolver"/> class with explicit providers (for testing).
    /// </summary>
    public PublicUrlResolver(
        Func<ServerNetworkSnapshot?> networkSnapshotProvider,
        Func<IPAddress, string?> smartApiUrlProvider,
        Func<IPAddress, bool> isInLocalNetworkProvider,
        Func<PublicUrlOptions> optionsProvider,
        Func<CancellationToken, Task<IPAddress?>> publicIpFetcher,
        TimeProvider timeProvider,
        ILogger<PublicUrlResolver> logger)
    {
        _networkSnapshotProvider = networkSnapshotProvider;
        _smartApiUrlProvider = smartApiUrlProvider;
        _isInLocalNetworkProvider = isInLocalNetworkProvider;
        _optionsProvider = optionsProvider;
        _publicIpFetcher = publicIpFetcher;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    private static PublicUrlOptions ReadPluginOptions()
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        return new PublicUrlOptions(config.PublicBaseUrl, config.AutoDetectPublicIp);
    }

    /// <inheritdoc />
    public bool IsRemoteAccessEnabled()
    {
        var netConfig = TryGetNetworkSnapshot();
        return netConfig?.EnableRemoteAccess ?? true;
    }

    /// <inheritdoc />
    public async Task<ResolvedShareBaseUrl> ResolvePublicBaseUrlAsync(
        HttpRequest request,
        CancellationToken cancellationToken = default)
    {
        var pluginOptions = _optionsProvider();
        var networkConfig = TryGetNetworkSnapshot();

        var requestBaseUrl = BuildRequestBaseUrl(request, networkConfig);
        var requestIsLocal = IsLocalOrPrivateUrl(requestBaseUrl);

        var forwardedBaseUrl = TryBuildForwardedBaseUrl(request, networkConfig);
        var forwardedIsPublic = !string.IsNullOrEmpty(forwardedBaseUrl) && !IsLocalOrPrivateUrl(forwardedBaseUrl);

        if (forwardedIsPublic)
        {
            _lastObservedPublicBaseUrl = forwardedBaseUrl;
        }
        else if (!requestIsLocal && !string.IsNullOrEmpty(requestBaseUrl))
        {
            _lastObservedPublicBaseUrl = requestBaseUrl;
        }

        // 1. Explicit PublicBaseUrl configured in plugin settings always wins.
        var configured = NormalizeBaseUrl(pluginOptions.PublicBaseUrl, defaultScheme: "https");
        if (!string.IsNullOrEmpty(configured))
        {
            return new ResolvedShareBaseUrl(
                configured,
                PublicUrlSource.Configured,
                IsLocalOrPrivateUrl(configured),
                requestIsLocal && !string.Equals(configured, requestBaseUrl, StringComparison.OrdinalIgnoreCase)
                    ? requestBaseUrl
                    : null);
        }

        // 2. Jellyfin's published server URI / network configuration for external clients.
        var jellyfinPublicUrl = TryResolveFromJellyfinNetworkConfig(networkConfig);
        if (!string.IsNullOrEmpty(jellyfinPublicUrl))
        {
            return new ResolvedShareBaseUrl(
                jellyfinPublicUrl,
                PublicUrlSource.JellyfinNetworkConfig,
                IsLocalAddress: false,
                LocalFallbackUrl: requestIsLocal ? requestBaseUrl : null);
        }

        // 3. Reverse-proxy forwarded headers (e.g., X-Forwarded-Host / Forwarded) when pointing to a public host.
        if (forwardedIsPublic && forwardedBaseUrl is not null)
        {
            return new ResolvedShareBaseUrl(
                forwardedBaseUrl,
                PublicUrlSource.ForwardedHeaders,
                IsLocalAddress: false,
                LocalFallbackUrl: requestIsLocal ? requestBaseUrl : null);
        }

        // 4. Incoming request is already on a public domain or public IP.
        if (!requestIsLocal && !string.IsNullOrEmpty(requestBaseUrl))
        {
            return new ResolvedShareBaseUrl(
                requestBaseUrl,
                PublicUrlSource.Request,
                IsLocalAddress: false);
        }

        // 5. Previously observed public origin from an earlier authenticated request.
        var remembered = _lastObservedPublicBaseUrl;
        if (!string.IsNullOrEmpty(remembered) && !IsLocalOrPrivateUrl(remembered))
        {
            return new ResolvedShareBaseUrl(
                remembered,
                PublicUrlSource.RememberedPublicOrigin,
                IsLocalAddress: false,
                LocalFallbackUrl: requestBaseUrl);
        }

        // 6. Auto-detect server's public WAN IP + Jellyfin's configured public port & base URL.
        if (pluginOptions.AutoDetectPublicIp)
        {
            var detectedIp = await GetCachedPublicIpAsync(cancellationToken).ConfigureAwait(false);
            if (detectedIp is not null)
            {
                var detectedUrl = BuildPublicIpBaseUrl(detectedIp, networkConfig);
                return new ResolvedShareBaseUrl(
                    detectedUrl,
                    PublicUrlSource.DetectedPublicIp,
                    IsLocalAddress: false,
                    LocalFallbackUrl: requestBaseUrl);
            }
        }

        // 7. Last resort: fall back to the incoming request URL and flag it as local.
        return new ResolvedShareBaseUrl(
            requestBaseUrl,
            PublicUrlSource.LocalFallback,
            IsLocalAddress: requestIsLocal);
    }

    /// <summary>
    /// Determines whether the host portion of a URL points to a local, private, loopback,
    /// link-local, CGNAT, or single-label LAN address that is not reachable from the public internet.
    /// </summary>
    public bool IsLocalOrPrivateUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return true;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return true;
        }

        return IsLocalOrPrivateHost(uri.Host);
    }

    /// <summary>
    /// Determines whether a hostname or IP literal is local/private rather than publicly routable.
    /// </summary>
    public bool IsLocalOrPrivateHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return true;
        }

        var trimmed = host.Trim().Trim('[', ']');
        if (string.IsNullOrEmpty(trimmed))
        {
            return true;
        }

        // Strip IPv6 zone ID if present (e.g. fe80::1%eth0)
        var zoneIdx = trimmed.IndexOf('%', StringComparison.Ordinal);
        if (zoneIdx >= 0)
        {
            trimmed = trimmed[..zoneIdx];
        }

        if (IPAddress.TryParse(trimmed, out var ip))
        {
            if (IsLocalOrPrivateIp(ip))
            {
                return true;
            }

            try
            {
                if (_isInLocalNetworkProvider(ip))
                {
                    return true;
                }
            }
            catch
            {
                // Ignore if network manager cannot evaluate the address.
            }

            return false;
        }

        var lower = trimmed.TrimEnd('.').ToLowerInvariant();
        if (lower.Equals("localhost", StringComparison.Ordinal))
        {
            return true;
        }

        foreach (var suffix in LocalHostSuffixes)
        {
            if (lower.EndsWith(suffix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        // Single-label hostnames (e.g. "jellyfin", "nas", "mediaserver") are not publicly routable.
        if (!lower.Contains('.', StringComparison.Ordinal))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Checks whether an <see cref="IPAddress"/> belongs to a non-publicly-routable address range.
    /// </summary>
    public static bool IsLocalOrPrivateIp(IPAddress address)
    {
        var ip = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

        if (IPAddress.IsLoopback(ip) ||
            ip.Equals(IPAddress.Any) ||
            ip.Equals(IPAddress.IPv6Any) ||
            ip.Equals(IPAddress.None) ||
            ip.Equals(IPAddress.IPv6None))
        {
            return true;
        }

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] == 0 ||                                      // 0.0.0.0/8 ("this" network)
                   b[0] == 10 ||                                     // 10.0.0.0/8 (RFC 1918)
                   b[0] == 127 ||                                    // 127.0.0.0/8 (Loopback)
                   (b[0] == 100 && b[1] >= 64 && b[1] <= 127) ||     // 100.64.0.0/10 (RFC 6598 CGNAT / Tailscale)
                   (b[0] == 169 && b[1] == 254) ||                   // 169.254.0.0/16 (RFC 3927 Link-Local)
                   (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||      // 172.16.0.0/12 (RFC 1918)
                   (b[0] == 192 && b[1] == 168) ||                   // 192.168.0.0/16 (RFC 1918)
                   b[0] >= 224;                                      // 224.0.0.0/4+ (Multicast / Reserved)
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast)
            {
                return true;
            }

            var b = ip.GetAddressBytes();
            // fc00::/7 Unique Local Addresses (RFC 4193)
            if ((b[0] & 0xFE) == 0xFC)
            {
                return true;
            }
        }

        return false;
    }

    private static ServerNetworkSnapshot? ReadNetworkSnapshot(
        IServerApplicationHost applicationHost,
        IServerConfigurationManager serverConfigurationManager)
    {
        var net = serverConfigurationManager.GetNetworkConfiguration();
        if (net is null)
        {
            return null;
        }

        return new ServerNetworkSnapshot(
            EnableRemoteAccess: net.EnableRemoteAccess,
            EnableHttps: net.EnableHttps,
            RequireHttps: net.RequireHttps,
            ListenWithHttps: applicationHost.ListenWithHttps,
            PublicHttpPort: net.PublicHttpPort,
            PublicHttpsPort: net.PublicHttpsPort,
            HttpPort: applicationHost.HttpPort,
            HttpsPort: applicationHost.HttpsPort,
            BaseUrl: net.BaseUrl,
            PublishedServerUriBySubnet: net.PublishedServerUriBySubnet ?? []);
    }

    private string? TryResolveFromJellyfinNetworkConfig(ServerNetworkSnapshot? networkConfig)
    {
        var defaultScheme = ShouldUseHttps(networkConfig) ? "https" : "http";
        var basePath = NormalizePathBase(networkConfig?.BaseUrl);

        // First check explicit PublishedServerUriBySubnet entries for external / all / bare URIs.
        if (networkConfig?.PublishedServerUriBySubnet is { Length: > 0 } entries)
        {
            string? externalCandidate = null;
            string? allCandidate = null;

            foreach (var rawEntry in entries)
            {
                if (string.IsNullOrWhiteSpace(rawEntry))
                {
                    continue;
                }

                var entry = rawEntry.Trim();
                var eqIndex = entry.IndexOf('=', StringComparison.Ordinal);

                if (eqIndex < 0)
                {
                    // Bare URI without subnet prefix applies globally.
                    var normalized = NormalizePublishedUri(entry, defaultScheme, basePath);
                    if (!string.IsNullOrEmpty(normalized) && !IsLocalOrPrivateUrl(normalized))
                    {
                        allCandidate ??= normalized;
                    }

                    continue;
                }

                var key = entry[..eqIndex].Trim();
                var value = entry[(eqIndex + 1)..].Trim();

                if (key.Equals("external", StringComparison.OrdinalIgnoreCase))
                {
                    var normalized = NormalizePublishedUri(value, defaultScheme, basePath);
                    if (!string.IsNullOrEmpty(normalized) && !IsLocalOrPrivateUrl(normalized))
                    {
                        externalCandidate ??= normalized;
                    }
                }
                else if (key.Equals("all", StringComparison.OrdinalIgnoreCase) ||
                         key.Equals("0.0.0.0/0", StringComparison.Ordinal) ||
                         key.Equals("::/0", StringComparison.Ordinal))
                {
                    var normalized = NormalizePublishedUri(value, defaultScheme, basePath);
                    if (!string.IsNullOrEmpty(normalized) && !IsLocalOrPrivateUrl(normalized))
                    {
                        allCandidate ??= normalized;
                    }
                }
            }

            if (!string.IsNullOrEmpty(externalCandidate))
            {
                return externalCandidate;
            }

            if (!string.IsNullOrEmpty(allCandidate))
            {
                return allCandidate;
            }
        }

        // Next ask Jellyfin's IServerApplicationHost what URL it advertises for an external IP.
        // This covers CLI --published-server-url as well as servers directly bound to a public IP.
        try
        {
            var smartUrl = _smartApiUrlProvider(ExternalProbeAddress);
            var normalizedSmartUrl = NormalizeBaseUrl(smartUrl, defaultScheme);
            if (!string.IsNullOrEmpty(normalizedSmartUrl) && !IsLocalOrPrivateUrl(normalizedSmartUrl))
            {
                return normalizedSmartUrl;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Unable to resolve smart API URL for external probe address.");
        }

        return null;
    }

    private static string BuildPublicIpBaseUrl(IPAddress publicIp, ServerNetworkSnapshot? networkConfig)
    {
        var useHttps = ShouldUseHttps(networkConfig);
        var scheme = useHttps ? "https" : "http";

        int port;
        if (useHttps)
        {
            port = networkConfig is { PublicHttpsPort: > 0 }
                ? networkConfig.PublicHttpsPort
                : (networkConfig is { HttpsPort: > 0 } ? networkConfig.HttpsPort : DefaultHttpsPort);
        }
        else
        {
            port = networkConfig is { PublicHttpPort: > 0 }
                ? networkConfig.PublicHttpPort
                : (networkConfig is { HttpPort: > 0 } ? networkConfig.HttpPort : DefaultHttpPort);
        }

        var host = publicIp.AddressFamily == AddressFamily.InterNetworkV6
            ? $"[{publicIp}]"
            : publicIp.ToString();

        var isDefaultPort = (useHttps && port == 443) || (!useHttps && port == 80);
        var portPart = isDefaultPort ? string.Empty : $":{port}";
        var pathBase = NormalizePathBase(networkConfig?.BaseUrl);

        return $"{scheme}://{host}{portPart}{pathBase}";
    }

    private static bool ShouldUseHttps(ServerNetworkSnapshot? networkConfig)
    {
        if (networkConfig is null)
        {
            return false;
        }

        return networkConfig.RequireHttps || (networkConfig.EnableHttps && networkConfig.ListenWithHttps);
    }

    private async Task<IPAddress?> GetCachedPublicIpAsync(CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow();
        if (now < _publicIpCacheExpiresAtUtc)
        {
            return _cachedPublicIp;
        }

        await _publicIpLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            now = _timeProvider.GetUtcNow();
            if (now < _publicIpCacheExpiresAtUtc)
            {
                return _cachedPublicIp;
            }

            IPAddress? detected = null;
            try
            {
                detected = await _publicIpFetcher(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Automatic public IP detection failed.");
            }

            if (detected is not null && !IsLocalOrPrivateIp(detected))
            {
                _cachedPublicIp = detected.IsIPv4MappedToIPv6 ? detected.MapToIPv4() : detected;
                _publicIpCacheExpiresAtUtc = now.Add(PublicIpSuccessCacheTtl);
                _logger.LogInformation("Detected public IP {PublicIp} for Single Session Share links.", _cachedPublicIp);
            }
            else
            {
                _cachedPublicIp = null;
                _publicIpCacheExpiresAtUtc = now.Add(PublicIpFailureCacheTtl);
            }

            return _cachedPublicIp;
        }
        finally
        {
            _publicIpLock.Release();
        }
    }

    private static async Task<IPAddress?> FetchPublicIpAsync(
        IHttpClientFactory httpClientFactory,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var client = httpClientFactory.CreateClient(NamedClient.Default);

        foreach (var endpoint in PublicIpEndpoints)
        {
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(PublicIpRequestTimeout);

                using var response = await client.GetAsync(endpoint, timeoutCts.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    continue;
                }

                var body = (await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false)).Trim();
                if (IPAddress.TryParse(body, out var ip) && !IsLocalOrPrivateIp(ip))
                {
                    return ip;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Public IP lookup via {Endpoint} failed.", endpoint);
            }
        }

        return null;
    }

    private ServerNetworkSnapshot? TryGetNetworkSnapshot()
    {
        try
        {
            return _networkSnapshotProvider();
        }
        catch
        {
            return null;
        }
    }

    private static string BuildRequestBaseUrl(HttpRequest request, ServerNetworkSnapshot? networkConfig)
    {
        var scheme = string.Equals(request.Scheme, "https", StringComparison.OrdinalIgnoreCase)
            ? "https"
            : "http";
        var host = request.Host.Value;
        var pathBase = ResolveEffectivePathBase(request, networkConfig);
        return $"{scheme}://{host}{pathBase}".TrimEnd('/');
    }

    private static string? TryBuildForwardedBaseUrl(HttpRequest request, ServerNetworkSnapshot? networkConfig)
    {
        string? forwardedHost = null;
        string? forwardedProto = null;

        // Check RFC 7239 Forwarded header first (e.g. "for=1.2.3.4;host=media.example.com;proto=https").
        var forwardedHeader = request.Headers["Forwarded"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(forwardedHeader))
        {
            var firstEntry = forwardedHeader.Split(',')[0];
            foreach (var part in firstEntry.Split(';'))
            {
                var kv = part.Split('=', 2);
                if (kv.Length != 2)
                {
                    continue;
                }

                var k = kv[0].Trim();
                var v = kv[1].Trim().Trim('"');
                if (k.Equals("host", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(forwardedHost))
                {
                    forwardedHost = v;
                }
                else if (k.Equals("proto", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(forwardedProto))
                {
                    forwardedProto = v;
                }
            }
        }

        // Fall back to standard X-Forwarded-Host / X-Forwarded-Proto headers.
        if (string.IsNullOrWhiteSpace(forwardedHost))
        {
            forwardedHost = request.Headers["X-Forwarded-Host"].FirstOrDefault()?.Split(',')[0].Trim();
        }

        if (string.IsNullOrWhiteSpace(forwardedProto))
        {
            forwardedProto = request.Headers["X-Forwarded-Proto"].FirstOrDefault()?.Split(',')[0].Trim();
        }

        if (string.IsNullOrWhiteSpace(forwardedHost))
        {
            return null;
        }

        // Reject malformed hosts containing whitespace, path separators, or userinfo.
        if (forwardedHost.Any(c => char.IsWhiteSpace(c) || c is '/' or '\\' or '@' or '?' or '#'))
        {
            return null;
        }

        var scheme = string.Equals(forwardedProto, "https", StringComparison.OrdinalIgnoreCase)
            ? "https"
            : (string.Equals(forwardedProto, "http", StringComparison.OrdinalIgnoreCase)
                ? "http"
                : (string.Equals(request.Scheme, "https", StringComparison.OrdinalIgnoreCase) ? "https" : "http"));

        var pathBase = ResolveEffectivePathBase(request, networkConfig);
        var candidate = $"{scheme}://{forwardedHost}{pathBase}";
        return NormalizeBaseUrl(candidate, scheme);
    }

    private static string ResolveEffectivePathBase(HttpRequest request, ServerNetworkSnapshot? networkConfig)
    {
        if (request.PathBase.HasValue)
        {
            return NormalizePathBase(request.PathBase.Value);
        }

        var forwardedPrefix = request.Headers["X-Forwarded-Prefix"].FirstOrDefault()?.Split(',')[0].Trim();
        if (!string.IsNullOrWhiteSpace(forwardedPrefix))
        {
            return NormalizePathBase(forwardedPrefix);
        }

        return NormalizePathBase(networkConfig?.BaseUrl);
    }

    private static string? NormalizePublishedUri(string rawUri, string defaultScheme, string fallbackBasePath)
    {
        var normalized = NormalizeBaseUrl(rawUri, defaultScheme);
        if (string.IsNullOrEmpty(normalized))
        {
            return null;
        }

        if (!string.IsNullOrEmpty(fallbackBasePath) &&
            Uri.TryCreate(normalized, UriKind.Absolute, out var uri) &&
            (string.IsNullOrEmpty(uri.AbsolutePath) || uri.AbsolutePath == "/"))
        {
            return $"{normalized}{fallbackBasePath}";
        }

        return normalized;
    }

    private static string? NormalizeBaseUrl(string? raw, string defaultScheme)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var candidate = raw.Trim();
        if (!candidate.Contains("://", StringComparison.Ordinal))
        {
            candidate = $"{defaultScheme}://{candidate}";
        }

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
        {
            return null;
        }

        if (uri.Scheme is not ("http" or "https"))
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(uri.Host))
        {
            return null;
        }

        return uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
    }

    private static string NormalizePathBase(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return string.Empty;
        }

        var trimmed = rawPath.Trim().Trim('/');
        return string.IsNullOrEmpty(trimmed) ? string.Empty : $"/{trimmed}";
    }
}
