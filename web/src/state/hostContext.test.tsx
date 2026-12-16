import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { QueryClient, QueryClientProvider, useQuery } from '@tanstack/react-query';
import { getActiveHost, setActiveHost } from '@/api/client';
import { q } from '@/api/hooks';
import type { HostsResponse } from '@/api/types';
import { HostSelector } from '@/components/layout/HostSelector';
import { HOST_STORAGE_KEY, HostProvider, useHost } from './hostContext';

const HOSTS: HostsResponse = {
  default: 'local',
  hosts: [
    {
      name: 'local',
      endpoint: 'unix:///var/run/docker.sock',
      docker: 'ok',
      engineVersion: '27.0',
      apiVersion: '1.46',
      containersRunning: 3,
      containersTotal: 5,
      images: 10,
      cpus: 4,
      memoryTotal: 1,
      selfContainerId: null,
      selfProject: null,
    },
    {
      name: 'precision',
      endpoint: 'tcp://10.0.0.2:2375',
      docker: 'unreachable',
      engineVersion: 'unknown',
      apiVersion: 'unknown',
      containersRunning: null,
      containersTotal: null,
      images: null,
      cpus: null,
      memoryTotal: null,
      selfContainerId: null,
      selfProject: null,
    },
  ],
};

let fetched: string[] = [];

function stubFetch() {
  fetched = [];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (url: string) => {
      fetched.push(url);
      const body = url.startsWith('/api/v1/system/hosts') ? HOSTS : [];
      return new Response(JSON.stringify(body), { status: 200 });
    }),
  );
}

/** A page-like consumer: remounted per host like AppShell does, it fetches containers. */
function Page() {
  useQuery(q.containers());
  return null;
}
function Shell() {
  const { host } = useHost();
  return (
    <>
      <HostSelector />
      <Page key={host ?? ''} />
    </>
  );
}

function renderShell() {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return render(
    <QueryClientProvider client={qc}>
      <HostProvider>
        <Shell />
      </HostProvider>
    </QueryClientProvider>,
  );
}

describe('host selector', () => {
  beforeEach(() => {
    localStorage.clear();
    setActiveHost(null);
    stubFetch();
  });
  afterEach(() => {
    vi.unstubAllGlobals();
    setActiveHost(null);
  });

  it("defaults to the server's default host on first load and persists it", async () => {
    renderShell();
    await waitFor(() => expect(screen.getByTestId('host-selector')).toHaveTextContent('local'));
    expect(localStorage.getItem(HOST_STORAGE_KEY)).toBe('local');
    expect(getActiveHost()).toBe('local');
  });

  it('lists hosts with status and counts, and switching refetches with ?host=', async () => {
    renderShell();
    await waitFor(() => expect(screen.getByTestId('host-selector')).toHaveTextContent('local'));
    await userEvent.click(screen.getByTestId('host-selector'));
    expect(screen.getByTestId('host-option-local')).toHaveTextContent('ok · 3/5 containers running');
    expect(screen.getByTestId('host-option-precision')).toHaveTextContent('unreachable');

    await userEvent.click(screen.getByTestId('host-option-precision'));
    expect(screen.getByTestId('host-selector')).toHaveTextContent('precision');
    await waitFor(() => expect(fetched).toContain('/api/v1/containers?host=precision'));
    expect(localStorage.getItem(HOST_STORAGE_KEY)).toBe('precision');
  });

  it('restores the stored host on reload and uses it for the first requests', async () => {
    localStorage.setItem(HOST_STORAGE_KEY, 'precision');
    renderShell();
    await waitFor(() => expect(fetched).toContain('/api/v1/containers?host=precision'));
    expect(fetched).not.toContain('/api/v1/containers');
    expect(screen.getByTestId('host-selector')).toHaveTextContent('precision');
  });

  it('falls back to the default host when the stored host no longer exists', async () => {
    localStorage.setItem(HOST_STORAGE_KEY, 'gone');
    renderShell();
    await waitFor(() => expect(localStorage.getItem(HOST_STORAGE_KEY)).toBe('local'));
    expect(screen.getByTestId('host-selector')).toHaveTextContent('local');
  });
});
