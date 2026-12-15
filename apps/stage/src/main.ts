import { ParticipantKind, Room, RoomEvent, Track, type RemoteTrack, type RemoteParticipant } from 'livekit-client';
import {
  addCaption,
  CAPTIONS_TOPIC,
  parseCaptionMessage,
  parseConfig,
  PRODUCT_TRACK,
  shouldPlayAudio,
  STAGE_TOPIC,
  stageReadyMessage,
  TRANSCRIPTION_STREAM,
  type Caption,
} from './stage.ts';

const loadedAt = performance.now();
const video = document.getElementById('product') as HTMLVideoElement;
const captionsEl = document.getElementById('captions') as HTMLDivElement;
const statusEl = document.getElementById('status') as HTMLDivElement;
let lines: readonly Caption[] = [];
let readySent = false;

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

function onFirstFrame(room: Room): void {
  const send = (): void => {
    if (readySent) return;
    readySent = true;
    setStatus('');
    void room.localParticipant.publishData(stageReadyMessage(performance.now(), loadedAt), {
      reliable: true,
      topic: STAGE_TOPIC,
    });
  };
  // requestVideoFrameCallback fires when a frame is actually presented; 'playing' is the backstop.
  video.requestVideoFrameCallback(() => send());
  video.addEventListener('playing', send, { once: true });
}

/** Agent participants only: the product video track and the agent's voice. Nothing else is rendered or played. */
function onTrack(room: Room, track: RemoteTrack, trackName: string, participant: RemoteParticipant): void {
  if (participant.kind !== ParticipantKind.AGENT) return;
  if (track.kind === Track.Kind.Video) {
    if (trackName !== PRODUCT_TRACK) return;
    track.attach(video);
    onFirstFrame(room);
    return;
  }
  if (shouldPlayAudio(true, track.kind)) document.body.append(track.attach());
}

async function main(): Promise<void> {
  const config = parseConfig(location.search, import.meta.env['VITE_LIVEKIT_URL'] as string | undefined);
  captionsEl.hidden = !config.captions;
  const room = new Room({ adaptiveStream: false, dynacast: false });
  room.on(RoomEvent.TrackSubscribed, (track, publication, participant) =>
    onTrack(room, track, publication.trackName, participant),
  );
  room.on(RoomEvent.DataReceived, (payload, participant, _kind, topic) => {
    if (topic !== CAPTIONS_TOPIC || participant?.kind !== ParticipantKind.AGENT) return;
    const caption = parseCaptionMessage(payload, `${participant?.identity ?? 'agent'}-${Date.now()}`);
    if (caption !== null) showCaption(caption);
  });
  room.registerTextStreamHandler(TRANSCRIPTION_STREAM, async (reader, participant) => {
    if (room.remoteParticipants.get(participant.identity)?.kind !== ParticipantKind.AGENT) return;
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
  setStatus('Waiting for the product...');
}

main().catch((err: unknown) => setStatus(`Stage error: ${err instanceof Error ? err.message : 'unknown'}`));
