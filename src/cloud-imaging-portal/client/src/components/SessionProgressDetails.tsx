import * as React from 'react';
import { Check, ChevronDown, ChevronRight, CircleCheck, CircleMinus, CircleX, Clock, LoaderCircle, Minus, Usb, X } from 'lucide-react';
import { Button } from './ui/button.tsx';
import { Tooltip } from './ui/tooltip.tsx';
import { cn, formatDuration, formatTimestamp } from '../lib/utils.ts';
import {
  PIPELINE_STEPS,
  PIPELINE_STEP_SHORT_LABELS,
  type ImagingStepDetails,
  type SessionDriverPin,
} from '../lib/imagingProgress.ts';
import {
  STEP_ITEM_KIND_LABELS,
  fetchStepItems,
  itemCountsSummary,
  itemStatusText,
  itemTooltip,
  sortItemsFailuresFirst,
  type ImagingStepItem,
  type SetupProfilePin,
  type SummaryTone,
} from '../lib/setupProfiles.ts';

interface SessionProgressDetailsProps {
  overallPercent: number;
  currentStep: string | null;
  steps?: ImagingStepDetails[];
  /** Needed to load a step's items. */
  sessionId?: string;
  /** The setup profile the session pinned when imaging started. */
  setupProfile?: SetupProfilePin | null;
  /** The driver set the session pinned when imaging started, or why none applies. */
  driverPin?: SessionDriverPin | null;
  /** The OS image the session deploys, as shown under Details. */
  osImageName?: string | null;
  /** The session has ended (completed, failed or abandoned). */
  terminal?: boolean;
}

type StepStatus = 'Completed' | 'Warning' | 'InProgress' | 'Failed' | 'Pending' | 'NotRun';

const PREPARE_SETUP = 'PrepareSetup';
const INSTALL_DRIVERS = 'InstallDrivers';
const UPDATE_FIRMWARE = 'UpdateFirmware';
const NOT_RUN_TOOLTIP = "This device's boot image is older than Setup Profiles, so the profile was not applied. Update the boot image.";

interface ResolvedStep {
  name: string;
  label: string;
  shortLabel: string;
  status: StepStatus;
  percent?: number | null;
  startedAt?: string | null;
  completedAt?: string | null;
  errorDetail?: string | null;
  /** Null until the step starts, so pending steps render a dash rather than "0s". */
  durationMs: number | null;
  itemCounts: ImagingStepDetails['itemCounts'];
  itemsTruncated: boolean | null;
  statusNote: string | null;
}

// A running step's elapsed time is wrong the moment it is painted. One shared ticker re-renders
// every mounted instance, mirroring `RelativeTime`, so expanding several rows costs one interval.
// Unlike that component this ticks every second, because the question here is "has it stalled".
// The clock lives in the store rather than being read during render, which would be impure.
const listeners = new Set<() => void>();
let ticker: ReturnType<typeof setInterval> | null = null;
let currentTime = Date.now();

function subscribe(onStoreChange: () => void): () => void {
  currentTime = Date.now();
  listeners.add(onStoreChange);
  ticker ??= setInterval(() => {
    currentTime = Date.now();
    listeners.forEach(listener => listener());
  }, 1_000);

  return () => {
    listeners.delete(onStoreChange);
    if (listeners.size === 0 && ticker) {
      clearInterval(ticker);
      ticker = null;
    }
  };
}

function getSnapshot(): number {
  return currentTime;
}

function elapsedMs(step: ImagingStepDetails, now: number): number | null {
  if (!step.startedAt) return null;
  const started = new Date(step.startedAt).getTime();
  if (Number.isNaN(started)) return null;

  const finished = step.completedAt ? new Date(step.completedAt).getTime() : now;
  return Number.isNaN(finished) ? null : finished - started;
}

