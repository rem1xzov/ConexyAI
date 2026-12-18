import { useCallback, useEffect, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { getPaymentStatus, sawTerminalCheckout } from '../api/paymentsApi';
import type { PaymentStatusResponse } from '../types/api';
import { CheckIcon, CloseIcon } from './Icons';
import { CustomerTaxReceipt } from './PaymentReceipts';

// YOOKASSA: добавлено 2026-09-27
/**
 * Окно после возврата с оплаты. ЮKassa переводит браузер на return_url сразу после оплаты, но
 * вебхук и запись тарифа могут отставать на секунды, поэтому статус опрашивается, пока не станет
 * окончательным (или пока не выйдет время ожидания).
 */
type Phase = 'checking' | 'succeeded' | 'canceled' | 'timeout' | 'review';

const POLL_INTERVAL_MS = 2500;
const POLL_TIMEOUT_MS = 90_000;

interface PaymentReturnModalProps {
  paymentId: string;
  requiresReview?: boolean;
  onClose: () => void;
  onOpenHistory: () => void;
  /** Вызывается один раз при подтверждении оплаты — чтобы обновить лимиты в интерфейсе. */
  onPaid: () => void;
}

export function PaymentReturnModal({ paymentId, requiresReview, onClose, onOpenHistory, onPaid }: PaymentReturnModalProps) {
  const { t } = useTranslation();
  const [phase, setPhase] = useState<Phase>(requiresReview ? 'review' : 'checking');
  const [status, setStatus] = useState<PaymentStatusResponse | null>(null);
  const [attempt, setAttempt] = useState(0);

  const paidRef = useRef(false);
  const onPaidRef = useRef(onPaid);
  onPaidRef.current = onPaid;
  const deadlineRef = useRef(0);

  const check = useCallback(async (signal: AbortSignal): Promise<boolean> => {
    try {
      const result = await getPaymentStatus(paymentId, signal);
      if (signal.aborted) return true;
      setStatus(result);
      if (result.status === 'succeeded') {
        setPhase('succeeded');
        if (!paidRef.current) {
          paidRef.current = true;
          onPaidRef.current();
        }
        return true;
      }
      if (result.status === 'review') { setPhase('review'); return true; }
      if (result.status === 'canceled') {
        setPhase('canceled');
        return true;
      }
    } catch {
      // Сеть/сервер могут моргнуть — не сдаёмся сразу, покажем «ещё обрабатывается» по таймауту.
    }
    return false;
  }, [paymentId]);

  useEffect(() => {
    if (requiresReview && attempt === 0) return;
    let timer: number | null = null;
    const controller = new AbortController();
    deadlineRef.current = Date.now() + POLL_TIMEOUT_MS;

    async function tick() {
      const done = await check(controller.signal);
      if (controller.signal.aborted || done) return;
      if (Date.now() > deadlineRef.current) {
        setPhase('timeout');
        return;
      }
      timer = window.setTimeout(tick, POLL_INTERVAL_MS);
    }

    void tick();
    return () => {
      controller.abort();
      if (timer !== null) window.clearTimeout(timer);
    };
  }, [check, attempt, requiresReview]);

  useEffect(() => {
    if ((phase === 'succeeded' || phase === 'canceled') && status?.paymentId === paymentId && status.status === phase)
      sawTerminalCheckout(status);
  }, [phase, status, paymentId]);

  function retry() {
    setPhase('checking');
    setAttempt((value) => value + 1);
  }

  return (
    <div className="dialog-overlay" role="dialog" aria-modal="true" onMouseDown={onClose}>
      <div className="dialog-card payment-modal" onMouseDown={(e) => e.stopPropagation()}>
        <div className="upgrade-modal__head">
          <div className="dialog-title">{t('payment.title')}</div>
          <button className="icon-btn" onClick={onClose} aria-label={t('common.close')} type="button">
            <CloseIcon size={18} />
          </button>
        </div>

        {phase === 'checking' && (
          <div className="payment-modal__body">
            <span className="payment-modal__spinner" aria-hidden="true" />
            <p className="payment-modal__text">{t('payment.checking')}</p>
            <p className="payment-modal__hint">{t('payment.checkingHint')}</p>
          </div>
        )}

        {phase === 'succeeded' && (
          <div className="payment-modal__body">
            <span className="payment-modal__icon payment-modal__icon--ok" aria-hidden="true">
              <CheckIcon size={22} />
            </span>
            <p className="payment-modal__text">{t('payment.success')}</p>
            <p className="payment-modal__hint">
              {status?.kind === 'token'
                ? t('payment.tokensSuccess')
                : status?.tier
                  ? t('payment.successHint', { tier: status.tier })
                  : t('payment.successHintPlain')}
            </p>
            <CustomerTaxReceipt receipt={status?.receipt} />
            <div className="receipt-actions">
              <button className="dialog-btn" onClick={onOpenHistory} type="button">
                {t('receipts.history')}
              </button>
              <button className="dialog-btn dialog-btn--primary" onClick={onClose} type="button">
                {t('payment.close')}
              </button>
            </div>
          </div>
        )}

        {phase === 'canceled' && (
          <div className="payment-modal__body">
            <p className="payment-modal__text payment-modal__text--bad">{t('payment.canceled')}</p>
            <p className="payment-modal__hint">{t('payment.canceledHint')}</p>
            <button className="dialog-btn dialog-btn--primary" onClick={onClose} type="button">
              {t('payment.close')}
            </button>
          </div>
        )}

        {phase === 'review' && (
          <div className="payment-modal__body">
            <p className="payment-modal__text">{t('payment.review')}</p>
            <p className="payment-modal__hint">{t('payment.reviewHint')} <code>{paymentId}</code></p>
            <button className="dialog-btn dialog-btn--primary" onClick={onClose} type="button">
              {t('payment.close')}
            </button>
          </div>
        )}

        {phase === 'timeout' && (
          <div className="payment-modal__body">
            <p className="payment-modal__text">{t('payment.timeout')}</p>
            <p className="payment-modal__hint">{t('payment.timeoutHint')}</p>
            <button className="dialog-btn dialog-btn--primary" onClick={retry} type="button">
              {t('payment.retry')}
            </button>
          </div>
        )}
      </div>
    </div>
  );
}
