import { useState, useEffect } from 'react';
import { Trash2, Pencil, Plus, ImageOff } from 'lucide-react';
import { useAuth } from '../context/authContext.tsx';
import { useToast } from '../context/toastContext.tsx';
import { apiFetch, apiFetchWithRetry, extractErrorDetail } from '../lib/apiClient.ts';
import { useSort, sortRows } from '../lib/tableSort.ts';
import { architectureLabel, countByArchitecture, type ImageArchitecture } from '../lib/wimMetadata.ts';
import { releaseLabel, fetchWindowsReleases, type WindowsRelease } from '../lib/drivers.ts';
import { Button } from '../components/ui/button.tsx';
import { TableSkeletonRows } from '../components/ui/skeleton.tsx';
import { Badge } from '../components/ui/badge.tsx';
import { EmptyState } from '../components/ui/empty-state.tsx';
import { CopyableId } from '../components/ui/copyable-id.tsx';
import { RelativeTime } from '../components/ui/relative-time.tsx';
import { Tooltip } from '../components/ui/tooltip.tsx';
import { Table, TableHeader, TableBody, TableRow, TableHead, TableCell } from '../components/ui/table.tsx';
import { SortableHead } from '../components/ui/sortable-head.tsx';
import { ChunkedUploadDialog } from '../components/ChunkedUploadDialog.tsx';
import { ImageEditorDialog } from '../components/ImageEditorDialog.tsx';
import { OsImageCatalogCards } from '../components/OsImageCatalogCards.tsx';

interface OsImage {
  imageId: string;
  name: string;
  version: string;
  description?: string;
  sizeBytes: number;
  sha256Hash: string;
  architecture?: ImageArchitecture;
  windowsRelease?: WindowsRelease | null;
  uploadedAt: string;
  isInUse: boolean;
}

type OsImageSortKey = 'name' | 'version' | 'architecture' | 'size' | 'sha256' | 'uploaded' | 'status';

const OS_IMAGE_SORT_ACCESSORS: Record<OsImageSortKey, (row: OsImage) => string | number> = {
  name:     row => row.name,
  version:  row => row.version,
  architecture: row => row.architecture ?? 'x64',
  size:     row => row.sizeBytes,
  sha256:   row => row.sha256Hash,
  uploaded: row => row.uploadedAt,
  status:   row => (row.isInUse ? 'In Use' : 'Available'),
};

function fmtSize(bytes: number): string {
  return `${(bytes / 1_073_741_824).toFixed(2)} GB`;
}

// Per specs/001-cloud-windows-imaging/plan.md, the OS image catalog is sized for up to 500
// entries, a much larger ceiling than the Boot/Recovery media's 5-entry rotation, so it's
// enforced as a hard reject (see OsImageRepository.MaxActiveEntries) rather than an auto-demote.
const MAX_OS_IMAGES = 500;

