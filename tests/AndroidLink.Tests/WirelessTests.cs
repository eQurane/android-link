using AndroidLink.Core;
using AndroidLink.Infrastructure;
using Xunit;

namespace AndroidLink.Tests;

public class WirelessTests
{
    const string Ip = "192.168.1.24:37821";
    const string Mdns = "pixel._adb-tls-connect._tcp";
    const string Both = Ip + " device model:Pixel_9_Pro transport_id:1\n" +
                        Mdns + " device model:Pixel_9_Pro transport_id:2";
    const string Service = "pixel _adb-tls-connect._tcp. " + Ip;

    sealed class AdbStub : IProcessRunner
    {
        public string List = Both;
        public string Services = Service;
        public string? Disconnected;
        public string Hardware = "PHONE001";
        public Task<ToolResult> Run(string exe, string[] args, CancellationToken ct, int seconds, string? input, string? adb)
        {
            string result = args switch
            {
                ["devices", "-l"] => List,
                ["mdns", "services"] => Services,
                ["-s", var target, "shell", "getprop", "ro.serialno"] => target == Ip ? "PHONE001" : Hardware,
                ["disconnect", var serial] => Remove(serial),
                _ => throw new Exception("Unexpected ADB command " + string.Join(" ", args))
            };
            return Task.FromResult(new ToolResult(0, result, ""));
        }
        string Remove(string serial)
        {
            Disconnected = serial;
            List = string.Join('\n', List.Split('\n').Where(line => !line.StartsWith(serial+" ")));
            return "disconnected";
        }
        public AndroidClient Client => new(new("adb", "scrcpy", "", "", ""), this);
    }

    [Fact]
    public async Task OneRowPreservesSelectedTransport()
    {
        var connections = await new AdbStub().Client.Connections(default);
        Assert.Equal(2, connections.Length);
        Assert.Equal(Ip, Assert.Single(Devices.ForDisplay(connections, null)).Serial);
        Assert.Equal(Mdns, Assert.Single(Devices.ForDisplay(connections, Mdns)).Serial);
        Assert.Equal(Mdns, Assert.Single(Devices.ForDisplay([connections[0] with {State="offline"}, connections[1]], Ip)).Serial);
    }

    [Theory]
    [InlineData("PHONE001", 1)]
    [InlineData("PHONE002", 2)]
    [InlineData("unknown", 2)]
    public async Task MissingServiceRequiresProof(string hardware, int count)
    {
        var adb = new AdbStub { Services = "", Hardware = hardware };
        Assert.Equal(count, Devices.ForDisplay(await adb.Client.Connections(default), null).Length);
    }

    [Fact]
    public void NeverMergeByNameOrPairingAddress()
    {
        var list = Devices.Parse(Both + "\nPHONE001 device model:Pixel_9_Pro");
        var services = Devices.Mdns("pixel _adb-tls-pairing._tcp. " + Ip + "\npixel _adb-tls-connect._tcp. 192.168.1.24:34567");
        Assert.Equal(3, Devices.ForDisplay(Devices.ResolveWifi(list, services), null).Length);
    }

    [Fact]
    public async Task ConnectReusesAutomaticConnection()
    {
        var adb = new AdbStub { List = Both.Split('\n')[1] };
        Assert.Equal(Mdns, await adb.Client.Connect(new("", "connect", Ip), default));
        adb.List = Both;
        Assert.Equal(Ip, await adb.Client.Connect(new("pixel", "connect", Ip), default));
    }

    [Theory]
    [InlineData(Ip)]
    [InlineData(Mdns)]
    public async Task DisconnectTargetsOneExactSerial(string serial)
    {
        var adb = new AdbStub();
        var target = (await adb.Client.Connections(default)).First(d => d.Serial == serial);
        await adb.Client.Disconnect(target, default);
        Assert.Equal(serial, adb.Disconnected);
        Assert.NotEqual(serial, Assert.Single(await adb.Client.List(default)).Serial);
    }

    [Fact]
    public async Task RejectGlobalUsbAndStaleDisconnect()
    {
        var adb = new AdbStub();
        await Assert.ThrowsAsync<ArgumentException>(() => adb.Client.Disconnect(new("", "device", "", "Wi-Fi"), default));
        await Assert.ThrowsAsync<ArgumentException>(() => adb.Client.Disconnect(new("phone", "device", "", "USB"), default));
        var previous = Devices.Parse(Both)[0];
        adb.List = Both.Replace("transport_id:1", "transport_id:9");
        await Assert.ThrowsAsync<IOException>(() => adb.Client.Disconnect(previous, default));
        Assert.Null(adb.Disconnected);
    }

    [Fact]
    public void ScreenOptionRespectsProfileAndOverrides()
    {
        var plain = new LaunchRequest(Ip, ProfilesLogic.BuiltIn[1]);
        Assert.DoesNotContain("--keep-active", ProfilesLogic.Arguments(plain));
        Assert.Contains("--keep-active", ProfilesLogic.Arguments(plain with { KeepActive = true }));
        var configured = plain with { Profile = new("Мой", "wifi", ["--keep-active"]) };
        Assert.Contains("--keep-active", ProfilesLogic.Arguments(configured));
        Assert.Single(ProfilesLogic.Arguments(configured with { KeepActive = true }), x => x == "--keep-active");
        Assert.DoesNotContain("--keep-active", ProfilesLogic.Arguments(configured with { KeepActive = false }));
    }
}
