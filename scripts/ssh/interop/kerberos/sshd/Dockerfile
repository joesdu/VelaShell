# SPDX-License-Identifier: MIT
# Copyright 2026 VelaShell Labs
#
# 真的 OpenSSH sshd，开 GSSAPIAuthentication，用 KDC 导出的 keytab 当 host/sshd.velashell.test。
# 用户 velashell 只能经 Kerberos 登录（口令与公钥都关了），验的就是 gssapi-with-mic 这一条路。

FROM debian:bookworm-slim

RUN apt-get update \
 && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends openssh-server krb5-user \
 && rm -rf /var/lib/apt/lists/* \
 && mkdir -p /run/sshd \
 && useradd -m -s /bin/sh velashell

COPY krb5.conf /etc/krb5.conf

RUN printf '%s\n' \
    'Port 22' \
    'PermitRootLogin no' \
    'PasswordAuthentication no' \
    'KbdInteractiveAuthentication no' \
    'PubkeyAuthentication no' \
    'GSSAPIAuthentication yes' \
    'GSSAPICleanupCredentials yes' \
    'GSSAPIStrictAcceptorCheck yes' \
    'LogLevel DEBUG1' \
    > /etc/ssh/sshd_config.d/velashell-kerberos.conf

COPY sshd/entrypoint.sh /usr/local/bin/entrypoint.sh
RUN sed -i 's/\r$//' /usr/local/bin/entrypoint.sh && chmod +x /usr/local/bin/entrypoint.sh

EXPOSE 22
ENTRYPOINT ["/usr/local/bin/entrypoint.sh"]
