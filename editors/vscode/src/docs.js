'use strict';

// The KScript docs in the editor. A Cmd/Ctrl-click on a built-in (Shape, echo, @now, ->count) shows its docs in a popup
// at the word, so nothing moves. "Open full page" opens the page as a tab with every example runnable, and the KScript
// Docs pane in the activity bar follows the editor: it shows the docs for the function, method, statement or type under
// the caret, and for the highlighted item while suggestions are open, and it searches the docs too. The language server
// holds the docs (the same ones `kscript docs` and `kscript mcp` serve), so this works offline and matches the installed
// kscript.

const POPUP_COMMAND = 'kscript.docs.popup';
const OPEN_COMMAND = 'kscript.docs.open';
const PANE_VIEW = 'kscript.docsPane';
const WORD = /(?:@|->)?[A-Za-z_][A-Za-z0-9_]*/;
// How long the caret rests on a name before the pane follows it, so moving through code doesn't flicker the pane.
const FOLLOW_DELAY = 300;
// A suggestion list counts as open for this long after its highlighted item last changed.
const SUGGESTION_HOLD = 600;
// The line a project's own function, method or type is declared on: what the pane shows its doc comment for.
const DECLARATION = /^\s*(?:override\s+)?(fn|type|model|enum|error|component)\b/;
// The "Open docs" link a hover ends with, which the pane leaves out: it is showing the docs already.
const DOCS_LINK = /\[Open docs\]\(command:kscript\.openDocs\?([^)]*)\)/;
const PREVIEW_LINES = 8;

/** A command link for Markdown: [text](command:id?args). */
function commandLink(text, command, args) {
  return `[${text}](command:${command}?${encodeURIComponent(JSON.stringify(args))})`;
}

/** The popup's Markdown: the name and what it is, its signature as KScript, the docs, and a link to the full page. */
function popupMarkdown(entry) {
  const lines = [`**${entry.title}** · ${entry.kind}  ${commandLink('Open full page', OPEN_COMMAND, [entry.name])}`, ''];
  if (entry.signature) lines.push('```kscript-code', entry.signature, '```', '');
  lines.push(entry.markdown.trim(), '', '---', '', `${commandLink('Open full page', OPEN_COMMAND, [entry.name])} to run the examples · Esc closes`);
  return lines.join('\n');
}

function escapeHtml(text) {
  return String(text ?? '').replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');
}

/** A random value for the page's Content-Security-Policy, so only the page's own scripts run. */
function makeNonce() {
  const chars = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789';
  let nonce = '';
  for (let i = 0; i < 32; i++) nonce += chars[Math.floor(Math.random() * chars.length)];
  return nonce;
}

// The docs site's colours follow the editor's theme, so the page looks like part of VS Code.
const THEME_CSS = `
:root, :root[data-theme="dark"], :root[data-theme="light"] {
  --bg: var(--vscode-editor-background);
  --bg-soft: var(--vscode-sideBar-background, var(--vscode-editor-background));
  --bg-code: var(--vscode-textCodeBlock-background, var(--vscode-editorWidget-background));
  --fg: var(--vscode-editor-foreground);
  --fg-soft: var(--vscode-descriptionForeground);
  --fg-faint: var(--vscode-disabledForeground, var(--vscode-descriptionForeground));
  --border: var(--vscode-panel-border, var(--vscode-widget-border, rgba(128,128,128,.35)));
  --accent: var(--vscode-textLink-foreground);
  --accent-soft: var(--vscode-editor-selectionHighlightBackground, transparent);
  --accent-fg: var(--vscode-button-foreground);
  --sans: var(--vscode-font-family);
  --mono: var(--vscode-editor-font-family);
}
body { background: var(--bg); font-size: 14px; }
main.doc { max-width: 860px; margin: 0 auto; padding: 20px 32px 48px; }
.entry-kind { display: inline-block; font-size: 12px; padding: 1px 8px; border-radius: 10px; background: var(--vscode-badge-background); color: var(--vscode-badge-foreground); }
.entry-title { font-family: var(--mono); margin: 8px 0 12px; }
.signature code { font-style: italic; }
.try .run { background: var(--vscode-button-background); color: var(--vscode-button-foreground); }
.try .run:hover { background: var(--vscode-button-hoverBackground); }
.ks-tip { position: fixed; z-index: 1000; max-width: calc(100vw - 8px); box-sizing: border-box; padding: 3px 7px; font: 12px/1.4 var(--vscode-font-family); color: var(--vscode-editorHoverWidget-foreground, var(--vscode-foreground)); background: var(--vscode-editorHoverWidget-background, var(--bg)); border: 1px solid var(--vscode-editorHoverWidget-border, var(--border)); border-radius: 3px; box-shadow: 0 2px 8px var(--vscode-widget-shadow, rgba(0,0,0,.3)); pointer-events: none; overflow-wrap: anywhere; }
.ks-tip[hidden] { display: none; }
`;

