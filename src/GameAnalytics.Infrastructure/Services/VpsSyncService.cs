using System.Net.Http.Json;
using System.Text.Json;
using GameAnalytics.Core.Entities;
using GameAnalytics.Core.Interfaces;
using GameAnalytics.Infrastructure.Configuration;

namespace GameAnalytics.Infrastructure.Services;

public class VpsSyncService : IVpsSyncService
{
    private static readonly JsonSerializerOptions ReadOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly HttpClient _httpClient;
    private readonly RiotApiOptions? _options;

    public VpsSyncService(HttpClient httpClient, RiotApiOptions? options = null)
    {
        _httpClient = httpClient;
        _options = options;
    }

    // Key is read per request so a key changed in settings applies without restart.
    private Task<HttpResponseMessage> GetAsync(string url, HttpCompletionOption completion, CancellationToken ct)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        var key = _options?.VpsApiKey;
        if (!string.IsNullOrWhiteSpace(key))
            request.Headers.TryAddWithoutValidation("X-Api-Key", key.Trim());
        return _httpClient.SendAsync(request, completion, ct);
    }

    public async Task<VpsServerStatus?> GetServerStatusAsync(string vpsBaseUrl, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(vpsBaseUrl)) return null;

        var url = $"{vpsBaseUrl.TrimEnd('/')}/api/status";
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));

            var response = await GetAsync(url, HttpCompletionOption.ResponseContentRead, cts.Token);
            if (!response.IsSuccessStatusCode) return null;

            var json = await response.Content.ReadAsStringAsync(cts.Token);
            return JsonSerializer.Deserialize<VpsServerStatus>(json, ReadOptions);
        }
        catch
        {
            return null;
        }
    }

    public async Task<bool> DownloadModelAsync(string vpsBaseUrl, string targetFilePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(vpsBaseUrl)) return false;

        var url = $"{vpsBaseUrl.TrimEnd('/')}/api/model";
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(30));

            var response = await GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!response.IsSuccessStatusCode) return false;

            var targetDir = Path.GetDirectoryName(targetFilePath);
            if (!string.IsNullOrEmpty(targetDir) && !Directory.Exists(targetDir))
            {
                Directory.CreateDirectory(targetDir);
            }

            var tempFile = $"{targetFilePath}.tmp_{Guid.NewGuid():N}";
            await using (var remoteStream = await response.Content.ReadAsStreamAsync(cts.Token))
            await using (var fileStream = new FileStream(tempFile, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await remoteStream.CopyToAsync(fileStream, cts.Token);
            }

            if (File.Exists(targetFilePath))
            {
                File.Delete(targetFilePath);
            }
            File.Move(tempFile, targetFilePath);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> DownloadDatabaseAsync(string vpsBaseUrl, string targetFilePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(vpsBaseUrl)) return false;

        var url = $"{vpsBaseUrl.TrimEnd('/')}/api/database";
        try
        {
            // 45 s covers the handshake only; a multi-GB body gets its own, much longer budget.
            HttpResponseMessage response;
            using (var headersCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                headersCts.CancelAfter(TimeSpan.FromSeconds(45));
                response = await GetAsync(url, HttpCompletionOption.ResponseHeadersRead, headersCts.Token);
            }
            using var responseScope = response;
            if (!response.IsSuccessStatusCode) return false;

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromMinutes(30));

            var targetDir = Path.GetDirectoryName(targetFilePath);
            if (!string.IsNullOrEmpty(targetDir) && !Directory.Exists(targetDir))
            {
                Directory.CreateDirectory(targetDir);
            }

            var tempFile = $"{targetFilePath}.tmp_{Guid.NewGuid():N}";
            try
            {
                await using (var remoteStream = await response.Content.ReadAsStreamAsync(cts.Token))
                await using (var fileStream = new FileStream(tempFile, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    await remoteStream.CopyToAsync(fileStream, cts.Token);
                }
            }
            catch
            {
                // Don't leave a partial multi-GB download behind.
                if (File.Exists(tempFile)) File.Delete(tempFile);
                throw;
            }

            if (File.Exists(targetFilePath))
            {
                File.Delete(targetFilePath);
            }
            File.Move(tempFile, targetFilePath);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
