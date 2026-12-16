import { useEffect, useId, useState, type FormEvent } from 'react';
import { ApiError, describeError } from '@/api/client';
import type { HostRegistrationRequest, HostSafetyOverrides } from '@/api/types';
import { Button } from './Button';
import { Modal } from './Dialog';
import { Field, Input, Select, Textarea } from './Field';
import { Icon } from './Icon';
import { Notice } from './states';

/* Client-side mirror of the server's HostRules (Quaymaster.Application/Abstractions/HostContext.cs). */
const MAX_NAME_LENGTH = 64;
const MAX_ENDPOINT_LENGTH = 512;
const NAME_RE = /^[A-Za-z0-9_-]+$/;
const SCHEMES = ['unix://', 'tcp://', 'docker://'] as const;

/** `null` when valid, otherwise the message shown under the Name field. */
export function validateHostName(raw: string): string | null {
  const name = raw.trim();
  if (!name) return 'Name is required.';
  if (name.length > MAX_NAME_LENGTH) return `Use at most ${MAX_NAME_LENGTH} characters.`;
  if (!NAME_RE.test(name)) return 'Use only letters, digits, hyphen (-) and underscore (_).';
  return null;
}

/** `null` when valid, otherwise the message shown under the Endpoint field. */
export function validateEndpoint(raw: string): string | null {
  const endpoint = raw.trim();
  if (!endpoint) return 'Endpoint is required.';
  if (endpoint.length > MAX_ENDPOINT_LENGTH) return `Use at most ${MAX_ENDPOINT_LENGTH} characters.`;
  const scheme = SCHEMES.find((s) => endpoint.startsWith(s));
  if (!scheme) return 'The endpoint must start with unix://, tcp:// or docker://.';
  const rest = endpoint.slice(scheme.length);
  if (!rest) return `Add a socket path or host:port after ${scheme}`;
  // eslint-disable-next-line no-control-regex
  if (/[\s\u0000-\u001f\u007f]/.test(rest)) return 'The endpoint must not contain spaces.';
  return null;
}

/** Splits a comma- or newline-separated list; `undefined` when empty (= inherit). */
function parseList(raw: string): string[] | undefined {
  const items = raw
    .split(/[,\n]/)
    .map((s) => s.trim())
    .filter(Boolean);
  return items.length ? items : undefined;
}

/**
 * A host can only make read-only stricter: the server rejects turning it off when QM_READ_ONLY is on
 * (global safety is a hard ceiling), so the form never offers "off".
 */
type ReadOnlyChoice = 'inherit' | 'on';

interface FormState {
  name: string;
  endpoint: string;
  readOnly: ReadOnlyChoice;
  managedScope: string;
  visibleScope: string;
  protectedNames: string;
  selfContainer: string;
}

function toForm(initial?: HostRegistrationRequest): FormState {
  const s = initial?.safetyOverrides;
  return {
    name: initial?.name ?? '',
    endpoint: initial?.endpoint ?? '',
    readOnly: s?.readOnly === true ? 'on' : 'inherit',
    managedScope: s?.managedScope?.join(', ') ?? '',
    visibleScope: s?.visibleScope?.join(', ') ?? '',
    protectedNames: s?.protectedNames?.join(', ') ?? '',
    selfContainer: s?.selfContainer ?? '',
  };
}

/** Builds the request body; overrides that were left empty are omitted so the host inherits them. */
function toRequest(f: FormState): HostRegistrationRequest {
  const overrides: HostSafetyOverrides = {};
  if (f.readOnly === 'on') overrides.readOnly = true;
  const managed = parseList(f.managedScope);
  if (managed) overrides.managedScope = managed;
  const visible = parseList(f.visibleScope);
  if (visible) overrides.visibleScope = visible;
  const protectedNames = parseList(f.protectedNames);
  if (protectedNames) overrides.protectedNames = protectedNames;
  if (f.selfContainer.trim()) overrides.selfContainer = f.selfContainer.trim();
  const req: HostRegistrationRequest = { name: f.name.trim(), endpoint: f.endpoint.trim() };
  if (Object.keys(overrides).length) req.safetyOverrides = overrides;
  return req;
}

function hasOverrides(f: FormState): boolean {
  return Object.keys(toRequest(f).safetyOverrides ?? {}).length > 0;
}

/** Plain wording for a failed registration, by server error code. */
function describeSubmitError(e: unknown, name: string): string {
  if (e instanceof ApiError) {
    if (e.code === 'conflict') return `A host named “${name}” already exists. Choose another name.`;
    if (e.code === 'unauthorized') return 'Your session has expired. Sign in again to add hosts.';
    if (e.code === 'forbidden' || e.code === 'csrf' || e.code === 'origin')
      return `You are not allowed to add hosts (${e.message}).`;
    if (e.code === 'read_only') return `This instance is read-only: ${e.message}`;
    // e.g. a safety override that would loosen the global settings: say which field and why.
    if (e.code === 'validation' && Array.isArray(e.details) && e.details.length) {
      const issues = (e.details as { path?: unknown; message?: unknown }[])
        .filter((d) => typeof d?.message === 'string')
        .map((d) =>
          typeof d.path === 'string' && d.path ? `${d.path}: ${String(d.message)}` : String(d.message),
        );
      if (issues.length) return issues.join(' ');
    }
  }
  return describeError(e);
}

export interface HostDialogProps {
  open: boolean;
  onClose: () => void;
  /** Performs the request; a rejection is shown inline and keeps the dialog open. */
  onSubmit: (req: HostRegistrationRequest) => Promise<unknown> | unknown;
  /** Prefills the form (e.g. a future edit flow). */
  initial?: HostRegistrationRequest;
  title?: string;
  submitLabel?: string;
}

