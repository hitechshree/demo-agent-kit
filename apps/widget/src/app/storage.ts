// Visitor id (06-frontend.md 1.2): localStorage key `da_vid`, no cookies; memory when storage is blocked.
export const VISITOR_KEY = 'da_vid';

let memoryId = '';

function newId(): string {
  if (typeof crypto !== 'undefined' && typeof crypto.randomUUID === 'function') return crypto.randomUUID();
  return `v-${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 10)}`;
}

export function visitorId(storage: Pick<Storage, 'getItem' | 'setItem'> | null = safeStorage()): string {
  try {
    const existing = storage?.getItem(VISITOR_KEY);
    if (existing && /^[A-Za-z0-9-]{8,64}$/.test(existing)) return existing;
    const id = newId();
    storage?.setItem(VISITOR_KEY, id);
    if (storage) return id;
  } catch {
    // storage blocked (privacy mode, sandboxed iframe): fall through to memory
  }
  memoryId ||= newId();
  return memoryId;
}

function safeStorage(): Storage | null {
  try {
    return window.localStorage;
  } catch {
    return null;
  }
}
