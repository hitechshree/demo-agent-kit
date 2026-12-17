import { detectPlatform, localToIso, statusLabel } from './meetings.models';

describe('meetings models', () => {
  it('detects the same meeting hosts as the server', () => {
    expect(detectPlatform('https://acme.zoom.us/j/123?pwd=x')).toBe('zoom');
    expect(detectPlatform('https://zoom.us/j/1')).toBe('zoom');
    expect(detectPlatform('https://teams.microsoft.com/l/meetup-join/abc')).toBe('teams');
    expect(detectPlatform('https://teams.live.com/meet/1')).toBe('teams');
    expect(detectPlatform(' https://meet.google.com/abc-defg-hij ')).toBe('meet');
    expect(detectPlatform('http://zoom.us/j/1')).toBeNull();
    expect(detectPlatform('https://zoom.us.evil.test/j/1')).toBeNull();
    expect(detectPlatform('not a url')).toBeNull();
  });

  it('labels bot statuses for the status chip', () => {
    expect(statusLabel('waiting_room')).toBe('Waiting room');
    expect(statusLabel('in_call')).toBe('In call');
    expect(statusLabel('something_new')).toBe('something_new');
  });

  it('turns a local date-time into an ISO instant', () => {
    expect(localToIso('')).toBeNull();
    expect(localToIso('nonsense')).toBeNull();
    expect(localToIso('2026-12-16T14:30')).toBe(new Date('2026-12-16T14:30').toISOString());
  });
});
