using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace AgentPager.Core;

public sealed record AgyToolCall(
    [property: JsonPropertyName("name")] string? Name = null,
    [property: JsonPropertyName("args")] JsonElement? Args = null);

public sealed record AgyHookPayload(
    [property: JsonPropertyName("event")] string? Event = null,
    [property: JsonPropertyName("hook_event_name")] string? HookEventName = null,
    [property: JsonPropertyName("conversationId")] string? ConversationId = null,
    [property: JsonPropertyName("workspacePaths")] string[]? WorkspacePaths = null,
    [property: JsonPropertyName("transcriptPath")] string? TranscriptPath = null,
    [property: JsonPropertyName("artifactDirectoryPath")] string? ArtifactDirectoryPath = null,
    [property: JsonPropertyName("modelName")] string? ModelName = null,
    [property: JsonPropertyName("toolCall")] AgyToolCall? ToolCall = null,
    [property: JsonPropertyName("terminationReason")] string? TerminationReason = null,
    [property: JsonPropertyName("error")] string? Error = null,
    // 插件（v5 及更早）仍会在 Stop 信封里带 pullPrompt 标记；投递已改为「到达即按键注入」，
    // 桥不再据此回交接文本，这个字段只作协议留痕，读了也不用。
    [property: JsonPropertyName("pullPrompt")] bool? PullPrompt = null,
    [property: JsonPropertyName("hostPid")] int? HostPid = null)
{
    [JsonIgnore]
    public string EffectiveEvent => Event ?? HookEventName ?? "Unknown";

    [JsonIgnore]
    public string SessionID => !string.IsNullOrWhiteSpace(ConversationId) ? ConversationId : "antigravity";

    [JsonIgnore]
    public string Cwd => WorkspacePaths?.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p)) ?? "";

    [JsonIgnore]
    public string ProjectName =>
        Path.GetFileName(Cwd.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) is { Length: > 0 } value
            ? value
            : "Antigravity";
}

public sealed record AgyConversationSummary(
    string ConversationId,
    string? Title,
    string? ParentConversationId,
    string? AgentName,
    string? Status);

public static class AgyConversationDatabase
{
    /// <summary>会话数据库路径的注入点（测试用；null = 真实路径）。</summary>
    public static string? DatabasePathOverride { get; set; }

    public static string DefaultDbPath => DatabasePathOverride ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".gemini", "antigravity-cli", "conversation_summaries.db");

    public static AgyConversationSummary? Query(string conversationId, string? dbPath = null)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return null;
        var path = dbPath ?? DefaultDbPath;
        if (!File.Exists(path)) return null;

        try
        {
            var builder = new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadOnly,
                Cache = SqliteCacheMode.Shared,
            };
            using var connection = new SqliteConnection(builder.ConnectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT title, parent_conversation_id, agent_name, status FROM conversation_summaries WHERE conversation_id = @id LIMIT 1";
            command.Parameters.AddWithValue("@id", conversationId);

            using var reader = command.ExecuteReader();
            if (reader.Read())
            {
                var title = reader.IsDBNull(0) ? null : reader.GetString(0);
                var parentId = reader.IsDBNull(1) ? null : reader.GetString(1);
                var agentName = reader.IsDBNull(2) ? null : reader.GetString(2);
                var status = reader.IsDBNull(3) ? null : reader.GetString(3);
                return new AgyConversationSummary(conversationId, title, parentId, agentName, status);
            }
        }
        catch
        {
            // Fail-open
        }
        return null;
    }
}

public static class AgyHistoryReader
{
    /// <summary>history.jsonl 路径的注入点（测试用；null = 真实路径）。</summary>
    public static string? HistoryPathOverride { get; set; }

    public static string DefaultHistoryPath => HistoryPathOverride ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".gemini", "antigravity-cli", "history.jsonl");

    public static (string? Prompt, DateTimeOffset? Timestamp) ExtractLatestPrompt(string conversationId, string? historyPath = null)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return (null, null);
        var path = historyPath ?? DefaultHistoryPath;
        if (!File.Exists(path)) return (null, null);

        try
        {
            var fileInfo = new FileInfo(path);
            var readSize = (int)Math.Min(fileInfo.Length, 16 * 1024);
            if (readSize <= 0) return (null, null);

            byte[] buffer = new byte[readSize];
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                stream.Seek(-readSize, SeekOrigin.End);
                int bytesRead = stream.Read(buffer, 0, readSize);
                if (bytesRead <= 0) return (null, null);
            }

            var text = Encoding.UTF8.GetString(buffer);
            var lines = text.Split('\n');

            for (var i = lines.Length - 1; i >= 0; i--)
            {
                var line = lines[i].Trim();
                if (line.Length == 0) continue;

                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("conversationId", out var cIdProp) ||
                        cIdProp.GetString() != conversationId)
                        continue;

                    if (!root.TryGetProperty("display", out var dispProp)) continue;
                    var display = dispProp.GetString();
                    if (string.IsNullOrWhiteSpace(display) || display.StartsWith('/')) continue;

                    DateTimeOffset? timestamp = null;
                    if (root.TryGetProperty("timestamp", out var tsProp) && tsProp.TryGetInt64(out var tsMs))
                    {
                        timestamp = DateTimeOffset.FromUnixTimeMilliseconds(tsMs);
                    }

                    return (display.Trim(), timestamp);
                }
                catch { }
            }
        }
        catch
        {
            // Fail-open
        }

        return (null, null);
    }
}

public sealed record AgyTranscriptSnapshot(
    string? UserPrompt,
    string? LatestResponse,
    TokenUsage? Tokens,
    string? ResponseBody,
    string? LatestToolOutput = null,
    DateTimeOffset? LatestToolOutputAt = null,
    DateTimeOffset? PromptAt = null);

public static class AgyTranscriptReader
{
    /// <summary>
    /// 若同目录下存在未截断的完整转录本 transcript_full.jsonl，优先读取它，避免大长输出被 truncated_fields 截断。
    /// </summary>
    public static string ResolveTranscriptPath(string transcriptPath)
    {
        if (string.IsNullOrWhiteSpace(transcriptPath)) return transcriptPath;
        try
        {
            var dir = Path.GetDirectoryName(transcriptPath);
            if (dir is not null)
            {
                var full = Path.Combine(dir, "transcript_full.jsonl");
                if (File.Exists(full)) return full;
            }
        }
        catch { }
        return transcriptPath;
    }

    /// <summary>
    /// agy 会话目录（<c>~/.gemini/antigravity-cli/brain</c>）的根。可注入，供测试构造
    /// "某个会话的转录本长什么样"的场景（真实路径在用户目录下，测试不该往里写东西）。
    /// </summary>
    public static string BrainRoot { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".gemini", "antigravity-cli", "brain");

    /// <summary>某个会话的转录本路径（<c>&lt;brain&gt;/&lt;会话id&gt;/.system_generated/logs/transcript.jsonl</c>）。</summary>
    public static string TranscriptPathFor(string conversationId) =>
        Path.Combine(BrainRoot, conversationId, ".system_generated", "logs", "transcript.jsonl");

    /// <summary>
    /// 剥掉 agy 给 GENERIC 内容加的元数据前缀（开头的 "Created At: …" / "Completed At: …" 行）。
    /// 只剥开头连续的那几行，正文里出现同样格式不受影响。剥完可能为空串——那表示这次工具
    /// 没有可显示内容，调用方据此清空 TOOL 行。
    /// </summary>
    private static string StripGenericMetadata(string raw)
    {
        var text = raw.TrimStart('﻿');
        var normalized = text.Replace("\r\n", "\n");
        var lines = normalized.Split('\n');
        var index = 0;
        while (index < lines.Length)
        {
            var line = lines[index].TrimStart();
            if (!line.StartsWith("Created At:", StringComparison.Ordinal) &&
                !line.StartsWith("Completed At:", StringComparison.Ordinal))
                break;
            index++;
        }
        return index == 0 ? text : string.Join('\n', lines[index..]).TrimStart('\n', '\r', ' ', '\t');
    }

