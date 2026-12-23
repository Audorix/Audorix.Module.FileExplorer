import { useCallback, useEffect, useMemo, useRef, useState, type DragEvent, type MouseEvent as ReactMouseEvent, type ReactNode } from 'react';

export type FileExplorerItem = { id: string; name: string; kind: 'file' | 'folder'; contentType: string | null; length: number | null; modifiedUtc: string | null; folderId: string | null; canRead: boolean; canMove: boolean; canRename: boolean; canDelete: boolean; canUpload: boolean; canPreview: boolean; canCopy: boolean };
type FileItem = FileExplorerItem;
export type FileExplorerPage = { providerId: string; folderId: string; folderName: string; page: number; pageSize: number; total: number; canUpload: boolean; canMove: boolean; canCreateFolder: boolean; items: FileExplorerItem[] };
type FolderPage = FileExplorerPage;
type FileSource = { id: string; name: string; rootFolderId: string; isConnector?: boolean };
type Breadcrumb = { id: string; name: string };
export type FileExplorerHostAction = {
  id: string;
  label: string;
  placement: 'toolbar' | 'item' | 'context-menu';
  /** Stable server command ID. Its registered server handler runs before the client callback. */
  commandId?: string;
  arguments?: unknown;
  /** Informational UI metadata; the server handler's registered permission is authoritative. */
  requiredPermissionKey: string;
  isAvailable?: (item: FileExplorerItem | null, page: FileExplorerPage | null) => boolean;
  invoke: (context: { tenantId: string; csrfToken: string; providerId: string; folderId: string; item: FileItem | null; result?: { refreshExplorer: boolean; message: string | null } }) => Promise<void> | void;
};
export type FileExplorerColumn = { id: string; label: string; render: (item: FileExplorerItem) => ReactNode };
export type FileExplorerPreviewHandler = {
  id: string;
  label: string;
  supports: (item: FileExplorerItem) => boolean;
  render: (context: { item: FileExplorerItem; fetchContent: () => Promise<Blob>; close: () => void }) => ReactNode;
};
type Props = { tenantId: string; csrfToken: string; language: 'en' | 'es' | 'ro'; actions?: FileExplorerHostAction[]; columns?: FileExplorerColumn[]; previewHandlers?: FileExplorerPreviewHandler[] };
type Labels = { title: string; subtitle: string; refresh: string; upload: string; search: string; name: string; type: string; size: string; modified: string; empty: string; loading: string; error: string; denied: string; previous: string; next: string; page: (page: number, pages: number) => string; download: string; preview?: string; closePreview?: string; uploading?: (percent: number) => string; createFolder?: string; newFolder?: string; moveFolderError?: string; deleteFolderConfirm?: string; uploadPartial?: (count: number) => string; rename: string; delete: string; copy: string; copyPrompt: string; copyError: string; uploadError: string; uploadSuccess: string; moveError: string; renamePrompt: string; deleteConfirm: string; dropHint: string; files: string; moreActions: string };

