using System.Text.Json;
using OpenCim.Secs.Connector;

namespace OpenCim.Secs.Simulator.Tests;

public sealed class SecsSimIntegrationTests
{
    [Fact]
    public async Task ActiveAndPassiveExchangeLoggedMessagesWithSessionBinding()
    {
        using var temp = new TempDirectory();
        var network = new InMemoryTransportNetwork();
        var activeLog = temp.File("active.jsonl");
        var passiveLog = temp.File("passive.jsonl");

        var passiveConfig = SecsSimConfigLoader.Parse("""
        {
          "format": "secs-sim",
          "version": 1,
          "profiles": [
            {
              "name": "eqp",
              "role": "passive",
              "listenHost": "127.0.0.1",
              "listenPort": 25200,
              "deviceId": 1,
              "replies": [
                {
                  "stream": 1,
                  "function": 1,
                  "body": { "list": [ { "ascii": "SECS-SIM" }, { "ascii": "1.0.0" } ] }
                }
              ],
              "sends": []
            }
          ]
        }
        """);
        var activeConfig = SecsSimConfigLoader.Parse("""
        {
          "format": "secs-sim",
          "version": 1,
          "profiles": [
            {
              "name": "host",
              "role": "active",
              "remoteHost": "127.0.0.1",
              "remotePort": 25200,
              "deviceId": 7,
              "replies": [],
              "sends": [
                {
                  "name": "Ping",
                  "stream": 1,
                  "function": 1,
                  "w": true,
                  "body": { "list": [ { "ascii": "PING" } ] }
                }
              ]
            }
          ]
        }
        """);

        await using var passiveSim = new SecsSimulator(passiveConfig, new SecsSimulatorOptions
        {
            LogPath = passiveLog,
            Transport = network,
        });
        await using var activeSim = new SecsSimulator(activeConfig, new SecsSimulatorOptions
        {
            LogPath = activeLog,
            Transport = network,
        });

        var passiveSession = await passiveSim.OpenSessionAsync();
        var activeSession = await activeSim.OpenSessionAsync();
        Assert.Equal("S0001", passiveSession.SessionId);
        Assert.Equal("S0001", activeSession.SessionId);

        await Wait.UntilAsync(
            () => activeSession.ConnectionState == HsmsState.Selected
                && passiveSession.ConnectionState == HsmsState.Selected,
            "active/passive 未进入 Selected");

        var result = await activeSession.SendAsync("Ping");
        Assert.Equal(SendStatus.Queued, result.Status);
        Assert.NotEqual(0u, result.SystemBytes);

        await Wait.UntilAsync(
            async () =>
            {
                await activeSim.FlushAsync();
                var entries = await SecsSimLogReader.ReadAsync(activeLog);
                return entries.Any(entry => entry.Kind == "rx" && entry.Stream == 1 && entry.Function == 2);
            },
            "active 未收到 S1F2 回复");

        await passiveSim.FlushAsync();
        await activeSim.FlushAsync();

        var activeEntries = await SecsSimLogReader.ReadAsync(activeLog);
        var passiveEntries = await SecsSimLogReader.ReadAsync(passiveLog);

        var activeTx = Assert.Single(activeEntries, entry => entry.Kind == "tx" && entry.Function == 1);
        var activeRx = Assert.Single(activeEntries, entry => entry.Kind == "rx" && entry.Function == 2);
        var passiveRx = Assert.Single(passiveEntries, entry => entry.Kind == "rx" && entry.Function == 1);
        var passiveTx = Assert.Single(passiveEntries, entry => entry.Kind == "tx" && entry.Function == 2);

        Assert.Equal("S0001", activeTx.SessionId);
        Assert.Equal(7, activeTx.Json.GetProperty("header").GetProperty("deviceId").GetInt32());
        Assert.True(activeTx.Json.GetProperty("header").GetProperty("w").GetBoolean());
        Assert.Equal("manual", activeTx.Json.GetProperty("source").GetString());
        Assert.Equal("S0001", activeRx.SessionId);
        Assert.Equal("S0001", passiveRx.SessionId);
        Assert.Equal(7, passiveRx.Json.GetProperty("header").GetProperty("deviceId").GetInt32());
        Assert.Equal("S0001", passiveTx.SessionId);
        Assert.Equal(7, passiveTx.Json.GetProperty("header").GetProperty("deviceId").GetInt32());
        Assert.Equal("reply", passiveTx.Json.GetProperty("source").GetString());

        var txSystemBytes = activeTx.Json.GetProperty("header").GetProperty("systemBytes").GetUInt32();
        var replySystemBytes = passiveTx.Json.GetProperty("header").GetProperty("systemBytes").GetUInt32();
        var rxSystemBytes = activeRx.Json.GetProperty("header").GetProperty("systemBytes").GetUInt32();
        Assert.Equal(txSystemBytes, replySystemBytes);
        Assert.Equal(txSystemBytes, rxSystemBytes);

        var passiveRxHeader = passiveRx.Json.GetProperty("header");
        Assert.Equal(1, passiveRxHeader.GetProperty("stream").GetInt32());
        Assert.Equal(1, passiveRxHeader.GetProperty("function").GetInt32());
        Assert.True(passiveRxHeader.GetProperty("w").GetBoolean());

        Assert.Equal("list", activeTx.Json.GetProperty("body").EnumerateObject().Single().Name);
        Assert.Equal("PING", activeTx.Json.GetProperty("body").GetProperty("list")[0].GetProperty("ascii").GetString());
        var replyBody = activeRx.Json.GetProperty("body");
        Assert.Equal("SECS-SIM", replyBody.GetProperty("list")[0].GetProperty("ascii").GetString());
        Assert.Equal("1.0.0", replyBody.GetProperty("list")[1].GetProperty("ascii").GetString());
        Assert.False(activeRx.Json.GetProperty("body").TryGetProperty("type", out _));
        Assert.False(activeRx.Json.GetProperty("body").TryGetProperty("value", out _));

        var filtered = await SecsSimLogReader.ReadAsync(activeLog, new SecsSimLogFilter
        {
            Kind = "tx",
            SessionId = "S0001",
            Stream = 1,
            Function = 1,
        });
        var only = Assert.Single(filtered);
        Assert.Equal("tx", only.Kind);
        Assert.Equal("PING", only.Json.GetProperty("body").GetProperty("list")[0].GetProperty("ascii").GetString());
        Assert.Empty(await SecsSimLogReader.ReadAsync(activeLog, new SecsSimLogFilter { Kind = "tx", Function = 2 }));

        var enabled = await SecsSimLogReader.ReadAsync(activeLog, new SecsSimLogFilter { Kind = "tx" });
        Assert.Single(enabled);

        await activeSim.CloseSessionAsync(activeSession.SessionId);
        await passiveSim.CloseSessionAsync(passiveSession.SessionId);
        await activeSim.FlushAsync();
        await passiveSim.FlushAsync();

        var activeAfterClose = await SecsSimLogReader.ReadAsync(activeLog, new SecsSimLogFilter { Kind = "session", Event = "closed" });
        var passiveAfterClose = await SecsSimLogReader.ReadAsync(passiveLog, new SecsSimLogFilter { Kind = "session", Event = "closed" });
        Assert.Single(activeAfterClose);
        Assert.Single(passiveAfterClose);
        Assert.Contains(activeAfterClose, entry => entry.SessionId == "S0001");
    }