// In the page, the docs script's calls to /api/run and /api/convert go to the language server through the extension,
// and links open docs pages in the same tab (or the browser, for other sites).
const BRIDGE_JS = `
(function () {
  const vscode = acquireVsCodeApi();
  const waiting = new Map();
  let next = 0;
  window.fetch = function (path, options) {
    return new Promise(function (resolve) {
      const id = ++next;
      waiting.set(id, resolve);
      vscode.postMessage({ type: 'api', id: id, path: String(path), body: JSON.parse((options && options.body) || '{}') });
    });
  };
  window.addEventListener('message', function (event) {
    const message = event.data;
    if (!message || message.type !== 'api' || !waiting.has(message.id)) return;
    const resolve = waiting.get(message.id);
    waiting.delete(message.id);
    resolve({ status: message.status, json: function () { return Promise.resolve(message.body); } });
  });
  document.addEventListener('click', function (event) {
    const link = event.target.closest('a[href]');
    if (!link) return;
    const href = link.getAttribute('href');
    if (href.startsWith('#')) return;
    event.preventDefault();
    vscode.postMessage({ type: 'open', href: href });
  });

  // A button's tooltip, drawn inside the view: a narrow pane cut the browser's own tooltip off at its edge.
  const tip = document.createElement('div');
  tip.className = 'ks-tip';
  tip.setAttribute('role', 'tooltip');
  tip.hidden = true;
  document.body.appendChild(tip);
  let tipped;
  function hideTip() { tip.hidden = true; tipped = undefined; }
  function showTip(el) {
    if (el.hasAttribute('title')) {
      el.dataset.tip = el.getAttribute('title');
      el.removeAttribute('title');
    }
    if (!el.dataset.tip) return hideTip();
    tipped = el;
    tip.textContent = el.dataset.tip;
    tip.hidden = false;
    const box = el.getBoundingClientRect();
    const width = tip.offsetWidth, height = tip.offsetHeight;
    const left = Math.max(4, Math.min(box.left + box.width / 2 - width / 2, window.innerWidth - width - 4));
    const below = box.bottom + 6;
    tip.style.left = left + 'px';
    tip.style.top = (below + height > window.innerHeight - 4 ? Math.max(4, box.top - height - 6) : below) + 'px';
  }
  document.addEventListener('mouseover', function (event) {
    const el = event.target.closest && event.target.closest('[title], [data-tip]');
    if (el === tipped) return;
    if (el) showTip(el); else hideTip();
  });
  document.addEventListener('focusin', function (event) {
    const el = event.target.closest && event.target.closest('[title], [data-tip]');
    if (el && event.target.matches(':focus-visible')) showTip(el); else hideTip();
  });
  document.addEventListener('mouseleave', hideTip);
  document.addEventListener('click', hideTip, true);
  window.addEventListener('scroll', hideTip, true);
})();
`;

/**
 * The method a docs link points at, as the docs name it (any->is_a, number[]->sum), or undefined for any other link.
 * The reference links a method as /reference/methods/<type>#m-<name>, its name with - for _.
 */
function methodOfLink(href) {
  const match = /^\/reference\/methods\/([a-z0-9_-]+)#m-([a-z0-9-]+)$/.exec(String(href || ''));
  if (!match) return undefined;
  return `${match[1].replace(/-list$/, '[]')}->${match[2].replace(/-/g, '_')}`;
}

/** The full page: the docs site's stylesheet and script, the entry, and every example a playground. */
function pageHtml(entry, assets, { nonce, cspSource, dark, format }) {
  const signature = entry.signature
    ? `<div class="code signature" data-lang="kscript"><pre><code>${escapeHtml(entry.signature)}</code></pre></div>`
    : '';
  return `<!DOCTYPE html>
<html lang="en" data-theme="${dark ? 'dark' : 'light'}" data-format="${format === 'xml' ? 'xml' : 'kscript'}">
<head>
<meta charset="utf-8">
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src ${cspSource} 'unsafe-inline'; img-src ${cspSource} data:; script-src 'nonce-${nonce}';">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>${escapeHtml(entry.title)}</title>
<style>${assets.css || ''}</style>
<style>${THEME_CSS}</style>
</head>
<body>
<main class="doc">
<span class="entry-kind">${escapeHtml(entry.kind)}</span>
<h1 class="entry-title">${escapeHtml(entry.title)}</h1>
${signature}
${entry.html}
</main>
<script nonce="${nonce}">${BRIDGE_JS}</script>
<script nonce="${nonce}">${assets.js || ''}</script>
</body>
</html>`;
}

