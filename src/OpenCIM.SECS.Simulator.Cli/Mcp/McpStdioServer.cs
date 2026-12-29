using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenCim.Secs.Simulator;

namespace OpenCim.Secs.Simulator.Cli;

/// <summary>
/// 最小 MCP stdio 适配层：以 UTF-8 换行分隔的 JSON-RPC 2.0 在 stdin/stdout 上暴露
/// 8 个 SECS-SIM 工具，供 AI 客户端作为主入口使用。诊断信息只写 stderr。
/// </summary>
internal static class McpStdioServer
{
    private const string DefaultProtocolVersion = "2024-11-05";

    private const int ParseErrorCode = -32700;
    private const int InvalidRequestCode = -32600;
    private const int MethodNotFoundCode = -32601;
    private const int InvalidParamsCode = -32602;
    private const int InternalErrorCode = -32603;

    private const int DefaultLogLimit = 200;
    private const int MaxLogLimit = 5000;

    private static readonly JsonSerializerOptions RpcJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    private static readonly HashSet<string> KnownTools = new(StringComparer.Ordinal)
    {
        "secs_sim_start",
        "secs_sim_open_session",
        "secs_sim_get_state",
        "secs_sim_send",
        "secs_sim_close_session",
        "secs_sim_flush",
        "secs_sim_read_log",
        "secs_sim_shutdown",
    };

