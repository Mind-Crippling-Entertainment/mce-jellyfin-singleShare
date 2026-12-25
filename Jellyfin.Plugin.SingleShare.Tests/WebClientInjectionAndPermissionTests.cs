using System.IO.Compression;
using System.Text;
using Jellyfin.Plugin.SingleShare.Services;
using Jellyfin.Plugin.SingleShare.Web;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Jellyfin.Plugin.SingleShare.Tests;

public class WebClientInjectionAndPermissionTests
{
    [Fact]
    public void PermissionEvaluator_AllowsAdminEvenWhenNonAdminsDisabled()
    {
        var userId = Guid.NewGuid();
        Assert.True(SharePermissionEvaluator.CanUserCreateShares(
            userId,
            isAdministrator: true,
            pluginEnabled: true,
            allowAllNonAdminUsers: false,
            allowedUserIds: []));
    }

    [Fact]
    public void PermissionEvaluator_AllowsExplicitlyGrantedNonAdminUserInAnyGuidFormat()
    {
        var grantedId = Guid.NewGuid();
        var otherId = Guid.NewGuid();
        var allowlist = new[] { grantedId.ToString("N").ToUpperInvariant() };

        Assert.True(SharePermissionEvaluator.CanUserCreateShares(
            grantedId,
            isAdministrator: false,
            pluginEnabled: true,
            allowAllNonAdminUsers: false,
            allowedUserIds: allowlist));

        Assert.False(SharePermissionEvaluator.CanUserCreateShares(
            otherId,
            isAdministrator: false,
            pluginEnabled: true,
            allowAllNonAdminUsers: false,
            allowedUserIds: allowlist));
    }

    [Fact]
    public void PermissionEvaluator_DeniedUserOverridesAllowAllNonAdmins()
    {
        var deniedUser = Guid.NewGuid();
        var normalUser = Guid.NewGuid();
        var deniedList = new[] { deniedUser.ToString("N") };

        Assert.False(SharePermissionEvaluator.CanUserCreateShares(
            deniedUser,
            isAdministrator: false,
            pluginEnabled: true,
            allowAllNonAdminUsers: true,
            allowedUserIds: [],
            deniedUserIds: deniedList));

        Assert.True(SharePermissionEvaluator.CanUserCreateShares(
            normalUser,
            isAdministrator: false,
            pluginEnabled: true,
            allowAllNonAdminUsers: true,
            allowedUserIds: [],
            deniedUserIds: deniedList));

        // Administrators are always permitted even if their ID appears in deniedUserIds.
        Assert.True(SharePermissionEvaluator.CanUserCreateShares(
            deniedUser,
            isAdministrator: true,
            pluginEnabled: true,
            allowAllNonAdminUsers: false,
            allowedUserIds: [],
            deniedUserIds: deniedList));
    }

    [Fact]
    public void SetUserSharePermission_GrantsAndRevokesAcrossBothDefaultModes()
    {
        var userId = Guid.NewGuid();
        var allowed = new List<string>();
        var denied = new List<string>();

        // Opt-in mode (AllowAll = false): grant existing user -> added to allowed, not denied
        SharePermissionEvaluator.SetUserSharePermission(userId, canCreateShares: true, allowAllNonAdminUsers: false, allowed, denied);
        Assert.True(SharePermissionEvaluator.CanUserCreateShares(userId, false, true, false, allowed, denied));
        Assert.Single(allowed);
        Assert.Empty(denied);

        // Opt-in mode: revoke existing user -> removed from allowed
        SharePermissionEvaluator.SetUserSharePermission(userId, canCreateShares: false, allowAllNonAdminUsers: false, allowed, denied);
        Assert.False(SharePermissionEvaluator.CanUserCreateShares(userId, false, true, false, allowed, denied));
        Assert.Empty(allowed);
        Assert.Empty(denied);

        // Allow-all mode (AllowAll = true): revoke existing user -> added to denied
        SharePermissionEvaluator.SetUserSharePermission(userId, canCreateShares: false, allowAllNonAdminUsers: true, allowed, denied);
        Assert.False(SharePermissionEvaluator.CanUserCreateShares(userId, false, true, true, allowed, denied));
        Assert.Empty(allowed);
        Assert.Single(denied);

        // Allow-all mode: re-grant existing user -> removed from denied, added to allowed
        SharePermissionEvaluator.SetUserSharePermission(userId, canCreateShares: true, allowAllNonAdminUsers: true, allowed, denied);
        Assert.True(SharePermissionEvaluator.CanUserCreateShares(userId, false, true, true, allowed, denied));
        Assert.Single(allowed);
        Assert.Empty(denied);
    }

    [Fact]
    public void PermissionEvaluator_DeniesEveryoneWhenPluginDisabled()
    {
        var userId = Guid.NewGuid();
        Assert.False(SharePermissionEvaluator.CanUserCreateShares(
            userId,
            isAdministrator: true,
            pluginEnabled: false,
            allowAllNonAdminUsers: true,
            allowedUserIds: [userId.ToString()]));
    }

    [Theory]
    [InlineData("/web/index.html", "")]
    [InlineData("/web/", "")]
    [InlineData("/web", "")]
    [InlineData("/web/index.html", "/jellyfin")]
    public async Task InjectionMiddleware_InjectsScriptBeforeClosingBodyTag(string path, string pathBase)
    {
        const string originalHtml = "<!DOCTYPE html><html><body><div id=\"app\"></div></body></html>";

        var middleware = new WebClientInjectionMiddleware(
            async ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                ctx.Response.ContentType = "text/html; charset=utf-8";
                await ctx.Response.WriteAsync(originalHtml);
            },
            shouldInject: () => true,
            scriptVersion: "1.1.0.0");

        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = path;
        if (!string.IsNullOrEmpty(pathBase))
        {
            context.Request.PathBase = pathBase;
        }
        context.Request.Headers.IfNoneMatch = "\"etag-123\"";

