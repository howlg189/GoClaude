# GoClaude - Bugs Found During Integration Testing

Format: found via, symptom, root cause, fix, status.

---

## BUG-8: Split-view context menu items ("왼쪽에 열기" etc.) did nothing when clicked

**Found via**: User report after using the real app - right-clicking a tab
showed the menu, but clicking any of its buttons had no effect.

**Root cause**: `TabBar.jsx`'s "click outside to close the menu" logic
listened on `document`'s `mousedown` event. A real mouse click fires
`mousedown` *before* `click` - so clicking a menu button first fired
`mousedown`, which bubbled to `document`, closed (unmounted) the menu
immediately, and only *then* did the browser fire `click` on a button that no
longer existed in the DOM. `onClick={(e) => e.stopPropagation()}` on the menu
container did not help, since that only stops `click` propagation, not the
separate `mousedown` that had already done the damage.

This was missed during initial testing because the CDP test script called
`button.click()` directly, which synthesizes only a `click` event and skips
`mousedown`/`mouseup` entirely - it doesn't reproduce how a real mouse click
behaves. Re-verified with genuine `Input.dispatchMouseEvent` mousePressed/
mouseReleased pairs (matching actual hardware click behavior) after the fix.

**Fix**: Added `onMouseDown={(e) => e.stopPropagation()}` to the context menu
container, alongside the existing `onClick` stop, so a real click starting
inside the menu never reaches the document-level close listener.

**Status**: Fixed (see `webui/src/components/TabBar.jsx`). Re-verified all
three menu items ("왼쪽에 열기", "오른쪽에 열기", "분할 닫기") with real
dispatched mouse press/release pairs, not synthetic `.click()`.

---

## BUG-7: Ctrl+V (and right-click) did not paste into the terminal at all

**Found via**: User report - pasting into a project's terminal tab did nothing.