function StepKnob({ status }: { status: StepStatus }): React.ReactElement {
  const icon =
    status === 'Completed' ? <Check className="h-3 w-3" strokeWidth={3} aria-hidden="true" />
    : status === 'Warning' ? <span className="text-[13px] font-semibold leading-none" aria-hidden="true">!</span>
    : status === 'InProgress' ? <LoaderCircle className="h-3 w-3 animate-spin" aria-hidden="true" />
    : status === 'Failed' ? <X className="h-3 w-3" strokeWidth={3} aria-hidden="true" />
    : status === 'NotRun' ? <Minus className="h-3 w-3" strokeWidth={3} aria-hidden="true" />
    : <span className="h-1.5 w-1.5 rounded-full bg-muted-foreground/50" />;

  return (
    <span
      className={cn(
        'absolute left-1/2 top-0 z-10 flex h-[22px] w-[22px] -translate-x-1/2 items-center justify-center rounded-full border-2 bg-card',
        status === 'Completed' && 'border-emerald-600 text-emerald-600 dark:border-emerald-400 dark:text-emerald-400',
        status === 'Warning' && 'border-amber-400 bg-amber-400 text-slate-950',
        status === 'InProgress' && 'border-primary text-primary ring-4 ring-primary/15',
        status === 'Failed' && 'border-destructive text-destructive ring-4 ring-destructive/15',
        status === 'NotRun' && 'border-border text-muted-foreground',
        status === 'Pending' && 'border-border',
      )}
    >
      {icon}
    </span>
  );
}

const SUMMARY_ICONS: Record<SummaryTone, { icon: typeof CircleCheck; className: string }> = {
  failed: { icon: CircleX, className: 'text-destructive' },
  notRun: { icon: CircleMinus, className: 'text-muted-foreground' },
  succeeded: { icon: CircleCheck, className: 'text-emerald-600 dark:text-emerald-400' },
  queued: { icon: Clock, className: 'text-muted-foreground' },
};

/** One-line rows, failures first; the full reason is in the row tooltip. */
function ItemRows({ items }: { items: ImagingStepItem[] }): React.ReactElement {
  return (
    <ul className="mt-3 divide-y divide-border rounded-md border border-border bg-background">
      {items.map((item) => {
        const tone: SummaryTone = item.outcome === 'Failed' ? 'failed' : item.outcome === 'NotRun' ? 'notRun' : item.outcome === 'Queued' ? 'queued' : 'succeeded';
        const { icon: Icon, className } = SUMMARY_ICONS[tone];
        const tooltip = itemTooltip(item);
        const row = (
          <span tabIndex={tooltip ? 0 : undefined} className="grid h-10 w-full grid-cols-[16px_150px_minmax(0,1fr)_minmax(0,300px)] items-center gap-3 px-3 text-sm">
            <Icon className={cn('h-4 w-4', className)} aria-hidden="true" />
            <span className="truncate">{STEP_ITEM_KIND_LABELS[item.kind]}</span>
            <span className="truncate">{item.name}</span>
            <span className="truncate text-muted-foreground">{itemStatusText(item)}</span>
          </span>
        );
        return <li key={item.index}>{tooltip ? <Tooltip content={tooltip} className="block w-full">{row}</Tooltip> : row}</li>;
      })}
    </ul>
  );
}

/**
 * Prepare setup card, once the step has run: what happened and the items. Failed items load
 * straight away so a warning never hides behind a click; everything else is behind Show details.
 */
