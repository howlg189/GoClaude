// Terminal.jsx
//
// One instance per open tab/session. Wraps @xterm/xterm + @xterm/addon-fit.
// Wires terminal input -> ptyInput IPC message, and ptyOutput IPC events
// (filtered by sessionId) -> terminal.write(). Stays mounted-but-hidden
// (display:none) when its tab is inactive so background sessions keep
// buffering output - see App.jsx / TabBar.jsx.

import { useEffect, useRef, useState } from 'react';
import { Terminal as XTerm } from '@xterm/xterm';
import { FitAddon } from '@xterm/addon-fit';
import { Unicode11Addon } from '@xterm/addon-unicode11';
import '@xterm/xterm/css/xterm.css';
import { subscribe, sendPtyInput, sendResize, sendRequest } from '../bridge/hostBridge';

// splitSide: null (full-width single view) | 'left' | 'right' (half-width
// split-view pane, see App.jsx/TabBar.jsx). Only affects positioning - the
// mounted-but-hidden buffering behavior described above is unaffected.
export default function Terminal({ sessionId, projectId, active, splitSide = null, onSessionReplaced }) {
  const containerRef = useRef(null);
  const xtermRef = useRef(null);
  const fitAddonRef = useRef(null);
  // Last (cols,rows) actually sent to the PTY. Guards against re-signaling the
  // TUI a resize it already has - a redundant resize forces claude agents to
  // repaint at a "new" width, and during scroll the scrollbar showing/hiding
  // flips the fitted width by ~1 column repeatedly, so without this guard the
  // TUI thrashes and reflows visibly (see improvements.md - resize debounce).
  const lastSizeRef = useRef({ cols: 0, rows: 0 });
  // "연결 중..." until the first ptyOutput for this session arrives - real
  // claude agents startup takes several real seconds, see improvements.md #1.
  const [connecting, setConnecting] = useState(true);
  const [exited, setExited] = useState(false);
  const [restarting, setRestarting] = useState(false);

  // Set up xterm.js once per sessionId (mount).
  useEffect(() => {
    if (!containerRef.current) return;

    const term = new XTerm({
      // No convertEol: claude agents runs as a full-screen alternate-buffer TUI
      // that positions the cursor with absolute addressing. convertEol (LF->CRLF
      // on write) is a line-oriented-output convenience that only risks spurious
      // column resets under a cursor-addressed TUI - our own \r\n writes below
      // are already explicit.
      cursorBlink: true,
      fontFamily: '"Cascadia Mono", "Consolas", "Courier New", monospace',
      fontSize: 14,
      // Width table must match the TUI's own string-width math. xterm's default
      // (Unicode 6) counts many emoji / ambiguous-width glyphs as 1 cell while
      // claude agents counts them as 2, so wrap points and cursor moves drift by
      // a cell per such glyph and the redraw garbles (tables, ✅/❌, box-drawing).
      // The unicode11 provider aligns xterm with the TUI - registered below.
      allowProposedApi: true,
      theme: {
        background: '#1e1e1e',
        foreground: '#d4d4d4',
        cursor: '#d4d4d4',
      },
    });
    const fitAddon = new FitAddon();
    term.loadAddon(fitAddon);
    term.loadAddon(new Unicode11Addon());
    term.unicode.activeVersion = '11';
    term.open(containerRef.current);

    xtermRef.current = term;
    fitAddonRef.current = fitAddon;

    try {
      fitAddon.fit();
    } catch {
      // Container may have zero size on first mount (e.g. hidden tab);
      // ResizeObserver below will re-fit once it becomes visible/sized.
    }

    const onDataDisposable = term.onData((data) => {
      sendPtyInput(sessionId, data);
    });

    // Ctrl+V: xterm.js's default keydown handling sends Ctrl+V through as a
    // literal \x16 control byte AND calls preventDefault() on the browser
    // event as part of that, which suppresses the browser's native paste
    // event entirely. Returning `false` here skips xterm's default handling
    // (no \x16) without touching preventDefault, so the browser's native
    // paste event fires normally and xterm.js's own built-in textarea paste
    // listener handles it - including bracketed-paste-mode wrapping (the
    // claude agents TUI enables it, ESC[?2004h). No explicit clipboard read
    // needed here; calling navigator.clipboard.readText() ourselves on top of
    // this was tried and caused every Ctrl+V to paste twice (verified via
    // direct testing - see bugs.md).
    term.attachCustomKeyEventHandler((e) => {
      if (e.type === 'keydown' && !e.repeat && (e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'v') {
        return false;
      }
      return true;
    });

    // Right-click-to-paste, matching the cmd.exe/PowerShell console convention
    // most Windows users already expect (no context menu, just pastes). This
    // path has no native browser equivalent to lean on (right-click normally
    // opens a context menu instead), so it does need an explicit clipboard
    // read + term.paste() call - unlike Ctrl+V above, there's no second path
    // to collide with here.
    async function pasteFromClipboard() {
      try {
        const text = await navigator.clipboard.readText();
        if (text) term.paste(text);
      } catch (err) {
        console.error('[Terminal] clipboard paste failed', err);
      }
    }

    const handleContextMenu = (e) => {
      e.preventDefault();
      pasteFromClipboard();
    };
    containerRef.current.addEventListener('contextmenu', handleContextMenu);

    // Select-to-copy. xterm.js never writes a selection to the clipboard on
    // its own, so a drag-select would only highlight and go nowhere - which is
    // exactly the "dragging text doesn't copy" symptom. Copy the current
    // selection on left-button mouse-up: the mouse gesture supplies the user
    // activation navigator.clipboard.writeText() needs, and the page is a
    // secure https://appassets.example context so the async clipboard API is
    // available (write needs no host permission, unlike the ClipboardRead the
    // C# side grants for paste). Guard on button 0 - the right button is the
    // paste gesture above, and copying on it would clobber the clipboard right
    // before pasteFromClipboard() reads it. Double/triple-click word/line
    // selects also end in a left mouse-up, so they're covered too.
    const handleMouseUp = (e) => {
      if (e.button !== 0) return;
      if (!term.hasSelection()) return;
      const selection = term.getSelection();
      if (!selection) return;
      navigator.clipboard.writeText(selection).catch((err) => {
        console.error('[Terminal] clipboard copy failed', err);
      });
    };
    containerRef.current.addEventListener('mouseup', handleMouseUp);

    // A bare shell prints its own mode-set codes and banner almost instantly
    // on spawn, long before claude agents finishes its own multi-second
    // startup and renders anything visible - clearing `connecting` on the
    // first chunk (or even a byte-count threshold, which cmd.exe's own ~300
    // char banner can trip on its own) made the indicator vanish well before
    // the real gap it exists for (see bugs.md BUG-5). claude agents switches
    // the terminal into the alternate screen buffer (ESC[?1049h) the moment
    // its own TUI takes over - that's the actual "connected" signal, not a
    // byte count.
    // Chunks are batched on the C# side (~8ms/4KB flush) but the marker could
    // still land on a boundary between two chunks - keep a small tail of
    // previously-seen text so a split sequence is still detected.
    const ALT_SCREEN_ENABLE = '\x1b[?1049h';
    let tailForMarkerCheck = '';
    const unsubscribeOutput = subscribe('ptyOutput', (payload) => {
      if (payload.sessionId !== sessionId) return;
      if ((tailForMarkerCheck + payload.data).includes(ALT_SCREEN_ENABLE)) {
        setConnecting(false);
      }
      tailForMarkerCheck = payload.data.slice(-ALT_SCREEN_ENABLE.length + 1);
      term.write(payload.data);
    });

    // Safety net: never let a missed/malformed marker leave the overlay
    // stuck forever on top of an otherwise-working terminal.
    const connectingSafetyTimeout = setTimeout(() => setConnecting(false), 15000);

    // Surface the exit inline; leave the tab itself open so the user can
    // still read the final output/scrollback (TabBar's close button
    // remains the way to actually dismiss it - see App.jsx notes). Also
    // flips `exited` so the "다시 시작" button renders - see improvements.md #2.
    const unsubscribeExit = subscribe('sessionExit', (payload) => {
      if (payload.sessionId !== sessionId) return;
      term.write(`\r\n\x1b[90m[session exited with code ${payload.exitCode}]\x1b[0m\r\n`);
      setExited(true);
    });

    // Debounced so a burst of ResizeObserver callbacks (window drag, scrollbar
    // appearing/disappearing during scroll) collapses into a single fit()+resize
    // once it settles, and only signals the PTY when the fitted grid actually
    // changed - see lastSizeRef.
    let resizeDebounceTimer = null;
    const resizeObserver = new ResizeObserver(() => {
      if (resizeDebounceTimer) clearTimeout(resizeDebounceTimer);
      resizeDebounceTimer = setTimeout(() => {
        if (!fitAddonRef.current || !xtermRef.current) return;
        try {
          fitAddonRef.current.fit();
        } catch {
          return;
        }
        const { cols, rows } = xtermRef.current;
        if (cols === lastSizeRef.current.cols && rows === lastSizeRef.current.rows) return;
        lastSizeRef.current = { cols, rows };
        sendResize(sessionId, cols, rows);
      }, 100);
    });
    resizeObserver.observe(containerRef.current);

    return () => {
      clearTimeout(connectingSafetyTimeout);
      if (resizeDebounceTimer) clearTimeout(resizeDebounceTimer);
      resizeObserver.disconnect();
      containerRef.current?.removeEventListener('contextmenu', handleContextMenu);
      containerRef.current?.removeEventListener('mouseup', handleMouseUp);
      unsubscribeOutput();
      unsubscribeExit();
      onDataDisposable.dispose();
      term.dispose();
      xtermRef.current = null;
      fitAddonRef.current = null;
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [sessionId]);

  // Re-fit whenever this tab becomes visible, or its split-pane width
  // changes (full-width <-> half-width) - display:none containers report
  // zero size while hidden, and a width change needs an immediate re-fit
  // rather than waiting on the ResizeObserver's next callback tick.
  useEffect(() => {
    if (!active || !fitAddonRef.current || !xtermRef.current) return;
    try {
      fitAddonRef.current.fit();
    } catch {
      return;
    }
    const { cols, rows } = xtermRef.current;
    if (cols !== lastSizeRef.current.cols || rows !== lastSizeRef.current.rows) {
      lastSizeRef.current = { cols, rows };
      sendResize(sessionId, cols, rows);
    }
    xtermRef.current.focus();
  }, [active, splitSide, sessionId]);

  async function handleRestart() {
    if (!projectId || restarting) return;
    setRestarting(true);
    try {
      const cols = xtermRef.current?.cols || 120;
      const rows = xtermRef.current?.rows || 30;
      const payload = await sendRequest('createSession', { projectId, cols, rows });
      onSessionReplaced?.(sessionId, payload.sessionId);
    } catch (err) {
      console.error('[Terminal] restart failed', err);
      setRestarting(false);
    }
  }

  const paneStyle = !active
    ? { display: 'none' }
    : splitSide === 'left'
      ? { display: 'block', left: 0, right: '50%' }
      : splitSide === 'right'
        ? { display: 'block', left: '50%', right: 0 }
        : { display: 'block' }; // default: .terminal-pane's own inset:0 fills the whole area

  return (
    <div
      className={'terminal-pane' + (splitSide ? ' terminal-pane-split terminal-pane-split-' + splitSide : '')}
      style={paneStyle}
    >
      <div ref={containerRef} className="terminal-container" />
      {connecting && !exited && (
        <div className="terminal-overlay terminal-overlay-connecting">연결 중...</div>
      )}
      {exited && (
        <div className="terminal-overlay terminal-overlay-exited">
          <button type="button" onClick={handleRestart} disabled={restarting}>
            {restarting ? '다시 시작 중...' : '다시 시작'}
          </button>
        </div>
      )}
    </div>
  );
}