    private static readonly Regex UserRequestRegex = new(
        @"<USER_REQUEST>([\s\S]*?)</USER_REQUEST>",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex MetadataTagRegex = new(
        @"<(?:ADDITIONAL_METADATA|USER_SETTINGS_CHANGE)>[\s\S]*?</(?:ADDITIONAL_METADATA|USER_SETTINGS_CHANGE)>",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static AgyTranscriptSnapshot Read(string? transcriptPath)
    {
        if (string.IsNullOrWhiteSpace(transcriptPath))
            return new(null, null, null, null);

        var resolvedPath = ResolveTranscriptPath(transcriptPath);
        if (!File.Exists(resolvedPath))
            return new(null, null, null, null);

        try
        {
            var fileInfo = new FileInfo(resolvedPath);
            var readSize = (int)Math.Min(fileInfo.Length, 256 * 1024); // 读取尾部最多 256KB
            if (readSize <= 0) return new(null, null, null, null);

            byte[] buffer = new byte[readSize];
            int bytesRead;
            using (var stream = new FileStream(resolvedPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                stream.Seek(-readSize, SeekOrigin.End);
                bytesRead = stream.Read(buffer, 0, readSize);
                if (bytesRead <= 0) return new(null, null, null, null);
            }

            var text = Encoding.UTF8.GetString(buffer, 0, bytesRead);
            var lines = text.Split('\n');
            string? userPrompt = null;
            string? latestResponse = null;
            string? fullResponse = null;
            TokenUsage? tokens = null;
            string? toolOutput = null;
            var toolOutputSeen = false;
            DateTimeOffset? toolOutputAt = null;
            DateTimeOffset? promptAt = null;
            var foundLatestPlannerInTurn = false;
            var turnBoundaryReached = false;

            for (var index = lines.Length - 1; index >= 0; index--)
            {
                var line = lines[index].Trim();
                if (line.Length == 0) continue;

                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("type", out var typeProp)) continue;
                    var type = typeProp.GetString();

                    if (!turnBoundaryReached && (type == "USER_INPUT" || type == "USER_EXPLICIT"))
                    {
                        turnBoundaryReached = true;
                        // 同一条提示词连发时文本比较会失效，用它自己的时间戳判定新一轮。
                        if (promptAt is null &&
                            root.TryGetProperty("created_at", out var promptCreated) &&
                            DateTimeOffset.TryParse(promptCreated.GetString(), out var promptTime))
                        {
                            promptAt = promptTime;
                        }
                        if (userPrompt is null && root.TryGetProperty("content", out var contentProp) && contentProp.GetString() is { Length: > 0 } rawContent)
                        {
                            userPrompt = CleanUserPrompt(rawContent);
                        }
                    }
                    else if (type == "GENERIC")
                    {
                        // TOOL 行：工具执行结果（tool_result）。严格限定在当前回合内，且取倒序第一条（最新一条）。
                        // 用独立的 seen 标记而不是 toolOutput is null：空结果也是"本次工具的结果"，
                        // 必须挡住更早的 GENERIC（与 Claude 的 tool_result 三态同义）。
                        if (!turnBoundaryReached && !toolOutputSeen &&
                            root.TryGetProperty("content", out var contentProp) &&
                            contentProp.GetString() is { Length: > 0 } output)
                        {
                            toolOutputSeen = true;
                            // 剥掉 agy 加的 Created At / Completed At 前缀；剥完为空 = 这次工具没有可显示内容。
                            toolOutput = StripGenericMetadata(output);
                            if (root.TryGetProperty("created_at", out var createdProp) &&
                                DateTimeOffset.TryParse(createdProp.GetString(), out var createdAt))
                            {
                                toolOutputAt = createdAt;
                            }
                        }
                    }
                    else if (type == "PLANNER_RESPONSE")
                    {
                        // 提取最新模型调用的 Token 用量（首个遇到的 PLANNER_RESPONSE，且严格限于当前回合）
                        if (!turnBoundaryReached && tokens is null)
                        {
                            int input = root.TryGetProperty("input_tokens", out var inProp) && inProp.TryGetInt32(out var inp) ? inp : 0;
                            int cache = root.TryGetProperty("cache_read_tokens", out var cacheProp) && cacheProp.TryGetInt32(out var cp) ? cp : 0;
                            int output = root.TryGetProperty("output_tokens", out var outProp) && outProp.TryGetInt32(out var op) ? op : 0;
                            if (input > 0 || cache > 0 || output > 0)
                            {
                                tokens = new TokenUsage(input, cache, output, 0, input + cache + output);
                            }
                        }

                        // 只有在当前回合内（尚未跨过 USER_INPUT）且是当前回合最新的第一个 PLANNER_RESPONSE，
                        // 且该步骤为纯文本回复（不包含 tool_calls）：
                        // 如果它含有正文文本，才作为正文预览 candidate。
                        // 一旦跨过 USER_INPUT，或者当前回合最新的步骤含有工具调用，latestResponse 严格保持 null！
                        if (!turnBoundaryReached && !foundLatestPlannerInTurn)
                        {
                            foundLatestPlannerInTurn = true;
                            var hasToolCalls = root.TryGetProperty("tool_calls", out var tcProp) &&
                                tcProp.ValueKind == JsonValueKind.Array && tcProp.GetArrayLength() > 0;
                            if (!hasToolCalls && root.TryGetProperty("content", out var contentProp) && contentProp.GetString() is { Length: > 0 } resp)
                            {
                                var normalized = Normalize(resp);
                                if (!string.IsNullOrWhiteSpace(normalized))
                                {
                                    latestResponse = normalized.Length > 120 ? normalized[..120] : normalized;
                                }
                                fullResponse = resp.Trim();
                            }
                        }
                    }
                }
                catch { }

                if (userPrompt is not null && turnBoundaryReached)
                    break;
            }

            return new(userPrompt, latestResponse, tokens, fullResponse, toolOutput, toolOutputAt, promptAt);
        }
        catch
        {
            return new(null, null, null, null);
        }
    }

    public static (string? UserPrompt, string? LatestResponse, TokenUsage? Tokens, string? ResponseBody) ExtractLatest(string? transcriptPath)
    {
        var snapshot = Read(transcriptPath);
        return (snapshot.UserPrompt, snapshot.LatestResponse, snapshot.Tokens, snapshot.ResponseBody);
    }

    private static readonly Regex SubagentSenderRegex = new(
        @"sender=([a-zA-Z0-9_\-]+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SubagentCreatedRegex = new(
        @"""conversationId"":\s*""([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})""",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// 从子代理转录本首帧（前 15 行）零延迟探测父会话 ID（来自 SYSTEM_MESSAGE 的 sender 属性）。
    /// 彻底消除 SQLite 落盘时差造成的幽灵顶层卡片。
    /// </summary>
    public static string? DetectParentFromTranscript(string? transcriptPath)
    {
        if (string.IsNullOrWhiteSpace(transcriptPath) || !File.Exists(transcriptPath))
            return null;

        try
        {
            using var stream = new FileStream(transcriptPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            for (var i = 0; i < 15; i++)
            {
                var line = reader.ReadLine();
                if (line is null) break;
                var match = SubagentSenderRegex.Match(line);
                if (match.Success) return match.Groups[1].Value;
            }
        }
        catch
        {
            // Fail-open
        }

        return null;
    }

    /// <summary>
    /// 从父任务转录本尾部（最多 64KB）探测最新派生的子代理 conversationId 列表。
    /// </summary>
    public static List<string> DetectCreatedSubagents(string? transcriptPath)
    {
        if (string.IsNullOrWhiteSpace(transcriptPath) || !File.Exists(transcriptPath))
            return [];

        try
        {
            var results = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var text = ReadTail(transcriptPath, 256 * 1024);
            var matches = SubagentCreatedRegex.Matches(text);
            foreach (Match m in matches)
            {
                if (m.Success && seen.Add(m.Groups[1].Value)) results.Add(m.Groups[1].Value);
            }
            return results;
        }
        catch
        {
            return [];
        }
    }

    public static List<string> DetectInvokeSubagentRoles(string? transcriptPath)
    {
        if (string.IsNullOrWhiteSpace(transcriptPath) || !File.Exists(transcriptPath))
            return [];

        try
        {
            var roles = new List<string>();
            foreach (var rawLine in ReadTail(transcriptPath, 256 * 1024).Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.Length == 0) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    if (!doc.RootElement.TryGetProperty("tool_calls", out var calls) ||
                        calls.ValueKind != JsonValueKind.Array)
                        continue;
                    foreach (var call in calls.EnumerateArray())
                    {
                        if (call.ValueKind != JsonValueKind.Object) continue;
                        if (!string.Equals(ToolCallName(call), "invoke_subagent", StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (ToolCallArgs(call) is { } args)
                            roles.AddRange(AgySubagentNames.RolesFromArgs(args));
                    }
                }
                catch { }
            }
            return roles;
        }
        catch
        {
            return [];
        }
    }

    private static string ReadTail(string path, int limit)
    {
        var fileInfo = new FileInfo(path);
        var readSize = (int)Math.Min(fileInfo.Length, limit);
        if (readSize <= 0) return "";
        var buffer = new byte[readSize];
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        stream.Seek(-readSize, SeekOrigin.End);
        var bytesRead = stream.Read(buffer, 0, readSize);
        return bytesRead <= 0 ? "" : Encoding.UTF8.GetString(buffer, 0, bytesRead);
    }

    private static string? ToolCallName(JsonElement call)
    {
        if (call.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
            return name.GetString();
        if (call.TryGetProperty("function", out var function) &&
            function.ValueKind == JsonValueKind.Object &&
            function.TryGetProperty("name", out var functionName) &&
            functionName.ValueKind == JsonValueKind.String)
            return functionName.GetString();
        return null;
    }

    private static JsonElement? ToolCallArgs(JsonElement call)
    {
        if (call.TryGetProperty("args", out var args)) return ParseArgs(args);
        if (call.TryGetProperty("arguments", out var arguments)) return ParseArgs(arguments);
        if (!call.TryGetProperty("function", out var function) || function.ValueKind != JsonValueKind.Object)
            return null;
        if (function.TryGetProperty("arguments", out var functionArguments)) return ParseArgs(functionArguments);
        if (function.TryGetProperty("args", out var functionArgs)) return ParseArgs(functionArgs);
        return null;
    }

    private static JsonElement? ParseArgs(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object) return value;
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 } text) return null;
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }

    private static string? CleanUserPrompt(string raw)
    {
        var match = UserRequestRegex.Match(raw);
        var text = match.Success ? match.Groups[1].Value : raw;
        text = MetadataTagRegex.Replace(text, "");
        var cleaned = Normalize(text);
        if (cleaned is null) return null;
        return cleaned.Length > 1000 ? cleaned[..1000] : cleaned;
    }

    private static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var result = string.Join(' ', value.Replace('\r', ' ').Replace('\n', ' ')
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return result.Length == 0 ? null : result;
    }
}

public static class AgySubagentNames
{
    private static readonly HashSet<string> Placeholders = new(StringComparer.OrdinalIgnoreCase)
    {
        "self",
        "subagent",
    };

