using Bitstream.Application;
using Bitstream.Application.Abstractions.Configuration;
using Bitstream.Application.Abstractions.Persistence;
using Bitstream.Application.Abstractions.Time;
using Bitstream.Application.Identity.Entities;
using Bitstream.Hosting.Configuration;
using Bitstream.Hosting.Endpoints;
using Bitstream.Hosting.Logging;
using Bitstream.Hosting.Middleware;
using Bitstream.Hosting.Security;
using Bitstream.Infrastructure.Integration;
using Bitstream.Infrastructure.Persistence;
using Bitstream.Web;
using Bitstream.Web.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

// The portal site: everything a person interacts with. MVC controllers + views for the screens,
// plus the JSON actions those screens' own scripts call — both served from this host, same
// origin, so the session cookie works with no CORS configuration.
//
// It deliberately does NOT expose the CRM-facing interface, and does NOT run the background
// jobs; both belong to Bitstream.Api. See AddBitstreamBackgroundJobs for why exactly one host
// may run them.
var builder = WebApplication.CreateBuilder(args);

// --- Configuration ---------------------------------------------------------------------
// TR-ARC-06: everything environment-specific is configuration. Environment variables are
// added last so that IIS application-pool settings override the shipped defaults without any
// file on the server being edited by hand (TR-ARC-08).
builder.Configuration.AddEnvironmentVariables(prefix: "BITSTREAM_");

// Plain-text log file per day (Logging:File), alongside the console: logs/bitstream-web-yyyyMMdd.log.
builder.AddBitstreamFileLogging("bitstream-web");

// Oversized requests are refused with 413 (5 MB; see RequestLimits).
builder.AddBitstreamRequestLimits();

// Refused requests are recorded for the security alerts, at most once a minute per user or address.
SecurityEventThrottle.AddBitstreamSecurityEventRecording(builder.Services);

// --- Composition root ------------------------------------------------------------------
builder.Services.AddBitstreamApplication(builder.Configuration);
builder.Services.AddBitstreamPersistence(builder.Configuration);
builder.Services.AddBitstreamIntegration(builder.Configuration);

// TR-SEC-28: adapters ask for a secret by name; this decides where names resolve on this host.
builder.Services.AddSingleton<ISecretResolver, ConfigurationSecretResolver>();

// --- Identity and access (TRD 4) --------------------------------------------------------
// TR-SEC-07: authentication is ASP.NET Core Identity's own cookie authentication
// (AddIdentity<User, Role>() in Bitstream.Infrastructure.Persistence.DependencyInjection wires
// SignInManager and the cookie scheme; this section only configures it). This is also what turns
// HttpCurrentUserContext's claims into the ambient identity every application service
// authorises against (TR-SEC-17 to TR-SEC-19) — BitstreamClaimsPrincipalFactory is what adds
// IspId/permission claims to the identity Identity itself builds.
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentUserContext, HttpCurrentUserContext>();
builder.Services.AddScoped<IUserClaimsPrincipalFactory<User>, BitstreamClaimsPrincipalFactory>();

// SessionOptions itself is bound/validated by AddBitstreamApplication above; read directly here
// too, since cookie configuration below runs at startup composition time, before DI resolves.
var sessionOptions = builder.Configuration.GetSection(Bitstream.Application.Configuration.SessionOptions.SectionName)
    .Get<Bitstream.Application.Configuration.SessionOptions>() ?? new Bitstream.Application.Configuration.SessionOptions();

// Test servers without an HTTPS binding only: session cookie not marked Secure, no HSTS.
const string AllowInsecureHttpKey = "Security:AllowInsecureHttp";