    private const string ToolsJson = """
        {
          "tools": [
            {
              "name": "secs_sim_start",
              "description": "启动本地 SECS-SIM 宿主（后台 daemon）并返回状态。实例未运行时必须提供 configPath；实例已在运行且未指定 configPath 时返回当前状态，若指定了不同配置则报 already_started。典型流程：secs_sim_start → secs_sim_open_session → 轮询 secs_sim_get_state 直到 Selected → secs_sim_send → secs_sim_read_log → secs_sim_close_session / secs_sim_shutdown。",
              "inputSchema": {
                "type": "object",
                "properties": {
                  "configPath": {
                    "type": "string",
                    "description": "SECS-SIM 配置文件路径；实例未运行时必填"
                  },
                  "logPath": {
                    "type": "string",
                    "description": "可选日志文件路径"
                  }
                }
              }
            },
            {
              "name": "secs_sim_open_session",
              "description": "在本地宿主上打开一个会话并返回 SessionInfo（sessionId/profile/role/state）。可用 profile 选择配置中的 profile，省略则使用默认 profile。典型流程：secs_sim_start → secs_sim_open_session → 轮询 secs_sim_get_state 直到 Selected → secs_sim_send → secs_sim_read_log → secs_sim_close_session / secs_sim_shutdown。",
              "inputSchema": {
                "type": "object",
                "properties": {
                  "profile": {
                    "type": "string",
                    "description": "可选 profile 名称；省略使用配置默认 profile"
                  }
                }
              }
            },
            {
              "name": "secs_sim_get_state",
              "description": "查询会话状态：提供 sessionId 时返回该会话的 SessionInfo；省略时返回 {\"sessions\":[...]}。打开会话后应轮询本工具直到 state 为 Selected 再发送消息。典型流程：secs_sim_start → secs_sim_open_session → 轮询 secs_sim_get_state 直到 Selected → secs_sim_send → secs_sim_read_log → secs_sim_close_session / secs_sim_shutdown。",
              "inputSchema": {
                "type": "object",
                "properties": {
                  "sessionId": {
                    "type": "string",
                    "description": "可选会话 ID；省略则列出全部会话"
                  }
                }
              }
            },
            {
              "name": "secs_sim_send",
              "description": "向指定会话发送配置中命名的 SECS 消息（name 来自 profile 的 sends 定义），返回发送结果。典型流程：secs_sim_start → secs_sim_open_session → 轮询 secs_sim_get_state 直到 Selected → secs_sim_send → secs_sim_read_log → secs_sim_close_session / secs_sim_shutdown。",
              "inputSchema": {
                "type": "object",
                "properties": {
                  "sessionId": {
                    "type": "string",
                    "description": "会话 ID"
                  },
                  "name": {
                    "type": "string",
                    "description": "要发送的消息名（profile 的 sends 定义）"
                  }
                },
                "required": ["sessionId", "name"]
              }
            },
            {
              "name": "secs_sim_close_session",
              "description": "关闭指定会话。典型流程：secs_sim_start → secs_sim_open_session → 轮询 secs_sim_get_state 直到 Selected → secs_sim_send → secs_sim_read_log → secs_sim_close_session / secs_sim_shutdown。",
              "inputSchema": {
                "type": "object",
                "properties": {
                  "sessionId": {
                    "type": "string",
                    "description": "要关闭的会话 ID"
                  }
                },
                "required": ["sessionId"]
              }
            },
            {
              "name": "secs_sim_flush",
              "description": "把宿主日志缓冲刷新到磁盘，确保 secs_sim_read_log 能读到最新记录。典型流程：secs_sim_start → secs_sim_open_session → 轮询 secs_sim_get_state 直到 Selected → secs_sim_send → secs_sim_read_log → secs_sim_close_session / secs_sim_shutdown。",
              "inputSchema": {
                "type": "object",
                "properties": {}
              }
            },
            {
              "name": "secs_sim_read_log",
              "description": "分页读取宿主日志，可按 kind/sessionId/stream/function/event 过滤，返回 {total, offset, limit, nextLine, entries}；limit 默认 200（1–5000），offset 默认 0。典型流程：secs_sim_start → secs_sim_open_session → 轮询 secs_sim_get_state 直到 Selected → secs_sim_send → secs_sim_read_log → secs_sim_close_session / secs_sim_shutdown。",
              "inputSchema": {
                "type": "object",
                "properties": {
                  "kind": {
                    "type": "string",
                    "description": "可选日志 kind 过滤"
                  },
                  "sessionId": {
                    "type": "string",
                    "description": "可选会话 ID 过滤"
                  },
                  "stream": {
                    "type": "integer",
                    "minimum": 0,
                    "maximum": 127,
                    "description": "可选 SECS Stream（0–127）"
                  },
                  "function": {
                    "type": "integer",
                    "minimum": 0,
                    "maximum": 255,
                    "description": "可选 SECS Function（0–255）"
                  },
                  "event": {
                    "type": "string",
                    "description": "可选事件名过滤"
                  },
                  "limit": {
                    "type": "integer",
                    "minimum": 1,
                    "maximum": 5000,
                    "default": 200,
                    "description": "每页条数，默认 200"
                  },
                  "offset": {
                    "type": "integer",
                    "minimum": 0,
                    "default": 0,
                    "description": "分页偏移，默认 0"
                  }
                }
              }
            },
            {
              "name": "secs_sim_shutdown",
              "description": "停止本地 SECS-SIM 宿主。警告：会停止宿主并关闭其全部会话，影响共用该宿主的 UI 与其他客户端；只想结束自己的会话时请用 secs_sim_close_session。典型流程：secs_sim_start → secs_sim_open_session → 轮询 secs_sim_get_state 直到 Selected → secs_sim_send → secs_sim_read_log → secs_sim_close_session / secs_sim_shutdown。",
              "inputSchema": {
                "type": "object",
                "properties": {}
              }
            }
          ]
        }
        """;

