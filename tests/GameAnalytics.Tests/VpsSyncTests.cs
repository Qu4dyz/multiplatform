using System.Net;
using System.Text.Json;
using GameAnalytics.Core.Entities;
using GameAnalytics.Infrastructure.Services;
using GameAnalytics.ML.Training;
using Xunit;

namespace GameAnalytics.Tests;

public class VpsSyncTests
{
    [Fact]
    public void VpsServerStatus_SerializationRoundtrip_WorksCorrectly()
    {
        var status = new VpsServerStatus
        {
            Status = "online",
            ActiveAlgorithm = "FastTree",
            Epoch = 25,
            TotalMatches = 500,
            TotalTeamStats = 1000,
            Accuracy = 0.942,
            AreaUnderRocCurve = 0.991,
            F1Score = 0.945,
            ModelFileExists = true,
            ModelFileSize = 40960
        };

        var json = JsonSerializer.Serialize(status);
        var deserialized = JsonSerializer.Deserialize<VpsServerStatus>(json);

        Assert.NotNull(deserialized);
        Assert.Equal("online", deserialized.Status);
        Assert.Equal(25, deserialized.Epoch);
        Assert.Equal(500, deserialized.TotalMatches);
        Assert.Equal(0.942, deserialized.Accuracy);
    }

    [Fact]
    public async Task VpsHttpSyncServer_ServesStatusAndModelOverHttp()
    {
        var testDir = Path.Combine(Path.GetTempPath(), $"vps_test_{Guid.NewGuid():N}");
        var modelsDir = Path.Combine(testDir, "models");
        Directory.CreateDirectory(modelsDir);

        var modelFile = Path.Combine(modelsDir, "fasttree_model.zip");
        await File.WriteAllBytesAsync(modelFile, new byte[] { 0x50, 0x4B, 0x03, 0x04, 0x14 });

        var dbFile = Path.Combine(testDir, "game_analytics.db");
        await File.WriteAllBytesAsync(dbFile, new byte[] { 0x53, 0x51, 0x4C, 0x69, 0x74, 0x65 });

        // Choose a free port
        var port = 5060;
        using var cts = new CancellationTokenSource();

        var server = new VpsHttpSyncServer(
            port: port,
            modelDirectory: modelsDir,
            databasePath: dbFile,
            statusProvider: () => new VpsServerStatus
            {
                Status = "online",
                Epoch = 10,
                TotalMatches = 200,
                Accuracy = 0.935
            },
            apiKey: "test-sync-key");

        try
        {
            server.Start(null, cts.Token);
            await Task.Delay(200);

            using var httpClient = new HttpClient();
            var syncService = new VpsSyncService(httpClient, new GameAnalytics.Infrastructure.Configuration.RiotApiOptions { VpsApiKey = "test-sync-key" });
            var baseUrl = $"http://127.0.0.1:{port}";

            // 1. Test status endpoint
            var status = await syncService.GetServerStatusAsync(baseUrl, cts.Token);
            Assert.NotNull(status);
            Assert.Equal("online", status.Status);
            Assert.Equal(10, status.Epoch);
            Assert.Equal(200, status.TotalMatches);

            // 2. Test download model
            var downloadedModel = Path.Combine(testDir, "downloaded_model.zip");
            var modelOk = await syncService.DownloadModelAsync(baseUrl, downloadedModel, cts.Token);
            Assert.True(modelOk);
            Assert.True(File.Exists(downloadedModel));
            Assert.Equal(5, new FileInfo(downloadedModel).Length);

            // 3. Test download database
            var downloadedDb = Path.Combine(testDir, "downloaded.db");
            var dbOk = await syncService.DownloadDatabaseAsync(baseUrl, downloadedDb, cts.Token);
            Assert.True(dbOk);
            Assert.True(File.Exists(downloadedDb));
            Assert.Equal(6, new FileInfo(downloadedDb).Length);
        }
        finally
        {
            server.Stop();
            cts.Cancel();
            try { Directory.Delete(testDir, true); } catch { }
        }
    }

    [Theory]
    [InlineData(null, "/api/database", 401)]
    [InlineData("wrong-key", "/api/database", 401)]
    [InlineData("test-sync-key", "/api/database", 200)]
    [InlineData(null, "/api/model", 401)]
    [InlineData("test-sync-key", "/api/model", 200)]
    [InlineData(null, "/api/status", 200)]
    public async Task VpsHttpSyncServer_RequiresApiKeyExceptForStatus(string? key, string path, int expected)
    {
        Assert.Equal(expected, await GetStatusCodeAsync(5061, serverKey: "test-sync-key", key, path));
    }

    [Fact]
    public async Task VpsHttpSyncServer_WithoutConfiguredKey_RejectsEveryKey()
    {
        Assert.Equal(401, await GetStatusCodeAsync(5062, serverKey: null, "", "/api/database"));
        Assert.Equal(401, await GetStatusCodeAsync(5062, serverKey: null, "anything", "/api/database"));
    }

    private static async Task<int> GetStatusCodeAsync(int port, string? serverKey, string? clientKey, string path)
    {
        var testDir = Path.Combine(Path.GetTempPath(), $"vps_auth_{Guid.NewGuid():N}");
        Directory.CreateDirectory(testDir);
        await File.WriteAllBytesAsync(Path.Combine(testDir, "fasttree_model.zip"), new byte[] { 1 });
        var dbFile = Path.Combine(testDir, "game_analytics.db");
        await File.WriteAllBytesAsync(dbFile, new byte[] { 1, 2 });

        using var cts = new CancellationTokenSource();
        var server = new VpsHttpSyncServer(port, testDir, dbFile, () => new VpsServerStatus { Status = "online" }, serverKey);
        try
        {
            server.Start(_ => { }, cts.Token);
            await Task.Delay(200);
            using var http = new HttpClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}{path}");
            if (clientKey != null) request.Headers.Add(VpsHttpSyncServer.ApiKeyHeader, clientKey);
            using var response = await http.SendAsync(request);
            return (int)response.StatusCode;
        }
        finally
        {
            server.Stop();
            cts.Cancel();
            try { Directory.Delete(testDir, true); } catch { }
        }
    }
}
