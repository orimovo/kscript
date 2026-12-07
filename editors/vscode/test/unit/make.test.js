'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const path = require('path');
const { makeHtml, makeArgs, createdFiles, projectOf } = require('../../src/make');

const controller = {
  type: 'controller',
  section: 'Routes and APIs',
  usage: 'kscript make controller <name> [--resource] [--model Post]',
  options: [
    { name: 'resource', description: 'Write index, show, store, update and destroy', flag: true },
    { name: 'model', description: "Fill the resource actions in with a model's records", flag: false },
    { name: 'actions', description: 'The functions to write', flag: false },
  ],
};

test('the form becomes kscript make with ticked flags and filled-in values, asking nothing', () => {
  assert.deepEqual(makeArgs(controller, 'people', { resource: true, model: ' Post ', actions: '' }),
    ['make', 'controller', 'people', '--resource', '--model', 'Post', '--no-interaction', '--no-ansi']);
  assert.deepEqual(makeArgs(controller, 'reports', { resource: false }), ['make', 'controller', 'reports', '--no-interaction', '--no-ansi']);
});

test('the files kscript make made are read from what it prints', () => {
  const output = '   INFO  Created models/post.kscript\n  Import it with import "models/post.kscript"\n   INFO  Updated routes.kscript\n';
  assert.deepEqual(createdFiles(output), ['models/post.kscript', 'routes.kscript']);
  assert.deepEqual(createdFiles('   ERROR  Template: models/post.kscript already exists.'), []);
});

test('files are made in the project the file is in: the nearest folder with a kscript.json', () => {
  const root = path.join(path.sep, 'work', 'app');
  const exists = (file) => file === path.join(root, 'kscript.json');
  assert.equal(projectOf(path.join(root, 'models', 'deep'), exists), root);
  assert.equal(projectOf(path.join(path.sep, 'elsewhere'), exists), undefined);
});

test('the view only runs its own script and searches what make can make', () => {
  const html = makeHtml({ nonce: 'abc', cspSource: 'vscode-resource:' });
  assert.match(html, /script-src 'nonce-abc'/);
  assert.ok(html.match(/<script[^>]*>/gi).every((s) => s.includes('nonce="abc"')));
  assert.ok(html.includes('Search what kscript make can make'));
  assert.ok(html.includes('placeholder="Search: model, migration, test, route"'));
});
