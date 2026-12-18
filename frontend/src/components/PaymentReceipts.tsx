import './PaymentReceipts.css';
import { useEffect, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { getPaymentHistory, type PaymentHistoryItem, type ReceiptPage, type TaxReceipt } from '../api/receiptsApi';
import { humanError } from '../utils/humanError';
import { isMobileApp, openExternalUrl } from '../utils/mobile';
import { formatReceiptAmount, formatReceiptDate, officialReceiptUrl } from '../utils/taxReceipt';

export function OfficialReceiptLink({ url }: { url: string }) {
  const { t } = useTranslation();
  const safe = officialReceiptUrl(url);
  if (!safe) return null;
  return (
    <a
      className="receipt-link"
      href={safe}
      target="_blank"
      rel="noopener noreferrer"
      onClick={(event) => {
        if (!isMobileApp()) return;
        event.preventDefault();
        openExternalUrl(safe);
      }}
    >
      {t('receipts.open')}
    </a>
  );
}

export function CustomerTaxReceipt({ receipt }: { receipt?: TaxReceipt | null }) {
  const { t } = useTranslation();
  const url = officialReceiptUrl(receipt?.officialUrl);

  if (!receipt) return <span className="receipt-meta">{t('receipts.legacy')}</span>;
  if (receipt.status === 'contact_missing') return <span className="receipt-meta">{t('receipts.noContactBuyer')}</span>;
  if (!url) {
    return (
      <div className="customer-receipt">
        <span className="receipt-meta">{t('receipts.preparing')}</span>
        {receipt.email && <span className="receipt-meta">{t('receipts.sendTo', { email: receipt.email })}</span>}
      </div>
    );
  }
  return (
    <div className="customer-receipt">
      <OfficialReceiptLink url={url} />
      {receipt.status === 'sent' || receipt.status === 'sent_manually' ? (
        <span className="receipt-meta">
          {receipt.email ? t('receipts.sentTo', { email: receipt.email }) : t('receipts.sent')}
        </span>
      ) : null}
    </div>
  );
}

export function ReceiptPager({ page, total, pageSize, onChange, disabled = false }: {
  page: number;
  total: number;
  pageSize: number;
  onChange: (page: number) => void;
  disabled?: boolean;
}) {
  const { t } = useTranslation();
  const pages = Math.max(1, Math.ceil(total / pageSize));
  if (pages <= 1 && page <= 1) return null;
  return (
    <nav className="receipt-pager" aria-label={t('receipts.pages')}>
      <button className="dialog-btn" type="button" disabled={disabled || page <= 1} onClick={() => onChange(page - 1)}>
        {t('admin.prev')}
      </button>
      <span className="receipt-meta" aria-live="polite">{t('receipts.pageOf', { page, pages })}</span>
      <button className="dialog-btn" type="button" disabled={disabled || page >= pages} onClick={() => onChange(page + 1)}>
        {t('admin.next')}
      </button>
    </nav>
  );
}

export function PaymentHistory() {
  const { t, i18n } = useTranslation();
  const language = i18n.resolvedLanguage ?? i18n.language;
  const [page, setPage] = useState(1);
  const [revision, setRevision] = useState(0);
  const [data, setData] = useState<ReceiptPage<PaymentHistoryItem> | null>(null);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    const controller = new AbortController();
    setData(null);
    setError(null);
    void getPaymentHistory(page, controller.signal).then(result => {
      if (!controller.signal.aborted) setData(result);
    }).catch(err => {
      if (!controller.signal.aborted) setError(humanError(err, t));
    });
    return () => controller.abort();
  }, [page, revision, t]);

  const refresh = () => setRevision(number => number + 1);
  return (
    <section className="settings-panel payment-history" aria-label={t('receipts.history')}>
      <header className="receipt-head">
        <h2>{t('receipts.history')}</h2>
        <button className="dialog-btn" type="button" disabled={!data && !error} onClick={refresh}>
          {t('receipts.refresh')}
        </button>
      </header>
      {error ? (
        <p className="receipt-error" role="alert">{error}</p>
      ) : !data ? (
        <p role="status" className="receipt-meta">{t('common.loading')}</p>
      ) : (
        <>
          {!data.items.length ? (
            <p className="receipt-meta">{t('receipts.noPayments')}</p>
          ) : (
            <ul className="receipt-list">
              {data.items.map(item => (
                <li className="receipt-row" key={item.paymentId}>
                  <div className="receipt-row__summary">
                    <div className="receipt-row__details">
                      <strong>{item.kind.toLowerCase() === 'token' ? t('receipts.tokens') : t('receipts.tariff', { plan: item.tier || item.planId })}</strong>
                      <time className="receipt-meta" dateTime={item.paidAt}>{formatReceiptDate(item.paidAt, language)}</time>
                    </div>
                    <strong className="receipt-row__amount">{formatReceiptAmount(item.amountRub, language)}</strong>
                  </div>
                  <CustomerTaxReceipt receipt={item.receipt} />
                </li>
              ))}
            </ul>
          )}
          <ReceiptPager page={page} total={data.total} pageSize={data.pageSize} onChange={(next) => {
            setData(null);
            setPage(next);
          }} />
        </>
      )}
    </section>
  );
}
