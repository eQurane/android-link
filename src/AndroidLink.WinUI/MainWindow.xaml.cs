using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Windowing;
using AndroidLink.Core;
using AndroidLink.Infrastructure;
using Windows.Graphics;
using WinRT.Interop;

namespace AndroidLink;

public sealed partial class MainWindow : Window
{
    readonly ShellViewModel vm = new();
    readonly CancellationTokenSource lifetime = new();
    readonly Dictionary<string, (CancellationTokenSource Source, TaskCompletionSource Finished)> running = [];
    CancellationTokenSource? monitor;
    readonly SemaphoreSlim refreshGate = new(1, 1);
    string page = "Home";
    bool initializing = true, updating, quitting, closing, dialogOpen;
    string? lastSerial, connectionError;

    public MainWindow()
    {
        InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBar);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        if (!vm.TestMode) vm.Preferences = vm.Store.LoadSettings();
        var prefs = vm.Preferences;
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        var dpi = GetDpiForWindow(WindowNative.GetWindowHandle(this)) / 96d;
        int width = Math.Min(area.Width, Math.Max((int)(640 * dpi), prefs.Width > 0 ? prefs.Width : (int)(960 * dpi)));
        int height = Math.Min(area.Height, Math.Max((int)(480 * dpi), prefs.Height > 0 ? prefs.Height : (int)(680 * dpi)));
        int x = prefs.X ?? area.X + (area.Width - width) / 2;
        int y = prefs.Y ?? area.Y + (area.Height - height) / 2;
        if (DisplayArea.GetFromPoint(new PointInt32(x + 50, y + 20), DisplayAreaFallback.None) == null)
            (x, y) = (area.X + 20, area.Y + 20);
        AppWindow.MoveAndResize(new RectInt32(x, y, width, height));
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = (int)(640 * dpi);
            presenter.PreferredMinimumHeight = (int)(480 * dpi);
        }
        Root.SizeChanged += (_, e) =>
        {
            ConnectText.Visibility = ShowIf(e.NewSize.Width >= 880);
            DevicesBox.MaxWidth = e.NewSize.Width < 800 ? 152 : 260;
        };
        Theme.SelectedIndex = prefs.Theme switch { "Light" => 1, "Dark" => 2, _ => 0 };
        Root.ActualThemeChanged += (_, _) => UpdateCaption();
        SetTheme();
        AdbPath.Text = prefs.Adb ?? "";
        ScrcpyPath.Text = prefs.Scrcpy ?? "";
        Preset.ItemsSource = ProfilesLogic.BuiltIn.Select(p => p.Name).ToArray();
        LogFile.ItemsSource = new[] { "Журнал", "Сеть до", "Сеть после", "Ошибки ADB" };
        LogFile.SelectedIndex = 0;
        Direction.SelectedIndex = 0;
        vm.Profiles = vm.Store.Load();
        UpdateProfiles();
        vm.PropertyChanged += (_, _) => Render();
        vm.Sessions.Ended += (session, code, output) => DispatcherQueue.TryEnqueue(() =>
        {
            DrawSessions();
            if (code != 0 && !session.Closing)
                Error(new IOException(code == 2 ? "Соединение с устройством потеряно." :
                    "Не удалось запустить scrcpy. " + output.Trim()[..Math.Min(output.Trim().Length, 900)]));
        });
        Nav.SelectedItem = Nav.MenuItems[0];
        AppWindow.Closing += WindowClosing;
        initializing = false;
        Root.Loaded += FirstLoad;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern uint GetDpiForWindow(nint hwnd);
    static Visibility ShowIf(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
    void UpdateCaption()
    {
        var bar = AppWindow.TitleBar;
        bool dark = Root.ActualTheme == ElementTheme.Dark;
        bar.ButtonForegroundColor = dark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;
        bar.ButtonInactiveForegroundColor = dark ? Microsoft.UI.Colors.LightGray : Microsoft.UI.Colors.DimGray;
        bar.ButtonHoverForegroundColor = bar.ButtonForegroundColor;
        bar.ButtonHoverBackgroundColor = dark ? Windows.UI.Color.FromArgb(32, 255, 255, 255) : Windows.UI.Color.FromArgb(22, 0, 0, 0);
    }
    async void FirstLoad(object sender, RoutedEventArgs e)
    {
        Root.Loaded -= FirstLoad;
        UpdateCaption();
        await Run("Проверка инструментов", Configure);
        Loading.Visibility = Visibility.Collapsed;
        if (vm.Store.Warning != null) Notify(vm.Store.Warning, InfoBarSeverity.Warning);
    }
    async Task Configure(CancellationToken ct)
    {
        await vm.Configure(ct);
        monitor?.Cancel();
        monitor?.Dispose();
        var tools = vm.Client!.Tools;
        AdbVersion.Text = tools.AdbVersion + "\n" + tools.Adb;
        ScrcpyVersion.Text = tools.ScrcpyVersion + "\n" + tools.Scrcpy;
        connectionError = null;
        Render();
        if (tools.Adb == null) return;
        monitor = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        try { await Refresh(ct); }
        finally { _ = Monitor(monitor.Token); }
    }
    async Task Monitor(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if ((vm.TestMode && !string.IsNullOrEmpty(vm.Preferences.Adb)) || Environment.GetEnvironmentVariable("ADB_SERVER_SOCKET") != null ||
                    Environment.GetEnvironmentVariable("ANDROID_ADB_SERVER_PORT") != null)
                {
                    await Task.Delay(3500, ct);
                    await Refresh(ct);
                }
                else await AndroidClient.Track(() => Refresh(ct), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception)
            {
                try { await Task.Delay(3500, ct); await Refresh(ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex) { connectionError = ex.Message; Render(); }
            }
        }
    }
    async Task Refresh(CancellationToken ct, string? selected = null)
    {
        var client = vm.Client;
        if (client?.Tools.Adb == null) return;
        await refreshGate.WaitAsync(ct);
        try
        {
            var devices = await Task.Run(() => client.Connections(ct), ct);
            if (client != vm.Client || ct.IsCancellationRequested) return;
            if (connectionError == null && selected == null && devices.SequenceEqual(vm.Connections)) return;
            connectionError = null;
            vm.Update(devices, selected ?? vm.Selected);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (client == vm.Client) { connectionError = ex.Message; vm.Update([], null); }
            throw;
        }
        finally { refreshGate.Release(); }
    }

    void Render()
    {
        if (initializing || quitting) return;
        var device = vm.Active;
        var tools = vm.Client?.Tools;
        updating = true;
        DevicesBox.ItemsSource = vm.Devices.Select(d => d.Ready ? $"{d.Name} · {d.Transport}" + (d.Name == d.DisplayAddress ? "" : $" · {d.DisplayAddress}") : d.ToString()).ToArray();
        DevicesBox.SelectedIndex = Array.FindIndex(vm.Devices, d => d.Serial == vm.Selected);
        updating = false;
        DevicesBox.Visibility = ShowIf(vm.Devices.Length > 0 && (page != "Home" || vm.Devices.Length > 1));
        ConnectButton.IsEnabled = tools?.Adb != null;
        DisconnectButton.Visibility = ShowIf(page == "Home" && vm.Connections.Any(d => d.IsWireless));
        DisconnectButton.IsEnabled = running.Count == 0;
        ConnectButton.Visibility = ShowIf(page != "Home" || device != null || vm.Devices.Length > 0);
        Connected.Visibility = ShowIf(device != null);
        Empty.Visibility = ShowIf(device == null);
        EmptyTitle.Text = "Подключите устройство";
        EmptyHelp.Text = "Подключите телефон кабелем USB или включите беспроводную отладку в настройках разработчика.";
        EmptyAction.Content = "Подключить по Wi-Fi";
        if (page == "Profiles") ShowPreview();
        UsbHelp.Visibility = Visibility.Visible;
        if (tools?.Adb == null)
        {
            EmptyTitle.Text = "Не найден adb.exe";
            EmptyHelp.Text = "Укажите папку с инструментами Android в настройках приложения.";
            EmptyAction.Content = "Открыть настройки";
        }
        else if (connectionError != null)
        {
            EmptyTitle.Text = "Нет ответа от ADB";
            EmptyHelp.Text = connectionError;
            EmptyAction.Content = "Повторить";
        }
        else if (device != null)
        {
            DeviceTitle.Text = device.Name;
            Status.Text = $"{device.Status}   ·   {device.Transport}   ·   {device.DisplayAddress}";
            if (tools.Scrcpy == null && page == "Home") Notify("Укажите scrcpy.exe в настройках. Файлы и диагностика доступны.", InfoBarSeverity.Warning);
            else if (page == "Home" && !tools.Supports("--new-display")) Notify("Для виртуальных экранов обновите scrcpy.", InfoBarSeverity.Warning);
        }
        else if (vm.Devices.Any(d => d.Ready))
        {
            EmptyTitle.Text = "Выберите устройство";
            EmptyHelp.Text = "Доступно несколько устройств. Выберите нужное в списке вверху.";
            EmptyAction.Content = "Выбрать устройство";
        }
        else if (vm.Devices.Length > 0)
        {
            EmptyTitle.Text = vm.Devices[0].Status;
            EmptyHelp.Text = vm.Devices[0].State is "unauthorized" or "authorizing" ?
                "Разблокируйте телефон и подтвердите разрешение на отладку." : "Проверьте кабель или адрес беспроводной отладки.";
            EmptyAction.Content = "Обновить";
        }
        else if (lastSerial != null)
        {
            EmptyTitle.Text = "Соединение потеряно";
            EmptyHelp.Text = "Проверьте кабель или подключитесь по Wi-Fi ещё раз.";
        }
        Launch.IsEnabled = LaunchOptions.IsEnabled = vm.CanLaunch && !running.ContainsKey("Запуск scrcpy");
        NewDisplay.IsEnabled = Launch.IsEnabled && tools!.Supports("--new-display");
        RefreshApps.IsEnabled = StartApp.IsEnabled = ShowApps.IsEnabled = NewDisplay.IsEnabled && tools!.Supports("--list-apps") && tools.Supports("--start-app");
        Transfer.IsEnabled = device != null && !running.ContainsKey("Передача файла");
        Record.IsEnabled = device != null || running.ContainsKey("Диагностика");
        AppProfile.Text = "Профиль   ·   " + vm.Profiles.Active().Name;
        DrawSessions();
        if (lastSerial != vm.Selected)
        {
            lastSerial = vm.Selected;
            Filter();
            if (page == "Apps" && ShowApps.IsEnabled) LoadApps(false);
        }
    }
    void ChooseDevice(object sender, SelectionChangedEventArgs e)
    {
        if (updating || initializing || DevicesBox.SelectedIndex < 0) return;
        var d = vm.Devices[DevicesBox.SelectedIndex];
        if (d.Ready) vm.Choose(d.Serial);
        else { Notify(d.Status, InfoBarSeverity.Warning); Render(); }
    }
    void Navigate(NavigationView sender, NavigationViewSelectionChangedEventArgs e)
    {
        if (e.SelectedItem is not NavigationViewItem item || Pages == null) return;
        page = (string)item.Tag;
        PageTitle.Text = (string)item.Content;
        foreach (var p in new FrameworkElement[] { Home, Apps, Files, Profiles, DiagnosticPage, Preferences })
            p.Visibility = ShowIf(p.Name == page || (page == "Diagnostics" && p == DiagnosticPage));
        if (initializing) return;
        if (Notice.Severity == InfoBarSeverity.Success) Notice.IsOpen = false;
        Render();
        if (page == "Apps") LoadApps(false);
        if (page == "Diagnostics") UpdateHistory();
    }
    void OpenApps(object sender, RoutedEventArgs e) => Nav.SelectedItem = Nav.MenuItems[1];
    async void EmptyClick(object sender, RoutedEventArgs e)
    {
        if (vm.Client?.Tools.Adb == null) Nav.SelectedItem = Nav.FooterMenuItems[0];
        else if (vm.Devices.Any(d => d.Ready)) DevicesBox.IsDropDownOpen = true;
        else if (connectionError != null || vm.Devices.Length > 0) await Run("Обновление", ct => Refresh(ct));
        else OpenConnect(sender, e);
    }
    void Notify(string text, InfoBarSeverity severity = InfoBarSeverity.Informational)
    {
        Notice.Message = text;
        Notice.Severity = severity;
        Notice.IsOpen = true;
    }
    void Error(Exception ex)
    {
        if (quitting || ex is OperationCanceledException) return;
        vm.Store.Log(page, ex.GetType().Name);
        Notify(ex.Message[..Math.Min(450, ex.Message.Length)], InfoBarSeverity.Error);
    }
    async Task Run(string name, Func<CancellationToken, Task> action)
    {
        if (running.ContainsKey(name) || quitting) return;
        using var source = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        running.Add(name, (source, done));
        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var progress = new ProgressBar { IsIndeterminate = true, VerticalAlignment = VerticalAlignment.Bottom };
        var cancel = new Button { Content = name == "Диагностика" ? "Остановить" : "Отмена" };
        cancel.Click += (_, _) => source.Cancel();
        Grid.SetColumn(cancel, 1);
        row.Children.Add(new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(progress);
        row.Children.Add(cancel);
        Operations.Children.Add(row);
        try { if (vm.Client != null) Render(); await action(source.Token); }
        catch (OperationCanceledException) { if (!quitting) Notify("Операция отменена."); }
        catch (Exception ex) { Error(ex); }
        finally
        {
            running.Remove(name);
            Operations.Children.Remove(row);
            done.TrySetResult();
            if (!quitting) Render();
        }
    }
    async Task<ContentDialogResult> Dialog(string title, object content, string ok, string cancel = "Отмена")
    {
        if (dialogOpen) return ContentDialogResult.None;
        dialogOpen = true;
        try
        {
            var d = new ContentDialog { XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme, Title = title, Content = content, PrimaryButtonText = ok, CloseButtonText = cancel };
            return await d.ShowAsync();
        }
        finally { dialogOpen = false; }
    }
    async void WindowClosing(AppWindow sender, AppWindowClosingEventArgs e)
    {
        if (quitting) return;
        e.Cancel = true;
        if (closing || dialogOpen) return;
        closing = true;
        try
        {
            var count = vm.Sessions.Snapshot.Length;
            if ((count != 0 || running.Count != 0) && await Dialog("Завершить работу Android Link?",
                $"Сеансов: {count}. Операций: {running.Count}. Операции будут остановлены. Закрытие виртуального дисплея может завершить открытые на нём приложения.",
                "Завершить сеансы и выйти", "Остаться") != ContentDialogResult.Primary) return;
            Nav.IsEnabled = false;
            foreach (var op in running.Values.ToArray()) op.Source.Cancel();
            await Task.WhenAll(running.Values.Select(t => t.Finished.Task));
            foreach (var s in vm.Sessions.Snapshot) if (!await StopSession(s)) return;
            var prefs = vm.Preferences;
            if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Restored })
                prefs = prefs with { Width = AppWindow.Size.Width, Height = AppWindow.Size.Height, X = AppWindow.Position.X, Y = AppWindow.Position.Y };
            try { vm.Store.SaveSettings(prefs); } catch (Exception ex) { vm.Store.Log("save", ex.Message); }
            lifetime.Cancel();
            quitting = true;
            DispatcherQueue.TryEnqueue(Close);
        }
        catch (Exception ex) { Error(ex); }
        finally { closing = false; if (!quitting) Nav.IsEnabled = true; }
    }
}
