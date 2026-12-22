// `window.DemoAgent.on(event, cb)` events (06-frontend.md section 1.1).
export const WIDGET_EVENTS = [
  'ready',
  'opened',
  'session_started',
  'lead_captured',
  'booking_made',
  'session_ended',
  'error',
] as const;

export type WidgetEventName = (typeof WIDGET_EVENTS)[number];
export type WidgetListener = (detail: Readonly<Record<string, unknown>>) => void;

export function isWidgetEvent(name: unknown): name is WidgetEventName {
  return WIDGET_EVENTS.some((event) => event === name);
}

/** Minimal emitter; a throwing host-page listener never breaks the widget or the other listeners. */
export class Emitter {
  private readonly listeners = new Map<WidgetEventName, readonly WidgetListener[]>();

  on(name: WidgetEventName, listener: WidgetListener): () => void {
    this.listeners.set(name, [...(this.listeners.get(name) ?? []), listener]);
    return () => this.listeners.set(name, (this.listeners.get(name) ?? []).filter((item) => item !== listener));
  }

  emit(name: WidgetEventName, detail: Readonly<Record<string, unknown>>): void {
    for (const listener of this.listeners.get(name) ?? []) {
      try {
        listener(Object.freeze({ ...detail }));
      } catch (error) {
        queueMicrotask(() => {
          throw error; // reported to the page's error handlers, outside the widget's call stack
        });
      }
    }
  }
}
