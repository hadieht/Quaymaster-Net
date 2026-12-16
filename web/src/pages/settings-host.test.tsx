import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { buildUrl, setActiveHost } from '@/api/client';
import type { HostsResponse, IgnoredEntry, MonitorSettings } from '@/api/types';
import { HostSelector } from '@/components/layout/HostSelector';
import { ToastProvider } from '@/components/ui';
import { HostProvider } from '@/state/hostContext';

vi.mock('@/state/auth', () => ({
  useAuth: () => ({ isAdmin: true }),
  useGate: () => () => null,
  useMode: () => ({ mode: undefined, isLoading: false }),
}));

import SettingsPage from './Settings';

const host = (name: string) => ({
  name,
  endpoint: `tcp://${name}:2375`,
  docker: 'ok' as const,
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
const HOSTS: HostsResponse = { default: 'local', hosts: [host('local'), host('precision')] };

const monitors = (cpu: number): MonitorSettings => ({
  enabled: true,
  diskFreePercentBelow: 10,
  diskFreeBytesBelow: 1,
  cpuPercentAbove: cpu,
  memoryPercentAbove: 90,
  sustainSeconds: 300,
  restartLoopCount: 5,
  restartLoopWindowSeconds: 300,
  upcomingMaintenanceMinutes: 60,
});
/** Each host answers with its own data, so the UI can only show it if it asked the right host. */
const MONITORS: Record<string, MonitorSettings> = { local: monitors(81), precision: monitors(92) };
const ignored = (id: number, name: string): IgnoredEntry => ({
  id,
  kind: 'project',
  name,
  workingDir: '',
  ignoredAt: '2026-01-01T10:00:00Z',
  ignoredBy: 'admin',
});
const IGNORED: Record<string, IgnoredEntry[]> = {
  local: [ignored(1, 'local-hidden')],
  precision: [ignored(7, 'precision-hidden')],
};

let calls: { method: string; url: string }[] = [];

function stubFetch() {
  calls = [];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (url: string, init?: RequestInit) => {
      const method = init?.method ?? 'GET';
      calls.push({ method, url });
      const u = new URL(url, 'http://x');
      const h = u.searchParams.get('host') ?? 'local';
      const json = (b: unknown) => new Response(JSON.stringify(b), { status: 200 });
      if (u.pathname === '/api/v1/system/hosts') return json(HOSTS);
      if (u.pathname === '/api/v1/monitors/settings')
        return json(method === 'PUT' ? JSON.parse(String(init?.body)) : MONITORS[h]);
      if (u.pathname === '/api/v1/ignored') return json({ entries: IGNORED[h] });
      if (u.pathname.startsWith('/api/v1/ignored/')) return json({});
      if (u.pathname === '/api/v1/registries/credentials') {
        // Mirrors the server: credentials are default-host only.
        if (u.searchParams.has('host') && h !== 'local')
          return new Response(JSON.stringify({ error: { code: 'bad_request', message: 'default only' } }), {
            status: 400,
          });
        return json({
          credentials: [{ host: 'ghcr.io', username: 'bot', updatedAt: '2026-01-01T10:00:00Z' }],
        });
      }
      return new Response('{}', { status: 404 });
    }),
  );
}

function renderSettings() {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  // No remount key around the page: Settings must follow the host on its own.
  return render(
    <QueryClientProvider client={qc}>
      <ToastProvider>
        <MemoryRouter>
          <HostProvider>
            <HostSelector />
            <SettingsPage />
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

const has = (method: string, url: string) => calls.some((c) => c.method === method && c.url === url);

describe('Settings follows the selected host', () => {
  beforeEach(() => {
    localStorage.clear();
    setActiveHost(null);
    stubFetch();
  });
  afterEach(() => {
    vi.unstubAllGlobals();
    setActiveHost(null);
  });

  it('Thresholds: switching host shows that host’s values and saving PUTs with ?host=', async () => {
    renderSettings();
    await waitFor(() => expect(screen.getByTestId('host-selector')).toHaveTextContent('local'));
    await userEvent.click(screen.getByRole('tab', { name: 'Thresholds' }));
    const cpu = () => screen.getByLabelText('CPU above (%)') as HTMLInputElement;
    await waitFor(() => expect(cpu().value).toBe('81'));
    expect(has('GET', '/api/v1/monitors/settings?host=local')).toBe(true);

    // Unsaved edit on local must not leak into precision.
    fireEvent.change(cpu(), { target: { value: '55' } });
    await switchHost('precision');
    await waitFor(() => expect(cpu().value).toBe('92'));
    expect(has('GET', '/api/v1/monitors/settings?host=precision')).toBe(true);
    expect(screen.getByText('Alert thresholds · precision')).toBeInTheDocument();
    // Thresholds are stored per host on the server; no "applies to every host" caveat.
    expect(screen.queryByText(/applies to every host/)).toBeNull();

    fireEvent.change(cpu(), { target: { value: '70' } });
    await userEvent.click(screen.getByRole('button', { name: 'Save thresholds' }));
    await waitFor(() => expect(has('PUT', '/api/v1/monitors/settings?host=precision')).toBe(true));
    expect(has('PUT', '/api/v1/monitors/settings?host=local')).toBe(false);
  });

  it('Ignored: lists the selected host’s entries and restores on that host', async () => {
    renderSettings();
    await waitFor(() => expect(screen.getByTestId('host-selector')).toHaveTextContent('local'));
    await userEvent.click(screen.getByRole('tab', { name: 'Ignored projects' }));
    expect(await screen.findByText('local-hidden')).toBeInTheDocument();

    await switchHost('precision');
    expect(await screen.findByText('precision-hidden')).toBeInTheDocument();
    expect(screen.queryByText('local-hidden')).toBeNull();
    expect(has('GET', '/api/v1/ignored?host=precision')).toBe(true);

    const row = screen.getByText('precision-hidden').closest('tr')!;
    await userEvent.click(within(row).getByRole('button', { name: 'Restore' }));
    await waitFor(() => expect(has('DELETE', '/api/v1/ignored/7?host=precision')).toBe(true));
  });

  it('Registries: credentials are global, so they load even with a non-default host selected', async () => {
    localStorage.setItem('qm-host', 'precision');
    renderSettings();
    await waitFor(() => expect(screen.getByTestId('host-selector')).toHaveTextContent('precision'));
    await userEvent.click(screen.getByRole('tab', { name: 'Registries' }));
    expect(await screen.findByText('ghcr.io')).toBeInTheDocument();
    expect(calls.filter((c) => c.url.startsWith('/api/v1/registries/credentials')).map((c) => c.url)).toEqual(
      expect.arrayContaining(['/api/v1/registries/credentials']),
    );
    expect(calls.some((c) => c.url.startsWith('/api/v1/registries/credentials?'))).toBe(false);
  });

  it('adding an ignore entry and credential writes target the right host', () => {
    setActiveHost('precision');
    expect(buildUrl('/ignored')).toBe('/api/v1/ignored?host=precision');
    expect(buildUrl('/registries/credentials')).toBe('/api/v1/registries/credentials');
    expect(buildUrl('/registries/credentials/ghcr.io')).toBe('/api/v1/registries/credentials/ghcr.io');
  });
});
