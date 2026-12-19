// CodeWalker.RPFExplorer.WpfPrototype/EmbeddedMcpCliHost.cs
using CodeWalker.AI;
using CodeWalker.AI.Bridge;
using CodeWalker.AI.Mcp;
using CodeWalker.AI.Security;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    /// <summary>
    /// Built-in STDIO MCP entry mode directly inside RPF Walker.exe (`RPF Walker.exe --mcp`).
    /// Eliminates the need for any separate executable while strictly enforcing headless = false.
    /// </summary>
    internal static class EmbeddedMcpCliHost
    {
        public static bool ShouldHandle(string[] args)
        {
            if (args == null || args.Length == 0) return false;
            foreach (var a in args)
            {
                if (string.Equals(a, "--mcp", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(a, "--print-mcp-config", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(a, "--print-gemini-config", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        public static int Run(string[] args)
        {
            return RunAsync(args).GetAwaiter().GetResult();
        }

        private static async Task<int> RunAsync(string[] args)
        {
            try
            {
                Console.InputEncoding = Encoding.UTF8;
                Console.OutputEncoding = new UTF8Encoding(false);
            }
            catch { }

            bool? readOnlyOverride = null;
            var requireToken = false;
            var printConfig = false;
            var launchGui = false;
            // MCP clients often spawn `RPF Walker.exe --mcp` at the same moment the GUI starts (or while its
            // pipe instances are busy). A single 1 s probe made the server exit with code 2 and the client marked
            // it as failed for the whole session; wait a few seconds by default (override with --wait-gui N).
            var waitGuiSeconds = 8;
            var gen9 = false;
            string gtaPath = null;
            string pipeName = null;
            string authToken = Environment.GetEnvironmentVariable("RPFWALKER_MCP_TOKEN");
            var allowedRoots = new List<string>();

            for (var i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--print-mcp-config":
                    case "--print-gemini-config":
                        printConfig = true;
                        break;
                    case "--read-only":
                        readOnlyOverride = true;
                        break;
                    case "--allow-write":
                        readOnlyOverride = false;
                        break;
                    case "--require-auth":
                        requireToken = true;
                        break;
                    case "--launch-gui":
                        launchGui = true;
                        if (waitGuiSeconds <= 0) waitGuiSeconds = 15;
                        break;
                    case "--wait-gui" when i + 1 < args.Length && int.TryParse(args[i + 1], out var sec):
                        waitGuiSeconds = Math.Clamp(sec, 1, 120);
                        i++;
                        break;
                    case "--gen9":
                        gen9 = true;
                        break;
                    case "--gta" when i + 1 < args.Length:
                        gtaPath = args[++i];
                        break;
                    case "--pipe" when i + 1 < args.Length:
                        pipeName = args[++i];
                        break;
                    case "--token" when i + 1 < args.Length:
                        authToken = args[++i];
                        break;
                    case "--allow-root" when i + 1 < args.Length:
                        allowedRoots.Add(args[++i]);
                        break;
                }
            }

            if (printConfig)
            {
                var exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "RPF Walker.exe");
                var cfg = new
                {
                    mcpServers = new Dictionary<string, object>
                    {
                        ["rpfwalker"] = new
                        {
                            command = exePath,
                            args = new[] { "--mcp" }
                        }
                    }
                };
                Console.Out.WriteLine(JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true }));
                return 0;
            }

            // The GUI's pipe server always validates against the shared per-user token file, so the bridge client
            // must use that file too (and reload it if the GUI rotates it). An explicit --token / RPFWALKER_MCP_TOKEN
            // used to be sent instead and every bridge call failed with "Unauthorized bridge token".
            var fileToken = McpSecurityPolicy.GetOrCreateLocalTokenFile();
            if (!string.IsNullOrWhiteSpace(authToken) && !string.Equals(authToken, fileToken, StringComparison.Ordinal))
            {
                Console.Error.WriteLine("[rpfwalker-mcp] NOTE: --token / RPFWALKER_MCP_TOKEN is ignored for the GUI bridge; the shared local token file is used.");
            }
            if (requireToken)
            {
                // The process that spawned us owns stdin; a token check on STDIO either compared the token with
                // itself (no-op) or rejected every standard MCP client (they never send _meta.authToken).
                Console.Error.WriteLine("[rpfwalker-mcp] NOTE: --require-auth does not apply to the STDIO transport and is ignored.");
            }

            var policy = new McpSecurityPolicy
            {
                ReadOnlyMode = readOnlyOverride ?? true,
                RequireLocalAuthToken = false,
                LocalAuthToken = fileToken
            };
            foreach (var root in allowedRoots) policy.AddAllowedRoot(root);

            if (string.IsNullOrWhiteSpace(gtaPath))
            {
                gtaPath = ExplorerSettings.Current.GtaPath;
                gen9 |= ExplorerSettings.Current.GtaGen9;
            }

            var bridgeClient = new NamedPipeApplicationBridgeClient(pipeName);
            var guiConnected = await bridgeClient.ProbeAsync().ConfigureAwait(false);

            if (!guiConnected && launchGui)
            {
                var selfExe = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(selfExe) && File.Exists(selfExe))
                {
                    try { Process.Start(new ProcessStartInfo { FileName = selfExe, UseShellExecute = true }); } catch { }
                }
            }

            if (!guiConnected && waitGuiSeconds > 0)
            {
                var deadline = DateTime.UtcNow.AddSeconds(waitGuiSeconds);
                while (!guiConnected && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(250).ConfigureAwait(false);
                    guiConnected = await bridgeClient.ProbeAsync().ConfigureAwait(false);
                }
            }

            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                cts.Cancel();
            };

            if (guiConnected)
            {
                await ApplyGuiReadOnlyModeAsync(bridgeClient, policy, readOnlyOverride).ConfigureAwait(false);
            }
            else
            {
                // Do not exit: MCP clients do not respawn a server that died at startup, so a GUI started (or
                // still loading keys) a few seconds later stayed "unavailable" for the whole session. Serve
                // READ-ONLY; every tool call re-probes the pipe and returns a clear per-call error until the GUI
                // is up, then the GUI's READ-ONLY setting is adopted once.
                Console.Error.WriteLine(
                    "[rpfwalker-mcp] WARNING: RPF Walker GUI bridge is not reachable yet (" + (bridgeClient.LastProbeError ?? "no answer") + "). " +
                    "MCP operates strictly with headless=false: tool calls fail until RPF Walker.exe is running (or pass --launch-gui).");
                _ = Task.Run(async () =>
                {
                    while (!cts.IsCancellationRequested)
                    {
                        try
                        {
                            await Task.Delay(2000, cts.Token).ConfigureAwait(false);
                            if (bridgeClient.IsGuiConnected || await bridgeClient.ProbeAsync(cts.Token).ConfigureAwait(false))
                            {
                                await ApplyGuiReadOnlyModeAsync(bridgeClient, policy, readOnlyOverride).ConfigureAwait(false);
                                Console.Error.WriteLine($"[rpfwalker-mcp] GUI bridge connected | readOnly={policy.ReadOnlyMode}");
                                return;
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            return;
                        }
                        catch
                        {
                        }
                    }
                });
            }

            using var runtime = new RpfWalkerAiRuntime(bridgeClient, policy, null, gtaPath, gen9);
            runtime.ModelWorkshop.CustomBlenderPath = ExplorerSettings.Current.BlenderPath;

            // Activity events go through ONE ordered sender. Fire-and-forget calls each opened their own pipe
            // connection and were handled in parallel, so "completed" could overtake "started" and the GUI
            // banner stayed on "running ..." after the tool had finished.
            var activity = Channel.CreateBounded<McpActivityEvent>(new BoundedChannelOptions(256)
            {
                SingleReader = true,
                FullMode = BoundedChannelFullMode.DropOldest
            });
            runtime.Mcp.ToolActivityChanged += ev =>
            {
                ev.Source = "stdio";
                activity.Writer.TryWrite(ev);
            };
            var activityPump = Task.Run(async () =>
            {
                try
                {
                    await foreach (var ev in activity.Reader.ReadAllAsync(cts.Token).ConfigureAwait(false))
                    {
                        try { await bridgeClient.ReportAiActivityAsync(ev, cts.Token).ConfigureAwait(false); } catch { }
                    }
                }
                catch (OperationCanceledException)
                {
                }
            });

            Console.Error.WriteLine(
                $"[rpfwalker-mcp] Started inside RPF Walker.exe v{McpServerEngine.ServerVersion} (headless=false) | " +
                $"tools={runtime.Mcp.GetTools().Count} | guiBridge={(guiConnected ? "CONNECTED" : "WAITING")} | readOnly={policy.ReadOnlyMode}");

            var transport = new StdioMcpTransport(runtime.Mcp);
            await transport.RunAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(), Console.Error, cts.Token).ConfigureAwait(false);
            activity.Writer.TryComplete();
            await Task.WhenAny(activityPump, Task.Delay(2000)).ConfigureAwait(false);
            return 0;
        }

        private static async Task ApplyGuiReadOnlyModeAsync(NamedPipeApplicationBridgeClient bridgeClient, McpSecurityPolicy policy, bool? readOnlyOverride)
        {
            // Inherit READ-ONLY setting directly from the live RPF Walker GUI app
            AppStatusSnapshot guiStatus = null;
            try
            {
                guiStatus = await bridgeClient.GetStatusAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // The GUI answered the ping but is busy (e.g. a long modal operation): stay safe (read-only) instead of crashing the host.
                Console.Error.WriteLine("[rpfwalker-mcp] WARNING: could not read GUI status, defaulting to READ-ONLY: " + ex.Message);
            }
            policy.ReadOnlyMode = readOnlyOverride ?? guiStatus?.ReadOnlyMcpMode ?? true;
        }
    }
}
