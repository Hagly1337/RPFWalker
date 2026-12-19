// CodeWalker.AI/RpfWalkerAiRuntime.cs
using CodeWalker.AI.Bridge;
using CodeWalker.AI.Gemini;
using CodeWalker.AI.Mcp;
using CodeWalker.AI.MultiAgent;
using CodeWalker.AI.Security;
using CodeWalker.AI.Services;
using System;

namespace CodeWalker.AI
{
    /// <summary>
    /// Unified composition root for RPFWalker AI, MCP Server, Gemini Agent, and Multi-Agent Orchestrator.
    /// Used identically by both the standalone STDIO MCP server executable and the live WPF RPFWalker UI.
    /// </summary>
    public sealed class RpfWalkerAiRuntime : IDisposable
    {
        public McpSecurityPolicy Security { get; }
        public PendingConfirmationManager Confirmations { get; }
        public OperationLogService OperationLog { get; }
        public ArchiveWriteCoordinator WriteCoordinator { get; }
        public RpfWorkspaceService Workspace { get; }
        public GtaAssetIntelligenceService AssetIntelligence { get; }
        public ArchiveDiagnosticsService Diagnostics { get; }
        public ModelWorkshopService ModelWorkshop { get; }
        public ModsWorkspaceService ModsWorkspace { get; }
        public IApplicationBridge Bridge { get; }
        public McpServerEngine Mcp { get; }
        public SharedContextStore SharedContext { get; }
        public AgentRegistry AgentRegistry { get; }
        public IGeminiClient GeminiClient { get; }
        public GeminiAgentSession SingleAgentSession { get; }
        public SpecialistAgentRunner SpecialistRunner { get; }
        public MasterOrchestrator MasterOrchestrator { get; }

        public RpfWalkerAiRuntime(
            IApplicationBridge bridge,
            McpSecurityPolicy security = null,
            IGeminiClient geminiClient = null,
            string gtaPath = null,
            bool gtaGen9 = false,
            string auditLogPath = null)
        {
            Bridge = bridge ?? throw new ArgumentNullException(nameof(bridge),
                "RPFWalker AI/MCP requires an active GUI Application Bridge (headless=false).");

            Security = security ?? new McpSecurityPolicy { ReadOnlyMode = true };
            Confirmations = new PendingConfirmationManager();
            OperationLog = new OperationLogService(500, auditLogPath);
            WriteCoordinator = new ArchiveWriteCoordinator();
            Workspace = new RpfWorkspaceService(Security, Confirmations, OperationLog, WriteCoordinator);

            if (!string.IsNullOrWhiteSpace(gtaPath))
                Workspace.ConfigureGtaContext(gtaPath, gtaGen9);
            else
                RpfKeyInitializer.EnsureLoaded(null, false, out _, out _);

            AssetIntelligence = new GtaAssetIntelligenceService(Workspace, Security);
            Diagnostics = new ArchiveDiagnosticsService(Workspace, Security, Confirmations);
            ModelWorkshop = new ModelWorkshopService(Workspace, AssetIntelligence, Security);
            ModsWorkspace = new ModsWorkspaceService(Workspace, Security);

            Mcp = new McpServerEngine(Security, OperationLog, () => Bridge.IsGuiConnected);
            SharedContext = new SharedContextStore();
            AgentRegistry = new AgentRegistry();
            AgentRegistry.RegisterDefaultRpfWalkerAgents();

            if (geminiClient != null)
            {
                GeminiClient = geminiClient;
            }
            else
            {
                var store = new GeminiSecureSettingsStore();
                var loaded = store.Load();
                GeminiClient = new GeminiHttpClient(new GeminiClientOptions
                {
                    ApiKey = loaded.ApiKey,
                    Model = loaded.Model
                });
            }

            SingleAgentSession = new GeminiAgentSession(GeminiClient, Mcp, SharedContext);
            SpecialistRunner = new SpecialistAgentRunner(AgentRegistry, Mcp, SharedContext, GeminiClient, OperationLog);
            MasterOrchestrator = new MasterOrchestrator(AgentRegistry, SpecialistRunner, SharedContext, Bridge, Workspace, GeminiClient, OperationLog);

            RpfWalkerToolCatalog.RegisterAll(
                Mcp,
                Bridge,
                Workspace,
                AssetIntelligence,
                Diagnostics,
                ModelWorkshop,
                ModsWorkspace,
                Confirmations,
                OperationLog,
                () => AgentRegistry,
                () => MasterOrchestrator);

            McpResourcesAndPrompts.RegisterAll(
                Mcp,
                Bridge,
                Workspace,
                AssetIntelligence,
                Confirmations,
                OperationLog,
                () => AgentRegistry.GetAllAgents().Count);
        }

        public void Dispose()
        {
            (GeminiClient as IDisposable)?.Dispose();
        }
    }
}
