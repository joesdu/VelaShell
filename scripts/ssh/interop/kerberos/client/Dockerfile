# SPDX-License-Identifier: MIT
# Copyright 2026 VelaShell Labs
#
# 跑客户端那一侧的容器：.NET 11 SDK + MIT Kerberos 客户端库与工具（kinit）。
# Windows 主机拿不到 MIT 域的票据，所以 KerberosInteropTests 在这里跑；BCL 的 NegotiateAuthentication 在 Linux 上走 libgssapi_krb5。

FROM mcr.microsoft.com/dotnet/sdk:11.0

RUN apt-get update \
 && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends krb5-user libgssapi-krb5-2 \
 && rm -rf /var/lib/apt/lists/*

COPY krb5.conf /etc/krb5.conf
COPY client/run-test.sh /usr/local/bin/run-test.sh
RUN sed -i 's/\r$//' /usr/local/bin/run-test.sh && chmod +x /usr/local/bin/run-test.sh

ENTRYPOINT ["/usr/local/bin/run-test.sh"]
