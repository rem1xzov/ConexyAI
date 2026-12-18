import { useState } from 'react';
import { useTranslation } from 'react-i18next';
import type { LimitExceededInfo, SubscriptionUsage } from '../types/api';
// LEGAL_DOCS: добавлено 2026-09-25 — акцепт Оферты прямо на экране тарифов.
import { LEGAL_PATHS } from './legal/LegalPage';
import { isPlayConsumptionOnly } from '../utils/mobile';
import { CheckIcon, CloseIcon } from './Icons';

interface Plan {
  id: string;
  name: string;
  /** Monthly price in rubles; 0 = free. */
  priceRub: number;
  ctaKey: string | null;
  featureKeys: string[];
  /**
   * TIER_GO / COWORK_BUDGET: строка про Cowork. На платных тарифах режим открывается — и тогда
   * показывается только сам факт, БЕЗ числа токенов (числа у Cowork и агента разные, и в карточке
   * они только путали бы). На Free строка есть, но помечена как недоступная.
   */
  coworkKey: string;
  coworkLocked: boolean;
  // ORCHESTRA: оркестр агентов — только на Max, поэтому строка есть у каждого тарифа: где-то
  // как доступная возможность, где-то как отсечённая — чтобы разницу между тарифами было видно.
  orchestraLocked: boolean;
  highlight?: boolean;
}

// SUBSCRIPTION_TIERS: изменено 2026-10-27 — пять тарифов (Free/Go/Pro/Max/Ultra) и годовой Ultra.
// Числа ЗДЕСЬ только для показа: реальные лимиты считает бэкенд по appsettings.json
// (SubscriptionLimits), поэтому при правке лимитов нужно обновить и эти подписи.
const PLANS: Plan[] = [
  {
    id: 'Free',
    name: 'Free',
    priceRub: 0,
    ctaKey: null,
    featureKeys: ['upgrade.features.free1', 'upgrade.features.free2', 'upgrade.features.free3'],
    coworkKey: 'upgrade.features.coworkLocked',
    coworkLocked: true,
    orchestraLocked: true,
  },
  {
    id: 'Go',
    name: 'Go',
    priceRub: 590,
    ctaKey: 'upgrade.buyGo',
    featureKeys: ['upgrade.features.go1', 'upgrade.features.go2', 'upgrade.features.go3'],
    coworkKey: 'upgrade.features.coworkGo',
    coworkLocked: false,
    orchestraLocked: true,
  },
  {
    id: 'Pro',
    name: 'Pro',
    priceRub: 990,
    ctaKey: 'upgrade.buyPro',
    highlight: true,
    featureKeys: ['upgrade.features.pro1', 'upgrade.features.pro2', 'upgrade.features.pro3'],
    coworkKey: 'upgrade.features.coworkPro',
    coworkLocked: false,
    orchestraLocked: true,
  },
  {
    id: 'Max',
    name: 'Max',
    priceRub: 1590,
    ctaKey: 'upgrade.buyMax',
    featureKeys: ['upgrade.features.max1', 'upgrade.features.max2', 'upgrade.features.max3'],
    coworkKey: 'upgrade.features.coworkMax',
    coworkLocked: false,
    orchestraLocked: false,
  },
  {
    id: 'Ultra',
    name: 'Ultra',
    priceRub: 2990,
    ctaKey: 'upgrade.buyUltra',
    featureKeys: ['upgrade.features.ultra1', 'upgrade.features.ultra2', 'upgrade.features.ultra3'],
    coworkKey: 'upgrade.features.coworkUltra',
    coworkLocked: false,
    orchestraLocked: false,
  },
];

// TOKEN_TOPUP: докупка токенов — разовая. Цена одна (300 ₽ за 5 000 000 токенов), реальную сумму
// берёт сервер из каталога планов (см. PaymentPlansOptions).
const TOKEN_PRICE_RUB = 300;
const TOKEN_AMOUNT = '5 000 000';

