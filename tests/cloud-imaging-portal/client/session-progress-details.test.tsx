import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';

const api = vi.hoisted(() => ({
  apiFetch: vi.fn(),
  apiFetchWithRetry: vi.fn(),
  extractErrorDetail: vi.fn(async (_res: Response, fallback: string) => fallback),
}));

vi.mock('../../../src/cloud-imaging-portal/client/src/lib/apiClient.ts', () => api);

import { SessionProgressDetails } from '../../../src/cloud-imaging-portal/client/src/components/SessionProgressDetails.tsx';

function progressBar(label: string): Element {
  const match = screen.getAllByRole('progressbar').find(bar => bar.getAttribute('aria-label') === label);
  if (!match) throw new Error(`No progressbar labelled "${label}"`);
  return match;
}

/** Opens Details and returns each item's lines by label, in the order shown. */
function openDetails(): Record<string, string[]> {
  const toggle = screen.getByRole('button', { name: 'Details' });
  fireEvent.click(toggle);
  const list = document.getElementById(toggle.getAttribute('aria-controls') ?? '');
  if (!list) throw new Error('Details did not open');
  return Object.fromEntries([...list.querySelectorAll('dt')].map(term => [
    term.textContent ?? '',
    [...term.parentElement!.querySelectorAll('dd')].map(line => line.textContent ?? ''),
  ]));
}

