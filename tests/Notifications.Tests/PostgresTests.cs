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
using Notifications.Host.Persistence;
using Notifications.Host.Transports;
using Notifications.Host.Workers;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Notifications.Tests;

public sealed class PostgresTests
{
    private const string TestIssuer = "https://auth.iso.com.az/realms/iso";
    private static readonly string[] DualDefaultChannels = ["whatsapp", "email"];
    private static readonly string[] EmailFirstOrder = ["email", "whatsapp"];
    private static readonly string[] NtfyDefaultChannels = ["ntfy"];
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
        Assert.Equal(TestIssuer, callback.RootElement.Prop("actor").Str("issuer"));
        Assert.DoesNotContain("+15550000001", forwarded.Body, StringComparison.Ordinal);
        var attachment = callback.RootElement.Prop("attachments")[0];
        var linkUri = new Uri(attachment.Str("download_url")!);
        using var download = await client.GetAsync(linkUri.PathAndQuery, ct);
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal("%PDF-1.7 inbound", await download.Content.ReadAsStringAsync(ct));
        using var unauthorized = await SendAsync(client, HttpMethod.Get, $"/v1/notifications/{notification}", null, "other", ct);
        Assert.Equal(HttpStatusCode.NotFound, unauthorized.StatusCode);
    }

    [PostgresFact]
    public async Task SchemaUpgradesIdempotentlyFromV1ToV2Async()
    {
        var ct = TestContext.Token;
        await using var database = await TestDatabase.CreateAsync(ct);

        await using (var conn = new NpgsqlConnection(database.Connection))
        {
            await conn.OpenAsync(ct);
            await using var seedV1 = new NpgsqlCommand("""
                create schema notify;
                create table notify.schema_version (version integer primary key);
                create table notify."Bindings" ("Id" text primary key, "UserId" text not null, "AccountId" text not null,
                    "Channel" text not null, "Address" text, "Status" text not null, "CodeHash" text, "LookupHash" text,
                    "Failures" integer not null default 0, "CreatedAt" timestamptz not null, "ExpiresAt" timestamptz not null);
                create table notify."Notices" ("Id" text primary key, "System" text not null, "UserId" text not null,
                    "TenantId" text, "Event" text not null, "CorrelationId" text, "DedupeKey" text, "Request" text,
                    "Content" text, "Locale" text not null, "Priority" text not null, "CreatedAt" timestamptz not null,
                    "ExpiresAt" timestamptz, "Cancelled" boolean not null default false);
                create table notify."Deliveries" ("Id" text primary key, "NotificationId" text not null, "System" text not null,
                    "UserId" text not null, "Channel" text not null, "AccountId" text not null, "BindingId" text not null,
                    "Order" integer not null, "Status" text not null, "Attempts" integer not null default 0,
                    "Generation" integer not null default 0, "StartedAt" timestamptz, "NextAttemptAt" timestamptz,
                    "LastErrorCode" text, "ProviderId" text, "StatusAt" timestamptz not null);
                insert into notify.schema_version (version) values (1);
                """, conn);
            await seedV1.ExecuteNonQueryAsync(ct);
        }

        var services = new ServiceCollection();
        services.AddSingleton(_ => NpgsqlDataSource.Create(database.Connection));
        services.AddSingleton<DatabaseLocks>();
        services.AddDbContext<NotificationsDb>(options => options.UseNpgsql(database.Connection));
        await using var provider = services.BuildServiceProvider();

        await DatabaseSchema.InitializeAsync(provider, ct);
        await DatabaseSchema.InitializeAsync(provider, ct);

        await using var verifyConn = new NpgsqlConnection(database.Connection);
        await verifyConn.OpenAsync(ct);
        await using var versionCmd = new NpgsqlCommand("select max(version) from notify.schema_version", verifyConn);
        Assert.Equal(3, Convert.ToInt32(await versionCmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture));

        await using var colsCmd = new NpgsqlCommand("""
            select table_name, column_name, data_type from information_schema.columns
            where table_schema = 'notify' and (
                (table_name = 'Bindings' and column_name in ('Issuer', 'Metadata')) or
                (table_name in ('Notices', 'Deliveries') and column_name = 'DeliveryMode') or
                (table_name = 'ChannelAccounts' and column_name in ('ConfigEncrypted', 'Enabled'))
            )
            """, verifyConn);
        var columns = new Dictionary<(string Table, string Column), string>();
        await using var reader = await colsCmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            columns[(reader.GetString(0), reader.GetString(1))] = reader.GetString(2);

        Assert.Equal("text", columns[("Bindings", "Issuer")]);
        Assert.Equal("jsonb", columns[("Bindings", "Metadata")]);
        Assert.Equal("text", columns[("Notices", "DeliveryMode")]);
        Assert.Equal("text", columns[("Deliveries", "DeliveryMode")]);
        Assert.Equal("text", columns[("ChannelAccounts", "ConfigEncrypted")]);
        Assert.Equal("boolean", columns[("ChannelAccounts", "Enabled")]);
    }

    [PostgresFact]
    public async Task SchemaUpgradesIdempotentlyFromV2ToV3Async()
    {
        var ct = TestContext.Token;
        await using var database = await TestDatabase.CreateAsync(ct);

        await using (var conn = new NpgsqlConnection(database.Connection))
        {
            await conn.OpenAsync(ct);
            await using var seedV2 = new NpgsqlCommand("""
                create schema notify;
                create table notify.schema_version (version integer primary key);
                insert into notify.schema_version (version) values (1), (2);
                """, conn);
            await seedV2.ExecuteNonQueryAsync(ct);
        }

        var services = new ServiceCollection();
        services.AddSingleton(_ => NpgsqlDataSource.Create(database.Connection));
        services.AddSingleton<DatabaseLocks>();
        services.AddDbContext<NotificationsDb>(options => options.UseNpgsql(database.Connection));
        await using var provider = services.BuildServiceProvider();

        await DatabaseSchema.InitializeAsync(provider, ct);
        await DatabaseSchema.InitializeAsync(provider, ct);

        await using var verifyConn = new NpgsqlConnection(database.Connection);
        await verifyConn.OpenAsync(ct);
        await using var versionCmd = new NpgsqlCommand("select max(version) from notify.schema_version", verifyConn);
        Assert.Equal(3, Convert.ToInt32(await versionCmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture));
        await using var tableCmd = new NpgsqlCommand("""
            select count(*) from information_schema.tables
            where table_schema = 'notify' and table_name = 'ChannelAccounts'
            """, verifyConn);
        Assert.Equal(1L, Convert.ToInt64(await tableCmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture));
    }

    [PostgresFact]
    public async Task ChannelOrderFallbackAndAllModesWorkWithoutRequestChannelsAsync()
    {
        var ct = TestContext.Token;
        await using var database = await TestDatabase.CreateAsync(ct);
        using var env = new TestEnvironmentVariables(database.Connection, database.Path, includeEmail: true);
        var clock = new TestClock(new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero));
        var wa = new CaptureTransport("whatsapp");
        var email = new CaptureTransport("email");
        var callbacks = new ConcurrentQueue<(string Body, string Signature)>();
        await using var app = new TestHost(clock, [wa, email], callbacks);
        using var client = app.CreateClient();

        using var reg = await SendAsync(client, HttpMethod.Put, "/v1/systems/aihub",
            new { callback_url = "http://owner.test/aihub", callback_secret = PolicyTests.TestKey }, "aihub", ct);
        Assert.Equal(HttpStatusCode.NoContent, reg.StatusCode);
        using var cat = await SendAsync(client, HttpMethod.Put, "/v1/systems/aihub/events",
            new[] { new { key = "approval.needed", priority = "urgent", default_channels = DualDefaultChannels } }, "aihub", ct);
        Assert.Equal(HttpStatusCode.NoContent, cat.StatusCode);

        // Missing iss claim must be rejected when creating a new binding.
        using (var noIssRequest = new HttpRequestMessage(HttpMethod.Post, "/v1/me/channels"))
        {
            noIssRequest.Headers.Add("X-Test-No-Issuer", "1");
            noIssRequest.Content = JsonContent.Create(new { channel = "whatsapp", address = "+15550000001", account_id = "wa-aihub" }, options: Wire.Json);
            using var noIssResponse = await client.SendAsync(noIssRequest, ct);
            Assert.Equal(HttpStatusCode.Forbidden, noIssResponse.StatusCode);
        }

        // Link WhatsApp
        using var waLink = await SendAsync(client, HttpMethod.Post, "/v1/me/channels",
            new { channel = "whatsapp", address = "+15550000001", account_id = "wa-aihub" }, null, ct);
        Assert.Equal(HttpStatusCode.Created, waLink.StatusCode);
        var waBindId = (await ReadAsync(waLink, ct)).Str("binding_id");
        await UntilAsync(() => Task.FromResult(wa.Messages.Any(m => m.Account == "wa-aihub")));
        var waOtp = System.Text.RegularExpressions.Regex.Match(wa.Messages.Single().Message.Text, @"\b[0-9]{6}\b").Value;
        using var waVerified = await SendAsync(client, HttpMethod.Post, $"/v1/me/channels/{waBindId}", new { code = waOtp }, null, ct);
        Assert.Equal(HttpStatusCode.OK, waVerified.StatusCode);

        // Link Email
        using var emailLink = await SendAsync(client, HttpMethod.Post, "/v1/me/channels",
            new { channel = "email", address = "user@example.com", account_id = "email-main" }, null, ct);
        Assert.Equal(HttpStatusCode.Created, emailLink.StatusCode);
        var emailBindId = (await ReadAsync(emailLink, ct)).Str("binding_id");
        await UntilAsync(() => Task.FromResult(email.Messages.Any(m => m.Account == "email-main")));
        var emailCode = System.Text.RegularExpressions.Regex.Match(email.Messages.Single().Message.Text, @"code=([0-9a-f]{32})").Groups[1].Value;
        using var emailVerified = await SendAsync(client, HttpMethod.Post, $"/v1/me/channels/{emailBindId}", new { code = emailCode }, null, ct);
        Assert.Equal(HttpStatusCode.OK, emailVerified.StatusCode);

        // 1) Fallback mode with user channel_order = [email, whatsapp] and request.Channels == null: email succeeds, whatsapp cancelled.
        using var prefFallback = await SendAsync(client, HttpMethod.Put, "/v1/me/preferences", new
        {
            locale = "en", quiet_hours = new { enabled = false }, events = new { },
            channel_order = EmailFirstOrder, delivery_mode = "fallback"
        }, null, ct);
        Assert.Equal(HttpStatusCode.OK, prefFallback.StatusCode);

        using var sentPrimary = await SendAsync(client, HttpMethod.Post, "/v1/notifications", new
        {
            @event = "approval.needed", recipient = new { user_id = "user-1" }, content = new { title = "Approve", body = "Primary ok" }
        }, "aihub", ct, "mode-fallback-ok");
        var primaryId = (await ReadAsync(sentPrimary, ct)).Str("notification_id")!;
        await UntilAsync(async () =>
        {
            var deliveries = (await StatusAsync(client, primaryId, ct)).Prop("deliveries");
            return deliveries.GetArrayLength() == 2 &&
                deliveries[0].Str("channel") == "email" && deliveries[0].Str("status") == "sent" &&
                deliveries[1].Str("channel") == "whatsapp" && deliveries[1].Str("status") == "cancelled";
        });

        // 2) Fallback mode when primary fails permanently: secondary (whatsapp) delivers.
        using var sentFallback = await SendAsync(client, HttpMethod.Post, "/v1/notifications", new
        {
            @event = "approval.needed", recipient = new { user_id = "user-1" }, content = new { title = "Approve", body = "Fail primary" }
        }, "aihub", ct, "mode-fallback-fail");
        var fallbackId = (await ReadAsync(sentFallback, ct)).Str("notification_id")!;
        await UntilAsync(async () =>
        {
            var deliveries = (await StatusAsync(client, fallbackId, ct)).Prop("deliveries");
            return deliveries.GetArrayLength() == 2 &&
                deliveries[0].Str("channel") == "email" && deliveries[0].Str("status") == "failed" &&
                deliveries[1].Str("channel") == "whatsapp" && deliveries[1].Str("status") == "sent";
        });

        // 3) All mode (via event override): fan-out sends both email and whatsapp.
        using var prefAll = await SendAsync(client, HttpMethod.Put, "/v1/me/preferences", new
        {
            locale = "en", quiet_hours = new { enabled = false }, events = new { },
            channel_order = EmailFirstOrder, delivery_mode = "fallback",
            event_delivery_modes = new { aihub = new Dictionary<string, string> { ["approval.needed"] = "all" } }
        }, null, ct);
        Assert.Equal(HttpStatusCode.OK, prefAll.StatusCode);

        using var sentAll = await SendAsync(client, HttpMethod.Post, "/v1/notifications", new
        {
            @event = "approval.needed", recipient = new { user_id = "user-1" }, content = new { title = "Approve", body = "Fanout both" }
        }, "aihub", ct, "mode-all-fanout");
        var allId = (await ReadAsync(sentAll, ct)).Str("notification_id")!;
        await UntilAsync(async () =>
        {
            var deliveries = (await StatusAsync(client, allId, ct)).Prop("deliveries");
            return deliveries.GetArrayLength() == 2 &&
                deliveries[0].Str("status") == "sent" && deliveries[1].Str("status") == "sent";
        });
    }

    [PostgresFact]
    public async Task NtfyLinkAndPublicActionsEnforceGetSafePostOnceAndExpiryAsync()
    {
        var ct = TestContext.Token;
        await using var database = await TestDatabase.CreateAsync(ct);
        using var env = new TestEnvironmentVariables(database.Connection, database.Path, includeNtfy: true);
        var clock = new TestClock(new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero));
        var ntfy = new CaptureTransport("ntfy", inlineButtons: true);
        var callbacks = new ConcurrentQueue<(string Body, string Signature)>();
        var ntfyAdminCalls = new ConcurrentQueue<(HttpMethod Method, string Path, string Body)>();
        await using var app = new TestHost(clock, [ntfy], callbacks, async (request, token) =>
        {
            var raw = request.Content is null ? "" : await request.Content.ReadAsStringAsync(token);
            if (request.RequestUri!.Host == "ntfy.iso.com.az")
            {
                ntfyAdminCalls.Enqueue((request.Method, request.RequestUri.AbsolutePath, raw));
                return request.RequestUri.AbsolutePath == "/v1/account/token"
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"token":"tk_read_only_123"}""") }
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"success":true}""") };
            }
            callbacks.Enqueue((raw, Assert.Single(request.Headers.GetValues("X-Notify-Signature"))));
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        using var client = app.CreateClient();

        using var reg = await SendAsync(client, HttpMethod.Put, "/v1/systems/aihub",
            new { callback_url = "http://owner.test/aihub", callback_secret = PolicyTests.TestKey }, "aihub", ct);
        Assert.Equal(HttpStatusCode.NoContent, reg.StatusCode);
        using var cat = await SendAsync(client, HttpMethod.Put, "/v1/systems/aihub/events",
            new[] { new { key = "approval.needed", priority = "urgent", default_channels = NtfyDefaultChannels } }, "aihub", ct);
        Assert.Equal(HttpStatusCode.NoContent, cat.StatusCode);

        using var linked = await SendAsync(client, HttpMethod.Post, "/v1/me/channels", new { channel = "ntfy" }, null, ct);
        Assert.Equal(HttpStatusCode.Created, linked.StatusCode);
        var linkBody = await ReadAsync(linked, ct);
        var topic = linkBody.Str("topic");
        Assert.NotNull(topic);
        Assert.Matches("^iso_[0-9a-f]{32}$", topic);
        Assert.Equal($"ntfy://ntfy.iso.com.az/{topic}", linkBody.Str("deep_link"));
        Assert.Equal("tk_read_only_123", linkBody.Str("read_token"));
        Assert.StartsWith("sub_", linkBody.Str("subscriber_user"), StringComparison.Ordinal);
        Assert.Equal("active", linkBody.Str("status"));
        Assert.Contains(ntfyAdminCalls, c => c.Method == HttpMethod.Post && c.Path == "/v1/users/access" &&
            c.Body.Contains("\"permission\":\"ro\"", StringComparison.Ordinal));

        await using (var conn = new NpgsqlConnection(database.Connection))
        {
            await conn.OpenAsync(ct);
            await using var cmd = new NpgsqlCommand("select \"Metadata\"::text from notify.\"Bindings\" where \"Id\" = $1", conn);
            cmd.Parameters.AddWithValue(linkBody.Str("binding_id")!);
            var metadata = (string?)await cmd.ExecuteScalarAsync(ct);
            Assert.NotNull(metadata);
            Assert.Contains(topic, metadata, StringComparison.Ordinal);
            Assert.DoesNotContain("tk_read_only_123", metadata, StringComparison.Ordinal);
        }

        using var sent = await SendAsync(client, HttpMethod.Post, "/v1/notifications", new
        {
            @event = "approval.needed",
            recipient = new { user_id = "user-1" },
            content = new { title = "Approve PR", body = "Please approve", url = "https://aihub.iso.com.az/approvals" },
            expires_at = clock.GetUtcNow().AddHours(1),
            actions = new[]
            {
                new { id = "approval_approve", label = new { az = "Təsdiqlə", en = "Approve" }, requires_confirmation = true, payload = new { id = "apr_1" } },
                new { id = "approval_reject", label = new { az = "Rədd et", en = "Reject" }, requires_confirmation = true, payload = new { id = "apr_1" } }
            }
        }, "aihub", ct, "ntfy-action-1");
        Assert.Equal(HttpStatusCode.Accepted, sent.StatusCode);

        await UntilAsync(() => Task.FromResult(ntfy.Messages.Any(m => m.Message.Title == "Approve PR")));
        var delivered = Assert.Single(ntfy.Messages, m => m.Message.Title == "Approve PR").Message;
        Assert.Equal(2, delivered.Buttons.Count);
        var approvePath = new Uri(delivered.Buttons[0].Data!).AbsolutePath;
        var rejectPath = new Uri(delivered.Buttons[1].Data!).AbsolutePath;

        // GET must NEVER execute the action or enqueue a callback.
        using var preview = await client.GetAsync(approvePath, ct);
        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        var html = await preview.Content.ReadAsStringAsync(ct);
        Assert.Contains($"action=\"{approvePath}\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain(callbacks, item => item.Body.Contains("\"kind\":\"action\"", StringComparison.Ordinal));

        // POST executes once and delivers a signed callback with iss + sub.
        using var firstPost = await client.PostAsync(approvePath, null, ct);
        Assert.Equal(HttpStatusCode.Accepted, firstPost.StatusCode);
        await UntilAsync(() => Task.FromResult(callbacks.Any(item => item.Body.Contains("\"kind\":\"action\"", StringComparison.Ordinal))));
        var actionCallback = Assert.Single(callbacks, item => item.Body.Contains("\"kind\":\"action\"", StringComparison.Ordinal));
        Assert.True(Signatures.Verify([PolicyTests.TestKey], clock.GetUtcNow(), actionCallback.Body, actionCallback.Signature));
        using var cbJson = JsonDocument.Parse(actionCallback.Body);
        Assert.Equal("ntfy", cbJson.RootElement.Str("channel"));
        Assert.Equal("user-1", cbJson.RootElement.Prop("actor").Str("user_id"));
        Assert.Equal(TestIssuer, cbJson.RootElement.Prop("actor").Str("issuer"));
        Assert.Equal("approval_approve", cbJson.RootElement.Prop("action").Str("id"));
        Assert.True(cbJson.RootElement.Prop("action").Prop("confirmed").GetBoolean());

        // Replaying the same action token must be rejected with 409 Conflict.
        using var replayPost = await client.PostAsync(approvePath, null, ct);
        Assert.Equal(HttpStatusCode.Conflict, replayPost.StatusCode);

        // Expired token must be rejected with 410 Gone.
        clock.Set(clock.GetUtcNow().AddHours(2));
        using var expiredPost = await client.PostAsync(rejectPath, null, ct);
        Assert.Equal(HttpStatusCode.Gone, expiredPost.StatusCode);

        // Tampered token must be rejected with 404 Not Found.
        using var tamperedPost = await client.PostAsync(approvePath + "x", null, ct);
        Assert.Equal(HttpStatusCode.NotFound, tamperedPost.StatusCode);

        // Unlinking revokes the provisioned ntfy subscriber user.
        using var unlinked = await SendAsync(client, HttpMethod.Delete, $"/v1/me/channels/{linkBody.Str("binding_id")}", null, null, ct);
        Assert.Equal(HttpStatusCode.NoContent, unlinked.StatusCode);
        Assert.Contains(ntfyAdminCalls, c => c.Method == HttpMethod.Delete && c.Path == "/v1/users");
    }

    [PostgresFact]
    public async Task PublicSubpathPreservesApiPrefixInActionAndEmailVerifyUrlsAndFormsAsync()
    {
        var ct = TestContext.Token;
        await using var database = await TestDatabase.CreateAsync(ct);
        using var env = new TestEnvironmentVariables(database.Connection, database.Path, includeEmail: true, includeNtfy: true,
            publicBaseUrl: "https://notification.iso.com.az/api", ntfyPublicBaseUrl: "https://notification.iso.com.az");
        var clock = new TestClock(new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero));
        var email = new CaptureTransport("email");
        var ntfy = new CaptureTransport("ntfy", inlineButtons: true);
        var callbacks = new ConcurrentQueue<(string Body, string Signature)>();
        await using var app = new TestHost(clock, [email, ntfy], callbacks, (request, _) =>
            Task.FromResult(request.RequestUri!.AbsolutePath == "/v1/account/token"
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"token":"tk_ro_subpath"}""") }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"success":true}""") }));
        using var client = app.CreateClient();

        using var reg = await SendAsync(client, HttpMethod.Put, "/v1/systems/aihub",
            new { callback_url = "http://owner.test/aihub", callback_secret = PolicyTests.TestKey }, "aihub", ct);
        Assert.Equal(HttpStatusCode.NoContent, reg.StatusCode);
        using var cat = await SendAsync(client, HttpMethod.Put, "/v1/systems/aihub/events",
            new[] { new { key = "approval.needed", priority = "urgent", default_channels = NtfyDefaultChannels } }, "aihub", ct);
        Assert.Equal(HttpStatusCode.NoContent, cat.StatusCode);

        // Email verify link and HTML form must keep /api prefix.
        using var emailLink = await SendAsync(client, HttpMethod.Post, "/v1/me/channels",
            new { channel = "email", address = "user@example.com", account_id = "email-main" }, null, ct);
        Assert.Equal(HttpStatusCode.Created, emailLink.StatusCode);
        var emailBindId = (await ReadAsync(emailLink, ct)).Str("binding_id")!;
        await UntilAsync(() => Task.FromResult(email.Messages.Any(m => m.Account == "email-main")));
        var emailBody = email.Messages.Single().Message.Text;
        var verifyMatch = System.Text.RegularExpressions.Regex.Match(emailBody, @"https://notification\.iso\.com\.az/api(/v1/integrations/email/verify/[^ \r\n]+)");
        Assert.True(verifyMatch.Success, $"Expected /api verify URL, got: {emailBody}");

        using var verifyPage = await client.GetAsync(verifyMatch.Groups[1].Value, ct);
        Assert.Equal(HttpStatusCode.OK, verifyPage.StatusCode);
        var verifyHtml = await verifyPage.Content.ReadAsStringAsync(ct);
        Assert.Contains($"action=\"/api/v1/integrations/email/verify/{emailBindId}\"", verifyHtml, StringComparison.Ordinal);

        // ntfy deep link uses root domain (no /api), while action URL and HTML form keep /api prefix.
        using var ntfyLink = await SendAsync(client, HttpMethod.Post, "/v1/me/channels", new { channel = "ntfy" }, null, ct);
        Assert.Equal(HttpStatusCode.Created, ntfyLink.StatusCode);
        var ntfyLinkBody = await ReadAsync(ntfyLink, ct);
        Assert.Equal($"ntfy://notification.iso.com.az/{ntfyLinkBody.Str("topic")}", ntfyLinkBody.Str("deep_link"));

        using var sent = await SendAsync(client, HttpMethod.Post, "/v1/notifications", new
        {
            @event = "approval.needed",
            recipient = new { user_id = "user-1" },
            content = new { title = "Approve", body = "Check subpath" },
            expires_at = clock.GetUtcNow().AddHours(1),
            actions = new[] { new { id = "approval_approve", label = new { az = "Təsdiqlə", en = "Approve" }, requires_confirmation = true } }
        }, "aihub", ct, "subpath-action-1");
        Assert.Equal(HttpStatusCode.Accepted, sent.StatusCode);

        await UntilAsync(() => Task.FromResult(ntfy.Messages.Any(m => m.Message.Title == "Approve")));
        var actionUrl = ntfy.Messages.Single(m => m.Message.Title == "Approve").Message.Buttons[0].Data!;
        Assert.StartsWith("https://notification.iso.com.az/api/v1/actions/", actionUrl, StringComparison.Ordinal);
        var tokenPath = actionUrl["https://notification.iso.com.az/api".Length..];

        using var actionPage = await client.GetAsync(tokenPath, ct);
        Assert.Equal(HttpStatusCode.OK, actionPage.StatusCode);
        var actionHtml = await actionPage.Content.ReadAsStringAsync(ct);
        Assert.Contains($"action=\"/api{tokenPath}\"", actionHtml, StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task AdminAccountsCrudEncryptsSecretsAndWhatsAppQrProxyEnforcesAdminAuthzAsync()
    {
        var ct = TestContext.Token;
        await using var database = await TestDatabase.CreateAsync(ct);
        using var env = new TestEnvironmentVariables(database.Connection, database.Path);
        var clock = new TestClock(new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero));
        var bridgeRequests = new ConcurrentQueue<(HttpMethod Method, string Path, string? Auth)>();
        await using var app = new TestHost(clock, [new CaptureTransport("whatsapp")], new ConcurrentQueue<(string, string)>(),
            async (request, _) =>
            {
                bridgeRequests.Enqueue((request.Method, request.RequestUri!.AbsolutePath, request.Headers.Authorization?.ToString()));
                return request.Method == HttpMethod.Delete
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"uid":"wa-admin","status":"disconnected"}""") }
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"uid":"wa-admin","status":"qr","qr":"data:image/png;base64,abc"}""") };
            });
        using var client = app.CreateClient();

        // User token and non-admin service token must be rejected (403 Forbidden).
        using (var userList = await SendAsync(client, HttpMethod.Get, "/v1/admin/accounts", null, null, ct))
            Assert.Equal(HttpStatusCode.Forbidden, userList.StatusCode);
        using (var sendOnly = new HttpRequestMessage(HttpMethod.Get, "/v1/admin/accounts"))
        {
            sendOnly.Headers.Add("X-Test-System", "aihub");
            sendOnly.Headers.Add("X-Test-Scope", "notify:send notify:read");
            using var sendOnlyReply = await client.SendAsync(sendOnly, ct);
            Assert.Equal(HttpStatusCode.Forbidden, sendOnlyReply.StatusCode);
        }
        using (var userQr = await SendAsync(client, HttpMethod.Post, "/v1/admin/whatsapp/wa-admin/qr", new { reset = false }, null, ct))
            Assert.Equal(HttpStatusCode.Forbidden, userQr.StatusCode);

        const string secretToken = "super-secret-bridge-token-999";
        using var created = await SendAsync(client, HttpMethod.Post, "/v1/admin/accounts", new
        {
            id = "wa-admin",
            owner_system = "aihub",
            channel = "whatsapp",
            name = "Primary WhatsApp",
            session = "wa-admin",
            credentials = new Dictionary<string, string> { ["Url"] = "http://bridge.test", ["Token"] = secretToken }
        }, "aihub", ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var createdRaw = await created.Content.ReadAsStringAsync(ct);
        Assert.DoesNotContain(secretToken, createdRaw, StringComparison.Ordinal);
        using var createdJson = JsonDocument.Parse(createdRaw);
        Assert.Equal("wa-admin", createdJson.RootElement.Str("id"));
        Assert.True(createdJson.RootElement.Prop("has_credentials").GetBoolean());

        // Verify database stores encrypted ciphertext, never plaintext secret.
        await using (var conn = new NpgsqlConnection(database.Connection))
        {
            await conn.OpenAsync(ct);
            await using var cmd = new NpgsqlCommand("select \"ConfigEncrypted\" from notify.\"ChannelAccounts\" where \"Id\" = 'wa-admin'", conn);
            var stored = (string?)await cmd.ExecuteScalarAsync(ct);
            Assert.NotNull(stored);
            Assert.StartsWith("v1:", stored, StringComparison.Ordinal);
            Assert.DoesNotContain(secretToken, stored, StringComparison.Ordinal);
        }

        // List & Get must never leak secrets.
        using var listed = await SendAsync(client, HttpMethod.Get, "/v1/admin/accounts", null, "aihub", ct);
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        Assert.DoesNotContain(secretToken, await listed.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);

        // WhatsApp QR / status / disconnect proxy uses decrypted DB credentials.
        using var qrReply = await SendAsync(client, HttpMethod.Post, "/v1/admin/whatsapp/wa-admin/qr", new { reset = true }, "aihub", ct);
        Assert.Equal(HttpStatusCode.OK, qrReply.StatusCode);
        var qrRaw = await qrReply.Content.ReadAsStringAsync(ct);
        Assert.Contains("data:image/png;base64,abc", qrRaw, StringComparison.Ordinal);
        Assert.DoesNotContain(secretToken, qrRaw, StringComparison.Ordinal);

        using var statusReply = await SendAsync(client, HttpMethod.Get, "/v1/admin/whatsapp/wa-admin/status", null, "aihub", ct);
        Assert.Equal(HttpStatusCode.OK, statusReply.StatusCode);
        using var disconnectReply = await SendAsync(client, HttpMethod.Delete, "/v1/admin/whatsapp/wa-admin", null, "aihub", ct);
        Assert.Equal(HttpStatusCode.OK, disconnectReply.StatusCode);

        Assert.Contains(bridgeRequests, r => r.Method == HttpMethod.Post && r.Path == "/sessions/wa-admin/link" && r.Auth == $"Bearer {secretToken}");
        Assert.Contains(bridgeRequests, r => r.Method == HttpMethod.Get && r.Path == "/sessions/wa-admin" && r.Auth == $"Bearer {secretToken}");
        Assert.Contains(bridgeRequests, r => r.Method == HttpMethod.Delete && r.Path == "/sessions/wa-admin" && r.Auth == $"Bearer {secretToken}");

        // Update without credentials preserves existing secret; Delete removes it.
        using var updated = await SendAsync(client, HttpMethod.Put, "/v1/admin/accounts/wa-admin", new { name = "Updated WA" }, "aihub", ct);
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        var updatedJson = await ReadAsync(updated, ct);
        Assert.Equal("Updated WA", updatedJson.Str("name"));
        Assert.True(updatedJson.Prop("has_credentials").GetBoolean());

        using var deleted = await SendAsync(client, HttpMethod.Delete, "/v1/admin/accounts/wa-admin", null, "aihub", ct);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        using var missing = await SendAsync(client, HttpMethod.Get, "/v1/admin/accounts/wa-admin", null, "aihub", ct);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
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

    private sealed class TestHost(TestClock clock, IReadOnlyList<IChannelTransport> transports,
        ConcurrentQueue<(string, string)> callbacks,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? customHttp = null)
        : WebApplicationFactory<Program>
    {
        public TestHost(TestClock clock, CaptureTransport fake, ConcurrentQueue<(string, string)> callbacks)
            : this(clock, [fake], callbacks) { }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(clock);
                services.RemoveAll<IChannelTransport>();
                foreach (var transport in transports)
                    services.AddSingleton(transport);
                services.RemoveAll<IHttpClientFactory>();
                services.AddSingleton<IHttpClientFactory>(new FakeHttpFactory(customHttp ?? (async (request, ct) =>
                {
                    callbacks.Enqueue((await request.Content!.ReadAsStringAsync(ct),
                        Assert.Single(request.Headers.GetValues("X-Notify-Signature"))));
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                })));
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
            var omitIssuer = Request.Headers["X-Test-No-Issuer"].ToString() == "1";
            var scope = Request.Headers["X-Test-Scope"].ToString();
            if (string.IsNullOrWhiteSpace(scope)) scope = "notify:send notify:read notify:admin";
            Claim[] claims = system.Length == 0
                ? (omitIssuer ? [new("sub", "user-1")] : [new("sub", "user-1"), new("iss", TestIssuer)])
                : [new("sub", "client-1"), new("azp", $"notify-client-{system}"),
                    new("preferred_username", $"service-account-notify-client-{system}"), new("scope", scope)];
            return Task.FromResult(AuthenticateResult.Success(new(new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name)), Scheme.Name)));
        }
    }

    private sealed class CaptureTransport(string channel = "whatsapp", bool inlineButtons = false) : IChannelTransport
    {
        public string Channel { get; } = channel;
        public ChannelCapabilities Capabilities { get; } = new(true, true, false, true, inlineButtons, 2048, 4096);
        public ConcurrentQueue<(string Account, TransportMessage Message)> Messages { get; } = new();

        public Task<SendResult> SendAsync(ChannelAccount account, string address, string deliveryId, TransportMessage message,
            CancellationToken cancellationToken)
        {
            Messages.Enqueue((account.Id, message));
            if (message.Text == "Retry this")
                return Task.FromResult(new SendResult(Code: "fake_timeout", Retryable: true));
            if (Channel == "email" && message.Text == "Fail primary")
                return Task.FromResult(new SendResult(Code: "permanent_failure", Retryable: false));
            return Task.FromResult(new SendResult(ProviderId: deliveryId));
        }
    }

    private sealed class TestEnvironmentVariables : IDisposable
    {
        private readonly Dictionary<string, string?> previous = [];

        public TestEnvironmentVariables(string database, string directory, bool includeEmail = false, bool includeNtfy = false,
            string? publicBaseUrl = null, string? ntfyPublicBaseUrl = null)
        {
            Set("ConnectionStrings__notifications", database);
            Set("Notifications__SigningKey", PolicyTests.TestKey);
            Set("Notifications__EncryptionKey", PolicyTests.TestKey);
            if (publicBaseUrl is not null) Set("Notifications__PublicBaseUrl", publicBaseUrl);
            if (ntfyPublicBaseUrl is not null) Set("Ntfy__PublicBaseUrl", ntfyPublicBaseUrl);
            Set("Notifications__KeyPath", Path.Combine(directory, "keys"));
            Set("Notifications__StoragePath", Path.Combine(directory, "files"));
            Set("Notifications__Roles", "Api,Worker");
            Set("Notifications__CallbackOrigins__aihub__0", "http://owner.test");
            Set("Notifications__CallbackOrigins__other__0", "http://owner.test");
            var nextAccount = 0;
            for (var index = 0; index < 2; index++)
            {
                var owner = index == 0 ? "aihub" : "other";
                var key = FormattableString.Invariant($"Notifications__Accounts__{nextAccount++}__");
                Set(key + "Id", $"wa-{owner}");
                Set(key + "OwnerSystem", owner);
                Set(key + "Channel", "whatsapp");
                Set($"Channels__wa-{owner}__InboundToken", "bridge-test");
            }
            if (includeEmail)
            {
                var key = FormattableString.Invariant($"Notifications__Accounts__{nextAccount++}__");
                Set(key + "Id", "email-main");
                Set(key + "Channel", "email");
                Set(key + "Address", "notify@iso.com.az");
            }
            if (includeNtfy)
            {
                var key = FormattableString.Invariant($"Notifications__Accounts__{nextAccount++}__");
                Set(key + "Id", "ntfy-main");
                Set(key + "Channel", "ntfy");
                Set(key + "Address", ntfyPublicBaseUrl ?? "https://ntfy.iso.com.az");
                Set("Channels__ntfy-main__Url", "https://ntfy.iso.com.az");
                if (ntfyPublicBaseUrl is not null) Set("Channels__ntfy-main__PublicBaseUrl", ntfyPublicBaseUrl);
                Set("Channels__ntfy-main__Token", "ntfy-test-token");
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
