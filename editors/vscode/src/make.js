'use strict';

// The Make view, under Docs in the KScript side bar: every type of file `kscript make` can make (a model, a migration,
// a test, a route...), with a search box. Picking one opens a short form for its name and options, and Make runs
// `kscript make` in the project and opens what it made. The list comes from `kscript make --list --output json`, so it
// is always the installed kscript's, the project's own templates included.

const cp = require('child_process');
const fs = require('fs');
const path = require('path');

const MAKE_VIEW = 'kscript.makePane';

function escapeHtml(text) {
  return String(text ?? '').replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');
}

function makeNonce() {
  const chars = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789';
  let nonce = '';
  for (let i = 0; i < 32; i++) nonce += chars[Math.floor(Math.random() * chars.length)];
  return nonce;
}

/** The project a file belongs to: the nearest folder above it with a kscript.json, or undefined. */
function projectOf(file, exists = fs.existsSync) {
  let dir = file;
  for (;;) {
    if (exists(path.join(dir, 'kscript.json'))) return dir;
    const up = path.dirname(dir);
    if (up === dir) return undefined;
    dir = up;
  }
}

/**
 * The command line for a type: kscript make <type> <name>, each yes/no option ticked as --flag and each option with a
 * value as --name value, asking nothing (the form already did).
 */
function makeArgs(type, name, options) {
  const args = ['make', type.type, name];
  for (const option of type.options || []) {
    const value = options[option.name];
    if (option.flag) {
      if (value === true) args.push(`--${option.name}`);
    } else if (typeof value === 'string' && value.trim()) {
      args.push(`--${option.name}`, value.trim());
    }
  }
  args.push('--no-interaction', '--no-ansi');
  return args;
}

/** The files kscript make says it made ("INFO  Created models/post.kscript"), as it wrote them. */
function createdFiles(output) {
  const files = [];
  for (const line of String(output || '').split('\n')) {
    const match = /^\s*(?:INFO\s+)?(?:Created|Updated)\s+(\S.*?)\s*$/.exec(line);
    if (match) files.push(match[1]);
  }
  return files;
}

const MAKE_CSS = `
body { padding: 0 8px 12px; color: var(--vscode-foreground); font-family: var(--vscode-font-family); font-size: var(--vscode-font-size); }
label.hidden { position: absolute; left: -9999px; }
input[type=search], input[type=text] { width: 100%; box-sizing: border-box; padding: 4px 6px; color: var(--vscode-input-foreground); background: var(--vscode-input-background); border: 1px solid var(--vscode-input-border, transparent); outline-color: var(--vscode-focusBorder); font: inherit; }
input[type=search] { margin: 8px 0 6px; }
.section { margin: 10px 0 2px; font-size: 11px; font-weight: 700; text-transform: uppercase; color: var(--vscode-descriptionForeground); }
button.type { display: block; width: 100%; text-align: left; padding: 4px 6px; border: 0; background: none; color: inherit; font: inherit; cursor: pointer; border-radius: 3px; }
button.type:hover, button.type.open { background: var(--vscode-list-hoverBackground); }
button:focus-visible { outline: 1px solid var(--vscode-focusBorder); }
.name { font-family: var(--vscode-editor-font-family); color: var(--vscode-symbolIcon-classForeground, var(--vscode-foreground)); }
.summary { display: block; font-size: 12px; color: var(--vscode-descriptionForeground); overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
form { margin: 4px 0 10px; padding: 8px; border-radius: 3px; background: var(--vscode-editorWidget-background); display: grid; gap: 8px; }
form .usage { font-family: var(--vscode-editor-font-family); font-size: 12px; color: var(--vscode-descriptionForeground); overflow-wrap: anywhere; }
form label { display: grid; gap: 3px; font-size: 12px; }
form label.flag { display: flex; gap: 6px; align-items: flex-start; }
form .hint { color: var(--vscode-descriptionForeground); }
form .buttons { display: flex; gap: 6px; }
form button { padding: 4px 12px; border: 0; border-radius: 2px; font: inherit; cursor: pointer; color: var(--vscode-button-foreground); background: var(--vscode-button-background); }
form button:hover { background: var(--vscode-button-hoverBackground); }
.result { font-size: 12px; white-space: pre-wrap; }
.result.error { color: var(--vscode-errorForeground); }
.result a { cursor: pointer; }
.empty { color: var(--vscode-descriptionForeground); margin: 8px 2px; }
`;

