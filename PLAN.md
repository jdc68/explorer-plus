# Explorer+ — Plan

A fast, keyboard-friendly file manager for Windows 11, built for work and everyday use.

## Status (18 Nov 2026)

- **Now:** nothing; I28 to I37, the loose ends turned into steps on 8 Dec 2026, I38 (#31) and the comparison's steps (I39, I40, I42 to I46, I49) are done. The next step is whatever the user picks.
- **Next (proposed, 11 Dec 2026):** I50, dropping files onto an address bar segment (a bug the user reported; section 6, "Now and next").
- **Proposed (11 Dec 2026):** every step from the comparison with another file manager's code (section 6, "Ideas from a comparison") that was taken up is done: I39, I40, I42 to I46 and I49 are built and released in 0.1.61. I41 and I48 (tabs) and I47 (the text viewer) are in the backlog, far off.
- **Backlog, only when the user asks:** I14, Save and Open dialogs ([#9](https://github.com/jdc68/explorer-plus/issues/9)).
- **Postponed:** M7, remote locations and plugins.
- **Done:** M1 to M6, I1 to I13, I15 (closed for now), I16 (0.1.35), I17 (0.1.36), I22, I23 (0.1.33), I24, I25 (0.1.37, [#29](https://github.com/jdc68/explorer-plus/issues/29)), I19 (0.1.38), I20 (0.1.39, fixed in 0.1.40), I21 (0.1.41), I18 (0.1.44), I26, I27 (0.1.49, [#30](https://github.com/jdc68/explorer-plus/issues/30)), I28 (0.1.51), I29 (0.1.52), I30, I31 (0.1.53), I32 (0.1.54), I33 (0.1.55), I34 (a finding, no change), I35 (0.1.56), I36 (0.1.57), I37 (0.1.58), I38 (0.1.59, [#31](https://github.com/jdc68/explorer-plus/issues/31)), I39 (0.1.61), I40 (0.1.61), I42 (0.1.61), I43 (0.1.61), I44 (0.1.61), I45 (0.1.61), I46 (0.1.61), I49 (0.1.61). What was built, the findings and the checks made are in [HISTORY.md](HISTORY.md). What is still open from them is in section 6, under "Open checks" and "Loose ends".

How this file is kept:
- This section is the only place that gives the order. Update it when a step starts or finishes, or when the user changes the order.
- A new step takes the next free number (I51 is next) and keeps it for good, since commits and issues refer to it. Its spec goes into section 6 and its place in the order goes here.
- A step's "Decide with the user" lines are settled before it is built.
- When a step is done, its spec and write-up (what was built, findings, how it was checked) move to HISTORY.md. Its "not tried by hand" items go to "Open checks" and anything left for later to "Loose ends". Section 7 is updated when files are added, section 8 when something is measured, and section 5 when the user makes a decision that must hold.

---

## 1. Why Windows 11 Explorer feels bad (research summary)

| Problem | Root cause | What we do instead |
|---|---|---|
| Slow to open folders, "Working on it…" | Folder-type auto-discovery sniffs files to pick a view template; enumeration and UI are coupled | No content sniffing. Enumerate on a background thread, stream rows into a virtualized list in batches |
| Slow right-click menu | Every installed shell extension (7-Zip, antivirus, cloud clients) loads in-process before the menu shows; one bad DLL stalls everything. Win11 adds a second XAML menu layer ("Show more options") | Our own instant menu with common actions. Shell (`IContextMenu`) entries load lazily, with a timeout and a per-extension blocklist |
| General sluggishness after launch | Hybrid Win32 + WinUI/XAML shell; Microsoft's 2026 fixes mostly target launch time (preloading), not navigation | Lean UI, nothing heavy on the UI thread, measure everything |
| Freezes on network / disconnected drives | Synchronous I/O on unreachable paths | Every file-system call async, cancellable, with timeouts |
| OneDrive / cloud folders slow | Reading placeholder files can trigger download (hydration) and sync-status queries | Never read file contents to build the list; respect `RECALL_ON_DATA_ACCESS` attributes |
| Search is slow and unreliable | Windows Search indexer is content-oriented, partial, often out of date | Instant name search from the NTFS MFT + USN journal (how *Everything* works), plus instant type-to-filter in the current folder |
| Weak power-user tooling | No dual pane, no batch rename, no queued copies, no sync/compare, poor keyboard use, tabs added late and clumsy | All of these, built in |

Microsoft has acknowledged most of this (Feedback Hub's #1 Explorer request is "speed up common actions"), but the fixes are slow and incremental.

## 2. What the best alternatives get right

- **Directory Opus** (paid): dual pane, per-folder view formats, powerful batch rename, folder sync, queued copies, scripting. The power-user benchmark — but complex and dated-looking.
- **Total Commander / Double Commander**: keyboard-first dual pane; dated UI.
- **XYplorer**: portable, scripting, strong search.
- **OneCommander**: modern columns (Miller) view; licensing unclear.
- **Files** (open source, WinUI 3): looks native on Win11 but is widely called slower and heavier than Explorer. **Lesson: a modern look alone isn't enough; speed has to come first.**
- **Everything** (voidtools): instant search from MFT + USN journal. The search experience to match.

## 3. Design principles

1. **The UI thread never waits on the disk.** Every navigation is async and cancellable; you can navigate away mid-load.
2. **First rows visible in < 50 ms** on a local SSD folder; 100k-item folders scroll smoothly (virtualization).
3. **Lazy everything**: icons, thumbnails, sizes, metadata, shell menus load only for visible items, off-thread, cached.
4. **Keyboard-first, mouse-friendly**: every action has a shortcut and appears in a command palette.
5. **Sensible defaults**: extensions and hidden files visible, opens to a useful start page, no ads or cloud nagging.
6. **Plays well with Windows**: uses the real shell for recycle bin, undo-compatible operations, drag-and-drop with other apps, and the native context menu when you ask for it. This is the base that was built. Since 11 Dec 2026 improvements may go around the shell where it is slow (section 5).

## 4. Scope: a full Explorer replacement first, power features second

Explorer+ replaces File Explorer, it doesn't patch it. Before any extra feature, it must do **everything Explorer does** and integrate with Windows and other apps at least as well.

### Core design: the Windows Shell namespace is the data model
Explorer's features (This PC, Recycle Bin, Network, phones (MTP), zip folders, WSL, Control Panel, shell extensions, thumbnails, preview handlers, property columns) all come from the shell namespace (`IShellItem` / `IShellFolder` / PIDLs). Building on it gives parity for free; plain paths would never get there.

Speed comes from a hybrid:
- **File-system folders** are listed with `FindFirstFileExW` (`FindExInfoBasic` + `LARGE_FETCH`) and streamed in batches. Shell objects are created only when needed (menus, properties, real icons).
- **Virtual folders** are listed with `IShellFolder::EnumObjects`.
- **All shell COM calls** run on background STA worker threads, never on the UI thread, and are cancelled on navigation.
- **Live updates** come from `SHChangeNotifyRegister`, which also covers virtual folders.
- **Icons** come from the system image list, cached per extension; per-file icons fill in asynchronously.

### Parity checklist
- **Navigation:** windows and tabs (new, duplicate, close others, reopen closed, drag between windows); back/forward/up with history menus; breadcrumb with child-folder chevrons; editable address bar with autocomplete, `shell:` paths, `%ENV%` variables, and `cmd`/`powershell`/`wt` to open a terminal.
- **Locations:** Home (Quick access pins, Recent, Starred), This PC, Drives, Network, Recycle Bin, WSL, phones and cameras, Control Panel.
- **Navigation pane:** tree, pinned items, drop targets.
- **Views:**
  - Layouts: icon sizes, list, details, tiles, content; compact mode.
  - Organising: sort, group-by, a column chooser for any shell property, per-folder view memory, item checkboxes.
  - Visibility: show/hide extensions, hidden files and protected OS files.
  - Panes and zoom: preview pane, details pane, status bar, Ctrl+wheel zoom.
- **Selection:** click / Ctrl / Shift, marquee, select all / none / invert, type-ahead jump.
- **File operations** (through `IFileOperation`, so dialogs, elevation and the Recycle Bin behave as in Explorer):
  - Opening: open, open with, run as admin.
  - Creating: new folder, New ▸ templates.
  - Clipboard: cut / copy / paste, paste shortcut.
  - Rename and delete: rename, recycle, permanent delete.
  - Other: undo/redo, copy as path, Properties, Share, pin, compress / extract, map network drive.
- **Menus:** the full native context menu, including third-party extensions, the folder background menu and Send to.
- **Drag & drop** with other apps in both directions, including modifiers, right-drag and drag images.
- **Search:** Windows Search in the current folder (with `kind:` / `date:` / `size:` filters) and instant type-to-filter.
- **Keyboard:** Explorer's full shortcut set.
- **Look:** light/dark/accent colours, Mica, per-monitor DPI, UI Automation.

### Windows integration
- **`explorer.exe`-compatible command line:** `path`, `/select,"file"`, `/e,`, `/n`, `/root,`, `shell:` and CLSID paths.
- **Single instance:** a second launch hands its arguments to the running window over a named pipe and opens a tab there.
- **Opt-in "default file manager":** per user in HKCU, with one-click revert. It sets the `Directory` and `Drive` default verb and Win+E's `opennewwindow` verb, so `Win+E` and folder links from apps land in Explorer+. `Folder` is left alone, so virtual folders opened from elsewhere (Control Panel, the desktop's This PC) stay File Explorer's.
- **Jump list** with pinned and recent folders, and **taskbar progress** during file operations.
- **Known limits:**
  - The Open/Save dialogs inside other apps, the desktop and the taskbar stay Explorer's, because they run in other processes. Their Quick access sidebar shows the pins Explorer+ keeps in Windows (section 5).
  - "Show in folder" (`SHOpenFolderAndSelectItems`) works through the verb and the shell's window list, where Explorer+ registers its windows (I6). Apps that start `explorer.exe` directly may still bypass the verb override.

## 5. Decisions taken with the user

- **Duplicate drives.** Hot-plug SATA drives (D:, E: here) show twice in Explorer: under This PC and again as top-level "removable" entries. Explorer+ has one top-level **Drives** section with free-space bars, each volume listed **once** (deduplicated by volume GUID).
- **No OneDrive integration anywhere:** no tree node, status column, overlays, "Free up space" / "Always keep", or OneDrive menu entries of our own.
- **Favourites become local "Starred" items** (M3): files and folders, a sidebar section and a Home row, toggled with a star or `Ctrl+D`, stored locally.
- **Folder sizes always visible** (M2): computed in the background for visible folders at low I/O priority, cached, and invalidated by change notifications. A later milestone moves this to the MFT/USN index.
- **Closing a window closes its tabs** (13 Nov 2026): Explorer+ keeps running in the background so it opens fast, but the next window starts at the start location instead of reopening last time's tabs. "Reopen the tabs from last time" is opt-in (off by default; settings files from older versions are switched off once through `AppSettings.Format`).
- **Works with HoverPreview** (the user's own hover-to-preview tool, `E:\Programming\Previewer`): file-list items expose their full path as the UI Automation `AutomationId`, which HoverPreview reads instead of looking up the folder through `IShellWindows` (Explorer+ isn't in that list). Keep that `AutomationId` on both item styles. Since I36 a row has no child elements in UI Automation unless a screen reader runs (`SPI_GETSCREENREADER`), so `ElementFromPoint` lands on the row itself.
- **The built-in hover preview covers Explorer+'s own lists only** (16 Nov 2026, I13): no previews over File Explorer or the desktop; HoverPreview keeps doing those. While "Preview on hover" is on, every Explorer+ main window carries the window property `ExplorerPlus.HoverPreview` (`SetProp`), and HoverPreview skips windows that have it, so there are never two popups. Keep the property's name as it is: the tool checks it.
- **The installed copy is always the latest build**: every `installer/build.ps1` run without `-Version` bumps the patch version above both `Directory.Build.props` and the installed copy, and the MSI allows same-version upgrades, so installing always replaces the old copy. After changing the app, rebuild and install with `-Install` (`-NoStart` from a Claude session); it fails unless exactly one Explorer+ is installed, at the new version, with the files just published.
- **A GitHub release for every version** (13 Nov 2026, replacing "only on request" from I7): each version committed with a change is published as a release with its MSI, by `installer/build.ps1 -Release -Yes` after the push. Versions that were only built or installed, and never committed, get none.
- **Sizes in the largest sensible unit** (M5): not Explorer's "1,234,567 KB". Below 1,000 KB in whole KB, then MB/GB/TB with two decimals ("12.45 MB", "4.65 GB"), for files and folders alike.
- **Content-aware views** (M2): the view is picked *after* listing, from extension stats we already have, with no file reads:
  - Folders that are mostly images or videos get large thumbnails.
  - Documents and code get details view with small icons.
  - Music gets details view with Length (the #, Title, Contributing artists and Album columns were dropped from it in I3, #22).
  - Pictures get one Date column: Date taken, or Date created when there is none (I3, #23).
  - The rules (the view for each kind and the extensions that make a folder that kind) are editable in Settings ▸ Files and folders. A view picked by hand is remembered per folder and always wins; sorting a folder or changing its columns doesn't fix its view (I3).
- **Quick access in step with Windows** (16 Nov 2026, with the user): Explorer+'s pins and standard folders are the source of truth. Windows' own Quick access (the pinned part of File Explorer's sidebar, which the Open and Save dialogs show too) is kept equal to them. `Services/QuickAccessSync` pins and unpins through the shell (`pintohome` on the folder, `unpinfromhome` on its item inside Quick access, `Core/Shell/WindowsQuickAccess`). It runs at startup, in the background too, after any change to Explorer+'s list, and after any change to Windows' Quick access (a shell notification on that folder), so a pin made in File Explorer is put back. The first run takes Windows' own pins into Explorer+ once (`QuickAccessImported`), so none are lost. Settings ▸ Navigation pane ▸ "Keep Windows' Quick access in step with Explorer+" (on by default). Frequent folders stay each app's own: Windows computes its list itself.
- **Bloat review.** Every item below is a setting and can be flipped:

| Item | Default | Milestone |
|---|---|---|
| Gallery | cut | M1 ✔ |
| Libraries | cut | M1 ✔ |
| Network | keep | M1 ✔ |
| Linux (WSL) | keep, shown only if WSL is installed | M1 ✔ |
| Home: Recommended, Shared | cut | M3  ✔ |
| Home: auto-added frequent folders | back as a setting in I12 (#15), on by default, from Explorer+'s own history | I12 ✔ |
| Home: Recent files | keep | M3  ✔ |
| Menu: Copilot / M365 AI entries | hidden | M2 ✔ |
| Menu: Clipchamp / Photos / Paint / Designer edit entries | hidden | M2 ✔ |
| Menu: Give access to / Cast to device / Include in library | hidden | M2 ✔ |
| Menu: Nearby share | removed | M2 ✔ |
| Menu: Share (share sheet) | keep | — |

Hidden menu entries stay reachable with Shift+right-click, which shows the full, unfiltered menu.

- **Improvements may go around the shell** (11 Dec 2026, with the user): the base that does everything through the real shell (`IFileOperation`) is built, so from now on improvements and extra features may leave principle 6 where it costs speed. The fast paths of I42 to I45 and I49 (own move, Recycle Bin, permanent delete, parallel copy) are simply part of the app: no setting turns them off. They still hand any conflict, error or case they don't recognise to `IFileOperation`.
- **Files in use** (17 Nov 2026, I16): when a delete fails because an app has the file open, "Force delete" first asks that app to close (Restart Manager, so it can save) and only ends it after a second confirmation, then deletes again. It shows only after a failed delete, never as a menu entry of its own. There is no "Delete on next restart". Apps of other Windows users, apps running as administrator, services, Windows Explorer and Windows itself are named but never closed (no UAC prompt is offered for them).
- **Open file location never replaces the tab you're in** (18 Nov 2026, I26): inside Explorer+ it always opens a new tab next to the current one; from another app ("Show in folder", `/select,`, or the shell navigating an Explorer+ window) it opens a new window, whatever "Open folders from other apps in a new tab" says. A folder that is already open in a tab or pane is still shown there instead (#29, I25).

## 6. Roadmap

### Now and next, in order

From the 14 Nov 2026 brainstorm, in the order chosen with the user (not GitHub issues). What hurts every day comes first, then the features that reuse the index service, then the ones with their own UI. I15, the performance budget, came first in that list. Speed is the product's main promise, and these features can slow it down, so run `installer/perf.ps1` after any of them that touches the file list, loading or startup. Each spec is only a sketch.

I28 to I37 are the loose ends of the finished steps, turned into steps on 8 Dec 2026 (the user asked to tackle them one by one): bugs first, then the release flake, accessibility, the missing live updates, and the performance work last, since it is the biggest.

**I50: drop onto an address bar segment (bug; about half a day; reported by the user on 11 Dec 2026).**
- Dragging a file from `Desktop > New folder - Copy` onto the `Desktop` segment of the address bar shows the "no" cursor and the drop is refused. File Explorer moves the file into that folder (or copies it to another drive, with the usual Shift and Ctrl overrides).
- Cause: the breadcrumb (`Views/AddressBar.xaml`, the `Crumbs` items with `CrumbButton`, laid out by `BreadcrumbPanel`) has no drop handler, so the drag falls through to `MainWindow.OnWindowDragOver`, which refuses anything that isn't a drop target (`MainWindow.DragDrop.cs`).
- Fix: make each segment a drop target the way sidebar folders and tabs are (`OnSidebarDragOver` / `OnTabStripDragOver`: `DragOverTarget` with the segment's `Location` and its file-system folder, then `DropOnTarget`), so the same move/copy rules, the transfer queue and the fast move of I42 apply. The segment of the folder the items are already in refuses the drop, as Explorer does. Highlight the hovered segment while dragging. Virtual segments (This PC, Home) and ones that aren't folders refuse, unless the shell's own drop target takes them.
- Check by hand: drag from the list and from another app onto a parent segment, onto the current folder's segment, and onto a segment hidden behind the overflow chevron.

### Ideas from a comparison (11 Dec 2026, proposed; none started)

From reading how another open-source file manager (Arke, AGPL-3.0) differs from Explorer+. Only its ideas and the Windows formats and APIs it uses go into these specs, never its code: each step is written from Windows' documented behaviour (the `$I` file layout, `MoveFileExW`, `CopyFile2`). Its speed figures come from its README and weren't measured here, so each fast path starts with a measurement on this machine.

Already in Explorer+, so not added: the Shelf (I21, 0.1.41) and extracting RAR, 7z and tar archives through Windows' `tar.exe` (`Core/Shell/Archives.cs`). The command palette's fuzzy match, the instant-search index, the drive facts (SSD or not) and the undo records exist too, and are the starting points below.

Order is by value for the work: quick wins first, the biggest and riskiest last. Estimates are from the comparison, not from a spike.

**Shared rules for the fast paths (I42 to I45, I49).** They go around `IFileOperation`, so each one:
- Qualifies only a clear case (local NTFS, one volume, no name conflicts, no elevation needed) and hands everything else, and any error, to `IFileOperation`, which keeps the conflict dialogs, the UAC prompt and the Recycle Bin rules.
- Tells the shell itself through `SHChangeNotify` (path form) for each item and, where the shell merges events, for the folder (`UPDATEDIR`), or lists on `SHChangeNotifyRegister` (every tab, the sidebar, the Recycle Bin view) go stale. Today `SHChangeNotify` is called only for `ASSOCCHANGED` (`DefaultFileManager.cs`), and I38 already showed the shell drops or merges delete events for big operations (`Services/DeletedPaths`). **Groundwork, built with I42:** a small notify helper in Core (path-based `SHChangeNotify` for create, delete, rename and update-dir, with the P/Invoke in `Interop/NativeMethods.cs`), tested by the way `SearchDeleteTests` is, with a real `ShellChangeWatcher`.
- Writes its own undo record (`UndoService`), since the `FileOpLog` is fed by `IFileOperationProgressSink` and gets nothing from a direct call.
- Is measured before and after on this machine (`installer/perf.ps1`'s way), and is covered by a test in `FileOperationTests`.
- Costs, said plainly: no Windows progress or conflict dialog on the fast path (Explorer+ shows its own progress), and no per-file on-access pass by the antivirus on the files it only renames.
- **Decided (11 Dec 2026):** they trade principle 6 (the real shell does every operation) for speed, and that is accepted. No setting; they are part of the app (section 5).

*Quick wins*

**I39: SHA-256 in the item menu (about half a day).**
- Nothing in the app offers a checksum; the only hashing is `DuplicateFinder` (`IncrementalHash`, SHA-256, `Core/Shell/DuplicateFinder.cs`).
- Add "SHA-256" to the file item menu (`MainWindow.xaml.cs`, the menu built around `MenuEntry`) and to the palette (`MainWindow.Commands.cs`). It reads the file on a background thread with progress for big files and Esc to cancel, shows the hash in a prompt (`PromptWindow`) and copies it to the clipboard. A second step, if wanted: paste a hash to compare.
- Decided (11 Dec 2026): Windows' File Explorer has no checksum entry of its own (only PowerShell's `Get-FileHash` and `certutil`), so SHA-256 only, no MD5 or SHA-1.

**I40: interface scale and accent colour (1–2 days).**
- Today `AppSettings.Theme` is System, Light or Dark (`AppSettings.cs`); the accent is Windows' and Ctrl+wheel zooms only the file list's icon sizes. Nothing scales the interface.
- Scale 80–150% in Settings ▸ Appearance: a layout transform on the window content or font sizes through the theme resources. Needs a check of what is crisp (text, icons) and of the windows that aren't the main one (Quick Look, Shelf, Settings, hover popup, disk usage, compare, batch rename).
- Accent: a colour picker with "System" as the default; first check whether the .NET 9 Fluent theme can take an accent override through its resources or only follows Windows.
- It changes row heights, so run `installer/perf.ps1` afterwards (section 8).

**I42: move inside one volume without the shell (2–3 days).**
- `FileOperations.MoveAsync` (`Core/Shell/FileOperations.cs`) always uses `IFileOperation.MoveItems`. Called from `MainViewModel.TransferAsync` through `TransferQueue`, so paste, drag between panes and the Shelf share it.
- When source and destination are on the same volume (volume GUID, the way `DriveService` and the dedup of drives already compare them), no destination name exists, the destination isn't inside the source and nothing needs elevation, rename each top-level item with `MoveFileExW`. Any failure, and any conflict, sends the whole batch to `IFileOperation` unchanged.
- Undo: `MoveRecord` exists (`UndoService.cs`: current path and previous folder), so build it directly. Then notify through the shared helper (rename item or folder, update-dir of both folders).
- Includes the shared notify helper (above), so it comes first among the fast paths.

**I43: one queue per physical disk (1–2 days).**
- `TransferQueue` runs one job at a time app-wide: `Enqueue` starts a job only when `RunningCount == 0`, and `Start` picks the next queued job only when nothing runs. Two copies on different disks wait for each other for no reason.
- Give each job the volumes it touches (source and destination), resolve each volume to its physical disk (`IOCTL_STORAGE_GET_DEVICE_NUMBER`; `DriveService.QueryDisk` already opens the volume for the seek-penalty check) and start a queued job as soon as no running job shares a disk. Network paths key by host, and anything unknown runs alone, as today. `Enqueue` gets the paths as a new argument.
- The transfers list and `Summary` already count several running jobs. Check the taskbar progress and the transfers button with two jobs at once.
- Decided (11 Dec 2026): jobs on different physical disks run at the same time, jobs on one disk wait in line (two partitions of one disk count as one disk), and "Run now" stays as it is.

*Big ones*

**I44: Recycle Bin without the shell (1–2 weeks; the biggest daily gain).**
- Delete in `FileOperations.DeleteAsync` goes through `IFileOperation` with `FOFX_RECYCLEONDELETE`, which is slow for many files (the comparison's README claims 47 s against 0.2 s for 20,000 files; measure it here first, as a spike).
- Fast path before `DeleteAsync`: for items on one fixed local NTFS volume, rename each to `X:\$Recycle.Bin\<user SID>\$R<random><ext>` and write the matching `$I<random><ext>` (version 2: version, original size, deletion time as FILETIME, path length, UTF-16 path). A folder's size field is the total of what is inside: take it from the index's folder totals when the service covers the volume, else walk it.
- Falls back to `IFileOperation` when: the volume's bin is off or the item is bigger than the bin's capacity (read the per-volume settings under `HKCU\...\Explorer\BitBucket\Volume`), the bin folder for the user is missing, access is denied or the item is in use (so the UAC prompt and the Force delete of I16 still work), the path is too long, or the volume is a network, removable or non-NTFS one.
- Undo: `RecycledRecord` needs the bin item for "undelete"; `RecycleBin.BinItemsFor` (`LocationActions.cs`) already finds it from the `$R…` path, so the record is built from the `$R` paths we wrote. Notify: delete for each source, update-dir for the Recycle Bin, and refresh the bin's full/empty icon. Callers to cover: `MainViewModel.DeleteAsync`, `CreatedRecord.RevertAsync`, folder sync, Disk usage's delete.
- Tests on a scratch NTFS folder: the bin lists the items with the right original path, size and date, Restore (`undelete`) puts them back, Empty Recycle Bin removes them, and an item bigger than the capacity falls back.
- Decided: no setting and no floor; every delete that qualifies takes the fast path.

**I45: permanent delete with our own walk (about a week).**
- Shift+Del runs `IFileOperation.DeleteItems` with the nuke warning. A tree like `node_modules`, with thousands of folders and junctions, takes minutes.
- Own delete: the shell's confirmation replaced by our own prompt (`PromptWindow`), then a bottom-up walk on several threads with `\\?\` paths, read-only attributes cleared, the thread in background I/O mode (the way `FolderSizeService` does with `THREAD_MODE_BACKGROUND_BEGIN`), and junctions and symlinks removed as links, never followed. Progress through the taskbar and the status bar like other operations.
- Failures (in use, access denied) are collected and handed to the Files in use flow of I16 (`FileLocks`, `InUseReport`), not lost. Elevation needs go to `IFileOperation`.
- Notify through the shared helper and `DeletedPaths` (I38). No undo, as now.
- Decided (11 Dec 2026): our own confirmation looks like Windows' but with numbers: "Permanently delete 3 items (1.2 GB)? This can't be undone." with Delete and Cancel; for a folder it also says how many files are inside. No typed word for big deletes, and never without asking.

**I46: typo-tolerant search and better ranking (about a week).**
- Checked against the code: `IndexQuery` (`Indexing/IndexQuery.cs`) matches words as exact substrings, wildcards (`*`, `?`) or path words, and ranks hits only as whole name, prefix or other (`MatchesName`, rank 0 to 2). Folder scopes are not a `Contains` on paths: `VolumeIndex` marks records in or out of scope by tree walk, so that part needs no change.
- `FuzzyMatch` (`Core/Navigation`) scores in-order letters (prefix, word start, run, scattered); it doesn't forgive a typo or a swapped pair. Core can use Indexing but not the other way round, so it moves into Indexing, and the palette (`MainWindow.Commands.cs`) keeps calling it.
- Plan: (1) a typo pass (one wrong, missing or swapped letter) only when the exact pass finds fewer than a handful of hits, so the 100,000-file speed of the parallel substring pass is untouched; a request flag, so `IndexProtocol` and the service version change (the Settings "Update" button covers the old-service case); (2) client-side re-ranking of the returned hits in `IndexSearch` (Core): files opened through Explorer+ before, kept in a small local store like `FrequentFolders` does for folders, and hits under the user's profile ahead of system folders. Per-user usage stays in the app because the service runs as LocalSystem for every user.
- Measure on a big index (section 8 style) and add the cases to `IndexTests`.
- Decided (11 Dec 2026): typo matching is automatic but only when the exact pass finds fewer than five hits; exact hits stay above the similar ones.

**I49: parallel copy on SSDs (2–3 weeks; last and riskiest).**
- Today every copy is one `IFileOperation.CopyItems`, which copies file by file.
- Fast path only when source and destination are both SSDs (`DriveService.QueryDisk` has the seek-penalty answer, to be exposed as a value, not just a label) and the destination folder is new or has no name clash (checked before the first byte): `CopyFile2` on several threads, with a progress callback for our own progress and Esc. Cloud placeholder files are left to the shell (reading them would download them, section 1). Any error stops the fast path and hands the rest to `IFileOperation`, which shows its conflict dialog.
- Needs its own progress display (the shell's isn't there): the transfers button, the taskbar and a small progress window with speed.
- Undo: `CreatedRecord` (copies go to the Recycle Bin). Notify through the shared helper.
- Do a spike first (10,000 small files and a few big ones, both ways, on this machine). If the gain is small, drop the step.

### Backlog and postponed

**I14: Save and Open dialogs (backlog; not in active development).**
- Moved to the backlog by the user on 14 Nov 2026, after the options below and a "pick in Explorer+" window (Explorer+ opens over the dialog, then fills the path into it and presses Save) were explained. The user didn't like these approaches, so none of them is planned. Issue #9 stays open. Come back to it only when the user asks.
- [#9](https://github.com/jdc68/explorer-plus/issues/9) Browsers and other apps open Windows' own Save and Open dialogs (the common item dialog, `IFileDialog`), which run inside those apps and use Explorer's code. The default-file-manager registration can't change that (section 4, known limits), and replacing the dialog itself would mean injecting into every process, which is off the table. Options to weigh with the user before building anything:
  - A dialog helper: Explorer+ notices a file dialog in the foreground (UI Automation or a `WinEvent` hook, no injection) and offers its open folders, pins and recent folders; picking one sends the path to the dialog's address field. This is how Listary and similar tools work.
  - A hotkey in the dialog that jumps it to the folder in the active Explorer+ window.
  - "Show in folder" after a download is a different path (`SHOpenFolderAndSelectItems`, or the browser starting `explorer.exe`), handled in I6.

**I41 and I48: pinned tabs and a vertical tab strip (backlog, far off; the user said on 11 Dec 2026 not to do them now).** Both came from the comparison with another file manager. Their numbers stay reserved.
- **I41: pinned tabs (2–4 days).** `TabViewModel` and the title-bar strip (`MainWindow.xaml`, `MainWindow.Tabs.cs`) have no pinned state. A pinned tab would sit first, show only its icon, have no close button, ignore "Close others" and move between windows with tab drag. Needs a decision first: section 5 says a closed window's tabs are gone, so would pinned tabs be the one exception?
- **I48: vertical tab strip (about a week, after I41).** A strip in the window body beside the sidebar, with an icon-only collapsed width and a setting for tabs on top or on the side. Touches `MainWindow.xaml`, `MainWindow.Tabs.cs` and `MainWindow.Panes.cs`.

**I47: big text files with syntax colours (backlog, far off; the user said on 11 Dec 2026 to leave it).** Its number stays reserved.
- `PaneViewModel` reads at most 256 KB for the preview pane (`TextLimit`), the hover preview 64 KB, 8,000 characters and 200 lines (`HoverPreview.cs`); `PreviewLoader.ReadText` returns `TextContent` with a `Truncated` flag and the pane adds "…". There is no colouring.
- Sketch: a viewer for Quick Look and the preview pane that reads a window of the file (a line index built in the background, only the visible lines decoded, with the encoding detection `ReadText` already has), so a gigabyte log opens at once; Ctrl+F inside; colours for the common kinds (JSON, XML and HTML, C-like code, Markdown, INI, SQL, PowerShell, Python, logs) on the visible lines only. Read on the `Preview` or `General` STA pool, never the UI thread.
- Open question: own light tokenizers (proposed) or a permissive-licence library.

**M7: remote locations and plugins (postponed; not scheduled).** It comes after the queue above, when the user asks.
- SFTP, WebDAV and S3 as locations in the sidebar and address bar, listed and browsed like folders, with copy, move and delete going through the same queue.
- A plugin API: columns, preview handlers, item menu commands and locations from separate assemblies.

### Open checks (built, not tried by hand yet)

Gathered from the finished steps; the step in brackets has the details in HISTORY.md. Strike an item when it has been tried, and turn what fails into a fix or a step.
- **Windows integration.** These only work from an Explorer+ started normally, not from the Claude desktop app (see the MSIX note in CLAUDE.md).
  - Folder links from other apps, Win+E, VS Code "Show in folder" and Office "Open file location", and uninstalling with the default file manager on [M4].
  - The taskbar progress, `Ctrl+N` and a Narrator pass [M4], including the toolbar and status toggles and the check boxes of Batch rename and Compare [I31], and the Details columns read cell by cell (cells are there only while a screen reader runs) [I36], and the disk usage charts' cells (name, size, share, folders nested, Enter or a double tap opening them) [I37].
  - The new icon in the Start menu and in installed apps [I1].
  - A real app's "Show in folder" when the folder is open in a background tab or a right pane: it should switch to it, not open a new tab [I25].
  - A real app's "Show in folder" for a folder that isn't open: a new window, the active tab left alone [I26].
- **Lists and views:**
  - Drag and drop, marquee, the header column menu, zoom and collapsing groups [M2].
  - The scroll reset in icon views [I2].
  - Grouping by the pictures' Date column, and editing view-rule extensions in Settings [I3].
  - Smooth scrolling with a precision touchpad and with a free-spinning or high-resolution wheel [I10].
  - Thumbnails, icons, selection, rename and drag in icon views and List view after scrolling far (rows are reused since I33) [I33].
  - The first item and background menu after a few minutes idle, in the installed app: as fast as the second; and the menus' `dllhost` processes gone a minute after the last window closes [I35].
  - Folder sizes and the status bar's total following changes deep inside an open folder, and a drive root sorted by size while files change (no jumping rows) [I29].
- **Files and menus:**
  - Office and PDF preview handlers, and undoing a delete by hand [M2].
  - Starred items and the Starred section, New ▸ templates of each kind, and compress and extract from the menus with progress and Esc [M3].
  - Empty and Restore in the Recycle Bin, Map and Disconnect network drive, the cross-folder menu in Home and search, and Remove from Recent [M3].
  - The fast Recycle Bin in the running app: Del, Ctrl+Z and redo, a folder sync, Disk usage's delete, Restore and Empty from File Explorer's own bin, the bin icon turning full and empty, a file open in another app and a folder that needs elevation (the shell's dialogs, Force delete), "Display delete confirmation dialog" turned on, and a OneDrive folder [I44].
  - The parallel copy in the running app: paste, a drag between panes, Copy to the other pane and the Shelf on SSDs, the progress window (appears after half a second, speed, Cancel and Esc, closing it cancels), the transfers button's Cancel while it runs, the taskbar progress, Ctrl+Z after a copy and after a cancelled one, a name clash and a locked file part way going to the shell's dialogs, a folder that needs elevation, a OneDrive folder, and a copy to or from E: (a hard disk) still going through the shell [I49].
  - The own permanent delete in the running app: Shift+Del, the palette, the toolbar and the native menu with Shift, and Disk usage's new Shift+Del; the question filling in its numbers for a big folder, the status bar and taskbar progress, a file open in another app (the in-use notice, Force delete), a folder that needs elevation (the shell's UAC prompt), an NTFS and an exFAT USB stick, a OneDrive folder, and the Recycle Bin view still deleting through the shell [I45].
  - Network with a second computer on line, and opening a computer's shares from its tile [Network fix, 21 Nov 2026].
  - The folder total in the status bar with a filter on, with folder sizes off, without the index service, and while files change [I27].
- **Drag and drop:**
  - Telegram, a browser, File Explorer and the desktop as drop targets (their labels), and Esc over the window [I5].
  - Drags between two windows and onto the sidebar or a tab, and right-drags [M6].
  - A cut made in File Explorer showing as cut [I2].
- **Power features:**
  - Quick Look with real photos, videos and Office files, and on a second monitor [M5].
  - Batch rename across search results, and the palette with the mouse [M5].
  - The transfers button's menu (Start now, Cancel) [M6].
  - The right pane's column menu and header drags, grouping and view changes in each pane, and Quick Look and the preview pane while switching panes [M6].
  - Index sizes after a service restart on a busy disk, tags on network paths, a duplicate search over a whole drive, sync with elevation prompts or locked files, and a workspace with many tabs on a second monitor [M6].
- **Instant search service:**
  - The Settings buttons (Turn on, Update, Turn off and remove) [M6].
  - Removal when Explorer+ is uninstalled, a second Windows user, and results tabs restored from the session [M6].
  - The app right after the service starts, before sizes are read [I4].
  - Typo search and ranking with the service updated from Settings: a misspelled word (one wrong, missing, extra or swapped letter) finding the file, exact hits above the typo ones, files opened through Explorer+ and the profile's files first in their tier, the ranked order after sorting by a column and back, Clear history (Settings) clearing the opened files, and the palette as before [I46].
  - Recent changes with real results: Update the service from Settings, then each span, Include AppData, a folder's own recent changes, the 10,000 cut on 7 days, deletes from the list, and a tab restored from the session [I17]. The list updating by itself while files change, scrolled down and with a selection [I32].
- **Flat view:** the index route after updating the service from Settings (a drive root, a folder with more than 10,000 files, "(the first 10,000 of N files)"), the type bar with your own view-rule extensions, deletes and renames in the list, and the toggle in the right pane [I19].
- **Clean up:** the old files' other ages and sizes (and that they're remembered), the 10,000 cut, deleting rows (Recycle Bin, rows go away), a restored tab, and the entries in More, the palette and a drive tile's menu [I18].
- **Shelf:** drops from other apps (a browser's download bar, an archive, a mail attachment), dragging out to other apps and the desktop, "Move here" and "Copy here", Ctrl+Shift+S and the item menu, the shelf after a restart, its place beside a maximized window and on a second monitor, and the light theme [I21].
- **Disk usage:** "Analyze disk usage" in a drive tile's and a folder's item menu and in the palette, a drive root (free space in the status bar), the walk on a drive the index doesn't read (network, USB), the legend's filter, the right-click menu (Open, Show in folder, Delete and the tree shrinking after it), the sunburst's hover and centre click, and the light theme [I20].
- **Settings:** the Settings window's buttons [I2], and switching Light and Dark while a menu is in use [I1].
- **Toolbar:** the Command palette and Settings buttons in a split window [I23].
- **Files in use:** a real app with unsaved work (Word, Notepad) asked to close by Force delete, a folder open in a terminal, a failed move or copy from the queue, a failed rename, Delete from the native item menu (now Explorer+'s own delete, with undo), and the PDF or Office preview pane holding the file [I16].
- **This PC and the sidebar:**
  - This PC with network drives and locations, a phone, an optical drive, and a USB stick plugged in and pulled while the page is open [I11].
  - Frequent folders: the right-click entries, the Settings checkbox, and a frequent folder on a share that goes offline [I12].
- **Hover preview:** a monitor with another scale, HEIC and RAW through the shell thumbnail, the light theme, and the right pane [I13].

### Loose ends

Known gaps left on purpose, by design or until the user decides. The others became I28 to I37 (8 Dec 2026). Each one could become a step if the user wants it.
- **Releases:** release notes are the commit subjects (writing them by hand is undecided), and submitting the winget manifests to winget-pkgs is still done by hand [I7].
- **Clean up:** no one-click "delete all" (as planned), and old files go by the newer of the modified and created times, since the index has no last-access time [I18].
- **Shelf** items are paths only, so things without one (inside a zip, on a phone, a mail attachment that offers only file contents) can't go on it [I21].
- **Lighter items and rows** weren't built: an item is about 450–550 bytes in four objects, but a keystroke and a load are WPF's row building and UI Automation, and stripping the Name cell to its icon and text saved only about 5% of a keystroke. The idle working set (199 MB, 20 MB of it managed) is native; the menu warm-up's shell extensions are its biggest part we control [I36].
- **Our own instant item menu** with lazily loaded shell entries (section 1), the way to the menu's 30 ms target, isn't planned [I15].

## 7. Architecture

```
src/ExplorerPlus.Interop       hand-written P/Invoke + [ComImport] shell interfaces: ShellInterfaces (IShellItem2,
                               IShellFolder, IContextMenu2/3, IFileOperation …), FileOperationSink, Preview, Search,
                               ShellLink, ShellWindows, DragDrop, Imaging, Volumes, RestartManager
src/ExplorerPlus.Indexing      no WPF, no shell: VolumeIndex (flat per-record arrays, parallel search, folder totals),
                               IndexQuery (with the typo pass), FuzzyMatch (palette scores, one-edit matching), VolumeReader (MFT enumeration + USN journal), MftReader (raw $MFT sizes,
                               modified and created times), IndexHost (volumes, impersonated search, recent changes and clean-up lists), IndexProtocol, IndexClient
src/ExplorerPlus.IndexService  LocalSystem Windows service (raw advapi32, no NuGet): ServiceRunner, PipeServer,
                               ServiceInstaller
src/ExplorerPlus.Core          no WPF
  Shell/                       Pidl, ShellLocation, FolderEntry, ShellNative, ShellInfoCache, ShellFilter
                               listing: FolderLoader (streaming), FastFolderEnumerator, ShellFolderEnumerator,
                                 HomeFeed, SearchLocation, IndexSearch, RecentChanges, FlatView, CleanupList, TagView, DuplicateFinder, ThisPc,
                                 NetworkFolder (kept bound, async, polled)
                               actions: FileOperations, FileOpLog, ShellContextMenu, ShellClipboard, ShellDragDrop,
                                 ShellLauncher, LocationActions, Associations, LinkResolver, ShellNewTemplates,
                                 Archives, BatchRename, FolderCompare, WindowsQuickAccess, FileLocks, DiskUsage
                               fast paths: FastMove, FastRecycle, FastDelete (own permanent delete), FastCopy (parallel
                                 copy on SSDs), ShellNotify
                               data: PropertyReader, ThumbnailExtractor, PreviewHandlers, FolderSizeService,
                                 DriveService, GitStatus, FolderHistory, FileUsage, SizeFormat, NaturalComparer
  Navigation/                  PathParser, ExplorerCommandLine
  Integration/                 DefaultFileManager, InheritedEnvironment
  Threading/                   StaWorkerPool
src/ExplorerPlus.App           WPF, .NET 9 Fluent theme; Program (single instance before WPF), App
  Views/                       MainWindow (+ .Tabs, .Panes, .Commands, .Columns, .DragDrop, .Perf, .InUse), FileListView,
                               VirtualizingWrapPanel, SmoothScroller, AddressBar, BreadcrumbPanel, PreviewHost,
                               HoverPreview + HoverPopup, QuickLookWindow, BatchRenameWindow, CompareWindow,
                               InUseWindow, DiskUsageWindow + DiskCharts, ShelfWindow, SettingsWindow, PromptWindow,
                               CopyProgressWindow; Themes/FileList.xaml
  ViewModels/                  MainViewModel, TabViewModel, PaneViewModel, SidebarViewModel, SettingsViewModel,
                               ItemViewModel, Columns, Grouping, ItemComparer, ContentViewRules, ViewMode, PaletteEntry,
                               InUseReport
  Services/                    AppSettings, AppPaths, SingleInstance, Background, FolderViewStore, IconCache,
                               ThumbnailService, PreviewLoader, FolderSizeWatcher, ShellChangeWatcher, UndoService,
                               TransferQueue, CopyWatch, CutItems, DeletedPaths, Stars, Tags, Workspaces, QuickAccess, QuickAccessSync,
                               FrequentFolders, OpenedFiles, JumpLists, ShellWindowRegistration + ShellWindowSite, IndexServiceSetup,
                               PerfProbe
installer/                     WiX 5 per-user MSI (Package.wxs), build.ps1 (build, install, release), perf.ps1,
                               winget manifest templates
tests/ExplorerPlus.Core.Tests  xUnit on the real shell and temp folders; one file per area (EnumerationTests,
                               FileOperationTests, ViewTests, IndexTests, HoverPreviewTests, ShellWindowTests …)
```

Why WPF on .NET 9:
- Mature list virtualization.
- A Windows 11 Fluent theme with light/dark modes.
- Easy COM interop.

WinUI 3 is the stack Microsoft is still fixing for Explorer, and the Files app shows its cost. C++/Win32 is faster but much slower to build in.

## 8. Performance budget (measured by hand with `installer/perf.ps1`)

| Scenario | Target | Measured 8 Dec 2026 (I36, 0.1.57; 16 Nov, I15, in brackets) |
|---|---|---|
| Cold start to usable window | < 400 ms | **1.25 s** to Home's first rows (window 1.09 s), median of 5, file cache warm; **0.65 s** to the first rows when it runs in the background (from the second launch) [1.22 s, 0.63 s] |
| Open local folder, first rows | < 50 ms | **69 ms** for 10,000 files, full list 87 ms [82 / 107 ms]; the enumeration alone is 13 ms (test) |
| 100,000-file folder fully listed | < 1.5 s, UI responsive throughout | 0.36 s (first rows 83 ms); longest UI stall **129 ms** [0.38 s, 117 ms, 128 ms]; 55–95 ms of GC pauses per load |
| Right-click menu (own) | < 30 ms | **45 ms** median to build on a .txt file, **186 ms** the first time [67 / 132 ms]. The build starts on button down, so after a normal click it shows a few ms after release. After a minute idle: 154–338 ms before I35, 42–57 ms since |
| Type-to-filter, 10k items | < 16 ms per keystroke | **22 ms** to the frame, the UI busy for **32 ms** median (108 ms worst of 10) [41 / 61 ms; 46 / 60 ms the morning of 8 Dec]. Refining a filter ("5", "55", "555" and back, `EXPLORERPLUS_PERF_MODE=filter`): 34 ms busy median [69.5 ms] |
| Scrolling, 10k items (Details) | - | page step 23 ms, a tenth of a page 16 ms, each until the UI is idle (no smooth-scrolling animation) [44 / 15 ms] |
| Scrolling, 10k items (List view; I33, `EXPLORERPLUS_PERF_MODE=list`) | - | a column (one wheel notch) 32 ms median, 65 ms worst of 40 (61 / 126 ms before I33); a tenth of a column 15.5 ms median, each until the UI is idle |
| Idle memory, 3 tabs | < 150 MB | **205 MB** working set, 122 MB private (Home, C:\Windows, System32); 1 tab: 199 / 121 MB [207 / 133 MB]. The managed heap is about 20 MB of it; the rest is native (WPF's rendering, the shell extensions the menu warm-up loads, the runtime), so items aren't the lever (I36) |

Machine: Ryzen 7 5800X, 16 logical processors, x64 ReadyToRun build (0.1.57 on 8 Dec, 0.1.27 with the I15 fixes on 16 Nov), scratch files on E:. A later run the same afternoon (16 Nov, 15:43, with the menu, load and start changes above) ran with OBS, FL Studio and Chrome Remote Desktop open (about 29% CPU) and the shell's menu slower for every program (about 180 ms): cold start 1.17 s (window 1.04 s), 10,000 files 117 ms, 100,000 files 0.38 s with a 163 ms stall, menu 188 ms median (720 ms the first time, after a minute idle), filter 48 ms to the frame and 60 ms busy, memory 201 / 119 MB with 3 tabs. Compare runs only on a quiet machine. Measured with `installer/perf.ps1` (by hand; the app measures itself through `Services/PerfProbe` when `EXPLORERPLUS_PERF` is set, results in `artifacts/perf/`). Bold rows are over target. "Busy" is the time until the UI thread is idle again; "to the frame" is the first frame with the new rows.

## Sources
- [Windows Latest — File Explorer finally getting faster in 2026](https://www.windowslatest.com/2026/03/30/windows-11-file-explorer-is-finally-getting-faster-in-2026-but-its-been-slower-than-windows-10-for-years)
- [WebProNews — Legacy folder-discovery feature causes lag](https://www.webpronews.com/windows-11-file-explorer-lag-legacy-xp-feature-fix-via-registry-tweak)
- [TechRadar — Win11 slower than Win10](https://www.techradar.com/computing/windows/microsoft-says-its-fixing-a-baffling-way-in-which-windows-11-is-much-slower-than-windows-10-and-its-about-time)
- [TweakTown — preloading doubles RAM, still slow](https://tweaktown.com/news/109138/microsofts-plan-to-speed-up-file-explorer-in-windows-11-backfires-double-the-ram-still-slow/index.html)
- [DevClass — WinUI 3 performance push](https://www.devclass.com/development/2026/05/14/microsoft-aims-to-speed-windows-with-leap-forward-in-winui-3-perf/5239721)
- [Neowin — Top 10 File Explorer requests](https://www.neowin.net/news/top-10-features-and-changes-windows-11-users-want-for-file-explorer/)
- [Neowin — What users wanted vs. delivered](https://www.neowin.net/amp/file-explorer-in-windows-11-what-users-wanted-and-what-microsoft-delivered/)
- [Cloudhouse — Why the Win11 right-click menu is slow](https://cloudhousetechnologies.com/blog/windows-11-right-click-context-menu-slow-fix-2026)
- [voidtools forum — Everything uses the USN journal](https://www.voidtools.com/forum/viewtopic.php?p=486)
- [Wikipedia — USN Journal](https://en.wikipedia.org/wiki/USN_Journal)
- [Files v3 release notes](https://files.community/blog/posts/v3)
- [Directory Opus](https://dopus.com) · [Zabkat file manager review](https://www.zabkat.com/declone/best-windows-file-manager.htm)