// The pane's own look, over the docs site's stylesheet when a page is showing.
const PANE_CSS = `
html, body { background: transparent; }
body { padding: 0 8px 12px; color: var(--vscode-foreground); font-family: var(--vscode-font-family); font-size: var(--vscode-font-size); }
label.hidden { position: absolute; left: -9999px; }
input { width: 100%; box-sizing: border-box; margin: 8px 0 6px; padding: 4px 6px; color: var(--vscode-input-foreground); background: var(--vscode-input-background); border: 1px solid var(--vscode-input-border, transparent); outline-color: var(--vscode-focusBorder); }
.follow { display: flex; align-items: center; gap: 6px; margin: 0 0 8px; padding-bottom: 8px; border-bottom: 1px solid var(--vscode-panel-border, rgba(128,128,128,.35)); font-size: 12px; color: var(--vscode-descriptionForeground); }
.follow .dot { width: 7px; height: 7px; border-radius: 50%; background: var(--vscode-testing-iconPassed, #4fc38a); flex: none; }
.follow.paused .dot { background: var(--vscode-descriptionForeground); }
.follow .status { flex: 1; }
.follow button, .actions button { padding: 2px 8px; color: var(--vscode-button-secondaryForeground); background: var(--vscode-button-secondaryBackground); border: 0; border-radius: 2px; font: inherit; cursor: pointer; }
.follow button:hover, .actions button:hover { background: var(--vscode-button-secondaryHoverBackground); }
.group { margin: 10px 0 2px; font-size: 11px; font-weight: 700; text-transform: uppercase; color: var(--vscode-descriptionForeground); }
button.result { display: block; width: 100%; text-align: left; padding: 4px 6px; border: 0; background: none; color: inherit; font: inherit; cursor: pointer; border-radius: 3px; }
button.result:hover, button.result:focus { background: var(--vscode-list-hoverBackground); outline: none; }
button:focus-visible { outline: 1px solid var(--vscode-focusBorder); }
.name { font-family: var(--vscode-editor-font-family); color: var(--vscode-symbolIcon-classForeground, var(--vscode-foreground)); }
.kind { margin-left: 6px; font-size: 11px; color: var(--vscode-descriptionForeground); }
.summary { display: block; font-size: 12px; color: var(--vscode-descriptionForeground); overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.empty { color: var(--vscode-descriptionForeground); margin: 8px 2px; }
html, body { overflow-x: hidden; }
main.doc.pane-doc { max-width: none; margin: 0; padding: 0 2px 16px; font-size: 13px; line-height: 1.55; overflow-wrap: break-word; }
main.doc.pane-doc p { margin: 0 0 10px; }
main.doc.pane-doc .try, main.doc.pane-doc .code { margin: 0 0 12px; }
main.doc.pane-doc .table { overflow-x: auto; }
main.doc.pane-doc .signature pre { white-space: pre-wrap; }
main.doc.pane-doc .editor { font-size: 12.5px; }
main.doc.pane-doc .editor pre, main.doc.pane-doc .editor textarea { padding: 10px 12px; white-space: pre-wrap; overflow-wrap: anywhere; }
main.doc.pane-doc .entry-title { font-size: 18px; margin: 6px 0 8px; }
main.doc.pane-doc h2 { font-size: 14px; }
.own pre, .own code { font-family: var(--vscode-editor-font-family); }
.own pre { padding: 8px 10px; overflow-x: auto; background: var(--vscode-textCodeBlock-background); border-radius: 3px; }
.own .first pre code:first-child { font-style: italic; }
.defined { margin: 14px 0 6px; font-size: 12px; color: var(--vscode-descriptionForeground); }
.hint { font-size: 12px; color: var(--vscode-descriptionForeground); }
.actions { display: flex; gap: 6px; margin-top: 12px; }
body.searching main.doc, body:not(.searching) #results { display: none; }
`;

/** What the pane shows for a built-in: the docs entry, as the full page shows it, with its examples runnable. */
function builtInHtml(entry) {
  const signature = entry.signature
    ? `<div class="code signature" data-lang="kscript"><pre><code>${escapeHtml(entry.signature)}</code></pre></div>`
    : '';
  return `<main class="doc pane-doc">
<span class="entry-kind">${escapeHtml(entry.kind)}</span>
<h1 class="entry-title">${escapeHtml(entry.title)}</h1>
${signature}
${entry.html}
<div class="actions"><button data-open="${escapeHtml(entry.name)}">Open full page</button></div>
</main>`;
}

/**
 * What the pane shows for the project's own function, method or type: its hover (the signature and /// doc comment,
 * already rendered), where it is declared and its first lines, and Go to definition.
 */
function ownHtml(own) {
  const where = own.where
    ? `<div class="defined">Defined in ${escapeHtml(own.where)}</div>
<div class="code" data-lang="kscript"><pre><code>${escapeHtml(own.preview)}</code></pre></div>
<div class="actions"><button data-goto="${escapeHtml(JSON.stringify(own.location))}">Go to definition</button></div>`
    : '';
  const hint = own.documented ? '' : '<p class="hint">No doc comment yet. Write /// above it and it shows here.</p>';
  return `<main class="doc pane-doc own">
<span class="entry-kind">${escapeHtml(own.kind)}</span>
<h1 class="entry-title">${escapeHtml(own.title)}</h1>
<div class="first">${own.html}</div>
${hint}
${where}
</main>`;
}

