using AndroidLink.Core;
using AndroidLink.Infrastructure;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace AndroidLink;

public sealed partial class MainWindow
{
    async void DisconnectWifi(object sender, RoutedEventArgs e)
    {
        if (vm.Client is not { } client || dialogOpen || running.Count != 0) return;
        var targets = vm.Connections.Where(d => d.IsWireless).OrderByDescending(d => d.Serial == vm.Selected).ToArray();
        if (targets.Length == 0) return;
        var chooser = new ComboBox
        {
            Header = "Подключение ADB",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = targets.Select(d => $"{d.Name} · {(d.Endpoint == null ? d.Serial : d.Endpoint + " (mDNS)")}").ToArray(),
            SelectedIndex = 0
        };
        var details = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        void Describe()
        {
            if (chooser.SelectedIndex < 0) return;
            var d = targets[chooser.SelectedIndex];
            var busy = vm.Sessions.Snapshot.Any(s => s.Request.Serial == d.Serial);
            details.Text = $"{d.Status} · {d.Serial}\n\n" + (busy
                ? "Сначала остановите сеансы этого подключения."
                : "Отключится только эта запись ADB. Сопряжение и Wi-Fi на телефоне сохранятся. ADB может подключиться снова.");
        }
        chooser.SelectionChanged += (_, _) => Describe();
        Describe();
        var panel = new StackPanel { Spacing = 12, MinWidth = 300, MaxWidth = 440, Children = { chooser, details } };
        try
        {
            if (await Dialog("Отключить соединение?", panel, "Отключить") != ContentDialogResult.Primary ||
                chooser.SelectedIndex < 0) return;
            var target = targets[chooser.SelectedIndex];
            if (vm.Sessions.Snapshot.Any(s => s.Request.Serial == target.Serial))
            {
                Notify("Сначала остановите сеансы выбранного подключения.", InfoBarSeverity.Warning);
                return;
            }
            await Run("Отключение Wi-Fi", async ct =>
            {
                try { await Task.Run(() => client.Disconnect(target, ct), ct); }
                finally { await Refresh(lifetime.Token); }
                Notify("Соединение ADB отключено. Сопряжение сохранено.", InfoBarSeverity.Success);
            });
        }
        catch (Exception ex) { Error(ex); }
    }

    async void OpenConnect(object sender, RoutedEventArgs e)
    {
        if (vm.Client is not { } client || dialogOpen) return;
        using var end = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var tabs = new ComboBox { ItemsSource = new[] { "Подключение", "Сопряжение по коду" }, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        var help = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var found = new ComboBox { PlaceholderText = "Поиск устройств…", HorizontalAlignment = HorizontalAlignment.Stretch };
        var address = new TextBox { Header = "Адрес вручную", PlaceholderText = "192.168.1.24:37821" };
        var pin = new TextBox { Header = "Шесть цифр с телефона", MaxLength = 6, Visibility = Visibility.Collapsed };
        var feedback = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var panel = new StackPanel { Spacing = 12, MinWidth = 300, Children = { tabs, help, found, address, pin, feedback } };
        var dialog = new ContentDialog { Title = "Подключение по Wi-Fi", Content = panel, XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme, CloseButtonText = "Отмена" };
        WirelessService[] services = [];
        bool busy = false;
        string? serial = null;
        void ShowServices()
        {
            var kind = tabs.SelectedIndex == 0 ? "connect" : "pairing";
            var filtered = services.Where(s => s.Kind == kind).ToArray();
            var previous = found.SelectedItem as WirelessService;
            var typed = address.Text;
            found.ItemsSource = filtered;
            found.PlaceholderText = filtered.Length == 0 ? "mDNS не обнаружил адреса" : "Выберите адрес";
            if (previous != null && filtered.Contains(previous) && typed == previous.Endpoint) found.SelectedItem = previous;
            else if (filtered.Length == 1 && address.Text.Length == 0) found.SelectedIndex = 0;
        }
        void SetMode()
        {
            bool pair = tabs.SelectedIndex == 1;
            dialog.PrimaryButtonText = pair ? "Сопрячь" : "Подключить";
            help.Text = pair ? "На телефоне откройте «Беспроводная отладка → Сопряжение с помощью кода». Оставьте окно с кодом открытым." :
                "Подключите ПК и телефон к одной сети. Используйте адрес с главного экрана беспроводной отладки, без кода.";
            address.Header = pair ? "Адрес сопряжения" : "Адрес подключения";
            pin.Visibility = ShowIf(pair);
            address.Text = pin.Text = feedback.Text = "";
            ShowServices();
        }
        found.SelectionChanged += (_, _) => { if (found.SelectedItem is WirelessService s) address.Text = s.Endpoint; };
        tabs.SelectionChanged += (_, _) => SetMode();
        SetMode();
        async Task Discover()
        {
            while (!end.IsCancellationRequested)
            {
                try
                {
                    if (!busy && !found.IsDropDownOpen)
                    {
                        var next = await Task.Run(() => client.Services(end.Token), end.Token);
                        if (!busy && !services.SequenceEqual(next)) { services = next; ShowServices(); }
                    }
                }
                catch (OperationCanceledException) { return; }
                catch (Exception) { found.PlaceholderText = "mDNS недоступен. Введите адрес вручную."; }
                try { await Task.Delay(3000, end.Token); } catch (OperationCanceledException) { return; }
            }
        }
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            args.Cancel = true;
            if (busy) return;
            var endpoint = address.Text.Trim();
            bool pairing = tabs.SelectedIndex == 1;
            var service = (found.SelectedItem as WirelessService);
            if (service?.Endpoint != endpoint) service = new("", pairing ? "pairing" : "connect", endpoint);
            busy = true;
            dialog.IsPrimaryButtonEnabled = tabs.IsEnabled = found.IsEnabled = address.IsEnabled = pin.IsEnabled = false;
            feedback.Text = pairing ? "Выполняется сопряжение…" : "Подключение…";
            var code = pin.Text;
            pin.Text = "";
            try
            {
                serial = pairing ? await Task.Run(() => client.Pair(service, code, end.Token)) :
                    await Task.Run(() => client.Connect(service, end.Token));
                if (end.IsCancellationRequested) return;
                if (serial != null) dialog.Hide();
                else
                {
                    tabs.SelectedIndex = 0;
                    feedback.Text = "Сопряжение завершено. Укажите адрес подключения с главного экрана беспроводной отладки.";
                }
            }
            catch (Exception ex) { feedback.Text = ex.Message; }
            finally { busy = false; dialog.IsPrimaryButtonEnabled = tabs.IsEnabled = found.IsEnabled = address.IsEnabled = pin.IsEnabled = true; }
        };
        dialogOpen = true;
        var discovery = Discover();
        try { await dialog.ShowAsync(); }
        catch (Exception ex) { Error(ex); }
        finally { end.Cancel(); dialogOpen = false; await discovery; }
        if (serial != null) await Run("Обновление", ct => Refresh(ct, serial));
    }

