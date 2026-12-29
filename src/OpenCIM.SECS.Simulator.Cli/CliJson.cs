using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace OpenCim.Secs.Simulator.Cli;

internal static class CliJson
{
    private static readonly JsonSerializerOptions CompactOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly JsonSerializerOptions IndentedOptions = new(CompactOptions)
    {
        WriteIndented = true,
    };

    private static readonly CliJsonContext CompactContext = new(CompactOptions);

    private static readonly CliJsonContext IndentedContext = new(IndentedOptions);

    public static JsonSerializerOptions Default => CompactOptions;

    public static JsonSerializerOptions Indented => IndentedOptions;

    public static string Serialize<T>(T value, bool indented = false)
    {
        var typeInfo = GetTypeInfo<T>(indented);
        return JsonSerializer.Serialize(value, typeInfo);
    }

    public static T? Deserialize<T>(string json)
        => JsonSerializer.Deserialize(json, GetTypeInfo<T>(indented: false));

    public static string SerializeSuccess(object? data, bool indented = false)
        => data switch
        {
            VersionResponse value => SerializeEnvelope(new SuccessEnvelope<VersionResponse>(true, value), indented),
            ValidateResponse value => SerializeEnvelope(new SuccessEnvelope<ValidateResponse>(true, value), indented),
            HostStatus value => SerializeEnvelope(new SuccessEnvelope<HostStatus>(true, value), indented),
            UiResponse value => SerializeEnvelope(new SuccessEnvelope<UiResponse>(true, value), indented),
            SessionInfo value => SerializeEnvelope(new SuccessEnvelope<SessionInfo>(true, value), indented),
            SessionsResponse value => SerializeEnvelope(new SuccessEnvelope<SessionsResponse>(true, value), indented),
            SendResponse value => SerializeEnvelope(new SuccessEnvelope<SendResponse>(true, value), indented),
            CloseResponse value => SerializeEnvelope(new SuccessEnvelope<CloseResponse>(true, value), indented),
            FlushResponse value => SerializeEnvelope(new SuccessEnvelope<FlushResponse>(true, value), indented),
            LogsResponse value => SerializeEnvelope(new SuccessEnvelope<LogsResponse>(true, value), indented),
            ShutdownResponse value => SerializeEnvelope(new SuccessEnvelope<ShutdownResponse>(true, value), indented),
            null => indented
                ? "{\n  \"ok\": true,\n  \"data\": null\n}"
                : "{\"ok\":true,\"data\":null}",
            _ => throw new InvalidOperationException($"JSON 响应类型未注册：{data.GetType().FullName}"),
        };

    public static string SerializeError(ApiError error, bool indented = false)
        => Serialize(new ErrorEnvelope(false, error), indented);

    private static string SerializeEnvelope<T>(SuccessEnvelope<T> envelope, bool indented)
        => JsonSerializer.Serialize(envelope, GetTypeInfo<SuccessEnvelope<T>>(indented));

    private static JsonTypeInfo<T> GetTypeInfo<T>(bool indented)
    {
        var typeInfo = (indented ? IndentedContext : CompactContext).GetTypeInfo(typeof(T));
        return typeInfo as JsonTypeInfo<T>
            ?? throw new InvalidOperationException($"JSON 类型未注册：{typeof(T).FullName}");
    }
}

internal sealed record ApiError(string Code, string Message, string? Path = null);

internal sealed record SuccessEnvelope<T>(bool Ok, T? Data)
{
}

