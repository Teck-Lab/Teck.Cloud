set -eu
install -d -o postgres -g postgres "$PGDATA"
cp /opt/placement/server.* /var/lib/postgresql/
chown postgres:postgres /var/lib/postgresql/server.*
chmod 600 /var/lib/postgresql/server.key
if [ "$TARGET" = standby ]; then
  export PGPASSWORD="$REPLICATION_PASSWORD" PGSSLMODE=verify-full PGSSLROOTCERT=/opt/placement/ca.crt
  until pg_isready -h dedicated -U replicator; do sleep 1; done
  pg_basebackup -h dedicated -U replicator -D "$PGDATA" -Fp -Xs -R
  chown -R postgres:postgres "$PGDATA"
else
  cat > /docker-entrypoint-initdb.d/placement.sh <<'SETUP'
set -eu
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
SETUP
fi
exec docker-entrypoint.sh postgres -c ssl=on -c ssl_cert_file=/var/lib/postgresql/server.crt -c ssl_key_file=/var/lib/postgresql/server.key