    public static async Task<int> RunAsync(
        string instance,
        Stream input,
        Stream output,
        TextWriter stderr,
        CancellationToken cancellationToken = default)
    {
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        using var reader = new StreamReader(
            input,
            encoding,
            detectEncodingFromByteOrderMarks: true,
            bufferSize: 1024,
            leaveOpen: true);
        using var writer = new StreamWriter(output, encoding, bufferSize: 1024, leaveOpen: true)
        {
            AutoFlush = false,
            NewLine = "\n",
        };

        // 部分标准输入流（如管道）不响应 ReadLineAsync 的取消令牌，这里用取消信号
        // 与读取任务赛跑，确保收到取消请求时能及时退出而不必等待 EOF。
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellationRegistration = cancellationToken.Register(
            static state => ((TaskCompletionSource)state!).TrySetResult(),
            canceled);
        try
        {
            while (true)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return 0;
                }

                string? line;
                var readTask = reader.ReadLineAsync(cancellationToken).AsTask();
                try
                {
                    if (await Task.WhenAny(readTask, canceled.Task).ConfigureAwait(false) != readTask)
                    {
                        Observe(readTask);
                        return 0;
                    }

                    line = await readTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return 0;
                }
                catch (IOException ex)
                {
                    await stderr.WriteLineAsync($"secssim mcp: 读取标准输入失败：{ex.Message}").ConfigureAwait(false);
                    return 1;
                }

                if (line is null)
                {
                    return 0;
                }

                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                var response = await HandleLineAsync(instance, line, cancellationToken).ConfigureAwait(false);
                if (response is null)
                {
                    continue;
                }

                await writer.WriteLineAsync(response.ToJsonString(RpcJson)).ConfigureAwait(false);
                await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return 0;
        }
    }

    private static void Observe(Task task)
        => _ = task.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    private static async Task<JsonObject?> HandleLineAsync(string instance, string line, CancellationToken cancellationToken)
    {
        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(line);
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return ErrorResponse(null, ParseErrorCode, "Parse error");
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            return ErrorResponse(null, InvalidRequestCode, "Invalid Request");
        }

        JsonElement? id = null;
        var hasId = root.TryGetProperty("id", out var idElement);
        if (hasId)
        {
            if (idElement.ValueKind is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.Null))
            {
                return ErrorResponse(null, InvalidRequestCode, "Invalid Request");
            }

            id = idElement.Clone();
        }

        if (!root.TryGetProperty("jsonrpc", out var jsonrpcElement)
            || jsonrpcElement.ValueKind != JsonValueKind.String
            || jsonrpcElement.GetString() != "2.0"
            || !root.TryGetProperty("method", out var methodElement)
            || methodElement.ValueKind != JsonValueKind.String)
        {
            return ErrorResponse(id, InvalidRequestCode, "Invalid Request");
        }

        var method = methodElement.GetString()!;
        JsonElement? parameters = root.TryGetProperty("params", out var paramsElement)
            && paramsElement.ValueKind != JsonValueKind.Null
            ? paramsElement
            : null;

        if (!hasId)
        {
            // 所有无 id 的消息（含 notifications/initialized 与其他通知）均为通知，不响应。
            return null;
        }

        switch (method)
        {
            case "initialize":
            {
                if (parameters is { } supplied && supplied.ValueKind != JsonValueKind.Object)
                {
                    return ErrorResponse(id, InvalidParamsCode, "Invalid params");
                }

                var protocolVersion = DefaultProtocolVersion;
                if (parameters is { } initParams
                    && initParams.TryGetProperty("protocolVersion", out var versionElement)
                    && versionElement.ValueKind == JsonValueKind.String)
                {
                    protocolVersion = versionElement.GetString() ?? DefaultProtocolVersion;
                }

                var result = new JsonObject
                {
                    ["protocolVersion"] = protocolVersion,
                    ["capabilities"] = new JsonObject
                    {
                        ["tools"] = new JsonObject { ["listChanged"] = false },
                    },
                    ["serverInfo"] = new JsonObject
                    {
                        ["name"] = "secssim",
                        ["version"] = "0.1.0",
                    },
                };
                return ResultResponse(id, result);
            }

            case "notifications/initialized":
                return ResultResponse(id, new JsonObject());

            case "ping":
                return ResultResponse(id, new JsonObject());

            case "tools/list":
            {
                if (parameters is { } supplied && supplied.ValueKind != JsonValueKind.Object)
                {
                    return ErrorResponse(id, InvalidParamsCode, "Invalid params");
                }

                return ResultResponse(id, JsonNode.Parse(ToolsJson)!);
            }

            case "tools/call":
                return await HandleToolsCallAsync(instance, id, parameters, cancellationToken).ConfigureAwait(false);

            default:
                return ErrorResponse(id, MethodNotFoundCode, $"Method not found: {method}");
        }
    }

    private static async Task<JsonObject> HandleToolsCallAsync(
        string instance,
        JsonElement? id,
        JsonElement? parameters,
        CancellationToken cancellationToken)
    {
        if (parameters is not { } callParams || callParams.ValueKind != JsonValueKind.Object)
        {
            return ErrorResponse(id, InvalidParamsCode, "Invalid params: params 必须是对象。");
        }

        if (!callParams.TryGetProperty("name", out var nameElement)
            || nameElement.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(nameElement.GetString()))
        {
            return ErrorResponse(id, InvalidParamsCode, "Invalid params: 缺少工具名 name。");
        }

        var toolName = nameElement.GetString()!;
        if (!KnownTools.Contains(toolName))
        {
            return ErrorResponse(id, InvalidParamsCode, $"Invalid params: 未知工具 {toolName}。");
        }

        var arguments = default(JsonElement);
        if (callParams.TryGetProperty("arguments", out var argsElement))
        {
            if (argsElement.ValueKind == JsonValueKind.Object)
            {
                arguments = argsElement;
            }
            else if (argsElement.ValueKind != JsonValueKind.Null)
            {
                return ErrorResponse(id, InvalidParamsCode, "Invalid params: arguments 必须是对象。");
            }
        }

        try
        {
            var result = await CallToolAsync(instance, toolName, arguments, cancellationToken).ConfigureAwait(false);
            return ResultResponse(id, result);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ErrorResponse(id, InternalErrorCode, $"Internal error: {ex.Message}");
        }
    }

    private static async Task<JsonObject> CallToolAsync(
        string instance,
        string name,
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        try
        {
            var data = await InvokeToolAsync(instance, name, arguments, cancellationToken).ConfigureAwait(false);
            return TextResult(CliJson.SerializeSuccess(data), isError: false);
        }
        catch (CliException ex)
        {
            return TextResult(CliJson.SerializeError(ex.ToApiError()), isError: true);
        }
    }

    private static async Task<object?> InvokeToolAsync(
        string instance,
        string name,
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        switch (name)
        {
            case "secs_sim_start":
                return await StartAsync(instance, arguments, cancellationToken).ConfigureAwait(false);

            case "secs_sim_open_session":
            {
                var profile = OptionalString(arguments, "profile");
                using var client = HostClient.Connect(instance);
                return await client.OpenSessionAsync(profile, cancellationToken).ConfigureAwait(false);
            }

            case "secs_sim_get_state":
            {
                var sessionId = OptionalString(arguments, "sessionId");
                using var client = HostClient.Connect(instance);
                if (!string.IsNullOrEmpty(sessionId))
                {
                    return await client.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
                }

                var sessions = await client.ListSessionsAsync(cancellationToken).ConfigureAwait(false);
                return new SessionsResponse(sessions);
            }

            case "secs_sim_send":
            {
                var sessionId = RequiredString(arguments, "sessionId");
                var messageName = RequiredString(arguments, "name");
                using var client = HostClient.Connect(instance);
                return await client.SendAsync(sessionId, messageName, cancellationToken).ConfigureAwait(false);
            }

            case "secs_sim_close_session":
            {
                var sessionId = RequiredString(arguments, "sessionId");
                using var client = HostClient.Connect(instance);
                return await client.CloseSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
            }

            case "secs_sim_flush":
            {
                using var client = HostClient.Connect(instance);
                return await client.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            case "secs_sim_read_log":
            {
                var filter = new SecsSimLogFilter
                {
                    Kind = NullIfEmpty(OptionalString(arguments, "kind")),
                    SessionId = NullIfEmpty(OptionalString(arguments, "sessionId")),
                    Stream = OptionalInt(arguments, "stream", 0, 127),
                    Function = OptionalInt(arguments, "function", 0, 255),
                    Event = NullIfEmpty(OptionalString(arguments, "event")),
                };
                var limit = OptionalInt(arguments, "limit", 1, MaxLogLimit) ?? DefaultLogLimit;
                var offset = OptionalInt(arguments, "offset", 0, int.MaxValue) ?? 0;
                using var client = HostClient.Connect(instance);
                return await client.ReadLogsAsync(filter, limit, offset, cancellationToken).ConfigureAwait(false);
            }

            case "secs_sim_shutdown":
                return await DaemonLauncher.StopAsync(instance, cancellationToken).ConfigureAwait(false);

            default:
                throw CliException.Usage($"未知工具：{name}");
        }
    }

    private static async Task<HostStatus> StartAsync(
        string instance,
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        var configPath = NullIfEmpty(OptionalString(arguments, "configPath"));
        var logPath = NullIfEmpty(OptionalString(arguments, "logPath"));

        HostClient? probe = null;
        try
        {
            try
            {
                probe = HostClient.Connect(instance);
            }
            catch (CliException ex) when (ex.Code == "not_started")
            {
                // 实例未运行，继续走启动流程。
            }

            HostStatus? status = null;
            if (probe is not null)
            {
                try
                {
                    status = await probe.GetStatusAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (CliException ex) when (ex.Code is "daemon_unavailable" or "not_started")
                {
                    status = null;
                }
            }

            if (status is not null)
            {
                if (configPath is not null)
                {
                    var requested = NormalizePath(configPath);
                    if (!string.Equals(requested, probe!.Metadata.ConfigPath, PathComparison))
                    {
                        throw new CliException(
                            "already_started",
                            $"实例 '{instance}' 已用另一配置运行（当前配置：{probe.Metadata.ConfigPath}），不能切换为 {requested}。",
                            4);
                    }
                }

                return status;
            }

            if (configPath is null)
            {
                throw CliException.Usage("secs_sim_start 需要 configPath（实例未运行时必填）。");
            }

            return await DaemonLauncher.StartAsync(instance, configPath, logPath, 0, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            probe?.Dispose();
        }
    }

    private static string? OptionalString(JsonElement arguments, string name)
    {
        if (arguments.ValueKind != JsonValueKind.Object || !arguments.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Null => null,
            _ => throw CliException.Usage($"参数 {name} 必须是字符串。"),
        };
    }

    private static string RequiredString(JsonElement arguments, string name)
    {
        var value = OptionalString(arguments, name);
        if (string.IsNullOrEmpty(value))
        {
            throw CliException.Usage($"缺少必需字符串参数 {name}。");
        }

        return value;
    }

    private static int? OptionalInt(JsonElement arguments, string name, int min, int max)
    {
        if (arguments.ValueKind != JsonValueKind.Object
            || !arguments.TryGetProperty(name, out var value)
            || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number))
        {
            throw CliException.Usage($"参数 {name} 必须是整数。");
        }

        if (number < min || number > max)
        {
            throw CliException.Usage($"{name} 必须是 {min}–{max} 的整数。");
        }

        return number;
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static string NormalizePath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw CliException.Usage($"configPath 无效：{ex.Message}");
        }
    }

    private static StringComparison PathComparison
        => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static JsonObject TextResult(string text, bool isError)
    {
        var result = new JsonObject
        {
            ["content"] = new JsonArray(new JsonObject
            {
                ["type"] = "text",
                ["text"] = text,
            }),
        };
        if (isError)
        {
            result["isError"] = true;
        }

        return result;
    }

    private static JsonObject ResultResponse(JsonElement? id, JsonNode result)
    {
        var response = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = ToIdNode(id),
        };
        response["result"] = result;
        return response;
    }

    private static JsonObject ErrorResponse(JsonElement? id, int code, string message)
        => new()
        {
            ["jsonrpc"] = "2.0",
            ["id"] = ToIdNode(id),
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message,
            },
        };

    private static JsonNode? ToIdNode(JsonElement? id)
    {
        if (id is not { } value || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return JsonNode.Parse(value.GetRawText());
    }
}
