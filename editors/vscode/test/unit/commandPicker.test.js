'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const { readCatalog, pickCommand } = require('../../src/commandPicker');

test('the selected runtime supplies the catalog, with a fallback for legacy help', async () => {
  const runtime = { command: 'dotnet', args: ['app.dll'] };
  const catalog = await readCatalog(runtime, 'my project', async (exe, args, options) => {
    assert.equal(exe, 'dotnet');
    assert.deepEqual(args, ['app.dll', 'help', '--output', 'json', '--no-ansi']);
    assert.equal(options.cwd, 'my project');
    return { stdout: JSON.stringify({ schemaVersion: 1, commands: [{ name: 'serve' }] }) };
  });
  assert.equal(catalog[0].name, 'serve');
  assert.deepEqual(await readCatalog(runtime, '.', async () => ({ stdout: 'Usage: kscript' })), []);
});

test('options retain their order, respect dependencies and stay separate process arguments', async () => {
  const fields = [
    { name: 'site folder', type: 'text', required: true },
    { name: 'with-docs', option: '--with-docs', type: 'flag', section: 'Services' },
    { name: 'docs-port', option: '--docs-port', parent: 'with-docs', type: 'integer', section: 'Services' },
  ];
  const commands = [{ name: 'serve', forms: [{ action: '', fields }] }];
  const steps = ['serve', 'site folder', 'with-docs', 'docs-port', 'with-docs', 'Run'];
  const vscode = { QuickPickItemKind: { Separator: -1 }, window: {
    showQuickPick(items) {
      const step = steps.shift();
      if (step === 'site folder') assert.ok(items.every(i => !i.run && i.field?.name !== 'docs-port'));
      const picked = items.find(i => i.label.includes(step));
      assert.ok(picked, step);
      return picked;
    },
    showInputBox(input) {
      if (input.title === 'site folder') return 'my site';
      assert.ok(input.validateInput('65536'));
      return '5001';
    },
  } };
  assert.deepEqual(await pickCommand(vscode, commands), ['serve', 'my site']);
  vscode.window.showQuickPick = () => undefined;
  assert.equal(await pickCommand(vscode, commands), undefined);
});
