import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { setActiveHost } from '@/api/client';
import type { HostInfo, HostsResponse } from '@/api/types';
import { ToastProvider } from '@/components/ui';
import { HOST_STORAGE_KEY, HostProvider, useHost } from '@/state/hostContext';
import { AddHostDialog } from './AppShell';

function hostInfo(name: string, endpoint: string): HostInfo {
  return {
    name,
    endpoint,
    docker: 'ok',
    engineVersion: '27.0',
    apiVersion: '1.46',
    containersRunning: 0,
    containersTotal: 0,
    images: 0,
    cpus: 1,
    memoryTotal: 1,
    selfContainerId: null,
    selfProject: null,
  };
}

let hosts: HostsResponse;
let calls: { method: string; url: string; body?: unknown }[];

function stubFetch(postStatus: number, postBody: unknown) {
  calls = [];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (url: string, init?: RequestInit) => {
      const method = init?.method ?? 'GET';
      const body = init?.body ? JSON.parse(String(init.body)) : undefined;
      calls.push({ method, url, body });
      if (method === 'POST' && url === '/api/v1/system/hosts') {
        if (postStatus === 201) hosts.hosts.push(hostInfo(body.name, body.endpoint));
        return new Response(JSON.stringify(postBody), { status: postStatus });
      }
      if (url.startsWith('/api/v1/system/hosts')) return new Response(JSON.stringify(hosts), { status: 200 });
      return new Response('[]', { status: 200 });
    }),
  );
}

function Current() {
  const { host } = useHost();
  return <div data-testid="current-host">{host}</div>;
}

function renderDialog(onClose = vi.fn()) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(
    <QueryClientProvider client={client}>
      <ToastProvider>
        <HostProvider>
          <Current />
          <AddHostDialog open onClose={onClose} />
        </HostProvider>
      </ToastProvider>
    </QueryClientProvider>,
  );
  return onClose;
}

async function submit(name: string, endpoint: string) {
  await waitFor(() => expect(screen.getByTestId('current-host')).toHaveTextContent('local'));
  fireEvent.change(screen.getByLabelText(/^Name/), { target: { value: name } });
  fireEvent.change(screen.getByLabelText(/^Endpoint/), { target: { value: endpoint } });
  fireEvent.click(screen.getByRole('button', { name: 'Add host' }));
}

describe('AddHostDialog (AppShell)', () => {
  beforeEach(() => {
    localStorage.removeItem(HOST_STORAGE_KEY);
    setActiveHost(null);
    hosts = { default: 'local', hosts: [hostInfo('local', 'unix:///var/run/docker.sock')] };
  });
  afterEach(() => vi.unstubAllGlobals());

  it('POSTs the host, toasts, refreshes the host list and selects the new host', async () => {
    stubFetch(201, { name: 'edge-1' });
    const onClose = renderDialog();
    await submit('edge-1', 'tcp://10.0.0.9:2375');

    expect(await screen.findByText('Host added')).toBeInTheDocument();
    await waitFor(() => expect(screen.getByTestId('current-host')).toHaveTextContent('edge-1'));
    expect(onClose).toHaveBeenCalled();
    const post = calls.find((c) => c.method === 'POST');
    // Host-agnostic endpoint: no ?host= appended, body as specified.
    expect(post).toEqual({
      method: 'POST',
      url: '/api/v1/system/hosts',
      body: { name: 'edge-1', endpoint: 'tcp://10.0.0.9:2375' },
    });
    const postIdx = calls.indexOf(post!);
    expect(calls.slice(postIdx + 1).some((c) => c.method === 'GET' && c.url === '/api/v1/system/hosts')).toBe(
      true,
    );
    // The selection survives the host-list reconcile (not reset to the default).
    await new Promise((r) => setTimeout(r, 50));
    expect(screen.getByTestId('current-host')).toHaveTextContent('edge-1');
  });

  it('shows a conflict inline and keeps the current host', async () => {
    stubFetch(409, { error: { code: 'conflict', message: 'Host already registered' } });
    const onClose = renderDialog();
    await submit('local', 'tcp://10.0.0.9:2375');

    expect(await screen.findByText(/A host named “local” already exists/)).toBeInTheDocument();
    expect(screen.queryByText('Host added')).not.toBeInTheDocument();
    expect(onClose).not.toHaveBeenCalled();
    expect(screen.getByTestId('current-host')).toHaveTextContent('local');
  });

  it('shows a server validation error inline', async () => {
    stubFetch(400, { error: { code: 'validation', message: 'endpoint: unsupported scheme' } });
    renderDialog();
    await submit('edge-2', 'docker://box:2375');
    expect(await screen.findByText(/endpoint: unsupported scheme/)).toBeInTheDocument();
  });
});
