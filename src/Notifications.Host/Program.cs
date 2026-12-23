using Microsoft.AspNetCore.DataProtection;
using System.Net;
using System.Net.Sockets;
using System.Threading.RateLimiting;
using JasperFx.CodeGeneration;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Notifications.Core;
using Notifications.Host;
using Notifications.Host.Attachments;
using Notifications.Host.Features.Admin;
using Notifications.Host.Features.Inbound;
using Notifications.Host.Features.Registry;
using Notifications.Host.Features.Sending;
using Notifications.Host.Features.Users;
using Notifications.Host.Persistence;
using Notifications.Host.Transports;
using Notifications.Host.Workers;
using Npgsql;
using Wolverine;
using Wolverine.EntityFrameworkCore;
using Wolverine.Postgresql;

string[] clientScopes = ["send", "read", "admin"];
var builder = WebApplication.CreateBuilder(args);
var connection = builder.Configuration.GetConnectionString("notifications")
    ?? throw new InvalidOperationException("Set ConnectionStrings:notifications.");
var roles = (builder.Configuration["Notifications:Roles"] ?? "Api,Worker").Split(',', StringSplitOptions.TrimEntries);
var developmentPrivateHosts = builder.Environment.IsDevelopment()
    ? builder.Configuration.GetSection("Notifications:DevelopmentPrivateHosts").Get<string[]>() ?? [] : [];
var runsWorker = roles.Contains("Worker", StringComparer.Ordinal);
var runsApi = roles.Contains("Api", StringComparer.Ordinal);
if (!runsApi && !runsWorker) throw new InvalidOperationException("Set Notifications:Roles to Api, Worker, or both.");

builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 32 * 1024 * 1024);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<IPrefixedIdGenerator, PrefixedIdGenerator>();
builder.Services.AddSingleton<ServiceConfiguration>();
builder.Services.AddSingleton<AccountCipher>();
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connection));
builder.Services.AddSingleton<DatabaseLocks>();
builder.Services.AddSingleton<WorkerSignal>();
builder.Services.AddDbContextWithWolverineIntegration<NotificationsDb>(options => options.UseNpgsql(connection));
builder.Host.UseWolverine(options =>
{
    options.PersistMessagesWithPostgresql(connection, "wolverine");
    options.UseEntityFrameworkCoreTransactions();
    options.CodeGeneration.TypeLoadMode = TypeLoadMode.Dynamic;
    options.LocalQueue("notifications-wake").UseDurableInbox();
    options.PublishMessage<NotificationsQueued>().ToLocalQueue("notifications-wake");
});

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
{
    options.Authority = builder.Configuration["Authentication:Authority"];
    options.Audience = "notifications";
    options.MapInboundClaims = false;
    options.RequireHttpsMetadata = !builder.Environment.IsDevelopment() ||
        builder.Configuration.GetValue("Authentication:RequireHttpsMetadata", true);
});
builder.Services.AddAuthorization(options =>
{
    foreach (var scope in clientScopes)
        options.AddPolicy(scope, policy => policy.RequireAuthenticatedUser()
            .RequireAssertion(context => context.Resource is HttpContext http && Identity.HasScope(http, $"notify:{scope}")));
    options.AddPolicy("user", policy => policy.RequireAuthenticatedUser()
        .RequireAssertion(context => context.Resource is HttpContext http && Identity.IsUser(http)));
});
builder.Services.AddRateLimiter(options =>
{
    options.GlobalLimiter = PartitionedRateLimiter.CreateChained(
        CreateLimit(TimeSpan.FromSeconds(1), 50), CreateLimit(TimeSpan.FromMinutes(1), 1000));
    options.AddPolicy("user-test", context =>
        RateLimitPartition.GetFixedWindowLimiter(Identity.User(context), _ => Limit(TimeSpan.FromMinutes(1), 5)));
    options.AddPolicy("user-link", context =>
        RateLimitPartition.GetFixedWindowLimiter(Identity.User(context), _ => Limit(TimeSpan.FromMinutes(1), 5)));
    options.RejectionStatusCode = 429;
    options.OnRejected = async (context, _) =>
    {
        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retry))
            context.HttpContext.Response.Headers.RetryAfter = ((int)Math.Ceiling(retry.TotalSeconds))
                .ToString(System.Globalization.CultureInfo.InvariantCulture);
        await Results.Problem(statusCode: 429, title: "rate_limited",
            extensions: new Dictionary<string, object?> { ["code"] = "rate_limited" }).ExecuteAsync(context.HttpContext);
    };
});

builder.Services.AddDataProtection().SetApplicationName("notifications")
    .PersistKeysToFileSystem(new DirectoryInfo(builder.Configuration["Notifications:KeyPath"] ?? "data/keys"));
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<Problems>();
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
});
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.PropertyNamingPolicy = Wire.Json.PropertyNamingPolicy;
    options.SerializerOptions.DefaultIgnoreCondition = Wire.Json.DefaultIgnoreCondition;
    options.SerializerOptions.UnmappedMemberHandling = Wire.Json.UnmappedMemberHandling;
});

