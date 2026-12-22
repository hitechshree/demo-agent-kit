// StageRoom over a LiveKit Room. Only the agent participant is listened to: its `product` video track, its voice,
// its data messages and its transcription streams. Every other participant is ignored (06-frontend.md section 2).
import {
  ParticipantKind,
  Room,
  RoomEvent,
  Track,
  type Participant,
  type RemoteParticipant,
  type RemoteTrack,
} from 'livekit-client';

import type { StageRoom, StageRoomHandlers } from './app.ts';
import { PRODUCT_TRACK, shouldPlayAudio, TRANSCRIPTION_STREAM } from './stage.ts';

const isAgent = (participant: Participant | undefined): boolean => participant?.kind === ParticipantKind.AGENT;

export class LiveKitStageRoom implements StageRoom {
  private readonly room = new Room({ adaptiveStream: false, dynacast: false });
  private handlers: StageRoomHandlers | undefined;

  private readonly url: string;
  private readonly token: string;

  constructor(url: string, token: string) {
    this.url = url;
    this.token = token;
  }

  listen(h: StageRoomHandlers): void {
    this.handlers = h;
    const room = this.room;
    room.on(RoomEvent.TrackSubscribed, (track, publication, participant) =>
      this.onTrack(h, track, publication.trackName, participant),
    );
    room.on(RoomEvent.TrackUnsubscribed, (track) => {
      for (const element of track.detach()) if (!(element instanceof HTMLVideoElement)) element.remove();
    });
    room.on(RoomEvent.AudioPlaybackStatusChanged, () => {
      if (!room.canPlaybackAudio) h.audioBlocked();
    });
    room.on(RoomEvent.ActiveSpeakersChanged, (speakers) => h.speaking(speakers.some((s) => isAgent(s))));
    room.on(RoomEvent.ParticipantConnected, (participant) => {
      if (isAgent(participant) && participant.name) h.agentName(participant.name);
    });
    room.on(RoomEvent.DataReceived, (payload, participant, _kind, topic) => {
      if (topic === undefined || !isAgent(participant)) return;
      h.data(topic, payload, participant?.identity ?? 'agent');
    });
    room.on(RoomEvent.Disconnected, () => h.disconnected());
    room.registerTextStreamHandler(TRANSCRIPTION_STREAM, async (reader, from) => {
      const participant = room.remoteParticipants.get(from.identity);
      if (!isAgent(participant)) return;
      const id = (reader.info.attributes ?? {})['lk.segment_id'] ?? reader.info.id;
      let text = '';
      for await (const chunk of reader) {
        text += chunk;
        h.caption({ id, speaker: from.identity, text, final: false });
      }
      h.caption({ id, speaker: from.identity, text, final: true });
    });
  }

  private onTrack(h: StageRoomHandlers, track: RemoteTrack, trackName: string, participant: RemoteParticipant): void {
    if (!isAgent(participant)) return;
    if (participant.name) h.agentName(participant.name);
    if (track.kind === Track.Kind.Video) {
      if (trackName === PRODUCT_TRACK) h.productVideo({ attach: (video) => void track.attach(video) });
      return;
    }
    if (shouldPlayAudio(true, track.kind)) document.body.append(track.attach());
  }

  async connect(): Promise<void> {
    await this.room.connect(this.url, this.token, { autoSubscribe: true });
    for (const participant of this.room.remoteParticipants.values()) {
      // An agent already in the room raises no ParticipantConnected event.
      if (isAgent(participant) && participant.name) this.handlers?.agentName(participant.name);
    }
  }

  async startAudio(): Promise<boolean> {
    try {
      await this.room.startAudio();
      return true;
    } catch {
      return false;
    }
  }

  async publish(topic: string, payload: Uint8Array<ArrayBuffer>): Promise<void> {
    await this.room.localParticipant.publishData(payload, { reliable: true, topic });
  }
}