    public static bool IsPlaceholder(string? value) =>
        string.IsNullOrWhiteSpace(value) || Placeholders.Contains(value.Trim());

    public static string? Pick(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!IsPlaceholder(value)) return value!.Trim();
        }
        return null;
    }

    public static string? FromElement(JsonElement item)
    {
        foreach (var key in new[] { "Role", "TypeName" })
        {
            if (item.TryGetProperty(key, out var prop) &&
                prop.ValueKind == JsonValueKind.String &&
                Pick(prop.GetString()) is { } name)
                return name;
        }
        return null;
    }

    public static List<string> RolesFromArgs(JsonElement args)
    {
        var result = new List<string>();
        try
        {
            if (args.TryGetProperty("Subagents", out var subsProp))
            {
                JsonElement arrayElement;
                JsonDocument? parsedDoc = null;
                if (subsProp.ValueKind == JsonValueKind.String)
                {
                    parsedDoc = JsonDocument.Parse(subsProp.GetString()!);
                    arrayElement = parsedDoc.RootElement;
                }
                else
                {
                    arrayElement = subsProp;
                }

                if (arrayElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in arrayElement.EnumerateArray())
                        if (FromElement(item) is { } name) result.Add(name);
                }
                parsedDoc?.Dispose();
            }

            if (result.Count == 0 && FromElement(args) is { } flat) result.Add(flat);
        }
        catch { }
        return result;
    }
}

public static class AgyEventReducer
{
    private static readonly string[] SpecificArgKeys =
        ["CommandLine", "Path", "TargetFile", "AbsolutePath", "filePath", "path", "command", "pattern", "query", "Url", "url", "Action", "TypeName", "Role", "description"];

    public static TaskSnapshot Reduce(AgyHookPayload hook, TaskSnapshot? existing, DateTimeOffset now) =>
        Reduce(hook, existing, null, now);