        using var responseStream = new MemoryStream();
        context.Response.Body = responseStream;

        await middleware.InvokeAsync(context);

        responseStream.Seek(0, SeekOrigin.Begin);
        var html = await new StreamReader(responseStream, Encoding.UTF8).ReadToEndAsync();
        var expectedTag = $"<script defer src=\"{pathBase}/SingleShare/Web/client.js?v=1.1.0.0\"></script>";

        Assert.Contains(expectedTag + "</body>", html);
        Assert.False(context.Request.Headers.ContainsKey("If-None-Match"));
    }

    [Fact]
    public async Task InjectionMiddleware_HandlesGzipCompressedHtml()
    {
        const string originalHtml = "<html><body><h1>Jellyfin</h1></body></html>";

        var middleware = new WebClientInjectionMiddleware(
            async ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                ctx.Response.ContentType = "text/html";
                ctx.Response.Headers.ContentEncoding = "gzip";
                await using var gzip = new GZipStream(ctx.Response.Body, CompressionLevel.Fastest, leaveOpen: true);
                var bytes = Encoding.UTF8.GetBytes(originalHtml);
                await gzip.WriteAsync(bytes);
            },
            shouldInject: () => true,
            scriptVersion: "1.0.0.0");

        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = "/web/index.html";
        using var responseStream = new MemoryStream();
        context.Response.Body = responseStream;

        await middleware.InvokeAsync(context);

        responseStream.Seek(0, SeekOrigin.Begin);
        var html = await new StreamReader(responseStream, Encoding.UTF8).ReadToEndAsync();

        Assert.Contains("<script defer src=\"/SingleShare/Web/client.js?v=1.0.0.0\"></script></body>", html);
        Assert.False(context.Response.Headers.ContainsKey("Content-Encoding"));
    }

    [Fact]
    public async Task InjectionMiddleware_SkipsWhenDisabledOrNonIndexPath()
    {
        const string originalHtml = "<html><body>ok</body></html>";

        var disabledMiddleware = new WebClientInjectionMiddleware(
            async ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                ctx.Response.ContentType = "text/html";
                await ctx.Response.WriteAsync(originalHtml);
            },
            shouldInject: () => false,
            scriptVersion: "1.0.0.0");

        var ctx1 = new DefaultHttpContext();
        ctx1.Request.Method = HttpMethods.Get;
        ctx1.Request.Path = "/web/index.html";
        using var body1 = new MemoryStream();
        ctx1.Response.Body = body1;

        await disabledMiddleware.InvokeAsync(ctx1);
        body1.Seek(0, SeekOrigin.Begin);
        Assert.Equal(originalHtml, await new StreamReader(body1).ReadToEndAsync());

        var enabledMiddleware = new WebClientInjectionMiddleware(
            async ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                ctx.Response.ContentType = "text/html";
                await ctx.Response.WriteAsync(originalHtml);
            },
            shouldInject: () => true,
            scriptVersion: "1.0.0.0");

        var ctx2 = new DefaultHttpContext();
        ctx2.Request.Method = HttpMethods.Get;
        ctx2.Request.Path = "/SingleShare/Watch/abc123";
        using var body2 = new MemoryStream();
        ctx2.Response.Body = body2;

        await enabledMiddleware.InvokeAsync(ctx2);
        body2.Seek(0, SeekOrigin.Begin);
        Assert.Equal(originalHtml, await new StreamReader(body2).ReadToEndAsync());
    }

    [Fact]
    public void ClientJs_IsEmbeddedResourceWithExpectedEndpoints()
    {
        var assembly = typeof(SharePermissionEvaluator).Assembly;
        const string resourceName = "Jellyfin.Plugin.SingleShare.Web.client.js";
        using var stream = assembly.GetManifestResourceStream(resourceName);
        Assert.NotNull(stream);

        using var reader = new StreamReader(stream, Encoding.UTF8);
        var js = reader.ReadToEnd();

        Assert.Contains("SingleShare/Api/Permissions", js);
        Assert.Contains("SingleShare/Api/Users/", js);
        Assert.Contains("SingleShare/Api/NowPlaying", js);
        Assert.Contains("SingleShare/Api/Shares", js);
        Assert.Contains("Allow Single Session Share links", js);
        Assert.Contains(".videoOsdBottom", js);
        Assert.Contains(".cardOverlayButton-br", js);
    }

    [Fact]
    public void PlayerHtml_HandlesJellyfinPascalCaseJsonAndVideoErrors()
    {
        var assembly = typeof(SharePermissionEvaluator).Assembly;
        const string resourceName = "Jellyfin.Plugin.SingleShare.Web.player.html";
        using var stream = assembly.GetManifestResourceStream(resourceName);
        Assert.NotNull(stream);

        using var reader = new StreamReader(stream, Encoding.UTF8);
        var html = reader.ReadToEnd();

        Assert.Contains("'Items'", html);
        Assert.Contains("'StreamUrl'", html);
        Assert.Contains("'EffectiveExpiresAtUtc'", html);
        Assert.Contains("MEDIA_ERR_SRC_NOT_SUPPORTED", html);
        Assert.DoesNotContain("crossorigin=\"use-credentials\"", html);
    }
}
