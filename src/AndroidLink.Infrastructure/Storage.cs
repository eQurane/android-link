using System.Text.Json;
using System.Text;
using System.Text.RegularExpressions;
using AndroidLink.Core;

namespace AndroidLink.Infrastructure;

public sealed record Settings(string Theme = "Default", string? Adb = null, string? Scrcpy = null,
    int Width = 0, int Height = 0, int? X = null, int? Y = null);

public sealed class Storage(string root)
{
    public string Root => root;
    public string ProfilePath => Path.Combine(root, "profiles.json");
    string SettingsPath => Path.Combine(root, "settings.json");
    string? snapshot;
    public string? Warning { get; private set; }
    public Settings LoadSettings()
    {
        try { return File.Exists(SettingsPath) ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(SettingsPath)) ?? new() : new(); }
        catch (Exception ex) { Log("settings", ex.Message); return new(); }
    }
    public void SaveSettings(Settings settings) => Save(SettingsPath, settings);
    public ProfileData Load()
    {
        Warning = null;
        try
        {
            snapshot = File.Exists(ProfilePath) ? File.ReadAllText(ProfilePath) : null;
            if (snapshot == null) return ProfileData.Default;
            var result = JsonSerializer.Deserialize<ProfileData>(snapshot, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                     ?? throw new InvalidDataException("Пустой файл профилей.");
            ProfilesLogic.Validate(result);
            return result with { ActiveProfile = result.Active().Name };
        }
        catch (Exception ex) { Warning = "Профили доступны только в памяти. " + ex.Message; return ProfileData.Default; }
    }
    public void Store(ProfileData data)
    {
        ProfilesLogic.Validate(data);
        if (Warning != null) throw new IOException(Warning);
        if ((File.Exists(ProfilePath) ? File.ReadAllText(ProfilePath) : null) != snapshot)
            throw new IOException("Профили изменены в другой программе. Перечитайте файл или экспортируйте изменения.");
        snapshot = Save(ProfilePath, data);
    }
    public string Export(ProfileData data)
    {
        var path = Path.Combine(root, $"profiles-{Guid.NewGuid():N}.json");
        Save(path, data);
        return path;
    }
    static string Save<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + Guid.NewGuid().ToString("N") + ".tmp";
        string json = JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true });
        try
        {
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(tmp, path, path + ".bak");
            else File.Move(tmp, path);
        }
        finally { File.Delete(tmp); }
        return json;
    }
    readonly object logLock = new();
    public void Log(string operation, string error)
    {
        lock (logLock)
        {
            try
            {
                var folder = Directory.CreateDirectory(Path.Combine(root, "logs"));
                var file = Path.Combine(folder.FullName, $"android-link-{DateTime.Now:yyyy-MM-dd}.log");
                if (File.Exists(file) && new FileInfo(file).Length > 2_000_000) return;
                var safe = Regex.Replace(error, @"\b\d{6}\b|(?:\d{1,3}\.){3}\d{1,3}|[A-Za-z]:\\[^\r\n]+", "…");
                File.AppendAllText(file, $"{DateTimeOffset.Now:o} {operation} {safe[..Math.Min(safe.Length, 500)]}\n");
                foreach (var f in folder.GetFiles("android-link-*.log").Where(f => f.LastWriteTime < DateTime.Now.AddDays(-14))) f.Delete();
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
