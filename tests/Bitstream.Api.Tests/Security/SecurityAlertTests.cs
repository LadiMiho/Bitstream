using System.Net;
using System.Net.Http.Json;
using Bitstream.Api.Tests.Identity;
using Bitstream.Application.Services.Security;
using Bitstream.Domain.Entities;
using Bitstream.Infrastructure.Persistence;
using Bitstream.Web.Contracts;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Bitstream.Api.Tests.Security;

/// <summary>
/// Security alerting through the real services and an in-memory database: the rules of
/// <see cref="SecurityAlertOptions"/> with their default thresholds, who is alerted and how,
/// the cooldown, and the recording of requests refused by the rate limiter.
/// </summary>
public sealed class SecurityAlertTests
{
    private const string AdminEmail = "alert-admin@example.com";
    private const string SecondAdminEmail = "alert-admin-2@example.com";
    private const string LockedAdminEmail = "alert-admin-locked@example.com";
    private const string IspUserEmail = "alert-isp@example.com";

    private sealed record Seeded(long AdminId, long SecondAdminId, long LockedAdminId, long IspUserId);

    private static async Task<Seeded> SeedUsersAsync(IdentityApiFactory factory)
    {
        await using var scope = factory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BitstreamDbContext>();

        var adminRole = await IdentitySeeder.AddRoleAsync(db, "Administrator", "audit.read");
        var ispRole = await IdentitySeeder.AddRoleAsync(db, "IspUser", "activation.read.own");
        var isp = await IdentitySeeder.AddIspAsync(db, "Alpha", "L00000777");

        var admin = await IdentitySeeder.AddUserAsync(db, adminRole, ispId: null, AdminEmail);
        var second = await IdentitySeeder.AddUserAsync(db, adminRole, ispId: null, SecondAdminEmail);
        var locked = await IdentitySeeder.AddUserAsync(db, adminRole, ispId: null, LockedAdminEmail, lockoutEnd: DateTimeOffset.UtcNow.AddYears(100));
        var ispUser = await IdentitySeeder.AddUserAsync(db, ispRole, isp.IspId, IspUserEmail);

        return new Seeded(admin.Id, second.Id, locked.Id, ispUser.Id);
    }

    private static async Task AddAuditAsync(
        IdentityApiFactory factory, int count, string actionCode, Func<int, (long? ActorUserId, string? Ip, string? EntityId)> who, TimeSpan age = default)
    {
        await using var scope = factory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BitstreamDbContext>();

        for (var i = 0; i < count; i++)
        {
            var (actorUserId, ip, entityId) = who(i);
            db.AuditLog.Add(new AuditLog
            {
                Timestamp = DateTimeOffset.UtcNow - age,
                ActorUserId = actorUserId,
                ActorIp = ip,
                ActionCode = actionCode,
                EntityType = "User",
                EntityId = entityId,
                CorrelationId = "test"
            });
        }

        await db.SaveChangesAsync();
    }

    private static async Task<int> RunAsync(IdentityApiFactory factory)
    {
        await using var scope = factory.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ISecurityAlertService>().RunAsync();
    }

    private static List<AuditLog> Alerts(IdentityApiFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        return [.. scope.ServiceProvider.GetRequiredService<BitstreamDbContext>().AuditLog
            .Where(a => a.ActionCode.StartsWith(SecurityAlertService.AlertActionPrefix)).OrderBy(a => a.AuditId)];
    }

    [Fact]
    public async Task Twenty_failed_sign_ins_alert_every_active_administrator_once_in_the_bell_and_by_email()
    {
        await using var factory = new IdentityApiFactory();
        var seeded = await SeedUsersAsync(factory);
        await AddAuditAsync(factory, 20, "Security.Login.Failed", i => (null, "10.0.0.1", "user" + (i % 2)));

        Assert.Equal(1, await RunAsync(factory));

        var alert = Assert.Single(Alerts(factory));
        Assert.Equal("Security.Alert.FailedSignIns", alert.ActionCode);
        Assert.Equal(SecurityAlertService.AlertEntityType, alert.EntityType);
        Assert.Equal("All", alert.EntityId);
        Assert.Null(alert.ActorUserId);
        Assert.Contains("\"count\":20", alert.NewValue, StringComparison.Ordinal);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BitstreamDbContext>();

            var bell = db.UserNotifications.Where(n => n.EntityType == SecurityAlertService.AlertEntityType).ToList();
            Assert.Equal([seeded.AdminId, seeded.SecondAdminId], bell.Select(n => n.UserId).Order());
            Assert.All(bell, n =>
            {
                Assert.Equal("FailedSignIns", n.Status);
                Assert.Equal(alert.AuditId.ToString(System.Globalization.CultureInfo.InvariantCulture), n.EntityPublicId);
                Assert.Contains("20 failed sign-ins", n.Detail, StringComparison.Ordinal);
            });

            var emails = db.Notifications.Where(n => n.RelatedEntityType == SecurityAlertService.AlertEntityType).ToList();
            Assert.Equal(new[] { AdminEmail, SecondAdminEmail }.Order(), emails.Select(e => e.Recipients).Order());
            Assert.All(emails, e =>
            {
                Assert.Equal("Security alert: Many failed sign-ins", e.Subject);
                Assert.Contains("20 failed sign-ins", e.BodyRendered, StringComparison.Ordinal);
                Assert.Equal(alert.AuditId, e.RelatedEntityId);
            });
        }

