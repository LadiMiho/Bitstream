using Bitstream.Domain.Enums;

namespace Bitstream.Application.Configuration;

/// <summary>
/// Argon2id cost parameters (TR-SEC-02).
/// <para>
/// Defaults follow the OWASP Password Storage Cheat Sheet's Argon2id baseline (memory 19 MiB,
/// 2 iterations, 1 degree of parallelism) — the minimum OWASP still calls adequate, not a
/// generous margin above it. Configurable so an environment with headroom can raise it without
/// a release (TR-ARC-06); the validator refuses to go below the OWASP floor, because a
/// configuration change is exactly the kind of accidental weakening TR-SEC-02 exists to prevent.
/// </para>
/// </summary>
public sealed class Argon2Options
{
    /// <summary>Memory in KiB. OWASP floor: 19456 (19 MiB).</summary>
    public int MemorySizeKb { get; set; } = 19456;

    /// <summary>OWASP floor: 2.</summary>
    public int Iterations { get; set; } = 2;

    /// <summary>OWASP floor: 1.</summary>
    public int Parallelism { get; set; } = 1;
}

/// <summary>
/// Password policy, TR-SEC-03 as tightened by the security team's requirements: minimum 14
/// characters, all four character classes,
/// rejection against a common-password list, no reuse of the last 5 passwords.
/// </summary>
public sealed class PasswordPolicyOptions
{
    public const string SectionName = "Security:PasswordPolicy";

    /// <summary>Floor: 14 (security requirement; TR-SEC-03 asked for 12).</summary>
    public int MinLength { get; set; } = 14;

    /// <summary>Counted from: lowercase, uppercase, digit, symbol. Required: all 4 (mandatory complexity).</summary>
    public int MinCharacterClasses { get; set; } = 4;

    /// <summary>TR-SEC-03 floor: 5.</summary>
    public int PasswordHistoryCount { get; set; } = 5;

    /// <summary>
    /// Denied passwords beyond the built-in baseline list (<see cref="Services.Identity.CommonPasswordList.Default"/>).
    /// The baseline is a curated top list, not an exhaustive breach corpus — extend it here with
    /// an organisation-specific blocklist before go-live if a larger corpus is required.
    /// </summary>
    public IList<string> AdditionalDeniedPasswords { get; set; } = [];

    public Argon2Options Argon2 { get; set; } = new();
}

/// <summary>
/// Two-factor authentication, TR-SEC-04 / TR-SEC-05. Enforced for every user at every login via
/// ASP.NET Core Identity's own token providers (<c>UserManager.SetTwoFactorEnabledAsync</c> /
/// <c>SignInManager.TwoFactorAuthenticatorSignInAsync</c> / <c>TwoFactorSignInAsync</c>) — code
/// length, validity window and per-code attempt handling are Identity's own, no longer
/// independently configurable here. Only which channel is active stays a per-environment choice
/// (the production choice is TRD 11.4 open item 13).
/// </summary>
public sealed class TwoFactorOptions
{
    public const string SectionName = "Security:TwoFactor";

    /// <summary>Configured second-factor channel. Default Totp: it needs no delivery channel, so it works before open item 13 is answered.</summary>
    public TwoFactorChannel Channel { get; set; } = TwoFactorChannel.Totp;
}

/// <summary>
/// Session lifetime, TR-SEC-07 as tightened by the security team's requirements, applied to
/// ASP.NET Core Identity's own authentication cookie (<c>Bitstream.Web/Program.cs</c>'s
/// <c>ConfigureApplicationCookie</c>). <see cref="IdleTimeout"/> is the cookie's sliding expiry;
/// on top of it an <c>OnValidatePrincipal</c> check measures inactivity from the user's last own
/// request (background list and notification refreshes do not count), applies the shorter
/// <see cref="AdministratorIdleTimeout"/> to administrators, and enforces
/// <see cref="AbsoluteTimeout"/> from the moment of sign-in.
/// </summary>
public sealed class SessionOptions
{
    public const string SectionName = "Security:Session";

    /// <summary>Role whose sessions get <see cref="AdministratorIdleTimeout"/>.</summary>
    public const string AdministratorRoleName = "Administrator";

    /// <summary>Operator sessions (every role but Administrator): at most 30 minutes.</summary>
    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>Administrator sessions: at most 15 minutes.</summary>
    public TimeSpan AdministratorIdleTimeout { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>At most 8 hours from sign-in, whatever the activity; the user then signs in again.</summary>
    public TimeSpan AbsoluteTimeout { get; set; } = TimeSpan.FromHours(8);

    /// <summary>The idle timeout for a user of the given role.</summary>
    public TimeSpan IdleTimeoutFor(string? roleName) =>
        string.Equals(roleName, AdministratorRoleName, StringComparison.Ordinal) ? AdministratorIdleTimeout : IdleTimeout;

    /// <summary>Name of the authentication cookie.</summary>
    public string CookieName { get; set; } = "bitstream_session";
}

/// <summary>Account lockout, TR-SEC-06.</summary>
public sealed class LockoutOptions
{
    public const string SectionName = "Security:Lockout";

    /// <summary>TR-SEC-06: 5 consecutive failed attempts.</summary>
    public int MaxFailedAttempts { get; set; } = 5;
}
