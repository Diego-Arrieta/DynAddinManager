# DynAddinManager

A **CadAddinManager-style hot-reload manager** for **Dynamo 3.x** (`.NET 8` & `.NET 10` hosts — Dynamo Sandbox/Core, Civil 3D, and Revit).

DynAddinManager lets you compile and reload **ZeroTouch**, **NodeModel / UI Dropdowns**, and **ViewExtension** libraries inside an active Dynamo session **without locking your build output** and **without restarting Dynamo, Civil 3D, or Revit**.

## Top-Level Menu (Next to `Packages` & `Help`)

DynAddinManager installs directly into Dynamo's top menu bar right next to **`Packages`** and **`Help`** with the three classic **CadAddinManager** dropdown actions:

1. **`Add-In Manager Manual`** (`Ctrl+Shift+M`) — Opens the classic CadAddinManager-style floating window with `Search`, `ZeroTouch` / `NodeModel / Ext` / `Listener` tabs, full-width `Reload & Run`, `Target Info:` box, and vertical `Load DLL` / `Load Pkg` / `Remove` / `Clear` buttons.
2. **`Add-In Manager Faceless`** (`Ctrl+Shift+R`) — Hot-reloads and runs your last selected target (or all loaded targets) headlessly without opening the UI.
3. **`Show/Hide Dock Debug/Trace`** — Toggles the dockable `Trace`/`Debug` listener panel inside Dynamo's Extensions SideBar.

## Features

