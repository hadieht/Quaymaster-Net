import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { ApiError } from '@/api/client';
import { HostDialog, validateEndpoint, validateHostName } from './HostDialog';

function fill(label: RegExp, value: string) {
  fireEvent.change(screen.getByLabelText(label), { target: { value } });
}

describe('host form rules (mirror the server HostRules)', () => {
  it('accepts letters, digits, hyphen and underscore only', () => {
    expect(validateHostName('prod-box_2')).toBeNull();
    expect(validateHostName('')).toMatch(/required/i);
    expect(validateHostName('bad name')).toMatch(/letters, digits/);
    expect(validateHostName('a.b')).toMatch(/letters, digits/);
    expect(validateHostName('x'.repeat(65))).toMatch(/64/);
  });
  it('requires a unix://, tcp:// or docker:// endpoint', () => {
    expect(validateEndpoint('unix:///var/run/docker.sock')).toBeNull();
    expect(validateEndpoint('tcp://10.0.0.5:2375')).toBeNull();
    expect(validateEndpoint('docker://box:2375')).toBeNull();
    expect(validateEndpoint('')).toMatch(/required/i);
    expect(validateEndpoint('http://box:2375')).toMatch(/unix:\/\//);
    expect(validateEndpoint('tcp://')).toMatch(/after/);
    expect(validateEndpoint('tcp://a b:1')).toMatch(/spaces/);
  });
});

describe('HostDialog', () => {
  it('shows name, endpoint with a hint and a collapsed advanced section', () => {
    render(<HostDialog open onClose={() => undefined} onSubmit={vi.fn()} />);
    expect(screen.getByRole('heading', { name: 'Add host' })).toBeInTheDocument();
    expect(screen.getByLabelText(/^Name/)).toBeInTheDocument();
    expect(screen.getByText(/unix:\/\/\/var\/run\/docker.sock/)).toBeInTheDocument();
    const toggle = screen.getByRole('button', { name: /Advanced: safety overrides/ });
    expect(toggle).toHaveAttribute('aria-expanded', 'false');
    expect(screen.queryByLabelText(/Managed scope/)).not.toBeInTheDocument();
    fireEvent.click(toggle);
    expect(toggle).toHaveAttribute('aria-expanded', 'true');
    expect(screen.getByLabelText(/Managed scope/)).toBeInTheDocument();
  });

  it('blocks submit and shows field errors for invalid input', async () => {
    const onSubmit = vi.fn();
    render(<HostDialog open onClose={() => undefined} onSubmit={onSubmit} />);
    fill(/^Name/, 'bad name');
    fill(/^Endpoint/, 'http://x');
    fireEvent.click(screen.getByRole('button', { name: 'Add host' }));
    expect(await screen.findByText(/Use only letters, digits/)).toBeInTheDocument();
    expect(screen.getByText(/must start with unix:\/\//)).toBeInTheDocument();
    expect(onSubmit).not.toHaveBeenCalled();
  });

  it('submits the trimmed request with only the overrides that were set, then closes', async () => {
    const onSubmit = vi.fn().mockResolvedValue(undefined);
    const onClose = vi.fn();
    render(<HostDialog open onClose={onClose} onSubmit={onSubmit} />);
    fill(/^Name/, ' edge-1 ');
    fill(/^Endpoint/, 'tcp://10.0.0.5:2375 ');
    fireEvent.click(screen.getByRole('button', { name: /Advanced: safety overrides/ }));
    fireEvent.change(screen.getByLabelText(/^Read-only/), { target: { value: 'on' } });
    fill(/Managed scope/, 'web-*, db\napi');
    fireEvent.click(screen.getByRole('button', { name: 'Add host' }));
    await waitFor(() => expect(onSubmit).toHaveBeenCalledTimes(1));
    expect(onSubmit).toHaveBeenCalledWith({
      name: 'edge-1',
      endpoint: 'tcp://10.0.0.5:2375',
      safetyOverrides: { readOnly: true, managedScope: ['web-*', 'db', 'api'] },
    });
    await waitFor(() => expect(onClose).toHaveBeenCalled());
  });

  it('never offers turning read-only off (a host can only tighten global safety)', async () => {
    const onSubmit = vi.fn().mockResolvedValue(undefined);
    // Even a prefilled readOnly:false (e.g. a future edit flow) is not sent back as a loosening.
    render(
      <HostDialog
        open
        onClose={() => undefined}
        onSubmit={onSubmit}
        initial={{ name: 'h1', endpoint: 'tcp://10.0.0.5:2375', safetyOverrides: { readOnly: false } }}
      />,
    );
    fireEvent.click(screen.getByRole('button', { name: /Advanced: safety overrides/ }));
    const select = screen.getByLabelText(/^Read-only/) as HTMLSelectElement;
    expect(Array.from(select.options).map((o) => o.value)).toEqual(['inherit', 'on']);
    expect(select.value).toBe('inherit');
    fireEvent.click(screen.getByRole('button', { name: 'Add host' }));
    await waitFor(() =>
      expect(onSubmit).toHaveBeenCalledWith({ name: 'h1', endpoint: 'tcp://10.0.0.5:2375' }),
    );
  });

  it('omits safetyOverrides entirely when nothing is overridden', async () => {
    const onSubmit = vi.fn().mockResolvedValue(undefined);
    render(<HostDialog open onClose={() => undefined} onSubmit={onSubmit} />);
    fill(/^Name/, 'h1');
    fill(/^Endpoint/, 'unix:///var/run/docker.sock');
    fireEvent.click(screen.getByRole('button', { name: 'Add host' }));
    await waitFor(() =>
      expect(onSubmit).toHaveBeenCalledWith({ name: 'h1', endpoint: 'unix:///var/run/docker.sock' }),
    );
  });

  it('keeps the dialog open with an inline message on a conflict', async () => {
    const onClose = vi.fn();
    const onSubmit = vi.fn().mockRejectedValue(new ApiError(409, 'conflict', 'Host exists'));
    render(<HostDialog open onClose={onClose} onSubmit={onSubmit} />);
    fill(/^Name/, 'h1');
    fill(/^Endpoint/, 'tcp://h1:2375');
    fireEvent.click(screen.getByRole('button', { name: 'Add host' }));
    expect(await screen.findByText(/A host named “h1” already exists/)).toBeInTheDocument();
    expect(onClose).not.toHaveBeenCalled();
  });

  it('explains validation and permission errors from the server inline', async () => {
    const onSubmit = vi
      .fn()
      .mockRejectedValueOnce(new ApiError(400, 'validation', 'Endpoint is not reachable'))
      .mockRejectedValueOnce(new ApiError(403, 'forbidden', 'Admin only'));
    render(<HostDialog open onClose={() => undefined} onSubmit={onSubmit} />);
    fill(/^Name/, 'h1');
    fill(/^Endpoint/, 'tcp://h1:2375');
    fireEvent.click(screen.getByRole('button', { name: 'Add host' }));
    expect(await screen.findByText(/Endpoint is not reachable/)).toBeInTheDocument();
    fireEvent.click(screen.getByRole('button', { name: 'Add host' }));
    expect(await screen.findByText(/not allowed to add hosts/)).toBeInTheDocument();
  });

  it('names the field and reason when the server rejects a loosening safety override', async () => {
    const onSubmit = vi.fn().mockRejectedValue(
      new ApiError(400, 'validation', 'Invalid request', [
        {
          path: 'safetyOverrides.protectedNames',
          message: 'Must keep every QM_PROTECTED entry; missing: db',
        },
      ]),
    );
    render(<HostDialog open onClose={() => undefined} onSubmit={onSubmit} />);
    fill(/^Name/, 'h1');
    fill(/^Endpoint/, 'tcp://h1:2375');
    fireEvent.click(screen.getByRole('button', { name: 'Add host' }));
    expect(
      await screen.findByText(
        /safetyOverrides\.protectedNames: Must keep every QM_PROTECTED entry; missing: db/,
      ),
    ).toBeInTheDocument();
  });

  it('shows a loading state while the request is in flight', async () => {
    let resolve: () => void = () => undefined;
    const onSubmit = vi.fn(() => new Promise<void>((r) => (resolve = r)));
    render(<HostDialog open onClose={() => undefined} onSubmit={onSubmit} />);
    fill(/^Name/, 'h1');
    fill(/^Endpoint/, 'tcp://h1:2375');
    fireEvent.click(screen.getByRole('button', { name: 'Add host' }));
    await waitFor(() => expect(screen.getByRole('button', { name: /Add host/ })).toBeDisabled());
    expect(screen.getByRole('button', { name: 'Cancel' })).toBeDisabled();
    resolve();
    await waitFor(() => expect(screen.getByRole('button', { name: 'Cancel' })).toBeEnabled());
  });
});
