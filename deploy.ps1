# RimTalkWatcher 发布纪律脚本
# 用法: .\deploy.ps1 [-GameVersion 1.7|1.6]   默认 1.7（先跑 compile.ps1 再跑本脚本）
#
# 纪律：游戏目录只放玩家需要的文件（白名单），开发者文件出现即被清除（黑名单）。
# 幂等：重复执行结果一致；Assemblies 先清后拷，防止改名后旧 DLL 残留。
param(
    [string]$GameVersion = "1.7"
)

$ErrorActionPreference = "Stop"
$src = "E:\RimMod\RimTalkWatcher"
$dst = "D:\SteamLibrary\steamapps\common\RimWorld\Mods\RimTalkWatcher"

if (-not (Test-Path "$src\$GameVersion\Assemblies\RimTalkWatcher.dll")) {
    Write-Host "错误：$src\$GameVersion\Assemblies 里没有编译产物，先跑 compile.ps1" -ForegroundColor Red
    exit 1
}

# ── 1) 黑名单：清理游戏目录里的开发者文件（误同步进去也会被此步清掉）──
$devItems = @("Source", "Tools", "obj", ".git", ".gitignore", ".gitattributes",
              "OUTLINE.md", "compile.bat", "compile.ps1", "deploy.ps1", "*.user")
foreach ($p in $devItems) {
    $t = Join-Path $dst $p
    if (Test-Path $t) {
        Remove-Item $t -Recurse -Force
        Write-Host "PRUNE  $p" -ForegroundColor Yellow
    }
}
# pdb 调试符号不进游戏目录
foreach ($ver in @("1.7", "1.6")) {
    $pdbDir = "$dst\$ver\Assemblies"
    if (Test-Path $pdbDir) {
        $pdbs = Get-ChildItem $pdbDir -Filter *.pdb -ErrorAction SilentlyContinue
        if ($pdbs) { $pdbs | Remove-Item -Force; Write-Host "PRUNE  $ver/Assemblies/*.pdb" -ForegroundColor Yellow }
    }
}

# ── 2) 白名单：只同步玩家需要的 ──
# Assemblies：robocopy /MIR 镜像（自动清掉改名遗留的旧 DLL；/XF pdb 排除符号文件）
function Mirror-Assemblies([string]$ver) {
    $s = "$src\$ver\Assemblies"
    $d = "$dst\$ver\Assemblies"
    if (-not (Test-Path $s)) { return }
    New-Item $d -ItemType Directory -Force | Out-Null
    # /XF pdb+deps.json：引擎 ModAssemblyHandler 只 Assembly.LoadFrom 逐个 .dll，
    # 不读 deps.json（已反编译核实）——构建产物不进游戏目录
    robocopy $s $d /MIR /XF *.pdb *.deps.json /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) {
        Write-Host "错误：robocopy 镜像 $ver/Assemblies 失败（exit=$LASTEXITCODE）" -ForegroundColor Red
        exit 1
    }
    $global:LASTEXITCODE = 0
    # 双保险：镜像后若有 pdb/deps.json 漏网（/XF 只排除拷贝不删目标旧文件），单文件删除
    # 注意：-Include 无 -Recurse 时必须路径带 \* 通配；删除失败必须显式报错（不许静默）
    $leftovers = Get-ChildItem "$d\*" -Include *.pdb,*.deps.json -ErrorAction SilentlyContinue
    foreach ($lf in $leftovers) {
        Remove-Item $lf.FullName -Force -ErrorAction Stop
        Write-Host "PRUNE  $ver/Assemblies/$($lf.Name)" -ForegroundColor Yellow
    }
    Write-Host "SYNC   $ver/Assemblies" -ForegroundColor Green
}
Mirror-Assemblies $GameVersion
Mirror-Assemblies "1.6"

# 资源目录整体覆盖（覆盖不删除；改名遗留物可手动删或调整黑名单）
foreach ($dir in @("About", "Defs", "Languages", "Textures", "Data")) {
    if (Test-Path "$src\$dir") {
        Copy-Item "$src\$dir" $dst -Recurse -Force
        Write-Host "SYNC   $dir\" -ForegroundColor Green
    }
}
Copy-Item "$src\LoadFolders.xml" $dst -Force
Write-Host "SYNC   LoadFolders.xml" -ForegroundColor Green

# ── 3) 终检：列出游戏目录全部文件，肉眼扫一眼 ──
Write-Host "`n=== 游戏目录最终内容 ===" -ForegroundColor Cyan
Get-ChildItem $dst -Recurse -File |
    ForEach-Object { $_.FullName.Substring($dst.Length + 1) } |
    Sort-Object
Write-Host "DEPLOY OK (v$GameVersion)" -ForegroundColor Green
