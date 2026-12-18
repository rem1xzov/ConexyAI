import { useEffect, useLayoutEffect, useRef, useState, type MouseEvent } from 'react';
import { createPortal } from 'react-dom';
import { useTranslation } from 'react-i18next';
import type { MessageAttachment } from '../types/chat';
import { loadOriginal } from '../utils/attachmentStore';
import { registerSheetBack } from '../motion/sheetBackStack';
import { downloadAttachment, openAttachment } from '../utils/openAttachment';
import { ChevronDownIcon, CloseIcon, DownloadIcon, FileIcon } from './Icons';
import './AttachmentGrid.css';

function originalLoader(attachment: MessageAttachment): () => Promise<Blob | undefined> {
  return () => (attachment.originalId ? loadOriginal(attachment.originalId) : Promise.resolve(undefined));
}

// ATTACHMENT_GRID: добавлено 2026-09-22 — раньше каждое вложение рендерилось отдельной
// полноширинной строкой, и сообщение с 4 фото растягивалось на весь экран. Теперь раскладка
// считается по количеству картинок: 1 / 2 (в ряд) / 3-4 (2x2) / 5+ (2x2 + оверлей "+N").

/** Сколько плиток рисуется, прежде чем остальные сворачиваются в оверлей "+N". */
const MAX_TILES = 4;

interface AttachmentGridProps {
  attachments: MessageAttachment[];
}

interface ViewerPosition {
  trigger: HTMLButtonElement;
  feed: HTMLElement | null;
  top: number;
  rail: HTMLDivElement | null;
  left: number;
}

function imageLayoutModifier(imageCount: number): string {
  if (imageCount === 1) return 'attachment-grid--single';
  if (imageCount === 2) return 'attachment-grid--duo';
  return 'attachment-grid--quad';
}

// I18N_L2: добавлено 2026-09-24 — единицы размера («B/KB/MB») переводятся (Б/КБ/МБ).
function formatSize(bytes: number | undefined, t: (key: string, options?: Record<string, unknown>) => string): string | null {
  if (!bytes || bytes <= 0) return null;
  if (bytes < 1024) return t('render.sizeBytes', { n: bytes });
  if (bytes < 1024 * 1024) return t('render.sizeKilobytes', { n: Math.round(bytes / 1024) });
  return t('render.sizeMegabytes', { n: (bytes / (1024 * 1024)).toFixed(1) });
}

interface LightboxProps {
  images: MessageAttachment[];
  index: number;
  onClose: () => void;
  onNavigate: (index: number) => void;
}

