# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What this is

Explorer+ is a Windows 11 File Explorer replacement (WPF on .NET 10, Windows only). [PLAN.md](PLAN.md) is the source of truth for goals, decisions agreed with the user, the roadmap and the performance budget. Its **Status** section at the top is the only place that says what is being built now and what comes next; read it before adding features and keep it current as it describes. Its section 5 lists choices that must not be undone (no OneDrive integration, drives deduplicated by volume GUID, hidden context-menu entries, content-aware views). Finished steps, with their findings and how they were checked, are written up in [HISTORY.md](HISTORY.md); search it before changing an area.

## Commands

Target framework `net10.0-windows10.0.22621.0` is set for every project in [Directory.Build.props](Directory.Build.props). Nullable is on, unsafe code is allowed, and the warnings `WPF0001`, `CA1416`, `SYSLIB1054` and `SYSLIB1096` are suppressed solution-wide.

```bash
dotnet build ExplorerPlus.sln
```

```bash
dotnet test tests/ExplorerPlus.Core.Tests
```

```bash
dotnet test tests/ExplorerPlus.Core.Tests --filter "FullyQualifiedName~FileOperationTests.Copy_log_reports"
```

```bash
EXPLORERPLUS_PROFILE=dev dotnet run --project src/ExplorerPlus.App
```

```bash
powershell -File installer/build.ps1
```

