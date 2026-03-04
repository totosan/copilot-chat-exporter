# Copilot Chat Exporter

Exports VS Code Copilot chat session JSON files to markdown files.

## Usage

```bash
cd tools/copilot-chat-exporter
dotnet run -- --output /path/to/target
```

Default output directory is `<cwd>/.chat-exports`.
Exports are grouped by workspace folder, and files are named like `YYYY-MM-DD_<chat-title>.md`.

### Options

- `--output`, `-o`: target directory for markdown exports
- `--workspace-storage`: path to VS Code `workspaceStorage`
- `--chat-sessions`: path to a `chatSessions` directory or one chat session `.json` file