function PrepareSetupCard({ step, sessionId }: {
  step: ResolvedStep;
  sessionId?: string;
}): React.ReactElement | null {
  const [showAll, setShowAll] = React.useState(false);
  const [items, setItems] = React.useState<ImagingStepItem[] | null>(null);
  const [error, setError] = React.useState<string | null>(null);
  const listId = React.useId();
  const counts = step.itemCounts ?? [];
  const summary = itemCountsSummary(counts);
  const totalCount = counts.reduce((sum, c) => sum + c.count, 0);
  const failedCount = counts.filter((c) => c.outcome === 'Failed').reduce((sum, c) => sum + c.count, 0);
  const queuedCount = counts.filter((c) => c.outcome === 'Queued').reduce((sum, c) => sum + c.count, 0);
  const wantItems = Boolean(sessionId) && totalCount > 0 && (showAll || failedCount > 0);

  const load = React.useCallback(async () => {
    if (!sessionId) return;
    setError(null);
    try {
      setItems(await fetchStepItems(sessionId, PREPARE_SETUP));
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Could not load the items.');
    }
  }, [sessionId]);

  React.useEffect(() => {
    if (wantItems && items === null) void load();
  }, [wantItems, items, load]);

  const sorted = items ? sortItemsFailuresFirst(items) : [];
  const shown = showAll ? sorted : sorted.filter((i) => i.outcome === 'Failed');
  const hidden = Math.max(0, totalCount - shown.length);
  if (totalCount === 0 && step.status !== 'Failed') return null;

  return (
    <div className="mt-5 rounded-md border border-border bg-muted/30 p-4">
      <p className="text-sm font-medium">{step.label}</p>
      {(summary.length > 0 || (Boolean(sessionId) && totalCount > 0)) && (
        <div className="mt-2 flex flex-wrap items-center gap-4 text-sm text-muted-foreground">
          {summary.map(({ tone, text }) => {
            const { icon: Icon, className } = SUMMARY_ICONS[tone];
            return <span key={text} className="inline-flex items-center gap-2"><Icon className={cn('h-4 w-4', className)} aria-hidden="true" />{text}</span>;
          })}
          {Boolean(sessionId) && totalCount > 0 && (
            <Button variant="link" aria-expanded={showAll} aria-controls={listId} onClick={() => setShowAll((s) => !s)}>
              {showAll ? 'Hide details' : 'Show details'}
            </Button>
          )}
        </div>
      )}
      <div id={listId}>
        {wantItems && error && (
          <div className="mt-2 flex items-center gap-2">
            <p className="text-sm text-destructive">{error}</p>
            <Button variant="link" onClick={() => void load()}>Try again</Button>
          </div>
        )}
        {wantItems && !error && items === null && <p className="mt-2 text-sm text-muted-foreground">Loading items...</p>}
        {wantItems && items !== null && shown.length > 0 && <ItemRows items={shown} />}
        {wantItems && items !== null && items.length === 0 && <p className="mt-2 text-sm text-muted-foreground">The device reported no items.</p>}
      </div>
      {!showAll && failedCount > 0 && items !== null && hidden > 0 && (
        <p className="mt-2 text-xs text-muted-foreground">Failures are listed first; {plural(hidden, 'other item is', 'other items are')} hidden.</p>
      )}
      {showAll && step.itemsTruncated && <p className="mt-2 text-xs text-muted-foreground">Showing the first 1500 items.</p>}
      {queuedCount > 0 && step.status !== 'Failed' && (
        <p className="mt-2 text-xs text-muted-foreground">Specialize runs during Windows setup, after the restart, and is recorded on the device only.</p>
      )}
      {step.status === 'Failed' && (
        <p className="mt-2 text-xs text-muted-foreground">The device does not start Windows. Retry the deployment after fixing the profile or the OS image.</p>
      )}
    </div>
  );
}

function plural(count: number, one: string, many: string): string {
  return `${String(count)} ${count === 1 ? one : many}`;
}

/** "Windows11_24H2" as "Windows 11 24H2". */
function shortRelease(release: string | null | undefined): string {
  const match = /^Windows(\d+)_(\w+)$/.exec(release ?? '');
  return match ? `Windows ${match[1]} ${match[2]}` : release ?? '';
}

function driverOutcomeText(item: ImagingStepItem): string {
  switch (item.outcome) {
    case 'Succeeded': return item.driverAction === 'OfflineAndSpecialize' ? 'Installed, app staged' : 'Installed';
    case 'Queued': return 'Staged for Specialize';
    case 'Skipped': return 'Skipped: no matching hardware';
    case 'Failed': return item.reason ? `Failed: ${item.reason.replace(/\.$/, '')}` : 'Failed';
    default: return item.outcome;
  }
}

