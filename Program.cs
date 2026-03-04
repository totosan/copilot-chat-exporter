using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace copilot_chat_exporter;

internal static class Program
{
    private const int MaxFileNameLength = 120;

    private static int Main(string[] args)
    {
        if (args.Contains("--help") || args.Contains("-h"))
        {
            PrintHelp();
            return 0;
        }

        var options = ParseOptions(args);
        if (options is null)
        {
            return 1;
        }

        var sourceFiles = GetSourceFiles(options).ToList();
        if (sourceFiles.Count == 0)
        {
            Console.WriteLine("No chat session files found.");
            return 1;
        }

        Directory.CreateDirectory(options.OutputDirectory);

        var sessionsById = new Dictionary<string, ChatSession>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in sourceFiles)
        {
            var session = ParseSession(file);
            if (session is not null)
            {
                if (!sessionsById.TryGetValue(session.SessionId, out var existing) || IsBetterCandidate(session, existing))
                {
                    sessionsById[session.SessionId] = session;
                }
            }
        }

        var sessions = sessionsById.Values.ToList();
        if (sessions.Count == 0)
        {
            Console.WriteLine("No valid chat sessions could be parsed.");
            return 1;
        }

        sessions.Sort((a, b) => Nullable.Compare(a.LastMessageDate, b.LastMessageDate));

