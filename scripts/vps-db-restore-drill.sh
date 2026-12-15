#!/usr/bin/env bash
# Proves a backup can be restored, without touching the production database.
#
# Restores a .bak.gz from vps-db-backup.sh into a scratch database on the same SQL Server, checks
# it, and drops it again. Run it monthly and before the AWS teardown: an untested backup is a
# guess. With no argument it uses the newest local backup; pass an s3:// URI to test what is off
# the box, which is the copy that matters when the disk is gone.
#
# Off-box copies are GPG-encrypted (.bak.gz.gpg) and the VPS has no private key, so for those
# decrypt where the key lives and stream the plain .bak.gz in on stdin with "-":
#
#   aws s3 cp s3://<bucket>/sql/<yyyy>/<mm>/<file>.bak.gz.gpg - | gpg --decrypt |
#     ssh root@<vps> sudo -iu deploy /opt/evangelion/current/scripts/vps-db-restore-drill.sh -
#
# A .gpg file or s3:// URI as the argument decrypts on the VPS, which only works once the key has
# been imported there for a real disaster restore.
#
# Usage: vps-db-restore-drill.sh [- | backup.bak.gz | backup.bak.gz.gpg | s3://.../backup.bak.gz.gpg]
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=lib/vps-common.sh
source "$SCRIPT_DIR/lib/vps-common.sh"

CONTAINER_DIR="/var/opt/mssql/backup"
HOST_DIR="$(env_value SQLSERVER_BACKUP_DIR)"
HOST_DIR="${HOST_DIR:-$APP_DIR/backups}"
SCRATCH_DB="${DATABASE}_RestoreDrill"
SOURCE="${1:-}"

if [[ -z "$SOURCE" ]]; then
  SOURCE="$(find "$HOST_DIR" -maxdepth 1 -name '*.bak.gz' -printf '%T@ %p\n' 2>/dev/null |
    sort -rn | head -n 1 | cut -d' ' -f2- || true)"
  [[ -n "$SOURCE" ]] || { echo "No backup in $HOST_DIR." >&2; exit 1; }
fi

WORK="drill-$(date -u +%Y%m%dT%H%M%SZ).bak"
if [[ "$SOURCE" == s3://* ]]; then
  echo "==> Downloading $SOURCE"
  TMP="$(mktemp -t evangelion-drill-XXXXXX.bak.gz.gpg)"
  trap 'rm -f "$TMP"' EXIT
  aws s3 cp --only-show-errors "$SOURCE" "$TMP"
  SOURCE="$TMP"
fi

# Set before the copy: a stream that breaks halfway must not leave a plaintext .bak behind, and the
# backup pruning only matches *.bak.gz.
cleanup_container() {
  sa_sqlcmd -Q "IF DB_ID(N'$SCRATCH_DB') IS NOT NULL BEGIN ALTER DATABASE [$SCRATCH_DB] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [$SCRATCH_DB]; END" >/dev/null || true
  docker exec "$SQL_CONTAINER" rm -f "$CONTAINER_DIR/$WORK" || true
}
trap 'cleanup_container; rm -f "${TMP:-}"' EXIT

echo "==> Restoring $(basename -- "$SOURCE") as $SCRATCH_DB"
if [[ "$SOURCE" == - ]]; then
  gunzip -c
elif [[ "$SOURCE" == *.gpg ]]; then
  gpg --batch --decrypt "$SOURCE" | gunzip -c
else
  gunzip -c "$SOURCE"
fi | docker exec -i "$SQL_CONTAINER" sh -c "cat > '$CONTAINER_DIR/$WORK'"

# The logical file names come from the backup itself, so MOVE works whatever they are called.
FILES="$(sa_sqlcmd -h -1 -W -w 65535 -s '|' -Q "SET NOCOUNT ON; RESTORE FILELISTONLY FROM DISK = N'$CONTAINER_DIR/$WORK';" |
  awk -F'|' 'NF > 2 { print $1 "|" $3 }')"
MOVES=""
while IFS='|' read -r logical type; do
  [[ -n "$logical" ]] || continue
  if [[ ! "$logical" =~ ^[A-Za-z0-9_.-]+$ ]]; then
    echo "Refusing to restore: unexpected logical file name '$logical' in the backup." >&2
    exit 1
  fi
  extension="mdf"; [[ "$type" == "L" ]] && extension="ldf"
  MOVES+=", MOVE N'$logical' TO N'/var/opt/mssql/data/${SCRATCH_DB}_${logical}.$extension'"
done <<< "$FILES"

sa_sqlcmd -Q "RESTORE DATABASE [$SCRATCH_DB] FROM DISK = N'$CONTAINER_DIR/$WORK' WITH REPLACE, CHECKSUM$MOVES;" >/dev/null
sa_sqlcmd -d "$SCRATCH_DB" -Q "DBCC CHECKDB WITH NO_INFOMSGS;"

echo "==> Restored database"
sa_sqlcmd -d "$SCRATCH_DB" -h -1 -W -s ' ' -Q "SET NOCOUNT ON;
  SELECT 'migrations', COUNT(*) FROM __EFMigrationsHistory;
  SELECT 'newest', MAX(MigrationId) FROM __EFMigrationsHistory;
  SELECT 'tables', COUNT(*) FROM sys.tables;"
echo "==> Drill passed. $SCRATCH_DB is dropped on exit."
