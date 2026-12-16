import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { api, setActiveHost } from '@/api/client';
import type { ContainerSummary, HostMetrics, HostsResponse } from '@/api/types';
import { HostSelector } from '@/components/layout/HostSelector';
import { ToastProvider } from '@/components/ui';
import { HostProvider, useHost } from '@/state/hostContext';

vi.mock('@/state/auth', () => ({
  useAuth: () => ({ isAdmin: true }),
  useGate: () => () => null,
  useMode: () => ({ mode: undefined, isLoading: false }),
}));
vi.mock('@/state/live', () => ({ useLive: () => ({ latest: {} }) }));

import Dashboard from './Dashboard';
import Containers from './Containers';

const hostInfo = (name: string, docker: 'ok' | 'unreachable') => ({
  name,
  endpoint: `tcp://${name}:2375`,
  docker,
  engineVersion: '27.0',
  apiVersion: '1.46',
  containersRunning: 1,
  containersTotal: 1,
  images: 1,
  cpus: 1,
  memoryTotal: 1,
  selfContainerId: null,
  selfProject: null,
});
const HOSTS: HostsResponse = {
  default: 'local',
  hosts: [hostInfo('local', 'ok'), hostInfo('precision', 'unreachable')],
};

const container = (name: string): ContainerSummary => ({
  id: `id-${name}`,
  shortId: name.slice(0, 12),
  name,
  image: `${name}:latest`,
  imageId: 'sha256:x',
  state: 'running',
  status: 'Up 1 hour',
  health: 'none',
  createdAt: '2026-01-01T00:00:00Z',
  ports: [],
  labels: {},
  composeProject: null,
  composeService: null,
  protectedReason: null,
  mutable: true,
});
const metrics = (cpu: number): HostMetrics => ({
  cpuPercent: cpu,
  load: [0.1, 0.2, 0.3],
  memTotal: 1000,
  memAvailable: 500,
  uptimeSeconds: 60,
  dockerRoot: { path: '/var/lib/docker', total: 100, free: 50 },
  dockerRootError: null,
});

/** Each host answers with its own data, so a page only shows it if it asked the right host. */
const PER_HOST: Record<string, { containers: ContainerSummary[]; host: HostMetrics; os: string }> = {
  local: { containers: [container('web-local')], host: metrics(12), os: 'LocalOS' },
  precision: {
    containers: [container('db-precision'), container('cache-precision')],
    host: metrics(77),
    os: 'PrecisionOS',
  },
};

let calls: { method: string; url: string; at: number }[] = [];
/** jsdom renders the whole Dashboard; under a parallel full-suite run the default 1 s is too tight. */
const SLOW = { timeout: 5000 };

function stubFetch() {
  calls = [];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (url: string, init?: RequestInit) => {
      const method = init?.method ?? 'GET';
      calls.push({ method, url, at: Date.now() });
      const u = new URL(url, 'http://x');
      const hasHost = u.searchParams.has('host');
      const h = u.searchParams.get('host') ?? 'local';
      const d = PER_HOST[h]!;
      const json = (b: unknown, status = 200) => new Response(JSON.stringify(b), { status });
      // Mirrors the server: these endpoints are default-host only.
      const defaultOnly = ['/api/v1/updates', '/api/v1/maintenance/schedules'];
      if (defaultOnly.includes(u.pathname) && hasHost && h !== 'local')
        return json({ error: { code: 'bad_request', message: 'default only' } }, 400);
      switch (u.pathname) {
        case '/api/v1/system/hosts':
          return json(HOSTS);
        case '/api/v1/containers':
          return json(d.containers);
        case '/api/v1/system/host':
          return json(d.host);
        case '/api/v1/system/info':
          return json({ OperatingSystem: d.os, ServerVersion: '27.0' });
        case '/api/v1/system/df':
          return json({ usage: null });
        case '/api/v1/compose/projects':
        case '/api/v1/images':
          return json([]);
        case '/api/v1/updates':
          return json({ images: [] });
        case '/api/v1/maintenance/schedules':
          return json({ schedules: [] });
        case '/api/v1/system/settings':
          return json({ retention: { statsHours: 24 } });
        case '/api/v1/stats/overview':
          return json({ points: [] });
        case '/api/v1/maintenance/runs':
          return json({ runs: [] });
        case '/api/v1/events':
          return json({ events: [] });
        default:
          return json({});
      }
    }),
  );
}

/** Like AppShell: the page is re-keyed by host, so it remounts and reads the new host's data. */
function Shell({ page }: { page: 'dashboard' | 'containers' }) {
  const { host } = useHost();
  const Page = page === 'dashboard' ? Dashboard : Containers;
  return (
    <>
      <HostSelector />
      <Page key={host ?? ''} />
    </>
  );
}

function renderPage(page: 'dashboard' | 'containers') {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return render(
    <QueryClientProvider client={qc}>
      <ToastProvider>
        <MemoryRouter>
          <HostProvider>
            <Shell page={page} />
          </HostProvider>
        </MemoryRouter>
      </ToastProvider>
    </QueryClientProvider>,
  );
}

