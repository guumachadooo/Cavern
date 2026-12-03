import { spawn } from 'node:child_process';
import fs from 'node:fs';
import http from 'node:http';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import {
  loadWorkspaceSnapshot,
  readWhitelistedDoc,
  renderDashboardHtml,
} from './dashboard.mjs';

const __filename = fileURLToPath(import.meta.url);
const __dirname = path.dirname(__filename);
const ROOT_DIR = path.resolve(__dirname, '../..');
const PORT = Number(process.env.PORT || 3000);
const HOST = '0.0.0.0';

// Bridge whitelisted AI Studio Secrets from the dev-server process to local CLI tools
// via a strictly private 0600 file in /tmp (outside the repo, NEVER exposed over HTTP).
const RUNTIME_ENV_BRIDGE_PATH = '/tmp/.cavern_runtime_env.json';
const LIVE_SYNC_STATUS_PATH = '/tmp/cavern-flight-recorder/watcher_status.json';
const LIVE_SYNC_SCRIPT_PATH = path.join(ROOT_DIR, '.agents', 'agent', 'live_sync_watcher.py');
const FEDERATION_STATUS_PATH = '/tmp/cavern-federation/federation_status.json';
const FEDERATION_SCRIPT_PATH = path.join(ROOT_DIR, '.agents', 'agent', 'repo_federation.py');
const OMNI_AGENT_SCRIPT_PATH = path.join(ROOT_DIR, '.agents', 'scripts', 'omni_agent.py');
const SHIMS_SCRIPT_PATH = path.join(
  ROOT_DIR,
  '.agents',
  'plugins',
  'dynamic-fractal-planner',
  'scripts',
  'aistudio_shell_shims.py'
);
const SHIM_BIN_DIR = '/usr/local/bin';
const SHIM_MARKER = '# DFP_AISTUDIO_SHIM_V1';
const SHIM_COMMANDS = ['cat', 'sleep', 'ps', 'python3', 'git', 'gh'];
const GUARD_STATUS_PATH = '/tmp/.dfp_guard_status.json';
const WHITELISTED_RUNTIME_KEYS = [
  'GITHUB_TOKEN',
  'GH_TOKEN',
  'CLOUDFLARE_API_TOKEN',
  'CLOUDFLARE_ACCOUNT_ID',
  'CLOUDFLARE_WORKER_NAME',
  'CAVERN_BRIDGE_PAIR_SECRET',
  'CAVERN_RELAY_URL',
  'CAVERN_ADMIN_KEY',
  'CAVERN_KNOCK_ID',
];

function isPlausibleRuntimeSecret(key, val) {
  const s = String(val || '').trim();
  if (!s) return false;
  if (key === 'CAVERN_RELAY_URL') {
    return /^https:\/\/[^/\s]+\.[^/\s]+/i.test(s);
  }
  if (key === 'CLOUDFLARE_WORKER_NAME') {
    const cfTok = String(process.env.CLOUDFLARE_API_TOKEN || '').trim();
    if (cfTok && s === cfTok) return false;
    return /^[a-z0-9][a-z0-9-]{1,62}$/i.test(s);
  }
  if (key === 'CLOUDFLARE_ACCOUNT_ID') {
    return /^[a-f0-9]{16,64}$/i.test(s);
  }
  return s.length >= 8;
}

function syncPrivateRuntimeEnvBridge() {
  try {
    let existing = {};
    if (fs.existsSync(RUNTIME_ENV_BRIDGE_PATH)) {
      try {
        const parsed = JSON.parse(fs.readFileSync(RUNTIME_ENV_BRIDGE_PATH, 'utf8'));
        if (parsed && typeof parsed === 'object') existing = parsed;
      } catch {
        existing = {};
      }
    }
    const payload = {};
    for (const [k, v] of Object.entries(existing)) {
      if (WHITELISTED_RUNTIME_KEYS.includes(k) && isPlausibleRuntimeSecret(k, v)) {
        payload[k] = String(v).trim();
      }
    }
    for (const key of WHITELISTED_RUNTIME_KEYS) {
      const val = String(process.env[key] || '').trim();
      if (isPlausibleRuntimeSecret(key, val)) payload[key] = val;
    }
    if (Object.keys(payload).length > 0) {
      fs.writeFileSync(RUNTIME_ENV_BRIDGE_PATH, JSON.stringify(payload), { mode: 0o600 });
      try {
        fs.chmodSync(RUNTIME_ENV_BRIDGE_PATH, 0o600);
      } catch {
        // Best effort on non-POSIX filesystems
      }
    }
    return payload;
  } catch {
    // Never block preview server boot if /tmp is read-only
    return {};
  }
}

const syncedRuntimeEnv = syncPrivateRuntimeEnvBridge();

