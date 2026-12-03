import { mkdir, readFile, writeFile, rename, readdir, stat, unlink } from 'node:fs/promises';
import { createHash, randomUUID } from 'node:crypto';
import { join } from 'node:path';

/** Only our outgoing protobuf messages, not the account's incoming chat history. */
export class RetryMessageStore {
  constructor(folder, { ttlMs = 7 * 86400000, maxMessages = 1000, codec = {}, now = Date.now } = {}) {
    this.folder = join(folder, 'retry-messages');
    this.ttlMs = ttlMs; this.maxMessages = maxMessages; this.codec = codec; this.now = now;
  }
  file(id) { return join(this.folder, createHash('sha256').update(id).digest('hex') + '.json'); }
  async put(key, message) {
    if (!key?.id || !key.fromMe || !message) return;
    await mkdir(this.folder, { recursive: true, mode: 0o700 });
    const file = this.file(key.id), temp = file + '.' + randomUUID() + '.tmp';
    try {
      await writeFile(temp, JSON.stringify({ expires: this.now() + this.ttlMs, message }, this.codec.replacer), { mode: 0o600, flag: 'wx' });
      await rename(temp, file);
    } finally { await unlink(temp).catch(error => { if (error.code !== 'ENOENT') throw error; }); }
    await this.prune(file);
  }
  async get(key) {
    if (!key?.id) return undefined;
    try {
      const value = JSON.parse(await readFile(this.file(key.id), 'utf8'), this.codec.reviver);
      if (value.expires <= this.now()) return undefined;
      return value.message;
    } catch (error) { if (error.code === 'ENOENT' || error instanceof SyntaxError) return undefined; throw error; }
  }
  async prune(keepFile) {
    const entries = await readdir(this.folder);
    const rows = [];
    for (const name of entries) {
      if (!/^[a-f0-9]{64}\.json$/.test(name)) continue;
      const file = join(this.folder, name);
      try {
        const value = JSON.parse(await readFile(file, 'utf8'));
        if (value.expires <= this.now()) await unlink(file);
        else rows.push({ file, time: (await stat(file)).mtimeMs });
      } catch (error) { if (error.code !== 'ENOENT') throw error; }
    }
    rows.sort((a, b) => Number(b.file === keepFile) - Number(a.file === keepFile) || b.time - a.time);
    for (const row of rows.slice(this.maxMessages)) await unlink(row.file).catch(error => { if (error.code !== 'ENOENT') throw error; });
  }
}

/** Persist the exact generated protobuf BEFORE relay: a retry can arrive immediately. */
export async function sendPersisted(session, jid, content, generate, logger, messageId) {
  // Şəkil/sənəd faylı WhatsApp serverinə `upload` ilə yüklənir — onsuz media mesajı TypeError verir (yalnız mətn gedirdi).
  const message = await generate(jid, content, { userJid: session.sock.user.id, logger, upload: session.sock.waUploadToServer, messageId });
  await session.messages.put(message.key, message.message);
  await session.sock.relayMessage(jid, message.message, { messageId: message.key.id });
  session.sock.ev.emit('messages.upsert', { messages: [message], type: 'append' });
  return message;
}