const textPreviewTypes = new Set(['text/plain', 'text/csv', 'application/csv', 'application/json', 'text/json', 'application/xml', 'text/xml', 'text/markdown', 'text/x-markdown', 'text/yaml', 'application/yaml', 'application/vnd.openxmlformats-officedocument.wordprocessingml.document', 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet', 'application/vnd.openxmlformats-officedocument.presentationml.presentation']);
const getMediaType = (contentType: string | null) => (contentType ?? '').split(';', 2)[0].trim().toLowerCase();
const isTextPreview = (contentType: string | null) => textPreviewTypes.has(getMediaType(contentType));
const officeWordType = 'application/vnd.openxmlformats-officedocument.wordprocessingml.document';
const officeSheetType = 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet';
const officeSlideType = 'application/vnd.openxmlformats-officedocument.presentationml.presentation';
const isOfficePreview = (contentType: string | null) => [officeWordType, officeSheetType, officeSlideType].includes(getMediaType(contentType));

function renderOfficePreview(contentType: string | null, text: string): ReactNode {
  const mediaType = getMediaType(contentType);
  if (mediaType === officeWordType) {
    return <article className="office-word-preview">{text.split(/\r?\n/).filter(line => line.trim()).map((line, index) => <p key={index}>{line}</p>)}</article>;
  }
  if (mediaType === officeSlideType) {
    const slides: { title: string; lines: string[] }[] = [];
    for (const line of text.split(/\r?\n/)) {
      const match = /^Slide\s+(\d+)$/i.exec(line.trim());
      if (match) slides.push({ title: 'Slide ' + match[1], lines: [] });
      else if (line.trim() && slides.length) slides[slides.length - 1].lines.push(line.trim());
    }
    return <div className="office-slide-preview">{slides.map((slide, index) => <article className="office-slide-card" key={index}><header>{slide.title}</header><div>{slide.lines.map((line, lineIndex) => <p key={lineIndex}>{line}</p>)}</div></article>)}</div>;
  }
  const sheets: { title: string; rows: Map<number, Map<number, string>> }[] = [];
  for (const line of text.split(/\r?\n/)) {
    const sheetMatch = /^Sheet\s+(\d+)$/i.exec(line.trim());
    if (sheetMatch) { sheets.push({ title: 'Sheet ' + sheetMatch[1], rows: new Map() }); continue; }
    if (!line.trim() || !sheets.length) continue;
    for (const cell of line.split('\t')) {
      const match = /^([A-Z]+)(\d+):\s*(.*)$/i.exec(cell.trim());
      if (!match) continue;
      let column = 0;
      for (const char of match[1].toUpperCase()) column = column * 26 + char.charCodeAt(0) - 64;
      const row = Number(match[2]);
      if (row > 200 || column > 40) continue;
      const sheet = sheets[sheets.length - 1];
      if (!sheet.rows.has(row)) sheet.rows.set(row, new Map());
      sheet.rows.get(row)!.set(column, match[3]);
    }
  }
  return <div className="office-workbook-preview">{sheets.map((sheet, sheetIndex) => {
    const rows = [...sheet.rows.entries()].sort((a, b) => a[0] - b[0]).slice(0, 200);
    const columnCount = Math.min(40, Math.max(0, ...rows.flatMap(([, cells]) => [...cells.keys()])));
    return <section className="office-sheet-preview" key={sheetIndex}><h3>{sheet.title}</h3><div className="office-sheet-scroll"><table><tbody>{rows.map(([rowNumber, cells]) => <tr key={rowNumber}><th>{rowNumber}</th>{Array.from({ length: columnCount }, (_, column) => <td key={column}>{cells.get(column + 1) ?? ''}</td>)}</tr>)}</tbody></table></div></section>;
  })}</div>;
}

const labels: Record<Props['language'], Labels> = {
  en: { title: 'Files', subtitle: 'Browse and manage files available to this tenant.', refresh: 'Refresh', upload: 'Upload files', createFolder: 'New folder', newFolder: 'Folder name', moveFolderError: 'The folder could not be moved.', deleteFolderConfirm: 'Delete this empty folder?', search: 'Search files and folders', name: 'Name', type: 'Type', size: 'Size', modified: 'Modified', empty: 'This folder is empty.', loading: 'Loading files…', error: 'The file operation could not be completed.', denied: 'You do not have permission to view this folder.', previous: 'Previous', next: 'Next', page: (page, pages) => `Page ${page} of ${pages}`, download: 'Download', preview: 'Preview', closePreview: 'Close preview', uploading: percent => 'Uploading ' + percent + '%', rename: 'Rename', delete: 'Delete', copy: 'Copy', copyPrompt: 'New name for the copy (leave blank to keep the current name)', copyError: 'The file could not be copied.', uploadError: 'The upload failed or you do not have permission for this folder.', uploadSuccess: 'Upload complete.', uploadPartial: count => count + ' file(s) uploaded before the failure.', moveError: 'The file could not be moved. Check permissions for both the source and destination.', renamePrompt: 'New file name', deleteConfirm: 'Delete this file?', dropHint: 'Drop files here to upload. Drag a listed file onto a folder to move it.', files: 'files', moreActions: 'More actions' },
  es: { title: 'Archivos', subtitle: 'Explora y administra los archivos disponibles para este tenant.', refresh: 'Actualizar', upload: 'Subir archivos', createFolder: 'Nueva carpeta', newFolder: 'Nombre de carpeta', moveFolderError: 'No se pudo mover la carpeta.', deleteFolderConfirm: 'Eliminar esta carpeta vacia?', search: 'Buscar archivos y carpetas', name: 'Nombre', type: 'Tipo', size: 'Tamano', modified: 'Modificado', empty: 'Esta carpeta esta vacia.', loading: 'Cargando archivos.', error: 'No se pudo completar la operacion.', denied: 'No tienes permiso para ver esta carpeta.', previous: 'Anterior', next: 'Siguiente', page: (page, pages) => 'Pagina ' + page + ' de ' + pages, download: 'Descargar', preview: 'Vista previa', closePreview: 'Cerrar vista previa', uploading: percent => 'Subiendo ' + percent + '%', rename: 'Renombrar', delete: 'Eliminar', copy: 'Copiar', copyPrompt: 'Nuevo nombre para la copia (deja vacio para conservar el nombre actual)', copyError: 'No se pudo copiar el archivo.', uploadError: 'No se pudo subir el archivo o no tienes permiso para esta carpeta.', uploadSuccess: 'Archivo subido.', uploadPartial: count => count + ' archivo(s) subido(s) antes del error.', moveError: 'No se pudo mover el archivo. Comprueba los permisos del origen y del destino.', renamePrompt: 'Nuevo nombre del archivo', deleteConfirm: 'Eliminar este archivo?', dropHint: 'Suelta archivos aqui para subirlos. Arrastra un archivo a una carpeta para moverlo.', files: 'archivos', moreActions: 'Mas acciones' },
  ro: { title: 'Fisiere', subtitle: 'Rasfoieste si gestioneaza fisierele disponibile pentru acest tenant.', refresh: 'Reimprospatare', upload: 'Incarca fisiere', createFolder: 'Dosar nou', newFolder: 'Numele dosarului', moveFolderError: 'Dosarul nu a putut fi mutat.', deleteFolderConfirm: 'Stergi acest dosar gol?', search: 'Cauta fisiere si dosare', name: 'Nume', type: 'Tip', size: 'Dimensiune', modified: 'Modificat', empty: 'Acest dosar este gol.', loading: 'Se incarca fisierele.', error: 'Operatia nu a putut fi finalizata.', denied: 'Nu ai permisiunea de a vedea acest dosar.', previous: 'Anterior', next: 'Urmator', page: (page, pages) => 'Pagina ' + page + ' din ' + pages, download: 'Descarca', preview: 'Previzualizare', closePreview: 'Inchide previzualizarea', uploading: percent => 'Se incarca ' + percent + '%', rename: 'Redenumeste', delete: 'Sterge', copy: 'Copiaza', copyPrompt: 'Numele copiei (lasa gol pentru a pastra numele actual)', copyError: 'Fisierul nu a putut fi copiat.', uploadError: 'Incarcarea a esuat sau nu ai permisiune pentru acest dosar.', uploadSuccess: 'Incarcare finalizata.', uploadPartial: count => count + ' fisier(e) incarcat(e) inainte de eroare.', moveError: 'Fisierul nu a putut fi mutat. Verifica permisiunile sursei si destinatiei.', renamePrompt: 'Noul nume al fisierului', deleteConfirm: 'Stergi acest fisier?', dropHint: 'Elibereaza fisiere aici pentru incarcare. Trage un fisier listat intr-un dosar pentru a-l muta.', files: 'fisiere', moreActions: 'Mai multe actiuni' }
};

function formatBytes(value: number | null, language: Props['language']) {
  if (value === null) return '—';
  return new Intl.NumberFormat(language, { style: 'unit', unit: value < 1_000_000 ? 'kilobyte' : 'megabyte', maximumFractionDigits: 1 })
    .format(value < 1_000_000 ? value / 1024 : value / 1_048_576);
}

export function FileExplorer({ tenantId, csrfToken, language, actions = [], columns = [], previewHandlers = [] }: Props) {
  const t = labels[language];
  const [page, setPage] = useState<FolderPage | null>(null);
  const [sources, setSources] = useState<FileSource[]>([]);
  const [providerId, setProviderId] = useState('');
  const [folderId, setFolderId] = useState('');
  const [breadcrumbs, setBreadcrumbs] = useState<Breadcrumb[]>([]);
  const [search, setSearch] = useState('');
  const [pageNumber, setPageNumber] = useState(1);
  const [loading, setLoading] = useState(true);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const [notice, setNotice] = useState('');
  const [uploadPercent, setUploadPercent] = useState<number | null>(null);
  const [preview, setPreview] = useState<{ url: string | null; text: string | null; name: string; contentType: string | null } | null>(null);
  const [customPreviewItem, setCustomPreviewItem] = useState<FileItem | null>(null);
  const [contextMenu, setContextMenu] = useState<{ x: number; y: number; item: FileItem } | null>(null);
  const fileInput = useRef<HTMLInputElement>(null);
  const requestHeaders = useMemo(() => ({ 'X-Tenant-Id': tenantId }), [tenantId]);
  const source = sources.find(item => item.id === providerId);
  const apiBase = source?.isConnector ? `/api/files/connectors/${encodeURIComponent(providerId)}` : '/api/files';
  const itemBase = (id: string) => `${apiBase}/items/${encodeURIComponent(id)}`;
  const visibleToolbarActions = actions.filter(action => action.placement === 'toolbar' && (action.isAvailable?.(null, page) ?? true));

  const load = useCallback(async (nextFolder = folderId, nextPage = pageNumber, sourceId = providerId) => {
    if (!sourceId) return;
    setLoading(true); setError('');
    try {
      const query = new URLSearchParams({ providerId: sourceId, page: String(nextPage), pageSize: '50' });
      if (nextFolder) query.set('folderId', nextFolder);
      if (search.trim()) query.set('search', search.trim());
      const response = await fetch(`/api/files?${query}`, { cache: 'no-store', headers: requestHeaders });
      if (!response.ok) throw new Error(response.status === 404 || response.status === 403 ? t.denied : t.error);
      const result = await response.json() as FolderPage;
      setPage(result); setFolderId(result.folderId);
      if (breadcrumbs.length === 0) setBreadcrumbs([{ id: result.folderId, name: t.files }]);
    } catch (reason) { setError(reason instanceof Error ? reason.message : t.error); }
    finally { setLoading(false); }
  }, [folderId, pageNumber, providerId, search, requestHeaders, breadcrumbs.length, t]);

  const invokeHostAction = async (action: FileExplorerHostAction, item: FileItem | null) => {
    setBusy(true); setError(''); setContextMenu(null);
    try {
      let result: { refreshExplorer: boolean; message: string | null } | undefined;
      if (action.commandId) {
        const response = await fetch(`/api/files/commands/${encodeURIComponent(action.commandId)}/invoke`, {
          method: 'POST',
          headers: { ...requestHeaders, 'Content-Type': 'application/json', 'X-CSRF-TOKEN': csrfToken },
          body: JSON.stringify({ providerId, folderId, itemId: item?.id ?? null, itemKind: item?.kind ?? null, arguments: action.arguments ?? null })
        });
        if (!response.ok) throw new Error(t.error);
        result = await response.json() as { refreshExplorer: boolean; message: string | null };
        if (result.message) setNotice(result.message);
        if (result.refreshExplorer) await load(folderId, pageNumber);
      }
      await action.invoke({ tenantId, csrfToken, providerId, folderId, item, result });
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : t.error);
    } finally { setBusy(false); }
  };

  useEffect(() => {
    const abort = new AbortController();
    setPage(null); setSources([]); setProviderId(''); setFolderId(''); setBreadcrumbs([]); setPageNumber(1); setError(''); setLoading(true);
    void fetch('/api/files/access', { signal: abort.signal, cache: 'no-store', headers: requestHeaders })
      .then(response => response.ok ? response.json() as Promise<{ canView: boolean; sources: FileSource[] }> : null)
      .then(result => {
        if (!result || result.sources.length === 0) { if (!abort.signal.aborted) { setError(t.denied); setLoading(false); } return; }
        const first = result.sources[0]; setSources(result.sources); setProviderId(first.id); setFolderId(first.rootFolderId); setBreadcrumbs([{ id: first.rootFolderId, name: t.files }]);
        return load(first.rootFolderId, 1, first.id);
      })
      .catch(reason => { if (!abort.signal.aborted) { setError(reason instanceof Error ? reason.message : t.error); setLoading(false); } });
    return () => abort.abort();
  }, [tenantId]);
  useEffect(() => { const timer = window.setTimeout(() => void load(folderId, pageNumber), 200); return () => window.clearTimeout(timer); }, [search, pageNumber]);

  const upload = async (files: FileList | File[], destination = folderId) => {
    if (!destination || !files.length) return;
    setBusy(true); setError(''); setNotice('');
    let uploadedCount = 0;
    try {
      const batch = Array.from(files);
      let completedBytes = 0;
      const totalBytes = batch.reduce((sum, file) => sum + file.size, 0);
      for (const file of batch) {
        const form = new FormData(); form.append('providerId', providerId); form.append('folderId', destination); form.append('file', file);
        await new Promise<void>((resolve, reject) => {
          const xhr = new XMLHttpRequest(); xhr.open('POST', `${apiBase}/upload`);
          xhr.setRequestHeader('X-Tenant-Id', tenantId); xhr.setRequestHeader('X-CSRF-TOKEN', csrfToken);
          xhr.upload.onprogress = event => { if (event.lengthComputable) setUploadPercent(Math.min(99, Math.round(100 * (completedBytes + event.loaded) / totalBytes))); };
          xhr.onload = () => xhr.status >= 200 && xhr.status < 300 ? resolve() : reject(new Error(t.uploadError));
          xhr.onerror = () => reject(new Error(t.uploadError)); xhr.onabort = () => reject(new Error(t.uploadError)); xhr.send(form);
        });
        completedBytes += file.size;
        uploadedCount++;
      }
      setUploadPercent(100);
      setNotice(t.uploadSuccess); await load(folderId, pageNumber);
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : t.uploadError);
      if (uploadedCount > 0) { setNotice(t.uploadPartial?.(uploadedCount) ?? `${uploadedCount} file(s) uploaded before the failure.`); await load(folderId, pageNumber); }
    }
    finally { setBusy(false); window.setTimeout(() => setUploadPercent(null), 900); }
  };

  const move = async (itemId: string, destinationFolderId: string) => {
    setBusy(true); setError('');
    try {
      const response = await fetch(`${itemBase(itemId)}/move`, { method: 'POST', headers: { ...requestHeaders, 'Content-Type': 'application/json', 'X-CSRF-TOKEN': csrfToken }, body: JSON.stringify({ destinationProviderId: providerId, destinationFolderId }) });
      if (!response.ok) throw new Error(t.moveError);
      await load(folderId, pageNumber);
    } catch (reason) { setError(reason instanceof Error ? reason.message : t.moveError); }
    finally { setBusy(false); }
  };

  const createFolder = async () => {
    const name = window.prompt(t.newFolder ?? 'Folder name')?.trim(); if (!name || !page) return;
    const response = await fetch(`${apiBase}/folders`, { method: 'POST', headers: { ...requestHeaders, 'Content-Type': 'application/json', 'X-CSRF-TOKEN': csrfToken }, body: JSON.stringify({ providerId, parentFolderId: page.folderId, name }) });
    if (!response.ok) setError(t.error); else await load(folderId, pageNumber);
  };

  const moveFolder = async (sourceFolderId: string, destinationFolderId: string) => {
    const response = await fetch(`${apiBase}/folders/${encodeURIComponent(sourceFolderId)}/move`, { method: 'POST', headers: { ...requestHeaders, 'Content-Type': 'application/json', 'X-CSRF-TOKEN': csrfToken }, body: JSON.stringify({ providerId, destinationProviderId: providerId, destinationFolderId }) });
    if (!response.ok) setError(t.moveFolderError ?? t.moveError); else await load(folderId, pageNumber);
  };

  const renameFolder = async (item: FileItem) => {
    const name = window.prompt(t.renamePrompt, item.name)?.trim(); if (!name || name === item.name) return;
    const response = await fetch(`${apiBase}/folders/${encodeURIComponent(item.id)}/name${source?.isConnector ? '' : `?providerId=${encodeURIComponent(providerId)}`}`, { method: 'PUT', headers: { ...requestHeaders, 'Content-Type': 'application/json', 'X-CSRF-TOKEN': csrfToken }, body: JSON.stringify({ name }) });
    if (!response.ok) setError(t.error); else await load(folderId, pageNumber);
  };

  const deleteFolder = async (item: FileItem) => {
    if (!window.confirm(t.deleteFolderConfirm ?? 'Delete this empty folder?')) return;
    const response = await fetch(`${apiBase}/folders/${encodeURIComponent(item.id)}${source?.isConnector ? '' : `?providerId=${encodeURIComponent(providerId)}`}`, { method: 'DELETE', headers: { ...requestHeaders, 'X-CSRF-TOKEN': csrfToken } });
    if (!response.ok) setError(t.error); else await load(folderId, pageNumber);
  };

  const download = async (item: FileItem) => {
    try {
      const response = await fetch(`${itemBase(item.id)}/content`, { cache: 'no-store', headers: requestHeaders });
      if (!response.ok) throw new Error(t.error);
      const href = URL.createObjectURL(await response.blob()); const anchor = document.createElement('a');
      anchor.href = href; anchor.download = item.name; anchor.click(); URL.revokeObjectURL(href);
    } catch (reason) { setError(reason instanceof Error ? reason.message : t.error); }
  };

  const openPreview = async (item: FileItem) => {
    try {
      const response = await fetch(`${itemBase(item.id)}/preview`, { cache: 'no-store', headers: requestHeaders });
      if (!response.ok) throw new Error(t.error);
      const blob = await response.blob();
      const textPreview = isTextPreview(item.contentType);
      setPreview({ url: textPreview ? null : URL.createObjectURL(blob), text: textPreview ? await blob.text() : null, name: item.name, contentType: item.contentType });
    } catch (reason) { setError(reason instanceof Error ? reason.message : t.error); }
  };

  const fetchItemContent = async (item: FileItem) => {
    const response = await fetch(`${itemBase(item.id)}/content`, { cache: 'no-store', headers: requestHeaders });
    if (!response.ok) throw new Error(t.error);
    return response.blob();
  };

  const rename = async (item: FileItem) => {
    const name = window.prompt(t.renamePrompt, item.name)?.trim(); if (!name || name === item.name) return;
    const response = await fetch(`${itemBase(item.id)}/name`, { method: 'PUT', headers: { ...requestHeaders, 'Content-Type': 'application/json', 'X-CSRF-TOKEN': csrfToken }, body: JSON.stringify({ name }) });
    if (!response.ok) setError(t.error); else await load(folderId, pageNumber);
  };

  const copy = async (item: FileItem) => {
    if (!page || source?.isConnector) return;
    const prompt = t.copyPrompt;
    const enteredName = window.prompt(prompt);
    if (enteredName === null) return;
    const response = await fetch(`${itemBase(item.id)}/copy`, { method: 'POST', headers: { ...requestHeaders, 'Content-Type': 'application/json', 'X-CSRF-TOKEN': csrfToken }, body: JSON.stringify({ destinationProviderId: providerId, destinationFolderId: page.folderId, newName: enteredName.trim() || null }) });
    if (!response.ok) { setError(t.copyError); return; }
    await load(folderId, pageNumber);
  };

  const remove = async (item: FileItem) => {
    if (!window.confirm(t.deleteConfirm)) return;
    const response = await fetch(itemBase(item.id), { method: 'DELETE', headers: { ...requestHeaders, 'X-CSRF-TOKEN': csrfToken } });
    if (!response.ok) setError(t.error); else await load(folderId, pageNumber);
  };

  const openFolder = (item: FileItem) => {
    setBreadcrumbs(current => [...current, { id: item.id, name: item.name }]); setFolderId(item.id); setPageNumber(1); void load(item.id, 1);
  };
  const openCrumb = (index: number) => {
    const crumb = breadcrumbs[index]; setBreadcrumbs(current => current.slice(0, index + 1)); setFolderId(crumb.id); setPageNumber(1); void load(crumb.id, 1);
  };
  const handleDrop = (event: DragEvent<HTMLElement>, destinationId: string, canUpload: boolean, canMove: boolean) => {
    event.preventDefault(); event.stopPropagation();
    const movedId = event.dataTransfer.getData('application/x-audorix-file');
    const movedFolderId = event.dataTransfer.getData('application/x-audorix-folder');
    if (movedId && canMove) void move(movedId, destinationId);
    else if (movedFolderId && canMove) void moveFolder(movedFolderId, destinationId);
    else if (event.dataTransfer.files.length > 0 && canUpload) void upload(event.dataTransfer.files, destinationId);
  };

  const contextActionsFor = (item: FileItem) => actions.filter(action => action.placement === 'context-menu' &&
    (action.isAvailable?.(item, page) ?? true));
  const openContextMenu = (event: ReactMouseEvent<HTMLElement>, item: FileItem) => {
    const availableActions = contextActionsFor(item);
    if (!availableActions.length) return;
    event.preventDefault();
    const x = Math.min(event.clientX, Math.max(8, window.innerWidth - 240));
    const y = Math.min(event.clientY, Math.max(8, window.innerHeight - availableActions.length * 42 - 20));
    setContextMenu({ x, y, item });
  };

  const pageCount = Math.max(1, Math.ceil((page?.total ?? 0) / (page?.pageSize ?? 50)));
  const activePreviewHandler = customPreviewItem ? previewHandlers.find(handler => handler.supports(customPreviewItem)) : undefined;
  return <section className="file-explorer">
    <div className="access-title"><div><div className="eyebrow">{t.title}</div><h2>{t.title}</h2><p>{t.subtitle}</p></div><div className="file-toolbar">
      {sources.length > 1 && <select aria-label={t.title} value={providerId} onChange={event => { const source = sources.find(item => item.id === event.target.value); if (!source) return; setProviderId(source.id); setFolderId(source.rootFolderId); setBreadcrumbs([{ id: source.rootFolderId, name: source.name }]); setPageNumber(1); void load(source.rootFolderId, 1, source.id); }}>{sources.map(source => <option key={source.id} value={source.id}>{source.name}</option>)}</select>}
      {page?.canUpload && <button className="primary-button" onClick={() => fileInput.current?.click()} disabled={busy || !csrfToken}>{t.upload}</button>}
      {page?.canCreateFolder && <button className="secondary-button" onClick={() => void createFolder()} disabled={busy || !csrfToken}>{t.createFolder ?? 'New folder'}</button>}
      <button className="secondary-button" onClick={() => void load(folderId, pageNumber)} disabled={loading}>{t.refresh}</button>
      {visibleToolbarActions.map(action => <button key={action.id} className="secondary-button" onClick={() => void invokeHostAction(action, null)} disabled={busy || (Boolean(action.commandId) && !csrfToken)}>{action.label}</button>)}
      <input ref={fileInput} type="file" multiple hidden onChange={event => { if (event.target.files) void upload(event.target.files); event.currentTarget.value = ''; }} />
    </div></div>
    {error && <div className="notice error" role="alert">{error}</div>}{notice && <div className="notice success" role="status">{notice}</div>}
    {uploadPercent !== null && <div className="file-upload-progress" role="status"><progress max="100" value={uploadPercent} /><span>{t.uploading?.(uploadPercent) ?? `Uploading… ${uploadPercent}%`}</span></div>}
    <div className="file-explorer-tools"><nav className="file-breadcrumbs" aria-label="Breadcrumb">{breadcrumbs.map((crumb, index) => <button key={`${crumb.id}-${index}`} className="text-button" disabled={index === breadcrumbs.length - 1} onClick={() => openCrumb(index)}>{crumb.name}</button>)}</nav>
      <input type="search" value={search} placeholder={t.search} aria-label={t.search} onChange={event => { setSearch(event.target.value); setPageNumber(1); }} />
    </div>
    <div className={`file-drop-zone ${page?.canUpload ? 'can-upload' : ''}`} onDragOver={event => { if (page?.canUpload) event.preventDefault(); }} onDrop={event => handleDrop(event, folderId, Boolean(page?.canUpload), Boolean(page?.canMove))}>
      <small>{t.dropHint}</small>
      <div className="file-table-wrap">{loading ? <div className="notice">{t.loading}</div> : page?.items.length ? <table className="file-table"><thead><tr><th>{t.name}</th><th>{t.type}</th><th>{t.size}</th><th>{t.modified}</th>{columns.map(column => <th key={column.id}>{column.label}</th>)}<th /></tr></thead><tbody>
        {page.items.map(item => <tr key={`${item.kind}-${item.id}`} className={item.kind === 'folder' ? 'file-folder-row' : ''}
          onContextMenu={event => openContextMenu(event, item)}
          draggable={item.canMove && page.canMove}
          onDragStart={event => { if (item.kind === 'file' && item.canMove) event.dataTransfer.setData('application/x-audorix-file', item.id); else if (item.kind === 'folder' && item.canMove) event.dataTransfer.setData('application/x-audorix-folder', item.id); }}
          onDragOver={event => { if (item.kind === 'folder' && item.canMove) event.preventDefault(); }}
          onDrop={event => { if (item.kind === 'folder') handleDrop(event, item.id, item.canUpload, item.canMove); }}>
          <td>{item.kind === 'folder' ? <button className="file-name-button" onClick={() => openFolder(item)}>📁 {item.name}</button> : <span>📄 {item.name}</span>}</td>
          <td>{item.kind === 'folder' ? 'Folder' : item.contentType ?? 'File'}</td><td>{formatBytes(item.length, language)}</td><td>{item.modifiedUtc ? new Date(item.modifiedUtc).toLocaleString(language) : '—'}</td>
          {columns.map(column => <td key={column.id}>{column.render(item)}</td>)}
          <td className="file-row-actions">
            {contextActionsFor(item).length > 0 && <button className="text-button file-more-actions" aria-label={t.moreActions} aria-haspopup="menu" onClick={event => openContextMenu(event, item)}>{'\u22ee'}</button>}
            {item.kind === 'file' && item.canPreview && <button className="text-button" onClick={() => void openPreview(item)}>{t.preview ?? 'Preview'}</button>}
            {item.kind === 'file' && item.canRead && previewHandlers.filter(handler => handler.supports(item)).map(handler => <button key={handler.id} className="text-button" onClick={() => setCustomPreviewItem(item)}>{handler.label}</button>)}
            {item.kind === 'file' && item.canRead && <button className="text-button" onClick={() => void download(item)}>{t.download}</button>}
            {item.kind === 'file' && item.canCopy && !source?.isConnector && <button className="text-button" onClick={() => void copy(item)}>{t.copy}</button>}
            {item.kind === 'file' && item.canRename && <button className="text-button" onClick={() => void rename(item)}>{t.rename}</button>}
            {item.kind === 'file' && item.canDelete && <button className="text-button danger" onClick={() => void remove(item)}>{t.delete}</button>}
            {item.kind === 'folder' && item.canRename && <button className="text-button" onClick={() => void renameFolder(item)}>{t.rename}</button>}
            {item.kind === 'folder' && item.canDelete && <button className="text-button danger" onClick={() => void deleteFolder(item)}>{t.delete}</button>}
            {item.kind === 'file' && <>
            {actions.filter(action => action.placement === 'item' && (action.isAvailable?.(item, page) ?? true)).map(action => <button key={action.id} className="text-button" onClick={() => void invokeHostAction(action, item)} disabled={busy || (Boolean(action.commandId) && !csrfToken)}>{action.label}</button>)}
            </>}
          </td>
        </tr>)}
      </tbody></table> : <div className="file-empty">{t.empty}</div>}</div>
    </div>
    {page && <div className="file-pager"><span>{page.total} {t.files}</span><div><button className="secondary-button" disabled={pageNumber <= 1 || loading} onClick={() => setPageNumber(value => Math.max(1, value - 1))}>{t.previous}</button><span>{t.page(pageNumber, pageCount)}</span><button className="secondary-button" disabled={pageNumber >= pageCount || loading} onClick={() => setPageNumber(value => Math.min(pageCount, value + 1))}>{t.next}</button></div></div>}
    {contextMenu && <div className="file-host-command-menu-backdrop" onMouseDown={() => setContextMenu(null)}>
      <div className="file-host-command-menu" role="menu" style={{ left: contextMenu.x, top: contextMenu.y }}
        onMouseDown={event => event.stopPropagation()} onKeyDown={event => { if (event.key === 'Escape') setContextMenu(null); }}>
        {contextActionsFor(contextMenu.item).map(action => <button key={action.id} role="menuitem" onClick={() => void invokeHostAction(action, contextMenu.item)} disabled={busy || (Boolean(action.commandId) && !csrfToken)}>{action.label}</button>)}
      </div>
    </div>}
    {preview && <div className="file-preview-backdrop" role="presentation" onMouseDown={event => { if (event.target === event.currentTarget) { if (preview.url) URL.revokeObjectURL(preview.url); setPreview(null); } }}>
      <section className={`file-preview-dialog${getMediaType(preview.contentType) === 'application/pdf' ? ' pdf' : ''}${preview.text !== null ? ' text' : ''}`} role="dialog" aria-modal="true" aria-label={preview.name}><header><strong>{preview.name}</strong><button className="secondary-button" onClick={() => { if (preview.url) URL.revokeObjectURL(preview.url); setPreview(null); }}>{t.closePreview ?? 'Close preview'}</button></header>{preview.text !== null
        ? isOfficePreview(preview.contentType) ? renderOfficePreview(preview.contentType, preview.text) : <pre className="file-text-preview">{preview.text}</pre>
        : getMediaType(preview.contentType) === 'application/pdf'
          ? <iframe className="file-pdf-preview" src={preview.url ?? undefined} title={preview.name} sandbox="allow-scripts" referrerPolicy="no-referrer" />
          : <img src={preview.url ?? undefined} alt={preview.name} />}</section>
    </div>}
    {customPreviewItem && activePreviewHandler && <div className="file-preview-backdrop" role="presentation">
      <section className="file-preview-dialog" role="dialog" aria-modal="true" aria-label={customPreviewItem.name}><header><strong>{customPreviewItem.name}</strong><button className="secondary-button" onClick={() => setCustomPreviewItem(null)}>{t.closePreview ?? 'Close preview'}</button></header>
        {activePreviewHandler.render({ item: customPreviewItem, fetchContent: () => fetchItemContent(customPreviewItem), close: () => setCustomPreviewItem(null) })}
      </section>
    </div>}
  </section>;
}