const INTRO = 'Put the caret on a function, method, statement or type to see its docs here, or search for one. Click a result to open its page.';

/**
 * The KScript Docs pane: a search box, what it is following, and the docs it shows (or the search results while there
 * is a query). Each change of what it shows draws it again; the query is kept across that in the webview's state.
 * @param shown { status, paused, body, assets } or nothing for the empty pane
 */
function paneHtml({ nonce, cspSource, shown, dark = true }) {
  const assets = (shown && shown.assets) || {};
  const status = shown ? shown.status : 'Following the caret';
  const body = shown && shown.body ? shown.body : `<main class="doc pane-doc"><p class="empty">${INTRO}</p></main>`;
  const button = shown && shown.paused ? '<button id="follow">Follow</button>' : '<button id="pin" title="Keep this page while you work">Pin</button>';
  return `<!DOCTYPE html>
<html lang="en" data-theme="${dark ? 'dark' : 'light'}" data-format="kscript">
<head>
<meta charset="utf-8">
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src ${cspSource} 'unsafe-inline'; img-src ${cspSource} data:; script-src 'nonce-${nonce}';">
<style>${assets.css || ''}</style>
<style>${THEME_CSS}</style>
<style>${PANE_CSS}</style>
</head>
<body>
<label class="hidden" for="query">Search the KScript docs</label>
<input id="query" type="search" placeholder="Search docs: Shape, echo, ->convert">
<div class="follow${shown && shown.paused ? ' paused' : ''}"><span class="dot"></span><span class="status" id="status">${escapeHtml(status)}</span>${button}</div>
<div id="results"></div>
${body}
<script nonce="${nonce}">${BRIDGE_JS}</script>
<script nonce="${nonce}">
(function () {
  const vscode = acquireVsCodeApi();
  const input = document.getElementById('query');
  const results = document.getElementById('results');
  const state = vscode.getState() || {};
  let timer;
  function esc(s) { return String(s == null ? '' : s).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;'); }
  function searching() { document.body.classList.toggle('searching', !!input.value.trim()); }
  input.value = state.query || '';
  searching();
  input.addEventListener('input', function () {
    searching();
    clearTimeout(timer);
    timer = setTimeout(function () { vscode.setState({ query: input.value }); vscode.postMessage({ type: 'search', query: input.value }); }, 120);
  });
  input.addEventListener('keydown', function (e) {
    if (e.key === 'ArrowDown') { const first = results.querySelector('button'); if (first) { first.focus(); e.preventDefault(); } }
    if (e.key === 'Enter') { const first = results.querySelector('button'); if (first) first.click(); }
  });
  results.addEventListener('keydown', function (e) {
    const b = e.target.closest('button');
    if (!b) return;
    const all = Array.from(results.querySelectorAll('button'));
    const i = all.indexOf(b);
    if (e.key === 'ArrowDown' && all[i + 1]) { all[i + 1].focus(); e.preventDefault(); }
    if (e.key === 'ArrowUp') { (all[i - 1] || input).focus(); e.preventDefault(); }
  });
  document.addEventListener('click', function (e) {
    const b = e.target.closest('button');
    if (!b) return;
    if (b.classList.contains('result')) vscode.postMessage({ type: 'open', name: b.dataset.name });
    else if (b.dataset.open) vscode.postMessage({ type: 'open', name: b.dataset.open });
    else if (b.dataset.goto) vscode.postMessage({ type: 'goto', location: JSON.parse(b.dataset.goto) });
    else if (b.id === 'pin') vscode.postMessage({ type: 'pin' });
    else if (b.id === 'follow') {
      input.value = '';
      vscode.setState({ query: '' });
      searching();
      vscode.postMessage({ type: 'follow' });
    }
  });
  window.addEventListener('message', function (event) {
    const m = event.data;
    if (m && m.type === 'status') document.getElementById('status').textContent = m.status;
    if (!m || m.type !== 'results' || m.query !== input.value) return;
    if (!m.query.trim()) { results.innerHTML = ''; return; }
    if (!m.results.length) { results.innerHTML = '<p class="empty">Nothing in the docs matches. Try a type, statement or method name.</p>'; return; }
    let html = '';
    m.groups.forEach(function (group) {
      html += '<div class="group">' + esc(group.title) + '</div>';
      group.items.forEach(function (r) {
        html += '<button class="result" data-name="' + esc(r.name) + '" title="' + esc(r.summary) + '"><span class="name">' + esc(r.title) + '</span><span class="kind">' + esc(r.kind) + '</span><span class="summary">' + esc(r.summary) + '</span></button>';
      });
    });
    results.innerHTML = html;
  });
  if (input.value) vscode.postMessage({ type: 'search', query: input.value });
})();
</script>
<script nonce="${nonce}">${assets.js || ''}</script>
</body>
</html>`;
}

