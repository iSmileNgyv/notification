using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Notifications.Core;
using Notifications.Host;
using Notifications.Host.Attachments;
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
