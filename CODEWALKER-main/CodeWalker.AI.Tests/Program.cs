// CodeWalker.AI.Tests/Program.cs
using CodeWalker.AI;
using CodeWalker.AI.Bridge;
using CodeWalker.AI.Gemini;
using CodeWalker.AI.Mcp;
using CodeWalker.AI.MultiAgent;
using CodeWalker.AI.Security;
using CodeWalker.AI.Services;
using CodeWalker.GameFiles;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CodeWalker.AI.Tests
{
    internal static class Program
    {
        private static int passed;
        private static int failed;

        private static async Task<int> Main()
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            var tempRoot = Path.Combine(Path.GetTempPath(), "rpfwalker-ai-tests-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(tempRoot);

            try
            {
                Console.WriteLine("=== RPFWalker AI / MCP / Multi-Agent Integration Test Suite ===");
                Console.WriteLine("Temp workspace: " + tempRoot);
                Console.WriteLine();

                var (archiveA, archiveB, loosePatchFile) = CreateRealTestArchives(tempRoot);

                await RunTest("01. MCP Server Startup (headless=false Guard), STDIO Handshake & Discovery", () => TestStdioMcpServerProcessAsync(tempRoot, archiveA));
                await RunTest("02. JSON-RPC 2.0 Validation & Error Handling", () => TestJsonRpcValidationAsync(tempRoot, archiveA));
                await RunTest("03. Local Auth Token, Path Traversal & Permission Enforcement", () => TestSecurityAndPermissionsAsync(tempRoot, archiveA, loosePatchFile));
                await RunTest("04. Real RPF Archive Inspection, Search, Extract, Compare, Analyze & Validate", () => TestRealRpfOperationsAsync(tempRoot, archiveA, archiveB));
                await RunTest("05. GTA V Asset Intelligence (Real YTD Parsing & Honest YSC Header Boundary)", () => TestGtaAssetIntelligenceAsync(tempRoot, archiveA));
                await RunTest("06. Confirmed Archive Change Plan, Automatic SHA-256 Backup, Apply & Restore", () => TestBackupConfirmedEditAndRestoreAsync(tempRoot, archiveA, loosePatchFile));
                await RunTest("07. Archive Diagnostics, Validation, Recovery Plan & Repair Preview", () => TestArchiveDiagnosticsAsync(tempRoot, archiveA));
                await RunTest("08. Named Pipe Application Bridge & All 11 Model Viewer MCP Tools", () => TestNamedPipeBridgeAndViewerToolsAsync(tempRoot, archiveA));
                await RunTest("09. Live MCP Resources (6) & MCP Prompts (8) Discovery and Reading", () => TestResourcesAndPromptsAsync(tempRoot, archiveA));
                await RunTest("10. CancellationToken Propagation Across Tool & Orchestrator Calls", () => TestCancellationAsync(tempRoot, archiveA));
                await RunTest("11. Gemini Agent Tool-Calling Loop (Multi-Turn FunctionCall -> MCP -> Answer)", () => TestGeminiAgentToolLoopAsync(tempRoot, archiveA));
                await RunTest("12. Multi-Agent Registry, Strict Tool Isolation, Shared Context Scrubbing & Extensibility", () => TestMultiAgentIsolationAndRegistryAsync(tempRoot, archiveA));
                await RunTest("13. Multi-Agent Master Orchestrator Parallel Execution & QA Verification", () => TestMultiAgentParallelOrchestrationAsync(tempRoot, archiveA));

                Console.WriteLine();
                Console.WriteLine($"RESULTS: {passed} passed, {failed} failed (total {passed + failed})");
                return failed == 0 ? 0 : 1;
            }
            finally
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }

        private static async Task RunTest(string name, Func<Task> body)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                await body().ConfigureAwait(false);
                sw.Stop();
                passed++;
                Console.WriteLine($"[PASS] {name} ({sw.ElapsedMilliseconds} ms)");
            }
            catch (Exception ex)
            {
                sw.Stop();
                failed++;
                Console.WriteLine($"[FAIL] {name} ({sw.ElapsedMilliseconds} ms): {ex.Message}");
                Console.WriteLine("       " + ex.StackTrace?.Split('\n').FirstOrDefault()?.Trim());
            }
        }

        private static void Assert(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("Assertion failed: " + message);
        }

        /// <summary>
        /// Builds TWO REAL GTA V RPF7 archives on disk using CodeWalker.Core.RpfFile.CreateNew
        /// populated with real serialized YtdFile texture dictionaries, XML, text, and a .ysc test resource.
        /// </summary>
        private static (string ArchiveA, string ArchiveB, string PatchFile) CreateRealTestArchives(string tempRoot)
        {
            var archiveA = Path.Combine(tempRoot, "test_vehicles_a.rpf");
            var archiveB = Path.Combine(tempRoot, "test_vehicles_b.rpf");
            var patchFile = Path.Combine(tempRoot, "patched_handling.meta");
            File.WriteAllText(patchFile, "<CHandlingDataMgr><HandlingData><Item name=\"adder\"/></HandlingData></CHandlingDataMgr>");

            var ytdBytesA = BuildRealYtdBytes(
                ("adder_body_diff_a", 64, 64, TextureFormat.D3DFMT_A8R8G8B8),
                ("adder_body_n", 64, 64, TextureFormat.D3DFMT_A8R8G8B8),
                ("adder_body_s", 32, 32, TextureFormat.D3DFMT_A8R8G8B8),
                ("adder_body_diff_b", 64, 64, TextureFormat.D3DFMT_A8R8G8B8));

            var ytdBytesB = BuildRealYtdBytes(
                ("adder_body_diff_a", 64, 64, TextureFormat.D3DFMT_A8R8G8B8),
                ("zentorno_paint_diff", 128, 128, TextureFormat.D3DFMT_A8R8G8B8));

            var rpfA = RpfFile.CreateNew(tempRoot, archiveA, RpfEncryption.OPEN);
            var modelsDirA = RpfFile.CreateDirectory(rpfA.Root, "vehicles");
            var scriptsDirA = RpfFile.CreateDirectory(rpfA.Root, "scripts");
            RpfFile.CreateFile(modelsDirA, "adder.ytd", ytdBytesA, true, true);
            RpfFile.CreateFile(rpfA.Root, "vehicles.meta", Encoding.UTF8.GetBytes("<CVehicleModelInfo__InitDataList><InitDatas><Item><modelName>adder</modelName></Item></InitDatas></CVehicleModelInfo__InitDataList>"), true, true);
            RpfFile.CreateFile(rpfA.Root, "readme.txt", Encoding.UTF8.GetBytes("test archive A"), true, true);
            RpfFile.CreateFile(scriptsDirA, "sample_mission.ysc", BuildMinimalRsc7Blob(10, 256), true, true);

            var rpfB = RpfFile.CreateNew(tempRoot, archiveB, RpfEncryption.OPEN);
            var modelsDirB = RpfFile.CreateDirectory(rpfB.Root, "vehicles");
            RpfFile.CreateFile(modelsDirB, "adder.ytd", ytdBytesB, true, true);
            RpfFile.CreateFile(modelsDirB, "zentorno.ytd", ytdBytesB, true, true);
            RpfFile.CreateFile(rpfB.Root, "vehicles.meta", Encoding.UTF8.GetBytes("<CVehicleModelInfo__InitDataList><InitDatas><Item><modelName>adder</modelName></Item></InitDatas></CVehicleModelInfo__InitDataList>"), true, true);

            return (archiveA, archiveB, patchFile);
        }

        private static byte[] BuildRealYtdBytes(params (string Name, ushort Width, ushort Height, TextureFormat Format)[] specs)
        {
            var textures = new List<Texture>();
            var hashes = new List<uint>();

            foreach (var (name, w, h, fmt) in specs)
            {
                JenkIndex.Ensure(name);
                var stride = (ushort)(w * 4);
                var data = new byte[stride * h];
                for (var i = 0; i < data.Length; i += 4)
                {
                    data[i] = 0x20;
                    data[i + 1] = 0x60;
                    data[i + 2] = 0xE0;
                    data[i + 3] = 0xFF;
                }

                var tex = new Texture
                {
                    Name = name,
                    NameHash = JenkHash.GenHash(name),
                    Width = w,
                    Height = h,
                    Depth = 1,
                    Levels = 1,
                    Stride = stride,
                    Format = fmt,
                    Data = new TextureData { FullData = data }
                };
                textures.Add(tex);
                hashes.Add(tex.NameHash);
            }

            var ytd = new YtdFile
            {
                TextureDict = new TextureDictionary
                {
                    Textures = new ResourcePointerList64<Texture> { data_items = textures.ToArray() },
                    TextureNameHashes = new ResourceSimpleList64_uint { data_items = hashes.ToArray() }
                }
            };
            return ytd.Save();
        }

        private static byte[] BuildMinimalRsc7Blob(uint version, int payloadBytes)
        {
            var blob = new byte[16 + payloadBytes];
            // RSC7 magic 0x37435352 little-endian
            blob[0] = 0x52; blob[1] = 0x53; blob[2] = 0x43; blob[3] = 0x37;
            BitConverter.GetBytes(version).CopyTo(blob, 4);
            BitConverter.GetBytes(0x00000010u).CopyTo(blob, 8);
            BitConverter.GetBytes(0x00000000u).CopyTo(blob, 12);
            return blob;
        }

        private static async Task TestStdioMcpServerProcessAsync(string tempRoot, string archiveA)
        {
            var rpfWalkerExe = Path.GetFullPath(Path.Combine(
                AppContext.BaseDirectory, "..", "..", "..", "..",
                "CodeWalker.RPFExplorer.WpfPrototype", "bin", "Release", "net10.0-windows", "RPF Walker.exe"));
            if (!File.Exists(rpfWalkerExe))
            {
                rpfWalkerExe = Path.GetFullPath(Path.Combine(
                    AppContext.BaseDirectory, "..", "..", "..", "..",
                    "CodeWalker.RPFExplorer.WpfPrototype", "bin", "Debug", "net10.0-windows", "RPF Walker.exe"));
            }
            Assert(File.Exists(rpfWalkerExe), "Unified RPF Walker.exe not found: " + rpfWalkerExe);

            // 1. Verify headless=false guard: starting RPF Walker.exe --mcp without a live GUI pipe MUST fail with exit code 2
            var missingPipe = "rpfwalker-no-gui-pipe-" + Guid.NewGuid().ToString("N")[..8];
            var failPsi = new ProcessStartInfo
            {
                FileName = rpfWalkerExe,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            failPsi.ArgumentList.Add("--mcp");
            failPsi.ArgumentList.Add("--read-only");
            failPsi.ArgumentList.Add("--pipe");
            failPsi.ArgumentList.Add(missingPipe);
            using (var failProc = Process.Start(failPsi))
            {
                Assert(failProc != null, "Failed to launch headless-rejection check.");
                using var ctsFail = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await failProc.WaitForExitAsync(ctsFail.Token);
                var errText = await failProc.StandardError.ReadToEndAsync();
                Assert(failProc.ExitCode == 2, $"Expected exit code 2 when GUI is absent (headless=false), got {failProc.ExitCode}.");
                Assert(errText.Contains("headless=false", StringComparison.OrdinalIgnoreCase), "Expected headless=false message on stderr.");
            }

            // 2. Verify built-in localhost Streamable HTTP MCP server inside the same process
            using (var httpRt = new RpfWalkerAiRuntime(bridge: new TestGuiApplicationBridge(archiveA, tempRoot), auditLogPath: Path.Combine(tempRoot, "audit-01-http.jsonl")))
            using (var httpServer = new LocalHttpMcpServer(httpRt.Mcp))
            {
                Assert(httpServer.Start(39451), "Failed to start LocalHttpMcpServer.");
                using var http = new HttpClient();
                var health = await http.GetStringAsync(httpServer.EndpointUrl + "/health");
                Assert(health.Contains("\"headless\":false", StringComparison.OrdinalIgnoreCase), "HTTP MCP health did not report headless=false.");
                var initPayload = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "initialize", @params = new { protocolVersion = "2024-11-05" } });
                using var postResp = await http.PostAsync(httpServer.EndpointUrl, new StringContent(initPayload, Encoding.UTF8, "application/json"));
                Assert(postResp.IsSuccessStatusCode, "HTTP MCP initialize POST failed.");
                var postBody = await postResp.Content.ReadAsStringAsync();
                Assert(postBody.Contains("rpfwalker-mcp", StringComparison.OrdinalIgnoreCase), "HTTP MCP initialize missing serverInfo.");
            }

            // 3. Start live GUI Named Pipe bridge server and verify unified RPF Walker.exe --mcp STDIO session
            var livePipe = "rpfwalker-live-gui-pipe-" + Guid.NewGuid().ToString("N")[..8];
            var liveToken = "stdio-live-gui-token-1234567890abcdef";
            using var pipeServer = new NamedPipeApplicationBridgeServer(new TestGuiApplicationBridge(archiveA, tempRoot), livePipe, liveToken);
            pipeServer.Start();
            await Task.Delay(120);

            var psi = new ProcessStartInfo
            {
                FileName = rpfWalkerExe,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false)
            };
            psi.ArgumentList.Add("--mcp");
            psi.ArgumentList.Add("--read-only");
            psi.ArgumentList.Add("--pipe");
            psi.ArgumentList.Add(livePipe);
            psi.ArgumentList.Add("--token");
            psi.ArgumentList.Add(liveToken);

            using var proc = Process.Start(psi);
            Assert(proc != null, "Failed to start RPF Walker.exe --mcp");

            async Task<JsonElement> RpcAsync(object reqObj)
            {
                await proc.StandardInput.WriteLineAsync(JsonSerializer.Serialize(reqObj));
                await proc.StandardInput.FlushAsync();
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var line = await proc.StandardOutput.ReadLineAsync(cts.Token);
                Assert(!string.IsNullOrWhiteSpace(line), "Empty stdout from STDIO MCP server.");
                using var doc = JsonDocument.Parse(line);
                return doc.RootElement.Clone();
            }

            var initResp = await RpcAsync(new { jsonrpc = "2.0", id = 1, method = "initialize", @params = new { protocolVersion = "2024-11-05", clientInfo = new { name = "test-client", version = "1.0" } } });
            Assert(initResp.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString() == "rpfwalker-mcp", "Unexpected MCP server name.");

            await proc.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", method = "notifications/initialized" }));
            await proc.StandardInput.FlushAsync();

            var toolsResp = await RpcAsync(new { jsonrpc = "2.0", id = 2, method = "tools/list" });
            var toolCount = toolsResp.GetProperty("result").GetProperty("tools").GetArrayLength();
            Assert(toolCount >= 60, $"Expected >= 60 registered MCP tools, got {toolCount}.");

            var openResp = await RpcAsync(new
            {
                jsonrpc = "2.0",
                id = 3,
                method = "tools/call",
                @params = new { name = "rpf_open_archive", arguments = new { archive_path = archiveA, open_in_gui = false } }
            });
            Assert(!openResp.GetProperty("result").GetProperty("isError").GetBoolean(), "rpf_open_archive over STDIO failed.");

            var listResp = await RpcAsync(new
            {
                jsonrpc = "2.0",
                id = 4,
                method = "tools/call",
                @params = new { name = "rpf_list_directory", arguments = new { archive_path = archiveA, recursive = true } }
            });
            var listText = listResp.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString();
            Assert(listText.Contains("adder.ytd", StringComparison.OrdinalIgnoreCase), "STDIO rpf_list_directory did not return adder.ytd.");

            proc.StandardInput.Close();
            using var exitCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await proc.WaitForExitAsync(exitCts.Token);
            Assert(proc.ExitCode == 0, $"rpfwalker-mcp.exe exited with code {proc.ExitCode}.");
        }

        private static async Task TestJsonRpcValidationAsync(string tempRoot, string archiveA)
        {
            using var rt = new RpfWalkerAiRuntime(bridge: new TestGuiApplicationBridge(archiveA, tempRoot), auditLogPath: Path.Combine(tempRoot, "audit-02.jsonl"));

            var parseErr = JsonDocument.Parse(await rt.Mcp.HandleRawJsonRpcAsync("{broken json")).RootElement.Clone();
            Assert(parseErr.GetProperty("error").GetProperty("code").GetInt32() == -32700, "Expected -32700 parse error.");

            var invalidReq = JsonDocument.Parse(await rt.Mcp.HandleRawJsonRpcAsync("{\"jsonrpc\":\"1.0\",\"id\":1,\"method\":\"ping\"}")).RootElement.Clone();
            Assert(invalidReq.GetProperty("error").GetProperty("code").GetInt32() == -32600, "Expected -32600 invalid request.");

            var notFound = JsonDocument.Parse(await rt.Mcp.HandleRawJsonRpcAsync("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"no_such_method\"}")).RootElement.Clone();
            Assert(notFound.GetProperty("error").GetProperty("code").GetInt32() == -32601, "Expected -32601 method not found.");

            var badTool = JsonDocument.Parse(await rt.Mcp.HandleRawJsonRpcAsync("{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{\"name\":\"nonexistent_tool\",\"arguments\":{}}}")).RootElement.Clone();
            Assert(badTool.GetProperty("error").GetProperty("code").GetInt32() == -32602, "Expected -32602 unknown tool.");

            var missingArg = await rt.Mcp.ExecuteToolAsync("rpf_open_archive", JsonDocument.Parse("{}").RootElement);
            Assert(missingArg.IsError, "Missing required archive_path must fail validation.");
        }

        private static async Task TestSecurityAndPermissionsAsync(string tempRoot, string archiveA, string patchFile)
        {
            var policy = new McpSecurityPolicy
            {
                ReadOnlyMode = true,
                RequireLocalAuthToken = true,
                LocalAuthToken = "secret-local-token-1234567890abcdef"
            };
            policy.AddAllowedRoot(tempRoot);

            using var rt = new RpfWalkerAiRuntime(bridge: new TestGuiApplicationBridge(archiveA, tempRoot), security: policy, auditLogPath: Path.Combine(tempRoot, "audit-03.jsonl"));

            // Unauthorized token rejected
            var unauth = JsonDocument.Parse(await rt.Mcp.HandleRawJsonRpcAsync(
                "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}", transportAuthToken: "wrong-token")).RootElement.Clone();
            Assert(unauth.GetProperty("error").GetProperty("code").GetInt32() == -32001, "Expected -32001 on bad auth token.");

            // Valid token succeeds
            var ok = JsonDocument.Parse(await rt.Mcp.HandleRawJsonRpcAsync(
                "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"ping\"}", transportAuthToken: policy.LocalAuthToken)).RootElement.Clone();
            Assert(ok.GetProperty("result").GetProperty("status").GetString() == "ok", "Expected ping ok with valid token.");

            // Path traversal rejected
            var traversal = await rt.Mcp.ExecuteToolAsync("rpf_open_archive",
                JsonSerializer.SerializeToElement(new { archive_path = Path.Combine(tempRoot, "..", "Windows", "win.ini") }));
            Assert(traversal.IsError, "Path traversal '..' must be rejected.");

            // Outside allowed root rejected
            var outsideRoot = await rt.Mcp.ExecuteToolAsync("rpf_open_archive",
                JsonSerializer.SerializeToElement(new { archive_path = @"C:\Windows\System32\drivers\etc\hosts" }));
            Assert(outsideRoot.IsError, "Paths outside AllowedRoots must be rejected.");

            // ADS rejected
            var ads = await rt.Mcp.ExecuteToolAsync("rpf_open_archive",
                JsonSerializer.SerializeToElement(new { archive_path = archiveA + ":hiddenStream" }));
            Assert(ads.IsError, "NTFS ADS must be rejected.");

            // Read-Only blocks write tool execution
            var writeBlocked = await rt.Mcp.ExecuteToolAsync("archive_apply_plan",
                JsonSerializer.SerializeToElement(new { plan_id = "fake" }));
            Assert(writeBlocked.IsError && writeBlocked.Content[0]["text"].ToString().Contains("READ-ONLY"), "Read-only mode must block archive_apply_plan.");
        }

        private static async Task TestRealRpfOperationsAsync(string tempRoot, string archiveA, string archiveB)
        {
            using var rt = new RpfWalkerAiRuntime(bridge: new TestGuiApplicationBridge(archiveA, tempRoot), auditLogPath: Path.Combine(tempRoot, "audit-04.jsonl"));

            var openA = await CallOkAsync(rt, "rpf_open_archive", new { archive_path = archiveA, open_in_gui = false });
            Assert(openA.GetProperty("opened").GetBoolean(), "Failed to open archiveA.");

            var info = await CallOkAsync(rt, "rpf_get_archive_info", new { archive_path = archiveA });
            Assert(info.GetProperty("Encryption").GetString() == "OPEN", "Expected OPEN encryption.");
            Assert(info.GetProperty("GrandTotalFileCount").GetInt32() >= 4, "Expected at least 4 files in archiveA.");

            var search = await CallOkAsync(rt, "rpf_search_files", new { archive_path = archiveA, extension = ".ytd" });
            Assert(search.GetProperty("TotalMatches").GetInt32() == 1, "Expected 1 YTD in archiveA.");

            var entryInfo = await CallOkAsync(rt, "rpf_get_entry_info", new { archive_path = archiveA, entry_path = @"vehicles\adder.ytd" });
            Assert(entryInfo.GetProperty("EntryKind").GetString() == "resource", "Expected resource entry for adder.ytd.");

            var extractDir = Path.Combine(tempRoot, "extracted_single");
            var extRes = await CallOkAsync(rt, "rpf_extract_file", new { archive_path = archiveA, entry_path = @"vehicles\adder.ytd", output_directory = extractDir });
            Assert(extRes.GetProperty("ExtractedCount").GetInt32() == 1, "Expected 1 extracted file.");
            var writtenFile = extRes.GetProperty("WrittenFiles")[0].GetString();
            Assert(File.Exists(writtenFile) && new FileInfo(writtenFile).Length > 16, "Extracted YTD file missing or empty.");

            var extractSubDir = Path.Combine(tempRoot, "extracted_dir");
            var dirExtRes = await CallOkAsync(rt, "rpf_extract_directory", new { archive_path = archiveA, directory_path = "vehicles", output_directory = extractSubDir });
            Assert(dirExtRes.GetProperty("ExtractedCount").GetInt32() == 1, "Expected 1 file from vehicles directory.");

            var compare = await CallOkAsync(rt, "rpf_compare_entries", new { left_archive_path = archiveA, right_archive_path = archiveB, compute_hashes = true });
            Assert(compare.GetProperty("AddedInRight").GetArrayLength() == 1, "Expected zentorno.ytd added in archiveB.");
            Assert(compare.GetProperty("RemovedFromLeft").GetArrayLength() == 2, "Expected readme.txt & sample_mission.ysc removed in archiveB.");
            Assert(compare.GetProperty("Modified").GetArrayLength() == 1, "Expected adder.ytd modified between A and B.");
            Assert(compare.GetProperty("IdenticalCount").GetInt32() == 1, "Expected vehicles.meta identical between A and B.");

            var analysis = await CallOkAsync(rt, "rpf_analyze_archive", new { archive_path = archiveA });
            Assert(analysis.GetProperty("TotalLogicalFileBytes").GetInt64() > 0, "Expected non-zero logical file bytes.");

            var validation = await CallOkAsync(rt, "rpf_validate_archive", new { archive_path = archiveA });
            Assert(validation.GetProperty("IsValid").GetBoolean(), "Expected archiveA to validate cleanly.");

            var jsonExport = Path.Combine(tempRoot, "meta.json");
            var csvExport = Path.Combine(tempRoot, "meta.csv");
            await CallOkAsync(rt, "rpf_export_metadata", new { archive_path = archiveA, output_path = jsonExport, format = "json" });
            await CallOkAsync(rt, "rpf_export_metadata", new { archive_path = archiveA, output_path = csvExport, format = "csv" });
            Assert(File.Exists(jsonExport) && File.Exists(csvExport), "Metadata exports missing.");

            var closed = await CallOkAsync(rt, "rpf_close_archive", new { archive_path = archiveA });
            Assert(closed.GetProperty("closedWorkspace").GetBoolean(), "Expected archive close success.");
        }

        private static async Task TestGtaAssetIntelligenceAsync(string tempRoot, string archiveA)
        {
            using var rt = new RpfWalkerAiRuntime(bridge: new TestGuiApplicationBridge(archiveA, tempRoot), auditLogPath: Path.Combine(tempRoot, "audit-05.jsonl"));
            await CallOkAsync(rt, "rpf_open_archive", new { archive_path = archiveA, open_in_gui = false });

            // Real YTD parsing
            var ytdId = await CallOkAsync(rt, "gta_identify_asset", new { archive_path = archiveA, entry_path = @"vehicles\adder.ytd" });
            Assert(ytdId.GetProperty("FormatCode").GetString() == "YTD", "Expected YTD format.");
            Assert(ytdId.GetProperty("SupportLevel").GetString() == "Full", "Expected Full parser support for YTD.");

            var ytdAnalysis = await CallOkAsync(rt, "texture_analyze_ytd", new { archive_path = archiveA, entry_path = @"vehicles\adder.ytd" });
            Assert(ytdAnalysis.GetProperty("count").GetInt32() == 4, "Expected 4 real textures inside adder.ytd.");

            var texSearch = await CallOkAsync(rt, "gta_search_textures", new { archive_path = archiveA, role = "Normal" });
            Assert(texSearch.GetProperty("count").GetInt32() == 1, "Expected 1 Normal texture (adder_body_n).");

            var similar = await CallOkAsync(rt, "texture_find_similar", new { archive_path = archiveA, texture_name = "adder_body_diff_a" });
            Assert(similar.GetProperty("count").GetInt32() >= 1, "Expected similar texture match (adder_body_diff_b).");

            var unused = await CallOkAsync(rt, "texture_find_unused", new { archive_path = archiveA });
            Assert(unused.GetProperty("unusedCount").GetInt32() == 4, "All 4 textures are unused because no model references them in archiveA.");

            // Honest YSC boundary test (must NOT claim full bytecode parsing!)
            var yscId = await CallOkAsync(rt, "gta_identify_asset", new { archive_path = archiveA, entry_path = @"scripts\sample_mission.ysc" });
            Assert(yscId.GetProperty("FormatCode").GetString() == "YSC", "Expected YSC format.");
            Assert(yscId.GetProperty("SupportLevel").GetString() == "PartialHeaderOnly", "YSC must honestly report PartialHeaderOnly.");

            var yscAnalysis = await CallOkAsync(rt, "gta_analyze_asset", new { archive_path = archiveA, entry_path = @"scripts\sample_mission.ysc" });
            Assert(yscAnalysis.GetProperty("Metadata").GetProperty("parserImplemented").GetBoolean() == false, "YSC must report parserImplemented=false.");
        }

        private static async Task TestBackupConfirmedEditAndRestoreAsync(string tempRoot, string archiveA, string patchFile)
        {
            var copyArchive = Path.Combine(tempRoot, "editable_copy.rpf");
            File.Copy(archiveA, copyArchive, true);

            var policy = new McpSecurityPolicy { ReadOnlyMode = false };
            policy.AddAllowedRoot(tempRoot);
            using var rt = new RpfWalkerAiRuntime(bridge: new TestGuiApplicationBridge(copyArchive, tempRoot), security: policy, auditLogPath: Path.Combine(tempRoot, "audit-06.jsonl"));
            await CallOkAsync(rt, "rpf_open_archive", new { archive_path = copyArchive, open_in_gui = false });

            // Step 1: Create change plan (dry-run)
            var planResp = await CallOkAsync(rt, "archive_create_change_plan", new
            {
                archive_path = copyArchive,
                summary = "Add patched_handling.meta to archive root",
                changes = new[]
                {
                    new { action = "add", target_entry_path = "", source_local_path = patchFile, new_name = "handling.meta" }
                }
            });
            var planId = planResp.GetProperty("plan").GetProperty("PlanId").GetString();
            Assert(!string.IsNullOrWhiteSpace(planId), "PlanId missing.");

            // Step 2: Applying BEFORE confirmation MUST FAIL
            var unconfirmed = await rt.Mcp.ExecuteToolAsync("archive_apply_plan", JsonSerializer.SerializeToElement(new { plan_id = planId }));
            Assert(unconfirmed.IsError, "Unconfirmed change plan must NOT be applied.");

            // Step 3: Confirm plan explicitly
            await CallOkAsync(rt, "archive_confirm_plan", new { plan_id = planId, approve = true, confirmed_by = "test-user" });

            // Step 4: Apply plan -> creates SHA-256 backup + writes file + post-validates
            var applied = await CallOkAsync(rt, "archive_apply_plan", new { plan_id = planId });
            Assert(applied.GetProperty("applied").GetBoolean(), "Expected applied=true.");
            var backupPath = applied.GetProperty("backup").GetProperty("BackupFilePath").GetString();
            Assert(File.Exists(backupPath), "Automatic backup file must exist.");

            var afterSearch = await CallOkAsync(rt, "rpf_search_files", new { archive_path = copyArchive, query = "handling.meta" });
            Assert(afterSearch.GetProperty("TotalMatches").GetInt32() == 1, "Added handling.meta must exist in modified RPF.");

            // Step 5: Restore from verified backup -> handling.meta disappears cleanly!
            var restored = await CallOkAsync(rt, "archive_restore_backup", new { backup_file_path = backupPath, target_archive_path = copyArchive });
            Assert(restored.GetProperty("restored").GetBoolean(), "Backup restore failed.");
            Assert(restored.GetProperty("validation").GetProperty("IsValid").GetBoolean(), "Restored archive failed validation.");

            var restoredSearch = await CallOkAsync(rt, "rpf_search_files", new { archive_path = copyArchive, query = "handling.meta" });
            Assert(restoredSearch.GetProperty("TotalMatches").GetInt32() == 0, "handling.meta should be absent after backup restore.");
        }

        private static async Task TestArchiveDiagnosticsAsync(string tempRoot, string archiveA)
        {
            using var rt = new RpfWalkerAiRuntime(bridge: new TestGuiApplicationBridge(archiveA, tempRoot), auditLogPath: Path.Combine(tempRoot, "audit-07.jsonl"));
            var diag = await CallOkAsync(rt, "archive_diagnose", new { archive_path = archiveA });
            Assert(diag.GetProperty("ValidRpf7Header").GetBoolean(), "Expected valid RPF7 header.");
            Assert(diag.GetProperty("PayloadValidationPassed").GetBoolean(), "Expected payload validation pass.");
            Assert(diag.GetProperty("NeedsArchiveFix").GetBoolean(), "OPEN archive should flag NeedsArchiveFix=true.");

            var preview = await CallOkAsync(rt, "archive_repair_preview", new { archive_path = archiveA, repair_action = "defrag" });
            Assert(preview.GetProperty("ProposedAction").GetString() == "defrag", "Expected defrag preview action.");
            Assert(preview.GetProperty("RequiresUserConfirmation").GetBoolean(), "Repair preview must require user confirmation.");

            var recPlan = await CallOkAsync(rt, "archive_create_recovery_plan", new { archive_path = archiveA, repair_action = "defrag" });
            var planId = recPlan.GetProperty("PlanId").GetString();
            Assert(!string.IsNullOrWhiteSpace(planId), "Recovery plan ID missing.");

            // Read-only mode must block archive_repair_execute
            var blocked = await rt.Mcp.ExecuteToolAsync("archive_repair_execute", JsonSerializer.SerializeToElement(new { plan_id = planId }));
            Assert(blocked.IsError, "archive_repair_execute must be blocked in read-only mode.");
        }

        private static async Task TestNamedPipeBridgeAndViewerToolsAsync(string tempRoot, string archiveA)
        {
            var pipeName = "rpfwalker-test-pipe-" + Guid.NewGuid().ToString("N")[..8];
            var token = "pipe-auth-token-9876543210fedcba";
            var fakeGui = new TestGuiApplicationBridge(archiveA, tempRoot);

            using var pipeServer = new NamedPipeApplicationBridgeServer(fakeGui, pipeName, token);
            pipeServer.Start();
            await Task.Delay(120);

            // Bad token must fail to connect cleanly (no headless fallback)
            var badClient = new NamedPipeApplicationBridgeClient(pipeName, "wrong-token");
            Assert(!await badClient.ProbeAsync(), "Bridge client with wrong token must not authenticate.");

            // Valid token connects to live bridge
            var goodClient = new NamedPipeApplicationBridgeClient(pipeName, token);
            Assert(await goodClient.ProbeAsync(), "Bridge client with valid token failed to probe pipe server.");

            using var rt = new RpfWalkerAiRuntime(bridge: goodClient, auditLogPath: Path.Combine(tempRoot, "audit-08.jsonl"));

            var appStatus = await CallOkAsync(rt, "app_get_status", new { });
            Assert(appStatus.GetProperty("GuiConnected").GetBoolean(), "Expected GuiConnected=true over Named Pipe.");

            var state = await CallOkAsync(rt, "viewer_get_state", new { });
            Assert(state.GetProperty("IsOpen").GetBoolean(), "Expected viewer IsOpen=true.");

            var loaded = await CallOkAsync(rt, "viewer_get_loaded_model", new { });
            Assert(loaded.GetProperty("loaded").GetBoolean(), "Expected loaded=true.");

            var info = await CallOkAsync(rt, "viewer_get_model_info", new { });
            Assert(info.GetProperty("VertexCount").GetInt32() == 12480, "Expected model VertexCount=12480.");

            var geom = await CallOkAsync(rt, "viewer_get_geometry_info", new { });
            Assert(geom.GetProperty("Meshes").GetArrayLength() == 2, "Expected 2 meshes.");

            var mats = await CallOkAsync(rt, "viewer_get_materials", new { });
            Assert(mats.GetProperty("count").GetInt32() == 2, "Expected 2 materials.");

            var tex = await CallOkAsync(rt, "viewer_get_textures", new { });
            Assert(tex.GetProperty("count").GetInt32() == 3, "Expected 3 textures.");

            var shaders = await CallOkAsync(rt, "viewer_get_shader_info", new { });
            Assert(shaders.GetProperty("count").GetInt32() == 2, "Expected 2 shaders.");

            var cam = await CallOkAsync(rt, "viewer_get_camera_state", new { });
            Assert(cam.GetProperty("Distance").GetSingle() > 1f, "Expected valid camera distance.");

            var shotPath = Path.Combine(tempRoot, "viewer_shot.png");
            var shot = await CallOkAsync(rt, "viewer_take_screenshot", new { output_path = shotPath, width = 512, height = 512 });
            Assert(shot.GetProperty("Success").GetBoolean() && File.Exists(shotPath), "Screenshot failed.");

            var loadRes = await CallOkAsync(rt, "viewer_load_asset", new { archive_path = archiveA, entry_path = @"vehicles\adder.yft" });
            Assert(loadRes.GetProperty("DisplayName").GetString() == "adder.yft", "viewer_load_asset did not update active model.");

            var unloadRes = await CallOkAsync(rt, "viewer_unload_asset", new { });
            Assert(unloadRes.GetProperty("unloaded").GetBoolean(), "viewer_unload_asset failed.");
        }

        private static async Task TestResourcesAndPromptsAsync(string tempRoot, string archiveA)
        {
            using var rt = new RpfWalkerAiRuntime(bridge: new TestGuiApplicationBridge(archiveA, tempRoot), auditLogPath: Path.Combine(tempRoot, "audit-09.jsonl"));
            await CallOkAsync(rt, "rpf_open_archive", new { archive_path = archiveA, open_in_gui = false });

            var expectedResources = new[]
            {
                "rpfwalker://application/status",
                "rpfwalker://application/capabilities",
                "rpfwalker://archives/active",
                "rpfwalker://viewer/current",
                "rpfwalker://assets/current",
                "rpfwalker://diagnostics/recent"
            };
            var resList = rt.Mcp.GetResources();
            Assert(resList.Count == 6, $"Expected 6 MCP resources, got {resList.Count}.");
            foreach (var uri in expectedResources)
            {
                var resp = JsonDocument.Parse(await rt.Mcp.HandleRawJsonRpcAsync(
                    JsonSerializer.Serialize(new { jsonrpc = "2.0", id = uri, method = "resources/read", @params = new { uri } }))).RootElement.Clone();
                var text = resp.GetProperty("result").GetProperty("contents")[0].GetProperty("text").GetString();
                Assert(!string.IsNullOrWhiteSpace(text), $"Empty content for resource {uri}");
            }

            var prompts = rt.Mcp.GetPrompts();
            Assert(prompts.Count == 8, $"Expected 8 MCP prompts, got {prompts.Count}.");
            foreach (var p in prompts)
            {
                var resp = JsonDocument.Parse(await rt.Mcp.HandleRawJsonRpcAsync(
                    JsonSerializer.Serialize(new
                    {
                        jsonrpc = "2.0",
                        id = p.Name,
                        method = "prompts/get",
                        @params = new { name = p.Name, arguments = new { archive_path = archiveA, asset_path = "adder.ytd", left_path = archiveA, right_path = archiveA } }
                    }))).RootElement.Clone();
                var text = resp.GetProperty("result").GetProperty("messages")[0].GetProperty("content").GetProperty("text").GetString();
                Assert(!string.IsNullOrWhiteSpace(text), $"Empty prompt text for {p.Name}");
            }
        }

        private static async Task TestCancellationAsync(string tempRoot, string archiveA)
        {
            using var rt = new RpfWalkerAiRuntime(bridge: new TestGuiApplicationBridge(archiveA, tempRoot), auditLogPath: Path.Combine(tempRoot, "audit-10.jsonl"));
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            var cancelled = false;
            try
            {
                await rt.Mcp.ExecuteToolAsync("rpf_open_archive",
                    JsonSerializer.SerializeToElement(new { archive_path = archiveA }),
                    ct: cts.Token);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }
            Assert(cancelled, "Expected OperationCanceledException on cancelled tool execution.");
        }

        private static async Task TestGeminiAgentToolLoopAsync(string tempRoot, string archiveA)
        {
            var scriptedGemini = new ScriptedToolCallingGeminiClient(archiveA);
            using var rt = new RpfWalkerAiRuntime(bridge: new TestGuiApplicationBridge(archiveA, tempRoot), geminiClient: scriptedGemini, auditLogPath: Path.Combine(tempRoot, "audit-11.jsonl"));

            await rt.SharedContext.RefreshLiveContextAsync(rt.Bridge, rt.Workspace, rt.OperationLog);
            var report = await rt.SingleAgentSession.SendAsync("Open the archive and summarize its texture count.");
            Assert(report.Completed && report.UsedGeminiApi, "Gemini agent session did not complete.");
            Assert(report.ToolTraces.Count == 2, $"Expected 2 MCP tool calls (rpf_open_archive + gta_search_textures), got {report.ToolTraces.Count}.");
            Assert(report.ToolTraces.All(t => !t.IsError), "Expected all tool calls in Gemini loop to succeed.");
            Assert(report.ResponseText.Contains("4 textures", StringComparison.OrdinalIgnoreCase), "Final Gemini answer did not reflect real tool output.");
        }

        private static async Task TestMultiAgentIsolationAndRegistryAsync(string tempRoot, string archiveA)
        {
            using var rt = new RpfWalkerAiRuntime(bridge: new TestGuiApplicationBridge(archiveA, tempRoot), auditLogPath: Path.Combine(tempRoot, "audit-12.jsonl"));

            var agents = rt.AgentRegistry.GetAllAgents();
            Assert(agents.Count == 8, $"Expected 8 default specialized subagents, got {agents.Count}.");
            Assert(agents.All(a => !a.CanDelegate), "No subagent may have CanDelegate=true.");

            // Strict allowlist enforcement: research_specialist cannot invoke archive_apply_plan
            var research = rt.AgentRegistry.GetAgent("research_specialist");
            var denied = await rt.Mcp.ExecuteToolAsync(
                "archive_apply_plan",
                JsonSerializer.SerializeToElement(new { plan_id = "x" }),
                actor: research.AgentId,
                allowedTools: research.AllowedTools);
            Assert(denied.IsError && denied.Content[0]["text"].ToString().Contains("not permitted"), "Subagent allowlist did not block disallowed tool.");

            // Shared context secret scrubbing & layer filtering
            rt.SharedContext.RecordMemory("rpf_archive_specialist", "test", "Found token AIzaSyAbCdEfGhIjKlMnOpQrStUvWxYz12345 in note", "test");
            var scoped = rt.SharedContext.BuildScopedContextForAgent(research);
            Assert(!scoped.Contains("AIzaSy"), "API key was NOT scrubbed from shared agent memory!");
            Assert(scoped.Contains("PROJECT_CONTEXT") && !scoped.Contains("VIEWER_CONTEXT"), "Agent received context layers outside its RequiredContextLayers.");

            // Extensible future agent registration (Phase 16.8)
            Assert(rt.AgentRegistry.GetPlannedExtensionSlots().Count == 10, "Expected 10 planned future extension slots.");
            rt.AgentRegistry.RegisterAgent(new AgentDefinition
            {
                AgentId = "vehicle_modding_agent",
                Name = "Vehicle Modding Agent",
                Specialization = "Custom test plugin specialist",
                AllowedTools = new List<string> { "gta_search_models" }
            });
            Assert(rt.AgentRegistry.GetAllAgents().Count == 9, "Dynamic RegisterAgent failed.");
            Assert(rt.AgentRegistry.UnregisterAgent("vehicle_modding_agent"), "Dynamic UnregisterAgent failed.");
        }

        private static async Task TestMultiAgentParallelOrchestrationAsync(string tempRoot, string archiveA)
        {
            var fakeGui = new TestGuiApplicationBridge(archiveA, tempRoot);
            using var rt = new RpfWalkerAiRuntime(bridge: fakeGui, geminiClient: new UnconfiguredTestGeminiClient(), auditLogPath: Path.Combine(tempRoot, "audit-13.jsonl"));
            await CallOkAsync(rt, "rpf_open_archive", new { archive_path = archiveA, open_in_gui = false });

            // Canonical Phase 16.4 parallel workflow!
            var report = await rt.MasterOrchestrator.ExecuteRequestAsync(
                "Полностью проанализируй эту модель GTA V",
                explicitArchivePath: archiveA,
                explicitEntryPath: @"vehicles\adder.ytd");

            Assert(report.SubagentResults.Count >= 4, $"Expected >= 4 parallel specialist results, got {report.SubagentResults.Count}.");
            Assert(report.SubagentResults.Any(r => r.AgentId == "model_3d_specialist"), "Missing model_3d_specialist.");
            Assert(report.SubagentResults.Any(r => r.AgentId == "texture_material_specialist"), "Missing texture_material_specialist.");
            Assert(report.SubagentResults.Any(r => r.AgentId == "gtav_asset_specialist"), "Missing gtav_asset_specialist.");
            Assert(report.SubagentResults.Any(r => r.AgentId == "research_specialist"), "Missing research_specialist.");
            Assert(report.QaVerification != null && report.QaVerification.AgentId == "qa_validation_specialist", "Missing QA verification pass.");

            // Verify standardized Phase 16.3 JSON contract on every subagent result
            foreach (var r in report.SubagentResults)
            {
                var json = JsonSerializer.Serialize(r);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                Assert(root.TryGetProperty("agent_id", out _), "Missing agent_id field.");
                Assert(root.TryGetProperty("task_id", out _), "Missing task_id field.");
                Assert(root.TryGetProperty("status", out _), "Missing status field.");
                Assert(root.TryGetProperty("summary", out _), "Missing summary field.");
                Assert(root.TryGetProperty("findings", out _), "Missing findings array.");
                Assert(root.TryGetProperty("evidence", out _), "Missing evidence array.");
                Assert(root.TryGetProperty("warnings", out _), "Missing warnings array.");
                Assert(root.TryGetProperty("recommended_next_steps", out _), "Missing recommended_next_steps array.");
            }
            Assert(!string.IsNullOrWhiteSpace(report.FinalAnswer), "Master orchestrator produced empty final answer.");
        }

        private static async Task<JsonElement> CallOkAsync(RpfWalkerAiRuntime rt, string toolName, object args)
        {
            var res = await rt.Mcp.ExecuteToolAsync(toolName, JsonSerializer.SerializeToElement(args));
            var txt = res.Content.FirstOrDefault()?.TryGetValue("text", out var t) == true ? t?.ToString() : string.Empty;
            Assert(!res.IsError, $"Tool '{toolName}' failed unexpectedly: {txt}");
            using var doc = JsonDocument.Parse(txt);
            return doc.RootElement.Clone();
        }

        private sealed class UnconfiguredTestGeminiClient : IGeminiClient
        {
            public bool IsConfigured => false;
            public string DefaultModel { get; set; } = "offline-test";
            public Task<GeminiGenerationResponse> GenerateAsync(GeminiGenerationRequest request, CancellationToken ct = default) =>
                throw new InvalidOperationException("Should not be invoked when unconfigured.");
        }

        private sealed class ScriptedToolCallingGeminiClient : IGeminiClient
        {
            private readonly string archivePath;
            private int turn;
            public ScriptedToolCallingGeminiClient(string archivePath) => this.archivePath = archivePath;
            public bool IsConfigured => true;
            public string DefaultModel { get; set; } = "gemini-2.5-flash-test";

            public Task<GeminiGenerationResponse> GenerateAsync(GeminiGenerationRequest request, CancellationToken ct = default)
            {
                ct.ThrowIfCancellationRequested();
                turn++;
                if (turn == 1)
                {
                    return Task.FromResult(new GeminiGenerationResponse
                    {
                        FunctionCalls = new List<GeminiFunctionCall>
                        {
                            new GeminiFunctionCall
                            {
                                Name = "rpf_open_archive",
                                Args = JsonSerializer.SerializeToElement(new { archive_path = archivePath, open_in_gui = false })
                            }
                        }
                    });
                }
                if (turn == 2)
                {
                    return Task.FromResult(new GeminiGenerationResponse
                    {
                        FunctionCalls = new List<GeminiFunctionCall>
                        {
                            new GeminiFunctionCall
                            {
                                Name = "gta_search_textures",
                                Args = JsonSerializer.SerializeToElement(new { archive_path = archivePath })
                            }
                        }
                    });
                }

                // Verify the functionResponse actually contained real data from CodeWalker YTD parsing!
                var lastToolOutput = JsonSerializer.Serialize(request.Messages.Last().Parts.First().FunctionResponse?.Response);
                var hasAdderTex = lastToolOutput.Contains("adder_body_diff_a", StringComparison.OrdinalIgnoreCase);
                return Task.FromResult(new GeminiGenerationResponse
                {
                    Text = hasAdderTex
                        ? "Archive opened and verified: found 4 textures including adder_body_diff_a."
                        : "Tool output did not contain expected texture."
                });
            }
        }

        private sealed class TestGuiApplicationBridge : IApplicationBridge
        {
            private readonly string archivePath;
            private readonly string tempDir;
            private bool viewerOpen = true;
            private string modelName = "adder.yft";

            public TestGuiApplicationBridge(string archivePath, string tempDir)
            {
                this.archivePath = archivePath;
                this.tempDir = tempDir;
            }

            public bool IsGuiConnected => true;

            public Task<AppStatusSnapshot> GetStatusAsync(CancellationToken ct = default) => Task.FromResult(new AppStatusSnapshot
            {
                ApplicationName = "RPF Walker",
                Mode = "LiveGui",
                GuiConnected = true,
                ActiveArchivePath = archivePath,
                OpenArchiveCount = 1,
                OpenViewerCount = viewerOpen ? 1 : 0
            });

            public Task<IReadOnlyList<OpenDocumentInfo>> GetOpenDocumentsAsync(CancellationToken ct = default) =>
                Task.FromResult<IReadOnlyList<OpenDocumentInfo>>(new[]
                {
                    new OpenDocumentInfo { Kind = "Archive", Title = Path.GetFileName(archivePath), Path = archivePath, IsActive = true },
                    new OpenDocumentInfo { Kind = "ModelViewer", Title = modelName, Path = @"vehicles\" + modelName, SourceArchivePath = archivePath, IsActive = viewerOpen }
                });

            public Task<ActiveArchiveSnapshot> GetActiveArchiveAsync(CancellationToken ct = default) => Task.FromResult(new ActiveArchiveSnapshot
            {
                HasActiveArchive = true,
                ArchivePath = archivePath,
                CurrentFolderPath = "vehicles",
                SelectedEntryName = "adder.ytd",
                SelectedEntryPath = @"vehicles\adder.ytd",
                VisibleRowCount = 4
            });

            public Task<ApplicationSettingsSnapshot> GetSettingsAsync(CancellationToken ct = default) => Task.FromResult(new ApplicationSettingsSnapshot
            {
                Theme = "Dark",
                UseRustEngine = true
            });

            public Task<bool> OpenArchiveInGuiAsync(string path, CancellationToken ct = default) => Task.FromResult(true);
            public Task<bool> CloseArchiveInGuiAsync(string path, CancellationToken ct = default) => Task.FromResult(true);
            public Task<bool> RefreshArchiveInGuiAsync(string path, CancellationToken ct = default) => Task.FromResult(true);

            public Task<ViewerStateSnapshot> GetViewerStateAsync(CancellationToken ct = default) => Task.FromResult(new ViewerStateSnapshot
            {
                IsOpen = viewerOpen,
                IsSceneLoaded = viewerOpen,
                ActiveViewerCount = viewerOpen ? 1 : 0,
                DisplayName = modelName,
                SourcePath = @"vehicles\" + modelName,
                SourceArchivePath = archivePath,
                AssetFormat = "YFT",
                ActiveLod = "High",
                LightingMode = "Studio",
                IsFragment = true,
                IsVehicleFragment = true
            });

            public Task<ViewerModelInfoSnapshot> GetViewerModelInfoAsync(CancellationToken ct = default) => Task.FromResult(viewerOpen
                ? new ViewerModelInfoSnapshot
                {
                    DisplayName = modelName,
                    Format = "YFT",
                    MeshCount = 2,
                    VertexCount = 12480,
                    TriangleCount = 18600,
                    BoneCount = 42,
                    MaterialCount = 2,
                    UniqueTextureCount = 3,
                    AvailableLods = new List<string> { "High", "Med", "Low" },
                    IsFragment = true,
                    IsVehicleFragment = true,
                    BoundingBox = new BoundingBoxSnapshot { Min = new[] { -1f, 0f, -2.2f }, Max = new[] { 1f, 1.3f, 2.2f }, Dimensions = new[] { 2f, 1.3f, 4.4f }, BoundingRadius = 2.5f }
                }
                : null);

            public Task<ViewerGeometryInfoSnapshot> GetViewerGeometryInfoAsync(CancellationToken ct = default) => Task.FromResult(viewerOpen
                ? new ViewerGeometryInfoSnapshot
                {
                    DisplayName = modelName,
                    TotalMeshes = 2,
                    TotalVertices = 12480,
                    TotalTriangles = 18600,
                    Meshes = new List<ViewerMeshItemSnapshot>
                    {
                        new ViewerMeshItemSnapshot { Index = 0, Name = "chassis", LodName = "High", Material = "vehicle_paint1", Shader = "vehicle_paint1", ShaderFileName = "vehicle_paint1.sps", VertexCount = 9000, TriangleCount = 13500, IsVehiclePaint = true },
                        new ViewerMeshItemSnapshot { Index = 1, Name = "windscreen", LodName = "High", Material = "vehicle_vehglass", Shader = "vehicle_vehglass", ShaderFileName = "vehicle_vehglass.sps", VertexCount = 3480, TriangleCount = 5100 }
                    }
                }
                : null);

            public Task<IReadOnlyList<ViewerMaterialInfoSnapshot>> GetViewerMaterialsAsync(CancellationToken ct = default) =>
                Task.FromResult<IReadOnlyList<ViewerMaterialInfoSnapshot>>(viewerOpen
                    ? new[]
                    {
                        new ViewerMaterialInfoSnapshot { Name = "vehicle_paint1", Shader = "vehicle_paint1", ShaderFileName = "vehicle_paint1.sps", ShaderBucket = "Basic", MeshCount = 1 },
                        new ViewerMaterialInfoSnapshot { Name = "vehicle_vehglass", Shader = "vehicle_vehglass", ShaderFileName = "vehicle_vehglass.sps", ShaderBucket = "Glass", MeshCount = 1 }
                    }
                    : Array.Empty<ViewerMaterialInfoSnapshot>());

            public Task<IReadOnlyList<ViewerTextureRefSnapshot>> GetViewerTexturesAsync(CancellationToken ct = default) =>
                Task.FromResult<IReadOnlyList<ViewerTextureRefSnapshot>>(viewerOpen
                    ? new[]
                    {
                        new ViewerTextureRefSnapshot { Name = "adder_body_diff_a", SamplerName = "DiffuseSampler", Status = "Resolved", Dimensions = "64x64", Format = "A8R8G8B8", InferredRole = "Diffuse" },
                        new ViewerTextureRefSnapshot { Name = "adder_body_n", SamplerName = "BumpSampler", Status = "Resolved", Dimensions = "64x64", Format = "A8R8G8B8", InferredRole = "Normal" },
                        new ViewerTextureRefSnapshot { Name = "adder_body_s", SamplerName = "SpecSampler", Status = "Resolved", Dimensions = "32x32", Format = "A8R8G8B8", InferredRole = "Specular" }
                    }
                    : Array.Empty<ViewerTextureRefSnapshot>());

            public Task<IReadOnlyList<ViewerShaderInfoSnapshot>> GetViewerShaderInfoAsync(CancellationToken ct = default) =>
                Task.FromResult<IReadOnlyList<ViewerShaderInfoSnapshot>>(viewerOpen
                    ? new[]
                    {
                        new ViewerShaderInfoSnapshot { ShaderName = "vehicle_paint1", ShaderFileName = "vehicle_paint1.sps", UsageCount = 1, SamplerSlots = new List<string> { "DiffuseSampler", "BumpSampler", "SpecSampler" } },
                        new ViewerShaderInfoSnapshot { ShaderName = "vehicle_vehglass", ShaderFileName = "vehicle_vehglass.sps", UsageCount = 1, SamplerSlots = new List<string> { "DiffuseSampler" } }
                    }
                    : Array.Empty<ViewerShaderInfoSnapshot>());

            public Task<ViewerCameraStateSnapshot> GetViewerCameraStateAsync(CancellationToken ct = default) =>
                Task.FromResult(viewerOpen
                    ? new ViewerCameraStateSnapshot { YawDegrees = 235f, PitchDegrees = 6f, Distance = 3.65f, FovDegrees = 32f, LightingMode = "Studio", BackdropMode = "graphite" }
                    : null);

            public Task<ViewerScreenshotResult> TakeViewerScreenshotAsync(string outputPath, int width, int height, bool includeBase64, CancellationToken ct = default)
            {
                var target = string.IsNullOrWhiteSpace(outputPath) ? Path.Combine(tempDir, "shot.png") : outputPath;
                // Minimal valid PNG header bytes written for bridge transport test
                File.WriteAllBytes(target, new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D });
                return Task.FromResult(new ViewerScreenshotResult { Success = true, OutputPath = target, Width = width, Height = height, FileSizeBytes = 12, Format = "PNG" });
            }

            public Task<ViewerStateSnapshot> LoadAssetInViewerAsync(string arch, string entry, string local, CancellationToken ct = default)
            {
                viewerOpen = true;
                modelName = Path.GetFileName(entry ?? local ?? "model.ydr");
                return GetViewerStateAsync(ct);
            }

            public Task<bool> UnloadViewerAssetAsync(CancellationToken ct = default)
            {
                viewerOpen = false;
                return Task.FromResult(true);
            }
        }
    }
}
