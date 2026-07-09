# GoClaude IPC Contract (C# <-> WebView2/React)

This is the frozen contract both the backend (C#/app) and frontend (React/webui)
subagents build against. Do not change message shapes without updating this file
and notifying the other side.

Transport: JSON strings over `window.chrome.webview.postMessage(obj)` (JS -> C#,
arrives as `CoreWebView2.WebMessageReceived`, read via `args.WebMessageAsJson`
then `JsonSerializer.Deserialize`) and `webView.CoreWebView2.PostWebMessageAsJson(json)`
(C# -> JS, arrives via `window.chrome.webview.addEventListener('message', e => ...)`,
`e.data` already parsed).

## Envelope (every message, both directions)

```json
{
  "type": "string -- message type, see registry below",
  "id": "string -- client-generated correlation id (uuid), required on requests, echoed back on responses",
  "payload": { }
}
```

Use `id` correlation for request/response pairs (e.g. `addProject` -> `addProjectResult`).
Fire-and-forget events (like `ptyOutput`) set `id` to the originating session id.

## 1. Session lifecycle

**createSession** (JS -> C#) - open a new PTY tab for a project
```json
{ "type": "createSession", "id": "req-1", "payload": { "projectId": "a1b2c3", "cols": 120, "rows": 30 } }
```

**sessionCreated** (C# -> JS) - response
```json
{ "type": "sessionCreated", "id": "req-1", "payload": { "sessionId": "sess-789", "projectId": "a1b2c3" } }
```

**sessionCreateFailed** (C# -> JS)
```json
{ "type": "sessionCreateFailed", "id": "req-1", "payload": { "projectId": "a1b2c3", "error": "Directory not found: D:\\foo" } }
```

**ptyInput** (JS -> C#) - keystrokes/paste from xterm.js `onData`
```json
{ "type": "ptyInput", "id": "sess-789", "payload": { "sessionId": "sess-789", "data": "ls -la\r" } }
```
`data` is a UTF-8 string; escape sequences like arrow keys pass through as-is.

**ptyOutput** (C# -> JS) - raw terminal output, pushed continuously
```json
{ "type": "ptyOutput", "id": "sess-789", "payload": { "sessionId": "sess-789", "data": "some ANSI-colored text" } }
```
High frequency - no id correlation/ack needed; push-only. Backend batches small
writes with a short debounce (~8ms or >4KB) to avoid one-postMessage-per-byte overhead.

**resize** (JS -> C#)
```json
{ "type": "resize", "id": "sess-789", "payload": { "sessionId": "sess-789", "cols": 140, "rows": 40 } }
```
No response needed.

**sessionExit** (C# -> JS) - child process exited or PTY closed
```json
{ "type": "sessionExit", "id": "sess-789", "payload": { "sessionId": "sess-789", "exitCode": 0 } }
```

**closeSession** (JS -> C#) - user closed a tab; kill the PTY/process
```json
{ "type": "closeSession", "id": "req-5", "payload": { "sessionId": "sess-789" } }
```

## 2. Project registry

**listProjects** (JS -> C#)
```json
{ "type": "listProjects", "id": "req-2", "payload": {} }
```

**projectsList** (C# -> JS) - response, also broadcast unsolicited after any add/remove
```json
{ "type": "projectsList", "id": "req-2", "payload": { "projects": [
    { "id": "a1b2c3", "path": "D:\\Code\\myproj", "displayName": "myproj" }
] } }
```

**pickFolder** (JS -> C#) - user clicked "+ Add Project"; open native folder-picker dialog
```json
{ "type": "pickFolder", "id": "req-3", "payload": {} }
```

**folderPicked** (C# -> JS) - response after dialog closes
```json
{ "type": "folderPicked", "id": "req-3", "payload": { "path": "D:\\Code\\newproj" } }
```
If user cancels: `payload.path` is `null` - frontend treats null as cancel, does not proceed to `addProject`.

**addProject** (JS -> C#) - persist a project after folder pick
```json
{ "type": "addProject", "id": "req-4", "payload": { "path": "D:\\Code\\newproj", "displayName": "newproj" } }
```

**addProjectResult** (C# -> JS)
```json
{ "type": "addProjectResult", "id": "req-4", "payload": { "success": true, "project": { "id": "a1b2c3", "path": "D:\\Code\\newproj", "displayName": "newproj" } } }
```

**removeProject** (JS -> C#)
```json
{ "type": "removeProject", "id": "req-6", "payload": { "projectId": "a1b2c3" } }
```

**removeProjectResult** (C# -> JS)
```json
{ "type": "removeProjectResult", "id": "req-6", "payload": { "success": true, "projectId": "a1b2c3" } }
```

## 3. Tray-driven actions (C# -> JS, unsolicited)

When the user picks a project from the tray context menu, C# restores/focuses
the main window and tells React to open (or focus, if already open) that tab:

**trayOpenProject** (C# -> JS, unsolicited)
```json
{ "type": "trayOpenProject", "id": "", "payload": { "projectId": "a1b2c3" } }
```
Frontend reacts the same as clicking that project in-app: if a tab for it is
already open, focus it; else send `createSession`.

## 4. Usage viewer

**openUsage** (JS -> C#) - optional in-window button; primary path is the tray
menu item handled entirely in C# (no IPC needed there).
```json
{ "type": "openUsage", "id": "req-7", "payload": {} }
```
C# calls `ClaudeDesktopLauncher.Launch()` and returns:
```json
{ "type": "openUsageResult", "id": "req-7", "payload": { "success": true } }
```

## 5. Message type registry

| type | direction | purpose |
|---|---|---|
| createSession | JS to C# | open PTY for a project |
| sessionCreated | C# to JS | ack + sessionId |
| sessionCreateFailed | C# to JS | error ack |
| ptyInput | JS to C# | keystrokes to PTY |
| ptyOutput | C# to JS | PTY bytes to render |
| resize | JS to C# | terminal dimensions changed |
| sessionExit | C# to JS | child process ended |
| closeSession | JS to C# | user closed tab |
| listProjects | JS to C# | request project list |
| projectsList | C# to JS | project list (response + broadcast) |
| pickFolder | JS to C# | open native folder dialog |
| folderPicked | C# to JS | dialog result |
| addProject | JS to C# | persist new project |
| addProjectResult | C# to JS | ack |
| removeProject | JS to C# | delete project |
| removeProjectResult | C# to JS | ack |
| trayOpenProject | C# to JS | tray menu click routed to UI |
| openUsage | JS to C# | launch Claude desktop app |
| openUsageResult | C# to JS | ack |

## 6. Child process invocation (context for backend, informs session semantics)

`createSession` spawns `cmd.exe` bare in the project's working directory via a
vendored ConPTY pseudo-console, then writes `"claude agents --cwd \"<projectPath>\"\r\n"`
as synthesized input immediately after spawn (mirrors what the user types by
hand today; no alias-resolution logic needed on the C# side). `--cwd` scopes
`claude agents`' dashboard to this project's own sessions - without it, the
dashboard shows every background session across every project globally (its
own documented default, not something GoClaude controls any other way).
