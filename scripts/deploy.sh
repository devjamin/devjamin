#!/usr/bin/env bash
# Deploy the latest main on the server: update the code, pull fresh base
# images, rebuild, wait until the app is healthy, then check the site from
# outside through Cloudflare.
#
# Run on the server, from anywhere inside the checkout:
#   ./scripts/deploy.sh
#
# DEPLOY_BRANCH=<branch> deploys another branch (default: main).
# If CF_API_TOKEN and CF_ZONE_ID are set in .env, Cloudflare's cache is
# purged after the app is healthy; otherwise that step is skipped.
set -euo pipefail

BRANCH=${DEPLOY_BRANCH:-main}
HEALTH_TIMEOUT=${HEALTH_TIMEOUT:-180}
SITE_URL=https://devjamin.com

cd "$(git rev-parse --show-toplevel)"

if [ -t 1 ]; then
  BOLD=$'\e[1m' DIM=$'\e[2m' RED=$'\e[31m' GREEN=$'\e[32m' YELLOW=$'\e[33m' CYAN=$'\e[36m' RESET=$'\e[0m'
else
  BOLD='' DIM='' RED='' GREEN='' YELLOW='' CYAN='' RESET=''
fi
step() { printf '\n%s▶ %s%s\n' "$BOLD$CYAN" "$1" "$RESET"; }
info() { printf '  %s\n' "$1"; }
ok()   { printf '  %s✓%s %s\n' "$GREEN" "$RESET" "$1"; }
warn() { printf '  %s!%s %s\n' "$YELLOW" "$RESET" "$1"; }
fail() { printf '\n%s✗ %s%s\n' "$BOLD$RED" "$1" "$RESET" >&2; exit 1; }

# Read KEY from .env without sourcing it (secrets there aren't shell-safe).
env_value() {
  local key=$1
  if [ -n "${!key:-}" ]; then printf '%s' "${!key}"; return; fi
  { grep -E "^${key}=" .env || true; } | tail -n 1 | cut -d= -f2- | sed -E 's/^["'\'']//; s/["'\'']$//'
}

DEPLOY_START=$SECONDS
COMPOSE=(docker compose)

# ── Preflight ────────────────────────────────────────────────────────────────
step "Preflight"

docker compose version >/dev/null 2>&1 || fail "'docker compose' is not available."
[ -f .env ] || fail "No .env here — copy .env.example to .env and fill it in (chmod 600)."
[ "$(stat -c %a .env)" = 600 ] || warn ".env is not chmod 600 — fix with: chmod 600 .env"
for f in certs/cert.pem certs/key.pem secrets/storage_box_key; do
  [ -f "$f" ] || fail "Missing $f (see docs/operations.md, 'Files that are not in git')."
done
ok ".env, certificates and backup key present"

if [ -n "$(git status --porcelain --untracked-files=no)" ]; then
  git status --short --untracked-files=no | sed 's/^/    /'
  fail "Working tree has uncommitted changes to tracked files — refusing to deploy over them."
fi
ok "Working tree clean"

[ ! -f nginx/flags/maintenance ] || warn "Maintenance mode is ON (nginx/flags/maintenance) — visitors keep seeing the maintenance page"

# ── Update code ──────────────────────────────────────────────────────────────
step "Updating to origin/$BRANCH"

git fetch --quiet origin "$BRANCH"
[ "$(git rev-parse --abbrev-ref HEAD)" = "$BRANCH" ] || git checkout --quiet "$BRANCH"
OLD_SHA=$(git rev-parse HEAD)
git merge --ff-only --quiet "origin/$BRANCH" \
  || fail "Local $BRANCH has diverged from origin/$BRANCH — resolve by hand before deploying."
NEW_SHA=$(git rev-parse HEAD)
if [ "$OLD_SHA" = "$NEW_SHA" ]; then
  info "Already at origin/$BRANCH ($(git log -1 --format='%h %s')) — rebuilding anyway"
else
  ok "$(git rev-parse --short "$OLD_SHA") → $(git rev-parse --short "$NEW_SHA")"
  git log -n 20 --format="    ${DIM}%h${RESET} %s" "$OLD_SHA..$NEW_SHA"
fi

