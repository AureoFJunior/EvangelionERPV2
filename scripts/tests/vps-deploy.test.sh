#!/usr/bin/env bash
# Stub-based checks for vps-deploy.sh: .env image pinning, release pruning, and the /health wait
# with its rollback. docker and sleep are fakes on PATH and the migration scripts are no-ops, so
# nothing real is touched. Exits non-zero if any case fails.
set -euo pipefail

REPO="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
T="$(mktemp -d)"
trap 'rm -rf "$T"' EXIT
mkdir -p "$T/bin"

cat > "$T/bin/docker" <<'STUB'
#!/usr/bin/env bash
case "$*" in
  "exec evangelionerpv2_caddy"*) [[ -n "$STUB_HEALTH" ]] && printf '%s' "$STUB_HEALTH"; exit 0 ;;
  compose*" up -d --remove-orphans"*) echo "up WEB_IMAGE=${WEB_IMAGE:-} $*" >> "$STUB_LOG" ;;
esac
exit 0
STUB
printf '#!/usr/bin/env bash\nexit 0\n' > "$T/bin/sleep"
chmod +x "$T/bin/"*

FAILED=0
REPOSITORY="123.dkr.ecr.us-east-1.amazonaws.com/evangelionerpv2"
export STUB_LOG="$T/calls.log" PATH="$T/bin:$PATH" HEALTH_TIMEOUT_SECONDS=0 KEEP_RELEASES=2

check() {
  if [[ "$2" == ok ]]; then echo "PASS $1"; else echo "FAIL $1"; FAILED=1; fi
}

make_release() {
  local dir="$APP_DIR/releases/$1"
  mkdir -p "$dir/docker/caddy" "$dir/scripts/lib"
  touch "$dir/docker-compose.yml" "$dir/docker-compose.prod.yml" "$dir/docker-compose.hostgator.yml" \
    "$dir/docker/caddy/Caddyfile" "$dir/migrations.sql"
  cp "$REPO/scripts/vps-deploy.sh" "$dir/scripts/"
  cp "$REPO/scripts/lib/vps-common.sh" "$dir/scripts/lib/"
  printf '#!/usr/bin/env bash\nexit 0\n' > "$dir/scripts/vps-db-update.sh"
  cp "$dir/scripts/vps-db-update.sh" "$dir/scripts/vps-db-init.sh"
  chmod +x "$dir/scripts/"*.sh
  touch -d "@$2" "$dir"
}

# Fresh app dir with releases aaaaaaa (oldest, running) .. eeeeeee; .env pins aaaaaaa's images.
setup() {
  export APP_DIR="$T/app-$1"
  local i=1 sha
  for sha in aaaaaaa bbbbbbb ccccccc ddddddd eeeeeee; do make_release "$sha" "$((1000 + i++))"; done
  ln -sfn "$APP_DIR/releases/aaaaaaa" "$APP_DIR/current"
  {
    echo "SQLSERVER_SA_PASSWORD=pw"
    echo "WEB_IMAGE=$REPOSITORY:sha-aaaaaaa"
    echo "WORKER_ORDER_IMAGE=$REPOSITORY:worker-order-sha-aaaaaaa"
    echo "WORKER_EMAIL_IMAGE=$REPOSITORY:worker-email-sha-aaaaaaa"
  } > "$APP_DIR/.env"
  : > "$STUB_LOG"
}

releases() { find "$APP_DIR/releases" -mindepth 1 -maxdepth 1 -printf '%f\n' | sort | paste -sd,; }

deploy() {
  [[ -d "$APP_DIR/releases/$1" ]] || make_release "$1" 9999
  rc=0
  STUB_HEALTH="$2" "$APP_DIR/releases/$1/scripts/vps-deploy.sh" "$1" "$REPOSITORY" > "$T/out" 2>&1 || rc=$?
}

setup healthy
deploy fffffff Healthy
r=bad
if [[ $rc -eq 0 ]] && grep -qx "WEB_IMAGE=$REPOSITORY:sha-fffffff" "$APP_DIR/.env" &&
   grep -qx "WORKER_NOTIFICATION_IMAGE=$REPOSITORY:worker-notification-sha-fffffff" "$APP_DIR/.env" &&
   [[ "$(grep -c '^WEB_IMAGE=' "$APP_DIR/.env")" == 1 ]]; then r=ok; fi
check "healthy deploy rewrites existing image lines and appends missing ones" "$r"

[[ "$(releases)" == "eeeeeee,fffffff" ]] && r=ok || r=bad
check "pruning keeps the newest KEEP_RELEASES" "$r"

setup handrollback
deploy bbbbbbb Healthy
r=bad
if [[ $rc -eq 0 && "$(readlink "$APP_DIR/current")" == "$APP_DIR/releases/bbbbbbb" ]] &&
   [[ "$(releases)" == "bbbbbbb,ddddddd,eeeeeee" ]]; then r=ok; fi
check "rolling back by hand to an old release never prunes the one now running" "$r"

setup rollback
deploy fffffff ""
r=bad
if [[ $rc -eq 1 ]] && grep -qx "WEB_IMAGE=$REPOSITORY:sha-aaaaaaa" "$APP_DIR/.env" &&
   grep -qx "WORKER_NOTIFICATION_IMAGE=$REPOSITORY:worker-notification-sha-fffffff" "$APP_DIR/.env" &&
   [[ "$(readlink "$APP_DIR/current")" == "$APP_DIR/releases/aaaaaaa" ]] &&
   grep -q "^up WEB_IMAGE= .*-f $APP_DIR/releases/aaaaaaa/docker-compose.yml" <<< "$(tail -n 1 "$STUB_LOG")" &&
   [[ -d "$APP_DIR/releases/fffffff" ]] &&
   grep -q "WARNING: WORKER_NOTIFICATION_IMAGE had no previous value; it stays on $REPOSITORY:worker-notification-sha-fffffff" "$T/out" &&
   ! grep -q "WARNING: WEB_IMAGE" "$T/out"; then r=ok; fi
check "health timeout restores the previous images (never an empty one) and current, restarts it, and fails" "$r"

setup degraded
deploy fffffff Degraded
[[ $rc -eq 0 && "$(readlink "$APP_DIR/current")" == "$APP_DIR/releases/fffffff" ]] && r=ok || r=bad
check "Degraded counts as serving" "$r"

setup first
rm "$APP_DIR/current"
deploy fffffff ""
r=bad
if [[ $rc -eq 1 ]] && grep -q "No earlier release" "$T/out" &&
   [[ "$(readlink "$APP_DIR/current")" == "$APP_DIR/releases/fffffff" ]]; then r=ok; fi
check "health timeout on the first deploy fails without a rollback" "$r"

exit $FAILED
