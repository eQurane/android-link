using AndroidLink.Core;
using AndroidLink.Infrastructure;
using Xunit;

namespace AndroidLink.Tests;

public sealed class CoreTests
{
    [Fact]
    public void DevicesPreserveSelection()
    {
        var list = Devices.Parse("List of devices attached\none device model:Pixel_9 transport_id:2\nabc unauthorized\nx offline\n192.168.0.2:31337 device\nusb recovery");
        Assert.Equal(5, list.Length);
        Assert.Equal("Pixel 9", list[0].Name);
        Assert.Equal("Wi-Fi", list[3].Transport);
        Assert.Null(Devices.Select(list, null));
        Assert.Equal("one", Devices.Select(list, "one"));
        Assert.Equal("one", Devices.Select(list[..3], "abc"));
        Assert.Empty(Devices.Parse("List of devices attached\n"));
    }
    [Theory]
    [InlineData("[fe80::1%3]:3333", true)]
    [InlineData("[::1]:65535", true)]
    [InlineData("192.168.0.2:123", true)]
    [InlineData("256.1.1.2:80", false)]
    [InlineData("host:90", false)]
    [InlineData("1.2.3.4:65536", false)]
    [InlineData("127.0.0.1:0", false)]
    [InlineData("127.0.0.1:22\n", false)]
    public void Endpoint(string endpoint, bool ok) => Assert.Equal(ok, Devices.Address(endpoint) != null);

    [Fact]
    public void Mdns()
    {
        var services = Devices.Mdns("id _adb-tls-connect._tcp. 10.0.0.1:1234\nid _adb-tls-connect._tcp. 10.0.0.1:1234\nid _adb-tls-pairing._tcp.local. [::1]:4532");
        Assert.Equal(2, services.Length);
        Assert.NotNull(Devices.Match(Devices.Parse("id._adb-tls-connect._tcp. device"), services.Single(s => s.Kind == "connect")));
    }
    [Theory]
    [InlineData("--ser")]
    [InlineData("--start-app=com.example")]
    [InlineData("--kill-adb")]
    [InlineData("--tcpip")]
    [InlineData("--new-display=0x720")]
    [InlineData("--opt=a\r\n--s")]
    [InlineData("--bad=x\0")]
    [InlineData("-s")]
    public void RejectFlags(string arg) => Assert.Throws<InvalidDataException>(() => ProfilesLogic.ValidateFlag(arg));

    [Fact]
    public void MatchesTuiLaunchRules()
    {
        var profile = new StreamProfile("Мой", "wifi", ["--new-display=720x1280/240", "--window-title=Мой телефон"]);
        var launch = new LaunchRequest("TEST123", profile);
        Assert.Equal(new[] { "--serial=TEST123", "--pause-on-exit=false", "--video-codec=h264", "--video-bit-rate=8M", "--max-size=1080", "--max-fps=60", "--window-title=Мой телефон" }, ProfilesLogic.Arguments(launch));
        var app = ProfilesLogic.Arguments(launch with { Package = "com.app" });
        Assert.Equal("--new-display=720x1280/240", app[^2]);
        Assert.Equal("--start-app=com.app", app[^1]);
        var custom = ProfilesLogic.Arguments(launch with { Display = ProfilesLogic.Display("", "360"), Audio = false });
        Assert.Contains("--no-audio", custom);
        Assert.Equal("--new-display=/360", custom[^1]);
        Assert.Single(custom, ProfilesLogic.IsDisplay);
        Assert.Equal("--new-display=1280x720", ProfilesLogic.Display("1280 х 720", ""));
    }
    [Fact]
    public void ParseApps()
    {
        var apps = ProfilesLogic.ParseApps("noise\n\u001b[32m[server] INFO: List of apps:\u001b[0m\n - " + "Почта".PadRight(30) + " org.test.mail\n * Имя длиннее тридцати символов приложения\n" + new string(' ', 34) + "com.test.long");
        Assert.Equal(2, apps.Length);
        Assert.Contains(apps, a => a.Name == "Почта" && a.Package == "org.test.mail");
        Assert.Contains(apps, a => a.Package == "com.test.long");
    }
    [Theory]
    [InlineData("COM1.jpg")]
    [InlineData("nul")]
    [InlineData("aux .log")]
    [InlineData("foo:bar")]
    [InlineData("name.")]
    [InlineData("/")]
    [InlineData("x ")]
    [InlineData("..")]
    public void RejectNames(string value) => Assert.Throws<ArgumentException>(() => Transfers.Name(value));
    [Fact] public void EscapeRemote() => Assert.Equal(@"'a'\''b $x; echo'", Transfers.Quote("a'b $x; echo"));
}

public sealed class IntegrationTests : IDisposable
{
    readonly string temp = Directory.CreateTempSubdirectory("androidlink-").FullName;
    readonly ProcessRunner runner = new();
    static string Fake => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../AndroidLink.FakeTool/bin", new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name, "net10.0/AndroidLink.FakeTool.exe"));
    AndroidClient Client => new(new(Fake, Fake, "", "", ""), runner);
    const string Serial = "192.168.1.24:37821";
    public void Dispose() => Directory.Delete(temp, true);

