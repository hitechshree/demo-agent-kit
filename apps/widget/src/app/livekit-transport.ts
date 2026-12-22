// LiveKit room for the widget (06-frontend.md 1.4). Lazy chunk: only fetched when a demo starts. Not unit-tested
// here (needs WebRTC); the in-room check is a manual step (HUMAN-TODO, ADR 0018).
import {
  ParticipantKind,
  Room,
  RoomEvent,
  Track,
  type Participant,
  type RemoteParticipant,
  type RemoteTrack,
} from 'livekit-client';
import type { Transport, TransportEvent } from './transport.ts';

export const PRODUCT_TRACK = 'product';
export const TRANSCRIPTION_STREAM = 'lk.transcription';
const AGENT_PREFIX = 'agent_';

/** The worker joins with an agent token (`agent: true`, identity `agent_<worker id>`). */
export function isAgent(participant: Participant | undefined): boolean {
  if (!participant) return false;
  return participant.kind === ParticipantKind.AGENT || participant.identity.startsWith(AGENT_PREFIX);
}

export class LiveKitTransport implements Transport {
  private readonly room = new Room({ adaptiveStream: true, dynacast: false });

  async connect(url: string, token: string, onEvent: (event: TransportEvent) => void): Promise<void> {
    const room = this.room;
    room.on(RoomEvent.TrackSubscribed, (track: RemoteTrack, publication, participant: RemoteParticipant) => {
      if (!isAgent(participant)) return;
      if (track.kind === Track.Kind.Video && publication.trackName === PRODUCT_TRACK) {
        onEvent({ type: 'video', track: track.mediaStreamTrack });
      } else if (track.kind === Track.Kind.Audio) {
        onEvent({ type: 'audio', track: track.mediaStreamTrack });
      }
    });
    room.on(RoomEvent.TrackUnsubscribed, (track: RemoteTrack, _publication, participant: RemoteParticipant) => {
      if (!isAgent(participant)) return;
      onEvent({ type: track.kind === Track.Kind.Video ? 'video' : 'audio', track: null });
    });
    room.on(RoomEvent.DataReceived, (payload, participant, _kind, topic) => {
      if (isAgent(participant) && topic) onEvent({ type: 'data', topic, payload });
    });
    room.on(RoomEvent.ActiveSpeakersChanged, (speakers: Participant[]) =>
      onEvent({ type: 'speaking', speaking: speakers.some((speaker) => isAgent(speaker)) }),
    );
    room.on(RoomEvent.ParticipantDisconnected, (participant: RemoteParticipant) => {
      if (isAgent(participant)) onEvent({ type: 'agent_left' });
    });
    room.on(RoomEvent.Reconnecting, () => onEvent({ type: 'connection', state: 'reconnecting' }));
    room.on(RoomEvent.SignalReconnecting, () => onEvent({ type: 'connection', state: 'reconnecting' }));
    room.on(RoomEvent.Reconnected, () => onEvent({ type: 'connection', state: 'reconnected' }));
    room.on(RoomEvent.Disconnected, () => onEvent({ type: 'connection', state: 'disconnected' }));
    // LiveKit Agents publishes transcriptions as text streams: the agent's speech and the visitor's own words.
    room.registerTextStreamHandler(TRANSCRIPTION_STREAM, async (reader, from) => {
      const mine = from.identity === room.localParticipant.identity;
      if (!mine && !isAgent(room.remoteParticipants.get(from.identity))) return;
      const speaker = mine ? 'you' : 'agent';
      const id = reader.info.attributes?.['lk.segment_id'] ?? reader.info.id;
      let text = '';
      for await (const chunk of reader) {
        text += chunk;
        onEvent({ type: 'caption', caption: { speaker, text: text.slice(0, 500), final: false, id } });
      }
      onEvent({ type: 'caption', caption: { speaker, text: text.slice(0, 500), final: true, id } });
    });
    await room.connect(url, token, { autoSubscribe: true });
    await room.startAudio().catch(() => undefined); // started from a click; a block is retried by the next click
  }

  async publishMic(track: MediaStreamTrack): Promise<void> {
    await this.room.localParticipant.publishTrack(track, { source: Track.Source.Microphone, name: 'microphone' });
  }

  async setMicEnabled(enabled: boolean): Promise<void> {
    const publication = this.room.localParticipant.getTrackPublication(Track.Source.Microphone);
    if (enabled) await publication?.unmute();
    else await publication?.mute();
  }

  async send(topic: string, payload: Uint8Array<ArrayBuffer>): Promise<void> {
    await this.room.localParticipant.publishData(payload, { reliable: true, topic });
  }

  async disconnect(): Promise<void> {
    await this.room.disconnect();
  }
}