builder.Services.ConfigureApplicationCookie(options =>
{
    options.Cookie.Name = sessionOptions.CookieName;
    options.Cookie.HttpOnly = true;
    // TR-SEC-26: the portal is TLS-only, so the session cookie never travels in the clear.
    // Security:AllowInsecureHttp (test servers without an HTTPS binding only) relaxes this so
    // the browser keeps the cookie over plain http://; read here, when the options are built,
    // so the final configuration decides.
    options.Cookie.SecurePolicy = builder.Configuration.GetValue<bool>(AllowInsecureHttpKey)
        ? CookieSecurePolicy.SameAsRequest
        : CookieSecurePolicy.Always;
    // Same-origin, single-page frontend served by this same host — Strict is safe and is the
    // tightest setting available.
    options.Cookie.SameSite = SameSiteMode.Strict;

    // TR-SEC-07: idle timeout — the cookie slides forward on each request, exactly like the
    // custom UserSession.LastActivityAt design it replaces.
    options.ExpireTimeSpan = sessionOptions.IdleTimeout;
    options.SlidingExpiration = true;

    // JSON-returning actions rely on this override globally (see RequireJsonPermissionAttribute
    // and the plain [Authorize] usages in Controllers/*.cs) — without it, the default
    // RedirectToLogin/AccessDenied behaviour would turn a 401 into a 302 to a page instead.
    options.Events.OnRedirectToLogin = context =>
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return Task.CompletedTask;
    };
    options.Events.OnRedirectToAccessDenied = context =>
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    };

    // The moment of sign-in and of the user's last own request travel inside the (encrypted)
    // cookie. IssuedUtc cannot serve for either: the security-stamp check below renews the
    // cookie on every request, which moves IssuedUtc forward each time.
    options.Events.OnSigningIn = context =>
    {
        var now = context.HttpContext.RequestServices.GetRequiredService<IClock>().UtcNow;

        // RefreshSignInAsync (after a password change) keeps the original sign-in time.
        if (SessionTimestamps.Read(context.Properties, SessionTimestamps.SignedInAtKey) is null)
        {
            SessionTimestamps.Write(context.Properties, SessionTimestamps.SignedInAtKey, now);
        }

        SessionTimestamps.Write(context.Properties, SessionTimestamps.LastActivityAtKey, now);
        return Task.CompletedTask;
    };

    // Compose with Identity's own security-stamp check (registered by AddIdentity) rather than
    // replacing it: run it first, then enforce the session limits cookie auth has no native
    // concept of — the idle timeout of the caller's role, measured from their last own request,
    // and the absolute cap from sign-in, whichever is reached first.
    var identityValidator = options.Events.OnValidatePrincipal;

    options.Events.OnValidatePrincipal = async context =>
    {
        await identityValidator(context).ConfigureAwait(false);

        if (context.Principal is null)
        {
            return;
        }

        var services = context.HttpContext.RequestServices;
        var now = services.GetRequiredService<IClock>().UtcNow;
        var limits = services.GetRequiredService<IOptionsMonitor<Bitstream.Application.Configuration.SessionOptions>>().CurrentValue;

        // A cookie issued before these timestamps existed falls back to IssuedUtc, once.
        var signedInAt = SessionTimestamps.Read(context.Properties, SessionTimestamps.SignedInAtKey) ?? context.Properties.IssuedUtc;
        var lastActivityAt = SessionTimestamps.Read(context.Properties, SessionTimestamps.LastActivityAtKey) ?? context.Properties.IssuedUtc;
        var role = context.Principal.FindFirst(System.Security.Claims.ClaimTypes.Role)?.Value;

        if ((signedInAt is not null && now - signedInAt.Value > limits.AbsoluteTimeout) ||
            (lastActivityAt is not null && now - lastActivityAt.Value > limits.IdleTimeoutFor(role)))
        {
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(IdentityConstants.ApplicationScheme).ConfigureAwait(false);
            return;
        }

        SessionTimestamps.Write(context.Properties, SessionTimestamps.SignedInAtKey, signedInAt ?? now);

        // Background refreshes (lists, notification bell) keep the cookie but do not count as
        // activity, so an unattended screen still times out.
        if (!SessionTimestamps.IsBackgroundRequest(context.HttpContext.Request))
        {
            SessionTimestamps.Write(context.Properties, SessionTimestamps.LastActivityAtKey, now);
        }

        context.ShouldRenew = true;
    };
});

// TR-SEC-17: "fresh every request" — re-fetches the user and rebuilds claims
// (BitstreamClaimsPrincipalFactory) on every single request rather than the framework default
// (every 30 minutes), so a permission or lockout change takes effect on the very next request.
builder.Services.Configure<SecurityStampValidatorOptions>(options => options.ValidationInterval = TimeSpan.Zero);

// TR-SEC-17: every permission requirement is evaluated by this one handler, reading the claims
// BitstreamClaimsPrincipalFactory set. No screen may substitute a client-side check for it (TR-SEC-20).
builder.Services.AddAuthorization();
builder.Services.AddSingleton<IAuthorizationHandler, PermissionAuthorizationHandler>();

builder.Services.AddOptions<RateLimitOptions>()
    .Bind(builder.Configuration.GetSection(RateLimitOptions.SectionName));
builder.Services.AddSingleton<IValidateOptions<RateLimitOptions>, RateLimitOptionsValidator>();

// Every options set is resolved once before the first request, so a configuration mistake
// fails the deployment rather than the first user who touches the affected feature.
builder.Services.AddSingleton<IHostedService>(provider => new OptionsStartupValidator(
    provider,
    [
        .. Bitstream.Application.DependencyInjection.ValidatedOptionTypes,
        .. Bitstream.Infrastructure.Persistence.DependencyInjection.ValidatedOptionTypes,
        .. Bitstream.Infrastructure.Integration.DependencyInjection.ValidatedOptionTypes,
        typeof(RateLimitOptions)
    ],
    provider.GetRequiredService<ILogger<OptionsStartupValidator>>()));