// I18N_FORMAT: добавлено 2026-09-24 — цена форматируется Intl по языку интерфейса («990 ₽» / «₽990»),
// а «/мес» берётся из перевода, а не зашит по-русски.
function formatRub(amount: number, lang: string): string {
  try {
    return new Intl.NumberFormat(lang, {
      style: 'currency',
      currency: 'RUB',
      currencyDisplay: 'narrowSymbol',
      maximumFractionDigits: 0,
    }).format(amount);
  } catch {
    return `${amount} ₽`;
  }
}

interface UpgradeModalProps {
  podsEntry?: boolean;
  limitInfo: LimitExceededInfo | null;
  onClose: () => void;
  /** Идентификатор плана (Pro/Max/…), цены и сумма считаются на сервере. */
  onBuy: (planId: string, receiptEmail: string) => void;
  receiptEmail?: string;
  /** Идёт создание платежа: кнопки блокируем, чтобы не создать два платежа двойным кликом. */
  busy?: boolean;
  // LIMIT_RESET: текущий расход — нужен, чтобы показать акцию сброса лимитов на Pro+ и админах.
  usage?: SubscriptionUsage | null;
  /** Сбросить лимиты (та же акция, что в Настройках → Лимиты). */
  onReset?: () => Promise<void> | void;
}

