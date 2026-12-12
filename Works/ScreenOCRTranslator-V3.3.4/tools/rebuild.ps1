param([string]$Output)
$ErrorActionPreference='Stop'
$taskRoot=Split-Path $PSScriptRoot
if(!$Output){$Output=Join-Path $taskRoot 'bin\rebuild'}
$project=Join-Path $taskRoot 'ScreenOCRTranslator.csproj'
dotnet restore $project -r win-x64 --nologo
if($LASTEXITCODE -ne 0){exit $LASTEXITCODE}
dotnet publish $project --no-restore -c Release -o $Output --nologo -p:UseSharedCompilation=false
if($LASTEXITCODE -ne 0){exit $LASTEXITCODE}
Get-FileHash -LiteralPath (Join-Path $Output 'ScreenOCRTranslator.exe') -Algorithm SHA256
