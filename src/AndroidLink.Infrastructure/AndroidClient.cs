using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using AndroidLink.Core;

namespace AndroidLink.Infrastructure;

public class AndroidClient(ToolSet tools, IProcessRunner runner)
{
    public ToolSet Tools => tools;
    public Task<ToolResult> Adb(string[] args, CancellationToken ct, int seconds = 8, string? input = null) =>
        runner.Run(tools.RequireAdb, args, ct, seconds, input);
    public async Task<AndroidDevice[]> List(CancellationToken ct) =>
        Devices.Parse((await Adb(["devices", "-l"], ct)).Check());

    public async Task<AndroidDevice[]> Connections(CancellationToken ct)
    {
        var list = await List(ct);
        if (!list.Any(d => Devices.ServiceName(d.Serial) != null)) return list;
        var services = await TryServices(ct);
        var resolved = Devices.ResolveWifi(list, services);
        // ADB may retain a working connection after its mDNS record expires.
        // Compare actual serials in memory only if both kinds of transport exist.
        var direct = resolved.Where(d => d.Ready && Devices.Address(d.Serial) != null).ToArray();
        var missing = resolved.Where(d => d.Ready && d.Endpoint == null && Devices.ServiceName(d.Serial) != null).ToArray();
        if (direct.Length == 0 || missing.Length == 0) return resolved;
        async Task<string?> HardwareId(AndroidDevice d)
        {
            try
            {
                var id = (await Adb(["-s", d.Serial, "shell", "getprop", "ro.serialno"], ct, 2)).Check().Trim();
                return Regex.IsMatch(id, @"^[A-Za-z0-9_-]{4,64}$") && !id.Equals("unknown", StringComparison.OrdinalIgnoreCase) ? id : null;
            }
            catch (Exception ex) when (ex is IOException or TimeoutException) { return null; }
        }
        var ids = await Task.WhenAll(direct.Concat(missing).Select(async d => (d.Serial, Id: await HardwareId(d))));
        var lookup = ids.ToDictionary(x => x.Serial, x => x.Id);
        for (int i = 0; i < resolved.Length; i++)
        {
            var d = resolved[i];
            if (!missing.Contains(d) || lookup[d.Serial] is not string id) continue;
            var matches = direct.Where(other => lookup[other.Serial] == id).ToArray();
            if (matches.Length == 1 && missing.Count(other => lookup[other.Serial] == id) == 1)
                resolved[i] = d with { Endpoint = matches[0].Serial };
        }
        return resolved;
    }

    async Task<WirelessService[]> TryServices(CancellationToken ct)
    {
        try { return await Services(ct); }
        catch (Exception ex) when (ex is IOException or TimeoutException) { return []; }
    }

    public async Task Disconnect(AndroidDevice target, CancellationToken ct)
    {
        if (!target.IsWireless || string.IsNullOrWhiteSpace(target.Serial))
            throw new ArgumentException("Выберите подключение по Wi-Fi.");
        var latest = await List(ct);
        if (!latest.Any(d => d.IsWireless && d.Serial == target.Serial && d.TransportId == target.TransportId))
            throw new IOException("Подключение уже изменилось. Проверьте список устройств.");
        (await Adb(["disconnect", target.Serial], ct)).Check();
        for (int i = 0; i < 5; i++)
        {
            if (!(await List(ct)).Any(d => d.Serial == target.Serial)) return;
            await Task.Delay(200, ct);
        }
        throw new IOException("ADB по-прежнему видит этот адрес. Возможно, телефон подключился автоматически.");
    }
    public async Task Ensure(string serial, CancellationToken ct)
    {
        if (!(await List(ct)).Any(x => x.Serial == serial && x.Ready))
            throw new IOException("Устройство отключилось или ожидает авторизации.");
    }
    public async Task<WirelessService[]> Services(CancellationToken ct) =>
        Devices.Mdns((await Adb(["mdns", "services"], ct)).Check());