    /// <param name="answerable">
    /// 这次提问**能不能在手机上作答**（= 桥此刻挂住了这条连接，而桥只在有手机连着时才挂）。
    /// 没有手机连着就不该抢提问：桥放行、终端自己弹框，卡片也就不该给出作答入口。
    /// </param>
    public static TaskSnapshot Reduce(
        AgyHookPayload hook,
        TaskSnapshot? existing,
        AgyConversationSummary? dbInfo,
        DateTimeOffset now,
        bool answerable = true,
        DateTimeOffset? toolOutputFloor = null)
    {
        var sessionID = hook.SessionID;
        var project = hook.ProjectName;
        dbInfo ??= AgyConversationDatabase.Query(sessionID);
        var sessionTitle = !string.IsNullOrWhiteSpace(dbInfo?.Title) ? dbInfo.Title : null;
        var title = sessionTitle is not null
            ? $"{project} · {sessionTitle}"
            : (existing?.Title?.StartsWith($"{project} · ", StringComparison.Ordinal) == true
                ? existing.Title
                : project);

        var task = existing ?? new TaskSnapshot(
            sessionID,
            AgentSource.Antigravity,
            project,
            title,
            null, null, null, [],
            AgentLifecycle.Running, AgentActivity.Thinking,
            now, now, null,
            false, false, false, []);

        task = task with
        {
            ProjectName = project,
            Title = title,
            UpdatedAt = now,
            ModelName = FormatModelName(hook.ModelName) ?? task.ModelName,
        };

        // 从转录本中提取最新的 Prompt、正文预览与 Token 用量（严格不自造标题覆盖 Title）。
        // 按事件门控（A5）：仅 PreInvocation / PostInvocation / Stop 需要，工具事件跳过整段 256KB 读取。
        string? userPrompt = null;
        string? latestResponse = null;
        string? fullResponse = null;
        TokenUsage? tokens = null;
        string? toolOutput = null;
        DateTimeOffset? toolOutputAt = null;
        DateTimeOffset? promptAt = null;

        if (hook.EffectiveEvent is "PreInvocation" or "PostInvocation" or "Stop" &&
            !string.IsNullOrWhiteSpace(hook.TranscriptPath))
        {
            var transcriptSnapshot = AgyTranscriptReader.Read(hook.TranscriptPath);
            userPrompt = transcriptSnapshot.UserPrompt;
            latestResponse = transcriptSnapshot.LatestResponse;
            tokens = transcriptSnapshot.Tokens;
            fullResponse = transcriptSnapshot.ResponseBody;
            toolOutput = transcriptSnapshot.LatestToolOutput;
            toolOutputAt = transcriptSnapshot.LatestToolOutputAt;
            promptAt = transcriptSnapshot.PromptAt;
            if (userPrompt is not null && !task.PromptQueued)
            {
                task = task with { UserPrompt = userPrompt };
            }
            if (tokens is not null)
            {
                task = task with { TokenUsage = tokens };
            }
            if (fullResponse is not null)
            {
                task = task with { ResponseBody = fullResponse };
            }
        }

        // 判定是否进入新一轮对话（OpenCode 规范）：
        // 1) 首次创建任务；2) 上一轮为终态/闲置；3) 用户提示词发生变化（等待态作答退出除外）；4) 此前处于排队提示词状态
        var wasWaitingBefore = existing?.Lifecycle is AgentLifecycle.WaitingApproval or AgentLifecycle.WaitingAnswer;
        // 同一句提示词连发两次（例如两次"继续"）时文本比较失效：用转录本里这条 USER_INPUT 的
        // 创建时间对上一轮结束时刻，晚于它才算新回合（排队接单由 wasQueued 排除）。
        var previousRoundEnded = existing?.Lifecycle is AgentLifecycle.Succeeded or AgentLifecycle.Interrupted
            or AgentLifecycle.Offline or AgentLifecycle.Idle;
        var samePromptNewRound = promptAt is { } promptTime && existing is { } previous &&
            previousRoundEnded && promptTime > (previous.CompletedAt ?? previous.UpdatedAt);
        var isNewPrompt = !wasWaitingBefore && existing?.UserPrompt is not null && userPrompt is not null &&
            (existing.UserPrompt != userPrompt || samePromptNewRound);
        var wasQueued = existing?.PromptQueued == true;
        // 计时与第三行**只认"用户在本轮之外重新开口"**（2026-10-11 两轮实测修正）：
        //
        // ① 异步子代理回报唤醒父任务时不算新回合：agy 的 invoke_subagent 是异步的（实测 16:50:28
        //    父 Stop → 16:50:38 子代理回报 → 父又连续发起模型调用），那是同一个请求还在继续，
        //    按 isNewRound 清零 = 手机上"已完成的任务突然重新计时"✗。生命周期照实翻 Running（它在跑）。
        // ② **排队被接单也不算新回合**（用户裁定）：中途插入的提示词属于**同一个 burst**，
        //    乙方（agy）把它排成独立的一轮只是它自己的调度，计量不该归零 ✗。
        //    这一条必须写成 `&& !wasQueued`：排队时 `CheckAgyQueuedPrompts` 已经把排队文本
        //    **先写进 task.UserPrompt**（转录本此刻还没落盘），于是接单那一下 isNewPrompt 会
        //    假阳性命中 ✗ —— 不用 wasQueued 挡就会照旧清零。（`DetectQueuedPrompt` 带
        //    `Lifecycle == Running` 前提，所以"上一轮结束后用户才说的话"永远不会被标成排队 ✓
        //    —— 那种真新回合仍然照常重置。）
        var startsNewRound = isNewPrompt && !wasQueued;

        // OpenCode 规范：正文回复预览仅在回合真正结束（Stop 且未终态）时写入 LatestStep；
        // 运行期间（PostInvocation/PreToolUse/PostToolUse）绝对不得以旧正文覆盖工具执行步骤
        if (!task.IsTerminal && hook.EffectiveEvent == "Stop" && latestResponse is not null)
        {
            if (task.Lifecycle is not (AgentLifecycle.WaitingApproval or AgentLifecycle.WaitingAnswer))
            {
                task = WithStep(task, latestResponse);
            }
        }

        // 检查是否有排队中的新 Prompt（在当前回合启动之后用户新提交的输入）
        if (hook.EffectiveEvent != "PreInvocation" &&
            DetectQueuedPrompt(sessionID, task) is { } queued)
        {
            task = task with
            {
                UserPrompt = queued.Prompt,
                PromptQueued = true,
            };
        }

        // TOOL 行：本轮最近一条工具结果。必须带时间戳门控——新一轮开聊已清空该字段，
        // 若转录本里还是上一轮的结果，不能把它捡回来；toolOutputFloor 再挡一层：
        // 早于本次工具起点的 GENERIC 属于上一个工具，哪怕同在本轮内也不得回填。
        // 空串是有效结果（工具没有可显示内容）→ Clean 后为 null → 清空 TOOL 行。
        if (toolOutput is { } &&
            (toolOutputAt is not { } toolAt || toolAt >= task.StartedAt) &&
            (toolOutputFloor is not { } floor || toolOutputAt is not { } toolAt2 || toolAt2 >= floor))
        {
            task = task with { LatestToolOutput = ToolOutputText.Clean(toolOutput) };
        }

        switch (hook.EffectiveEvent)
        {
            case "PreInvocation":
            {
                return task with
                {
                    Lifecycle = AgentLifecycle.Running,
                    Activity = AgentActivity.Thinking,
                    StartedAt = startsNewRound ? now : task.StartedAt,
                    // 新一轮开聊时清空第三行，让 lifecycle 文案兜底；轮内插入与"被唤醒续跑"都不清空
                    LatestStep = startsNewRound ? null : task.LatestStep,
                    ResponseBody = startsNewRound ? null : task.ResponseBody,
                    LatestToolOutput = startsNewRound ? null : task.LatestToolOutput,
                    CompletedAt = null,
                    Capabilities = [],
                    PromptQueued = false, // 排队接单，标记解除
                };
            }

            case "PreToolUse":
            {
                // 终态忽略任何工具调用启动（防复活守卫）
                if (task.IsTerminal) return task;

                var toolName = hook.ToolCall?.Name ?? "";
                if (toolName.Equals("ask_question", StringComparison.OrdinalIgnoreCase))
                {
                    var question = QuestionText(hook.ToolCall?.Args);
                    return WithStep(task with
                    {
                        Lifecycle = AgentLifecycle.WaitingAnswer,
                        Activity = AgentActivity.Thinking,
                        CompletedAt = null,
                        // 给作答能力：脚本 v3 对**这条调用**挂住连接（其它 PreToolUse 照旧立即放行），
                        // 手机作答后由 AgyHookOutput.QuestionReply 把答案写进回包的 reason。
                        // 与 Claude 同一条件（Claude 只在持连接的 PermissionRequest 上给这个位）——
                        // 且**没有手机连着时不给**：那种情况桥直接放行、终端弹框作答，作答入口是假的。
                        Capabilities = answerable ? [TaskCapability.Answer] : [],
                    }, question ?? "等待输入与选择");
                }

                // 等待态忽略其他工具调用（包括子代理派生），防止冲掉提问交互
                if (task.Lifecycle is AgentLifecycle.WaitingApproval or AgentLifecycle.WaitingAnswer)
                    return task;

                if (toolName.Equals("invoke_subagent", StringComparison.OrdinalIgnoreCase))
                {
                    // 子代理行只认真实子会话（其 PreInvocation 钩子到达时经父级路由建立，A1：
                    // 哈希占位轨已移除；遗留占位的前缀清理仍保留在 ApplyAgySubagent / PruneAgyGhostTasks）。
                    var step = FormatToolStep(toolName, hook.ToolCall?.Args, hook.Cwd) ?? "派生子代理";
                    return WithStep(task with
                    {
                        Lifecycle = AgentLifecycle.Running,
                        Activity = AgentActivity.Delegating,
                        CompletedAt = null,
                        Capabilities = [],
                    }, step);
                }

                var activity = ActivityFor(toolName, hook.ToolCall?.Args);
                var stepStr = FormatToolStep(toolName, hook.ToolCall?.Args, hook.Cwd);

                return task with
                {
                    Lifecycle = AgentLifecycle.Running,
                    Activity = activity,
                    LatestStep = WithStep(task, stepStr).LatestStep,
                    CompletedAt = null,
                    Capabilities = [],
                };
            }

            case "PostToolUse":
            {
                if (task.IsTerminal) return task;
                var toolName = hook.ToolCall?.Name ?? "";

                // 如果是 ask_question，PostToolUse 意味着用户回答完毕已放行
                if (toolName.Equals("ask_question", StringComparison.OrdinalIgnoreCase))
                {
                    return task with
                    {
                        Lifecycle = AgentLifecycle.Running,
                        Activity = AgentActivity.Thinking,
                        CompletedAt = null,
                    };
                }

                // 等待回答/审批期间，迟到的其他工具一律忽略（OpenCode 守卫 ①：乱序防御）
                if (task.Lifecycle is AgentLifecycle.WaitingApproval or AgentLifecycle.WaitingAnswer)
                    return task;

                if (!string.IsNullOrWhiteSpace(hook.Error))
                {
                    return WithStep(task with
                    {
                        Lifecycle = AgentLifecycle.Running,
                        Activity = AgentActivity.Thinking,
                        CompletedAt = null,
                        // 失败原文本身就是非结构文本，直接用；转录本 GENERIC 稍后到达时同理。
                        LatestToolOutput = ToolOutputText.Clean(hook.Error),
                    }, $"✗ {NormalizeText(hook.Error)}");
                }

                return task with
                {
                    Lifecycle = AgentLifecycle.Running,
                    Activity = task.Subagents.Any(s => !s.IsTerminal) ? AgentActivity.Delegating : AgentActivity.Thinking,
                    CompletedAt = null,
                    // TOOL 行只认转录本里的 GENERIC（非结构文本）；钩子首帧还没有本次结果，
                    // 这里不动，等下一次 PreInvocation/PostInvocation/Stop 读到再更新。
                };
            }

            case "PostInvocation":
            {
                if (task.IsTerminal) return task;
                if (task.Lifecycle is AgentLifecycle.WaitingApproval or AgentLifecycle.WaitingAnswer) return task;

                // 乱序守卫：若已有工具正在活动（非 Thinking），保持工具活动，绝不被 PostInvocation 洗回 Thinking
                var activity = task.Activity is not null and not AgentActivity.Thinking
                    ? task.Activity
                    : (task.Subagents.Any(s => !s.IsTerminal) ? AgentActivity.Delegating : AgentActivity.Thinking);

                return task with
                {
                    Lifecycle = AgentLifecycle.Running,
                    Activity = activity,
                    CompletedAt = null,
                };
            }

            case "Stop":
            {
                var isError = hook.TerminationReason == "error" || !string.IsNullOrWhiteSpace(hook.Error);
                // **子代理不再随父任务终态化**（2026-10-11 实测修正，用户报出"主任务完成后子代理卡片被收起"）。
                // 旧实现的前提是"invoke_subagent 为同步回合语义"，但实测这前提**不成立**：agy 的子代理是
                // **异步**的——父回合先 Stop（实测 16:50:28），子代理还在跑，10 秒后才回报并 resume 父任务
                // （16:50:38 的 PreInvocation）。旧代码在父 Stop 时无条件把未终态子代理扫成 succeeded，
                // 手机上就是"父任务一完成，还没跑完的子代理卡片就被收走"（succeeded 的子代理行 4 秒后淡出）。
                // 现在：成功 Stop **不动**子代理——每条子代理有自己的会话，由它自己的 Stop 收敛；
                // 只有**异常终止**才说明这一摊确实崩了，才级联扫成 interrupted。
                var finalizedSubagents = isError
                    ? task.Subagents.Select(s => s.IsTerminal ? s : s with
                    {
                        Lifecycle = AgentLifecycle.Interrupted,
                        Activity = null,
                        UpdatedAt = now,
                    }).ToList()
                    : task.Subagents;

                if (isError)
                {
                    return task with
                    {
                        Lifecycle = AgentLifecycle.Interrupted,
                        Activity = null,
                        Subagents = finalizedSubagents,
                        LatestStep = WithStep(task, $"✗ {hook.Error ?? hook.TerminationReason ?? "执行异常终止"}").LatestStep,
                        CompletedAt = now,
                        IsUnread = true,
                        Capabilities = [],
                        PromptQueued = false,
                    };
                }

                // 成功 Stop：排队徽章**保留当且仅当这一轮里用户自己提交过跟进**
                // （桥端队列已撤，2026-10-19：投递改成到达即注入，排队与否由 agy 的 Queued Messages 决定）。
                // 跟进回合的 PreInvocation 靠 wasQueued 保计时（startsNewRound 的 !wasQueued 守卫）
                // 和转录本复写守卫（`!task.PromptQueued` 才覆写 UserPrompt）：这里提前清掉，
                // 跟进回合会把排队文本误判成真新回合（计时重置 + 第二行被旧提示词顶掉）。
                if (task.Lifecycle == AgentLifecycle.Offline) return task;
                var keepQueued = task.PromptQueued;
                return task with
                {
                    Lifecycle = task.Lifecycle == AgentLifecycle.Interrupted ? AgentLifecycle.Interrupted : AgentLifecycle.Succeeded,
                    Activity = null,
                    Subagents = finalizedSubagents,
                    CompletedAt = now,
                    IsUnread = true,
                    Capabilities = [],
                    PromptQueued = keepQueued,
                };
            }

            default:
                return task;
        }
    }

