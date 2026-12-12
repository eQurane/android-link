using System.Text;
using System.Text.RegularExpressions;

namespace AndroidLink.Infrastructure;

public sealed class Diagnostics(AndroidClient client, string serial, string root)
{
    public const long Limit = 128 * 1024 * 1024;
    public static readonly string[] Files = ["logcat.txt", "connectivity-before.txt", "connectivity-after.txt", "logcat-errors.txt"];
    public string Folder { get; } = Path.Combine(root, "diagnostics", $"{DateTime.Now:yyyy-MM-dd_HH-mm-ss-fff}-{Guid.NewGuid():N}");
    static readonly Regex Pattern = new(@"fota|wssyncmldm|omadm|UnknownHostException|SSLHandshakeException|SSLPeerUnverifiedException|SocketTimeoutException|ConnectException|EAI_(AGAIN|NONAME)|ERR_(NAME_NOT_RESOLVED|CONNECTION_[A-Z_]+|SSL_[A-Z_]+|TIMED_OUT)", RegexOptions.IgnoreCase);
    public static string[] Analyze(string path)
    {
        if (!File.Exists(path)) return [];
        var matches = new Queue<string>();
        int i = 0;
        foreach (var line in File.ReadLines(path))
        {
            i++;
            if (!Pattern.IsMatch(line)) continue;
            if (matches.Count == 12) matches.Dequeue();
            matches.Enqueue($"{i}  {line[..Math.Min(line.Length, 600)]}");
        }
        return matches.ToArray();
    }

    async Task<bool> Snapshot(string name, CancellationToken ct)
    {
        string text;
        bool ok = false;
        try
        {
            var r = await client.Adb(["-s", serial, "shell", "dumpsys", "-t", "5", "connectivity"], ct);
            text = $"Exit code: {r.Code}\n{r.Output}\n{r.Error}";
            ok = r.Code == 0 && r.Output.Trim().Length != 0;
        }
        catch (Exception ex) { text = ex.Message; }
        await File.WriteAllTextAsync(Path.Combine(Folder, name), $"{DateTimeOffset.Now:o} | ADB: {serial}\n{text}");
        return ok;
    }

    static async Task<bool> Copy(Stream source, string path, long limit)
    {
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 65536, true);
        byte[] bytes = new byte[65536];
        while (file.Length < limit)
        {
            int count = await source.ReadAsync(bytes);
            if (count == 0) return false;
            await file.WriteAsync(bytes.AsMemory(0, count));
        }
        return true;
    }
    public async Task<string> Capture(Action started, CancellationToken stop)
    {
        await client.Ensure(serial, stop);
        Directory.CreateDirectory(Folder);
        bool before = await Snapshot(Files[1], stop);
        stop.ThrowIfCancellationRequested();
        using var process = ProcessRunner.Start(client.Tools.RequireAdb, ["-s", serial, "logcat", "-b", "all", "-v", "threadtime", "-T", "1"]);
        var output = Copy(process.StandardOutput.BaseStream, Path.Combine(Folder, Files[0]), Limit);
        var errors = Copy(process.StandardError.BaseStream, Path.Combine(Folder, Files[3]), 4 * 1024 * 1024);
        var exit = process.WaitForExitAsync();
        var cancel = Task.Delay(Timeout.Infinite, stop);
        string result;
        try
        {
            await Task.WhenAny(exit, cancel, Task.Delay(500));
            if (!exit.IsCompleted && !stop.IsCancellationRequested) started();
            await Task.WhenAny(exit, output, errors, cancel);
            result = stop.IsCancellationRequested ? "Запись сохранена." : "Запись прервалась. Проверьте ошибки ADB.";
        }
        finally
        {
            await ProcessRunner.Stop(process);
            await Task.WhenAll(output, errors).WaitAsync(TimeSpan.FromSeconds(2));
        }
        bool after = await Snapshot(Files[2], CancellationToken.None);
        if (await output || await errors) result = "Запись достигла ограничения размера.";
        if (new FileInfo(Path.Combine(Folder, Files[0])).Length == 0) result += " Журнал пуст.";
        if (!before || !after) result += " Снимки сети неполные.";
        return result;
    }
}
