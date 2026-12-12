#Requires -Version 5.1

function ConvertTo-WindowsArgument {
    param([AllowEmptyString()][string]$Value)

    # ProcessStartInfo on .NET Framework takes a Windows command line.
    $escaped = $Value -replace '(\\*)"', '$1$1\"' -replace '(\\+)$', '$1$1'
    return '"' + $escaped + '"'
}

function Invoke-AndroidTool {
    param(
        [string]$FilePath,
        [string[]]$Arguments,
        [int]$TimeoutSeconds = 8,
        [string]$InputLine,
        [switch]$Interactive
    )

    $startInfo = New-Object System.Diagnostics.ProcessStartInfo
    $startInfo.FileName = $FilePath
    $startInfo.Arguments = ($Arguments | ForEach-Object { ConvertTo-WindowsArgument $_ }) -join ' '
    $startInfo.UseShellExecute = $false
    if ($FilePath -eq $script:ScrcpyExe) {
        $startInfo.EnvironmentVariables['ADB'] = $script:AdbExe
    }
    if (-not $Interactive) {
        $startInfo.CreateNoWindow = $true
        $startInfo.RedirectStandardOutput = $true
        $startInfo.RedirectStandardError = $true
        $startInfo.StandardOutputEncoding = [System.Text.Encoding]::UTF8
        $startInfo.StandardErrorEncoding = [System.Text.Encoding]::UTF8
    }
    $startInfo.RedirectStandardInput = $PSBoundParameters.ContainsKey('InputLine')

    $process = New-Object System.Diagnostics.Process
    $process.StartInfo = $startInfo
    try {
        [void]$process.Start()
        if ($Interactive) {
            $process.WaitForExit()
            return [pscustomobject]@{ ExitCode = $process.ExitCode; Output = ''; ErrorOutput = ''; TimedOut = $false }
        }

        $output = $process.StandardOutput.ReadToEndAsync()
        $errorOutput = $process.StandardError.ReadToEndAsync()
        if ($startInfo.RedirectStandardInput) {
            try {
                $inputBytes = [System.Text.Encoding]::ASCII.GetBytes($InputLine + [Environment]::NewLine)
                $process.StandardInput.BaseStream.Write($inputBytes, 0, $inputBytes.Length)
                $process.StandardInput.BaseStream.Close()
            } catch [System.IO.IOException] {
                # ADB can exit before reading stdin. Report its diagnostic below.
            }
        }

        $timedOut = -not $process.WaitForExit($TimeoutSeconds * 1000)
        if ($timedOut) {
            try { $process.Kill() } catch [System.InvalidOperationException] {}
            if (-not $process.WaitForExit(1000)) {
                return [pscustomobject]@{ ExitCode = -1; Output = ''; ErrorOutput = ''; TimedOut = $true }
            }
        }

        # A daemon can inherit the pipe handles. Bound pipe draining as well.
        $drained = [System.Threading.Tasks.Task]::WaitAll(
            [System.Threading.Tasks.Task[]]@($output, $errorOutput), 1000
        )
        return [pscustomobject]@{
            ExitCode = $process.ExitCode
            Output = if ($output.IsCompleted) { $output.Result } else { '' }
            ErrorOutput = if ($errorOutput.IsCompleted) { $errorOutput.Result } else { '' }
            TimedOut = $timedOut -or -not $drained
        }
    } finally {
        $process.Dispose()
    }
}

function Write-ToolResult {
    param($Result)

    foreach ($line in @($Result.Output, $Result.ErrorOutput)) {
        if ($line) { Write-Host $line.TrimEnd() }
    }
    if ($Result.TimedOut) { Write-Host 'Истекло время ожидания команды.' -ForegroundColor Yellow }
    if ($Result.ExitCode -ne 0 -and -not $Result.ErrorOutput -and -not $Result.TimedOut) {
        Write-Host "Код завершения команды: $($Result.ExitCode)" -ForegroundColor Yellow
    }
}

function Read-MenuNumber {
    param([string]$Prompt, [int]$Maximum)

    $number = 0
    if ([int]::TryParse((Read-Host $Prompt), [ref]$number) -and $number -ge 0 -and $number -le $Maximum) {
        return $number
    }
    return -1
}

function ConvertFrom-AdbDevices {
    param([string]$Output)

    foreach ($line in ($Output -split '\r?\n')) {
        if ($line -match '^\s*(?<serial>\S+)[ \t]+(?<state>device|offline|unauthorized|authorizing|connecting|recovery|sideload|bootloader|rescue|no permissions)(?:[ \t]+(?<details>.*))?$') {
            $model = ''
            $details = $Matches.details
            $serial = $Matches.serial
            $state = $Matches.state
            if ($details -match '(?:^|\s)model:(?<model>\S+)') {
                $model = $Matches.model.Replace('_', ' ')
            }
            [pscustomobject]@{ Serial = $serial; State = $state; Model = $model }
        }
    }
}

function Get-Devices {
    $result = Invoke-AndroidTool $script:AdbExe @('devices', '-l')
    if ($result.ExitCode -ne 0 -or $result.TimedOut) {
        Write-ToolResult $result
        return
    }
    ConvertFrom-AdbDevices $result.Output
}

function Update-SelectedDevice {
    param([object[]]$Devices)

    $ready = @($Devices | Where-Object State -eq 'device')
    if ($script:SelectedSerial -and $script:SelectedSerial -notin $ready.Serial) {
        $script:SelectedSerial = ''
    }
    if (-not $script:SelectedSerial -and $ready.Count -eq 1) {
        $script:SelectedSerial = $ready[0].Serial
    }
}

function Show-DeviceList {
    param([object[]]$Devices)

    if ($Devices.Count -eq 0) {
        Write-Host 'ADB пока не видит подключённых устройств.'
        return
    }

    for ($i = 0; $i -lt $Devices.Count; $i++) {
        $item = $Devices[$i]
        $marker = if ($item.Serial -eq $script:SelectedSerial) { '*' } else { ' ' }
        Write-Host ('{0} {1,2}. {2}  [{3}]  {4}' -f $marker, ($i + 1), $item.Serial, $item.State, $item.Model)
    }
}