    /// <summary>排队 prompt 检测（事件侧与 Maintain 心跳共用，A3）：运行中且 history.jsonl
    /// 出现晚于本轮起点的新 prompt 时返回该 prompt。</summary>
    public static (string Prompt, DateTimeOffset Timestamp)? DetectQueuedPrompt(string sessionID, TaskSnapshot task)
    {
        if (task.Lifecycle != AgentLifecycle.Running) return null;
        var (prompt, timestamp) = AgyHistoryReader.ExtractLatestPrompt(sessionID);
        if (prompt is null || timestamp is null) return null;
        if (timestamp.Value <= task.StartedAt) return null;
        if (prompt == task.UserPrompt) return null;
        // history.jsonl 记的是**注入进终端的那一行**：ConsoleKeystrokes 会把换行折成空格再回车
        // （见 ConsoleKeystrokes.NormalizeText），而 task.UserPrompt 保留手机原文（可多行）。
        // 逐字比较因此会把**本回合自己那条**误判成"回合中插入的排队提示词"——远程投递时
        // StartedAt 记在注入之后、history 落盘晚几十毫秒到几秒（实测 4.7s），时间戳守卫挡不住；
        // 误挂的徽章再被成功 Stop 的 keepQueued 保留，直至下一次 PreInvocation（若那条根本没排队，
        // 就永远不会来），手机上表现为"跑完了仍显示排队中"（2026-11-02 用户报出）。
        // 按注入时同样的折行规则归一化后比较，同一句话不再冒充排队。
        if (task.UserPrompt is { } current && ConsoleKeystrokes.NormalizeText(prompt) == ConsoleKeystrokes.NormalizeText(current))
            return null;
        return (prompt, timestamp.Value);
    }

