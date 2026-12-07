using System.Net;
using Bitstream.Hosting.Configuration;
using Bitstream.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Bitstream.Api.Tests.Identity;

/// <summary>Empty-grid placeholders, the IIS setting that lets edits (PUT/PATCH) through, and the request size limit.</summary>
public sealed class EmptyStateAndIisTests
{
    private static async Task<HttpClient> SignedInAdminAsync(IdentityApiFactory factory)
    {
        const string email = "empty-admin@example.com";

        await using (var scope = factory.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BitstreamDbContext>();
            var role = await IdentitySeeder.AddRoleAsync(db, "Administrator", "activation.read.all", "activation.create", "catalogue.manage");
            await IdentitySeeder.AddUserAsync(db, role, ispId: null, email);
        }

        var client = factory.CreateClient();
        await IdentitySeeder.AuthenticateAsync(client, factory.Services, email);
        return client;
    }

    [Fact]
    public async Task An_empty_catalogue_shows_placeholders_with_an_add_button()
    {
        await using var factory = new IdentityApiFactory();
        using var client = await SignedInAdminAsync(factory);

        var html = await client.GetStringAsync(new Uri("/ActivationRequests/Catalogue", UriKind.Relative));

        Assert.Contains("No packages yet", html, StringComparison.Ordinal);
        Assert.Contains("No contract durations yet", html, StringComparison.Ordinal);
        Assert.Contains("class=\"empty-state\"", html, StringComparison.Ordinal);
        Assert.Contains("data-catalogue-action=\"add\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_activation_grid_has_both_empty_state_variants()
    {
        await using var factory = new IdentityApiFactory();
        using var client = await SignedInAdminAsync(factory);

        var html = await client.GetStringAsync(new Uri("/ActivationRequests", UriKind.Relative));

        Assert.Contains("id=\"activation-empty-none\"", html, StringComparison.Ordinal);
        Assert.Contains("No activation requests yet", html, StringComparison.Ordinal);
        Assert.Contains("id=\"activation-empty-filtered\"", html, StringComparison.Ordinal);
        Assert.Contains("Clear search and filters", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_activation_grid_shows_when_it_was_last_refreshed()
    {
        await using var factory = new IdentityApiFactory();
        using var client = await SignedInAdminAsync(factory);

        var html = await client.GetStringAsync(new Uri("/ActivationRequests", UriKind.Relative));

        Assert.Contains("id=\"activation-refresh-status\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"activation-refresh-button\"", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Bitstream.Web")]
    [InlineData("Bitstream.Api")]
    public void IIS_WebDAV_is_removed_so_edits_are_not_answered_405(string project)
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Bitstream.sln")))
        {
            root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("Repository root not found.");
        }

        var webConfig = File.ReadAllText(Path.Combine(root, "src", project, "web.config"));

        Assert.Contains("<remove name=\"WebDAVModule\" />", webConfig, StringComparison.Ordinal);
        Assert.Contains("<remove name=\"WebDAV\" />", webConfig, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Bitstream.Web")]
    [InlineData("Bitstream.Api")]
    public void IIS_refuses_request_bodies_over_5_MB(string project)
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Bitstream.sln")))
        {
            root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("Repository root not found.");
        }

        var webConfig = File.ReadAllText(Path.Combine(root, "src", project, "web.config"));

        Assert.Equal(5_242_880, RequestLimits.MaxRequestBodyBytes);
        Assert.Contains(
            $"<requestLimits maxAllowedContentLength=\"{RequestLimits.MaxRequestBodyBytes}\" />",
            webConfig,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_application_refuses_a_body_over_5_MB_with_413()
    {
        await using var factory = new IdentityApiFactory();
        using var client = factory.CreateClient();

        using var tooLarge = new ByteArrayContent(new byte[RequestLimits.MaxRequestBodyBytes + 1]);
        tooLarge.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        using var refused = await client.PostAsync(new Uri("/Auth/Login", UriKind.Relative), tooLarge);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, refused.StatusCode);

        // Just under the limit is let through to the endpoint, which then judges the content.
        using var justUnder = new ByteArrayContent(new byte[RequestLimits.MaxRequestBodyBytes - 1]);
        justUnder.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        using var accepted = await client.PostAsync(new Uri("/Auth/Login", UriKind.Relative), justUnder);

        Assert.NotEqual(HttpStatusCode.RequestEntityTooLarge, accepted.StatusCode);
    }
}
