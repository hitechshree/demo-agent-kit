import {
  ParticipantKind,
  Room,
  RoomEvent,
  Track,
  type RemoteParticipant,
  type RemoteTrack,
} from 'livekit-client';
import {
  addCaption,
  CaptionIds,
  CAPTIONS_TOPIC,
  parseCaptionMessage,
  parseConfig,
  PRODUCT_TRACK,
  shouldPlayAudio,
  STAGE_TOPIC,
  stageReadyMessage,
  TRANSCRIPTION_STREAM,
  urlWithoutToken,
  type Caption,
} from './stage.ts';

const READY_ATTEMPTS = 3;
const READY_RETRY_MS = 1000;
const loadedAt = performance.now();
const video = document.getElementById('product') as HTMLVideoElement;
const captionsEl = document.getElementById('captions') as HTMLDivElement;
const statusEl = document.getElementById('status') as HTMLDivElement;
const captionIds = new CaptionIds();
let lines: readonly Caption[] = [];
let readyState: 'waiting' | 'sending' | 'sent' = 'waiting';

function setStatus(text: string): void {
  statusEl.textContent = text;
  statusEl.hidden = text.length === 0;
}

function showCaption(caption: Caption): void {
  lines = addCaption(lines, caption);
  captionsEl.replaceChildren(
    ...lines.map((line) => {
      const div = document.createElement('div');
      div.className = 'line';
      div.textContent = line.text; // textContent only: captions are never parsed as HTML
      return div;
    }),
  );
}

const isAgent = (participant: RemoteParticipant | undefined): boolean => participant?.kind === ParticipantKind.AGENT;

/** Posts stage_ready once, retrying a failed publish; the worker waits for it before speaking. */
async function sendReady(room: Room): Promise<void> {
  if (readyState !== 'waiting') return;
  readyState = 'sending';
  const message = stageReadyMessage(performance.now(), loadedAt);
  for (let attempt = 1; attempt <= READY_ATTEMPTS; attempt += 1) {
    try {
      await room.localParticipant.publishData(message, { reliable: true, topic: STAGE_TOPIC });
      readyState = 'sent';
      setStatus('');
      return;
    } catch {
      await new Promise((resolve) => setTimeout(resolve, READY_RETRY_MS));
    }
  }
  readyState = 'waiting'; // the next rendered frame tries again
  setStatus('Stage not ready');
}

function watchFirstFrame(room: Room): void {
  // requestVideoFrameCallback fires when a frame is actually presented; 'playing' is the backstop.
  const onFrame = (): void => {
    void sendReady(room);
    if (readyState !== 'sent') video.requestVideoFrameCallback(onFrame);
  };
  video.requestVideoFrameCallback(onFrame);
  video.addEventListener('playing', () => void sendReady(room), { once: true });
}

/** Agent participants only: the product video track and the agent's voice. Nothing else is rendered or played. */
function onTrack(room: Room, track: RemoteTrack, trackName: string, participant: RemoteParticipant): void {
  if (!isAgent(participant)) return;
  if (track.kind === Track.Kind.Video) {
    if (trackName !== PRODUCT_TRACK) return;
    track.attach(video);
    watchFirstFrame(room);
    return;
  }
  if (shouldPlayAudio(isAgent(participant), track.kind)) document.body.append(track.attach());
}

function onTrackGone(track: RemoteTrack): void {
  for (const element of track.detach()) {
    if (element !== video) element.remove();
  }
}

async function startAudio(room: Room): Promise<void> {
  try {
    await room.startAudio();
  } catch {
    setStatus('Audio blocked');
  }
}

async function main(): Promise<void> {
  const config = parseConfig(location.search, import.meta.env['VITE_LIVEKIT_URL'] as string | undefined);
  history.replaceState(null, '', urlWithoutToken(location.href));
  captionsEl.hidden = !config.captions;
  const room = new Room({ adaptiveStream: false, dynacast: false });
  room.on(RoomEvent.TrackSubscribed, (track, publication, participant) =>
    onTrack(room, track, publication.trackName, participant),
  );
  room.on(RoomEvent.TrackUnsubscribed, (track) => onTrackGone(track));
  room.on(RoomEvent.AudioPlaybackStatusChanged, () => {
    if (!room.canPlaybackAudio) void startAudio(room);
  });
  room.on(RoomEvent.DataReceived, (payload, participant, _kind, topic) => {
    if (topic !== CAPTIONS_TOPIC || !isAgent(participant)) return;
    const speaker = participant?.identity ?? 'agent';
    const caption = parseCaptionMessage(payload, '');
    if (caption === null) return;
    showCaption(caption.id === '' ? { ...caption, id: captionIds.next(speaker, caption.final) } : caption);
  });
  room.registerTextStreamHandler(TRANSCRIPTION_STREAM, async (reader, participant) => {
    if (!isAgent(room.remoteParticipants.get(participant.identity))) return;
    const attrs = reader.info.attributes ?? {};
    const id = attrs['lk.segment_id'] ?? reader.info.id;
    let text = '';
    for await (const chunk of reader) {
      text += chunk;
      showCaption({ id, speaker: participant.identity, text, final: false });
    }
    showCaption({ id, speaker: participant.identity, text, final: true });
  });
  room.on(RoomEvent.Disconnected, () => setStatus('Disconnected'));
  await room.connect(config.livekitUrl, config.token, { autoSubscribe: true });
  await startAudio(room);
  setStatus('Waiting for the product...');
}

// The page is visible in the meeting: show a short status, never error details.
main().catch(() => setStatus('Stage could not connect'));
