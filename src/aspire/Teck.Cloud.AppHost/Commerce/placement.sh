set -eu
cp /opt/placement/server.* /var/lib/postgresql/
chmod 600 /var/lib/postgresql/server.key
if [ "$TARGET" = standby ]; then
  export PGPASSWORD="$REPLICATION_PASSWORD" PGSSLMODE=verify-full PGSSLROOTCERT=/opt/placement/ca.crt
  until pg_isready -h dedicated -U replicator; do sleep 1; done
  pg_basebackup -h dedicated -U replicator -D "$PGDATA" -Fp -Xs -R
else
  printf '%s\n' "$POSTGRES_PASSWORD" | initdb --username=postgres --auth-host=scram-sha-256 --auth-local=trust --pwfile=/dev/stdin
  pg_ctl -o "-c listen_addresses=''" -w start
  createdb -U postgres placement
  psql -v ON_ERROR_STOP=1 --username postgres --dbname placement <<'SQL'
\getenv reader MARKER_PASSWORD
\getenv replica REPLICATION_PASSWORD
CREATE ROLE marker LOGIN PASSWORD :'reader';
CREATE SCHEMA teck_commerce;
CREATE TABLE teck_commerce.placement_binding (
  tenant_id uuid NOT NULL, order_id uuid NOT NULL, subscription_id uuid NOT NULL,
  placement_id text NOT NULL, PRIMARY KEY (tenant_id, order_id, subscription_id));
GRANT USAGE ON SCHEMA teck_commerce TO marker;
GRANT SELECT ON teck_commerce.placement_binding TO marker;
CREATE ROLE replicator REPLICATION LOGIN PASSWORD :'replica';
SQL
  printf 'hostssl replication replicator all scram-sha-256\n' >> "$PGDATA/pg_hba.conf"
  printf 'hostssl all all all scram-sha-256\n' >> "$PGDATA/pg_hba.conf"
  pg_ctl -m fast -w stop
fi
exec postgres -c 'listen_addresses=*' -c ssl=on -c ssl_cert_file=/var/lib/postgresql/server.crt -c ssl_key_file=/var/lib/postgresql/server.key