    /// <summary>Stop 终稿落盘竞速补救（条目 1）：重读转录本，有纯文本终稿时经回显守卫补写第三行；
    /// 暂无则返回 null（由调用方保留登记、下个心跳再试）。</summary>
    public static TaskSnapshot? TryApplyLatePreview(TaskSnapshot task, string transcriptPath)
    {
        var (_, preview, _, full) = AgyTranscriptReader.ExtractLatest(transcriptPath);
        if (preview is null && full is null) return null;
        var next = task;
        if (preview is not null) next = WithStep(next, preview);
        if (full is not null) next = next with { ResponseBody = full };
        return next;
    }

    public static string? QuestionText(JsonElement? args)
    {
        if (args is not { ValueKind: JsonValueKind.Object } value) return null;
        if (value.TryGetProperty("questions", out var questions) && questions.ValueKind == JsonValueKind.Array)
        {
            var first = questions.EnumerateArray().FirstOrDefault();
            if (first.ValueKind == JsonValueKind.Object && first.TryGetProperty("question", out var q))
                return NormalizeText(q.GetString());
        }
        if (value.TryGetProperty("toolSummary", out var toolSummary))
            return NormalizeText(toolSummary.GetString());
        return null;
    }

    public static List<string> QuestionOptions(JsonElement? args)
    {
        var result = new List<string>();
        if (args is not { ValueKind: JsonValueKind.Object } value) return result;
        if (value.TryGetProperty("questions", out var questions) && questions.ValueKind == JsonValueKind.Array)
        {
            var first = questions.EnumerateArray().FirstOrDefault();
            if (first.ValueKind == JsonValueKind.Object && first.TryGetProperty("options", out var options) && options.ValueKind == JsonValueKind.Array)
            {
                foreach (var opt in options.EnumerateArray())
                {
                    if (opt.GetString() is { Length: > 0 } text) result.Add(text);
                }
            }
        }
        return result;
    }

    public static string? FormatToolStep(string? toolName, JsonElement? args, string cwd = "")
    {
        if (string.IsNullOrWhiteSpace(toolName)) return null;
        var tool = toolName.Trim();
        var detail = ExtractToolDetail(tool, args, cwd);
        return ToolStep.Compose(tool, detail);
    }

    public static string? ExtractToolDetail(string toolName, JsonElement? args, string cwd)
    {
        if (args is not { ValueKind: JsonValueKind.Object } value) return null;

        var lower = toolName.ToLowerInvariant();
        if (lower == "run_command" && value.TryGetProperty("CommandLine", out var cmd))
            return NormalizeText(cmd.GetString());

        // agy 1.4.3 起工具改名并收敛参数键：read_file/Path、write_file|edit_file/Path。
        // 1.4.2 及更早是 view_file/AbsolutePath、write_to_file|replace_file_content/TargetFile。
        // 两代键名都认——运行中的旧会话转录本、手机上看历史任务时仍按原样显示。
        if (lower is "read_file" or "view_file" &&
            FirstString(value, "Path", "AbsolutePath") is { } readPath)
            return RelativizePath(readPath, cwd);

        if (lower is "write_file" or "edit_file" or "write_to_file" or "replace_file_content" &&
            FirstString(value, "Path", "TargetFile") is { } writePath)
            return RelativizePath(writePath, cwd);

        if (lower is "search_web" && value.TryGetProperty("query", out var query))
            return NormalizeText(query.GetString());

        if (lower is "read_url_content" && value.TryGetProperty("Url", out var url))
            return NormalizeText(url.GetString());

        if (lower is "call_mcp_tool")
        {
            var server = value.TryGetProperty("ServerName", out var s) ? s.GetString() : null;
            var tName = value.TryGetProperty("ToolName", out var t) ? t.GetString() : null;
            if (server is not null && tName is not null) return $"{server}.{tName}";
            if (tName is not null) return tName;
        }

        if (lower is "manage_subagents" && value.TryGetProperty("Action", out var act))
            return NormalizeText(act.GetString());

        if (lower is "invoke_subagent")
        {
            // 1.4.3 起子代理参数平铺在根层级（TypeName / Role / Prompt），不再包一层数组；
            // 1.4.2 及更早是 Subagents: [{ Role, TypeName, Prompt }]。Prompt 一律不显示。
            if (value.TryGetProperty("Subagents", out var subs) && subs.ValueKind == JsonValueKind.Array)
            {
                var first = subs.EnumerateArray().FirstOrDefault();
                if (first.ValueKind == JsonValueKind.Object)
                    return NormalizeText(AgySubagentNames.FromElement(first) ?? "派生子代理");
            }

            var role = value.TryGetProperty("Role", out var roleProp) && roleProp.ValueKind == JsonValueKind.String
                ? roleProp.GetString()
                : null;
            var type = value.TryGetProperty("TypeName", out var typeProp) && typeProp.ValueKind == JsonValueKind.String
                ? typeProp.GetString()
                : null;
            return NormalizeText(AgySubagentNames.Pick(role, type) ?? "派生子代理");
        }

        // 白名单参数扫描（严格不含 Prompt）
        foreach (var key in SpecificArgKeys)
        {
            if (value.TryGetProperty(key, out var prop) && prop.GetString() is { Length: > 0 } text)
            {
                var clean = NormalizeText(text);
                if (!string.IsNullOrWhiteSpace(clean)) return clean;
            }
        }

        // 兜底：使用 toolAction 或 toolSummary（过滤与 Label 重复的前缀动词）
        if (value.TryGetProperty("toolAction", out var action) && action.GetString() is { Length: > 0 } actStr)
            return CleanActionVerb(toolName, NormalizeText(actStr));

        if (value.TryGetProperty("toolSummary", out var summary) && summary.GetString() is { Length: > 0 } sumStr)
            return CleanActionVerb(toolName, NormalizeText(sumStr));

        return null;
    }

    /// <summary>
    /// 路径缩写统一走三家的共享实现（2026-10-11 改）：工作区内→相对、家目录→<c>~/…</c>、其它→**全路径**。
    /// 旧实现在"工作区外"只留文件名（实测 `C:/Windows/win.ini` 显示成 `win.ini`），目录信息整条丢失，
    /// 与"不是工作区就写全路径"的规范冲突。
    /// </summary>
    private static string? RelativizePath(string? path, string cwd) => PathDisplay.Shorten(path, cwd);

