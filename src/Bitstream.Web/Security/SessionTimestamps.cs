using System.Globalization;
using Microsoft.AspNetCore.Authentication;

namespace Bitstream.Web.Security;

/// <summary>
/// The two moments the session limits are measured from, kept in the authentication cookie's
/// own (encrypted, tamper-proof) properties: when the user signed in (absolute timeout) and when
/// they last made a request of their own (idle timeout). See <c>Program.cs</c>'s
/// <c>ConfigureApplicationCookie</c>.
/// </summary>
public static class SessionTimestamps
{
    public const string SignedInAtKey = "bitstream.signed_in_at";

    public const string LastActivityAtKey = "bitstream.last_activity_at";

    /// <summary>
    /// Sent by the page scripts on automatic refreshes the user did not ask for (grid
    /// auto-refresh, notification bell polling). Such a request is served normally but does not
    /// reset the idle timeout. A client that sends it without reason only shortens its own session.
    /// </summary>
    public const string BackgroundHeader = "X-Bitstream-Background";

    public static DateTimeOffset? Read(AuthenticationProperties properties, string key)
    {
        ArgumentNullException.ThrowIfNull(properties);

        return properties.Items.TryGetValue(key, out var value) &&
            DateTimeOffset.TryParseExact(value, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
                ? parsed
                : null;
    }

    public static void Write(AuthenticationProperties properties, string key, DateTimeOffset value)
    {
        ArgumentNullException.ThrowIfNull(properties);

        properties.Items[key] = value.ToString("O", CultureInfo.InvariantCulture);
    }

    public static bool IsBackgroundRequest(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        return request.Headers.TryGetValue(BackgroundHeader, out var value) && value == "1";
    }
}
