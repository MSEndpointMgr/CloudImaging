import { useEffect, useState } from 'react';
import { RefreshCw, ExternalLink } from 'lucide-react';
import { Card, CardContent, CardHeader, CardTitle, CardDescription } from './ui/card.tsx';
import { Switch } from './ui/switch.tsx';
import { Button, type ButtonStatus } from './ui/button.tsx';
import { Skeleton } from './ui/skeleton.tsx';
import { UndoChangeButton } from './ui/unsaved-change.tsx';
import { unsavedRail } from '../lib/unsavedChanges.ts';
import { cn } from '../lib/utils.ts';
import { useToast, type ToastOptions } from '../context/toastContext.tsx';
import { fetchUpdateStatus, triggerUpdateCheck, displayVersion, type UpdateStatus, type UpdateCheckStatus } from '../lib/updateCheck.ts';

/** Plain-language outcome for each status without a comparison, so a notification never shows a bare code. */
const NO_COMPARISON: Record<Exclude<UpdateCheckStatus, 'ok'>, ToastOptions> = {
  disabled: { status: 'info', title: 'Version checking is turned off', description: 'Turn on Check GitHub for new releases, then save.' },
  unreachable: { status: 'error', title: 'Could not reach github.com', description: 'This is expected if outbound internet access is restricted.' },
  'rate-limited': { status: 'error', title: 'GitHub declined the request', description: 'The portal tries again automatically later.' },
  unknown: { status: 'info', title: 'No published release found', description: 'There is nothing to compare this deployment against yet.' },
};

/** The notification that reports the outcome of a manual check. */
function checkOutcome(result: UpdateStatus | null): ToastOptions {
  if (!result) return { status: 'error', title: 'Could not check for a newer release', description: 'The request failed. Try again in a moment.' };
  if (result.status !== 'ok') return NO_COMPARISON[result.status];
  if (result.updateAvailable) {
    return { status: 'info', title: `Cloud Imaging ${displayVersion(result.latest)} is available`, description: `This deployment runs ${displayVersion(result.current)}.` };
  }
  return { status: 'success', title: 'This deployment is up to date', description: result.latest ? `The latest release is ${displayVersion(result.latest)}.` : undefined };
}

interface Props {
  enabled: boolean;
  /** The saved value, to mark and undo a change. */
  savedEnabled?: boolean;
  onChange: (enabled: boolean) => void;
  disabled?: boolean;
}

/**
 * One metadata value, with a placeholder of the same height while it loads.
 *
 * `Skeleton` is a div, so it replaces the paragraph rather than sitting inside it. The widths are
 * per value: a single shared width would make three unrelated fields look like one repeated bar.
 */
function MetadataValue({
  loading,
  width,
  children,
}: {
  loading: boolean;
  width: string;
  children: React.ReactNode;
}): React.ReactElement {
  if (loading) return <Skeleton className={cn('mt-1 h-4', width)} />;
  return <p className="mt-0.5 font-mono text-sm">{children}</p>;
}

/**
 * Version panel and opt-in toggle for the Configuration page.
 *
 * The toggle reflects unsaved state from the parent form, but the status shown is whatever the
 * backend last resolved, so it only changes after the setting is saved and re-checked. A manual
 * check reports its outcome as a notification, so the card carries no status text of its own.
 */
export function UpdateCheckPanel({ enabled, savedEnabled, onChange, disabled = false }: Props): React.ReactElement {
  const changed = savedEnabled !== undefined && savedEnabled !== enabled;
  const { notify } = useToast();
  const [status, setStatus] = useState<UpdateStatus | null>(null);
  const [loading, setLoading] = useState(true);
  const [checkStatus, setCheckStatus] = useState<ButtonStatus>('idle');

  const refresh = async () => {
    setLoading(true);
    setStatus(await fetchUpdateStatus());
    setLoading(false);
  };

  useEffect(() => { void refresh(); }, []);

  const checkNow = async () => {
    setCheckStatus('loading');
    const result = await triggerUpdateCheck();
    if (result) setStatus(result);
    const outcome = checkOutcome(result);
    notify(outcome);
    setCheckStatus(outcome.status === 'error' ? 'error' : 'success');
    setTimeout(() => setCheckStatus('idle'), 2000);
  };

  return (
    <Card>
      <CardHeader>
        <div className="flex items-center justify-between gap-4">
          <div className="flex items-center gap-2">
            <RefreshCw className="h-5 w-5 text-primary" aria-hidden="true" />
            <CardTitle>Version</CardTitle>
          </div>
          <Button
            type="button"
            variant="outline"
            status={checkStatus}
            onClick={() => void checkNow()}
            disabled={disabled || loading || status?.status === 'disabled'}
            title={status?.status === 'disabled' ? 'Enable version checking below to check now' : 'Check GitHub now'}
          >
            <RefreshCw aria-hidden="true" />
            Check now
          </Button>
        </div>
        <CardDescription>
          Shows the Cloud Imaging release this deployment is running, and optionally checks
          whether a newer one has been published.
        </CardDescription>
      </CardHeader>
      <CardContent className="space-y-4">
        <div className={cn('flex items-center justify-between gap-4 rounded-md border border-border bg-muted/30 p-4', unsavedRail(changed))}>
          <div>
            <p className="text-sm font-medium">Check GitHub for new releases</p>
            <p className="mt-0.5 text-sm text-muted-foreground">
              When enabled, the portal periodically contacts github.com to read the latest published release number.
            </p>
          </div>
          <div className="flex shrink-0 items-center gap-2">
            {changed && <UndoChangeButton label="Check GitHub for new releases" onUndo={() => onChange(!enabled)} />}
            <Switch
              checked={enabled}
              onCheckedChange={onChange}
              disabled={disabled}
              label="Check GitHub for new releases"
            />
          </div>
        </div>

        <div className="grid grid-cols-1 gap-4 rounded-md border border-border bg-muted/30 p-4 sm:grid-cols-3">
          <div>
            <p className="text-xs text-muted-foreground">Environment type</p>
            <MetadataValue loading={loading} width="w-28">
              {status?.environmentLabel ?? 'Unknown'}
            </MetadataValue>
          </div>
          <div>
            <p className="text-xs text-muted-foreground">Current version</p>
            <MetadataValue loading={loading} width="w-16">
              {status?.current ? displayVersion(status.current) : 'Unknown'}
            </MetadataValue>
          </div>
          <div>
            <p className="text-xs text-muted-foreground">Latest available</p>
            <MetadataValue loading={loading} width="w-20">
              {status?.latest ? displayVersion(status.latest) : 'Not available'}
            </MetadataValue>
          </div>
        </div>

        {!loading && status?.updateAvailable && status.releaseUrl && (
          <a
            href={status.releaseUrl}
            target="_blank"
            rel="noopener noreferrer"
            className="inline-flex items-center gap-2 text-sm text-primary hover:underline"
          >
            View the release notes
            <ExternalLink className="h-4 w-4" aria-hidden="true" />
          </a>
        )}
      </CardContent>
    </Card>
  );
}
