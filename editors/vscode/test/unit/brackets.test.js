'use strict';

// Bracket pair colouring, worked out the way VS Code does it. Each token gets a language (from the grammar's
// embeddedLanguages, including those an injection adds to the grammar it injects into) and a standard type (string,
// comment, regex or other; meta.embedded resets it to other). VS Code then treats the bracket pairs of that token's
// language configuration as brackets in every token of type other, and colours a closing one with nothing open
// red. An expression inside { } was given the XML language, whose brackets include < and >, so the > of -> (and
// every <, >, <= and >= comparison) in "{ $node->id() }" was coloured as a stray closing bracket.
const test = require('node:test');
const assert = require('node:assert');
const fs = require('fs');
const path = require('path');
const textmate = require('vscode-textmate');
const oniguruma = require('vscode-oniguruma');

const root = path.resolve(__dirname, '../..');
const manifest = JSON.parse(fs.readFileSync(path.join(root, 'package.json'), 'utf8'));
const { grammars, languages } = manifest.contributes;

// VS Code's own HTML language configuration lists these pairs; its grammar is replaced by a small stand-in whose
// start tag, like the real one, runs from <name to the first '>'.
const htmlBrackets = [['<!--', '-->'], ['<', '>'], ['{', '}'], ['(', ')']];
const htmlGrammar = {
  scopeName: 'text.html.basic',
  patterns: [{
    begin: '(<)([a-z]+)',
    beginCaptures: { 1: { name: 'punctuation.definition.tag.begin.html' }, 2: { name: 'entity.name.tag.html' } },
    end: '/?>',
    endCaptures: { 0: { name: 'punctuation.definition.tag.end.html' } },
    name: 'meta.tag.structure.start.html',
  }],
};

const languageIds = ['html', ...languages.map(language => language.id)];
const idOf = (language) => languageIds.indexOf(language) + 1;

function bracketsOf(language) {
  if (language === 'html') return htmlBrackets;
  const configuration = languages.find(entry => entry.id === language)?.configuration;
  if (!configuration) return [];
  return JSON.parse(fs.readFileSync(path.join(root, configuration), 'utf8')).brackets ?? [];
}

/** The embedded languages VS Code gives a grammar: its own, then each injection's into it (TMGrammarFactory). */
function embeddedLanguagesOf(scopeName) {
  const maps = [
    grammars.find(grammar => grammar.scopeName === scopeName)?.embeddedLanguages,
    ...grammars.filter(grammar => grammar.injectTo?.includes(scopeName)).map(grammar => grammar.embeddedLanguages),
  ];
  const ids = {};
  for (const map of maps.filter(Boolean)) {
    for (const [scope, language] of Object.entries(map)) ids[scope] ??= idOf(language);
  }
  return ids;
}

let registry;
async function load(scopeName, language) {
  registry ??= (async () => {
    const wasm = fs.readFileSync(require.resolve('vscode-oniguruma/release/onig.wasm')).buffer;
    await oniguruma.loadWASM(wasm);
    return new textmate.Registry({
      onigLib: Promise.resolve({ createOnigScanner: (p) => new oniguruma.OnigScanner(p), createOnigString: (s) => new oniguruma.OnigString(s) }),
      getInjections: (name) => grammars.filter(grammar => grammar.injectTo?.includes(name)).map(grammar => grammar.scopeName),
      loadGrammar: async (name) => {
        if (name === 'text.html.basic') return textmate.parseRawGrammar(JSON.stringify(htmlGrammar), 'html.json');
        const file = grammars.find(grammar => grammar.scopeName === name)?.path;
        if (file) return textmate.parseRawGrammar(fs.readFileSync(path.join(root, file), 'utf8'), path.join(root, file));
        return textmate.parseRawGrammar(JSON.stringify({ scopeName: name, patterns: [] }), name + '.json');
      },
    });
  })();
  return (await registry).loadGrammarWithConfiguration(scopeName, idOf(language), { embeddedLanguages: embeddedLanguagesOf(scopeName) });
}

const OTHER = 0;

