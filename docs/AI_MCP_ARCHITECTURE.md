# RPFWalker AI — Deep MCP & Multi-Agent Integration

## 1. Existing RPFWalker Architecture Map (Phase 1 Audit)

| Component | Project / Path | Real Classes & Services | Integration Surface |
|---|---|---|---|
| Core RPF & Formats | `CodeWalker.Core` | `RpfFile`, `RpfDirectoryEntry`, `RpfResourceFileEntry`, `RpfBinaryFileEntry`, `YdrFile`, `YddFile`, `YftFile`, `YtdFile`, `YbnFile`, `YmapFile`, `YtypFile`, `YmtFile`, `YcdFile`, `YptFile`, `FxcFile`, `AwcFile`, `GTA5Keys`, `ResourceBuilder` | Reused directly by `CodeWalker.AI` for real archive browsing, search, extraction, comparison, validation, mutation, and GTA V asset parsing |
| Model Scene Adapter | `CodeWalker/ModelViewer/` | `ModelViewerSession`, `ModelViewerSceneAdapter` | Linked into `CodeWalker.AI` (single assembly identity shared with WPF via `InternalsVisibleTo`) for real drawable/fragment/material/texture/bounds extraction |
| Native ArchiveFix | `ModernArchiveTools/NativeArchiveFix.cs` + `rpf_native.dll` | `NativeArchiveFix.FixCancellable` | Reused directly by `ArchiveDiagnosticsService` for ArchiveFix NG re-encryption |
| Headless CLI | `CodeWalker.CLI` (`rpfcli.exe`) | `Commands`, `MutationCommands`, `MutationTransaction`, `ArchiveFullFix`, `KeyLoader` | Preserved unchanged; key lookup & transactional verification patterns mirrored cleanly |
| WPF Explorer GUI | `CodeWalker.RPFExplorer.WpfPrototype` (`RPF Walker.exe`) | `MainWindow`, `RpfCliBackend`, `RpfNativeBridge`, `ExplorerSettings`, `FileMetadata`, `YtdTextureDecoder`, `ModelTextureMatcher` | Extended non-invasively via partial class `MainWindow.AiBridge.cs`, `WpfApplicationBridge.cs`, and collapsible native `AiAssistantPanel` |
| 3D Model Viewer | `CodeWalker.RPFExplorer.WpfPrototype` | `ModelViewerWindow`, `NativeModelRenderer` (Vortice Direct3D 11), `NativeModelScene`, `ModelRenderCamera` | Extended non-invasively via `ModelViewerWindow.AiBridge.cs` (`ModelViewerRegistry`) & `NativeModelRenderer.AiBridge.cs` (`GetAiBoundsSnapshot`, `GetAiCameraSnapshot`, `CaptureOffscreen`) |

### Real Format Support Matrix (Phase 4 Honesty Table)

| Format | Support Level | Real CodeWalker.Core Parser | Capabilities |
|---|---|---|---|
| `RPF` | Full | `RpfFile` | RPF7 header, OPEN/AES/NG encryption, nested RPFs, directory tree, search, extract, diff, defrag, transactional edit |
| `YDR` | Full | `YdrFile` + `ModelViewerSceneAdapter` | Drawables, LODs, meshes, vertices/triangles, bounds, skeleton, shaders, materials, embedded/external texture refs |
| `YDD` | Full | `YddFile` + `ModelViewerSceneAdapter` | Multi-drawable dictionaries, clothing/ped components, LODs, materials, texture refs |
| `YFT` | Full | `YftFile` + `ModelViewerSceneAdapter` | Fragment drawables, cloth drawables, physics LOD children, vehicle fragments, bones, shaders |
| `YTD` | Full | `YtdFile` | Texture list, dimensions, DXGI/D3D format, mip levels, VRAM memory usage, role classification |
| `YBN` | Full | `YbnFile` | Bounds type, composite children, vertices/polygons/materials counts, AABB & sphere |
| `YMAP` | Full | `YmapFile` | Map entities, archetype references, car generators, occluders, streaming extents, physics dictionaries |
| `YTYP` | Full | `YtypFile` | Archetypes, MLO/Time archetypes, `textureDictionary`, `drawableDictionary`, `clipDictionary`, `physicsDictionary`, LOD distances |
| `YMT` | Full | `YmtFile` | Meta/PSO/RBF format detection, `CMapParentTxds`, root structure metadata |
| `YCD` | Full | `YcdFile` | Clip map entries, animation map entries, frames, durations, bone track counts |
| `YSC` | **Partial (Header Only)** | None (`RpfResourceFileEntry` only) | RPF entry metadata, encryption flag, RSC7 version & system/graphics page sizes. **CodeWalker.Core does NOT implement YSC script bytecode decompilation.** |
| `YPT` / `FXC` / `AWC` | Full | `YptFile` / `FxcFile` / `AwcFile` | Effects/drawables/textures, shader/technique counts, audio stream counts |

---

## 2. MCP & Multi-Agent Architecture

