import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { setActiveHost } from '@/api/client';
import type { HostsResponse } from '@/api/types';
import { HostSelector } from '@/components/layout/HostSelector';
import { ToastProvider } from '@/components/ui';
import { HostProvider, useHost } from '@/state/hostContext';

vi.mock('@/state/auth', () => ({
  useAuth: () => ({ isAdmin: true }),
  useGate: () => () => null,
  useMode: () => ({ mode: undefined, isLoading: false }),
}));
vi.mock('@/state/live', () => ({ useLive: () => ({ latest: {} }) }));

import Images from './Images';
import Storage from './Storage';

const hostInfo = (name: string) => ({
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
const HOSTS: HostsResponse = {
  default: 'local',
  hosts: [hostInfo('local'), hostInfo('hadi-Precision-5540')],
};
const REMOTE = 'hadi-Precision-5540';

let calls: { method: string; url: string; body: string | null }[] = [];
const SLOW = { timeout: 5000 };

function stubFetch() {
  calls = [];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (url: string, init?: RequestInit) => {
      const method = init?.method ?? 'GET';
      calls.push({ method, url, body: typeof init?.body === 'string' ? init.body : null });
      const u = new URL(url, 'http://x');
      const json = (b: unknown, status = 200) => new Response(JSON.stringify(b), { status });
      switch (u.pathname) {
        case '/api/v1/system/hosts':
          return json(HOSTS);
        case '/api/v1/images':
        case '/api/v1/volumes':
        case '/api/v1/networks':
          return json([]);
        case '/api/v1/images/staged':
          return json({ staged: [], rollbackPoints: [] });
        case '/api/v1/updates':
          return json({ images: [] });
        case '/api/v1/system/df':
          return json({ usage: null });
        case '/api/v1/images/cleanup/preview':
          return json({
            previewId: '00000000-0000-4000-8000-000000000001',
            expiresAt: '2026-12-19T12:00:00Z',
            categories: ['dangling_images'],
            minAgeHours: 24,
            candidates: [],
            protected: [],
            reportOnly: { unusedVolumes: [], unusedNetworks: [] },
            totalBytes: 0,
          });
        default:
          return json({});
      }
    }),
  );
}

function Shell({ page }: { page: 'images' | 'storage' }) {
  const { host } = useHost();
  const Page = page === 'images' ? Images : Storage;
  return (
    <>
      <HostSelector />
      <Page key={host ?? ''} />
    </>
  );
}

function renderPage(page: 'images' | 'storage') {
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
  await userEvent.click(await screen.findByTestId('host-selector', undefined, SLOW));
  await userEvent.click(screen.getByTestId(`host-option-${name}`));
  await waitFor(() => expect(screen.getByTestId('host-selector')).toHaveTextContent(name));
}

const button = (name: RegExp) => screen.getByRole('button', { name });

describe('cleanup on a non-default host', { timeout: 20_000 }, () => {
  beforeEach(() => {
    localStorage.clear();
    setActiveHost(null);
    stubFetch();
  });
  afterEach(() => {
    vi.unstubAllGlobals();
    setActiveHost(null);
  });

  it('Images: cleanup is enabled on the remote host; only update checks stay default-host-only', async () => {
    renderPage('images');
    await switchHost(REMOTE);

    await waitFor(() => expect(button(/^Clean up…$/)).toBeEnabled());
    const check = button(/Check for updates/);
    expect(check).toBeDisabled();
    expect(check).toHaveAttribute('title', 'Update checks run on the default host only.');
    expect(screen.queryByText(/cleanup run on the default host only/i)).toBeNull();
  });

  it('Images: the remote cleanup dialog hides expired rollback images and previews on that host', async () => {
    renderPage('images');
    await switchHost(REMOTE);
    await userEvent.click(button(/^Clean up…$/));

    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).queryByLabelText('Expired rollback images')).toBeNull();
    expect(
      within(dialog).getByText('Expired rollback images are cleaned up on the default host only.'),
    ).toBeInTheDocument();

    await userEvent.click(within(dialog).getByRole('button', { name: /Preview/ }));
    await waitFor(() =>
      expect(
        calls.some((c) => c.method === 'POST' && c.url.startsWith('/api/v1/images/cleanup/preview')),
      ).toBe(true),
    );
    const post = calls.find(
      (c) => c.method === 'POST' && c.url.startsWith('/api/v1/images/cleanup/preview'),
    )!;
    expect(post.url).toBe(`/api/v1/images/cleanup/preview?host=${REMOTE}`);
    expect(JSON.parse(post.body!).categories).toEqual(['dangling_images']);
  });

  it('Images: the default host keeps every category and update checks', async () => {
    renderPage('images');
    await waitFor(() => expect(screen.getByTestId('host-selector')).toHaveTextContent('local'), SLOW);
    await waitFor(() => expect(button(/Check for updates/)).toBeEnabled(), SLOW);
    expect(button(/^Clean up…$/)).toBeEnabled();
    await userEvent.click(button(/^Clean up…$/));
    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).getByLabelText('Expired rollback images')).toBeChecked();
  });

  it('Volumes & Networks: cleanup is enabled on the remote host', async () => {
    renderPage('storage');
    await switchHost(REMOTE);
    await waitFor(() => expect(button(/^Clean up…$/)).toBeEnabled());
    expect(screen.queryByText(/default host only/i)).toBeNull();
  });
});
