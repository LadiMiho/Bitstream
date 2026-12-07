using System.Net;
using Bitstream.Application.Abstractions.Time;
using Bitstream.Infrastructure.Persistence;
using Bitstream.Web;
using Bitstream.Web.Security;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Bitstream.Api.Tests.Identity;

/// <summary>
/// Session limits through the real HTTP pipeline (Program.cs's ConfigureApplicationCookie):
/// 15 minutes idle for administrators, 30 minutes for every other role, measured from the
/// user's last own request (background refreshes do not count), and 8 hours from sign-in at
/// most. The application clock is moved forward; the cookie's own 30-minute expiry runs on real
/// time and so never interferes.
/// </summary>
public sealed class SessionTimeoutTests
{
    private static readonly Uri Me = new("/Auth/Me", UriKind.Relative);

    [Fact]
    public async Task An_administrator_session_ends_after_15_minutes_without_activity()
    {
        await using var session = await SignedInSessionAsync("Administrator", "idle-admin@example.com");

        Assert.Equal(HttpStatusCode.OK, await session.GetAfterAsync(TimeSpan.FromMinutes(14)));
        Assert.Equal(HttpStatusCode.OK, await session.GetAfterAsync(TimeSpan.FromMinutes(14)));
        Assert.Equal(HttpStatusCode.Unauthorized, await session.GetAfterAsync(TimeSpan.FromMinutes(16)));
    }

    [Fact]
    public async Task An_operator_session_survives_20_idle_minutes_but_ends_after_30()
    {
        await using var session = await SignedInSessionAsync("IspUser", "idle-operator@example.com");

        Assert.Equal(HttpStatusCode.OK, await session.GetAfterAsync(TimeSpan.FromMinutes(20)));
        Assert.Equal(HttpStatusCode.Unauthorized, await session.GetAfterAsync(TimeSpan.FromMinutes(31)));
    }

    [Fact]
    public async Task Background_refreshes_are_served_but_do_not_keep_the_session_alive()
    {
        await using var session = await SignedInSessionAsync("IspUser", "background-operator@example.com");

        Assert.Equal(HttpStatusCode.OK, await session.GetAfterAsync(TimeSpan.FromMinutes(20), background: true));
        Assert.Equal(HttpStatusCode.Unauthorized, await session.GetAfterAsync(TimeSpan.FromMinutes(20)));
    }

    [Fact]
    public async Task A_session_ends_8_hours_after_sign_in_even_when_active()
    {
        await using var session = await SignedInSessionAsync("IspUser", "busy-operator@example.com");

        // Active every 29 minutes (7 h 44 min after sign-in), then once more 17 minutes later:
        // well within the idle timeout, but past 8 hours. Few requests on purpose, as /Auth sits
        // under the sign-in rate limit (20 per minute of real time).
        for (var i = 0; i < 16; i++)
        {
            Assert.Equal(HttpStatusCode.OK, await session.GetAfterAsync(TimeSpan.FromMinutes(29)));
        }

        Assert.Equal(HttpStatusCode.Unauthorized, await session.GetAfterAsync(TimeSpan.FromMinutes(17)));
    }

    private static async Task<Session> SignedInSessionAsync(string roleName, string email)
    {
        var clock = new FakeClock();
        var parent = new IdentityApiFactory();
        var factory = parent.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IClock>();
            services.AddSingleton<IClock>(clock);
        }));

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BitstreamDbContext>();
            var role = await IdentitySeeder.AddRoleAsync(db, roleName);
            long? ispId = null;

            if (roleName == "IspUser")
            {
                ispId = (await IdentitySeeder.AddIspAsync(db, "Alpha", "L00000099")).IspId;
            }

            await IdentitySeeder.AddUserAsync(db, role, ispId, email);
        }

        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await IdentitySeeder.AuthenticateAsync(client, factory.Services, email);

        return new Session(parent, factory, client, clock);
    }

    private sealed class Session(
        IdentityApiFactory parent,
        WebApplicationFactory<WebHostEntryPoint> factory,
        HttpClient client,
        FakeClock clock) : IAsyncDisposable
    {
        public async Task<HttpStatusCode> GetAfterAsync(TimeSpan wait, bool background = false)
        {
            clock.UtcNow += wait;

            using var request = new HttpRequestMessage(HttpMethod.Get, Me);
            if (background)
            {
                request.Headers.Add(SessionTimestamps.BackgroundHeader, "1");
            }

            using var response = await client.SendAsync(request);
            return response.StatusCode;
        }

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            await factory.DisposeAsync();
            await parent.DisposeAsync();
        }
    }
}
