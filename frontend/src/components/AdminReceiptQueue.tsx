import { useEffect, useRef, useState, type FormEvent } from 'react';
import { useTranslation } from 'react-i18next';
import {
  confirmAdminReceiptSent,
  getAdminReceiptQueue,
  receiptErrorCode,
  sendAdminReceipt,
  type AdminReceipt,
  type ReceiptPage,
  type ReceiptQueueMode,
} from '../api/receiptsApi';
import { copyText } from '../utils/clipboard';
import { humanError } from '../utils/humanError';
import { formatReceiptAmount, formatReceiptDate, officialReceiptUrl } from '../utils/taxReceipt';
import { ConfirmDialog } from './Dialog';
import { OfficialReceiptLink, ReceiptPager } from './PaymentReceipts';

export function AdminReceiptQueue() {
  const { t, i18n } = useTranslation();
  const language = i18n.resolvedLanguage ?? i18n.language;
  const [mode, setMode] = useState<ReceiptQueueMode>('attention');
  const [page, setPage] = useState(1);
  const [revision, setRevision] = useState(0);
  const [result, setResult] = useState<ReceiptPage<AdminReceipt> | null>(null);
  const [loadError, setLoadError] = useState<string | null>(null);
  const [notice, setNotice] = useState('');
  const [editorId, setEditorId] = useState<string | null>(null);
  const [url, setUrl] = useState('');
  const [actionError, setActionError] = useState<{ id: string; text: string } | null>(null);
  const [confirmation, setConfirmation] = useState<AdminReceipt | null>(null);
  const [busy, setBusy] = useState(false);
  const sendingRef = useRef(false);

  useEffect(() => {
    const controller = new AbortController();
    setResult(null);
    setLoadError(null);
    void getAdminReceiptQueue(mode, page, controller.signal).then(data => {
      if (controller.signal.aborted) return;
      if (page > 1 && data.items.length === 0) setPage(Math.max(1, Math.ceil(data.total / data.pageSize)));
      else setResult(data);
    }).catch(e => {
      if (controller.signal.aborted) return;
      const status = (e as { response?: { status?: number } })?.response?.status;
      setLoadError(status === 403 ? t('admin.noAccess') : humanError(e, t));
    });
    return () => controller.abort();
  }, [mode, page, revision, t]);

  function refresh() {
    setResult(null);
    setLoadError(null);
    setRevision(n => n + 1);
  }

  function showMode(next: ReceiptQueueMode) {
    if (busy || next === mode) return;
    setResult(null);
    setEditorId(null);
    setUrl('');
    setActionError(null);
    setNotice('');
    setPage(1);
    setMode(next);
  }

  async function copy(value: string) {
    setNotice(t((await copyText(value)) ? 'receipts.admin.copied' : 'admin.payments.copyFailed'));
  }

  function save(e: FormEvent<HTMLFormElement>, item: AdminReceipt) {
    e.preventDefault();
    const official = officialReceiptUrl(url);
    if (!official) {
      setActionError({ id: item.paymentId, text: t('receipts.admin.invalidLink') });
      return;
    }
    void mutate(item, false, official);
  }

  async function mutate(item: AdminReceipt, confirmManual: boolean, link?: string) {
    if (sendingRef.current) return;
    sendingRef.current = true;
    setBusy(true);
    setNotice('');
    setActionError(null);
    try {
      const updated = await (confirmManual
        ? confirmAdminReceiptSent(item.paymentId)
        : sendAdminReceipt(item.paymentId, link));
      setConfirmation(null);
      setEditorId(null);
      setUrl('');
      if (updated.status === 'sent' || updated.status === 'sent_manually') {
        setNotice(t(updated.status === 'sent' ? 'receipts.admin.smtpAccepted' : 'receipts.admin.manualRecorded'));
        refresh();
      } else {
        setResult(current => current && {
          ...current,
          items: current.items.map(row => row.paymentId === updated.paymentId ? updated : row),
        });
      }
    } catch (e) {
      const code = receiptErrorCode(e);
      if (code === 'RECEIPT_LINK_INVALID' || code === 'RECEIPT_LINK_CONFLICT') {
        setActionError({ id: item.paymentId, text: t(code === 'RECEIPT_LINK_INVALID'
          ? 'receipts.admin.invalidLink' : 'receipts.admin.linkConflict') });
      } else {
        setNotice(t('receipts.admin.requestUnclear'));
        refresh(); // Do not immediately offer another send based on the old row.
      }
    } finally {
      setConfirmation(null);
      sendingRef.current = false;
      setBusy(false);
    }
  }

  return (
    <section className="admin-receipts" aria-label={t('receipts.admin.title')}>
      <header className="receipt-head">
        <h2>{t('receipts.admin.title')}</h2>
        <button className="admin-btn" type="button" disabled={busy || (!result && !loadError)} onClick={refresh}>
          {t('receipts.refresh')}
        </button>
      </header>
      <div className="receipt-actions">
        <button className={`admin-tab${mode === 'attention' ? ' admin-tab--active' : ''}`} type="button"
          disabled={busy} aria-pressed={mode === 'attention'} onClick={() => showMode('attention')}>
          {t('receipts.admin.attention')}{mode === 'attention' && result ? ` (${result.total})` : ''}
        </button>
        <button className={`admin-tab${mode === 'sent' ? ' admin-tab--active' : ''}`} type="button"
          disabled={busy} aria-pressed={mode === 'sent'} onClick={() => showMode('sent')}>
          {t('receipts.admin.sentTab')}
        </button>
      </div>
      <div className="receipt-meta" role="status">{notice}</div>
      {loadError ? (
        <p className="receipt-error" role="alert">{loadError}</p>
      ) : !result ? (
        <p className="receipt-meta" role="status">{t('common.loading')}</p>
      ) : (
        <>
          {result.items.length === 0 ? (
            <p className="receipt-meta">{t(mode === 'attention' ? 'receipts.admin.empty' : 'receipts.admin.noSent')}</p>
          ) : (
            <ul className="receipt-list">
              {result.items.map(item => {
                const editing = editorId === item.paymentId;
                const canMarkSent = item.status === 'uncertain' || item.status === 'failed';
                return (
                  <li className="receipt-row" key={item.paymentId}>
                    <div className="receipt-row__summary">
                      <div className="receipt-row__details">
                        <strong>{item.serviceName}</strong>
                        <time className="receipt-meta" dateTime={item.paidAt}>
                          {t('receipts.admin.moscowTime', { date: formatReceiptDate(item.paidAt, language, true) })}
                        </time>
                      </div>
                      <strong className="receipt-row__amount">{formatReceiptAmount(item.amountRub, language)}</strong>
                    </div>
                    <div className="receipt-meta">
                      {item.email ? t('receipts.admin.recipient', { email: item.email }) : t('receipts.admin.noAddress')}
                    </div>
                    <code className="receipt-meta receipt-order-id">{item.paymentId}</code>
                    <div className={`receipt-state receipt-state--${item.status}`}>{t(`receipts.admin.states.${item.status}`)}</div>

                    {item.officialUrl && <OfficialReceiptLink url={item.officialUrl} />}
                    {item.status === 'uncertain' && <p className="receipt-meta">{t('receipts.admin.uncertainHint')}</p>}
                    {item.status === 'sending' && <p className="receipt-meta">{t('receipts.admin.sendingHint')}</p>}
                    {item.status === 'contact_missing' && <p className="receipt-meta">{t('receipts.admin.contactHint')}</p>}

                    {item.status === 'awaiting' && item.email && (
                      <div className="receipt-actions">
                        <button className="admin-btn" type="button" disabled={busy} onClick={() => void copy(item.serviceName)}>
                          {t('receipts.admin.copyService')}
                        </button>
                        <button className="admin-btn" type="button" disabled={busy} onClick={() => void copy(String(item.amountRub))}>
                          {t('receipts.admin.copyAmount')}
                        </button>
                        {!editing && (
                          <button className="dialog-btn dialog-btn--primary" type="button" disabled={busy} onClick={() => {
                            setEditorId(item.paymentId);
                            setActionError(null);
                            setUrl('');
                          }}>
                            {t('receipts.admin.pasteLink')}
                          </button>
                        )}
                      </div>
                    )}
                    {editing && item.status === 'awaiting' && (
                      <form className="receipt-editor" onSubmit={(event) => save(event, item)}>
                        <label className="dialog-field">
                          <span className="dialog-field__label">{t('receipts.admin.linkLabel')}</span>
                          <input className="dialog-input" type="url" required maxLength={256} value={url}
                            disabled={busy} spellCheck={false} autoComplete="off" autoFocus
                            onChange={event => {
                              setUrl(event.target.value);
                              setActionError(null);
                            }} />
                        </label>
                        <p className="receipt-meta">{t('receipts.admin.sendHint', { email: item.email })}</p>
                        <div className="receipt-actions">
                          <button className="dialog-btn dialog-btn--primary" type="submit" disabled={busy}>
                            {t('receipts.admin.send')}
                          </button>
                          <button className="admin-btn" type="button" disabled={busy} onClick={() => {
                            setEditorId(null);
                            setUrl('');
                            setActionError(null);
                          }}>{t('common.cancel')}</button>
                        </div>
                      </form>
                    )}
                    {canMarkSent && (
                      <div className="receipt-actions">
                        {item.status === 'failed' && (
                          <button className="dialog-btn dialog-btn--primary" type="button" disabled={busy}
                            onClick={() => void mutate(item, false)}>{t('receipts.admin.retryEmail')}</button>
                        )}
                        <button className="admin-btn" type="button" disabled={busy} onClick={() => setConfirmation(item)}>
                          {t('receipts.admin.markSent')}
                        </button>
                      </div>
                    )}
                    {actionError?.id === item.paymentId && <p className="receipt-error" role="alert">{actionError.text}</p>}
                  </li>
                );
              })}
            </ul>
          )}
          <ReceiptPager page={page} total={result.total} pageSize={result.pageSize} disabled={busy} onChange={(next) => {
            setResult(null);
            setEditorId(null);
            setUrl('');
            setActionError(null);
            setPage(next);
          }} />
        </>
      )}
      {confirmation && (
        <ConfirmDialog
          title={t('receipts.admin.markSent')}
          message={t('receipts.admin.manualConfirm', { email: confirmation.email })}
          confirmLabel={t('receipts.admin.recordSent')}
          busy={busy}
          onConfirm={() => void mutate(confirmation, true)}
          onCancel={() => setConfirmation(null)}
        />
      )}
    </section>
  );
}
