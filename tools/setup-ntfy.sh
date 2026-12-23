#!/usr/bin/env bash
# Idempotent bootstrap for self-hosted ntfy (auth-default-access: deny-all).
# Creates the admin/publisher user and prints a Bearer token for Notifications.Host.
set -euo pipefail

NTFY_ADMIN_USER="${NTFY_ADMIN_USER:-iso-admin}"
NTFY_ADMIN_PASSWORD="${NTFY_ADMIN_PASSWORD:?Set NTFY_ADMIN_PASSWORD (>=16 chars)}"
COMPOSE_SERVICE="${NTFY_COMPOSE_SERVICE:-ntfy}"
TOKEN_LABEL="${NTFY_TOKEN_LABEL:-iso-notifications-service}"

if [ "${#NTFY_ADMIN_PASSWORD}" -lt 16 ]; then
  echo "NTFY_ADMIN_PASSWORD must be at least 16 characters." >&2
  exit 1
fi

run_ntfy() {
  docker compose exec -T -e NTFY_PASSWORD="$NTFY_ADMIN_PASSWORD" "$COMPOSE_SERVICE" "$@"
}

if run_ntfy ntfy user list | grep -Eq "^user ${NTFY_ADMIN_USER} "; then
  echo "ntfy user '${NTFY_ADMIN_USER}' already exists."
else
  run_ntfy ntfy user add --role=admin "$NTFY_ADMIN_USER"
  echo "Created ntfy admin user '${NTFY_ADMIN_USER}'."
fi

echo "Provisioning non-expiring token (label: ${TOKEN_LABEL})..."
run_ntfy ntfy token add --label="$TOKEN_LABEL" "$NTFY_ADMIN_USER"
