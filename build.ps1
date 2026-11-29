# 八荒工具箱 —— 一键编译并安装
# 用法: powershell -ExecutionPolicy Bypass -File .\build.ps1
#       powershell -ExecutionPolicy Bypass -File .\build.ps1 -Game "D:\...\鬼谷八荒"

param(
    [string]$Game = 'D:\SteamLibrary\steamapps\common\鬼谷八荒',
    [switch]$Install
)

$ErrorActionPreference = 'Stop'
$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
$Key = Join-Path $Root 'src\GGBHToolbox\ModMain.cs'
$Out = Join-Path $Root 'out\GGBH_Toolbox.dll'
$Csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$Managed = Join-Path $Game 'MelonLoader\Managed'

if (-not (Test-Path $Game)) { throw "游戏目录不存在: $Game" }
if (-not (Test-Path $Csc)) { throw "找不到 csc.exe: $Csc" }
if (-not (Test-Path $Key)) { throw "找不到源码: $Key" }

New-Item -ItemType Directory -Force -Path (Join-Path $Root 'refs'), (Join-Path $Root 'refs_fixed'), (Join-Path $Root 'out') | Out-Null

# ---- 1. 准备引用程序集 ----
$need = @(
    'MelonLoader.dll', '0Harmony.dll',
    'UnityEngine.dll', 'UnityEngine.CoreModule.dll', 'UnityEngine.InputLegacyModule.dll',
    'UnityEngine.IMGUIModule.dll', 'UnityEngine.UI.dll', 'UnityEngine.TextRenderingModule.dll',
    'UnityEngine.PhysicsModule.dll',
    'UnhollowerBaseLib.dll', 'UnhollowerRuntimeLib.dll',
    'Assembly-CSharp.dll', 'Assembly-CSharp-firstpass.dll',
    'Il2Cppmscorlib.dll', 'Il2CppSystem.dll', 'Il2CppSystem.Core.dll',
    'Newtonsoft.Json.dll'
)

$refsDir = Join-Path $Root 'refs'
if (-not (Test-Path (Join-Path $refsDir 'Assembly-CSharp.dll'))) {
    Write-Host '[1/4] 复制引用程序集...'
    foreach ($n in $need) {
        $src = Join-Path $Managed $n
        if (-not (Test-Path $src)) { $src = Join-Path (Join-Path $Game 'MelonLoader') $n }
        if (-not (Test-Path $src)) { throw "缺少程序集: $n" }
        Copy-Item -LiteralPath $src -Destination (Join-Path $refsDir $n) -Force
    }
    Copy-Item -LiteralPath (Join-Path $Managed 'Mono.Cecil.dll') -Destination (Join-Path $refsDir 'Mono.Cecil.dll') -Force
    Copy-Item -LiteralPath (Join-Path $Game 'MelonLoader\Mono.Cecil.dll') -Destination (Join-Path $Root 'out\Mono.Cecil.dll') -Force -ErrorAction SilentlyContinue
} else {
    Write-Host '[1/4] 引用程序集已存在，跳过复制'
}

# ---- 2. 用 Cecil 规范化元数据（旧版 csc 读不了部分 Unity 互操作程序集）----
$fixedDir = Join-Path $Root 'refs_fixed'
$fixerExe = Join-Path $Root 'out\fixer.exe'
if (-not (Test-Path (Join-Path $fixedDir 'Assembly-CSharp.dll'))) {
    Write-Host '[2/4] 规范化元数据...'
    if (-not (Test-Path $fixerExe)) {
        & $Csc /nologo /target:exe /out:$fixerExe "/r:$refsDir\Mono.Cecil.dll" (Join-Path $Root 'src\Fixer.cs') | Out-Null
        Copy-Item -LiteralPath (Join-Path $refsDir 'Mono.Cecil.dll') -Destination (Join-Path $Root 'out\Mono.Cecil.dll') -Force
    }
    Get-ChildItem $refsDir -Filter *.dll | Where-Object { $_.Name -ne 'Mono.Cecil.dll' } | ForEach-Object {
        & $fixerExe $_.FullName (Join-Path $fixedDir $_.Name) | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "规范化失败: $($_.Name)" }
    }
} else {
    Write-Host '[2/4] 元数据已规范化，跳过'
}

# ---- 3. 编译 ----
Write-Host '[3/4] 编译 ModMain.cs...'
$refs = Get-ChildItem $fixedDir -Filter *.dll | Where-Object { $_.Name -ne 'Mono.Cecil.dll' } | ForEach-Object { "/r:`"$($_.FullName)`"" }
$refs += '/r:System.dll'
$log = & $Csc /nologo /target:library /optimize+ /out:$Out $refs $Key 2>&1
if ($LASTEXITCODE -ne 0) { $log | ForEach-Object { Write-Host $_ }; throw '编译失败' }
Write-Host ("       -> " + $Out + " (" + (Get-Item $Out).Length + " bytes)")

# 把图鉴数据内联进控制台，产出唯一的 HTML
$tpl = Join-Path $Root 'dist\八荒控制台.html'
$dat = Join-Path $Root 'dist\catalog_data.js'
$htmlSrc = $tpl
$htmlOut = Join-Path $Root 'out\八荒控制台.html'

if ((Test-Path $tpl) -and (Test-Path $dat)) {
    $t = Get-Content -LiteralPath $tpl -Raw -Encoding UTF8
    $d = Get-Content -LiteralPath $dat -Raw -Encoding UTF8
    $t = $t.Replace('/*__CATALOG__*/', $d)
    [System.IO.File]::WriteAllText($htmlOut, $t, (New-Object System.Text.UTF8Encoding($false)))
    Write-Host ('       -> ' + $htmlOut + ' (' + (Get-Item $htmlOut).Length + ' bytes, 含图鉴数据)')
}
elseif (Test-Path $tpl) {
    Copy-Item -LiteralPath $tpl -Destination $htmlOut -Force
    Write-Host '      （未找到 dist\catalog_data.js，页面不含离线图鉴数据）'
}
else {
    Write-Host '      （未找到 dist\八荒控制台.html，跳过页面构建）'
}

# ---- 4. 安装（需要显式加 -Install）----
if ($Install) {
    $mods = Join-Path $Game 'Mods'
    New-Item -ItemType Directory -Force -Path $mods | Out-Null
    Copy-Item -LiteralPath $Out -Destination (Join-Path $mods 'GGBH_Toolbox.dll') -Force
    if (Test-Path $htmlOut) { Copy-Item -LiteralPath $htmlOut -Destination (Join-Path $mods '八荒控制台.html') -Force }
    Write-Host ('[4/4] 已安装 -> ' + (Join-Path $mods 'GGBH_Toolbox.dll'))
    if (Test-Path $htmlOut) { Write-Host ('      已安装 -> ' + (Join-Path $mods '八荒控制台.html')) }
    Write-Host '完成。启动游戏后打开 http://127.0.0.1:47653/ 或双击 八荒控制台.html。'
} else {
    Write-Host '[4/4] 只编译，未安装。产物：'
    Write-Host ('      ' + $Out)
    if (Test-Path $htmlOut) { Write-Host ('      ' + $htmlOut + '  <- 直接双击就能预览界面') }
    Write-Host '      确认无误后加 -Install 再执行：powershell -ExecutionPolicy Bypass -File .\build.ps1 -Install'
}
