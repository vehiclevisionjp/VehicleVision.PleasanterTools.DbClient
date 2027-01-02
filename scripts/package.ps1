param([string]$Version = '')
# NuGet パッケージとライセンスを含む配布物を生成する。
$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path $PSScriptRoot -Parent
$packageRoot = Join-Path $repoRoot ('artifacts/package-' + [Guid]::NewGuid().ToString('N'))
$appDirectory = Join-Path $packageRoot 'app'
$project = Join-Path $repoRoot 'src/VehicleVision.PleasanterTools.DbClient.Core/VehicleVision.PleasanterTools.DbClient.Core.csproj'
$versionArguments = @()
[xml]$props = Get-Content -LiteralPath (Join-Path $repoRoot 'Directory.Build.props') -Raw
$zipVersion = if ($Version) { $Version } else { $props.SelectSingleNode('//VersionPrefix').InnerText.Trim() }
$zipName = "VehicleVision.PleasanterTools.DbClient-$zipVersion-portable.zip"
if ($Version) { $versionArguments = @("-p:Version=$Version") }
dotnet pack $project -c Release --no-restore -o $appDirectory @versionArguments
if ($LASTEXITCODE -ne 0) { throw '配布物の生成に失敗しました。' }
$documents = @('LICENSE', 'LICENSING.md', 'LICENSE-COMMERCIAL.md', 'NOTICE', 'README.md')
foreach ($file in $documents) {
    Copy-Item -LiteralPath (Join-Path $repoRoot $file) -Destination $appDirectory
}
$commit = git -C $repoRoot rev-parse HEAD
if ($LASTEXITCODE -ne 0) { throw 'ソースのコミットを確認できません。' }
Set-Content -LiteralPath (Join-Path $appDirectory 'BUILD.txt') -Value @(
    "Commit: $commit", "Source: https://github.com/vehiclevisionjp/VehicleVision.PleasanterTools.DbClient/tree/$commit"
) -Encoding utf8
$packages = @(Get-ChildItem -LiteralPath $appDirectory -File -Filter 'VehicleVision.PleasanterTools.DbClient.*.nupkg')
if ($packages.Count -ne 1) { throw 'DbClient の NuGet パッケージが一つだけ必要です。' }
$allowedFiles = $documents + @('BUILD.txt', $packages[0].Name)
$entries = Get-ChildItem -LiteralPath $appDirectory -Force
if ($entries.PSIsContainer -contains $true -or (Compare-Object $allowedFiles $entries.Name -CaseSensitive)) {
    throw '配布 ZIP の内容が許可リストと一致しません。'
}
$zipPath = Join-Path $packageRoot $zipName
[System.IO.Compression.ZipFile]::CreateFromDirectory($appDirectory, $zipPath)
$checksumPath = "$zipPath.sha256"
$checksum = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -LiteralPath $checksumPath -Value "$checksum  $zipName" -Encoding utf8NoBOM
if ($env:GITHUB_OUTPUT) { Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value @("directory=$appDirectory", "zip=$zipPath", "checksum=$checksumPath") -Encoding utf8 }
Write-Output "配布 ZIP: $zipPath"
