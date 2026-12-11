# Explorer+ — Plan

A fast, keyboard-friendly file manager for Windows 11, built for work and everyday use.

## Status (11 Dec 2026)

- **Now:** nothing is being built; I28 to I37, the loose ends turned into steps on 8 Dec 2026, I38 (#31), the comparison's steps (I39, I40, I42 to I46, I49) and I50 (the address bar drop bug) are done.
- **Next, in the order chosen with the user (11 Dec 2026, none started; specs at the top of section 6):** I51 the Git status column (why it isn't seen, and two fixes), I52 quitting never cuts off a copy (a bug), I53 the Recycle Bin on a big bin, I54 several files opened in one call, I55 paste a picture or text as a file, I56 permanent delete on hard disks, I57 background mode with EcoQoS, I58 holding a drag over a place opens it, I59 verify after copy, I60 taking over File Explorer windows, I61 folder tree inside Details, I62 search inside files (the user decides first whether it's wanted), I63 safe eject with the name of the program that holds the drive, I64 open the folder in Claude Code.
- **Proposed (11 Dec 2026):** every step from the comparison with another file manager's code (section 6, "Ideas from a comparison") that was taken up is done: I39, I40, I42 to I46 and I49 are built and released in 0.1.61. I41 and I48 (tabs) and I47 (the text viewer) are in the backlog, far off.
- **Backlog, only when the user asks:** I14, Save and Open dialogs ([#9](https://github.com/jdc68/explorer-plus/issues/9)).
- **Postponed:** M7, remote locations and plugins.
- **Done:** M1 to M6, I1 to I13, I15 (closed for now), I16 (0.1.35), I17 (0.1.36), I22, I23 (0.1.33), I24, I25 (0.1.37, [#29](https://github.com/jdc68/explorer-plus/issues/29)), I19 (0.1.38), I20 (0.1.39, fixed in 0.1.40), I21 (0.1.41), I18 (0.1.44), I26, I27 (0.1.49, [#30](https://github.com/jdc68/explorer-plus/issues/30)), I28 (0.1.51), I29 (0.1.52), I30, I31 (0.1.53), I32 (0.1.54), I33 (0.1.55), I34 (a finding, no change), I35 (0.1.56), I36 (0.1.57), I37 (0.1.58), I38 (0.1.59, [#31](https://github.com/jdc68/explorer-plus/issues/31)), I39 (0.1.61), I40 (0.1.61), I42 (0.1.61), I43 (0.1.61), I44 (0.1.61), I45 (0.1.61), I46 (0.1.61), I49 (0.1.61), I50 (0.1.62). What was built, the findings and the checks made are in [HISTORY.md](HISTORY.md). What is still open from them is in section 6, under "Open checks" and "Loose ends".

How this file is kept:
- This section is the only place that gives the order. Update it when a step starts or finishes, or when the user changes the order.
- A new step takes the next free number (I65 is next) and keeps it for good, since commits and issues refer to it. Its spec goes into section 6 and its place in the order goes here.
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

### Next steps (11 Dec 2026, in the order chosen with the user; none started)

I51 to I63 come from the user's list of 11 Dec 2026, made from a second reading of Arke (the file manager of the comparison below; AGPL-3.0, commit 588f330, github.com/Koimsurai/Arke). Only its ideas and the documented Windows behaviour go into these specs, never its code; the Arke file that gave an idea is named in the step. I64 is the user's own idea. Each "Now" line was checked against the code of 0.1.62 on 11 Dec 2026, and where the list was off the step says "Corrected". Estimates come from reading, not from a spike. A step that makes something faster starts with a measurement on this machine and is cut back or dropped if the gain is small.

Looked at and not chosen by the user (11 Dec 2026): duplicating a file inside its own folder through the fast copy path (declined; the shell keeps making the "- Copy" names), a network folder of a server that is off, "Unblock" (the Mark of the Web) and our own name-conflict dialog.

**I51: the Git status column (half a day to a day).**
- Now: the column exists since M6 (`ColumnCatalog.Git` in `ViewModels/Columns.cs`, read in `ItemViewModel.LoadCustomAsync`, logic and cache in `Core/Shell/GitStatus.cs`, parser tests in `GitStatusTests`). It is off everywhere by default: no default column set (`ColumnCatalog.DefaultFor`) contains it. The only way to turn it on is right-click on a Details header ▸ Explorer+ ▸ Git status (`MainWindow.Columns.cs`), and that is remembered for that one folder in `views.json` (`FolderViewStore`), so every repository needs it again. It exists only in Details (other views have no columns). Settings and the UI don't mention it; the README has one line.
- Checked here: git 2.49 is on PATH. The installed `ExplorerPlus.Core.dll`, called from a script, gave Clean for `src` and `PLAN.md`, Ignored for `artifacts` and `logs`, and null for `C:\Windows`, so the code works. The user's `views.json` has no `ExplorerPlus.Git` entry: the column was never turned on. Even turned on, a clean repository looks empty: Clean is shown as an empty cell (`GitStatus.Label`), and only Ignored folders show text. This repository is clean right now, so the column would show "Ignored" on `.serena`, `artifacts` and `logs` and nothing else.
- Not a bug in the logic, but two gaps found by reading (not tried in the running app). Values go stale: `GitStatus.Invalidate()` runs on every shell change, but a row keeps its value until its own entry is updated (`ItemViewModel.Update` clears the properties) or the folder is reloaded, and `git add`, `git commit` and `git checkout` change `.git`, not the files shown, so Staged and Modified stay until F5. And "clean" can't be told from "not read yet" or "not a repository".
- Do (to settle with the user, see below): show the column by itself inside a repository; refresh it when the repository changes; optionally mark clean items.
- Decide with the user: (a) a setting "Show Git status in repositories" (default on?) that puts the column into the default set of a folder inside a repository (`GitStatus.FindRoot`, cached) unless that folder has its own saved columns; (b) refresh: a `FileSystemWatcher` on the repository's `index` and `HEAD` (found with `git rev-parse --git-dir`, since a worktree's `.git` is a file; `E:\Programming\Explorer+_wt` is one) that calls `ForgetCustomColumns` for the Git column on the tabs inside it; (c) a mark for clean items ("Clean" or a check) and the branch name in the status bar (not asked; leave out unless wanted).
- Files: `ViewModels/Columns.cs`, `TabViewModel.cs` (where the default columns are chosen, and `OnShellChange`), `ItemViewModel.cs` (`ForgetCustomColumns`), `Core/Shell/GitStatus.cs`, `SettingsViewModel` and `SettingsWindow` for the setting, `GitStatusTests`.
- Risks: a `git status` process per repository on every change (3 s cache today) and the `--ignored=matching` run on a big tree with `node_modules` can take seconds (15 s timeout stays), so (a) must not start git outside a repository and must not run on a drive root; a repository on a network drive; `_noGit` stays set for the rest of the run once git wasn't found (installing git needs an Explorer+ restart; fix with a retry after a minute).
- Check by hand: the column on in a repository with changes (Modified, Untracked, Staged after `git add`, gone after `git commit`, back after `git checkout`), a worktree, a folder outside any repository, no git on PATH, a repository with a big ignored tree, and the dual pane with two repositories.

**I52: quitting never cuts off a copy (about a day; a bug). From Arke: `crates/app/src/finish_first.rs`.**
- Now: `App.ExitAll` closes every window, and `App.OnWindowClosed` (`App.xaml.cs`) calls `Shutdown` for the last one when `_exiting` is set or background mode is off. Nothing there looks at `TransferQueue.RunningCount`. The copy threads are background threads (`FastCopy`, `FastDelete`, `StaWorkerPool.RunDedicated`), so ending the process stops them where they are. The fast copy writes each file straight to its real name with `CopyFile2`, so a stop leaves a truncated file that looks real. Ways in: More ▸ Exit and the palette's "Exit Explorer+"; the last window closing with background mode off; `--quit` (the MSI's `QuitRunning` before an upgrade or an uninstall; `Program.Main` waits up to 10 s for the exit, and the MSI ignores the result); `WM_CLOSE` and `WM_ENDSESSION` on the hidden window of `Background.Listen` (Restart Manager, sign-out and shutdown; `WM_QUERYENDSESSION` always answers yes).
- Corrected: closing the last window with background mode on doesn't end the process (`GoIdle`), so the copy goes on, but then nothing shows it (the progress window and the transfers button belong to the closed window). A truncated file doesn't block a new copy: the fast path never overwrites (`COPY_FILE_FAIL_IF_EXISTS`, and a name that exists is checked before the first byte), so that item goes to the shell, which asks replace, skip or keep both. The harm is a half file under the real name, and an undo record for a copy that was cut. Also, only copies and moves run through `TransferQueue`; deletes (`FastDelete`, `FastRecycle`), undo and redo, and compress and extract don't, so `RunningCount` alone would let Exit cut those off.
- Do: a small app-wide counter of running file operations (`Services/BusyOperations`: count, "all done" wait) that `TransferQueue` jobs, delete, undo and redo, and compress and extract bracket. A quit that would end the process closes the windows, then waits for the counter, then calls `Shutdown`. While it waits, the user sees why (the `CopyProgressWindow` of the job stays up, or a small window "Finishing 2 copies, then quitting" with Quit now, which cancels the jobs through `TransferJob.Stop` so a half file is removed instead of left). On a Windows shutdown, `WM_QUERYENDSESSION` calls `ShutdownBlockReasonCreate` ("Copying N files") while busy and `ShutdownBlockReasonDestroy` when it ends. Questions an operation has after its window is gone (conflicts, in-use) go to the window used last or to a new one; `TransferAsync` already gives shell dialogs no owner when its window closed.
- Decide with the user: what `--quit` does while a copy runs: wait the 10 s and quit anyway (the copy asked to stop cleanly first), or wait longer and let the installer cope with locked files. And whether the wait window may show for an Exit the user asked for, or Exit just returns and the process stays visible in the taskbar until done.
- Files: `App.xaml.cs`, `Services/Background.cs`, `Services/TransferQueue.cs`, new `Services/BusyOperations.cs`, `MainViewModel.cs` (`TransferAsync`, `DeleteAsync`, undo, compress), `CopyProgressWindow`, `Program.cs` (the wait), `Interop/NativeMethods.cs` (two new functions), a test of the counter and of a quit that waits.
- Risks: a process with no window must be visible while it works (there is no tray icon today); `ShutdownBlockReasonCreate` needs a top-level window and the listener `HwndSource` is hidden, so spike whether Windows shows the reason from it; a copy that never ends (a dead network share) would keep Exit from finishing, hence Quit now and a time limit at shutdown; EcoQoS from I57 must never be on while the counter isn't zero.
- Check by hand: Exit during a 5 GB copy and during a 10,000-file fast copy (nothing truncated, a clean stop with Quit now), the last window closed with background mode on and off, an MSI upgrade during a copy (`build.ps1 -Install`), sign-out and shutdown during a copy (the reason shows), a conflict question arriving after its window closed, Exit during a delete of a big folder.

**I53: the Recycle Bin on a big bin (3 to 5 days, measure first). From Arke: `bin_usage.rs`, `bin_evict.rs` in its platform crate.**
- Now: `FastRecycle.Open` (`Core/Shell/FastRecycle.cs`) calls `SHQueryRecycleBinW(root)` once per volume in every delete, to know how full the bin is. `DriveService.QueryFacts` (This PC's bin figures) and `RecycleBin.Query()` (`LocationActions.cs`, the Empty confirmation) call it too. When `Used + the batch` is over `MaxCapacity`, `Plan` sends the whole batch of that volume to the shell, which purges old items or asks, so the I44 gain is gone exactly when the bin is full.
- Measured today on this machine, one call each, the second run of two: C: with 374 items (19.5 GB) 89 ms (108 on the first), D: with 110 items 17 ms, E: with 17 items 2 ms, all drives together 501 items 102 ms. That is 0.1 to 0.25 ms an item, so a delete on C: pays about 100 ms before it moves anything, and if it stays linear (not measured) a bin of 10,000 items costs 1 to 2.5 s a delete and one of 100,000 about 12 to 25 s. Arke's own notes say the call reads every `$I` file each time.
- Do: (a) `Core/Shell/BinUsage.cs`: per `X:\$Recycle.Bin\<SID>`, a background sum of the sizes the `$I` files hold (versions 1 and 2), kept in memory and updated from change notifications on that folder; our own deletes add the item they just wrote, so the number is right at once. While the first sum isn't done (minutes on a big bin on a hard disk) a delete doesn't wait; it keeps the old way (the shell's query). Optionally the sums are kept on disk between starts, matched to files by name, creation time and length (a `$I` is written once and never changed; Arke's idea). `QueryFacts` and `RecycleBin.Query` read the same number. (b) Own room-making: when the item doesn't fit, delete the oldest items for good, oldest deletion time (from the `$I`) first, each `$R` before its `$I`, never an item of the same delete, as Windows trims the bin. (c) In `FastRecycle.Open`, check that `$Recycle.Bin\<SID>` isn't a reparse point and is owned by the current user (a folder another user made first, or a junction, would send our items elsewhere); if not, the shell decides.
- Corrected: `ShellChangeWatcher` is in `App/Services`, and Core can't use it. `BinUsage` in Core watches with a `FileSystemWatcher` on the folder, or the app hands it a hook the way `FolderLoader.HomeOptions` is handed over.
- Decide with the user: (b) deletes other items for good without asking. It is what Windows does, but today the shell does it or asks. Option: build (a) and (c) only, and leave a full bin to the shell.
- Files: `FastRecycle.cs`, new `BinUsage.cs`, `DriveService.cs`, `LocationActions.cs`, `Services/` for the hook, `FastRecycleTests` (each test removes exactly the bin entries it made; HISTORY I44 found orphans in this machine's bin from old runs).
- Risks: a wrong sum gates the capacity check, so an unreadable or unknown `$I` layout makes the number "unknown" and the delete goes to the shell; antivirus scans every `$I` the first sum opens; a 100,000-item bin on E: (a hard disk) takes long to read once; (b) is irreversible.
- Check by hand: deletes on C: with a big bin before and after (the figures go into section 8), a bin pushed past its maximum, Empty and Restore from File Explorer's own bin while Explorer+ runs (the sum follows), `$Recycle.Bin\<SID>` swapped for a junction (must fall back), a second Windows user, This PC's bin figures.

**I54: several files opened in one call (about a day). From Arke: `open_together.rs`.**
- Now: `MainViewModel.OpenItemsAsync` goes through the items one by one. Folders, browsable archives and `.lnk` files that point to folders open in tabs (`GetBrowseTargetAsync`); every other file is its own `ShellLauncher.OpenAsync(item.Entry, Hwnd)`, a `ShellExecuteEx` with the item's PIDL. Ten photos start ten viewers, or ten windows of a program that would have taken them as a playlist or one session. `ShellContextMenu.ForItems` already builds an `IContextMenu` for several items of one folder, and `CMF.DEFAULTONLY` is in `Interop/Constants.cs`, unused.
- Do: `ShellContextMenu.InvokeDefault`: `QueryContextMenu` with `CMF_DEFAULTONLY` (so no menu extension is loaded, only the file types' own verbs), `GetMenuDefaultItem`, `InvokeCommand`; on the `General` STA pool. `OpenItemsAsync` keeps folders in tabs and groups the files by folder (`ForItems` refuses a mix of parents, and Home, search results and the flat view mix them) and by type (a text file and a photo have different default verbs), and calls it once per group. A group of one file, or a type with no default verb, goes the old way. `OpenedFiles.Note` still runs for every file. How the program gets the files is the verb's own `MultiSelectModel` (Player: one call with all; Document: one per file; Single: the shell runs it once per file), so the program decides, as in Explorer. Arke says this is what Explorer does for Enter on a selection; check that against Explorer with 3 photos, 3 text files and 3 audio files before building.
- Files: `Core/Shell/ShellContextMenu.cs`, `MainViewModel.cs` (`OpenItemsAsync`), `Interop` (if `GetMenuDefaultItem` isn't declared), a test with real files where an association exists.
- Risks: Windows' own limit on opening many files at once (the `MultipleInvokePromptMinimum` policy, 15 by default; confirm), which Explorer answers with a question or by not offering Open; `ShellContextMenu.Current` is the menu being tracked for message forwarding and must not be replaced by this call; a verb that needs the menu to have been shown; elevation (`runas` default verbs).
- Check by hand: 5 photos (one viewer?), 5 text files, 5 audio files (one player?), a mix, 20 files, files from search results in different folders, a `.lnk`, an `.exe`, a selection with a folder in it, Enter and double-click and Ctrl+O.

**I55: paste a picture or text as a file (about half a day). From Arke: `crates/app/src/explorer/paste_data.rs`.**
- Now: `MainViewModel.PasteAsync` returns at once when `Clipboard.ContainsFileDropList()` is false, and `CanPaste()` has the same test. So Ctrl+V, the toolbar's Paste and the palette's Paste do nothing for a screenshot or copied text, and the shell's own Paste in the folder background menu is probably greyed for them too (not checked; the app already routes that verb to `PasteAsync`).
- Do: with no files on the clipboard, take a picture (the registered "PNG" format when there is one, otherwise `CF_DIBV5` or `CF_DIB` through `Clipboard.GetImage`) or text (`CF_UNICODETEXT`), read on the UI thread once, encode and write on the pool: `Pasted 2026-12-11 153012.png` or `.txt` (UTF-8) in the folder shown, a free name from `FileOperations.UniqueName`. Undo with `UndoService.Push(new CreatedRecord([path], "Paste"))` (as Compress and Extract do in `MainViewModel`), `ShellNotify.Created`, then `tab.RenameWhenCreated(name)` so the rename box opens, as `NewTextFileAsync` does. `CanPaste` becomes true for them so the Paste buttons enable, and our own entry "Paste picture as file" or "Paste text as file" goes into the background menu's custom items.
- Decide with the user: the name pattern ("Pasted …", "Clipboard …", or "Screenshot …" for pictures), PNG only or also a copied file's own format, UTF-8 with or without a byte order mark, and a size cap for text (a clipboard holding 500 MB).
- Files: `MainViewModel.cs` (`PasteAsync`, `CanPaste`), a new `Services/PasteData.cs`, `MainWindow.xaml.cs` (background menu custom items), `MainWindow.Commands.cs` (palette), tests for the naming, the encoding and the undo.
- Risks: `CF_DIB` has no alpha (a copied transparent picture turns black or white; prefer "PNG" or `CF_DIBV5`); delayed-rendered clipboard formats can block the UI thread while the owner renders; a folder that needs elevation (a direct write fails with access denied: fall back to a temp file moved by the shell, or say so); the clipboard changing between the check and the read.
- Check by hand: a screenshot (Win+Shift+S), a browser's "Copy image", Paint's copy, a Snipping Tool copy, copied text with Cyrillic and emoji, a Word selection, Ctrl+Z, the rename box, a read-only folder, and Paste with files on the clipboard still working as before.

**I56: permanent delete on hard disks (about half a day, plus a measurement on E:). From Arke: `purge/walk.rs`.**
- Now: `FastDelete.Threads` is `Math.Clamp(Environment.ProcessorCount / 2, 2, 8)` (8 here) for every drive. `FastDelete.IsLocal` accepts only fixed or removable NTFS or ReFS drives with a letter, so network paths and mapped drives never reach it. I45 measured only on C: (an SSD): a `node_modules`-like tree of 8,400 files in 3,001 folders took 2.6 to 2.8 s on one thread and 0.64 to 0.68 s on eight. Nothing was measured on a hard disk. `DriveService.IsSsd(root)` (true, false, or null when the drive doesn't say) is already used by `FastCopy`.
- Corrected: "hard disks and the network one at a time" has no network part, because the network is never on this path (the shell deletes there). It's hard disks, and USB sticks, which are removable and often answer `IsSsd` with null.
- Do: measure a `node_modules`-like tree on E: with 1, 2 and 8 threads (and C: again so it doesn't regress), then pick. Arke's rule: on a disk with a seek penalty folders go one after another and only the files of a big folder are shared; on an SSD whole folders are emptied side by side. `Walk.Run` takes its thread count from the drives of the roots (the lowest wins when they differ; unknown counts as a hard disk), asked once per drive like `FastCopy`'s `Disks`. Only if the numbers show a useful middle, add threads while one removal doesn't get slower (Arke's pacing idea).
- Files: `Core/Shell/FastDelete.cs`, `DriveService.cs` if a helper is needed, `FastDeleteTests`.
- Risks: one thread may leave a hard disk's queue empty and be slower than eight (the measurement decides; if eight is as fast, drop the step); a USB stick whose controller likes parallel I/O.
- Check by hand: E: with the chosen count against 1 and 8, C: still 0.64 s, a USB stick, a big folder with one huge flat directory, and the status bar and taskbar progress.

**I57: background mode with EcoQoS (about a day with measuring). From Arke: `crates/app/src/resident.rs`.**
- Now: `Background.Trim` (`Services/Background.cs`), called once by `App.GoIdle` at application idle after the last window closes, does `GC.Collect(2, Aggressive, blocking, compacting)`, one LOH compaction and `Kernel32.EmptyWorkingSet`. Nothing runs when a window comes back, and no power or memory priority code exists (`SetProcessInformation` isn't declared in `Interop`). `IconCache` (an unbounded dictionary) and `ThumbnailService` (a 192 MB budget) keep their caches in background mode on purpose, so the next window is fast, and neither has a clear method.
- Do: on entering the background, `SetProcessInformation` with `ProcessPowerThrottling` (EcoQoS, execution speed) and `ProcessMemoryPriority` (very low); both undone before a window opens (in `HandleCommandLine`, so the folder link's 0.2 s doesn't pay for efficiency cores). Keep the GC; drop `EmptyWorkingSet` if the measurement agrees (Arke's argument: it only pages memory out and the next window pages it back). `Clear()` on `IconCache` and `ThumbnailService` only if it frees much and the next window doesn't slow down (Arke has a disk cache for thumbnails and we don't, so this is by measurement).
- Measure first and after: `installer/perf.ps1`'s background start (0.65 s to the first rows now, section 8), the working set and private bytes right after the last window closes, after 5 minutes and after an hour (by hand, `Get-Process`), CPU while idle. If there is no gain, leave `Trim` as it is.
- Files: `Services/Background.cs`, `App.xaml.cs` (`GoIdle`, `HandleCommandLine`), `Interop/NativeMethods.cs` (the structs), `IconCache.cs`, `ThumbnailService.cs`.
- Risks: EcoQoS slows whatever still runs (the pipe that answers a folder link, `QuickAccessSync`, the index client), and a copy or delete that runs with no window must never be throttled (the counter of I52); the memory priority only changes paging order.
- Check by hand: Win+E and a folder link from the background (timing against 0.2 s), the working set after an hour, Task Manager's efficiency mark, a copy running when the last window closes (full speed), and a window opening from the background.

**I58: holding a drag over a place opens it (2 to 3 days). From Arke: `crates/app/src/spring.rs`.**
- Now: only tabs: `OnTabStripDragOver` (`MainWindow.DragDrop.cs`) starts a 700 ms `DispatcherTimer` and then selects the tab. By reading, that timer isn't stopped when the pointer leaves the tab or the drag ends (no `DragLeave` stops it), so brushing past a tab switches to it 700 ms later (not tried). Folder rows in the list (`OnFileListDragOver`), sidebar rows (`OnSidebarDragOver`) and address bar segments (I50) take drops but never open on a hold, and the Back button has no drop handling (the window's `OnWindowDragOver` refuses).
- Do: one spring helper (the timer, the target it counts for, and a record of the start). After a pause (one constant, 700 ms like the tab) over a folder row: the tab goes into the folder; over a sidebar row: the node expands (decide: or opens); over Back: go back; tabs as now, with the stray timer fixed. Moving to another target or off cancels the countdown (a thin fill bar showing it is optional). The record: the tab's folder, the rows this drag expanded, the tab that was in front. If the drag ends without a drop (Esc, a place that takes nothing, the pointer leaving the window), put it all back; after a drop it stays. Drags from other apps count too.
- Files: `MainWindow.DragDrop.cs`, `MainWindow.xaml` (the Back button's `AllowDrop` and handlers), `SidebarViewModel` (expand and collapse), `TabViewModel` (navigate and return), a pure `SpringState` class with tests.
- Risks: navigating in the middle of a drag reloads the list the drag started in (the dragged rows vanish; `_internalDragPaths` stay valid because they are paths, but the drop session `_drop` is keyed by the old row and must end on navigate); history: a spring step mustn't leave history entries if it is undone (`NavMode.Replace`, or Back); a drag from another app has no end event, only the window's `DragLeave`, which also happens when it will come back; the address bar has no overflow chevron (loose end), so Arke's "…" level list doesn't exist here.
- Check by hand: a file onto a folder row, hold, drop inside; hold and Esc (back where it was, scroll and selection too); a sidebar row (expands, closes again on cancel); the Back button; brushing past a tab (no switch); a browser's download dragged in; between two panes and two windows.

**I59: verify after copy (2 to 3 days). From Arke: `crates/core/src/verify.rs`.**
- Now: nothing reads a copy back. `FileChecksum` (I39) hashes one file for the menu, `FastCopy` and the shell's copy only report success, and `TransferAsync` gets a `FileOpLog` whose `Copy` entries pair each source with its result path.
- Do: a setting "Verify copies" (off by default), and a check box in the copy progress window for one job. After `FileOperations.CopyAsync` (copies only: a move across volumes is the shell's copy then delete, and the delete can't wait for us), compare each logged source with its result: sizes first, then the bytes in 1 MB chunks, a direct compare, not hashes (each file is read once either way and no hash can miss a difference; Arke's reasoning). Trees are walked without following links. Esc cancels. Progress "Verifying 3.1 GB of 8 GB" in the job's progress window, the transfers list and the taskbar. A report window lists what failed (missing, wrong size, different bytes, unreadable) with Show in folder; nothing is deleted or redone automatically.
- Files: new `Core/Shell/CopyVerify.cs`, `MainViewModel.TransferAsync`, `Services/CopyWatch.cs`, `CopyProgressWindow`, `AppSettings` and the Settings window, tests with a copy changed on purpose (one byte flipped; a file missing; a size differing).
- Risks: a read right after the copy mostly comes from the file cache, not the disk, so a bad write isn't found; to read the disk, open the copy with `FILE_FLAG_NO_BUFFERING` (aligned buffers) and measure the cost, or say plainly that this checks what Windows will hand back; the time doubles, and on a hard disk reading source and copy together makes it seek, so read in turns; the job must stay "running" in the queue until the check ends, so the next job on the same disk waits (`TransferScheduler`); the shell's "keep both" results are in the log under their new name, so compare against the logged result, and items the log doesn't hold aren't checked.
- Check by hand: 2 GB to a USB stick with Verify on, a copy changed on purpose between copy and check, Esc part way, a network share, a copy with a conflict (keep both).

**I60: taking over File Explorer windows opened directly (about a week). From Arke: `platform/src/windows/takeover.rs` and `core/src/takeover.rs`.**
- Now: folder opens that go through the shell reach Explorer+ when "default file manager" is on: the `Directory` and `Drive` verbs and Win+E's `opennewwindow` (`Core/Integration/DefaultFileManager`). `Folder` is left alone on purpose (section 4), so Control Panel, the desktop's This PC and other virtual folders stay File Explorer's. A program that runs `explorer.exe /select,…` or starts it for a folder can still show a File Explorer window (the known limit in section 4). Nothing watches for new windows: `ShellWindowRegistration` only registers Explorer+'s own windows in the shell's window list, `Interop/ShellWindows.cs` declares `IShellWindows` without its events and has no `IShellBrowser` or `IFolderView2` reading, and no `SetWinEventHook` exists. Explorer+ never starts `explorer.exe` itself, so nothing has to be told apart from what we handed over.
- Do: a watcher on its own STA thread with a message loop (`Services/ExplorerTakeover.cs`): new `CabinetWClass` windows (the shell's list with its `WindowRegistered` event, or a `WINEVENT_OUTOFCONTEXT` hook on window creation), our own windows excluded; read the window's folder and selection through `IShellBrowser` and `IFolderView2`. A pure rule class in Core (`TakeoverRules`, tested like `ExplorerCommandLine`): take file-system folders (local, mapped, UNC) and the Recycle Bin; leave This PC, Home and Quick access (a window opened on purpose from the taskbar or Start, as section 4 says), Control Panel, Network, phones, zip and cab, search folders, libraries, windows opened with Shift held, windows of elevated processes. Taking means hiding the window, opening the folder with its selection through `HandleCommandLine`, and only then closing the Explorer window (`IWebBrowser2.Quit`). To avoid the flicker, Arke ends the short `explorer.exe <folder>` launcher before it hands the request to the shell, judging each process once by its image path and command line; build that second, after the first works.
- Decide with the user: on or off by default (it closes other programs' windows), and whether This PC and Home windows from the taskbar are really left alone.
- Files: new `Services/ExplorerTakeover.cs`, `Core/Navigation/TakeoverRules.cs` (reusing `ExplorerCommandLine`), `Interop/ShellWindows.cs` and `NativeMethods.cs`, `AppSettings` and the Settings window (a switch next to the default file manager), section 4's known limit, `TakeoverRulesTests`.
- Risks (the user's): a visible flash, and closing a window that was wanted. Also: a UNC folder of an unreachable server blocks the thread that reads it (take it without looking, or skip network); Windows 11 tabs share a window handle (an Arke observation, verify here), so a tab opened inside an Explorer window the user is working in must never be touched; ending launcher processes is intrusive, so every doubtful case leaves the window alone and there is one switch off; a loop with our own hand-offs.
- Check by hand: `explorer.exe /select,"file"`, `explorer.exe "C:\folder"`, a browser's "show in folder", VS Code and IntelliJ, Win+R, a desktop shortcut to a folder, Control Panel, a phone, a zip, Shift held, the taskbar's Explorer button, a UNC path, Explorer started elevated; no visible flash; and that quitting Explorer+ leaves File Explorer working normally.

**I61: the folder tree inside Details (about a week). From Arke: `crates/app/src/explorer/tree.rs` (off by default there).**
- Now: Details is a flat `ListView` with a `GridView` over `TabViewModel.Items`, one `ItemViewModel` per entry of the one folder shown, found by name in `_byName`; there is no expanded state and no chevron in the Name cell. Near relatives: the sidebar tree (`SidebarViewModel`), the flat view (`FlatView`, one `Section` per folder) and grouping. `ShellChangeWatcher.Watch` has a `recursive` flag, but `OnShellChange` and `AddOrUpdateAsync` only accept direct children of the folder shown.
- Do: a setting "Expand folders in the list" (off by default). In Details a folder's Name cell gets a chevron (click, or → on the row, expands; ← collapses or goes to the parent row); the contents list through `FolderLoader` with the tab's sort and hidden settings and appear indented below it. The list stays one flat, virtualized list, rows carrying a depth; sorting happens inside each level. Leaving the folder or Details forgets the expansions; filter and search show the plain list; F5 relists every expanded folder; live updates come from one recursive watch on the folder shown, routed to the node that owns the path. A change in the rows above the viewport mustn't move what the user is looking at (keep a scroll anchor).
- Files: `TabViewModel.cs` (the largest part: items keyed by relative path, watcher routing, sorting), `ItemViewModel.cs` (depth, expanded), `MainWindow.xaml` (the Name cell) and `MainWindow.Columns.cs`, `FileListView`, `ItemComparer`, keyboard handling in `MainWindow.xaml.cs`, the Settings window, a new `TreeViewTests`, perf rows in `installer/perf.ps1`.
- Risks: it touches the hottest code (rows, the cost of a keystroke, `Items.Update`), so section 8 has to be re-run; everything that assumes a row's name is inside the folder shown (rename, new item, paste target, undo, folder sizes, status bar counts, drag source) must use the row's full path; selecting a folder and a file inside it and deleting both (`FastDelete` sends nested selections to the shell); grouping and the tree don't mix (turn one off); the 100,000-item budget (cap the rows expansions add); UI Automation tree semantics for Narrator.
- Check by hand: expand and collapse with mouse and keys, rename, delete, copy and drag of nested rows, a sort change, F5, a file made inside an expanded folder from another app, a 100,000-file folder with expansions open, the dual pane, and a workspace or session restoring (decide whether expansions are saved).

**I62: search inside files (about a week; the user decides first whether it is wanted). From Arke: `crates/core/src/content.rs`.**
- Now: file contents are searched only through Windows Search. Enter in the search box builds Explorer's own search (`SearchLocation`, the search folder factory with the system query syntax), where words match names and, in folders the index covers, contents. Our instant search (`IndexService`, `Indexing`) knows names and paths only. On this machine the Windows Search service runs, but its index scope (read from `WorkingSetRules`, 11 Dec 2026) is `C:\Users` minus many excluded folders, the Start menu, Favorites and `E:\Video`. `E:\Programming`, D: and the other folders aren't indexed, so a content search there doesn't see inside files (Explorer's default for a place that isn't indexed is names only unless its "always search file names and contents" folder option is on; verify on this machine).
- What reading files ourselves would give: content search in any folder (a project on a drive the index doesn't cover, a share), no dependence on the state of the Windows Search service, results streaming in as found. What it costs: the files are read (a hard disk seeks, antivirus looks at each, no ranking, slow on big trees). Reader (Arke's notes, idea only): skip known binary extensions and files with a NUL in the first 8 KB; stream UTF-8 and UTF-16 with a byte order mark in 64 KB blocks, case-insensitive line match with a snippet of the first hit; Word, Excel and PowerPoint (Office Open XML: zip and XML, `System.IO.Compression`); PDF text is the heavy part (a library, or Windows' own filters through `IFilter` if one exists for the type here; check which types); size caps (20 MB for text, 50 MB for documents, a time limit per document); never open cloud placeholders (section 1); cancel checked per block; the thread runs at background I/O priority like `FolderSizeService`.
- Open question for the user: is this wanted at all? Options: (1) nothing; add the folders to Windows Search's index (Settings could open Indexing Options) and keep one engine; (2) own streaming search of text files only (a few days, no PDF or Office); (3) text, Office and PDF (the full week, plus a PDF dependency or `IFilter`). Without an answer the step stays unbuilt.
- Files if built: new `Core/Shell/ContentSearch.cs` (and `IFilter` interop in `Interop` for option 3), search routing in `TabViewModel` (a `content:` prefix in the box, like instant search's typed mode), `SearchLocation`, tests with temp files of each type.
- Risks: slow and intrusive on hard disks; encodings without a byte order mark (UTF-8 against an ANSI code page); memory with big files; no code from Arke (AGPL), only the documented formats.
- Check by hand: a code folder on E:, a docx, an xlsx, a pptx and a pdf, a 2 GB log (the cap), a OneDrive folder (nothing may download), Esc part way, a network share.

**I63: safe eject with the name of the program that holds the drive (1 to 2 days). From Arke: `platform/src/windows/eject.rs`.**
- Now: there is no eject code. "Eject" exists only as the shell's own verb in a drive's native menu. `Interop` and `Core` have no `CM_*` or SetupAPI calls. `IOCTL_STORAGE_GET_DEVICE_NUMBER` is used already (`DiskKeys`, `DriveService`), `DriveService.QueryDisk` knows the bus, and `FileLocks` (I16, Restart Manager) names the holders of the file paths it is given.
- Do: Eject for removable drives and disks on an external bus (a tile in This PC, the sidebar, the palette), and the shell's verb stays for optical drives (it opens the tray). Drive letter, then `IOCTL_STORAGE_GET_DEVICE_NUMBER`, then the disk device with the same number in SetupAPI, then its parent device node (`CM_Get_Parent`), then `CM_Request_Device_EjectW(devinst, &vetoType, vetoName, …)`. Success: "You can remove it" and a refresh. A veto: "E: can't be ejected: <name>" with Try again, Eject through Windows (the shell verb, as today) and Close; nothing is forced.
- Corrected: the veto name isn't always a program. By `PNP_VETO_TYPE` it is an application name for `PNP_VetoWindowsApp`, a service for `PNP_VetoWindowsService`, and for an open handle (`PNP_VetoOutstandingOpen`) it is likely the device or driver (confirm in a spike with a stick and an open file). When it names only a device, use `FileLocks.FindHolders` over files on the drive (a bounded walk of the root and its first levels; Restart Manager can't list everything open on a volume, so it finds some) and show what is found; say plainly when nothing is named.
- Files: new `Core/Shell/DriveEject.cs`, `Interop/` (cfgmgr32 and setupapi), `DriveService.cs` (ejectable or not), `MainViewModel.cs`, the This PC and sidebar menus, the palette, tests for the device lookup on this machine's drives (a veto needs a real stick by hand).
- Risks: SetupAPI matching on card readers with several slots and on spanned or virtual disks (don't offer Eject there); a fixed disk on an external bus (Explorer offers Eject for those too), but never the system drive or one that holds a page file or Explorer+'s own data; a copy running to the drive (the counter of I52); the request blocks, so it runs off the UI thread.
- Check by hand: an idle USB stick, one with a file open in Notepad, one with a terminal inside, one that Explorer+ shows in a tab, one with a copy running, an SD card reader, a USB hard disk, a mounted VHD, an optical drive.

**I64: open the folder in Claude Code (about half a day). The user's own idea.**
- Now: the Terminal toolbar button (`MainWindow.xaml`, `OnTerminalClick`), Ctrl+Shift+`, the palette's "Open terminal here" and "…as administrator" (only offered in a file-system folder), and the folder background menu's "Open in Terminal" (`CmdTerminal`, only in a file-system folder) all call `MainViewModel.OpenTerminalAsync`, which calls `ShellLauncher.OpenTerminalAsync(dir, TerminalKind.Default, …)`: Windows Terminal (`wt.exe -d "dir\."`) when `ShellLauncher.IsOnPath("wt.exe")` (it also looks in `%LocalAppData%\Microsoft\WindowsApps`), otherwise `powershell.exe -NoLogo`. In a virtual folder the toolbar button isn't disabled; it shows "A terminal can only be opened in a file-system folder." The address bar already runs any typed command in the current folder (`PathParser` gives `AddressKind.Command`, `ShellLauncher.RunAsync`, with `wt` special-cased), so typing `claude` there starts it in the folder as a plain console, but nobody can find that. Explorer+ removes the `CLAUDE_*` variables from its own environment at start (`InheritedEnvironment`, #26), so the claude it starts isn't taken for a child session. Here `claude.exe` is in the native installer's `.local\bin` folder under the profile (on the user PATH) and `wt.exe` is in WindowsApps.
- Do: a "Claude Code" button right after Terminal, "Open Claude Code here" in the palette, and an entry next to "Open in Terminal" in the folder background menu (the folder shown). A `ShellLauncher.OpenClaudeAsync(dir, owner)` next to `OpenTerminalAsync`: Windows Terminal when present, `wt.exe -d "dir\." <claude>`, otherwise `powershell.exe -NoLogo -NoExit -Command claude`. It finds claude itself: `claude.exe`, then `claude.cmd`, on a PATH read fresh from the registry (user and machine `Environment` keys) and not from the process, because an Explorer+ started at sign-in keeps the PATH from sign-in, so a claude installed later isn't found until the next sign-in. A found `.exe` is started by its full path; an npm `claude.cmd` goes through `cmd /c`, because PowerShell's default execution policy blocks `.ps1` (the user's npm folder has a `codex.ps1`).
- Not installed: the button is hidden (decide: hidden, or shown with a notice "Claude Code isn't installed"); the check is cached and redone when the window activates. Virtual folders: disabled (`IsEnabled` from a new `CanOpenTerminal` on `TabViewModel`; the Terminal button gets it too). App-made lists (search results, recent changes, flat view, tags): decide between the scope folder and disabled.
- Decide with the user: what the Windows Terminal tab does after `/exit` (closes with the program, or stays open as a shell through PowerShell and `-NoExit`), a shortcut (none proposed), and whether to offer `claude --continue` as a second entry.
- Files: `Core/Shell/ShellLauncher.cs`, `MainViewModel.cs`, `MainWindow.xaml` and `.xaml.cs`, `MainWindow.Commands.cs`, `TabViewModel.cs`, tests for finding the program, the command line quoting and the PATH read.
- Risks: quoting (`wt` splits on `;`; a path ending in a backslash needs the `\.` trick already used; spaces, `&` and Cyrillic in folder names); Windows Terminal's default profile may be a WSL one where `claude` isn't on PATH, hence the explicit shell and full path; Claude Code's first run asks to trust the folder (its own prompt); nothing about the folder or the user is sent anywhere.
- Check by hand: with and without Windows Terminal, claude removed from PATH (the button goes) and installed again without signing out, a folder with spaces, `&` and Cyrillic, a long path, a drive root, a network folder, the Recycle Bin and Home (disabled), search results, the dual pane (the active pane's folder).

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
  - Drops onto an address bar segment: a file from the list onto a parent segment (a move, Ctrl a copy, another drive a copy, Shift a move), onto its own folder's segment and onto the dragged folder's own segment (refused), the highlight in the dark and light theme, a right-drag (the shell's menu), Ctrl+Z after it, a drag from the other pane, from the Shelf and from another Explorer+ window, a file from File Explorer or the desktop onto its own folder's segment and onto a parent one, a browser download, the Recycle Bin and This PC segments, and a zip folder's segment [I50].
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
- **The address bar has no overflow chevron:** segments that don't fit are simply not shown (`BreadcrumbPanel` gives them no room), so they can't be clicked or dropped on. Explorer's "«" menu of hidden segments, with drops onto its entries, would be a step of its own [I50].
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
