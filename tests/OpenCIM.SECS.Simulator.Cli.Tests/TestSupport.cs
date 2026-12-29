using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace OpenCim.Secs.Simulator.Cli.Tests;

internal sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "eap-secs-sim-cli-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

internal sealed class RuntimeScope : IDisposable
{
    private readonly string? _previous;

    public RuntimeScope(string directory)
    {
        _previous = Environment.GetEnvironmentVariable("SECSSIM_HOME");
        Environment.SetEnvironmentVariable("SECSSIM_HOME", directory);
    }

    public void Dispose() => Environment.SetEnvironmentVariable("SECSSIM_HOME", _previous);
}

internal static class TestPorts
{
    public static int Free()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public static string ExampleConfig(int passivePort)
        => $$"""
        {
          "format": "secs-sim",
          "version": 1,
          "profiles": [
            {
              "name": "eqp",
              "role": "passive",
              "listenHost": "127.0.0.1",
              "listenPort": {{passivePort}},
              "deviceId": 1,
              "replies": [
                {
                  "stream": 1,
                  "function": 1,
                  "body": { "list": [ { "ascii": "SECS-SIM" }, { "ascii": "1.0.0" } ] }
                }
              ],
              "sends": [
                {
                  "name": "CarrierArrived",
                  "stream": 6,
                  "function": 11,
                  "w": true,
                  "body": { "list": [ { "uint4": 1001 }, { "list": [] } ] }
                }
              ]
            },
            {
              "name": "host",
              "role": "active",
              "remoteHost": "127.0.0.1",
              "remotePort": {{passivePort}},
              "deviceId": 1,
              "replies": [],
              "sends": [
                {
                  "name": "AreYouThere",
                  "stream": 1,
                  "function": 1,
                  "w": true,
                  "body": null
                }
              ]
            }
          ]
        }
        """;
}

internal static class JsonAssert
{
    public static JsonElement ParseEnvelope(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    public static JsonElement Data(JsonElement envelope)
    {
        Assert.True(envelope.GetProperty("ok").GetBoolean(), envelope.GetRawText());
        return envelope.GetProperty("data");
    }

    public static JsonElement Error(JsonElement envelope)
    {
        Assert.False(envelope.GetProperty("ok").GetBoolean(), envelope.GetRawText());
        return envelope.GetProperty("error");
    }
}

internal static class Wait
{
    public static async Task UntilAsync(Func<Task<bool>> condition, string message, int timeoutMs = 8000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!await condition().ConfigureAwait(false))
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException(message);
            }

            await Task.Delay(20);
        }
    }
}