function Select-ReadyDevice {
    param([object[]]$Devices)

    Show-DeviceList $Devices
    if ($Devices.Count -eq 0) { return }

    $choice = Read-MenuNumber 'Номер устройства или 0 для возврата' $Devices.Count
    if ($choice -eq 0) { return }
    if ($choice -lt 0) {
        Write-Host 'Введите номер из списка.'
        return
    }

    $device = $Devices[$choice - 1]
    switch ($device.State) {
        'device' { $script:SelectedSerial = $device.Serial }
        'unauthorized' { Write-Host 'Разблокируйте телефон и подтвердите отладку. Для Wi-Fi при необходимости выполните сопряжение по коду.' }
        'offline' { Write-Host 'Переподключите устройство. Для Wi-Fi проверьте текущий адрес подключения в настройках телефона.' }
        default { Write-Host "Устройство пока недоступно для scrcpy. Статус: $($device.State)." }
    }
}

function Get-EndpointAddress {
    param([string]$Endpoint)

    if ($Endpoint -match '^(?<address>\d{1,3}(?:\.\d{1,3}){3}|\[[0-9a-f:.%a-z0-9_-]+\]):(?<port>\d{1,5})$') {
        $address = $Matches.address.TrimStart('[').TrimEnd(']')
        $port = [int]$Matches.port
        if ($port -lt 1 -or $port -gt 65535) { return }
        $parsed = $null
        if ([System.Net.IPAddress]::TryParse(($address -split '%', 2)[0], [ref]$parsed)) {
            return $address
        }
    }
}

function ConvertFrom-AdbMdns {
    param([string]$Output)

    foreach ($line in ($Output -split '\r?\n')) {
        if ($line -match '^\s*(?<instance>\S+)\s+_adb-tls-(?<kind>connect|pairing)\._tcp(?:\.local)?\.?\s+(?<endpoint>\S+)') {
            $service = [pscustomobject]@{ Instance = $Matches.instance; Kind = $Matches.kind; Endpoint = $Matches.endpoint }
            if (Get-EndpointAddress $service.Endpoint) { $service }
        }
    }
}

function Get-WirelessServices {
    $result = Invoke-AndroidTool $script:AdbExe @('mdns', 'services')
    if ($result.ExitCode -ne 0 -or $result.TimedOut) {
        Write-ToolResult $result
        return
    }

    ConvertFrom-AdbMdns $result.Output | Sort-Object Kind, Endpoint, Instance -Unique
}

function Select-WirelessService {
    param([string]$Kind)

    while ($true) {
        $services = @(Get-WirelessServices | Where-Object Kind -eq $Kind)
        $purpose = if ($Kind -eq 'pairing') { 'сопряжения' } else { 'подключения' }
        Write-Host ""
        Write-Host "Адреса для $($purpose):"
        if ($services.Count -eq 0) { Write-Host '  mDNS пока ничего не обнаружил.' }
        for ($i = 0; $i -lt $services.Count; $i++) {
            Write-Host ('  {0}. {1}  ({2})' -f ($i + 1), $services[$i].Endpoint, $services[$i].Instance)
        }

        $answer = (Read-Host 'Номер, IP:порт вручную, Enter для обновления или 0 для возврата').Trim()
        if (-not $answer) { continue }
        if ($answer -eq '0') { return }
        $index = 0
        if ([int]::TryParse($answer, [ref]$index) -and $index -ge 1 -and $index -le $services.Count) {
            return $services[$index - 1]
        }
        if (Get-EndpointAddress $answer) {
            return [pscustomobject]@{ Instance = ''; Kind = $Kind; Endpoint = $answer }
        }
        Write-Host 'Введите номер из списка или адрес в формате IP:порт.'
    }
}

function Find-ConnectedService {
    param([object[]]$Devices, $Service)

    $serviceSerial = if ($Service.Instance) { "$($Service.Instance)._adb-tls-connect._tcp" } else { '' }
    foreach ($device in $Devices) {
        if ($device.State -eq 'device' -and
            ($device.Serial -eq $Service.Endpoint -or $device.Serial.TrimEnd('.') -eq $serviceSerial)) {
            return $device
        }
    }
}

function Connect-WirelessService {
    param($Service)

    $result = Invoke-AndroidTool $script:AdbExe @('connect', $Service.Endpoint)
    Write-ToolResult $result
    $devices = @(Get-Devices)
    $connected = Find-ConnectedService $devices $Service
    if ($connected) {
        $script:SelectedSerial = $connected.Serial
        return $true
    }
    Update-SelectedDevice $devices
    Write-Host 'Если телефон ещё не авторизован, выполните сопряжение по коду. Для подключения нужен адрес с главного экрана беспроводной отладки.'
    return $false
}

function Connect-AndroidWireless {
    Write-Host 'На телефоне откройте «Для разработчиков → Беспроводная отладка». ПК и телефон должны быть в одной сети.'
    $service = Select-WirelessService 'connect'
    if ($service) { [void](Connect-WirelessService $service) }
}