/** The Make view: a search box and the types, drawn by its script from the list the extension sends. */
function makeHtml({ nonce, cspSource }) {
  return `<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src ${cspSource} 'unsafe-inline'; script-src 'nonce-${nonce}';">
<style>${MAKE_CSS}</style>
</head>
<body>
<label class="hidden" for="query">Search what kscript make can make</label>
<input id="query" type="search" placeholder="Search: model, migration, test, route">
<div id="types"><p class="empty">Loading what kscript make can make…</p></div>
<script nonce="${nonce}">
(function () {
  const vscode = acquireVsCodeApi();
  const input = document.getElementById('query');
  const list = document.getElementById('types');
  const state = vscode.getState() || {};
  let types = [];
  let open = state.open || null;
  let error = null;
  const results = {};
  function esc(s) { return String(s == null ? '' : s).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;'); }
  function matches(t, words) {
    const text = (t.type + ' ' + t.section + ' ' + (t.description || '')).toLowerCase();
    return words.every(function (w) { return text.indexOf(w) >= 0; });
  }
  function form(t) {
    let html = '<form data-type="' + esc(t.type) + '"><div class="usage">' + esc(t.usage) + '</div>';
    html += '<label>Name<input type="text" name="__name" required placeholder="' + esc((t.usage.split(' ')[3] || '<name>')) + '"></label>';
    (t.options || []).forEach(function (o) {
      if (o.flag) html += '<label class="flag"><input type="checkbox" name="' + esc(o.name) + '"><span>--' + esc(o.name) + ' <span class="hint">' + esc(o.description) + '</span></span></label>';
      else html += '<label>--' + esc(o.name) + ' <span class="hint">' + esc(o.description) + '</span><input type="text" name="' + esc(o.name) + '"></label>';
    });
    html += '<div class="buttons"><button type="submit">Make ' + esc(t.type) + '</button></div>';
    const r = results[t.type];
    if (r) {
      html += '<div class="result' + (r.ok ? '' : ' error') + '">' + esc(r.message);
      (r.files || []).forEach(function (f) { html += '\\n<a data-file="' + esc(f) + '">' + esc(f) + '</a>'; });
      html += '</div>';
    }
    return html + '</form>';
  }
  function draw() {
    if (error) { list.innerHTML = '<p class="empty">' + esc(error) + '</p>'; return; }
    const words = input.value.toLowerCase().split(/\\s+/).filter(Boolean);
    const shown = types.filter(function (t) { return matches(t, words); });
    if (!shown.length) { list.innerHTML = '<p class="empty">' + (types.length ? 'Nothing kscript make makes matches. Try model, page or test.' : 'Loading what kscript make can make…') + '</p>'; return; }
    let html = '';
    let section = null;
    shown.forEach(function (t) {
      if (t.section !== section) { section = t.section; html += '<div class="section">' + esc(section) + '</div>'; }
      html += '<button class="type' + (open === t.type ? ' open' : '') + '" data-type="' + esc(t.type) + '" aria-expanded="' + (open === t.type) + '"><span class="name">' + esc(t.type) + '</span><span class="summary" title="' + esc(t.description) + '">' + esc(t.description) + '</span></button>';
      if (open === t.type) html += form(t);
    });
    list.innerHTML = html;
    const name = list.querySelector('form input[name=__name]');
    if (name && document.activeElement !== input) name.focus();
  }
  input.value = state.query || '';
  input.addEventListener('input', function () { vscode.setState({ query: input.value, open: open }); draw(); });
  input.addEventListener('keydown', function (e) {
    if (e.key !== 'Enter') return;
    const first = list.querySelector('button.type');
    if (first) first.click();
  });
  list.addEventListener('click', function (e) {
    const file = e.target.closest('a[data-file]');
    if (file) { vscode.postMessage({ type: 'openFile', file: file.dataset.file }); return; }
    const b = e.target.closest('button.type');
    if (!b) return;
    open = open === b.dataset.type ? null : b.dataset.type;
    vscode.setState({ query: input.value, open: open });
    draw();
  });
  list.addEventListener('submit', function (e) {
    e.preventDefault();
    const f = e.target;
    const options = {};
    let name = '';
    Array.prototype.forEach.call(f.elements, function (el) {
      if (!el.name) return;
      if (el.name === '__name') name = el.value.trim();
      else options[el.name] = el.type === 'checkbox' ? el.checked : el.value;
    });
    if (!name) { f.querySelector('input[name=__name]').focus(); return; }
    results[f.dataset.type] = { ok: true, message: 'Making…' };
    draw();
    vscode.postMessage({ type: 'make', kind: f.dataset.type, name: name, options: options });
  });
  window.addEventListener('message', function (event) {
    const m = event.data;
    if (!m) return;
    if (m.type === 'types') { types = m.types || []; error = m.error || null; draw(); }
    if (m.type === 'made') { results[m.kind] = m; draw(); }
  });
  vscode.postMessage({ type: 'ready' });
})();
</script>
</body>
</html>`;
}