/**
 * Add (or, later, edit) a Docker host: name, endpoint and optional per-host safety overrides. Input
 * is validated with the same rules as the server before anything is sent.
 */
export function HostDialog({
  open,
  onClose,
  onSubmit,
  initial,
  title = 'Add host',
  submitLabel = 'Add host',
}: HostDialogProps) {
  const formId = useId();
  const [form, setForm] = useState<FormState>(() => toForm(initial));
  const [touched, setTouched] = useState(false);
  const [advanced, setAdvanced] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    if (!open) return;
    const f = toForm(initial);
    setForm(f);
    setAdvanced(hasOverrides(f));
    setTouched(false);
    setBusy(false);
    setError(null);
  }, [open, initial]);

  const set = <K extends keyof FormState>(k: K, v: FormState[K]) => setForm((f) => ({ ...f, [k]: v }));
  const nameError = touched ? validateHostName(form.name) : null;
  const endpointError = touched ? validateEndpoint(form.endpoint) : null;

  const submit = async (e: FormEvent) => {
    e.preventDefault();
    setTouched(true);
    if (validateHostName(form.name) || validateEndpoint(form.endpoint)) return;
    const req = toRequest(form);
    setBusy(true);
    setError(null);
    try {
      await onSubmit(req);
      onClose();
    } catch (err) {
      setError(describeSubmitError(err, req.name));
    } finally {
      setBusy(false);
    }
  };

  return (
    <Modal
      open={open}
      onClose={busy ? () => undefined : onClose}
      title={title}
      description="Register a Docker engine that Quaymaster should manage."
      footer={
        <>
          <Button onClick={onClose} disabled={busy}>
            Cancel
          </Button>
          <Button type="submit" form={formId} variant="primary" loading={busy}>
            {submitLabel}
          </Button>
        </>
      }
    >
      <form id={formId} noValidate onSubmit={(e) => void submit(e)} className="space-y-4">
        <Field
          label="Name"
          hint="Letters, digits, hyphen and underscore; shown in the host selector."
          error={nameError}
        >
          <Input
            value={form.name}
            onChange={(e) => set('name', e.target.value)}
            maxLength={MAX_NAME_LENGTH}
            autoComplete="off"
            spellCheck={false}
            autoFocus
            required
          />
        </Field>
        <Field
          label="Endpoint"
          hint={
            <>
              <code className="font-mono">unix:///var/run/docker.sock</code>,{' '}
              <code className="font-mono">tcp://host:2375</code> or{' '}
              <code className="font-mono">docker://host:2375</code>
            </>
          }
          error={endpointError}
        >
          <Input
            value={form.endpoint}
            onChange={(e) => set('endpoint', e.target.value)}
            maxLength={MAX_ENDPOINT_LENGTH}
            placeholder="tcp://10.0.0.5:2375"
            autoComplete="off"
            spellCheck={false}
            className="font-mono"
            required
          />
        </Field>

        <div className="rounded-lg border border-border">
          <button
            type="button"
            aria-expanded={advanced}
            aria-controls={`${formId}-adv`}
            onClick={() => setAdvanced((a) => !a)}
            className="flex w-full items-center gap-2 px-3 py-2 text-left text-sm font-medium hover:bg-surface-2"
          >
            <Icon name={advanced ? 'chevronDown' : 'chevronRight'} className="h-4 w-4 text-muted" />
            Advanced: safety overrides
            <span className="ml-auto text-xs font-normal text-muted">optional</span>
          </button>
          {advanced ? (
            <div id={`${formId}-adv`} className="space-y-3 border-t border-border px-3 py-3">
              <p className="text-xs text-muted">
                Leave a field empty to inherit the global setting. Overrides can only tighten the global
                settings: read-only can be turned on, scopes can be narrowed within the global patterns and
                protected names can be extended.
              </p>
              <Field label="Read-only">
                <Select
                  value={form.readOnly}
                  onChange={(e) => set('readOnly', e.target.value as ReadOnlyChoice)}
                >
                  <option value="inherit">Inherit global setting</option>
                  <option value="on">On: no changes on this host</option>
                </Select>
              </Field>
              <Field
                label="Managed scope"
                hint="Names or patterns that may be changed, comma or line separated; must lie within the global managed scope."
              >
                <Textarea
                  value={form.managedScope}
                  onChange={(e) => set('managedScope', e.target.value)}
                  spellCheck={false}
                  className="font-mono"
                />
              </Field>
              <Field label="Visible scope" hint="Names or patterns that are shown at all.">
                <Textarea
                  value={form.visibleScope}
                  onChange={(e) => set('visibleScope', e.target.value)}
                  spellCheck={false}
                  className="font-mono"
                />
              </Field>
              <Field
                label="Protected names"
                hint="Never stopped or removed. Must keep every global protected name; add more for this host."
              >
                <Textarea
                  value={form.protectedNames}
                  onChange={(e) => set('protectedNames', e.target.value)}
                  spellCheck={false}
                  className="font-mono"
                />
              </Field>
              <Field
                label="Self container"
                hint="The Quaymaster container on this host, protected from itself."
              >
                <Input
                  value={form.selfContainer}
                  onChange={(e) => set('selfContainer', e.target.value)}
                  autoComplete="off"
                  spellCheck={false}
                  className="font-mono"
                />
              </Field>
            </div>
          ) : null}
        </div>

        {error ? (
          <Notice tone="critical" title="The host was not added">
            {error}
          </Notice>
        ) : null}
      </form>
    </Modal>
  );
}