    /// <summary>按顺序取第一个非空字符串参数（同一语义的新旧键名兼容用）。</summary>
    private static string? FirstString(JsonElement value, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (value.TryGetProperty(key, out var prop) &&
                prop.ValueKind == JsonValueKind.String &&
                prop.GetString() is { Length: > 0 } text)
                return text;
        }
        return null;
    }

    private static string? CleanActionVerb(string toolName, string? action)
    {
        if (string.IsNullOrWhiteSpace(action)) return null;
        var label = ToolStep.Label(toolName);
        if (action.StartsWith(label + " ", StringComparison.OrdinalIgnoreCase))
            action = action[(label.Length + 1)..].Trim();
        return action;
    }

    public static AgentActivity ActivityFor(string toolName, JsonElement? args)
    {
        var lower = toolName.ToLowerInvariant();
        if (lower is "read_file" or "view_file" or "read_url_content" or "read_resource" or "list_resources")
            return AgentActivity.Reading;

        if (lower is "search_web")
            return AgentActivity.Browsing;

        if (lower is "write_file" or "edit_file" or "write_to_file" or "replace_file_content")
            return AgentActivity.Editing;

        if (lower is "run_command")
        {
            var commandLine = args is { ValueKind: JsonValueKind.Object } val &&
                              val.TryGetProperty("CommandLine", out var cmd) ? cmd.GetString() : null;
            return ShellTestRun.Matches(commandLine) ? AgentActivity.Testing : AgentActivity.Executing;
        }

        if (lower is "invoke_subagent" or "send_message" or "manage_subagents")
            return AgentActivity.Delegating;

        if (lower.Contains("search") || lower.Contains("find") || lower.Contains("query"))
            return AgentActivity.Searching;

        if (lower.Contains("read") || lower.Contains("view"))
            return AgentActivity.Reading;

        if (lower.Contains("write") || lower.Contains("edit") || lower.Contains("patch"))
            return AgentActivity.Editing;

        return AgentActivity.Executing;
    }

    private static TaskSnapshot WithStep(TaskSnapshot task, string? candidate)
    {
        if (candidate is null) return task;
        // 守卫：候选文本若原样包含当前用户 Prompt（≥4 字），或与 Prompt 相同，判定为模型回显，予以丢弃
        var normCandidate = NormalizeText(candidate);
        var normPrompt = NormalizeText(task.UserPrompt);
        if (normCandidate is not null && normPrompt is not null)
        {
            if (normCandidate.Equals(normPrompt, StringComparison.OrdinalIgnoreCase)) return task;
            if (normPrompt.Length >= 4 && normCandidate.Contains(normPrompt, StringComparison.OrdinalIgnoreCase)) return task;
        }

        var clamped = candidate.Length > 220 ? candidate[..220] : candidate;
        return task with { LatestStep = clamped };
    }

    private static string? FormatModelName(string? modelName)
    {
        if (string.IsNullOrWhiteSpace(modelName) || modelName.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return null;
        return modelName.Split('/').Last().Trim();
    }

    private static string? NormalizeText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var result = string.Join(' ', value.Replace('\r', ' ').Replace('\n', ' ')
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return result.Length == 0 ? null : result;
    }
}

/// <summary>
/// agy 钩子的回包编码。与 <see cref="ClaudeHookOutput"/> 同位：**只有这一层认得出这条连接来自谁**，
/// 各家的答案形态在此落形。
///
/// 提问的答案**不能**用 PreToolUse 的 `overwrite` 写回工具入参（2026-10-14 探针实测证伪）：
/// args 层（Go 结构 `askQuestionEntryArg`）只有 `Question / Options([]string) / IsMultiSelect`
/// 三个字段，`selected_option_ids` / `skipped` / `write_in_response` 只活在 proto 层
/// （`exa.cortex_pb.AskQuestionEntry`）；灌进 args 会被 json unmarshal **静默丢弃**——
/// 探针里"带预填"的那次与"不带预填"的对照，工具结果逐字节相同（都是 `A1: User Skipped`）。
/// 唯一畅通的通道是**拒绝 + 理由**：内嵌文档原文 `reason` = "Explanation shown to the user/agent"，
/// 且同类通道已实测可达模型（工具报错全文进 transcript 的 step.error，模型后续会引用它）。
/// 于是手机上作答 = 终端不再弹框、答案随 reason 直接进模型。
/// </summary>
public static class AgyHookOutput
{
    public static byte[] Decision(bool allow) =>
        Encoding.UTF8.GetBytes($"{{\"decision\":\"{(allow ? "allow" : "deny")}\"}}\n");

    /// <summary>
    /// 把手机上的作答写成"带答案的拒绝"。
    /// 题目与**全部选项**一并写进理由：agy 的弹框属于工具自己的 UI，被拒绝就不会渲染，
    /// 终端那份记录里能留下的只有这段文字——把选项带上，终端才看得到"问了什么、有哪些选项"。
    /// </summary>
    public static byte[] QuestionReply(IReadOnlyList<QuestionAnswer> answers)
    {
        var body = new StringBuilder();
        body.Append("用户已在 AgentPager 手机端作答，请直接采用以下答复继续，不要再重复提问：\n");
        for (var index = 0; index < answers.Count; index++)
        {
            var answer = answers[index];
            body.Append($"Q{index + 1}: {answer.Question}\n");
            if (answer.Options is { Count: > 0 } choices)
                body.Append($"选项：{string.Join(" / ", choices)}\n");
            var entries = answer.Entries is { Count: > 0 } values ? string.Join("、", values) : "（未作答）";
            body.Append($"A{index + 1}: {entries}\n");
        }

        // 与 ClaudeHookOutput 同一口径：匿名对象 + 默认序列化器（非 ASCII 走 \uXXXX 转义，
        // 合法 JSON，agy 侧 Go 的 unmarshal 照常认）。
        var payload = new
        {
            decision = "deny",
            reason = body.ToString().TrimEnd('\n'),
        };
        return Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload) + "\n");
    }
}

public enum AntigravityPluginStatus { NotInstalled, Installed, Outdated }

public sealed class AgyHookConfiguration(string? configDirectory = null)
{
    public const string ManagedMarker = "Managed by AgentPager (Antigravity)";
    public const string TagName = "agentpager";
    public const string ScriptFileName = "agentpager-antigravity.js";
    private const string ResourceName = "AgentPager.Core.Resources.agentpager-antigravity.js";

    private static readonly Regex VersionPattern = new(
        @"^//\s*agentpager-antigravity\s+v(\d+)\s*$", RegexOptions.Multiline | RegexOptions.CultureInvariant);

    private static readonly Lazy<string> EmbeddedContent = new(LoadEmbedded);