/** Driver rows: name with its origin or ID below, version, and outcome with where the file came from; failures first. */
function DriverItemRows({ items }: { items: ImagingStepItem[] }): React.ReactElement {
  const anyUsb = items.some(i => i.fromUsbCache);
  return (
    <div className="mt-3 rounded-md border border-border bg-background">
      <div className="grid w-full grid-cols-[minmax(0,1fr)_120px_minmax(0,280px)] gap-3 border-b border-border px-3 py-2 text-xs font-semibold uppercase text-foreground/75">
        <span>Driver</span>
        <span>Version</span>
        <span>Outcome</span>
      </div>
    <ul className="divide-y divide-border">
      {items.map((item) => {
        const tone: SummaryTone = item.outcome === 'Failed' ? 'failed' : item.outcome === 'Queued' ? 'queued' : item.outcome === 'Skipped' ? 'notRun' : 'succeeded';
        const { icon: Icon, className } = SUMMARY_ICONS[tone];
        const origin = item.driverOrigin === 'Custom' ? 'Custom' : item.driverOrigin === 'RolledBack' ? 'Rolled back' : item.target ?? '';
        const outcome = driverOutcomeText(item);
        // Where the file came from is shown once any item came from the USB drive, so the two can be told apart.
        const source = item.fromUsbCache ? 'From the USB drive' : anyUsb && item.fromUsbCache === false ? 'Downloaded' : null;
        return (
          <li key={item.index} className="grid h-14 w-full grid-cols-[minmax(0,1fr)_120px_minmax(0,280px)] items-center gap-3 px-3 text-sm">
            <span className="min-w-0">
              <span className="block truncate" title={item.name}>{item.name}</span>
              <span className="block truncate text-xs text-muted-foreground">{origin}</span>
            </span>
            <span className="truncate" title={item.componentVersion ?? undefined}>{item.componentVersion}</span>
            <span className="flex min-w-0 items-center gap-2">
              <Icon className={cn('h-4 w-4 shrink-0', className)} aria-hidden="true" />
              <span className="min-w-0">
                <span className="block truncate" title={outcome}>{outcome}</span>
                {source && <span className="block truncate text-xs text-muted-foreground">{source}</span>}
              </span>
            </span>
          </li>
        );
      })}
    </ul>
    </div>
  );
}

/**
 * Update firmware card, once the step has run: what the device reported (staged, up to date, or why
 * it was skipped). The flash itself happens at the restart, after the device stops reporting.
 */
function UpdateFirmwareCard({ step }: { step: ResolvedStep }): React.ReactElement {
  return (
    <div className="mt-5 rounded-md border border-border bg-muted/30 p-4">
      <p className="text-sm font-medium">{step.label}</p>
      {step.statusNote && <p className="text-sm text-muted-foreground">{step.statusNote}</p>}
    </div>
  );
}

/**
 * Install drivers card, once the step has run: why no set applied, or what happened, and the
 * items. Failed items load straight away; everything else is behind Show details.
 */
