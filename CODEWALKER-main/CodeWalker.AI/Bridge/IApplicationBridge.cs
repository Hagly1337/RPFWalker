// CodeWalker.AI/Bridge/IApplicationBridge.cs
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CodeWalker.AI.Security;

namespace CodeWalker.AI.Bridge
{
    public interface IApplicationBridge
    {
        bool IsGuiConnected { get; }
        Task<AppStatusSnapshot> GetStatusAsync(CancellationToken ct = default);
        Task<IReadOnlyList<OpenDocumentInfo>> GetOpenDocumentsAsync(CancellationToken ct = default);
        Task<ActiveArchiveSnapshot> GetActiveArchiveAsync(CancellationToken ct = default);
        Task<ApplicationSettingsSnapshot> GetSettingsAsync(CancellationToken ct = default);

        Task<bool> OpenArchiveInGuiAsync(string archivePath, CancellationToken ct = default);
        Task<bool> CloseArchiveInGuiAsync(string archivePath, CancellationToken ct = default);
        Task<bool> RefreshArchiveInGuiAsync(string archivePath, CancellationToken ct = default);

        Task<ViewerStateSnapshot> GetViewerStateAsync(CancellationToken ct = default);
        Task<ViewerModelInfoSnapshot> GetViewerModelInfoAsync(CancellationToken ct = default);
        Task<ViewerGeometryInfoSnapshot> GetViewerGeometryInfoAsync(CancellationToken ct = default);
        Task<IReadOnlyList<ViewerMaterialInfoSnapshot>> GetViewerMaterialsAsync(CancellationToken ct = default);
        Task<IReadOnlyList<ViewerTextureRefSnapshot>> GetViewerTexturesAsync(CancellationToken ct = default);
        Task<IReadOnlyList<ViewerShaderInfoSnapshot>> GetViewerShaderInfoAsync(CancellationToken ct = default);
        Task<ViewerCameraStateSnapshot> GetViewerCameraStateAsync(CancellationToken ct = default);
        Task<ViewerScreenshotResult> TakeViewerScreenshotAsync(string outputPath, int width, int height, bool includeBase64, CancellationToken ct = default);
        Task<ViewerStateSnapshot> LoadAssetInViewerAsync(string archivePath, string entryPath, string localFilePath, CancellationToken ct = default);
        Task<bool> UnloadViewerAssetAsync(CancellationToken ct = default);
        Task ReportAiActivityAsync(McpActivityEvent activity, CancellationToken ct = default) => Task.CompletedTask;
    }

    internal sealed class PipeBridgeRequest
    {
        public string Token { get; set; }
        public string Method { get; set; }
        public JsonElement? Params { get; set; }
    }

    internal sealed class PipeBridgeResponse
    {
        public bool Ok { get; set; }
        public string Error { get; set; }
        public JsonElement? Data { get; set; }
    }

    /// <summary>
    /// Runs inside RPF Walker.exe and dispatches incoming Named Pipe requests from external
    /// STDIO MCP servers to the live WPF IApplicationBridge without blocking the UI thread.
    /// </summary>
    public sealed class NamedPipeApplicationBridgeServer : IDisposable
    {
        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        };

        private readonly string pipeName;
        private readonly string authToken;
        private readonly IApplicationBridge target;
        private readonly CancellationTokenSource cts = new CancellationTokenSource();
        private Task acceptLoopTask;
        private bool disposed;

        public string PipeName => pipeName;
        public bool IsRunning => acceptLoopTask != null && !acceptLoopTask.IsCompleted && !disposed;

        public NamedPipeApplicationBridgeServer(IApplicationBridge target, string pipeName = null, string authToken = null)
        {
            this.target = target ?? throw new ArgumentNullException(nameof(target));
            this.pipeName = string.IsNullOrWhiteSpace(pipeName) ? McpSecurityPolicy.GetDefaultPipeName() : pipeName;
            this.authToken = string.IsNullOrWhiteSpace(authToken) ? McpSecurityPolicy.GetOrCreateLocalTokenFile() : authToken;
        }

