using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.UIA3;
using System.Drawing.Imaging;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;

if (args.Length < 3) throw new ArgumentException("GUI EXE, FakeTool directory, results directory");
var dir = Directory.CreateDirectory(args[2]).FullName;
var fake = Directory.CreateDirectory(Path.Combine(dir, "tools")).FullName;
foreach (var f in Directory.GetFiles(args[1])) File.Copy(f, Path.Combine(fake, Path.GetFileName(f)), true);
foreach (var name in new[] { "adb.exe", "scrcpy.exe" }) File.Copy(Path.Combine(fake, "AndroidLink.FakeTool.exe"), Path.Combine(fake, name), true);
using var automation = new UIA3Automation();
var start = new ProcessStartInfo(Path.GetFullPath(args[0])) { UseShellExecute = false };
start.ArgumentList.Add("--test-ui");
bool real = args.Contains("--detect");
if (!real) start.ArgumentList.Add(fake);
using var app = Application.Launch(start);
try
{
    var window = app.GetMainWindow(automation, TimeSpan.FromSeconds(12)) ?? throw new Exception("Окно не открылось");
    AutomationElement Find(string id)
    {
        for (int i = 0; i < 40; i++)
        {
            if (window.FindFirstDescendant(c => c.ByAutomationId(id)) is { } item) return item;
            Thread.Sleep(150);
        }
        throw new Exception("Не найден " + id);
    }
    void Press(string label)
    {
        for (int i = 0; i < 35; i++)
        {
            var button = window.FindFirstDescendant(c => c.ByName(label).And(c.ByControlType(FlaUI.Core.Definitions.ControlType.Button)));
            if (button?.IsEnabled == true)
            {
                button.AsButton().Invoke();
                Thread.Sleep(400);
                return;
            }
            Thread.Sleep(150);
        }
        throw new Exception("Не найдена кнопка " + label);
    }
    void Shot(string name)
    {
        Thread.Sleep(600);
        var rect = window.BoundingRectangle;
        using var shot = new Bitmap(rect.Width, rect.Height);
        using var g = Graphics.FromImage(shot);
        var hdc = g.GetHdc();
        try
        {
            if (!PrintWindow((nint)window.Properties.NativeWindowHandle.Value, hdc, 2)) throw new Exception("PrintWindow failed");
        }
        finally { g.ReleaseHdc(hdc); }
        shot.Save(Path.Combine(dir, name + ".png"), ImageFormat.Png);
        Console.WriteLine(name);
    }
    Thread.Sleep(1300);
    if (real)
    {
        Find("settings").Patterns.SelectionItem.Pattern.Select();
        Thread.Sleep(1200);
        if (!Find("AdbVersion").Name.Contains("Version") || !Find("ScrcpyVersion").Name.Contains("scrcpy"))
            throw new Exception("Инструменты не найдены");
        Console.WriteLine("Обнаружены оба установленных инструмента.");
        window.Close();
        Thread.Sleep(1200);
        if (!app.HasExited) throw new Exception("Окно не закрылось");
        return;
    }
    Shot("home");
    bool connected = Environment.GetEnvironmentVariable("AL_EMPTY") != "1";
    if (connected)
    {
        if (!Find("DeviceTitle").Name.Contains("Pixel")) throw new Exception("Не найден тестовый телефон");
        Find("disconnect").AsButton().Invoke();
        Shot("disconnect");
        Press("Отмена");
        Find("mirror").AsButton().Invoke();
        Thread.Sleep(900);
        if (window.FindFirstDescendant(c => c.ByName("Стоп")) == null) throw new Exception("Тестовый сеанс не найден");
        Shot("session");
        Find("virtual").AsButton().Invoke();
        Shot("virtual");
        Press("Запустить");
        Thread.Sleep(900);
        Shot("multiple");
        if (window.FindAllDescendants(c => c.ByName("Стоп")).Length != 2) throw new Exception("Сеансы не работают одновременно");
        Find("ConnectButton").AsButton().Invoke();
        Shot("wireless");
        Press("Отмена");
    }
    foreach (string name in new[] { "apps", "files", "profiles", "diagnostics", "settings", "home" })
    {
        Find(name).Patterns.SelectionItem.Pattern.Select();
        Thread.Sleep(300);
        Shot("nav-" + name);
        if (connected && name == "apps")
        {
            Find("Search").AsTextBox().Text = "telegram";
            Thread.Sleep(300);
            if (Find("AppList").AsListBox().Items.Length != 1) throw new Exception("Не работает поиск");
        }
        if (connected && name == "diagnostics")
        {
            Find("Record").AsButton().Invoke();
            Thread.Sleep(1400);
            Find("Record").AsButton().Invoke();
            Thread.Sleep(1100);
            if (!Find("Findings").Name.Contains("UnknownHostException")) throw new Exception("Не найден результат диагностики");
        }
        if (name == "profiles")
        {
            Find("copy").AsButton().Invoke();
            Thread.Sleep(250);
            Find("ProfileName").AsTextBox().Text = "Проверка UI";
            Find("KeepActive").Patterns.Toggle.Pattern.Toggle();
            Find("SaveProfile").AsButton().Invoke();
            Thread.Sleep(450);
            if (Find("ProfileName").AsTextBox().Text != "Проверка UI") throw new Exception("Профиль не сохранён");
            if (!Find("Preview").Name.Contains("--keep-active")) throw new Exception("Флаг предотвращения сна не сохранён");
        }
        if (name == "settings")
        {
            Find("Theme").AsComboBox().Select(2);
            Thread.Sleep(500);
        }
    }
    window.Close();
    Thread.Sleep(1200);
    if (!app.HasExited) throw new Exception("Окно не закрылось");
}
finally { if (!app.HasExited) app.Kill(); }

[DllImport("user32.dll")]
static extern bool PrintWindow(nint hwnd, nint hdc, uint flags);
