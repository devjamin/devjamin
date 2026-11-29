#!/bin/sh
# Nightly: dump the devjamin database, upload it to the Hetzner Storage Box
# over sftp (port 23), and delete copies older than BACKUP_KEEP_DAYS.
# Runs in the backup container (Dockerfile.backup). Run it by hand with:
#   docker compose exec backup /db-backup.sh
set -eu

TIMESTAMP=$(date -u +%Y%m%d_%H%M%S)
FILENAME="devjamin_${TIMESTAMP}.sql.gz"
TMP="/tmp/${FILENAME}"
KEEP_DAYS="${BACKUP_KEEP_DAYS:-30}"
REMOTE_DIR="${STORAGE_BOX_PATH:-postgres}"
MOUNTED_KEY="/root/.ssh/storage_box_key"
SSH_KEY="/tmp/storage_box_key"
SFTP_OPTS="-P 23 -i ${SSH_KEY} -o StrictHostKeyChecking=accept-new -o BatchMode=yes -q"
TARGET="${STORAGE_BOX_USER}@${STORAGE_BOX_HOST}"

# The mounted key is read-only and may have loose permissions; ssh needs 600.
cp "${MOUNTED_KEY}" "${SSH_KEY}"
chmod 600 "${SSH_KEY}"

echo "[backup] $(date -u '+%F %T') Starting: ${FILENAME}"

# pipefail isn't in every sh, so check pg_dump's own exit status.
if ! PGPASSWORD="${DB_PASSWORD}" pg_dump -h db -U devjamin -d devjamin --no-owner --no-acl > "${TMP%.gz}"; then
  rm -f "${TMP%.gz}"
  echo "[backup] pg_dump FAILED"
  exit 1
fi
gzip "${TMP%.gz}"
gzip -t "${TMP}"

# Storage Box sub-accounts have a restricted shell: sftp only.
printf -- "-mkdir %s\nput %s %s/%s\n" "${REMOTE_DIR}" "${TMP}" "${REMOTE_DIR}" "${FILENAME}" \
  | sftp -b - ${SFTP_OPTS} "${TARGET}"
SIZE=$(wc -c < "${TMP}")
rm "${TMP}"
echo "[backup] Uploaded ${FILENAME} (${SIZE} bytes) to ${STORAGE_BOX_HOST}:${REMOTE_DIR}/"

# Prune by the date in the file name (YYYYMMDD).
CUTOFF=$(date -u -d "@$(( $(date +%s) - KEEP_DAYS * 86400 ))" +%Y%m%d)
DELETE_CMDS=""
for f in $(printf "ls %s\n" "${REMOTE_DIR}" | sftp -b - ${SFTP_OPTS} "${TARGET}" 2>/dev/null \
           | grep -oE 'devjamin_[0-9]{8}_[0-9]{6}\.sql\.gz' | sort -u); do
  filedate=$(echo "$f" | grep -oE '[0-9]{8}' | head -1)
  if [ "$filedate" -lt "$CUTOFF" ]; then
    DELETE_CMDS="${DELETE_CMDS}rm ${REMOTE_DIR}/${f}\n"
    echo "[backup] Deleting old backup: ${f}"
  fi
done
if [ -n "$DELETE_CMDS" ]; then
  printf "%b" "${DELETE_CMDS}" | sftp -b - ${SFTP_OPTS} "${TARGET}"
fi

date +%s > /tmp/last_backup_ok
echo "[backup] Done."
