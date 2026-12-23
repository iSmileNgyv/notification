import express from 'express';
import pino from 'pino';
import QRCode from 'qrcode';
import { Boom } from '@hapi/boom';
import * as baileys from '@whiskeysockets/baileys';
import { mkdir, readdir, rm, readFile, writeFile, rename } from 'node:fs/promises';
import { existsSync } from 'node:fs';
import { join } from 'node:path';
import { createHash, timingSafeEqual } from 'node:crypto';
import { RetryMessageStore, sendPersisted } from './message-store.mjs';
import { ReplyAddressBook } from './reply-address.mjs';
import { SessionManager, guardAuthState } from './session-manager.mjs';
import { safeProtocolLogger, protectLibraryConsole, logFailure } from './safe-logging.mjs';

/*
 * Paket ESM-dir və adlı ixracları var; `default` isə yalnız socket qurucusudur. Əvvəl
 * hər şey `default`-dan götürülürdü və `useMultiFileAuthState is not a function` çıxırdı.
 */
const { useMultiFileAuthState, DisconnectReason, fetchLatestBaileysVersion } = baileys;
const makeWASocket = baileys.makeWASocket ?? baileys.default;

const PORT = Number(process.env.PORT ?? 8090);
const TOKEN = process.env.WHATSAPP_BRIDGE_TOKEN ?? '';
const ROOT = process.env.WHATSAPP_SESSION_PATH ?? '/data/sessions';
const logger = pino({ level: process.env.LOG_LEVEL ?? 'warn' });

/*
 * Baileys statusları rəqəmlə verir: 0 xəta, 2 serverə çatdı, 3 telefona çatdı, 4/5 oxundu.
 * Adlar LifeHub-ın zənciri ilə eynidir ki, iki tərəf eyni sözü işlətsin.
 */
const STATUS_NAMES = { 0: 'failed', 2: 'sent', 3: 'delivered', 4: 'read', 5: 'read' };

const INBOUND_URL = process.env.WHATSAPP_INBOUND_URL ?? '';
const INBOUND_TOKEN = process.env.WHATSAPP_INBOUND_TOKEN ?? TOKEN;
const INBOUND_SESSIONS = new Set((process.env.WHATSAPP_INBOUND_SESSIONS ?? '').split(',').map(name => name.trim()).filter(Boolean));
const ACCOUNT_IDS = JSON.parse(process.env.WHATSAPP_ACCOUNT_IDS ?? '{}');
const MEDIA_LIMIT = 10 * 1024 * 1024;

async function postUpdate(uid, update) {
  if (!INBOUND_URL || !INBOUND_TOKEN || !INBOUND_SESSIONS.has(uid)) return false;
  const url = INBOUND_URL.replace('{account}', encodeURIComponent(ACCOUNT_IDS[uid] ?? uid));
  const reply = await fetch(url, {
    method: 'POST',
    headers: { 'content-type': 'application/json', authorization: `Bearer ${INBOUND_TOKEN}` },
    body: JSON.stringify({ ...update, session: uid }),
    signal: AbortSignal.timeout(20_000),
    redirect: 'error',
  });
  if (!reply.ok) logger.warn({ event: 'inbound_rejected', status: reply.status });
  return reply.ok;
}

async function report(uid, id, status) {
  if (status === 'sent') return;
  try { await postUpdate(uid, { id: `status:${id}:${status}`, provider_id: id, status }); }
  catch (failure) { logFailure(logger, 'status_report_failed', failure); }
}

/**
 * Göndərənin nömrəsi. WhatsApp yeni söhbətlərdə nömrə əvəzinə gizli ad (`…@lid`) verir; onda nömrə açarın
 * əlavə sahəsində və ya Baileys-in xəritəsində olur. Tapılmasa mesaj ötürülmür — LifeHub istifadəçini
 * yalnız nömrə ilə tanıyır.
 */
