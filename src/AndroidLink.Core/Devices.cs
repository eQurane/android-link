using System.Net;
using System.Text.RegularExpressions;

namespace AndroidLink.Core;

public sealed record AndroidDevice(string Serial, string State, string Model, string Transport)
{
    public string? TransportId { get; init; }
    public string? Endpoint { get; init; }
    public string DisplayAddress => Endpoint ?? Serial;
    public bool IsWireless => Transport == "Wi-Fi" && (Devices.Address(Serial) != null || Devices.ServiceName(Serial) != null);
    public bool Ready => State == "device";
    public string Name => Model.Length == 0 ? Serial : Model;
    public string Status => State switch
    {
        "device" => "Подключено",
        "unauthorized" or "authorizing" => "Подтвердите отладку на телефоне",
        "offline" => "Нет связи",
        "connecting" => "Подключение…",
        "no permissions" => "Нет разрешения",
        _ => $"Недоступно для трансляции ({State})"
    };
    public override string ToString() => $"{Name} · {Transport} · {Status}" + (Name == Serial ? "" : $" · {Serial}");
}

public sealed record WirelessService(string Instance, string Kind, string Endpoint)
{
    public string Address => Devices.Address(Endpoint)!;
    public override string ToString() => $"{Endpoint}   {Instance}";
}

public static class Devices
{
    public static string? ServiceName(string serial)
    {
        var m = Regex.Match(serial, @"^([^.\s]+)\._adb-tls-connect\._tcp(?:\.local)?\.?\z", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : null;
    }

    // Only a connect announcement with the exact service name and port links
    // a DNS-SD serial to a direct TCP transport. A model name is not an ID.
    public static AndroidDevice[] ResolveWifi(AndroidDevice[] devices, WirelessService[] services)
    {
        return devices.Select(d =>
        {
            if (!d.IsWireless || ServiceName(d.Serial) is not string instance) return d;
            var endpoints = services.Where(s => s.Kind == "connect" && s.Instance == instance)
                .Select(s => s.Endpoint).Distinct().ToArray();
            return endpoints.Length == 1 ? d with { Endpoint = endpoints[0] } : d;
        }).ToArray();
    }

    public static AndroidDevice[] ForDisplay(AndroidDevice[] devices, string? selected) =>
        devices.GroupBy(d => (d.IsWireless, d.DisplayAddress))
            .Select(g => g.OrderByDescending(d => d.Ready)
                .ThenByDescending(d => d.Serial == selected)
                .ThenByDescending(d => d.Serial == d.DisplayAddress).First()).ToArray();

    public static string? Address(string endpoint)
    {
        var m = Regex.Match(endpoint, @"^(?<ip>[0-9]{1,3}(?:\.[0-9]{1,3}){3}|\[[a-fA-F0-9:.]+(?:%[a-zA-Z0-9_-]+)?\]):(?<port>[0-9]{1,5})\z");
        if (!m.Success || int.Parse(m.Groups["port"].Value) is < 1 or > 65535) return null;
        var host = m.Groups["ip"].Value.Trim('[', ']');
        var ip = host.Split('%')[0];
        if (!IPAddress.TryParse(ip, out var parsed) || parsed.ToString().Contains(':') != endpoint.StartsWith('[')) return null;
        return parsed + host[ip.Length..];
    }

    public static AndroidDevice[] Parse(string output)
    {
        var devices = new List<AndroidDevice>();
        foreach (var line in output.Split('\n'))
        {
            var parts = Regex.Match(line.Trim(), @"^(\S+)\s+(device|offline|unauthorized|authorizing|connecting|recovery|sideload|bootloader|rescue|no permissions)(?:\s+(.*))?$");
            if (!parts.Success) continue;
            var serial = parts.Groups[1].Value;
            var details = parts.Groups[3].Value;
            var model = Regex.Match(details, @"(?:^|\s)model:(\S+)").Groups[1].Value.Replace('_', ' ');
            var transport = Address(serial) != null || serial.Contains("._adb-tls-connect._tcp") ? "Wi-Fi" :
                serial.StartsWith("emulator-") ? "Эмулятор" : "USB";
            var id = Regex.Match(details, @"(?:^|\s)transport_id:(\d+)").Groups[1].Value;
            devices.Add(new(serial, parts.Groups[2].Value, model, transport) { TransportId = id.Length > 0 ? id : null });
        }
        return devices.ToArray();
    }

    public static string? Select(AndroidDevice[] devices, string? previous)
    {
        var ready = devices.Where(d => d.Ready).ToArray();
        if (ready.Any(d => d.Serial == previous)) return previous;
        return ready.Length == 1 ? ready[0].Serial : null;
    }

    public static WirelessService[] Mdns(string output) =>
        Regex.Matches(output, @"(?m)^[ \t]*(\S+)[ \t]+_adb-tls-(connect|pairing)\._tcp(?:\.local)?\.?[ \t]+(\S+)")
            .Select(m => new WirelessService(m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value))
            .Where(s => Address(s.Endpoint) != null).Distinct().OrderBy(s => s.Endpoint).ToArray();

    public static AndroidDevice? Match(AndroidDevice[] devices, WirelessService service, string? guid = null)
    {
        var direct = devices.FirstOrDefault(d => d.Ready && d.Serial == service.Endpoint);
        if (direct != null) return direct;
        var candidates = devices.Where(d => d.Ready &&
            new[] { guid, service.Instance }.Any(id => !string.IsNullOrEmpty(id) &&
            ServiceName(d.Serial) == id)).ToArray();
        return candidates.Length == 1 ? candidates[0] : null;
    }
}
