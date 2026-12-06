using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.RandomMovie;

/// <summary>
/// Adds <see cref="ScriptInjectionMiddleware"/> in front of Jellyfin's own pipeline.
/// </summary>
public sealed class ScriptInjectionStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
    {
        return app =>
        {
            app.UseMiddleware<ScriptInjectionMiddleware>();
            next(app);
        };
    }
}

/// <summary>
/// Adds the Random Movie script tag to the web client's index.html while it is being served.
/// The file on disk is never modified, so this also works when the web directory is read-only
/// (for example in Docker images, where index.html belongs to root).
/// </summary>
public sealed class ScriptInjectionMiddleware
{
    // Relative to /web/, so it also works when Jellyfin runs under a base URL.
    private const string ScriptTag =
        "<script src=\"../RandomMovie/inject.js\" defer></script>";

    private const string ScriptMarker = "RandomMovie/inject.js";

    private readonly RequestDelegate _next;

    public ScriptInjectionMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (!HttpMethods.IsGet(context.Request.Method)
            || !IsIndexRequest(context.Request.Path))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        // We need the plain, full body: no compression and no 304 Not Modified.
        context.Request.Headers.Remove("Accept-Encoding");
        context.Request.Headers.Remove("If-None-Match");
        context.Request.Headers.Remove("If-Modified-Since");

        var originalBody = context.Response.Body;
        using var buffer = new MemoryStream();
        context.Response.Body = buffer;

        try
        {
            await _next(context).ConfigureAwait(false);
        }
        finally
        {
            context.Response.Body = originalBody;
        }

        buffer.Position = 0;

        var isHtml = (context.Response.ContentType ?? string.Empty)
            .Contains("text/html", StringComparison.OrdinalIgnoreCase);

        if (context.Response.StatusCode != StatusCodes.Status200OK
            || !isHtml
            || context.Response.Headers.ContainsKey("Content-Encoding"))
        {
            await buffer.CopyToAsync(originalBody, context.RequestAborted).ConfigureAwait(false);
            return;
        }

        string html;
        using (var reader = new StreamReader(buffer, Encoding.UTF8, leaveOpen: true))
        {
            html = await reader.ReadToEndAsync(context.RequestAborted).ConfigureAwait(false);
        }

        if (!html.Contains(ScriptMarker, StringComparison.Ordinal))
        {
            var headEnd = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
            html = headEnd >= 0 ? html.Insert(headEnd, ScriptTag) : html + ScriptTag;
        }

        var bytes = Encoding.UTF8.GetBytes(html);
        context.Response.Headers.Remove("ETag");
        context.Response.ContentLength = bytes.Length;
        await originalBody.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
    }

    private static bool IsIndexRequest(PathString path)
    {
        var value = path.Value ?? string.Empty;
        return value.EndsWith("/web/", StringComparison.OrdinalIgnoreCase)
            || value.EndsWith("/web/index.html", StringComparison.OrdinalIgnoreCase);
    }
}