        // Within the cooldown the same situation raises nothing new.
        await AddAuditAsync(factory, 5, "Security.Login.Failed", _ => (null, "10.0.0.1", "user0"));
        Assert.Equal(0, await RunAsync(factory));
        Assert.Single(Alerts(factory));
    }

    [Fact]
    public async Task Below_the_threshold_or_outside_the_window_nothing_is_raised()
    {
        await using var factory = new IdentityApiFactory();
        await SeedUsersAsync(factory);
        await AddAuditAsync(factory, 19, "Security.Login.Failed", i => (null, "10.0.0." + i, "user0"));
        await AddAuditAsync(factory, 30, "Security.Login.Failed", i => (null, "10.0.1." + i, "user0"), age: TimeSpan.FromMinutes(11));

        Assert.Equal(0, await RunAsync(factory));
        Assert.Empty(Alerts(factory));
    }

    [Fact]
    public async Task Failed_sign_ins_on_five_accounts_from_one_address_are_password_spraying()
    {
        await using var factory = new IdentityApiFactory();
        await SeedUsersAsync(factory);
        await AddAuditAsync(factory, 5, "Security.Login.Failed", i => (null, "203.0.113.9", "account" + i));
        await AddAuditAsync(factory, 8, "Security.Login.Failed", _ => (null, "203.0.113.10", "same-account"));

        Assert.Equal(1, await RunAsync(factory));

        var alert = Assert.Single(Alerts(factory));
        Assert.Equal("Security.Alert.FailedSignInAccountsPerIp", alert.ActionCode);
        Assert.Equal("Client:203.0.113.9", alert.EntityId);
        Assert.Contains("5 different accounts from IP address 203.0.113.9", alert.NewValue, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Per_user_rules_name_the_user_and_count_each_user_separately()
    {
        await using var factory = new IdentityApiFactory();
        var seeded = await SeedUsersAsync(factory);
        await AddAuditAsync(factory, 3, "Security.AccessDenied.CrossIsp", _ => (seeded.IspUserId, "10.0.0.5", "99"));
        await AddAuditAsync(factory, 2, "Security.AccessDenied.CrossIsp", _ => (seeded.SecondAdminId, "10.0.0.6", "98"));
        await AddAuditAsync(factory, 200, "ActivationRequest.Viewed", _ => (seeded.SecondAdminId, "10.0.0.6", "7"));
        await AddAuditAsync(factory, 10, "ActivationRequest.Exported", _ => (seeded.AdminId, "10.0.0.7", null));

        Assert.Equal(3, await RunAsync(factory));

        var alerts = Alerts(factory).ToDictionary(a => a.ActionCode);
        Assert.Equal($"User:{seeded.IspUserId}", alerts["Security.Alert.CrossIspAttempts"].EntityId);
        Assert.Contains(IspUserEmail, alerts["Security.Alert.CrossIspAttempts"].NewValue, StringComparison.Ordinal);
        Assert.Equal($"User:{seeded.SecondAdminId}", alerts["Security.Alert.RecordViews"].EntityId);
        Assert.Contains("opened 200 records in the last 1 hour", alerts["Security.Alert.RecordViews"].NewValue, StringComparison.Ordinal);
        Assert.Equal($"User:{seeded.AdminId}", alerts["Security.Alert.Exports"].EntityId);
        Assert.Contains("10 times in the last 1 day", alerts["Security.Alert.Exports"].NewValue, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Lockouts_count_across_accounts()
    {
        await using var factory = new IdentityApiFactory();
        await SeedUsersAsync(factory);
        await AddAuditAsync(factory, 3, "Security.Account.AutoLocked", i => (null, "10.0.0." + i, i.ToString(System.Globalization.CultureInfo.InvariantCulture)));

        Assert.Equal(1, await RunAsync(factory));
        Assert.Equal("Security.Alert.Lockouts", Assert.Single(Alerts(factory)).ActionCode);
    }

    [Fact]
    public async Task A_disabled_rule_or_disabled_alerting_raises_nothing()
    {
        await using var factory = new IdentityApiFactory();
        await SeedUsersAsync(factory);
        await AddAuditAsync(factory, 25, "Security.Login.Failed", _ => (null, "10.0.0.1", "user0"));

        using (var scope = factory.Services.CreateScope())
        {
            var options = scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<SecurityAlertOptions>>().CurrentValue;
            options.FailedSignIns.Enabled = false;
            Assert.Equal(0, await scope.ServiceProvider.GetRequiredService<ISecurityAlertService>().RunAsync());

            options.FailedSignIns.Enabled = true;
            options.Enabled = false;
            Assert.Equal(0, await scope.ServiceProvider.GetRequiredService<ISecurityAlertService>().RunAsync());
            options.Enabled = true;
        }

        Assert.Empty(Alerts(factory));
    }

    [Fact]
    public async Task The_bell_shows_the_alert_and_opens_its_audit_entry()
    {
        await using var factory = new IdentityApiFactory();
        await SeedUsersAsync(factory);
        await AddAuditAsync(factory, 3, "Security.Account.AutoLocked", i => (null, "10.0.0.1", i.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        await RunAsync(factory);
        var alert = Assert.Single(Alerts(factory));

        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await IdentitySeeder.AuthenticateAsync(client, factory.Services, AdminEmail);

        var summary = await client.GetFromJsonAsync<NotificationSummaryResponse>(new Uri("/Notifications/Summary", UriKind.Relative));
        var item = Assert.Single(summary!.Items);
        Assert.Equal("Security alert", item.Title);
        Assert.Equal("Several accounts locked", item.Message);
        Assert.Contains("3 accounts were locked", item.Detail, StringComparison.Ordinal);

        using var open = await client.GetAsync(new Uri(item.Url, UriKind.Relative));
        Assert.Equal(HttpStatusCode.Redirect, open.StatusCode);
        Assert.Equal($"/AccessManagement/AuditLog?open={alert.AuditId}", open.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Requests_refused_by_the_rate_limiter_are_recorded_at_most_once_a_minute()
    {
        await using var factory = new IdentityApiFactory();
        await SeedUsersAsync(factory);
        using var client = factory.CreateClient();

        var refused = 0;
        for (var i = 0; i < 25; i++)
        {
            using var response = await client.PostAsJsonAsync(new Uri("/Auth/Login", UriKind.Relative), new LoginRequest("nobody@example.com", "wrong"));
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                refused++;
            }
        }

        Assert.True(refused > 0);

        using var scope = factory.Services.CreateScope();
        var recorded = scope.ServiceProvider.GetRequiredService<BitstreamDbContext>().AuditLog
            .Where(a => a.ActionCode == SecurityAlertService.RateLimitedAction).ToList();

        // Once per minute: twice only if the loop happened to cross a minute boundary.
        Assert.InRange(recorded.Count, 1, 2);
        Assert.All(recorded, entry => Assert.Equal("Client", entry.EntityType));
    }
}

public sealed class SecurityAlertOptionsValidatorTests
{
    private readonly SecurityAlertOptionsValidator _validator = new();

    [Fact]
    public void Accepts_the_defaults()
    {
        var options = new SecurityAlertOptions();

        Assert.True(_validator.Validate(null, options).Succeeded);
        Assert.Equal(20, options.FailedSignIns.Threshold);
        Assert.Equal(3, options.Lockouts.Threshold);
        Assert.Equal(3, options.CrossIspAttempts.Threshold);
        Assert.Equal(200, options.RecordViews.Threshold);
        Assert.Equal(TimeSpan.FromHours(1), options.RecordViews.Window);
        Assert.Equal(10, options.Exports.Threshold);
        Assert.Equal(TimeSpan.FromDays(1), options.Exports.Window);
    }

    [Fact]
    public void Rejects_a_threshold_below_1_and_a_window_outside_1_minute_to_7_days()
    {
        var options = new SecurityAlertOptions();
        options.Lockouts.Threshold = 0;
        options.Exports.Window = TimeSpan.FromDays(8);
        options.RecordViews.Window = TimeSpan.FromSeconds(30);

        var result = _validator.Validate(null, options);

        Assert.True(result.Failed);
        Assert.Contains(result.Failures!, f => f.Contains("Lockouts:Threshold", StringComparison.Ordinal));
        Assert.Contains(result.Failures!, f => f.Contains("Exports:Window", StringComparison.Ordinal));
        Assert.Contains(result.Failures!, f => f.Contains("RecordViews:Window", StringComparison.Ordinal));
    }

    [Fact]
    public void Rejects_a_check_interval_outside_10_seconds_to_1_hour()
    {
        Assert.True(_validator.Validate(null, new SecurityAlertOptions { CheckInterval = TimeSpan.FromSeconds(5) }).Failed);
        Assert.True(_validator.Validate(null, new SecurityAlertOptions { CheckInterval = TimeSpan.FromHours(2) }).Failed);
    }

    [Theory]
    [InlineData(10, "10 minutes")]
    [InlineData(60, "1 hour")]
    [InlineData(90, "90 minutes")]
    [InlineData(1440, "1 day")]
    public void Describes_windows_in_words(int minutes, string expected) =>
        Assert.Equal(expected, SecurityAlertService.Describe(TimeSpan.FromMinutes(minutes)));
}
