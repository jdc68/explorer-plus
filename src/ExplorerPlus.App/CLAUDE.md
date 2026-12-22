# ExplorerPlus.App

## MainWindow, panes and lists

- `MainWindow` is split into partial files (`.DragDrop.cs`, `.Columns.cs`, `.Tabs.cs`, `.Commands.cs` for the command palette, Quick Look and batch rename, `.Panes.cs` for dual pane and the transfers button, `.Checksum.cs` for SHA-256, `.InUse.cs` for files in use and the permanent-delete prompt, `.Perf.cs` for `PerfProbe`).
- Dual pane: a tab can be split, and its right pane is `TabViewModel.Partner`. `MainViewModel.CurrentTab` is the tab-strip tab, `SelectedTab` is the active pane's view (what commands act on), `RightTab` / `IsRightActive` / `OtherPane` describe the split.
- In `MainWindow`, `FileList` is the active pane's list; each `FilePane` has its own list (`Views/FileListView`, a `ListView` whose UI Automation peer exposes only the realized rows), `GridView` (the `DetailsGridView` resource is `x:Shared="False"`), column cache and layout state, and a tab's own events (selection after a load, rename after New) go to the pane that shows it.
- The Fluent theme has no GridView styles: a `ListView` with a `GridView` needs `FileListStyle` and `FileRowBaseStyle` from `Themes/FileList.xaml`, or it prints each item's `ToString()`.
- Rows are rebuilt on every filter keystroke and folder load, and WPF gives every element a UI Automation peer, so item templates carry nothing hidden: the rename box, item check box, star and Quick Access mark are `ContentControl` hosts (`RenameHost`, `CheckBoxHost`, `StarHost`, `QuickAccessHost` in `MainWindow.xaml`) whose trigger builds them only while they show; a `ContentPresenter` can't be used for that (its `DataContext` is its own content, and inside a cell template it nests itself).
- Names in the item templates are `NameBlock`s bound through `FileName`, not `Text`: it marks the letters the filter or search matched (`TabViewModel.Highlight`).
- The lists keep `VirtualizingPanel.CacheLength="0"` (a cache rebuilds extra pages of rows after every reset).
- The tab strip is in the title bar (`WindowChrome`); clickable elements there need `WindowChrome.IsHitTestVisibleInChrome`.
- A `TabViewModel` has no window ties, so tab drag moves the object between windows (`MainViewModel.DetachTab` / `AttachTab`).

## App startup and Windows integration

- The entry point is `Program.Main` (`App.xaml` is built as a Page, so WPF generates no `Main`). It takes the single-instance mutex first: a second launch sends its arguments NUL-separated over a named pipe and exits before WPF, `App.xaml` or the theme load, which keeps folder links and "Show in folder" at about 0.2 s when Explorer+ is running. `--background` (no window; the sign-in entry and the MSI use it) exits at once if Explorer+ already runs, and `--quit` asks the running instance to exit and waits for it.
- `App.OnStartup` then handles `--register-default` / `--unregister-default` / `--uninstall` (switch the default file manager, `Core/Integration/DefaultFileManager`, and exit; `--uninstall`, run by the MSI, also removes the sign-in entry and, with a UAC prompt, the index service), sets the AppUserModelID shared with the Start menu shortcut and the jump list (`JumpLists.AppId`), and sets error mode (no "no disk in drive" dialogs), loads `AppSettings` (`%AppData%\ExplorerPlus\settings.json`, or the profile folder), and parses an `explorer.exe`-compatible command line (`ExplorerCommandLine`: `/select,`, `/e,`, `/n`, `/root,`, `shell:`, CLSIDs).
- Unhandled UI exceptions are appended to `errors.log` in the data folder and shown as a notice instead of crashing.
- The last window to close saves the session tabs and flushes the OLE clipboard so copied files stay pasteable; then, unless background mode is off or More ▸ Exit was used (`App.ExitAll`, which first waits for running file operations in `QuitWaitWindow`), the process stays alive with no window (`App.GoIdle`, `Services/Background`). So `App.MainWindows` can be empty while the app runs, and services must not assume a window exists.
