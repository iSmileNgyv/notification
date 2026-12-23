using System.Net;

namespace Notifications.Host.Features.Inbound;

internal static class ActionEndpoints
{
    public static void MapActions(this RouteGroupBuilder api)
    {
        api.MapGet("/actions/{token}", PreviewAsync).AllowAnonymous();
        api.MapPost("/actions/{token}", ExecuteAsync).AllowAnonymous();
    }

    private static async Task<IResult> PreviewAsync(string token, HttpContext http, ActionDispatchService dispatch,
        ServiceConfiguration config, CancellationToken ct)
    {
        SetSecurityHeaders(http);
        var preview = await dispatch.PreviewWebAsync(token, ct);
        return preview.Status switch
        {
            WebActionStatus.Ok => Results.Content(RenderPage(config.PublicPath, token, preview), "text/html; charset=utf-8"),
            WebActionStatus.Stale => Results.Content(
                InboundService.Phrase(preview.Locale, "stale"), "text/plain; charset=utf-8", statusCode: 410),
            WebActionStatus.AlreadyUsed => Results.Content(
                InboundService.Phrase(preview.Locale, "stale"), "text/plain; charset=utf-8", statusCode: 409),
            _ => Results.NotFound()
        };
    }

    private static async Task<IResult> ExecuteAsync(string token, HttpContext http, ActionDispatchService dispatch,
        CancellationToken ct)
    {
        SetSecurityHeaders(http);
        var result = await dispatch.ExecuteWebAsync(token, ct);
        return result.Status switch
        {
            WebActionStatus.Ok => Results.Json(new { status = "accepted", message = result.Message }, statusCode: 202),
            WebActionStatus.Stale => Results.Problem(statusCode: 410, title: "action_expired",
                extensions: new Dictionary<string, object?> { ["code"] = "action_expired" }),
            WebActionStatus.AlreadyUsed => Results.Problem(statusCode: 409, title: "action_already_used",
                extensions: new Dictionary<string, object?> { ["code"] = "action_already_used" }),
            _ => Results.Problem(statusCode: 404, title: "invalid_action",
                extensions: new Dictionary<string, object?> { ["code"] = "invalid_action" })
        };
    }

    private static void SetSecurityHeaders(HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; form-action 'self'; frame-ancestors 'none'";
        http.Response.Headers["Referrer-Policy"] = "no-referrer";
    }

    private static string RenderPage(string publicPath, string token, WebActionPreview preview)
    {
        var safeToken = Uri.EscapeDataString(token);
        var safeTitle = WebUtility.HtmlEncode(preview.Title ?? "Confirm action");
        var safeAction = WebUtility.HtmlEncode(preview.ActionLabel ?? "Confirm");
        var safeFormAction = WebUtility.HtmlEncode($"{publicPath}/v1/actions/{safeToken}");
        return $"""
            <!doctype html><html lang="{WebUtility.HtmlEncode(preview.Locale)}"><meta charset="utf-8">
            <title>{safeTitle}</title>
            <h1>{safeTitle}</h1>
            <form method="post" action="{safeFormAction}">
            <button type="submit">{safeAction}</button>
            </form></html>
            """;
    }
}
