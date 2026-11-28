using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GameAnalytics.Core.Entities;

namespace GameAnalytics.ML.Training;

public class VpsHttpSyncServer : IDisposable
{
    private static readonly JsonSerializerOptions StatusJsonOptions = new() { WriteIndented = true };

    private readonly int _port;
    private readonly string _modelDirectory;
    private readonly string _databasePath;
    private readonly Func<VpsServerStatus> _statusProvider;
    private readonly byte[]? _apiKey;
    private HttpListener? _listener;

    public const string ApiKeyHeader = "X-Api-Key";

    public VpsHttpSyncServer(
        int port,
        string modelDirectory,
        string databasePath,
        Func<VpsServerStatus> statusProvider,
        string? apiKey = null)
    {
        // No key configured = model and database endpoints stay closed (fail closed).
        _apiKey = string.IsNullOrWhiteSpace(apiKey) ? null : Encoding.UTF8.GetBytes(apiKey.Trim());
        _port = port;
        _modelDirectory = modelDirectory;
        _databasePath = databasePath;
        _statusProvider = statusProvider;
    }

    public void Start(Action<string>? logger = null, CancellationToken ct = default)
    {
        var log = logger ?? Console.WriteLine;

        try
        {
            _listener = new HttpListener();
            if (OperatingSystem.IsWindows())
            {
                _listener.Prefixes.Add($"http://localhost:{_port}/");
                _listener.Prefixes.Add($"http://127.0.0.1:{_port}/");
            }
            else
            {
                _listener.Prefixes.Add($"http://*:{_port}/");
            }
            _listener.Start();

            log($"[VPS Sync Server] HTTP сервер синхронізації запущено на порту {_port} (http://0.0.0.0:{_port}/)");
            _ = ListenLoopAsync(log, ct);
        }
        catch (Exception ex)
        {
            log($"[VPS Sync Server] Не вдалося запустити HTTP сервер на порту {_port}: {ex.Message}");
        }
    }

    private async Task ListenLoopAsync(Action<string> log, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener != null && _listener.IsListening)
        {
            try
            {
                var context = await _listener.GetContextAsync();
                _ = Task.Run(() => HandleRequestAsync(context, log), CancellationToken.None); // a started response finishes even during shutdown
            }
            catch (HttpListenerException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                log($"[VPS Sync Server] Помилка в циклі обробки запитів: {ex.Message}");
            }
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext context, Action<string> log)
    {
        var req = context.Request;
        var resp = context.Response;

        // Enable CORS
        resp.AddHeader("Access-Control-Allow-Origin", "*");
        resp.AddHeader("Access-Control-Allow-Methods", "GET, OPTIONS");
        resp.AddHeader("Access-Control-Allow-Headers", "Content-Type, " + ApiKeyHeader);

        if (req.HttpMethod.Equals("OPTIONS", StringComparison.OrdinalIgnoreCase))
        {
            resp.StatusCode = (int)HttpStatusCode.NoContent;
            resp.Close();
            return;
        }

        var path = req.Url?.AbsolutePath.TrimEnd('/').ToLowerInvariant() ?? string.Empty;

        try
        {
            if (path == "" || path == "/api/status" || path == "/api/health")
            {
                // Public on purpose: the VPS healthcheck timer polls it without a key.
                var status = _statusProvider();
                var json = JsonSerializer.Serialize(status, StatusJsonOptions);
                var bytes = Encoding.UTF8.GetBytes(json);

                resp.ContentType = "application/json; charset=utf-8";
                resp.ContentLength64 = bytes.Length;
                resp.StatusCode = (int)HttpStatusCode.OK;
                await resp.OutputStream.WriteAsync(bytes);
            }
            else if (!IsAuthorized(req))
            {
                resp.StatusCode = (int)HttpStatusCode.Unauthorized;
                log($"[VPS Sync Server] 401 {path} ← {req.RemoteEndPoint?.Address}");
            }
            else if (path == "/api/model" || path == "/api/model/m15")
            {
                await ServeModelFileAsync(resp, "fasttree_model.zip", req, log);
            }
            else if (path == "/api/model/m25")
            {
                await ServeModelFileAsync(resp, PredictionHorizons.ModelFileName(PredictionHorizons.Mid), req, log);
            }
            else if (path == "/api/model/m35")
            {
                await ServeModelFileAsync(resp, PredictionHorizons.ModelFileName(PredictionHorizons.Late), req, log);
            }
            else if (path == "/api/database")
            {
                if (File.Exists(_databasePath))
                {
                    resp.ContentType = "application/octet-stream";
                    resp.AddHeader("Content-Disposition", "attachment; filename=\"game_analytics.db\"");
                    using var fs = new FileStream(_databasePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    resp.ContentLength64 = fs.Length;
                    resp.StatusCode = (int)HttpStatusCode.OK;
                    await fs.CopyToAsync(resp.OutputStream);
                    log($"[VPS Sync Server] Успішно передано базу даних клієнту: {req.RemoteEndPoint?.Address}");
                }
                else
                {
                    resp.StatusCode = (int)HttpStatusCode.NotFound;
                    var msg = Encoding.UTF8.GetBytes("{\"error\": \"Database file not found yet.\"}");
                    resp.ContentType = "application/json";
                    await resp.OutputStream.WriteAsync(msg);
                }
            }
            else
            {
                resp.StatusCode = (int)HttpStatusCode.NotFound;
            }
        }
        catch (Exception ex)
        {
            log($"[VPS Sync Server] Помилка відправки відповіді {path}: {ex.Message}");
            try { resp.StatusCode = (int)HttpStatusCode.InternalServerError; } catch { }
        }
        finally
        {
            try { resp.Close(); } catch { }
        }
    }

    private bool IsAuthorized(HttpListenerRequest req)
    {
        var given = req.Headers[ApiKeyHeader];
        return _apiKey != null && given != null &&
               CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given.Trim()), _apiKey);
    }

    private async Task ServeModelFileAsync(
        HttpListenerResponse resp,
        string fileName,
        HttpListenerRequest req,
        Action<string> log)
    {
        var modelFile = Path.Combine(_modelDirectory, fileName);
        if (File.Exists(modelFile))
        {
            resp.ContentType = "application/zip";
            resp.AddHeader("Content-Disposition", $"attachment; filename=\"{fileName}\"");
            using var fs = File.OpenRead(modelFile);
            resp.ContentLength64 = fs.Length;
            resp.StatusCode = (int)HttpStatusCode.OK;
            await fs.CopyToAsync(resp.OutputStream);
            log($"[VPS Sync Server] Передано {fileName} → {req.RemoteEndPoint?.Address}");
        }
        else
        {
            resp.StatusCode = (int)HttpStatusCode.NotFound;
            var msg = Encoding.UTF8.GetBytes($"{{\"error\": \"Model file {fileName} not found yet.\"}}");
            resp.ContentType = "application/json";
            await resp.OutputStream.WriteAsync(msg);
        }
    }

    public void Stop()
    {
        try
        {
            _listener?.Stop();
            _listener?.Close();
        }
        catch { }
    }

    public void Dispose()
    {
        Stop();
        GC.SuppressFinalize(this);
    }
}