    void DrawSessions()
    {
        var sessions = vm.Sessions.Snapshot;
        SessionsPanel.Visibility = ShowIf(vm.Active != null || sessions.Length > 0);
        SessionRows.Children.Clear();
        if (sessions.Length == 0) SessionRows.Children.Add(new TextBlock { Text = "Нет активных трансляций", Opacity = .68 });
        foreach (var session in sessions)
        {
            var request = session.Request;
            var row = new Grid { ColumnSpacing = 8, Padding = new Thickness(2, 6, 2, 6) };
            row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            var sound = session.Arguments.Contains("--no-audio") ? "без звука" : "звук";
            var display = session.Arguments.FirstOrDefault(ProfilesLogic.IsDisplay)?.Split('=')[1];
            var description = string.Join("  ·  ", new[] { request.Serial, request.Profile.Name, display, sound }.Where(x => x != null));
            row.Children.Add(new StackPanel
            {
                Children ={
                new TextBlock{Text=request.Label,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold,TextTrimming=TextTrimming.CharacterEllipsis},
                new TextBlock{Text=description,FontSize=12,Opacity=.72,TextWrapping=TextWrapping.Wrap}
            }
            });
            var show = new Button { Content = "Окно" };
            var stop = new Button { Content = "Стоп" };
            Grid.SetColumn(show, 1); Grid.SetColumn(stop, 2);
            show.Click += (_, _) => { try { if (!session.Show()) Notify("Окно ещё не готово или недоступно."); } catch (Exception ex) { Error(ex); } };
            stop.Click += async (_, _) => { try { stop.IsEnabled = false; await StopSession(session); } catch (Exception ex) { Error(ex); } finally { stop.IsEnabled = true; } };
            row.Children.Add(show); row.Children.Add(stop);
            SessionRows.Children.Add(row);
        }
    }
    async Task<bool> StopSession(Session session)
    {
        if (await session.Close(false)) return true;
        if (await Dialog("Окно не отвечает", "Принудительная остановка может повредить незавершённую запись видео.", "Завершить принудительно") != ContentDialogResult.Primary) return false;
        return await session.Close(true);
    }
    async Task Start(string? package, bool virtualDisplay, bool options)
    {
        try
        {
            string serial = vm.Serial;
            var profile = vm.Profiles.Active();
            bool? audio = null;
            bool? keepActive = null;
            string? display = null;
            if (options)
            {
                var defaultSize = profile.ExtraFlags.FirstOrDefault(ProfilesLogic.IsDisplay)?.Split('=')[1] ?? "Авто";
                var size = new ComboBox
                {
                    Header = "Разрешение",
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    IsEditable = true,
                    ItemsSource = new[] { "Из профиля · " + defaultSize }.Concat(ProfilesLogic.Sizes).ToArray(),
                    SelectedIndex = 0
                };
                var dpi = new TextBox { Header = "DPI", PlaceholderText = "Авто" };
                bool sound = !profile.ExtraFlags.Contains("--no-audio") && !vm.Sessions.Snapshot.Any(s => s.Request.Serial == serial);
                var check = new CheckBox { Content = "Передавать звук", IsChecked = sound };
                var awake = new CheckBox
                {
                    Content = "Не давать экрану засыпать",
                    IsChecked = profile.ExtraFlags.Contains("--keep-active"),
                    IsEnabled = vm.Client!.Tools.Supports("--keep-active") || profile.ExtraFlags.Contains("--keep-active")
                };
                var panel = new StackPanel { Spacing = 12, MinWidth = 300 };
                panel.Children.Add(new TextBlock { Text = serial + "   ·   " + profile.Name, TextWrapping = TextWrapping.Wrap });
                if (virtualDisplay) { panel.Children.Add(size); panel.Children.Add(dpi); }
                panel.Children.Add(check);
                panel.Children.Add(awake);
                panel.Children.Add(new TextBlock
                {
                    MaxWidth = 360, TextWrapping = TextWrapping.Wrap, Opacity = .72,
                    Text = awake.IsEnabled ? "Только на время сеанса. Ручная блокировка остаётся доступна." : "Для этой функции обновите scrcpy."
                });
                if (await Dialog(package ?? (virtualDisplay ? "Новый виртуальный дисплей" : "Основной экран"), panel, "Запустить") != ContentDialogResult.Primary) return;
                audio = check.IsChecked;
                keepActive = awake.IsChecked;
                if (virtualDisplay)
                {
                    var resolution = size.Text ?? "";
                    if (resolution.StartsWith("Из профиля"))
                        resolution = string.IsNullOrWhiteSpace(dpi.Text) || defaultSize == "Авто" ? "" : defaultSize.Split('/')[0];
                    display = ProfilesLogic.Display(resolution, dpi.Text);
                }
            }
            var request = new LaunchRequest(serial, profile, display, package, audio, keepActive);
            var client = vm.Client!;
            await Run("Запуск scrcpy", async ct =>
            {
                await Task.Run(() => vm.Sessions.Start(client, request, ct), ct);
                Nav.SelectedItem = Nav.MenuItems[0];
            });
        }
        catch (Exception ex) { Error(ex); }
    }
    async void Mirror(object sender, RoutedEventArgs e) => await Start(null, false, false);
    async void MirrorOptions(object sender, RoutedEventArgs e) => await Start(null, false, true);
    async void Virtual(object sender, RoutedEventArgs e) => await Start(null, true, true);
    async void LaunchApp(object sender, RoutedEventArgs e)
    {
        if (AppList.SelectedItem is AndroidApp app && StartApp.IsEnabled) await Start(app.Package, true, true);
        else Notify("Выберите приложение из списка.");
    }
    void AppDouble(object sender, DoubleTappedRoutedEventArgs e) => LaunchApp(sender, e);
    void AppKey(object sender, KeyRoutedEventArgs e) { if (e.Key == VirtualKey.Enter) LaunchApp(sender, e); }
    void FilterApps(object sender, TextChangedEventArgs e) => Filter();
    void Filter()
    {
        if (AppList == null) return;
        var data = vm.Apps.GetValueOrDefault(vm.Selected ?? "") ?? [];
        string text = Search.Text.Trim();
        AppList.ItemsSource = data.Where(x => x.Name.Contains(text, StringComparison.CurrentCultureIgnoreCase) ||
            x.Package.Contains(text, StringComparison.OrdinalIgnoreCase)).ToArray();
        AppHint.Text = !ShowApps.IsEnabled ? "Подключите устройство и проверьте версию scrcpy." :
            AppList.Items.Count > 0 ? "" : data.Length == 0 ? "Загрузите список приложений" : "Ничего не найдено";
    }
    void ReloadApps(object sender, RoutedEventArgs e) => LoadApps(true);
    async void LoadApps(bool force)
    {
        Filter();
        if (!ShowApps.IsEnabled || vm.Selected is not { } serial || (!force && vm.Apps.ContainsKey(serial))) return;
        var client = vm.Client!;
        await Run("Приложения · " + serial, async ct =>
        {
            AppHint.Text = "Загрузка приложений…";
            try
            {
                var apps = await Task.Run(() => client.Apps(serial, ct), ct);
                if (client == vm.Client && vm.Devices.Any(d => d.Ready && d.Serial == serial)) vm.Apps[serial] = apps;
            }
            finally { Filter(); }
        });
    }
}
