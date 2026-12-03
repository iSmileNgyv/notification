/** Stale sockets cannot overwrite the replacement's Signal keys after disconnect. */
export function guardAuthState(auth, session, current) {
  session.keys = Promise.resolve();
  return { ...auth, keys: { ...auth.keys,
    get: async (...args) => { await session.keys; return current() ? auth.keys.get(...args) : {}; },
    set: data => {
      if (!current()) return Promise.resolve();
      // Already accepted writes must finish before retire reloads this account's auth.
      const write = session.keys.catch(() => {}).then(() => auth.keys.set(data));
      session.keys = write;
      return write;
    },
  } };
}

/** Single owner of each socket. Open/reset/send/logout share a per-account queue. */
export class SessionManager {
  constructor({ create, dispose, onError, delay = 3000, setTimer = setTimeout, clearTimer = clearTimeout }) {
    Object.assign(this, { create, dispose, onError, delay, setTimer, clearTimer });
    this.sessions = new Map(); this.queues = new Map(); this.timers = new Map();
  }
  current(uid, session) { return this.sessions.get(uid) === session; }
  state(uid) {
    const session = this.sessions.get(uid);
    return { uid, status: session?.status ?? 'disconnected', phone: session?.phone ?? null, qr: session?.qr ?? null, error: session?.error ?? null };
  }
  run(uid, task) {
    const next = (this.queues.get(uid) || Promise.resolve()).catch(() => {}).then(task);
    this.queues.set(uid, next);
    const done = () => { if (this.queues.get(uid) === next) this.queues.delete(uid); };
    next.then(done, done);
    return next;
  }
  use(uid, task) { return this.run(uid, () => task(this.sessions.get(uid))); }
  clearReconnect(uid) { this.clearTimer(this.timers.get(uid)); this.timers.delete(uid); }
  async retire(uid, wipe) {
    this.clearReconnect(uid);
    const session = this.sessions.get(uid);
    this.sessions.delete(uid); // Stale close/QR/creds events cannot touch the replacement.
    await this.dispose(uid, session, wipe);
  }
  close(uid, { wipe = false } = {}) { return this.run(uid, () => this.retire(uid, wipe)); }
  open(uid, { reset = false, expected } = {}) {
    return this.run(uid, async () => {
      if (expected && !this.current(uid, expected)) return this.state(uid);
      this.clearReconnect(uid);
      if (reset) await this.retire(uid, true);
      const existing = this.sessions.get(uid);
      if (existing?.sock && existing.status !== 'disconnected') return this.state(uid);
      if (existing) await this.retire(uid, false);
      const session = { sock: null, status: 'connecting', qr: null, phone: null, error: null, credentials: Promise.resolve() };
      this.sessions.set(uid, session);
      try { await this.create(uid, session, () => this.current(uid, session)); }
      catch (error) { await this.retire(uid, false); throw error; }
      return this.state(uid);
    });
  }
  disconnected(uid, session, { loggedOut = false, error = 'closed' } = {}) {
    if (!this.current(uid, session)) return;
    session.status = 'disconnected'; session.error = loggedOut ? 'logged_out' : error;
    if (loggedOut) {
      void this.run(uid, async () => { if (this.current(uid, session)) await this.retire(uid, true); }).catch(this.onError);
    } else if (!this.timers.has(uid)) {
      this.timers.set(uid, this.setTimer(() => {
        this.timers.delete(uid);
        void this.open(uid, { expected: session }).catch(this.onError);
      }, this.delay));
    }
  }
}
