import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { setActiveHost } from './client';
import { openStream, streamUrl } from './stream';

/** Minimal EventSource stand-in: records the URL every stream connects to. */
class FakeEventSource {
  static urls: string[] = [];
  onopen: (() => void) | null = null;
  onerror: (() => void) | null = null;
  constructor(url: string) {
    FakeEventSource.urls.push(url);
  }
  addEventListener(): void {}
  close(): void {}
}

describe('stream URLs carry the selected host', () => {
  beforeEach(() => {
    setActiveHost(null);
    FakeEventSource.urls = [];
    vi.stubGlobal('EventSource', FakeEventSource);
  });
  afterEach(() => {
    setActiveHost(null);
    vi.unstubAllGlobals();
  });

  it('omits ?host= while no host is selected (server default)', () => {
    expect(streamUrl('/events')).toBe('/api/v1/stream/events');
    expect(streamUrl('/logs/web', { tail: 100 })).toBe('/api/v1/stream/logs/web?tail=100');
  });

  it('adds ?host= for the selected host, next to the stream query', () => {
    setActiveHost('precision');
    expect(streamUrl('/events')).toBe('/api/v1/stream/events?host=precision');
    expect(streamUrl('/operations/op-1')).toBe('/api/v1/stream/operations/op-1?host=precision');
    expect(streamUrl('/logs/web', { tail: 100, since: undefined })).toBe(
      '/api/v1/stream/logs/web?tail=100&host=precision',
    );
  });

  it('keeps an explicit host from the query', () => {
    setActiveHost('precision');
    expect(streamUrl('/stats', { host: 'other' })).toBe('/api/v1/stream/stats?host=other');
  });

  it('opens the EventSource on the selected host (operations, logs, events)', () => {
    setActiveHost('remote-1');
    const closers = [
      openStream('/operations/op-7', { events: {} }),
      openStream('/logs/db', { events: {}, query: () => ({ tail: 50 }) }),
      openStream('/events', { events: {} }),
    ];
    closers.forEach((close) => close());
    expect(FakeEventSource.urls).toEqual([
      '/api/v1/stream/operations/op-7?host=remote-1',
      '/api/v1/stream/logs/db?tail=50&host=remote-1',
      '/api/v1/stream/events?host=remote-1',
    ]);
  });
});
