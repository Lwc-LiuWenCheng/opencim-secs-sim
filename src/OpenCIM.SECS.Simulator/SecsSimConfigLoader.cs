using System.Text.Json;
using OpenCim.Secs.Connector;
using OpenCim.Secs.Contracts;

namespace OpenCim.Secs.Simulator;

/// <summary>严格 JSON 配置加载：拒绝未知字段、重复字段、错误路径上的非法值。</summary>
public static class SecsSimConfigLoader
{
    public static SecsSimConfig Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return ParseRoot(document.RootElement);
        }
        catch (JsonException ex)
        {
            throw new SecsSimConfigException("$", $"JSON 语法错误：{ex.Message}");
        }
    }

    public static SecsSimConfig LoadFile(string path) => Parse(File.ReadAllText(path));

    public static async Task<SecsSimConfig> LoadFileAsync(string path, CancellationToken cancellationToken = default)
    {
        var json = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        return Parse(json);
    }

    private static SecsSimConfig ParseRoot(JsonElement root)
    {
        var path = "$";
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw Error(path, "配置根必须是对象");
        }

        string? format = null;
        int? version = null;
        List<SecsSimProfile>? profiles = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var property in root.EnumerateObject())
        {
            EnsureUnique(seen, property.Name, path);
            var propertyPath = $"{path}.{property.Name}";
            switch (property.Name)
            {
                case "format":
                    format = RequireString(property.Value, propertyPath);
                    break;
                case "version":
                    version = RequireInt(property.Value, propertyPath, 1, 1);
                    break;
                case "profiles":
                    profiles = ParseProfiles(property.Value, propertyPath);
                    break;
                default:
                    throw Error(propertyPath, $"未知字段 '{property.Name}'");
            }
        }

        if (format is null)
        {
            throw Error("$.format", "缺少必填字段");
        }

        if (!string.Equals(format, "secs-sim", StringComparison.Ordinal))
        {
            throw Error("$.format", "必须是 \"secs-sim\"");
        }

        if (version is null)
        {
            throw Error("$.version", "缺少必填字段");
        }

        if (profiles is null)
        {
            throw Error("$.profiles", "缺少必填字段");
        }

        if (profiles.Count == 0)
        {
            throw Error("$.profiles", "至少需要一个 profile");
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < profiles.Count; index++)
        {
            if (!names.Add(profiles[index].Name))
            {
                throw Error($"$.profiles[{index}].name", $"profile 名称重复：'{profiles[index].Name}'");
            }
        }

        return new SecsSimConfig { Profiles = profiles };
    }

    private static List<SecsSimProfile> ParseProfiles(JsonElement value, string path)
    {
        if (value.ValueKind != JsonValueKind.Array)
        {
            throw Error(path, "必须是数组");
        }

        var profiles = new List<SecsSimProfile>();
        var index = 0;
        foreach (var element in value.EnumerateArray())
        {
            profiles.Add(ParseProfile(element, $"{path}[{index}]"));
            index++;
        }

        return profiles;
    }

    private static SecsSimProfile ParseProfile(JsonElement element, string path)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw Error(path, "profile 必须是对象");
        }

        string? name = null;
        ConnectorRole? role = null;
        string? listenHost = null;
        int? listenPort = null;
        string? remoteHost = null;
        int? remotePort = null;
        ushort deviceId = 0;
        List<SecsSimReply>? replies = null;
        List<SecsSimSend>? sends = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var property in element.EnumerateObject())
        {
            EnsureUnique(seen, property.Name, path);
            var propertyPath = $"{path}.{property.Name}";
            switch (property.Name)
            {
                case "name":
                    name = RequireString(property.Value, propertyPath);
                    break;
                case "role":
                    role = RequireString(property.Value, propertyPath) switch
                    {
                        "passive" => ConnectorRole.Passive,
                        "active" => ConnectorRole.Active,
                        var other => throw Error(propertyPath, $"未知角色 '{other}'，必须是 passive 或 active"),
                    };
                    break;
                case "listenHost":
                    listenHost = RequireString(property.Value, propertyPath);
                    break;
                case "listenPort":
                    listenPort = RequireInt(property.Value, propertyPath, 1, 65535);
                    break;
                case "remoteHost":
                    remoteHost = RequireString(property.Value, propertyPath);
                    break;
                case "remotePort":
                    remotePort = RequireInt(property.Value, propertyPath, 1, 65535);
                    break;
                case "deviceId":
                    deviceId = (ushort)RequireInt(property.Value, propertyPath, 0, 65535);
                    break;
                case "replies":
                    replies = ParseReplies(property.Value, propertyPath);
                    break;
                case "sends":
                    sends = ParseSends(property.Value, propertyPath);
                    break;
                default:
                    throw Error(propertyPath, $"未知字段 '{property.Name}'");
            }
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            throw Error($"{path}.name", "必须是非空字符串");
        }

        if (role is null)
        {
            throw Error($"{path}.role", "缺少必填字段");
        }

        if (replies is null)
        {
            throw Error($"{path}.replies", "缺少必填字段");
        }

        if (sends is null)
        {
            throw Error($"{path}.sends", "缺少必填字段");
        }

        if (role == ConnectorRole.Passive)
        {
            if (remoteHost is not null || remotePort is not null)
            {
                throw Error($"{path}.remoteHost", "passive profile 不允许 remoteHost/remotePort");
            }

            if (listenPort is null)
            {
                throw Error($"{path}.listenPort", "passive profile 缺少必填字段");
            }

            listenHost ??= "127.0.0.1";
            if (string.IsNullOrWhiteSpace(listenHost))
            {
                throw Error($"{path}.listenHost", "必须是非空字符串");
            }
        }
        else
        {
            if (listenHost is not null || listenPort is not null)
            {
                throw Error($"{path}.listenHost", "active profile 不允许 listenHost/listenPort");
            }

            if (string.IsNullOrWhiteSpace(remoteHost))
            {
                throw Error($"{path}.remoteHost", "active profile 缺少必填字段");
            }

            if (remotePort is null)
            {
                throw Error($"{path}.remotePort", "active profile 缺少必填字段");
            }
        }

        var replyKeys = new HashSet<(byte Stream, byte Function)>();
        for (var index = 0; index < replies.Count; index++)
        {
            var reply = replies[index];
            if (!replyKeys.Add((reply.Stream, reply.Function)))
            {
                throw Error($"{path}.replies[{index}]", $"重复的回复规则 S{reply.Stream}F{reply.Function}");
            }
        }

        var sendNames = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < sends.Count; index++)
        {
            if (!sendNames.Add(sends[index].Name))
            {
                throw Error($"{path}.sends[{index}].name", $"发送名称重复：'{sends[index].Name}'");
            }
        }

        return new SecsSimProfile
        {
            Name = name,
            Role = role.Value,
            ListenHost = listenHost,
            ListenPort = listenPort,
            RemoteHost = remoteHost,
            RemotePort = remotePort,
            DeviceId = deviceId,
            Replies = replies,
            Sends = sends,
        };
    }

    private static List<SecsSimReply> ParseReplies(JsonElement value, string path)
    {
        if (value.ValueKind != JsonValueKind.Array)
        {
            throw Error(path, "必须是数组");
        }

        var replies = new List<SecsSimReply>();
        var index = 0;
        foreach (var element in value.EnumerateArray())
        {
            replies.Add(ParseReply(element, $"{path}[{index}]"));
            index++;
        }

        return replies;
    }

    private static SecsSimReply ParseReply(JsonElement element, string path)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw Error(path, "回复规则必须是对象");
        }

        byte? stream = null;
        byte? function = null;
        SecsItem? body = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var property in element.EnumerateObject())
        {
            EnsureUnique(seen, property.Name, path);
            var propertyPath = $"{path}.{property.Name}";
            switch (property.Name)
            {
                case "stream":
                    stream = ParseStream(property.Value, propertyPath);
                    break;
                case "function":
                    function = ParseReplyFunction(property.Value, propertyPath);
                    break;
                case "body":
                    body = ParseOptionalBody(property.Value, propertyPath);
                    break;
                default:
                    throw Error(propertyPath, $"未知字段 '{property.Name}'");
            }
        }

        if (stream is null)
        {
            throw Error($"{path}.stream", "缺少必填字段");
        }

        if (function is null)
        {
            throw Error($"{path}.function", "缺少必填字段");
        }

        return new SecsSimReply { Stream = stream.Value, Function = function.Value, Body = body };
    }

    private static List<SecsSimSend> ParseSends(JsonElement value, string path)
    {
        if (value.ValueKind != JsonValueKind.Array)
        {
            throw Error(path, "必须是数组");
        }

        var sends = new List<SecsSimSend>();
        var index = 0;
        foreach (var element in value.EnumerateArray())
        {
            sends.Add(ParseSend(element, $"{path}[{index}]"));
            index++;
        }

        return sends;
    }

    private static SecsSimSend ParseSend(JsonElement element, string path)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw Error(path, "发送规则必须是对象");
        }

        string? name = null;
        byte? stream = null;
        byte? function = null;
        var w = true;
        SecsItem? body = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var property in element.EnumerateObject())
        {
            EnsureUnique(seen, property.Name, path);
            var propertyPath = $"{path}.{property.Name}";
            switch (property.Name)
            {
                case "name":
                    name = RequireString(property.Value, propertyPath);
                    break;
                case "stream":
                    stream = ParseStream(property.Value, propertyPath);
                    break;
                case "function":
                    function = ParseSendFunction(property.Value, propertyPath);
                    break;
                case "w":
                    w = RequireBool(property.Value, propertyPath);
                    break;
                case "body":
                    body = ParseOptionalBody(property.Value, propertyPath);
                    break;
                default:
                    throw Error(propertyPath, $"未知字段 '{property.Name}'");
            }
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            throw Error($"{path}.name", "必须是非空字符串");
        }

        if (stream is null)
        {
            throw Error($"{path}.stream", "缺少必填字段");
        }

        if (function is null)
        {
            throw Error($"{path}.function", "缺少必填字段");
        }

        if (function == 255 && w)
        {
            throw Error($"{path}.w", "function=255 时 w 必须为 false");
        }

        return new SecsSimSend { Name = name, Stream = stream.Value, Function = function.Value, W = w, Body = body };
    }

    private static byte ParseStream(JsonElement value, string path) => (byte)RequireInt(value, path, 0, 127);

    private static byte ParseReplyFunction(JsonElement value, string path)
    {
        var function = RequireInt(value, path, 1, 254);
        if (function % 2 == 0)
        {
            throw Error(path, "回复 function 必须是 1–254 的奇数");
        }

        return (byte)function;
    }

    private static byte ParseSendFunction(JsonElement value, string path)
    {
        var function = RequireInt(value, path, 1, 255);
        if (function % 2 == 0)
        {
            throw Error(path, "发送 function 必须是 1–255 的奇数");
        }

        return (byte)function;
    }

    private static SecsItem? ParseOptionalBody(JsonElement value, string path)
        => value.ValueKind == JsonValueKind.Null ? null : SecsSimItemJson.Parse(value, path);

    private static string RequireString(JsonElement value, string path)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            throw Error(path, "必须是字符串");
        }

        return value.GetString()!;
    }

    private static int RequireInt(JsonElement value, string path, int min, int max)
    {
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number) || number < min || number > max)
        {
            throw Error(path, $"必须是 {min}–{max} 的整数");
        }

        return number;
    }

    private static bool RequireBool(JsonElement value, string path)
    {
        if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw Error(path, "必须是 true/false");
        }

        return value.GetBoolean();
    }

    private static void EnsureUnique(HashSet<string> seen, string name, string path)
    {
        if (!seen.Add(name))
        {
            throw Error($"{path}.{name}", "字段重复");
        }
    }

    private static SecsSimConfigException Error(string path, string message) => new(path, message);
}
