// TabBar.jsx
//
// Renders the open-session tabs, handles switching the active tab and
// closing a tab (sends closeSession + removes it from the store).
//
// Right-click a tab for "왼쪽에 열기 / 오른쪽에 열기 / 분할 닫기" - assigns
// that tab to a split-view pane (see sessionsStore's splitView state and
// App.jsx's split-pane rendering). Tabs currently shown in a split pane get
// a subtle highlighted style so the tab bar still communicates which is
// which even though there's only one shared bar for both panes.

import { useEffect, useState } from 'react';
import { sendCloseSession } from '../bridge/hostBridge';
import { useSessionsStore } from '../state/sessionsStore';

export default function TabBar() {
  const { tabs, activeSessionId, splitView, setActiveTab, closeTab, openInSplit, closeSplit } =
    useSessionsStore();
  const [contextMenu, setContextMenu] = useState(null); // { x, y, tab } | null

  useEffect(() => {
    if (!contextMenu) return;
    const close = () => setContextMenu(null);
    const onKeyDown = (e) => e.key === 'Escape' && close();
    // Delay-free listeners would immediately close the menu we just opened
    // (the same click that opened it also bubbles to document); use
    // 'mousedown' so the *next* click closes it instead.
    document.addEventListener('mousedown', close);
    document.addEventListener('keydown', onKeyDown);
    return () => {
      document.removeEventListener('mousedown', close);
      document.removeEventListener('keydown', onKeyDown);
    };
  }, [contextMenu]);

  function handleClose(e, sessionId) {
    e.stopPropagation();
    sendCloseSession(sessionId);
    closeTab(sessionId);
  }

  function handleContextMenu(e, tab) {
    e.preventDefault();
    setContextMenu({ x: e.clientX, y: e.clientY, tab });
  }

  function handleOpenInSplit(side) {
    openInSplit(side, contextMenu.tab.sessionId);
    setContextMenu(null);
  }

  function handleCloseSplit() {
    closeSplit();
    setContextMenu(null);
  }

  if (tabs.length === 0) {
    return <div className="tab-bar tab-bar-empty">열린 세션이 없습니다</div>;
  }

  return (
    <div className="tab-bar">
      {tabs.map((tab) => {
        const paneSide =
          splitView?.left === tab.sessionId ? 'left' : splitView?.right === tab.sessionId ? 'right' : null;
        return (
          <div
            key={tab.sessionId}
            className={
              'tab-item' +
              (tab.sessionId === activeSessionId && !splitView ? ' tab-item-active' : '') +
              (paneSide ? ' tab-item-split tab-item-split-' + paneSide : '')
            }
            onClick={() => setActiveTab(tab.sessionId)}
            onContextMenu={(e) => handleContextMenu(e, tab)}
            title={tab.displayName}
          >
            <span className="tab-item-label">{tab.displayName}</span>
            <button
              type="button"
              className="tab-item-close"
              onClick={(e) => handleClose(e, tab.sessionId)}
              aria-label={`close ${tab.displayName}`}
            >
              &times;
            </button>
          </div>
        );
      })}

      {contextMenu && (
        <div
          className="tab-context-menu"
          style={{ left: contextMenu.x, top: contextMenu.y }}
          // A real mouse click fires 'mousedown' BEFORE 'click' - the
          // document-level close listener above is on 'mousedown', so
          // without stopping propagation *here* too, clicking a menu button
          // closed (unmounted) the menu on mousedown before the button's own
          // onClick ever ran, making every menu item silently do nothing.
          onMouseDown={(e) => e.stopPropagation()}
          onClick={(e) => e.stopPropagation()}
        >
          <button type="button" onClick={() => handleOpenInSplit('left')}>
            왼쪽에 열기
          </button>
          <button type="button" onClick={() => handleOpenInSplit('right')}>
            오른쪽에 열기
          </button>
          {splitView && (
            <button type="button" onClick={handleCloseSplit}>
              분할 닫기
            </button>
          )}
        </div>
      )}
    </div>
  );
}
