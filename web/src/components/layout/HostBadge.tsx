import { Badge, EmptyState } from '@/components/ui';
import { useHostName, useOptionalHost } from '@/state/hostContext';

/** "Host: <name> (ok|unreachable)": which Docker host the page shows. Status comes from /system/hosts. */
export function HostBadge() {
  const ctx = useOptionalHost();
  const { host, defaultHost } = useHostName();
  const name = host ?? defaultHost;
  const info = name ? ctx?.hosts.find((h) => h.name.toLowerCase() === name.toLowerCase()) : undefined;
  const status = info?.docker;
  const tone = status === 'ok' ? 'healthy' : status === 'unreachable' ? 'critical' : 'inactive';
  return (
    <span data-testid="host-badge" className="inline-flex">
      <Badge tone={tone} title={info ? info.endpoint : undefined}>
        Host: {name ?? 'default'}
        {status ? ` (${status})` : ''}
      </Badge>
    </span>
  );
}

/** Placeholder for data the server only serves for the default host. */
export function DefaultHostOnly({ what }: { what: string }) {
  const { host, defaultHost } = useHostName();
  return (
    <EmptyState icon="info" title={`Not available for ${host ?? 'this host'}`}>
      {what} runs on the default host{defaultHost ? ` (${defaultHost})` : ''} only.
    </EmptyState>
  );
}
