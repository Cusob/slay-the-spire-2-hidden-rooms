param(
    [string]$GamePath = 'D:\steam\steamapps\common\Slay the Spire 2',
    [string]$Dotnet
)

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'SpireHiddenRooms.csproj'
if (!$Dotnet) {
    $localDotnet = Join-Path $PSScriptRoot '.tools\dotnet\dotnet.exe'
    $Dotnet = if (Test-Path -LiteralPath $localDotnet) { $localDotnet } else { 'dotnet' }
}

& $Dotnet build $project -c Release --nologo "-p:GamePath=$GamePath"
if ($LASTEXITCODE -ne 0) { throw 'The mod build failed.' }

$workshop = Join-Path $PSScriptRoot 'workshop'
$image = Join-Path $workshop 'image.png'
if ((Get-Item -LiteralPath $image).Length -ge 1MB) { throw 'Workshop image.png must be under 1 MB.' }

$package = Join-Path $PSScriptRoot 'dist\SpireHiddenRooms-Workshop'
$content = Join-Path $package 'content\SpireHiddenRooms'
New-Item -ItemType Directory -Force -Path $content | Out-Null
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'bin\Release\net9.0\SpireHiddenRooms.dll'),
    (Join-Path $PSScriptRoot 'SpireHiddenRooms.json') -Destination $content -Force
Copy-Item -LiteralPath (Join-Path $workshop 'workshop.json'),$image -Destination $package -Force

$archive = "$package.zip"
Compress-Archive -LiteralPath (Join-Path $package 'content'),(Join-Path $package 'workshop.json'),
    (Join-Path $package 'image.png') -DestinationPath $archive -Force
Write-Output "Workshop workspace: $package"
Write-Output "Workshop archive:   $archive"
