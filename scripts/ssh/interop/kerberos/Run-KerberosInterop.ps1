#Requires -Version 7.0
<#
.SYNOPSIS
    起 Kerberos 互操作靶场（MIT KDC + 带 keytab 的 OpenSSH sshd），在 Linux 容器里 kinit 之后跑 KerberosInteropTests。

.DESCRIPTION
    gssapi-with-mic（velashell-docs/zh/ssh/spec/04 §10）要真的 KDC、真的 sshd 与一张真票据才验得了。
    Windows 主机拿不到 MIT 域的票据，所以客户端也放进容器：.NET 11 SDK + krb5-user，仓库只读挂进去，
    产物与 NuGet 缓存放在命名卷里（不碰工作区的 bin / obj）。

    退出码就是 dotnet test 的退出码。

.PARAMETER KeepRunning
    跑完不拆靶场（排查 sshd 日志用：docker compose -p velashell-krb5-interop logs sshd）。

.EXAMPLE
    pwsh scripts/ssh/interop/kerberos/Run-KerberosInterop.ps1
#>
[CmdletBinding()]
param(
    [switch]$KeepRunning
)

$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$repo = (Resolve-Path (Join-Path $here '../../../..')).Path
$compose = Join-Path $here 'docker-compose.yml'

$env:VELASHELL_REPO = $repo
try {
    Write-Host "==> 构建并启动 KDC 与 sshd" -ForegroundColor Cyan
    docker compose -f $compose up -d --build kdc sshd
    if ($LASTEXITCODE -ne 0) { throw "docker compose up 失败（$LASTEXITCODE）" }

    Write-Host "==> 在客户端容器里 kinit 并跑 KerberosInteropTests" -ForegroundColor Cyan
    docker compose -f $compose run --rm --build client
    $code = $LASTEXITCODE

    if ($code -ne 0) {
        Write-Host "==> sshd 日志（最后 60 行）" -ForegroundColor Yellow
        docker compose -f $compose logs --tail 60 sshd
    }
    exit $code
}
finally {
    if (-not $KeepRunning) {
        docker compose -f $compose down -v --remove-orphans | Out-Null
    }
}