function InstallDriversCard({ step, sessionId }: { step: ResolvedStep; sessionId?: string }): React.ReactElement | null {
  const [showAll, setShowAll] = React.useState(false);
  const [items, setItems] = React.useState<ImagingStepItem[] | null>(null);
  const [error, setError] = React.useState<string | null>(null);
  const listId = React.useId();
  const counts = step.itemCounts ?? [];
  const count = (outcome: string) => counts.filter((c) => c.outcome === outcome).reduce((sum, c) => sum + c.count, 0);
  const totalCount = counts.reduce((sum, c) => sum + c.count, 0);
  const failedCount = count('Failed');
  const wantItems = Boolean(sessionId) && totalCount > 0 && (showAll || failedCount > 0);
  const summary: { tone: SummaryTone; text: string }[] = [
    failedCount > 0 ? { tone: 'failed' as const, text: `${String(failedCount)} failed` } : null,
    count('Succeeded') > 0 ? { tone: 'succeeded' as const, text: `${String(count('Succeeded'))} installed offline` } : null,
    count('Queued') > 0 ? { tone: 'queued' as const, text: `${String(count('Queued'))} staged for Specialize` } : null,
    count('Skipped') > 0 ? { tone: 'notRun' as const, text: `${String(count('Skipped'))} skipped, no matching hardware` } : null,
  ].filter((s): s is { tone: SummaryTone; text: string } => s !== null);
  const fromUsb = counts.reduce((sum, c) => sum + (c.fromUsbCache ?? 0), 0);
  const downloaded = totalCount - count('Skipped') - fromUsb;
  const usbSummary = fromUsb > 0 ? `${String(fromUsb)} from the USB drive, ${String(downloaded)} downloaded` : null;

  // Loaded items belong to one session and one report; another session or a new report reads them again.
  const revision = `${sessionId ?? ''}|${step.status}|${counts.map((c) => `${c.outcome}:${String(c.count)}:${String(c.fromUsbCache ?? 0)}`).join(',')}`;
  const [itemsFor, setItemsFor] = React.useState(revision);
  const current = React.useRef(revision);
  React.useEffect(() => { current.current = revision; }, [revision]);
  if (itemsFor !== revision) {
    setItemsFor(revision);
    setItems(null);
    setError(null);
  }

  const load = React.useCallback(async () => {
    if (!sessionId) return;
    const asked = current.current;
    setError(null);
    try {
      const loaded = await fetchStepItems(sessionId, INSTALL_DRIVERS);
      if (asked === current.current) setItems(loaded);
    } catch (err) {
      if (asked === current.current) setError(err instanceof Error ? err.message : 'Could not load the items.');
    }
  }, [sessionId]);

  React.useEffect(() => {
    if (wantItems && items === null) void load();
  }, [wantItems, items, load]);

  const sorted = items ? sortItemsFailuresFirst(items) : [];
  const shown = showAll ? sorted : sorted.filter((i) => i.outcome === 'Failed');
  if (totalCount === 0 && !step.statusNote && step.status !== 'Failed') return null;

  return (
    <div className="mt-5 rounded-md border border-border bg-muted/30 p-4">
      <p className="text-sm font-medium">{step.label}</p>
      {step.statusNote && <p className="text-sm text-muted-foreground">{step.statusNote}</p>}
      {(summary.length > 0 || (Boolean(sessionId) && totalCount > 0)) && (
        <div className="mt-2 flex flex-wrap items-center gap-4 text-sm text-muted-foreground">
          {summary.map(({ tone, text }) => {
            const { icon: Icon, className } = SUMMARY_ICONS[tone];
            return <span key={text} className="inline-flex items-center gap-2"><Icon className={cn('h-4 w-4', className)} aria-hidden="true" />{text}</span>;
          })}
          {usbSummary && <span className="inline-flex items-center gap-2"><Usb className="h-4 w-4" aria-hidden="true" />{usbSummary}</span>}
          {Boolean(sessionId) && totalCount > 0 && (
            <Button variant="link" aria-expanded={showAll} aria-controls={listId} onClick={() => setShowAll((s) => !s)}>
              {showAll ? 'Hide details' : 'Show details'}
            </Button>
          )}
        </div>
      )}
      <div id={listId}>
        {wantItems && error && (
          <div className="mt-2 flex items-center gap-2">
            <p className="text-sm text-destructive">{error}</p>
            <Button variant="link" onClick={() => void load()}>Try again</Button>
          </div>
        )}
        {wantItems && !error && items === null && <p className="mt-2 text-sm text-muted-foreground">Loading items...</p>}
        {wantItems && items !== null && shown.length > 0 && <DriverItemRows items={shown} />}
      </div>
    </div>
  );
}

const FINISHED: ReadonlySet<StepStatus> = new Set(['Completed', 'Warning', 'Failed']);

interface DetailItem {
  label: string;
  value: string;
  notes: string[];
}

