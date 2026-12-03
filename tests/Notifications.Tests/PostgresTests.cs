using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Notifications.Core;
using Notifications.Host.Transports;
using Notifications.Host.Workers;
using Npgsql;
using Xunit;

namespace Notifications.Tests;

public sealed class PostgresTests
{
    [PostgresFact]
    public async Task DurableAcceptanceRoutesOnlyOwnedAccountsAndForwardsInboundFilesAsync()
    {
        var ct = TestContext.Token;
        await using var database = await TestDatabase.CreateAsync(ct);
        using var env = new TestEnvironmentVariables(database.Connection, database.Path);
        var clock = new TestClock(new(2026, 11, 27, 20, 0, 0, TimeSpan.Zero));
        var fake = new CaptureTransport();
        var callbacks = new ConcurrentQueue<(string Body, string Signature)>();
        await using var app = new TestHost(clock, fake, callbacks);
        using var client = app.CreateClient();

        string[] defaultChannels = ["whatsapp"];
        foreach (var system in new[] { "aihub", "other" })
        {
            using var registration = await SendAsync(client, HttpMethod.Put, $"/v1/systems/{system}",
                new { callback_url = $"http://owner.test/{system}", callback_secret = PolicyTests.TestKey }, system, ct);
            Assert.Equal(HttpStatusCode.NoContent, registration.StatusCode);
            using var catalog = await SendAsync(client, HttpMethod.Put, $"/v1/systems/{system}/events",
                new[] { new { key = "report.ready", priority = "normal", default_channels = defaultChannels } }, system, ct);
            Assert.Equal(HttpStatusCode.NoContent, catalog.StatusCode);
        }

        foreach (var account in new[] { "wa-aihub", "wa-other" })
        {
            using var link = await SendAsync(client, HttpMethod.Post, "/v1/me/channels",
                new { channel = "whatsapp", address = "+15550000001", account_id = account }, null, ct);
            Assert.True(link.StatusCode == HttpStatusCode.Created, await link.Content.ReadAsStringAsync(ct));
            var id = (await ReadAsync(link, ct)).Str("binding_id");
            await UntilAsync(() => Task.FromResult(fake.Messages.Any(message => message.Account == account)));
            var copy = fake.Messages.Single(message => message.Account == account).Message.Text;
            var otp = System.Text.RegularExpressions.Regex.Match(copy, @"\b[0-9]{6}\b").Value;
            using var verified = await SendAsync(client, HttpMethod.Post, $"/v1/me/channels/{id}", new { code = otp }, null, ct);
            Assert.True(verified.IsSuccessStatusCode, await verified.Content.ReadAsStringAsync(ct));
        }

        using var upload = new MultipartFormDataContent();
        var file = new ByteArrayContent("%PDF-1.7 test content"u8.ToArray());
        file.Headers.ContentType = new("application/pdf");
        upload.Add(file, "upload", "report.pdf");
        using var uploadRequest = new HttpRequestMessage(HttpMethod.Post, "/v1/attachments") { Content = upload };
        uploadRequest.Headers.Add("X-Test-System", "aihub");
        using var uploaded = await client.SendAsync(uploadRequest, ct);
        Assert.Equal(HttpStatusCode.Created, uploaded.StatusCode);
        var fileId = (await ReadAsync(uploaded, ct)).Str("attachment_id");

        object Notice(string body, string priority, string? dedupe = null) => new
        {
            @event = "report.ready", recipient = new { user_id = "user-1" }, content = new { title = "Result", body },
            priority, attachments = new[] { new { id = fileId } }, dedupe_key = dedupe
        };

        using var preferences = await SendAsync(client, HttpMethod.Put, "/v1/me/preferences", new
        {
            locale = "en", quiet_hours = new { enabled = true, from = "22:00", to = "07:00", timezone = "Asia/Baku" },
            events = new { }
        }, null, ct);
        Assert.Equal(HttpStatusCode.OK, preferences.StatusCode);

        using var initial = await SendAsync(client, HttpMethod.Post, "/v1/notifications", Notice("First report", "normal", "report:1"),
            "aihub", ct, "accept-1");
        var accepted = await ReadAsync(initial, ct);
        Assert.Equal(HttpStatusCode.Accepted, initial.StatusCode);
        var notification = accepted.Str("notification_id");
        Assert.NotNull(notification);

        using var repeated = await SendAsync(client, HttpMethod.Post, "/v1/notifications", Notice("First report", "normal", "report:1"),
            "aihub", ct, "accept-1");
        Assert.Equal(HttpStatusCode.OK, repeated.StatusCode);
        Assert.Equal(notification, (await ReadAsync(repeated, ct)).Str("notification_id"));

        using var conflict = await SendAsync(client, HttpMethod.Post, "/v1/notifications", Notice("Different report", "normal"),
            "aihub", ct, "accept-1");
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        using var deduped = await SendAsync(client, HttpMethod.Post, "/v1/notifications", Notice("First report", "normal", "report:1"),
            "aihub", ct, "accept-2");
        Assert.Equal(notification, (await ReadAsync(deduped, ct)).Str("notification_id"));

        await UntilAsync(async () =>
        {
            var data = await StatusAsync(client, notification!, ct);
            return data.Prop("deliveries").GetArrayLength() == 1 && data.Prop("deliveries")[0].Str("status") == "queued";
        });
        Assert.DoesNotContain(fake.Messages, entry => entry.Message.Text == "First report");

        clock.Set(clock.GetUtcNow().AddHours(8));
        app.Services.GetRequiredService<WorkerSignal>().Wake();
        await UntilAsync(async () => (await StatusAsync(client, notification!, ct)).Prop("deliveries")[0].Str("status") == "sent");
        var sent = Assert.Single(fake.Messages, entry => entry.Message.Text == "First report");
        Assert.Equal("wa-aihub", sent.Account);
        Assert.Equal("report.pdf", Assert.Single(sent.Message.Attachments).Name);

        using var failed = await SendAsync(client, HttpMethod.Post, "/v1/notifications", Notice("Retry this", "urgent"),
            "aihub", ct, "accept-3");
        var retryId = (await ReadAsync(failed, ct)).Str("notification_id");
        await UntilAsync(async () =>
        {
            var data = await StatusAsync(client, retryId!, ct);
            return data.Prop("deliveries").GetArrayLength() == 1 && data.Prop("deliveries")[0].Str("last_error_code") == "fake_timeout";
        });
        clock.Set(clock.GetUtcNow().AddHours(25));
        app.Services.GetRequiredService<WorkerSignal>().Wake();
        await UntilAsync(async () => (await StatusAsync(client, retryId!, ct)).Prop("deliveries")[0].Str("status") == "dead");

        for (var delivery = 0; delivery < 2; delivery++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/integrations/whatsapp/webhook/wa-other");
            request.Headers.Authorization = new("Bearer", "bridge-test");
            request.Content = JsonContent.Create(new
            {
                session = "wa-other", id = "update-1", from = "15550000001", text = "Read file",
                files = new[] { new { name = "inbound.pdf", mime = "application/pdf", data = Convert.ToBase64String("%PDF-1.7 inbound"u8) } }
            }, options: Wire.Json);
            using var response = await client.SendAsync(request, ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        await UntilAsync(() => Task.FromResult(callbacks.Count(entry => entry.Body.Contains("Read file", StringComparison.Ordinal)) == 1));
        var forwarded = Assert.Single(callbacks, entry => entry.Body.Contains("Read file", StringComparison.Ordinal));
        Assert.True(Signatures.Verify([PolicyTests.TestKey], clock.GetUtcNow(), forwarded.Body, forwarded.Signature));
        using var callback = JsonDocument.Parse(forwarded.Body);
        Assert.Equal("other", callback.RootElement.Str("system"));
        Assert.Equal("user-1", callback.RootElement.Prop("actor").Str("user_id"));
        Assert.DoesNotContain("+15550000001", forwarded.Body, StringComparison.Ordinal);
        var attachment = callback.RootElement.Prop("attachments")[0];
        var linkUri = new Uri(attachment.Str("download_url")!);
        using var download = await client.GetAsync(linkUri.PathAndQuery, ct);
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal("%PDF-1.7 inbound", await download.Content.ReadAsStringAsync(ct));
        using var unauthorized = await SendAsync(client, HttpMethod.Get, $"/v1/notifications/{notification}", null, "other", ct);
        Assert.Equal(HttpStatusCode.NotFound, unauthorized.StatusCode);
    }

    private static async Task<JsonElement> StatusAsync(HttpClient client, string id, CancellationToken ct)
    {
        using var result = await SendAsync(client, HttpMethod.Get, $"/v1/notifications/{id}", null, "aihub", ct);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        return await ReadAsync(result, ct);
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var text = await response.Content.ReadAsStringAsync(ct);
        Assert.True(response.IsSuccessStatusCode, text);
        return JsonSerializer.Deserialize<JsonElement>(text);
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path, object? body,
        string? system, CancellationToken ct, string? idempotency = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (system is not null) request.Headers.Add("X-Test-System", system);
        if (body is not null) request.Content = JsonContent.Create(body, options: Wire.Json);
        if (idempotency is not null) request.Headers.Add("Idempotency-Key", idempotency);
        return await client.SendAsync(request, ct);
    }

    private static async Task UntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(25);
        do
        {
            if (await condition()) return;
            await Task.Delay(100);
        } while (DateTimeOffset.UtcNow < deadline);
        Assert.Fail("Notifications worker did not reach the expected state.");
    }

    private sealed class TestHost(TestClock clock, CaptureTransport fake, ConcurrentQueue<(string, string)> callbacks)
        : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(clock);
                services.RemoveAll<IChannelTransport>();
                services.AddSingleton<IChannelTransport>(fake);
                services.RemoveAll<IHttpClientFactory>();
                services.AddSingleton<IHttpClientFactory>(new FakeHttpFactory(async (request, ct) =>
                {
                    callbacks.Enqueue((await request.Content!.ReadAsStringAsync(ct),
                        Assert.Single(request.Headers.GetValues("X-Notify-Signature"))));
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                }));
                services.AddAuthentication("fake").AddScheme<AuthenticationSchemeOptions, FakeAuth>("fake", _ => { });
            });
        }
    }

    private sealed class FakeAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logs, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logs, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var system = Request.Headers["X-Test-System"].ToString();
            Claim[] claims = system.Length == 0 ? [new("sub", "user-1")] :
                [new("sub", "client-1"), new("azp", $"notify-client-{system}"),
                    new("preferred_username", $"service-account-notify-client-{system}"), new("scope", "notify:send notify:read notify:admin")];
            return Task.FromResult(AuthenticateResult.Success(new(new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name)), Scheme.Name)));
        }
    }

    private sealed class CaptureTransport : IChannelTransport
    {
        public string Channel => "whatsapp";
        public ChannelCapabilities Capabilities { get; } = new(true, true, false, true, false, 2048, 4096);
        public ConcurrentQueue<(string Account, TransportMessage Message)> Messages { get; } = new();

        public Task<SendResult> SendAsync(ChannelAccount account, string address, string deliveryId, TransportMessage message,
            CancellationToken cancellationToken)
        {
            Messages.Enqueue((account.Id, message));
            return Task.FromResult(message.Text == "Retry this"
                ? new SendResult(Code: "fake_timeout", Retryable: true) : new SendResult(ProviderId: deliveryId));
        }
    }

    private sealed class TestEnvironmentVariables : IDisposable
    {
        private readonly Dictionary<string, string?> previous = [];

        public TestEnvironmentVariables(string database, string directory)
        {
            Set("ConnectionStrings__notifications", database);
            Set("Notifications__SigningKey", PolicyTests.TestKey);
            Set("Notifications__KeyPath", Path.Combine(directory, "keys"));
            Set("Notifications__StoragePath", Path.Combine(directory, "files"));
            Set("Notifications__Roles", "Api,Worker");
            Set("Notifications__CallbackOrigins__aihub__0", "http://owner.test");
            Set("Notifications__CallbackOrigins__other__0", "http://owner.test");
            for (var index = 0; index < 2; index++)
            {
                var owner = index == 0 ? "aihub" : "other";
                var key = FormattableString.Invariant($"Notifications__Accounts__{index}__");
                Set(key + "Id", $"wa-{owner}");
                Set(key + "OwnerSystem", owner);
                Set(key + "Channel", "whatsapp");
                Set($"Channels__wa-{owner}__InboundToken", "bridge-test");
            }
        }

        private void Set(string key, string value)
        {
            previous.Add(key, Environment.GetEnvironmentVariable(key));
            Environment.SetEnvironmentVariable(key, value);
        }

        public void Dispose()
        {
            foreach (var (key, value) in previous) Environment.SetEnvironmentVariable(key, value);
        }
    }

    private sealed class TestDatabase(string admin, string name, string connection, string path) : IAsyncDisposable
    {
        public string Connection => connection;
        public string Path => path;

        public static async Task<TestDatabase> CreateAsync(CancellationToken ct)
        {
            var admin = Environment.GetEnvironmentVariable("NOTIFICATIONS_TEST_POSTGRES")!;
            var name = "notifications_test_" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
            await using var conn = new NpgsqlConnection(admin);
            await conn.OpenAsync(ct);
            await using var create = new NpgsqlCommand($"create database {name}", conn);
            await create.ExecuteNonQueryAsync(ct);
            var builder = new NpgsqlConnectionStringBuilder(admin) { Database = name };
            return new(admin, name, builder.ToString(), Directory.CreateTempSubdirectory("notifications-tests-").FullName);
        }

        public async ValueTask DisposeAsync()
        {
            await using var conn = new NpgsqlConnection(admin);
            await conn.OpenAsync();
            await using var drop = new NpgsqlCommand($"drop database {name} with (force)", conn);
            await drop.ExecuteNonQueryAsync();
            Directory.Delete(path, recursive: true);
        }
    }
}

internal sealed class PostgresFactAttribute : FactAttribute
{
    public PostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("NOTIFICATIONS_TEST_POSTGRES")))
            Skip = "Set NOTIFICATIONS_TEST_POSTGRES to a connection with permission to create a disposable test database.";
    }
}
