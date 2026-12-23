using System.Net.Http.Headers;
using System.Text.Json;
using Notifications.Core;

namespace Notifications.Host.Features.Admin;

internal sealed record WhatsAppQrRequest(bool Reset = false);

internal static class AdminEndpoints
{
    public static void MapAdmin(this RouteGroupBuilder api)
    {
        var admin = api.MapGroup("/admin").RequireAuthorization("admin");

        admin.MapGet("/accounts", async (AccountAdminService service, CancellationToken ct) =>
            Results.Ok(await service.ListAsync(ct)));
        admin.MapGet("/accounts/{id}", async (string id, AccountAdminService service, CancellationToken ct) =>
            Results.Ok(await service.GetAsync(id, ct)));
        admin.MapPost("/accounts", async (CreateAccountRequest input, AccountAdminService service, CancellationToken ct) =>
        {
            var created = await service.CreateAsync(input, ct);
            return Results.Json(created, statusCode: 201);
        });
        admin.MapPut("/accounts/{id}", async (string id, UpdateAccountRequest input, AccountAdminService service, CancellationToken ct) =>
            Results.Ok(await service.UpdateAsync(id, input, ct)));
        admin.MapDelete("/accounts/{id}", async (string id, AccountAdminService service, CancellationToken ct) =>
        {
            await service.DeleteAsync(id, ct);
            return Results.NoContent();
        });

        admin.MapGet("/whatsapp/{accountId}/status", (string accountId, ServiceConfiguration config,
            IHttpClientFactory clients, CancellationToken ct) =>
            ProxyWhatsAppAsync(HttpMethod.Get, accountId, "", null, config, clients, ct));
        admin.MapPost("/whatsapp/{accountId}/qr", (string accountId, WhatsAppQrRequest? input,
            ServiceConfiguration config, IHttpClientFactory clients, CancellationToken ct) =>
            ProxyWhatsAppAsync(HttpMethod.Post, accountId, "/link", new { reset = input?.Reset ?? false }, config, clients, ct));
        admin.MapDelete("/whatsapp/{accountId}", (string accountId, ServiceConfiguration config,
            IHttpClientFactory clients, CancellationToken ct) =>
            ProxyWhatsAppAsync(HttpMethod.Delete, accountId, "", null, config, clients, ct));
    }

    private static async Task<IResult> ProxyWhatsAppAsync(HttpMethod method, string accountId, string suffix,
        object? payload, ServiceConfiguration config, IHttpClientFactory clients, CancellationToken ct)
    {
        var account = config.Account(accountId);
        if (account is null || account.Channel != "whatsapp")
            throw ApiProblem.Missing();

        var credentials = config.Credentials(account);
        var url = credentials["Url"];
        var token = credentials["Token"];
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(token))
            throw ApiProblem.Invalid("bridge_unconfigured");

        var session = Uri.EscapeDataString(account.Session ?? account.Id);
        using var client = clients.CreateClient("provider");
        using var request = new HttpRequestMessage(method, $"{url.TrimEnd('/')}/sessions/{session}{suffix}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (payload is not null)
            request.Content = JsonContent.Create(payload, options: Wire.Json);

        HttpResponseMessage response;
        try { response = await client.SendAsync(request, ct); }
        catch (Exception error) when (!ct.IsCancellationRequested && error is HttpRequestException or IOException or OperationCanceledException)
        {
            throw new ApiProblem(502, "bridge_unavailable");
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
                throw new ApiProblem((int)response.StatusCode is >= 400 and < 500 ? (int)response.StatusCode : 502, "bridge_error");
            using var json = JsonDocument.Parse(body.Length == 0 ? "{}" : body);
            return Results.Json(json.RootElement.Clone(), statusCode: (int)response.StatusCode);
        }
    }
}
