using System.Buffers;
using System.Text.Json;
using OpenCim.Secs.Contracts;
using OpenCim.Secs.Simulator;

namespace OpenCim.Secs.Simulator.Cli;

internal sealed record ReplySummary(int Stream, int Function, JsonElement? Body);

internal sealed record SendSummary(string Name, int Stream, int Function, bool W, JsonElement? Body);

internal sealed record ProfileSummary(
    string Name,
    string Role,
    string? ListenHost,
    int? ListenPort,
    string? RemoteHost,
    int? RemotePort,
    int DeviceId,
    IReadOnlyList<ReplySummary> Replies,
    IReadOnlyList<SendSummary> Sends);

internal sealed record SessionInfo(string SessionId, string Profile, string Role, string State);

internal sealed record HostStatus(
    string Instance,
    int Pid,
    int Port,
    string Url,
    string UiUrl,
    string ConfigPath,
    string LogPath,
    string StartedAt,
    IReadOnlyList<ProfileSummary> Profiles,
    IReadOnlyList<SessionInfo> Sessions);

internal sealed record SendResponse(string SessionId, string Name, string Status, uint SystemBytes);

internal sealed record LogsResponse(int Total, int Offset, int Limit, int NextLine, IReadOnlyList<JsonElement> Entries);

internal sealed record VersionResponse(string Name, string Version);

internal sealed record ValidateResponse(string ConfigPath, IReadOnlyList<ProfileSummary> Profiles);

internal sealed record UiResponse(string Instance, string UiUrl);

internal sealed record SessionsResponse(IReadOnlyList<SessionInfo> Sessions);

internal sealed record ProfileRequest(string? Profile);

internal sealed record SendRequest(string Name);

internal static class ConfigView
{
    public static IReadOnlyList<ProfileSummary> Summarize(SecsSimConfig config)
        => config.Profiles.Select(Summarize).ToList();

    public static ProfileSummary Summarize(SecsSimProfile profile)
        => new(
            profile.Name,
            profile.Role.ToString().ToLowerInvariant(),
            profile.ListenHost,
            profile.ListenPort,
            profile.RemoteHost,
            profile.RemotePort,
            profile.DeviceId,
            profile.Replies.Select(reply => new ReplySummary(reply.Stream, reply.Function, ToJson(reply.Body))).ToList(),
            profile.Sends.Select(send => new SendSummary(send.Name, send.Stream, send.Function, send.W, ToJson(send.Body))).ToList());

    public static SessionInfo ToSessionInfo(SecsSimSession session, SecsSimProfile profile)
        => new(session.SessionId, session.ProfileName, profile.Role.ToString().ToLowerInvariant(), session.ConnectionState.ToString());

    public static JsonElement? ToJson(SecsItem? item)
    {
        if (item is null)
        {
            return null;
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            SecsSimItemJson.Write(writer, item);
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }
}