builder.Services.AddHttpClient("provider", client => client.Timeout = TimeSpan.FromSeconds(50))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false }).RemoveAllLoggers();
builder.Services.AddHttpClient("trusted", client => client.Timeout = TimeSpan.FromSeconds(15))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseProxy = false,
        ConnectCallback = async (context, ct) =>
        {
            var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct);
            foreach (var address in addresses.Where(ip => ServiceConfiguration.PublicIp(ip) ||
                (builder.Environment.IsDevelopment() && (IPAddress.IsLoopback(ip) ||
                    developmentPrivateHosts.Contains(context.DnsEndPoint.Host, StringComparer.OrdinalIgnoreCase)))))
            {
                var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(address, context.DnsEndPoint.Port, ct);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch (SocketException) { socket.Dispose(); }
                catch { socket.Dispose(); throw; }
            }
            throw new HttpRequestException("Unable to connect to an allowed address.");
        }
    }).RemoveAllLoggers();
builder.Services.AddSingleton<IObjectStorage, DiskObjectStorage>();
builder.Services.AddSingleton<AttachmentService>();
builder.Services.AddSingleton<TelegramTransport>();
builder.Services.AddSingleton<EmailTransport>();
builder.Services.AddSingleton<NtfyTransport>();
builder.Services.AddSingleton<IChannelTransport>(sp => sp.GetRequiredService<TelegramTransport>());
builder.Services.AddSingleton<IChannelTransport>(sp => sp.GetRequiredService<EmailTransport>());
builder.Services.AddSingleton<IChannelTransport>(sp => sp.GetRequiredService<NtfyTransport>());
builder.Services.AddSingleton<IChannelTransport, WhatsAppTransport>();
builder.Services.AddSingleton<TransportRegistry>();
builder.Services.AddScoped<QueueWriter>();
builder.Services.AddSingleton<NoticeDocuments>();
builder.Services.AddScoped<AcceptanceService>();
builder.Services.AddScoped<AccountAdminService>();
builder.Services.AddScoped<LinkService>();
builder.Services.AddScoped<ActionDispatchService>();
builder.Services.AddScoped<InboundService>();
builder.Services.AddScoped<JobExecutor>();
builder.Services.AddScoped<DeliveryJobs>();
builder.Services.AddScoped<CallbackJobs>();
if (runsWorker)
{
    builder.Services.AddHostedService<NotificationWorker>();
    builder.Services.AddHostedService<TelegramPolling>();
}

var app = builder.Build();
var config = app.Services.GetRequiredService<ServiceConfiguration>();
var cipher = app.Services.GetRequiredService<AccountCipher>();
if (config.SigningKey.Length < 32 || config.Accounts.Select(account => account.Id).Distinct(StringComparer.Ordinal).Count() != config.Accounts.Length)
    throw new InvalidOperationException("Notifications signing key or account configuration is invalid.");
if (!app.Environment.IsDevelopment() && !cipher.IsConfigured)
    throw new InvalidOperationException("Set Notifications:EncryptionKey (at least 32 characters).");
await DatabaseSchema.InitializeAsync(app.Services, CancellationToken.None);
await AccountAdminService.SyncCacheAsync(app.Services, CancellationToken.None);
app.MapGet("/health", async (NotificationsDb db, CancellationToken ct) =>
    await db.Database.CanConnectAsync(ct) ? Results.Ok() : Results.StatusCode(503)).AllowAnonymous();

if (runsApi)
{
    app.UseForwardedHeaders();
    app.UseExceptionHandler();
    app.UseStatusCodePages(context => Results.Problem(statusCode: context.HttpContext.Response.StatusCode,
        extensions: new Dictionary<string, object?> { ["code"] = "request_failed",
            ["trace_id"] = context.HttpContext.TraceIdentifier }).ExecuteAsync(context.HttpContext));
    app.UseAuthentication();
    app.UseAuthorization();
    app.UseRateLimiter();
    var api = app.MapGroup("/v1");
    api.MapSending();
    api.MapRegistry();
    api.MapAdmin();
    api.MapUsers();
    api.MapInbound();
    api.MapActions();
    api.MapAttachments();
}
await app.RunAsync();

static PartitionedRateLimiter<HttpContext> CreateLimit(TimeSpan period, int permits) =>
    PartitionedRateLimiter.Create<HttpContext, string>(context => Identity.Client(context) is { } system
        ? RateLimitPartition.GetFixedWindowLimiter(system, _ => Limit(period, permits))
        : RateLimitPartition.GetNoLimiter("anonymous"));

static FixedWindowRateLimiterOptions Limit(TimeSpan period, int permits) =>
    new() { PermitLimit = permits, Window = period, QueueLimit = 0 };

public partial class Program;
