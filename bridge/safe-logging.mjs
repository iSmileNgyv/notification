const levels = ['trace', 'debug', 'info', 'warn', 'error', 'fatal'];
function category(args) {
  const text = args.filter(value => typeof value === 'string').join(' ');
  if (/retry.*message.*not available/i.test(text)) return 'retry_message_missing';
  if (/error in sending message again/i.test(text)) return 'retry_failed';
  if (/decrypt|bad mac|session error/i.test(text)) return 'decrypt_failed';
  if (/clos.*session/i.test(text)) return 'crypto_session_closed';
  if (/connection.*clos|stream errored/i.test(text)) return 'connection_closed';
  return 'protocol_event';
}
/** Neither pino's protocol bindings nor libsignal's raw console may dump keys/body. */
export function safeProtocolLogger(base) {
  const safe = { get level() { return base.level; }, child() { return safe; } };
  for (const level of levels) safe[level] = (...args) => base[level]({ event: 'whatsapp_protocol', category: category(args) });
  return safe;
}
export function protectLibraryConsole(base, target = console) {
  const originals = {};
  for (const method of ['log', 'info', 'debug', 'warn', 'error', 'trace', 'dir']) {
    originals[method] = target[method];
    target[method] = (...args) => base[method === 'error' ? 'error' : method === 'warn' ? 'warn' : 'info']({ event: 'whatsapp_library', category: category(args) });
  }
  return () => Object.assign(target, originals);
}
export function logFailure(logger, event, error) {
  const code = error?.output?.statusCode;
  logger.error({ event, error_type: error instanceof TypeError ? 'TypeError' : 'Error', ...(Number.isInteger(code) ? { status_code: code } : {}) });
}
