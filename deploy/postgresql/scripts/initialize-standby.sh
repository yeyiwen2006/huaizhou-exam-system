#!/bin/bash
# Run once as the PostgreSQL service account. Credentials come from libpq, never from arguments.
set -euo pipefail
umask 077
if [[ $# != 8 || $EUID == 0 ]]; then
    echo 'Usage (as database owner): bash initialize-standby.sh PG_BIN PGDATA PRIMARY_IP PORT REPLICATION_USER SYSTEM_IDENTIFIER SLOT NODE_ID' >&2
    exit 2
fi
bin=$1 data=$2 host=$3 port=$4 user=$5 system_id=$6 slot=$7 node=$8
[[ $bin == /* && $data == /* && $data != / && $(realpath -m -- "$data") == "$data" &&
   $host =~ ^[0-9A-Fa-f:.]+$ && $port =~ ^[1-9][0-9]{0,4}$ && $port -le 65535 &&
   $user =~ ^[a-z_][a-z0-9_]*$ && $system_id =~ ^[0-9]{1,20}$ &&
   $slot =~ ^[a-z0-9_]{1,63}$ && $node =~ ^[a-zA-Z0-9_][a-zA-Z0-9_.-]{0,62}$ ]] ||
    { echo 'Invalid directory, primary address or replication identity.' >&2; exit 2; }
[[ ${PGSSLMODE:-} == verify-full && ${PGSSLROOTCERT:-} == /* && -f $PGSSLROOTCERT ]] ||
    { echo 'Set PGSSLMODE=verify-full and PGSSLROOTCERT to the local CA file.' >&2; exit 2; }
[[ ! -e $data && ! -L $data ]] || { echo 'PGDATA must be a new directory.' >&2; exit 1; }
export PGHOST=$host PGPORT=$port PGUSER=$user PGAPPNAME=$node PGCONNECT_TIMEOUT=10
unset PGHOSTADDR PGSERVICE PGSERVICEFILE
version=$("$bin/pg_basebackup" --version)
[[ $version =~ PostgreSQL\)\ 18\.([0-9]+) ]] || { echo 'PostgreSQL 18 tools required.' >&2; exit 1; }
expected=$((180000 + BASH_REMATCH[1]))
state=$("$bin/psql" -X -A -t -w -d postgres -v ON_ERROR_STOP=1 -c "
    SELECT system_identifier::text, current_setting('server_version_num'), pg_is_in_recovery(),
           EXISTS (SELECT 1 FROM pg_tablespace WHERE spcname NOT IN ('pg_default','pg_global')),
           EXISTS (SELECT 1 FROM pg_replication_slots WHERE slot_name = '$slot')
    FROM pg_control_system()")
[[ $state == "$system_id|$expected|f|f|f" ]] ||
    { echo 'Check primary identity, version, role, external tablespaces and unused replication slot.' >&2; exit 1; }
mkdir -m 700 -- "$data"
"$bin/pg_basebackup" -D "$data" --write-recovery-conf --wal-method=stream --checkpoint=fast \
    --compress=server-gzip:level=1 --slot="$slot" --create-slot --no-password --no-clean
"$bin/pg_verifybackup" "$data"
echo 'Standby prepared. Start it with the local systemd unit and local PostgreSQL configuration.'
