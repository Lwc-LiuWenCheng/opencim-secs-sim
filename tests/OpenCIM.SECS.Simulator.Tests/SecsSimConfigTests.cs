using System.Text.Json;
using OpenCim.Secs.Contracts;

namespace OpenCim.Secs.Simulator.Tests;

public sealed class SecsSimConfigTests
{
    private const string ValidPassive = """
    {
      "format": "secs-sim",
      "version": 1,
      "profiles": [
        {
          "name": "eqp",
          "role": "passive",
          "listenHost": "127.0.0.1",
          "listenPort": 5000,
          "deviceId": 1,
          "replies": [
            {
              "stream": 1,
              "function": 1,
              "body": { "list": [ { "ascii": "SIM" }, { "uint4": 1001 } ] }
            }
          ],
          "sends": [
            { "name": "CarrierArrived", "stream": 6, "function": 11, "body": { "list": [] } },
            { "name": "End", "stream": 9, "function": 255, "w": false }
          ]
        }
      ]
    }
    """;

    [Fact]
    public void ParseValidConfigAndResolveSingleProfile()
    {
        var config = SecsSimConfigLoader.Parse(ValidPassive);
        var profile = config.ResolveProfile(null);
        Assert.Equal("eqp", profile.Name);
        Assert.Equal(OpenCim.Secs.Connector.ConnectorRole.Passive, profile.Role);
        Assert.Equal(1, profile.DeviceId);
        var reply = Assert.Single(profile.Replies);
        Assert.Equal((byte)1, reply.Stream);
        Assert.Equal((byte)1, reply.Function);
        Assert.NotNull(reply.Body);
        Assert.Equal(SecsItemFormat.L, reply.Body!.Format);
        Assert.Equal(2, reply.Body.Children.Count);
        Assert.Equal("SIM", reply.Body.Children[0].Value);
        Assert.Equal(1001u, reply.Body.Children[1].Value);
        Assert.Equal(2, profile.Sends.Count);
        Assert.True(profile.Sends[0].W);
        Assert.False(profile.Sends[1].W);
        Assert.Null(profile.Sends[1].Body);
    }

    [Fact]
    public void ResolveProfileRequiresNameWhenMultiple()
    {
        const string json = """
        {
          "format": "secs-sim",
          "version": 1,
          "profiles": [
            { "name": "a", "role": "passive", "listenPort": 5000, "replies": [], "sends": [] },
            { "name": "b", "role": "passive", "listenPort": 5001, "replies": [], "sends": [] }
          ]
        }
        """;
        var config = SecsSimConfigLoader.Parse(json);
        Assert.Throws<InvalidOperationException>(() => config.ResolveProfile(null));
        Assert.Equal("b", config.ResolveProfile("b").Name);
        Assert.Throws<KeyNotFoundException>(() => config.ResolveProfile("missing"));
    }

    [Fact]
    public void SingleKeyItemTreeParsesAllKindsWithoutTypeField()
    {
        using var document = JsonDocument.Parse("""
        {
          "list": [
            { "ascii": "SIM" },
            { "jis8": [65, 66] },
            { "binary": [0, 1, 255] },
            { "bool": [true, false] },
            { "int1": -1 },
            { "int2": -2 },
            { "int4": -3 },
            { "int8": -4 },
            { "uint1": 1 },
            { "uint2": 2 },
            { "uint4": 3 },
            { "uint8": 4 },
            { "float4": 1.5 },
            { "float8": 2.5 },
            { "ch2": { "encoding": 2, "text": "中文" } },
            { "unknown": { "octal": 12, "bytes": [1, 2] } }
          ]
        }
        """);
        var item = SecsSimItemJson.Parse(document.RootElement);
        Assert.Equal(SecsItemFormat.L, item.Format);
        Assert.Equal(16, item.Children.Count);
        Assert.Equal(SecsItemFormat.A, item.Children[0].Format);
        Assert.Equal(SecsItemFormat.J, item.Children[1].Format);
        Assert.Equal(new byte[] { 65, 66 }, item.Children[1].Value);
        Assert.Equal(SecsItemFormat.B, item.Children[2].Format);
        Assert.Equal(new byte[] { 0, 1, 255 }, item.Children[2].Value);
        Assert.Equal(new[] { true, false }, item.Children[3].Value);
        Assert.Equal((sbyte)-1, item.Children[4].Value);
        Assert.Equal((short)-2, item.Children[5].Value);
        Assert.Equal(-3, item.Children[6].Value);
        Assert.Equal(-4L, item.Children[7].Value);
        Assert.Equal((byte)1, item.Children[8].Value);
        Assert.Equal((ushort)2, item.Children[9].Value);
        Assert.Equal(3u, item.Children[10].Value);
        Assert.Equal(4ul, item.Children[11].Value);
        Assert.Equal(1.5f, item.Children[12].Value);
        Assert.Equal(2.5d, item.Children[13].Value);
        Assert.Equal((ushort)2, item.Children[14].EncodingCode);
        Assert.Equal("中文", item.Children[14].Value);
        Assert.Equal(SecsItemFormat.Unknown, item.Children[15].Format);
        Assert.Equal((ushort)12, item.Children[15].FormatOctal);
        Assert.Equal(new byte[] { 1, 2 }, item.Children[15].Value);
    }

