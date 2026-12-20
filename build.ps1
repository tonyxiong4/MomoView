# 桃映 MomoView 重新发布脚本（Windows 上运行）
# 前提：装好 .NET 10 SDK；把 libmpv-2.dll 放到本目录 native\ 下
#       （从 zhongfly/mpv-winbuild 的 mpv-dev-lgpl-x86_64 压缩包里取，不要 v3 版）
# 用法：在本目录打开 PowerShell，运行 .\build.ps1
# 产物：publish\MomoView\ 整个文件夹即便携版，拷到 D 盘双击 MomoView.exe

$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
$out = Join-Path $root "publish\MomoView"

if (-not (Test-Path (Join-Path $root "native\libmpv-2.dll"))) {
    Write-Error "缺少 native\libmpv-2.dll：请从 https://github.com/zhongfly/mpv-winbuild/releases 下载 mpv-dev-lgpl-x86_64（非 v3）压缩包，取出 libmpv-2.dll 放到 native\ 下。"
}

dotnet publish (Join-Path $root "MomoView.csproj") `
    -c Release -r win-x64 --self-contained true `
    -p:PublishReadyToRun=true -p:DebugType=None -p:DebugSymbols=false `
    -o $out

Copy-Item (Join-Path $root "native\libmpv-2.dll") $out -Force
Copy-Item (Join-Path $out "docs\使用说明.txt") $out -Force
Get-ChildItem $out -Filter *.pdb | Remove-Item -Force

$size = (Get-ChildItem $out -Recurse | Measure-Object Length -Sum).Sum / 1MB
Write-Host ("完成：{0}，共 {1:N0} MB" -f $out, $size)
