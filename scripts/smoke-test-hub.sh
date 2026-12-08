#!/usr/bin/env bash
# Starts a hub image on its own and checks that it really serves: /healthz answers 200, and so does
# /_framework/blazor.web.js (without it every page is static; see the note in the Dockerfile).
#
#   scripts/smoke-test-hub.sh <image>
#
# Used by CI and by the release workflow before the image is tagged. It runs the container under a
# name of its own with a new, empty data volume, publishes no ports, and removes both afterwards.
#
# The hub listens on 127.0.0.2:8080 inside the container (as it does beside the Tailscale container)
# and the image has no curl, so the requests are made from inside the container with bash's
# /dev/tcp, which is also what the health check in docker-compose.yml does.
set -euo pipefail

image="${1:?usage: smoke-test-hub.sh <image>}"
name="devdash-smoke-$$-$RANDOM"
volume="$name-data"
timeout_seconds="${DEVDASH_SMOKE_TIMEOUT:-90}"

cleanup() {
  docker rm -f "$name" >/dev/null 2>&1 || true
  docker volume rm "$volume" >/dev/null 2>&1 || true
}
trap cleanup EXIT

fail() {
  echo "smoke-test-hub.sh: $*" >&2
  echo "---- container logs ----" >&2
  docker logs "$name" >&2 2>&1 || true
  exit 1
}

# Prints the HTTP status code the hub answers for one path, or nothing if it cannot connect.
status_of() {
  # shellcheck disable=SC2016 # $1 is expanded by the bash inside the container
  docker exec "$name" bash -c '
    exec 3<>/dev/tcp/127.0.0.2/8080 || exit 1
    printf "GET %s HTTP/1.0\r\nHost: localhost\r\n\r\n" "$1" >&3
    IFS=" " read -r _ code _ <&3
    printf "%s" "$code"' status "$1" 2>/dev/null || true
}

docker volume create "$volume" >/dev/null
# The same settings as docker-compose.yml, minus Tailscale. GitHub and the release check are off so
# the test needs no network.
docker run -d --name "$name" \
  -v "$volume:/data" \
  -e Auth__Mode=Tailscale \
  -e GitHub__Enabled=false \
  -e Hub__Updates__Enabled=false \
  -e TZ=UTC \
  "$image" >/dev/null

deadline=$((SECONDS + timeout_seconds))
until [ "$(status_of /healthz)" = "200" ]; do
  if [ "$(docker inspect -f '{{.State.Running}}' "$name" 2>/dev/null)" != "true" ]; then
    fail "the container stopped before /healthz answered."
  fi
  if [ "$SECONDS" -ge "$deadline" ]; then
    fail "/healthz did not answer 200 within ${timeout_seconds}s."
  fi
  sleep 1
done
echo "/healthz: 200"

code="$(status_of /_framework/blazor.web.js)"
[ "$code" = "200" ] || fail "/_framework/blazor.web.js answered '${code:-no response}', not 200: the pages would not be interactive."
echo "/_framework/blazor.web.js: 200"

# The data folder must be writable by the hub's user: it creates its database there on start.
docker exec "$name" bash -c 'ls /data/*.db >/dev/null 2>&1' || fail "the hub created no database in /data."
echo "database in /data: ok"

echo "The hub image $image starts and serves."
