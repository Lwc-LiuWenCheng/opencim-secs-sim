using OpenCim.Secs.Connector;
using OpenCim.Secs.Contracts;

namespace OpenCim.Secs.Simulator;

/// <summary>配置 / JSON item 校验失败；<see cref="Exception.Message"/> 含 JSON 路径。</summary>
public sealed class SecsSimConfigException : Exception
{
    public SecsSimConfigException(string path, string message)
        : base($"{path}: {message}")
    {
        Path = path;
    }

    public string Path { get; }
}

public sealed class SecsSimConfig
{
    public required IReadOnlyList<SecsSimProfile> Profiles { get; init; }

    public SecsSimProfile ResolveProfile(string? name)
    {
        if (Profiles.Count == 0)
        {
            throw new InvalidOperationException("配置中没有 profile。");
        }

        if (name is null)
        {
            return Profiles.Count == 1
                ? Profiles[0]
                : throw new InvalidOperationException("配置中有多个 profile，必须指定 profileName。");
        }

        foreach (var profile in Profiles)
        {
            if (string.Equals(profile.Name, name, StringComparison.Ordinal))
            {
                return profile;
            }
        }

        throw new KeyNotFoundException($"未找到 profile '{name}'。");
    }
}

public sealed class SecsSimProfile
{
    public required string Name { get; init; }

    public required ConnectorRole Role { get; init; }

    public string? ListenHost { get; init; }

    public int? ListenPort { get; init; }

    public string? RemoteHost { get; init; }

    public int? RemotePort { get; init; }

    public ushort DeviceId { get; init; }

    public required IReadOnlyList<SecsSimReply> Replies { get; init; }

    public required IReadOnlyList<SecsSimSend> Sends { get; init; }
}

public sealed class SecsSimReply
{
    public required byte Stream { get; init; }

    public required byte Function { get; init; }

    public SecsItem? Body { get; init; }
}

public sealed class SecsSimSend
{
    public required string Name { get; init; }

    public required byte Stream { get; init; }

    public required byte Function { get; init; }

    public required bool W { get; init; }

    public SecsItem? Body { get; init; }
}