function Connect-AfterPairing {
    param($PairingService, [string]$Guid)

    $address = Get-EndpointAddress $PairingService.Endpoint
    $matchingServices = @(Get-WirelessServices | Where-Object {
        $_.Kind -eq 'connect' -and (Get-EndpointAddress $_.Endpoint) -eq $address
    })
    $devices = @(Get-Devices)
    foreach ($service in $matchingServices) {
        $connected = Find-ConnectedService $devices $service
        if ($connected) {
            $script:SelectedSerial = $connected.Serial
            Write-Host 'Телефон подключён.'
            return
        }
    }
    $readyAtAddress = @($devices | Where-Object {
        $_.State -eq 'device' -and (
            (Get-EndpointAddress $_.Serial) -eq $address -or
            ($Guid -and $_.Serial.TrimEnd('.') -eq "$Guid._adb-tls-connect._tcp")
        )
    })
    if ($readyAtAddress.Count -eq 1) {
        $script:SelectedSerial = $readyAtAddress[0].Serial
        Write-Host 'Телефон подключён.'
        return
    }
    if ($matchingServices.Count -eq 1 -and (Connect-WirelessService $matchingServices[0])) { return }

    Write-Host 'Сопряжение завершено. Проверьте список устройств или выберите адрес подключения.'
    Write-Host 'Для ручного ввода возьмите IP:порт с главного экрана беспроводной отладки, где нет шестизначного кода.'
    $service = Select-WirelessService 'connect'
    if ($service) { [void](Connect-WirelessService $service) }
    Update-SelectedDevice @(Get-Devices)
}

function Invoke-WirelessPairing {
    Write-Host 'На телефоне откройте «Беспроводная отладка → Сопряжение с помощью кода» и оставьте окно с кодом открытым.'
    $service = Select-WirelessService 'pairing'
    if (-not $service) { return }

    do {
        $code = (Read-Host 'Шестизначный код сопряжения или Enter для возврата').Trim()
        if (-not $code) { return }
    } until ($code -match '^[0-9]{6}$')

    $result = Invoke-AndroidTool $script:AdbExe @('pair', $service.Endpoint) -TimeoutSeconds 20 -InputLine $code
    Write-ToolResult $result
    if ($result.ExitCode -eq 0 -and -not $result.TimedOut -and $result.Output -match 'Successfully paired') {
        $deviceGuid = if ($result.Output -match '\[guid=(?<id>[^\]\s]+)\]') { $Matches.id } else { '' }
        Connect-AfterPairing $service $deviceGuid
    } else {
        Write-Host 'Если код истёк, заново откройте окно сопряжения на телефоне и повторите попытку.'
    }
}

$script:QualityPresets = @(
    [pscustomobject]@{ Key = 'original'; Name = 'Исходный'; Flags = @('--video-codec=h265', '--video-bit-rate=16M') }
    [pscustomobject]@{ Key = 'wifi'; Name = 'Для Wi-Fi'; Flags = @('--video-codec=h264', '--video-bit-rate=8M', '--max-size=1080', '--max-fps=60') }
    [pscustomobject]@{ Key = 'light'; Name = 'Лёгкий'; Flags = @('--video-codec=h264', '--video-bit-rate=4M', '--max-size=720', '--max-fps=30') }
)

function Get-ExtraFlagError {
    param([string]$Flag)

    if ($Flag -notmatch '^--(?<option>[a-z][a-z0-9-]*)(?:=[^\r\n]*)?\z' -or $Flag.Contains([char]0)) {
        return 'Введите длинный флаг scrcpy. Значение укажите после знака =.'
    }
    $option = $Matches.option
    if ($option -ceq 'new-display' -and $Flag -match '^--new-display=(?:[1-9][0-9]{0,4}x[1-9][0-9]{0,4}(?:/[1-9][0-9]{0,4})?|/[1-9][0-9]{0,4})$') {
        return
    }

    # getopt_long can accept unique prefixes. Reserve those too.
    $reserved = @(
        'serial', 'select-usb', 'select-tcpip', 'tcpip', 'display-id', 'new-display',
        'start-app', 'otg', 'list-apps', 'list-displays', 'list-encoders', 'list-cameras',
        'list-camera-sizes', 'list-camera-fps', 'help', 'version', 'kill-adb-on-close',
        'video-source', 'pause-on-exit'
    )
    foreach ($name in $reserved) {
        if ($name.StartsWith($option, [StringComparison]::Ordinal)) {
            return 'Этот флаг управляется лаунчером. Размер и DPI можно задать через --new-display=720x1280/240.'
        }
    }
}

function Get-Profiles {
    foreach ($preset in $script:QualityPresets) {
        [pscustomobject]@{ Name = $preset.Name; Preset = $preset.Key; ExtraFlags = @(); BuiltIn = $true }
    }
    $script:CustomProfiles
}

function Get-ActiveProfile {
    Get-Profiles | Where-Object Name -eq $script:ActiveProfile | Select-Object -First 1
}

function Initialize-Profiles {
    $script:CustomProfiles = @()
    $script:ActiveProfile = $script:QualityPresets[0].Name
    $script:ProfileWritable = $true
    if (-not [System.IO.File]::Exists($script:ProfilePath)) { return }

    try {
        $json = [System.IO.File]::ReadAllText($script:ProfilePath, [System.Text.Encoding]::UTF8)
        $data = ConvertFrom-Json -InputObject $json -ErrorAction Stop
        if ($data.Version -ne 1 -or $data.Profiles -isnot [array] -or $data.ActiveProfile -isnot [string]) {
            throw 'Некорректный формат файла профилей.'
        }
        $names = @($script:QualityPresets.Name)
        $profiles = @(foreach ($profile in $data.Profiles) {
            if ($profile.Name -isnot [string] -or -not $profile.Name.Trim() -or
                $profile.Name -in $names -or $profile.Preset -notin $script:QualityPresets.Key -or
                $profile.ExtraFlags -isnot [array]) {
                throw 'Некорректный профиль.'
            }
            foreach ($flag in $profile.ExtraFlags) {
                if ($flag -isnot [string] -or (Get-ExtraFlagError $flag)) {
                    throw "Некорректный флаг в профиле «$($profile.Name)»."
                }
            }
            $names += $profile.Name
            [pscustomobject]@{ Name = $profile.Name; Preset = $profile.Preset; ExtraFlags = $profile.ExtraFlags; BuiltIn = $false }
        })
        $script:CustomProfiles = $profiles
        if ($data.ActiveProfile -in $names) { $script:ActiveProfile = $data.ActiveProfile }
    } catch {
        $script:ProfileWritable = $false
        Write-Host "Не удалось загрузить профили из $($script:ProfilePath). Изменения будут действовать только до выхода." -ForegroundColor Yellow
        Write-Host $_.Exception.Message
    }
}

