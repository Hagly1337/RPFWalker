// CodeWalker.AI/Bridge/IApplicationBridge.cs
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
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

        /// <summary>Re-checks the GUI connection when the cached <see cref="IsGuiConnected"/> flag is false.</summary>
        Task<bool> EnsureGuiConnectedAsync(CancellationToken ct = default) => Task.FromResult(IsGuiConnected);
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

        private const int ListenerCount = 4;

        private readonly string pipeName;
        private readonly string explicitAuthToken;
        private readonly IApplicationBridge target;
        private readonly CancellationTokenSource cts = new CancellationTokenSource();
        private readonly CancellationToken shutdownToken;
        private volatile string authToken;
        private Task[] acceptLoops;
        private volatile bool disposed;

        public string PipeName => pipeName;
        public bool IsRunning => acceptLoops != null && !disposed && Array.Exists(acceptLoops, t => !t.IsCompleted);

        public NamedPipeApplicationBridgeServer(IApplicationBridge target, string pipeName = null, string authToken = null)
        {
            this.target = target ?? throw new ArgumentNullException(nameof(target));
            this.pipeName = string.IsNullOrWhiteSpace(pipeName) ? McpSecurityPolicy.GetDefaultPipeName() : pipeName;
            explicitAuthToken = string.IsNullOrWhiteSpace(authToken) ? null : authToken;
            this.authToken = explicitAuthToken ?? McpSecurityPolicy.GetOrCreateLocalTokenFile();
            shutdownToken = cts.Token;
        }

        /// <summary>Why <see cref="Start"/> returned false (e.g. another RPF Walker instance owns the pipe name).</summary>
        public string LastError { get; private set; }

        public bool Start()
        {
            if (disposed) return false;
            if (acceptLoops != null) return true;

            // The first instance is created with FirstPipeInstance: if a second RPF Walker window already owns
            // this pipe name, both processes used to accept connections under the same name and each STDIO
            // bridge call landed in a random process (open_archive in one window, viewer_get_state in the other).
            NamedPipeServerStream first;
            try
            {
                first = CreateServerInstance(firstInstance: true);
            }
            catch (Exception ex)
            {
                LastError = ex is UnauthorizedAccessException || ex is IOException
                    ? $"Pipe '{pipeName}' is already owned by another process (another RPF Walker instance?): {ex.Message}"
                    : ex.Message;
                return false;
            }

            // Several instances wait for connections at once. With a single instance there is a window after
            // every accepted client (until the next instance is created) in which concurrent STDIO hosts or
            // the probe of a freshly started `RPF Walker.exe --mcp` find no listening instance and give up
            // ("GUI bridge pipe is unreachable" although the GUI is alive).
            var loops = new Task[ListenerCount];
            loops[0] = Task.Run(() => AcceptLoopAsync(first));
            for (var i = 1; i < loops.Length; i++) loops[i] = Task.Run(() => AcceptLoopAsync(null));
            acceptLoops = loops;
            return true;
        }

        /// <summary>
        /// Creates a pipe instance whose DACL grants the current USER SID. PipeOptions.CurrentUserOnly builds the
        /// DACL from the token OWNER, which for an elevated (Run as administrator) GUI is BUILTIN\Administrators;
        /// a normal, non-elevated `RPF Walker.exe --mcp` started by an MCP client only holds that group as
        /// deny-only and got ACCESS_DENIED although the GUI was alive.
        /// </summary>
        private NamedPipeServerStream CreateServerInstance(bool firstInstance)
        {
            var options = PipeOptions.Asynchronous | (firstInstance ? PipeOptions.FirstPipeInstance : PipeOptions.None);
            SecurityIdentifier user = null;
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                user = identity.User;
            }
            catch
            {
            }

            if (user != null)
            {
                var security = new PipeSecurity();
                security.SetOwner(user);
                security.AddAccessRule(new PipeAccessRule(user,
                    PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance | PipeAccessRights.Synchronize,
                    AccessControlType.Allow));
                return NamedPipeServerStreamAcl.Create(
                    pipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    options,
                    0,
                    0,
                    security);
            }

            return new NamedPipeServerStream(
                pipeName,
                PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                options | PipeOptions.CurrentUserOnly);
        }

        private async Task AcceptLoopAsync(NamedPipeServerStream initial)
        {
            var ct = shutdownToken;
            while (!ct.IsCancellationRequested)
            {
                NamedPipeServerStream server = initial;
                initial = null;
                try
                {
                    server ??= CreateServerInstance(firstInstance: false);

                    await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                    var clientStream = server;
                    server = null;
                    _ = Task.Run(() => HandleClientAsync(clientStream, ct));
                }
                catch (OperationCanceledException)
                {
                    server?.Dispose();
                    break;
                }
                catch
                {
                    server?.Dispose();
                    try { await Task.Delay(250, ct).ConfigureAwait(false); } catch { break; }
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
                    // A client that connects and never sends a request must not pin a server instance forever.
                    string line;
                    using (var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        readTimeout.CancelAfter(TimeSpan.FromSeconds(30));
                        line = await reader.ReadLineAsync(readTimeout.Token).ConfigureAwait(false);
                    }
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
                    try { await WriteResponseAsync(writer, false, null, "Operation cancelled.").ConfigureAwait(false); } catch { }
                }
                catch (Exception ex)
                {
                    // The client may already be gone (broken pipe); never let this escape as an unobserved task fault.
                    try { await WriteResponseAsync(writer, false, null, ex.Message).ConfigureAwait(false); } catch { }
                }
            }
        }

        private bool ValidateToken(string supplied)
        {
            if (string.IsNullOrWhiteSpace(supplied)) return string.IsNullOrWhiteSpace(authToken);
            if (TokenEquals(authToken, supplied)) return true;
            if (explicitAuthToken != null) return false;

            // The shared token file may have been (re)created by another process after this server started
            // (first run race between the GUI and a STDIO host, or the user deleted it). Re-read it instead of
            // rejecting every new client until the GUI is restarted.
            try
            {
                var current = McpSecurityPolicy.GetOrCreateLocalTokenFile();
                if (!string.Equals(current, authToken, StringComparison.Ordinal) && TokenEquals(current, supplied))
                {
                    authToken = current;
                    return true;
                }
            }
            catch
            {
            }
            return false;
        }

        private static bool TokenEquals(string expected, string supplied)
        {
            if (string.IsNullOrWhiteSpace(expected) || string.IsNullOrWhiteSpace(supplied)) return false;
            var a = Encoding.UTF8.GetBytes(expected);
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
            // Wait briefly so the pending server instances are closed and the pipe name is released.
            // The CTS is not disposed: in-flight client handlers still observe its token.
            try { if (acceptLoops != null) Task.WaitAll(acceptLoops, TimeSpan.FromSeconds(2)); } catch { }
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
        private readonly bool explicitToken;
        private readonly int connectTimeoutMs;
        private readonly int responseTimeoutMs;
        private volatile string authToken;
        private volatile bool lastConnected;

        public NamedPipeApplicationBridgeClient(
            string pipeName = null,
            string authToken = null,
            int connectTimeoutMs = 3000,
            int responseTimeoutMs = 10 * 60 * 1000)
        {
            this.pipeName = string.IsNullOrWhiteSpace(pipeName) ? McpSecurityPolicy.GetDefaultPipeName() : pipeName;
            explicitToken = !string.IsNullOrWhiteSpace(authToken);
            this.authToken = explicitToken ? authToken : McpSecurityPolicy.GetOrCreateLocalTokenFile();
            this.connectTimeoutMs = Math.Clamp(connectTimeoutMs, 100, 15000);
            this.responseTimeoutMs = Math.Clamp(responseTimeoutMs, 1000, 60 * 60 * 1000);
        }

        public bool IsGuiConnected => lastConnected;

        /// <summary>The reason of the last failed probe (timeout, Unauthorized, access denied, ...).</summary>
        public string LastProbeError { get; private set; }

        private long lastProbeTicks;

        /// <summary>
        /// Returns true when the GUI answers. A false cached flag (one transient pipe failure) triggers a real
        /// probe, rate-limited to one per second so a dead GUI does not add a 3 s connect wait to every call.
        /// </summary>
        public async Task<bool> EnsureGuiConnectedAsync(CancellationToken ct = default)
        {
            if (lastConnected) return true;
            var now = Environment.TickCount64;
            var last = Interlocked.Read(ref lastProbeTicks);
            if (last != 0 && now - last < 1000) return false;
            Interlocked.Exchange(ref lastProbeTicks, now);
            return await ProbeAsync(ct).ConfigureAwait(false);
        }

        public async Task<bool> ProbeAsync(CancellationToken ct = default)
        {
            var res = await TryCallAsync<JsonElement>("ping", null, ct).ConfigureAwait(false);
            lastConnected = res.Success;
            LastProbeError = res.Success ? null : res.Error;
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
            var res = await TryCallOnceAsync<T>(method, parameters, ct).ConfigureAwait(false);
            if (!res.Success && !explicitToken && res.Error?.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase) == true)
            {
                // The GUI may have created/rotated the shared token file after this host started: reload once.
                try
                {
                    var fresh = McpSecurityPolicy.GetOrCreateLocalTokenFile();
                    if (!string.Equals(fresh, authToken, StringComparison.Ordinal))
                    {
                        authToken = fresh;
                        res = await TryCallOnceAsync<T>(method, parameters, ct).ConfigureAwait(false);
                    }
                }
                catch
                {
                }
            }
            return res;
        }

        private async Task<(bool Success, T Value, string Error)> TryCallOnceAsync<T>(string method, object parameters, CancellationToken ct)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            try
            {
                using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                timeoutCts.CancelAfter(connectTimeoutMs);
                await client.ConnectAsync(timeoutCts.Token).ConfigureAwait(false);

                // Connected: from now on the budget is the response timeout (long GUI work such as loading a
                // model must not be cut off by the short connect timeout, but a hung GUI must not hang us forever).
                timeoutCts.CancelAfter(responseTimeoutMs);

                using var writer = new StreamWriter(client, new UTF8Encoding(false), 8192, leaveOpen: true) { AutoFlush = true };
                using var reader = new StreamReader(client, new UTF8Encoding(false), false, 8192, leaveOpen: true);

                var payload = JsonSerializer.Serialize(new { token = authToken, method, @params = parameters }, JsonOptions);
                await writer.WriteLineAsync(payload.AsMemory(), timeoutCts.Token).ConfigureAwait(false);
                var line = await reader.ReadLineAsync(timeoutCts.Token).ConfigureAwait(false);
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
                    else
                        lastConnected = true; // the GUI answered; the call itself failed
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
            catch (OperationCanceledException)
            {
                lastConnected = false;
                return (false, default, $"RPF Walker GUI bridge did not respond to '{method}' in time (pipe '{pipeName}').");
            }
            catch (Exception ex)
            {
                lastConnected = false;
                return (false, default, $"RPF Walker GUI bridge pipe is unreachable ({ex.GetType().Name}: {ex.Message}).");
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
