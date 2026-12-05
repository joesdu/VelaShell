#!/bin/bash
# SPDX-License-Identifier: MIT
# Copyright 2026 VelaShell Labs
#
# kinit 拿到用户票据，然后只跑 KerberosInteropTests。仓库以只读方式挂在 /src，构建产物放 /artifacts。

set -e

# 等 sshd 起来（它要先等 KDC 导出 keytab）。
for i in $(seq 1 60); do
    if (echo > /dev/tcp/sshd.velashell.test/22) 2>/dev/null; then break; fi
    sleep 1
done

echo velashell | kinit velashell@VELASHELL.TEST
klist

export VELASHELL_SSH_KRB5_INTEROP=1
export VELASHELL_SSH_KRB5_HOST=sshd.velashell.test
export VELASHELL_SSH_KRB5_USER=velashell
export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_NOLOGO=1

exec dotnet test /src/tests/VelaShell.Ssh.Tests/VelaShell.Ssh.Tests.csproj \
    -c Debug \
    --artifacts-path /artifacts \
    --filter "FullyQualifiedName~KerberosInteropTests" \
    --logger "console;verbosity=detailed"
