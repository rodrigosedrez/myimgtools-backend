#!/bin/sh
set -e

USER="${RABBITMQ_DEFAULT_USER:-myimgtools}"
PASS="${RABBITMQ_DEFAULT_PASS:-myimgtools_rabbit_pass}"

cat <<EOF > /etc/rabbitmq/rabbitmq.conf
loopback_users.guest = false
default_user = ${USER}
default_pass = ${PASS}
listeners.tcp.default = 5672
management.tcp.port = 15672
EOF

chown -R rabbitmq:rabbitmq /var/lib/rabbitmq /etc/rabbitmq
exec su -s /bin/sh rabbitmq -c "exec /usr/sbin/rabbitmq-server"
