using System.Text.Json.Nodes;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Sessions.SessionLogs;

namespace KanbanShift.Modules.Sessions;

/// <summary>
/// Normalizes provider-specific tool calls (Claude Code, Codex, Gemini CLI) into a single semantic
/// <see cref="ToolActionTypeDto"/> shape for chat timelines and consecutive-tool grouping.
/// Pure: receives already-redacted tool inputs and performs no I/O.
/// </summary>
internal static class ToolActionClassifier
{
    private const int MaxCommandLength = 300;
    private const int MaxQueryLength = 200;

    private static readonly HashSet<string> FileReadTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "Read",
        "View",
        "NotebookRead",
        "LS",
        "ListDir",
        "read_file",
        "read_many_files",
        "list_directory",
        "list",
    };

    private static readonly HashSet<string> FileEditTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "Edit",
        "Write",
        "MultiEdit",
        "NotebookEdit",
        "write_file",
        "replace",
        "patch",
        "apply_patch",
        "fileChange",
    };

    private static readonly HashSet<string> SearchTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "Grep",
        "Glob",
        "Find",
        "Search",
        "grep_search",
        "search_file_content",
        "find_files",
        "find_by_name",
        "codebase_search",
    };

    private static readonly HashSet<string> CommandTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "Bash",
        "PowerShell",
        "commandExecution",
        "shell",
        "run_shell_command",
        "exec_command",
        "terminal",
    };

    private static readonly HashSet<string> TodoTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "TodoWrite",
        "TodoRead",
        "TaskCreate",
        "TaskUpdate",
        "TaskList",
        "TaskGet",
        "write_todos",
        "update_plan",
    };

    private static readonly HashSet<string> WebTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "WebFetch",
        "WebSearch",
        "web_fetch",
        "web_search",
        "google_web_search",
        "fetch_url",
    };

    private static readonly HashSet<string> NavigationPrograms = new(StringComparer.Ordinal)
    {
        "cd",
        "pushd",
        "popd",
        "set-location",
        "sl",
        "echo",
        "write-output",
        "write-host",
        "true",
    };

    private static readonly HashSet<string> SearchPrograms = new(StringComparer.Ordinal)
    {
        "rg",
        "grep",
        "egrep",
        "fgrep",
        "findstr",
        "find",
        "fd",
        "ag",
        "ack",
        "select-string",
        "sls",
        "where",
        "which",
    };

    private static readonly HashSet<string> ReadPrograms = new(StringComparer.Ordinal)
    {
        "cat",
        "type",
        "head",
        "tail",
        "less",
        "more",
        "ls",
        "dir",
        "tree",
        "pwd",
        "wc",
        "stat",
        "file",
        "diff",
        "sort",
        "uniq",
        "get-content",
        "gc",
        "get-childitem",
        "gci",
        "get-item",
        "get-location",
        "test-path",
        "resolve-path",
        "measure-object",
        "format-table",
        "select-object",
        "where-object",
        "sort-object",
    };

    private static readonly string[] TestPrefixes =
    [
        "dotnet test",
        "dotnet vstest",
        "npm test",
        "npm run test",
        "npx vitest",
        "npx jest",
        "npx playwright test",
        "npx mocha",
        "vitest",
        "jest",
        "pytest",
        "python -m pytest",
        "py -m pytest",
        "python -m unittest",
        "py -m unittest",
        "yarn test",
        "pnpm test",
        "pnpm run test",
        "cargo test",
        "go test",
        "mvn test",
        "mvn verify",
        "gradle test",
        "./gradlew test",
        "gradlew test",
        "rspec",
        "phpunit",
        "ctest",
    ];

    private static readonly string[] BuildPrefixes =
    [
        "dotnet build",
        "dotnet publish",
        "dotnet restore",
        "dotnet pack",
        "dotnet format",
        "dotnet clean",
        "npm run build",
        "npm run lint",
        "npm run typecheck",
        "npm run check",
        "npm ci",
        "npm install",
        "npx tsc",
        "npx eslint",
        "npx prettier",
        "tsc",
        "vite build",
        "webpack",
        "esbuild",
        "yarn build",
        "yarn lint",
        "pnpm build",
        "pnpm lint",
        "pnpm run build",
        "cargo build",
        "cargo check",
        "cargo clippy",
        "cargo fmt",
        "go build",
        "go vet",
        "mvn compile",
        "mvn package",
        "gradle build",
        "./gradlew build",
        "gradlew build",
        "cmake",
        "msbuild",
    ];

    public static ToolActionTypeDto Classify(string? toolName, JsonNode? redactedInput)
    {
        var name = (toolName ?? string.Empty).Trim();
        var obj = redactedInput as JsonObject;

        if (IsMcpTool(name))
        {
            var (server, tool) = ExtractMcpNames(name, obj);
            return new ToolActionTypeDto("mcpTool")
            {
                Server = server,
                Tool = tool,
            };
        }

        if (CommandTools.Contains(name))
        {
            var rawCommand = ShellCommand.FromInput(obj?["command"] ?? obj?["cmd"]);
            var command = BoundSingleLine(rawCommand, MaxCommandLength);
            var category = ClassifyCommandCategory(rawCommand);
            return new ToolActionTypeDto("commandRun")
            {
                Command = command,
                Category = category,
            };
        }

        if (FileEditTools.Contains(name))
        {
            var paths = ExtractPaths(obj);
            var primary = paths.FirstOrDefault();
            var summary = BuildFileEditSummary(name, paths, obj);
            return new ToolActionTypeDto("fileEdit")
            {
                Path = primary,
                Summary = summary,
            };
        }

        if (FileReadTools.Contains(name))
        {
            var path = FirstString(obj, "file_path", "filePath", "notebook_path", "path", "dir_path", "directory");
            return new ToolActionTypeDto("fileRead")
            {
                Path = path,
            };
        }

        if (SearchTools.Contains(name))
        {
            var query = BoundSingleLine(FirstString(obj, "pattern", "query", "glob", "regex", "search_term"), MaxQueryLength);
            var path = FirstString(obj, "path", "dir_path", "directory", "file_path", "filePath");
            return new ToolActionTypeDto("search")
            {
                Query = query,
                Path = path,
            };
        }

        if (TodoTools.Contains(name))
        {
            return new ToolActionTypeDto("todoManagement")
            {
                Summary = BuildTodoSummary(obj),
            };
        }

        if (WebTools.Contains(name))
        {
            var url = FirstString(obj, "url", "uri");
            var query = BoundSingleLine(FirstString(obj, "query", "prompt"), MaxQueryLength);
            return new ToolActionTypeDto("webFetch")
            {
                Url = url,
                Query = query,
            };
        }

        return new ToolActionTypeDto("other")
        {
            Tool = name.Length > 0 ? name : null,
        };
    }

    internal static string ClassifyCommandCategory(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return "other";
        }

        var unwrapped = ShellCommand.Unwrap(commandLine);
        var rawSegments = ShellCommand.Segments(unwrapped);
        if (rawSegments.Count == 0)
        {
            return "other";
        }

        var hasTest = false;
        var hasBuild = false;
        var hasGit = false;
        var hasSearch = false;
        var hasRead = false;
        var hasOther = false;

        foreach (var raw in rawSegments)
        {
            var normalized = ShellCommand.Normalize(raw);
            if (normalized.Length == 0)
            {
                continue;
            }

            var tokens = ShellCommand.Tokenize(normalized);
            if (tokens.Count == 0)
            {
                continue;
            }

            var program = ShellCommand.ProgramName(tokens[0]);
            if (NavigationPrograms.Contains(program))
            {
                continue;
            }

            if (MatchesAnyPrefix(normalized, TestPrefixes) || IsMakeTest(program, tokens))
            {
                hasTest = true;
                continue;
            }

            if (MatchesAnyPrefix(normalized, BuildPrefixes) || IsMakeBuild(program, tokens))
            {
                hasBuild = true;
                continue;
            }

            if (program == "git")
            {
                hasGit = true;
                continue;
            }

            if (SearchPrograms.Contains(program))
            {
                hasSearch = true;
                continue;
            }

            if (ReadPrograms.Contains(program))
            {
                hasRead = true;
                continue;
            }

            hasOther = true;
        }

        if (hasTest)
        {
            return "test";
        }

        if (hasBuild)
        {
            return "build";
        }

        if (hasGit)
        {
            return "git";
        }

        if (!hasOther && hasSearch)
        {
            return "search";
        }

        if (!hasOther && hasRead)
        {
            return "read";
        }

        return "other";
    }

    private static bool IsMcpTool(string name) =>
        name.Equals("mcpToolCall", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("mcp__", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("mcp_", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("kanbanshift_", StringComparison.OrdinalIgnoreCase);

    private static (string? Server, string? Tool) ExtractMcpNames(string name, JsonObject? obj)
    {
        var server = FirstString(obj, "server", "server_name", "serverName");
        var tool = FirstString(obj, "tool", "tool_name", "toolName");
        if (server is not null || tool is not null)
        {
            return (server, tool);
        }

        if (name.StartsWith("mcp__", StringComparison.OrdinalIgnoreCase))
        {
            var rest = name[5..];
            var sep = rest.IndexOf("__", StringComparison.Ordinal);
            if (sep > 0)
            {
                return (rest[..sep], rest[(sep + 2)..]);
            }

            return (null, rest.Length > 0 ? rest : name);
        }

        if (name.StartsWith("kanbanshift_", StringComparison.OrdinalIgnoreCase))
        {
            return ("kanbanshift", name);
        }

        if (name.StartsWith("mcp_", StringComparison.OrdinalIgnoreCase))
        {
            var rest = name[4..];
            var sep = rest.IndexOf('_', StringComparison.Ordinal);
            if (sep > 0 && sep + 1 < rest.Length)
            {
                return (rest[..sep], rest[(sep + 1)..]);
            }

            return (null, rest.Length > 0 ? rest : name);
        }

        return (null, name);
    }

    private static List<string> ExtractPaths(JsonObject? obj)
    {
        var paths = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? candidate)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                var trimmed = candidate.Trim();
                if (seen.Add(trimmed))
                {
                    paths.Add(trimmed);
                }
            }
        }

        Add(FirstString(obj, "file_path", "filePath", "notebook_path", "path"));

        switch (obj?["changes"])
        {
            case JsonObject byPath:
                foreach (var (key, _) in byPath)
                {
                    Add(key);
                }

                break;
            case JsonArray list:
                foreach (var item in list.OfType<JsonObject>())
                {
                    Add(FirstString(item, "path", "file_path", "filePath"));
                }

                break;
        }

        return paths;
    }

    private static string? BuildFileEditSummary(string toolName, List<string> paths, JsonObject? obj)
    {
        var verb = toolName.Equals("Write", StringComparison.OrdinalIgnoreCase)
            || toolName.Equals("write_file", StringComparison.OrdinalIgnoreCase)
                ? "Write"
                : "Edit";

        if (paths.Count > 1)
        {
            return $"{verb} {paths.Count} files";
        }

        if (paths.Count == 1)
        {
            var shortPath = AgentLineFormatter.ShortPath(paths[0]);
            if (obj?["edits"] is JsonArray edits && edits.Count > 1)
            {
                return $"{edits.Count} edits in {shortPath}";
            }

            return $"{verb} {shortPath}";
        }

        return FirstString(obj, "title", "description");
    }

    private static string? BuildTodoSummary(JsonObject? obj)
    {
        if (obj?["todos"] is JsonArray todos)
        {
            return todos.Count == 1 ? "1 todo" : $"{todos.Count} todos";
        }

        return FirstString(obj, "subject", "description", "explanation");
    }

    private static bool MatchesAnyPrefix(string normalized, string[] prefixes)
    {
        foreach (var prefix in prefixes)
        {
            if (normalized.Equals(prefix, StringComparison.Ordinal)
                || normalized.StartsWith(prefix + " ", StringComparison.Ordinal)
                || normalized.StartsWith(prefix + ":", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsMakeTest(string program, IReadOnlyList<string> tokens) =>
        program == "make" && tokens.Count >= 2 && tokens[1] is "test" or "tests" or "check";

    private static bool IsMakeBuild(string program, IReadOnlyList<string> tokens) =>
        program == "make" && (tokens.Count == 1 || tokens[1] is "build" or "all" or "compile");

    private static string? FirstString(JsonObject? obj, params string[] keys)
    {
        if (obj is null)
        {
            return null;
        }

        foreach (var key in keys)
        {
            if (obj[key] is JsonValue v && v.TryGetValue<string>(out var value) && !string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return null;
    }

    private static string? BoundSingleLine(string? text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var trimmed = text.Trim();
        var nl = trimmed.IndexOfAny(['\r', '\n']);
        var single = nl >= 0 ? trimmed[..nl].Trim() : trimmed;
        if (single.Length == 0)
        {
            return null;
        }

        return single.Length <= maxLength ? single : single[..maxLength] + "…";
    }
}
