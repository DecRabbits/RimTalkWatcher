@echo off
REM RimTalkWatcher 编译脚本
REM 用法: compile.bat [1.6|1.7]  默认 1.7
REM 1.7 需要 .NET 10 SDK（已安装于 C:\Users\Administrator\.dotnet10）
REM 1.6 需要 .NET Framework 4.8 时代的游戏文件（RimWorldWin64_Data\Managed），1.7 引擎迁移后该目录已不存在

set DOTNET=C:\Users\Administrator\.dotnet10\dotnet.exe
set SRC_DIR=E:\RimMod\RimTalkWatcher\Source
set VER=%1
if "%VER%"=="" set VER=1.7

"%DOTNET%" build "%SRC_DIR%\RimTalkWatcher.csproj" -c Release -p:GameVersion=%VER%
echo Exit code: %ERRORLEVEL%
