using Bitstream.Application.Configuration;
using Bitstream.Domain.Enums;
using Xunit;

namespace Bitstream.Api.Tests.Identity;

/// <summary>
/// TR-SEC-02 to TR-SEC-07 are stated as fixed floors or ceilings, not defaults a deployment can
/// trade away for convenience. Each validator rejects a configuration that would weaken the
/// requirement it backs, mirroring the existing TicketClosureOptionsValidatorTests pattern.
/// </summary>
public sealed class PasswordPolicyOptionsValidatorTests
{
    private readonly PasswordPolicyOptionsValidator _validator = new();

    [Fact]
    public void Accepts_the_TRD_floor_values()
    {
        Assert.True(_validator.Validate(null, new PasswordPolicyOptions()).Succeeded);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(12)]
    [InlineData(13)]
    public void Rejects_a_minimum_length_below_14(int minLength)
    {
        var result = _validator.Validate(null, new PasswordPolicyOptions { MinLength = minLength });

        Assert.True(result.Failed);
        Assert.Contains(result.Failures!, f => f.Contains("at least 14", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void Rejects_fewer_than_4_required_character_classes(int classes)
    {
        var result = _validator.Validate(null, new PasswordPolicyOptions { MinCharacterClasses = classes });

        Assert.True(result.Failed);
    }

    [Fact]
    public void Accepts_the_default_policy_of_14_characters_and_4_classes()
    {
        var options = new PasswordPolicyOptions();

        Assert.Equal(14, options.MinLength);
        Assert.Equal(4, options.MinCharacterClasses);
        Assert.True(_validator.Validate(null, options).Succeeded);
    }

    [Fact]
    public void Rejects_a_password_history_count_below_5()
    {
        var result = _validator.Validate(null, new PasswordPolicyOptions { PasswordHistoryCount = 3 });

        Assert.True(result.Failed);
    }

    [Fact]
    public void Rejects_Argon2_parameters_below_the_OWASP_floor()
    {
        Assert.True(_validator.Validate(null, new PasswordPolicyOptions
        {
            Argon2 = new Argon2Options { MemorySizeKb = 8192, Iterations = 2, Parallelism = 1 }
        }).Failed);

        Assert.True(_validator.Validate(null, new PasswordPolicyOptions
        {
            Argon2 = new Argon2Options { MemorySizeKb = 19456, Iterations = 1, Parallelism = 1 }
        }).Failed);
    }
}

public sealed class TwoFactorOptionsValidatorTests
{
    private readonly TwoFactorOptionsValidator _validator = new();

    [Fact]
    public void Accepts_the_TRD_default_values()
    {
        // Code length/validity/attempt-budget are ASP.NET Core Identity's own token providers'
        // concern now (TR-SEC-04/05) — nothing left here to bound beyond the channel itself.
        Assert.True(_validator.Validate(null, new TwoFactorOptions()).Succeeded);
    }

    [Fact]
    public void Accepts_every_configured_channel()
    {
        Assert.True(_validator.Validate(null, new TwoFactorOptions { Channel = TwoFactorChannel.Totp }).Succeeded);
        Assert.True(_validator.Validate(null, new TwoFactorOptions { Channel = TwoFactorChannel.EmailOtp }).Succeeded);
    }
}

public sealed class SessionOptionsValidatorTests
{
    private readonly SessionOptionsValidator _validator = new();

    [Fact]
    public void Accepts_the_default_values()
    {
        var options = new SessionOptions();

        Assert.Equal(TimeSpan.FromMinutes(30), options.IdleTimeout);
        Assert.Equal(TimeSpan.FromMinutes(15), options.AdministratorIdleTimeout);
        Assert.Equal(TimeSpan.FromHours(8), options.AbsoluteTimeout);
        Assert.True(_validator.Validate(null, options).Succeeded);
    }

    [Fact]
    public void Gives_administrators_the_shorter_idle_timeout()
    {
        var options = new SessionOptions();

        Assert.Equal(TimeSpan.FromMinutes(15), options.IdleTimeoutFor("Administrator"));
        Assert.Equal(TimeSpan.FromMinutes(30), options.IdleTimeoutFor("ServiceDesk"));
        Assert.Equal(TimeSpan.FromMinutes(30), options.IdleTimeoutFor(null));
    }

    [Fact]
    public void Rejects_an_operator_idle_timeout_above_30_minutes()
    {
        Assert.True(_validator.Validate(null, new SessionOptions { IdleTimeout = TimeSpan.FromMinutes(31) }).Failed);
    }

    [Fact]
    public void Rejects_an_administrator_idle_timeout_above_15_minutes()
    {
        Assert.True(_validator.Validate(null, new SessionOptions { AdministratorIdleTimeout = TimeSpan.FromMinutes(16) }).Failed);
    }

    [Fact]
    public void Rejects_an_absolute_timeout_above_8_hours()
    {
        Assert.True(_validator.Validate(null, new SessionOptions { AbsoluteTimeout = TimeSpan.FromHours(12) }).Failed);
    }

    [Fact]
    public void Rejects_an_idle_timeout_longer_than_the_absolute_timeout()
    {
        // TR-SEC-07 expires a session at whichever limit is reached first; an idle timeout
        // longer than the absolute one would never apply.
        var result = _validator.Validate(null, new SessionOptions
        {
            IdleTimeout = TimeSpan.FromMinutes(20),
            AbsoluteTimeout = TimeSpan.FromMinutes(10)
        });

        Assert.True(result.Failed);
    }

    [Fact]
    public void Rejects_an_empty_cookie_name()
    {
        Assert.True(_validator.Validate(null, new SessionOptions { CookieName = "" }).Failed);
    }
}

public sealed class LockoutOptionsValidatorTests
{
    private readonly LockoutOptionsValidator _validator = new();

    [Fact]
    public void Accepts_the_TRD_default_of_5()
    {
        Assert.True(_validator.Validate(null, new LockoutOptions()).Succeeded);
    }

    [Fact]
    public void Rejects_a_non_positive_threshold()
    {
        Assert.True(_validator.Validate(null, new LockoutOptions { MaxFailedAttempts = 0 }).Failed);
    }
}
