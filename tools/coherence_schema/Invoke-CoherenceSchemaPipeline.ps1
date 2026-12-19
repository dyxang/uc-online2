[CmdletBinding()]
param(
    [string] $ProjectPath,

    [string] $CombinedSchemaPath,

    [string] $ToolkitSchemaPath,

    [string] $UnityPath,

    [ValidatePattern('^\d+\.\d+\.\d+([+-][0-9A-Za-z.-]+)?$')]
    [string] $CoherenceVersion = '1.6.3',

    [string] $ProjectId = $env:COHERENCE_PROJECT_ID,

    [string] $ProjectToken = $env:COHERENCE_PROJECT_TOKEN,

    [string] $OrganizationId = $env:COHERENCE_ORGANIZATION_ID,

    [string] $ProjectName = 'UCO2 Schema Upload',

    [switch] $Bake,

    [switch] $KeepEditorHelper,

    [string] $GatheredSchemaRelativePath = 'Assets/coherence/Gathered.schema'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$scriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$helperSource = Join-Path $scriptRoot 'Uco2CoherenceSchemaPipeline.cs'

function Fail([string] $Message) {
    throw "[UCO2] $Message"
}

function Normalize-InputPath([string] $Value) {
    if ($null -eq $Value) { return $Value }
    return $Value.Trim().Trim('"')
}

if ([string]::IsNullOrWhiteSpace($ProjectPath)) {
    $ProjectPath = Read-Host '请输入 Unity 项目的完整路径'
}
$ProjectPath = Normalize-InputPath $ProjectPath
if ([string]::IsNullOrWhiteSpace($ProjectPath)) {
    Fail 'A Unity project path is required.'
}

if ([string]::IsNullOrWhiteSpace($CombinedSchemaPath)) {
    $CombinedSchemaPath = Read-Host '请输入游戏 combined.schema 文件的完整路径'
}
$CombinedSchemaPath = Normalize-InputPath $CombinedSchemaPath
if ([string]::IsNullOrWhiteSpace($CombinedSchemaPath)) {
    Fail 'A combined.schema path is required.'
}

$projectPath = [IO.Path]::GetFullPath($ProjectPath)
$combinedPath = [IO.Path]::GetFullPath($CombinedSchemaPath)

function Assert-File([string] $Path, [string] $Description) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        Fail "未找到 $Description：$Path"
    }
}