/** OS Images management page (T087, FR-036, FR-037). */
export default function OsImagesPage(): React.ReactElement {
  const { canManageCatalog } = useAuth();
  const { notify } = useToast();
  const [images, setImages]   = useState<OsImage[]>([]);
  const [loading, setLoading] = useState(true);
  const [checked, setChecked] = useState<Set<string>>(new Set());
  const [removing, setRemoving] = useState(false);
  const [uploadOpen, setUploadOpen] = useState(false);
  const [editingImage, setEditingImage] = useState<OsImage | null>(null);
  const [sort, toggleSort] = useSort<OsImageSortKey>({ key: 'uploaded', dir: 'desc' });

  const loadImages = async () => {
    setLoading(true);
    try {
      const res = await apiFetchWithRetry('/api/images', { credentials: 'include' });
      if (res.ok) setImages(await res.json() as OsImage[]);
      else {
        // Falling back to an empty list without saying anything (as this did) renders a failed
        // catalog read as "no images uploaded yet", so a 403 from a half-finished deployment
        // looked like an empty but healthy portal.
        setImages([]);
        notify({
          status: 'error',
          title: 'Failed to load OS images.',
          description: await extractErrorDetail(res, `The server responded with status ${String(res.status)}.`),
        });
      }
    } catch {
      setImages([]);
      notify({ status: 'error', title: 'Network error.', description: 'Could not reach the server.' });
    }
    finally { setLoading(false); }
  };

  useEffect(() => { void loadImages(); }, []);

  // Only catalog managers set an image's Windows release, so only they are told the list is incomplete.
  useEffect(() => {
    if (!canManageCatalog) return;
    let cancelled = false;
    fetchWindowsReleases()
      .then(list => {
        if (!cancelled && list.problem) notify({ status: 'warning', title: 'Newer Windows releases may be missing', description: list.problem });
      })
      // A list that cannot be read at all is reported by the release field when it is used.
      .catch(() => undefined);
    return () => { cancelled = true; };
  }, [canManageCatalog, notify]);

  // Only images that are not in use can be removed / selected for removal.
  const removable = images.filter(img => !img.isInUse);
  const allSelected  = removable.length > 0 && removable.every(img => checked.has(img.imageId));
  const someSelected = removable.some(img => checked.has(img.imageId));
  const sortedImages = sortRows(images, sort, OS_IMAGE_SORT_ACCESSORS);

  const toggleRow   = (id: string) => setChecked(prev => { const n = new Set(prev); if (n.has(id)) { n.delete(id); } else { n.add(id); } return n; });
  const selectAll   = () => setChecked(new Set(removable.map(img => img.imageId)));
  const deselectAll = () => setChecked(new Set());

  const handleDelete = async (imageId: string) => {
    if (!confirm('Remove this OS image from the catalog? This cannot be undone.')) return;
    const res = await apiFetch(`/api/images/${imageId}`, { method: 'DELETE', credentials: 'include' });
    if (res.status === 409) { alert('Image is in use by an active session.'); return; }
    if (res.ok) { setChecked(prev => { const n = new Set(prev); n.delete(imageId); return n; }); void loadImages(); }
  };

  const handleRemoveSelected = async () => {
    const ids = [...checked];
    if (ids.length === 0) return;
    if (!confirm(`Remove ${ids.length} image${ids.length !== 1 ? 's' : ''} from the catalog? This cannot be undone.`)) return;
    setRemoving(true);
    try {
      await Promise.all(ids.map(id => apiFetch(`/api/images/${id}`, { method: 'DELETE', credentials: 'include' })));
    } finally {
      setRemoving(false);
      setChecked(new Set());
      void loadImages();
    }
  };

  const columnCount = canManageCatalog ? 10 : 9;
  const selectedCount = checked.size;
  const atCapacity = images.length >= MAX_OS_IMAGES;
  const activeCounts = countByArchitecture(images);

  return (
    <>
    <div className="space-y-4">
      <div className="flex items-center justify-between gap-3">
        <p className="text-sm text-muted-foreground">
          Windows images deployed to devices during imaging.
        </p>
        {canManageCatalog && (
          <Button onClick={() => setUploadOpen(true)} disabled={atCapacity} title={atCapacity ? 'Catalog is at capacity' : undefined}>
            <Plus /> Upload Image
          </Button>
        )}
      </div>

      <OsImageCatalogCards counts={activeCounts} total={images.length} max={MAX_OS_IMAGES} />

      {canManageCatalog && atCapacity && (
        <p className="rounded-md border border-amber-500/40 bg-amber-500/10 px-3 py-2 text-sm text-amber-700 dark:text-amber-400">
          The OS image catalog is at capacity ({MAX_OS_IMAGES} images). Remove an unused image before uploading another.
        </p>
      )}

      {canManageCatalog && selectedCount > 0 && (
        <div className="flex items-center justify-between rounded-lg border border-primary/30 bg-primary/10 px-4 py-3 text-sm">
          <span className="font-medium">{selectedCount} image{selectedCount !== 1 ? 's' : ''} selected</span>
          <Button
            variant="destructive"
            onClick={() => void handleRemoveSelected()}
            disabled={removing}
          >
            <Trash2 /> {removing ? 'Removing…' : 'Remove Selected'}
          </Button>
        </div>
      )}

      <div className="rounded-md border border-border overflow-hidden">
        <Table className="table-fixed">
          <TableHeader>
            <TableRow className="hover:bg-transparent">
              {canManageCatalog && (
                <TableHead className="w-10">
                  <input
                    type="checkbox"
                    role="checkbox"
                    aria-label={allSelected ? 'Deselect all images' : 'Select all images'}
                    checked={allSelected}
                    ref={el => { if (el) el.indeterminate = someSelected && !allSelected; }}
                    onChange={() => (allSelected ? deselectAll() : selectAll())}
                    disabled={removable.length === 0}
                    className="h-4 w-4 rounded border-input align-middle accent-primary disabled:opacity-40"
                  />
                </TableHead>
              )}
              <SortableHead label="Name" sortKey="name" sort={sort} onSort={toggleSort} className="w-[21%]" />
              <SortableHead label="Version" sortKey="version" sort={sort} onSort={toggleSort} className="w-[10%]" />
              <SortableHead label="Architecture" sortKey="architecture" sort={sort} onSort={toggleSort} className="w-[10%]" />
              <TableHead className="w-[13%]">Windows release</TableHead>
              <SortableHead label="Size" sortKey="size" sort={sort} onSort={toggleSort} className="w-[9%]" />
              <SortableHead label="SHA-256" sortKey="sha256" sort={sort} onSort={toggleSort} className="w-[11%]" />
              <SortableHead label="Uploaded" sortKey="uploaded" sort={sort} onSort={toggleSort} className="w-[12%]" />
              <SortableHead label="Status" sortKey="status" sort={sort} onSort={toggleSort} className="w-[10%]" />
              <TableHead className="w-[90px]">Actions</TableHead>
            </TableRow>
          </TableHeader>
          <TableBody>
            {loading ? (
              <TableSkeletonRows columns={columnCount} />
            ) : images.length === 0 ? (
              <TableRow className="hover:bg-transparent">
                <TableCell colSpan={columnCount} className="p-0">
                  <EmptyState
                    icon={ImageOff}
                    title="No images found in the catalog"
                    description="Upload an OS image to make it available for imaging."
                    action={canManageCatalog && !atCapacity ? (
                      <Button onClick={() => setUploadOpen(true)}>
                        <Plus /> Upload Image
                      </Button>
                    ) : undefined}
                  />
                </TableCell>
              </TableRow>
            ) : sortedImages.map(img => (
              <TableRow
                key={img.imageId}
                data-state={checked.has(img.imageId) ? 'selected' : undefined}
              >
                {canManageCatalog && (
                  <TableCell className="w-10">
                    <input
                      type="checkbox"
                      role="checkbox"
                      aria-label={`Select ${img.name}`}
                      checked={checked.has(img.imageId)}
                      onChange={() => toggleRow(img.imageId)}
                      disabled={img.isInUse}
                      title={img.isInUse ? 'Image is in use by an active session' : undefined}
                      className="h-4 w-4 rounded border-input align-middle accent-primary disabled:opacity-40"
                    />
                  </TableCell>
                )}
                <TableCell className="max-w-0 truncate" title={img.name}>{img.name}</TableCell>
                <TableCell className="truncate">{img.version}</TableCell>
                <TableCell>
                  <Badge variant="outline">{architectureLabel(img.architecture)}</Badge>
                </TableCell>
                <TableCell className="truncate" title={img.windowsRelease ? releaseLabel(img.windowsRelease) : undefined}>
                  {img.windowsRelease ? releaseLabel(img.windowsRelease) : <span className="text-muted-foreground">Not set</span>}
                </TableCell>
                <TableCell className="truncate">{fmtSize(img.sizeBytes)}</TableCell>
                <TableCell className="truncate">
                  <CopyableId
                    value={img.sha256Hash}
                    display={`${img.sha256Hash.slice(0, 12)}\u2026`}
                    label="SHA-256 digest"
                    className="font-mono text-xs text-muted-foreground"
                  />
                </TableCell>
                <TableCell className="truncate text-xs text-muted-foreground">
                  <RelativeTime value={img.uploadedAt} />
                </TableCell>
                <TableCell>
                  {img.isInUse ? (
                    <Badge variant="info" dot>In Use</Badge>
                  ) : (
                    <Badge variant="success" dot>Available</Badge>
                  )}
                </TableCell>
                <TableCell>
                  <div className="flex items-center gap-1">
                    {canManageCatalog ? (
                      <>
                        <Tooltip content="Edit image details">
                          <Button
                            variant="ghost"
                            size="icon"
                            aria-label={`Edit ${img.name}`}
                            className="text-muted-foreground hover:text-primary"
                            onClick={() => setEditingImage(img)}
                          >
                          <Pencil />
                          </Button>
                        </Tooltip>
                        {!img.isInUse && (
                          <Tooltip content="Remove this image">
                            <Button
                              variant="ghost"
                              size="icon"
                              aria-label={`Remove ${img.name}`}
                              className="text-muted-foreground hover:bg-destructive/10 hover:text-destructive"
                              onClick={() => void handleDelete(img.imageId)}
                            >
                                <Trash2 />
                            </Button>
                          </Tooltip>
                        )}
                      </>
                    ) : (
                      <span className="text-xs text-muted-foreground">-</span>
                    )}
                  </div>
                </TableCell>
              </TableRow>
            ))}
          </TableBody>
        </Table>
      </div>
    </div>

      <ChunkedUploadDialog
        open={uploadOpen}
        onClose={() => setUploadOpen(false)}
        onUploaded={() => { setUploadOpen(false); void loadImages(); }}
        existingVersions={images.map(img => img.version)}
        atCapacity={atCapacity}
      />

      <ImageEditorDialog
        image={editingImage}
        onClose={() => setEditingImage(null)}
        onSaved={() => void loadImages()}
        existingVersions={images.filter(img => img.imageId !== editingImage?.imageId).map(img => img.version)}
      />
    </>
  );
}