    [Fact]
    public void TypeValueWrapperIsRejected()
    {
        using var document = JsonDocument.Parse("""{ "type": "ascii", "value": "SIM" }""");
        var ex = Assert.Throws<SecsSimConfigException>(() => SecsSimItemJson.Parse(document.RootElement, "$.body"));
        Assert.Contains("恰好一个键", ex.Message);
        Assert.StartsWith("$.body", ex.Message);
    }

    [Theory]
    [InlineData("""{ "string": "x" }""")]
    [InlineData("""{ "list": { "ascii": "x" } }""")]
    [InlineData("""{ "ascii": true }""")]
    [InlineData("""{ "uint1": 300 }""")]
    [InlineData("""{ "uint1": [1] }""")]
    [InlineData("""{ "binary": [256] }""")]
    [InlineData("""{}""")]
    public void InvalidItemTreeIsRejected(string json)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Throws<SecsSimConfigException>(() => SecsSimItemJson.Parse(document.RootElement, "$.body"));
    }

    [Theory]
    [InlineData("""{ "format":"secs-sim","version":1,"profiles":[{"name":"p","role":"passive","listenPort":5000,"remoteHost":"127.0.0.1","replies":[],"sends":[]}] }""")]
    [InlineData("""{ "format":"secs-sim","version":1,"profiles":[{"name":"p","role":"active","remoteHost":"127.0.0.1","replies":[],"sends":[]}] }""")]
    [InlineData("""{ "format":"secs-sim","version":1,"profiles":[{"name":"p","role":"passive","listenPort":5000,"replies":[{"stream":1,"function":2}],"sends":[]}] }""")]
    [InlineData("""{ "format":"secs-sim","version":1,"profiles":[{"name":"p","role":"passive","listenPort":5000,"replies":[{"stream":1,"function":1},{"stream":1,"function":1}],"sends":[]}] }""")]
    [InlineData("""{ "format":"secs-sim","version":1,"profiles":[{"name":"p","role":"passive","listenPort":5000,"replies":[],"sends":[{"name":"x","stream":9,"function":255}]}] }""")]
    [InlineData("""{ "format":"secs-sim","version":1,"profiles":[{"name":"p","role":"passive","listenPort":5000,"replies":[],"sends":[{"name":"x","stream":6,"function":11},{"name":"x","stream":6,"function":13}]}] }""")]
    [InlineData("""{ "format":"secs-sim","version":1,"profiles":[{"name":"p","role":"passive","listenPort":5000,"replies":[],"sends":[]}],"unknown":1 }""")]
    public void InvalidConfigIsRejected(string json)
    {
        Assert.Throws<SecsSimConfigException>(() => SecsSimConfigLoader.Parse(json));
    }

    [Fact]
    public void ExampleConfigFileLoads()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null &&
               !System.IO.File.Exists(System.IO.Path.Combine(directory.FullName, "OpenCIM.SECS.Simulator.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        var path = System.IO.Path.Combine(
            directory!.FullName,
            "examples", "s1f1.json");

        var config = SecsSimConfigLoader.LoadFile(path);
        Assert.Equal(2, config.Profiles.Count);
        var eqp = config.ResolveProfile("eqp");
        Assert.Equal(OpenCim.Secs.Connector.ConnectorRole.Passive, eqp.Role);
        var reply = Assert.Single(eqp.Replies);
        Assert.Equal((byte)1, reply.Stream);
        Assert.Equal((byte)1, reply.Function);
        var host = config.ResolveProfile("host");
        Assert.Equal(OpenCim.Secs.Connector.ConnectorRole.Active, host.Role);
        Assert.Equal("AreYouThere", Assert.Single(host.Sends).Name);
    }
}
