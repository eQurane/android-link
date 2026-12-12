using System.Text.RegularExpressions;

namespace AndroidLink.Core;

public record StreamProfile(string Name, string Preset, string[] ExtraFlags)
{
    public override string ToString() => Name;
}
public record ProfileData(int Version, string ActiveProfile, StreamProfile[] Profiles)
{
    public static ProfileData Default => new(1, ProfilesLogic.BuiltIn[0].Name, []);
    public IEnumerable<StreamProfile> All() => ProfilesLogic.BuiltIn.Concat(Profiles);
    public StreamProfile Active() => All().FirstOrDefault(x => ProfilesLogic.Same(x.Name, ActiveProfile)) ?? ProfilesLogic.BuiltIn[0];
}
public record AndroidApp(string Name, string Package)
{
    public override string ToString() => $"{Name}\n{Package}";
}
public record LaunchRequest(string Serial, StreamProfile Profile, string? Display = null, string? Package = null, bool? Audio = null, bool? KeepActive = null)
{
    public string Label => Package ?? (Display == null ? "Основной экран" : "Виртуальный дисплей");
}
public static class ProfilesLogic
{
    public static readonly StreamProfile[] BuiltIn = [new("Исходный", "original", []), new("Для Wi-Fi", "wifi", []), new("Лёгкий", "light", [])];
    public static readonly string[] Sizes = ["720x1280", "1080x1920", "1280x720", "1920x1080"];
    static readonly string[] Reserved = ("serial select-usb select-tcpip tcpip display-id new-display start-app otg list-apps list-displays list-encoders list-cameras list-camera-sizes list-camera-fps help version kill-adb-on-close video-source pause-on-exit").Split(' ');
    public static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    public static string[] Preset(string key) => key.ToLowerInvariant() switch
    {
        "original" => ["--video-codec=h265", "--video-bit-rate=16M"],
        "wifi" => ["--video-codec=h264", "--video-bit-rate=8M", "--max-size=1080", "--max-fps=60"],
        "light" => ["--video-codec=h264", "--video-bit-rate=4M", "--max-size=720", "--max-fps=30"],
        _ => throw new InvalidDataException("Неизвестный пресет")
    };

    public static void Validate(ProfileData data)
    {
        if (data.Version != 1 || data.Profiles == null || data.ActiveProfile == null) throw new InvalidDataException("Неверный формат profiles.json");
        var names = BuiltIn.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var p in data.Profiles)
        {
            if (p == null || string.IsNullOrWhiteSpace(p.Name) || p.Name.Any(char.IsControl) ||
                !names.Add(p.Name) || p.Preset == null || p.ExtraFlags == null)
                throw new InvalidDataException("Проверьте имя, уникальность и параметры профиля.");
            Preset(p.Preset);
            foreach (var flag in p.ExtraFlags) ValidateFlag(flag);
            if (p.ExtraFlags.Count(IsDisplay) > 1) throw new InvalidDataException("Размер экрана задан несколько раз.");
        }
    }

    public static bool IsDisplay(string flag) => flag.StartsWith("--new-display=", StringComparison.Ordinal);
    public static void ValidateFlag(string flag)
    {
        var match = Regex.Match(flag ?? "", @"^--([a-z][a-z0-9-]*)(?:=[^\r\n\0]*)?\z");
        if (!match.Success) throw new InvalidDataException("Укажите один флаг на строку в формате --флаг или --флаг=значение.");
        if (Regex.IsMatch(flag!, @"^--new-display=(?:[1-9][0-9]{0,4}x[1-9][0-9]{0,4}(?:/[1-9][0-9]{0,4})?|/[1-9][0-9]{0,4})\z")) return;
        if (Reserved.Any(x => x.StartsWith(match.Groups[1].Value, StringComparison.Ordinal)))
            throw new InvalidDataException($"Параметр {match.Groups[1].Value} управляется Android Link. Проверьте размер дисплея.");
    }

    public static string Display(string size, string dpi)
    {
        size = Regex.Replace(size.Trim().ToLowerInvariant(), @"\s*[xх×]\s*", "x");
        var value = size + (string.IsNullOrWhiteSpace(dpi) ? "" : "/" + dpi.Trim());
        if (value.Length == 0) return "--new-display";
        ValidateFlag("--new-display=" + value);
        return "--new-display=" + value;
    }

    public static string[] Arguments(LaunchRequest request)
    {
        var p = request.Profile;
        List<string> args = ["--serial=" + request.Serial, "--pause-on-exit=false", .. Preset(p.Preset)];
        string display = "--new-display";
        foreach (string flag in p.ExtraFlags)
        {
            ValidateFlag(flag);
            if (IsDisplay(flag)) display = flag;
            else if (flag == "--keep-active" && (request.KeepActive.HasValue || args.Contains(flag))) continue;
            else if (request.Audio != null && flag == "--no-audio") continue;
            else if (request.Audio == false && (flag.StartsWith("--audio-") || flag == "--require-audio")) continue;
            else args.Add(flag);
        }
        if (request.Audio == false) args.Add("--no-audio");
        if (request.KeepActive == true) args.Add("--keep-active");
        if (request.Display != null || request.Package != null)
        {
            if (request.Display is not (null or "--new-display"))
            {
                if (!IsDisplay(request.Display)) throw new InvalidDataException("Неверный режим экрана");
                ValidateFlag(request.Display);
                display = request.Display;
            }
            args.Add(display);
        }
        if (request.Package != null)
        {
            if (!Regex.IsMatch(request.Package, "^" + PackagePattern + @"\z")) throw new InvalidDataException("Неверное имя пакета");
            args.Add("--start-app=" + request.Package);
        }
        return args.ToArray();
    }

    const string PackagePattern = @"[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*";
    public static AndroidApp[] ParseApps(string output)
    {
        var result = new List<AndroidApp>();
        bool started = false;
        string? pending = null;
        foreach (var line in Regex.Replace(output, @"\x1b\[[0-?]*[ -/]*[@-~]", "").Replace("\r", "").Split('\n'))
        {
            if (Regex.IsMatch(line, @"^(?:\[server\]\s+)?(?:INFO:\s*)?List of apps:\s*$")) { started = true; pending = null; continue; }
            if (!started) continue;
            var row = Regex.Match(line, @"^ [*-] (.{30}) (" + PackagePattern + @")\s*$");
            var tail = Regex.Match(line, @"^\s{34}(" + PackagePattern + @")\s*$");
            if (row.Success) result.Add(new(row.Groups[1].Value.Trim(), row.Groups[2].Value));
            else if (pending != null && tail.Success) result.Add(new(pending, tail.Groups[1].Value));
            pending = Regex.IsMatch(line, @"^ [*-] .+") && !row.Success ? line[3..].Trim() : null;
        }
        return result.Distinct().OrderBy(a => a.Name).ThenBy(a => a.Package).ToArray();
    }
}
