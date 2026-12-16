import { createContext, useCallback, useContext, useEffect, useMemo, useState, type ReactNode } from 'react';
import { useQuery } from '@tanstack/react-query';
import { getActiveHost, setActiveHost } from '@/api/client';
import { q } from '@/api/hooks';
import type { HostInfo } from '@/api/types';

export const HOST_STORAGE_KEY = 'qm-host';

interface HostState {
  /** The selected host name; `null` until known (requests then go to the server's default host). */
  host: string | null;
  /** All configured hosts, empty while loading. */
  hosts: HostInfo[];
  /** The server's default host, once the host list has loaded. */
  defaultHost: string | null;
  loading: boolean;
  error: unknown;
  selectHost: (name: string) => void;
}

const Ctx = createContext<HostState | null>(null);

function readStored(): string | null {
  try {
    return localStorage.getItem(HOST_STORAGE_KEY) || null;
  } catch {
    return null;
  }
}

function writeStored(name: string): void {
  try {
    localStorage.setItem(HOST_STORAGE_KEY, name);
  } catch {
    /* storage unavailable (private mode): selection just won't persist */
  }
}

/**
 * The Docker host the whole UI works on. The selection is pushed into the API client (every request
 * gets `?host=`) and persisted in localStorage. A stored host that no longer exists, or no stored
 * host at all, falls back to the server's default host once the host list arrives.
 */
export function HostProvider({ children }: { children: ReactNode }) {
  const [host, setHost] = useState<string | null>(() => {
    const stored = readStored();
    // Set synchronously so the very first requests of the children already target it.
    setActiveHost(stored);
    return stored;
  });
  const hostsQuery = useQuery(q.hosts());
  const hosts = useMemo(() => hostsQuery.data?.hosts ?? [], [hostsQuery.data]);
  const defaultHost = hostsQuery.data?.default ?? null;

  const selectHost = useCallback((name: string) => {
    setActiveHost(name);
    writeStored(name);
    setHost(name);
  }, []);

  // Reconcile with the server's list: unknown or missing selection → the server's default host.
  useEffect(() => {
    if (!hostsQuery.data) return;
    const known = host !== null && hostsQuery.data.hosts.some((h) => h.name === host);
    if (!known && hostsQuery.data.default) selectHost(hostsQuery.data.default);
  }, [hostsQuery.data, host, selectHost]);

  // Keep the API client in step if something else reset it (defensive; cheap).
  useEffect(() => {
    if (getActiveHost() !== host) setActiveHost(host);
  }, [host]);

  const value = useMemo<HostState>(
    () => ({
      host,
      hosts,
      defaultHost,
      loading: hostsQuery.isLoading,
      error: hostsQuery.error,
      selectHost,
    }),
    [host, hosts, defaultHost, hostsQuery.isLoading, hostsQuery.error, selectHost],
  );
  return <Ctx.Provider value={value}>{children}</Ctx.Provider>;
}

export function useHost(): HostState {
  const c = useContext(Ctx);
  if (!c) throw new Error('useHost must be used inside <HostProvider>');
  return c;
}

/**
 * The selected host name and the server's default, without requiring a provider: outside
 * <HostProvider> (isolated component tests) it falls back to the API client's active host.
 * Components use the name in labels and as a React `key`, so per-host form state resets on switch.
 */
export function useHostName(): { host: string | null; defaultHost: string | null } {
  const c = useContext(Ctx);
  return c ? { host: c.host, defaultHost: c.defaultHost } : { host: getActiveHost(), defaultHost: null };
}

/** The full host state inside <HostProvider>, `null` outside it (isolated component tests). */
export function useOptionalHost(): HostState | null {
  return useContext(Ctx);
}

/**
 * Whether the selected host is the server's default host. Some endpoints are default-host-only on
 * the server (`/updates`, `/maintenance/schedules|policies|windows`, registry credentials: 400 for
 * any other host), so pages skip those queries elsewhere. `unknown` while the host list loads.
 */
export function useHostScope(): 'default' | 'other' | 'unknown' {
  const { host, defaultHost } = useHostName();
  if (host === null) return 'default'; // no ?host= is sent: the server uses its default
  if (defaultHost === null) return 'unknown';
  return host.toLowerCase() === defaultHost.toLowerCase() ? 'default' : 'other';
}
