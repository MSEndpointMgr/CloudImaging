import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';

const { apiFetch, notify, auth } = vi.hoisted(() => ({
  apiFetch: vi.fn(),
  notify: vi.fn(() => 'toast'),
  auth: { canDecideAutopilot: true, canViewAutopilotReport: true },
}));

vi.mock('../../../src/cloud-imaging-portal/client/src/lib/apiClient.ts', () => ({
  apiFetch,
  apiFetchWithRetry: apiFetch,
  extractErrorDetail: vi.fn(async (_res: Response, fallback: string) => fallback),
}));
vi.mock('../../../src/cloud-imaging-portal/client/src/context/authContext.tsx', () => ({ useAuth: () => auth }));
vi.mock('../../../src/cloud-imaging-portal/client/src/context/toastContext.tsx', () => ({ useToast: () => ({ notify, update: vi.fn(), dismiss: vi.fn() }) }));

import AutopilotRegistrationsPage, { IMPORTING_POLL_MS } from '../../../src/cloud-imaging-portal/client/src/pages/AutopilotRegistrationsPage.tsx';

type Reply = { status?: number; body?: unknown };

function serve(routes: Record<string, Reply | (() => Reply)>): void {
  apiFetch.mockImplementation(async (url: string, init?: RequestInit) => {
    const key = `${init?.method ?? 'GET'} ${url}`;
    const route = routes[key];
    if (!route) return new Response(JSON.stringify({ detail: `unexpected ${key}` }), { status: 500 });
    const { status = 200, body } = typeof route === 'function' ? route() : route;
    return new Response(body === undefined ? null : JSON.stringify(body), { status });
  });
}

const requestId = '5a0c1c2e-6c1f-4c55-9a43-2f5d8c1e7a10';
const importing = {
  requestId, referenceCode: 'AP-7K3Q9', serialNumber: 'SN-1', manufacturer: 'Contoso', model: 'Laptop 7', architecture: 'x64',
  state: 'Importing', submittedAt: '2026-10-06T09:00:00Z', updatedAt: '2026-10-06T09:05:00Z', expiresAt: '2026-10-13T09:00:00Z',
  importAttempts: 1, decidedByUpn: 'approver@contoso.com', decidedAt: '2026-10-06T09:05:00Z',
};
const failed = { ...importing, state: 'ImportFailed', importErrorName: 'ZtdDeviceAssignedToOtherTenant' };
const detail = (request: typeof importing) => ({ request, groupTagOptions: [], groupTagRequired: false });

afterEach(() => {
  cleanup();
  vi.clearAllMocks();
  vi.useRealTimers();
});

describe('Autopilot review dialog', () => {
  it('follows an import in progress, and offers Retry import once Intune refuses it', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    let detailReads = 0;
    serve({
      'GET /api/autopilot/registrations': { body: [importing] },
      [`GET /api/autopilot/registrations/${requestId}`]: () => {
        detailReads += 1;
        return { body: detail(detailReads === 1 ? importing : failed) };
      },
    });

    render(<MemoryRouter><AutopilotRegistrationsPage /></MemoryRouter>);
    fireEvent.click(await screen.findByRole('button', { name: 'View' }));
    const dialog = await screen.findByRole('dialog');
    await within(dialog).findByText('Intune is processing the import. This page updates automatically.');
    expect(within(dialog).queryByRole('button', { name: /Retry import/ })).toBeNull();

    await act(async () => { await vi.advanceTimersByTimeAsync(IMPORTING_POLL_MS); });

    expect(await within(dialog).findByText('The import failed')).toBeTruthy();
    expect(within(dialog).getByText('ZtdDeviceAssignedToOtherTenant')).toBeTruthy();
    expect(within(dialog).getByRole('button', { name: /Retry import/ })).toBeTruthy();
  });
});
