# iMagPwn 驱动安装 · APP 调用版（全程无交互）
#
# 与服务端同目录的 install-driver.ps1 区别：
#   - 去掉所有 Read-Host（APP 调起时没有控制台可以按回车）
#   - 多控制器时不做选择题，直接报错让用户把设备插到 DFU 再试
#   - 输出统一成 [STEP]/[OK]/[ERR] 三种前缀，APP 逐行解析

[Console]::OutputEncoding = [Text.Encoding]::UTF8
$ErrorActionPreference = 'Continue'
$dir = Split-Path -Parent $MyInvocation.MyCommand.Path

function Step($m) { Write-Host "[STEP] $m" }
function Ok($m)   { Write-Host "[OK] $m" }
function Err($m)  { Write-Host "[ERR] $m" }

$id = [Security.Principal.WindowsIdentity]::GetCurrent()
if (-not (New-Object Security.Principal.WindowsPrincipal $id).IsInRole(
        [Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Err "需要管理员权限"
    exit 1
}

# ---------------- 1. 测试签名 ----------------
Step "检查测试签名"
$ts = (bcdedit /enum '{current}' | Select-String 'testsigning').ToString()
if ($ts -match 'Yes') {
    Ok "测试签名已开启"
} else {
    bcdedit /set testsigning on | Out-Null
    if ($LASTEXITCODE -eq 0) {
        Err "已打开测试签名，需要重启电脑后重试"
    } else {
        Err "打开测试签名失败，请先关闭 BIOS 里的 Secure Boot"
    }
    exit 2
}

# ---------------- 2. 证书 ----------------
Step "安装证书"
$cerThumb = '9CDFB2AF039E896F7CA853FDF76454D2A594F63D'
$cer = Join-Path $dir 'imagxhci.cer'
if (Test-Path $cer) {
    Import-Certificate -FilePath $cer -CertStoreLocation 'Cert:\LocalMachine\Root' | Out-Null
    Import-Certificate -FilePath $cer -CertStoreLocation 'Cert:\LocalMachine\TrustedPublisher' | Out-Null
    Ok "证书已导入"
} else {
    $c = Get-ChildItem Cert:\LocalMachine\My -ErrorAction SilentlyContinue |
         Where-Object { $_.Thumbprint -eq $cerThumb }
    if ($c) {
        $tmp = Join-Path $env:TEMP 'imagxhci.cer'
        Export-Certificate -Cert $c -FilePath $tmp | Out-Null
        Import-Certificate -FilePath $tmp -CertStoreLocation 'Cert:\LocalMachine\Root' | Out-Null
        Import-Certificate -FilePath $tmp -CertStoreLocation 'Cert:\LocalMachine\TrustedPublisher' | Out-Null
        Ok "证书已从本机证书库导入"
    } else {
        Err "找不到证书，驱动无法加载"
        exit 3
    }
}

# ---------------- 3. 注册驱动包 ----------------
Step "注册驱动包"
$sysDst = 'C:\Windows\System32\drivers\imagxhci.sys'
Copy-Item (Join-Path $dir 'imagxhci.sys') $sysDst -Force -ErrorAction SilentlyContinue
if (-not $?) {
    # 正在被占用（旧版还在跑）：先禁用节点再替换
    Get-PnpDevice -PresentOnly -ErrorAction SilentlyContinue |
        Where-Object { $_.FriendlyName -like '*Imag xHCI*' } |
        ForEach-Object { Disable-PnpDevice -InstanceId $_.InstanceId -Confirm:$false -ErrorAction SilentlyContinue }
    Start-Sleep -Seconds 2
    Copy-Item (Join-Path $dir 'imagxhci.sys') $sysDst -Force -ErrorAction SilentlyContinue
}
pnputil /add-driver (Join-Path $dir 'imagxhci.inf') /install 2>&1 | Out-Null
Ok "驱动包已注册"

# ---------------- 4. 定位控制器 ----------------
Step "定位控制器"
function Get-ParentChain([string]$instance) {
    $chain = @()
    $cur = $instance
    for ($i = 0; $i -lt 12 -and $cur; $i++) {
        $chain += $cur
        if ($cur -like 'PCI\*') { break }
        $cur = (Get-PnpDeviceProperty -InstanceId $cur -KeyName 'DEVPKEY_Device_Parent' -ErrorAction SilentlyContinue).Data
    }
    return $chain
}

$target = $null

# 已经接管过（重启后再跑会走这里）
Get-PnpDevice -PresentOnly -Class USB -ErrorAction SilentlyContinue |
    Where-Object { $_.InstanceId -like 'PCI\*' } | ForEach-Object {
        $sv = (Get-PnpDeviceProperty -InstanceId $_.InstanceId -KeyName 'DEVPKEY_Device_Service' -ErrorAction SilentlyContinue).Data
        if ($sv -eq 'imagxhci' -and -not $target) { $target = $_.InstanceId }
    }
if ($target) { Ok "已接管的控制器：$target" }

# 顺着 Apple 设备的父链找
if (-not $target) {
    $apple = Get-PnpDevice -PresentOnly -ErrorAction SilentlyContinue |
             Where-Object { $_.InstanceId -like 'USB\VID_05AC&PID_12*' } | Select-Object -First 1
    if ($apple) {
        Ok "发现 Apple 设备：$($apple.InstanceId)"
        $pci = Get-ParentChain $apple.InstanceId | Where-Object { $_ -like 'PCI\*' } | Select-Object -First 1
        if ($pci) { $target = $pci; Ok "所在控制器：$target" }
    }
}

# 只有唯一控制器时直接用
if (-not $target) {
    $ctrls = @(Get-PnpDevice -PresentOnly -Class USB -ErrorAction SilentlyContinue |
               Where-Object { $_.InstanceId -like 'PCI\*' -and $_.FriendlyName -notmatch 'I2C|Serial|Hub' })
    if ($ctrls.Count -eq 1) {
        $target = $ctrls[0].InstanceId
        Ok "本机只有一个控制器：$target"
    }
}

if (-not $target) {
    Err "无法确定 USB 控制器，请把设备接好并进入 DFU 后重试"
    exit 4
}

# ---------------- 5. 绑定 ----------------
Step "接管控制器"
$svcNow = (Get-PnpDeviceProperty -InstanceId $target -KeyName 'DEVPKEY_Device_Service' -ErrorAction SilentlyContinue).Data
if ($svcNow -eq 'imagxhci') {
    Ok "已经由 iMag 驱动接管"
} else {
    $hwid = (Get-PnpDeviceProperty -InstanceId $target -KeyName 'DEVPKEY_Device_HardwareIds' -ErrorAction SilentlyContinue).Data |
            Select-Object -First 1
    if (-not $hwid) { Err "取不到硬件 ID"; exit 5 }
    & (Join-Path $dir 'forcebind.exe') $hwid (Join-Path $dir 'imagxhci.inf') | Out-Null
    if ($LASTEXITCODE -ne 0) { Err "绑定失败"; exit 6 }
    Ok "绑定完成"
}

sc.exe start ImagXhci 2>&1 | Out-Null
Start-Sleep -Seconds 1

if (Test-Path '\\.\ImagXhci') {
    Ok "驱动已就绪"
    exit 0
}

Err "驱动已安装，需要重启电脑后生效"
exit 7