```
External MCP Client (Claude Code / Claude Desktop / Cursor / Gemini CLI)
     │                                              │
     │ Streamable HTTP (127.0.0.1:38451/mcp)        │ STDIO: RPF Walker.exe --mcp
     │                                              ▼
     │                                   Named Pipe (CurrentUserOnly + Local Auth Token)
     ▼                                              │
     └──────────────────────┬───────────────────────┘
                            ▼
                 RPF Walker.exe  (Single Unified Binary)
   ┌──────────────────────────────────────────────────────────────┐
   │  AiAssistantPanel (Native Fluent WPF · Chat/Context/Tools)   │
   │                         │                                    │
   │           RpfWalkerAiRuntime (CodeWalker.AI)                 │
   │  ┌──────────────────────┴──────────────────────────────────┐ │
   │  │ MasterOrchestrator (rpfwalker_master)                   │ │
   │  │   ├─ Parallel Wave (Task.WhenAll) + WriteCoordinator    │ │
   │  │   ├─ 7-Layer SharedContextStore (secret-scrubbed)       │ │
   │  │   ├─ AgentRegistry (8 Specialists + 10 Extension Slots) │ │
   │  │   └─ GeminiHttpClient (REST functionDeclarations)       │ │
   │  └──────────────────────┬──────────────────────────────────┘ │
   │                         ▼                                    │
   │  McpServerEngine (67 Tools · 6 Live Resources · 8 Prompts)   │
   │  McpSecurityPolicy (READ-ONLY default · Path Guard · Plans)  │
   │          │                                  │                │
   │          ▼                                  ▼                │
   │  RpfWorkspace / AssetIntel /        WpfApplicationBridge     │
   │  ModelWorkshop / ArchiveDiagnostics (Bounded Channel Queue   │
   │  (CodeWalker.Core + Blender/Sollumz) -> Dispatcher.InvokeAsync)
   │                                             │                │
   │                                             ▼                │
   │                                  MainWindow & ModelViewer    │
   └──────────────────────────────────────────────────────────────┘
```

---

## 3. Connecting Any MCP Client (Single `RPF Walker.exe` — Claude Code, Claude Desktop, Cursor, Gemini CLI, etc.)

Everything lives inside **`RPF Walker.exe`** — there is **no separate MCP `.exe`**. It exposes both:
- **Direct Streamable HTTP MCP** inside the running `RPF Walker.exe` (`http://127.0.0.1:38451/mcp`, zero extra process)
- **Built-in STDIO MCP** via `RPF Walker.exe --mcp` (strictly `headless = false`: connects to the running `RPF Walker.exe` GUI Named Pipe and inherits its in-app `READ-ONLY` setting, or exits with code `2` if GUI is not running; pass `--launch-gui` to auto-launch).

### Claude Code (CLI — direct HTTP or STDIO)
```bat
claude mcp add --transport http rpfwalker http://127.0.0.1:38451/mcp
```
Or STDIO:
```bat
claude mcp add rpfwalker -- "E:\dumps\RPFWalker-main\BUILD-WPF\RPF Walker.exe" --mcp
```

### Claude Desktop (`%APPDATA%\Claude\claude_desktop_config.json`) / Cursor / Gemini CLI / Generic MCP Harness
```json
{
  "mcpServers": {
    "rpfwalker": {
      "command": "E:\\dumps\\RPFWalker-main\\BUILD-WPF\\RPF Walker.exe",
      "args": ["--mcp"]
    }
  }
}
```
Or click **«Скопировать MCP JSON-конфиг»** in the **Контекст** tab of RPFWalker's AI panel (or run `"RPF Walker.exe" --print-mcp-config`).

---

## 4. Multi-Agent Specialists (Phase 16)

1. `rpf_archive_specialist` — RPF7 archive navigation, search, extraction, comparison, analysis, validation
2. `gtav_asset_specialist` — GTA V format identification, deep parsing, dependencies, reverse references
3. `model_3d_specialist` — 3D geometry, meshes, LODs, bounds, skeleton, Model Viewer control & screenshots
4. `texture_material_specialist` — YTD analysis, shaders, materials, missing/unused/similar texture audits
5. `archive_repair_specialist` — Archive diagnostics, validation, recovery planning, backup verification, ArchiveFix
6. `codewalker_engineer` — RPFWalker/CodeWalker internals, runtime telemetry, settings, capabilities
7. `research_specialist` — Format specifications & compatibility, separating verified tool facts from hypotheses
8. `qa_validation_specialist` — Cross-checking specialist findings, verifying evidence, detecting contradictions

All subagents enforce `CanDelegate = false` (delegation is exclusively controlled by `MasterOrchestrator`), strict per-agent `AllowedTools`, bounded timeouts/token budgets, and standardized JSON outputs (`agent_id`, `task_id`, `status`, `summary`, `findings`, `evidence`, `warnings`, `recommended_next_steps`).

---

## 5. Blender + Sollumz + Blender MCP Model Workshop

`ModelWorkshopService` exposes 6 real MCP tools (`model_blender_status`, `model_export_for_blender`, `model_import_from_xml`, `model_generate_blender_script`, `model_open_in_blender`, `model_validate_gta_budget`) for CodeWalker XML / `.obj` / binary RSC7 round-trip modeling with Blender & Sollumz, and pairs directly with `blender-mcp` (`uvx blender-mcp`).

Полная пошаговая инструкция по установке Blender, Sollumz, `blender-mcp` и готовые объединённые MCP-конфиги: **[docs/BLENDER_MCP_SETUP.md](BLENDER_MCP_SETUP.md)**.
