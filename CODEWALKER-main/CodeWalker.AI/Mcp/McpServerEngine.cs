// CodeWalker.AI/Mcp/McpServerEngine.cs
using CodeWalker.AI.Bridge;
using CodeWalker.AI.Security;
using CodeWalker.AI.Services;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CodeWalker.AI.Mcp
{
    /// <summary>
    /// Full JSON-RPC 2.0 Model Context Protocol (MCP) server engine.
    /// Supports STDIO transport, in-process calls from Gemini & Multi-Agent specialists,
    /// strict permission enforcement, argument validation, cancellation, and structured logging.
    /// </summary>
    public sealed class McpServerEngine
    {
        public const string ProtocolVersion = "2024-11-05";
        public const string ServerName = "rpfwalker-mcp";
        public const string ServerVersion = "1.0.3";

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            WriteIndented = false
        };

        private static readonly JsonSerializerOptions PrettyJsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true
        };

        private readonly ConcurrentDictionary<string, McpToolDefinition> tools = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, McpResourceDefinition> resources = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, McpPromptDefinition> prompts = new(StringComparer.OrdinalIgnoreCase);
        private readonly McpSecurityPolicy security;
        private readonly OperationLogService opLog;
        private readonly Func<bool> liveGuiCheck;
        private bool initialized;
        private string logLevel = "info";

        public McpSecurityPolicy Security => security;
        public OperationLogService OperationLog => opLog;
        public bool IsInitialized => initialized;
        public event Action<McpActivityEvent> ToolActivityChanged;

        public McpServerEngine(McpSecurityPolicy security, OperationLogService opLog, Func<bool> liveGuiCheck = null)
        {
            this.security = security ?? throw new ArgumentNullException(nameof(security));
            this.opLog = opLog ?? throw new ArgumentNullException(nameof(opLog));
            this.liveGuiCheck = liveGuiCheck;
        }

        public void RegisterTool(McpToolDefinition tool)
        {
            if (tool == null || string.IsNullOrWhiteSpace(tool.Name))
                throw new ArgumentException("Tool name is required.");
            tools[tool.Name] = tool;
        }

        public void RegisterResource(McpResourceDefinition resource)
        {
            if (resource == null || string.IsNullOrWhiteSpace(resource.Uri))
                throw new ArgumentException("Resource URI is required.");
            resources[resource.Uri] = resource;
        }

        public void RegisterPrompt(McpPromptDefinition prompt)
        {
            if (prompt == null || string.IsNullOrWhiteSpace(prompt.Name))
                throw new ArgumentException("Prompt name is required.");
            prompts[prompt.Name] = prompt;
        }

        public IReadOnlyList<McpToolDefinition> GetTools(IReadOnlyCollection<string> allowlist = null)
        {
            IEnumerable<McpToolDefinition> seq = tools.Values;
            if (allowlist != null)
            {
                var set = new HashSet<string>(allowlist, StringComparer.OrdinalIgnoreCase);
                seq = seq.Where(t => set.Contains(t.Name));
            }
            return seq.OrderBy(t => t.Category, StringComparer.OrdinalIgnoreCase)
                .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public IReadOnlyList<McpResourceDefinition> GetResources() =>
            resources.Values.OrderBy(r => r.Uri, StringComparer.OrdinalIgnoreCase).ToList();

        public IReadOnlyList<McpPromptDefinition> GetPrompts() =>
            prompts.Values.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();

        public bool TryGetTool(string name, out McpToolDefinition definition) =>
            tools.TryGetValue(name ?? string.Empty, out definition);

        /// <summary>
        /// Direct programmatic tool invocation used by Gemini Agent and Multi-Agent subagents.
        /// Enforces the exact same security policy, allowlist, validation, timeout, and audit logging as JSON-RPC.
        /// </summary>
        public async Task<McpToolCallResult> ExecuteToolAsync(
            string toolName,
            JsonElement arguments,
            string actor = "mcp",
            IReadOnlyCollection<string> allowedTools = null,
            CancellationToken ct = default)
        {
            var sw = Stopwatch.StartNew();
            if (allowedTools != null && !allowedTools.Contains(toolName, StringComparer.OrdinalIgnoreCase))
            {
                var deniedMsg = $"Actor '{actor}' is not permitted to invoke tool '{toolName}'.";
                opLog.Record("mcp", toolName, actor, false, sw.ElapsedMilliseconds, "Tool denied by agent allowlist", deniedMsg);
                return BuildToolError(deniedMsg);
            }

            if (!tools.TryGetValue(toolName ?? string.Empty, out var tool))
            {
                var msg = $"Unknown MCP tool: '{toolName}'.";
                opLog.Record("mcp", toolName ?? "<null>", actor, false, sw.ElapsedMilliseconds, "Unknown tool", msg);
                return BuildToolError(msg);
            }

            try
            {
                if (liveGuiCheck != null && !liveGuiCheck())
                {
                    throw new InvalidOperationException(
                        "RPF Walker GUI is not connected. MCP requires an active RPF Walker.exe GUI session (headless=false).");
                }
                security.EnsureAccessAllowed(tool.AccessLevel, tool.Name);
                ValidateRequiredArguments(tool, arguments);

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(5, security.DefaultToolTimeoutSeconds)));

                var detail = ExtractActivityDetail(arguments);
                NotifyActivity(new McpActivityEvent
                {
                    ToolName = tool.Name,
                    Phase = "started",
                    Detail = detail,
                    Success = true,
                    Source = actor
                });

                var data = await tool.Handler(arguments, timeoutCts.Token).ConfigureAwait(false);
                sw.Stop();

                var jsonText = JsonSerializer.Serialize(data, PrettyJsonOptions);
                opLog.Record("mcp", tool.Name, actor, true, sw.ElapsedMilliseconds, $"OK ({jsonText.Length} chars)");
                NotifyActivity(new McpActivityEvent
                {
                    ToolName = tool.Name,
                    Phase = "completed",
                    Detail = detail,
                    Success = true,
                    DurationMs = sw.ElapsedMilliseconds,
                    Source = actor
                });

                return new McpToolCallResult
                {
                    IsError = false,
                    StructuredContent = data,
                    Content = new List<Dictionary<string, object>>
                    {
                        new Dictionary<string, object>
                        {
                            ["type"] = "text",
                            ["text"] = jsonText
                        }
                    }
                };
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                sw.Stop();
                opLog.Record("mcp", tool.Name, actor, false, sw.ElapsedMilliseconds, "Cancelled by caller", "Operation cancelled");
                throw;
            }
            catch (OperationCanceledException)
            {
                sw.Stop();
                var msg = $"Tool '{tool.Name}' timed out after {security.DefaultToolTimeoutSeconds}s.";
                opLog.Record("mcp", tool.Name, actor, false, sw.ElapsedMilliseconds, "Timed out", msg);
                return BuildToolError(msg);
            }
            catch (Exception ex)
            {
                sw.Stop();
                opLog.Record("mcp", tool.Name, actor, false, sw.ElapsedMilliseconds, "Execution failed", ex.Message);
                NotifyActivity(new McpActivityEvent
                {
                    ToolName = tool.Name,
                    Phase = "error",
                    Detail = ex.Message,
                    Success = false,
                    DurationMs = sw.ElapsedMilliseconds,
                    Source = actor
                });
                return BuildToolError(ex.Message);
            }
        }

        private void NotifyActivity(McpActivityEvent ev)
        {
            try { ToolActivityChanged?.Invoke(ev); } catch { }
        }

        private static string ExtractActivityDetail(JsonElement args)
        {
            if (args.ValueKind != JsonValueKind.Object) return string.Empty;
            foreach (var key in new[] { "entry_path", "query", "model_name", "archive_path", "local_file_path", "source_xml_path", "file_path", "plan_id" })
            {
                if (args.TryGetProperty(key, out var val) && val.ValueKind == JsonValueKind.String)
                {
                    var s = val.GetString();
                    if (!string.IsNullOrWhiteSpace(s))
                        return s.Length > 64 ? "…" + s[^60..] : s;
                }
            }
            return string.Empty;
        }

        public async Task<object> ReadResourceAsync(string uri, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(uri) || !resources.TryGetValue(uri, out var res))
                throw new KeyNotFoundException("Unknown MCP resource URI: " + uri);
            return await res.Reader(ct).ConfigureAwait(false);
        }

        public async Task<string> HandleRawJsonRpcAsync(string rawJson, string transportAuthToken = null, CancellationToken ct = default)
        {
            JsonRpcRequest req;
            try
            {
                req = JsonSerializer.Deserialize<JsonRpcRequest>(rawJson, JsonOptions);
            }
            catch (JsonException ex)
            {
                return SerializeResponse(new JsonRpcResponse
                {
                    Id = null,
                    Error = new JsonRpcError { Code = -32700, Message = "Parse error: " + ex.Message }
                });
            }

            if (req == null || req.JsonRpc != "2.0" || string.IsNullOrWhiteSpace(req.Method))
            {
                return SerializeResponse(new JsonRpcResponse
                {
                    Id = ExtractId(req?.Id),
                    Error = new JsonRpcError { Code = -32600, Message = "Invalid JSON-RPC 2.0 request." }
                });
            }

            // JSON-RPC notifications have no "id" and expect no response.
            var isNotification = !req.Id.HasValue || req.Id.Value.ValueKind == JsonValueKind.Null;
            var idObj = ExtractId(req.Id);

            // Validate local auth token if policy requires it (via transport token or params._meta.authToken)
            var effectiveToken = transportAuthToken ?? ExtractMetaAuthToken(req.Params);
            if (security.RequireLocalAuthToken && !security.ValidateAuthToken(effectiveToken))
            {
                if (isNotification) return null;
                return SerializeResponse(new JsonRpcResponse
                {
                    Id = idObj,
                    Error = new JsonRpcError { Code = -32001, Message = "Unauthorized: invalid or missing MCP local authentication token." }
                });
            }

            try
            {
                object result = null;
                switch (req.Method)
                {
                    case "initialize":
                        initialized = true;
                        result = new
                        {
                            protocolVersion = ProtocolVersion,
                            capabilities = new
                            {
                                tools = new { listChanged = false },
                                resources = new { subscribe = false, listChanged = false },
                                prompts = new { listChanged = false },
                                logging = new { }
                            },
                            serverInfo = new
                            {
                                name = ServerName,
                                version = ServerVersion
                            },
                            instructions = "RPFWalker MCP Server: inspect GTA V RPF archives, analyze GTA V assets (YDR/YDD/YFT/YTD/YBN/YMAP/YTYP/YMT/YCD), control live Model Viewer, diagnose/repair archives, and delegate to specialized subagents. Server operates READ-ONLY by default."
                        };
                        break;

                    case "notifications/initialized":
                        initialized = true;
                        return null;

                    case "notifications/cancelled":
                        return null;

                    case "ping":
                        result = new { status = "ok", server = ServerName, version = ServerVersion, readOnly = security.ReadOnlyMode };
                        break;

                    case "logging/setLevel":
                        if (req.Params.HasValue && req.Params.Value.TryGetProperty("level", out var lvl) && lvl.ValueKind == JsonValueKind.String)
                            logLevel = lvl.GetString() ?? "info";
                        result = new { level = logLevel };
                        break;

                    case "tools/list":
                        result = new
                        {
                            tools = GetTools().Select(t => new
                            {
                                name = t.Name,
                                description = t.Description,
                                inputSchema = t.InputSchema,
                                annotations = t.Annotations
                            }).ToList()
                        };
                        break;

                    case "tools/call":
                    {
                        if (!req.Params.HasValue || req.Params.Value.ValueKind != JsonValueKind.Object)
                            throw new ArgumentException("tools/call requires params object.");
                        var p = req.Params.Value;
                        var toolName = JsonArgs.RequireString(p, "name");
                        if (!tools.ContainsKey(toolName))
                        {
                            return SerializeResponse(new JsonRpcResponse
                            {
                                Id = idObj,
                                Error = new JsonRpcError { Code = -32602, Message = $"Unknown tool: '{toolName}'." }
                            });
                        }

                        var argsEl = p.TryGetProperty("arguments", out var a) && a.ValueKind == JsonValueKind.Object
                            ? a
                            : JsonDocument.Parse("{}").RootElement;
                        result = await ExecuteToolAsync(toolName, argsEl, "mcp-client", null, ct).ConfigureAwait(false);
                        break;
                    }

                    case "resources/list":
                        result = new
                        {
                            resources = GetResources().Select(r => new
                            {
                                uri = r.Uri,
                                name = r.Name,
                                description = r.Description,
                                mimeType = r.MimeType
                            }).ToList()
                        };
                        break;

                    case "resources/read":
                    {
                        if (!req.Params.HasValue || req.Params.Value.ValueKind != JsonValueKind.Object)
                            throw new ArgumentException("resources/read requires params object.");
                        var uri = JsonArgs.RequireString(req.Params.Value, "uri");
                        if (!resources.TryGetValue(uri, out var res))
                        {
                            return SerializeResponse(new JsonRpcResponse
                            {
                                Id = idObj,
                                Error = new JsonRpcError { Code = -32602, Message = $"Resource not found: '{uri}'." }
                            });
                        }
                        var data = await res.Reader(ct).ConfigureAwait(false);
                        var serialized = data is string s ? s : JsonSerializer.Serialize(data, PrettyJsonOptions);
                        result = new
                        {
                            contents = new[]
                            {
                                new
                                {
                                    uri = res.Uri,
                                    mimeType = res.MimeType,
                                    text = serialized
                                }
                            }
                        };
                        break;
                    }

                    case "prompts/list":
                        result = new
                        {
                            prompts = GetPrompts().Select(pr => new
                            {
                                name = pr.Name,
                                title = pr.Title,
                                description = pr.Description,
                                arguments = pr.Arguments
                            }).ToList()
                        };
                        break;

                    case "prompts/get":
                    {
                        if (!req.Params.HasValue || req.Params.Value.ValueKind != JsonValueKind.Object)
                            throw new ArgumentException("prompts/get requires params object.");
                        var promptName = JsonArgs.RequireString(req.Params.Value, "name");
                        if (!prompts.TryGetValue(promptName, out var prompt))
                        {
                            return SerializeResponse(new JsonRpcResponse
                            {
                                Id = idObj,
                                Error = new JsonRpcError { Code = -32602, Message = $"Prompt not found: '{promptName}'." }
                            });
                        }
                        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        if (req.Params.Value.TryGetProperty("arguments", out var argObj) && argObj.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var prop in argObj.EnumerateObject())
                            {
                                dict[prop.Name] = prop.Value.ValueKind == JsonValueKind.String
                                    ? prop.Value.GetString()
                                    : prop.Value.GetRawText();
                            }
                        }
                        var text = await prompt.Builder(dict, ct).ConfigureAwait(false);
                        result = new
                        {
                            description = prompt.Description,
                            messages = new[]
                            {
                                new
                                {
                                    role = "user",
                                    content = new
                                    {
                                        type = "text",
                                        text
                                    }
                                }
                            }
                        };
                        break;
                    }

                    default:
                        if (isNotification) return null;
                        return SerializeResponse(new JsonRpcResponse
                        {
                            Id = idObj,
                            Error = new JsonRpcError { Code = -32601, Message = $"Method not found: '{req.Method}'." }
                        });
                }

                if (isNotification) return null;
                return SerializeResponse(new JsonRpcResponse { Id = idObj, Result = result });
            }
            catch (ArgumentException ex)
            {
                if (isNotification) return null;
                return SerializeResponse(new JsonRpcResponse
                {
                    Id = idObj,
                    Error = new JsonRpcError { Code = -32602, Message = ex.Message }
                });
            }
            catch (UnauthorizedAccessException ex)
            {
                if (isNotification) return null;
                return SerializeResponse(new JsonRpcResponse
                {
                    Id = idObj,
                    Error = new JsonRpcError { Code = -32002, Message = ex.Message }
                });
            }
            catch (Exception ex)
            {
                if (isNotification) return null;
                return SerializeResponse(new JsonRpcResponse
                {
                    Id = idObj,
                    Error = new JsonRpcError { Code = -32603, Message = ex.Message }
                });
            }
        }

        private static void ValidateRequiredArguments(McpToolDefinition tool, JsonElement arguments)
        {
            if (tool.InputSchema == null) return;
            if (!tool.InputSchema.TryGetValue("required", out var reqObj)) return;
            if (reqObj is not IEnumerable<string> required) return;

            foreach (var req in required)
            {
                if (arguments.ValueKind != JsonValueKind.Object ||
                    !arguments.TryGetProperty(req, out var val) ||
                    val.ValueKind == JsonValueKind.Null ||
                    (val.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(val.GetString())))
                {
                    throw new ArgumentException($"Missing required argument '{req}' for tool '{tool.Name}'.");
                }
            }
        }

        private static string ExtractMetaAuthToken(JsonElement? paramsEl)
        {
            if (!paramsEl.HasValue || paramsEl.Value.ValueKind != JsonValueKind.Object) return null;
            if (paramsEl.Value.TryGetProperty("_meta", out var meta) &&
                meta.ValueKind == JsonValueKind.Object &&
                meta.TryGetProperty("authToken", out var tok) &&
                tok.ValueKind == JsonValueKind.String)
            {
                return tok.GetString();
            }
            return null;
        }

        private static object ExtractId(JsonElement? id)
        {
            if (!id.HasValue) return null;
            return id.Value.ValueKind switch
            {
                JsonValueKind.Number => id.Value.TryGetInt64(out var l) ? l : id.Value.GetDouble(),
                JsonValueKind.String => id.Value.GetString(),
                _ => null
            };
        }

        private static McpToolCallResult BuildToolError(string message) => new McpToolCallResult
        {
            IsError = true,
            Content = new List<Dictionary<string, object>>
            {
                new Dictionary<string, object>
                {
                    ["type"] = "text",
                    ["text"] = JsonSerializer.Serialize(new { error = message })
                }
            }
        };

        private static string SerializeResponse(JsonRpcResponse response) =>
            JsonSerializer.Serialize(response, JsonOptions);
    }

    /// <summary>
    /// STDIO MCP Transport supporting standard newline-delimited JSON-RPC AND Content-Length framing.
    /// Diagnostics go strictly to stderr so stdout remains pure JSON-RPC frames.
    /// </summary>
    public sealed class StdioMcpTransport
    {
        private readonly McpServerEngine engine;
        private readonly string transportAuthToken;

        public StdioMcpTransport(McpServerEngine engine, string transportAuthToken = null)
        {
            this.engine = engine ?? throw new ArgumentNullException(nameof(engine));
            this.transportAuthToken = transportAuthToken;
        }

        public async Task RunAsync(Stream input, Stream output, TextWriter stderr, CancellationToken ct = default)
        {
            using var reader = new StreamReader(input, new UTF8Encoding(false), false, 65536, leaveOpen: true);
            using var writer = new StreamWriter(output, new UTF8Encoding(false), 65536, leaveOpen: true) { AutoFlush = true };

            stderr?.WriteLine($"[rpfwalker-mcp] STDIO transport listening (protocol {McpServerEngine.ProtocolVersion}, readOnly={engine.Security.ReadOnlyMode})");

            while (!ct.IsCancellationRequested)
            {
                string payload;
                bool useContentLength = false;
                try
                {
                    var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    if (line == null) break;
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    {
                        useContentLength = true;
                        var lenStr = line["Content-Length:".Length..].Trim();
                        if (!int.TryParse(lenStr, out var contentLength) || contentLength <= 0 || contentLength > 16 * 1024 * 1024)
                        {
                            stderr?.WriteLine("[rpfwalker-mcp] Invalid Content-Length header: " + line);
                            continue;
                        }

                        // Consume remaining headers until empty line
                        while (true)
                        {
                            var headerLine = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                            if (headerLine == null || headerLine.Length == 0) break;
                        }

                        var buffer = new char[contentLength];
                        var readTotal = 0;
                        while (readTotal < contentLength)
                        {
                            var n = await reader.ReadAsync(buffer, readTotal, contentLength - readTotal).ConfigureAwait(false);
                            if (n <= 0) break;
                            readTotal += n;
                        }
                        payload = new string(buffer, 0, readTotal);
                    }
                    else
                    {
                        payload = line;
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                var responseJson = await engine.HandleRawJsonRpcAsync(payload, transportAuthToken, ct).ConfigureAwait(false);
                if (string.IsNullOrEmpty(responseJson)) continue;

                if (useContentLength)
                {
                    var byteLen = Encoding.UTF8.GetByteCount(responseJson);
                    await writer.WriteAsync($"Content-Length: {byteLen}\r\n\r\n{responseJson}").ConfigureAwait(false);
                }
                else
                {
                    await writer.WriteLineAsync(responseJson).ConfigureAwait(false);
                }
            }
        }
    }
}
