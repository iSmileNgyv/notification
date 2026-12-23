# Şəxsi WhatsApp körpüsü — brauzersiz (Baileys saf WebSocket işlədir).
#
# Quraşdırma ayrı mərhələdədir: asılılıqların biri git ilə gətirilir və `git` yalnız
# quraşdırma anında lazımdır. Onu işlək image-də saxlasaq, heç vaxt işlənməyən bir alət
# hər yeniləmədə daşınardı.
FROM node:22-alpine AS deps

RUN apk add --no-cache git

WORKDIR /app
COPY package.json package-lock.json ./
RUN npm ci --omit=dev --no-audit --no-fund

FROM node:22-alpine

WORKDIR /app

COPY --from=deps /app/node_modules ./node_modules
COPY package.json package-lock.json server.mjs message-store.mjs session-manager.mjs safe-logging.mjs reply-address.mjs ./

# Sessiya açarları burada qalır: konteyner yenilənəndə QR yenidən oxunmamalıdır.
ENV WHATSAPP_SESSION_PATH=/data/sessions
RUN mkdir -p /data/sessions && chown -R node:node /data /app
USER node
VOLUME ["/data"]

EXPOSE 8090

CMD ["node", "server.mjs"]
