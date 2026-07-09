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
import '@xterm/xterm/css/xterm.css';
import { subscribe, sendPtyInput, sendResize, sendRequest } from '../bridge/hostBridge';

// splitSide: null (full-width single view) | 'left' | 'right' (half-width
// split-view pane, see App.jsx/TabBar.jsx). Only affects positioning - the
// mounted-but-hidden buffering behavior described above is unaffected.
export default function Terminal({ sessionId, projectId, active, splitSide = null, onSessionReplaced }) {
  const containerRef = useRef(null);
  const xtermRef = useRef(null);
  const fitAddonRef = useRef(null);
  // "연결 중..." until the first ptyOutput for this session arrives - real
  // claude agents startup takes several real seconds, see improvements.md #1.
  const [connecting, setConnecting] = useState(true);
  const [exited, setExited] = useState(false);
  const [restarting, setRestarting] = useState(false);

  // Set up xterm.js once per sessionId (mount).
  useEffect(() => {
    if (!containerRef.current) return;

    const term = new XTerm({
      convertEol: true,
      cursorBlink: true,
      fontFamily: '"Cascadia Mono", "Consolas", "Courier New", monospace',
      fontSize: 14,
      theme: {
        background: '#1e1e1e',
        foreground: '#d4d4d4',
        cursor: '#d4d4d4',
      },
    });
    const fitAddon = new FitAddon();
    term.loadAddon(fitAddon);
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
    // Ctrl+Shift+C: plain Ctrl+C must keep sending SIGINT (\x03) to whatever's
    // running in the PTY, so it can't double as copy - this is the escape
    // hatch for keyboard-driven selections (e.g. Shift+Arrow) alongside the
    // drag-to-select-copies behavior wired up below.
    term.attachCustomKeyEventHandler((e) => {
      if (e.type === 'keydown' && !e.repeat && (e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'v') {
        return false;
      }
      if (e.type === 'keydown' && !e.repeat && e.ctrlKey && e.shiftKey && e.key.toLowerCase() === 'c') {
        copySelection();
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

    // Drag-to-select-copies, matching Windows Terminal's default convention:
    // xterm.js lets a drag visually select text but never writes it anywhere
    // on its own. Firing on mouseup (rather than xterm's onSelectionChange,
    // which fires continuously mid-drag) copies once, when the selection is
    // actually finalized.
    async function copySelection() {
      if (!term.hasSelection()) return;
      try {
        await navigator.clipboard.writeText(term.getSelection());
      } catch (err) {
        console.error('[Terminal] clipboard copy failed', err);
      }
    }

    const handleMouseUp = () => copySelection();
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

    const resizeObserver = new ResizeObserver(() => {
      if (!fitAddonRef.current || !xtermRef.current) return;
      try {
        fitAddonRef.current.fit();
      } catch {
        return;
      }
      sendResize(sessionId, xtermRef.current.cols, xtermRef.current.rows);
    });
    resizeObserver.observe(containerRef.current);

    return () => {
      clearTimeout(connectingSafetyTimeout);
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
    sendResize(sessionId, xtermRef.current.cols, xtermRef.current.rows);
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