        var usedNamesByWorkspace = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var session in sessions)
        {
            if (!usedNamesByWorkspace.TryGetValue(session.WorkspaceLabel, out var usedNames))
            {
                usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                usedNamesByWorkspace[session.WorkspaceLabel] = usedNames;
            }

            var fileName = BuildUniqueFileName(session, usedNames) + ".md";
            var workspaceFolder = Path.Combine(options.OutputDirectory, session.WorkspaceLabel);
            Directory.CreateDirectory(workspaceFolder);
            var targetPath = Path.Combine(workspaceFolder, fileName);
            File.WriteAllText(targetPath, RenderMarkdown(session), Encoding.UTF8);
        }

        Console.WriteLine($"Exported {sessions.Count} chat(s) to: {options.OutputDirectory}");
        return 0;
    }

    private static void PrintHelp()
    {
        Console.WriteLine("Copilot Chat Exporter");
        Console.WriteLine();
        Console.WriteLine("Usage:");
        Console.WriteLine("  dotnet run -- [--output <path>] [--workspace-storage <path>] [--chat-sessions <path>]");
        Console.WriteLine();
        Console.WriteLine("Options:");
        Console.WriteLine("  --output, -o             Export target directory (default: <cwd>/.chat-exports)");
        Console.WriteLine("  --workspace-storage      VS Code workspaceStorage path");
        Console.WriteLine("  --chat-sessions          Direct path to a chatSessions folder or a single chat .json file");
        Console.WriteLine("  --help, -h               Show help");
    }

    private static ExportOptions? ParseOptions(string[] args)
    {
        var outputDirectory = Path.Combine(Directory.GetCurrentDirectory(), ".chat-exports");
        string? workspaceStoragePath = null;
        string? chatSessionsPath = null;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--output":
                case "-o":
                    if (!TryGetValue(args, ref i, out var output))
                    {
                        Console.WriteLine("Missing value for --output.");
                        return null;
                    }

                    outputDirectory = Path.GetFullPath(output);
                    break;
                case "--workspace-storage":
                    if (!TryGetValue(args, ref i, out workspaceStoragePath))
                    {
                        Console.WriteLine("Missing value for --workspace-storage.");
                        return null;
                    }

                    workspaceStoragePath = Path.GetFullPath(workspaceStoragePath);
                    break;
                case "--chat-sessions":
                    if (!TryGetValue(args, ref i, out chatSessionsPath))
                    {
                        Console.WriteLine("Missing value for --chat-sessions.");
                        return null;
                    }

                    chatSessionsPath = Path.GetFullPath(chatSessionsPath);
                    break;
            }
        }

        return new ExportOptions(outputDirectory, workspaceStoragePath, chatSessionsPath);
    }

    private static bool TryGetValue(string[] args, ref int index, out string value)
    {
        value = string.Empty;
        if (index + 1 >= args.Length)
        {
            return false;
        }

        index++;
        value = args[index];
        return true;
    }

    private static IEnumerable<string> GetSourceFiles(ExportOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.ChatSessionsPath))
        {
            if (File.Exists(options.ChatSessionsPath) &&
                (options.ChatSessionsPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
                 options.ChatSessionsPath.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)))
            {
                return new[] { options.ChatSessionsPath };
            }

            if (Directory.Exists(options.ChatSessionsPath))
            {
                return Directory.EnumerateFiles(options.ChatSessionsPath, "*.json*", SearchOption.TopDirectoryOnly);
            }

            return Array.Empty<string>();
        }

        var workspaceStoragePath = options.WorkspaceStoragePath ?? GetDefaultWorkspaceStoragePath();
        if (workspaceStoragePath is null || !Directory.Exists(workspaceStoragePath))
        {
            return Array.Empty<string>();
        }

        var files = new List<string>();
        foreach (var workspaceFolder in Directory.EnumerateDirectories(workspaceStoragePath))
        {
            var chatSessionsDir = Path.Combine(workspaceFolder, "chatSessions");
            if (Directory.Exists(chatSessionsDir))
            {
                files.AddRange(Directory.EnumerateFiles(chatSessionsDir, "*.json*", SearchOption.TopDirectoryOnly));
            }
        }

        return files;
    }

    private static string? GetDefaultWorkspaceStoragePath()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsMacOS())
        {
            return Path.Combine(home, "Library", "Application Support", "Code", "User", "workspaceStorage");
        }

        if (OperatingSystem.IsWindows())
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(appData, "Code", "User", "workspaceStorage");
        }

        if (OperatingSystem.IsLinux())
        {
            return Path.Combine(home, ".config", "Code", "User", "workspaceStorage");
        }

        return null;
    }

    private static ChatSession? ParseSession(string filePath)
    {
        try
        {
            JsonObject? root;
            if (filePath.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
            {
                root = ParseJsonLinesSession(filePath);
            }
            else
            {
                root = JsonNode.Parse(File.ReadAllText(filePath))?.AsObject();
            }

            if (root is null)
            {
                return null;
            }

            var sessionId = root["sessionId"]?.GetValue<string>() ?? Path.GetFileNameWithoutExtension(filePath);
            var title = root["customTitle"]?.GetValue<string>();
            var requests = root["requests"]?.AsArray() ?? [];
            var turns = new List<ChatTurn>();
            string? firstUserText = null;

            foreach (var requestNode in requests)
            {
                if (requestNode is not JsonObject requestObj)
                {
                    continue;
                }

                var userText = ExtractMessageText(requestObj["message"]);
                if (!string.IsNullOrWhiteSpace(userText) && string.IsNullOrWhiteSpace(firstUserText))
                {
                    firstUserText = userText;
                }

                var assistantResponses = new List<string>();
                if (requestObj["response"] is JsonArray responseArray)
                {
                    foreach (var responseNode in responseArray)
                    {
                        var responseText = ExtractResponseText(responseNode);
                        if (!string.IsNullOrWhiteSpace(responseText))
                        {
                            assistantResponses.Add(responseText);
                        }
                    }
                }

                if (!string.IsNullOrWhiteSpace(userText) || assistantResponses.Count > 0)
                {
                    turns.Add(new ChatTurn(userText ?? string.Empty, assistantResponses));
                }
            }

            if (string.IsNullOrWhiteSpace(title))
            {
                title = firstUserText;
            }

            title = string.IsNullOrWhiteSpace(title) ? $"chat-{sessionId}" : title.Trim();

            return new ChatSession(
                sessionId,
                title,
                ParseDate(root["creationDate"]),
                ParseDate(root["lastMessageDate"]),
                ResolveWorkspaceLabel(filePath),
                filePath,
                turns);
        }
        catch
        {
            return null;
        }
    }

    private static JsonObject? ParseJsonLinesSession(string filePath)
    {
        JsonObject? state = null;
        foreach (var line in File.ReadLines(filePath))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            JsonObject? evt;
            try
            {
                evt = JsonNode.Parse(line)?.AsObject();
            }
            catch
            {
                continue;
            }

            if (evt is null)
            {
                continue;
            }

            var kind = evt["kind"]?.GetValue<int>() ?? -1;
            if (kind == 0)
            {
                state = evt["v"]?.AsObject();
                continue;
            }

            if (state is null || (kind != 1 && kind != 2) || evt["k"] is not JsonArray path || evt["v"] is null)
            {
                continue;
            }

            ApplyPathValue(state, path, evt["v"]!.DeepClone());
        }

        return state;
    }

    private static void ApplyPathValue(JsonObject root, JsonArray path, JsonNode value)
    {
        JsonNode current = root;
        for (var i = 0; i < path.Count - 1; i++)
        {
            var segment = path[i];
            var next = path[i + 1];

            if (segment is JsonValue sv && sv.TryGetValue<string>(out var propName))
            {
                var obj = current.AsObject();
                obj[propName] ??= CreateContainer(next);
                current = obj[propName]!;
                continue;
            }

            if (segment is JsonValue iv && iv.TryGetValue<int>(out var index))
            {
                var arr = current.AsArray();
                while (arr.Count <= index)
                {
                    arr.Add(null);
                }

                arr[index] ??= CreateContainer(next);
                current = arr[index]!;
            }
        }

        var last = path[^1];
        if (last is JsonValue lv && lv.TryGetValue<string>(out var lastProp))
        {
            current.AsObject()[lastProp] = value;
        }
        else if (last is JsonValue li && li.TryGetValue<int>(out var lastIndex))
        {
            var arr = current.AsArray();
            while (arr.Count <= lastIndex)
            {
                arr.Add(null);
            }

            arr[lastIndex] = value;
        }
    }

    private static JsonNode CreateContainer(JsonNode? nextSegment)
    {
        if (nextSegment is JsonValue nextValue && nextValue.TryGetValue<int>(out _))
        {
            return new JsonArray();
        }

        return new JsonObject();
    }

    private static bool IsBetterCandidate(ChatSession candidate, ChatSession existing)
    {
        if (candidate.Turns.Count != existing.Turns.Count)
        {
            return candidate.Turns.Count > existing.Turns.Count;
        }

        return (candidate.LastMessageDate ?? DateTimeOffset.MinValue) > (existing.LastMessageDate ?? DateTimeOffset.MinValue);
    }

    private static DateTimeOffset? ParseDate(JsonNode? node)
    {
        if (node is null)
        {
            return null;
        }

        if (node is JsonValue value)
        {
            if (value.TryGetValue<long>(out var epochMs))
            {
                return DateTimeOffset.FromUnixTimeMilliseconds(epochMs);
            }

            if (value.TryGetValue<double>(out var epochMsDouble))
            {
                return DateTimeOffset.FromUnixTimeMilliseconds((long)epochMsDouble);
            }

            if (value.TryGetValue<string>(out var iso) && DateTimeOffset.TryParse(iso, out var parsed))
            {
                return parsed;
            }
        }

        return null;
    }

    private static string? ExtractMessageText(JsonNode? messageNode)
    {
        if (messageNode is null)
        {
            return null;
        }

        if (messageNode is JsonValue value && value.TryGetValue<string>(out var valueText))
        {
            return valueText;
        }

        if (messageNode is JsonObject obj)
        {
            if (obj["text"] is JsonValue textValue && textValue.TryGetValue<string>(out var text))
            {
                return text;
            }

            if (obj["value"] is JsonValue valueNode && valueNode.TryGetValue<string>(out var nestedValue))
            {
                return nestedValue;
            }
        }

        return messageNode.ToJsonString();
    }

    private static string? ExtractResponseText(JsonNode? responseNode)
    {
        if (responseNode is null)
        {
            return null;
        }

        if (responseNode is JsonValue value && value.TryGetValue<string>(out var asString))
        {
            return asString;
        }

        if (responseNode is JsonObject obj)
        {
            if (obj["value"] is JsonValue valueNode && valueNode.TryGetValue<string>(out var valueText))
            {
                return valueText;
            }

            if (obj["markdown"] is JsonValue markdownNode && markdownNode.TryGetValue<string>(out var markdownText))
            {
                return markdownText;
            }
        }

        return responseNode.ToJsonString();
    }

    private static string BuildUniqueFileName(ChatSession session, ISet<string> usedNames)
    {
        var sanitized = SanitizeFileName(session.Title);
        if (string.IsNullOrWhiteSpace(sanitized))
        {
            sanitized = "untitled-chat";
        }

        var datePrefix = (session.LastMessageDate ?? session.CreationDate)?.ToString("yyyy-MM-dd") ?? "unknown-date";
        var allowedTitleLength = Math.Max(1, MaxFileNameLength - (datePrefix.Length + 1));
        sanitized = TrimToLength(sanitized, allowedTitleLength);
        sanitized = $"{datePrefix}_{sanitized}";
        var candidate = sanitized;
        var suffix = 2;
        while (!usedNames.Add(candidate))
        {
            var suffixText = $"-{suffix}";
            var baseMax = Math.Max(1, MaxFileNameLength - suffixText.Length);
            candidate = $"{TrimToLength(sanitized, baseMax)}{suffixText}";
            suffix++;
        }

        return candidate;
    }

    private static string SanitizeFileName(string value)
    {
        var invalidChars = Regex.Escape(new string(Path.GetInvalidFileNameChars()));
        var cleaned = Regex.Replace(value, $"[{invalidChars}]", " ");
        cleaned = Regex.Replace(cleaned, @"\s+", " ").Trim();
        cleaned = cleaned.Trim('.');
        return cleaned.Replace(' ', '-');
    }

    private static string TrimToLength(string value, int maxLength)
    {
        if (value.Length <= maxLength)
        {
            return value;
        }

        return value[..maxLength].Trim('-', '.');
    }

    private static string ResolveWorkspaceLabel(string sessionFilePath)
    {
        var chatSessionsFolder = Directory.GetParent(sessionFilePath)?.FullName;
        var workspaceFolder = chatSessionsFolder is null ? null : Directory.GetParent(chatSessionsFolder)?.FullName;
        if (workspaceFolder is null)
        {
            return "unknown-workspace";
        }

        var workspaceId = Path.GetFileName(workspaceFolder);
        var workspaceJsonPath = Path.Combine(workspaceFolder, "workspace.json");
        if (!File.Exists(workspaceJsonPath))
        {
            return SanitizeWorkspaceLabel(workspaceId);
        }

        try
        {
            var root = JsonNode.Parse(File.ReadAllText(workspaceJsonPath))?.AsObject();
            if (root is null)
            {
                return SanitizeWorkspaceLabel(workspaceId);
            }

            var folder = root["folder"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(folder))
            {
                var folderName = GetNameFromUriLikeValue(folder);
                if (!string.IsNullOrWhiteSpace(folderName))
                {
                    return SanitizeWorkspaceLabel(folderName);
                }
            }

            var workspace = root["workspace"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(workspace))
            {
                var workspaceName = GetWorkspaceName(workspace);
                if (!string.IsNullOrWhiteSpace(workspaceName))
                {
                    return SanitizeWorkspaceLabel(workspaceName);
                }
            }
        }
        catch
        {
            return SanitizeWorkspaceLabel(workspaceId);
        }

        return SanitizeWorkspaceLabel(workspaceId);
    }

    private static string? GetNameFromUriLikeValue(string value)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.IsFile)
        {
            return Path.GetFileName(uri.LocalPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        }

        return Path.GetFileName(value.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
    }

    private static string? GetWorkspaceName(string workspaceValue)
    {
        var decoded = Uri.UnescapeDataString(workspaceValue);
        var match = Regex.Match(decoded, @"workspaces/([^/]+)");
        if (match.Success)
        {
            return match.Groups[1].Value;
        }

        return GetNameFromUriLikeValue(decoded);
    }

    private static string SanitizeWorkspaceLabel(string value)
    {
        var sanitized = SanitizeFileName(value);
        return string.IsNullOrWhiteSpace(sanitized) ? "unknown-workspace" : sanitized;
    }

    private static string RenderMarkdown(ChatSession session)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# {session.Title}");
        sb.AppendLine();
        sb.AppendLine($"- Session ID: `{session.SessionId}`");
        sb.AppendLine($"- Workspace: `{session.WorkspaceLabel}`");
        if (session.CreationDate is not null)
        {
            sb.AppendLine($"- Created: {session.CreationDate:yyyy-MM-dd HH:mm:ss zzz}");
        }

        if (session.LastMessageDate is not null)
        {
            sb.AppendLine($"- Last message: {session.LastMessageDate:yyyy-MM-dd HH:mm:ss zzz}");
        }

        sb.AppendLine($"- Source file: `{session.SourceFilePath}`");
        sb.AppendLine();

        if (session.Turns.Count == 0)
        {
            sb.AppendLine("_No request/response turns were found in this session file._");
            return sb.ToString();
        }

        for (var i = 0; i < session.Turns.Count; i++)
        {
            var turn = session.Turns[i];
            sb.AppendLine($"## Turn {i + 1}");
            sb.AppendLine();
            sb.AppendLine("### User");
            sb.AppendLine();
            sb.AppendLine("```text");
            sb.AppendLine(string.IsNullOrWhiteSpace(turn.UserText) ? "(empty)" : turn.UserText);
            sb.AppendLine("```");
            sb.AppendLine();

            if (turn.AssistantResponses.Count == 0)
            {
                sb.AppendLine("### Assistant");
                sb.AppendLine();
                sb.AppendLine("_No assistant response found._");
                sb.AppendLine();
            }
            else
            {
                for (var responseIndex = 0; responseIndex < turn.AssistantResponses.Count; responseIndex++)
                {
                    sb.AppendLine($"### Assistant {(turn.AssistantResponses.Count > 1 ? responseIndex + 1 : 1)}");
                    sb.AppendLine();
                    sb.AppendLine(turn.AssistantResponses[responseIndex]);
                    sb.AppendLine();
                }
            }
        }

        return sb.ToString();
    }
}

internal sealed record ExportOptions(string OutputDirectory, string? WorkspaceStoragePath, string? ChatSessionsPath);

internal sealed record ChatSession(
    string SessionId,
    string Title,
    DateTimeOffset? CreationDate,
    DateTimeOffset? LastMessageDate,
    string WorkspaceLabel,
    string SourceFilePath,
    IReadOnlyList<ChatTurn> Turns);

internal sealed record ChatTurn(string UserText, IReadOnlyList<string> AssistantResponses);