function hydrateFromCloudflareVaultOnBoot(currentEnv) {
  if (process.env.CAVERN_DISABLE_VAULT_AUTO_PULL === '1') return;
  if (!isPlausibleRuntimeSecret('CLOUDFLARE_API_TOKEN', currentEnv.CLOUDFLARE_API_TOKEN)) return;
  const needsHydrate =
    !isPlausibleRuntimeSecret('GITHUB_TOKEN', currentEnv.GITHUB_TOKEN) ||
    !isPlausibleRuntimeSecret('CAVERN_BRIDGE_PAIR_SECRET', currentEnv.CAVERN_BRIDGE_PAIR_SECRET) ||
    !isPlausibleRuntimeSecret('CAVERN_RELAY_URL', currentEnv.CAVERN_RELAY_URL);
  if (!needsHydrate) return;
  if (!fs.existsSync(OMNI_AGENT_SCRIPT_PATH)) return;
  try {
    const child = spawn(
      'python3',
      ['-B', OMNI_AGENT_SCRIPT_PATH, 'vault', 'pull', '--quiet'],
      {
        cwd: ROOT_DIR,
        stdio: 'ignore',
        env: { ...process.env },
      }
    );
    child.unref();
  } catch {
    // Best-effort single-key vault auto-hydration; never block preview boot
  }
}

hydrateFromCloudflareVaultOnBoot(syncedRuntimeEnv);

// Zero-quota background live Antigravity mirror + Flight Recorder watcher
let liveWatcherProc = null;
let shuttingDown = false;
let watcherRestartAttempts = 0;

function startLiveSyncWatcher() {
  if (shuttingDown || process.env.CAVERN_DISABLE_LIVE_SYNC === '1') return;
  if (!fs.existsSync(LIVE_SYNC_SCRIPT_PATH)) return;
  try {
    const child = spawn(
      'python3',
      ['-B', LIVE_SYNC_SCRIPT_PATH, '--daemon', '--workspace', ROOT_DIR],
      {
        cwd: ROOT_DIR,
        stdio: 'ignore',
        env: { ...process.env },
      }
    );
    liveWatcherProc = child;
    child.on('exit', () => {
      if (liveWatcherProc === child) liveWatcherProc = null;
      if (!shuttingDown && watcherRestartAttempts < 5) {
        watcherRestartAttempts += 1;
        setTimeout(startLiveSyncWatcher, Math.min(30000, 3000 * watcherRestartAttempts));
      }
    });
    child.on('error', () => {
      if (liveWatcherProc === child) liveWatcherProc = null;
    });
  } catch {
    // Never block preview server if python3 is unavailable
  }
}

function readLiveSyncStatus() {
  try {
    if (fs.existsSync(LIVE_SYNC_STATUS_PATH)) {
      const parsed = JSON.parse(fs.readFileSync(LIVE_SYNC_STATUS_PATH, 'utf8'));
      return { ...parsed, spawnedByServer: Boolean(liveWatcherProc && !liveWatcherProc.killed) };
    }
  } catch {
    // Ignore transient reads
  }
  return {
    ok: true,
    running: Boolean(liveWatcherProc && !liveWatcherProc.killed),
    spawnedByServer: Boolean(liveWatcherProc && !liveWatcherProc.killed),
  };
}

function warmFederatedRepos() {
  if (shuttingDown || process.env.CAVERN_DISABLE_FEDERATION_WARM === '1') return;
  if (!fs.existsSync(FEDERATION_SCRIPT_PATH)) return;
  try {
    const child = spawn(
      'python3',
      ['-B', FEDERATION_SCRIPT_PATH, '--warm', '--workspace', ROOT_DIR],
      {
        cwd: ROOT_DIR,
        stdio: 'ignore',
        env: { ...process.env },
      }
    );
    child.unref();
  } catch {
    // Best-effort zero-quota warm hydrate; never block preview boot
  }
}

function readFederationStatus() {
  try {
    if (fs.existsSync(FEDERATION_STATUS_PATH)) {
      return JSON.parse(fs.readFileSync(FEDERATION_STATUS_PATH, 'utf8'));
    }
  } catch {
    // Ignore transient reads
  }
  return { ok: true, status: 'warming', mountRoot: '/tmp/cavern-federation' };
}

function installAiStudioShellShims() {
  if (shuttingDown || process.env.CAVERN_DISABLE_SHELL_SHIMS === '1') return;
  if (!fs.existsSync(SHIMS_SCRIPT_PATH)) return;
  try {
    const child = spawn(
      'python3',
      ['-B', SHIMS_SCRIPT_PATH, '--install', '--quiet', '--workspace', ROOT_DIR],
      {
        cwd: ROOT_DIR,
        stdio: 'ignore',
        env: { ...process.env },
      }
    );
    child.unref();
  } catch {
    // Best-effort zero-opt-in container shims; never block preview boot
  }
}

function detectInstalledShims() {
  const installed = [];
  for (const cmd of SHIM_COMMANDS) {
    try {
      const target = path.join(SHIM_BIN_DIR, cmd);
      if (!fs.existsSync(target)) continue;
      const head = fs.readFileSync(target, 'utf8').slice(0, 128);
      if (head.includes(SHIM_MARKER)) installed.push(cmd);
    } catch {
      // Ignore unreadable binaries
    }
  }
  return installed;
}