- **Unified Loading Model** — Load either a **Single DLL** (with adjacent `.pdb`, `.xml`, `*_DynamoCustomization.xml`, and private dependencies) or an entire **Package Folder** (`pkg.json` + `bin\` + `extra\`) atomically in one shared collectible `AssemblyLoadContext`.
- **No File Locks & Active Breakpoints** — Every revision is shadow-copied into a versioned folder under `%TEMP%\DynAddinManager\shadow\`, preserving `.pdb` symbols so Visual Studio / Rider breakpoints continue working.
- **Two Reload Speeds**:
  - **Fast Reload** (body-only ZeroTouch edits): swaps the collectible ALC, evicts `ProtoFFI` caches, remaps library paths, and calls `ResetEngine(true)` without rebuilding the canvas.
  - **Full Reload** (API signature changes, XML customization updates, `NodeModel`, or `IViewExtension`): selectively evicts `ProtoFFI`, `LibraryServices` (including `ClassTable`), `LibraryCustomizationServices`, `DocumentationServices`, `XmlDocumentationExtensions`, `NodeSearchModel`, `NodeModelAssemblyLoader`, `NodeFactory`, `NodeViewCustomizationLibrary`, and `MigrationManager`; re-imports libraries; refreshes the WebView2 sidebar; and round-trips the active workspace JSON in memory when needed.
- **Live `Debug` / `Trace` Listener** — Captures `Trace.WriteLine` and `Debug.WriteLine` output from your add-ins in real time inside both the `Listener` tab and the dockable sidebar panel.
- **Auto-Reload Watch Mode** — Optional debounced `FileSystemWatcher` per target that handles build pipelines that delete and recreate `artifacts\<Package>` folders.
- **GC Leak Tracking & Conflict Detection** — Tracks weak references to unloaded ALCs (`Collected` vs `Rooted`) and highlights any assembly already pinned in `AssemblyLoadContext.Default`.
- **Single Universal Package** — Targets `net8.0-windows` against Dynamo `3.0.4` compile-time contracts, so the same prebuilt ZIP runs on Dynamo 3.0–3.7+ across both `.NET 8` and `.NET 10` hosts.

---

## Quick Install (Prebuilt ZIP — Any Dynamo 3.x Host)

1. Download **`DynAddinManager-v0.2.0-Dynamo3x.zip`** from the [Releases](https://github.com/Diego-Arrieta/DynAddinManager/releases) page.
2. Unzip the archive so that the `DynAddinManager` folder sits directly inside your Dynamo `packages` folder:

   ```text
   <Dynamo packages folder>\
     DynAddinManager\
       pkg.json
       bin\
         DynAddinManager.dll
         DynAddinManager.Core.dll
         0Harmony.dll
       extra\
         DynAddinManager_ViewExtensionDefinition.xml
   ```

   Common `packages` folder locations:
   - **Dynamo Core / Sandbox 3.x:** `%AppData%\Dynamo\Dynamo Core\<version>\packages`
   - **Dynamo for Civil 3D 2025 / 2026:** `%AppData%\Autodesk\C3D <year>\Dynamo\<version>\packages`
   - **Dynamo for Revit 2025 / 2026:** `%AppData%\Dynamo\Dynamo Revit\<version>\packages`
   - Alternatively, unzip it anywhere and add the parent folder under Dynamo → **Preferences → Package Settings → Node and Package Paths**.

3. Launch Dynamo and click **`DynAddinManager`** in the top menu bar (next to **`Help`**).

> **Windows Tip:** If Windows flags the downloaded ZIP as coming from the internet, right-click the ZIP → **Properties → Unblock** before extracting.

---

## Golden Rule

Do **not** keep the package you are actively developing inside Dynamo's auto-loaded `packages\` folder. If Dynamo loads your DLL into `AssemblyLoadContext.Default` at startup, .NET cannot unload it. Load it exclusively through **DynAddinManager** during development.

---

## Keyboard Shortcuts

| Shortcut | Scope | Action |
|---|---|---|
| `Ctrl+Shift+M` | Dynamo window | Open / focus `Add-In Manager Manual` |
| `Ctrl+Shift+R` | Dynamo window | Run `Add-In Manager Faceless` (reload & run) |
| `Enter` / Double-click | TreeView / Search | Reload & run selected target |
| `F5` | Manager window | Reload selected target |
| `Ctrl+F5` | Manager window | Reload selected target & run graph |
| `Del` | Manager window | Unload and remove selected target |
| `F1` | Manager window | Open documentation |
| `Esc` | Manager window | Close manager window |
| `Arrow Down` / `Up` | Search / TreeView | Jump between search box and tree |

Configuration is persisted to `%AppData%\DynAddinManager\config.json`.

### Debugging with Breakpoints

Attach Visual Studio or Rider to the host process (`acad.exe`, `Revit.exe`, or `DynamoSandbox.exe`). Because shadow copies include `.pdb` files alongside the loaded DLLs, breakpoints bind normally across reloads. If you load a staged `artifacts\<Package>` folder, ensure your post-build target copies `.pdb` files into `artifacts\<Package>\bin\`.

---

## Build & Install from Source

```powershell
# Build Release (produces artifacts\DynAddinManager\)
dotnet build DynAddinManager.slnx -c Release

# Run unit + real Dynamo integration tests (requires a local Dynamo 3.7 install for the integration test)
dotnet test tests\DynAddinManager.Tests\DynAddinManager.Tests.csproj -c Release

# Create release ZIP (artifacts\DynAddinManager-v0.2.0-Dynamo3x.zip)
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\Package-Release.ps1

# Install directly into detected Dynamo 3.7 package folders
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\Install-DynAddinManager.ps1
```

`Install-DynAddinManager.ps1` supports `-Target All | Civil3D | Core | Revit`, `-SkipBuild`, `-WhatIf`, and `-Uninstall`.

---

## Architecture

```text
src/
  DynAddinManager.Core/     # net8.0-windows, zero WPF dependency
    Loading/                # ShadowCopyManager, CollectibleTargetLoadContext,
                            # SharedHostAssemblies, ApiSignatureHasher, TargetWatcher
    Models/                 # ManagedTarget, PackageManifest, AlcUnloadTracker, etc.
    Persistence/            # Atomic JSON ConfigStore
  DynAddinManager/          # net8.0-windows, Dynamo IViewExtension + WPF UI
    DynamoIntegration/      # FfiLoaderPatch (Harmony), DynamoReflectionBridge,
                            # DefaultAlcInspector, DiagnosticTraceListener,
                            # HotReloadOrchestrator
    Extension/              # DynAddinManagerViewExtension (top menu + dock panel)
    UI/                     # CadAddinManager-style window, ViewModel, LogControl
tests/
  DynAddinManager.Tests/    # xUnit + Roslyn dynamic compiler + Dynamo 3.7 integration tests
scripts/
  Install-DynAddinManager.ps1
  Package-Release.ps1
```

## Troubleshooting & Limitations

- **Default ALC Conflict (`Default ALC!` banner):** Remove the dev package from Dynamo's standard `packages\` folder and restart Dynamo.
- **Rooted ALCs after reload:** Click **Clear** (or **Check GC** inside the `Listener` / dock panel) to force collection cycles. If a revision remains rooted, check your own code for static event handlers, timers, or WPF controls holding strong references to old types.
- **Dynamo 2.x (.NET Framework 4.8):** Not supported — collectible `AssemblyLoadContext` requires .NET Core / .NET 8+ (Dynamo 3.x).

## License

[MIT](LICENSE)
