using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Diagnostics;
using Notifications.Core;

namespace Notifications.Host;

internal sealed class ApiProblem(int status, string code) : Exception(code)
{
    public int Status { get; } = status;
    public string Code { get; } = code;

    public static ApiProblem Invalid(string code) => new(422, code);
    public static ApiProblem Missing() => new(404, "not_found");
}

internal sealed class Problems : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken cancellationToken)
    {
        var (status, code) = exception switch
        {
            ApiProblem problem => (problem.Status, problem.Code),
            BadHttpRequestException bad => (bad.StatusCode, "invalid_request"),
            System.Text.Json.JsonException => (400, "invalid_json"),
            _ => (500, "internal_error")
        };
        await Results.Problem(statusCode: status, title: code, extensions: new Dictionary<string, object?>
        {
            ["code"] = code, ["trace_id"] = context.TraceIdentifier
        }).ExecuteAsync(context);
        return true;
    }
}

internal static partial class Identity
{
    public const string ClientPrefix = "notify-client-";

    [GeneratedRegex("^[a-z][a-z0-9-]{1,30}$")]
    public static partial Regex SystemCode();

    public static string? Client(HttpContext context)
    {
        var azp = context.User.FindFirst("azp")?.Value;
        return azp?.StartsWith(ClientPrefix, StringComparison.Ordinal) == true &&
            SystemCode().IsMatch(azp[ClientPrefix.Length..]) &&
            context.User.FindFirst("preferred_username")?.Value == $"service-account-{azp}"
            ? azp[ClientPrefix.Length..] : null;
    }

    public static string System(HttpContext context, string? expected = null)
    {
        var system = Client(context);
        return system is not null && (expected is null || expected == system) ? system : throw new ApiProblem(403, "forbidden");
    }

    public static string User(HttpContext context) =>
        context.User.FindFirst("sub")?.Value ?? throw new ApiProblem(403, "forbidden");

    public static string Issuer(HttpContext context)
    {
        var issuer = context.User.FindFirst("iss")?.Value;
        return !string.IsNullOrWhiteSpace(issuer) && issuer.Length <= 512 && !issuer.Any(char.IsWhiteSpace)
            ? issuer : throw new ApiProblem(403, "missing_issuer");
    }

    public static bool IsUser(HttpContext context) => context.User.FindFirst("sub") is not null &&
        !(context.User.FindFirst("preferred_username")?.Value.StartsWith("service-account-", StringComparison.Ordinal) ?? false) &&
        !(context.User.FindFirst("azp")?.Value.StartsWith(ClientPrefix, StringComparison.Ordinal) ?? false);

    public static bool HasScope(HttpContext context, string scope) =>
        Client(context) is not null && context.User.FindAll("scope")
            .SelectMany(claim => claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Contains(scope, StringComparer.Ordinal);

    public static async Task<string> ReadBodyAsync(HttpRequest request, int maximum, CancellationToken ct)
    {
        if (request.ContentLength > maximum) throw new ApiProblem(413, "body_too_large");
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > maximum) throw new ApiProblem(413, "body_too_large");
            await buffer.WriteAsync(chunk.AsMemory(0, read), ct);
        }
        try { return new UTF8Encoding(false, true).GetString(buffer.GetBuffer(), 0, (int)buffer.Length); }
        catch (DecoderFallbackException) { throw ApiProblem.Invalid("invalid_utf8"); }
    }

    public static bool WebLink(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0;
}

internal sealed class ServiceConfiguration
{
    private readonly IConfiguration configuration;
    private readonly IHostEnvironment environment;
    private readonly ChannelAccount[] staticAccounts;
    private volatile AccountSnapshot snapshot;

