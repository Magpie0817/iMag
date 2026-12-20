# 示例插件动作：由宿主以 `powershell -File actions\hello.ps1 --source=index.html` 方式调用
# 环境变量：
#   IMAG_PLUGIN_ID / IMAG_PLUGIN_DIR / IMAG_PLUGIN_VERSION / IMAG_DATA_DIR
#   IMAG_DEVICE_JSON  （当前设备快照 JSON，无设备时为 null）
#   IMAG_APP_VERSION
# 输出按 UTF-8 写给宿主，宿主原样显示在插件页面的输出区。
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$ErrorActionPreference = 'Stop'

Write-Output ("插件: {0} {1}" -f $env:IMAG_PLUGIN_ID, $env:IMAG_PLUGIN_VERSION)
Write-Output ("插件目录: {0}" -f $env:IMAG_PLUGIN_DIR)
Write-Output ("数据目录: {0}" -f $env:IMAG_DATA_DIR)
Write-Output ("iMag 版本: {0}" -f $env:IMAG_APP_VERSION)
Write-Output ("参数: {0}" -f ($args -join ' '))

$deviceJson = $env:IMAG_DEVICE_JSON
if ($deviceJson -and $deviceJson -ne 'null') {
    $d = $deviceJson | ConvertFrom-Json
    Write-Output ("当前设备: {0}（{1}，iOS {2}）" -f $d.name, $d.productType, $d.iosVersion)
} else {
    Write-Output "当前没有连接设备"
}

# 把运行记录写到插件数据目录（IMAG_DATA_DIR）
$stamp = Get-Date -Format 'yyyy-MM-dd HH:mm:ss'
Add-Content -Path (Join-Path $env:IMAG_DATA_DIR 'hello.log') -Value ("{0} ping by {1}" -f $stamp, ($args -join ' ')) -Encoding UTF8

Write-Output "完成：Hello from plugin!"
