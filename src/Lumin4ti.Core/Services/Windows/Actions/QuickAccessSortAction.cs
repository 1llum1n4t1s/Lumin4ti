using System.Runtime.Versioning;
using System.Text.Json;
using Lumin4ti.Core.Interfaces;
using Lumin4ti.Core.Models;

namespace Lumin4ti.Core.Services.Windows.Actions;

/// <summary>
/// エクスプローラーのクイックアクセスにピン留めしたフォルダをパスの昇順に並べ替える。
/// Shell.Application COM は検証済み Explorer の medium token で起動した PowerShell 内だけで操作する。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class QuickAccessSortAction : IMaintenanceAction
{
    private const int MaximumResultCharacters = 1024 * 1024;
    internal static TimeSpan TransactionTimeout { get; } = TimeSpan.FromMinutes(5);
    private const string AssignedLettersPlaceholder = "LUMIN4TI_HKLM_ASSIGNED_LETTERS_PLACEHOLDER";
    private const int MaximumRemovedPaths = 250;
    private static readonly System.Text.RegularExpressions.Regex AssignedLetterNamePattern = new(
        @"^(?:\\DosDevices\\)?([A-Za-z]):$",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private readonly IUnelevatedCommandExecutor _executor;
    private readonly Func<IReadOnlyCollection<char>> _assignedLettersProvider;

    /// <param name="executor">medium token で PowerShell を実行する実行器。</param>
    /// <param name="assignedLettersProvider">
    /// HKLM の MountedDevices と DOS Devices から割り当て済みのドライブ文字を返す。
    /// 省略時は <see cref="Microsoft.Win32.Registry"/> から読む。
    /// </param>
    internal QuickAccessSortAction(
        IUnelevatedCommandExecutor executor,
        Func<IReadOnlyCollection<char>>? assignedLettersProvider = null)
    {
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
        _assignedLettersProvider = assignedLettersProvider ?? ReadAssignedDriveLettersFromRegistry;
    }

    public string Id => "quick-access-sort";

    public string Label => "クイックアクセスのピン留めをソート";

    public string Description =>
        "クイックアクセスにピン留めしたフォルダをパスの昇順に並べ替え、存在しないフォルダのピン留めを外します (実行前にジャンプリストをバックアップします)。";

    public CommandCategory Category => CommandCategory.Organize;

    public bool RequiresReboot => false;

    public bool IsLongRunning => true;

    /// <summary>割り当て済みの HKLM ドライブ文字なしのスクリプト (検査用)。実行時は <see cref="BuildPowerShellScript"/> を使う。</summary>
    internal static string PowerShellScript => BuildPowerShellScript([]);

    /// <summary>
    /// 昇格側が HKLM から読んだ割り当て済みドライブ文字だけ ([A-Z]) をスクリプトへ埋め込む。
    /// 外部プロセスを増やさず、medium 側は HKLM を読まない。
    /// </summary>
    internal static string BuildPowerShellScript(IEnumerable<char> hklmAssignedLetters)
    {
        ArgumentNullException.ThrowIfNull(hklmAssignedLetters);
        var literal = string.Join(
            ",",
            hklmAssignedLetters
                .Select(char.ToUpperInvariant)
                .Where(letter => letter is >= 'A' and <= 'Z')
                .Distinct()
                .Order()
                .Select(letter => $"'{letter}'"));
        return ScriptTemplate.Replace(AssignedLettersPlaceholder, literal, StringComparison.Ordinal);
    }

    private const string ScriptTemplate =
        """
        Set-StrictMode -Version 3.0
        $ErrorActionPreference = 'Stop'
        $quickAccessNamespace = 'shell:::{679f85cb-0220-4080-b29b-5540cc05aab6}'
        $hklmAssignedLetters = @(LUMIN4TI_HKLM_ASSIGNED_LETTERS_PLACEHOLDER)
        $installedDriveLetterSoftware = @()
        $maximumMissingRemovals = 50
        $result = [ordered]@{
            SchemaVersion = 4
            Status = 'error'
            PinnedCount = 0
            PreservedPaths = @()
            RemovedMissingPaths = @()
            SkipReason = $null
            BackupPath = $null
            BackupFailed = $false
            BackupVerified = $false
            MutationStarted = $false
            RecoveryAttempted = $false
            RestoredFromBackup = $false
            VerificationSucceeded = $false
            SuccessCount = 0
            FailedPaths = @()
            UnrecoveredPaths = @()
            Warnings = @()
            Error = $null
        }

        function Test-PinVerb([string]$name) {
            if ($null -eq $name) { return $false }
            return (($name.Contains('クイック アクセス') -and
                $name.Contains('ピン留め') -and -not $name.Contains('外す')) -or
                $name.Contains('Pin to Quick access'))
        }

        function Test-UnpinVerb([string]$name) {
            if ($null -eq $name) { return $false }
            return (($name.Contains('クイック アクセス') -and
                $name.Contains('ピン留め') -and $name.Contains('外す')) -or
                $name.Contains('Unpin from Quick access'))
        }

        function Find-QuickAccessVerb($verbs, [bool]$wantUnpin) {
            foreach ($verb in @($verbs)) {
                $name = [string]$verb.Name
                if (($wantUnpin -and (Test-UnpinVerb $name)) -or
                    (-not $wantUnpin -and (Test-PinVerb $name))) {
                    return $verb
                }
            }
            return $null
        }

        # ピン留め済みの項目は「外す」verb しか持たないため、pin verb の有無では判定できない。
        # 再ピン留めに必要な Shell 名前空間を開けるか (ドライブ削除・アンインストール済みの
        # クラウドドライブ等ではない か) を、変更前にここで判定する。
        function Test-FolderAvailable($shell, [string]$path) {
            try {
                $folder = $shell.NameSpace($path)
                return ($null -ne $folder -and $null -ne $folder.Self)
            }
            catch {
                return $false
            }
        }

        function Test-PathInSet([string]$path, $paths) {
            foreach ($candidate in @($paths)) {
                if ([string]::Equals([string]$candidate, $path, [StringComparison]::OrdinalIgnoreCase)) {
                    return $true
                }
            }
            return $false
        }

        function Get-BaseException($errorRecord) {
            $exception = $errorRecord.Exception
            while ($exception -is [Management.Automation.MethodInvocationException] -and
                $null -ne $exception.InnerException) {
                $exception = $exception.InnerException
            }
            return $exception
        }

        # 存在しないと断定できる場合だけ $true。FileNotFound / DirectoryNotFound 以外の例外
        # (アクセス拒否・パス不正など) は存在を断定できないため $false (残す) とする。
        function Test-EntryNotFound([string]$path) {
            try {
                [void][IO.File]::GetAttributes($path)
                return $false
            }
            catch {
                $base = Get-BaseException $_
                return ($base -is [IO.FileNotFoundException] -or $base -is [IO.DirectoryNotFoundException])
            }
        }

        # 上位に存在するフォルダーが再解析ポイント (OneDrive・ジャンクション等) なら、
        # 配下の不在を断定できないため残す。確認できない例外も残す。
        function Test-AncestorHasReparsePoint([string]$path) {
            $parent = [IO.Path]::GetDirectoryName($path.TrimEnd('\'))
            while (-not [string]::IsNullOrEmpty($parent)) {
                try {
                    $attributes = [IO.File]::GetAttributes($parent)
                    if (($attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { return $true }
                }
                catch {
                    $base = Get-BaseException $_
                    if (-not ($base -is [IO.FileNotFoundException] -or $base -is [IO.DirectoryNotFoundException])) {
                        return $true
                    }
                }
                $parent = [IO.Path]::GetDirectoryName($parent)
            }
            return $false
        }

        # ドライブ文字自体が OS のどこにも割り当てられていないか。
        # MountedDevices と DOS Devices は昇格側が読んだ文字 ($hklmAssignedLetters)、
        # ネットワークドライブは medium 側の HKCU:\Network を見る。
        function Test-DriveLetterUnassigned([string]$letter) {
            if ($letter -notmatch '^[A-Z]$') { return $false }
            if ($hklmAssignedLetters -contains $letter) { return $false }
            return -not (Test-Path -LiteralPath ('HKCU:\Network\' + $letter))
        }

        # ドライブ文字を割り当てる既知アプリ (起動時にだけ文字を割り当てるため、停止中は未割り当てに見える)。
        # 導入済みかはファイルの存在確認だけで判定する (レジストリ書き込み・プロセス起動なし)。
        # 限界: 見ているのはこの一覧だけで、一覧外のソフトが割り当てるドライブ文字は
        # 未割り当てと見なされ、(b) で外れ得る。版フォルダー (Google ドライブ) が無い残骸は未導入扱い。
        $driveLetterSoftware = @(
            @{ Name = 'Google Drive'; Paths = @("$env:ProgramFiles\Google\Drive File Stream\*\GoogleDriveFS.exe") },
            @{ Name = 'VeraCrypt'; Paths = @("$env:ProgramFiles\VeraCrypt\VeraCrypt.exe", "${env:ProgramFiles(x86)}\VeraCrypt\VeraCrypt.exe") },
            @{ Name = 'rclone'; Paths = @(
                "$env:ProgramFiles\rclone\rclone.exe",
                "$env:LOCALAPPDATA\Microsoft\WinGet\Links\rclone.exe",
                "$env:LOCALAPPDATA\Microsoft\WinGet\Packages\Rclone.Rclone_*\*\rclone.exe") },
            @{ Name = 'Cryptomator'; Paths = @("$env:ProgramFiles\Cryptomator\Cryptomator.exe", "$env:LOCALAPPDATA\Programs\Cryptomator\Cryptomator.exe") },
            @{ Name = 'pCloud Drive'; Paths = @("$env:ProgramFiles\pCloud Drive\pCloud.exe", "$env:LOCALAPPDATA\pCloud\pCloud.exe") },
            @{ Name = 'Box Drive'; Paths = @("$env:ProgramFiles\Box\Box\Box.exe") },
            @{ Name = 'ImDisk'; Paths = @("$env:SystemRoot\System32\imdisk.exe") },
            @{ Name = 'WinFsp'; Paths = @("${env:ProgramFiles(x86)}\WinFsp\bin\winfsp-x64.dll", "$env:ProgramFiles\WinFsp\bin\winfsp-x64.dll") },
            @{ Name = 'Dokan'; Paths = @("$env:SystemRoot\System32\drivers\dokan*.sys", "$env:ProgramFiles\Dokan\*\dokan*.dll") }
        )

        function Get-InstalledDriveLetterSoftware {
            $installed = @()
            foreach ($software in $driveLetterSoftware) {
                foreach ($pattern in $software.Paths) {
                    try {
                        if (Test-Path -Path $pattern -PathType Leaf) {
                            $installed += [string]$software.Name
                            break
                        }
                    }
                    catch { }
                }
            }
            return $installed
        }

        # Shell で開けない項目のうち、存在しないと確実に言えるものだけ $true。
        # UNC・::{GUID}・shell:・ライブラリ・準備未完了・ネットワーク・CD・Removable は常に $false。
        function Test-PinnedPathMissing([string]$path) {
            if ($path -notmatch '^[A-Za-z]:\\') { return $false }
            try {
                $letter = $path.Substring(0, 1).ToUpperInvariant()
                $drive = [IO.DriveInfo]::new($letter + ':\')
                $driveType = $drive.DriveType
                if ($driveType -eq [IO.DriveType]::NoRootDirectory) {
                    if (-not (Test-DriveLetterUnassigned $letter)) { return $false }
                    if ($installedDriveLetterSoftware.Count -gt 0) {
                        Add-Warning ('ドライブ文字を割り当てる既知のソフト (' +
                            ($installedDriveLetterSoftware -join ', ') + ') が導入済みのため、未割り当ての ' +
                            $letter + ': は存在しないと判定せず外さずに残します: ' + $path)
                        return $false
                    }
                    return $true
                }
                if ($driveType -notin @([IO.DriveType]::Fixed, [IO.DriveType]::Ram)) {
                    return $false
                }
                if (-not $drive.IsReady) { return $false }
                if (-not (Test-EntryNotFound $path)) { return $false }
                return -not (Test-AncestorHasReparsePoint $path)
            }
            catch {
                return $false
            }
        }

        function Get-PinnedItems($shell) {
            $namespace = $shell.NameSpace($quickAccessNamespace)
            if ($null -eq $namespace) {
                throw 'クイックアクセス名前空間を取得できませんでした'
            }

            $items = [Collections.Generic.List[object]]::new()
            foreach ($item in @($namespace.Items())) {
                $unpinVerb = Find-QuickAccessVerb -Verbs ($item.Verbs()) -WantUnpin $true
                if ($null -ne $unpinVerb) {
                    $path = [string]$item.Path
                    if ([string]::IsNullOrWhiteSpace($path)) {
                        throw 'ピン留め項目のパスを取得できませんでした'
                    }
                    $name = [string]$item.Name
                    if ([string]::IsNullOrWhiteSpace($name)) {
                        $name = [IO.Path]::GetFileName($path.TrimEnd('\'))
                    }
                    if ([string]::IsNullOrWhiteSpace($name)) { $name = $path }
                    [void]$items.Add([pscustomobject]@{ Path = $path; Name = $name })
                }
            }
            return $items.ToArray()
        }

        function Get-PinnedPaths($shell) {
            return @(Get-PinnedItems $shell | ForEach-Object { [string]$_.Path })
        }

        function Limit-Text([string]$message, [int]$maximumLength) {
            if ($null -eq $message) { return '' }
            if ($message.Length -le $maximumLength) { return $message }
            return $message.Substring(0, $maximumLength)
        }

        function Add-Warning([string]$message) {
            if (@($result.Warnings).Count -lt 250) {
                $result.Warnings = @($result.Warnings) + (Limit-Text $message 4096)
            }
        }

        function Add-FailedPath([string]$path) {
            foreach ($existing in @($result.FailedPaths)) {
                if ([string]::Equals([string]$existing, $path, [StringComparison]::OrdinalIgnoreCase)) {
                    return
                }
            }
            if (@($result.FailedPaths).Count -lt 1000) {
                $result.FailedPaths = @($result.FailedPaths) + $path
            }
        }

        function Add-UnrecoveredPath([string]$path) {
            foreach ($existing in @($result.UnrecoveredPaths)) {
                if ([string]::Equals([string]$existing, $path, [StringComparison]::OrdinalIgnoreCase)) {
                    return
                }
            }
            if (@($result.UnrecoveredPaths).Count -lt 1000) {
                $result.UnrecoveredPaths = @($result.UnrecoveredPaths) + $path
            }
        }

        function Test-PathSequence($actual, $expected) {
            $actualPaths = @($actual)
            $expectedPaths = @($expected)
            if ($actualPaths.Count -ne $expectedPaths.Count) { return $false }

            for ($index = 0; $index -lt $expectedPaths.Count; $index++) {
                if (-not [string]::Equals(
                    [string]$actualPaths[$index],
                    [string]$expectedPaths[$index],
                    [StringComparison]::OrdinalIgnoreCase)) {
                    return $false
                }
            }
            return $true
        }

        function Format-PathList($paths) {
            return (Limit-Text ((@($paths) | ForEach-Object { [string]$_ }) -join ' | ') 1500)
        }

        # 実状態の検証は位置に依存させない。再ピン留めした項目の位置は Shell が決めるため、
        # 「集合が一致する (大文字小文字無視)」ことと、
        # $order が指定されたときだけ「開ける項目 ($preserved 以外) の並びが $order と一致する」ことを確かめる。
        function Test-PinnedState($actual, $expected, $preserved, $order) {
            $actualPaths = @($actual)
            $expectedPaths = @($expected)
            if ($actualPaths.Count -ne $expectedPaths.Count) { return $false }
            foreach ($path in $expectedPaths) {
                if (-not (Test-PathInSet ([string]$path) $actualPaths)) { return $false }
            }
            if ($null -eq $order) { return $true }

            $movableActual = @($actualPaths | Where-Object { -not (Test-PathInSet ([string]$_) $preserved) })
            return (Test-PathSequence $movableActual $order)
        }

        # 反映遅れを吸収するため、新しい Shell.Application で最大約 5 秒・500ms ごとに取り直す。
        # 不一致のまま終わったときは、実際と期待の並びを警告へ残す。
        function Wait-PinnedState($expected, $preserved, $order, [string]$label) {
            $actual = @()
            for ($attempt = 0; $attempt -lt 10; $attempt++) {
                if ($attempt -gt 0) { Start-Sleep -Milliseconds 500 }
                $verificationShell = New-Object -ComObject Shell.Application
                $actual = @(Get-PinnedPaths $verificationShell)
                if (Test-PinnedState $actual $expected $preserved $order) {
                    return [pscustomobject]@{ Matched = $true; Actual = $actual }
                }
            }
            Add-Warning ($label + ' 実際: ' + (Format-PathList $actual))
            Add-Warning ($label + ' 期待(集合): ' + (Format-PathList $expected))
            if ($null -ne $order) {
                Add-Warning ($label + ' 期待(開ける項目の昇順): ' + (Format-PathList $order))
            }
            return [pscustomobject]@{ Matched = $false; Actual = $actual }
        }

        # 項目自身の「外す」verb だけで外し、1 件ごとに一覧から消えたことを取り直して確認する。
        function Remove-MissingPin([string]$path) {
            $removalShell = New-Object -ComObject Shell.Application
            $namespace = $removalShell.NameSpace($quickAccessNamespace)
            if ($null -eq $namespace) {
                throw '存在しないピン留めの解除中にクイックアクセス名前空間を取得できませんでした'
            }
            $unpinVerb = $null
            foreach ($item in @($namespace.Items())) {
                if ([string]::Equals([string]$item.Path, $path, [StringComparison]::OrdinalIgnoreCase)) {
                    $unpinVerb = Find-QuickAccessVerb -Verbs ($item.Verbs()) -WantUnpin $true
                    if ($null -ne $unpinVerb) { break }
                }
            }
            if ($null -eq $unpinVerb) {
                throw ('存在しないピン留めの解除操作を取得できませんでした: ' + $path)
            }

            [void]$unpinVerb.DoIt()
            for ($attempt = 0; $attempt -lt 10; $attempt++) {
                Start-Sleep -Milliseconds 500
                $verificationShell = New-Object -ComObject Shell.Application
                if (-not (Test-PathInSet $path (Get-PinnedPaths $verificationShell))) { return }
            }
            throw ('存在しないピン留めを外せませんでした: ' + $path)
        }

        function New-VerifiedBackup([string]$sourcePath, [string]$backupPath) {
            if (-not (Test-Path -LiteralPath $sourcePath -PathType Leaf)) {
                throw 'ジャンプリストが見つからないため、安全に並べ替えできません'
            }

            $sourceInfoBefore = Get-Item -LiteralPath $sourcePath -Force -ErrorAction Stop
            if ($sourceInfoBefore.Length -le 0) {
                throw 'ジャンプリストが空のため、安全に並べ替えできません'
            }
            $sourceHashBefore = (Get-FileHash -LiteralPath $sourcePath -Algorithm SHA256 -ErrorAction Stop).Hash

            Copy-Item -LiteralPath $sourcePath -Destination $backupPath -Force -ErrorAction Stop

            $sourceInfoAfter = Get-Item -LiteralPath $sourcePath -Force -ErrorAction Stop
            $backupInfo = Get-Item -LiteralPath $backupPath -Force -ErrorAction Stop
            $sourceHashAfter = (Get-FileHash -LiteralPath $sourcePath -Algorithm SHA256 -ErrorAction Stop).Hash
            $backupHash = (Get-FileHash -LiteralPath $backupPath -Algorithm SHA256 -ErrorAction Stop).Hash
            if ($sourceInfoBefore.Length -ne $sourceInfoAfter.Length -or
                $sourceInfoAfter.Length -ne $backupInfo.Length -or
                -not [string]::Equals($sourceHashBefore, $sourceHashAfter, [StringComparison]::OrdinalIgnoreCase) -or
                -not [string]::Equals($sourceHashAfter, $backupHash, [StringComparison]::OrdinalIgnoreCase)) {
                throw 'バックアップ作成中にジャンプリストが変化したか、コピー検証に失敗しました'
            }
            return $backupHash
        }

        function Restore-BackupFile(
            [string]$jumpList,
            [string]$backupPath,
            [string]$expectedHash) {
            if (-not (Test-Path -LiteralPath $backupPath -PathType Leaf)) {
                throw '検証済みバックアップが見つかりません'
            }
            $backupHash = (Get-FileHash -LiteralPath $backupPath -Algorithm SHA256 -ErrorAction Stop).Hash
            if (-not [string]::Equals($backupHash, $expectedHash, [StringComparison]::OrdinalIgnoreCase)) {
                throw 'バックアップが作成後に変化したため復元を中止しました'
            }

            Copy-Item -LiteralPath $backupPath -Destination $jumpList -Force -ErrorAction Stop
            $restoredHash = (Get-FileHash -LiteralPath $jumpList -Algorithm SHA256 -ErrorAction Stop).Hash
            if (-not [string]::Equals($restoredHash, $expectedHash, [StringComparison]::OrdinalIgnoreCase)) {
                throw 'ジャンプリストの復元後検証に失敗しました'
            }
        }

        function Write-AtomicUtf8Json([string]$path, [string]$json) {
            $directory = [IO.Path]::GetDirectoryName($path)
            if ([string]::IsNullOrWhiteSpace($directory)) {
                throw 'transaction journal の保存先を特定できません'
            }

            [IO.Directory]::CreateDirectory($directory) | Out-Null
            $temporaryPath = $path + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
            try {
                $bytes = [Text.UTF8Encoding]::new($false).GetBytes($json)
                $stream = [IO.FileStream]::new(
                    $temporaryPath,
                    [IO.FileMode]::CreateNew,
                    [IO.FileAccess]::Write,
                    [IO.FileShare]::None,
                    4096,
                    [IO.FileOptions]::WriteThrough)
                try {
                    $stream.Write($bytes, 0, $bytes.Length)
                    $stream.Flush($true)
                }
                finally {
                    $stream.Dispose()
                }

                # 既存 journal は前回中断の復旧根拠かもしれないため上書きしない。
                # 同一ディレクトリ内の Move で新規 journal の公開だけを atomic に行う。
                if (Test-Path -LiteralPath $path) {
                    throw '既存の transaction journal があるため上書きしません'
                }
                [IO.File]::Move($temporaryPath, $path)
            }
            finally {
                if (Test-Path -LiteralPath $temporaryPath) {
                    Remove-Item -LiteralPath $temporaryPath -Force -ErrorAction SilentlyContinue
                }
            }
        }

        function Read-PendingJournal(
            [string]$journalPath,
            [string]$expectedJumpList,
            [string]$expectedBackupPath) {
            if (-not (Test-Path -LiteralPath $journalPath -PathType Leaf)) {
                throw 'transaction journal がファイルではありません'
            }

            $journalInfo = Get-Item -LiteralPath $journalPath -Force -ErrorAction Stop
            if ($journalInfo.Length -le 0 -or $journalInfo.Length -gt 1048576) {
                throw 'transaction journal が空か上限サイズを超えています'
            }

            $journal = [IO.File]::ReadAllText($journalPath, [Text.Encoding]::UTF8) | ConvertFrom-Json -ErrorAction Stop
            if ($null -eq $journal -or [int]$journal.SchemaVersion -ne 1 -or
                -not [string]::Equals([string]$journal.State, 'pending', [StringComparison]::Ordinal) -or
                -not [string]::Equals([string]$journal.JumpListPath, $expectedJumpList, [StringComparison]::OrdinalIgnoreCase) -or
                -not [string]::Equals([string]$journal.BackupPath, $expectedBackupPath, [StringComparison]::OrdinalIgnoreCase) -or
                [string]$journal.BackupHash -notmatch '^[0-9A-Fa-f]{64}$') {
                throw 'transaction journal の schema・状態・パス・hash が不正です'
            }

            $originalPaths = @($journal.OriginalPaths)
            if ($originalPaths.Count -gt 250) {
                throw 'transaction journal の元のピン留め件数が上限を超えています'
            }
            foreach ($path in $originalPaths) {
                if ([string]::IsNullOrWhiteSpace([string]$path) -or ([string]$path).Length -gt 32767) {
                    throw 'transaction journal の元のピン留めパスが不正です'
                }
            }

            if (-not (Test-Path -LiteralPath $expectedBackupPath -PathType Leaf)) {
                throw 'transaction journal が参照する検証済みバックアップがありません'
            }
            $actualHash = (Get-FileHash -LiteralPath $expectedBackupPath -Algorithm SHA256 -ErrorAction Stop).Hash
            if (-not [string]::Equals($actualHash, [string]$journal.BackupHash, [StringComparison]::OrdinalIgnoreCase)) {
                throw 'transaction journal 作成後にバックアップが変化しています'
            }

            return [pscustomobject]@{
                OriginalPaths = @($originalPaths | ForEach-Object { [string]$_ })
                BackupHash = [string]$journal.BackupHash
            }
        }

        function Save-PendingJournal(
            [string]$journalPath,
            [string]$jumpList,
            [string]$backupPath,
            [string]$backupHash,
            [string[]]$originalPaths) {
            $journal = [ordered]@{
                SchemaVersion = 1
                State = 'pending'
                JumpListPath = $jumpList
                BackupPath = $backupPath
                BackupHash = $backupHash
                OriginalPaths = @($originalPaths)
            }
            Write-AtomicUtf8Json $journalPath ($journal | ConvertTo-Json -Depth 4 -Compress)
            [void](Read-PendingJournal $journalPath $jumpList $backupPath)
        }

        function Remove-PendingJournal([string]$journalPath) {
            Remove-Item -LiteralPath $journalPath -Force -ErrorAction Stop
            if (Test-Path -LiteralPath $journalPath) {
                throw 'transaction journal を削除できませんでした'
            }
        }

        # $keepPaths に含まれる項目 (再ピン留めできない項目) は外さずに位置ごと残す。
        # 外すと二度と付け直せず、利用者のピン留めを失うため。
        function Remove-AllPinned($shell, [string[]]$keepPaths) {
            for ($iteration = 0; $iteration -lt 250; $iteration++) {
                $remaining = @(Get-PinnedPaths $shell | Where-Object { -not (Test-PathInSet $_ $keepPaths) })
                if ($remaining.Count -eq 0) { return }

                $namespace = $shell.NameSpace($quickAccessNamespace)
                if ($null -eq $namespace) {
                    throw 'ピン留め解除中にクイックアクセス名前空間を取得できませんでした'
                }

                $unpinVerb = $null
                foreach ($item in @($namespace.Items())) {
                    if (Test-PathInSet ([string]$item.Path) $keepPaths) { continue }
                    $unpinVerb = Find-QuickAccessVerb -Verbs ($item.Verbs()) -WantUnpin $true
                    if ($null -ne $unpinVerb) { break }
                }
                if ($null -eq $unpinVerb) {
                    throw '残っているピン留め項目の解除操作を取得できませんでした'
                }

                [void]$unpinVerb.DoIt()
                Start-Sleep -Milliseconds 150
            }

            if (@(Get-PinnedPaths $shell | Where-Object { -not (Test-PathInSet $_ $keepPaths) }).Count -ne 0) {
                throw 'ピン留め解除が安全上限の250回以内に完了しませんでした'
            }
        }

        function Add-PinnedPaths($shell, [string[]]$paths, [bool]$isRecovery) {
            foreach ($folderPath in @($paths)) {
                $pinnedSuccessfully = $false
                for ($attempt = 0; $attempt -lt 3; $attempt++) {
                    try {
                        $folder = $shell.NameSpace($folderPath)
                        if ($null -ne $folder -and $null -ne $folder.Self) {
                            $pinVerb = Find-QuickAccessVerb -Verbs ($folder.Self.Verbs()) -WantUnpin $false
                            if ($null -ne $pinVerb) {
                                [void]$pinVerb.DoIt()
                                $pinnedSuccessfully = $true
                                break
                            }
                        }
                    }
                    catch {
                        Add-Warning ('ピン留めに失敗 (' + $folderPath + '): ' + $_.Exception.Message)
                    }
                    Start-Sleep -Milliseconds 300
                }

                if (-not $pinnedSuccessfully) {
                    if ($isRecovery) {
                        Add-UnrecoveredPath $folderPath
                    }
                    else {
                        Add-FailedPath $folderPath
                    }
                    throw ('フォルダをピン留めできませんでした: ' + $folderPath)
                }
                Start-Sleep -Milliseconds 200
            }
        }

        function Restore-OriginalState(
            $shell,
            [string[]]$originalPaths,
            [string]$jumpList,
            [string]$backupPath,
            [string]$backupHash) {
            Restore-BackupFile $jumpList $backupPath $backupHash
            Start-Sleep -Milliseconds 1000

            $verificationShell = New-Object -ComObject Shell.Application
            $actual = @(Get-PinnedPaths $verificationShell)
            if (-not (Test-PathSequence $actual $originalPaths)) {
                Add-Warning 'バックアップの反映をShell verbで同期してから再検証します'
                # 開けない項目は付け直せないため残し、開ける項目だけを元の順序で付け直す。
                # Shell verb での中間状態は位置を問わず「残した項目 + 付け直した項目」の集合になり、
                # 付け直した項目の並びだけが元の相対順と一致する。
                # 元の並びは直後のバックアップ再適用と最終検証で確定させる。
                $unavailable = @($originalPaths | Where-Object { -not (Test-FolderAvailable $shell $_) })
                $repinPaths = @($originalPaths | Where-Object { -not (Test-PathInSet $_ $unavailable) })
                Remove-AllPinned $shell $unavailable
                Start-Sleep -Milliseconds 600
                $intermediateExpected = @(Get-PinnedPaths $shell) + $repinPaths
                Add-PinnedPaths $shell $repinPaths $true
                Start-Sleep -Milliseconds 600
                $intermediate = Wait-PinnedState $intermediateExpected $unavailable $repinPaths '復元途中の検証に失敗:'
                if (-not $intermediate.Matched) {
                    throw 'Shell verbによる元のピン留め状態の復元検証に失敗しました'
                }

                # Shell verbでジャンプリストが更新されたため、検証済みバックアップを最後に再適用する。
                Restore-BackupFile $jumpList $backupPath $backupHash
                Start-Sleep -Milliseconds 600
            }

            # 完全一致のまま、反映遅れだけ新しい Shell.Application で最大約 5 秒・500ms ごとに取り直して吸収する。
            $finalPaths = @()
            $finalMatched = $false
            for ($attempt = 0; $attempt -lt 10 -and -not $finalMatched; $attempt++) {
                if ($attempt -gt 0) { Start-Sleep -Milliseconds 500 }
                $finalShell = New-Object -ComObject Shell.Application
                $finalPaths = @(Get-PinnedPaths $finalShell)
                $finalMatched = Test-PathSequence $finalPaths $originalPaths
            }
            if (-not $finalMatched) {
                Add-Warning ('復元後の検証に失敗: 実際: ' + (Format-PathList $finalPaths))
                Add-Warning ('復元後の検証に失敗: 期待: ' + (Format-PathList $originalPaths))
                throw 'バックアップ復元後の実際のピン留め状態が元の並びと一致しません'
            }
            $finalHash = (Get-FileHash -LiteralPath $jumpList -Algorithm SHA256 -ErrorAction Stop).Hash
            if (-not [string]::Equals($finalHash, $backupHash, [StringComparison]::OrdinalIgnoreCase)) {
                throw '実状態検証中に復元済みジャンプリストが変化しました'
            }
        }

        function Invoke-QuickAccessSort {
            $shellLanguage = [Globalization.CultureInfo]::CurrentUICulture.TwoLetterISOLanguageName
            if ($shellLanguage -notin @('ja', 'en')) {
                throw ('Windows Shell の表示言語 ' + $shellLanguage +
                    ' ではピン留め操作を安全に識別できないため、変更しません')
            }

            $shell = New-Object -ComObject Shell.Application
            $jumpList = Join-Path $env:APPDATA 'Microsoft\Windows\Recent\AutomaticDestinations\f01b4d95cf55d32a.automaticDestinations-ms'
            $backupPath = $jumpList + '.lumin4tibak'
            $journalPath = $jumpList + '.lumin4tijournal.json'

            # watchdog / 利用者キャンセル / 異常終了で前回プロセスが失われても、
            # 変更前に確定した journal と SHA-256 検証済み backup から先に復元する。
            if (Test-Path -LiteralPath $journalPath) {
                $pending = $null
                try {
                    $pending = Read-PendingJournal $journalPath $jumpList $backupPath
                }
                catch {
                    throw ('前回中断された並べ替えの transaction journal を安全に検証できません。' +
                        'バックアップを保全したまま変更しません: ' + $_.Exception.Message)
                }

                $originalPaths = @($pending.OriginalPaths)
                $result.PinnedCount = $originalPaths.Count
                $result.BackupPath = $backupPath
                $result.BackupVerified = $true
                $result.MutationStarted = $true
                $result.RecoveryAttempted = $true
                try {
                    Restore-OriginalState $shell $originalPaths $jumpList $backupPath ([string]$pending.BackupHash)
                    $result.RestoredFromBackup = $true
                    $result.VerificationSucceeded = $true
                }
                catch {
                    foreach ($folderPath in $originalPaths) {
                        Add-UnrecoveredPath $folderPath
                    }
                    throw ('前回中断された並べ替えを検証済みバックアップから自動復元できませんでした: ' +
                        $_.Exception.Message)
                }

                Remove-PendingJournal $journalPath
                $result.SkipReason = 'recovered'
                return
            }

            $pinnedItems = @(Get-PinnedItems $shell)
            $pinned = @($pinnedItems | ForEach-Object { [string]$_.Path })
            $result.PinnedCount = $pinned.Count
            if ($pinned.Count -gt 250) {
                throw 'ピン留め件数が安全上限の250件を超えています'
            }

            # 開けないピン留めは、存在しないと確実に言えるもの ($missing) だけを外す対象にする。
            # それ以外 (UNC・::{GUID}・shell:・ライブラリ・準備未完了・ネットワーク・CD) は、
            # 外すと付け直せず一時的に外したUSB等の利用者データも失うため、外さずに残す。
            $unavailableItems = @($pinnedItems | Where-Object { -not (Test-FolderAvailable $shell ([string]$_.Path)) })
            $installedDriveLetterSoftware = @(Get-InstalledDriveLetterSoftware)
            $missingCandidates = @($unavailableItems |
                Where-Object { Test-PinnedPathMissing ([string]$_.Path) } |
                ForEach-Object { [string]$_.Path })
            # 外す件数に上限を設け (5 分の transaction timeout に届かないように)、超えた分は外さず残す。
            $missing = @($missingCandidates | Select-Object -First $maximumMissingRemovals)
            if ($missingCandidates.Count -gt $missing.Count) {
                Add-Warning ('存在しないピン留めが ' + $missingCandidates.Count + ' 件ありますが、外すのは先頭の ' +
                    $maximumMissingRemovals + ' 件までです。残りは外さずに残します (もう一度実行すると続きを外します)')
            }
            $preserved = @($unavailableItems |
                Where-Object { -not (Test-PathInSet ([string]$_.Path) $missing) } |
                ForEach-Object { [string]$_.Path })
            $result.PreservedPaths = @($preserved)
            $movableItems = @($pinnedItems | Where-Object {
                -not (Test-PathInSet ([string]$_.Path) $preserved) -and
                -not (Test-PathInSet ([string]$_.Path) $missing) })
            if ($missing.Count -eq 0 -and $movableItems.Count -le 1) {
                $result.SkipReason = 'single'
                return
            }

            $sorted = @($movableItems |
                Sort-Object @{ Expression = { [string]$_.Path }; Ascending = $true } |
                ForEach-Object { [string]$_.Path })
            # 再ピン留めした項目の位置は Shell が決めるため、位置は保証しない。
            # スキップ判定と変更後の実状態検証は、集合の一致と
            # 「開ける項目だけの並びが昇順」を基準にする。外す対象があればスキップしない。
            if ($missing.Count -eq 0 -and (Test-PinnedState $pinned $pinned $preserved $sorted)) {
                $result.SkipReason = 'sorted'
                return
            }
            $remaining = @($pinned | Where-Object { -not (Test-PathInSet ([string]$_) $missing) })

            try {
                $backupHash = New-VerifiedBackup $jumpList $backupPath
                $result.BackupPath = $backupPath
                $result.BackupVerified = $true
            }
            catch {
                $result.BackupFailed = $true
                throw ('検証済みバックアップを作成できないため、ピン留め解除を開始しません: ' + $_.Exception.Message)
            }

            # backup と元の順序を永続化し、読み戻し検証に成功してからだけ変更する。
            Save-PendingJournal $journalPath $jumpList $backupPath $backupHash $pinned
            try {
                $result.MutationStarted = $true
                foreach ($missingPath in $missing) {
                    Remove-MissingPin $missingPath
                }
                if ($missing.Count -gt 0) {
                    $afterRemoval = Wait-PinnedState $remaining $preserved $null '存在しないピン留めを外した後の検証に失敗:'
                    if (-not $afterRemoval.Matched) {
                        throw '存在しないピン留めを外した後の実際のピン留めが期待値と一致しません'
                    }
                }

                $current = @(Get-PinnedPaths (New-Object -ComObject Shell.Application))
                if (-not (Test-PinnedState $current $remaining $preserved $sorted)) {
                    Remove-AllPinned $shell $preserved
                    Start-Sleep -Milliseconds 600
                    Add-PinnedPaths $shell $sorted $false
                    Start-Sleep -Milliseconds 600
                }

                $final = Wait-PinnedState $remaining $preserved $sorted '並べ替え後の検証に失敗:'
                if (-not $final.Matched) {
                    foreach ($folderPath in $sorted) {
                        Add-FailedPath $folderPath
                    }
                    throw '並べ替え後の実際のピン留め順序が期待値と一致しません'
                }

                $result.SuccessCount = $sorted.Count
                $result.RemovedMissingPaths = @($missing)
                $result.VerificationSucceeded = $true
                Remove-PendingJournal $journalPath
            }
            catch {
                $operationError = [string]$_.Exception.Message
                foreach ($folderPath in $sorted) {
                    Add-FailedPath $folderPath
                }
                $result.SuccessCount = 0
                $result.RemovedMissingPaths = @()
                $result.RecoveryAttempted = $true
                try {
                    Restore-OriginalState $shell $pinned $jumpList $backupPath $backupHash
                    $result.RestoredFromBackup = $true
                    $result.VerificationSucceeded = $true
                    try {
                        Remove-PendingJournal $journalPath
                    }
                    catch {
                        Add-Warning ('元状態は復元済みですが transaction journal を削除できません: ' + $_.Exception.Message)
                    }
                }
                catch {
                    $recoveryError = [string]$_.Exception.Message
                    foreach ($folderPath in $pinned) {
                        Add-UnrecoveredPath $folderPath
                    }
                    $result.RestoredFromBackup = $false
                    $result.VerificationSucceeded = $false
                    throw ('並べ替えに失敗し、元状態を自動復元できませんでした: ' +
                        $operationError + ' / 復元: ' + $recoveryError)
                }
                throw ('並べ替えに失敗しましたが、検証済みバックアップから元状態へ復元し、実状態を検証しました: ' +
                    $operationError)
            }
        }

        $exitCode = 0
        try {
            Invoke-QuickAccessSort
            $result.Status = 'ok'
        }
        catch {
            $result.Status = 'error'
            $result.Error = Limit-Text ([string]$_.Exception.Message) 4096
            $exitCode = 1
        }
        finally {
            try {
                if ([string]::IsNullOrWhiteSpace($env:LUMIN4TI_RESULT_PATH) -or
                    -not [IO.Path]::IsPathRooted($env:LUMIN4TI_RESULT_PATH)) {
                    throw '結果ファイルの絶対パスが不正です'
                }
                $resultDirectory = [IO.Path]::GetDirectoryName($env:LUMIN4TI_RESULT_PATH)
                [IO.Directory]::CreateDirectory($resultDirectory) | Out-Null
                $json = $result | ConvertTo-Json -Depth 5 -Compress
                [IO.File]::WriteAllText(
                    $env:LUMIN4TI_RESULT_PATH,
                    $json,
                    [Text.UTF8Encoding]::new($false))
            }
            catch {
                exit 2
            }
        }
        exit $exitCode
        """;

    public async Task<MaintenanceActionResult> ExecuteAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        // 変更前に medium process が永続 journal を確定するため、watchdog / キャンセルで
        // kill されても次回実行の先頭で検証済み backup から復旧できる。
        var execution = await _executor.RunPowerShellAsync(
            BuildPowerShellScript(GetAssignedLetters()),
            TransactionTimeout,
            ct).ConfigureAwait(false);
        if (!TryParseScriptResult(execution.ResultJson, out var result, out var parseFailure))
        {
            var reason = string.IsNullOrWhiteSpace(execution.Error)
                ? parseFailure
                : execution.Error;
            LoggerBootstrap.Log.Error($"{Id}: medium process の結果検証に失敗: {reason}");
            return MaintenanceActionResult.Fail($"クイックアクセスの並べ替えを安全に実行できませんでした: {Sanitize(reason)}");
        }

        var reachedSafeTerminal = !result.MutationStarted ||
            result.VerificationSucceeded &&
            (result.Status == "ok" || result.RestoredFromBackup);
        if (ct.IsCancellationRequested && reachedSafeTerminal)
        {
            ct.ThrowIfCancellationRequested();
        }

        if (!execution.Success || result.Status == "error")
        {
            var reason = result.Status == "error" && !string.IsNullOrWhiteSpace(result.Error)
                ? result.Error
                : execution.Error;
            LoggerBootstrap.Log.Error($"{Id}: medium process が失敗 (exit={execution.ExitCode}): {reason}");
            foreach (var warning in result.Warnings.Take(20))
            {
                LoggerBootstrap.Log.Warn($"{Id}: {Sanitize(warning)}");
            }

            var recoveryStatus = result.MutationStarted
                ? result.RestoredFromBackup && result.VerificationSucceeded
                    ? " 元のピン留め状態は検証済みバックアップから自動復元し、実状態も確認済みです。"
                    : " 元のピン留め状態を自動復元できていません。バックアップを保全して手動確認してください。"
                : " ピン留め解除は開始していません。";
            return MaintenanceActionResult.Fail(
                $"クイックアクセスの並べ替えに失敗しました: {Sanitize(reason)}{recoveryStatus}");
        }

        var lines = new List<string>
        {
            $"  - 検出: ピン留め {result.PinnedCount} 件",
        };

        // 存在しないと確実に言えるピン留めは外し、結果とログに示す (Ok のまま)。
        if (result.RemovedMissingPaths.Length > 0)
        {
            foreach (var path in result.RemovedMissingPaths.Take(20))
            {
                lines.Add($"  - 存在しないため外しました: {Sanitize(path)}");
            }

            if (result.RemovedMissingPaths.Length > 20)
            {
                lines.Add($"  - ほか {result.RemovedMissingPaths.Length - 20} 件も存在しないため外しました");
            }

            LoggerBootstrap.Log.Info(
                $"{Id}: 存在しないピン留め {result.RemovedMissingPaths.Length} 件を外しました: " +
                string.Join(", ", result.RemovedMissingPaths.Take(20).Select(Sanitize)));
        }

        // 開けないが存在を断定できないピン留めを残した場合は、
        // 「想定内の一部未処理」として Partial で伝える。
        // 自動では外さないため、利用者が不要と判断したら手動で外せるようパスを示す。
        var hasPreserved = result.PreservedPaths.Length > 0;
        void AddPreservedLines()
        {
            foreach (var path in result.PreservedPaths.Take(20))
            {
                lines.Add($"  - 開けないため外さずに残しました: {Sanitize(path)}");
            }

            if (result.PreservedPaths.Length > 20)
            {
                lines.Add($"  - ほか {result.PreservedPaths.Length - 20} 件も外さずに残しました");
            }

            lines.Add("  - ドライブやフォルダが既に存在しない場合は、エクスプローラーでピン留めを外してください");
        }

        if (hasPreserved)
        {
            LoggerBootstrap.Log.Warn(
                $"{Id}: 開けないピン留め {result.PreservedPaths.Length} 件を外さずに残しました: " +
                string.Join(", ", result.PreservedPaths.Take(20).Select(Sanitize)));
        }

        if (result.SkipReason == "single")
        {
            lines.Add("  - 並べ替えできる対象が1件以下のためスキップ");
            if (hasPreserved)
            {
                AddPreservedLines();
                return MaintenanceActionResult.Partial(lines);
            }

            return MaintenanceActionResult.Ok(lines);
        }

        if (result.SkipReason == "sorted")
        {
            lines.Add("  - 既に昇順のためスキップ");
            if (hasPreserved)
            {
                AddPreservedLines();
                return MaintenanceActionResult.Partial(lines);
            }

            return MaintenanceActionResult.Ok(lines);
        }

        if (result.SkipReason == "recovered")
        {
            lines.Add("  - 前回中断された並べ替えを検証済みバックアップから復元し、実状態を確認しました");
            if (result.BackupPath is not null)
            {
                lines.Add($"  - 復元に使用したバックアップ: {Sanitize(result.BackupPath)}");
            }

            LoggerBootstrap.Log.Info($"{Id}: 前回中断された処理から元状態への復元と実状態検証に成功");
            return MaintenanceActionResult.Ok(lines);
        }

        lines.Add(
            $"  - 並び替えと実状態検証が完了: {result.SuccessCount} / 対象 {result.PinnedCount}");

        foreach (var warning in result.Warnings.Take(20))
        {
            lines.Add($"  - 警告: {Sanitize(warning)}");
        }

        if (result.BackupPath is not null)
        {
            lines.Add($"  - 検証済みバックアップを作成しました: {Sanitize(result.BackupPath)}");
        }

        LoggerBootstrap.Log.Info($"{Id}: 並び替えと実状態検証に成功 {result.SuccessCount} 件");
        if (hasPreserved)
        {
            AddPreservedLines();
            return MaintenanceActionResult.Partial(lines);
        }

        return MaintenanceActionResult.Ok(lines);
    }

    // verb 名は OS 言語依存 (日本語 / 英語のみ対応。PowerShell 側と同じ判定をテストする)。
    internal static bool IsPinVerb(string? name) =>
        name is not null &&
        ((name.Contains("クイック アクセス") && name.Contains("ピン留め") && !name.Contains("外す")) ||
         name.Contains("Pin to Quick access"));

    internal static bool IsUnpinVerb(string? name) =>
        name is not null &&
        ((name.Contains("クイック アクセス") && name.Contains("ピン留め") && name.Contains("外す")) ||
         name.Contains("Unpin from Quick access"));

    internal static bool TryParseScriptResult(
        string? json,
        out QuickAccessScriptResult result,
        out string failureReason)
    {
        result = null!;
        if (string.IsNullOrWhiteSpace(json) || json.Length > MaximumResultCharacters)
        {
            failureReason = "medium process の結果が空または上限超過です";
            return false;
        }

        try
        {
            result = Lumin4tiJson.Deserialize<QuickAccessScriptResult>(json) ??
                throw new JsonException("結果 JSON が null です");
            if (result.SchemaVersion != 4 ||
                result.Status is not ("ok" or "error") ||
                result.PinnedCount is < 0 or > 10000 ||
                result.SuccessCount is < 0 or > 10000 ||
                result.PreservedPaths is null ||
                result.PreservedPaths.Length > result.PinnedCount ||
                result.PreservedPaths.Any(value => !IsBoundedText(value, 32767)) ||
                result.RemovedMissingPaths is null ||
                result.RemovedMissingPaths.Length > MaximumRemovedPaths ||
                result.RemovedMissingPaths.Any(value => !IsBoundedText(value, 32767)) ||
                result.RemovedMissingPaths.Intersect(result.PreservedPaths, StringComparer.OrdinalIgnoreCase).Any() ||
                result.FailedPaths is null ||
                result.UnrecoveredPaths is null ||
                result.Warnings is null ||
                result.FailedPaths.Length > 1000 ||
                result.UnrecoveredPaths.Length > 1000 ||
                result.Warnings.Length > 250 ||
                result.FailedPaths.Any(value => !IsBoundedText(value, 32767)) ||
                result.UnrecoveredPaths.Any(value => !IsBoundedText(value, 32767)) ||
                result.Warnings.Any(value => !IsBoundedText(value, 4096)) ||
                result.BackupPath is not null &&
                (!IsBoundedText(result.BackupPath, 32767) || !Path.IsPathFullyQualified(result.BackupPath)) ||
                result.Error is not null && !IsBoundedText(result.Error, 4096))
            {
                failureReason = "medium process の結果形式または値域が不正です";
                result = null!;
                return false;
            }

            if (result.BackupFailed &&
                (result.BackupVerified || result.BackupPath is not null || result.MutationStarted) ||
                result.BackupVerified != (result.BackupPath is not null) ||
                result.MutationStarted && !result.BackupVerified ||
                !result.MutationStarted &&
                (result.RecoveryAttempted || result.RestoredFromBackup || result.VerificationSucceeded) ||
                result.RestoredFromBackup &&
                (!result.RecoveryAttempted || !result.VerificationSucceeded))
            {
                failureReason = "バックアップ・変更・復元状態の整合性が不正です";
                result = null!;
                return false;
            }

            if (result.Status == "ok" && result.SkipReason is not null)
            {
                var isOrdinarySkip = result.SkipReason is "single" or "sorted";
                var isRecoveredInterruption = result.SkipReason == "recovered";
                var invalidOrdinarySkip = isOrdinarySkip &&
                    (result.BackupFailed ||
                     result.BackupVerified ||
                     result.MutationStarted ||
                     result.SuccessCount != 0 ||
                     result.RemovedMissingPaths.Length != 0 ||
                     result.FailedPaths.Length != 0 ||
                     result.UnrecoveredPaths.Length != 0);
                var invalidRecoveredInterruption = isRecoveredInterruption &&
                    (result.BackupFailed ||
                     !result.BackupVerified ||
                     !result.MutationStarted ||
                     !result.RecoveryAttempted ||
                     !result.RestoredFromBackup ||
                     !result.VerificationSucceeded ||
                     result.SuccessCount != 0 ||
                     result.RemovedMissingPaths.Length != 0 ||
                     result.FailedPaths.Length != 0 ||
                     result.UnrecoveredPaths.Length != 0);
                if ((!isOrdinarySkip && !isRecoveredInterruption) ||
                    invalidOrdinarySkip ||
                    invalidRecoveredInterruption)
                {
                    failureReason = "スキップ結果の整合性が不正です";
                    result = null!;
                    return false;
                }
            }
            else if (result.Status == "ok")
            {
                if (result.SkipReason is not null ||
                    result.BackupFailed ||
                    !result.BackupVerified ||
                    !result.MutationStarted ||
                    result.RecoveryAttempted ||
                    result.RestoredFromBackup ||
                    !result.VerificationSucceeded ||
                    result.SuccessCount + result.PreservedPaths.Length + result.RemovedMissingPaths.Length !=
                    result.PinnedCount ||
                    result.FailedPaths.Length != 0 ||
                    result.UnrecoveredPaths.Length != 0)
                {
                    failureReason = "成功結果の検証・件数または復元状態が不正です";
                    result = null!;
                    return false;
                }
            }
            else
            {
                if (string.IsNullOrWhiteSpace(result.Error))
                {
                    failureReason = "失敗結果にエラー理由がありません";
                    result = null!;
                    return false;
                }

                var invalidFailureState = result.SkipReason is not null ||
                    result.SuccessCount != 0 ||
                    result.RemovedMissingPaths.Length != 0 ||
                    !result.MutationStarted &&
                    (result.FailedPaths.Length != 0 ||
                     result.UnrecoveredPaths.Length != 0) ||
                    result.MutationStarted &&
                    (!result.RecoveryAttempted ||
                     result.RestoredFromBackup && result.UnrecoveredPaths.Length != 0 ||
                     !result.RestoredFromBackup &&
                     (result.VerificationSucceeded || result.UnrecoveredPaths.Length == 0));
                if (invalidFailureState)
                {
                    failureReason = "失敗結果の変更・復元状態が不正です";
                    result = null!;
                    return false;
                }
            }

            failureReason = string.Empty;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException)
        {
            failureReason = $"medium process の結果 JSON を解析できません: {ex.Message}";
            result = null!;
            return false;
        }
    }

    private IReadOnlyCollection<char> GetAssignedLetters()
    {
        try
        {
            return _assignedLettersProvider();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 割り当て状況を読めないときは、ドライブ文字が無いことを断定できないため
            // 全文字を割り当て済みとして扱い、(b) の判定で外さない。
            LoggerBootstrap.Log.Warn($"{Id}: ドライブ文字の割り当てを読めないため、未割り当て文字の判定を無効にします: {ex.Message}");
            return [.. Enumerable.Range('A', 26).Select(code => (char)code)];
        }
    }

    /// <summary>MountedDevices / DOS Devices の値名 (<c>\DosDevices\X:</c> または <c>X:</c>) から文字を取り出す。</summary>
    internal static IReadOnlyCollection<char> ParseAssignedLetters(IEnumerable<string> valueNames)
    {
        ArgumentNullException.ThrowIfNull(valueNames);
        var letters = new SortedSet<char>();
        foreach (var name in valueNames)
        {
            var match = AssignedLetterNamePattern.Match(name);
            if (match.Success)
            {
                letters.Add(char.ToUpperInvariant(match.Groups[1].Value[0]));
            }
        }

        return letters;
    }

    private static IReadOnlyCollection<char> ReadAssignedDriveLettersFromRegistry()
    {
        var names = new List<string>();
        foreach (var subKey in new[]
                 {
                     @"SYSTEM\MountedDevices",
                     @"SYSTEM\CurrentControlSet\Control\Session Manager\DOS Devices",
                 })
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(subKey)
                ?? throw new InvalidOperationException($"HKLM\\{subKey} を開けません");
            names.AddRange(key.GetValueNames());
        }

        return ParseAssignedLetters(names);
    }

    private static bool IsBoundedText(string? value, int maximumLength) =>
        value is not null && value.Length <= maximumLength && !value.Contains('\0');

    private static string Sanitize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "詳細なし";
        }

        var sanitized = value.Replace('\r', ' ').Replace('\n', ' ').Replace('\0', ' ').Trim();
        return sanitized.Length <= 4096 ? sanitized : sanitized[..4096] + "…";
    }
}

internal sealed class QuickAccessScriptResult
{
    public int SchemaVersion { get; set; }

    public string? Status { get; set; }

    public int PinnedCount { get; set; }

    /// <summary>
    /// 開けない (付け直せない) が存在を断定できないため外さずに残したピン留めのパス。位置は保証しない。
    /// </summary>
    public string[] PreservedPaths { get; set; } = [];

    /// <summary>存在しないと確実に判定し、ピン留めを外したパス。<see cref="PreservedPaths"/> と重複しない。</summary>
    public string[] RemovedMissingPaths { get; set; } = [];

    public string? SkipReason { get; set; }

    public string? BackupPath { get; set; }

    public bool BackupFailed { get; set; }

    public bool BackupVerified { get; set; }

    public bool MutationStarted { get; set; }

    public bool RecoveryAttempted { get; set; }

    public bool RestoredFromBackup { get; set; }

    public bool VerificationSucceeded { get; set; }

    public int SuccessCount { get; set; }

    public string[] FailedPaths { get; set; } = [];

    public string[] UnrecoveredPaths { get; set; } = [];

    public string[] Warnings { get; set; } = [];

    public string? Error { get; set; }
}
