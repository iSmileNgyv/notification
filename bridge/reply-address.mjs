import { mkdir, readFile, writeFile, rename } from 'node:fs/promises';
import { randomUUID } from 'node:crypto';
import { join } from 'node:path';

/**
 * Adamın bizə yazdığı ünvan (`…@lid`), nömrəyə görə.
 *
 * Yeni WhatsApp söhbəti gizli adla (LID) aparır və telefon həmin ad üçün ayrıca şifrə sessiyası saxlayır.
 * Cavabı nömrəyə (`…@s.whatsapp.net`) göndərəndə Baileys köhnə nömrə sessiyası ilə şifrələyir, telefon mesajı
 * aça bilmir, «mesaj gözlənilir» göstərib yenidən göndərmə istəyir — mesaj yalnız bir müddət sonra açılır.
 * Ona görə cavab adamın özünün yazdığı ünvana gedir. Diskdə saxlanılır ki, körpü yenidən qalxanda itməsin.
 */
export class ReplyAddressBook {
  constructor(folder) {
    this.file = join(folder, 'reply-addresses.json');
    this.folder = folder;
    this.map = null;
  }

  async load() {
    if (this.map) return this.map;
    try {
      this.map = JSON.parse(await readFile(this.file, 'utf8')) ?? {};
    } catch (error) {
      if (error.code !== 'ENOENT' && !(error instanceof SyntaxError)) throw error;
      this.map = {};
    }

    return this.map;
  }

  async get(phone) {
    return (await this.load())[phone] ?? null;
  }

  async remember(phone, jid) {
    if (!phone || !/@lid$/.test(jid ?? '')) return;
    const map = await this.load();
    if (map[phone] === jid) return;
    map[phone] = jid;
    await mkdir(this.folder, { recursive: true, mode: 0o700 });
    const temp = this.file + '.' + randomUUID() + '.tmp';
    await writeFile(temp, JSON.stringify(map), { mode: 0o600 });
    await rename(temp, this.file);
  }
}
