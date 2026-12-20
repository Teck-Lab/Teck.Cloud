# Session-only variant of the foundation topology. Never put passwords in argv.
set -eu
umask 077
conf=/tmp/commerce.conf
printf 'bind 0.0.0.0\nport %s\nrequirepass %s\n' "${REDIS_PORT:-6379}" "$REDIS_PASSWORD" > "$conf"
if [ "$REDIS_ROLE" = sentinel ]; then
  cat >> "$conf" <<EOF
port 26379
sentinel resolve-hostnames yes
sentinel announce-hostnames yes
sentinel monitor teck $REDIS_ADVERTISED_HOST $REDIS_PRIMARY_PORT 2
sentinel auth-pass teck $REDIS_PASSWORD
sentinel sentinel-pass $REDIS_PASSWORD
sentinel announce-ip $REDIS_ADVERTISED_HOST
sentinel announce-port $REDIS_ADVERTISED_PORT
sentinel down-after-milliseconds teck 3000
sentinel failover-timeout teck 15000
sentinel parallel-syncs teck 1
EOF
  exec redis-server "$conf" --sentinel
fi
cat >> "$conf" <<EOF
masterauth $REDIS_PASSWORD
replica-announce-ip $REDIS_ADVERTISED_HOST
replica-announce-port $REDIS_ADVERTISED_PORT
save ""
appendonly no
EOF
if [ "$REDIS_ROLE" = replica ]; then
  printf 'replicaof %s %s\n' "$REDIS_ADVERTISED_HOST" "$REDIS_PRIMARY_PORT" >> "$conf"
fi
exec redis-server "$conf"