/** Minimal full-screen viewer: click a tile to open, arrows / Esc to move around. */
function Lightbox({ images, index, onClose, onNavigate }: LightboxProps) {
  const { t } = useTranslation();
  const current = images[index];
  const dialogRef = useRef<HTMLDialogElement>(null);
  const closeRef = useRef<HTMLButtonElement>(null);
  const onCloseRef = useRef(onClose);
  onCloseRef.current = onClose;
  // ATTACHMENT_ORIGINALS: во весь экран показываем оригинал, а не превью 320px; пока он читается — превью.
  const [originalUrl, setOriginalUrl] = useState<string | null>(null);
  const [missing, setMissing] = useState(false);
  const [zoomed, setZoomed] = useState(false);

  useEffect(() => {
    setOriginalUrl(null);
    setMissing(false);
    setZoomed(false);
    if (!current) return;
    let cancelled = false;
    let url: string | null = null;
    void originalLoader(current)().then((blob) => {
      if (cancelled) return;
      if (!blob) {
        setMissing(true);
        return;
      }
      url = URL.createObjectURL(blob);
      setOriginalUrl(url);
    }).catch(() => {
      if (!cancelled) setMissing(true);
    });
    return () => {
      cancelled = true;
      if (url) URL.revokeObjectURL(url);
    };
  }, [current]);

  // The full-screen viewer belongs to the top layer, not an animating message or
  // the translated drawer surface. A native modal keeps the chat behind it inert.
  useLayoutEffect(() => {
    const dialog = dialogRef.current;
    if (!dialog) return;
    const nativeModal = typeof dialog.showModal === 'function';
    const closeOnEscape = (event: KeyboardEvent) => {
      if (event.key === 'Escape') { event.preventDefault(); onCloseRef.current(); }
    };
    if (nativeModal) dialog.showModal();
    else {
      dialog.setAttribute('open', '');
      window.addEventListener('keydown', closeOnEscape);
    }
    const unregisterBack = registerSheetBack(() => onCloseRef.current());
    closeRef.current?.focus({ preventScroll: true });
    return () => {
      unregisterBack();
      if (nativeModal) { if (dialog.open) dialog.close(); }
      else {
        dialog.removeAttribute('open');
        window.removeEventListener('keydown', closeOnEscape);
      }
    };
  }, []);

  if (!current) return null;

  return createPortal(
    <dialog
      ref={dialogRef}
      className="attachment-lightbox attachment-lightbox--modal"
      aria-label={current.fileName}
      aria-modal="true"
      data-no-drawer-swipe
      onCancel={(event) => { event.preventDefault(); onClose(); }}
      onKeyDown={(event) => {
        if (event.key !== 'ArrowLeft' && event.key !== 'ArrowRight') return;
        event.preventDefault();
        event.stopPropagation();
        onNavigate((index + (event.key === 'ArrowLeft' ? -1 : 1) + images.length) % images.length);
      }}
      onTouchStart={(event) => event.stopPropagation()}
      onContextMenu={(event) => event.stopPropagation()}
      onClick={onClose}
    >
      <button
        type="button"
        ref={closeRef}
        className="attachment-lightbox__close"
        onClick={(event) => { event.stopPropagation(); onClose(); }}
        aria-label={t('attachment.close')}
      >
        <CloseIcon />
      </button>

      {originalUrl && (
        <button
          type="button"
          className="attachment-lightbox__download"
          onClick={(e) => {
            e.stopPropagation();
            void downloadAttachment(current.fileName, current.contentType, originalLoader(current));
          }}
          aria-label={t('attachment.download')}
          title={t('attachment.download')}
        >
          <DownloadIcon />
        </button>
      )}

      <div
        className={`attachment-lightbox__stage${zoomed ? ' attachment-lightbox__stage--zoomed' : ''}`}
        onClick={zoomed ? (e) => e.stopPropagation() : undefined}
      >
        <img
          className="attachment-lightbox__img"
          src={originalUrl ?? current.previewUrl}
          alt={current.fileName}
          title={originalUrl ? (zoomed ? t('attachment.zoomOut') : t('attachment.zoomIn')) : undefined}
          style={{ cursor: originalUrl ? (zoomed ? 'zoom-out' : 'zoom-in') : 'default' }}
          onClick={(e) => {
            e.stopPropagation();
            if (originalUrl) setZoomed((z) => !z);
          }}
        />
      </div>

      {missing && <div className="attachment-lightbox__note">{t('attachment.previewOnly')}</div>}

      {images.length > 1 && (
        <>
          <button
            type="button"
            className="attachment-lightbox__nav attachment-lightbox__nav--prev"
            onClick={(e) => {
              e.stopPropagation();
              onNavigate((index - 1 + images.length) % images.length);
            }}
            aria-label={t('attachment.prev')}
          >
            <ChevronDownIcon className="rotate-90" />
          </button>
          <button
            type="button"
            className="attachment-lightbox__nav attachment-lightbox__nav--next"
            onClick={(e) => {
              e.stopPropagation();
              onNavigate((index + 1) % images.length);
            }}
            aria-label={t('attachment.next')}
          >
            <ChevronDownIcon className="-rotate-90" />
          </button>
          <div className="attachment-lightbox__counter">
            {t('attachment.counter', { index: index + 1, total: images.length })}
          </div>
        </>
      )}
    </dialog>,
    document.body,
  );
}

/** Existing desktop grid, unchanged in placement and layout. */
export function AttachmentGrid(props: AttachmentGridProps) {
  return <Attachments {...props} />;
}

/** Compact sent media, rendered as a sibling above a chat bubble on mobile. */
export function SentAttachmentRail(props: AttachmentGridProps) {
  return <Attachments {...props} rail />;
}