    public async Task<string> Connect(WirelessService service, CancellationToken ct)
    {
        if (service.Kind != "connect" || Devices.Address(service.Endpoint) == null) throw new ArgumentException("Проверьте адрес подключения.");
        var current = await List(ct);
        if (service.Instance.Length == 0 && current.Any(d => d.Ready && Devices.ServiceName(d.Serial) != null))
        {
            var matches = (await TryServices(ct)).Where(s => s.Kind == "connect" && s.Endpoint == service.Endpoint).ToArray();
            if (matches.Length == 1) service = matches[0];
        }
        if (Devices.Match(current, service) is { } existing) return existing.Serial;
        var result = await Adb(["connect", service.Endpoint], ct);
        for (int i = 0; i < 5; i++)
        {
            var devices = await List(ct);
            var found = Devices.Match(devices, service);
            if (found != null) return found.Serial;
            if (i == 1 && service.Instance.Length == 0)
            {
                var services = (await TryServices(ct)).Where(x => x.Kind == "connect" && x.Endpoint == service.Endpoint).ToArray();
                if (services.Length == 1) service = services[0];
            }
            await Task.Delay(350, ct);
        }
        throw new IOException("Не удалось подтвердить подключение. Проверьте адрес на главном экране беспроводной отладки. " + result.Text);
    }

    public async Task<string?> Pair(WirelessService service, string code, CancellationToken ct)
    {
        if (service.Kind != "pairing" || Devices.Address(service.Endpoint) == null || !Regex.IsMatch(code, @"^[0-9]{6}\z"))
            throw new ArgumentException("Укажите адрес сопряжения и шесть цифр.");
        var result = await Adb(["pair", service.Endpoint], ct, 20, code);
        if (result.Code != 0 || !result.Text.Contains("Successfully paired", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Не удалось выполнить сопряжение. Откройте новый код на телефоне и повторите.");
        var guid = Regex.Match(result.Text, @"\[guid=([^\]\s]+)\]").Groups[1].Value;
        try
        {
            for (int i = 0; i < 3; i++)
            {
                var list = await Connections(ct);
                var ready = Devices.ForDisplay(list, null).Where(x => x.Ready &&
                    (Devices.Address(x.DisplayAddress) == service.Address ||
                    (guid.Length > 0 && Devices.ServiceName(x.Serial) == guid))).ToArray();
                if (ready.Length == 1) return ready[0].Serial;
                var matches = (await Services(ct)).Where(s => s.Kind == "connect" && s.Address == service.Address).ToArray();
                if (matches.Length == 1 && ready.Length == 0)
                    return Devices.Match(list, matches[0], guid)?.Serial ?? await Connect(matches[0], ct);
                await Task.Delay(600, ct);
            }
        }
        catch (Exception ex) when (ex is IOException or TimeoutException) { }
        return null;
    }

    public async Task<AndroidApp[]> Apps(string serial, CancellationToken ct)
    {
        await Ensure(serial, ct);
        var result = await runner.Run(tools.RequireScrcpy, ["--serial=" + serial, "--pause-on-exit=false", "--list-apps"], ct, 30, adb: tools.RequireAdb);
        result.Check();
        var apps = ProfilesLogic.ParseApps(result.Output + "\n" + result.Error);
        if (apps.Length == 0) throw new IOException("Не удалось разобрать список приложений. " + result.Text[..Math.Min(1500, result.Text.Length)]);
        return apps;
    }

    // The adb server uses four hexadecimal ASCII bytes for each message size.
    public static async Task Track(Func<Task> refresh, CancellationToken ct, int port = 5037)
    {
        using var client = new TcpClient();
        await client.ConnectAsync("127.0.0.1", port, ct);
        using var stream = client.GetStream();
        await stream.WriteAsync("0012host:track-devices"u8.ToArray(), ct);
        byte[] header = new byte[4];
        await stream.ReadExactlyAsync(header, ct);
        if (!header.AsSpan().SequenceEqual("OKAY"u8)) throw new IOException("ADB не поддерживает наблюдение.");
        while (true)
        {
            await stream.ReadExactlyAsync(header, ct);
            int length = Convert.ToInt32(Encoding.ASCII.GetString(header), 16);
            if (length > 0) await stream.ReadExactlyAsync(new byte[length], ct);
            await Task.Delay(120, ct);
            await refresh();
        }
    }
}
