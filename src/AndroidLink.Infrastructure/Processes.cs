using System.Diagnostics;
using System.Text;

namespace AndroidLink.Infrastructure;

public record ToolResult(int Code, string Output, string Error)
{
    public string Text => (Output + "\n" + Error).Trim();
    public string Check()
    {
        if (Code != 0) throw new IOException(Text.Length == 0 ? $"Код завершения {Code}" : Text[..Math.Min(Text.Length, 1500)]);
        return Text;
    }
}
public interface IProcessRunner
{
    Task<ToolResult> Run(string exe, string[] args, CancellationToken ct, int seconds = 8, string? input = null, string? adb = null);
}

public sealed class ProcessRunner : IProcessRunner
{
    public static Process Start(string exe, IEnumerable<string> args, string? adb = null, bool stdin = false)
    {
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = stdin,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        if (adb != null) start.Environment["ADB"] = adb;
        return Process.Start(start) ?? throw new IOException("Процесс не запустился.");
    }
    public static async Task<string> Read(StreamReader reader, int limit = 4_000_000)
    {
        char[] buf = new char[4096];
        var value = new StringBuilder();
        try
        {
            int n;
            while ((n = await reader.ReadAsync(buf).ConfigureAwait(false)) > 0)
            {
                value.Append(buf, 0, n);
                if (value.Length > limit) value.Remove(0, value.Length - limit);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        return value.ToString();
    }
    public static async Task Stop(Process p)
    {
        try
        {
            if (!p.HasExited) p.Kill();
            await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (InvalidOperationException) { }
    }
    public async Task<ToolResult> Run(string exe, string[] args, CancellationToken ct, int seconds = 8, string? input = null, string? adb = null)
    {
        ct.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (seconds > 0) timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
        using var p = Start(exe, args, adb, input != null);
        var stdout = Read(p.StandardOutput);
        var stderr = Read(p.StandardError);
        try
        {
            if (input != null)
            {
                try
                {
                    await p.StandardInput.BaseStream.WriteAsync(Encoding.ASCII.GetBytes(input + "\n"), timeout.Token);
                    p.StandardInput.Close();
                }
                catch (IOException) { }
            }
            await p.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(1), ct);
            return new(p.ExitCode, await stdout, await stderr);
        }
        catch (OperationCanceledException)
        {
            await Stop(p);
            if (ct.IsCancellationRequested) throw;
            throw new TimeoutException($"Истекло время ожидания команды ({seconds} с).");
        }
        finally
        {
            if (!p.HasExited) await Stop(p);
        }
    }
}

public record ToolSet(string? Adb, string? Scrcpy, string AdbVersion, string ScrcpyVersion, string Help)
{
    public string RequireAdb => Adb ?? throw new IOException("Укажите adb.exe в настройках.");
    public string RequireScrcpy => Scrcpy ?? throw new IOException("Укажите scrcpy.exe в настройках.");
    public bool Supports(string option) => Help.Contains(option, StringComparison.Ordinal);
    public static async Task<ToolSet> Find(Settings prefs, IProcessRunner runner, CancellationToken ct)
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string packages = Path.Combine(local, "Microsoft", "WinGet", "Packages");
        var paths = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';')
            .Select(s => s.Trim().Trim('"')).Where(p => Path.IsPathFullyQualified(p) && !p.StartsWith(@"\\")).ToList();
        if (Directory.Exists(packages))
        {
            try
            {
                foreach (var pkg in Directory.GetDirectories(packages, "Genymobile.scrcpy*"))
                    paths.AddRange(Directory.GetDirectories(pkg, "scrcpy-win*").OrderDescending());
            }
            catch (UnauthorizedAccessException) { }
        }
        paths.Add(Path.Combine(local, "Android", "Sdk", "platform-tools"));
        string? FindExe(string? configured, string name, string? sibling = null)
        {
            if (!string.IsNullOrWhiteSpace(configured))
            {
                var path = Directory.Exists(configured) ? Path.Combine(configured, name) : configured;
                return Path.IsPathFullyQualified(path) && File.Exists(path) && Path.GetFileName(path).Equals(name, StringComparison.OrdinalIgnoreCase) ? path : null;
            }
            return paths.Prepend(sibling).Where(p => p != null).Select(p => Path.Combine(p!, name)).FirstOrDefault(File.Exists);
        }
        var scrcpy = FindExe(prefs.Scrcpy, "scrcpy.exe");
        var adb = FindExe(prefs.Adb, "adb.exe", Path.GetDirectoryName(scrcpy));
        string a = "Не найден", s = "Не найден", help = "";
        if (adb != null)
        {
            try { a = (await runner.Run(adb, ["version"], ct)).Check().Split('\n').Take(2).Last().Trim(); }
            catch (Exception ex) when (ex is not OperationCanceledException) { a = ex.Message; adb = null; }
        }
        if (scrcpy != null)
        {
            try
            {
                s = (await runner.Run(scrcpy, ["--version"], ct, adb: adb)).Check().Split('\n')[0].Trim();
                help = (await runner.Run(scrcpy, ["--help"], ct, adb: adb)).Check();
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { s = ex.Message; scrcpy = null; }
        }
        return new(adb, scrcpy, a, s, help);
    }
}
