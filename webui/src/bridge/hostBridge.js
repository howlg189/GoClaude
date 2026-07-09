// hostBridge.js
//
// Thin wrapper around the WebView2 JS<->C# messaging surface described in
// docs/ipc-contract.md. This is the single chokepoint for all IPC on the
// frontend side - message `type` strings and payload shapes here must match
// that document exactly.
//
// Transport (real WebView2 host):
//   JS -> C#: window.chrome.webview.postMessage(obj)
//   C# -> JS: window.chrome.webview.addEventListener('message', e => ...), e.data already parsed
//
// When window.chrome.webview does not exist (e.g. `npm run dev` opened in a
// plain browser), we fall back to an in-memory mock host so the UI can be
// developed/tested standalone without the real C# backend.

// Maps a *request* message type to the response message type that resolves
// its Promise, per docs/ipc-contract.md section 5 (message type registry).
const RESPONSE_TYPE_FOR_REQUEST = {
  createSession: 'sessionCreated', // sessionCreateFailed is handled as a special-case rejection, see below
  listProjects: 'projectsList',
  pickFolder: 'folderPicked',
  addProject: 'addProjectResult',
  removeProject: 'removeProjectResult',
  openUsage: 'openUsageResult',
};

// Request types that carry a "did this fail" result and should reject the
// promise instead of resolving when the failure event is what echoes back.
const FAILURE_TYPE_FOR_REQUEST = {
  createSession: 'sessionCreateFailed',
};

function generateId() {
  if (typeof crypto !== 'undefined' && typeof crypto.randomUUID === 'function') {
    return crypto.randomUUID();
  }
  // Fallback uuid-ish generator (older browsers / non-secure contexts).
  return 'id-' + Date.now().toString(36) + '-' + Math.random().toString(36).slice(2);
}

function isRealHostAvailable() {
  return typeof window !== 'undefined' && !!window.chrome && !!window.chrome.webview;
}

// ---------------------------------------------------------------------------
// Mock host - used only when window.chrome.webview is not present (plain
// browser dev mode). Simulates just enough backend behavior to develop and
// visually verify the UI, especially Terminal.jsx's xterm.js wiring.
// ---------------------------------------------------------------------------
function createMockHost(dispatchIncoming) {
  console.info('[hostBridge] window.chrome.webview not found - using mock host (browser dev mode).');

  const mockProjects = [
    { id: 'mock-proj-1', path: 'D:\\Code\\example-one', displayName: 'example-one' },
    { id: 'mock-proj-2', path: 'D:\\Code\\example-two', displayName: 'example-two' },
  ];

  let sessionCounter = 0;
  const fakeAnsiSample =
    '\x1b[32mGoClaude mock session started.\x1b[0m\r\n' +
    '\x1b[36m$\x1b[0m claude agents\r\n' +
    'Welcome to \x1b[1mClaude Code\x1b[0m (mock terminal output)\r\n' +
    '\x1b[33mThis is fake xterm.js output for browser dev-mode verification.\x1b[0m\r\n';

  function postMessage(raw) {
    const msg = typeof raw === 'string' ? JSON.parse(raw) : raw;
    console.log('[hostBridge:mock] JS -> host', msg);

    switch (msg.type) {
      case 'listProjects': {
        dispatchIncoming({
          type: 'projectsList',
          id: msg.id,
          payload: { projects: mockProjects },
        });
        break;
      }

      case 'pickFolder': {
        // Simulate the user picking a folder after a short "dialog" delay.
        setTimeout(() => {
          const leaf = 'mock-picked-' + (mockProjects.length + 1);
          dispatchIncoming({
            type: 'folderPicked',
            id: msg.id,
            payload: { path: 'D:\\Code\\' + leaf },
          });
        }, 150);
        break;
      }

      case 'addProject': {
        const project = {
          id: generateId(),
          path: msg.payload.path,
          displayName: msg.payload.displayName,
        };
        mockProjects.push(project);
        dispatchIncoming({
          type: 'addProjectResult',
          id: msg.id,
          payload: { success: true, project },
        });
        // Real backend also broadcasts projectsList after mutation.
        dispatchIncoming({
          type: 'projectsList',
          id: '',
          payload: { projects: mockProjects },
        });
        break;
      }

      case 'removeProject': {
        const idx = mockProjects.findIndex((p) => p.id === msg.payload.projectId);
        if (idx !== -1) mockProjects.splice(idx, 1);
        dispatchIncoming({
          type: 'removeProjectResult',
          id: msg.id,
          payload: { success: true, projectId: msg.payload.projectId },
        });
        dispatchIncoming({
          type: 'projectsList',
          id: '',
          payload: { projects: mockProjects },
        });
        break;
      }

      case 'createSession': {
        sessionCounter += 1;
        const sessionId = 'mock-sess-' + sessionCounter;
        dispatchIncoming({
          type: 'sessionCreated',
          id: msg.id,
          payload: { sessionId, projectId: msg.payload.projectId },
        });
        // Push a couple of fake ptyOutput events so Terminal.jsx can be
        // visually verified in a plain browser.
        setTimeout(() => {
          dispatchIncoming({
            type: 'ptyOutput',
            id: sessionId,
            payload: { sessionId, data: fakeAnsiSample },
          });
        }, 200);
        setTimeout(() => {
          dispatchIncoming({
            type: 'ptyOutput',
            id: sessionId,
            payload: {
              sessionId,
              data: '\x1b[36m>\x1b[0m Type something - it will be echoed back by the mock.\r\n',
            },
          });
        }, 500);
        break;
      }

      case 'ptyInput': {
        // Echo typed input back so the terminal feels alive in mock mode.
        const { sessionId, data } = msg.payload;
        dispatchIncoming({
          type: 'ptyOutput',
          id: sessionId,
          payload: { sessionId, data },
        });
        break;
      }

      case 'resize': {
        // No response needed; nothing to simulate.
        break;
      }

      case 'closeSession': {
        // No response defined in the contract; nothing to simulate.
        break;
      }

      case 'openUsage': {
        dispatchIncoming({
          type: 'openUsageResult',
          id: msg.id,
          payload: { success: true },
        });
        break;
      }

      default:
        console.warn('[hostBridge:mock] unhandled message type', msg.type);
    }
  }

  return { postMessage };
}

