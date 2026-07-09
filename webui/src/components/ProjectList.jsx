// ProjectList.jsx
//
// Shows registered projects (from listProjects/projectsList), a
// "+ 프로젝트 추가" button that triggers the pickFolder -> addProject flow,
// and notifies the parent when a project is clicked (open/focus its tab).

import { useEffect, useState } from 'react';
import { sendRequest } from '../bridge/hostBridge';
import { useSessionsStore } from '../state/sessionsStore';

/** Derive a default display name from a folder path's leaf segment. */
function leafName(folderPath) {
  if (!folderPath) return '';
  const normalized = folderPath.replace(/[\\/]+$/, ''); // trim trailing slashes
  const parts = normalized.split(/[\\/]/);
  return parts[parts.length - 1] || normalized;
}

export default function ProjectList({ onProjectClick }) {
  const { projects, setProjects } = useSessionsStore();
  const [adding, setAdding] = useState(false);

  useEffect(() => {
    sendRequest('listProjects', {})
      .then((payload) => setProjects(payload.projects || []))
      .catch((err) => console.error('[ProjectList] listProjects failed', err));
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  async function handleRemoveProject(e, project) {
    e.stopPropagation();
    if (!window.confirm(`'${project.displayName}' 프로젝트를 목록에서 삭제할까요?`)) {
      return;
    }
    try {
      const result = await sendRequest('removeProject', { projectId: project.id });
      if (result.success) {
        setProjects(projects.filter((p) => p.id !== project.id));
      }
      // Backend also broadcasts projectsList after removal (see App.jsx),
      // which reconciles this again - same pattern as handleAddProject.
    } catch (err) {
      console.error('[ProjectList] remove project failed', err);
    }
  }

  async function handleAddProject() {
    setAdding(true);
    try {
      const { path } = await sendRequest('pickFolder', {});
      if (!path) {
        // User cancelled the dialog.
        return;
      }
      const displayName = leafName(path);
      const result = await sendRequest('addProject', { path, displayName });
      if (result.success && result.project) {
        const already = projects.some((p) => p.id === result.project.id);
        if (!already) {
          setProjects([...projects, result.project]);
        }
      }
      // Note: the backend also broadcasts an unsolicited `projectsList`
      // after addProject succeeds (see App.jsx's subscription), which will
      // reconcile this list again - this local update just avoids a UI
      // flash/delay waiting for that broadcast.
    } catch (err) {
      console.error('[ProjectList] add project flow failed', err);
    } finally {
      setAdding(false);
    }
  }

  return (
    <div className="project-list">
      <div className="project-list-header">프로젝트</div>
      <ul className="project-list-items">
        {projects.map((project) => (
          <li key={project.id} className="project-list-row">
            <button
              type="button"
              className="project-list-item"
              onClick={() => onProjectClick(project)}
              title={project.path}
            >
              {project.displayName}
            </button>
            <button
              type="button"
              className="project-list-remove-btn"
              onClick={(e) => handleRemoveProject(e, project)}
              aria-label={`remove ${project.displayName}`}
              title="프로젝트 삭제"
            >
              &times;
            </button>
          </li>
        ))}
        {projects.length === 0 && (
          <li className="project-list-empty">등록된 프로젝트가 없습니다</li>
        )}
      </ul>
      <button
        type="button"
        className="project-list-add-btn"
        onClick={handleAddProject}
        disabled={adding}
      >
        + 프로젝트 추가
      </button>
    </div>
  );
}