function Save-Profiles {
    if (-not $script:ProfileWritable) { return }

    $directory = [System.IO.Path]::GetDirectoryName($script:ProfilePath)
    $tempPath = Join-Path $directory ([guid]::NewGuid().ToString('N') + '.tmp')
    $backupPath = $tempPath + '.bak'
    try {
        [void][System.IO.Directory]::CreateDirectory($directory)
        $data = [ordered]@{
            Version = 1
            ActiveProfile = $script:ActiveProfile
            Profiles = @($script:CustomProfiles | Select-Object Name, Preset, ExtraFlags)
        }
        $json = ConvertTo-Json -InputObject $data -Depth 5
        [System.IO.File]::WriteAllText($tempPath, $json, (New-Object System.Text.UTF8Encoding($false)))
        if ([System.IO.File]::Exists($script:ProfilePath)) {
            [System.IO.File]::Replace($tempPath, $script:ProfilePath, $backupPath)
        } else {
            [System.IO.File]::Move($tempPath, $script:ProfilePath)
        }
    } catch {
        Write-Host "Не удалось сохранить профили: $($_.Exception.Message)" -ForegroundColor Yellow
    } finally {
        foreach ($path in @($tempPath, $backupPath)) {
            if ([System.IO.File]::Exists($path)) { Remove-Item -LiteralPath $path -ErrorAction SilentlyContinue }
        }
    }
}

function Read-ExtraFlags {
    Write-Host 'Вводите по одному флагу на строку, например --no-audio или --window-title=Мой телефон.'
    Write-Host 'Размер виртуального дисплея по умолчанию можно задать через --new-display=720x1280/240. Пустая строка завершает ввод.'
    $displayFlag = ''
    while ($true) {
        $flag = (Read-Host 'Флаг').Trim()
        if (-not $flag) { return }
        $errorMessage = Get-ExtraFlagError $flag
        if ($errorMessage) {
            Write-Host $errorMessage -ForegroundColor Yellow
            continue
        }
        if ($flag.StartsWith('--new-display=')) {
            if ($displayFlag) {
                Write-Host 'Размер виртуального экрана уже задан.' -ForegroundColor Yellow
                continue
            }
            $displayFlag = $flag
        }
        $flag
    }
}

function Read-Profile {
    param($Existing)

    $oldName = if ($Existing) { $Existing.Name } else { '' }
    $prompt = if ($Existing) { "Имя профиля [$($Existing.Name)]" } else { 'Имя нового профиля или Enter для возврата' }
    $name = (Read-Host $prompt).Trim()
    if (-not $name) { $name = $oldName }
    if (-not $name) { return }
    if ($name -match '[\p{Cc}]' -or ($name -ne $oldName -and $name -in @(Get-Profiles).Name)) {
        Write-Host 'Это имя занято или содержит недопустимые символы.'
        return
    }

    for ($i = 0; $i -lt $script:QualityPresets.Count; $i++) {
        $base = $script:QualityPresets[$i]
        $marker = if ($Existing -and $Existing.Preset -eq $base.Key) { '*' } else { ' ' }
        Write-Host ('{0} {1}. {2}  {3}' -f $marker, ($i + 1), $base.Name, ($base.Flags -join ' '))
    }
    $prompt = if ($Existing) { 'Номер базового пресета или 0, чтобы сохранить прежний' } else { 'Номер базового пресета или 0 для возврата' }
    $number = Read-MenuNumber $prompt $script:QualityPresets.Count
    if ($number -lt 0) {
        Write-Host 'Введите номер из списка.'
        return
    }
    if ($number -eq 0 -and -not $Existing) { return }
    $preset = if ($number -eq 0) { $Existing.Preset } else { $script:QualityPresets[$number - 1].Key }

    $flags = @()
    if ($Existing) {
        Write-Host ('Текущие флаги: ' + ($Existing.ExtraFlags -join ', '))
        $flags = @($Existing.ExtraFlags)
    }
    if (-not $Existing -or (Read-Host 'Введите 1, чтобы заменить флаги, или Enter, чтобы сохранить') -eq '1') {
        $flags = @(Read-ExtraFlags)
    }
    return [pscustomobject]@{ Name = $name; Preset = $preset; ExtraFlags = $flags; BuiltIn = $false }
}

function Select-ProfileToChange {
    if ($script:CustomProfiles.Count -eq 0) {
        Write-Host 'Пользовательских профилей пока нет.'
        return
    }
    for ($i = 0; $i -lt $script:CustomProfiles.Count; $i++) {
        Write-Host ('{0}. {1}' -f ($i + 1), $script:CustomProfiles[$i].Name)
    }
    $choice = Read-MenuNumber 'Номер профиля или 0 для возврата' $script:CustomProfiles.Count
    if ($choice -gt 0) { return $script:CustomProfiles[$choice - 1] }
    if ($choice -lt 0) { Write-Host 'Введите номер из списка.' }
}

