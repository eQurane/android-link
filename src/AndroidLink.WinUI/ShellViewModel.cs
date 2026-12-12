using AndroidLink.Core;
using AndroidLink.Infrastructure;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AndroidLink;

internal sealed class ShellViewModel : ObservableObject
{
    public Storage Store { get; }
    public bool TestMode { get; }
    public Settings Preferences { get; set; } = new();
    public SessionManager Sessions { get; } = new();
    public ProfileData Profiles { get; set; } = ProfileData.Default;
    public AndroidClient? Client { get; private set; }
    public AndroidDevice[] Devices { get; private set; } = [];
    public AndroidDevice[] Connections { get; private set; } = [];
    public AndroidDevice? Active => Devices.FirstOrDefault(d => d.Serial == Selected && d.Ready);
    public string? Selected { get; private set; }
    public Dictionary<string, AndroidApp[]> Apps { get; } = new();
    public bool CanLaunch => Active != null && Client?.Tools.Scrcpy != null;
    public string Serial => Active?.Serial ?? throw new IOException("Выберите подключённое устройство.");
    public ShellViewModel()
    {
        var args = Environment.GetCommandLineArgs();
        TestMode = args.Contains("--test-ui");
        Store = new(TestMode ? Path.Combine(Path.GetTempPath(), "AndroidLink.Tests", Guid.NewGuid().ToString("N")) :
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AndroidLink"));
        if (TestMode && args.Length == 3) Preferences = new(Adb: args[2], Scrcpy: args[2]);
    }
    public async Task Configure(CancellationToken ct)
    {
        var settings = Preferences;
        var runner = new ProcessRunner();
        var tools = await Task.Run(() => ToolSet.Find(settings, runner, ct), ct);
        Client = new(tools, runner);
        Apps.Clear();
        Update([], null);
    }
    public void Update(AndroidDevice[] devices, string? selected)
    {
        foreach (var key in Apps.Keys.ToArray())
            if (!devices.Any(d => d.Ready && d.Serial == key)) Apps.Remove(key);
        var previous = Active;
        Connections = devices;
        Devices = Core.Devices.ForDisplay(devices, selected);
        if (previous?.IsWireless == true && previous.Serial == selected && !Devices.Any(d => d.Ready && d.Serial == selected))
        {
            var aliases = Devices.Where(d => d.IsWireless && d.Ready && d.DisplayAddress == previous.DisplayAddress).ToArray();
            if (aliases.Length == 1) selected = aliases[0].Serial;
        }
        Selected = Core.Devices.Select(Devices, selected);
        OnPropertyChanged(nameof(Active));
    }
    public void Choose(string serial)
    {
        Selected = serial;
        OnPropertyChanged(nameof(Active));
    }
}
