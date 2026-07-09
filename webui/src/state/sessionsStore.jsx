// sessionsStore.js
//
// Lightweight React Context + useReducer store tracking:
//  - open tabs: [{ sessionId, projectId, displayName }]
//  - which tab is active
//  - a mirror of the registered-projects list (synced from projectsList broadcasts)

import { createContext, useContext, useReducer, useCallback, useMemo } from 'react';

const SessionsContext = createContext(null);

const initialState = {
  tabs: [], // { sessionId, projectId, displayName }
  activeSessionId: null,
  projects: [], // { id, path, displayName }
  splitView: null, // null, or { left: sessionId, right: sessionId|null }
};

/** Removes a sessionId from splitView (e.g. on tab close); collapses to null if nothing is left. */
function removeFromSplit(splitView, sessionId) {
  if (!splitView) return null;
  const left = splitView.left === sessionId ? null : splitView.left;
  const right = splitView.right === sessionId ? null : splitView.right;
  if (!left && !right) return null;
  // A lone remaining pane is just the normal single-tab view, not a split.
  if (!left || !right) return null;
  return { left, right };
}

function reducer(state, action) {
  switch (action.type) {
    case 'SET_PROJECTS':
      return { ...state, projects: action.projects };

    case 'OPEN_TAB': {
      const { sessionId, projectId, displayName } = action;
      const exists = state.tabs.some((t) => t.sessionId === sessionId);
      const tabs = exists ? state.tabs : [...state.tabs, { sessionId, projectId, displayName }];
      // A plain tab click/open always shows a single full-width pane - see
      // SET_ACTIVE_TAB for why this also clears splitView.
      return { ...state, tabs, activeSessionId: sessionId, splitView: null };
    }

    case 'CLOSE_TAB': {
      const tabs = state.tabs.filter((t) => t.sessionId !== action.sessionId);
      let activeSessionId = state.activeSessionId;
      if (activeSessionId === action.sessionId) {
        activeSessionId = tabs.length > 0 ? tabs[tabs.length - 1].sessionId : null;
      }
      const splitView = removeFromSplit(state.splitView, action.sessionId);
      return { ...state, tabs, activeSessionId, splitView };
    }

    case 'SET_ACTIVE_TAB':
      // Clicking a tab in the bar always switches to a plain single-pane
      // view of just that tab - entering/adjusting split view is done
      // explicitly via the tab's right-click menu (OPEN_IN_SPLIT), so a
      // regular click unambiguously means "show only this one".
      return { ...state, activeSessionId: action.sessionId, splitView: null };

    case 'REPLACE_TAB_SESSION': {
      const { oldSessionId, newSessionId } = action;
      const tabs = state.tabs.map((t) =>
        t.sessionId === oldSessionId ? { ...t, sessionId: newSessionId } : t
      );
      const activeSessionId =
        state.activeSessionId === oldSessionId ? newSessionId : state.activeSessionId;
      let splitView = state.splitView;
      if (splitView) {
        splitView = {
          left: splitView.left === oldSessionId ? newSessionId : splitView.left,
          right: splitView.right === oldSessionId ? newSessionId : splitView.right,
        };
      }
      return { ...state, tabs, activeSessionId, splitView };
    }

    case 'OPEN_IN_SPLIT': {
      const { side, sessionId } = action;
      const other = side === 'left' ? 'right' : 'left';
      const current = state.splitView;
      // Starting a fresh split: pair the chosen tab with whatever was
      // previously the single active tab, so the user immediately sees two
      // panes instead of picking both sides one at a time.
      const otherValue = current
        ? current[other] === sessionId
          ? null // avoid the same session on both sides
          : current[other]
        : state.activeSessionId !== sessionId
          ? state.activeSessionId
          : null;
      const splitView = { [side]: sessionId, [other]: otherValue };
      return { ...state, splitView, activeSessionId: sessionId };
    }

    case 'CLOSE_SPLIT': {
      const activeSessionId =
        state.activeSessionId ?? state.splitView?.left ?? state.splitView?.right ?? null;
      return { ...state, splitView: null, activeSessionId };
    }

    default:
      return state;
  }
}

export function SessionsProvider({ children }) {
  const [state, dispatch] = useReducer(reducer, initialState);

  const setProjects = useCallback((projects) => dispatch({ type: 'SET_PROJECTS', projects }), []);

  const openTab = useCallback(
    (sessionId, projectId, displayName) =>
      dispatch({ type: 'OPEN_TAB', sessionId, projectId, displayName }),
    []
  );

  const closeTab = useCallback((sessionId) => dispatch({ type: 'CLOSE_TAB', sessionId }), []);

  const setActiveTab = useCallback((sessionId) => dispatch({ type: 'SET_ACTIVE_TAB', sessionId }), []);

  /** Rebind an existing tab to a new sessionId (used by the terminal's "다시 시작" flow). */
  const replaceTabSession = useCallback(
    (oldSessionId, newSessionId) => dispatch({ type: 'REPLACE_TAB_SESSION', oldSessionId, newSessionId }),
    []
  );

  /** Assign a tab to the left/right split-view slot (see TabBar's right-click menu). */
  const openInSplit = useCallback(
    (side, sessionId) => dispatch({ type: 'OPEN_IN_SPLIT', side, sessionId }),
    []
  );

  const closeSplit = useCallback(() => dispatch({ type: 'CLOSE_SPLIT' }), []);

  /** Find an already-open tab for a given projectId, if any. */
  const findTabByProjectId = useCallback(
    (projectId) => state.tabs.find((t) => t.projectId === projectId) || null,
    [state.tabs]
  );

  const value = useMemo(
    () => ({
      tabs: state.tabs,
      activeSessionId: state.activeSessionId,
      projects: state.projects,
      splitView: state.splitView,
      setProjects,
      openTab,
      closeTab,
      setActiveTab,
      replaceTabSession,
      findTabByProjectId,
      openInSplit,
      closeSplit,
    }),
    [
      state,
      setProjects,
      openTab,
      closeTab,
      setActiveTab,
      replaceTabSession,
      findTabByProjectId,
      openInSplit,
      closeSplit,
    ]
  );

  return <SessionsContext.Provider value={value}>{children}</SessionsContext.Provider>;
}

export function useSessionsStore() {
  const ctx = useContext(SessionsContext);
  if (!ctx) {
    throw new Error('useSessionsStore must be used within a SessionsProvider');
  }
  return ctx;
}
