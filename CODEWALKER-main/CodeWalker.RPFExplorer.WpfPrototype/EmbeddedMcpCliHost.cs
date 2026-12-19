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
            var waitGuiSeconds = 0;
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

            var resolvedToken = string.IsNullOrWhiteSpace(authToken)
                ? McpSecurityPolicy.GetOrCreateLocalTokenFile()
                : authToken;

            var policy = new McpSecurityPolicy
            {
                ReadOnlyMode = readOnlyOverride ?? true,
                RequireLocalAuthToken = requireToken,
                LocalAuthToken = resolvedToken
            };
            foreach (var root in allowedRoots) policy.AddAllowedRoot(root);

            if (string.IsNullOrWhiteSpace(gtaPath))
            {
                gtaPath = ExplorerSettings.Current.GtaPath;
                gen9 |= ExplorerSettings.Current.GtaGen9;
            }

            var bridgeClient = new NamedPipeApplicationBridgeClient(pipeName, resolvedToken);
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

            if (!guiConnected)
            {
                Console.Error.WriteLine(
                    "[rpfwalker-mcp] ERROR: RPF Walker.exe GUI is not running or bridge pipe is unreachable. " +
                    "MCP operates strictly with headless=false. Launch RPF Walker.exe first (or pass --launch-gui).");
                return 2;
            }

            // Inherit READ-ONLY setting directly from the live RPF Walker GUI app
            var guiStatus = await bridgeClient.GetStatusAsync().ConfigureAwait(false);
            policy.ReadOnlyMode = readOnlyOverride ?? guiStatus?.ReadOnlyMcpMode ?? true;

            using var runtime = new RpfWalkerAiRuntime(bridgeClient, policy, null, gtaPath, gen9);
            runtime.ModelWorkshop.CustomBlenderPath = ExplorerSettings.Current.BlenderPath;
            runtime.Mcp.ToolActivityChanged += ev =>
            {
                ev.Source = "stdio";
                _ = bridgeClient.ReportAiActivityAsync(ev);
            };
            Console.Error.WriteLine(
                $"[rpfwalker-mcp] Started inside RPF Walker.exe v{McpServerEngine.ServerVersion} (headless=false) | " +
                $"tools={runtime.Mcp.GetTools().Count} | guiBridge=CONNECTED | readOnly={policy.ReadOnlyMode}");

            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                cts.Cancel();
            };

            var transport = new StdioMcpTransport(runtime.Mcp, requireToken ? authToken : null);
            await transport.RunAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(), Console.Error, cts.Token).ConfigureAwait(false);
            return 0;
        }
    }
}