// ---------------------------------------------------------------------------
// Core bridge
// ---------------------------------------------------------------------------

const pendingRequests = new Map(); // id -> { resolve, reject, requestType }
const subscribers = new Map(); // type -> Set<callback>

function notifySubscribers(type, payload, envelope) {
  const set = subscribers.get(type);
  if (!set) return;
  for (const cb of set) {
    try {
      cb(payload, envelope);
    } catch (err) {
      console.error('[hostBridge] subscriber for', type, 'threw', err);
    }
  }
}

function handleIncoming(envelope) {
  const { type, id, payload } = envelope;

  // Resolve/reject any pending request waiting on this id.
  if (id && pendingRequests.has(id)) {
    const pending = pendingRequests.get(id);
    const isFailureForThisRequest =
      FAILURE_TYPE_FOR_REQUEST[pending.requestType] === type;
    const isSuccessForThisRequest =
      RESPONSE_TYPE_FOR_REQUEST[pending.requestType] === type;

    if (isFailureForThisRequest) {
      pendingRequests.delete(id);
      pending.reject(new Error(payload && payload.error ? payload.error : `${pending.requestType} failed`));
    } else if (isSuccessForThisRequest) {
      pendingRequests.delete(id);
      pending.resolve(payload);
    }
    // If neither matched, fall through - it might still be relevant to a
    // subscriber (e.g. unsolicited projectsList sharing no pending id).
  }

  // Always notify push subscribers too (covers ptyOutput, sessionExit,
  // trayOpenProject, unsolicited projectsList broadcasts, and anyone who
  // also wants to observe response-type traffic).
  notifySubscribers(type, payload, envelope);
}

let hostHandle = null; // { postMessage }

function ensureHostInitialized() {
  if (hostHandle) return hostHandle;

  if (isRealHostAvailable()) {
    window.chrome.webview.addEventListener('message', (e) => {
      try {
        handleIncoming(e.data);
      } catch (err) {
        console.error('[hostBridge] failed to handle incoming message', err, e.data);
      }
    });
    hostHandle = window.chrome.webview;
  } else {
    hostHandle = createMockHost(handleIncoming);
  }

  return hostHandle;
}

/**
 * Send a request to the host and resolve with the matching response
 * payload. Generates a uuid `id` and resolves when a message with a
 * matching `id` and the expected response `type` (per the ipc-contract.md
 * registry) arrives.
 *
 * @param {string} type - request message type (e.g. "addProject")
 * @param {object} [payload] - request payload
 * @returns {Promise<object>} resolves with the response payload
 */
export function sendRequest(type, payload = {}) {
  const host = ensureHostInitialized();
  const id = generateId();

  return new Promise((resolve, reject) => {
    pendingRequests.set(id, { resolve, reject, requestType: type });
    try {
      host.postMessage({ type, id, payload });
    } catch (err) {
      pendingRequests.delete(id);
      reject(err);
    }
  });
}

/**
 * Send a fire-and-forget message to the host (no response expected), e.g.
 * ptyInput / resize / closeSession. Per the contract, ptyInput/resize use
 * the sessionId as the envelope `id`.
 *
 * @param {string} type
 * @param {string} id - correlation id (session id, or '' if not applicable)
 * @param {object} [payload]
 */
export function sendMessage(type, id, payload = {}) {
  const host = ensureHostInitialized();
  host.postMessage({ type, id: id || '', payload });
}

/**
 * Subscribe to push events / broadcasts (ptyOutput, sessionExit,
 * trayOpenProject, unsolicited projectsList, etc).
 *
 * @param {string} type - message type to listen for
 * @param {(payload: object, envelope: object) => void} callback
 * @returns {() => void} unsubscribe function
 */
export function subscribe(type, callback) {
  ensureHostInitialized();
  if (!subscribers.has(type)) {
    subscribers.set(type, new Set());
  }
  subscribers.get(type).add(callback);

  return () => {
    const set = subscribers.get(type);
    if (set) {
      set.delete(callback);
      if (set.size === 0) subscribers.delete(type);
    }
  };
}

// ---------------------------------------------------------------------------
// Convenience helpers for common calls used by components.
// ---------------------------------------------------------------------------

/** ptyInput (JS -> C#): keystrokes/paste from xterm.js onData. */
export function sendPtyInput(sessionId, data) {
  sendMessage('ptyInput', sessionId, { sessionId, data });
}

/** resize (JS -> C#): terminal dimensions changed. */
export function sendResize(sessionId, cols, rows) {
  sendMessage('resize', sessionId, { sessionId, cols, rows });
}

/** closeSession (JS -> C#): user closed a tab. */
export function sendCloseSession(sessionId) {
  sendMessage('closeSession', generateId(), { sessionId });
}

export function isMockMode() {
  return !isRealHostAvailable();
}