function Show-ProfileMenu {
    while ($true) {
        Write-Host ""
        Write-Host "Профили. Выбран «$($script:ActiveProfile)»."
        $profiles = @(Get-Profiles)
        for ($i = 0; $i -lt $profiles.Count; $i++) {
            $profile = $profiles[$i]
            $base = $script:QualityPresets | Where-Object Key -eq $profile.Preset
            $marker = if ($profile.Name -eq $script:ActiveProfile) { '*' } else { ' ' }
            $flags = @($base.Flags) + @($profile.ExtraFlags)
            Write-Host ('{0} {1,2}. {2}  {3}' -f $marker, ($i + 1), $profile.Name, ($flags -join ' '))
        }
        $action = Read-Host 'Номер — выбрать, N — создать, E — изменить, D — удалить, 0 — назад'
        switch ($action) {
            '0' { return }
            'N' {
                $newProfile = Read-Profile
                if ($newProfile) {
                    $script:CustomProfiles += $newProfile
                    $script:ActiveProfile = $newProfile.Name
                    Save-Profiles
                }
            }
            'E' {
                $oldProfile = Select-ProfileToChange
                if (-not $oldProfile) { continue }
                $editedProfile = Read-Profile $oldProfile
                if (-not $editedProfile) { continue }
                $index = [array]::IndexOf($script:CustomProfiles, $oldProfile)
                $script:CustomProfiles[$index] = $editedProfile
                if ($script:ActiveProfile -eq $oldProfile.Name) { $script:ActiveProfile = $editedProfile.Name }
                Save-Profiles
            }
            'D' {
                $oldProfile = Select-ProfileToChange
                if (-not $oldProfile -or (Read-Host "Удалить «$($oldProfile.Name)»? Введите 1 для удаления") -ne '1') { continue }
                $script:CustomProfiles = @($script:CustomProfiles | Where-Object Name -ne $oldProfile.Name)
                if ($script:ActiveProfile -eq $oldProfile.Name) { $script:ActiveProfile = $script:QualityPresets[0].Name }
                Save-Profiles
            }
            default {
                $number = 0
                if ([int]::TryParse($action, [ref]$number) -and $number -ge 1 -and $number -le $profiles.Count) {
                    $script:ActiveProfile = $profiles[$number - 1].Name
                    Save-Profiles
                    return
                }
                Write-Host 'Введите номер или команду из меню.'
            }
        }
    }
}

function ConvertFrom-ScrcpyAppList {
    param([string]$Output)

    $outputWithoutColor = $Output -replace '\x1b\[[0-?]*[ -/]*[@-~]', ''
    $inList = $false
    $pendingName = ''
    $packagePattern = '[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*'
    foreach ($line in ($outputWithoutColor -split '\r?\n')) {
        if ($line -match '^(?:\[server\]\s+)?(?:INFO:\s*)?List of apps:\s*$') {
            $inList = $true
            $pendingName = ''
            continue
        }
        if (-not $inList) { continue }

        # scrcpy 4.1 pads the app label to 30 characters or prints the package on the next line.
        if ($line -match ('^ [*-] (?<name>.{30}) (?<package>' + $packagePattern + ')\s*$')) {
            [pscustomobject]@{ Name = $Matches.name.Trim(); Package = $Matches.package }
            $pendingName = ''
        } elseif ($line -match '^ [*-] (?<name>.+)$') {
            $pendingName = $Matches.name.Trim()
        } elseif ($pendingName -and $line -match ('^\s{34}(?<package>' + $packagePattern + ')\s*$')) {
            [pscustomobject]@{ Name = $pendingName; Package = $Matches.package }
            $pendingName = ''
        } else {
            $pendingName = ''
        }
    }
}

function Read-VirtualDisplayFlag {
    $presets = @('720x1280', '1080x1920', '1280x720', '1920x1080')

    Write-Host ""
    Write-Host 'Разрешение виртуального дисплея'
    for ($i = 0; $i -lt $presets.Count; $i++) {
        Write-Host ('  {0}. {1}' -f ($i + 1), $presets[$i])
    }
    Write-Host 'Enter — размер из профиля или авто, 0 — назад.'

    while ($true) {
        $answer = (Read-Host 'Номер пресета или своё разрешение, например 1600x960').Trim()
        if (-not $answer) { return '--new-display' }
        if ($answer -eq '0') { return }

        $number = 0
        if ([int]::TryParse($answer, [ref]$number) -and $number -ge 1 -and $number -le $presets.Count) {
            return "--new-display=$($presets[$number - 1])"
        }

        $resolution = $answer -replace '\s*[xх×]\s*', 'x' -replace '\s*/\s*', '/'
        $flag = "--new-display=$resolution"
        if (-not (Get-ExtraFlagError $flag)) { return $flag }

        Write-Host 'Введите номер пресета или ширину и высоту через x. DPI можно добавить через /.' -ForegroundColor Yellow
    }
}

function Get-LaunchArguments {
    param($Profile, [string]$Serial, [string]$Package, [string]$VirtualDisplayFlag)

    $preset = $script:QualityPresets | Where-Object Key -eq $Profile.Preset
    $arguments = @("--serial=$Serial", '--pause-on-exit=false') + $preset.Flags
    $profileDisplayFlag = '--new-display'
    foreach ($flag in $Profile.ExtraFlags) {
        if ($flag.StartsWith('--new-display=')) {
            $profileDisplayFlag = $flag
        } else {
            $arguments += $flag
        }
    }
    if ($VirtualDisplayFlag -eq '--new-display' -or ($Package -and -not $VirtualDisplayFlag)) {
        $VirtualDisplayFlag = $profileDisplayFlag
    }
    if ($VirtualDisplayFlag) { $arguments += $VirtualDisplayFlag }
    if ($Package) { $arguments += "--start-app=$Package" }
    return $arguments
}

function Start-ScrcpySession {
    param([string]$Serial, [string]$Package, [string]$VirtualDisplayFlag)

    $devices = @(Get-Devices)
    if (-not ($devices | Where-Object { $_.Serial -eq $Serial -and $_.State -eq 'device' })) {
        Write-Host 'Выбранное устройство отключилось. Проверьте подключение и повторите запуск.' -ForegroundColor Yellow
        Update-SelectedDevice $devices
        return
    }

    $profile = Get-ActiveProfile
    Write-Host "Запуск scrcpy. Профиль «$($profile.Name)»."
    $arguments = @(Get-LaunchArguments $profile $Serial $Package $VirtualDisplayFlag)
    $result = Invoke-AndroidTool $script:ScrcpyExe $arguments -Interactive
    if ($result.ExitCode -ne 0) { Write-ToolResult $result }
}

