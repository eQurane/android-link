using Microsoft.UI.Xaml;

namespace AndroidLink;

public sealed partial class App : Application
{
    MainWindow? window;
    public App()
    {
        UnhandledException += (_, e) => Report(e.Exception);
        InitializeComponent();
    }
    static void Report(Exception ex)
    {
        try
        {
            var path = Environment.GetCommandLineArgs().Contains("--test-ui") ? Path.GetTempPath() :
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AndroidLink", "logs");
            Directory.CreateDirectory(path);
            File.WriteAllText(Path.Combine(path, "AndroidLink-startup.log"), ex.ToString());
        }
        catch (Exception) { }
    }
    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            window = new MainWindow();
            window.Activate();
        }
        catch (Exception ex)
        {
            Report(ex);
            if (!Environment.GetCommandLineArgs().Contains("--test-ui"))
                MessageBox(0, "Не удалось открыть окно Android Link. Распакуйте архив целиком и проверьте файлы приложения.\n\n" + ex.Message, "Android Link", 16);
            Exit();
        }
    }
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern int MessageBox(nint owner, string text, string caption, uint type);
}