function Attachments({ attachments, rail = false }: AttachmentGridProps & { rail?: boolean }) {
  const { t } = useTranslation();
  const [lightboxIndex, setLightboxIndex] = useState<number | null>(null);
  const [fileError, setFileError] = useState<string | null>(null);
  const railRef = useRef<HTMLDivElement>(null);
  const viewerPosition = useRef<ViewerPosition | null>(null);

  function openViewer(index: number, event: MouseEvent<HTMLButtonElement>) {
    const trigger = event.currentTarget;
    const feed = trigger.closest<HTMLElement>('.feed');
    viewerPosition.current = { trigger, feed, top: feed?.scrollTop ?? 0, rail: railRef.current, left: railRef.current?.scrollLeft ?? 0 };
    setLightboxIndex(index);
  }

  // Restore after React removes the native dialog (which may restore focus itself).
  // The original feed and scroller stay mounted; never call scrollIntoView here.
  useLayoutEffect(() => {
    if (lightboxIndex !== null || !viewerPosition.current) return;
    const previous = viewerPosition.current;
    viewerPosition.current = null;
    if (!previous.trigger.isConnected) return;
    previous.trigger.focus({ preventScroll: true });
    if (previous.rail?.isConnected) previous.rail.scrollLeft = previous.left;
    if (previous.feed?.isConnected) previous.feed.scrollTop = previous.top;
  }, [lightboxIndex]);

  async function openFile(file: MessageAttachment) {
    setFileError(null);
    if (!file.originalId) {
      setFileError(t('attachment.unavailable'));
      return;
    }
    const ok = await openAttachment(file.fileName, file.contentType, originalLoader(file));
    if (!ok) setFileError(t('attachment.unavailable'));
  }

  const images = attachments.filter((a) => Boolean(a.previewUrl));
  const files = attachments.filter((a) => !a.previewUrl);

  if (attachments.length === 0) return null;

  const tiles = images.slice(0, MAX_TILES);
  const hiddenCount = images.length - tiles.length;
  const singleDocument = attachments.length === 1 && files.length === 1;
  let railImageIndex = 0;

  return (
    <>
      {rail && (
        <div className={`sent-attachments${singleDocument ? ' sent-attachments--single-document' : ''}`}>
          <div className="sent-attachments__rail" ref={railRef} data-no-drawer-swipe>
            {attachments.map((attachment, i) => {
              const key = `${attachment.originalId ?? attachment.fileName}-${i}`;
              if (attachment.previewUrl) {
                const imageIndex = railImageIndex++;
                return (
                  <button
                    type="button"
                    key={key}
                    className="sent-attachments__photo"
                    title={attachment.fileName}
                    aria-label={`${t('attachment.view')}: ${attachment.fileName}`}
                    onClick={(event) => openViewer(imageIndex, event)}
                  >
                    <img src={attachment.previewUrl} alt={attachment.fileName} loading="lazy" decoding="async" draggable={false} />
                  </button>
                );
              }
              const size = formatSize(attachment.sizeBytes, t);
              const extension = /\.([a-z\d]{1,8})$/i.exec(attachment.fileName)?.[1]?.toUpperCase();
              const details = [extension, size].filter(Boolean).join(' · ');
              return (
                <button
                  type="button"
                  key={key}
                  className="sent-attachments__document"
                  title={attachment.fileName}
                  aria-label={t('attachment.openFile', { name: attachment.fileName })}
                  onClick={() => void openFile(attachment)}
                >
                  <span className="sent-attachments__file-icon" aria-hidden="true"><FileIcon size={16} /></span>
                  <span className="sent-attachments__file-text">
                    <span className="sent-attachments__file-name" dir="auto">{attachment.fileName}</span>
                    {details && <span className="sent-attachments__file-details">{details}</span>}
                  </span>
                </button>
              );
            })}
          </div>
          {fileError && <div className="attachment-files__error" role="status">{fileError}</div>}
        </div>
      )}
      {!rail && tiles.length > 0 && (
        <div className={`attachment-grid ${imageLayoutModifier(tiles.length)}`}>
          {tiles.map((image, i) => {
            const isLastTile = i === tiles.length - 1;
            const showOverlay = isLastTile && hiddenCount > 0;
            return (
              <button
                type="button"
                key={`${image.fileName}-${i}`}
                className="attachment-grid__cell"
                title={image.fileName}
                aria-label={t('attachment.view')}
                onClick={(event) => openViewer(i, event)}
              >
                <img className="attachment-grid__img" src={image.previewUrl} alt={image.fileName} />
                {showOverlay && (
                  <span className="attachment-grid__more">+{hiddenCount}</span>
                )}
              </button>
            );
          })}
        </div>
      )}

      {!rail && files.length > 0 && (
        <div className="attachment-files">
          {files.map((file, i) => {
            const size = formatSize(file.sizeBytes, t);
            return (
              <button
                type="button"
                key={`${file.fileName}-${i}`}
                className="attachment-files__chip"
                title={file.fileName}
                aria-label={t('attachment.openFile', { name: file.fileName })}
                onClick={() => void openFile(file)}
              >
                <FileIcon size={14} />
                <span className="attachment-files__name">{file.fileName}</span>
                {size && <span className="attachment-files__size">{size}</span>}
              </button>
            );
          })}
        </div>
      )}
      {!rail && fileError && <div className="attachment-files__error" role="status">{fileError}</div>}

      {lightboxIndex !== null && images.length > 0 && (
        <Lightbox
          images={images}
          index={Math.min(lightboxIndex, images.length - 1)}
          onClose={() => setLightboxIndex(null)}
          onNavigate={setLightboxIndex}
        />
      )}
    </>
  );
}