function Read-AndroidApp {
    param([string]$Serial)

    $result = Invoke-AndroidTool $script:ScrcpyExe @("--serial=$Serial", '--pause-on-exit=false', '--list-apps') -TimeoutSeconds 30
    if ($result.ExitCode -ne 0 -or $result.TimedOut) {
        Write-ToolResult $result
        return
    }
    $output = $result.Output + [Environment]::NewLine + $result.ErrorOutput
    $apps = @(ConvertFrom-ScrcpyAppList $output | Sort-Object Name, Package)
    if ($apps.Count -eq 0) {
        Write-Host 'В выводе scrcpy не удалось найти приложения для запуска.'
        Write-ToolResult $result
        return
    }

    $query = ''
    $filtered = $apps
    $page = 0
    $pageSize = 12
    while ($true) {
        $pageCount = [Math]::Max(1, [int][Math]::Ceiling($filtered.Count / $pageSize))
        Write-Host ""
        Write-Host "Приложения: $($filtered.Count)  |  Страница $($page + 1)/$pageCount  |  Поиск: $query"
        $offset = $page * $pageSize
        $rows = @(for ($i = $offset; $i -lt [Math]::Min($offset + $pageSize, $filtered.Count); $i++) {
            [pscustomobject]@{
                '№' = $i + 1
                'Название' = $filtered[$i].Name
                'Имя пакета' = $filtered[$i].Package
            }
        })
        if ($rows.Count -gt 0) {
            $rows | Format-Table -AutoSize -Wrap | Out-Host
        } else {
            Write-Host 'По этому запросу ничего не найдено.'
        }

        $answer = (Read-Host 'Номер — запустить, / — поиск, N/P — страницы, 0 — назад').Trim()
        switch ($answer) {
            '0' { return }
            '/' {
                $query = (Read-Host 'Название или пакет. Пустая строка сбрасывает поиск').Trim()
                $filtered = @($apps | Where-Object {
                    $_.Name.IndexOf($query, [StringComparison]::CurrentCultureIgnoreCase) -ge 0 -or
                    $_.Package.IndexOf($query, [StringComparison]::OrdinalIgnoreCase) -ge 0
                })
                $page = 0
            }
            'N' { if ($page + 1 -lt $pageCount) { $page++ } }
            'P' { if ($page -gt 0) { $page-- } }
            default {
                $number = 0
                if ([int]::TryParse($answer, [ref]$number) -and $number -ge 1 -and $number -le $filtered.Count) {
                    return $filtered[$number - 1].Package
                }
                Write-Host 'Введите номер или команду из меню.'
            }
        }
    }
}

function Get-LaunchDevice {
    if ($script:SelectedSerial) { return $script:SelectedSerial }

    $devices = @(Get-Devices)
    Update-SelectedDevice $devices
    if (-not $script:SelectedSerial) {
        Select-ReadyDevice $devices
    }
    if (-not $script:SelectedSerial) {
        Write-Host 'Подключите и выберите телефон.'
        return
    }
    return $script:SelectedSerial
}

function Read-FileTransferPath {
    param([string]$Prompt)

    $path = (Read-Host $Prompt).Trim()
    if ($path.Length -ge 2 -and $path.StartsWith('"') -and $path.EndsWith('"')) {
        return $path.Substring(1, $path.Length - 2)
    }
    return $path
}

function ConvertTo-AndroidShellArgument {
    param([string]$Value)

    return "'" + $Value.Replace("'", "'\''") + "'"
}

function Send-AndroidFile {
    param([string]$Serial)

    $localPath = Read-FileTransferPath 'Путь к файлу на ПК или Enter для возврата'
    if (-not $localPath) { return }
    $source = Get-Item -LiteralPath $localPath -Force -ErrorAction SilentlyContinue
    if ($source -isnot [System.IO.FileInfo]) {
        Write-Host 'Файл на ПК не найден.' -ForegroundColor Yellow
        return
    }

    $directory = Read-FileTransferPath 'Папка на телефоне (Enter — /sdcard/Download)'
    if (-not $directory) { $directory = '/sdcard/Download' }
    if (-not $directory.StartsWith('/') -or $directory.Contains([char]0)) {
        Write-Host 'Укажите полный путь к папке на телефоне, начиная с /.' -ForegroundColor Yellow
        return
    }

    $directory = $directory.TrimEnd('/') + '/'
    $destination = $directory + $source.Name
    $tempDirectory = $directory + '.android-link-' + [guid]::NewGuid().ToString('N')
    $tempPath = "$tempDirectory/$($source.Name)"
    $shell = @('-s', $Serial, 'shell', '-T')
    $quotedDirectory = ConvertTo-AndroidShellArgument $directory
    $quotedDestination = ConvertTo-AndroidShellArgument $destination
    $quotedTempDirectory = ConvertTo-AndroidShellArgument $tempDirectory
    $quotedTempPath = ConvertTo-AndroidShellArgument $tempPath

    $prepare = "test -d $quotedDirectory"
    if ($directory -ceq '/sdcard/Download/') { $prepare = "mkdir -p $quotedDirectory" }
    $result = Invoke-AndroidTool $script:AdbExe ($shell + "$prepare && test ! -e $quotedDestination && test ! -L $quotedDestination && mkdir $quotedTempDirectory")
    if ($result.ExitCode -ne 0 -or $result.TimedOut) {
        Write-Host 'Проверьте, доступна ли папка на телефоне и свободно ли имя файла.' -ForegroundColor Yellow
        Write-ToolResult $result
        return
    }

    try {
        $result = Invoke-AndroidTool $script:AdbExe @('-s', $Serial, 'push', $source.FullName, $tempPath) -Interactive
        if ($result.ExitCode -ne 0) {
            Write-ToolResult $result
            return
        }

        # mv -n can succeed without moving the file if its name is already taken.
        $result = Invoke-AndroidTool $script:AdbExe ($shell + "mv -n $quotedTempPath $quotedDirectory && test ! -e $quotedTempPath")
        if ($result.ExitCode -ne 0 -or $result.TimedOut) {
            Write-Host 'Не удалось сохранить файл на телефоне. Проверьте, свободно ли имя файла.' -ForegroundColor Yellow
            Write-ToolResult $result
            return
        }
        Write-Host "Файл отправлен: $destination"
    } finally {
        $cleanup = Invoke-AndroidTool $script:AdbExe ($shell + "rm -f $quotedTempPath && rmdir $quotedTempDirectory")
        if ($cleanup.ExitCode -ne 0 -or $cleanup.TimedOut) {
            Write-Host "Не удалось убрать временную папку на телефоне: $tempDirectory" -ForegroundColor Yellow
        }
    }
}