    public string ConfigDirectory { get; } = configDirectory ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "config");

    public string HooksConfigPath => Path.Combine(ConfigDirectory, "hooks.json");
    public string ScriptPath => Path.Combine(ConfigDirectory, ScriptFileName);

    public static int? EmbeddedVersion => ParseVersion(EmbeddedContent.Value);

    public int? InstalledVersion
    {
        get
        {
            try { return File.Exists(ScriptPath) ? ParseVersion(File.ReadAllText(ScriptPath)) : null; }
            catch { return null; }
        }
    }

    public AntigravityPluginStatus Status
    {
        get
        {
            if (!File.Exists(HooksConfigPath))
                return AntigravityPluginStatus.NotInstalled;

            try
            {
                var hooksJson = File.ReadAllText(HooksConfigPath, Encoding.UTF8);
                var root = JsonNode.Parse(hooksJson) as JsonObject;
                var hasHook = root?[TagName] is JsonObject;

                if (!hasHook && !File.Exists(ScriptPath))
                    return AntigravityPluginStatus.NotInstalled;

                if (!hasHook || !File.Exists(ScriptPath))
                    return AntigravityPluginStatus.Outdated;

                var scriptMatch = Normalize(File.ReadAllText(ScriptPath)) == Normalize(EmbeddedContent.Value);
                if (!scriptMatch) return AntigravityPluginStatus.Outdated;

                var agyNode = root![TagName] as JsonObject;
                var hasAllEvents = agyNode?["PreToolUse"] is not null
                    && agyNode?["PostToolUse"] is not null
                    && agyNode?["PreInvocation"] is not null
                    && agyNode?["PostInvocation"] is not null
                    && agyNode?["Stop"] is not null;

                if (!hasAllEvents) return AntigravityPluginStatus.Outdated;

                return AntigravityPluginStatus.Installed;
            }
            catch
            {
                return AntigravityPluginStatus.Outdated;
            }
        }
    }

    public bool IsInstalled() => Status != AntigravityPluginStatus.NotInstalled;

    public HookConfigurationChange Install()
    {
        Directory.CreateDirectory(ConfigDirectory);

        // 1. 安装/更新 agentpager-antigravity.js
        var scriptContent = EmbeddedContent.Value;
        var existingScript = File.Exists(ScriptPath) ? File.ReadAllText(ScriptPath) : null;
        if (existingScript is null || Normalize(existingScript) != Normalize(scriptContent))
        {
            File.WriteAllText(ScriptPath, scriptContent, new UTF8Encoding(false));
        }

        // 2. 写入 ~/.gemini/config/hooks.json（统一正斜杠路径，杜绝转义与 BOM 问题）
        var normalizedScriptPath = ScriptPath.Replace('\\', '/');
        var hookCommand = $"node {normalizedScriptPath}";

        return MutateHooks(root =>
        {
            var agyConfig = new JsonObject
            {
                ["enabled"] = true,
                ["PreToolUse"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["matcher"] = "*",
                        ["hooks"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["type"] = "command",
                                ["command"] = $"{hookCommand} PreToolUse",
                                // 提问要挂到手机作答为止，5 秒不够（原有 5 秒会在作答前把脚本掐掉）。
                                // 挂长超时不等于会卡 12 分钟：脚本自己保证**非提问一律立刻回 allow**，
                                // 只有 ask_question 那条才留在等待里；脚本内部还有 HOLD_MS 上限兜底。
                                ["timeout"] = 720,
                            }
                        }
                    }
                },
                ["PostToolUse"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["matcher"] = "*",
                        ["hooks"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["type"] = "command",
                                ["command"] = $"{hookCommand} PostToolUse",
                                ["timeout"] = 5,
                            }
                        }
                    }
                },
                ["PreInvocation"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "command",
                        ["command"] = $"{hookCommand} PreInvocation",
                        ["timeout"] = 5,
                    }
                },
                ["PostInvocation"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "command",
                        ["command"] = $"{hookCommand} PostInvocation",
                        ["timeout"] = 5,
                    }
                },
                ["Stop"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "command",
                        ["command"] = $"{hookCommand} Stop",
                        // v4 起 Stop 要问桥拿排队（pull，本地回环毫秒级）：30 秒是给高负载的余量，
                        // 脚本自己 4 秒自收，平时不占用这个上限。
                        ["timeout"] = 30,
                    }
                },
            };

            root[TagName] = agyConfig;
            return root;
        });
    }

    public HookConfigurationChange Uninstall()
    {
        if (File.Exists(ScriptPath))
        {
            try
            {
                var content = File.ReadAllText(ScriptPath);
                if (content.Contains(ManagedMarker, StringComparison.Ordinal))
                    File.Delete(ScriptPath);
            }
            catch { }
        }

        return MutateHooks(root =>
        {
            root.Remove(TagName);
            return root;
        }, deleteWhenEmpty: true);
    }

    private HookConfigurationChange MutateHooks(Func<JsonObject, JsonObject> mutation, bool deleteWhenEmpty = false)
    {
        var original = File.Exists(HooksConfigPath) ? File.ReadAllText(HooksConfigPath, Encoding.UTF8) : null;
        JsonObject root;
        try { root = original is null ? [] : JsonNode.Parse(original)?.AsObject() ?? []; }
        catch (Exception error) { throw new InvalidDataException("Antigravity hooks.json 不是有效的 JSON。", error); }

        var result = mutation(root);
        var output = result.Count == 0 && deleteWhenEmpty
            ? null
            : result.ToJsonString(new JsonSerializerOptions { WriteIndented = true });

        if (Normalize(original) == Normalize(output)) return new(false);

        Directory.CreateDirectory(Path.GetDirectoryName(HooksConfigPath)!);
        var backup = original is null ? null : Backup(original);

        if (output is null)
        {
            File.Delete(HooksConfigPath);
        }
        else
        {
            // Windows 文件写入红线：必须使用 UTF-8 No-BOM
            File.WriteAllText(HooksConfigPath, output + Environment.NewLine, new UTF8Encoding(false));
        }

        return new(true, backup);
    }

    private string Backup(string contents)
    {
        var stem = $"{HooksConfigPath}.agentpager-backup-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
        var path = stem;
        for (var index = 1; File.Exists(path); index++) path = $"{stem}-{index}";
        File.WriteAllText(path, contents, new UTF8Encoding(false));
        return path;
    }

    private static string LoadEmbedded()
    {
        using var stream = typeof(AgyHookConfiguration).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException("缺少 Antigravity 胶水脚本嵌入资源。");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Replace("\r\n", "\n");
    }

    private static int? ParseVersion(string contents)
    {
        var match = VersionPattern.Match(contents);
        return match.Success && int.TryParse(match.Groups[1].Value, out var version) ? version : null;
    }

    private static string? Normalize(string? value) => value?.Replace("\r\n", "\n").Trim();
}

public static class AgyProcessResolver
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct PROCESSENTRY32
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern bool Process32First(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern bool Process32Next(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    private const uint TH32CS_SNAPPROCESS = 0x00000002;

    public static int ResolveHostPid(int startPid)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            return ResolveHostPidLinux(startPid);
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return startPid;
        try
        {
            var snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
            if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1)) return startPid;

            var parentMap = new Dictionary<uint, (uint ParentId, string Name)>();
            try
            {
                var entry = new PROCESSENTRY32 { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32>() };
                if (Process32First(snapshot, ref entry))
                {
                    do
                    {
                        parentMap[entry.th32ProcessID] = (entry.th32ParentProcessID, entry.szExeFile);
                    }
                    while (Process32Next(snapshot, ref entry));
                }
            }
            finally
            {
                CloseHandle(snapshot);
            }

            var curr = (uint)startPid;
            for (var depth = 0; depth < 5; depth++)
            {
                if (!parentMap.TryGetValue(curr, out var info)) break;
                if (info.Name.StartsWith("agy", StringComparison.OrdinalIgnoreCase))
                    return (int)curr;
                curr = info.ParentId;
            }

            return startPid;
        }
        catch
        {
            return startPid;
        }
    }

    private static int ResolveHostPidLinux(int startPid)
    {
        try
        {
            var curr = startPid;
            for (var depth = 0; depth < 6 && curr > 1; depth++)
            {
                var commPath = $"/proc/{curr}/comm";
                if (!File.Exists(commPath)) break;
                var comm = File.ReadAllText(commPath).Trim();
                if (comm.StartsWith("agy", StringComparison.OrdinalIgnoreCase))
                    return curr;

                var statPath = $"/proc/{curr}/stat";
                if (!File.Exists(statPath)) break;
                var stat = File.ReadAllText(statPath);
                var closeParen = stat.LastIndexOf(')');
                if (closeParen < 0 || closeParen + 2 >= stat.Length) break;
                var fields = stat[(closeParen + 2)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length < 2 || !int.TryParse(fields[1], out var ppid) || ppid <= 1 || ppid == curr)
                    break;
                curr = ppid;
            }
            return startPid;
        }
        catch
        {
            return startPid;
        }
    }
}

