using System.Text.RegularExpressions;

namespace AndroidLink.Infrastructure;

public sealed class Transfers(AndroidClient client, string serial)
{
    public const string Downloads = "/sdcard/Download";
    public static string Quote(string path) => "'" + path.Replace("'", "'\\''") + "'";
    public static string Name(string remote)
    {
        var name = remote[(remote.LastIndexOf('/') + 1)..];
        if (name.Length == 0 || remote.Contains('\0') || name.EndsWith('.') || name.EndsWith(' ') ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            Regex.IsMatch(name, @"^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³]|CONIN\$|CONOUT\$) *(\.|$)", RegexOptions.IgnoreCase))
            throw new ArgumentException("Имя файла нельзя использовать в Windows.");
        return name;
    }
    async Task Shell(string command, CancellationToken ct) =>
        (await client.Adb(["-s", serial, "shell", "-T", command], ct)).Check();

    public async Task<string> Send(string local, string directory, Action<string> warning, CancellationToken ct)
    {
        var file = new FileInfo(local);
        if (!file.Exists) throw new IOException("Файл на компьютере не найден.");
        if (directory.Length == 0) directory = Downloads;
        if (!directory.StartsWith('/') || directory.Contains('\0')) throw new ArgumentException("Укажите полный путь к папке на телефоне.");
        await client.Ensure(serial, ct);
        directory = directory.TrimEnd('/') + "/";
        string target = directory + file.Name;
        string tmpDir = directory + ".android-link-" + Guid.NewGuid().ToString("N");
        string tmpFile = tmpDir + "/" + file.Name;
        string prepare = directory == Downloads + "/" ? "mkdir -p" : "test -d";
        try
        {
            await Shell($"{prepare} {Quote(directory)} && test ! -e {Quote(target)} && test ! -L {Quote(target)} && mkdir {Quote(tmpDir)}", ct);
        }
        catch (IOException ex) { throw new IOException("Проверьте папку и убедитесь, что имя файла свободно. " + ex.Message); }
        try
        {
            (await client.Adb(["-s", serial, "push", file.FullName, tmpFile], ct, 0)).Check();
            await Shell($"mv -n {Quote(tmpFile)} {Quote(directory)} && test ! -e {Quote(tmpFile)}", ct);
            return target;
        }
        finally
        {
            try { await Shell($"rm -f {Quote(tmpFile)} && rmdir {Quote(tmpDir)}", CancellationToken.None); }
            catch (Exception) { warning($"Не удалось удалить временную папку {tmpDir}"); }
        }
    }
    public async Task<string> Receive(string remote, string folder, CancellationToken ct)
    {
        if (!remote.StartsWith('/')) remote = Downloads + "/" + remote;
        var name = Name(remote);
        if (!Directory.Exists(folder)) throw new IOException("Выберите существующую папку на компьютере.");
        var destination = Path.Combine(Path.GetFullPath(folder), name);
        if (Path.Exists(destination)) throw new IOException("Имя уже занято. Выберите другую папку.");
        await client.Ensure(serial, ct);
        await Shell($"test -f {Quote(remote)}", ct);
        var temp = Path.Combine(folder, $".android-link-{Guid.NewGuid():N}.part");
        File.Open(temp, FileMode.CreateNew).Dispose();
        try
        {
            (await client.Adb(["-s", serial, "pull", remote, temp], ct, 0)).Check();
            ct.ThrowIfCancellationRequested();
            File.Move(temp, destination, false);
            return destination;
        }
        finally { File.Delete(temp); }
    }
}