// --- Presentation ----------------------------------------------------------------------
builder.Services.AddProblemDetails();

// MVC controllers + views under /Controllers and /Views, one module per controller, styled with
// Tailwind (ClientAssets/app.css, compiled to wwwroot/css/app.css). The auth-guard is
// RequireSessionAttribute/RequirePermissionAttribute (Security/MvcAuthorization.cs), applied
// per controller/action; it is not a client-side redirect (TR-SEC-20). Vanilla JavaScript is
// for client-side behaviour only and never owns navigation. A write only ever happens through
// the JSON actions on the same controller that renders the screen, never through model binding
// on a page-rendering action.
builder.Services.AddControllersWithViews();

var rateLimits = builder.Configuration
    .GetSection(RateLimitOptions.SectionName)
    .Get<RateLimitOptions>() ?? new RateLimitOptions();

builder.Services.AddRateLimiter(options =>
{
    options.AddFixedWindowLimiter(RateLimitPolicies.Administration, limiter =>
    {
        limiter.PermitLimit = rateLimits.Administration.PermitLimit;
        limiter.Window = TimeSpan.FromSeconds(rateLimits.Administration.WindowSeconds);
        limiter.QueueLimit = 0;
    });

    // TR-SEC-29: tighter than Administration on purpose — this is exactly where a
    // credential-stuffing or lockout-triggering attempt would land.
    options.AddFixedWindowLimiter(RateLimitPolicies.Authentication, limiter =>
    {
        limiter.PermitLimit = rateLimits.Authentication.PermitLimit;
        limiter.Window = TimeSpan.FromSeconds(rateLimits.Authentication.WindowSeconds);
        limiter.QueueLimit = 0;
    });

    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    // Recorded for the security alerts (SecurityAlertService, rule RateLimited).
    options.OnRejected = (context, cancellationToken) =>
        new ValueTask(SecurityEventRecorder.RateLimitedAsync(context.HttpContext, cancellationToken));
});

// TR-ARC-05: each layer contributes the checks for the dependencies it owns.
builder.Services.AddHealthChecks()
    .AddBitstreamPersistenceHealthChecks()
    .AddBitstreamIntegrationHealthChecks();

var app = builder.Build();

// --- Development conveniences ------------------------------------------------------------
// Applies db/mssql and seeds the local administrator. Strictly Development-only and opt-in;
// see DevelopmentBootstrapper for why it can never run anywhere else.
await app.RunDevelopmentBootstrapAsync().ConfigureAwait(false);

// --- Pipeline --------------------------------------------------------------------------
// TR-ARC-04: every request is assigned a correlation ID, propagated downstream and written
// to every log entry. This runs first so that nothing is logged without one.
app.UseMiddleware<CorrelationIdMiddleware>();

// One structured entry per request with status and duration. Sits inside the correlation
// middleware so its entries carry the ID, and outside the exception handler so a failed
// request is still logged with its duration.
app.UseMiddleware<RequestLoggingMiddleware>();

app.UseExceptionHandler();
app.UseStatusCodePages();

// Request bodies over 5 MB are refused with 413 before anything reads them (RequestLimits).
app.UseBitstreamRequestLimits();

var allowInsecureHttp = app.Configuration.GetValue<bool>(AllowInsecureHttpKey);

if (allowInsecureHttp)
{
    app.Logger.LogWarning(
        "{Setting} is on: the sign-in cookie is not marked Secure and plain HTTP is accepted. " +
        "Use this only on a test server; production must run over HTTPS (TR-SEC-26).",
        AllowInsecureHttpKey);
}
else if (!app.Environment.IsDevelopment())
{
    // TR-SEC-26: TLS 1.2 or higher; plain HTTP is refused.
    app.UseHsts();
}

app.UseHttpsRedirection();

// Ahead of authentication/authorization: a CSS file needs neither, and short-circuiting here
// means the request never reaches that pipeline.
app.UseStaticFiles(new StaticFileOptions
{
    // Page scripts and styles are referenced without a version stamp (and ES module imports
    // cannot carry one), so the browser must revalidate them on every load — otherwise it keeps
    // running an old script after an update. With the ETag this is a cheap 304 when unchanged.
    OnPrepareResponse = context =>
    {
        var extension = Path.GetExtension(context.File.Name);

        if (extension.Equals(".js", StringComparison.OrdinalIgnoreCase) || extension.Equals(".css", StringComparison.OrdinalIgnoreCase))
        {
            context.Context.Response.Headers.CacheControl = "no-cache";
        }
    }
});

app.UseRateLimiter();

app.UseAuthentication();
app.UseAuthorization();

app.MapHealthEndpoints();

app.MapControllers();

await app.RunAsync().ConfigureAwait(false);
