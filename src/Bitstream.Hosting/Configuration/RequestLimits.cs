using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace Bitstream.Hosting.Configuration;

/// <summary>
/// Largest request body either host accepts: 5 MB (security requirement: oversized API payloads
/// are rejected). The portal has no file uploads, so no legitimate request comes near it.
/// <para>
/// Enforced twice. IIS request filtering (<c>maxAllowedContentLength</c> in each host's
/// <c>web.config</c>, which must hold the same number) refuses the request before it reaches the
/// application. Inside the application, <see cref="UseBitstreamRequestLimits"/> lowers the
/// server's own body limit for every request (IIS in-process and Kestrel alike) and refuses a
/// declared Content-Length over the limit with 413 before anything reads the body, so a host run
/// outside IIS or a web.config edited by hand is still covered.
/// </para>
/// </summary>
public static class RequestLimits
{
    public const long MaxRequestBodyBytes = 5 * 1024 * 1024;

    /// <summary>Kestrel's own limit, for a host run without IIS (development, tests).</summary>
    public static WebApplicationBuilder AddBitstreamRequestLimits(this WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.Configure<KestrelServerOptions>(options => options.Limits.MaxRequestBodySize = MaxRequestBodyBytes);

        return builder;
    }

    /// <summary>Register early in the pipeline, before anything reads a request body.</summary>
    public static IApplicationBuilder UseBitstreamRequestLimits(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        return app.Use((context, next) =>
        {
            if (context.Request.ContentLength > MaxRequestBodyBytes)
            {
                context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                return Task.CompletedTask;
            }

            // A body without Content-Length (chunked) is cut off by the server at the same size.
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodySize)
            {
                bodySize.MaxRequestBodySize = MaxRequestBodyBytes;
            }

            return next(context);
        });
    }
}
