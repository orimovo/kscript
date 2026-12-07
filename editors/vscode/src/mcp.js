'use strict';

const { resolveServer } = require('./server');

// KScript Docs (`kscript mcp`) for the editor's AI agents, from the moment a
// project opens: VS Code asks the provider below; Cursor has no provider API,
// so the same servers are registered with its own `vscode.cursor.mcp`.

function docsServers(vscode, resolve) {
  const { workspace } = vscode;
  if (!workspace.isTrusted) return [];

  const folders = workspace.workspaceFolders || [];
  return (folders.length ? folders : [undefined]).flatMap(folder => {
    const path = workspace.getConfiguration('kscript', folder?.uri).get('server.path', '');
    const args = folder ? ['mcp', '--dir', folder.uri.fsPath] : ['mcp'];
    const server = resolve(path, args);
    if (server.error) return [];

    let label = 'KScript Docs';
    let name = 'kscript';
    if (folders.length > 1) {
      const duplicate = folders.some(other => other !== folder && other.name === folder.name);
      label += ` (${duplicate ? folder.uri.fsPath : folder.name})`;
      name += `-${folders.indexOf(folder) + 1}`;
    }
    return [{ label, name, command: server.command, args: server.args }];
  });
}

function registerDocsMcp(vscode, context, resolve = resolveServer) {
  const provider = vscode.lm?.registerMcpServerDefinitionProvider && typeof vscode.McpStdioServerDefinition === 'function';
  const cursor = typeof vscode.cursor?.mcp?.registerServer === 'function' ? vscode.cursor.mcp : undefined;
  if (!provider && !cursor) return;

  const { workspace } = vscode;
  const changed = new vscode.EventEmitter();
  context.subscriptions.push(
    changed,
    workspace.onDidChangeWorkspaceFolders(() => changed.fire()),
    workspace.onDidGrantWorkspaceTrust(() => changed.fire()),
    workspace.onDidChangeConfiguration(event => {
      if (event.affectsConfiguration('kscript.server.path')) changed.fire();
    }),
  );

  if (provider) {
    context.subscriptions.push(vscode.lm.registerMcpServerDefinitionProvider('kscript.docs', {
      onDidChangeMcpServerDefinitions: changed.event,
      provideMcpServerDefinitions: () => docsServers(vscode, resolve)
        .map(server => new vscode.McpStdioServerDefinition(server.label, server.command, server.args)),
    }));
    return;
  }

  let registered = [];
  const unregister = () => {
    for (const name of registered) {
      try {
        cursor.unregisterServer(name);
      } catch {
        // Already gone, such as when Cursor is closing.
      }
    }
    registered = [];
  };
  const register = () => {
    unregister();
    for (const server of docsServers(vscode, resolve)) {
      cursor.registerServer({ name: server.name, server: { command: server.command, args: server.args, env: {} } });
      registered.push(server.name);
    }
  };
  register();
  context.subscriptions.push(changed.event(register), { dispose: unregister });
}

module.exports = { registerDocsMcp };
