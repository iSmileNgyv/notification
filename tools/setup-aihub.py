#!/usr/bin/env python3
"""Register AI Hub's v1 event catalog, commands and language templates."""
import json
import os
import urllib.error
import urllib.parse
import urllib.request

URL = os.environ.get("NOTIFICATIONS_URL", "http://localhost:5090").rstrip("/")
TOKEN_URL = os.environ.get("KEYCLOAK_URL", "http://auth.lvh.me:8180").rstrip("/") + "/realms/iso/protocol/openid-connect/token"
EVENTS = {
    "approval_needed": ("Təsdiq tələb olunur", "Approval required", "Требуется подтверждение"),
    "pr_ready": ("Pull request baxışa hazırdır", "Pull request ready", "Запрос на слияние готов"),
    "task_finished": ("Tapşırıq tamamlandı", "Task finished", "Задача завершена"),
    "task_failed": ("Tapşırıq uğursuz oldu", "Task failed", "Задача завершилась ошибкой"),
    "deploy_result": ("Yayımlama nəticəsi", "Deployment result", "Результат развёртывания"),
    "server_memory": ("Server yaddaşı limiti", "Server memory threshold", "Порог памяти сервера"),
    "inbox_suggestion": ("Yeni təklif", "New inbox suggestion", "Новое предложение"),
    "scheduled_auto_start": ("Planlı tapşırığın işə salınması", "Scheduled task start", "Запуск задачи по расписанию"),
    "task_result": ("Tapşırığın nəticə faylları", "Task result files", "Файлы результата задачи"),
}
COMMANDS = {
    "hub_tenant": ("Məkanı seç", "Select a tenant", "Выбрать пространство", "<tenant_id>"),
    "hub_task": ("Tapşırığın vəziyyətinə bax", "Check task status", "Проверить состояние задачи", "<task_id>"),
    "hub_input": ("Tapşırığa məlumat göndər", "Send input to a task", "Отправить данные задаче", "<task_id> <text>"),
}


def translate(values):
    return dict(zip(("az", "en", "ru"), values))


def main():
    credentials = urllib.parse.urlencode({
        "grant_type": "client_credentials", "client_id": "notify-client-aihub",
        "client_secret": os.environ["NOTIFICATIONS_AIHUB_CLIENT_SECRET"], "scope": "notify:admin",
    }).encode()
    with urllib.request.urlopen(TOKEN_URL, data=credentials, timeout=15) as reply:
        token = json.load(reply)["access_token"]

    def put(path, body):
        headers = {"Authorization": "Bearer " + token, "Content-Type": "application/json"}
        request = urllib.request.Request(URL + path, json.dumps(body).encode(), headers, method="PUT")
        with urllib.request.urlopen(request, timeout=15):
            pass

    put("/v1/systems/aihub", {
        "callback_url": os.environ.get("NOTIFICATIONS_AIHUB_CALLBACK_URL", "http://localhost:5080/integrations/notifications/callback"),
        "callback_secret": os.environ["NOTIFICATIONS_AIHUB_CALLBACK_SECRET"],
    })
    put("/v1/systems/aihub/events", [{
        "key": key, "description": translate(titles), "default_channels": ["telegram", "whatsapp", "email"],
        "priority": "urgent" if key in ("approval_needed", "server_memory") else "normal",
        "user_configurable": True,
    } for key, titles in EVENTS.items()])
    put("/v1/systems/aihub/commands", [{
        "name": name, "description": translate(values[:3]), "args_hint": values[3],
    } for name, values in COMMANDS.items()])
    for key, titles in EVENTS.items():
        for locale, title in translate(titles).items():
            body = "{id}\n{outcome}\n{url}" if key in ("deploy_result", "scheduled_auto_start") else "{id}\n{url}"
            put(f"/v1/templates/aihub/{key}/{locale}", {
                "subject": title, "body": body, "params": ["id", "url", "outcome"],
            })
    print("AI Hub Notifications registration, commands and language templates are configured.")


if __name__ == "__main__":
    try:
        main()
    except urllib.error.HTTPError as error:
        raise SystemExit(f"Setup request to {error.url} failed with HTTP {error.code}.") from None
