'use strict';

const { execFile } = require('child_process');
const { promisify } = require('util');

async function readCatalog(found, cwd, run = promisify(execFile)) {
  const { stdout } = await run(found.command, [...found.args, 'help', '--output', 'json', '--no-ansi'], { cwd, timeout: 15000 });
  try {
    const data = JSON.parse(stdout);
    if (data.schemaVersion === 1 && Array.isArray(data.commands)) return data.commands;
  } catch {
    // Older releases print plain text even with --output json.
  }
  return [];
}

// Keep edits separate from the preview. Only the final Run pick returns an argv array.
async function pickCommand(vscode, commands) {
  const { window } = vscode;
  const selected = await window.showQuickPick(commands.map(command => ({
    label: command.name, description: command.group, detail: command.description, command,
  })), { title: 'KScript: Run Command', matchOnDetail: true });
  if (!selected) return;
  const { name, forms } = selected.command;
  const form = forms.length === 1 ? forms[0] : (await window.showQuickPick(forms.map(f => ({
    label: f.action || name, detail: f.description, form: f,
  })), { title: 'kscript ' + name }))?.form;
  if (!form) return;
  const values = new Map();
  for (;;) {
    const args = [name];
    if (form.action) args.push(form.action);
    const items = [];
    const sections = new Map();
    let ready = true;
    for (const field of form.fields) {
      if (field.parent && !values.has(field.parent)) {
        values.delete(field.name);
        continue;
      }
      const value = values.get(field.name);
      if (value !== undefined) {
        if (field.option) args.push(field.option);
        if (field.type !== 'flag') args.push(value);
      } else if (field.required) ready = false;
      const section = field.section || '';
      if (!sections.has(section)) sections.set(section, []);
      sections.get(section).push({
        label: (value !== undefined ? '$(check) ' : '') + (field.option || field.name) + (field.required ? ' *' : ''),
        description: field.type === 'flag' ? '' : value ?? (field.default != null ? 'Default ' + field.default : field.hint),
        detail: field.description, field,
      });
    }
    for (const [section, fields] of sections) {
      if (section) items.push({ label: section, kind: vscode.QuickPickItemKind.Separator });
      items.push(...fields);
    }
    if (ready) items.push({ label: '$(play) Run', run: true });
    const title = 'kscript ' + args.map(a => /\s/.test(a) ? JSON.stringify(a) : a).join(' ');
    const pick = await window.showQuickPick(items, { title, placeHolder: ready ? 'Edit options or choose Run' : 'Complete the required fields (*)' });
    if (!pick) return;
    if (pick.run) return args;
    const f = pick.field;
    let value;
    if (f.type === 'flag') {
      value = values.has(f.name) ? '' : 'true';
    } else if (f.type === 'choice') {
      const choices = [...f.choices].sort().map(label => ({ label, value: label }));
      if (!f.required) choices.unshift({ label: 'Reset', value: '' });
      value = (await window.showQuickPick(choices, { title: f.option || f.name }))?.value;
    } else {
      value = await window.showInputBox({
        title: f.option || f.name, prompt: f.description, value: values.get(f.name) || '',
        placeHolder: f.default ?? f.hint,
        validateInput: text => {
          if (!text) return f.required ? 'A value is required' : undefined;
          if (f.type === 'integer' && !/^\d+$/.test(text)) return 'Enter a whole number';
          if (f.name.endsWith('port') && f.type === 'integer' && (+text < 1 || +text > 65535)) return 'Enter a port from 1 to 65535';
        },
      });
    }
    if (value === undefined) continue;
    if (value === '') values.delete(f.name);
    else {
      for (const conflict of f.conflicts || []) values.delete(conflict);
      values.set(f.name, value);
    }
  }
}

module.exports = { readCatalog, pickCommand };
