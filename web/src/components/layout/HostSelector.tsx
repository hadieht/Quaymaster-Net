import { useEffect, useId, useRef, useState } from 'react';
import { cn } from '@/lib/cn';
import { Icon } from '@/components/ui';
import type { HostInfo } from '@/api/types';
import { useHost } from '@/state/hostContext';

function StatusDot({ status }: { status: HostInfo['docker'] | undefined }) {
  return (
    <span
      aria-hidden="true"
      className={cn(
        'h-2 w-2 shrink-0 rounded-full',
        status === 'ok' ? 'bg-healthy' : status === 'unreachable' ? 'bg-critical' : 'bg-inactive',
      )}
    />
  );
}

function counts(h: HostInfo): string {
  if (h.docker !== 'ok') return 'unreachable';
  if (h.containersTotal === null) return 'ok';
  return `ok · ${h.containersRunning ?? 0}/${h.containersTotal} containers running`;
}

/**
 * Header dropdown listing every configured Docker host with reachability and container counts.
 * Choosing one switches the whole UI to that host (see state/hostContext.tsx).
 */
export function HostSelector() {
  const { host, hosts, defaultHost, loading, error, selectHost } = useHost();
  const [open, setOpen] = useState(false);
  const rootRef = useRef<HTMLDivElement>(null);
  const listId = useId();
  const current = hosts.find((h) => h.name === host);

  useEffect(() => {
    if (!open) return;
    const onDown = (e: MouseEvent) => {
      if (rootRef.current && !rootRef.current.contains(e.target as Node)) setOpen(false);
    };
    const onKey = (e: KeyboardEvent) => {
      if (e.key === 'Escape') setOpen(false);
    };
    document.addEventListener('mousedown', onDown);
    document.addEventListener('keydown', onKey);
    return () => {
      document.removeEventListener('mousedown', onDown);
      document.removeEventListener('keydown', onKey);
    };
  }, [open]);

  const label = host ?? (loading ? 'Loading hosts…' : 'Default host');

  return (
    <div ref={rootRef} className="relative min-w-0">
      <button
        type="button"
        data-testid="host-selector"
        aria-haspopup="listbox"
        aria-expanded={open}
        aria-controls={open ? listId : undefined}
        aria-label={`Docker host: ${label}. Change host`}
        onClick={() => setOpen((o) => !o)}
        className="flex min-w-0 items-center gap-2 rounded-lg border border-border bg-surface-2 px-2.5 py-1.5 text-sm font-medium hover:border-accent/60"
      >
        <Icon name="hdd" className="h-4 w-4 shrink-0 text-muted" />
        <StatusDot status={current?.docker} />
        <span className="max-w-[7rem] truncate sm:max-w-[12rem]">{label}</span>
        <Icon name="chevronDown" className="h-4 w-4 shrink-0 text-muted" />
      </button>
      {open ? (
        <div className="absolute left-0 z-50 mt-1 w-72 max-w-[calc(100vw-1.5rem)] rounded-lg border border-border bg-surface p-1 shadow-xl">
          {error && hosts.length === 0 ? (
            <div className="px-3 py-2 text-sm text-critical">Could not load the host list.</div>
          ) : hosts.length === 0 ? (
            <div className="px-3 py-2 text-sm text-muted">Loading hosts…</div>
          ) : (
            <ul id={listId} role="listbox" aria-label="Docker hosts" className="flex flex-col gap-0.5">
              {hosts.map((h) => {
                const selected = h.name === host;
                return (
                  <li
                    key={h.name}
                    role="option"
                    aria-selected={selected}
                    data-testid={`host-option-${h.name}`}
                    tabIndex={0}
                    onClick={() => {
                      selectHost(h.name);
                      setOpen(false);
                    }}
                    onKeyDown={(e) => {
                      if (e.key === 'Enter' || e.key === ' ') {
                        e.preventDefault();
                        selectHost(h.name);
                        setOpen(false);
                      }
                    }}
                    className={cn(
                      'flex cursor-pointer items-start gap-2.5 rounded-md px-3 py-2 text-sm outline-none',
                      selected ? 'bg-accent/10' : 'hover:bg-surface-2 focus:bg-surface-2',
                    )}
                  >
                    <span className="mt-1.5">
                      <StatusDot status={h.docker} />
                    </span>
                    <span className="min-w-0 flex-1">
                      <span className="flex items-center gap-1.5">
                        <span className={cn('truncate font-medium', selected && 'text-accent')}>
                          {h.name}
                        </span>
                        {h.name === defaultHost ? (
                          <span className="rounded bg-surface-2 px-1 text-[10px] uppercase text-muted">
                            default
                          </span>
                        ) : null}
                      </span>
                      <span className="block truncate text-xs text-muted" title={h.endpoint}>
                        {h.endpoint}
                      </span>
                      <span
                        className={cn('block text-xs', h.docker === 'ok' ? 'text-muted' : 'text-critical')}
                      >
                        {counts(h)}
                      </span>
                    </span>
                    {selected ? <Icon name="check" className="mt-0.5 h-4 w-4 shrink-0 text-accent" /> : null}
                  </li>
                );
              })}
            </ul>
          )}
        </div>
      ) : null}
    </div>
  );
}
