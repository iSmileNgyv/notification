using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Notifications.Core;
using Notifications.Host;
using Notifications.Host.Attachments;
using Notifications.Host.Features.Admin;
using Notifications.Host.Features.Inbound;
using Notifications.Host.Persistence;
using Notifications.Host.Transports;
using Xunit;

namespace Notifications.Tests;

public sealed class PolicyTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 27, 20, 0, 0, TimeSpan.Zero);
    internal const string TestKey = "isolated-test-key-length-over-thirty-two";

    [Fact]
    public void QuietHoursCrossMidnightAndUrgentBypasses()
    {
        var quiet = new QuietHours(true, "22:00", "07:00", "Asia/Baku");
        Assert.Equal(new DateTimeOffset(Now.Date.AddDays(1).AddHours(3), TimeSpan.Zero), DeliveryPolicy.QuietUntil(Now, quiet, "normal"));
        Assert.Null(DeliveryPolicy.QuietUntil(Now, quiet, "urgent"));
        Assert.Null(DeliveryPolicy.QuietUntil(Now.AddHours(-3), quiet, "low"));
    }

    [Fact]
    public void RetryHonorsProviderDelayAndStopsAtBudget()
    {
        Assert.Equal(Now.AddSeconds(10), DeliveryPolicy.RetryAt(Now, Now, null, 1, null));
        Assert.Equal(Now.AddMinutes(5), DeliveryPolicy.RetryAt(Now, Now, null, 2, null, callback: true));
        Assert.Equal(Now.AddMinutes(3), DeliveryPolicy.RetryAt(Now, Now, null, 1, TimeSpan.FromMinutes(3)));
        Assert.Null(DeliveryPolicy.RetryAt(Now, Now, null, 8, null));
        Assert.Null(DeliveryPolicy.RetryAt(Now, Now.AddHours(-23), null, 7, null));
        Assert.Null(DeliveryPolicy.RetryAt(Now, Now, Now.AddSeconds(5), 1, null));
    }

    [Fact]
    public void CallbackHmacChecksBodyTimestampAndRotation()
    {
        const string body = """{"actor":{"user_id":"one"}}""";
        var signature = Signatures.Sign(TestKey, Now, body);
        Assert.True(Signatures.Verify(["active", TestKey], Now.AddMinutes(5), body, signature));
        Assert.False(Signatures.Verify([TestKey], Now.AddSeconds(301), body, signature));
        Assert.False(Signatures.Verify([TestKey], Now, body.Replace("one", "two", StringComparison.Ordinal), signature));
    }

    [Fact]
    public void ActionTokenFitsTelegramAndBindsUserAccountAndConfirmation()
    {
        var notice = new Notice
        {
            Id = new PrefixedIdGenerator(new TestClock(Now)).Create("ntf"),
            UserId = "one", ExpiresAt = Now.AddHours(1)
        };
        var token = ActionTokens.Create(TestKey, notice, "my-bot", 4, false);
        Assert.InRange(Encoding.UTF8.GetByteCount(token), 1, 64);
        Assert.Equal((notice.Id, 4, false), ActionTokens.Parse(token));
        Assert.NotEqual(token, ActionTokens.Create(TestKey, notice, "other-bot", 4, false));
        Assert.NotEqual(token, ActionTokens.Create(TestKey, notice, "my-bot", 4, true));
    }

    [Fact]
    public void TemplatesEscapeHtmlAndRenderForTransportCapabilities()
    {
        var definition = new TemplateDefinition("Report for {name}", "Summary", "<b>{name}</b>", ["name"]);
        Assert.True(Wire.TemplateValid(definition));
        Assert.False(Wire.TemplateValid(definition with { Params = [] }));
        var parameters = new Dictionary<string, JsonElement> { ["name"] = JsonSerializer.SerializeToElement("<script>") };
        var content = Wire.Render(definition, parameters) with { Url = "https://example.invalid/report" };
        Assert.Equal("<b>&lt;script&gt;</b>", content.Html);
        var plain = DeliveryPolicy.Render(content, new(true, false, false, true, false, 123, 123), [], []);
        Assert.Contains("https://example.invalid/report", plain.Text, StringComparison.Ordinal);
        Assert.Null(plain.Html);
        var rich = DeliveryPolicy.Render(content, new(true, true, true, true, true, 123, 123), [], []);
        Assert.Contains("<b>&lt;script&gt;</b>", rich.Html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FilesAreSizeCheckedSniffedAndSignedAsync()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Notifications:SigningKey"] = TestKey,
            ["Notifications:PublicUrl"] = "https://notify.example.invalid"
        }).Build();
        var clock = new TestClock(Now);
        var ids = new PrefixedIdGenerator(clock);
        var storage = new MemoryObjects();
        var env = new TestEnvironment();
        var service = new AttachmentService(storage, ids, clock, new ServiceConfiguration(config, env), new FakeHttpFactory(), config, env);
        var bytes = "%PDF-1.7"u8.ToArray();
        var media = await service.ValidateAsync("../example.pdf", "application/pdf", bytes, 50, TestContext.Token);
        Assert.Equal("example.pdf", media.Name);
        var type = await Assert.ThrowsAsync<ApiProblem>(() => service.ValidateAsync("report.png", "image/png", bytes, 50, TestContext.Token));
        Assert.Equal("attachment_type", type.Code);
        var size = await Assert.ThrowsAsync<ApiProblem>(() => AttachmentService.ReadBytesAsync(new MemoryStream(bytes), 3, TestContext.Token));
        Assert.Equal("attachment_size", size.Code);
        var record = await service.StoreAsync("aihub", media, TestContext.Token);
        Assert.Equal(bytes, (await service.ReadStoredAsync(record, TestContext.Token)).Bytes);
        var query = System.Web.HttpUtility.ParseQueryString(new Uri(service.SignedUrl(record)).Query);
        var expires = long.Parse(query["expires"]!, System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(service.ValidSignature(record.Id, expires, query["signature"]));
        Assert.False(service.ValidSignature("other", expires, query["signature"]));
        clock.Set(Now.AddMinutes(11));
        Assert.False(service.ValidSignature(record.Id, expires, query["signature"]));
    }

    [Theory]
    [InlineData("telegram-photo.json", "full", "Read this report")]
    [InlineData("telegram-document.json", "pdf-id", "")]
    [InlineData("telegram-callback.json", null, "")]
    public async Task ParsesTelegramFixturesAsync(string name, string? file, string text)
    {
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", name), TestContext.Token));
        var update = Assert.IsType<InboundUpdate>(TelegramTransport.ParseUpdate(json.RootElement));
        Assert.Equal("101", update.Address);
        Assert.Equal(text, update.Text);
        if (file is null)
        {
            Assert.Equal("signed", update.CallbackData);
            Assert.Equal("query", update.QueryId);
        }
        else Assert.Equal(file, Assert.Single(update.Files).Reference);
    }

    [Fact]
    public async Task WhatsAppBridgeReceivesAccountIdAttachmentAndIdempotencyKeyAsync()
    {
        using var transport = new TestHttp(async (request, ct) =>
        {
            Assert.Equal("/sessions/account-1/messages", request.RequestUri!.AbsolutePath);
            Assert.Equal("Bearer secret-test", request.Headers.Authorization?.ToString());
            Assert.Equal("dlv_001", Assert.Single(request.Headers.GetValues("Idempotency-Key")));
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Assert.Equal("+15550000001", body.RootElement.Str("to"));
            Assert.Equal("JVBERi0=", body.RootElement.Prop("files")[0].Str("data"));
            return new(HttpStatusCode.OK) { Content = new StringContent("""{"id":"wa-1","files_sent":1}""") };
        });
        using var client = new HttpClient(transport);
        var sent = await WhatsAppTransport.SendBridgeAsync(client, "https://bridge.example.invalid", "secret-test",
            "account-1", "+15550000001", "dlv_001", new("", "Report", null, null, [], [new("demo.pdf", "application/pdf", "%PDF-"u8.ToArray())]),
            TestContext.Token);
        Assert.Equal("wa-1", sent.ProviderId);
        using var json = JsonDocument.Parse("""{"session":"account-1","id":"m1","from":"15550000001","files":[{"name":"demo.pdf","mime":"application/pdf","data":"JVBERi0="}]}""");
        var account = new ChannelAccount("wa", "whatsapp", "aihub", null, null, Session: "account-1");
        Assert.Equal("demo.pdf", Assert.Single(WhatsAppTransport.ParseUpdate(json.RootElement, account)!.Files).Name);
        Assert.Null(WhatsAppTransport.ParseUpdate(json.RootElement, account with { Session = "account-2" }));
    }

    [Fact]
    public void ChannelOrderAndDeliveryModeRespectPrecedenceAndLegacyJson()
    {
        var definition = new EventDefinition("approval_needed", ["telegram", "whatsapp", "email"], "urgent", UserConfigurable: true);
        var request = new NotificationRequest("approval_needed", new("user-1", null), null, new("Approve", "Body"),
            null, null, null, null, null, null, null, null, null, false, null);

        var legacy = Wire.Read<Preferences>("""{"quiet_hours":{"enabled":false},"events":{},"locale":"en"}""");
        Assert.Equal(Wire.DeliveryModeFallback, DeliveryPolicy.ResolveMode(request, definition, legacy, "aihub"));
        Assert.Equal(["telegram", "whatsapp", "email"], DeliveryPolicy.Channels(request, definition, legacy, "aihub"));

        var ordered = new Preferences(
            new(false, null, null, null),
            new() { ["aihub"] = new() { ["approval_needed"] = new() { ["whatsapp"] = false } } },
            "az",
            ChannelOrder: ["ntfy", "email", "telegram"],
            DeliveryMode: Wire.DeliveryModeFallback,
            SystemDeliveryModes: new() { ["aihub"] = Wire.DeliveryModeAll },
            EventDeliveryModes: new() { ["aihub"] = new() { ["approval_needed"] = Wire.DeliveryModeFallback } });

        Assert.Equal(["email", "telegram"], DeliveryPolicy.Channels(request, definition, ordered, "aihub"));
        Assert.Equal(Wire.DeliveryModeFallback, DeliveryPolicy.ResolveMode(request, definition, ordered, "aihub"));

        var systemOverride = ordered with { EventDeliveryModes = null };
        Assert.Equal(Wire.DeliveryModeAll, DeliveryPolicy.ResolveMode(request, definition, systemOverride, "aihub"));
        Assert.Equal(Wire.DeliveryModeFallback, DeliveryPolicy.ResolveMode(request, definition, systemOverride, "other"));

        var locked = definition with { UserConfigurable = false };
        Assert.Equal(["telegram", "whatsapp", "email"], DeliveryPolicy.Channels(request, locked, ordered, "aihub"));
        Assert.Equal(Wire.DeliveryModeFallback, DeliveryPolicy.ResolveMode(request, locked, systemOverride, "aihub"));
    }

    [Fact]
    public void OwnerActorSerializesIssuerWhenPresentAndIdentityRequiresIss()
    {
        const string issuer = "https://auth.iso.com.az/realms/iso";
        var withIssuer = Wire.Write(new OwnerActor("user-1", null, "az", issuer));
        Assert.Contains("\"issuer\":\"https://auth.iso.com.az/realms/iso\"", withIssuer, StringComparison.Ordinal);

        var withoutIssuer = Wire.Write(new OwnerActor("user-1", null, "az"));
        Assert.DoesNotContain("issuer", withoutIssuer, StringComparison.Ordinal);

        var validContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new("sub", "user-1"), new("iss", issuer)], "jwt"))
        };
        Assert.Equal(issuer, Identity.Issuer(validContext));

        var missingContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new("sub", "user-1")], "jwt"))
        };
        var error = Assert.Throws<ApiProblem>(() => Identity.Issuer(missingContext));
        Assert.Equal(403, error.Status);
        Assert.Equal("missing_issuer", error.Code);
    }

    [Fact]
    public void SchemaMigrationsIncludeIdempotentV2AndV3Upgrades()
    {
        Assert.Equal(3, DatabaseSchema.CurrentVersion);
        var v2 = Assert.Single(DatabaseSchema.Migrations, item => item.Version == 2);
        Assert.Contains(v2.Statements, sql => sql.Contains("\"Issuer\" text", StringComparison.OrdinalIgnoreCase) &&
            sql.Contains("if not exists", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(v2.Statements, sql => sql.Contains("\"Metadata\" jsonb", StringComparison.OrdinalIgnoreCase) &&
            sql.Contains("if not exists", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(v2.Statements, sql => sql.Contains("\"Notices\"", StringComparison.Ordinal) &&
            sql.Contains("\"DeliveryMode\"", StringComparison.Ordinal));
        Assert.Contains(v2.Statements, sql => sql.Contains("\"Deliveries\"", StringComparison.Ordinal) &&
            sql.Contains("\"DeliveryMode\"", StringComparison.Ordinal));

        var v3 = Assert.Single(DatabaseSchema.Migrations, item => item.Version == 3);
        Assert.Contains(v3.Statements, sql => sql.Contains("\"ChannelAccounts\"", StringComparison.Ordinal) &&
            sql.Contains("\"ConfigEncrypted\"", StringComparison.Ordinal) &&
            sql.Contains("if not exists", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void AccountCipherEncryptsWithRandomNonceAndFailsClosedWithoutKey()
    {
        var missingConfig = new ConfigurationBuilder().Build();
        var unconfigured = new AccountCipher(missingConfig);
        Assert.False(unconfigured.IsConfigured);
        var sample = new StoredAccountConfig("iso_bot", null, false, null, new() { ["Token"] = "bot-secret-value" });
        Assert.Throws<InvalidOperationException>(() => unconfigured.Encrypt(sample));

        var shortConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Notifications:EncryptionKey"] = "too-short" })
            .Build();
        Assert.Throws<InvalidOperationException>(() => new AccountCipher(shortConfig));

        var validConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Notifications:EncryptionKey"] = TestKey })
            .Build();
        var cipher = new AccountCipher(validConfig);
        Assert.True(cipher.IsConfigured);
        var first = cipher.Encrypt(sample);
        var second = cipher.Encrypt(sample);
        Assert.StartsWith("v1:", first, StringComparison.Ordinal);
        Assert.NotEqual(first, second);
        Assert.DoesNotContain("bot-secret-value", first, StringComparison.Ordinal);
        var decrypted = cipher.Decrypt(first);
        Assert.Equal("iso_bot", decrypted.Username);
        Assert.Equal("bot-secret-value", decrypted.Credentials["Token"]);
        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() => cipher.Decrypt(first[..^2] + "AA"));
    }

    [Fact]
    public async Task NtfyTransportPublishesAuthPriorityClickAndMaxThreeActionsAsync()
    {
        using var noAuthHandler = new TestHttp((_, _) => throw new InvalidOperationException("Must not send without token."));
        using var noAuthClient = new HttpClient(noAuthHandler);
        var unconfigured = await NtfyTransport.SendNtfyAsync(noAuthClient, "https://ntfy.iso.com.az", null,
            "iso_0123456789abcdef0123456789abcdef", new("Title", "Body", null, null, [], []), TestContext.Token);
        Assert.Equal("ntfy_unconfigured", unconfigured.Code);

        using var handler = new TestHttp(async (request, ct) =>
        {
            Assert.Equal("https://ntfy.iso.com.az/", request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer ntfy-secret", request.Headers.Authorization?.ToString());
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var root = body.RootElement;
            Assert.Equal("iso_0123456789abcdef0123456789abcdef", root.Str("topic"));
            Assert.Equal("Approval", root.Str("title"));
            Assert.Equal("Approve deploy?", root.Str("message"));
            Assert.Equal(5, root.Prop("priority").GetInt32());
            Assert.Equal("https://aihub.iso.com.az/approvals", root.Str("click"));
            var actions = root.Prop("actions");
            Assert.Equal(3, actions.GetArrayLength());
            Assert.Equal("http", actions[0].Str("action"));
            Assert.Equal("POST", actions[0].Str("method"));
            Assert.Equal("https://notification.iso.com.az/v1/actions/tok1", actions[0].Str("url"));
            Assert.True(actions[0].Prop("clear").GetBoolean());
            Assert.Equal("view", actions[2].Str("action"));
            Assert.Equal("https://aihub.iso.com.az/details", actions[2].Str("url"));
            return new(HttpStatusCode.OK) { Content = new StringContent("""{"id":"ntfy-msg-1"}""") };
        });
        using var client = new HttpClient(handler);
        var message = new TransportMessage("Approval", "Approve deploy?", null, null,
            [
                new("Approve", "https://notification.iso.com.az/v1/actions/tok1"),
                new("Reject", "https://notification.iso.com.az/v1/actions/tok2"),
                new("Open", null, "https://aihub.iso.com.az/details"),
                new("Extra", "https://notification.iso.com.az/v1/actions/tok4")
            ], [], Priority: "urgent", ClickUrl: "https://aihub.iso.com.az/approvals");

        var sent = await NtfyTransport.SendNtfyAsync(client, "https://ntfy.iso.com.az", "ntfy-secret",
            "iso_0123456789abcdef0123456789abcdef", message, TestContext.Token);
        Assert.True(sent.Successful);
        Assert.Equal("ntfy-msg-1", sent.ProviderId);
        Assert.Equal(3, NtfyTransport.MapPriority("normal"));
        Assert.Equal(2, NtfyTransport.MapPriority("low"));
    }

    [Fact]
    public async Task NtfyProvisionSubscriberCreatesReadOnlyAclAndTokenAsync()
    {
        var steps = new List<string>();
        const string topic = "iso_0123456789abcdef0123456789abcdef";
        using var handler = new TestHttp(async (request, ct) =>
        {
            var body = await request.Content!.ReadAsStringAsync(ct);
            using var json = JsonDocument.Parse(body);
            if (request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath == "/v1/users")
            {
                Assert.Equal("Bearer admin-tok", request.Headers.Authorization?.ToString());
                Assert.Equal("sub_0123456789abcdef", json.RootElement.Str("username"));
                steps.Add("create");
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"success":true}""") };
            }
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/v1/users/access")
            {
                Assert.Equal("Bearer admin-tok", request.Headers.Authorization?.ToString());
                Assert.Equal(topic, json.RootElement.Str("topic"));
                Assert.Equal("ro", json.RootElement.Str("permission"));
                steps.Add("acl");
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"success":true}""") };
            }
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/v1/account/token")
            {
                Assert.Equal("Basic", request.Headers.Authorization?.Scheme);
                steps.Add("token");
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"token":"tk_ro_abc"}""") };
            }
            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });
        using var client = new HttpClient(handler);
        var subscriber = await NtfyTransport.ProvisionSubscriberAsync(client, "https://ntfy.iso.com.az", "admin-tok", topic, TestContext.Token);
        Assert.Equal(["create", "acl", "token"], steps);
        Assert.Equal("sub_0123456789abcdef", subscriber.Username);
        Assert.Equal("tk_ro_abc", subscriber.ReadToken);
    }

    [Fact]
    public void PublicBaseUrlPreservesSubpathForAttachmentsAndFormPath()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Notifications:SigningKey"] = TestKey,
            ["Notifications:PublicBaseUrl"] = "https://notification.iso.com.az/api/"
        }).Build();
        var env = new TestEnvironment();
        var serviceConfig = new ServiceConfiguration(config, env);
        Assert.Equal("https://notification.iso.com.az/api", serviceConfig.PublicUrl);
        Assert.Equal("/api", serviceConfig.PublicPath);

        var clock = new TestClock(Now);
        var attachments = new AttachmentService(new MemoryObjects(), new PrefixedIdGenerator(clock), clock,
            serviceConfig, new FakeHttpFactory(), config, env);
        var signed = attachments.SignedUrl(new StoredFile("file_123", "aihub", "a.pdf", "application/pdf", 10, Now.AddHours(1)));
        Assert.StartsWith("https://notification.iso.com.az/api/v1/attachments/file_123?", signed, StringComparison.Ordinal);
    }

    [Fact]
    public void WebActionTokenBindsNoticeDeliveryActionUserAndIssuer()
    {
        var ids = new PrefixedIdGenerator(new TestClock(Now));
        var notice = new Notice { Id = ids.Create("ntf"), UserId = "user-1", ExpiresAt = Now.AddHours(1) };
        var delivery = new Delivery { Id = ids.Create("dlv"), NotificationId = notice.Id, AccountId = "ntfy-main" };
        var binding = new Binding { Id = ids.Create("bind"), UserId = "user-1", Issuer = "https://auth.iso.com.az/realms/iso" };

        var token = ActionTokens.CreateWeb(TestKey, notice, delivery, binding, "approval_approve", 0, true);
        Assert.Equal((notice.Id, delivery.Id, 0, true), ActionTokens.ParseWeb(token));
        Assert.NotEqual(token, ActionTokens.CreateWeb(TestKey, notice, delivery, binding, "approval_reject", 0, true));
        Assert.NotEqual(token, ActionTokens.CreateWeb(TestKey, notice, delivery,
            new Binding { Id = binding.Id, UserId = "user-1", Issuer = "https://other.invalid" }, "approval_approve", 0, true));
        Assert.NotEqual(token, ActionTokens.CreateWeb(TestKey,
            new Notice { Id = notice.Id, UserId = "user-2", ExpiresAt = notice.ExpiresAt }, delivery, binding, "approval_approve", 0, true));
    }
}

internal static class TestContext
{
    public static CancellationToken Token => CancellationToken.None;
}

internal sealed class TestClock(DateTimeOffset now) : TimeProvider
{
    private long ticks = now.UtcTicks;
    public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref ticks), TimeSpan.Zero);
    public void Set(DateTimeOffset value) => Interlocked.Exchange(ref ticks, value.UtcTicks);
}

internal sealed class TestEnvironment : IHostEnvironment
{
    public string EnvironmentName { get; set; } = "Development";
    public string ApplicationName { get; set; } = "Notifications.Tests";
    public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
}

internal sealed class FakeHttpFactory(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? send = null) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(new TestHttp(send ?? ((_, _) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)))));
}

internal sealed class TestHttp(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        send(request, cancellationToken);
}

internal sealed class MemoryObjects : IObjectStorage
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte[]> files = new();
    public Task PutAsync(string id, byte[] content, CancellationToken ct) { files[id] = content; return Task.CompletedTask; }
    public Task<byte[]> GetAsync(string id, CancellationToken ct) => Task.FromResult(files[id]);
    public Task DeleteAsync(string id) { files.TryRemove(id, out _); return Task.CompletedTask; }
}