        public void Start()
        {
            if (acceptLoopTask != null) return;
            acceptLoopTask = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (!cts.IsCancellationRequested)
            {
                NamedPipeServerStream server = null;
                try
                {
                    server = new NamedPipeServerStream(
                        pipeName,
                        PipeDirection.InOut,
                        NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                    await server.WaitForConnectionAsync(cts.Token).ConfigureAwait(false);
                    var clientStream = server;
                    server = null;
                    _ = Task.Run(() => HandleClientAsync(clientStream, cts.Token));
                }
                catch (OperationCanceledException)
                {
                    server?.Dispose();
                    break;
                }
                catch
                {
                    server?.Dispose();
                    try { await Task.Delay(250, cts.Token).ConfigureAwait(false); } catch { break; }
                }
            }
        }

        private async Task HandleClientAsync(NamedPipeServerStream stream, CancellationToken ct)
        {
            using (stream)
            using (var reader = new StreamReader(stream, new UTF8Encoding(false), false, 8192, leaveOpen: true))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false), 8192, leaveOpen: true) { AutoFlush = true })
            {
                try
                {
                    var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(line)) return;

                    var req = JsonSerializer.Deserialize<PipeBridgeRequest>(line, JsonOptions);
                    if (req == null || string.IsNullOrWhiteSpace(req.Method))
                    {
                        await WriteResponseAsync(writer, false, null, "Malformed bridge request.").ConfigureAwait(false);
                        return;
                    }

                    if (!ValidateToken(req.Token))
                    {
                        await WriteResponseAsync(writer, false, null, "Unauthorized bridge token.").ConfigureAwait(false);
                        return;
                    }

                    var result = await DispatchAsync(req.Method, req.Params, ct).ConfigureAwait(false);
                    await WriteResponseAsync(writer, true, result, null).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    await WriteResponseAsync(writer, false, null, "Operation cancelled.").ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    await WriteResponseAsync(writer, false, null, ex.Message).ConfigureAwait(false);
                }
            }
        }

        private bool ValidateToken(string supplied)
        {
            if (string.IsNullOrWhiteSpace(authToken)) return true;
            if (string.IsNullOrWhiteSpace(supplied)) return false;
            var a = Encoding.UTF8.GetBytes(authToken);
            var b = Encoding.UTF8.GetBytes(supplied);
            return a.Length == b.Length && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(a, b);
        }

        private async Task<object> DispatchAsync(string method, JsonElement? p, CancellationToken ct)
        {
            static string Str(JsonElement? el, string prop) =>
                el.HasValue && el.Value.ValueKind == JsonValueKind.Object && el.Value.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
                    ? v.GetString()
                    : null;
            static int Int(JsonElement? el, string prop, int def) =>
                el.HasValue && el.Value.ValueKind == JsonValueKind.Object && el.Value.TryGetProperty(prop, out var v) && v.TryGetInt32(out var n)
                    ? n
                    : def;
            static bool Bool(JsonElement? el, string prop, bool def) =>
                el.HasValue && el.Value.ValueKind == JsonValueKind.Object && el.Value.TryGetProperty(prop, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False)
                    ? v.GetBoolean()
                    : def;

            return method switch
            {
                "ping" => new { ok = true, guiConnected = target.IsGuiConnected },
                "app.status" => await target.GetStatusAsync(ct).ConfigureAwait(false),
                "app.documents" => await target.GetOpenDocumentsAsync(ct).ConfigureAwait(false),
                "app.activeArchive" => await target.GetActiveArchiveAsync(ct).ConfigureAwait(false),
                "app.settings" => await target.GetSettingsAsync(ct).ConfigureAwait(false),
                "app.openArchive" => await target.OpenArchiveInGuiAsync(Str(p, "archivePath"), ct).ConfigureAwait(false),
                "app.closeArchive" => await target.CloseArchiveInGuiAsync(Str(p, "archivePath"), ct).ConfigureAwait(false),
                "app.refreshArchive" => await target.RefreshArchiveInGuiAsync(Str(p, "archivePath"), ct).ConfigureAwait(false),
                "viewer.state" => await target.GetViewerStateAsync(ct).ConfigureAwait(false),
                "viewer.modelInfo" => await target.GetViewerModelInfoAsync(ct).ConfigureAwait(false),
                "viewer.geometry" => await target.GetViewerGeometryInfoAsync(ct).ConfigureAwait(false),
                "viewer.materials" => await target.GetViewerMaterialsAsync(ct).ConfigureAwait(false),
                "viewer.textures" => await target.GetViewerTexturesAsync(ct).ConfigureAwait(false),
                "viewer.shaders" => await target.GetViewerShaderInfoAsync(ct).ConfigureAwait(false),
                "viewer.camera" => await target.GetViewerCameraStateAsync(ct).ConfigureAwait(false),
                "viewer.screenshot" => await target.TakeViewerScreenshotAsync(
                    Str(p, "outputPath"), Int(p, "width", 1024), Int(p, "height", 1024), Bool(p, "includeBase64", false), ct).ConfigureAwait(false),
                "viewer.loadAsset" => await target.LoadAssetInViewerAsync(
                    Str(p, "archivePath"), Str(p, "entryPath"), Str(p, "localFilePath"), ct).ConfigureAwait(false),
                "viewer.unload" => await target.UnloadViewerAssetAsync(ct).ConfigureAwait(false),
                "app.aiActivity" => await HandleAiActivityAsync(p, ct).ConfigureAwait(false),
                _ => throw new NotSupportedException("Unknown bridge method: " + method)
            };
        }

        private async Task<bool> HandleAiActivityAsync(JsonElement? p, CancellationToken ct)
        {
            if (p.HasValue)
            {
                var ev = JsonSerializer.Deserialize<McpActivityEvent>(p.Value.GetRawText(), JsonOptions);
                if (ev != null)
                    await target.ReportAiActivityAsync(ev, ct).ConfigureAwait(false);
            }
            return true;
        }

        private static async Task WriteResponseAsync(StreamWriter writer, bool ok, object data, string error)
        {
            var payload = new
            {
                ok,
                error,
                data
            };
            await writer.WriteLineAsync(JsonSerializer.Serialize(payload, JsonOptions)).ConfigureAwait(false);
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            try { cts.Cancel(); } catch { }
            try { cts.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// Strict live-GUI bridge client used by CodeWalker.McpServer (headless = false always).
    /// Proxies every request to the running RPF Walker.exe GUI via authenticated Named Pipe.
    /// Never falls back to headless/standalone execution.
    /// </summary>
    public sealed class NamedPipeApplicationBridgeClient : IApplicationBridge
    {
        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        };

        private readonly string pipeName;
        private readonly string authToken;
        private readonly int connectTimeoutMs;
        private volatile bool lastConnected;

        public NamedPipeApplicationBridgeClient(
            string pipeName = null,
            string authToken = null,
            int connectTimeoutMs = 1000)
        {
            this.pipeName = string.IsNullOrWhiteSpace(pipeName) ? McpSecurityPolicy.GetDefaultPipeName() : pipeName;
            this.authToken = string.IsNullOrWhiteSpace(authToken) ? McpSecurityPolicy.GetOrCreateLocalTokenFile() : authToken;
            this.connectTimeoutMs = Math.Clamp(connectTimeoutMs, 100, 15000);
        }

        public bool IsGuiConnected => lastConnected;

        public async Task<bool> ProbeAsync(CancellationToken ct = default)
        {
            var res = await TryCallAsync<JsonElement>("ping", null, ct).ConfigureAwait(false);
            lastConnected = res.Success;
            return res.Success;
        }

        private async Task<T> RequireCallAsync<T>(string method, object parameters, CancellationToken ct)
        {
            var res = await TryCallAsync<T>(method, parameters, ct).ConfigureAwait(false);
            if (!res.Success)
            {
                throw new InvalidOperationException(
                    $"RPF Walker GUI is not connected (headless=false). Bridge call '{method}' failed: {res.Error}");
            }
            return res.Value;
        }

        private async Task<(bool Success, T Value, string Error)> TryCallAsync<T>(string method, object parameters, CancellationToken ct)
        {
            try
            {
                using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(connectTimeoutMs);
                await client.ConnectAsync(timeoutCts.Token).ConfigureAwait(false);

                using var writer = new StreamWriter(client, new UTF8Encoding(false), 8192, leaveOpen: true) { AutoFlush = true };
                using var reader = new StreamReader(client, new UTF8Encoding(false), false, 8192, leaveOpen: true);

                var payload = JsonSerializer.Serialize(new { token = authToken, method, @params = parameters }, JsonOptions);
                await writer.WriteLineAsync(payload).ConfigureAwait(false);
                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(line))
                {
                    lastConnected = false;
                    return (false, default, "Empty bridge response.");
                }

                var resp = JsonSerializer.Deserialize<PipeBridgeResponse>(line, JsonOptions);
                if (resp == null)
                {
                    lastConnected = false;
                    return (false, default, "Invalid bridge response JSON.");
                }

                if (!resp.Ok)
                {
                    if (resp.Error?.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase) == true)
                        lastConnected = false;
                    return (false, default, resp.Error ?? "Bridge call failed.");
                }

                lastConnected = true;
                if (!resp.Data.HasValue || resp.Data.Value.ValueKind == JsonValueKind.Null)
                {
                    return (true, default, null);
                }

                var val = JsonSerializer.Deserialize<T>(resp.Data.Value.GetRawText(), JsonOptions);
                return (true, val, null);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                lastConnected = false;
                return (false, default, "RPF Walker GUI bridge pipe is unreachable.");
            }
        }

        public Task<AppStatusSnapshot> GetStatusAsync(CancellationToken ct = default) =>
            RequireCallAsync<AppStatusSnapshot>("app.status", null, ct);

        public async Task<IReadOnlyList<OpenDocumentInfo>> GetOpenDocumentsAsync(CancellationToken ct = default) =>
            await RequireCallAsync<List<OpenDocumentInfo>>("app.documents", null, ct).ConfigureAwait(false) ?? new List<OpenDocumentInfo>();

        public Task<ActiveArchiveSnapshot> GetActiveArchiveAsync(CancellationToken ct = default) =>
            RequireCallAsync<ActiveArchiveSnapshot>("app.activeArchive", null, ct);

        public Task<ApplicationSettingsSnapshot> GetSettingsAsync(CancellationToken ct = default) =>
            RequireCallAsync<ApplicationSettingsSnapshot>("app.settings", null, ct);

        public Task<bool> OpenArchiveInGuiAsync(string archivePath, CancellationToken ct = default) =>
            RequireCallAsync<bool>("app.openArchive", new { archivePath }, ct);

        public Task<bool> CloseArchiveInGuiAsync(string archivePath, CancellationToken ct = default) =>
            RequireCallAsync<bool>("app.closeArchive", new { archivePath }, ct);

        public Task<bool> RefreshArchiveInGuiAsync(string archivePath, CancellationToken ct = default) =>
            RequireCallAsync<bool>("app.refreshArchive", new { archivePath }, ct);

        public Task<ViewerStateSnapshot> GetViewerStateAsync(CancellationToken ct = default) =>
            RequireCallAsync<ViewerStateSnapshot>("viewer.state", null, ct);

        public Task<ViewerModelInfoSnapshot> GetViewerModelInfoAsync(CancellationToken ct = default) =>
            RequireCallAsync<ViewerModelInfoSnapshot>("viewer.modelInfo", null, ct);

        public Task<ViewerGeometryInfoSnapshot> GetViewerGeometryInfoAsync(CancellationToken ct = default) =>
            RequireCallAsync<ViewerGeometryInfoSnapshot>("viewer.geometry", null, ct);

        public async Task<IReadOnlyList<ViewerMaterialInfoSnapshot>> GetViewerMaterialsAsync(CancellationToken ct = default) =>
            await RequireCallAsync<List<ViewerMaterialInfoSnapshot>>("viewer.materials", null, ct).ConfigureAwait(false) ?? new List<ViewerMaterialInfoSnapshot>();

        public async Task<IReadOnlyList<ViewerTextureRefSnapshot>> GetViewerTexturesAsync(CancellationToken ct = default) =>
            await RequireCallAsync<List<ViewerTextureRefSnapshot>>("viewer.textures", null, ct).ConfigureAwait(false) ?? new List<ViewerTextureRefSnapshot>();

        public async Task<IReadOnlyList<ViewerShaderInfoSnapshot>> GetViewerShaderInfoAsync(CancellationToken ct = default) =>
            await RequireCallAsync<List<ViewerShaderInfoSnapshot>>("viewer.shaders", null, ct).ConfigureAwait(false) ?? new List<ViewerShaderInfoSnapshot>();

        public Task<ViewerCameraStateSnapshot> GetViewerCameraStateAsync(CancellationToken ct = default) =>
            RequireCallAsync<ViewerCameraStateSnapshot>("viewer.camera", null, ct);

        public Task<ViewerScreenshotResult> TakeViewerScreenshotAsync(string outputPath, int width, int height, bool includeBase64, CancellationToken ct = default) =>
            RequireCallAsync<ViewerScreenshotResult>("viewer.screenshot", new { outputPath, width, height, includeBase64 }, ct);

        public Task<ViewerStateSnapshot> LoadAssetInViewerAsync(string archivePath, string entryPath, string localFilePath, CancellationToken ct = default) =>
            RequireCallAsync<ViewerStateSnapshot>("viewer.loadAsset", new { archivePath, entryPath, localFilePath }, ct);

        public Task<bool> UnloadViewerAssetAsync(CancellationToken ct = default) =>
            RequireCallAsync<bool>("viewer.unload", null, ct);

        public async Task ReportAiActivityAsync(McpActivityEvent activity, CancellationToken ct = default)
        {
            if (activity == null) return;
            try { await RequireCallAsync<bool>("app.aiActivity", activity, ct).ConfigureAwait(false); } catch { }
        }
    }
}
