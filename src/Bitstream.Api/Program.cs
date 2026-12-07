using Bitstream.Api.Endpoints;
using Bitstream.Api.Security;
using Bitstream.Application;
using Bitstream.Application.Abstractions.Configuration;
using Bitstream.Application.Abstractions.Persistence;
using Bitstream.Hosting.Configuration;
using Bitstream.Hosting.Endpoints;
using Bitstream.Hosting.Logging;
using Bitstream.Hosting.Middleware;
using Bitstream.Hosting.Security;
using Bitstream.Infrastructure.Integration;
using Bitstream.Infrastructure.Persistence;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

// The integration host: CRM communication and nothing else.
//
// Inbound  — the single versioned event API CRM posts to (TR-INT-22), TRD 7.1 rows INT-CRM-03,
//            -05, -06 (inbound half) and -07.
// Outbound — the outbox dispatcher, which is what actually calls CRM (INT-CRM-01, -02, -04,
//            -06, -08, -09), plus the BI active-lines sync and the auto-confirmation sweep.
//
// No Razor Pages, no session cookie, no portal endpoints: people use Bitstream.Web, machines
// use this. The two hosts share a database, not a process.
var builder = WebApplication.CreateBuilder(args);

// --- Configuration ---------------------------------------------------------------------
// TR-ARC-06 / TR-ARC-08, as in the portal host.
builder.Configuration.AddEnvironmentVariables(prefix: "BITSTREAM_");

// Plain-text log file per day (Logging:File), alongside the console: logs/bitstream-api-yyyyMMdd.log.
builder.AddBitstreamFileLogging("bitstream-api");

// Oversized requests are refused with 413 (5 MB; see RequestLimits).
builder.AddBitstreamRequestLimits();

// Refused requests and wrong CRM API keys are recorded for the security alerts, at most once a minute per address.
SecurityEventThrottle.AddBitstreamSecurityEventRecording(builder.Services);

// --- Composition root ------------------------------------------------------------------
builder.Services.AddBitstreamApplication(builder.Configuration);
builder.Services.AddBitstreamPersistence(builder.Configuration);
builder.Services.AddBitstreamIntegration(builder.Configuration);

// This host runs the recurring work. Exactly one host may — see the remarks on the method.
builder.Services.AddBitstreamBackgroundJobs();

builder.Services.AddSingleton<ISecretResolver, ConfigurationSecretResolver>();

// How CRM authenticates its inbound calls: an API key header (CrmApiKeyEndpointFilter).
builder.Services.AddOptions<CrmInboundOptions>()
    .Bind(builder.Configuration.GetSection(CrmInboundOptions.SectionName));

// Nothing here acts for a portal user: CRM posts events, and the background jobs run on a
// timer. The audit log records that honestly rather than attributing the change to whichever
// user happened to be nearby (TR-SEC-22).
builder.Services.AddSingleton<ICurrentUserContext, SystemCurrentUserContext>();

builder.Services.AddOptions<RateLimitOptions>()
    .Bind(builder.Configuration.GetSection(RateLimitOptions.SectionName));
builder.Services.AddSingleton<IValidateOptions<RateLimitOptions>, RateLimitOptionsValidator>();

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

// A body the endpoint cannot read (e.g. invalid JSON) is the caller's mistake: always raise it,
// in every environment, so BadRequestExceptionHandler answers 400 with the reason instead of a
// bare 400 (Production) or an unexplained 500 (Development).
builder.Services.Configure<Microsoft.AspNetCore.Routing.RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);
builder.Services.AddExceptionHandler<Bitstream.Api.BadRequestExceptionHandler>();

// TR-INT-01: the interface contract is generated from the endpoint definitions, so the
// published document cannot drift from the implementation. It lives on this host because the
// CRM-facing interface is the only contract another system consumes.
builder.Services.AddOpenApi("v1", options =>
{
    options.AddDocumentTransformer((document, _, _) =>
    {
        document.Info = new()
        {
            Title = "Bitstream Portal — CRM integration API",
            Version = "v1",
            Description =
                "The CRM-facing interface of the ISP Platform (Bitstream Portal), TRD v1.0 " +
                "section 7.3.2. This host serves the inbound ticket event API only; the portal's " +
                "own screens and the endpoints they call are served by Bitstream.Web and are not " +
                "part of this contract. Every call must carry the API key agreed with the portal team " +
                "in the X-Api-Key header; a missing or wrong key is refused with 401. See " +
                "docs/integration/crm-inbound-api.md for the steps and an example of each call."
        };
        return Task.CompletedTask;
    });
});

var rateLimits = builder.Configuration
    .GetSection(RateLimitOptions.SectionName)
    .Get<RateLimitOptions>() ?? new RateLimitOptions();

builder.Services.AddRateLimiter(options =>
{
    options.AddFixedWindowLimiter(RateLimitPolicies.CrmInbound, limiter =>
    {
        limiter.PermitLimit = rateLimits.CrmInbound.PermitLimit;
        limiter.Window = TimeSpan.FromSeconds(rateLimits.CrmInbound.WindowSeconds);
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

// --- Pipeline --------------------------------------------------------------------------
// TR-ARC-04: correlation first, so nothing is logged without an ID.
app.UseMiddleware<CorrelationIdMiddleware>();
app.UseMiddleware<RequestLoggingMiddleware>();

app.UseExceptionHandler();
app.UseStatusCodePages();

// Request bodies over 5 MB are refused with 413 before anything reads them (RequestLimits).
app.UseBitstreamRequestLimits();

if (!app.Environment.IsDevelopment())
{
    // TR-SEC-26: TLS 1.2 or higher; plain HTTP is refused for API endpoints.
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseRateLimiter();

// Generated contract at /openapi/v1.json. Exposed in all environments because CRM and the
// integration team consume it (TR-INT-01).
app.MapOpenApi();

app.MapCrmInboundEndpoints();
app.MapHealthEndpoints();

await app.RunAsync().ConfigureAwait(false);
