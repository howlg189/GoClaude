// App.jsx
//
// Top-level layout: project sidebar + tab bar + terminal panes.
// Owns the "open or focus a project's tab" logic shared by in-app project
// clicks and the unsolicited trayOpenProject event.

import { useCallback, useEffect } from 'react';
import ProjectList from './components/ProjectList';
import TabBar from './components/TabBar';
import Terminal from './components/Terminal';
import { sendRequest, subscribe } from './bridge/hostBridge';
import { useSessionsStore } from './state/sessionsStore';
import './App.css';

export default function App() {
  const {
    tabs,
    activeSessionId,
    splitView,
    projects,
    setProjects,
    openTab,
    findTabByProjectId,
    replaceTabSession,
  } = useSessionsStore();

  // Open (or focus, if already open) a tab for the given project. Shared by
  // in-app ProjectList clicks and the tray's trayOpenProject event so a
  // project never gets a duplicate PTY session just because it was opened
  // from two different UI surfaces.
  const openOrFocusProject = useCallback(
    (project) => {
      const existingTab = findTabByProjectId(project.id);
      if (existingTab) {
        openTab(existingTab.sessionId, existingTab.projectId, existingTab.displayName);
        return;
      }

      // Reasonable default terminal size for the initial createSession
      // request; Terminal.jsx will send a `resize` immediately after mount
      // once it measures its actual container via ResizeObserver/fitAddon.
      sendRequest('createSession', { projectId: project.id, cols: 120, rows: 30 })
        .then((payload) => {
          openTab(payload.sessionId, payload.projectId, project.displayName);
        })
        .catch((err) => {
          console.error('[App] createSession failed for', project, err);
        });
    },
    [findTabByProjectId, openTab]
  );

  // React to tray menu clicks (trayOpenProject) identically to an in-app
  // project click - resolve the projectId against our current projects
  // mirror to get a displayName for the tab.
  useEffect(() => {
    const unsubscribe = subscribe('trayOpenProject', (payload) => {
      const project = projects.find((p) => p.id === payload.projectId);
      if (project) {
        openOrFocusProject(project);
      } else {
        // Projects list might not be loaded/synced yet; fall back to a
        // minimal stand-in so the tab can still open.
        openOrFocusProject({ id: payload.projectId, displayName: payload.projectId });
      }
    });
    return unsubscribe;
  }, [projects, openOrFocusProject]);

  // Keep the projects mirror in sync with unsolicited broadcasts (after any
  // add/remove on the backend, or from another surface like the tray menu).
  useEffect(() => {
    const unsubscribe = subscribe('projectsList', (payload) => {
      setProjects(payload.projects || []);
    });
    return unsubscribe;
  }, [setProjects]);

  return (
    <div className="app-shell">
      <aside className="app-sidebar">
        <ProjectList onProjectClick={openOrFocusProject} />
      </aside>
      <main className="app-main">
        <TabBar />
        <div className="app-terminal-area">
          {tabs.length === 0 && (
            <div className="app-terminal-placeholder">
              프로젝트를 선택하여 세션을 시작하세요
            </div>
          )}
          {tabs.map((tab) => {
            const splitSide =
              splitView?.left === tab.sessionId ? 'left' : splitView?.right === tab.sessionId ? 'right' : null;
            const isVisible = splitView ? splitSide !== null : tab.sessionId === activeSessionId;
            return (
              <Terminal
                key={tab.sessionId}
                sessionId={tab.sessionId}
                projectId={tab.projectId}
                active={isVisible}
                splitSide={splitSide}
                onSessionReplaced={replaceTabSession}
              />
            );
          })}
        </div>
      </main>
    </div>
  );
}