/**
 * Registers the Make view.
 * @param vscode the vscode API
 * @param context the extension context
 * @param kscript () => how to run kscript: { command, args } or { error }
 * @param run (command, args, cwd) => Promise<{ code, stdout, stderr }>, for tests
 */
function registerMake(vscode, context, kscript, run = runProcess) {
  let view;

  /** The project to make files in: the active file's, else the first workspace folder's, else that folder. */
  function folder() {
    const editor = vscode.window.activeTextEditor;
    const file = editor && editor.document.uri.scheme === 'file' ? editor.document.uri.fsPath : undefined;
    const workspace = vscode.workspace.workspaceFolders && vscode.workspace.workspaceFolders[0];
    const project = (file && projectOf(path.dirname(file))) || (workspace && projectOf(workspace.uri.fsPath));
    return project || (workspace && workspace.uri.fsPath) || (file && path.dirname(file));
  }

  async function kscriptRun(args, cwd) {
    const found = kscript();
    if (found.error) return { code: -1, stdout: '', stderr: found.error };
    return run(found.command, [...found.args, ...args], cwd);
  }

  let types = [];

  /** Reads the types from kscript (again), and sends them to the view when it is open. */
  async function loadTypes() {
    const { code, stdout, stderr } = await kscriptRun(['make', '--list', '--output', 'json', '--no-ansi'], folder());
    let error;
    types = [];
    if (code !== 0) {
      error = stderr.trim() || `kscript make --list stopped with code ${code}.`;
    } else {
      try {
        types = JSON.parse(stdout);
      } catch {
        error = "This kscript can't list what it makes for the editor. Update kscript to use the Make view.";
      }
    }
    if (view) view.webview.postMessage({ type: 'types', types, error });
    return types;
  }

  async function make(message) {
    const type = types.find((t) => t.type === message.kind);
    if (!type) return;
    const cwd = folder();
    const { code, stdout, stderr } = await kscriptRun(makeArgs(type, message.name, message.options || {}), cwd);
    const files = createdFiles(stdout);
    const text = (code === 0 ? stdout : stderr || stdout).trim().replace(/^\s*(INFO|ERROR)\s+/gm, '');
    view.webview.postMessage({ type: 'made', kind: type.type, ok: code === 0, files, message: code === 0 ? (files.length ? 'Made:' : text) : text });
    if (code === 0 && files.length) openFile(files[0], cwd);
  }

  async function openFile(file, cwd = folder()) {
    const full = path.isAbsolute(file) ? file : path.join(cwd, file);
    if (!fs.existsSync(full)) return;
    await vscode.window.showTextDocument(vscode.Uri.file(full));
  }

  const provider = {
    resolveWebviewView(webviewView) {
      view = webviewView;
      view.webview.options = { enableScripts: true };
      view.webview.html = makeHtml({ nonce: makeNonce(), cspSource: view.webview.cspSource });
      view.onDidDispose(() => { if (view === webviewView) view = undefined; });
      view.webview.onDidReceiveMessage(async (message) => {
        if (!message) return;
        if (message.type === 'ready') await loadTypes();
        if (message.type === 'make') await make(message);
        if (message.type === 'openFile') openFile(message.file);
      });
    },
  };

  context.subscriptions.push(
    vscode.window.registerWebviewViewProvider(MAKE_VIEW, provider, { webviewOptions: { retainContextWhenHidden: true } }),
    vscode.commands.registerCommand('kscript.make.refresh', loadTypes),
    // For tests: make a type as the form does.
    vscode.commands.registerCommand('kscript.make.run', async (kind, name, options) => {
      if (!types.length) await loadTypes();
      const type = types.find((t) => t.type === kind);
      if (!type) return undefined;
      const result = await kscriptRun(makeArgs(type, name, options || {}), folder());
      return { ...result, files: createdFiles(result.stdout), types: types.length };
    }),
  );
  return { loadTypes, make };
}

function runProcess(command, args, cwd) {
  return new Promise((resolve) => {
    cp.execFile(command, args, { cwd, maxBuffer: 16 * 1024 * 1024 }, (err, stdout, stderr) => {
      const code = err ? (typeof err.code === 'number' ? err.code : -1) : 0;
      resolve({ code, stdout: String(stdout || ''), stderr: String(stderr || (err && typeof err.code !== 'number' ? err.message : '')) });
    });
  });
}

module.exports = { registerMake, makeHtml, makeArgs, createdFiles, projectOf, MAKE_VIEW };