/** Every bracket VS Code would see in the line, as { text, language, column }, in order. */
function brackets(grammar, line) {
  const result = grammar.tokenizeLine2(line, textmate.INITIAL).tokens;
  const found = [];
  for (let i = 0; i < result.length; i += 2) {
    const start = result[i];
    const end = i + 2 < result.length ? result[i + 2] : line.length;
    const metadata = result[i + 1];
    const language = languageIds[(metadata & 0xff) - 1];
    if (((metadata >>> 8) & 0x3) !== OTHER) continue;
    const pieces = bracketsOf(language).flat().sort((a, b) => b.length - a.length);
    for (let column = start; column < end;) {
      const piece = pieces.find(candidate => line.startsWith(candidate, column) && column + candidate.length <= end);
      if (piece) found.push({ text: piece, language, column });
      column += piece ? piece.length : 1;
    }
  }
  return found;
}

/** The < and > VS Code would pair, or flag as stray, in the code between the markers. */
function anglesBetween(found, line, from, to) {
  const start = line.indexOf(from);
  const end = line.lastIndexOf(to);
  return found.filter(bracket => /[<>]/.test(bracket.text) && bracket.column > start && bracket.column < end);
}

const operators = ['$node->id()', '$node->!save()', '$count > 1', '$count < 2', '$count <= 3', '$count >= 4',
  '$list |> fn(x) => $x', '$a ?? $b', '$node?.id', '1..=3'];

test('operators inside { } in a .kscript string are code, not stray brackets', async () => {
  const grammar = await load('source.kscript-code', 'kscript-code');
  for (const code of operators) {
    const line = `echo "Middle: { ${code} }, done"`;
    const found = brackets(grammar, line);
    assert.deepEqual(anglesBetween(found, line, '{', '}'), [], `${line}: < or > counted as a bracket`);
    const expression = found.filter(bracket => bracket.column > line.indexOf('{') && bracket.column < line.lastIndexOf('}'));
    assert.ok(expression.every(bracket => bracket.language === 'kscript-code'), `${line}: expression is ${expression.map(b => b.language)}`);
  }
});

test('calls inside { } still pair up (the braces belong to the string, so they are not brackets)', async () => {
  const grammar = await load('source.kscript-code', 'kscript-code');
  const line = 'echo "linked to { $middle->linked_ids() }"';
  assert.deepEqual(brackets(grammar, line).map(bracket => bracket.text), ['(', ')']);
});

test('the same string in the reported script has no stray brackets', async () => {
  const grammar = await load('source.kscript-code', 'kscript-code');
  const line = '  echo "Middle: { $middle.id }, linked to { $middle->linked_ids() }"';
  assert.deepEqual(brackets(grammar, line).map(bracket => bracket.text), ['(', ')']);
});

test('operators in XML expressions are code, while the tags around them keep < and >', async () => {
  const grammar = await load('source.kscript', 'kscript');
  for (const code of ['$node->id()', '$node->!save()', '$list |> fn(x) => $x', '$a ?? $b']) {
    const line = `<echo>{ ${code} }</echo>`;
    const found = brackets(grammar, line);
    assert.deepEqual(anglesBetween(found, line, '{', '}'), [], `${line}: < or > counted as a bracket`);
    assert.deepEqual(found.filter(bracket => bracket.column === 0 || bracket.column === line.length - 1).map(bracket => bracket.text), ['<', '>'], line);
  }
  const shorthand = '<if $node->ready()>';
  const found = brackets(grammar, shorthand);
  assert.deepEqual(anglesBetween(found, shorthand, '<if', '>'), [], `${shorthand}: -> counted as a bracket`);
  assert.equal(found.at(-1).text, '>', 'the tag still closes with a bracket');
});

test('operators in live attributes on HTML tags are code, not stray brackets', async () => {
  const grammar = await load('text.html.basic', 'html');
  for (const code of ['$count->add(1)', '$done = $count >= 3']) {
    const line = `<button @on-click(${code})>Add</button>`;
    const found = brackets(grammar, line);
    assert.deepEqual(anglesBetween(found, line, '@on-click(', ')>'), [], `${line}: < or > counted as a bracket`);
  }
});