/** Text without snippet placeholders: what a suggestion inserts, as VS Code reports the highlighted one. */
function insertedText(item) {
  const text = item.insertText;
  if (typeof text === 'string') return text;
  if (text && typeof text.value === 'string') return text.value.replace(/\$\{\d+(?::([^}]*))?\}|\$\d+/g, (m, inner) => inner || '');
  return itemLabel(item);
}

function itemLabel(item) {
  return typeof item.label === 'string' ? item.label : item.label.label;
}

/** The suggestion VS Code has highlighted, from the text it says that suggestion would insert. */
function matchSuggestion(items, text) {
  if (!items || !text) return undefined;
  return items.find((item) => insertedText(item) === text)
    || items.find((item) => itemLabel(item) === text)
    || items.find((item) => text.startsWith(itemLabel(item) + '('));
}

/** A declaration's first lines, to the line that closes it, as the pane previews them. */
function declarationPreview(lines) {
  const indent = (line) => line.length - line.trimStart().length;
  const first = lines[0] || '';
  const taken = [];
  for (const line of lines) {
    taken.push(line);
    if (taken.length > 1 && line.trim() === '}' && indent(line) <= indent(first)) break;
    if (taken.length === 1 && !first.trimEnd().endsWith('{')) break;
    if (taken.length === PREVIEW_LINES) {
      taken.push(' '.repeat(indent(first) + 2) + '...');
      break;
    }
  }
  const strip = indent(first);
  return taken.map((line) => line.slice(Math.min(strip, indent(line)))).join('\n');
}

/** What the pane calls a declaration: Your method (a fn inside a type), Your function, Your type and so on. */
function ownKind(line) {
  const match = DECLARATION.exec(line);
  if (!match) return undefined;
  if (match[1] === 'fn') return /^\s/.test(line) ? 'Your method' : 'Your function';
  return `Your ${match[1]}`;
}

/** Search results grouped as the pane lists them: names first, then guides. */
function groupResults(results) {
  const names = results.filter((r) => !String(r.name).startsWith('/'));
  const guides = results.filter((r) => String(r.name).startsWith('/'));
  const groups = [];
  if (names.length) groups.push({ title: 'Reference', items: names });
  if (guides.length) groups.push({ title: 'Guides', items: guides });
  return groups;
}

/**
 * Registers the popup, the full page and the pane. Returns the middleware the language client uses: the popup shows
 * in place of the usual hover for the word that was clicked, a built-in's definition is beside the word (so Cmd shows
 * the underline only while it is held, and the click shows the popup), document links are left out (VS Code underlines
 * those all the time), and the suggestions are remembered so the pane can show the highlighted one.
 * @param vscode the vscode API
 * @param context the extension context
 * @param getClient () => the running language client, or undefined
 */
