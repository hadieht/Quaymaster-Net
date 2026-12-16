import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { api, buildUrl, getActiveHost, setActiveHost } from './client';
import { q } from './hooks';

describe('active host', () => {
  beforeEach(() => setActiveHost(null));
  afterEach(() => {
    setActiveHost(null);
    vi.unstubAllGlobals();
  });

  it('omits ?host= while no host is selected (server default)', () => {
    expect(buildUrl('/containers')).toBe('/api/v1/containers');
  });

  it('adds ?host= to host-scoped GETs and mutations', async () => {
    const fn = vi.fn(async () => new Response('{}', { status: 200 }));
    vi.stubGlobal('fetch', fn);
    setActiveHost('precision');
    await api.get('/containers', { limit: 5 });
    await api.post('/containers/x/actions/start', {});
    const urls = (fn.mock.calls as unknown as [string][]).map((c) => c[0]);
    expect(urls).toEqual([
      '/api/v1/containers?limit=5&host=precision',
      '/api/v1/containers/x/actions/start?host=precision',
    ]);
  });

  it('never sends ?host= to auth or the host list, and keeps an explicit host', () => {
    setActiveHost('precision');
    expect(buildUrl('/auth/me')).toBe('/api/v1/auth/me');
    expect(buildUrl('/system/hosts')).toBe('/api/v1/system/hosts');
    expect(buildUrl('/system/info', { host: 'other' })).toBe('/api/v1/system/info?host=other');
  });

  it('scopes query keys by host but keeps the key prefix for invalidation', () => {
    setActiveHost('a');
    expect(getActiveHost()).toBe('a');
    expect(q.containers().queryKey).toEqual(['containers', 'host:a']);
    expect(q.container('web').queryKey).toEqual(['container', 'web', 'host:a']);
    setActiveHost('b');
    expect(q.containers().queryKey).toEqual(['containers', 'host:b']);
    expect(q.hosts().queryKey).toEqual(['hosts']);
  });
});