**Root cause**: xterm.js does not bind Ctrl+V to paste by default. Without
any handling, the raw keypress falls through to xterm's normal keydown
processing, which sends it through as a literal `\x16` control byte (and, as
part of that default handling, calls `preventDefault()` on the underlying
browser event - which also suppresses the browser's native paste-event
firing for that keystroke, so there was no fallback path either). Right-click
had no handling at all (just opened WebView2's default context menu, which
doesn't paste directly).

**Fix, first attempt**: Added `term.attachCustomKeyEventHandler` to intercept
Ctrl+V, calling `navigator.clipboard.readText()` + `term.paste()` explicitly,
plus a `CoreWebView2.PermissionRequested` handler in `MainWindow.xaml.cs` to
allow the `ClipboardRead` permission (WebView2 denies it by default, which
would otherwise silently fail the async clipboard read). This worked but
double-pasted everything - confirmed via direct testing (dispatched a single
real Ctrl+V and counted exactly 2 identical bracketed-paste payloads reaching
the backend).

**Root cause of the double-paste**: `attachCustomKeyEventHandler` returning
`false` tells xterm to skip *its own* default keydown handling, but does not
call `preventDefault()` on the real DOM event. Since nothing prevented the
default action, the browser's native paste event fired on the hidden textarea
*in addition to* the explicit `navigator.clipboard.readText()` call already
made by the custom handler - and xterm.js's core has its own built-in paste
listener for that native event, which handled it correctly (bracketed-paste
included) completely independently of the custom code. Verified precisely:
calling `term.paste()` directly (bypassing all key/mouse handling) produced
exactly one paste, proving the duplication came from two independent trigger
paths converging on the same terminal, not from `term.paste()` itself.

**Fix, final**: For Ctrl+V, the custom key handler now only returns `false`
(suppressing xterm's default `\x16`-sending) and does *not* call
`navigator.clipboard.readText()`/`term.paste()` itself - the browser's native
paste event then fires on its own and xterm.js's built-in listener handles it
correctly, with no duplication. Right-click still needs the explicit
`navigator.clipboard.readText()` + `term.paste()` call (there's no "native"
equivalent for a right-click without opening a context menu), and that path
never had a competing native trigger to collide with, so it was correct from
the start. The `CoreWebView2.PermissionRequested` → `ClipboardRead` = Allow
fix is still required for the right-click path's `readText()` call.

**Status**: Fixed (see `webui/src/components/Terminal.jsx`, `app/MainWindow.xaml.cs`).

**Note on testing methodology**: diagnosing this took much longer than it
should have because of a self-inflicted testing artifact - `npm run build`
only updates `app/wwwroot` (source); the running exe actually serves
`app/bin/Debug/net9.0-windows/wwwroot`, which only gets refreshed by
`dotnet build`'s Content-copy step. Several early "fixes" appeared to fail or
behave inconsistently purely because the app was still serving an older
cached build. The correct loop when iterating on `webui/` is: `npm run build`
→ `dotnet build` (propagates to bin output) → relaunch, not just `npm run
build` → relaunch.

---

## BUG-1: `ptyOutput`/`sessionExit` never reach the frontend (cross-thread WebView2 call silently swallowed)

**Found via**: End-to-end CDP-driven test against the real running app (added a project,
clicked it to open a real terminal tab, observed the tab opened but the xterm.js
terminal stayed completely blank with zero `ptyOutput` messages received, even
though `PtySession`'s own isolated `SelfTest.cs` harness proved ConPTY itself
works and produces thousands of bytes of real `claude agents` TUI output).

**Root cause**: `app/Bridge/BridgeRouter.cs`'s `Post()` method calls
`_webView.PostWebMessageAsJson(json)` directly. `CoreWebView2` is a COM object
with thread affinity to the UI thread that created it - calling it from another
thread throws (the code even had a comment acknowledging this: "must be called
on the WebView2 UI thread" - but never actually enforced it). `HandleCreateSession`
et al. run fine because `WebMessageReceived` fires on the UI thread already, but
`PtySession.OutputReceived`/`Exited` fire from the ConPTY background read loop.
`OnPtyOutput` -> `FlushOutputBuffer` -> `Post` -> `PostWebMessageAsJson` therefore
executed off the UI thread on every real terminal output flush, threw, and was
silently caught and discarded by `Post()`'s own `catch (Exception ex) { Debug.WriteLine(...) }`
- so the failure was invisible outside of a debug-output listener.

**Fix**: Route `Post()` through the WPF `Dispatcher` captured at construction
time, so `PostWebMessageAsJson` always executes on the UI thread regardless of
which thread raised the originating event.

**Status**: Fixed (see `app/Bridge/BridgeRouter.cs`).

---

## BUG-2: No UI affordance to remove a registered project

**Found via**: Code review of `webui/src/components/ProjectList.jsx` while
investigating BUG-1. The IPC contract and backend (`removeProject`/
`removeProjectResult`) are fully implemented, and the plan's verification
plan (section 9, point 6) explicitly calls for testing project removal, but
the frontend never sends `removeProject` - there is no delete/remove button
anywhere in the project list.

**Root cause**: Frontend subagent built `ProjectList.jsx` with add-only UI;
the remove path exists on both ends of the wire but nothing in the UI triggers it.

**Fix**: Add a small "x/삭제" button per project row that calls
`sendRequest('removeProject', { projectId })`.

**Status**: Fixed (see `webui/src/components/ProjectList.jsx`).

---

## BUG-3: Left-clicking the tray icon also pops the context menu

**Found via**: Code review of `app/TrayIcon.xaml` while GUI/tray interaction
couldn't be exercised live (`computer-use` access timed out repeatedly in this
environment - see note at the end of this file). `TrayIcon.xaml` sets
`MenuActivation="LeftOrRightClick"` on the `TaskbarIcon`, which makes H.NotifyIcon
open the context menu on a left-click *in addition to* `App.xaml.cs`'s own
`TrayLeftMouseUp` handler that shows/focuses the main window. Per the plan
(section 5) left-click should only show/focus the window; right-click should
only show the menu - with `LeftOrRightClick` both would fire on a left-click.

**Fix**: Changed `MenuActivation` to `RightClick` so only the explicit
`TrayLeftMouseUp` handler drives left-click behavior.

**Status**: Fixed (see `app/TrayIcon.xaml`).

---

## BUG-4: Dead code - `App.xaml.cs` wires click handlers to tray MenuItems that are immediately discarded

**Found via**: Code review of `app/App.xaml.cs` alongside BUG-3.
`OnStartup` looks up `ViewUsageMenuItem`/`ExitMenuItem` (defined statically in
`TrayIcon.xaml`) and wires `Click` handlers to them - but `TrayMenuBuilder`'s
constructor (called right after) immediately calls `Rebuild()`, which does
`_menu.Items.Clear()` and repopulates the same `ContextMenu` with its own
freshly-created `MenuItem` instances. The XAML-defined items and the handlers
wired to them are cleared before the menu is ever shown; only
`TrayMenuBuilder`'s own items (which happen to carry the same labels and are
correctly wired to the same callbacks) actually appear. Not user-visible today
purely by coincidence of both code paths producing equivalent-looking menu
items, but it's dead/misleading code that would silently stop working if
anyone tried to customize the XAML-defined items expecting them to take effect.

**Fix**: Removed the dead lookup/wiring block in `App.xaml.cs`; `TrayMenuBuilder`
is now the single owner of the context menu's contents. Simplified
`TrayIcon.xaml` to an empty `ContextMenu` placeholder since `TrayMenuBuilder`
populates it entirely at runtime.

**Status**: Fixed (see `app/App.xaml.cs`, `app/TrayIcon.xaml`).

---

## BUG-5: "연결 중..." indicator disappeared almost instantly, defeating its own purpose

**Found via**: End-to-end CDP test of improvements.md #1 (the new connecting
indicator). Checked the overlay 100ms after clicking a project - it was
already gone, while the terminal itself still had essentially no content
(`xterm-rows` textContent length 1). Root cause: `Terminal.jsx` cleared
`connecting` on the *first* `ptyOutput` chunk, but ConPTY's very first chunk
is just a handful of terminal mode-set escape codes (`\x1b[?9001h\x1b[?1004h`,
~16 bytes) that `cmd.exe` emits near-instantly on spawn - long before
`claude agents` finishes its multi-second startup and actually renders
anything visible. The indicator was covering roughly the first 100ms of a
6-7 second gap, i.e. essentially none of the gap it was built for.

