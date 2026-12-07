'use strict';

const assert = require('node:assert/strict');
const { EventEmitter } = require('node:events');
const { test } = require('node:test');
const { registerDocsMcp } = require('../../src/mcp');
const manifest = require('../../package.json');

test('KScript docs discovery uses the trusted workspace and the editor CLI setting', () => {
  const events = new EventEmitter();
  const subscribe = event => listener => {
    events.on(event, listener);
    return { dispose: () => events.off(event, listener) };
  };
  const workspace = {
    isTrusted: false,
    workspaceFolders: [{ name: 'notes', uri: { fsPath: '/projects/notes app' } }],
    getConfiguration(section, uri) {
      assert.equal(section, 'kscript');
      return { get(key) {
        assert.equal(key, 'server.path');
        return uri ? '/build/KScript.dll' : '';
      } };
    },
    onDidChangeWorkspaceFolders: subscribe('folders'),
    onDidGrantWorkspaceTrust: subscribe('trust'),
    onDidChangeConfiguration: subscribe('config'),
  };
  const context = { subscriptions: [] };
  let provider;
  let refreshes = 0;
  const vscode = {
    workspace,
    EventEmitter: class {
      event = subscribe('refresh');
      fire() { events.emit('refresh'); }
    },
    McpStdioServerDefinition: class {
      constructor(label, command, args) { Object.assign(this, { label, command, args }); }
    },
    lm: {
      registerMcpServerDefinitionProvider(id, definition) {
        assert.equal(id, manifest.contributes.mcpServerDefinitionProviders[0].id);
        provider = definition;
        provider.onDidChangeMcpServerDefinitions(() => refreshes++);
        return { dispose() {} };
      },
    },
  };
  registerDocsMcp(vscode, context, (path, args) => path
    ? { command: 'dotnet', args: [path, ...args] }
    : { error: 'KScript is missing' });

  assert.deepEqual(provider.provideMcpServerDefinitions(), []);
  workspace.isTrusted = true;
  events.emit('trust');
  const [server] = provider.provideMcpServerDefinitions();
  assert.equal(server.label, 'KScript Docs');
  assert.equal(server.command, 'dotnet');
  assert.deepEqual(server.args, ['/build/KScript.dll', 'mcp', '--dir', '/projects/notes app']);

  workspace.workspaceFolders.push({ name: 'docs', uri: { fsPath: '/projects/docs' } });
  events.emit('folders');
  assert.deepEqual(provider.provideMcpServerDefinitions().map(item => item.label), [
    'KScript Docs (notes)', 'KScript Docs (docs)',
  ]);
  events.emit('config', { affectsConfiguration: name => name === 'kscript.server.path' });
  events.emit('config', { affectsConfiguration: () => false });
  assert.equal(refreshes, 3);
  workspace.workspaceFolders = [];
  assert.deepEqual(provider.provideMcpServerDefinitions(), []);
});

test('editors without the MCP API can activate the extension', () => {
  const context = { subscriptions: [] };
  registerDocsMcp({}, context);
  assert.deepEqual(context.subscriptions, []);
});

test('Cursor gets the same KScript Docs servers through its own MCP API', () => {
  const events = new EventEmitter();
  const subscribe = event => listener => {
    events.on(event, listener);
    return { dispose: () => events.off(event, listener) };
  };
  const workspace = {
    isTrusted: true,
    workspaceFolders: [{ name: 'notes', uri: { fsPath: '/projects/notes' } }],
    getConfiguration: () => ({ get: () => '' }),
    onDidChangeWorkspaceFolders: subscribe('folders'),
    onDidGrantWorkspaceTrust: subscribe('trust'),
    onDidChangeConfiguration: subscribe('config'),
  };
  const servers = new Map();
  const vscode = {
    workspace,
    EventEmitter: class {
      event = subscribe('refresh');
      fire() { events.emit('refresh'); }
      dispose() {}
    },
    cursor: {
      mcp: {
        registerServer(config) { servers.set(config.name, config.server); },
        unregisterServer(name) { servers.delete(name); },
      },
    },
  };
  const context = { subscriptions: [] };
  registerDocsMcp(vscode, context, (path, args) => ({ command: '/home/me/.kscript/bin/kscript', args }));

  // Registered as soon as the extension activates, so the agent has the tools on load.
  assert.deepEqual([...servers], [
    ['kscript', { command: '/home/me/.kscript/bin/kscript', args: ['mcp', '--dir', '/projects/notes'], env: {} }],
  ]);

  workspace.workspaceFolders.push({ name: 'site', uri: { fsPath: '/projects/site' } });
  events.emit('folders');
  assert.deepEqual([...servers.keys()], ['kscript-1', 'kscript-2']);
  assert.deepEqual(servers.get('kscript-2').args, ['mcp', '--dir', '/projects/site']);

  for (const subscription of context.subscriptions) subscription.dispose?.();
  assert.equal(servers.size, 0);
});

test('Cursor registers nothing until the workspace is trusted', () => {
  const events = new EventEmitter();
  const subscribe = event => listener => {
    events.on(event, listener);
    return { dispose: () => events.off(event, listener) };
  };
  const workspace = {
    isTrusted: false,
    workspaceFolders: [{ name: 'notes', uri: { fsPath: '/projects/notes' } }],
    getConfiguration: () => ({ get: () => '' }),
    onDidChangeWorkspaceFolders: subscribe('folders'),
    onDidGrantWorkspaceTrust: subscribe('trust'),
    onDidChangeConfiguration: subscribe('config'),
  };
  const names = [];
  registerDocsMcp({
    workspace,
    EventEmitter: class {
      event = subscribe('refresh');
      fire() { events.emit('refresh'); }
    },
    cursor: { mcp: { registerServer: config => names.push(config.name), unregisterServer() {} } },
  }, { subscriptions: [] }, (path, args) => ({ command: 'kscript', args }));
  assert.deepEqual(names, []);
  workspace.isTrusted = true;
  events.emit('trust');
  assert.deepEqual(names, ['kscript']);
});
