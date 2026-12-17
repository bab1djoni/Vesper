[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string] $MsiPath,

    [Parameter(Mandatory = $true)]
    [string] $PublishDirectory,

    [string] $Version = '',

    [string] $ExtractDirectory = '',

    [switch] $KeepExtract
)

$ErrorActionPreference = 'Stop'

$expectedUpgradeCode = '{9B4EEF48-5A3E-4050-A495-D6E989EF47F8}'

function Resolve-AbsolutePath {
    param([string] $Path)

    if ([System.IO.Path]::IsPathRooted($Path)) {
        return [System.IO.Path]::GetFullPath($Path)
    }
    $base = (Get-Location).ProviderPath
    return [System.IO.Path]::GetFullPath((Join-Path $base $Path))
}

function Get-MsiRows {
    param(
        $Database,
        [string] $Query
    )

    $view = $Database.OpenView($Query)
    if ($null -eq $view) {
        throw "MSI query failed: $Query"
    }
    [void]$view.Execute()
    $rows = @()
    try {
        while ($true) {
            $record = $view.Fetch()
            if ($null -eq $record) {
                break
            }
            $values = @()
            for ($i = 1; $i -le 32; $i++) {
                try {
                    $values += [string]$record.StringData($i)
                }
                catch {
                    break
                }
            }
            $rows += ,$values
        }
    }
    finally {
        [void]$view.Close()
    }
    return ,$rows
}

function Assert-Condition {
    param(
        [bool] $Condition,
        [string] $Message
    )
    if (-not $Condition) {
        throw $Message
    }
}

function Assert-Equal {
    param(
        [string] $Name,
        [string] $Actual,
        [string] $Expected
    )
    if ($Actual -ne $Expected) {
        throw "$Name mismatch: expected '$Expected', got '$Actual'"
    }
}

function Assert-ControlEvent {
    param(
        [object[]] $Events,
        [string] $Dialog,
        [string] $Control,
        [string] $Event,
        [string] $Value,
        [string] $Condition = ''
    )

    $matched = @($Events | Where-Object {
        $_.Length -ge 6 -and
        $_[0] -eq $Dialog -and
        $_[1] -eq $Control -and
        $_[2] -eq $Event -and
        $_[3] -eq $Value -and
        ($Condition -eq '' -or $_[4] -eq $Condition)
    })
    if ($matched.Count -eq 0) {
        $suffix = ''
        if ($Condition -ne '') {
            $suffix = " when $Condition"
        }
        throw "ControlEvent $Dialog.$Control $Event $Value$suffix is missing."
    }
}

$MsiPath = Resolve-AbsolutePath $MsiPath
Assert-Condition (Test-Path -LiteralPath $MsiPath -PathType Leaf) "MSI was not found: $MsiPath"

$publishDir = Resolve-AbsolutePath $PublishDirectory
Assert-Condition (Test-Path -LiteralPath $publishDir -PathType Container) "Publish directory was not found: $publishDir"

$vesperExe = Join-Path $publishDir 'Vesper.exe'
Assert-Condition (Test-Path -LiteralPath $vesperExe -PathType Leaf) "Vesper.exe is missing from publish directory: $publishDir"

if ([string]::IsNullOrWhiteSpace($Version)) {
    $fileVersion = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($vesperExe).FileVersion
    if ($fileVersion -notmatch '^(\d+)\.(\d+)\.(\d+)(\.\d+)?$') {
        throw "Cannot read version from Vesper.exe FileVersion '$fileVersion'. Pass -Version."
    }
    $expectedVersion = "$($Matches[1]).$($Matches[2]).$($Matches[3])"
}
else {
    if ($Version -notmatch '^\d+\.\d+\.\d+$') {
        throw "Version must have three numeric parts: $Version"
    }
    $expectedVersion = $Version
}

