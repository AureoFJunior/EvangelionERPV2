#!/usr/bin/env bash
# Checks the merged VPS compose configuration for the mistakes that turn into an outage or an open
# port, without starting anything. Run by runTests.yml on every PR, and safe to run locally.
#
#   1. Only Caddy publishes host ports. Docker bypasses ufw for published ports, so a stray
#      `ports:` on SQL Server, Redis or RabbitMQ is an internet-facing service.
#   2. SQL Server runs as Express, the edition that is licensed for production at no cost.
#   3. Every long-running service restarts on its own after a crash or a reboot.
#   4. The development stack publishes on 127.0.0.1 only, the EC2 stack only through Caddy, and
#      neither carries a default SQL Server password.
#   5. The overlay refuses to start without each of its passwords, instead of falling back to a
#      default that is committed to git.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

# The example with every placeholder filled, so interpolation succeeds.
sed -e 's/=REPLACE$/=Placeholder1/' -e 's/REPLACE_[A-Z_]*/placeholder/g' \
  "$ROOT/.env.hostgator.example" > "$WORK/.env"

merged() {
  local env_file="$1"
  docker compose --project-directory "$ROOT" --env-file "$env_file" \
    -f "$ROOT/docker-compose.yml" -f "$ROOT/docker-compose.prod.yml" -f "$ROOT/docker-compose.hostgator.yml" \
    --profile workers config --format json
}

merged "$WORK/.env" > "$WORK/config.json"

python3 - "$WORK/config.json" <<'PY'
import json, sys

services = json.load(open(sys.argv[1]))["services"]
failures = []

for name, service in services.items():
    published = [p.get("published") for p in service.get("ports", []) if p.get("published")]
    if published and name != "caddy":
        failures.append(f"{name} publishes host ports {published}; only caddy may.")
    if name != "volume_init" and service.get("restart") not in ("unless-stopped", "always"):
        failures.append(f"{name} has restart={service.get('restart')!r}; it would stay down after a reboot.")

edition = services.get("sqlserver", {}).get("environment", {}).get("MSSQL_PID")
if edition != "Express":
    failures.append(f"sqlserver runs as {edition!r}, not Express.")

for expected in ("sqlserver", "redis", "rabbitmq", "evangelionerpv2", "caddy",
                 "worker_order", "worker_email", "worker_notification"):
    if expected not in services:
        failures.append(f"{expected} is missing from the merged configuration.")

if failures:
    print("\n".join(failures))
    sys.exit(1)
print(f"OK: {len(services)} services, ports only on caddy, SQL Server Express, restart policies set.")
PY

for secret in SQLSERVER_SA_PASSWORD REDIS_PASSWORD RABBITMQ_PASSWORD; do
  grep -v "^$secret=" "$WORK/.env" > "$WORK/.env.missing"
  if merged "$WORK/.env.missing" >/dev/null 2>&1; then
    echo "The configuration starts without $secret; it must refuse to." >&2
    exit 1
  fi
done
echo "OK: refuses to start without SQLSERVER_SA_PASSWORD, REDIS_PASSWORD or RABBITMQ_PASSWORD."

# Every profile of the other two stacks, with only the variables they cannot be read without.
printf '%s=placeholder\n' EVA_AWS_PRODUCT_BUCKET EVA_AWS_USER_BUCKET GRAFANA_ADMIN_PASSWORD > "$WORK/.env.bare"
other_stack() {
  local overlay="$1"; shift
  docker compose --project-directory "$ROOT" --env-file "$WORK/.env.bare" \
    -f "$ROOT/docker-compose.yml" -f "$ROOT/docker-compose.$overlay.yml" \
    "$@" config --format json > "$WORK/$overlay.json"
}
other_stack observability --profile '*'
other_stack prod --profile workers --profile voice

python3 - "$WORK/observability.json" "$WORK/prod.json" <<'PY'
import json, sys

development, production = (json.load(open(path))["services"] for path in sys.argv[1:])
failures = [f"{name} publishes {port['published']} beyond 127.0.0.1 in development."
            for name, service in development.items() for port in service.get("ports", [])
            if port.get("host_ip") != "127.0.0.1"]
failures += [f"{name} publishes host ports on EC2; only caddy may."
             for name, service in production.items() if name != "caddy" and service.get("ports")]
if development["sqlserver"]["environment"].get("MSSQL_SA_PASSWORD"):
    failures.append("sqlserver has a default SA password.")

if failures:
    print("\n".join(failures))
    sys.exit(1)
print("OK: development ports on 127.0.0.1 only, EC2 ports only on caddy, no default SA password.")
PY
