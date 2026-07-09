# GoClaude - Post-verification Improvements

The bugfix loop reached a clean pass (see bugs.md). These are convenience
improvements identified while testing, not required by the original spec but
worth adding based on what real usage exposed. Implemented without asking,
per instruction, then re-run through the test/bugfix loop.

## 1. "연결 중..." (connecting) indicator while a session is starting

**Why**: Live testing showed it genuinely takes ~6-7 real seconds between
clicking a project and `claude agents` finishing its own startup/render inside
the new terminal. During that window the UI currently shows a blank terminal
pane with no feedback, which reads as "did my click even register?" - a
project click already goes through: `createSession` request -> ConPTY spawns
`cmd.exe` -> shell boots -> `claude agents` starts -> Claude Code's own TUI
finishes rendering. That's several real-world seconds of true nothing-happening
before pixels show up.

**Fix**: Track a `connecting` state per tab. `Terminal.jsx` shows a small
centered "연결 중..." overlay until the first `ptyOutput` chunk for that
session arrives, then never shows it again for that tab.

## 2. Restart button after a session exits

**Why**: `sessionExit` already prints `[session exited with code N]` inline
(e.g. if the user types `exit` in the shell, or `claude agents` crashes), but
the only way to get a fresh session for that project was to close the tab and
click the project again from the sidebar. Since the tab is deliberately left
open (existing design decision, see bugs.md BUG note on sessionExit UX), add
a one-click way to actually use that open tab again instead of it just being
a dead scrollback buffer.

**Fix**: On `sessionExit`, `Terminal.jsx` shows a small "다시 시작" button
inline after the exit message; clicking it sends a fresh `createSession` for
the same project and rebinds this tab to the new `sessionId`.

## 3. Remember window size/position across restarts

**Why**: This is a tray app meant to be opened/closed/reopened constantly
throughout a workday (that's the entire premise - quick access to project
terminals). Resetting to a default size/position every single launch is
friction that compounds with how often the window gets shown/hidden.

**Fix**: `app/Projects/` gets a tiny sibling `WindowState.json` (via a new
`WindowStateStore.cs`, same atomic-save pattern as `ProjectStore`) saving
`Left/Top/Width/Height` on move/resize (debounced) and on graceful exit;
`MainWindow` restores it on startup if present and the saved rectangle still
fits on a currently-connected monitor (falls back to default centering
otherwise, so a saved position from a since-unplugged second monitor can't
strand the window off-screen).
