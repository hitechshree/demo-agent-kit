// Production entry: the stage page loaded by the meeting bot at /stage/<session_id>?t=<jwt>.
import './stage.css';

import { StageApp } from './app.ts';
import { LiveKitStageRoom } from './livekit-room.ts';
import { parseConfig, urlWithoutToken } from './stage.ts';
import { initialState } from './state.ts';
import { DomStageView } from './view.ts';

const view = new DomStageView(document);
const clock = {
  now: () => performance.now(),
  sleep: (ms: number) => new Promise<void>((resolve) => setTimeout(resolve, ms)),
};

try {
  const config = parseConfig(location.search, import.meta.env['VITE_LIVEKIT_URL'] as string | undefined);
  history.replaceState(null, '', urlWithoutToken(location.href));
  const room = new LiveKitStageRoom(config.livekitUrl, config.token);
  void new StageApp(room, view, { captions: config.captions, pageOrigin: location.origin, clock }).start();
} catch {
  // The page is visible in the meeting: show a short status, never error details.
  view.render({ ...initialState(false), status: 'Stage could not connect' });
}
