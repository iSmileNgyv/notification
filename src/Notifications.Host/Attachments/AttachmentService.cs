using System.Buffers;
using System.IO.Compression;
using System.Net;
using Notifications.Core;
using Notifications.Host.Persistence;

namespace Notifications.Host.Attachments;

internal interface IObjectStorage
{
    Task PutAsync(string id, byte[] content, CancellationToken ct);
    Task<byte[]> GetAsync(string id, CancellationToken ct);
    Task DeleteAsync(string id);
}

internal sealed class DiskObjectStorage(IConfiguration configuration) : IObjectStorage
{
    private readonly string root = Path.GetFullPath(configuration["Notifications:StoragePath"] ?? "data/attachments");

    public async Task PutAsync(string id, byte[] content, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(root);
        else Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await File.WriteAllBytesAsync(Path.Combine(root, id), content, ct);
    }

    public Task<byte[]> GetAsync(string id, CancellationToken ct) => File.ReadAllBytesAsync(Path.Combine(root, id), ct);

    public Task DeleteAsync(string id)
    {
        File.Delete(Path.Combine(root, id));
        return Task.CompletedTask;
    }
}

internal sealed class AttachmentService(IObjectStorage storage, IPrefixedIdGenerator ids, TimeProvider clock,
    ServiceConfiguration configuration, IHttpClientFactory clients, IConfiguration appConfig, IHostEnvironment environment)
{
    public const int MaxBytes = 20 * 1024 * 1024;
    public const int MaxFiles = 6;

    public async Task<StoredFile> StoreAsync(string system, Media media, CancellationToken ct)
    {
        var id = ids.Create("file");
        await storage.PutAsync(id, media.Bytes, ct);
        return new(id, system, media.Name, media.Mime, media.Bytes.Length, clock.GetUtcNow().AddDays(30));
    }

    public async Task<Media> ValidateAsync(string name, string? declared, byte[] bytes, int maxBytes, CancellationToken ct)
    {
        if (bytes.Length == 0 || bytes.Length > maxBytes) throw ApiProblem.Invalid("attachment_size");
        var mime = Sniff(bytes);
        if (mime is null || (declared is not null and not "" and not "application/octet-stream" &&
            !mime.Equals(declared.Split(';')[0].Trim(), StringComparison.OrdinalIgnoreCase)))
            throw ApiProblem.Invalid("attachment_type");
        await ScanAsync(bytes, ct);
        var safeName = new string(Path.GetFileName(name.Replace('\\', '/')).Where(ch => !char.IsControl(ch)).Take(120).ToArray());
        return new(string.IsNullOrWhiteSpace(safeName) ? "attachment" : safeName, mime, bytes);
    }

    public async Task<Media> DownloadAsync(string system, string url, string? name, int limit, CancellationToken ct)
    {
        var uri = configuration.AllowedUrl(url, "AttachmentOrigins", system);
        using var client = clients.CreateClient("trusted");
        using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode is HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
                throw new HttpRequestException("Attachment origin is unavailable.");
            throw ApiProblem.Invalid("attachment_download_failed");
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var bytes = await ReadBytesAsync(await response.Content.ReadAsStreamAsync(timeout.Token), limit, timeout.Token);
        return await ValidateAsync(name ?? Path.GetFileName(uri.LocalPath), response.Content.Headers.ContentType?.MediaType, bytes, limit, ct);
    }

    public async Task<Media> ReadStoredAsync(StoredFile record, CancellationToken ct) =>
        new(record.Name, record.Mime, await storage.GetAsync(record.Id, ct));

    public string SignedUrl(StoredFile record)
    {
        var expires = Math.Min(clock.GetUtcNow().AddMinutes(10).ToUnixTimeSeconds(), record.ExpiresAt.ToUnixTimeSeconds());
        return FormattableString.Invariant($"{configuration.PublicUrl}/v1/attachments/{record.Id}?expires={expires}&signature={Sign(record.Id, expires)}");
    }

    public bool ValidSignature(string id, long expires, string? signature) =>
        expires >= clock.GetUtcNow().ToUnixTimeSeconds() && Signatures.EqualsFixed(Sign(id, expires), signature);

    private string Sign(string id, long expires) =>
        Signatures.Digest(configuration.SigningKey, FormattableString.Invariant($"download:{id}:{expires}"));

    public static async Task<byte[]> ReadBytesAsync(Stream input, int limit, CancellationToken ct)
    {
        await using var stream = input;
        using var output = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            int amount;
            while ((amount = await stream.ReadAsync(buffer, ct)) != 0)
            {
                if (output.Length + amount > limit) throw ApiProblem.Invalid("attachment_size");
                await output.WriteAsync(buffer.AsMemory(0, amount), ct);
            }
            return output.ToArray();
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    internal static string? Sniff(byte[] bytes)
    {
        var data = bytes.AsSpan();
        if (data.StartsWith(new byte[] { 0xff, 0xd8, 0xff })) return "image/jpeg";
        if (data.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return "image/png";
        if (data.StartsWith("%PDF-"u8)) return "application/pdf";
        if (data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8)) return "image/gif";
        if (data.Length >= 12 && data.StartsWith("RIFF"u8) && data[8..].StartsWith("WEBP"u8)) return "image/webp";
        if (!data.StartsWith("PK\u0003\u0004"u8)) return null;
        try
        {
            using var zip = new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read);
            if (zip.Entries.Count > 5000 || zip.Entries.Sum(entry => (decimal)entry.Length) > 200 * 1024 * 1024 ||
                zip.GetEntry("[Content_Types].xml") is null ||
                zip.Entries.Any(entry => entry.FullName.EndsWith("vbaProject.bin", StringComparison.OrdinalIgnoreCase)))
                return null;
            if (zip.GetEntry("word/document.xml") is not null) return "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
            if (zip.GetEntry("xl/workbook.xml") is not null) return "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
            if (zip.GetEntry("ppt/presentation.xml") is not null) return "application/vnd.openxmlformats-officedocument.presentationml.presentation";
        }
        catch (InvalidDataException) { return null; }
        return null;
    }

    private async Task ScanAsync(byte[] bytes, CancellationToken ct)
    {
        var host = appConfig["Notifications:Antivirus:Host"];
        if (string.IsNullOrEmpty(host))
        {
            if (environment.IsDevelopment()) return;
            throw new ApiProblem(503, "attachment_scanner_unavailable");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var clamd = new System.Net.Sockets.TcpClient();
            await clamd.ConnectAsync(host, appConfig.GetValue("Notifications:Antivirus:Port", 3310), timeout.Token);
            await using var stream = clamd.GetStream();
            await stream.WriteAsync("zINSTREAM\0"u8.ToArray(), timeout.Token);
            var length = new byte[4];
            for (var offset = 0; offset < bytes.Length; offset += 65536)
            {
                var count = Math.Min(65536, bytes.Length - offset);
                System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(length, count);
                await stream.WriteAsync(length, timeout.Token);
                await stream.WriteAsync(bytes.AsMemory(offset, count), timeout.Token);
            }
            Array.Clear(length);
            await stream.WriteAsync(length, timeout.Token);
            using var reader = new StreamReader(stream, System.Text.Encoding.ASCII);
            var reply = await reader.ReadToEndAsync(timeout.Token);
            if (reply.Contains(" FOUND", StringComparison.Ordinal)) throw ApiProblem.Invalid("attachment_malware");
            if (!reply.StartsWith("stream: OK", StringComparison.Ordinal)) throw new ApiProblem(503, "attachment_scanner_unavailable");
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException ||
            ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new ApiProblem(503, "attachment_scanner_unavailable");
        }
    }
}
