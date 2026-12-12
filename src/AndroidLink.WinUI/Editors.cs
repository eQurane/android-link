using AndroidLink.Core;
using AndroidLink.Infrastructure;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace AndroidLink;

public sealed partial class MainWindow
{
    bool filling;
    void UpdateProfiles()
    {
        filling = true;
        var names = vm.Profiles.All().Select(x => x.Name).ToArray();
        Quality.ItemsSource = names;
        ProfileList.ItemsSource = names;
        ProfileList.SelectedIndex = Quality.SelectedIndex = Array.IndexOf(names, vm.Profiles.Active().Name);
        filling = false;
        FillProfile();
    }
    void Persist(ProfileData data)
    {
        ProfilesLogic.Validate(data);
        vm.Profiles = data;
        UpdateProfiles();
        Render();
        try { vm.Store.Store(data); Notify("Профиль сохранён.", InfoBarSeverity.Success); }
        catch (Exception ex) { Notify($"Изменения действуют только в памяти. {ex.Message}", InfoBarSeverity.Warning); }
    }
    void ChooseProfile(object sender, SelectionChangedEventArgs e)
    {
        if (!filling && Quality.SelectedItem is string name && name != vm.Profiles.ActiveProfile)
        {
            try { Persist(vm.Profiles with { ActiveProfile = name }); } catch (Exception ex) { Error(ex); }
        }
    }
    void ProfileSelected(object sender, SelectionChangedEventArgs e) { if (!filling) FillProfile(); }
    void ApplyProfile(object sender, RoutedEventArgs e)
    {
        if (ProfileList.SelectedIndex >= 0) Quality.SelectedIndex = ProfileList.SelectedIndex;
    }
    void FillProfile()
    {
        if (ProfileList.SelectedIndex < 0) return;
        filling = true;
        var p = vm.Profiles.All().ElementAt(ProfileList.SelectedIndex);
        ProfileName.Text = p.Name;
        Preset.SelectedIndex = Array.FindIndex(ProfilesLogic.BuiltIn, x => ProfilesLogic.Same(x.Preset, p.Preset));
        var size = p.ExtraFlags.FirstOrDefault(ProfilesLogic.IsDisplay)?.Split('=')[1].Split('/');
        SizeBox.Text = size?[0] ?? "";
        DpiBox.Text = size?.ElementAtOrDefault(1) ?? "";
        KeepActive.IsChecked = p.ExtraFlags.Contains("--keep-active");
        Flags.Text = string.Join("\r\n", p.ExtraFlags.Where(x => !ProfilesLogic.IsDisplay(x) && x != "--keep-active"));
        SetEditable(ProfileList.SelectedIndex >= ProfilesLogic.BuiltIn.Length);
        filling = false;
        ShowPreview();
    }
    void SetEditable(bool editable)
    {
        ProfileName.IsEnabled = Preset.IsEnabled = KeepActive.IsEnabled = Flags.IsEnabled = SizeBox.IsEnabled = DpiBox.IsEnabled = SaveProfile.IsEnabled = editable;
        DeleteProfile.IsEnabled = editable && ProfileList.SelectedIndex >= ProfilesLogic.BuiltIn.Length;
        UseProfile.IsEnabled = ProfileList.SelectedIndex >= 0;
    }
    StreamProfile Edited()
    {
        var flags = Flags.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        if (KeepActive.IsChecked == true && !flags.Contains("--keep-active")) flags.Add("--keep-active");
        var display = ProfilesLogic.Display(SizeBox.Text, DpiBox.Text);
        if (display != "--new-display") flags.Add(display);
        return new(ProfileName.Text.Trim(), ProfilesLogic.BuiltIn[Preset.SelectedIndex].Preset, flags.ToArray());
    }
    void EditPreview(object sender, RoutedEventArgs e) { if (!filling && !initializing) ShowPreview(); }
    void ShowPreview()
    {
        try
        {
            var p = Edited();
            Preview.Text = "Параметры виртуального экрана\n" + string.Join(" ", ProfilesLogic.Arguments(new(vm.Selected ?? "DEVICE", p, "--new-display")));
        }
        catch (Exception ex) { Preview.Text = ex.Message; }
    }
    void CopyProfile(object sender, RoutedEventArgs e)
    {
        ProfileList.SelectedIndex = -1;
        SetEditable(true);
        ProfileName.Text += " — копия";
        ProfileName.Focus(FocusState.Programmatic);
        ProfileName.SelectAll();
    }
    void SaveEdit(object sender, RoutedEventArgs e)
    {
        try
        {
            var data = vm.Profiles;
            var profiles = data.Profiles.ToList();
            var p = Edited();
            var index = ProfileList.SelectedIndex - ProfilesLogic.BuiltIn.Length;
            var active = data.ActiveProfile;
            if (index < 0) { profiles.Add(p); active = p.Name; }
            else
            {
                if (ProfilesLogic.Same(active, profiles[index].Name)) active = p.Name;
                profiles[index] = p;
            }
            Persist(new(1, active, profiles.ToArray()));
        }
        catch (Exception ex) { Error(ex); }
    }
    async void DeleteEdit(object sender, RoutedEventArgs e)
    {
        try
        {
            if (ProfileList.SelectedItem is not string name || await Dialog("Удалить профиль?", name, "Удалить") != ContentDialogResult.Primary) return;
            Persist(new(1, ProfilesLogic.Same(vm.Profiles.ActiveProfile, name) ? ProfilesLogic.BuiltIn[0].Name : vm.Profiles.ActiveProfile,
                vm.Profiles.Profiles.Where(p => p.Name != name).ToArray()));
        }
        catch (Exception ex) { Error(ex); }
    }
    void ReadProfiles(object sender, RoutedEventArgs e)
    {
        vm.Profiles = vm.Store.Load();
        UpdateProfiles();
        Render();
        Notify(vm.Store.Warning ?? "Профили загружены.", vm.Store.Warning != null ? InfoBarSeverity.Warning : InfoBarSeverity.Success);
    }
    void Export(object sender, RoutedEventArgs e)
    {
        try { Notify("Сохранено в " + vm.Store.Export(vm.Profiles)); } catch (Exception ex) { Error(ex); }
    }
    void SetTheme()
    {
        Root.RequestedTheme = Theme.SelectedIndex switch { 1 => ElementTheme.Light, 2 => ElementTheme.Dark, _ => ElementTheme.Default };
        vm.Preferences = vm.Preferences with { Theme = Root.RequestedTheme.ToString() };
    }
    void ChangeTheme(object sender, SelectionChangedEventArgs e)
    {
        if (initializing) return;
        SetTheme();
    }
    async Task<string?> PickFolder()
    {
        var picker = new FolderPicker();
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        return (await picker.PickSingleFolderAsync())?.Path;
    }
    async void PickTools(object sender, RoutedEventArgs e)
    {
        try
        {
            if (await PickFolder() is not { } path) return;
            ScrcpyPath.Text = Path.Combine(path, "scrcpy.exe");
            AdbPath.Text = File.Exists(Path.Combine(path, "adb.exe")) ? Path.Combine(path, "adb.exe") : "";
        }
        catch (Exception ex) { Error(ex); }
    }
    async void ApplyTools(object sender, RoutedEventArgs e)
    {
        if (running.Count != 0 || vm.Sessions.Snapshot.Length != 0) { Notify("Сначала завершите текущие операции и сеансы."); return; }
        await Run("Поиск инструментов", async ct =>
        {
            vm.Preferences = vm.Preferences with { Adb = AdbPath.Text.Trim().Trim('"'), Scrcpy = ScrcpyPath.Text.Trim().Trim('"') };
            await Configure(ct);
            vm.Store.SaveSettings(vm.Preferences);
            if (vm.Client?.Tools is { Adb: not null, Scrcpy: not null }) Notify("Инструменты готовы.", InfoBarSeverity.Success);
            else Notify("Проверьте пути к инструментам.", InfoBarSeverity.Warning);
        });
    }
    async void OpenFolder(string path)
    {
        try { Directory.CreateDirectory(path); await Windows.System.Launcher.LaunchFolderPathAsync(path); }
        catch (Exception ex) { Error(ex); }
    }
    void OpenData(object sender, RoutedEventArgs e) => OpenFolder(vm.Store.Root);
    void TransferDirection(object sender, SelectionChangedEventArgs e)
    {
        if (initializing) return;
        var send = Direction.SelectedIndex == 0;
        LocalPath.Header = send ? "Файл на компьютере" : "Папка на компьютере";
        RemotePath.Header = send ? "Папка на телефоне" : "Имя файла в Download или полный путь на телефоне";
        LocalPath.Text = send ? "" : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        RemotePath.Text = send ? Transfers.Downloads : "";
        Transfer.Content = send ? "Отправить" : "Получить";
        TransferResult.Text = "";
    }
    async void PickLocal(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Direction.SelectedIndex == 0)
            {
                var picker = new FileOpenPicker();
                picker.FileTypeFilter.Add("*");
                InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
                if (await picker.PickSingleFileAsync() is { } file) LocalPath.Text = file.Path;
            }
            else if (await PickFolder() is { } folder) LocalPath.Text = folder;
        }
        catch (Exception ex) { Error(ex); }
    }
    async void StartTransfer(object sender, RoutedEventArgs e)
    {
        await Run("Передача файла", async ct =>
        {
            var service = new Transfers(vm.Client!, vm.Serial);
            var local = LocalPath.Text.Trim().Trim('"');
            var remote = RemotePath.Text.Trim();
            var send = Direction.SelectedIndex == 0;
            TransferResult.Text = "";
            var destination = await Task.Run(() => send ? service.Send(local, remote, warning => DispatcherQueue.TryEnqueue(() => Notify(warning, InfoBarSeverity.Warning)), ct) :
                service.Receive(remote, local, ct), ct);
            TransferResult.Text = "Готово · " + destination;
        });
    }
    string HistoryPath => Path.Combine(vm.Store.Root, "diagnostics");
    string? CurrentRun => History.SelectedItem is string folder ? Path.Combine(HistoryPath, folder) : null;
    void OpenLogs(object sender, RoutedEventArgs e) => OpenFolder(CurrentRun ?? HistoryPath);
    void UpdateHistory()
    {
        try
        {
            History.ItemsSource = Directory.Exists(HistoryPath) ? Directory.GetDirectories(HistoryPath).Select(Path.GetFileName).OrderDescending().ToArray() : Array.Empty<string>();
            History.SelectedIndex = History.Items.Count == 0 ? -1 : 0;
        }
        catch (Exception ex) { Error(ex); }
    }
    async void ToggleRecord(object sender, RoutedEventArgs e)
    {
        if (running.TryGetValue("Диагностика", out var operation)) { operation.Source.Cancel(); return; }
        await Run("Диагностика", async ct =>
        {
            var diag = new Diagnostics(vm.Client!, vm.Serial, vm.Store.Root);
            RecordState.Text = "Получение снимка сети…";
            Record.Content = "Остановить";
            try
            {
                RecordState.Text = await Task.Run(() => diag.Capture(() => DispatcherQueue.TryEnqueue(() => RecordState.Text = "Запись идёт. Повторите проблему на телефоне."), ct));
            }
            catch { RecordState.Text = "Запись остановлена."; throw; }
            finally { Record.Content = "Начать запись"; UpdateHistory(); }
        });
    }
    async void ChangeRun(object sender, SelectionChangedEventArgs e)
    {
        if (CurrentRun is not { } path) return;
        Findings.Text = "";
        ChangeLog(sender, e);
        try
        {
            var matches = await Task.Run(() => Diagnostics.Analyze(Path.Combine(path, Diagnostics.Files[0])));
            if (path == CurrentRun) Findings.Text = matches.Length > 0 ? "Возможные сетевые ошибки и события обновления\n" + string.Join("\n", matches) : "По ключевым словам совпадений нет.";
        }
        catch (Exception ex) { Error(ex); }
    }
    async void ChangeLog(object sender, SelectionChangedEventArgs e)
    {
        if (initializing || CurrentRun is not { } path || LogFile.SelectedIndex < 0) return;
        int index = LogFile.SelectedIndex;
        try
        {
            var file = Path.Combine(path, Diagnostics.Files[index]);
            var preview = await Task.Run(() =>
            {
                if (!File.Exists(file)) return "Файл отсутствует.";
                using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                bool tail = input.Length > 64000;
                if (tail) input.Seek(-64000, SeekOrigin.End);
                using var reader = new StreamReader(input);
                return (tail ? "Показан конец файла\n" : "") + reader.ReadToEnd();
            });
            if (path == CurrentRun && index == LogFile.SelectedIndex) LogView.Text = preview;
        }
        catch (Exception ex) { Error(ex); }
    }
}