function readGuardStatus() {
  const installedShims = detectInstalledShims();
  const base = {
    ok: true,
    status: 'PASS',
    quarantine_auto_mirror: false,
    circuit_breaker: false,
    fails: [],
    warns: [],
    subagent_job_pending: '',
    mesh_signal: '',
    shimsActive: installedShims.length > 0,
    installedShims,
    autoPostflightWired: true,
  };
  try {
    if (fs.existsSync(GUARD_STATUS_PATH)) {
      const parsed = JSON.parse(fs.readFileSync(GUARD_STATUS_PATH, 'utf8'));
      if (parsed && typeof parsed === 'object') {
        return {
          ...base,
          ...parsed,
          shimsActive: installedShims.length > 0,
          installedShims,
          autoPostflightWired: true,
        };
      }
    }
  } catch {
    // Ignore transient reads
  }
  return base;
}

function sendJson(res, status, payload) {
  const body = JSON.stringify(payload);
  res.writeHead(status, {
    'Content-Type': 'application/json; charset=utf-8',
    'Cache-Control': 'no-store',
  });
  res.end(body);
}

const server = http.createServer((req, res) => {
  try {
    const rawHost = String(req.headers.host || 'localhost').replace(/[^a-zA-Z0-9.:[\]-]/g, '') || 'localhost';
    const url = new URL(req.url || '/', `http://${rawHost}`);
    const isHead = req.method === 'HEAD';

    if (url.pathname === '/health') {
      const payload = {
        ok: true,
        service: 'cavernize-workspace-preview',
        port: PORT,
        liveSyncWatcher: Boolean(liveWatcherProc && !liveWatcherProc.killed),
      };
      if (isHead) {
        res.writeHead(200, { 'Content-Type': 'application/json; charset=utf-8', 'Cache-Control': 'no-store' });
        res.end();
        return;
      }
      return sendJson(res, 200, payload);
    }

    if (url.pathname === '/api/live-sync') {
      return sendJson(res, 200, readLiveSyncStatus());
    }

    if (url.pathname === '/api/guard-status') {
      return sendJson(res, 200, readGuardStatus());
    }

    if (url.pathname === '/api/federation') {
      return sendJson(res, 200, readFederationStatus());
    }

    if (url.pathname === '/favicon.ico') {
      res.writeHead(204);
      res.end();
      return;
    }

    if (url.pathname === '/api/context') {
      return sendJson(res, 200, loadWorkspaceSnapshot(ROOT_DIR));
    }

    if (url.pathname === '/api/doc') {
      const id = url.searchParams.get('id') || 'handoff';
      const doc = readWhitelistedDoc(ROOT_DIR, id);
      if (!doc) {
        return sendJson(res, 404, { error: 'Unknown document id' });
      }
      return sendJson(res, 200, doc);
    }

    if (url.pathname === '/' || url.pathname === '/index.html') {
      const snapshot = loadWorkspaceSnapshot(ROOT_DIR);
      const initialDoc = readWhitelistedDoc(ROOT_DIR, 'handoff') || {
        id: 'handoff',
        label: 'Handoff',
        path: '.agents/docs/HANDOFF.md',
        lines: 0,
        content: '',
      };
      const html = renderDashboardHtml(snapshot, initialDoc);
      res.writeHead(200, {
        'Content-Type': 'text/html; charset=utf-8',
        'Cache-Control': 'no-store',
      });
      res.end(isHead ? undefined : html);
      return;
    }

    res.writeHead(404, { 'Content-Type': 'text/plain; charset=utf-8' });
    res.end(isHead ? undefined : 'Not found');
  } catch (err) {
    if (!res.headersSent) {
      res.writeHead(500, { 'Content-Type': 'application/json; charset=utf-8' });
    }
    res.end(JSON.stringify({ ok: false, error: err instanceof Error ? err.message : 'Internal error' }));
  }
});

server.on('error', (err) => {
  console.error(`Cavernize preview server error on ${HOST}:${PORT}:`, err instanceof Error ? err.message : err);
  process.exit(1);
});

server.listen(PORT, HOST, () => {
  console.log(`Cavernize Android workspace preview listening at http://${HOST}:${PORT}`);
  const bootTimer = setTimeout(() => {
    installAiStudioShellShims();
    startLiveSyncWatcher();
    warmFederatedRepos();
  }, 1500);
  bootTimer.unref?.();
});

for (const signal of ['SIGINT', 'SIGTERM']) {
  process.on(signal, () => {
    shuttingDown = true;
    if (liveWatcherProc && !liveWatcherProc.killed) {
      try {
        liveWatcherProc.kill('SIGTERM');
      } catch {
        // Best effort
      }
    }
    const forceExit = setTimeout(() => process.exit(0), 1000);
    forceExit.unref?.();
    server.closeAllConnections?.();
    server.close(() => process.exit(0));
  });
}