    [Fact]
    public void ProfilesRoundTripAndConflict()
    {
        var store = new Storage(temp);
        var profile = new StreamProfile("Один", "wifi", ["--no-audio"]);
        var data = new ProfileData(1, profile.Name, [profile]);
        store.Store(data);
        Assert.Equal(profile.Name, store.Load().Active().Name);
        Assert.Equal("--no-audio", store.Load().Profiles.Single().ExtraFlags.Single());
        File.WriteAllText(store.ProfilePath, "{");
        Assert.Throws<IOException>(() => store.Store(data));
        Assert.Empty(store.Load().Profiles);
        Assert.NotNull(store.Warning);
        Assert.Throws<IOException>(() => store.Store(data));
        Assert.Equal("{", File.ReadAllText(store.ProfilePath));
        Assert.Throws<InvalidDataException>(() => ProfilesLogic.Validate(data with { Profiles = [profile, profile with { Name = "один" }] }));
        Assert.Throws<InvalidDataException>(() => ProfilesLogic.Validate(data with { Version = 2 }));
    }
    [Fact]
    public async Task ProcessArgumentsAndChannels()
    {
        var args = new[] { "echo", "имя с пробелом", "abc\"d", @"C:\путь с пробелом\", "$(not-a-command)&" };
        var result = await runner.Run(Fake, args, default);
        Assert.Equal(string.Join("|", args.Skip(1)), result.Check());
        var noise = await runner.Run(Fake, ["noise"], default);
        Assert.Equal(300000, noise.Output.Length);
        Assert.Equal(300000, noise.Error.Length);
        Assert.Equal("6", (await runner.Run(Fake, ["input"], default, input: "001234")).Check());
    }
    [Fact]
    public async Task CancelAndTimeout()
    {
        await Assert.ThrowsAsync<TimeoutException>(() => runner.Run(Fake, ["block"], default, 1));
        using var cts = new CancellationTokenSource(250);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.Run(Fake, ["block"], cts.Token, 0));
    }
    [Fact]
    public async Task PairAndListApps()
    {
        Assert.Equal(Serial, await Client.Pair(new("pixel", "pairing", "192.168.1.24:41259"), "001234", default));
        await Assert.ThrowsAsync<IOException>(() => Client.Pair(new("pixel", "pairing", "192.168.1.24:41259"), "111111", default));
        Assert.Equal(3, (await Client.Apps(Serial, default)).Length);
    }
    [Fact]
    public async Task MonitorHandlesFramingAndDisconnection()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(5000);
        int updates = 0;
        var watch = AndroidClient.Track(() => { updates++; return Task.CompletedTask; }, timeout.Token, ((System.Net.IPEndPoint)listener.LocalEndpoint).Port);
        using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
        using var stream = peer.GetStream();
        var command = new byte[22];
        await stream.ReadExactlyAsync(command, timeout.Token);
        Assert.Equal("0012host:track-devices", System.Text.Encoding.ASCII.GetString(command));
        await stream.WriteAsync("OKAY0009a\tdevice\n0000"u8.ToArray());
        peer.Client.Shutdown(System.Net.Sockets.SocketShutdown.Send);
        await Assert.ThrowsAsync<EndOfStreamException>(() => watch);
        Assert.Equal(2, updates);
    }
    [Fact]
    public async Task TransfersProtectExistingFiles()
    {
        var transfers = new Transfers(Client, Serial);
        var path = await transfers.Receive("пример.txt", temp, default);
        Assert.Equal("test", File.ReadAllText(path));
        File.WriteAllText(path, "original");
        await Assert.ThrowsAsync<IOException>(() => transfers.Receive("пример.txt", temp, default));
        Assert.Equal("original", File.ReadAllText(path));
        Assert.Empty(Directory.GetFiles(temp, "*.part"));
        Assert.Equal("/sdcard/Download/пример.txt", await transfers.Send(path, "", _ => throw new IOException(), default));
    }
    [Fact]
    public async Task DiagnosticsStopAndAnalyze()
    {
        using var stop = new CancellationTokenSource(8000);
        var d = new Diagnostics(Client, Serial, temp);
        await d.Capture(stop.Cancel, stop.Token);
        Assert.Equal(4, Directory.GetFiles(d.Folder).Length);
        var log = Path.Combine(d.Folder, "logcat.txt");
        Assert.Single(Diagnostics.Analyze(log));
        File.WriteAllLines(log, Enumerable.Repeat("EAI_AGAIN", 25));
        Assert.Equal(12, Diagnostics.Analyze(log).Length);
        Assert.StartsWith("14 ", Diagnostics.Analyze(log)[0]);
    }
    [Fact]
    public async Task IndependentSessions()
    {
        var manager = new SessionManager();
        var request = new LaunchRequest(Serial, ProfilesLogic.BuiltIn[0]);
        var a = await manager.Start(Client, request, default);
        var b = await manager.Start(Client, request with { Display = "--new-display" }, default);
        Assert.DoesNotContain("--no-audio", a.Arguments);
        Assert.Contains("--no-audio", b.Arguments);
        Assert.Equal(2, manager.Snapshot.Length);
        Assert.True(await b.Close(true));
        Assert.False(a.Completion.IsCompleted);
        Assert.True(await a.Close(true));
    }
}