function Receive-AndroidFile {
    param([string]$Serial)

    $remotePath = Read-FileTransferPath 'Имя файла в Download или полный путь на телефоне (Enter — назад)'
    if (-not $remotePath) { return }
    if (-not $remotePath.StartsWith('/')) { $remotePath = "/sdcard/Download/$remotePath" }
    $name = $remotePath.Substring($remotePath.LastIndexOf('/') + 1)
    if (-not $name -or $remotePath.Contains([char]0) -or $name.EndsWith('.') -or $name.EndsWith(' ') -or
        $name.IndexOfAny([System.IO.Path]::GetInvalidFileNameChars()) -ge 0 -or
        $name -match '^(?:CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³]|CONIN\$|CONOUT\$) *(?:\.|$)') {
        Write-Host 'Имя файла нельзя использовать в Windows.' -ForegroundColor Yellow
        return
    }

    $quotedPath = ConvertTo-AndroidShellArgument $remotePath
    $result = Invoke-AndroidTool $script:AdbExe @('-s', $Serial, 'shell', '-T', "test -f $quotedPath")
    if ($result.ExitCode -ne 0 -or $result.TimedOut) {
        Write-Host 'Не удалось открыть файл на телефоне. Проверьте путь и подключение.' -ForegroundColor Yellow
        Write-ToolResult $result
        return
    }

    $defaultDirectory = Join-Path ([Environment]::GetFolderPath('UserProfile')) 'Downloads'
    $directory = Read-FileTransferPath "Папка на ПК (Enter — $defaultDirectory)"
    if (-not $directory) { $directory = $defaultDirectory }
    $folder = Get-Item -LiteralPath $directory -Force -ErrorAction SilentlyContinue
    if ($folder -isnot [System.IO.DirectoryInfo]) {
        Write-Host 'Папка на ПК не найдена. Укажите путь к существующей папке.' -ForegroundColor Yellow
        return
    }
    $destination = Join-Path $folder.FullName $name
    if (Test-Path -LiteralPath $destination) {
        Write-Host "Имя уже занято: $destination" -ForegroundColor Yellow
        return
    }

    $tempPath = Join-Path $folder.FullName ('.android-link-' + [guid]::NewGuid().ToString('N') + '.part')
    # An existing destination file prevents adb pull from copying a directory here.
    [System.IO.File]::Open($tempPath, [System.IO.FileMode]::CreateNew).Dispose()
    try {
        $result = Invoke-AndroidTool $script:AdbExe @('-s', $Serial, 'pull', $remotePath, $tempPath) -Interactive
        if ($result.ExitCode -ne 0) {
            Write-ToolResult $result
            return
        }
        [System.IO.File]::Move($tempPath, $destination)
        Write-Host "Файл сохранён: $destination"
    } finally {
        [System.IO.File]::Delete($tempPath)
    }
}

function Show-FileTransferMenu {
    param([string]$Serial)

    while ($true) {
        Write-Host ''
        Write-Host "Передача файлов | Устройство: $Serial"
        Write-Host '1. Отправить файл на телефон'
        Write-Host '2. Скачать файл с телефона'
        Write-Host '0. Назад'
        switch (Read-MenuNumber 'Выбор' 2) {
            0 { return }
            1 { Send-AndroidFile $Serial }
            2 { Receive-AndroidFile $Serial }
            default { Write-Host 'Выберите пункт меню от 0 до 2.' }
        }
    }
}

function Save-ConnectivitySnapshot {
    param([string]$Serial, [string]$Path)

    $timestamp = [DateTimeOffset]::Now.ToString('o')
    $result = Invoke-AndroidTool $script:AdbExe @('-s', $Serial, 'shell', 'dumpsys', '-t', '5', 'connectivity')
    $lines = @("$timestamp | ADB: $Serial", "Exit code: $($result.ExitCode) | Timeout: $($result.TimedOut)", '', $result.Output, $result.ErrorOutput)
    Set-Content -LiteralPath $Path -Value $lines -Encoding UTF8
    if ($result.ExitCode -ne 0 -or $result.TimedOut -or -not $result.Output.Trim()) {
        Write-Host 'Не удалось получить полный снимок состояния сети.' -ForegroundColor Yellow
    }
}