# [IO.Path]::GetRelativePath is .NET Core only, so it does not exist in Windows
# PowerShell 5.1 -- which is what Run-CoherenceSchemaPipeline.bat launches, and
# what most users will have. Uri.MakeRelativeUri is the Framework-era
# equivalent and works in both.
function Get-RelativePathCompat([string] $From, [string] $To) {
    $fromUri = New-Object System.Uri (([IO.Path]::GetFullPath($From)).TrimEnd('\') + '\')
    $toUri   = New-Object System.Uri ([IO.Path]::GetFullPath($To))
    if ($fromUri.Scheme -ne $toUri.Scheme) { return $To }

    $relative = [Uri]::UnescapeDataString($fromUri.MakeRelativeUri($toUri).ToString())
    return $relative -replace '/', [IO.Path]::DirectorySeparatorChar
}

function Backup-File([string] $Path, [string] $BackupRoot, [string] $ProjectRoot) {
    $fullPath = [IO.Path]::GetFullPath($Path)
    $relative = Get-RelativePathCompat $ProjectRoot $fullPath
    if ($relative.StartsWith('..')) {
        $safeName = ($fullPath -replace '[:\\/]', '_').TrimStart('_')
        $destination = Join-Path $BackupRoot (Join-Path '_external' $safeName)
    } else {
        $destination = Join-Path $BackupRoot $relative
    }

    $destinationParent = Split-Path -Parent $destination
    New-Item -ItemType Directory -Force -Path $destinationParent | Out-Null
    Copy-Item -LiteralPath $fullPath -Destination $destination -Force
    return $destination
}

function Quote-ProcessArgument([string] $Value) {
    if ($Value -notmatch '[\s"]') { return $Value }
    $escaped = [regex]::Replace($Value, '(\\*)"', '$1$1\"')
    $escaped = [regex]::Replace($escaped, '(\\+)$', '$1$1')
    return '"' + $escaped + '"'
}

function Invoke-Unity([string] $Executable, [string[]] $Arguments, [string] $Description, [string] $LogPath) {
    Write-Host "[UCO2] $Description"
    $argumentLine = ($Arguments | ForEach-Object { Quote-ProcessArgument $_ }) -join ' '
    $process = Start-Process -FilePath $Executable -ArgumentList $argumentLine -Wait -PassThru -NoNewWindow
    if ($process.ExitCode -ne 0) {
        # Unity sometimes finishes the job and then crashes on the way out --
        # observed as 0xC0000005 during shutdown, right after it fails to reach
        # its own telemetry hosts (config.uca.cloud.unity3d.com and friends).
        # The log still says the batch job completed:
        #
        #   Batchmode quit successfully invoked - shutting down!
        #   Curl error 6: Could not resolve host: cdp.cloud.unity3d.com
        #   Crash!!!
        #
        # Treating that as failure throws away completed work for a fault after
        # the fact. Trust the log's own statement of completion over the exit
        # code, and say clearly that it happened. The upload step does not rely
        # on this: it is additionally gated on the pipeline's SUCCESS marker.
        $completed = $false
        if (Test-Path -LiteralPath $LogPath) {
            $completed = (Select-String -LiteralPath $LogPath -SimpleMatch -Quiet `
                            -Pattern 'Batchmode quit successfully invoked')
        }

        if ($completed) {
            Write-Host "[UCO2] Unity 以退出码 $($process.ExitCode) 退出，但日志显示批处理任务已完成"
            Write-Host "[UCO2] （可能是在关闭阶段访问 Unity 云端时崩溃）。继续执行。"
        } else {
            Fail "Unity 在$Description期间以退出码 $($process.ExitCode) 退出。请查看 $LogPath"
        }
    }
    Assert-File $LogPath 'Unity 日志'
}

function Install-CoherencePackage([string] $ManifestPath, [string] $Version) {
    $manifestText = [IO.File]::ReadAllText($ManifestPath)
    try { $manifest = $manifestText | ConvertFrom-Json }
    catch { Fail "Packages/manifest.json 不是有效的 JSON：$($_.Exception.Message)" }

    if (-not $manifest.dependencies) {
        Fail 'Packages/manifest.json has no dependencies object.'
    }

    $existing = $manifest.dependencies.PSObject.Properties['io.coherence.sdk']
    if ($existing) {
        Write-Host "[UCO2] 已声明 coherence SDK：$($existing.Value)"
    } else {
        $manifest.dependencies | Add-Member -NotePropertyName 'io.coherence.sdk' -NotePropertyValue $Version
        Write-Host "[UCO2] 正在添加 coherence SDK $Version"
    }

    $scopedRegistriesProperty = $manifest.PSObject.Properties['scopedRegistries']
    $registries = if ($scopedRegistriesProperty) { @($scopedRegistriesProperty.Value) } else { @() }
    $registry = $registries | Where-Object {
        $urlProperty = $_.PSObject.Properties['url']
        $scopesProperty = $_.PSObject.Properties['scopes']
        $urlProperty -and $scopesProperty -and
            $urlProperty.Value.TrimEnd('/') -eq 'https://registry.npmjs.org' -and
            @($scopesProperty.Value) -contains 'io.coherence.sdk'
    } | Select-Object -First 1
    if (-not $registry) {
        $registries += [pscustomobject][ordered]@{
            name = 'coherence'
            url = 'https://registry.npmjs.org'
            scopes = @('io.coherence.sdk')
        }
        if ($manifest.PSObject.Properties['scopedRegistries']) {
            $manifest.scopedRegistries = $registries
        } else {
            $manifest | Add-Member -NotePropertyName scopedRegistries -NotePropertyValue $registries
        }
        Write-Host '[UCO2] 正在添加 coherence 官方 scoped registry。'
    } else {
        Write-Host '[UCO2] coherence 官方 scoped registry 已配置。'
    }

    $updated = ($manifest | ConvertTo-Json -Depth 100) + [Environment]::NewLine
    if ($updated -cne $manifestText) {
        [IO.File]::WriteAllText($ManifestPath, $updated, [Text.UTF8Encoding]::new($false))
        return $true
    }
    return $false
}

function Find-Unity([string] $Requested, [string] $ProjectRoot) {
    if ($Requested) {
        $Requested = Normalize-InputPath $Requested
        Assert-File $Requested 'Unity 可执行文件'
        return [IO.Path]::GetFullPath($Requested)
    }

    $projectVersionPath = Join-Path $ProjectRoot 'ProjectSettings\ProjectVersion.txt'
    Assert-File $projectVersionPath 'Unity ProjectVersion.txt'
    $versionMatch = [regex]::Match([IO.File]::ReadAllText($projectVersionPath), '(?m)^m_EditorVersion:\s*(\S+)')
    if (-not $versionMatch.Success) {
        Fail "无法从 $projectVersionPath 读取 m_EditorVersion"
    }
    $requiredVersion = $versionMatch.Groups[1].Value

    # Editors installed manually rather than through Hub land outside all the
    # Hub paths -- e.g. "C:\Program Files\Unity 6000.4.5f1\Editor\Unity.exe".
    # Hub records those in editors-v2.json, so read it as well before giving up
    # and prompting.
    $hubRecord = Join-Path $env:APPDATA 'UnityHub\editors-v2.json'
    $hubPaths = @()
    if (Test-Path -LiteralPath $hubRecord) {
        try {
            $hubJson = Get-Content -LiteralPath $hubRecord -Raw | ConvertFrom-Json
            foreach ($entry in @($hubJson.data)) {
                if ($entry.version -ne $requiredVersion) { continue }
                $hubPaths += @($entry.location)
            }
        } catch {
            Write-Host "[UCO2] 无法读取 $hubRecord（$($_.Exception.Message)），已忽略。"
        }
    }

    # Whole pipeline inside @( ), or a single hit unwraps to a bare FileInfo.
    $candidates = @(
        @(
            (Join-Path ${env:ProgramFiles} "Unity\Hub\Editor\$requiredVersion\Editor\Unity.exe"),
            (Join-Path ${env:ProgramFiles} "Unity Hub\Editor\$requiredVersion\Editor\Unity.exe"),
            (Join-Path ${env:ProgramFiles(x86)} "Unity\Hub\Editor\$requiredVersion\Editor\Unity.exe"),
            (Join-Path ${env:ProgramFiles(x86)} "Unity Hub\Editor\$requiredVersion\Editor\Unity.exe"),
            (Join-Path $env:LOCALAPPDATA "UnityHub\Editor\$requiredVersion\Editor\Unity.exe")
        ) + $hubPaths | ForEach-Object { Get-ChildItem -Path $_ -File -ErrorAction SilentlyContinue } |
            Sort-Object FullName -Unique
    )

    if (-not $candidates) {
        $manual = Normalize-InputPath (Read-Host "需要 Unity $requiredVersion，但未找到。请输入其 Unity.exe 的完整路径")
        Assert-File $manual 'Unity 可执行文件'
        return [IO.Path]::GetFullPath($manual)
    }
    return $candidates[0].FullName
}

function Find-ToolkitSchema([string] $ProjectRoot, [string] $Requested) {
    if ($Requested) {
        Assert-File $Requested 'Toolkit.schema'
        return [IO.Path]::GetFullPath($Requested)
    }

    # The array subexpression must wrap the WHOLE pipeline. Wrapping only the
    # Get-ChildItem block and then piping to Sort-Object unwraps it again, so a
    # single match arrives as a bare FileInfo and .Count does not exist on it
    # under Windows PowerShell 5.1 + StrictMode. (PowerShell 7 tolerates this,
    # which is exactly how it survives testing on a dev machine and fails on
    # everyone else's.)
    #
    # Not named $matches: that is an automatic variable populated by -match.
    # Resolve the package directories FIRST, then recurse into each.
    #
    # "Get-ChildItem -Path <dir-with-wildcard> -Recurse" silently returns
    # nothing in Windows PowerShell -- the wildcard is treated as a leaf
    # pattern, so it never descends. Verified against this project: the
    # wildcard form finds 0 files while the same search rooted at
    # Library\PackageCache finds Toolkit.schema. It fails EMPTY rather than
    # erroring, which is why it looked like a missing SDK.
    $packageRoots = @(
        Get-ChildItem -Path (Join-Path $ProjectRoot 'Packages') -Directory -Filter 'io.coherence.sdk*' -ErrorAction SilentlyContinue
        Get-ChildItem -Path (Join-Path $ProjectRoot 'Library\PackageCache') -Directory -Filter 'io.coherence.sdk*' -ErrorAction SilentlyContinue
    )
    $toolkitMatches = @(
        @(
            foreach ($root in $packageRoots) {
                Get-ChildItem -Path $root.FullName -Filter 'Toolkit.schema' -File -Recurse -ErrorAction SilentlyContinue
            }
        ) | Sort-Object FullName -Unique
    )
    if ($toolkitMatches.Count -eq 0) {
        Fail 'coherence SDK 已解析，但在 Packages 或 Library/PackageCache 中找不到 Toolkit.schema。'
    }
    if ($toolkitMatches.Count -gt 1) {
        $hashes = @($toolkitMatches | ForEach-Object { (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash } | Sort-Object -Unique)
        if ($hashes.Count -gt 1) {
            Fail "找到多个不同的 Toolkit.schema 文件。请显式传入 -ToolkitSchemaPath：$(($toolkitMatches | ForEach-Object { $_.FullName }) -join '; ')"
        }
    }
    return $toolkitMatches[0].FullName
}

function Test-Prefix([byte[]] $Data, [byte[]] $Prefix) {
    if ($Data.Length -lt $Prefix.Length) { return $false }
    for ($i = 0; $i -lt $Prefix.Length; $i++) {
        if ($Data[$i] -ne $Prefix[$i]) { return $false }
    }
    return $true
}

function Get-GatheredBytes([byte[]] $Combined, [byte[]] $Toolkit) {
    if (-not (Test-Prefix $Combined $Toolkit)) {
        Fail 'combined.schema does not begin with the project Toolkit.schema byte-for-byte. Refusing to guess the split point.'
    }

    $start = $Toolkit.Length
    if ($Combined.Length -ge ($start + 2) -and $Combined[$start] -eq 13 -and $Combined[$start + 1] -eq 10) {
        $start += 2
    } elseif ($Combined.Length -gt $start -and $Combined[$start] -eq 10) {
        $start += 1
    } else {
        Fail 'combined.schema has no single separator newline after Toolkit.schema.'
    }

    if ($start -ge $Combined.Length) {
        Fail 'The derived Gathered.schema would be empty.'
    }
    $result = New-Object byte[] ($Combined.Length - $start)
    [Array]::Copy($Combined, $start, $result, 0, $result.Length)
    return $result
}

function Get-Sha1([byte[]] $Bytes) {
    $sha1 = [Security.Cryptography.SHA1]::Create()
    try { return ([BitConverter]::ToString($sha1.ComputeHash($Bytes))).Replace('-', '').ToLowerInvariant() }
    finally { $sha1.Dispose() }
}

function Read-PlainTextSecret([string] $Prompt) {
    $secure = Read-Host $Prompt -AsSecureString
    $pointer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
    try { return [Runtime.InteropServices.Marshal]::PtrToStringBSTR($pointer) }
    finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($pointer) }
}

Write-Host '[UCO2] coherence schema 流程启动。'
if (-not (Test-Path -LiteralPath $projectPath -PathType Container)) {
    Fail "未找到 Unity 项目目录：$projectPath"
}
if (-not (Test-Path -LiteralPath (Join-Path $projectPath 'ProjectSettings') -PathType Container)) {
    Fail "ProjectPath 不是 Unity 项目（缺少 ProjectSettings 文件夹）：$projectPath"
}
Assert-File $combinedPath 'combined.schema'
Assert-File $helperSource 'Unity 编辑器辅助程序'
if (-not $ProjectId) { $ProjectId = Read-Host '请输入 coherence 项目 ID' }
if (-not $ProjectToken) { $ProjectToken = Read-PlainTextSecret '请输入 coherence 项目令牌（Dashboard > Project > Settings）' }
if (-not $OrganizationId) { $OrganizationId = Read-Host '请输入 coherence 组织 ID（SDK 2.x 可直接回车跳过）' }
if (-not $ProjectId) { Fail '必须提供 coherence 项目 ID。' }
if (-not $ProjectToken) { Fail '必须提供 coherence 项目令牌。' }
# Not required here. Only the SDK 1.x upload API reads an organization; the 2.x
# API is Upload(projectId, projectToken, mode). PowerShell cannot tell which the
# installed SDK exposes, so let it through and let the Unity side fail with a
# precise message if the legacy path is actually taken.
if (-not $OrganizationId) {
    Write-Host '[UCO2] 未提供组织 ID。SDK 2.x 没问题；如果此 SDK 只有 1.x 上传 API，运行时会给出明确的报错。'
}

$unity = Find-Unity $UnityPath $projectPath
$gatheredPath = Join-Path $projectPath ($GatheredSchemaRelativePath -replace '/', '\')
$editorDir = Join-Path $projectPath 'Assets\Editor'
$helperDestination = Join-Path $editorDir 'Uco2CoherenceSchemaPipeline.cs'
$helperMeta = $helperDestination + '.meta'
$packageManifest = Join-Path $projectPath 'Packages\manifest.json'
$packageLock = Join-Path $projectPath 'Packages\packages-lock.json'
$runId = Get-Date -Format 'yyyyMMdd-HHmmss'
$backupRoot = Join-Path $projectPath (Join-Path '.uco2-schema-backups' $runId)
$packageLog = Join-Path $backupRoot 'unity-package-install.log'
$unityLog = Join-Path $backupRoot 'unity-schema-upload.log'
$manifestPath = Join-Path $backupRoot 'backup-manifest.json'

Assert-File $packageManifest 'Unity 包清单'
New-Item -ItemType Directory -Force -Path $backupRoot | Out-Null
$manifest = [ordered]@{ created = (Get-Date).ToUniversalTime().ToString('o'); files = @() }
$backups = @{}

foreach ($path in @($packageManifest, $packageLock, $gatheredPath, $helperDestination, $helperMeta)) {
    if (Test-Path -LiteralPath $path -PathType Leaf) {
        $backup = Backup-File $path $backupRoot $projectPath
        $backups[$path] = $backup
        $manifest.files += [ordered]@{ path = $path; backup = $backup }
        Write-Host "[UCO2] 已备份 $path -> $backup"
    } else {
        Write-Host "[UCO2] 将创建新文件：$path"
    }
}
$manifest | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $manifestPath -Encoding UTF8

$null = Install-CoherencePackage $packageManifest $CoherenceVersion
Invoke-Unity $unity @(
    '-batchmode', '-nographics', '-quit',
    '-projectPath', $projectPath,
    '-logFile', $packageLog
) '安装 coherence SDK/Hub' $packageLog

$toolkitPath = Find-ToolkitSchema $projectPath $ToolkitSchemaPath
Write-Host "[UCO2] coherence SDK 已安装；Toolkit.schema：$toolkitPath"

$combined = [IO.File]::ReadAllBytes($combinedPath)
$toolkit = [IO.File]::ReadAllBytes($toolkitPath)
$gathered = Get-GatheredBytes $combined $toolkit
$canonical = New-Object byte[] ($toolkit.Length + 1 + $gathered.Length)
[Array]::Copy($toolkit, 0, $canonical, 0, $toolkit.Length)
$canonical[$toolkit.Length] = 10
[Array]::Copy($gathered, 0, $canonical, $toolkit.Length + 1, $gathered.Length)
$expectedSha1 = Get-Sha1 $canonical
$expectedGatheredSha1 = Get-Sha1 $gathered

New-Item -ItemType Directory -Force -Path (Split-Path -Parent $gatheredPath) | Out-Null
New-Item -ItemType Directory -Force -Path $editorDir | Out-Null
[IO.File]::WriteAllBytes($gatheredPath, $gathered)
Copy-Item -LiteralPath $helperSource -Destination $helperDestination -Force

Write-Host "[UCO2] 已写入 $gatheredPath（$($gathered.Length) 字节）"
Write-Host "[UCO2] Toolkit + Gathered 的规范 SHA-1：$expectedSha1"
Write-Host "[UCO2] Unity 可执行文件：$unity"

$oldProjectId = $env:UCO2_COHERENCE_PROJECT_ID
$oldProjectToken = $env:UCO2_COHERENCE_PROJECT_TOKEN
$oldPortalToken = $env:COHERENCE_PORTAL_TOKEN
$oldOrganizationId = $env:UCO2_COHERENCE_ORGANIZATION_ID
$oldProjectName = $env:UCO2_COHERENCE_PROJECT_NAME
$oldBake = $env:UCO2_COHERENCE_BAKE
$oldSchema = $env:UCO2_COHERENCE_SCHEMA_PATH
$oldExpected = $env:UCO2_COHERENCE_EXPECTED_SHA1
try {
    $env:UCO2_COHERENCE_PROJECT_ID = $ProjectId
    $env:UCO2_COHERENCE_PROJECT_TOKEN = $ProjectToken
    $env:COHERENCE_PORTAL_TOKEN = $ProjectToken
    $env:UCO2_COHERENCE_ORGANIZATION_ID = $OrganizationId
    $env:UCO2_COHERENCE_PROJECT_NAME = $ProjectName
    $env:UCO2_COHERENCE_BAKE = if ($Bake) { '1' } else { '0' }
    $env:UCO2_COHERENCE_SCHEMA_PATH = $gatheredPath
    $env:UCO2_COHERENCE_EXPECTED_SHA1 = $expectedGatheredSha1

    Invoke-Unity $unity @(
        '-batchmode', '-nographics', '-quit',
        '-projectPath', $projectPath,
        '-executeMethod', 'Uco2CoherenceSchemaPipeline.Run',
        '-logFile', $unityLog
    ) '上传 coherence schema' $unityLog
    $log = [IO.File]::ReadAllText($unityLog)
    if ($log -notmatch 'UCO2_SCHEMA_PIPELINE:SUCCESS') {
        Fail "Unity 正常退出，但没有输出成功标记。请查看 $unityLog"
    }
    Write-Host '[UCO2] schema 烘焙与上传成功完成。'
} finally {
    $env:UCO2_COHERENCE_PROJECT_ID = $oldProjectId
    $env:UCO2_COHERENCE_PROJECT_TOKEN = $oldProjectToken
    $env:COHERENCE_PORTAL_TOKEN = $oldPortalToken
    $env:UCO2_COHERENCE_ORGANIZATION_ID = $oldOrganizationId
    $env:UCO2_COHERENCE_PROJECT_NAME = $oldProjectName
    $env:UCO2_COHERENCE_BAKE = $oldBake
    $env:UCO2_COHERENCE_SCHEMA_PATH = $oldSchema
    $env:UCO2_COHERENCE_EXPECTED_SHA1 = $oldExpected
    if (-not $KeepEditorHelper) {
        foreach ($temporaryPath in @($helperDestination, $helperMeta)) {
            if ($backups.ContainsKey($temporaryPath)) {
                Copy-Item -LiteralPath $backups[$temporaryPath] -Destination $temporaryPath -Force
                Write-Host "[UCO2] 已还原 $temporaryPath"
            } elseif (Test-Path -LiteralPath $temporaryPath -PathType Leaf) {
                Remove-Item -LiteralPath $temporaryPath -Force
                Write-Host "[UCO2] 已移除临时文件：$temporaryPath"
            }
        }
    }
}

Write-Host "[UCO2] 备份与日志：$backupRoot"
