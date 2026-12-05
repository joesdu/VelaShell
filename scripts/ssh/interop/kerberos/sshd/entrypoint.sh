#!/bin/sh
# SPDX-License-Identifier: MIT
# Copyright 2026 VelaShell Labs
#
# 等 KDC 把 keytab 导出到共享卷，装成 /etc/krb5.keytab，然后前台跑 sshd。

set -e

for i in $(seq 1 60); do
    [ -s /shared/sshd.keytab ] && break
    sleep 1
done
[ -s /shared/sshd.keytab ] || { echo "KDC 没有导出 keytab" >&2; exit 1; }

cp /shared/sshd.keytab /etc/krb5.keytab
chmod 600 /etc/krb5.keytab
ssh-keygen -A

# -e：日志走 stderr，docker logs 里直接看得到 GSSAPI 的失败原因。
exec /usr/sbin/sshd -D -e