function Start-NetworkDiagnostics {
    param([string]$Serial)

    $devices = @(Get-Devices)
    if (-not ($devices | Where-Object { $_.Serial -eq $Serial -and $_.State -eq 'device' })) {
        Write-Host 'Выбранное устройство отключилось. Проверьте подключение и повторите попытку.' -ForegroundColor Yellow
        Update-SelectedDevice $devices
        return
    }

    $base = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'AndroidLink\diagnostics'
    $name = Get-Date -Format 'yyyy-MM-dd_HH-mm-ss-fff'
    $directory = Join-Path $base "$name-$PID"
    [void][System.IO.Directory]::CreateDirectory($directory)
    Write-Host "Папка диагностики: $directory"

    Save-ConnectivitySnapshot $Serial (Join-Path $directory 'connectivity-before.txt')
    $logPath = Join-Path $directory 'logcat.txt'
    $errorPath = Join-Path $directory 'logcat-errors.txt'
    $arguments = @('-s', $Serial, 'logcat', '-b', 'all', '-v', 'threadtime', '-T', '1')
    $commandLine = ($arguments | ForEach-Object { ConvertTo-WindowsArgument $_ }) -join ' '
    $capture = Start-Process -FilePath $script:AdbExe -ArgumentList $commandLine -WindowStyle Hidden -PassThru `
        -RedirectStandardOutput $logPath -RedirectStandardError $errorPath
    try {
        if ($capture.WaitForExit(500)) {
            Write-Host 'logcat завершился до начала проверки. Проверьте logcat-errors.txt.' -ForegroundColor Yellow
            Get-Content -LiteralPath $errorPath -Encoding UTF8 | Out-Host
            return
        }

        Write-Host 'Запись идёт. На телефоне откройте «Обновление ПО» и повторите попытку загрузки.'
        [void](Read-Host 'Когда появится ошибка или станет ясно, что загрузка зависла, нажмите Enter')
        if ($capture.HasExited) {
            Write-Host 'Запись logcat прервалась. Проверьте logcat-errors.txt. Собранные строки сохранены.' -ForegroundColor Yellow
        }
    } finally {
        if (-not $capture.HasExited) { Stop-Process -InputObject $capture -ErrorAction SilentlyContinue }
        [void]$capture.WaitForExit(2000)
        $capture.Dispose()
    }

    Save-ConnectivitySnapshot $Serial (Join-Path $directory 'connectivity-after.txt')
    if ((Get-Item -LiteralPath $logPath).Length -eq 0) {
        Write-Host 'logcat не вернул ни одной строки. Снимки состояния сети сохранены.' -ForegroundColor Yellow
        return
    }

    $pattern = 'fota|wssyncmldm|omadm|UnknownHostException|SSLHandshakeException|SSLPeerUnverifiedException|SocketTimeoutException|ConnectException|EAI_(AGAIN|NONAME)|ERR_(NAME_NOT_RESOLVED|CONNECTION_[A-Z_]+|SSL_[A-Z_]+|TIMED_OUT)'
    $logMatches = @(Select-String -LiteralPath $logPath -Encoding UTF8 -Pattern $pattern | Select-Object -Last 12)
    if ($logMatches.Count -gt 0) {
        Write-Host 'Последние строки об обновлении или возможных сетевых ошибках:'
        $logMatches | ForEach-Object { Write-Host ('{0}: {1}' -f $_.LineNumber, $_.Line) }
    } else {
        Write-Host 'По ключевым словам совпадений нет. Журнал и снимки состояния сети сохранены.'
    }
}

function Start-AndroidLink {
    $script:AdbExe = (Get-Command adb.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1).Source
    $script:ScrcpyExe = (Get-Command scrcpy.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1).Source
    if (-not $script:AdbExe -or -not $script:ScrcpyExe) {
        Write-Host 'Не удалось найти adb.exe или scrcpy.exe в PATH. Установите scrcpy и откройте лаунчер снова.' -ForegroundColor Red
        return 1
    }

    $script:SelectedSerial = ''
    $script:ProfilePath = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'AndroidLink\profiles.json'
    Initialize-Profiles

    Write-Host 'Android Link / scrcpy'
    $devices = @(Get-Devices)
    Update-SelectedDevice $devices
    if (-not $script:SelectedSerial -and @($devices | Where-Object State -eq 'device').Count -gt 1) {
        Select-ReadyDevice $devices
    } else {
        Show-DeviceList $devices
    }

    while ($true) {
        $deviceLabel = if ($script:SelectedSerial) { $script:SelectedSerial } else { 'не выбрано' }
        Write-Host ""
        Write-Host "Устройство: $deviceLabel  |  Профиль: $($script:ActiveProfile)"
        Write-Host '1. Транслировать основной экран'
        Write-Host '2. Запустить приложение отдельно'
        Write-Host '3. Выбрать устройство / обновить список'
        Write-Host '4. Найти и подключить по Wi-Fi'
        Write-Host '5. Сопряжение по коду'
        Write-Host '6. Профили трансляции'
        Write-Host '7. Создать виртуальный дисплей'
        Write-Host '8. Диагностика загрузки обновления по Wi-Fi'
        Write-Host '9. Передача файлов'
        Write-Host '0. Выход'
        try {
            switch (Read-MenuNumber 'Выбор' 9) {
                0 { return 0 }
                1 {
                    $serial = Get-LaunchDevice
                    if ($serial) { Start-ScrcpySession $serial }
                }
                2 {
                    $serial = Get-LaunchDevice
                    if ($serial) {
                        $package = Read-AndroidApp $serial
                        if ($package) {
                            $displayFlag = Read-VirtualDisplayFlag
                            if ($displayFlag) { Start-ScrcpySession $serial -Package $package -VirtualDisplayFlag $displayFlag }
                        }
                    }
                }
                3 {
                    $devices = @(Get-Devices)
                    Update-SelectedDevice $devices
                    Select-ReadyDevice $devices
                }
                4 { Connect-AndroidWireless }
                5 { Invoke-WirelessPairing }
                6 { Show-ProfileMenu }
                7 {
                    $serial = Get-LaunchDevice
                    if ($serial) {
                        $displayFlag = Read-VirtualDisplayFlag
                        if ($displayFlag) { Start-ScrcpySession $serial -VirtualDisplayFlag $displayFlag }
                    }
                }
                8 {
                    $serial = Get-LaunchDevice
                    if ($serial) { Start-NetworkDiagnostics $serial }
                }
                9 {
                    $serial = Get-LaunchDevice
                    if ($serial) { Show-FileTransferMenu $serial }
                }
                default { Write-Host 'Выберите пункт меню от 0 до 9.' }
            }
        } catch {
            Write-Host $_.Exception.Message -ForegroundColor Red
        }
    }
}

if ($MyInvocation.InvocationName -ne '.') {
    $ErrorActionPreference = 'Stop'
    exit (Start-AndroidLink)
}
