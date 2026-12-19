// CodeWalker.AI/Mcp/LocalHttpMcpServer.cs
using System;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CodeWalker.AI.Mcp
{
    /// <summary>
    /// Built-in localhost Streamable HTTP MCP endpoint hosted directly inside RPF Walker.exe.
    /// Allows Claude Code, Cursor, Gemini CLI, and any HTTP-capable MCP client to talk directly
    /// to the live RPF Walker GUI process without any extra executable.
    /// </summary>
    public sealed class LocalHttpMcpServer : IDisposable
    {
        public const int DefaultPort = 38451;

        private readonly McpServerEngine engine;
        private readonly CancellationTokenSource cts = new CancellationTokenSource();
        private HttpListener listener;
        private Task listenTask;
        private bool disposed;

        public int Port { get; private set; }
        public string EndpointUrl => Port > 0 ? $"http://127.0.0.1:{Port}/mcp" : string.Empty;
        public bool IsRunning => listener != null && listener.IsListening && !disposed;

        public LocalHttpMcpServer(McpServerEngine engine)
        {
            this.engine = engine ?? throw new ArgumentNullException(nameof(engine));
        }

        public bool Start(int preferredPort = DefaultPort)
        {
            if (IsRunning) return true;

            var envPort = Environment.GetEnvironmentVariable("RPFWALKER_MCP_PORT");
            if (int.TryParse(envPort, out var parsed) && parsed >= 1024 && parsed <= 65535)
                preferredPort = parsed;

            for (var offset = 0; offset < 16; offset++)
            {
                var candidate = preferredPort + offset;
                var l = new HttpListener();
                l.Prefixes.Add($"http://127.0.0.1:{candidate}/");
                try
                {
                    l.Start();
                    listener = l;
                    Port = candidate;
                    listenTask = Task.Run(ListenLoopAsync);
                    return true;
                }
                catch
                {
                    try { l.Close(); } catch { }
                }
            }

            return false;
        }

        private async Task ListenLoopAsync()
        {
            while (!cts.IsCancellationRequested && listener != null && listener.IsListening)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await listener.GetContextAsync().ConfigureAwait(false);
                }
                catch
                {
                    break;
                }

                _ = Task.Run(() => HandleContextAsync(ctx, cts.Token));
            }
        }

        private async Task HandleContextAsync(HttpListenerContext ctx, CancellationToken ct)
        {
            var req = ctx.Request;
            var resp = ctx.Response;
            try
            {
                var path = (req.Url?.AbsolutePath ?? "/").TrimEnd('/');
                if (string.IsNullOrEmpty(path)) path = "/";

                if (req.HttpMethod.Equals("GET", StringComparison.OrdinalIgnoreCase) &&
                    (path.Equals("/health", StringComparison.OrdinalIgnoreCase) || path.Equals("/mcp/health", StringComparison.OrdinalIgnoreCase)))
                {
                    var health = JsonSerializer.Serialize(new
                    {
                        status = "ok",
                        server = McpServerEngine.ServerName,
                        version = McpServerEngine.ServerVersion,
                        protocol = McpServerEngine.ProtocolVersion,
                        endpoint = EndpointUrl,
                        headless = false,
                        readOnly = engine.Security.ReadOnlyMode,
                        tools = engine.GetTools().Count
                    });
                    await WriteJsonAsync(resp, 200, health).ConfigureAwait(false);
                    return;
                }

                if (!path.Equals("/mcp", StringComparison.OrdinalIgnoreCase) && !path.Equals("/", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteJsonAsync(resp, 404, "{\"error\":\"Not found. POST JSON-RPC 2.0 to /mcp\"}").ConfigureAwait(false);
                    return;
                }

                if (!req.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase))
                {
                    resp.Headers["Allow"] = "POST, GET";
                    await WriteJsonAsync(resp, 405, "{\"error\":\"Use POST for MCP JSON-RPC requests.\"}").ConfigureAwait(false);
                    return;
                }

                string body;
                using (var reader = new StreamReader(req.InputStream, req.ContentEncoding ?? Encoding.UTF8))
                {
                    body = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
                }

                var authToken = ExtractToken(req);
                var responseJson = await engine.HandleRawJsonRpcAsync(body, authToken, ct).ConfigureAwait(false);
                if (string.IsNullOrEmpty(responseJson))
                {
                    resp.StatusCode = 202;
                    resp.Close();
                    return;
                }

                await WriteJsonAsync(resp, 200, responseJson).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { resp.StatusCode = 499; resp.Close(); } catch { }
            }
            catch (Exception ex)
            {
                try
                {
                    var err = JsonSerializer.Serialize(new
                    {
                        jsonrpc = "2.0",
                        id = (object)null,
                        error = new { code = -32603, message = ex.Message }
                    });
                    await WriteJsonAsync(resp, 500, err).ConfigureAwait(false);
                }
                catch { }
            }
        }

        private static string ExtractToken(HttpListenerRequest req)
        {
            var auth = req.Headers["Authorization"];
            if (!string.IsNullOrWhiteSpace(auth) && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                return auth["Bearer ".Length..].Trim();
            var custom = req.Headers["X-MCP-Token"];
            return string.IsNullOrWhiteSpace(custom) ? null : custom.Trim();
        }

        private static async Task WriteJsonAsync(HttpListenerResponse resp, int statusCode, string json)
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            resp.StatusCode = statusCode;
            resp.ContentType = "application/json; charset=utf-8";
            resp.ContentLength64 = bytes.Length;
            await resp.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
            resp.Close();
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            try { cts.Cancel(); } catch { }
            try { listener?.Stop(); listener?.Close(); } catch { }
            try { cts.Dispose(); } catch { }
        }
    }
}
