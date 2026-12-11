using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CreatorFlow.Core.ExternalMcp;
using CreatorFlow.Core.Workspace;
using CreatorFlow.McpServer;
using Microsoft.AspNetCore.Http;

namespace CreatorFlow.Test.ExternalMcp;

public sealed class McpAuthMiddlewareTests
{
    private const string ValidToken = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

    [Theory]
    [InlineData(null, "missing_token")]
    [InlineData("wrong-token", "invalid_token")]
    public async Task InvokeAsync_MissingOrWrongToken_ReturnsSanitized401(string? token, string reason)
    {
        var store = CreateStore(Loopback());
        var nextCalled = false;
        var middleware = new McpAuthMiddleware(_ => { nextCalled = true; return Task.CompletedTask; }, store);
        var context = CreateContext(token);

        await middleware.InvokeAsync(context);

        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
        AssertError(context, "unauthorized", reason);
        Assert.Empty(context.Items);
    }

    [Fact]
    public async Task InvokeAsync_ValidToken_AddsPrincipalAndIpToContextItems()
    {
        var store = CreateStore(Loopback());
        var middleware = new McpAuthMiddleware(_ => Task.CompletedTask, store);
        var context = CreateContext(ValidToken);

        await middleware.InvokeAsync(context);

        var expectedHash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(ValidToken))).ToLowerInvariant();
        Assert.Equal(expectedHash, context.Items[McpAuthMiddleware.ClientIdHashKey]);
        Assert.Equal("127.0.0.1", context.Items[McpAuthMiddleware.ClientIpKey]);
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
    }

    [Fact]
    public async Task InvokeAsync_WrongHost_Returns403BeforeTokenValidation()
    {
        var store = CreateStore(Loopback());
        var nextCalled = false;
        var middleware = new McpAuthMiddleware(_ => { nextCalled = true; return Task.CompletedTask; }, store);
        var context = CreateContext(token: null);
        context.Request.Host = new HostString("evil.example");

        await middleware.InvokeAsync(context);

        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
        AssertError(context, "forbidden", "host_not_allowed");
    }

    [Fact]
    public async Task InvokeAsync_PrivateClientOutsideCidr_Returns403()
    {
        var settings = Loopback();
        settings.AllowPrivateNetwork = true;
        settings.AllowedHosts = ["127.0.0.1"];
        settings.AllowedClientCidrs = ["10.0.0.0/8"];
        settings.TlsCertificatePath = "unused.pfx";
        settings.TlsCertificatePassword = "unused";
        var store = CreateStore(settings);
        var middleware = new McpAuthMiddleware(_ => Task.CompletedTask, store);
        var context = CreateContext(ValidToken);
        context.Connection.RemoteIpAddress = IPAddress.Parse("192.168.1.20");

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
        AssertError(context, "forbidden", "client_not_allowed");
        Assert.Empty(context.Items);
    }

    [Fact]
    public async Task InvokeAsync_HealthSkipsTokenButNotNetworkGuards()
    {
        var store = CreateStore(Loopback());
        var nextCalled = false;
        var middleware = new McpAuthMiddleware(_ => { nextCalled = true; return Task.CompletedTask; }, store);
        var context = CreateContext(token: null);
        context.Request.Path = "/health";

        await middleware.InvokeAsync(context);

        Assert.True(nextCalled);
        Assert.Empty(context.Items);
    }

    [Theory]
    [InlineData(401, "unauthorized")]
    [InlineData(403, "forbidden")]
    [InlineData(404, "not_found")]
    [InlineData(409, "conflict")]
    [InlineData(422, "validation_error")]
    [InlineData(500, "internal_error")]
    public async Task ErrorHandler_WriteAsync_UsesSanitizedStatusContract(int statusCode, string error)
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();

        await McpErrorHandler.WriteAsync(context, statusCode);

        Assert.Equal(statusCode, context.Response.StatusCode);
        AssertError(context, error, error);
    }

    [Fact]
    public async Task ErrorHandler_Exception_DoesNotExposeRawExceptionOrSecrets()
    {
        const string secret = "raw-token-password-stack-material";
        var handler = new McpErrorHandler(_ => throw new InvalidOperationException(secret));
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();

        await handler.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status500InternalServerError, context.Response.StatusCode);
        AssertError(context, "internal_error", "internal_error");
        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        Assert.DoesNotContain(secret, body, StringComparison.Ordinal);
    }

    private static McpServerSettingsStore CreateStore(McpServerSettings settings) =>
        new(new AppSettings { McpServer = settings });

    private static McpServerSettings Loopback() => new()
    {
        Enabled = true,
        BindAddress = "127.0.0.1",
        Port = 8765,
        Token = ValidToken,
    };

    private static DefaultHttpContext CreateContext(string? token)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/mcp";
        context.Request.Host = new HostString("127.0.0.1", 8765);
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        if (token is not null) context.Request.Headers.Authorization = $"Bearer {token}";
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static void AssertError(HttpContext context, string error, string reason)
    {
        context.Response.Body.Position = 0;
        using var json = JsonDocument.Parse(context.Response.Body);
        Assert.Equal(error, json.RootElement.GetProperty("error").GetString());
        Assert.Equal(reason, json.RootElement.GetProperty("reason").GetString());
    }
}
