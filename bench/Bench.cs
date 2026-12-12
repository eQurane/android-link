using System.Diagnostics;
using System.IO;
#if WPF
using System.Windows;
using System.Windows.Controls;
#elif AVA
using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
#else
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
#endif

namespace Probe;

internal static class Bench
{
    public static void Build(Window window)
    {
        var items = Enumerable.Range(1, 1000).Select(i => $"Приложение {i}  ·  org.test.app{i}").ToArray();
        var panel = new StackPanel { Margin = new Thickness(24) };
        var state = new TextBlock { Text = "Pixel 9 Pro  ·  Wi-Fi", FontSize = 24 };
        var profiles = new ComboBox { ItemsSource = new[] { "Исходный", "Для Wi-Fi", "Лёгкий" }, SelectedIndex = 0 };
        var launch = new Button { Content = "Транслировать экран" };
        var theme = new Button { Content = "Сменить тему" };
        var search = new TextBox();
        var list = new ListBox { ItemsSource = items, Height = 300 };
        var sessions = new TextBlock { Text = "Основной экран   /   Telegram" };
        panel.Children.Add(state);
        panel.Children.Add(profiles);
        panel.Children.Add(launch);
        panel.Children.Add(theme);
        panel.Children.Add(sessions);
        panel.Children.Add(search);
        panel.Children.Add(list);
        search.TextChanged += (_, _) => list.ItemsSource = items.Where(a => a.Contains(search.Text ?? "", StringComparison.OrdinalIgnoreCase)).ToArray();
        launch.Click += async (_, _) =>
        {
            launch.IsEnabled = false;
            await Task.Delay(200);
            sessions.Text += "   /   Новый дисплей";
            launch.IsEnabled = true;
        };
        theme.Click += (_, _) =>
        {
#if WPF
#pragma warning disable WPF0001
            window.ThemeMode = window.ThemeMode == ThemeMode.Dark ? ThemeMode.Light : ThemeMode.Dark;
#elif AVA
            window.RequestedThemeVariant = window.ActualThemeVariant == ThemeVariant.Dark ? ThemeVariant.Light : ThemeVariant.Dark;
#else
            panel.RequestedTheme = panel.ActualTheme == ElementTheme.Dark ? ElementTheme.Light : ElementTheme.Dark;
#endif
        };
        window.Content = panel;
        string name = typeof(Bench).Assembly.GetName().Name!;
        window.Title = name;
#if WPF || AVA
        window.Width = 960;
        window.Height = 680;
#else
        window.AppWindow.Resize(new Windows.Graphics.SizeInt32(960, 680));
#endif
        list.Loaded += async (_, _) =>
        {
            if (Environment.GetEnvironmentVariable("AL_PROBE") is not string path) return;
            await Task.Yield();
            using var p = Process.GetCurrentProcess();
            File.WriteAllText(path, (DateTime.Now - p.StartTime).TotalMilliseconds.ToString("F0"));
            await Task.Delay(1800);
            search.Text = "987";
            await Task.Delay(300);
            search.Text = "";
        };
    }
}
#if WPF
public class App : Application
{
    [STAThread]
    public static void Main()
    {
        var app = new App();
        var window = new Window { ThemeMode = ThemeMode.System };
        Bench.Build(window);
        app.Run(window);
    }
}
#elif AVA
public class App : Application
{
    [STAThread]
    public static void Main(string[] args) => AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
    public override void Initialize() => Styles.Add(new FluentTheme());
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is not Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop) return;
        desktop.MainWindow = new Window();
        Bench.Build(desktop.MainWindow);
        base.OnFrameworkInitializationCompleted();
    }
}
#else
public sealed partial class App : Application
{
    private Window? window;
    public App() { InitializeComponent(); }
    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        window = new Window();
        Bench.Build(window);
        window.Activate();
    }
}
#endif
