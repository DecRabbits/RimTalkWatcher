# RimTalkWatcher 编译脚本
# 用法: .\compile.ps1 [-GameVersion 1.6|1.7]  默认 1.7
# 1.7 需要 .NET 10 SDK（已安装于 C:\Users\Administrator\.dotnet10）
# 1.6 需要 .NET Framework 4.8 时代的游戏文件（RimWorldWin64_Data\Managed），1.7 引擎迁移后该目录已不存在
param(
    [string]$GameVersion = "1.7"
)

$dotnet = "C:\Users\Administrator\.dotnet10\dotnet.exe"
$src = "E:\RimMod\RimTalkWatcher\Source\RimTalkWatcher.csproj"

Write-Host "=== Build RimTalkWatcher v$GameVersion ===" -ForegroundColor Cyan
& $dotnet build $src -c Release -p:GameVersion=$GameVersion
if ($LASTEXITCODE -eq 0) {
    $out = "E:\RimMod\RimTalkWatcher\$GameVersion\Assemblies\RimTalkWatcher.dll"
    $s = (Get-Item $out).Length
    Write-Host ("OK {0} -> {1:N0} bytes" -f $out, $s) -ForegroundColor Green
} else {
    Write-Host "Build failed" -ForegroundColor Yellow
}