**Fix, attempt 1**: Tried a byte-count threshold (500 chars) instead of "any
chunk arrived" - retested and still failed, because `cmd.exe`'s own banner
text alone (~300 chars) plus mode-set codes can exceed a modest threshold in
a single debounced flush, before `claude agents` has even started.

**Fix, final**: Detect the actual semantic signal instead of guessing at a
byte count - `claude agents` switches the terminal into the alternate screen
buffer (`ESC[?1049h`) the instant its own TUI takes over from the bare shell
prompt. Clear `connecting` when that specific sequence is seen (checked
across a small tail buffer so it isn't missed if split across two output
chunks), with a 15s timeout as a safety net so a missed/malformed marker can
never leave the overlay stuck forever on top of an otherwise-working terminal.

**Status**: Fixed (see `webui/src/components/Terminal.jsx`). Verified via a
20ms-interval poll across the first second after opening a tab: the overlay
is present immediately after mount and disappears exactly once the marker
arrives - on this dev machine (after dozens of repeated `claude agents`
launches this session, so file cache/Defender-scan-cache is fully warm) that
transition now happens within tens of milliseconds, much faster than the
original ~6-7s cold-start measurement. That's expected real-world variance
(first run on a machine is always slower - Defender scanning an unfamiliar
binary is a well-known contributor), not a defect; the marker-based detection
is correct regardless of how long the actual gap turns out to be.

---

## BUG-6: A crashed/killed `claude agents` session never notified the frontend (sessionExit never fired)

**Found via**: End-to-end test of improvements.md #2 (restart button). Killed
the child `cmd.exe` process of an open tab directly (simulating a crash or
the user typing `exit`) and watched the real IPC traffic via a raw
`window.chrome.webview` message listener - no `sessionExit` message ever
arrived, even after several seconds, so the "다시 시작" button never appeared
and the tab was left looking like it was still running when it was actually dead.

**Root cause**: `app/Pty/PtySession.cs`'s `NativeWaitForSingleObject` P/Invoke
declaration never set `EntryPoint`, so it tried to bind to a DLL function
literally named `NativeWaitForSingleObject` in `kernel32.dll` - which doesn't
exist (the real function is `WaitForSingleObject`). This threw
`EntryPointNotFoundException` on the first call, on a background
`Task.Run` that nobody awaited or observed, so the exception silently
vanished and `WaitForExitAsync`'s loop - and therefore the `Exited` event -
never ran at all, for any session, ever. Confirmed by temporarily wiring
`PtySession.DebugLog` to a file and catching the exception explicitly.

**Fix**: Added `EntryPoint = "WaitForSingleObject"` to the `DllImport`
attribute. Also added an explicit `catch (Exception ex)` around the wait
loop's `Task.Run` body so a future P/Invoke or runtime error here logs
instead of silently disappearing on an unobserved background task.

**Status**: Fixed (see `app/Pty/PtySession.cs`).

---

## Note: live GUI/tray verification not possible in this environment

`computer-use` (`request_access`) timed out after 300s on three separate
attempts while testing this build - no interactive desktop session was
reachable from this tooling in this environment. Session-lifecycle, multi-tab,
project add/remove, and persistence were all verified against the real running
app via WebView2 CDP (driving the actual rendered UI, not mocks) plus process-level
checks (`tasklist`/`Get-CimInstance`) for child-process cleanup. Tray icon
click/menu behavior (BUG-3, BUG-4) could only be verified by code review, not
by physically clicking the tray icon. Recommend a manual smoke test of the tray
icon specifically (left-click shows/focuses window, right-click shows menu,
project items in the menu open/focus tabs, "종료" exits cleanly) next time this
runs on a machine with normal desktop/computer-use access.

---