function registerDocs(vscode, context, getClient) {
  let popup; // { uri, range, entry }: the word whose docs the next hover there shows
  let jump; // { uri, range, name }: the built-in a Cmd-click or Go to Definition is about to land on
  let panel;
  let assets;
  let paneView;
  let shownKey; // what the pane shows: 'builtin:<name>' or 'own:<uri>:<line>'
  let shown; // the pane's status, body and assets, kept to draw it again when its pin changes
  let pinned = false;
  let searching = false;
  let caretTimer;
  let lastSuggestion = 0;
  let suggestions = []; // the last suggestion list, to find the highlighted item in

  const request = async (method, params) => {
    const client = getClient();
    if (!client) throw new Error('The KScript language server is not running.');
    return client.sendRequest(method, params);
  };

  async function showPopup(name, uri, line, character) {
    const editor = vscode.window.visibleTextEditors.find((e) => e.document.uri.toString() === uri) || vscode.window.activeTextEditor;
    if (!editor) return;
    const entry = await request('kscript/docs', { name });
    if (!entry) {
      vscode.window.setStatusBarMessage(`The KScript docs have nothing on ${name}.`, 4000);
      return;
    }
    const position = new vscode.Position(line, character);
    const range = editor.document.getWordRangeAtPosition(position, WORD) || new vscode.Range(position, position);
    popup = { uri: editor.document.uri.toString(), range, entry };
    // The hover shows where the caret is: put it on the word that was clicked, where the click put it anyway.
    editor.selection = new vscode.Selection(range.start, range.start);
    await vscode.commands.executeCommand('editor.action.showHover', { focus: 'noAutoFocus' });
  }

  /** Hover middleware: the popup for the clicked word, else the usual hover. */
  function provideHover(document, position, token, next) {
    if (popup && popup.uri === document.uri.toString() && popup.range.contains(position)) {
      const markdown = new vscode.MarkdownString(popupMarkdown(popup.entry));
      markdown.isTrusted = { enabledCommands: [OPEN_COMMAND] };
      return new vscode.Hover(markdown, popup.range);
    }
    popup = undefined;
    return next(document, position, token);
  }

  async function openPage(name) {
    if (!name) return;
    name = methodOfLink(name) || name;
    const entry = await request('kscript/docs', { name });
    if (!entry) {
      vscode.window.showInformationMessage(`The KScript docs have nothing on ${name}.`);
      return;
    }
    assets = assets || (await request('kscript/docsAssets', {})) || {};
    if (!panel) {
      panel = vscode.window.createWebviewPanel('kscript.docsPage', entry.title, vscode.ViewColumn.Active, { enableScripts: true, retainContextWhenHidden: true });
      panel.iconPath = { light: vscode.Uri.joinPath(context.extensionUri, 'icons', 'docs-light.svg'), dark: vscode.Uri.joinPath(context.extensionUri, 'icons', 'docs-dark.svg') };
      panel.onDidDispose(() => { panel = undefined; }, null, context.subscriptions);
      panel.webview.onDidReceiveMessage((message) => pageMessage(message), null, context.subscriptions);
    }
    panel.title = `${entry.title} · KScript Docs`;
    panel.webview.html = pageHtml(entry, assets, { nonce: makeNonce(), cspSource: panel.webview.cspSource, dark: isDark() });
    panel.reveal(undefined, false);
  }

  async function pageMessage(message, webview = panel && panel.webview) {
    if (!message || !webview) return;
    if (message.type === 'open') {
      const href = String(message.href || '');
      if (/^https?:/i.test(href)) vscode.env.openExternal(vscode.Uri.parse(href));
      else if (href.startsWith('/')) openPage(href);
      return;
    }
    if (message.type !== 'api') return;
    let body;
    try {
      if (message.path === '/api/run') body = await request('kscript/runExample', { code: message.body.code, format: message.body.format, input: message.body.input });
      else if (message.path === '/api/convert') body = await request('kscript/convertExample', { code: message.body.code, to: message.body.to });
      else body = { error: 'There is no such API.' };
    } catch (err) {
      body = { error: err && err.message ? err.message : String(err) };
    }
    const status = body && body.error && body.output === undefined && body.code === undefined ? 422 : 200;
    webview.postMessage({ type: 'api', id: message.id, status, body });
  }

  const isDark = () => vscode.window.activeColorTheme.kind !== vscode.ColorThemeKind.Light && vscode.window.activeColorTheme.kind !== vscode.ColorThemeKind.HighContrastLight;
  const isKScript = (document) => document && (document.languageId === 'kscript' || document.languageId === 'kscript-code')
    && (document.uri.scheme === 'file' || document.uri.scheme === 'untitled');
  const at = (document, position) => ({ textDocument: { uri: document.uri.toString() }, position: { line: position.line, character: position.character } });
  const toRange = (r) => new vscode.Range(r.start.line, r.start.character, r.end.line, r.end.character);

  /** Draws the pane again with what it shows, its status and its pin. */
  function drawPane() {
    if (!paneView) return;
    const status = pinned ? 'Pinned' : shown ? shown.status : 'Following the caret';
    paneView.webview.html = paneHtml({ nonce: makeNonce(), cspSource: paneView.webview.cspSource, dark: isDark(), shown: shown ? { ...shown, status, paused: pinned } : (pinned ? { status, paused: true } : undefined) });
  }

  const following = () => paneView && paneView.visible && !pinned && !searching;

  /** Shows a built-in's docs entry, or the project's own declaration, unless the pane already shows it. */
  async function showInPane(target, status) {
    if (!target || !following()) return;
    if (target.key === shownKey) {
      if (shown && shown.status !== status) paneView.webview.postMessage({ type: 'status', status });
      if (shown) shown.status = status;
      return;
    }
    let body;
    if (target.name) {
      const entry = await request('kscript/docs', { name: target.name });
      if (!entry) return;
      assets = assets || (await request('kscript/docsAssets', {})) || {};
      body = builtInHtml(entry);
    } else {
      body = ownHtml(target.own);
    }
    if (!following()) return;
    shownKey = target.key;
    shown = { status, body, assets };
    drawPane();
  }

  /** Shows a built-in the pane's own links lead to (a related method), pinned so the caret doesn't move it on. */
  async function showPinned(name) {
    const entry = await request('kscript/docs', { name });
    if (!entry || !paneView) return;
    assets = assets || (await request('kscript/docsAssets', {})) || {};
    pinned = true;
    shownKey = `builtin:${name}`;
    shown = { status: 'Pinned', body: builtInHtml(entry), assets };
    drawPane();
  }

  async function renderMarkdown(markdown) {
    const text = String(markdown || '').replace(DOCS_LINK, '').trim();
    try {
      const html = await vscode.commands.executeCommand('markdown.api.render', text);
      if (typeof html === 'string') return html;
    } catch {
      // The built-in Markdown extension is turned off: show the text as it is.
    }
    return `<pre>${escapeHtml(text)}</pre>`;
  }

  /**
   * The project's own function, method or type declared at a place, as the pane shows it: its hover there (signature
   * and /// comment), its first lines, and where it is. Undefined when what is there isn't a declaration (a variable).
   */
  async function ownAt(uri, position, written) {
    const document = await vscode.workspace.openTextDocument(vscode.Uri.parse(uri));
    const line = document.lineAt(position.line).text;
    const kind = ownKind(line);
    if (!kind) return undefined;
    const hover = await request('textDocument/hover', at(document, position));
    const markdown = hover && hover.contents ? (hover.contents.value ?? hover.contents) : '';
    const lines = [];
    for (let n = position.line; n < Math.min(document.lineCount, position.line + PREVIEW_LINES + 1); n++) lines.push(document.lineAt(n).text);
    const name = written || (/(?:fn|type|model|enum|error|component)\s+([A-Za-z_][A-Za-z0-9_]*)/.exec(line) || [])[1] || '';
    const title = kind === 'Your method' ? `->${name}()` : kind === 'Your function' ? `${name}()` : name;
    const comment = position.line > 0 && /^\s*\/\/\//.test(document.lineAt(position.line - 1).text);
    return {
      key: `own:${uri}:${position.line}`,
      own: {
        kind,
        title,
        html: await renderMarkdown(markdown),
        documented: comment,
        where: `${vscode.workspace.asRelativePath(document.uri)}, line ${position.line + 1}`,
        preview: declarationPreview(lines),
        location: { uri, line: position.line, character: position.character },
      },
    };
  }

  /** What the pane shows for the caret: the built-in there, or the project's own declaration it refers to. */
  async function targetAt(document, position) {
    const builtIn = await request('kscript/docsAt', at(document, position));
    if (builtIn) return { key: `builtin:${builtIn.name}`, name: builtIn.name };
    const found = await request('textDocument/definition', at(document, position));
    const location = Array.isArray(found) ? found[0] : found;
    if (!location) return undefined;
    const uri = location.targetUri || location.uri;
    const range = location.targetSelectionRange || location.range;
    return ownAt(uri, range.start);
  }

  async function followCaret(editor) {
    if (!editor || !isKScript(editor.document) || !following()) return;
    if (Date.now() - lastSuggestion < SUGGESTION_HOLD) return;
    const position = editor.selection.active;
    try {
      const target = await targetAt(editor.document, position);
      if (editor.selection.active.isEqual(position)) await showInPane(target, `Following the caret · line ${position.line + 1}`);
    } catch {
      // The server is starting or stopped: the pane keeps what it shows.
    }
  }

  /** The highlighted suggestion: its docs entry for a built-in, or the project's own declaration of it. */
  async function followSuggestion(document, selected) {
    lastSuggestion = Date.now();
    clearTimeout(caretTimer);
    if (!following()) return;
    const status = 'Following the suggestion list · ↑ ↓ to change';
    try {
      const range = { start: { line: selected.range.start.line, character: selected.range.start.character }, end: { line: selected.range.end.line, character: selected.range.end.character } };
      const found = await request('kscript/docsForSuggestion', { textDocument: { uri: document.uri.toString() }, range, text: selected.text });
      if (found && found.name) {
        await showInPane({ key: `builtin:${found.name}`, name: found.name }, status);
        return;
      }
      const own = found && found.definition && (await ownAt(found.definition.uri, found.definition.range.start));
      if (own) {
        await showInPane(own, status);
        return;
      }
      // Anything else with documentation of its own (a keyword, a value): show that.
      const item = matchSuggestion(suggestions, selected.text);
      const documentation = item && item.documentation && (item.documentation.value ?? item.documentation);
      if (documentation) {
        await showInPane({ key: `item:${itemLabel(item)}`, own: { kind: item.detail || 'Suggestion', title: itemLabel(item), html: await renderMarkdown(documentation), documented: true } }, status);
      }
    } catch {
      // The server is starting or stopped, or the text changed: the pane keeps what it shows.
    }
  }

  const pane = {
    resolveWebviewView(view) {
      paneView = view;
      view.webview.options = { enableScripts: true };
      drawPane();
      view.onDidDispose(() => { if (paneView === view) paneView = undefined; });
      view.onDidChangeVisibility(() => { if (view.visible) followCaret(vscode.window.activeTextEditor); });
      view.webview.onDidReceiveMessage(async (message) => {
        if (!message) return;
        if (message.type === 'open' && message.name) openPage(message.name);
        if (message.type === 'open' && message.href && methodOfLink(message.href)) showPinned(methodOfLink(message.href));
        else if (message.type === 'open' && message.href) pageMessage(message, view.webview);
        if (message.type === 'api') pageMessage(message, view.webview);
        if (message.type === 'goto') {
          const { uri, line, character } = message.location;
          const editor = await vscode.window.showTextDocument(vscode.Uri.parse(uri));
          editor.selection = new vscode.Selection(line, character, line, character);
          editor.revealRange(new vscode.Range(line, character, line, character), vscode.TextEditorRevealType.InCenterIfOutsideViewport);
        }
        if (message.type === 'pin') {
          pinned = true;
          drawPane();
        }
        if (message.type === 'follow') {
          pinned = false;
          searching = false;
          shownKey = undefined;
          drawPane();
          followCaret(vscode.window.activeTextEditor);
        }
        if (message.type === 'search') {
          searching = !!message.query.trim();
          let results = [];
          try {
            results = searching ? (await request('kscript/searchDocs', { query: message.query, limit: 30 })) || [] : [];
          } catch {
            results = [];
          }
          view.webview.postMessage({ type: 'results', query: message.query, results, groups: groupResults(results) });
          if (!searching) followCaret(vscode.window.activeTextEditor);
        }
      });
    },
  };

  /** Definition middleware: a built-in has no source, so its definition is a place by the word, which a click turns into the popup. */
  async function provideDefinition(document, position, token, next) {
    const found = await next(document, position, token);
    if (found && (!Array.isArray(found) || found.length)) return found;
    let builtIn;
    try {
      builtIn = await request('kscript/docsAt', at(document, position));
    } catch {
      return found;
    }
    if (!builtIn) return found;
    const range = toRange(builtIn.range);
    // The definition is just past the word: inside it, VS Code would take the click as one on a definition and look
    // for references instead, and an empty range shows no preview while Cmd is held. Landing there is the click.
    const after = range.end.character < document.lineAt(range.end.line).text.length
      ? range.end.translate(0, 1)
      : range.end.line + 1 < document.lineCount ? new vscode.Position(range.end.line + 1, 0) : range.end;
    jump = { uri: document.uri.toString(), range, at: after, name: builtIn.name };
    return [{ originSelectionRange: range, targetUri: document.uri, targetRange: new vscode.Range(after, after), targetSelectionRange: new vscode.Range(after, after) }];
  }

  /** Completion middleware: keeps the list so the highlighted suggestion can be found by what it inserts. */
  async function provideCompletionItem(document, position, context, token, next) {
    const result = await next(document, position, context, token);
    if (result) suggestions = Array.isArray(result) ? result : result.items || [];
    return result;
  }

  // VS Code tells inline suggestion providers which item the suggestion list has highlighted, each time it changes:
  // this one suggests nothing, and only listens.
  const highlighted = {
    provideInlineCompletionItems(document, position, context) {
      if (context.selectedCompletionInfo && isKScript(document)) followSuggestion(document, context.selectedCompletionInfo);
      return undefined;
    },
  };

  context.subscriptions.push(
    vscode.commands.registerCommand(POPUP_COMMAND, showPopup),
    vscode.commands.registerCommand(OPEN_COMMAND, openPage),
    vscode.commands.registerCommand('kscript.docs.search', () => vscode.commands.executeCommand(`${PANE_VIEW}.focus`)),
    vscode.window.registerWebviewViewProvider(PANE_VIEW, pane, { webviewOptions: { retainContextWhenHidden: true } }),
    vscode.languages.registerInlineCompletionItemProvider([{ language: 'kscript' }, { language: 'kscript-code' }], highlighted),
    vscode.window.onDidChangeTextEditorSelection((event) => {
      const uri = event.textEditor.document.uri.toString();
      // Go to Definition on a built-in lands just past the word (a click or a key moving there is not that): show its docs.
      if (jump && uri === jump.uri && event.kind !== vscode.TextEditorSelectionChangeKind.Mouse && event.kind !== vscode.TextEditorSelectionChangeKind.Keyboard
        && event.selections.length === 1 && event.selections[0].isEmpty && event.selections[0].active.isEqual(jump.at)) {
        const { name, range } = jump;
        jump = undefined;
        showPopup(name, uri, range.start.line, range.start.character);
      }
      if (popup && uri === popup.uri && !event.selections.some((s) => popup.range.contains(s.active))) popup = undefined;
      if (isKScript(event.textEditor.document)) {
        clearTimeout(caretTimer);
        caretTimer = setTimeout(() => followCaret(event.textEditor), FOLLOW_DELAY);
      }
    }),
    vscode.window.onDidChangeActiveTextEditor((editor) => followCaret(editor)),
    vscode.workspace.onDidChangeTextDocument((event) => {
      if (popup && event.document.uri.toString() === popup.uri && event.contentChanges.length) popup = undefined;
    }),
  );

  // What the pane shows, for tests: its status and the title it shows.
  const paneState = () => ({ key: shownKey, status: pinned ? 'Pinned' : shown && shown.status, visible: !!(paneView && paneView.visible) });
  context.subscriptions.push(vscode.commands.registerCommand('kscript.docs.paneState', paneState));

  return { provideHover, provideDefinition, provideCompletionItem, provideDocumentLinks: () => [], showPopup, openPage, pageMessage, followCaret };
}

module.exports = {
  registerDocs, popupMarkdown, pageHtml, paneHtml, builtInHtml, ownHtml, groupResults, commandLink, escapeHtml, methodOfLink,
  matchSuggestion, declarationPreview, ownKind, POPUP_COMMAND, OPEN_COMMAND, PANE_VIEW,
};