    public ServiceConfiguration(IConfiguration configuration, IHostEnvironment environment)
    {
        this.configuration = configuration;
        this.environment = environment;
        staticAccounts = configuration.GetSection("Notifications:Accounts").GetChildren()
            .Select(item => new ChannelAccount(item["Id"] ?? "", item["Channel"] ?? "", item["OwnerSystem"], item["Username"],
                item["Address"], bool.TryParse(item["Polling"], out var polling) && polling, item["Session"]))
            .Where(item => item.Id.Length > 0 && item.Channel.Length > 0).ToArray();
        snapshot = BuildSnapshot([]);
        PublicUrl = (configuration["Notifications:PublicBaseUrl"] ?? configuration["Notifications:PublicUrl"] ?? "http://localhost:5090").TrimEnd('/');
        PublicPath = Uri.TryCreate(PublicUrl, UriKind.Absolute, out var publicUri)
            ? publicUri.AbsolutePath.TrimEnd('/')
            : "";
        SigningKey = configuration["Notifications:SigningKey"] ??
            throw new InvalidOperationException("Set Notifications:SigningKey (at least 32 characters).");
    }

    public ChannelAccount[] Accounts => snapshot.Accounts;
    public string PublicUrl { get; }
    public string PublicPath { get; }
    public string SigningKey { get; }

    public ChannelAccount? Account(string id) =>
        snapshot.ById.TryGetValue(id, out var account) ? account : null;

    public IConfiguration Credentials(ChannelAccount account) =>
        snapshot.CredentialsById.TryGetValue(account.Id, out var dynamicCredentials)
            ? dynamicCredentials
            : configuration.GetSection($"Channels:{account.Id}");

    public void ReloadAccounts(IEnumerable<(ChannelAccount Account, Dictionary<string, string> Credentials)> dbAccounts) =>
        snapshot = BuildSnapshot(dbAccounts);

    private AccountSnapshot BuildSnapshot(IEnumerable<(ChannelAccount Account, Dictionary<string, string> Credentials)> dbAccounts)
    {
        var accounts = new List<ChannelAccount>();
        var byId = new Dictionary<string, ChannelAccount>(StringComparer.Ordinal);
        var credentialsById = new Dictionary<string, IConfiguration>(StringComparer.Ordinal);

        foreach (var (account, credentials) in dbAccounts)
        {
            if (byId.TryAdd(account.Id, account))
            {
                accounts.Add(account);
                credentialsById[account.Id] = new ConfigurationBuilder()
                    .AddInMemoryCollection(credentials.Select(pair => new KeyValuePair<string, string?>(pair.Key, pair.Value)))
                    .Build();
            }
        }

        foreach (var fallback in staticAccounts)
        {
            if (byId.TryAdd(fallback.Id, fallback))
                accounts.Add(fallback);
        }

        return new([.. accounts], byId, credentialsById);
    }

    private sealed record AccountSnapshot(ChannelAccount[] Accounts, Dictionary<string, ChannelAccount> ById,
        Dictionary<string, IConfiguration> CredentialsById);

    public Uri AllowedUrl(string value, string category, string? system = null)
    {
        var allowed = configuration.GetSection(system is null ? $"Notifications:{category}" :
            $"Notifications:{category}:{system}").Get<string[]>() ?? [];
        if (!Identity.WebLink(value) || !Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            !allowed.Any(entry => Uri.TryCreate(entry, UriKind.Absolute, out var origin) &&
                uri.Scheme == origin.Scheme && uri.IdnHost == origin.IdnHost && uri.Port == origin.Port) ||
            (uri.Scheme != "https" && !environment.IsDevelopment()) || uri.Fragment.Length != 0)
            throw ApiProblem.Invalid("url_not_allowed");
        return uri;
    }

    public static bool PublicIp(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        var bytes = ip.GetAddressBytes();
        return bytes.Length == 4
            ? bytes[0] is not (0 or 10 or 127 or >= 224) &&
                !(bytes[0] == 100 && bytes[1] is >= 64 and <= 127) &&
                !(bytes[0] == 169 && bytes[1] == 254) &&
                !(bytes[0] == 172 && bytes[1] is >= 16 and <= 31) &&
                !(bytes[0] == 192 && bytes[1] is 0 or 168) &&
                !(bytes[0] == 198 && bytes[1] is 18 or 19)
            : (bytes[0] & 0xe0) == 0x20 && !(bytes[0] == 0x20 && bytes[1] == 0x02);
    }
}
