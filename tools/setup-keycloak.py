#!/usr/bin/env python3
"""Upsert Notifications clients and scopes in an existing Keycloak iso realm."""
import json
import os
import urllib.error
import urllib.parse
import urllib.request

BASE = os.environ.get("KEYCLOAK_URL", "http://auth.lvh.me:8180").rstrip("/")
REALM = BASE + "/admin/realms/iso"
TOKEN = os.environ["KEYCLOAK_ADMIN_TOKEN"]
CALLER_SECRET = os.environ["NOTIFICATIONS_AIHUB_CLIENT_SECRET"]
AUDIENCE = "notifications-audience"
SCOPES = ("notify:send", "notify:read", "notify:admin")

if len(CALLER_SECRET) < 32:
    raise SystemExit("NOTIFICATIONS_AIHUB_CLIENT_SECRET must be at least 32 characters.")


def request(method, path, body=None):
    data = None if body is None else json.dumps(body).encode()
    headers = {"Authorization": "Bearer " + TOKEN, "Content-Type": "application/json"}
    with urllib.request.urlopen(urllib.request.Request(REALM + path, data, headers, method=method), timeout=20) as response:
        content = response.read()
        return json.loads(content) if content else None


def upsert_client(client_id, **settings):
    query = urllib.parse.urlencode({"clientId": client_id})
    clients = request("GET", "/clients?" + query)
    existing = next((client for client in clients if client["clientId"] == client_id), None)
    values = {"clientId": client_id, "protocol": "openid-connect", "enabled": True, **settings}
    if existing:
        request("PUT", "/clients/" + existing["id"], {**existing, **values})
        return existing["id"]
    request("POST", "/clients", values)
    return next(client["id"] for client in request("GET", "/clients?" + query) if client["clientId"] == client_id)


def scopes_by_name():
    return {scope["name"]: scope for scope in request("GET", "/client-scopes")}


def attach(client_id, scope_id, kind):
    request("PUT", f"/clients/{client_id}/{kind}-client-scopes/{scope_id}")


def main():
    upsert_client("notifications", bearerOnly=True, publicClient=False, standardFlowEnabled=False,
                  directAccessGrantsEnabled=False, serviceAccountsEnabled=False)
    caller = upsert_client("notify-client-aihub", publicClient=False, clientAuthenticatorType="client-secret",
                           secret=CALLER_SECRET, standardFlowEnabled=False, directAccessGrantsEnabled=False,
                           implicitFlowEnabled=False, serviceAccountsEnabled=True)

    existing = scopes_by_name()
    for name in (*SCOPES, AUDIENCE):
        if name not in existing:
            request("POST", "/client-scopes", {
                "name": name, "protocol": "openid-connect",
                "attributes": {"include.in.token.scope": "true", "display.on.consent.screen": "false"},
            })
    scopes = scopes_by_name()
    audience = scopes[AUDIENCE]["id"]
    prefix = f"/client-scopes/{audience}/protocol-mappers/models"
    mappers = request("GET", prefix)
    desired = {
        "name": "notifications-api-audience", "protocol": "openid-connect", "protocolMapper": "oidc-audience-mapper",
        "config": {"included.client.audience": "notifications", "access.token.claim": "true", "id.token.claim": "false"},
    }
    current = next((mapper for mapper in mappers if mapper["name"] == desired["name"]), None)
    if current:
        request("PUT", f"{prefix}/{current['id']}", {**current, **desired})
    else:
        request("POST", prefix, desired)

    attach(caller, audience, "default")
    for name in SCOPES:
        attach(caller, scopes[name]["id"], "optional")
    for user_client in os.environ.get("NOTIFICATIONS_USER_CLIENTS", "aihub-web").split(","):
        user_client = user_client.strip()
        if not user_client:
            continue
        query = urllib.parse.urlencode({"clientId": user_client})
        match = next((client for client in request("GET", "/clients?" + query) if client["clientId"] == user_client), None)
        if match is None:
            raise SystemExit(f"User client missing from iso: {user_client}")
        attach(match["id"], audience, "default")
    print("Notifications audience and AI Hub client are configured in realm iso.")


if __name__ == "__main__":
    try:
        main()
    except urllib.error.HTTPError as error:
        raise SystemExit(f"Keycloak rejected {error.url} with HTTP {error.code}.") from None
