// CodeWalker.RPFExplorer.WpfPrototype/AiAssistantPanel.xaml.cs
using CodeWalker.AI;
using CodeWalker.AI.Bridge;
using CodeWalker.AI.Gemini;
using CodeWalker.AI.Mcp;
using CodeWalker.AI.MultiAgent;
using CodeWalker.AI.Security;
using CodeWalker.AI.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    public partial class AiAssistantPanel : UserControl
    {
        private RpfWalkerAiRuntime runtime;
        private NamedPipeApplicationBridgeServer pipeServer;
        private LocalHttpMcpServer httpServer;
        private CancellationTokenSource activePromptCts;
        private readonly GeminiSecureSettingsStore settingsStore = new GeminiSecureSettingsStore();
        private IReadOnlyList<McpToolDefinition> cachedTools = Array.Empty<McpToolDefinition>();
        private List<PendingOperationPlan> displayedPlans = new List<PendingOperationPlan>();

        public AiAssistantPanel()
        {
            InitializeComponent();
        }

        internal void AttachRuntime(RpfWalkerAiRuntime aiRuntime, NamedPipeApplicationBridgeServer namedPipeServer, LocalHttpMcpServer localHttpServer = null)
        {
            runtime = aiRuntime;
            pipeServer = namedPipeServer;
            httpServer = localHttpServer;
            if (runtime == null) return;

            cachedTools = runtime.Mcp.GetTools();
            runtime.OperationLog.OperationRecorded += _ => Dispatcher.BeginInvoke(RefreshOperationsList);
            runtime.Confirmations.PlanChanged += _ => Dispatcher.BeginInvoke(RefreshPendingPlansList);
            runtime.AgentRegistry.AgentStatusChanged += (_, __) => Dispatcher.BeginInvoke(RefreshAgentsList);
            runtime.MasterOrchestrator.ProgressReported += msg =>
                Dispatcher.BeginInvoke(() =>
                {
                    LiveProgressText.Text = msg;
                    LiveProgressText.Visibility = Visibility.Visible;
                });

            LoadSettingsIntoUi();
            AppendSystemMessage(
                $"RPFWalker AI готов: {cachedTools.Count} MCP Tools, {runtime.Mcp.GetResources().Count} Resources, " +
                $"{runtime.Mcp.GetPrompts().Count} Prompts, {runtime.AgentRegistry.GetAllAgents().Count} Multi-Agent субагентов.\n" +
                (runtime.GeminiClient.IsConfigured
                    ? $"Google Gemini подключён ({runtime.GeminiClient.DefaultModel})."
                    : "Gemini API key не задан — доступен локальный детерминированный MCP Multi-Agent режим (API-ключ можно указать во вкладке «Настройки»)."));

            RefreshToolsList();
            RefreshAgentsList();
            RefreshOperationsList();
            RefreshPendingPlansList();
            _ = RefreshLivePanelsAsync();
        }

        private void LoadSettingsIntoUi()
        {
            var saved = settingsStore.Load();
            ReadOnlyModeCheckBox.IsChecked = runtime?.Security.ReadOnlyMode ?? saved.ReadOnlyMode;
            MultiAgentCheckBox.IsChecked = saved.MultiAgentEnabled;
            AllowedRootsBox.Text = string.Join(Environment.NewLine, saved.AllowedRoots);

            for (var i = 0; i < ModelPicker.Items.Count; i++)
            {
                if (ModelPicker.Items[i] is ComboBoxItem item &&
                    string.Equals(item.Content?.ToString(), saved.Model, StringComparison.OrdinalIgnoreCase))
                {
                    ModelPicker.SelectedIndex = i;
                    break;
                }
            }
            UpdateBadges();
        }

        private void UpdateBadges()
        {
            if (runtime == null) return;
            var ro = runtime.Security.ReadOnlyMode;
            ModeBadgeText.Text = ro ? "READ-ONLY" : "WRITE (CONFIRMED)";
            ModeBadgeText.Foreground = (Brush)FindResource(ro ? "ArchiveEncryptionBlue" : "ArchiveEncryptionRed");
            GeminiKeyBadge.Text = runtime.GeminiClient.IsConfigured
                ? "Gemini: " + runtime.GeminiClient.DefaultModel
                : "Local MCP";
            McpStatusSummaryText.Text =
                $"MCP {(pipeServer?.IsRunning == true ? "ONLINE" : "IDLE")} · Tools: {cachedTools.Count} · Agents: {runtime.AgentRegistry.GetAllAgents().Count}";
        }

        internal async Task RefreshLivePanelsAsync()
        {
            if (runtime == null) return;
            try
            {
                await runtime.SharedContext.RefreshLiveContextAsync(runtime.Bridge, runtime.Workspace, runtime.OperationLog);
                var archive = await runtime.Bridge.GetActiveArchiveAsync();
                var viewer = await runtime.Bridge.GetViewerStateAsync();
                var modelInfo = viewer?.IsOpen == true ? await runtime.Bridge.GetViewerModelInfoAsync() : null;

                ArchiveContextBox.Text = archive?.HasActiveArchive == true
                    ? $"Archive: {archive.ArchivePath}\nFolder: {archive.CurrentFolderPath ?? "/"}\nSelected: {archive.SelectedEntryName ?? "—"}\nVisible items: {archive.VisibleRowCount}\nOpen roots: {archive.OpenRootPaths.Count}"
                    : $"Активный RPF не выбран.\nОткрытых корней: {archive?.OpenRootPaths?.Count ?? 0}";

                ViewerContextBox.Text = viewer?.IsOpen == true
                    ? $"Model: {viewer.DisplayName} ({viewer.AssetFormat})\nSource: {viewer.SourcePath}\nLOD: {viewer.ActiveLod} · Lighting: {viewer.LightingMode}\n" +
                      (modelInfo != null
                          ? $"Meshes: {modelInfo.MeshCount} · Verts: {modelInfo.VertexCount:N0} · Tris: {modelInfo.TriangleCount:N0}\nMaterials: {modelInfo.MaterialCount} · Textures: {modelInfo.UniqueTextureCount} (missing: {modelInfo.MissingTextureCount}) · Bones: {modelInfo.BoneCount}"
                          : "Сцена загружается…")
                    : "Model Viewer не открыт.";

                var selfExe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "RPF Walker.exe");
                McpBridgeInfoBox.Text =
                    $"HTTP MCP: {(httpServer?.IsRunning == true ? httpServer.EndpointUrl : "Stopped")}\n" +
                    $"STDIO MCP: \"{selfExe}\" --mcp --read-only\n" +
                    $"Bridge Pipe: {pipeServer?.PipeName ?? "stopped"} ({(pipeServer?.IsRunning == true ? "Listening" : "Stopped")})\n" +
                    $"Resources: {runtime.Mcp.GetResources().Count} · Prompts: {runtime.Mcp.GetPrompts().Count}\n" +
                    $"Mode: headless=false · {(runtime.Security.ReadOnlyMode ? "READ-ONLY" : "WRITE WITH CONFIRMATION")}";

                UpdateBadges();
                RefreshToolsList();
                RefreshAgentsList();
                RefreshOperationsList();
                RefreshPendingPlansList();
            }
            catch (Exception ex)
            {
                McpStatusSummaryText.Text = "Refresh error: " + ex.Message;
            }
        }

        private void RefreshToolsList()
        {
            var filter = ToolFilterBox?.Text?.Trim() ?? string.Empty;
            var filtered = cachedTools.Where(t =>
                string.IsNullOrEmpty(filter) ||
                t.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                t.Category.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                (t.Description?.Contains(filter, StringComparison.OrdinalIgnoreCase) == true)).ToList();

            ToolsHeaderLabel.Text = $"MCP TOOLS ({filtered.Count}/{cachedTools.Count})";
            ToolsListBox.ItemsSource = filtered.Select(t =>
                $"[{(t.AccessLevel == ToolAccessLevel.ReadOnly ? "RO" : t.AccessLevel == ToolAccessLevel.UiAction ? "UI" : "RW")}] {t.Name} ({t.Category}) — {t.Description}").ToList();
        }

        private void RefreshAgentsList()
        {
            if (runtime == null) return;
            var snaps = runtime.AgentRegistry.GetAgentStatusSnapshots();
            AgentsHeaderLabel.Text = $"MULTI-AGENT СУБАГЕНТЫ ({snaps.Count})";
            AgentsListBox.ItemsSource = snaps.Select(a =>
                $"[{a.Status}] {a.AgentId} · tools={a.AllowedToolCount} · active={a.ActiveTasks}/{a.MaxConcurrentTasks} · ok={a.CompletedTasks} fail={a.FailedTasks}\n    {a.Specialization}").ToList();
        }

        private void RefreshOperationsList()
        {
            if (runtime == null) return;
            var ops = runtime.OperationLog.GetRecent(60);
            OperationsListBox.ItemsSource = ops.Select(o =>
                $"{o.TimestampUtc.ToLocalTime():HH:mm:ss} [{o.Category}] {o.Name} ({o.Actor}) · {(o.Success ? "OK" : "ERR")} · {o.DurationMs}ms {(string.IsNullOrWhiteSpace(o.Error) ? o.Summary : o.Error)}").ToList();
        }

        private void RefreshPendingPlansList()
        {
            if (runtime == null) return;
            displayedPlans = runtime.Confirmations.ListPlans(includeCompleted: false).ToList();
            PendingPlansListBox.ItemsSource = displayedPlans.Count == 0
                ? new[] { "(Нет планов, ожидающих подтверждения)" }
                : displayedPlans.Select(p =>
                    $"[{p.Status}] {p.PlanId[..8]} · {p.OperationType} · {p.Summary}\n    Archive: {p.ArchivePath}\n    Affected: {string.Join(", ", p.AffectedEntries.Take(4))}").ToList();
        }

        private void AppendChatCard(string header, string body, bool isUser, bool isError = false)
        {
            var border = new Border
            {
                Background = (Brush)FindResource(isUser ? "AccentSoft" : "Card"),
                BorderBrush = (Brush)FindResource(isError ? "Danger" : (isUser ? "AccentSelectionBorder" : "Border")),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(9, 7, 9, 7),
                Margin = new Thickness(0, 0, 0, 8)
            };

            var stack = new StackPanel();
            stack.Children.Add(new TextBlock
            {
                Text = header,
                FontSize = 10,
                FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)FindResource(isError ? "Danger" : (isUser ? "ArchiveEncryptionBlue" : "GroupHeaderText")),
                Margin = new Thickness(0, 0, 0, 3)
            });
            stack.Children.Add(new TextBox
            {
                Text = body,
                IsReadOnly = true,
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                Foreground = (Brush)FindResource("Text"),
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap
            });
            border.Child = stack;
            ChatMessagesPanel.Children.Add(border);
            ChatScroll.ScrollToEnd();
        }

        private void AppendSystemMessage(string text) => AppendChatCard("SYSTEM", text, isUser: false);

        private async void SendPrompt_Click(object sender, RoutedEventArgs e)
        {
            await SendCurrentPromptAsync();
        }

        private async void QuickPrompt_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string prompt)
            {
                PromptInputBox.Text = prompt;
                await SendCurrentPromptAsync();
            }
        }

        private async void PromptInputBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            {
                e.Handled = true;
                await SendCurrentPromptAsync();
            }
        }

        private async Task SendCurrentPromptAsync()
        {
            if (runtime == null) return;
            var prompt = PromptInputBox.Text?.Trim();
            if (string.IsNullOrWhiteSpace(prompt)) return;

            if (activePromptCts != null) return;

            var selectedModel = (ModelPicker.SelectedItem as ComboBoxItem)?.Content?.ToString();
            if (!string.IsNullOrWhiteSpace(selectedModel))
                runtime.GeminiClient.DefaultModel = selectedModel;

            PromptInputBox.Text = string.Empty;
            AppendChatCard("YOU", prompt, isUser: true);

            activePromptCts = new CancellationTokenSource();
            SetBusy(true, "Запуск агента…");

            try
            {
                var useMultiAgent = MultiAgentCheckBox.IsChecked == true;
                if (useMultiAgent)
                {
                    var report = await runtime.MasterOrchestrator.ExecuteRequestAsync(
                        prompt,
                        ct: activePromptCts.Token);

                    var agentsList = string.Join(", ", report.SubagentResults.Select(r => $"{r.AgentId}({r.Status})"));
                    var header = $"MASTER ORCHESTRATOR · {report.Mode} · {report.ElapsedMs} ms · [{agentsList}]";
                    AppendChatCard(header, report.FinalAnswer, isUser: false, isError: report.Status == "failed");
                }
                else
                {
                    await runtime.SharedContext.RefreshLiveContextAsync(runtime.Bridge, runtime.Workspace, runtime.OperationLog, activePromptCts.Token);
                    var exec = await runtime.SingleAgentSession.SendAsync(
                        prompt,
                        progressCallback: msg => Dispatcher.BeginInvoke(() =>
                        {
                            LiveProgressText.Text = msg;
                            LiveProgressText.Visibility = Visibility.Visible;
                        }),
                        ct: activePromptCts.Token);

                    var header = $"GEMINI AGENT · {exec.ElapsedMs} ms · tools={exec.ToolTraces.Count}";
                    AppendChatCard(header, exec.ResponseText, isUser: false, isError: !exec.Completed);
                }
            }
            catch (OperationCanceledException)
            {
                AppendChatCard("CANCELLED", "Задача остановлена пользователем.", isUser: false);
            }
            catch (Exception ex)
            {
                AppendChatCard("ERROR", ex.Message, isUser: false, isError: true);
            }
            finally
            {
                activePromptCts?.Dispose();
                activePromptCts = null;
                SetBusy(false, null);
                await RefreshLivePanelsAsync();
            }
        }

        private void SetBusy(bool busy, string progressText)
        {
            SendPromptButton.IsEnabled = !busy;
            CancelPromptButton.IsEnabled = busy;
            TaskProgressBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            LiveProgressText.Text = progressText ?? string.Empty;
            LiveProgressText.Visibility = busy && !string.IsNullOrWhiteSpace(progressText) ? Visibility.Visible : Visibility.Collapsed;
        }

        private void CancelPrompt_Click(object sender, RoutedEventArgs e)
        {
            try { activePromptCts?.Cancel(); } catch { }
        }

        private void ClearChat_Click(object sender, RoutedEventArgs e)
        {
            ChatMessagesPanel.Children.Clear();
            runtime?.SingleAgentSession.ResetConversation();
        }

        private async void RefreshAll_Click(object sender, RoutedEventArgs e)
        {
            await RefreshLivePanelsAsync();
        }

        private void ClosePanel_Click(object sender, RoutedEventArgs e)
        {
            if (Window.GetWindow(this) is MainWindow mw)
            {
                mw.SetAiPanelVisible(false);
            }
        }

        private void ToolFilterBox_TextChanged(object sender, TextChangedEventArgs e) => RefreshToolsList();

        private void CopyMcpConfig_Click(object sender, RoutedEventArgs e)
        {
            var selfExe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "RPF Walker.exe");
            var cfg = new
            {
                mcpServers = new Dictionary<string, object>
                {
                    ["rpfwalker"] = new
                    {
                        command = selfExe,
                        args = runtime?.Security.ReadOnlyMode == false ? new[] { "--mcp", "--allow-write" } : new[] { "--mcp", "--read-only" },
                        env = new Dictionary<string, string>
                        {
                            ["RPFWALKER_MCP_TOKEN"] = McpSecurityPolicy.GetOrCreateLocalTokenFile()
                        }
                    },
                    ["rpfwalker_http"] = new
                    {
                        url = httpServer?.IsRunning == true ? httpServer.EndpointUrl : $"http://127.0.0.1:{LocalHttpMcpServer.DefaultPort}/mcp"
                    }
                }
            };
            Clipboard.SetText(JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true }));
            AppendSystemMessage("MCP-конфигурация (единый RPF Walker.exe: STDIO --mcp и HTTP) скопирована в буфер обмена.");
        }

        private PendingOperationPlan GetSelectedPendingPlan()
        {
            var idx = PendingPlansListBox.SelectedIndex;
            if (idx < 0 || idx >= displayedPlans.Count) return displayedPlans.FirstOrDefault();
            return displayedPlans[idx];
        }

        private void ApprovePlanOnly_Click(object sender, RoutedEventArgs e)
        {
            var plan = GetSelectedPendingPlan();
            if (plan == null || runtime == null) return;
            try
            {
                runtime.Confirmations.Approve(plan.PlanId, Environment.UserName);
                RefreshPendingPlansList();
                AppendSystemMessage($"План {plan.PlanId[..8]} одобрен. Теперь его можно применить.");
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "Подтверждение плана", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private async void ApproveAndApplyPlan_Click(object sender, RoutedEventArgs e)
        {
            var plan = GetSelectedPendingPlan();
            if (plan == null || runtime == null) return;

            if (runtime.Security.ReadOnlyMode)
            {
                MessageBox.Show("Включён режим READ-ONLY. Отключите его во вкладке «Настройки» для применения изменений в архив.",
                    "READ-ONLY режим", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var confirm = MessageBox.Show(
                $"Применить план '{plan.Summary}' к архиву:\n{plan.ArchivePath}\n\n" +
                $"Затрагиваемые элементы:\n{string.Join("\n", plan.AffectedEntries.Take(10))}\n\n" +
                "Перед изменением будет автоматически создана SHA-256 резервная копия.",
                "Подтверждение изменения RPF",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (confirm != MessageBoxResult.Yes) return;

            SetBusy(true, "Применение подтверждённого плана…");
            try
            {
                if (plan.Status == ConfirmationStatus.Pending)
                    runtime.Confirmations.Approve(plan.PlanId, Environment.UserName);

                var args = JsonSerializer.SerializeToElement(new { plan_id = plan.PlanId });
                var toolName = string.Equals(plan.OperationType, "archive_repair", StringComparison.OrdinalIgnoreCase)
                    ? "archive_repair_execute"
                    : "archive_apply_plan";
                var res = await runtime.Mcp.ExecuteToolAsync(toolName, args, "ui-confirmed");
                var text = res.Content.FirstOrDefault()?.TryGetValue("text", out var v) == true ? v?.ToString() : "OK";
                AppendChatCard(res.IsError ? "PLAN FAILED" : "PLAN APPLIED", text, isUser: false, isError: res.IsError);
            }
            catch (Exception ex)
            {
                AppendChatCard("PLAN ERROR", ex.Message, isUser: false, isError: true);
            }
            finally
            {
                SetBusy(false, null);
                await RefreshLivePanelsAsync();
            }
        }

        private void RejectPlan_Click(object sender, RoutedEventArgs e)
        {
            var plan = GetSelectedPendingPlan();
            if (plan == null || runtime == null) return;
            try
            {
                runtime.Confirmations.Reject(plan.PlanId, "Отклонено пользователем в UI");
                RefreshPendingPlansList();
                AppendSystemMessage($"План {plan.PlanId[..8]} отклонён.");
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "Отклонение плана", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void SaveAiSettings_Click(object sender, RoutedEventArgs e)
        {
            if (runtime == null) return;
            try
            {
                var existing = settingsStore.Load();
                var newKey = !string.IsNullOrWhiteSpace(ApiKeyBox.Password) ? ApiKeyBox.Password.Trim() : existing.ApiKey;
                var model = (ModelPicker.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "gemini-2.5-flash";
                var readOnly = ReadOnlyModeCheckBox.IsChecked != false;
                var multiAgent = MultiAgentCheckBox.IsChecked != false;
                var roots = (AllowedRootsBox.Text ?? string.Empty)
                    .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => s.Trim())
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .ToList();

                settingsStore.Save(newKey, model, readOnly, multiAgent, roots);

                runtime.Security.ReadOnlyMode = readOnly;
                runtime.Security.ClearAllowedRoots();
                foreach (var r in roots) runtime.Security.AddAllowedRoot(r);
                runtime.GeminiClient.DefaultModel = model;
                if (runtime.GeminiClient is GeminiHttpClient httpClient)
                    httpClient.SetApiKey(newKey);

                ApiKeyBox.Clear();
                UpdateBadges();
                SettingsStatusText.Text = "Настройки сохранены (API-ключ защищён DPAPI).";
            }
            catch (Exception ex)
            {
                SettingsStatusText.Text = "Ошибка сохранения: " + ex.Message;
            }
        }
    }
}