internal sealed record ErrorEnvelope(bool Ok, ApiError Error)
{
    public static ErrorEnvelope Of(ApiError error) => new(false, error);
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(VersionResponse))]
[JsonSerializable(typeof(ValidateResponse))]
[JsonSerializable(typeof(HostStatus))]
[JsonSerializable(typeof(UiResponse))]
[JsonSerializable(typeof(SessionInfo))]
[JsonSerializable(typeof(List<SessionInfo>))]
[JsonSerializable(typeof(SessionsResponse))]
[JsonSerializable(typeof(SendResponse))]
[JsonSerializable(typeof(CloseResponse))]
[JsonSerializable(typeof(FlushResponse))]
[JsonSerializable(typeof(LogsResponse))]
[JsonSerializable(typeof(ShutdownResponse))]
[JsonSerializable(typeof(SuccessEnvelope<VersionResponse>))]
[JsonSerializable(typeof(SuccessEnvelope<ValidateResponse>))]
[JsonSerializable(typeof(SuccessEnvelope<HostStatus>))]
[JsonSerializable(typeof(SuccessEnvelope<UiResponse>))]
[JsonSerializable(typeof(SuccessEnvelope<SessionInfo>))]
[JsonSerializable(typeof(SuccessEnvelope<SessionsResponse>))]
[JsonSerializable(typeof(SuccessEnvelope<SendResponse>))]
[JsonSerializable(typeof(SuccessEnvelope<CloseResponse>))]
[JsonSerializable(typeof(SuccessEnvelope<FlushResponse>))]
[JsonSerializable(typeof(SuccessEnvelope<LogsResponse>))]
[JsonSerializable(typeof(SuccessEnvelope<ShutdownResponse>))]
[JsonSerializable(typeof(ErrorEnvelope))]
[JsonSerializable(typeof(ApiError))]
[JsonSerializable(typeof(ProfileRequest))]
[JsonSerializable(typeof(SendRequest))]
[JsonSerializable(typeof(HostMetadata))]
[JsonSerializable(typeof(StartupErrorFile))]
internal sealed partial class CliJsonContext : JsonSerializerContext
{
}

internal sealed class CliException : Exception
{
    public CliException(string code, string message, int exitCode, string? path = null)
        : base(message)
    {
        Code = code;
        ExitCode = exitCode;
        Path = path;
    }

    public string Code { get; }

    public int ExitCode { get; }

    public string? Path { get; }

    public ApiError ToApiError() => new(Code, Message, Path);

    public static int ExitCodeFor(string code) => code switch
    {
        "usage_error" or "config_invalid" or "config_not_found" or "profile_required" => 2,
        "profile_not_found" or "session_not_found" or "send_not_found" => 3,
        "not_started" or "daemon_unavailable" or "already_started" or "bind_failed" or "unauthorized" or "timeout" or "unsupported_platform" => 4,
        _ => 1,
    };

    public static CliException FromApi(ApiError error)
        => new(error.Code, error.Message, ExitCodeFor(error.Code), error.Path);

    public static CliException Usage(string message) => new("usage_error", message, 2);

    public static CliException FromException(Exception ex, string context) => ex switch
    {
        CliException cli => cli,
        SecsSimConfigException config => new CliException("config_invalid", config.Message, 2, config.Path),
        FileNotFoundException => new CliException("config_not_found", $"{context}: {ex.Message}", 2),
        DirectoryNotFoundException => new CliException("config_not_found", $"{context}: {ex.Message}", 2),
        KeyNotFoundException => new CliException("not_found", ex.Message, 3),
        TimeoutException => new CliException("timeout", ex.Message, 4),
        OperationCanceledException => new CliException("timeout", $"{context}: 操作已取消或超时。", 4),
        _ => new CliException("internal_error", $"{context}: {ex.Message}", 1),
    };
}

internal static class LogFilterMatch
{
    public static bool Matches(JsonElement root, SecsSimLogFilter filter)
    {
        var kind = GetString(root, "kind") ?? string.Empty;
        var sessionId = GetString(root, "sessionId");
        var eventName = GetString(root, "event");
        int? stream = null;
        int? function = null;
        if (root.TryGetProperty("header", out var header) && header.ValueKind == JsonValueKind.Object)
        {
            if (header.TryGetProperty("stream", out var streamElement) && streamElement.TryGetInt32(out var streamValue))
            {
                stream = streamValue;
            }

            if (header.TryGetProperty("function", out var functionElement) && functionElement.TryGetInt32(out var functionValue))
            {
                function = functionValue;
            }
        }

        if (filter.Kind is not null && !string.Equals(filter.Kind, kind, StringComparison.Ordinal))
        {
            return false;
        }

        if (filter.SessionId is not null && !string.Equals(filter.SessionId, sessionId, StringComparison.Ordinal))
        {
            return false;
        }

        if (filter.Stream is not null && filter.Stream != stream)
        {
            return false;
        }

        if (filter.Function is not null && filter.Function != function)
        {
            return false;
        }

        if (filter.Event is not null && !string.Equals(filter.Event, eventName, StringComparison.Ordinal))
        {
            return false;
        }

        return true;
    }

    private static string? GetString(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