    [Fact]
    public async Task OpeningMultipleSessionsAssignsDistinctIdsAndBindsLogs()
    {
        using var temp = new TempDirectory();
        var network = new InMemoryTransportNetwork();
        var logPath = temp.File("multi.jsonl");
        var config = SecsSimConfigLoader.Parse("""
        {
          "format": "secs-sim",
          "version": 1,
          "profiles": [
            { "name": "p1", "role": "passive", "listenPort": 25210, "replies": [], "sends": [] },
            { "name": "p2", "role": "passive", "listenHost": "127.0.0.1", "listenPort": 25211, "replies": [], "sends": [] }
          ]
        }
        """);

        await using (var simulator = new SecsSimulator(config, new SecsSimulatorOptions
        {
            LogPath = logPath,
            Transport = network,
        }))
        {
            var first = await simulator.OpenSessionAsync("p1");
            var second = await simulator.OpenSessionAsync("p2");
            Assert.Equal("S0001", first.SessionId);
            Assert.Equal("S0002", second.SessionId);
            Assert.Equal(2, simulator.Sessions.Count);
            Assert.Equal("p1", first.ProfileName);
            Assert.Equal("p2", second.ProfileName);
        }

        var entries = await SecsSimLogReader.ReadAsync(logPath);
        var opens = entries.Where(entry => entry.Kind == "session" && entry.Event == "open").ToArray();
        var closes = entries.Where(entry => entry.Kind == "session" && entry.Event == "closed").ToArray();
        Assert.Equal(2, opens.Length);
        Assert.Equal(2, closes.Length);
        Assert.Equal(new[] { "S0001", "S0002" }, opens.Select(entry => entry.SessionId).ToArray());
        Assert.Equal("p1", opens[0].Json.GetProperty("profile").GetString());
        Assert.Equal("p2", opens[1].Json.GetProperty("profile").GetString());
        Assert.All(opens, entry => Assert.Equal("passive", entry.Json.GetProperty("role").GetString()));
        Assert.All(closes, entry => Assert.Equal("ClosedByRequest", entry.Json.GetProperty("reason").GetString()));
        Assert.Equal(1, entries.Count(entry => entry.Kind == "meta"));

        var secondSessionEntries = await SecsSimLogReader.ReadAsync(logPath, new SecsSimLogFilter { SessionId = "S0002" });
        Assert.Equal(2, secondSessionEntries.Count);
        Assert.All(secondSessionEntries, entry => Assert.Equal("S0002", entry.SessionId));
        Assert.Empty(await SecsSimLogReader.ReadAsync(logPath, new SecsSimLogFilter { SessionId = "S9999" }));
    }

    [Fact]
    public async Task UnknownSendNameAndMissingSessionAreRejected()
    {
        using var temp = new TempDirectory();
        var network = new InMemoryTransportNetwork();
        var config = SecsSimConfigLoader.Parse("""
        {
          "format": "secs-sim",
          "version": 1,
          "profiles": [
            { "name": "p", "role": "passive", "listenPort": 25220, "replies": [], "sends": [] }
          ]
        }
        """);
        await using var simulator = new SecsSimulator(config, new SecsSimulatorOptions
        {
            LogPath = temp.File("errors.jsonl"),
            Transport = network,
        });
        var session = await simulator.OpenSessionAsync();
        await Assert.ThrowsAsync<KeyNotFoundException>(() => session.SendAsync("DoesNotExist"));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => simulator.CloseSessionAsync("S9999"));
        await simulator.CloseSessionAsync(session.SessionId);
        Assert.Equal("S0001", session.SessionId);
    }
}