describe('Portal frontend: session progress details', () => {
  afterEach(cleanup);

  it('renders the full pipeline and shows no duration for unreported stages', () => {
    render(<SessionProgressDetails overallPercent={0} currentStep={null} />);

    expect(screen.getByText('Prepare disk')).toBeTruthy();
    expect(screen.getByText('Download image')).toBeTruthy();
    // The stepper abbreviates this one, because five labels share a single row.
    expect(screen.getByText('Apply image')).toBeTruthy();
    expect(screen.getByText('Configure boot')).toBeTruthy();
    expect(screen.getByText('Configure recovery')).toBeTruthy();

    // An unreported stage keeps its duration line empty, never a dash.
    expect(screen.queryByText('\u2014')).toBeNull();
    expect(document.querySelectorAll('p.tabular-nums')).toHaveLength(5);
    expect(screen.getByText('Waiting for the first progress report')).toBeTruthy();
    // Nothing is pinned, so there is nothing to put under Details.
    expect(screen.queryByRole('button', { name: 'Details' })).toBeNull();
  });

  it('shows elapsed time per step and the running step in the focus card', () => {
    render(
      <SessionProgressDetails
        overallPercent={24}
        currentStep="DownloadImage"
        steps={[
          {
            stepName: 'FormatDisk',
            status: 'Completed',
            startedAt: '2026-09-11T08:00:00.000Z',
            completedAt: '2026-09-11T08:01:04.000Z',
          },
          {
            stepName: 'DownloadImage',
            status: 'InProgress',
            stepProgressPercent: 34,
            startedAt: new Date(Date.now() - 252_000).toISOString(),
          },
        ]}
      />,
    );

    expect(screen.getByText('1m 04s')).toBeTruthy();
    expect(screen.getByText('4m 12s')).toBeTruthy();
    expect(screen.getByText(/Step 2 of 5/)).toBeTruthy();

    expect(progressBar('Overall deployment progress').getAttribute('aria-valuenow')).toBe('24');
    expect(progressBar('Download image progress').getAttribute('aria-valuenow')).toBe('34');
  });

  it('shows what the running step waits for in the focus card', () => {
    const { rerender } = render(
      <SessionProgressDetails
        overallPercent={0}
        currentStep="FormatDisk"
        steps={[{ stepName: 'FormatDisk', status: 'InProgress', statusNote: 'Waiting for the AC adapter', startedAt: new Date().toISOString() }]}
      />,
    );

    expect(screen.getByText('Waiting for the AC adapter')).toBeTruthy();

    // The device clears the note with an empty one when it starts formatting.
    rerender(
      <SessionProgressDetails
        overallPercent={0}
        currentStep="FormatDisk"
        steps={[{ stepName: 'FormatDisk', status: 'InProgress', statusNote: '', startedAt: new Date().toISOString() }]}
      />,
    );

    expect(screen.queryByText('Waiting for the AC adapter')).toBeNull();
  });

  it('never renders a raw status enum', () => {
    render(
      <SessionProgressDetails
        overallPercent={24}
        currentStep="DownloadImage"
        steps={[{ stepName: 'DownloadImage', status: 'InProgress', stepProgressPercent: 34 }]}
      />,
    );

    expect(screen.queryByText('InProgress')).toBeNull();
  });

  it('hands the focus card to the failed step and drops its progress bar', () => {
    render(
      <SessionProgressDetails
        overallPercent={52}
        currentStep="ApplyImage"
        steps={[
          {
            stepName: 'FormatDisk',
            status: 'Completed',
            startedAt: '2026-09-11T08:00:00.000Z',
            completedAt: '2026-09-11T08:01:04.000Z',
          },
          {
            stepName: 'ApplyImage',
            status: 'Failed',
            stepProgressPercent: 40,
            startedAt: '2026-09-11T08:01:04.000Z',
            completedAt: '2026-09-11T08:12:42.000Z',
            errorDetail: 'DISM returned exit code 5.',
          },
        ]}
      />,
    );

    expect(screen.getByText('Apply Windows image failed')).toBeTruthy();
    expect(screen.getByText('DISM returned exit code 5.')).toBeTruthy();
    expect(screen.getByText(/Failed on Apply Windows image after 11m 38s/)).toBeTruthy();

    // A half-filled bar on a step that already failed implies it is still going.
    expect(screen.queryAllByRole('progressbar')).toHaveLength(1);
  });

  it('drops the focus card once every step is complete', () => {
    const steps = ['FormatDisk', 'DownloadImage', 'ApplyImage', 'ConfigureBoot', 'ApplyRecoveryImage'].map(
      stepName => ({
        stepName,
        status: 'Completed',
        startedAt: '2026-09-11T08:00:00.000Z',
        completedAt: '2026-09-11T08:00:52.000Z',
      }),
    );

    render(<SessionProgressDetails overallPercent={100} currentStep={null} steps={steps} />);

    expect(screen.getByText('All steps completed')).toBeTruthy();
    expect(screen.getAllByText('52s')).toHaveLength(5);
    expect(screen.queryAllByRole('progressbar')).toHaveLength(1);
  });

  describe('setup profiles', () => {
    const pin = { profileId: 'p1', name: 'Stockholm and Gothenburg', version: 8 };
    const done = (stepName: string, extra: Record<string, unknown> = {}) => ({
      stepName, status: 'Completed', startedAt: '2026-09-11T08:00:00.000Z', completedAt: '2026-09-11T08:00:52.000Z', ...extra,
    });

    it('keeps five columns without a setup profile', () => {
      const { container } = render(<SessionProgressDetails overallPercent={0} currentStep={null} />);

      expect(container.querySelectorAll('ol > li')).toHaveLength(5);
      expect(container.querySelector('ol')?.getAttribute('style')).toContain('repeat(5, minmax(0, 1fr))');
      expect(screen.queryByText('Prepare setup')).toBeNull();
    });

    it('shows Prepare setup between Apply image and Configure boot when the session expects it', () => {
      const { container } = render(<SessionProgressDetails overallPercent={0} currentStep={null} setupProfile={pin} />);

      const labels = [...container.querySelectorAll('ol > li > p:first-of-type')].map((p) => p.textContent);
      expect(labels).toEqual(['Prepare disk', 'Download image', 'Apply image', 'Prepare setup', 'Configure boot', 'Configure recovery']);
      expect(container.querySelector('ol')?.getAttribute('style')).toContain('repeat(6, minmax(0, 1fr))');
      expect(openDetails()['Setup profile']).toEqual(['Stockholm and Gothenburg, version 8']);
    });

    it('shows Prepare setup when reported, even without a pin', () => {
      render(<SessionProgressDetails overallPercent={60} currentStep="PrepareSetup" steps={[{ stepName: 'PrepareSetup', status: 'InProgress', stepProgressPercent: 40 }]} />);

      expect(openDetails()['Setup profile']).toEqual(['No setup profile']);
    });

    it('marks a step completed with warnings, summarizes the item counts and lists failures straight away', async () => {
      api.apiFetchWithRetry.mockResolvedValue(new Response(JSON.stringify([
        { index: 0, kind: 'RegistryValue', name: 'Time zone', outcome: 'Succeeded' },
        { index: 3, kind: 'WinPEScript', name: 'Enable Wake on LAN', outcome: 'Failed', reason: 'Exited with code 1.', exitCode: 1, lastOutputLine: 'Invalid namespace' },
      ]), { status: 200 }));
      const steps = ['FormatDisk', 'DownloadImage', 'ApplyImage', 'ConfigureBoot', 'ApplyRecoveryImage'].map((s) => done(s));
      steps.push(done('PrepareSetup', {
        warningCount: 1,
        itemCounts: [
          { kind: 'RegistryValue', outcome: 'Succeeded', count: 3 },
          { kind: 'WinPEScript', outcome: 'Failed', count: 1 },
          { kind: 'WinPEScript', outcome: 'Succeeded', count: 1 },
        ],
      }));

      render(<SessionProgressDetails overallPercent={100} currentStep={null} steps={steps} setupProfile={pin} sessionId="s1" terminal />);

      expect(screen.getAllByText('Completed with warnings').length).toBeGreaterThanOrEqual(1);
      expect(screen.getByText('1 Offline script failed')).toBeTruthy();
      expect(screen.getByText('3 registry values written')).toBeTruthy();
      expect(screen.getByText('1 Offline script succeeded')).toBeTruthy();

      const row = await screen.findByText('Enable Wake on LAN');
      expect(row.closest('li')?.textContent).toContain('Offline script');
      expect(row.closest('li')?.textContent).toContain('Failed: exit code 1');
      expect(screen.queryByText('Time zone')).toBeNull();
      expect(screen.getByText('Failures are listed first; 4 other items are hidden.')).toBeTruthy();
      fireEvent.focus(row.closest('li')!.querySelector('[tabindex="0"]')!);
      expect(screen.getByRole('tooltip').textContent).toBe('Exited with code 1. Last output: Invalid namespace');
    });

    it('shows Not run for a finished session whose boot image never reported the step', () => {
      const steps = ['FormatDisk', 'DownloadImage', 'ApplyImage', 'ConfigureBoot', 'ApplyRecoveryImage'].map((s) => done(s));

      render(<SessionProgressDetails overallPercent={100} currentStep={null} steps={steps} setupProfile={pin} terminal />);

      const notRun = screen.getByText('Not run');
      fireEvent.focus(notRun);
      expect(screen.getByRole('tooltip').textContent).toBe("This device's boot image is older than Setup Profiles, so the profile was not applied. Update the boot image.");
    });

    it('does not blame the boot image when the session failed before Prepare setup', () => {
      const steps = [done('FormatDisk'), done('DownloadImage'), done('ApplyImage', { status: 'Failed', errorDetail: 'DISM exited with code 5.' })];

      render(<SessionProgressDetails overallPercent={40} currentStep={null} steps={steps} setupProfile={pin} terminal />);

      expect(screen.queryByText('Not run')).toBeNull();
      expect(screen.queryByText(/older than Setup Profiles/)).toBeNull();
    });

    it('lists every item behind Show details and notes truncation and Specialize', async () => {
      api.apiFetchWithRetry.mockReset();
      api.apiFetchWithRetry.mockResolvedValue(new Response(JSON.stringify([
        { index: 0, kind: 'RegistryValue', name: 'Time zone', outcome: 'Succeeded' },
        { index: 1, kind: 'WindowsSetupScript', name: 'Wired 802.1X', outcome: 'Queued' },
      ]), { status: 200 }));
      const steps = [done('PrepareSetup', { itemsTruncated: true, itemCounts: [{ kind: 'RegistryValue', outcome: 'Succeeded', count: 1 }, { kind: 'WindowsSetupScript', outcome: 'Queued', count: 1 }] })];

      render(<SessionProgressDetails overallPercent={80} currentStep={null} steps={steps} setupProfile={pin} sessionId="s1" />);
      expect(screen.getByText('1 script queued for Specialize')).toBeTruthy();
      expect(screen.getByText('Specialize runs during Windows setup, after the restart, and is recorded on the device only.')).toBeTruthy();
      expect(api.apiFetchWithRetry).not.toHaveBeenCalled();

      fireEvent.click(screen.getByRole('button', { name: 'Show details' }));

      const queued = await screen.findByText('Wired 802.1X');
      expect(queued.closest('li')?.textContent).toContain('Queued for Specialize');
      expect(screen.getByText('Time zone').closest('li')?.textContent).toContain('Written');
      expect(api.apiFetchWithRetry).toHaveBeenCalledWith('/api/sessions/s1/steps/PrepareSetup/items', { credentials: 'include' });
      expect(screen.getByText('Showing the first 1500 items.')).toBeTruthy();
      expect(screen.getByRole('button', { name: 'Hide details' })).toBeTruthy();
    });

    it('explains a failed Prepare setup in its own card', async () => {
      api.apiFetchWithRetry.mockResolvedValue(new Response(JSON.stringify([
        { index: 0, kind: 'RegistryValue', name: 'Wait for Intune', outcome: 'Failed', reason: 'The SYSTEM hive could not be loaded.' },
      ]), { status: 200 }));
      const steps = [{ stepName: 'PrepareSetup', status: 'Failed', startedAt: '2026-09-11T08:00:00.000Z', completedAt: '2026-09-11T08:00:04.000Z', errorDetail: 'Wait for Intune: The SYSTEM hive could not be loaded.', itemCounts: [{ kind: 'RegistryValue', outcome: 'Failed', count: 1 }] }];

      render(<SessionProgressDetails overallPercent={72} currentStep="PrepareSetup" steps={steps} setupProfile={pin} sessionId="s1" terminal />);

      expect(await screen.findByText('Wait for Intune')).toBeTruthy();
      expect(screen.getByText('The device does not start Windows. Retry the deployment after fixing the profile or the OS image.')).toBeTruthy();
      expect(screen.queryByText('Prepare setup failed')).toBeNull();
      expect(screen.getByText(/Failed on Prepare setup after 4s/)).toBeTruthy();
    });
  });

  describe('Install drivers', () => {
    const driverPin = { driverModelName: 'HP EliteBook 840 G11', driverRelease: 'Windows11_24H2', driverSetVersion: 7, driverSkipReason: null, driverMatchKey: '8C26', driverChosenManually: false, driverChosenBy: null };

    it('shows the step between Apply image and Prepare setup when a driver set is pinned, with the set under Details', () => {
      render(<SessionProgressDetails overallPercent={10} currentStep="DownloadImage" steps={[]} driverPin={driverPin} setupProfile={{ profileId: 'p', name: 'Lab', version: 1 }} />);

      const labels = screen.getAllByRole('listitem').map(li => li.querySelector('p')?.textContent);
      expect(labels.indexOf('Install drivers')).toBe(labels.indexOf('Apply image') + 1);
      expect(labels.indexOf('Prepare setup')).toBe(labels.indexOf('Install drivers') + 1);
      expect(openDetails()['Driver set']).toEqual(['HP EliteBook 840 G11, Windows 11 24H2, set 7']);
    });

    it('is not shown for a session without a driver pin', () => {
      render(<SessionProgressDetails overallPercent={10} currentStep={null} steps={[]} />);

      expect(screen.queryByText('Install drivers')).toBeNull();
    });

    it('shows the skip note, and completed with warnings uses the amber marker', () => {
      const steps = [{ stepName: 'InstallDrivers', status: 'Completed', warningCount: 1, statusNote: 'No onboarded model matches this device (baseboard 8D41).', startedAt: '2026-09-11T08:00:00.000Z', completedAt: '2026-09-11T08:00:01.000Z' }];

      render(<SessionProgressDetails overallPercent={90} currentStep="InstallDrivers" steps={steps} driverPin={{ ...driverPin, driverSetVersion: null, driverSkipReason: 'NoMatchingModel' }} />);

      expect(screen.getByText('No onboarded model matches this device (baseboard 8D41).')).toBeTruthy();
      expect(screen.getByText('!')).toBeTruthy();
      expect(openDetails()['Driver set']).toEqual(['No driver set']);
    });

    it('summarises outcomes and lists failures first with version and origin', async () => {
      api.apiFetchWithRetry.mockResolvedValue(new Response(JSON.stringify([
        { index: 0, kind: 'DriverComponent', name: 'Intel Wireless LAN Driver', target: 'sp200', outcome: 'Succeeded', driverAction: 'Offline', componentVersion: '23.80.0.4', driverOrigin: 'Vendor' },
        { index: 1, kind: 'DriverComponent', name: 'Lab Wi-Fi', target: 'custom', outcome: 'Succeeded', driverAction: 'OfflineAndSpecialize', componentVersion: '2.1', driverOrigin: 'Custom' },
        { index: 2, kind: 'DriverComponent', name: 'Intel Graphics', target: 'sp300', outcome: 'Failed', reason: 'The downloaded file does not match its checksum.', driverAction: 'Offline', componentVersion: '31.0', driverOrigin: 'RolledBack' },
      ]), { status: 200 }));
      const steps = [{ stepName: 'InstallDrivers', status: 'Completed', warningCount: 1, itemCounts: [{ kind: 'DriverComponent', outcome: 'Succeeded', count: 2 }, { kind: 'DriverComponent', outcome: 'Failed', count: 1 }] }];

      render(<SessionProgressDetails overallPercent={90} currentStep="InstallDrivers" steps={steps} driverPin={driverPin} sessionId="s1" />);

      expect(screen.getByText('1 failed')).toBeTruthy();
      expect(screen.getByText('2 installed offline')).toBeTruthy();
      expect(await screen.findByText('Failed: The downloaded file does not match its checksum')).toBeTruthy();
      expect(screen.getByText('Rolled back')).toBeTruthy();
      fireEvent.click(screen.getByRole('button', { name: 'Show details' }));

      expect(await screen.findByText('Installed, app staged')).toBeTruthy();
      expect(screen.getByText('Custom')).toBeTruthy();
      expect(screen.getByText('23.80.0.4')).toBeTruthy();
      expect(screen.getByText('sp200')).toBeTruthy();
    });

    it('shows Specialize components as staged, with no result', async () => {
      api.apiFetchWithRetry.mockResolvedValue(new Response(JSON.stringify([
        { index: 0, kind: 'DriverComponent', name: 'HP Audio Control', target: 'sp400', outcome: 'Queued', driverAction: 'Specialize', componentVersion: '1.2', driverOrigin: 'Vendor' },
      ]), { status: 200 }));
      const steps = [{ stepName: 'InstallDrivers', status: 'Completed', warningCount: 0, itemCounts: [{ kind: 'DriverComponent', outcome: 'Queued', count: 1 }] }];

      render(<SessionProgressDetails overallPercent={90} currentStep="InstallDrivers" steps={steps} driverPin={driverPin} sessionId="s1" />);

      expect(screen.getByText('1 staged for Specialize')).toBeTruthy();
      fireEvent.click(screen.getByRole('button', { name: 'Show details' }));
      expect(await screen.findByText('Staged for Specialize')).toBeTruthy();
    });

    it('names who chose the driver set manually', () => {
      render(<SessionProgressDetails overallPercent={10} currentStep={null} steps={[]} driverPin={{ ...driverPin, driverChosenManually: true, driverChosenBy: 'olle@contoso.com' }} />);

      expect(openDetails()['Driver set']).toEqual(['HP EliteBook 840 G11, Windows 11 24H2, set 7', 'Chosen manually by olle@contoso.com']);
    });

    it('says when an earlier release\'s set was used because the image\'s release has none yet', () => {
      render(<SessionProgressDetails overallPercent={10} currentStep={null} steps={[]} driverPin={{ ...driverPin, driverFallbackFrom: 'Windows11_26H2' }} />);

      expect(openDetails()['Driver set']).toEqual([
        'HP EliteBook 840 G11, Windows 11 24H2, set 7',
        'This model has no driver set for Windows 11 26H2 yet, so its Windows 11 24H2 set is used.',
      ]);
    });

    it('says how many files came from the USB drive, and marks those items', async () => {
      api.apiFetchWithRetry.mockResolvedValue(new Response(JSON.stringify([
        { index: 0, kind: 'DriverComponent', name: 'Intel Wireless LAN Driver', target: 'sp200', outcome: 'Succeeded', driverAction: 'Offline', componentVersion: '23.80', driverOrigin: 'Vendor', fromUsbCache: true },
        { index: 1, kind: 'DriverComponent', name: 'Realtek Audio', target: 'sp201', outcome: 'Succeeded', driverAction: 'Offline', componentVersion: '6.0', driverOrigin: 'Vendor', fromUsbCache: false },
      ]), { status: 200 }));
      const steps = [{ stepName: 'InstallDrivers', status: 'Completed', warningCount: 0, itemCounts: [{ kind: 'DriverComponent', outcome: 'Succeeded', count: 26, fromUsbCache: 24 }] }];

      render(<SessionProgressDetails overallPercent={90} currentStep="InstallDrivers" steps={steps} driverPin={driverPin} sessionId="s1" />);

      expect(screen.getByText('24 from the USB drive, 2 downloaded')).toBeTruthy();
      fireEvent.click(screen.getByRole('button', { name: 'Show details' }));
      expect(await screen.findAllByText('From the USB drive')).toHaveLength(1);
    });

    it('says nothing about the USB drive when no item came from it', async () => {
      api.apiFetchWithRetry.mockResolvedValue(new Response(JSON.stringify([
        { index: 0, kind: 'DriverComponent', name: 'Realtek Audio', target: 'sp201', outcome: 'Succeeded', driverAction: 'Offline', componentVersion: '6.0', driverOrigin: 'Vendor', fromUsbCache: false },
      ]), { status: 200 }));
      const steps = [{ stepName: 'InstallDrivers', status: 'Completed', warningCount: 0, itemCounts: [{ kind: 'DriverComponent', outcome: 'Succeeded', count: 1 }] }];

      render(<SessionProgressDetails overallPercent={90} currentStep="InstallDrivers" steps={steps} driverPin={driverPin} sessionId="s1" />);

      fireEvent.click(screen.getByRole('button', { name: 'Show details' }));
      expect(await screen.findByText('Realtek Audio')).toBeTruthy();
      expect(screen.queryByText(/USB drive/)).toBeNull();
    });

    it('reads the items again for another session, never showing the first one', async () => {
      api.apiFetchWithRetry.mockImplementation((url: string) => Promise.resolve(new Response(JSON.stringify([
        { index: 0, kind: 'DriverComponent', name: url.includes('s2') ? 'Second session driver' : 'First session driver', target: 'sp1', outcome: 'Failed', reason: 'x', driverAction: 'Offline', componentVersion: '1', driverOrigin: 'Vendor' },
      ]), { status: 200 })));
      const steps = [{ stepName: 'InstallDrivers', status: 'Completed', warningCount: 1, itemCounts: [{ kind: 'DriverComponent', outcome: 'Failed', count: 1 }] }];

      const { rerender } = render(<SessionProgressDetails overallPercent={90} currentStep="InstallDrivers" steps={steps} driverPin={driverPin} sessionId="s1" />);
      expect(await screen.findByText('First session driver')).toBeTruthy();
      rerender(<SessionProgressDetails overallPercent={90} currentStep="InstallDrivers" steps={steps} driverPin={driverPin} sessionId="s2" />);

      expect(await screen.findByText('Second session driver')).toBeTruthy();
      expect(screen.queryByText('First session driver')).toBeNull();
    });
  });

  describe('Details', () => {
    const driverPin = { driverModelName: 'HP EliteBook 840 G11', driverRelease: 'Windows11_24H2', driverSetVersion: 7, driverSkipReason: null, driverMatchKey: '8C26', driverChosenManually: false, driverChosenBy: null, firmwareVersion: '01.04.00', firmwareInstalledVersion: '01.02.03' };
    const setupProfile = { profileId: 'p1', name: 'Stockholm', version: 2 };
    const downloading = [{ stepName: 'DownloadImage', status: 'InProgress', stepProgressPercent: 30, startedAt: new Date().toISOString() }];

    it('keeps what the session uses collapsed until opened, in pipeline order', () => {
      render(<SessionProgressDetails overallPercent={20} currentStep="DownloadImage" steps={downloading} driverPin={driverPin} setupProfile={setupProfile} osImageName="Windows 11 Enterprise (26100.1742) · x64" />);

      const toggle = screen.getByRole('button', { name: 'Details' });
      expect(toggle.getAttribute('aria-expanded')).toBe('false');
      expect(screen.queryByText('Stockholm, version 2')).toBeNull();

      const details = openDetails();
      expect(toggle.getAttribute('aria-expanded')).toBe('true');
      expect(Object.keys(details)).toEqual(['OS image', 'Driver set', 'Setup profile', 'BIOS']);
      expect(details).toEqual({
        'OS image': ['Windows 11 Enterprise (26100.1742) · x64'],
        'Driver set': ['HP EliteBook 840 G11, Windows 11 24H2, set 7'],
        'Setup profile': ['Stockholm, version 2'],
        BIOS: ['01.02.03 to 01.04.00'],
      });

      fireEvent.click(toggle);
      expect(toggle.getAttribute('aria-expanded')).toBe('false');
      expect(screen.queryByText('Stockholm, version 2')).toBeNull();
    });

    it('gives a step a card only once it has run, named after the step', () => {
      const { rerender } = render(<SessionProgressDetails overallPercent={20} currentStep="DownloadImage" steps={downloading} driverPin={driverPin} setupProfile={setupProfile} />);

      // Before they run, only the rail names these steps.
      expect(screen.getAllByText('Install drivers')).toHaveLength(1);
      expect(screen.getAllByText('Prepare setup')).toHaveLength(1);
      expect(screen.getAllByText('Update firmware')).toHaveLength(1);

      const done = { status: 'Completed', startedAt: '2026-09-11T08:00:00.000Z', completedAt: '2026-09-11T08:00:30.000Z' };
      rerender(
        <SessionProgressDetails
          overallPercent={100}
          currentStep={null}
          steps={[
            { stepName: 'InstallDrivers', ...done, itemCounts: [{ kind: 'DriverComponent', outcome: 'Succeeded', count: 12 }] },
            { stepName: 'PrepareSetup', ...done, itemCounts: [{ kind: 'RegistryValue', outcome: 'Succeeded', count: 3 }] },
            { stepName: 'UpdateFirmware', ...done, statusNote: 'Staged. The BIOS updates at the next restart.' },
          ]}
          driverPin={driverPin}
          setupProfile={setupProfile}
        />,
      );

      expect(screen.getAllByText('Install drivers')).toHaveLength(2);
      expect(screen.getAllByText('Prepare setup')).toHaveLength(2);
      expect(screen.getAllByText('Update firmware')).toHaveLength(2);
      expect(screen.getByText('Staged. The BIOS updates at the next restart.')).toBeTruthy();
    });

    it('skips a card for a step that ran with nothing to report', () => {
      const done = { status: 'Completed', startedAt: '2026-09-11T08:00:00.000Z', completedAt: '2026-09-11T08:00:30.000Z' };
      render(<SessionProgressDetails overallPercent={100} currentStep={null} steps={[{ stepName: 'PrepareSetup', ...done }, { stepName: 'UpdateFirmware', ...done }]} driverPin={driverPin} setupProfile={setupProfile} />);

      expect(screen.getAllByText('Prepare setup')).toHaveLength(1);
      expect(screen.getAllByText('Update firmware')).toHaveLength(1);
    });
  });
});