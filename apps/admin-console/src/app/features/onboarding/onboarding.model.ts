import { OnboardingStatus, OnboardingStepKey } from '../../core/api/api.models';

/** Phase 3 exit criterion: a pilot tenant goes live within one working day (8 hours) of our team's time. */
export const TIME_TO_LIVE_TARGET_S = 8 * 3600;

export const STEP_TITLES: Record<OnboardingStepKey, string> = {
  app: 'Create the target app',
  credentials: 'Store the demo account',
  map: 'Publish a product map',
  persona: 'Set up a persona',
  knowledge: 'Add knowledge',
  widget: 'Install the widget',
};

export interface TimeToLive {
  live: boolean;
  seconds: number;
  withinTarget: boolean;
  /** Share of the target used, 0-100 (capped). */
  pct: number;
}

/** The tracker: time to live once live, otherwise time elapsed since the app was created. */
export function timeToLive(status: OnboardingStatus): TimeToLive {
  const seconds = status.time_to_live_s ?? status.elapsed_s;
  return {
    live: status.live_at !== null,
    seconds,
    withinTarget: seconds <= TIME_TO_LIVE_TARGET_S,
    pct: Math.min(100, Math.round((seconds / TIME_TO_LIVE_TARGET_S) * 100)),
  };
}

/** The first step not done yet (the wizard opens it), or null when everything is done. */
export function nextStep(status: OnboardingStatus): OnboardingStepKey | null {
  return status.steps.find((s) => !s.done)?.key ?? null;
}

/** `<script>` tag for the tenant's site (06-frontend.md section 1); the publishable key comes from Settings (admin+). */
export function widgetSnippet(appId: string, widgetKey: string | null): string {
  return (
    '<script src="https://cdn.<domain>/widget/v1/widget.js" async\n' +
    `        data-key="${widgetKey ?? 'pk_live_...'}" data-app="${appId}" data-position="bottom-right"\n` +
    '        data-label="See it live" data-language="auto" data-theme="auto"></script>'
  );
}
