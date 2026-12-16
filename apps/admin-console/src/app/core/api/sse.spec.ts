import { SseParser } from './sse';

describe('SseParser', () => {
  it('parses named events split across chunks', () => {
    const parser = new SseParser();
    expect(parser.push('event: live\nda')).toEqual([]);
    expect(parser.push('ta: [1,2]\n\n')).toEqual([{ event: 'live', data: '[1,2]' }]);
  });

  it('joins multi-line data, ignores comments and defaults the event name', () => {
    const parser = new SseParser();
    const out = parser.push(': keep-alive\r\ndata: a\r\ndata:b\r\n\r\nid: 1\nretry\n\n');
    expect(out).toEqual([{ event: 'message', data: 'a\nb' }]);
  });

  it('handles bare CR line endings', () => {
    expect(new SseParser().push('event: x\rdata: y\r\r')).toEqual([{ event: 'x', data: 'y' }]);
  });
});