async function switchHost(name: string) {
  await userEvent.click(screen.getByTestId('host-selector'));
  await userEvent.click(screen.getByTestId(`host-option-${name}`));
  await waitFor(() => expect(screen.getByTestId('host-selector')).toHaveTextContent(name));
}

const got = (url: string) => calls.some((c) => c.method === 'GET' && c.url === url);

describe('Dashboard and Containers follow the selected host', { timeout: 20_000 }, () => {
  beforeEach(() => {
    localStorage.clear();
    setActiveHost(null);
    stubFetch();
  });
  afterEach(() => {
    vi.unstubAllGlobals();
    setActiveHost(null);
  });

  it('Dashboard: host badge, metrics and counts come from the selected host', async () => {
    renderPage('dashboard');
    await waitFor(() => expect(screen.getByTestId('host-badge')).toHaveTextContent('Host: local (ok)'));
    expect(await screen.findByText('LocalOS · Docker 27.0', undefined, SLOW)).toBeInTheDocument();
    expect(screen.getByText('Host: local')).toBeInTheDocument();
    expect(screen.getByText('12 %')).toBeInTheDocument();

    const before = calls.length;
    await userEvent.click(screen.getByTestId('host-selector'));
    const t0 = Date.now();
    await userEvent.click(screen.getByTestId('host-option-precision'));
    // The switch refetches at once (new query keys + remount), well inside 2 s.
    await waitFor(() => expect(got('/api/v1/system/host?host=precision')).toBe(true));
    const firstRefetch = calls.slice(before).find((c) => c.url.includes('host=precision'))!;
    expect(firstRefetch.at - t0).toBeLessThan(2000);
    expect(screen.getByTestId('host-badge')).toHaveTextContent('Host: precision (unreachable)');
    expect(await screen.findByText('PrecisionOS · Docker 27.0', undefined, SLOW)).toBeInTheDocument();
    expect(screen.getByText('Host: precision')).toBeInTheDocument();
    expect(screen.getByText('77 %')).toBeInTheDocument();
    expect(screen.getByText('of 2 containers')).toBeInTheDocument();

    const after = calls.slice(before).map((c) => c.url);
    for (const path of [
      '/system/host',
      '/system/df',
      '/system/info',
      '/containers',
      '/compose/projects',
      '/images',
      '/maintenance/runs?limit=8',
    ])
      expect(
        after.some((u) => u.startsWith(`/api/v1${path.split('?')[0]}`) && u.includes('host=precision')),
      ).toBe(true);
    expect(after.some((u) => u.startsWith('/api/v1/stats/overview') && u.includes('host=precision'))).toBe(
      true,
    );
    // Default-host-only endpoints are not requested for another host; the cards say why.
    expect(after.some((u) => u.startsWith('/api/v1/updates'))).toBe(false);
    expect(after.some((u) => u.startsWith('/api/v1/maintenance/schedules'))).toBe(false);
    expect(screen.getAllByText('Not available for precision')).toHaveLength(2);
    expect(screen.queryByText('Everything is up to date')).toBeNull();
  });

  it('Dashboard: default host still loads updates and schedules', async () => {
    renderPage('dashboard');
    await waitFor(() => expect(got('/api/v1/updates?host=local')).toBe(true));
    expect(await screen.findByText('Everything is up to date', undefined, SLOW)).toBeInTheDocument();
    expect(await screen.findByText('Nothing scheduled', undefined, SLOW)).toBeInTheDocument();
    expect(got('/api/v1/maintenance/schedules?host=local')).toBe(true);
  });

  it('Containers: host badge and list are per host; filters apply to that host', async () => {
    renderPage('containers');
    await waitFor(() => expect(screen.getByTestId('host-badge')).toHaveTextContent('Host: local (ok)'));
    expect(await screen.findByText('web-local', undefined, SLOW)).toBeInTheDocument();

    await switchHost('precision');
    expect(screen.getByTestId('host-badge')).toHaveTextContent('Host: precision (unreachable)');
    expect(await screen.findByText('db-precision', undefined, SLOW)).toBeInTheDocument();
    expect(screen.queryByText('web-local')).toBeNull();
    expect(got('/api/v1/containers?host=precision')).toBe(true);

    await userEvent.type(screen.getByLabelText('Search containers'), 'cache');
    const table = screen.getByRole('table');
    await waitFor(() => expect(within(table).queryByText('db-precision')).toBeNull());
    expect(within(table).getByText('cache-precision')).toBeInTheDocument();
  });

  it('container actions go to the selected host', async () => {
    setActiveHost('precision');
    await api.post('/containers/db-precision/actions/stop', {});
    expect(calls).toContainEqual(
      expect.objectContaining({
        method: 'POST',
        url: '/api/v1/containers/db-precision/actions/stop?host=precision',
      }),
    );
  });
});
