#!/bin/sh
# SPDX-License-Identifier: MIT
# Copyright 2026 VelaShell Labs
#
# 建域、建主体、把 sshd 的 keytab 导出到共享卷，然后前台跑 KDC。

set -e

REALM=VELASHELL.TEST
SHARED=/shared

mkdir -p /etc/krb5kdc "$SHARED"
cat > /etc/krb5kdc/kdc.conf <<EOF
[kdcdefaults]
    kdc_ports = 88
    kdc_tcp_ports = 88

[realms]
    $REALM = {
        database_name = /var/lib/krb5kdc/principal
        acl_file = /etc/krb5kdc/kadm5.acl
        key_stash_file = /etc/krb5kdc/stash
        max_life = 10h 0m 0s
        max_renewable_life = 7d 0h 0m 0s
        supported_enctypes = aes256-cts-hmac-sha1-96:normal aes128-cts-hmac-sha1-96:normal
    }
EOF
echo "*/admin@$REALM *" > /etc/krb5kdc/kadm5.acl

if [ ! -f /var/lib/krb5kdc/principal ]; then
    kdb5_util create -s -r "$REALM" -P velashell-master
fi

kadmin.local -q "addprinc -pw velashell velashell@$REALM" || true
kadmin.local -q "addprinc -randkey host/sshd.velashell.test@$REALM" || true

rm -f "$SHARED/sshd.keytab"
kadmin.local -q "ktadd -k $SHARED/sshd.keytab host/sshd.velashell.test@$REALM"
chmod 644 "$SHARED/sshd.keytab"
echo "keytab ready: $SHARED/sshd.keytab"

exec krb5kdc -n
