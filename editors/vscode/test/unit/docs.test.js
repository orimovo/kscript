'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const {
  popupMarkdown, pageHtml, paneHtml, builtInHtml, ownHtml, groupResults, commandLink, escapeHtml, matchSuggestion,
  declarationPreview, ownKind, methodOfLink, OPEN_COMMAND,
} = require('../../src/docs');

const shape = {
  name: 'Shape',
  title: 'Shape',
  kind: 'error type',
  signature: 'error Shape extends Type',
  markdown: 'Thrown when a value does not fit its type.\n\n```kscript-code\necho 1\n```\n',
  html: '<p>Thrown when a value does not fit its type.</p><pre class="try">echo 1</pre>',
};

test('a command link carries its arguments as encoded JSON', () => {
  const link = commandLink('Open full page', OPEN_COMMAND, ['list->count']);
  assert.equal(link, '[Open full page](command:kscript.docs.open?%5B%22list-%3Ecount%22%5D)');
  const args = JSON.parse(decodeURIComponent(link.match(/\?(.*)\)$/)[1]));
  assert.deepEqual(args, ['list->count']);
});

test('the popup shows the name, what it is, the signature as KScript, the docs and the full page link', () => {
  const markdown = popupMarkdown(shape);
  const lines = markdown.split('\n');
  assert.match(lines[0], /^\*\*Shape\*\* · error type {2}\[Open full page\]\(command:kscript\.docs\.open\?/);
  assert.ok(markdown.includes('```kscript-code\nerror Shape extends Type\n```'), 'the signature is coloured as KScript');
  assert.ok(markdown.includes('Thrown when a value does not fit its type.'));
  assert.match(lines.at(-1), /to run the examples · Esc closes$/);
});

test('a popup with no signature has no empty code block', () => {
  const markdown = popupMarkdown({ ...shape, signature: null, kind: 'statement', name: 'echo', title: 'echo' });
  assert.ok(!markdown.includes('```kscript-code\n\n'), markdown);
  assert.ok(!markdown.includes('null'), markdown);
});

test('the full page only runs its own scripts and the docs site script', () => {
  const html = pageHtml(shape, { css: 'body{}', js: 'window.docs=1;' }, { nonce: 'abc123', cspSource: 'vscode-resource:', dark: true });
  assert.match(html, /Content-Security-Policy" content="default-src 'none'; [^"]*script-src 'nonce-abc123'/);
  const scripts = html.match(/<script[^>]*>/gi);
  assert.ok(scripts.length >= 2 && scripts.every((s) => s.includes('nonce="abc123"')), 'every script carries the nonce: ' + scripts);
  assert.ok(html.includes('window.docs=1;'), 'the docs site script makes the examples runnable');
  assert.ok(html.includes('<pre class="try">echo 1</pre>'), 'the entry HTML is on the page');
  assert.ok(html.includes('<title>Shape</title>'));
});

test('the full page escapes the title', () => {
  const html = pageHtml({ ...shape, title: '<b>x</b>' }, {}, { nonce: 'n', cspSource: 's', dark: false });
  assert.ok(html.includes('&lt;b&gt;x&lt;/b&gt;') && !html.includes('<h1 class="entry-title"><b>'));
});

test('the pane only runs its own script', () => {
  const html = paneHtml({ nonce: 'xyz', cspSource: 'vscode-resource:' });
  assert.match(html, /script-src 'nonce-xyz'/);
  assert.ok(html.match(/<script[^>]*>/gi).every((s) => s.includes('nonce="xyz"')));
  assert.ok(html.includes('Search the KScript docs'));
});

test('search results list names first, then guides, leaving out empty groups', () => {
  const results = [
    { name: '/guide/language/errors', title: 'Errors' },
    { name: 'Shape', title: 'Shape' },
    { name: 'list->count', title: '->count()' },
  ];
  assert.deepEqual(groupResults(results).map((g) => [g.title, g.items.map((i) => i.name)]), [
    ['Reference', ['Shape', 'list->count']],
    ['Guides', ['/guide/language/errors']],
  ]);
  assert.deepEqual(groupResults([{ name: 'echo' }]).map((g) => g.title), ['Reference']);
  assert.deepEqual(groupResults([]), []);
});

test('HTML is escaped', () => {
  assert.equal(escapeHtml('<a href="x">&</a>'), '&lt;a href=&quot;x&quot;&gt;&amp;&lt;/a&gt;');
  assert.equal(escapeHtml(null), '');
});

test('the pane shows what it follows, and a Pin button, over the docs it shows', () => {
  const html = paneHtml({ nonce: 'n1', cspSource: 's', shown: { status: 'Following the caret · line 8', body: builtInHtml(shape), assets: { css: 'body{}', js: 'window.docs=1;' } } });
  assert.ok(html.includes('Following the caret · line 8'));
  assert.ok(html.includes('<button id="pin"'), 'a pane that follows can be pinned');
  assert.ok(html.includes('<h1 class="entry-title">Shape</h1>') && html.includes('<pre class="try">echo 1</pre>'), 'the entry is in the pane');
  assert.ok(html.includes('data-open="Shape"'), 'the full page opens from the pane');
  assert.ok(html.includes('window.docs=1;'), 'the examples run in the pane');
  assert.ok(html.match(/<script[^>]*>/gi).every((s) => s.includes('nonce="n1"')));
  const pinned = paneHtml({ nonce: 'n1', cspSource: 's', shown: { status: 'Pinned', paused: true, body: '' } });
  assert.ok(pinned.includes('<button id="follow">Follow</button>') && !pinned.includes('id="pin"'), 'a pinned pane offers Follow');
});

test('the project\'s own method shows its comment, where it is and its first lines, escaped', () => {
  const html = ownHtml({
    kind: 'Your method', title: '->connect()', html: '<p>Links the two nodes.</p>', documented: true,
    where: 'types/graph.kscript, line 20', preview: 'fn connect(from: int, to: int) {\n  $a < $b\n}',
    location: { uri: 'file:///work/types/graph.kscript', line: 19, character: 5 },
  });
  assert.ok(html.includes('Your method') && html.includes('-&gt;connect()'));
  assert.ok(html.includes('Defined in types/graph.kscript, line 20'));
  assert.ok(html.includes('$a &lt; $b'), 'the preview is escaped');
  assert.ok(html.includes('data-goto="{&quot;uri&quot;'), 'Go to definition carries the place');
  assert.ok(!html.includes('No doc comment yet'));
  assert.ok(ownHtml({ kind: 'Your function', title: 'has()', html: '', documented: false }).includes('No doc comment yet. Write /// above it'));
});

test('the highlighted suggestion is found by what it inserts, its label, or its label and a bracket', () => {
  const items = [
    { label: 'connect', insertText: { value: 'connect(${1:from}, to: ${2})' } },
    { label: { label: 'middle' }, insertText: 'middle()' },
    { label: 'rows' },
  ];
  assert.equal(matchSuggestion(items, 'connect(from, to: )'), items[0]);
  assert.equal(matchSuggestion(items, 'middle()'), items[1]);
  assert.equal(matchSuggestion(items, 'rows'), items[2]);
  assert.equal(matchSuggestion(items, 'rows(1)'), items[2]);
  assert.equal(matchSuggestion(items, 'nothing'), undefined);
  assert.equal(matchSuggestion(undefined, 'rows'), undefined);
});

test('a declaration previews to its closing line, without its indent, or its first lines and ...', () => {
  assert.equal(declarationPreview(['  fn connect(from: int) {', '    $this->link($from)', '  }', '  fn other() {']), 'fn connect(from: int) {\n  $this->link($from)\n}');
  assert.equal(declarationPreview(['  fn has(id: int): bool => $this.nodes->has($id)', '  fn ids() {']), 'fn has(id: int): bool => $this.nodes->has($id)');
  const long = ['fn long() {', ...Array.from({ length: 12 }, (_, i) => `  echo ${i}`), '}'];
  const preview = declarationPreview(long).split('\n');
  assert.equal(preview.length, 9);
  assert.equal(preview.at(-1), '  ...');
});

test('declarations are named for what they are, and other lines are not declarations', () => {
  assert.equal(ownKind('  fn connect(from: int, to: int) {'), 'Your method');
  assert.equal(ownKind('fn organise_lights(lights: Connection[]): Graph {'), 'Your function');
  assert.equal(ownKind('override fn title() {'), 'Your function');
  assert.equal(ownKind('type Graph {'), 'Your type');
  assert.equal(ownKind('model Post {'), 'Your model');
  assert.equal(ownKind('  $graph: Graph = Graph()'), undefined);
});

test('a reference link to a method names the method, so the pane shows it instead of the whole reference page', () => {
  assert.equal(methodOfLink('/reference/methods/any#m-is-a'), 'any->is_a');
  assert.equal(methodOfLink('/reference/methods/number-list#m-sum'), 'number[]->sum');
  assert.equal(methodOfLink('/reference/methods/string'), undefined);
  assert.equal(methodOfLink('/guide/convert'), undefined);
  assert.equal(methodOfLink(undefined), undefined);
});

test('the pane draws tooltips inside itself and never scrolls sideways', () => {
  const html = paneHtml({ nonce: 'n', cspSource: 'csp', shown: { status: 'Following the caret', body: builtInHtml(shape), assets: {} } });
  // A narrow pane cut the browser's own tooltip off at its edge: titles become a tooltip kept within the view.
  assert.match(html, /ks-tip/);
  assert.match(html, /window\.innerWidth - width - 4/);
  assert.match(html, /html, body \{ overflow-x: hidden; \}/);
  // Examples wrap in the pane, so the comment saying why each value comes out is never cut off.
  assert.match(html, /\.editor textarea \{[^}]*white-space: pre-wrap/);
});
