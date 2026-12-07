# AI assistants (MCP)

## Introduction

AI coding assistants know a lot of languages, but they may not know KScript, or the version you have. `kscript mcp` gives them these docs, so they write KScript from the reference of the version you have installed instead of guessing.

`kscript mcp` is a [Model Context Protocol](https://modelcontextprotocol.io) server. Claude Code, Claude Desktop, Cursor, VS Code, Windsurf, Codex, Gemini CLI and most other assistants can use it. It runs on your computer and works offline. It is built from the same guides and language catalog as `kscript docs` and the editor, so all three always agree.

Open a KScript project and the tools are there, with nothing to set up:

- In **VS Code** and **Cursor**, the KScript extension adds the server as soon as the project opens.
- In **FlowIDE**, every agent it starts in a KScript project gets the server's tools along with FlowIDE's own.
- **Claude Code** reads the project's `.mcp.json`, which `kscript make project` and `kscript agents` write with the server in it. Claude Code asks once before it starts a server from a project file.

For other assistants, [add it once](#setting-it-up), and the assistant starts it when it needs it:

```sh
codex mcp add kscript -- kscript mcp   # Codex
```

An assistant doesn't need the server to read the docs. In a project with agent docs, `kscript agents` also writes the whole KScript docs into `.kscript/agents/docs` as Markdown files, and `kscript docs http --print` prints any page. See [Coding agents](agents.md#the-kscript-docs-where-agents-look), which also covers the docs `kscript agents` makes from your own code.

### Running the server

Assistants start `kscript mcp` themselves, talking to it on stdin and stdout. You may also choose the syntax its examples use, or serve it over HTTP:

```sh
kscript mcp                 # the server on stdin and stdout: assistants start it themselves
kscript mcp --syntax xml    # show examples as XML instead of .kscript
kscript mcp --http          # serve on http://localhost:4181/mcp instead
```

## What the assistant gets

### Tools

The server gives the assistant these tools to call:

- `search_docs` searches the guides and the reference: packages, elements, commands, methods, built-in variables and `kscript` commands.
- `read_doc` reads a whole page as Markdown: a guide (`language`, `code-format`, `web`...), a package (`KScript.IO`), a type's methods (`string methods`), `variables` or `cli`.
- `lookup` gives everything about one name, such as `<for>`, `@read_text`, `list->map`, `$args` or `KScript.Math`: its parameters and their types, the return type, retired v1 names and an example.
- `list_make_commands` lists the `kscript make` templates of your project (built in and `_templates/`) and the project templates.
- `check_code` checks code or a file without running it, like `kscript check`, with your project's lint rules.
- `format_code` formats code or a file like `kscript fmt`, with your project's format settings, and returns the result.
- `convert_code` converts between XML and `.kscript`, like `kscript convert`.
- `run_code` runs a short script in the same sandbox as the docs' Run buttons, and returns what it printed.

### Resources

Every page is also a resource, such as `kscript://docs/guide/language` or `kscript://docs/reference/io`, for assistants that let you attach resources to a chat.

### Syntax and project

Examples come in your project's syntax: `make.syntax` in `kscript.json`, or `.kscript` outside a project. `--syntax` picks one for every call, and a tool call can ask for the other. The project is the folder the assistant starts the server in; `--dir` names another.

```sh
kscript mcp --syntax xml               # examples in XML, whatever the project says
kscript mcp --dir ~/code/tea-shop      # the tea-shop project, wherever the assistant starts
```

### What the server may touch

Nothing the server does changes your files. `check_code` and `format_code` read a file only when the assistant passes its path, and only a script or page (`.kscript`, `.ks.xml`, `.html`, `.md`) inside the project folder. `run_code` runs in an empty temporary folder with no network and without your environment variables.

## Setting it up

Install kscript first ([Install and editors](install.md)). Each assistant below starts `kscript mcp` itself. If one says it can't find `kscript`, which happens with desktop apps that don't read your shell's PATH, give the full path instead: `~/.kscript/bin/kscript` on macOS and Linux (written out, such as `/Users/you/.kscript/bin/kscript`), or `%LOCALAPPDATA%\Programs\kscript\kscript.exe` on Windows.

### Claude Code

A project made with `kscript make project`, or one where you ran `kscript agents`, already has the server in its `.mcp.json`, so Claude Code offers it when it opens the project. `kscript agents` adds a `kscript` entry next to any servers the file already lists, and leaves the file alone when it already runs `kscript mcp` (under any name) or isn't valid JSON, so your own setup always wins. The editor refreshes the file on save, like `AGENTS.md`, once `.kscript/agents` exists.

```json
{
  "mcpServers": {
    "kscript": { "command": "kscript", "args": ["mcp"] }
  }
}
```

To add it to Claude Code for every project instead:

```sh
claude mcp add kscript -- kscript mcp
```

### Claude Desktop

Open **Settings → Developer → Edit Config** and add the server to `claude_desktop_config.json`, then restart Claude:

```json
{
  "mcpServers": {
    "kscript": { "command": "/Users/you/.kscript/bin/kscript", "args": ["mcp"] }
  }
}
```

### Cursor

The KScript extension adds the server in Cursor too, as soon as a project opens. Without the extension, add it to `.cursor/mcp.json` in your project, or to `~/.cursor/mcp.json` for every project:

```json
{
  "mcpServers": {
    "kscript": { "command": "kscript", "args": ["mcp"] }
  }
}
```

### FlowIDE

FlowIDE's KScript extension adds the server for every agent it starts in a project with KScript files (or a `kscript.json`): Claude Code, Codex, Gemini CLI and agents on an API key all get its tools next to FlowIDE's own, with nothing to set up. It uses the same `kscript` as FlowIDE's runners, the release your `kscript.json` pins when it has one. In Claude Code, the tools that only read (`search_docs`, `read_doc`, `lookup`, `list_make_commands`, `check_code`, `format_code`, `convert_code`) run without asking; `run_code`, and the tools in other agents, ask on FlowIDE's card like any other tool.

### VS Code

In a trusted workspace, the KScript extension automatically provides **KScript Docs** to agents that use VS Code's MCP servers. Find it under **MCP: List Servers** in the command palette and enable its tools in the agent's tools picker. The extension uses the same KScript installation as the editor, including `kscript.server.path` if set. In a Remote SSH workspace, install KScript on the remote host. Each workspace folder gets a server that uses that folder's syntax, lint and format settings.

If you use VS Code without the KScript extension, you can add the server with **MCP: Add Server** or in `.vscode/mcp.json`:

```json
{
  "servers": {
    "kscript": { "type": "stdio", "command": "kscript", "args": ["mcp"] }
  }
}
```

### Windsurf

Add it to `~/.codeium/windsurf/mcp_config.json`:

```json
{
  "mcpServers": {
    "kscript": { "command": "kscript", "args": ["mcp"] }
  }
}
```

### Codex

```sh
codex mcp add kscript -- kscript mcp
```

Or add it to `~/.codex/config.toml`:

```toml
[mcp_servers.kscript]
command = "kscript"
args = ["mcp"]
```

### Gemini CLI

Add it to `~/.gemini/settings.json`, or `.gemini/settings.json` in your project:

```json
{
  "mcpServers": {
    "kscript": { "command": "kscript", "args": ["mcp"] }
  }
}
```

### Other assistants

Most assistants take the same thing: a command, `kscript`, with the argument `mcp`. For one that connects to a URL instead, run `kscript mcp --http` and give it `http://localhost:4181/mcp`. The HTTP server only listens on localhost and turns away requests from web pages. `--port` picks another port.

```sh
kscript mcp --http               # http://localhost:4181/mcp
kscript mcp --http --port 5050   # http://localhost:5050/mcp
```

## Checking that it works

Ask the assistant something only these docs know, such as *"Which KScript command reads a JSON file, and what does it return?"*. It should call `lookup` or `search_docs` and answer with `@read_json`. Most assistants also list their servers: `claude mcp list`, **MCP** in Cursor's settings, or **MCP: List Servers** in VS Code.

To see what the server says without an assistant, send it a message yourself:

```sh
echo '{"jsonrpc":"2.0","id":1,"method":"tools/list"}' | kscript mcp
```
