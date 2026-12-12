using System.Diagnostics;
using System.Runtime.InteropServices;
using AndroidLink.Core;

namespace AndroidLink.Infrastructure;

public sealed class Session
{
    public Guid Id { get; } = Guid.NewGuid();
    public LaunchRequest Request { get; }
    public string[] Arguments { get; }
    public DateTime Started { get; } = DateTime.Now;
    public Process Process { get; }
    public bool Closing { get; private set; }
    public Task<(int Code, string Message)> Completion { get; }
    public Session(AndroidClient client, LaunchRequest request, string[] args)
    {
        Request = request;
        Arguments = args;
        Process = ProcessRunner.Start(client.Tools.RequireScrcpy, args, client.Tools.RequireAdb);
        Completion = Watch();
    }

    async Task<(int, string)> Watch()
    {
        var stdout = ProcessRunner.Read(Process.StandardOutput, 8192);
        var stderr = ProcessRunner.Read(Process.StandardError, 8192);
        await Process.WaitForExitAsync().ConfigureAwait(false);
        try { await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
        catch (TimeoutException) { }
        return (Process.ExitCode, (stderr.IsCompletedSuccessfully ? stderr.Result : "") + (stdout.IsCompletedSuccessfully ? stdout.Result : ""));
    }
    public async Task<bool> Close(bool force)
    {
        if (Completion.IsCompleted) return true;
        Closing = true;
        try
        {
            if (force) await ProcessRunner.Stop(Process);
            else if (!Process.CloseMainWindow()) return false;
            await Completion.WaitAsync(TimeSpan.FromSeconds(4));
            return true;
        }
        catch (TimeoutException) { return false; }
        catch (InvalidOperationException) { return true; }
        finally { if (!Completion.IsCompleted) Closing = false; }
    }
    public bool Show()
    {
        if (Completion.IsCompleted) return false;
        Process.Refresh();
        var handle = Process.MainWindowHandle;
        if (handle == 0) return false;
        if (IsIconic(handle)) ShowWindowAsync(handle, 9);
        return SetForegroundWindow(handle);
    }
    [DllImport("user32.dll")] static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] static extern bool ShowWindowAsync(nint hwnd, int command);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(nint hwnd);
}

public sealed class SessionManager
{
    readonly SemaphoreSlim gate = new(1, 1);
    readonly List<Session> sessions = [];
    public Session[] Snapshot { get { lock (sessions) return sessions.ToArray(); } }
    public event Action<Session, int, string>? Ended;

    public async Task<Session> Start(AndroidClient client, LaunchRequest request, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            await client.Ensure(request.Serial, ct);
            var existing = Snapshot;
            if (request.Audio == null && existing.Any(x => x.Request.Serial == request.Serial))
                request = request with { Audio = false };
            var args = ProfilesLogic.Arguments(request);
            if (args.Contains("--keep-active") && !client.Tools.Supports("--keep-active"))
                throw new IOException("Установленный scrcpy не поддерживает --keep-active. Обновите scrcpy или отключите запрет засыпания.");
            foreach (string arg in args.Where(a => a.StartsWith("--record=") || a.StartsWith("--port=") || a.StartsWith("--tunnel-port=")))
                if (existing.Any(x => x.Arguments.Contains(arg, StringComparer.OrdinalIgnoreCase)))
                    throw new IOException("Путь записи или порт занят другим сеансом.");
            ct.ThrowIfCancellationRequested();
            var session = new Session(client, request, args);
            lock (sessions) sessions.Add(session);
            _ = Observe(session);
            await Task.WhenAny(session.Completion, Task.Delay(550));
            return session;
        }
        finally { gate.Release(); }
    }
    async Task Observe(Session session)
    {
        var (code, message) = await session.Completion;
        lock (sessions) sessions.Remove(session);
        Ended?.Invoke(session, code, message);
        session.Process.Dispose();
    }
}