// YOOKASSA: изменено 2026-09-27 — кнопки покупки больше не заглушки: они создают реальный платёж
// (см. App.handleUpgradeBuy) и уводят браузер на страницу оплаты ЮKassa. Сумма берётся из серверного
// каталога планов; форма отправляет только выбранный тариф и адрес для чека.
export function UpgradeModal({ podsEntry = false, limitInfo, onClose, onBuy, receiptEmail = '', busy = false, usage, onReset }: UpgradeModalProps) {
  const { t, i18n } = useTranslation();
  const lang = i18n.resolvedLanguage ?? i18n.language;
  const [selectedPlan, setSelectedPlan] = useState<string | null>(null);
  const [email, setEmail] = useState(receiptEmail);
  function choose(planId: string) {
    setEmail(receiptEmail);
    setSelectedPlan(planId);
  }
  function cancelOrClose() {
    if (busy) return;
    if (selectedPlan) setSelectedPlan(null);
    else onClose();
  }
  // TIER_CURRENT: тариф, который реально действует по снимку расхода. Пусто (usage ещё не приехал) —
  // ни один план не помечается текущим, чтобы не подписывать Free как действующий по ошибке.
  const currentTier = (usage?.tier ?? '').toLowerCase().replace(/^promax$/, 'max');

  // COWORK_BUDGET: «нужен платный тариф» — не то же самое, что «бюджет кончился», и баннер должен
  // говорить именно это, иначе пользователь пойдёт ждать сброса лимита вместо смены тарифа.
  const banner =
    limitInfo?.limit === 'cowork_plan'
      ? t('upgrade.coworkNeedsPlan')
      : limitInfo?.limit === 'agent_daily'
        ? t('upgrade.dailyLimit')
        : t('upgrade.limitExceeded');

  // This Play edition consumes existing entitlements. Do not mount the purchase form,
  // descriptions with external checkout links, prices or token top-up buttons.
  if (isPlayConsumptionOnly()) {
    return (
      <div className="dialog-overlay" role="dialog" aria-modal="true" aria-label={t('phone.currentPlan')} onMouseDown={onClose}>
        <div className="dialog-card" onMouseDown={e => e.stopPropagation()}>
          <div className="upgrade-modal__head">
            <h2 className="dialog-title">{t('phone.currentPlan')}</h2>
            <button type="button" className="icon-btn" onClick={onClose} aria-label={t('common.close')}><CloseIcon size={18} /></button>
          </div>
          <p className="dialog-message">{t('phone.planStatus', { tier: currentTier === 'max' ? 'Max' : usage?.tier || '—' })}</p>
          {podsEntry && <p className="dialog-message">{t('upgrade.podsNotice')}</p>}
          {limitInfo && <p className="dialog-message">{limitInfo.limit === 'cowork_plan' ? t('phone.featureUnavailable') : t('limitLock.limitReached')}</p>}
        </div>
      </div>
    );
  }

  if (selectedPlan) {
    return (
      <div className="dialog-overlay" role="dialog" aria-modal="true" aria-label={t('receipts.checkoutTitle')} onMouseDown={cancelOrClose}>
        <form className="dialog-card receipt-checkout" onMouseDown={(event) => event.stopPropagation()} onSubmit={(event) => {
          event.preventDefault();
          if (!busy && email.trim()) onBuy(selectedPlan, email.trim());
        }}>
          <div className="upgrade-modal__head">
            <h2 className="dialog-title">{t('receipts.checkoutTitle')}</h2>
            <button className="icon-btn" type="button" disabled={busy} onClick={onClose} aria-label={t('common.close')}>
              <CloseIcon size={18} />
            </button>
          </div>
          <p className="dialog-message">
            {selectedPlan === 'TokenCoder' ? t('receipts.tokens') : t('receipts.tariff', { plan: selectedPlan })}
          </p>
          <label className="dialog-field">
            <span className="dialog-field__label">{t('receipts.emailLabel')}</span>
            <input className="dialog-input" type="email" autoComplete="email" maxLength={254} required
              value={email} onChange={(event) => setEmail(event.target.value)} disabled={busy} />
          </label>
          <p className="receipt-meta">{t('receipts.emailHint')}</p>
          <UpgradeLegalLinks />
          <div className="dialog-actions">
            <button className="dialog-btn" type="button" disabled={busy} onClick={cancelOrClose}>{t('common.back')}</button>
            <button className="dialog-btn dialog-btn--primary" type="submit" disabled={busy}>
              {busy ? t('common.loading') : t('receipts.continuePayment')}
            </button>
          </div>
        </form>
      </div>
    );
  }

  return (
    <div className="dialog-overlay" role="dialog" aria-modal="true" onMouseDown={cancelOrClose}>
      <div className="dialog-card upgrade-modal" onMouseDown={(e) => e.stopPropagation()}>
        <div className="upgrade-modal__head">
          <div className="dialog-title">{t('upgrade.title')}</div>
          <button className="icon-btn" onClick={onClose} aria-label={t('common.close')} type="button">
            <CloseIcon size={18} />
          </button>
        </div>

        {podsEntry && <div className="upgrade-modal__banner">{t('upgrade.podsNotice')}</div>}
        {limitInfo && <div className="upgrade-modal__banner">{banner}</div>}

        {/* LIMIT_RESET: у Pro+ и админов есть одна акция сброса лимитов — показываем её прямо на
            экране тарифов, чтобы не искать в настройках, когда упёрся в лимит. */}
        {usage?.limitResetAvailable && onReset && (
          <div className="upgrade-reset">
            <div className="upgrade-reset__text">
              <div className="upgrade-reset__title">{t('limits.resetTitle')}</div>
              <div className="upgrade-reset__hint">{t('limits.resetHint')}</div>
            </div>
            <button className="dialog-btn upgrade-reset__btn" onClick={() => void onReset()} disabled={busy} type="button">
              {t('limits.resetButton')}
            </button>
          </div>
        )}

        <div className="upgrade-modal__plans">
          {PLANS.map((plan) => {
            // TIER_CURRENT: текущий тариф берём из снимка расхода (`usage.tier`), а не из ctaKey.
            // Раньше «Текущий план» висел на Free всегда, а купленный тариф всё равно предлагал
            // купить себя же. Сравнение без учёта регистра: сервер отдаёт имена SubscriptionTier.
            const hasPods = plan.id === 'Max' || plan.id === 'Ultra';
            const isCurrent = currentTier !== '' && plan.id.toLowerCase() === currentTier;
            return (
              <div key={plan.id} className={`upgrade-plan ${plan.highlight ? 'upgrade-plan--highlight' : ''}`}>
                <div className="upgrade-plan__name">{plan.name}</div>
                <div className="upgrade-plan__price">
                  {plan.priceRub > 0
                    ? t('upgrade.perMonth', { price: formatRub(plan.priceRub, lang) })
                    : formatRub(0, lang)}
                </div>
                <ul className="upgrade-plan__features">
                  {plan.featureKeys.map((key) => (
                    <li key={key} className="upgrade-plan__feature">
                      <CheckIcon size={14} /> {t(key)}
                    </li>
                  ))}
                  <li
                    className={`upgrade-plan__feature ${plan.coworkLocked ? 'upgrade-plan__feature--locked' : ''}`}
                  >
                    {plan.coworkLocked ? <LockMark /> : <CheckIcon size={14} />} {t(plan.coworkKey)}
                  </li>
                  <li
                    className={`upgrade-plan__feature ${plan.orchestraLocked ? 'upgrade-plan__feature--locked' : ''}`}
                  >
                    {plan.orchestraLocked ? <LockMark /> : <CheckIcon size={14} />}{' '}
                    {t(plan.orchestraLocked ? 'upgrade.features.orchestraLocked' : 'upgrade.features.orchestra')}
                  </li>
                  <li className={`upgrade-plan__feature ${hasPods ? '' : 'upgrade-plan__feature--locked'}`}>
                    {hasPods ? <CheckIcon size={14} /> : <LockMark />}
                    {' '}{t(hasPods ? 'upgrade.features.pods' : 'upgrade.features.podsLocked')}
                  </li>
                </ul>
                {isCurrent ? (
                  <div className="upgrade-plan__current">{t('upgrade.currentPlan')}</div>
                ) : plan.ctaKey ? (
                  <button
                    className="dialog-btn dialog-btn--primary upgrade-plan__cta"
                    onClick={() => choose(plan.id)}
                    disabled={busy}
                    type="button"
                  >
                    {t(plan.ctaKey)}
                  </button>
                ) : null}
              </div>
            );
          })}
        </div>

        {/* TOKEN_TOPUP: добавлено 2026-10-06 — разовая докупка токенов. Годового тарифа больше нет:
            продаём только месячные тарифы и токены. */}
        <div className="upgrade-tokens">
          <div className="upgrade-tokens__head">
            <div className="upgrade-tokens__title">{t('upgrade.tokensTitle')}</div>
            <span className="upgrade-tokens__note">{t('upgrade.tokensNote')}</span>
          </div>
          <div className="upgrade-tokens__row">
            <button
              className="dialog-btn upgrade-tokens__cta"
              onClick={() => choose('TokenCoder')}
              disabled={busy}
              type="button"
            >
              {t('upgrade.buyTokensCoder', { price: formatRub(TOKEN_PRICE_RUB, lang), amount: TOKEN_AMOUNT })}
            </button>
          </div>
        </div>

        {/* LEGAL_DOCS: добавлено 2026-09-25 — оплата Тарифа является акцептом Оферты, поэтому
            документы доступны прямо с экрана тарифов. Ссылки открываются в новой вкладке. */}
        <UpgradeLegalLinks />
      </div>
    </div>
  );
}

function UpgradeLegalLinks() {
  const { t } = useTranslation();
  return (
    <div className="legal-links">
      <p className="legal-links__note">{t('legal.acceptNote')}</p>
      <div className="legal-links__row">
        <a href={LEGAL_PATHS.offer} target="_blank" rel="noopener noreferrer">
          {t('legal.offerLink')}
        </a>
        <span aria-hidden="true">·</span>
        <a href={LEGAL_PATHS.refund} target="_blank" rel="noopener noreferrer">
          {t('legal.refundTitle')}
        </a>
        <span aria-hidden="true">·</span>
        <a href={LEGAL_PATHS.privacy} target="_blank" rel="noopener noreferrer">
          {t('legal.privacyTitle')}
        </a>
      </div>
    </div>
  );
}

/** Значок «не входит в тариф» — маленький прочерк вместо галочки, чтобы строку нельзя было
 *  принять за включённую возможность. */
function LockMark() {
  return (
    <svg width={14} height={14} viewBox="0 0 24 24" aria-hidden="true" className="upgrade-plan__lock">
      <path d="M5 12h14" stroke="currentColor" strokeWidth={2} strokeLinecap="round" fill="none" />
    </svg>
  );
}