- `installer/build.ps1` publishes the app, builds the per-user MSI and writes winget manifests, all under `artifacts/`. Without `-Version` it bumps the patch version in `Directory.Build.props`. `installer/perf.ps1` measures the performance budget, by hand only. Read [installer/CLAUDE.md](installer/CLAUDE.md) before changing or running either with options other than the ones below.
- **Every committed version gets a GitHub release** (the user's standing request, 13 Nov 2026): once a change with a new version is committed and pushed, run `powershell -File installer/build.ps1 -Release -Yes`. It rebuilds that version from the clean tree, tags it and publishes the MSI.
- **After every change to the app, finish with `powershell -File installer/build.ps1 -Install -NoStart`** so the installed copy is the latest build. It quits the running Explorer+ to replace its files. `-NoStart` keeps the MSI from starting Explorer+ again from inside the Claude app's sandbox (see the MSIX note below); tell the user it starts again from the Start menu or at the next sign-in.
- The tests use the real shell (`IFileOperation`, PIDLs, STA threads) on real temp folders, so they need an interactive Windows session.
- The test project references the App (`UseWPF`), so WPF pieces such as `VirtualizingWrapPanel` are tested in an off-screen window on an STA thread (`ViewTests`).
- A running `ExplorerPlus.exe` locks the DLLs in `src/ExplorerPlus.App/bin`, and the build then fails with MSB3026 copy retries. Close the app first, or run a dev build from a copied folder (`artifacts/dev/` is used for that and is gitignored).
- Never turn on the default file manager (Settings, `--register-default`) on the user's machine to test something without asking: it changes how Windows opens every folder. `DefaultFileManagerTests` use a scratch key under `HKCU\Software\ExplorerPlusTests`.
- The Claude desktop app is an MSIX package: HKCU writes from the shells it starts, and from anything launched from them (including Explorer+), land in a per-package registry overlay that Explorer, Windows Installer and other apps never see. Shell-integration checks (default file manager, Win+E, "Show in folder") can't be done from the desktop app; they work from Claude Code started in a normal terminal (CLI), where `SHOpenFolderAndSelectItems` from a test script goes through the real folder verb to the installed Explorer+.
- Set `EXPLORERPLUS_PROFILE=<name>` to run a dev build next to the user's everyday instance. It gets its own settings folder (`%AppData%\ExplorerPlus\profiles\<name>`) and its own single-instance mutex and pipe, so it neither forwards its arguments to the running instance nor touches its settings. Use it whenever you launch the app to check a change. Windows' Quick access is shared, though: a profile keeps it in step with its own pins (on by default), so don't pin or unpin in a dev profile unless that's the test.
- When driving a dev build with synthetic keys, the Claude app usually keeps the foreground: check that the Explorer+ window is in the foreground before every key you send, or the keys land in the Claude app. Use `keybd_event`, not `SendKeys` (it loses Ctrl+letter chords on this machine), and capture right after the keys, because popups close when Explorer+ loses the foreground. `Ctrl+Shift+P` never reaches any app on the user's machine.
- `logs/` (gitignored) holds build and test output from earlier sessions.

## Architecture

Layers, with dependencies pointing down only (App → Core → Indexing → Interop; the service uses Indexing and Interop):

- **`ExplorerPlus.Interop`**: hand-written P/Invoke and `[ComImport]` shell interfaces (`IShellItem2`, `IShellFolder`, `IContextMenu2/3`, `IFileOperation`, preview handlers, and so on). No NuGet interop packages. Add new native signatures here.
- **`ExplorerPlus.Indexing`**: the instant-search index (MFT enumeration, USN journal, in-memory index and search, pipe protocol and client). No shell or WPF. Used by the service and by Core.
- **`ExplorerPlus.IndexService`**: the LocalSystem Windows service that hosts the index and serves `\\.\pipe\ExplorerPlus.Index`; also its own installer (`--install` / `--uninstall`, run elevated from Settings), which copies it to `%ProgramFiles%\Explorer+ Index`. `--console` runs it in an elevated process for debugging. It ships next to `ExplorerPlus.exe` (the App references the project). Its log is `service.log` in its Program Files folder, and `index\` there holds the saved index of each volume (`VolumeSnapshot`), which a start loads instead of reading the MFT. Raise `SnapshotVersion` when the arrays of `VolumeIndex` change. A new app version doesn't update the installed service: that is Settings ▸ Instant search or `--install`, with a UAC prompt.
- **`ExplorerPlus.Core`**: shell logic with no WPF references. It is testable on its own and `InternalsVisibleTo` the test project.
- **`ExplorerPlus.App`** (assembly `ExplorerPlus.exe`): WPF with the .NET 10 Fluent theme, MVVM through a small `Infrastructure/Observable.cs` (no MVVM framework). How `MainWindow`, dual pane, the file lists and startup work is in [src/ExplorerPlus.App/CLAUDE.md](src/ExplorerPlus.App/CLAUDE.md); read it before changing them.

### The shell namespace is the data model

Locations are `ShellLocation` / `Pidl`, not plain paths, so virtual folders (This PC, Recycle Bin, Network, MTP, zip, WSL, Control Panel) work the same way as file-system folders. Listing is a hybrid in `FolderLoader.LoadAsync`:

- File-system folders go through `FastFolderEnumerator` (`FindFirstFileExW`) on a long-running thread-pool task.
- Virtual folders go through `ShellFolderEnumerator` (`IShellFolder::EnumObjects`) on an STA worker.
- Home goes through `HomeFeed` (its options are injected by the app through `FolderLoader.HomeOptions`).
- Instant-search results (`ShellLocation.IsIndexSearch`, `explorerplus-search:` URLs) go through `IndexSearch`, which asks the index service and stats the hits. Enter in the search box picks it over Windows Search (`SearchLocation`) when the service runs and covers the folder; on those tabs `FilterText` is the query and typing re-searches with `NavMode.Replace`.
- Search inside files (`explorerplus-content:`, `ContentSearch`; `content:words` in the search box) walks the folder and reads the files itself. It sends a batch about every 200 ms, empty ones too, so rows and the count keep moving. PDF, RTF and old Office files go through Windows' text filters (`IFilter`) in a helper process, `ExplorerPlus.exe --filter-host` (`FilterHost`), never in the app itself.
- Tag views (`explorerplus-tag:`, `TagView`) and duplicate results (`explorerplus-dupes:`, `DuplicateFinder`) are app-made locations too: their `Pidl` is This PC, `ParsingName` is the URL, and the tab treats them as searches (no folder watch; deletes anywhere remove their items). Recent changes (`explorerplus-recent:`, `RecentChanges`) and the clean-up lists (`explorerplus-cleanup:`, `CleanupList`: largest, old and empty) work the same way, but keep the searched folder (or This PC) as `SearchScope` and its `Pidl`, like instant search, and list in the service's order (`SortColumn.Default`). The flat view (`explorerplus-flat:`, `FlatView`) also keeps its folder as `SearchScope`; it lists every file below it, one `Section` per folder, from the service's `FilesRequest` or a folder walk.

- All of them stream `FolderEntry` batches through a bounded channel. The first batch is small (300 items or 30 ms) so rows show at once; later batches are large.

`TabViewModel.LoadAsync` consumes that stream and cancels the previous load through `_loadCts` on every navigation. After listing, `ContentViewRules` picks a view from extension stats and the rules in `AppSettings.ViewRules`, unless `FolderViewStore` (`views.json`) holds a view mode the user picked by hand for that folder (`ModeSet`), which always wins; a saved sort or column change alone doesn't fix the view. Live updates come from `ShellChangeWatcher` (`SHChangeNotifyRegister`), debounced into a refresh.

### Threading rules

- The UI thread never touches the disk and never makes shell COM calls.
- Shell COM work runs on the named STA pools in `Core/Threading/StaWorkerPool.cs`: `Enumeration`, `Icons`, `General`, `Properties`, and `Preview`. `Preview` has a single thread on purpose, because a preview handler must be created, used and released on the same thread.
- Long operations that show their own shell UI (copy or delete dialogs) use `StaWorkerPool.RunDedicated`.
- Pass the `CancellationToken` through. Work is cancelled on navigation.
- Icons, thumbnails, property columns and folder sizes load lazily and only for visible items, through the App services (`IconCache`, `ThumbnailService`, `FolderSizeWatcher` / `FolderSizeService`).

### File operations and undo

All mutations go through `Core/Shell/FileOperations`. Copy, move, recycle and permanent delete try Explorer+'s own fast paths first (`FastCopy`, `FastMove`, `FastRecycle`, `FastDelete`) and hand what those don't take to `IFileOperation`, so elevation, conflict dialogs and the Recycle Bin behave as in Explorer. A `FileOpLog` (fed by the fast paths and by `IFileOperationProgressSink` in `Interop/FileOperationSink.cs`) records the real result paths, and `UndoService` builds undo and redo from it. When you add an operation, log it so it can be undone; `FileOperationTests` covers the log. Bracket a long-running one with `BusyOperations.Shared.Enter` (with a stop, e.g. `FileOpLog.Stop`), so a quit waits for it instead of cutting it off (I52). Copies and moves from paste, from drags that start in Explorer+ and from the other pane go through `MainViewModel.TransferAsync` and the app-wide `Services/TransferQueue` (one at a time, Settings ▸ Queue copies and moves). Drops from other apps stay with the shell's own drop target, because some sources delete their temporary files as soon as the drop returns.

### Hiding bloat

Two separate mechanisms hide things:

- **Native context menus** (`ShellContextMenu`, `IContextMenu`): `MainWindow.MenuFilter` passes `AppSettings.IsMenuItemHidden` as the `hide` callback. Holding Shift passes no filter and adds extended verbs, so the full menu shows.
- **Namespace items** (OneDrive, Gallery, Libraries): `ShellFilter.IsBlocked` hides them from listings and the sidebar.