if ([string]::IsNullOrWhiteSpace($ExtractDirectory)) {
    $extract = Join-Path ([System.IO.Path]::GetTempPath()) ('vesper-msi-verify-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $extract -Force | Out-Null
}
else {
    $extract = Resolve-AbsolutePath $ExtractDirectory
    if (Test-Path -LiteralPath $extract) {
        $existing = @(Get-ChildItem -LiteralPath $extract -Force -ErrorAction SilentlyContinue)
        if ($existing.Count -gt 0) {
            throw "Extract directory must be empty or absent: $extract"
        }
    }
    else {
        New-Item -ItemType Directory -Path $extract -Force | Out-Null
    }
}

$adminLog = Join-Path ([System.IO.Path]::GetTempPath()) ('vesper-admin-' + [Guid]::NewGuid().ToString('N') + '.log')

try {
    $uninstallKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall'
    $uninstallBefore = @(Get-ChildItem -Path $uninstallKey -ErrorAction SilentlyContinue | Select-Object -ExpandProperty PSChildName)
    $startMenuShortcut = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\Vesper.lnk'
    $realInstallDir = Join-Path $env:LOCALAPPDATA 'Programs\Vesper'
    $shortcutExisted = Test-Path -LiteralPath $startMenuShortcut
    $installDirExisted = Test-Path -LiteralPath $realInstallDir

    $arguments = @(
        '/a', "`"$MsiPath`"",
        '/qn',
        "TARGETDIR=`"$extract`"",
        '/l*v', "`"$adminLog`""
    )
    $process = Start-Process -FilePath 'msiexec.exe' -ArgumentList $arguments -Wait -PassThru
    if ($process.ExitCode -ne 0) {
        $tail = ''
        if (Test-Path -LiteralPath $adminLog) {
            $tail = (Get-Content -LiteralPath $adminLog -Tail 25) -join [Environment]::NewLine
        }
        throw "msiexec /a failed with exit code $($process.ExitCode). Log tail:`n$tail"
    }

    $uninstallAfter = @(Get-ChildItem -Path $uninstallKey -ErrorAction SilentlyContinue | Select-Object -ExpandProperty PSChildName)
    $newUninstall = @(Compare-Object -ReferenceObject $uninstallBefore -DifferenceObject $uninstallAfter |
        Where-Object { $_.SideIndicator -eq '=>' } |
        Select-Object -ExpandProperty InputObject)
    Assert-Condition ($newUninstall.Count -eq 0) "Admin image registered uninstall entries: $($newUninstall -join ', ')"
    Assert-Condition ($shortcutExisted -or -not (Test-Path -LiteralPath $startMenuShortcut)) "Admin image created a real Start Menu shortcut: $startMenuShortcut"
    Assert-Condition ($installDirExisted -or -not (Test-Path -LiteralPath $realInstallDir)) "Admin image created a real install directory: $realInstallDir"

    $vesperMatches = @(Get-ChildItem -LiteralPath $extract -Recurse -Filter 'Vesper.exe' -File)
    Assert-Condition ($vesperMatches.Count -eq 1) "Expected one extracted Vesper.exe in admin image, found $($vesperMatches.Count)"
    $installRoot = $vesperMatches[0].DirectoryName

    $publishFiles = @(Get-ChildItem -LiteralPath $publishDir -Recurse -File)
    $extractedFiles = @(Get-ChildItem -LiteralPath $installRoot -Recurse -File)
    $publishMap = @{}
    foreach ($file in $publishFiles) {
        $publishMap[$file.FullName.Substring($publishDir.Length + 1)] = $file
    }
    $extractedMap = @{}
    foreach ($file in $extractedFiles) {
        $extractedMap[$file.FullName.Substring($installRoot.Length + 1)] = $file
    }

    $missing = @()
    $extra = @()
    $changed = @()
    foreach ($relative in $publishMap.Keys) {
        if (-not $extractedMap.ContainsKey($relative)) {
            $missing += $relative
            continue
        }
        $sourceHash = (Get-FileHash -LiteralPath $publishMap[$relative].FullName -Algorithm SHA256).Hash
        $imageHash = (Get-FileHash -LiteralPath $extractedMap[$relative].FullName -Algorithm SHA256).Hash
        if ($sourceHash -ne $imageHash) {
            $changed += $relative
        }
    }
    foreach ($relative in $extractedMap.Keys) {
        if (-not $publishMap.ContainsKey($relative)) {
            $extra += $relative
        }
    }
    Assert-Condition ($missing.Count -eq 0) "Admin image is missing files: $($missing -join ', ')"
    Assert-Condition ($changed.Count -eq 0) "Admin image files differ from publish output: $($changed -join ', ')"
    Assert-Condition ($extra.Count -eq 0) "Admin image contains unexpected files: $($extra -join ', ')"

    $installer = New-Object -ComObject WindowsInstaller.Installer
    $database = $installer.OpenDatabase($MsiPath, 0)
    Assert-Condition ($null -ne $database) "Cannot open MSI database: $MsiPath"

    $properties = @{}
    foreach ($row in (Get-MsiRows $database 'SELECT * FROM Property')) {
        if ($row.Length -ge 2 -and $row[0]) {
            $properties[$row[0]] = $row[1]
        }
    }
    Assert-Equal 'ProductName' $properties['ProductName'] 'Vesper'
    Assert-Equal 'Manufacturer' $properties['Manufacturer'] 'Vesper'
    Assert-Equal 'ProductVersion' $properties['ProductVersion'] $expectedVersion
    Assert-Equal 'ProductLanguage' $properties['ProductLanguage'] '1049'
    Assert-Equal 'ARPPRODUCTICON' $properties['ARPPRODUCTICON'] 'Vesper.ico'
    Assert-Equal 'UpgradeCode' $properties['UpgradeCode'] $expectedUpgradeCode
    Assert-Condition (-not $properties.ContainsKey('ALLUSERS')) 'Per-user package must not set ALLUSERS.'
    Assert-Condition ($properties.ContainsKey('ProductCode') -and $properties['ProductCode'] -ne $expectedUpgradeCode) 'ProductCode is missing or equals UpgradeCode.'

    $summary = $installer.SummaryInformation($MsiPath, 0)
    Assert-Equal 'MSI platform/language template' ([string]$summary.Property(7)) 'x64;1049'
    Assert-Equal 'MSI codepage' ([string]$summary.Property(1)) '1251'

    $templateLicenseDialogs = @('LicenseAgreementDlg', 'WelcomeEulaDlg', 'AdvancedWelcomeEulaDlg')
    $dialogIds = @()
    foreach ($row in (Get-MsiRows $database 'SELECT * FROM Dialog')) {
        if ($row.Length -ge 1) {
            $dialogIds += $row[0]
        }
    }
    foreach ($templateDialog in $templateLicenseDialogs) {
        Assert-Condition ($dialogIds -notcontains $templateDialog) "Template license dialog $templateDialog is still present in the Dialog table."
    }

    $controlTexts = @{}
    foreach ($row in (Get-MsiRows $database 'SELECT * FROM Control')) {
        if ($row.Length -lt 10) {
            continue
        }
        $dialogId = $row[0]
        $controlId = $row[1]
        Assert-Condition ($templateLicenseDialogs -notcontains $dialogId) "Control table still contains template license dialog $dialogId.$controlId."
        foreach ($value in $row) {
            Assert-Condition ($value -notmatch '(?i)lorem\s+ipsum') "Control $dialogId.$controlId contains the Lorem ipsum placeholder text."
        }
        $controlTexts["$dialogId.$controlId"] = $row[9]
    }

    $requiredLabels = @{
        'WelcomeDlg.Next' = 'Далее'
        'InstallDirDlg.Back' = 'Назад'
        'InstallDirDlg.Next' = 'Далее'
        'InstallDirDlg.ChangeFolder' = 'Изменить'
        'VerifyReadyDlg.Back' = 'Назад'
        'VerifyReadyDlg.Install' = 'Установить'
        'VerifyReadyDlg.Repair' = 'Восстановить'
        'VerifyReadyDlg.Remove' = 'Удалить'
        'VerifyReadyDlg.Update' = 'Обновить'
        'MaintenanceTypeDlg.RepairButton' = 'Восстановить'
        'MaintenanceTypeDlg.RemoveButton' = 'Удалить'
    }
    foreach ($key in $requiredLabels.Keys) {
        Assert-Condition ($controlTexts.ContainsKey($key)) "Control $key is missing."
        $label = $controlTexts[$key] -replace '&', ''
        Assert-Condition ($label.StartsWith($requiredLabels[$key], [StringComparison]::Ordinal)) "Control $key has an unexpected Russian label: '$($controlTexts[$key])'"
    }

    $controlEvents = Get-MsiRows $database 'SELECT * FROM ControlEvent'
    foreach ($row in $controlEvents) {
        if ($row.Length -lt 4) {
            continue
        }
        $dialogId = $row[0]
        $controlId = $row[1]
        $eventName = $row[2]
        $argument = $row[3]
        Assert-Condition ($templateLicenseDialogs -notcontains $dialogId) "ControlEvent for template license dialog $dialogId.$controlId is still present."
        if ($eventName -eq 'NewDialog' -or $eventName -eq 'SpawnDialog') {
            Assert-Condition ($templateLicenseDialogs -notcontains $argument) "ControlEvent $dialogId.$controlId $eventName leads to template license dialog $argument."
        }
    }
    foreach ($row in (Get-MsiRows $database 'SELECT * FROM CheckBox')) {
        if ($row.Length -ge 1) {
            Assert-Condition ($row[0] -ne 'LicenseAccepted') 'Template LicenseAccepted checkbox is still present in the CheckBox table.'
        }
    }

    Assert-ControlEvent $controlEvents 'WelcomeDlg' 'Next' 'NewDialog' 'InstallDirDlg' 'NOT Installed'
    Assert-ControlEvent $controlEvents 'WelcomeDlg' 'Next' 'NewDialog' 'VerifyReadyDlg' 'Installed AND PATCH'
    Assert-ControlEvent $controlEvents 'InstallDirDlg' 'Back' 'NewDialog' 'WelcomeDlg'
    Assert-ControlEvent $controlEvents 'InstallDirDlg' 'Next' 'NewDialog' 'VerifyReadyDlg'
    Assert-ControlEvent $controlEvents 'InstallDirDlg' 'ChangeFolder' 'SpawnDialog' 'BrowseDlg'
    Assert-ControlEvent $controlEvents 'VerifyReadyDlg' 'Back' 'NewDialog' 'InstallDirDlg' 'NOT Installed'
    Assert-ControlEvent $controlEvents 'VerifyReadyDlg' 'Back' 'NewDialog' 'MaintenanceTypeDlg' 'Installed AND NOT PATCH'
    Assert-ControlEvent $controlEvents 'VerifyReadyDlg' 'Back' 'NewDialog' 'WelcomeDlg' 'Installed AND PATCH'
    Assert-ControlEvent $controlEvents 'MaintenanceWelcomeDlg' 'Next' 'NewDialog' 'MaintenanceTypeDlg'
    Assert-ControlEvent $controlEvents 'MaintenanceTypeDlg' 'RepairButton' 'NewDialog' 'VerifyReadyDlg'
    Assert-ControlEvent $controlEvents 'MaintenanceTypeDlg' 'RemoveButton' 'NewDialog' 'VerifyReadyDlg'
    Assert-ControlEvent $controlEvents 'MaintenanceTypeDlg' 'Back' 'NewDialog' 'MaintenanceWelcomeDlg'

    $directories = @{}
    foreach ($row in (Get-MsiRows $database 'SELECT * FROM Directory')) {
        if ($row.Length -ge 3) {
            $directories[$row[0]] = @($row[1], $row[2])
        }
    }
    Assert-Condition ($directories.ContainsKey('LocalAppDataFolder') -and $directories['LocalAppDataFolder'][0] -eq 'TARGETDIR') 'LocalAppDataFolder is not rooted at TARGETDIR.'
    Assert-Condition ($directories.ContainsKey('ProgramsFolder') -and $directories['ProgramsFolder'][0] -eq 'LocalAppDataFolder') 'ProgramsFolder is not under LocalAppDataFolder.'
    Assert-Condition ($directories.ContainsKey('INSTALLFOLDER') -and $directories['INSTALLFOLDER'][0] -eq 'ProgramsFolder' -and $directories['INSTALLFOLDER'][1] -eq 'Vesper') 'INSTALLFOLDER is not LocalAppDataFolder\Programs\Vesper.'

    $shortcutFound = $false
    foreach ($row in (Get-MsiRows $database 'SELECT * FROM Shortcut')) {
        if ($row.Length -ge 12 -and $row[2] -eq 'Vesper') {
            $shortcutFound = $true
            Assert-Equal 'Shortcut directory' $row[1] 'ProgramMenuFolder'
            Assert-Equal 'Shortcut target' $row[4] '[INSTALLFOLDER]Vesper.exe'
            Assert-Equal 'Shortcut icon' $row[8] 'Vesper.ico'
            Assert-Equal 'Shortcut working directory' $row[11] 'INSTALLFOLDER'
            Assert-Condition ($row[3] -eq 'StartMenuShortcut') 'Shortcut component is not StartMenuShortcut.'
        }
    }
    Assert-Condition $shortcutFound 'Start Menu shortcut row was not found in the Shortcut table.'

    $binaryFound = $false
    foreach ($row in (Get-MsiRows $database 'SELECT Name FROM Binary')) {
        if ($row.Length -ge 1 -and $row[0] -eq 'WebView2Bootstrapper') {
            $binaryFound = $true
            break
        }
    }
    Assert-Condition (-not $binaryFound) 'Unexpected WebView2 bootstrapper in MSI.'

    $iconFound = $false
    foreach ($row in (Get-MsiRows $database 'SELECT * FROM Icon')) {
        if ($row.Length -ge 1 -and $row[0] -eq 'Vesper.ico') {
            $iconFound = $true
            break
        }
    }
    Assert-Condition $iconFound 'Vesper.ico icon table row is missing.'

    $upgradeRows = Get-MsiRows $database 'SELECT * FROM Upgrade'
    $upgradeFound = $false
    foreach ($row in $upgradeRows) {
        if ($row.Length -ge 1 -and $row[0].ToUpperInvariant() -eq $expectedUpgradeCode) {
            $upgradeFound = $true
            break
        }
    }
    Assert-Condition $upgradeFound 'Upgrade table does not reference the Vesper UpgradeCode.'

    $fileRows = Get-MsiRows $database 'SELECT * FROM File'
    Assert-Condition ($fileRows.Count -eq $publishFiles.Count) "MSI File table count $($fileRows.Count) differs from publish file count $($publishFiles.Count)."

    $executeSequence = @{}
    foreach ($row in (Get-MsiRows $database 'SELECT * FROM InstallExecuteSequence')) {
        if ($row.Length -ge 3 -and $row[0]) {
            $executeSequence[$row[0]] = @($row[1], [int]$row[2])
        }
    }
    Assert-Condition ($executeSequence.ContainsKey('InstallFiles')) 'InstallFiles is missing from InstallExecuteSequence.'
    Assert-Condition (-not $executeSequence.ContainsKey('InstallWebView2Runtime')) 'Unexpected WebView2 installation action.'

    $msiInfo = Get-Item -LiteralPath $MsiPath
    $msiHash = (Get-FileHash -LiteralPath $MsiPath -Algorithm SHA256).Hash.ToLowerInvariant()
    Write-Host ''
    Write-Host 'MSI verification passed.'
    Write-Host "  MSI: $MsiPath"
    Write-Host ("  Size: {0:N1} MB; SHA256: {1}" -f ($msiInfo.Length / 1MB), $msiHash)
    Write-Host "  Version: $expectedVersion; per-user; x64; ru-RU (1049)"
    Write-Host "  Files: $($publishFiles.Count) in publish, $($fileRows.Count) in MSI, all extracted files match SHA256"
    Write-Host '  Shortcut: ProgramMenuFolder\Vesper -> [INSTALLFOLDER]Vesper.exe'
    Write-Host '  Upgrade: MajorUpgrade with fixed UpgradeCode; user data in %LOCALAPPDATA%\Vesper is outside INSTALLFOLDER'
    Write-Host '  UI: WelcomeDlg -> InstallDirDlg -> VerifyReadyDlg, symmetric Back, no license dialog or Lorem ipsum'
    foreach ($component in @('Microsoft.Web.WebView2.Core.dll', 'Microsoft.Web.WebView2.Wpf.dll', 'WebView2Loader.dll', 'LICENSE-WEBVIEW2.txt', 'NOTICE-WEBVIEW2.txt')) {
        Assert-Condition ($publishFiles.Name -contains $component) "Missing site player component: $component"
    }
    Assert-Condition (-not ($publishFiles | Where-Object { $_.Name -match "WebView2.*\.exe$" })) "Unexpected WebView2 runtime installer."
    Write-Host "  Admin image: $extract"
    Write-Host '  Real profile uninstall entries and Start Menu shortcut were not created.'
}
finally {
    if (Test-Path -LiteralPath $adminLog) {
        Remove-Item -LiteralPath $adminLog -Force -ErrorAction SilentlyContinue
    }
    if (-not $KeepExtract -and (Test-Path -LiteralPath $extract)) {
        Remove-Item -LiteralPath $extract -Recurse -Force -ErrorAction SilentlyContinue
    }
}
