# SPDX-License-Identifier: MIT
# Copyright 2026 VelaShell Labs
#
# MIT Kerberos KDC：域 VELASHELL.TEST，一个用户主体与 sshd 的服务主体 host/sshd.velashell.test。
# 只为互操作测试存在 —— 主密码与用户口令都是写死的。

FROM debian:bookworm-slim

RUN apt-get update \
 && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends krb5-kdc krb5-admin-server \
 && rm -rf /var/lib/apt/lists/*

COPY krb5.conf /etc/krb5.conf
COPY kdc/entrypoint.sh /usr/local/bin/entrypoint.sh
RUN sed -i 's/\r$//' /usr/local/bin/entrypoint.sh && chmod +x /usr/local/bin/entrypoint.sh

EXPOSE 88/tcp 88/udp
ENTRYPOINT ["/usr/local/bin/entrypoint.sh"]
