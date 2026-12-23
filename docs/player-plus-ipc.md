# Player+ and Explorer+: the pipe contract, version 1

Two named pipes in the user's session, one per app. Each message is one line of UTF-8 JSON ending in `\n`, one message per connection, up to 64 MB. Both pipes accept only the same user. The same text is kept in both repositories (`docs/ipc.md` in Player+, `docs/player-plus-ipc.md` in Explorer+): change them together.

| Pipe | Listens | Direction |
|---|---|---|
| `\\.\pipe\PlayerPlus.<session>[.<profile>]` | Player+ | both ways, answers when asked |
| `\\.\pipe\ExplorerPlus.<session>[.<profile>]` | Explorer+ | in only |

`<session>` is the Windows session id. `<profile>` is there for a separate instance: Explorer+ with `EXPLORERPLUS_PROFILE=x` talks to Player+ with `PLAYERPLUS_PROFILE=x`, and starts it that way.

Every message has `"v": 1` and `"cmd"`. A message with another version, or one that can't be read, is dropped. Unknown fields are ignored, so new optional fields don't raise the version. Paths are absolute.

## Explorer+ to Player+

With `"reply": true` Player+ answers with one line, `{"v":1,"ok":true}` or `{"v":1,"ok":false}`. A Player+ older than this contract has a one-way pipe: opening it for reading and writing is refused, and Explorer+ then opens the file the ordinary way.

Common fields: `from` is the pipe to send messages back to (it must start with `ExplorerPlus.`).

### `open`
What `PlayerPlus.exe` sends: `cwd`, `args` (files, a folder, flags such as `--subfolders`), `t` (the client's start time). Explorer+ uses it by running `PlayerPlus.exe`.

### `open-list`
Opens a file with the list it was seen in.

| Field | |
|---|---|
| `files` | the media files in the order on screen |
| `current` | the file to open; the first one without it |
| `selected` | selected files, when there are several |
| `title` | the name of the view: a folder, a search, a tag |
| `slideshow` | `true` starts the slideshow |
| `sync` | `true` asks for `select-sync` |

`ok` is `false` when the list holds nothing Player+ plays. The list stays in the order it came in: a file that is deleted leaves it, one that comes back takes its old place, new files don't join.

### `preview`
Quick Look: Player+ without its buttons, above other windows, not taking the focus. The fields are those of `open-list`, plus `bounds`, `[x, y, width, height]` in pixels. Without `files` it moves to `current` inside the list it already has.

`ok` is `false` when the player's window is open for something else (one in use isn't taken away) or there is no list to move in. Explorer+ then shows its own Quick Look.

### `preview-close`
Closes the preview. The answer comes once the file is free to be deleted or renamed.

## Player+ to Explorer+

No answers. When Explorer+ isn't running, the message is lost.

### `select-sync`
`path`: the file Player+ moved to by itself. Sent for a list with `sync`, and always from a preview. A move Explorer+ asked for isn't sent back.

### `preview-closed`
The user closed the preview in Player+ (Space, Esc or the cross).

### `deleted`
`items`: an array of `{"path": ..., "bin": ...}`, files Player+ sent to the Recycle Bin. `bin` is the `$R…` file there. Explorer+ adds it to its undo history. It goes to the `from` of the last list, or to the Explorer+ of the same profile.

## Example

```json
{"v":1,"cmd":"open-list","from":"ExplorerPlus.1","reply":true,"files":["D:\\Clips\\b.mp4","D:\\Clips\\a.mp4"],"current":"D:\\Clips\\a.mp4","title":"Clips","sync":true}
{"v":1,"ok":true}
```