# ── Images ───────────────────────────────────────────────────────────────────
# `up --build` never pulls newer base images, so security fixes in postgres,
# nginx or the .NET images only arrive if we pull them here.
step "Pulling base images"

"${COMPOSE[@]}" pull --quiet --ignore-buildable
"${COMPOSE[@]}" build --pull --quiet
ok "Images pulled and built"

# ── Restart ──────────────────────────────────────────────────────────────────
step "Starting containers"

"${COMPOSE[@]}" up -d --remove-orphans

wait_start=$SECONDS
status=
while [ $((SECONDS - wait_start)) -lt "$HEALTH_TIMEOUT" ]; do
  app_id=$("${COMPOSE[@]}" ps -q app)
  status=$(docker inspect -f '{{.State.Health.Status}}' "$app_id" 2>/dev/null || echo missing)
  [ "$status" = healthy ] && break
  [ "$status" = unhealthy ] && break
  sleep 3
done
if [ "$status" != healthy ]; then
  "${COMPOSE[@]}" logs --tail 40 app | sed 's/^/    /' >&2
  fail "App is '$status' after $((SECONDS - wait_start))s. Visitors see the maintenance page. Fix it, or roll back (docs/operations.md)."
fi
ok "App healthy ($((SECONDS - wait_start))s)"

# ── nginx ────────────────────────────────────────────────────────────────────
# Single-file mounts stay pinned to the file the container started with: git
# replaces the file instead of writing into it, so a changed nginx.conf is
# only picked up by recreating nginx. Test the new config first.
step "Checking nginx is running the current config"

NGINX_FAILED=
nginx_id=$("${COMPOSE[@]}" ps -q nginx)
stale=()
while read -r src dest; do
  [ -f "$src" ] || continue
  docker exec "$nginx_id" cat "$dest" 2>/dev/null | cmp -s - "$src" || stale+=("${src#"$PWD"/}")
done < <(docker inspect -f '{{range .Mounts}}{{if eq .Type "bind"}}{{.Source}} {{.Destination}}{{"\n"}}{{end}}{{end}}' "$nginx_id")
if [ ${#stale[@]} -eq 0 ]; then
  ok "nginx already has the current files"
elif test_out=$("${COMPOSE[@]}" run --rm --no-deps -T nginx nginx -t 2>&1); then
  "${COMPOSE[@]}" up -d --force-recreate --no-deps nginx >/dev/null 2>&1
  ok "nginx recreated with the new files: ${stale[*]}"
else
  printf '%s\n' "$test_out" | grep -iE 'emerg|error|fail' | sed 's/^/    /' >&2
  NGINX_FAILED=1
  warn "The new nginx config fails nginx -t — nginx keeps running the OLD config."
fi

# ── Cloudflare ───────────────────────────────────────────────────────────────
CF_API_TOKEN=$(env_value CF_API_TOKEN)
CF_ZONE_ID=$(env_value CF_ZONE_ID)
if [ -n "$CF_API_TOKEN" ] && [ -n "$CF_ZONE_ID" ]; then
  step "Purging Cloudflare cache"
  purge=$(curl -sS --max-time 30 -X POST \
    "https://api.cloudflare.com/client/v4/zones/$CF_ZONE_ID/purge_cache" \
    -H "Authorization: Bearer $CF_API_TOKEN" -H "Content-Type: application/json" \
    --data '{"purge_everything":true}' 2>&1 || true)
  grep -q '"success" *: *true' <<<"$purge" && ok "Purged" || warn "Purge failed: $purge"
fi

# ── Check from outside ───────────────────────────────────────────────────────
step "Checking $SITE_URL through Cloudflare"

sleep 2
for url in "$SITE_URL/" "$SITE_URL/Articles" "https://www.devjamin.com/"; do
  code=$(curl -sS -o /dev/null -w '%{http_code}' -L --max-time 20 "$url" || echo 000)
  if [ "$code" = 200 ]; then ok "$url → 200"; else fail "$url → $code"; fi
done

docker image prune -f >/dev/null 2>&1 || true

[ -z "$NGINX_FAILED" ] || fail "Deployed the app, but nginx is still on its old config (see above)."
printf '\n%s✓ Deployed %s in %ss%s\n' "$BOLD$GREEN" "$(git log -1 --format='%h %s')" "$((SECONDS - DEPLOY_START))" "$RESET"