async function senderPhone(sock, key) {
  const direct = [key.remoteJid, key.senderPn, key.remoteJidAlt, key.participantPn].find(value => /@s\.whatsapp\.net$/.test(value ?? ''));
  if (direct) return direct.split('@')[0].split(':')[0];
  if (/@lid$/.test(key.remoteJid ?? '')) {
    try {
      const mapped = await sock.signalRepository?.lidMapping?.getPNForLID?.(key.remoteJid);
      if (mapped) return String(mapped).split('@')[0].split(':')[0];
    } catch { /* Xəritə hələ yoxdur. */ }
  }

  return null;
}

async function media(message, kind, sock) {
  const node = message.message?.[kind];
  if (!node || Number(node.fileLength ?? 0) > MEDIA_LIMIT) return null;
  const bytes = await baileys.downloadMediaMessage(message, 'buffer', {}, { logger: protocolLogger, reuploadRequest: sock.updateMediaMessage });
  if (!bytes || bytes.length > MEDIA_LIMIT) return null;

  return bytes.toString('base64');
}

// Forward only explicitly enabled direct-message sessions.
async function forward(uid, sock, message) {
  const key = message?.key ?? {};
  if (key.fromMe || !key.id || !key.remoteJid || /@(g\.us|broadcast|newsletter)$/.test(key.remoteJid)) return;
  const content = baileys.normalizeMessageContent?.(message.message) ?? message.message ?? {};
  const kind = content.imageMessage ? 'imageMessage' : content.documentMessage ? 'documentMessage' : null;
  const attachment = kind ? content[kind] : null;
  const text = content.conversation ?? content.extendedTextMessage?.text ?? attachment?.caption ?? '';
  const from = await senderPhone(sock, key);
  if (!from || !text.trim() && !attachment) return;
  await sock.lifehubReplies?.remember(from, key.remoteJid).catch(failure => logFailure(logger, 'reply_address_failed', failure));

  const data = kind ? await media({ ...message, message: content }, kind, sock) : null;
  const files = data ? [{ name: attachment.fileName ?? 'photo.jpg', mime: attachment.mimetype?.split(';')[0], data }] : [];
  if (!text.trim() && files.length === 0) return;
  if (await postUpdate(uid, { id: key.id, from, text, files }))
    await sock.readMessages([key]).catch(() => {});
}

const protocolLogger = safeProtocolLogger(logger);
protectLibraryConsole(logger);
const positive = (value, fallback) => Number.isFinite(Number(value)) && Number(value) > 0 ? Number(value) : fallback;
const manager = new SessionManager({
  onError: error => logFailure(logger, 'session_reconnect_failed', error),
  create: async (uid, session, current) => {
    const folder = join(ROOT, uid);
    await mkdir(folder, { recursive: true, mode: 0o700 });
    const { state: auth, saveCreds } = await useMultiFileAuthState(folder);
    const { version } = await fetchLatestBaileysVersion();
    session.messages = new RetryMessageStore(folder, {
      codec: baileys.BufferJSON,
      ttlMs: positive(process.env.WHATSAPP_RETRY_TTL_HOURS, 168) * 3600000,
      maxMessages: Math.max(1, Math.floor(positive(process.env.WHATSAPP_RETRY_MAX_MESSAGES, 1000))),
    });
    await session.messages.prune().catch(error => {
      if (error.code !== 'ENOENT') throw error;
    });
    const sock = makeWASocket({
      version, auth: guardAuthState(auth, session, current), logger: protocolLogger,
      browser: ['ISO Notifications', 'Chrome', '1.0.0'],
      markOnlineOnConnect: false, syncFullHistory: false,
      getMessage: async key => {
        const message = await session.messages.get(key);
        logger.info({ event: 'retry_message_lookup', found: Boolean(message) });
        return message;
      },
    });
    session.sock = sock;
    session.replies = sock.lifehubReplies = new ReplyAddressBook(folder);
    sock.ev.on('creds.update', () => {
      if (!current()) return;
      session.credentials = session.credentials.then(() => saveCreds())
        .catch(error => logFailure(logger, 'credentials_save_failed', error));
    });
    sock.ev.on('messages.update', updates => {
      if (!current()) return;
      for (const update of updates) {
        const status = STATUS_NAMES[update?.update?.status], id = update?.key?.id;
        if (status && id) void report(uid, id, status);
      }
    });
    if (INBOUND_URL && INBOUND_TOKEN && INBOUND_SESSIONS.has(uid)) {
      sock.ev.on('messages.upsert', ({ messages, type }) => {
        if (!current() || type !== 'notify') return;
        for (const message of messages ?? []) {
          void forward(uid, sock, message).catch(failure => logFailure(logger, 'inbound_forward_failed', failure));
        }
      });
    }
    sock.ev.on('connection.update', update => {
      if (!current()) return;
      void (async () => {
        if (update.qr) {
          const qr = await QRCode.toDataURL(update.qr);
          if (!current()) return;
          if (session.status !== 'connected' && session.status !== 'disconnected') {
            session.qr = qr; session.status = 'qr';
          }
        }
        if (update.connection === 'open') {
          session.status = 'connected'; session.qr = null; session.error = null;
          session.phone = (sock.user?.id ?? '').split(':')[0] || null;
        }
        if (update.connection === 'close') {
          const code = new Boom(update.lastDisconnect?.error)?.output?.statusCode;
          manager.disconnected(uid, session, {
            loggedOut: code === DisconnectReason.loggedOut,
            error: 'connection_closed',
          });
        }
      })().catch(error => logFailure(logger, 'connection_event_failed', error));
    });
  },
  dispose: async (uid, session, wipe) => {
    await Promise.allSettled([session?.credentials, session?.keys]);
    try { if (wipe && session?.sock) await session.sock.logout(); } catch { /* Already disconnected. */ }
    try { session?.sock?.end?.(); } catch { /* Already disconnected. */ }
    if (wipe) await rm(join(ROOT, uid), { recursive: true, force: true });
  },
});
const state = uid => manager.state(uid);
const open = (uid, options) => manager.open(uid, options);
const closeSession = (uid, options) => manager.close(uid, options);