// Literal class names, so Tailwind keeps them. Four items go two by two: driver set and profile
// names are long, and four columns wrap them mid-name.
const DETAIL_COLUMNS: Record<number, string> = { 2: 'sm:grid-cols-2', 3: 'sm:grid-cols-2 lg:grid-cols-3', 4: 'sm:grid-cols-2' };

function driverSetDetail(pin: SessionDriverPin | null | undefined): DetailItem {
  const pinned = pin?.driverModelName && pin.driverSetVersion != null ? pin : null;
  const notes = [
    pinned?.driverFallbackFrom ? `This model has no driver set for ${shortRelease(pinned.driverFallbackFrom)} yet, so its ${shortRelease(pinned.driverRelease)} set is used.` : null,
    pin?.driverChosenManually && pin.driverChosenBy ? `Chosen manually by ${pin.driverChosenBy}` : null,
  ].filter((note): note is string => note !== null);
  return {
    label: 'Driver set',
    value: pinned ? `${pinned.driverModelName ?? ''}, ${shortRelease(pinned.driverRelease)}, set ${String(pinned.driverSetVersion)}` : 'No driver set',
    notes,
  };
}

/** What the session uses, collapsed: it never changes during the run, so it stays out of the steps' way. */
function DeploymentDetails({ items }: { items: DetailItem[] }): React.ReactElement | null {
  const [open, setOpen] = React.useState(false);
  const id = React.useId();
  if (items.length === 0) return null;
  return (
    <div className="mt-3">
      <Button variant="ghost" className="-ml-3" aria-expanded={open} aria-controls={id} onClick={() => setOpen((o) => !o)}>
        {open ? <ChevronDown aria-hidden="true" /> : <ChevronRight aria-hidden="true" />}
        Details
      </Button>
      <div id={id}>
        {open && (
          <dl className={cn('mt-2 grid select-text grid-cols-1 gap-4 rounded-md border border-border bg-muted/30 p-4', DETAIL_COLUMNS[items.length])}>
            {items.map((item) => (
              <div key={item.label} className="min-w-0">
                <dt className="text-xs text-muted-foreground">{item.label}</dt>
                <dd className="mt-0.5 text-sm">{item.value}</dd>
                {item.notes.map((note) => <dd key={note} className="mt-1 text-sm text-muted-foreground">{note}</dd>)}
              </div>
            ))}
          </dl>
        )}
      </div>
    </div>
  );
}

