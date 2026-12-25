using System.IO.Compression;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.SingleShare.Web;

/// <summary>
/// Registers <see cref="WebClientInjectionMiddleware"/> into Jellyfin's ASP.NET Core pipeline
/// so Jellyfin Web automatically loads the Single Session Share UI enhancement script without
/// modifying any files on disk.
/// </summary>
public sealed class WebClientInjectionStartupFilter : IStartupFilter
{
    /// <inheritdoc />
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
    {
        return app =>
        {
            app.UseMiddleware<WebClientInjectionMiddleware>();
            next(app);
        };
    }
}

/// <summary>
/// Intercepts Jellyfin Web's <c>index.html</c> response and appends a deferred script tag for
/// <c>/SingleShare/Web/client.js</c> so authorized users get native Share buttons in browse lists,
/// item menus, detail pages, and the video player.
/// </summary>
public sealed class WebClientInjectionMiddleware
{
    private const string ScriptMarker = "/SingleShare/Web/client.js";

    private readonly RequestDelegate _next;
    private readonly Func<bool> _shouldInject;
    private readonly string _scriptVersion;

    /// <summary>
    /// Initializes a new instance of the <see cref="WebClientInjectionMiddleware"/> class for ASP.NET Core DI.
    /// </summary>
    public WebClientInjectionMiddleware(RequestDelegate next)
        : this(
            next,
            ShouldInjectFromPluginConfiguration,
            typeof(Plugin).Assembly.GetName().Version?.ToString() ?? "1.0.0.0")
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="WebClientInjectionMiddleware"/> class with explicit delegates (for testing).
    /// </summary>
    public WebClientInjectionMiddleware(
        RequestDelegate next,
        Func<bool> shouldInject,
        string scriptVersion)
    {
        _next = next;
        _shouldInject = shouldInject;
        _scriptVersion = string.IsNullOrWhiteSpace(scriptVersion) ? "1.0.0.0" : scriptVersion;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (!HttpMethods.IsGet(context.Request.Method) ||
            !IsWebIndexPath(context.Request.Path) ||
            !_shouldInject())
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        // Prevent conditional 304 responses or compressed output for the small index.html shell
        // so the injected script tag is always delivered reliably.
        context.Request.Headers.Remove("If-None-Match");
        context.Request.Headers.Remove("If-Modified-Since");
        context.Request.Headers.Remove("Accept-Encoding");

        var originalBody = context.Response.Body;
        using var buffer = new MemoryStream();
        context.Response.Body = buffer;

        try
        {
            await _next(context).ConfigureAwait(false);

            buffer.Seek(0, SeekOrigin.Begin);

            if (context.Response.StatusCode != StatusCodes.Status200OK ||
                string.IsNullOrEmpty(context.Response.ContentType) ||
                !context.Response.ContentType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase))
            {
                context.Response.Body = originalBody;
                await buffer.CopyToAsync(originalBody, context.RequestAborted).ConfigureAwait(false);
                return;
            }

            var contentEncoding = context.Response.Headers.ContentEncoding.ToString();
            var html = await ReadDecodedHtmlAsync(buffer, contentEncoding, context.RequestAborted).ConfigureAwait(false);

            var bodyCloseIndex = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
            if (bodyCloseIndex < 0 || html.Contains(ScriptMarker, StringComparison.OrdinalIgnoreCase))
            {
                buffer.Seek(0, SeekOrigin.Begin);
                context.Response.Body = originalBody;
                await buffer.CopyToAsync(originalBody, context.RequestAborted).ConfigureAwait(false);
                return;
            }

            var pathBase = context.Request.PathBase.HasValue
                ? context.Request.PathBase.Value.TrimEnd('/')
                : string.Empty;
            var scriptTag = $"<script defer src=\"{pathBase}{ScriptMarker}?v={Uri.EscapeDataString(_scriptVersion)}\"></script>";
            var modifiedHtml = string.Concat(html.AsSpan(0, bodyCloseIndex), scriptTag, html.AsSpan(bodyCloseIndex));
            var bytes = Encoding.UTF8.GetBytes(modifiedHtml);

            context.Response.Headers.Remove("Content-Encoding");
            context.Response.Headers.Remove("ETag");
            context.Response.Headers.CacheControl = "no-cache";
            context.Response.ContentLength = bytes.Length;

            context.Response.Body = originalBody;
            await originalBody.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
        }
        finally
        {
            context.Response.Body = originalBody;
        }
    }

    internal static bool IsWebIndexPath(PathString path)
    {
        var value = path.Value;
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        return value.Equals("/web", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("/web/", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("/web/index.html", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("/index.html", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ShouldInjectFromPluginConfiguration()
    {
        var config = Plugin.Instance?.Configuration;
        if (config is null)
        {
            return true;
        }

        return config.Enabled && (config.EnableBrowseShareButtons || config.EnablePlayerShareButton);
    }

    private static async Task<string> ReadDecodedHtmlAsync(
        MemoryStream buffer,
        string contentEncoding,
        CancellationToken cancellationToken)
    {
        buffer.Seek(0, SeekOrigin.Begin);

        if (contentEncoding.Contains("gzip", StringComparison.OrdinalIgnoreCase))
        {
            await using var gzip = new GZipStream(buffer, CompressionMode.Decompress, leaveOpen: true);
            using var reader = new StreamReader(gzip, Encoding.UTF8);
            return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        }

        if (contentEncoding.Contains("br", StringComparison.OrdinalIgnoreCase))
        {
            await using var brotli = new BrotliStream(buffer, CompressionMode.Decompress, leaveOpen: true);
            using var reader = new StreamReader(brotli, Encoding.UTF8);
            return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        }

        if (contentEncoding.Contains("deflate", StringComparison.OrdinalIgnoreCase))
        {
            await using var deflate = new DeflateStream(buffer, CompressionMode.Decompress, leaveOpen: true);
            using var reader = new StreamReader(deflate, Encoding.UTF8);
            return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        }

        using var plainReader = new StreamReader(buffer, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        return await plainReader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
    }
}