/** Nömrəni WhatsApp ünvanına çevirir: yalnız rəqəmlər qalır. */
function jid(phone) {
  const digits = String(phone ?? '').replace(/\D+/g, '');

  return digits ? `${digits}@s.whatsapp.net` : null;
}

const app = express();

// Giriş yoxlaması gövdəni oxumazdan əvvəldir: aşağıdakı böyük limit yalnız tokeni olana açıqdır.
app.use((request, response, next) => {
  if (request.path === '/health') return next();
  const expected = Buffer.from(`Bearer ${TOKEN}`);
  const actual = Buffer.from(request.get('authorization') ?? '');
  if (!TOKEN || actual.length !== expected.length || !timingSafeEqual(actual, expected)) {
    return response.status(401).json({ message: 'unauthorized' });
  }

  return next();
});

// Mesaj göndərişi base64 qoşma daşıya bilər (sənəd PDF-i, qəbul şəkli); qalan uclar kiçik qalır.
app.use('/sessions/:uid/messages', express.json({ limit: '25mb' }));
app.use(express.json({ limit: '256kb' }));

app.get('/health', (_request, response) => response.json({ ok: true, sessions: manager.sessions.size }));

app.param('uid', (request, response, next, uid) => {
  if (!/^[a-zA-Z0-9_-]{1,128}$/.test(uid)) return response.status(422).json({ message: 'invalid_session' });
  next();
});

app.get('/sessions/:uid', (request, response) => response.json(state(request.params.uid)));

app.post('/sessions/:uid/link', async (request, response) => {
  try {
    await open(request.params.uid, { reset: Boolean(request.body?.reset) });

    /*
     * QR dərhal hazır olmur — WhatsApp onu bir neçə yüz millisaniyədən sonra göndərir.
     * Ekranı boş qaytarmaqdansa qısa gözləyirik: adam «qoş» basıb heç nə görməməlidir.
     */
    for (let attempt = 0; attempt < 30 && !state(request.params.uid).qr; attempt++) {
      if (state(request.params.uid).status === 'connected') break;
      await new Promise((resolve) => setTimeout(resolve, 200));
    }

    return response.json(state(request.params.uid));
  } catch (failure) {
    logFailure(logger, 'session_link_failed', failure);

    return response.status(500).json({ message: 'session_link_failed' });
  }
});

