import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';

const { apiFetch, notify } = vi.hoisted(() => ({
  apiFetch: vi.fn(),
  notify: vi.fn(() => 'toast'),
}));

vi.mock('../../../src/cloud-imaging-portal/client/src/lib/apiClient.ts', () => ({ apiFetch }));
vi.mock('../../../src/cloud-imaging-portal/client/src/context/toastContext.tsx', () => ({ useToast: () => ({ notify, update: vi.fn(), dismiss: vi.fn() }) }));

import { UpdateCheckPanel } from '../../../src/cloud-imaging-portal/client/src/components/UpdateCheckPanel.tsx';

const upToDate = {
  current: 'mse-ci-v1.0.0',
  latest: 'mse-ci-v1.0.0',
  updateAvailable: false,
  releaseUrl: null,
  checkedAt: '2026-11-29T12:00:38Z',
  status: 'ok',
  environmentLabel: 'Production',
};

/** Serves the status the panel loads with, and what a manual check returns (null fails the request). */
function serve(check: object | null): void {
  apiFetch.mockImplementation(async (url: string) => {
    if (url === '/api/update-check') return new Response(JSON.stringify(upToDate), { status: 200 });
    if (url === '/api/update-check/refresh') return check ? new Response(JSON.stringify(check), { status: 200 }) : new Response(null, { status: 502 });
    return new Response(null, { status: 404 });
  });
}

async function renderPanel(): Promise<HTMLButtonElement> {
  render(<UpdateCheckPanel enabled savedEnabled onChange={vi.fn()} />);
  const button = await screen.findByRole('button', { name: 'Check now' }) as HTMLButtonElement;
  await waitFor(() => expect(button.disabled).toBe(false));
  return button;
}

describe('Portal frontend: version check', () => {
  afterEach(() => { cleanup(); vi.clearAllMocks(); });

  it('shows the versions but no status text of its own', async () => {
    serve(upToDate);
    await renderPanel();

    expect(screen.getAllByText('1.0.0')).toHaveLength(2);
    expect(screen.queryByText(/up to date|Last checked/)).toBeNull();
    expect(notify).not.toHaveBeenCalled();
  });

  it.each([
    ['up to date', upToDate, { status: 'success', title: 'This deployment is up to date', description: 'The latest release is 1.0.0.' }],
    ['a newer release', { ...upToDate, latest: 'mse-ci-v1.1.0', updateAvailable: true, releaseUrl: 'https://github.com/MSEndpointMgr/CloudImaging/releases' }, { status: 'info', title: 'Cloud Imaging 1.1.0 is available', description: 'This deployment runs 1.0.0.' }],
    ['github.com out of reach', { ...upToDate, latest: null, status: 'unreachable' }, { status: 'error', title: 'Could not reach github.com', description: 'This is expected if outbound internet access is restricted.' }],
    ['no published release', { ...upToDate, latest: null, status: 'unknown' }, { status: 'info', title: 'No published release found', description: 'There is nothing to compare this deployment against yet.' }],
    ['a failed request', null, { status: 'error', title: 'Could not check for a newer release', description: 'The request failed. Try again in a moment.' }],
  ])('Check now reports %s as a notification', async (_outcome, check, toast) => {
    serve(check);
    fireEvent.click(await renderPanel());

    await waitFor(() => expect(notify).toHaveBeenCalledWith(toast));
    expect(notify).toHaveBeenCalledTimes(1);
    expect(screen.queryByText(/up to date|Last checked/)).toBeNull();
  });

  it('shows the newer release after Check now finds one', async () => {
    serve({ ...upToDate, latest: 'mse-ci-v1.1.0', updateAvailable: true, releaseUrl: 'https://github.com/MSEndpointMgr/CloudImaging/releases' });
    fireEvent.click(await renderPanel());

    expect(await screen.findByText('1.1.0')).toBeTruthy();
    expect(screen.getByRole('link', { name: /View the release notes/ })).toBeTruthy();
  });
});
