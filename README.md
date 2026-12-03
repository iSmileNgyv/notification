# Notifications

Mərkəzi bildiriş xidməti: Telegram (çox bot), WhatsApp (qeyri-rəsmi bridge, çox nömrə), email (SMTP/Resend).
Müqavilə: `../contracts-shared/notifications/`. Postgres + Wolverine-style durable növbə, Keycloak JWT, HMAC callback.

## Lokal işə salma
```
cd notifications
dotnet build && dotnet test            # NOTIFICATIONS_TEST_POSTGRES=<admin conn> ilə Postgres testi də işləyir
# Docker (profil full): notifications-db (5435) + notifications (5090)
docker compose --profile full up -d notifications
```
Tələb olunan konfiqurasiya (env): `Notifications__SigningKey` (>=32 simvol), `ConnectionStrings__notifications`,
`Notifications__PublicUrl`, `Notifications__Roles` (Api,Worker), `Notifications__CallbackOrigins__<system>__0`.
Kanal hesabları: `Notifications__Accounts__N__{Id,Channel,OwnerSystem,Username,Polling}`;
girişlər `Channels__<accountId>__{Token,WebhookSecret,InboundToken,Url,Host,Username,Password,Mode}`.
Lokalda Telegram üçün `Polling=true` (long polling), prodda webhook + secret token.

## Keycloak (realm `iso`, volumu silmədən)
```
export KEYCLOAK_ADMIN_TOKEN=<admin token>
export NOTIFICATIONS_AIHUB_CLIENT_SECRET=<>=32 simvol>
python3 tools/setup-keycloak.py      # notifications audience/scope + aihub client-credentials client
NOTIFICATIONS_AIHUB_CALLBACK_SECRET=<>=32> NOTIFICATIONS_AIHUB_CALLBACK_URL=http://aihub-api:8080/integrations/notifications/callback \
  python3 tools/setup-aihub.py       # AI Hub sistemini, event/komanda/şablonlarını qeydiyyata alır
```
AI Hub tərəfi: `AIHUB_NOTIFICATIONS_URL`, `NOTIFICATIONS_AIHUB_CLIENT_SECRET`, `NOTIFICATIONS_AIHUB_CALLBACK_SECRET` (compose.yaml).

## WhatsApp bridge
`bridge/` (Node, ayrı konteyner) — şəxsi hesab sessiyası. Env: `WHATSAPP_BRIDGE_TOKEN`, `WHATSAPP_INBOUND_URL`,
`WHATSAPP_INBOUND_TOKEN`, `WHATSAPP_ACCOUNT_IDS`, `WHATSAPP_SESSION_PATH`. İlk dəfə QR ilə cütləşdirmə lazımdır.

## İstifadəçidən lazım olanlar
- Telegram bot token-ları (BotFather) → `Channels__<id>__Token`, `Username`.
- WhatsApp nömrəsinin cütləşdirilməsi (bridge QR).
- Email: SMTP və ya Resend açarı.