app.delete('/sessions/:uid', async (request, response) => {
  try {
    await closeSession(request.params.uid, { wipe: true });
    return response.json({ uid: request.params.uid, status: 'disconnected' });
  } catch (failure) {
    logFailure(logger, 'session_unlink_failed', failure);
    return response.status(500).json({ message: 'session_unlink_failed' });
  }
});

app.post('/sessions/:uid/messages', async (request, response) => {
  const uid = request.params.uid;
  const delivery = request.get('Idempotency-Key') ?? '';
  const target = jid(request.body?.to);
  const text = String(request.body?.text ?? '').trim();
  const files = request.body?.files ?? [];
  if (!/^[A-Za-z0-9_:-]{8,128}$/.test(delivery))
    return response.status(422).json({ message: 'invalid_idempotency_key' });
  if (!target) return response.status(422).json({ message: 'invalid_phone' });
  if (!Array.isArray(files) || files.length > 6 || (!text && files.length === 0))
    return response.status(422).json({ message: 'invalid_message' });

  const contents = text ? [{ text }] : [];
  let total = 0;
  for (const file of files) {
    const data = Buffer.from(String(file?.data ?? ''), 'base64');
    total += data.length;
    if (data.length === 0 || data.length > MEDIA_LIMIT || total > 18 * 1024 * 1024)
      return response.status(422).json({ message: 'attachment_size' });
    const mimetype = String(file?.mime ?? 'application/octet-stream');
    const fileName = String(file?.name ?? 'file').replace(/[\\/\r\n]+/g, '_').slice(0, 120);
    contents.push(['image/jpeg', 'image/png'].includes(mimetype)
      ? { image: data, mimetype } : { document: data, mimetype, fileName });
  }

  const hash = createHash('sha256').update(JSON.stringify({ target, text, files })).digest('hex');
  try {
    return await manager.use(uid, async session => {
      const directory = join(ROOT, uid, 'deliveries');
      const ledger = join(directory, createHash('sha256').update(delivery).digest('hex') + '.json');
      let saved;
      try { saved = JSON.parse(await readFile(ledger, 'utf8')); }
      catch (error) { if (error.code !== 'ENOENT') throw error; }
      if (saved && saved.hash !== hash) return response.status(409).json({ message: 'idempotency_conflict' });
      if (saved?.sent === contents.length)
        return response.json({ id: saved.id, files_sent: files.length });
      if (!session?.sock || session.status !== 'connected')
        return response.status(409).json({ message: 'session_not_connected' });

      const reply = await session.replies?.get(target.split('@')[0]).catch(() => null);
      const [known] = reply ? [{ exists: true, jid: reply }] : await session.sock.onWhatsApp(target);
      if (!known?.exists) return response.status(422).json({ message: 'not_on_whatsapp' });

      await mkdir(directory, { recursive: true, mode: 0o700 });
      const partId = part => createHash('sha256').update(`${uid}:${delivery}:${part}`).digest('hex').slice(0, 32).toUpperCase();
      const state = saved ?? { hash, id: partId(0), sent: 0, created: Date.now() };
      for (let index = state.sent; index < contents.length; index++) {
        await sendPersisted(session, known.jid, contents[index], baileys.generateWAMessage, protocolLogger, partId(index));
        state.sent = index + 1;
        const temp = ledger + '.tmp';
        await writeFile(temp, JSON.stringify(state), { mode: 0o600 });
        await rename(temp, ledger);
      }
      return response.json({ id: state.id, files_sent: files.length });
    });
  } catch (failure) {
    logFailure(logger, 'message_send_failed', failure);
    return response.status(502).json({ message: 'message_send_failed' });
  }
});

/** Yenidən qalxanda diskdəki sessiyalar dirçəldilir: QR bir dəfə oxunur. */
async function restore() {
  if (!existsSync(ROOT)) return;

  for (const entry of await readdir(ROOT, { withFileTypes: true })) {
    if (!entry.isDirectory() || !/^[a-zA-Z0-9_-]{1,128}$/.test(entry.name)) continue;
    open(entry.name).catch(failure => logFailure(logger, 'session_restore_failed', failure));
  }
}

app.listen(PORT, '0.0.0.0', async () => {
  await mkdir(ROOT, { recursive: true });
  await restore();
});