export function SessionProgressDetails({
  overallPercent,
  currentStep,
  steps = [],
  sessionId,
  setupProfile,
  driverPin,
  osImageName,
  terminal = false,
}: SessionProgressDetailsProps): React.ReactElement {
  const now = React.useSyncExternalStore(subscribe, getSnapshot, getSnapshot);

  const reportedSteps = new Map(steps.map(step => [step.stepName, step]));

  // Optional steps only take a column when reported or expected, so other sessions keep five.
  const driversExpected = Boolean(driverPin && (driverPin.driverSetVersion != null || driverPin.driverSkipReason));
  const firmwareExpected = Boolean(driverPin?.firmwareVersion);
  const shownSteps = PIPELINE_STEPS.filter(definition =>
    !definition.optional
    || reportedSteps.has(definition.name)
    || (definition.name === PREPARE_SETUP && Boolean(setupProfile))
    || (definition.name === INSTALL_DRIVERS && driversExpected)
    || (definition.name === UPDATE_FIRMWARE && firmwareExpected));

  const resolved: ResolvedStep[] = shownSteps.map(definition => {
    const reported = reportedSteps.get(definition.name);
    const raw = (reported?.status ?? 'Pending') as StepStatus;
    // Only an older boot image skips the step while running the ones after it; a session that
    // ended earlier simply never got there.
    const position = PIPELINE_STEPS.findIndex(step => step.name === definition.name);
    const laterStepReported = PIPELINE_STEPS.slice(position + 1).some(step => reportedSteps.has(step.name));
    const status: StepStatus =
      raw === 'Completed' && (reported?.warningCount ?? 0) > 0 ? 'Warning'
      : !reported && definition.optional && terminal && laterStepReported ? 'NotRun'
      : raw;

    return {
      name: definition.name,
      label: definition.label,
      shortLabel: PIPELINE_STEP_SHORT_LABELS[definition.name] ?? definition.label,
      status,
      percent: status === 'Completed' || status === 'Warning' ? 100 : reported?.stepProgressPercent,
      startedAt: reported?.startedAt,
      completedAt: reported?.completedAt,
      errorDetail: reported?.errorDetail,
      durationMs: reported ? elapsedMs(reported, now) : null,
      itemCounts: reported?.itemCounts ?? null,
      itemsTruncated: reported?.itemsTruncated ?? null,
      statusNote: reported?.statusNote ?? null,
    };
  });

  const failed = resolved.find(step => step.status === 'Failed');
  const running = resolved.find(step => step.status === 'InProgress');
  // The card below the rail carries whichever step needs attention. When neither exists the run is
  // finished or not started, and an empty progress bar there would be noise.
  const focus = failed ?? running;
  const position = resolved.findIndex(step => step.name === (focus?.name ?? currentStep)) + 1;

  const summary = failed
    ? `Failed on ${failed.label}${failed.durationMs != null ? ` after ${formatDuration(failed.durationMs)}` : ''}`
    : running
      ? `Step ${position} of ${resolved.length}, started ${running.startedAt ? formatTimestamp(running.startedAt) : 'recently'}`
      : overallPercent >= 100
        ? (resolved.some(step => step.status === 'Warning') ? 'Completed with warnings' : 'All steps completed')
        : 'Waiting for the first progress report';
  const prepareSetup = resolved.find(step => step.name === PREPARE_SETUP);
  const installDrivers = resolved.find(step => step.name === INSTALL_DRIVERS);
  const updateFirmware = resolved.find(step => step.name === UPDATE_FIRMWARE);
  const details: DetailItem[] = [
    ...(osImageName ? [{ label: 'OS image', value: osImageName, notes: [] }] : []),
    ...(installDrivers ? [driverSetDetail(driverPin)] : []),
    ...(prepareSetup ? [{ label: 'Setup profile', value: setupProfile ? `${setupProfile.name}, version ${String(setupProfile.version)}` : 'No setup profile', notes: [] }] : []),
    ...(updateFirmware && driverPin?.firmwareVersion
      ? [{ label: 'BIOS', value: driverPin.firmwareInstalledVersion ? `${driverPin.firmwareInstalledVersion} to ${driverPin.firmwareVersion}` : driverPin.firmwareVersion, notes: [] }]
      : []),
  ];

  return (
    <div className="px-6 py-4">
      <div className="mb-5 flex flex-wrap items-center justify-between gap-4">
        <div>
          <h3 className="text-sm font-semibold text-foreground">Deployment timeline</h3>
          <p className={cn('text-sm', failed ? 'text-destructive' : 'text-muted-foreground')}>{summary}</p>
        </div>
        <div className="flex min-w-48 items-center gap-2">
          <div
            className="h-1.5 flex-1 overflow-hidden rounded-full bg-muted"
            role="progressbar"
            aria-label="Overall deployment progress"
            aria-valuemin={0}
            aria-valuemax={100}
            aria-valuenow={overallPercent}
          >
            <div
              className={cn('h-full rounded-full transition-all', failed ? 'bg-destructive' : 'bg-primary')}
              style={{ width: `${overallPercent}%` }}
            />
          </div>
          <span className="text-xs font-semibold text-foreground">{overallPercent}%</span>
        </div>
      </div>

      <ol className="grid" style={{ gridTemplateColumns: `repeat(${String(resolved.length)}, minmax(0, 1fr))` }}>
        {resolved.map((step, index) => (
          <li key={step.name} className="relative pt-7 text-center">
            {/* Two half-width connectors rather than one full-width bar, so the first and last
                knobs do not sprout a rail that leads nowhere. */}
            {index > 0 && (
              <span
                aria-hidden="true"
                className={cn(
                  'absolute left-0 top-[10px] h-0.5 w-1/2',
                  step.status === 'Failed' ? 'bg-destructive/60'
                  : step.status === 'Warning' ? 'bg-amber-400/50'
                  : step.status === 'Completed' || step.status === 'InProgress'
                    ? 'bg-emerald-600/50 dark:bg-emerald-400/50'
                    : 'bg-border',
                )}
              />
            )}
            {index < resolved.length - 1 && (
              <span
                aria-hidden="true"
                className={cn(
                  'absolute left-1/2 top-[10px] h-0.5 w-1/2',
                  step.status === 'Warning' ? 'bg-amber-400/50'
                  : step.status === 'Completed' ? 'bg-emerald-600/50 dark:bg-emerald-400/50' : 'bg-border',
                )}
              />
            )}
            <StepKnob status={step.status} />
            <p
              className={cn(
                'px-1 text-[13px]',
                step.status === 'Pending' || step.status === 'NotRun' ? 'text-muted-foreground' : 'font-medium text-foreground',
              )}
            >
              {step.shortLabel}
            </p>
            {step.status === 'NotRun' ? (
              <Tooltip content={NOT_RUN_TOOLTIP}>
                <span tabIndex={0} className="mt-0.5 text-[11px] text-muted-foreground">Not run</span>
              </Tooltip>
            ) : (
              <p className="mt-0.5 text-[11px] tabular-nums text-muted-foreground">
                {step.durationMs != null ? formatDuration(step.durationMs) : '\u00a0'}
              </p>
            )}
          </li>
        ))}
      </ol>

      {/* A step gets a card once it has run; until then the focus card covers the running step. */}
      {installDrivers && FINISHED.has(installDrivers.status) && <InstallDriversCard step={installDrivers} sessionId={sessionId} />}
      {prepareSetup && FINISHED.has(prepareSetup.status) && <PrepareSetupCard step={prepareSetup} sessionId={sessionId} />}
      {updateFirmware && FINISHED.has(updateFirmware.status) && Boolean(updateFirmware.statusNote) && <UpdateFirmwareCard step={updateFirmware} />}

      {/* A failed Prepare setup already explains itself in its own card. */}
      {focus && !(failed && failed.name === PREPARE_SETUP) && (
        <div
          className={cn(
            'mt-5 flex flex-wrap items-center justify-between gap-4 rounded-md border p-4',
            failed ? 'border-destructive/50 bg-destructive/10' : 'border-border bg-muted/30',
          )}
        >
          <div className="min-w-0">
            <p className={cn('text-sm font-medium', failed && 'text-destructive')}>
              {failed ? `${failed.label} failed` : focus.label}
            </p>
            {!failed && focus.statusNote && <p className="mt-1 text-sm text-foreground">{focus.statusNote}</p>}
            {focus.errorDetail && (
              <p className="mt-1 select-text text-sm text-foreground">{focus.errorDetail}</p>
            )}
            {focus.startedAt && (
              <p className="mt-1 text-xs text-muted-foreground">
                Started {formatTimestamp(focus.startedAt)}
                {focus.completedAt && `, ${failed ? 'failed' : 'finished'} ${formatTimestamp(focus.completedAt)}`}
                {focus.durationMs != null && `, ${formatDuration(focus.durationMs)}`}
              </p>
            )}
          </div>
          {!failed && focus.percent != null && (
            <div className="flex min-w-60 items-center gap-2">
              <div
                className="h-1.5 flex-1 overflow-hidden rounded-full bg-muted"
                role="progressbar"
                aria-label={`${focus.label} progress`}
                aria-valuemin={0}
                aria-valuemax={100}
                aria-valuenow={focus.percent}
              >
                <div className="h-full rounded-full bg-primary transition-all" style={{ width: `${focus.percent}%` }} />
              </div>
              <span className="text-xs font-semibold tabular-nums text-foreground">{focus.percent}%</span>
            </div>
          )}
        </div>
      )}

      <DeploymentDetails items={details} />
    </div>
  );
}