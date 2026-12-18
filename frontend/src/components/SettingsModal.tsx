import { PluginServices } from './PluginServices';
import { useEffect, useMemo, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import type { Theme } from '../theme';
import {
  PREFERENCE_MAX_LENGTH,
  PREFERENCE_NAME_MAX_LENGTH,
  clearGitHubToken,
  clearMemory,
  deleteMemoryFact,
  getGitHubTokenStatus,
  getMcpServers,
  // MCP_OAUTH: авторизация MCP-сервера в браузере и её статус.
  getMcpOAuthStatus,
  startMcpOAuth,
  type McpOAuthStatus,
  getMemory,
  getPreferences,
  DEFAULT_UI_PREFERENCES,
  saveGitHubToken,
  saveMcpServers,
  savePreferences,
  saveUiPreferences,
  setMemoryEnabled,
  type MemoryFact,
  type UiPreferences,
  type UserPreferences,
} from '../api/userApi';
import {
  getDesktopClientInfo,
  // MOBILE_APP: ссылка на APK из последнего релиза
  getMobileClientInfo,
  // WEB_DEVICE: добавлено 2026-10-18
  getDeviceStatus,
  runQueuedTaskInSandbox,
  cancelQueuedTask,
  type DeviceStatus,
  issueDeviceKey,
  listDeviceKeys,
  revokeDeviceKey,
  type DeviceKey,
} from '../api/deviceApi';
import { getSubscriptionUsage } from '../api/conexyApi';
import { humanError } from '../utils/humanError';
import { useIsMobile } from '../hooks/useMediaQuery';
import { setPlainCode, usePlainCode } from '../utils/displayPrefs';
import { ConfirmDialog } from './Dialog';
import { TelegramConnect } from './TelegramConnect';
import { PaymentHistory } from './PaymentReceipts';
import { ChevronDownIcon, CloseIcon, DatabaseIcon, DownloadIcon, EyeIcon, EyeOffIcon, FileIcon, GearIcon, GitHubIcon, MonitorIcon, PhoneIcon, PlugIcon, SendIcon, ShieldIcon, TrashIcon, UserIcon } from './Icons';
import type { ChatSession } from '../types/chat';
// PHONE_AGENT: раздел «Телефон» — только в Android-приложении с плагином PhoneAgent.
import {
  isPhoneAgentAvailable,
  requestPhonePermission,
  refreshPhonePermissions,
  sendTestPhoneNotification,
  setPhoneAgentEnabled,
  usePhoneAgentState,
} from '../services/phoneAgent';
// USAGE_LIMITS_SECTION: добавлено 2026-10-01 — лимиты Flash/Pro переехали из кольца в настройки.
import type { SubscriptionUsage, McpServerInput } from '../types/api';
// LEGAL_DOCS: добавлено 2026-09-25 — правовые документы доступны всегда, в том числе из настроек.
import { LEGAL_PATHS } from './legal/LegalPage';
// MCP_OAUTH: внешняя ссылка открывается системным браузером в приложении и новой вкладкой в вебе.
import {
  checkMobileUpdate,
  currentAppVersion,
  installAppUpdate,
  isMobileApp,
  openExternalUrl,
  usesBrowserUpdateFallback,
  type AppUpdate,
} from '../utils/mobile';
import { triggerHaptic } from '../utils/haptics';

export type SettingsSection = 'general' | 'limits' | 'account' | 'payments' | 'personalization' | 'memory' | 'github' | 'mcp' | 'telegram' | 'desktop' | 'app' | 'phone';

// CHANGE_PASSWORD: добавлено 2026-11-21 — раздел «Аккаунт» в настройках: email и смена пароля
// с подтверждением текущим. Остальные сессии отзываются сервером, текущее устройство остаётся.
function AccountSection({
  email,
  onChangePassword,
  onLogoutAll,
}: {
  email?: string;
  onChangePassword?: (currentPassword: string, newPassword: string) => Promise<void>;
  onLogoutAll?: () => void;
}) {
  const { t } = useTranslation();
  const [current, setCurrent] = useState('');
  const [next, setNext] = useState('');
  const [confirm, setConfirm] = useState('');
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [saved, setSaved] = useState(false);

  const canSubmit = !saving && current.length > 0 && next.length >= 8 && next === confirm;

  async function submit() {
    setError(null);
    setSaved(false);
    if (next !== confirm) {
      setError(t('account.passwordMismatch'));
      return;
    }
    if (next.length < 8) {
      setError(t('account.passwordTooShort'));
      return;
    }
    if (!onChangePassword) {
      setError(t('account.passwordUnavailable'));
      return;
    }
    setSaving(true);
    try {
      await onChangePassword(current, next);
      setCurrent('');
      setNext('');
      setConfirm('');
      setSaved(true);
    } catch (err) {
      setError(err instanceof Error ? err.message : t('account.passwordError'));
    } finally {
      setSaving(false);
    }
  }

  return (
    <div className="settings-panel">
      <p className="settings-panel__intro">{t('account.intro')}</p>

      <div className="settings-field">
        <div className="settings-field__label">{t('account.emailLabel')}</div>
        <input className="dialog-input" type="email" value={email ?? ''} readOnly disabled />
      </div>

      <form
        onSubmit={(e) => {
          e.preventDefault();
          void submit();
        }}
      >
        <div className="settings-field">
          <label className="settings-field__label" htmlFor="account-current-password">
            {t('account.currentPassword')}
          </label>
          <input
            id="account-current-password"
            className="dialog-input"
            type="password"
            autoComplete="current-password"
            value={current}
            onChange={(e) => {
              setCurrent(e.target.value);
              setError(null);
              setSaved(false);
            }}
          />
        </div>

        <div className="settings-field">
          <label className="settings-field__label" htmlFor="account-new-password">
            {t('account.newPassword')}
          </label>
          <input
            id="account-new-password"
            className="dialog-input"
            type="password"
            autoComplete="new-password"
            value={next}
            onChange={(e) => {
              setNext(e.target.value);
              setError(null);
              setSaved(false);
            }}
          />
        </div>

        <div className="settings-field">
          <label className="settings-field__label" htmlFor="account-confirm-password">
            {t('account.confirmPassword')}
          </label>
          <input
            id="account-confirm-password"
            className="dialog-input"
            type="password"
            autoComplete="new-password"
            value={confirm}
            onChange={(e) => {
              setConfirm(e.target.value);
              setError(null);
              setSaved(false);
            }}
          />
        </div>

        <div className="settings-field__hint">{t('account.changePasswordHint')}</div>

        {error && (
          <div className="settings-error" role="alert">
            {error}
          </div>
        )}
        {saved && (
          <div className="settings-saved" role="status">
            {t('account.passwordChanged')}
          </div>
        )}

        <button className="dialog-btn dialog-btn--primary" type="submit" disabled={!canSubmit}>
          {saving ? t('account.savingPassword') : t('account.savePassword')}
        </button>
      </form>

      {/* SESSIONS: сервер хранит не список сессий, а версию токена, поэтому честно показываем
          только текущее устройство. «Выйти на всех» отзывает все выданные токены. */}
      <div className="settings-field account-sessions">
        <div className="settings-field__label">{t('account.sessionsTitle')}</div>
        <div className="settings-field__hint">{t('account.sessionsHint')}</div>
        <div className="account-session">
          <span className="account-session__dot" aria-hidden="true" />
          <div className="account-session__meta">
            <span className="account-session__device">{t('account.sessionCurrent')}</span>
            <span className="account-session__sub">{t('account.sessionCurrentHint')}</span>
          </div>
        </div>
        {onLogoutAll && (
          <button
            className="dialog-btn account-sessions__logout"
            type="button"
            onClick={onLogoutAll}
          >
            {t('account.logoutAll')}
          </button>
        )}
      </div>
    </div>
  );
}

interface SettingsModalProps {
  theme: Theme;
  language: string;
  onThemeChange: (theme: Theme) => void;
  onLanguageChange: (lang: string) => void;
  onClose: () => void;
  /** Section to open first (defaults to "general"). */
  initialSection?: SettingsSection;
  receiptOwnerId?: string | null;
  // USAGE_LIMITS_SECTION: снимок расхода для раздела «Лимиты» (может быть null, пока не загружен).
  usage?: SubscriptionUsage | null;
  // LIMIT_RESET: вызвать сброс всех лимитов (акция Pro+); при наличии кнопка показывается в разделе.
  onLimitsReset?: () => Promise<void> | void;
  // USER_NAME: сохранённые настройки — приветствие на старте обновляется без перезагрузки.
  onPreferencesSaved?: (prefs: UserPreferences) => void;
  // CHAT_HIDE: скрытые чаты живут только здесь — в «Общих».
  hiddenChats?: ChatSession[];
  onOpenHiddenChat?: (id: string) => void;
  onUnhideChat?: (id: string) => void;
  // CHANGE_PASSWORD: аккаунт — email и смена пароля с подтверждением текущим.
  email?: string;
  onChangePassword?: (currentPassword: string, newPassword: string) => Promise<void>;
  // UI_PREFERENCES: интерфейсные переключатели «Персонализации» и выход со всех устройств.
  uiPreferences?: UiPreferences;
  onUiPreferencesSaved?: (ui: UiPreferences) => void;
  onLogoutAll?: () => void;
}

// CHAT_HIDE: список скрытых чатов; нажатие открывает чат как обычный, «Показать» возвращает его в список.
function HiddenChatsSection({
  chats,
  onOpen,
  onUnhide,
}: {
  chats: ChatSession[];
  onOpen?: (id: string) => void;
  onUnhide?: (id: string) => void;
}) {
  const { t } = useTranslation();
  const [expanded, setExpanded] = useState(false);
  const lastActive = (s: ChatSession) =>
    s.messages.length > 0 ? s.messages[s.messages.length - 1].createdAt : s.createdAt;
  const sorted = [...chats].sort((a, b) => lastActive(b) - lastActive(a));

  return (
    <div className="settings-modal__section">
      <button
        type="button"
        className="hidden-chats__toggle"
        onClick={() => setExpanded((v) => !v)}
        aria-expanded={expanded}
      >
        <EyeOffIcon size={16} />
        <span className="hidden-chats__title">{t('hiddenChats.title')}</span>
        <span className="hidden-chats__count">{chats.length}</span>
        <ChevronDownIcon size={16} className={expanded ? 'rotate-180' : ''} />
      </button>
      {expanded && (
        sorted.length === 0 ? (
          <p className="hidden-chats__empty">{t('hiddenChats.empty')}</p>
        ) : (
          <ul className="hidden-chats__list">
            {sorted.map((s) => (
              <li key={s.id} className="hidden-chats__item">
                <button
                  type="button"
                  className="hidden-chats__open"
                  onClick={() => onOpen?.(s.id)}
                  title={t('hiddenChats.open')}
                >
                  <span className="hidden-chats__name">{s.title}</span>
                  <span className="hidden-chats__kind">
                    {t(s.kind === 'projects' ? 'sidebar.tabs.agent' : s.kind === 'students' ? 'sidebar.tabs.students' : 'sidebar.tabs.chat')}
                  </span>
                </button>
                <button
                  type="button"
                  className="hidden-chats__unhide"
                  onClick={() => onUnhide?.(s.id)}
                  title={t('sidebar.unhide')}
                  aria-label={t('sidebar.unhide')}
                >
                  <EyeIcon size={16} />
                </button>
              </li>
            ))}
          </ul>
        )
      )}
    </div>
  );
}

const THEMES: { value: Theme; key: string }[] = [
  { value: 'light', key: 'settings.themeLight' },
  { value: 'dark', key: 'settings.themeDark' },
  { value: 'system', key: 'settings.themeSystem' },
];

const LANGS: { value: string; key: string }[] = [
  { value: 'ru', key: 'settings.langRu' },
  { value: 'en', key: 'settings.langEn' },
];

const SECTIONS: { value: SettingsSection; key: string; Icon: typeof GearIcon }[] = [
  { value: 'general', key: 'prefs.tabGeneral', Icon: GearIcon },
  { value: 'limits', key: 'prefs.tabLimits', Icon: ShieldIcon },
  // CHANGE_PASSWORD: раздел «Аккаунт» — безопасность и смена пароля.
  { value: 'account', key: 'prefs.tabAccount', Icon: ShieldIcon },
  { value: 'payments', key: 'receipts.history', Icon: FileIcon },
  { value: 'personalization', key: 'prefs.tabPersonalization', Icon: UserIcon },
  { value: 'memory', key: 'memory.tab', Icon: DatabaseIcon },
  { value: 'github', key: 'settings.githubTab', Icon: GitHubIcon },
  { value: 'mcp', key: 'settings.mcpTab', Icon: PlugIcon },
  // TELEGRAM_LOGIN: личный Telegram — подключение и с сайта, и с телефона.
  { value: 'telegram', key: 'telegram.tab', Icon: SendIcon },
  { value: 'desktop', key: 'settings.desktopTab', Icon: MonitorIcon },
  { value: 'app', key: 'settings.appTab', Icon: DownloadIcon },
  { value: 'phone', key: 'phone.tab', Icon: PhoneIcon },
];

// MOBILE_APP: на телефоне раздел «Десктоп» бессмыслен (там exe для Windows), и вместо него
// показывается «Приложение» со ссылкой на APK. На ПК — наоборот.
const DESKTOP_UNSUITABLE = '(pointer: coarse), (max-width: 820px)';

// SETTINGS_GROUPS: iOS/Claude-style секции вместо одного длинного списка.
const SECTION_GROUPS: { key: string; values: SettingsSection[] }[] = [
  { key: 'settings.groupAccount', values: ['account', 'payments', 'limits', 'personalization', 'memory'] },
  { key: 'settings.groupIntegrations', values: ['github', 'mcp', 'telegram'] },
  { key: 'settings.groupApp', values: ['general', 'desktop', 'app', 'phone'] },
];

function desktopTabRelevant(): boolean {
  return typeof window.matchMedia === 'function' ? !window.matchMedia(DESKTOP_UNSUITABLE).matches : true;
}

function statusOf(e: unknown): number | undefined {
  return (e as { response?: { status?: number } })?.response?.status;
}

function errorCodeOf(e: unknown): string | undefined {
  const data = (e as { response?: { data?: unknown } })?.response?.data;
  if (data && typeof data === 'object' && typeof (data as { error?: unknown }).error === 'string') {
    return (data as { error: string }).error;
  }
  return undefined;
}

// ---------------------------------------------------------------------------------------------
// CUSTOM_INSTRUCTIONS: добавлено 2026-09-24 (ТЗ-2 §5, контракт C-7) — «Обо мне» и «Как ConexyAI
// должен отвечать». Оба поля подмешиваются сервером в системный промпт каждого режима.
// ---------------------------------------------------------------------------------------------

interface PersonalizationSectionProps {
  active: boolean;
  onDirtyChange: (dirty: boolean) => void;
  // USER_NAME: отдаём сохранённые настройки наверх, чтобы приветствие обновилось без перезагрузки.
  onSaved?: (prefs: UserPreferences) => void;
  // UI_PREFERENCES: интерфейсные тумблеры и их сохранение (отдельный PUT).
  ui: UiPreferences;
  onUiSaved?: (ui: UiPreferences) => void;
}

function PersonalizationSection({ active, onDirtyChange, onSaved, ui, onUiSaved }: PersonalizationSectionProps) {
  const { t } = useTranslation();
  // UI_PREFERENCES: локальная копия тумблеров — сохраняется сразу, без кнопки «Сохранить».
  const [uiState, setUiState] = useState<UiPreferences>(ui);
  const [uiSaving, setUiSaving] = useState(false);
  useEffect(() => {
    setUiState(ui);
  }, [ui]);

  async function toggleUi(key: keyof UiPreferences) {
    if (uiSaving) return;
    const previous = uiState;
    const next = { ...uiState, [key]: !uiState[key] };
    setUiState(next);
    setUiSaving(true);
    setSaveError(null);
    try {
      const saved = await saveUiPreferences(next);
      setUiState(saved);
      onUiSaved?.(saved);
    } catch (e) {
      setUiState(previous);
      setSaveError(t('prefs.saveError', { message: humanError(e, t) }));
    } finally {
      setUiSaving(false);
    }
  }
  // PLAIN_CODE: локальная настройка оформления — цветные «чипы» или обычный жирный белый текст.
  const plainCode = usePlainCode();
  const [loaded, setLoaded] = useState<UserPreferences | null>(null);
  // USER_NAME: имя — короткое однострочное поле, отдельно от свободных текстов.
  const [name, setName] = useState('');
  const [aboutMe, setAboutMe] = useState('');
  const [responseStyle, setResponseStyle] = useState('');
  const [loading, setLoading] = useState(false);
  const [loadError, setLoadError] = useState<string | null>(null);
  const [saving, setSaving] = useState(false);
  const [saveError, setSaveError] = useState<string | null>(null);
  const [savedAt, setSavedAt] = useState<number | null>(null);
  const requestedRef = useRef(false);

  async function load() {
    setLoading(true);
    setLoadError(null);
    try {
      const prefs = await getPreferences();
      setLoaded(prefs);
      setName(prefs.name);
      setAboutMe(prefs.aboutMe);
      setResponseStyle(prefs.responseStyle);
    } catch (e) {
      setLoadError(humanError(e, t));
    } finally {
      setLoading(false);
    }
  }

  // Loaded lazily, the first time the section is shown.
  useEffect(() => {
    if (active && !requestedRef.current) {
      requestedRef.current = true;
      void load();
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [active]);

  const dirty = loaded !== null && (name !== loaded.name || aboutMe !== loaded.aboutMe || responseStyle !== loaded.responseStyle);
  const tooLong = name.length > PREFERENCE_NAME_MAX_LENGTH
    || aboutMe.length > PREFERENCE_MAX_LENGTH
    || responseStyle.length > PREFERENCE_MAX_LENGTH;

  useEffect(() => {
    onDirtyChange(dirty);
  }, [dirty, onDirtyChange]);

  async function save() {
    if (!dirty || tooLong || saving) return;
    setSaving(true);
    setSaveError(null);
    setSavedAt(null);
    try {
      // UI_PREFERENCES: интерфейсные тумблеры сохраняются отдельным PUT, но при сохранении
      // текстов передаём текущее состояние, чтобы сервер вернул те же значения.
      const stored = await savePreferences({
        name,
        aboutMe,
        responseStyle,
        cursorTrail: uiState.cursorTrail,
        hideGetApp: uiState.hideGetApp,
        hideUsageRing: uiState.hideUsageRing,
      });
      setLoaded(stored);
      // Keep what the user sees in sync with what the server actually stored (it may trim).
      setName(stored.name);
      setAboutMe(stored.aboutMe);
      setResponseStyle(stored.responseStyle);
      setSavedAt(Date.now());
      // USER_NAME: сразу отдаём наверх, чтобы приветствие на старте уже было с новым именем.
      onSaved?.(stored);
    } catch (e) {
      if (statusOf(e) === 400 && errorCodeOf(e) === 'TOO_LONG') {
        setSaveError(t('prefs.tooLong', { max: PREFERENCE_MAX_LENGTH }));
      } else {
        setSaveError(t('prefs.saveError', { message: humanError(e, t) }));
      }
    } finally {
      setSaving(false);
    }
  }

  if (loading && !loaded) {
    return <p className="muted settings-panel__status">{t('common.loading')}</p>;
  }

  if (loadError && !loaded) {
    return (
      <div className="settings-error" role="alert">
        <span>
          {t('prefs.loadError')} {loadError}
        </span>
        <button className="dialog-btn" type="button" onClick={() => void load()}>
          {t('prefs.retry')}
        </button>
      </div>
    );
  }

  const fields: {
    id: string;
    label: string;
    hint: string;
    placeholder: string;
    value: string;
    set: (v: string) => void;
  }[] = [
    {
      id: 'prefs-about-me',
      label: t('prefs.aboutMe'),
      hint: t('prefs.aboutMeHint'),
      placeholder: t('prefs.aboutMePlaceholder'),
      value: aboutMe,
      set: setAboutMe,
    },
    {
      id: 'prefs-response-style',
      label: t('prefs.responseStyle'),
      hint: t('prefs.responseStyleHint'),
      placeholder: t('prefs.responseStylePlaceholder'),
      value: responseStyle,
      set: setResponseStyle,
    },
  ];

  return (
    <div className="settings-panel">
      <p className="settings-panel__intro">{t('prefs.intro')}</p>

      {/* USER_NAME: блок «Имя» — им подписывается приветствие на стартовом экране. */}
      <div className="settings-field">
        <label className="settings-field__label" htmlFor="prefs-name">
          {t('prefs.name')}
        </label>
        <div className="settings-field__hint" id="prefs-name-hint">
          {t('prefs.nameHint')}
        </div>
        <input
          id="prefs-name"
          className="dialog-input"
          type="text"
          value={name}
          placeholder={t('prefs.namePlaceholder')}
          maxLength={PREFERENCE_NAME_MAX_LENGTH}
          aria-describedby="prefs-name-hint"
          onChange={(e) => {
            setName(e.target.value);
            setSavedAt(null);
            setSaveError(null);
          }}
        />
      </div>

      {fields.map((f) => {
        const over = f.value.length > PREFERENCE_MAX_LENGTH;
        return (
          <div className="settings-field" key={f.id}>
            <label className="settings-field__label" htmlFor={f.id}>
              {f.label}
            </label>
            <div className="settings-field__hint" id={`${f.id}-hint`}>
              {f.hint}
            </div>
            <textarea
              id={f.id}
              className={`dialog-input settings-textarea ${over ? 'settings-textarea--over' : ''}`}
              value={f.value}
              placeholder={f.placeholder}
              rows={5}
              maxLength={PREFERENCE_MAX_LENGTH}
              aria-describedby={`${f.id}-hint ${f.id}-counter`}
              aria-invalid={over || undefined}
              onChange={(e) => {
                f.set(e.target.value);
                setSavedAt(null);
                setSaveError(null);
              }}
            />
            <div
              className={`settings-field__counter ${over ? 'settings-field__counter--over' : ''}`}
              id={`${f.id}-counter`}
              aria-live="polite"
            >
              {t('prefs.counter', { count: f.value.length, max: PREFERENCE_MAX_LENGTH })}
            </div>
          </div>
        );
      })}

      {saveError && (
        <div className="settings-error" role="alert">
          {saveError}
        </div>
      )}

      {/* PLAIN_CODE: оформление инлайн-кода и терминов — цветная обводка или просто жирный белый. */}
      <div className="memory-toggle settings-plain-code">
        <div className="memory-toggle__text">
          <div className="settings-field__label" id="prefs-plain-code-label">
            {t('prefs.plainCode')}
          </div>
          <div className="settings-field__hint" id="prefs-plain-code-hint">
            {t('prefs.plainCodeHint')}
          </div>
        </div>
        <button
          type="button"
          role="switch"
          aria-checked={plainCode}
          aria-labelledby="prefs-plain-code-label"
          aria-describedby="prefs-plain-code-hint"
          className={`settings-switch ${plainCode ? 'settings-switch--on' : ''}`}
          onClick={() => setPlainCode(!plainCode)}
        >
          <span className="settings-switch__thumb" />
        </button>
      </div>

      {/* UI_PREFERENCES: переключатели интерфейса из «Персонализации». След за курсором по
          умолчанию выключен; кнопку «Скачать приложение» и кольцо токенов можно скрыть. */}
      <div className="settings-field">
        <div className="settings-field__label">{t('prefs.interfaceTitle')}</div>
        <div className="settings-field__hint">{t('prefs.interfaceHint')}</div>
      </div>

      <div className="memory-toggle">
        <div className="memory-toggle__text">
          <div className="settings-field__label" id="prefs-cursor-trail-label">
            {t('prefs.cursorTrail')}
          </div>
          <div className="settings-field__hint" id="prefs-cursor-trail-hint">
            {t('prefs.cursorTrailHint')}
          </div>
        </div>
        <button
          type="button"
          role="switch"
          aria-checked={uiState.cursorTrail}
          aria-labelledby="prefs-cursor-trail-label"
          aria-describedby="prefs-cursor-trail-hint"
          className={`settings-switch ${uiState.cursorTrail ? 'settings-switch--on' : ''}`}
          disabled={uiSaving}
          onClick={() => void toggleUi('cursorTrail')}
        >
          <span className="settings-switch__thumb" />
        </button>
      </div>

      <div className="memory-toggle">
        <div className="memory-toggle__text">
          <div className="settings-field__label" id="prefs-hide-getapp-label">
            {t('prefs.hideGetApp')}
          </div>
          <div className="settings-field__hint" id="prefs-hide-getapp-hint">
            {t('prefs.hideGetAppHint')}
          </div>
        </div>
        <button
          type="button"
          role="switch"
          aria-checked={!uiState.hideGetApp}
          aria-labelledby="prefs-hide-getapp-label"
          aria-describedby="prefs-hide-getapp-hint"
          className={`settings-switch ${!uiState.hideGetApp ? 'settings-switch--on' : ''}`}
          disabled={uiSaving}
          onClick={() => void toggleUi('hideGetApp')}
        >
          <span className="settings-switch__thumb" />
        </button>
      </div>

      <div className="memory-toggle">
        <div className="memory-toggle__text">
          <div className="settings-field__label" id="prefs-hide-usage-label">
            {t('prefs.hideUsageRing')}
          </div>
          <div className="settings-field__hint" id="prefs-hide-usage-hint">
            {t('prefs.hideUsageRingHint')}
          </div>
        </div>
        <button
          type="button"
          role="switch"
          aria-checked={!uiState.hideUsageRing}
          aria-labelledby="prefs-hide-usage-label"
          aria-describedby="prefs-hide-usage-hint"
          className={`settings-switch ${!uiState.hideUsageRing ? 'settings-switch--on' : ''}`}
          disabled={uiSaving}
          onClick={() => void toggleUi('hideUsageRing')}
        >
          <span className="settings-switch__thumb" />
        </button>
      </div>

      <div className="settings-panel__footer">
        {savedAt && !dirty && <span className="settings-panel__saved">{t('prefs.saved')}</span>}
        <button
          className="dialog-btn dialog-btn--primary"
          type="button"
          onClick={() => void save()}
          disabled={!dirty || tooLong || saving}
        >
          {saving ? t('prefs.saving') : t('prefs.save')}
        </button>
      </div>
    </div>
  );
}

// ---------------------------------------------------------------------------------------------
// USER_MEMORY: добавлено 2026-09-24 (ТЗ-1 этап 2 §1, контракт C-7) — просмотр и очистка фактов,
// которые сервер сам извлекает из чатов, и выключатель памяти целиком.
// ---------------------------------------------------------------------------------------------

function MemorySection({ active }: { active: boolean }) {
  const { t, i18n } = useTranslation();
  const lang = i18n.resolvedLanguage ?? i18n.language;
  const [enabled, setEnabled] = useState(true);
  const [facts, setFacts] = useState<MemoryFact[] | null>(null);
  const [loading, setLoading] = useState(false);
  const [loadError, setLoadError] = useState<string | null>(null);
  const [actionError, setActionError] = useState<string | null>(null);
  const [togglePending, setTogglePending] = useState(false);
  const [deletingIds, setDeletingIds] = useState<Set<string>>(() => new Set());
  const [confirmClear, setConfirmClear] = useState(false);
  const [clearing, setClearing] = useState(false);
  const requestedRef = useRef(false);

  async function load() {
    setLoading(true);
    setLoadError(null);
    try {
      const state = await getMemory();
      setEnabled(state.enabled);
      setFacts(state.facts);
    } catch (e) {
      setLoadError(humanError(e, t));
    } finally {
      setLoading(false);
    }
  }

  useEffect(() => {
    if (active && !requestedRef.current) {
      requestedRef.current = true;
      void load();
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [active]);

  async function toggle() {
    if (togglePending) return;
    const next = !enabled;
    setEnabled(next); // optimistic; rolled back below if the server refuses
    setTogglePending(true);
    setActionError(null);
    try {
      await setMemoryEnabled(next);
    } catch (e) {
      setEnabled(!next);
      setActionError(t('memory.actionError', { message: humanError(e, t) }));
    } finally {
      setTogglePending(false);
    }
  }

  async function forget(fact: MemoryFact) {
    if (deletingIds.has(fact.id)) return;
    setDeletingIds((s) => new Set(s).add(fact.id));
    setActionError(null);
    try {
      await deleteMemoryFact(fact.id);
      setFacts((list) => (list ? list.filter((f) => f.id !== fact.id) : list));
    } catch (e) {
      if (statusOf(e) === 404) {
        // Already gone on the server — just drop it from the list.
        setFacts((list) => (list ? list.filter((f) => f.id !== fact.id) : list));
      } else {
        setActionError(t('memory.actionError', { message: humanError(e, t) }));
      }
    } finally {
      setDeletingIds((s) => {
        const n = new Set(s);
        n.delete(fact.id);
        return n;
      });
    }
  }

  async function clearAll() {
    setClearing(true);
    setActionError(null);
    try {
      await clearMemory();
      setFacts([]);
      setConfirmClear(false);
    } catch (e) {
      setConfirmClear(false);
      setActionError(t('memory.actionError', { message: humanError(e, t) }));
    } finally {
      setClearing(false);
    }
  }

  function formatDate(iso: string): string {
    const d = new Date(iso);
    if (!iso || Number.isNaN(d.getTime())) return '';
    try {
      return new Intl.DateTimeFormat(lang, { day: 'numeric', month: 'short', year: 'numeric' }).format(d);
    } catch {
      return d.toLocaleDateString();
    }
  }

  if (loading && facts === null) {
    return <p className="muted settings-panel__status">{t('common.loading')}</p>;
  }

  if (loadError && facts === null) {
    return (
      <div className="settings-error" role="alert">
        <span>
          {t('memory.loadError')} {loadError}
        </span>
        <button className="dialog-btn" type="button" onClick={() => void load()}>
          {t('memory.retry')}
        </button>
      </div>
    );
  }

  const list = facts ?? [];

  return (
    <div className="settings-panel">
      <div className="memory-toggle">
        <div className="memory-toggle__text">
          <div className="settings-field__label" id="memory-toggle-label">
            {t('memory.toggle')}
          </div>
          <p className="settings-panel__intro">{t('memory.intro')}</p>
        </div>
        <button
          type="button"
          role="switch"
          aria-checked={enabled}
          aria-labelledby="memory-toggle-label"
          className={`settings-switch ${enabled ? 'settings-switch--on' : ''}`}
          onClick={() => void toggle()}
          disabled={togglePending}
        >
          <span className="settings-switch__thumb" />
        </button>
      </div>

      <p className="memory-note">{t('memory.incognitoNote')}</p>
      {!enabled && <p className="memory-note memory-note--warn">{t('memory.disabledNote')}</p>}

      {actionError && (
        <div className="settings-error" role="alert">
          {actionError}
        </div>
      )}

      <div className="memory-list__head">
        <span className="settings-modal__label">{t('memory.count', { count: list.length })}</span>
        <button
          type="button"
          className="dialog-btn dialog-btn--danger-outline"
          onClick={() => setConfirmClear(true)}
          disabled={list.length === 0 || clearing}
        >
          {t('memory.clearAll')}
        </button>
      </div>

      {list.length === 0 ? (
        <div className="memory-empty">{t('memory.empty')}</div>
      ) : (
        <ul className="memory-list">
          {list.map((fact) => (
            <li key={fact.id} className="memory-fact">
              <div className="memory-fact__body">
                <div className="memory-fact__text">{fact.text}</div>
                {formatDate(fact.updatedAt || fact.createdAt) && (
                  <div className="memory-fact__date">
                    {t('memory.updatedAt', { date: formatDate(fact.updatedAt || fact.createdAt) })}
                  </div>
                )}
              </div>
              <button
                type="button"
                className="icon-btn memory-fact__delete"
                onClick={() => void forget(fact)}
                disabled={deletingIds.has(fact.id)}
                title={t('memory.forget')}
                aria-label={t('memory.forgetAria', { text: fact.text.slice(0, 80) })}
              >
                <TrashIcon size={15} />
              </button>
            </li>
          ))}
        </ul>
      )}

      {confirmClear && (
        <ConfirmDialog
          title={t('memory.clearTitle')}
          message={t('memory.clearMessage', { count: list.length })}
          confirmLabel={t('memory.clearConfirm')}
          danger
          busy={clearing}
          onConfirm={() => void clearAll()}
          onCancel={() => setConfirmClear(false)}
        />
      )}
    </div>
  );
}

// USER_INTEGRATIONS: добавлено 2026-10-10 — личный токен GitHub для агента теперь хранится на
// СЕРВЕРЕ (зашифрованным), а не в браузере: переживает смену устройства и доступен фоновым задачам.
// Доступен только владельцу и только как статус — сам токен сервер обратно не отдаёт.
function GitHubSection() {
  const { t } = useTranslation();
  const [token, setToken] = useState('');
  const [configured, setConfigured] = useState(false);
  const [loaded, setLoaded] = useState(false);
  const [saving, setSaving] = useState(false);
  const [saved, setSaved] = useState(false);
  const [error, setError] = useState<string | null>(null);

  function flashSaved() {
    setSaved(true);
    window.setTimeout(() => setSaved(false), 2000);
  }

  useEffect(() => {
    let cancelled = false;
    getGitHubTokenStatus()
      .then((value) => {
        if (!cancelled) {
          setConfigured(value);
          setLoaded(true);
        }
      })
      .catch(() => {
        if (!cancelled) setLoaded(true);
      });
    return () => {
      cancelled = true;
    };
  }, []);

  async function save() {
    const value = token.trim();
    if (!value) return;
    setSaving(true);
    setError(null);
    try {
      await saveGitHubToken(value);
      setConfigured(true);
      setToken('');
      flashSaved();
    } catch (e) {
      const code = (e as { response?: { data?: { error?: string } } })?.response?.data?.error;
      setError(code === 'TOKEN_REJECTED' ? t('settings.githubRejected') : t('settings.githubError'));
    } finally {
      setSaving(false);
    }
  }

  async function remove() {
    setSaving(true);
    setError(null);
    try {
      await clearGitHubToken();
      setConfigured(false);
      setToken('');
      flashSaved();
    } catch {
      setError(t('settings.githubError'));
    } finally {
      setSaving(false);
    }
  }

  return (
    <div className="settings-panel">
      <div className="settings-modal__section">
        <div className="settings-modal__label">{t('settings.githubLabel')}</div>
        {loaded && configured && <p className="settings-github__hint">{t('settings.githubStored')}</p>}
        <input
          className="dialog-input settings-github__input"
          type="password"
          name="conexy-github-token"
          autoComplete="new-password"
          spellCheck={false}
          placeholder={configured ? t('settings.githubReplacePlaceholder') : t('settings.githubPlaceholder')}
          value={token}
          onChange={(e) => setToken(e.target.value)}
        />
        <p className="settings-github__hint">{t('settings.githubHint')}</p>
        <div className="settings-github__actions">
          <button
            className="dialog-btn dialog-btn--primary"
            type="button"
            onClick={() => void save()}
            disabled={!token.trim() || saving}
          >
            {t('settings.githubSave')}
          </button>
          {configured && (
            <button className="dialog-btn" type="button" onClick={() => void remove()} disabled={saving}>
              {t('settings.githubClear')}
            </button>
          )}
          {saved && <span className="settings-github__saved">{t('settings.githubSaved')}</span>}
          {error && <span className="settings-github__error">{error}</span>}
        </div>
        <p className="settings-github__hint">
          <a href="https://github.com/settings/tokens" target="_blank" rel="noopener noreferrer">
            {t('settings.githubCreate')}
          </a>
        </p>
      </div>
    </div>
  );
}

// USER_INTEGRATIONS: личные MCP-серверы хранятся на СЕРВЕРЕ (URL и токен зашифрованы) — переживают
// смену устройства, а не только браузера.
// DESKTOP_AGENT: скачивание клиента, выпуск и отзыв ключей десктопа.
function DesktopSection({ active }: { active: boolean }) {
  const { t } = useTranslation();
  const [keys, setKeys] = useState<DeviceKey[]>([]);
  const [downloadUrl, setDownloadUrl] = useState<string | null>(null);
  const [version, setVersion] = useState<string | null>(null);
  const [tier, setTier] = useState<string | null>(null);
  const [name, setName] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [newKey, setNewKey] = useState<string | null>(null);
  const [copied, setCopied] = useState<string | null>(null);
  const [guideOpen, setGuideOpen] = useState(false);
  const requestedRef = useRef(false);

  async function reload() {
    try {
      setKeys(await listDeviceKeys());
    } catch {
      setError(t('settings.desktopError'));
    }
  }

  useEffect(() => {
    if (!active || requestedRef.current) return;
    requestedRef.current = true;
    void reload();
    getDesktopClientInfo()
      .then((info) => {
        setDownloadUrl(info.downloadUrl);
        setVersion(info.version);
      })
      .catch(() => undefined);
    getSubscriptionUsage()
      .then((usage) => setTier(usage.tier))
      .catch(() => undefined);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [active]);

  async function issue() {
    setBusy(true);
    setError(null);
    try {
      const issued = await issueDeviceKey(name.trim() || 'Desktop');
      setNewKey(issued.key);
      setName('');
      await reload();
    } catch (e) {
      setError(
        errorCodeOf(e) === 'DEVICE_KEY_LIMIT' ? t('settings.desktopLimit') : t('settings.desktopError'),
      );
    } finally {
      setBusy(false);
    }
  }

  async function revoke(id: string) {
    setBusy(true);
    setError(null);
    try {
      await revokeDeviceKey(id);
      await reload();
    } catch {
      setError(t('settings.desktopError'));
    } finally {
      setBusy(false);
    }
  }

  async function copy(text: string, id: string) {
    try {
      await navigator.clipboard.writeText(text);
      setCopied(id);
      window.setTimeout(() => setCopied(null), 2000);
    } catch {
      /* clipboard unavailable */
    }
  }

  const serverUrl = window.location.origin;
  const loginCmd = newKey ? `conexy login --url ${serverUrl} --key ${newKey}` : '';

  // GET_APP: одно поле «что копируем» = подпись + значение + своя кнопка. Раньше две кнопки стояли
  // рядом под обоими значениями, и было непонятно, что именно копирует каждая.
  function CopyField({ id, label, value }: { id: string; label: string; value: string }) {
    const done = copied === id;
    return (
      <div className="desktop-copy">
        <div className="desktop-copy__label">{label}</div>
        <div className="desktop-copy__row">
          <code className="desktop-copy__value">{value}</code>
          <button
            className={`dialog-btn desktop-copy__btn ${done ? 'desktop-copy__btn--done' : ''}`}
            type="button"
            onClick={() => void copy(value, id)}
          >
            {done ? `✓ ${t('settings.desktopCopied')}` : t('settings.desktopCopy')}
          </button>
        </div>
      </div>
    );
  }

  return (
    <div className="settings-panel">
      <div className="settings-modal__section">
        <div className="settings-modal__label">{t('settings.desktopTitle')}</div>
        <p className="settings-github__hint">{t('settings.desktopHint')}</p>
        <ol className="desktop-steps">
          <li>{t('settings.desktopStep1')}</li>
          <li>{t('settings.desktopStep2')}</li>
          <li>{t('settings.desktopStep3')}</li>
          <li>{t('settings.desktopStep4')}</li>
          <li>{t('settings.desktopStep5')}</li>
        </ol>
        {/* Без подписи exe и верификации Google пользователь видит предупреждения — объясняем их заранее. */}
        <button
          className="dialog-btn desktop-guide__toggle"
          type="button"
          aria-expanded={guideOpen}
          onClick={() => setGuideOpen((open) => !open)}
        >
          {guideOpen ? t('settings.desktopGuideHide') : t('settings.desktopGuide')}
        </button>
        {guideOpen && (
          <div className="desktop-guide">
            <h4>{t('settings.desktopGuideSmartscreenTitle')}</h4>
            <p>{t('settings.desktopGuideSmartscreenWhy')}</p>
            <ol className="desktop-steps">
              <li>{t('settings.desktopGuideSmartscreen1')}</li>
              <li>{t('settings.desktopGuideSmartscreen2')}</li>
              <li>{t('settings.desktopGuideSmartscreen3')}</li>
            </ol>
            <h4>{t('settings.desktopGuideAvTitle')}</h4>
            <ol className="desktop-steps">
              <li>{t('settings.desktopGuideAv1')}</li>
              <li>{t('settings.desktopGuideAv2')}</li>
              <li>{t('settings.desktopGuideAv3')}</li>
            </ol>
            <h4>{t('settings.desktopGuideGoogleTitle')}</h4>
            <p>{t('settings.desktopGuideGoogleWhy')}</p>
            <ol className="desktop-steps">
              <li>{t('settings.desktopGuideGoogle1')}</li>
              <li>{t('settings.desktopGuideGoogle2')}</li>
              <li>{t('settings.desktopGuideGoogle3')}</li>
              <li>{t('settings.desktopGuideGoogle4')}</li>
            </ol>
            <h4>{t('settings.desktopGuideSafetyTitle')}</h4>
            <ul className="desktop-steps">
              <li>{t('settings.desktopGuideSafety1')}</li>
              <li>{t('settings.desktopGuideSafety2')}</li>
              <li>{t('settings.desktopGuideSafety3')}</li>
            </ul>
          </div>
        )}
        {downloadUrl && (
          <a className="dialog-btn dialog-btn--primary" href={downloadUrl} download rel="noopener noreferrer">
            {t('settings.desktopDownload')}
            {version ? ` · v${version}` : ''}
          </a>
        )}
        {version && (
          <p className="settings-github__hint">
            {t('settings.desktopVersion')}: <strong>v{version}</strong>
          </p>
        )}
        {tier && (
          <p className="settings-github__hint">
            {t('settings.desktopTier')}: <strong>{tier}</strong>
          </p>
        )}
      </div>

      <div className="settings-modal__section">
        <div className="settings-modal__label">{t('settings.desktopKeys')}</div>
        <input
          className="dialog-input settings-github__input"
          type="text"
          maxLength={64}
          placeholder={t('settings.desktopKeyName')}
          value={name}
          onChange={(e) => setName(e.target.value)}
        />
        <div className="settings-github__actions">
          <button className="dialog-btn dialog-btn--primary" type="button" onClick={() => void issue()} disabled={busy}>
            {t('settings.desktopIssue')}
          </button>
          {error && <span className="settings-github__error">{error}</span>}
        </div>

        {newKey && (
          <div className="desktop-login">
            <p className="desktop-login__warn">{t('settings.desktopNewKey')}</p>

            <div className="desktop-login__way">
              <div className="desktop-login__way-title">{t('settings.desktopWayA')}</div>
              <p className="settings-github__hint">{t('settings.desktopWayAHint')}</p>
              <CopyField id="url" label={t('settings.desktopFieldUrl')} value={serverUrl} />
              <CopyField id="key" label={t('settings.desktopFieldKey')} value={newKey} />
              <p className="settings-github__hint">{t('settings.desktopWayANote')}</p>
            </div>

            <div className="desktop-login__way">
              <div className="desktop-login__way-title">{t('settings.desktopWayB')}</div>
              <p className="settings-github__hint">{t('settings.desktopWayBHint')}</p>
              <CopyField id="cmd" label={t('settings.desktopLoginCmd')} value={loginCmd} />
            </div>
          </div>
        )}

        {keys.length === 0 ? (
          <p className="settings-github__hint">{t('settings.desktopNoKeys')}</p>
        ) : (
          <ul style={{ listStyle: 'none', padding: 0, margin: '8px 0 0' }}>
            {keys.map((k) => (
              <li
                key={k.id}
                style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: 8, padding: '6px 0' }}
              >
                <span style={{ opacity: k.revoked ? 0.5 : 1 }}>
                  <strong>{k.name}</strong> <code>{k.keyPrefix}…</code>
                  <br />
                  <small>
                    {k.revoked
                      ? t('settings.desktopRevoked')
                      : k.lastUsedAt
                        ? `${t('settings.desktopLastUsed')}: ${new Date(k.lastUsedAt).toLocaleString()}`
                        : t('settings.desktopNeverUsed')}
                  </small>
                </span>
                {!k.revoked && (
                  <button className="dialog-btn" type="button" onClick={() => void revoke(k.id)} disabled={busy}>
                    {t('settings.desktopRevoke')}
                  </button>
                )}
              </li>
            ))}
          </ul>
        )}
      </div>

      <DeviceStatusSection active={active} />
    </div>
  );
}

// WEB_DEVICE: добавлено 2026-10-18 — работа на ПК из веба: как держать клиент в фоне, как
// добавить проекты, текущий статус ПК и очередь задач, ждущих подключения.
function DeviceStatusSection({ active }: { active: boolean }) {
  const { t } = useTranslation();
  const [status, setStatus] = useState<DeviceStatus | null>(null);
  const [busyTask, setBusyTask] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);

  async function reload() {
    try {
      setStatus(await getDeviceStatus());
    } catch {
      /* the status is optional here — the help text is still useful */
    }
  }

  useEffect(() => {
    if (!active) return;
    void reload();
    const timer = window.setInterval(() => void reload(), 15_000);
    return () => window.clearInterval(timer);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [active]);

  async function act(taskId: string, action: (id: string) => Promise<void>) {
    setBusyTask(taskId);
    setError(null);
    try {
      await action(taskId);
      await reload();
    } catch {
      setError(t('device.actionFailed'));
    } finally {
      setBusyTask(null);
    }
  }

  return (
    <div className="settings-modal__section">
      <div className="settings-modal__label">{t('device.settingsTitle')}</div>
      <p className="settings-github__hint">{t('device.settingsHint')}</p>
      <ul className="desktop-steps">
        <li>
          {t('device.helpDaemon')} <code>conexy daemon --install</code>
        </li>
        <li>
          {t('device.helpProjects')} <code>{t('device.helpProjectsCmd')}</code>
        </li>
      </ul>

      {status && (
        <p className="settings-github__hint device-status-line">
          <span className={`device-target__dot ${status.online ? 'device-target__dot--online' : ''}`} aria-hidden="true" />
          <strong>{status.name || t('device.unknownPc')}</strong>
          {' · '}
          {status.online ? t('device.online') : t('device.offline')}
          {status.os ? ` · ${status.os}` : ''}
          {status.projects.length > 0 && ` · ${t('device.projectsCount', { count: status.projects.length })}`}
        </p>
      )}

      {status && status.queued.length > 0 && (
        <>
          <div className="settings-modal__label">{t('device.queueTitle')}</div>
          <ul className="device-queue">
            {status.queued.map((q) => (
              <li key={q.taskId} className="device-queue__item">
                <span className="device-queue__text">
                  <span className="device-queue__prompt" title={q.prompt}>
                    {q.prompt}
                  </span>
                  <small>{new Date(q.createdAt).toLocaleString()}</small>
                </span>
                <button
                  className="dialog-btn"
                  type="button"
                  disabled={busyTask === q.taskId}
                  onClick={() => void act(q.taskId, runQueuedTaskInSandbox)}
                >
                  {t('device.runInSandbox')}
                </button>
                <button
                  className="dialog-btn"
                  type="button"
                  disabled={busyTask === q.taskId}
                  onClick={() => void act(q.taskId, cancelQueuedTask)}
                >
                  {t('common.cancel')}
                </button>
              </li>
            ))}
          </ul>
        </>
      )}
      {error && <span className="settings-github__error">{error}</span>}
    </div>
  );
}

// PHONE_AGENT: настройки «агента телефона»: переключатель, состояние связи, тест уведомлений, разрешения.
function PhoneSection() {
  const { t } = useTranslation();
  const { enabled, registered, info, permissions } = usePhoneAgentState();
  const [asking, setAsking] = useState(false);
  useEffect(() => { void refreshPhonePermissions().catch(() => undefined); }, [info?.widgetProtocol]);
  async function allowNotifications() {
    setAsking(true);
    try { await requestPhonePermission('notifications'); } catch { setTestResult('failed'); }
    finally { setAsking(false); }
  }
  const [testResult, setTestResult] = useState<'ok' | 'failed' | null>(null);

  async function testNotification() {
    setTestResult(null);
    const ok = await sendTestPhoneNotification(t('phone.testTitle'), t('phone.testBody'));
    setTestResult(ok ? 'ok' : 'failed');
  }

  return (
    <div className="settings-panel">
      <div className="memory-toggle">
        <div className="memory-toggle__text">
          <div className="settings-field__label" id="phone-toggle-label">
            {t('phone.toggle')}
          </div>
          <p className="settings-panel__intro">{info?.widgetProtocol === 1 ? t('phone.toggleHint') : t('phone.widgetsUnsupported')}</p>
          {/* PHONE_AGENT_MODELS: на Flash и Cowork телефонный агент не работает. */}
          <p className="settings-panel__intro">{t('phone.modelsOnly')}</p>
        </div>
        <button
          type="button"
          role="switch"
          aria-checked={info?.widgetProtocol === 1 && enabled}
          disabled={info?.widgetProtocol !== 1}
          aria-labelledby="phone-toggle-label"
          className={`settings-switch ${info?.widgetProtocol === 1 && enabled ? 'settings-switch--on' : ''}`}
          onClick={() => setPhoneAgentEnabled(!enabled)}
        >
          <span className="settings-switch__thumb" />
        </button>
      </div>

      <div className="settings-modal__section">
        <div className="settings-modal__label">{t('phone.statusTitle')}</div>
        <dl className="phone-status">
          <dt>{t('phone.server')}</dt>
          <dd className={registered ? 'chat-ok' : 'chat-warn'}>
            {registered ? t('phone.connected') : t('phone.disconnected')}
          </dd>
          <dt>{t('phone.device')}</dt>
          <dd>{[info?.manufacturer, info?.model].filter(Boolean).join(' ') || '—'}</dd>
          <dt>Android</dt>
          <dd>{info?.androidVersion ? `${info.androidVersion}${info.sdk ? ` (API ${info.sdk})` : ''}` : '—'}</dd>
          <dt>{t('phone.appVersion')}</dt>
          <dd>{info?.appVersion ? `v${info.appVersion}` : '—'}</dd>
        </dl>
        <div className="phone-status__actions">
          <button className="dialog-btn" type="button" onClick={() => void testNotification()}>
            {t('phone.testNotification')}
          </button>
          {permissions.notifications !== 'granted' && (
            <button className="dialog-btn" type="button" onClick={() => void allowNotifications()} disabled={asking}>
              {t('phone.enableNotifications')}
            </button>
          )}
        </div>
        {testResult === 'ok' && <p className="settings-github__hint">{t('phone.testSent')}</p>}
        {testResult === 'failed' && <span className="settings-github__error">{t('phone.testFailed')}</span>}
      </div>


    </div>
  );
}

// MOBILE_APP: раздел телефона — вместо «Десктопа» на мобилках. Здесь лежит свежий APK:
// ссылка берётся с сервера, а версия — из манифеста зеркала / последнего релиза на GitHub.
// UPDATE_BUTTON: в самом приложении здесь же показываем установленную версию и кнопку
// «Обновить приложение», когда доступна более новая сборка.
function AppSection({ active }: { active: boolean }) {
  const { t } = useTranslation();
  const [downloadUrl, setDownloadUrl] = useState<string | null>(null);
  const [version, setVersion] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [installed, setInstalled] = useState<string | null>(null);
  const [update, setUpdate] = useState<AppUpdate | null>(null);
  const [checking, setChecking] = useState(false);
  const [updating, setUpdating] = useState(false);
  const [updateNote, setUpdateNote] = useState<'started' | 'permission' | 'failed' | 'browser' | null>(null);
  const native = isMobileApp();
  const legacyUpdater = usesBrowserUpdateFallback(installed);
  const requestedRef = useRef(false);

  useEffect(() => {
    if (!active || requestedRef.current) return;
    requestedRef.current = true;
    getMobileClientInfo()
      .then((info) => {
        setDownloadUrl(info.downloadUrl);
        setVersion(info.version);
      })
      .catch(() => setError(t('settings.desktopError')));
    if (!native) return;
    setChecking(true);
    Promise.all([currentAppVersion(), checkMobileUpdate()])
      .then(([installedVersion, available]) => {
        setInstalled(installedVersion);
        setUpdate(available);
      })
      .catch(() => undefined)
      .finally(() => setChecking(false));
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [active]);

  async function applyUpdate() {
    if (!update || updating) return;
    setUpdating(true);
    setUpdateNote(null);
    setUpdateNote(await installAppUpdate(update));
    setUpdating(false);
  }

  return (
    <div className="settings-panel">
      <div className="settings-modal__section">
        <div className="settings-modal__label">{t('settings.appTitle')}</div>
        <p className="settings-github__hint">{t('settings.appHint')}</p>
        {native ? (
          <>
            {installed && (
              <p className="settings-github__hint">
                {t('settings.appInstalledVersion')}: <strong>v{installed}</strong>
              </p>
            )}
            {checking ? (
              <p className="settings-github__hint">{t('settings.appChecking')}</p>
            ) : update ? (
              <>
                <p className="settings-github__hint">{t('settings.appUpdateAvailable', { version: update.version })}</p>
                <button
                  type="button"
                  className="dialog-btn dialog-btn--primary"
                  onClick={() => void applyUpdate()}
                  disabled={updating}
                >
                  {updating
                    ? t('settings.appUpdating')
                    : legacyUpdater
                      ? t('settings.appUpdateButtonBrowser')
                      : t('settings.appUpdateButton')}
                </button>
                {legacyUpdater && <p className="settings-github__hint">{t('settings.appUpdateBrowserHint')}</p>}
                {updateNote === 'started' && <p className="settings-github__hint">{t('settings.appUpdateStarted')}</p>}
                {updateNote === 'browser' && <p className="settings-github__hint">{t('settings.appUpdateBrowser')}</p>}
                {updateNote === 'permission' && (
                  <p className="settings-github__hint">{t('settings.appUpdatePermission')}</p>
                )}
                {updateNote === 'failed' && (
                  <span className="settings-github__error">{t('settings.appUpdateError')}</span>
                )}
              </>
            ) : (
              <p className="settings-github__hint">{t('settings.appUpToDate')}</p>
            )}
            {error && <span className="settings-github__error">{error}</span>}
          </>
        ) : (
          <>
            <ol className="desktop-steps">
              <li>{t('settings.appStep1')}</li>
              <li>{t('settings.appStep2')}</li>
              <li>{t('settings.appStep3')}</li>
              <li>{t('settings.appStep4')}</li>
            </ol>
            {downloadUrl && (
              <a className="dialog-btn dialog-btn--primary" href={downloadUrl} rel="noopener noreferrer">
                {t('settings.appDownload')}
                {version ? ` · v${version}` : ''}
              </a>
            )}
            {version && (
              <p className="settings-github__hint">
                {t('settings.appVersion')}: <strong>v{version}</strong>
              </p>
            )}
            <p className="settings-github__hint">{t('settings.appUpdateHint')}</p>
            {error && <span className="settings-github__error">{error}</span>}
          </>
        )}
      </div>
    </div>
  );
}

function McpSection({ navigate }: { navigate: (section: SettingsSection) => void }) {
  const { t, i18n } = useTranslation();
  const [servers, setServers] = useState<McpServerInput[]>([]);
  const [loaded, setLoaded] = useState(false);
  const [dirty, setDirty] = useState(false);
  const [saving, setSaving] = useState(false);
  const [saved, setSaved] = useState(false);
  const [error, setError] = useState<string | null>(null);
  // MCP_OAUTH: статус авторизации по URL сервера и идущий запрос авторизации.
  const [authStatus, setAuthStatus] = useState<Record<string, McpOAuthStatus>>({});
  const [authorizing, setAuthorizing] = useState<number | null>(null);
  const [authError, setAuthError] = useState<string | null>(null);
  const lang = i18n.resolvedLanguage ?? i18n.language;

  const [query, setQuery] = useState('');
  const [manage, setManage] = useState(false);
  const loginUrlServer = useRef('');
  const [loginUrl, setLoginUrl] = useState('');
  const ru = lang.startsWith('ru');
  const plugins = [
    ['Linear', 'https://mcp.linear.app/mcp', 'Задачи и проекты', 'Issues and projects'],
    ['Sentry', 'https://mcp.sentry.dev/mcp', 'Ошибки и события', 'Errors and events'],
    ['Neon', 'https://mcp.neon.tech/mcp', 'Базы PostgreSQL', 'PostgreSQL databases'],
  ].filter(row => row.join(' ').toLowerCase().includes(query.trim().toLowerCase()));

  function flashSaved() {
    setSaved(true);
    window.setTimeout(() => setSaved(false), 2000);
  }

  // MCP_OAUTH: статус сервера нельзя получить по одному id — ключом служит адрес (host+path).
  async function refreshStatuses(list: McpServerInput[]) {
    const next: Record<string, McpOAuthStatus> = {};
    await Promise.all(
      list.map(async (server) => {
        if (!server.url) return;
        try {
          next[server.url] = await getMcpOAuthStatus(server.id ?? '', server.url);
        } catch {
          // Статус — подсказка, а не условие работы раздела: ошибку молча пропускаем.
        }
      }),
    );
    setAuthStatus(next);
    if (list.some(s => next[s.url]?.authorized && s.url === loginUrlServer.current)) setLoginUrl('');
  }

  useEffect(() => {
    let cancelled = false;
    getMcpServers()
      .then((list) => {
        if (!cancelled) {
          setServers(list);
          setLoaded(true);
          void refreshStatuses(list);
        }
      })
      .catch(() => {
        if (!cancelled) setError(ru ? 'Не удалось загрузить подключения' : 'Could not load connections');
      });
    return () => {
      cancelled = true;
    };
  }, []);

  // Авторизация идёт в другой вкладке/браузере: при возврате фокуса обновляем статус.
  useEffect(() => {
    function onFocus() {
      void refreshStatuses(servers);
    }
    document.addEventListener('visibilitychange', onFocus);
    window.addEventListener('focus', onFocus);
    return () => {
      document.removeEventListener('visibilitychange', onFocus);
      window.removeEventListener('focus', onFocus);
    };
  }, [servers]);

  function update(index: number, patch: Partial<McpServerInput>) {
    setServers((prev) => prev.map((s, i) => (i === index ? { ...s, ...patch } : s)));
    setDirty(true);
  }

  function add() {
    setServers((prev) => [...prev, { name: '', url: '', token: '' }]);
    setDirty(true);
  }

  function removeAt(index: number) {
    setServers((prev) => prev.filter((_, i) => i !== index));
    setDirty(true);
  }

  async function authorize(index: number, plugin?: McpServerInput) {
    // Open synchronously while the click still grants browser popup permission.
    const popup = isMobileApp() ? null : window.open('about:blank', '_blank');
    if (popup) popup.opener = null;
    setAuthorizing(index);
    setAuthError(null);
    setLoginUrl('');
    try {
      let server = servers[index];
      if (plugin) {
        const stored = await saveMcpServers([...servers, plugin]);
        setServers(stored);
        void refreshStatuses(stored);
        const added = stored.find(s => s.url === plugin.url);
        if (!added) throw new Error('MCP server was not saved');
        server = added;
      }
      const url = await startMcpOAuth(server.id ?? '', server.url);
      if (isMobileApp()) openExternalUrl(url);
      else if (popup && !popup.closed) popup.location.replace(url);
      else {
        loginUrlServer.current = server.url;
        setLoginUrl(url);
      }
    } catch (e) {
      popup?.close();
      const data = (e as { response?: { data?: { message?: string } } })?.response?.data;
      setAuthError(data?.message ?? t('settings.mcpAuthError'));
    } finally {
      setAuthorizing(null);
    }
  }

  function statusLabel(index: number): string {
    const status = authStatus[servers[index].url];
    if (!status?.authorized) return t('settings.mcpNotConnected');
    if (!status.expiresAt) return t('settings.mcpConnected');
    const date = new Date(status.expiresAt);
    if (Number.isNaN(date.getTime())) return t('settings.mcpConnected');
    return t('settings.mcpConnectedUntil', { date: date.toLocaleDateString(lang) });
  }

  async function save() {
    setSaving(true);
    setError(null);
    try {
      const stored = await saveMcpServers(servers);
      setServers(stored);
      setDirty(false);
      flashSaved();
      void refreshStatuses(stored);
    } catch (e) {
      // SEC_MCP_SSRF: сервер отклоняет непубличные адреса и объясняет причину — показываем её.
      const data = (e as { response?: { data?: { error?: string; message?: string } } })?.response?.data;
      setError(data?.error === 'MCP_URL_REJECTED' && data.message ? data.message : t('settings.mcpError'));
    } finally {
      setSaving(false);
    }
  }

  return (
    <div className="settings-panel">
      <div className="settings-modal__section">
        <div className="plugin-head">
          <strong>{ru ? 'Плагины' : 'Plugins'}</strong>
          <input type="search" value={query} onChange={e => setQuery(e.target.value)}
            aria-label={ru ? 'Искать плагины' : 'Search plugins'} placeholder={ru ? 'Искать плагины' : 'Search plugins'} />
          <button type="button" className="dialog-btn" disabled={dirty} onClick={() => setManage(!manage)} aria-expanded={manage}>
            {manage ? (ru ? 'Свернуть' : 'Collapse') : (ru ? 'Управлять' : 'Manage')} ({servers.length})
          </button>
        </div>
        <PluginServices ru={ru} query={query} hasRemote={plugins.length > 0} navigate={navigate} />
        {plugins.length > 0 && <div className="plugin-group">
        <h3>{ru ? 'MCP · Вход в браузере' : 'MCP · Browser sign-in'}</h3>
        <div className="plugin-grid">
          {plugins.map(([name, url, description, english]) => {
            const index = servers.findIndex(s => s.url.trim().replace(/\/$/, '') === url);
            const existing = servers[index];
            const connected = existing && existing.enabled !== false && authStatus[servers[index].url]?.authorized;
            const edit = connected || existing?.token || existing?.enabled === false;
            return <button type="button" key={url} className="plugin-card"
              disabled={!loaded || saving || dirty || authorizing !== null}
              onClick={() => edit ? setManage(true) : void authorize(index, existing ? undefined : { name, url, enabled: true })}>
              <img className="plugin-icon" alt="" src={'/plugins/' + name.toLowerCase() + '-icon.svg'} />
              <span><b>{name}</b><small>{connected ? statusLabel(index) : ru ? description : english}</small></span>
              <span aria-label={edit ? (ru ? 'Управлять' : 'Manage') : t('settings.mcpAuthorize')}>{edit ? '•••' : '+'}</span>
            </button>;
          })}
        </div>
        </div>}
        <div role="status">
          {authorizing !== null && (ru ? 'Открываем страницу входа…' : 'Opening sign-in page…')}
          {loginUrl && <a href={loginUrl} target="_blank" rel="noopener noreferrer">{t('settings.mcpAuthorize')} ↗</a>}
          {error && <span className="settings-github__error">{error}</span>}
          {authError && <span className="settings-github__error">{authError}</span>}
        </div>
        <fieldset className="plugin-settings" hidden={!manage} disabled={!loaded || saving || authorizing !== null}>
        <p className="settings-github__hint">{t('settings.mcpHint')}</p>
        {/* LOCAL_MCP: Google и stdio-серверы живут в десктопе — подсказка, где их искать. */}
        <p className="settings-github__hint">{t('settings.mcpDesktopHint')}</p>
        {loaded && servers.length === 0 && <p className="settings-github__hint">{t('settings.mcpEmpty')}</p>}
        {servers.map((server, index) => (
          <div key={index}>
            <div className="settings-mcp__row">
              <input
                className="dialog-input"
                name="conexy-mcp-name"
                autoComplete="off"
                placeholder={t('settings.mcpNamePlaceholder')}
                value={server.name ?? ''}
                onChange={(e) => update(index, { name: e.target.value })}
              />
              <input
                className="dialog-input"
                name="conexy-mcp-url"
                autoComplete="off"
                spellCheck={false}
                placeholder={t('settings.mcpUrlPlaceholder')}
                value={server.url}
                onChange={(e) => update(index, { url: e.target.value })}
              />
              <input
                className="dialog-input"
                type="password"
                name="conexy-mcp-token"
                autoComplete="new-password"
                spellCheck={false}
                placeholder={t('settings.mcpTokenPlaceholder')}
                value={server.token ?? ''}
                onChange={(e) => update(index, { token: e.target.value })}
              />
              <button className="dialog-btn" type="button" onClick={() => removeAt(index)} aria-label={t('settings.githubClear')}>
                <TrashIcon />
              </button>
            </div>
            {/* MCP_OAUTH: вход в браузере вместо ручного токена; статический токен выше имеет приоритет. */}
            <div className="settings-mcp__row">
              <button
                className="dialog-btn"
                type="button"
                disabled={!server.url || dirty || !!server.token}
                onClick={() => void authorize(index)}
              >
                {t('settings.mcpAuthorize')}
              </button>
              <span className="settings-github__hint">{statusLabel(index)}</span>
            </div>
          </div>
        ))}
        <div className="settings-github__actions">
          <button className="dialog-btn" type="button" onClick={add}>
            {t('settings.mcpAdd')}
          </button>
          <button className="dialog-btn dialog-btn--primary" type="button" onClick={() => void save()} disabled={!dirty || saving}>
            {t('settings.mcpSave')}
          </button>
          {saved && <span className="settings-github__saved">{t('settings.mcpSaved')}</span>}
        </div>
        </fieldset>
      </div>
    </div>
  );
}

export function SettingsModal({
  theme,
  language,
  onThemeChange,
  onLanguageChange,
  onClose,
  initialSection = 'general',
  receiptOwnerId,
  usage = null,
  onLimitsReset,
  onPreferencesSaved,
  hiddenChats = [],
  onOpenHiddenChat,
  onUnhideChat,
  email,
  onChangePassword,
  uiPreferences = DEFAULT_UI_PREFERENCES,
  onUiPreferencesSaved,
  onLogoutAll,
}: SettingsModalProps) {
  const { t } = useTranslation();
  const [section, setSection] = useState<SettingsSection>(initialSection);
  // MOBILE_APP: на телефоне показываем «Приложение» вместо «Десктоп» (и наоборот на ПК).
  const showDesktopTab = useMemo(() => desktopTabRelevant(), []);
  const visibleSections = useMemo(
    () =>
      SECTIONS.filter((s) =>
        s.value === 'desktop'
          ? showDesktopTab
          : s.value === 'app'
            ? !showDesktopTab
            : s.value === 'phone'
              ? isPhoneAgentAvailable()
              : s.value !== 'payments' || Boolean(receiptOwnerId),
      ),
    [showDesktopTab, receiptOwnerId],
  );
  const [prefsDirty, setPrefsDirty] = useState(false);
  const [confirmDiscard, setConfirmDiscard] = useState(false);
  // SETTINGS_SHELL: на телефоне сначала список разделов, потом сам раздел (как в приложении).
  const narrow = useIsMobile();
  const [mobilePane, setMobilePane] = useState<'nav' | 'body'>(initialSection === 'general' ? 'nav' : 'body');

  // Closing with unsaved personalization edits asks first instead of silently dropping them.
  function requestClose() {
    if (prefsDirty) {
      setConfirmDiscard(true);
      return;
    }
    onClose();
  }

  return (
    <>
      <div className="dialog-overlay" onMouseDown={requestClose}>
        <div
          className="dialog-card settings-modal settings-modal--wide"
          role="dialog"
          aria-modal="true"
          aria-label={t('settings.title')}
          onMouseDown={(e) => e.stopPropagation()}
        >
          <div className="settings-modal__head">
            {narrow && mobilePane === 'body' ? (
              <button
                className="icon-btn"
                onClick={() => setMobilePane('nav')}
                aria-label={t('common.back')}
                type="button"
              >
                <ChevronDownIcon size={18} className="rotate-90" />
              </button>
            ) : null}
            <div className="dialog-title">
              {narrow && mobilePane === 'body'
                ? t(SECTIONS.find((s) => s.value === section)?.key ?? 'settings.title')
                : t('settings.title')}
            </div>
            <button className="icon-btn" onClick={requestClose} aria-label={t('common.close')} type="button">
              <CloseIcon size={18} />
            </button>
          </div>

          <div
            className={`settings-shell${narrow ? ' settings-shell--narrow' : ''}${narrow && mobilePane === 'body' ? ' settings-shell--detail' : ''}`}
          >
            <nav className="settings-nav" role="tablist">
              {SECTION_GROUPS.map((group) => {
                const items = group.values
                  .map((value) => visibleSections.find((s) => s.value === value))
                  .filter((s): s is NonNullable<typeof s> => Boolean(s));
                if (items.length === 0) return null;
                return (
                  <div className="settings-group" key={group.key}>
                    <div className="settings-group__label">{t(group.key)}</div>
                    <div className="settings-group__card">
                      {items.map((s) => (
                        <button
                          key={s.value}
                          role="tab"
                          aria-selected={section === s.value}
                          className={`settings-nav__item${section === s.value ? ' is-active' : ''}`}
                          onClick={() => {
                            triggerHaptic('selection');
                            setSection(s.value);
                            if (narrow) setMobilePane('body');
                          }}
                          type="button"
                        >
                          <s.Icon size={18} className="settings-nav__icon" />
                          <span className="settings-nav__label">{t(s.key)}</span>
                          <ChevronDownIcon size={16} className="settings-nav__chev" />
                        </button>
                      ))}
                    </div>
                  </div>
                );
              })}
            </nav>

            <div className="settings-modal__body">
            <div hidden={section !== 'general'}>
              <div className="settings-panel">
                <div className="settings-modal__section">
                  <div className="settings-modal__label">{t('settings.theme')}</div>
                  <div className="settings-modal__segmented">
                    {THEMES.map((th) => (
                      <button
                        key={th.value}
                        className={`settings-seg ${theme === th.value ? 'settings-seg--active' : ''}`}
                        onClick={() => onThemeChange(th.value)}
                        type="button"
                      >
                        {t(th.key)}
                      </button>
                    ))}
                  </div>
                </div>

                <div className="settings-modal__section">
                  <div className="settings-modal__label">{t('settings.language')}</div>
                  <div className="settings-modal__segmented">
                    {LANGS.map((l) => (
                      <button
                        key={l.value}
                        className={`settings-seg ${language === l.value ? 'settings-seg--active' : ''}`}
                        onClick={() => onLanguageChange(l.value)}
                        type="button"
                      >
                        {t(l.key)}
                      </button>
                    ))}
                  </div>
                </div>

                <HiddenChatsSection chats={hiddenChats} onOpen={onOpenHiddenChat} onUnhide={onUnhideChat} />

                {/* LEGAL_DOCS: добавлено 2026-09-25 — документы должны быть доступны пользователю
                    в любой момент, а не только при регистрации и оплате. */}
                <div className="settings-modal__section">
                  <div className="settings-modal__label">{t('legal.section')}</div>
                  <div className="legal-links__row legal-links__row--stacked">
                    <a href={LEGAL_PATHS.privacy} target="_blank" rel="noopener noreferrer">
                      {t('legal.privacyTitle')}
                    </a>
                    <a href={LEGAL_PATHS.offer} target="_blank" rel="noopener noreferrer">
                      {t('legal.offerLink')}
                    </a>
                    <a href={LEGAL_PATHS.refund} target="_blank" rel="noopener noreferrer">
                      {t('legal.refundTitle')}
                    </a>
                  </div>
                </div>
              </div>
            </div>

            {/* Sections stay mounted (only hidden) so switching tabs never drops typed text. */}
            <div hidden={section !== 'limits'}>
              <LimitsSection usage={usage} onReset={onLimitsReset} />
            </div>

            <div hidden={section !== 'account'}>
              <AccountSection email={email} onChangePassword={onChangePassword} onLogoutAll={onLogoutAll} />
            </div>

            {section === 'payments' && receiptOwnerId && <PaymentHistory key={receiptOwnerId} />}

            <div hidden={section !== 'personalization'}>
              <PersonalizationSection
                active={section === 'personalization'}
                onDirtyChange={setPrefsDirty}
                onSaved={onPreferencesSaved}
                ui={uiPreferences}
                onUiSaved={onUiPreferencesSaved}
              />
            </div>

            <div hidden={section !== 'memory'}>
              <MemorySection active={section === 'memory'} />
            </div>

            <div hidden={section !== 'github'}>
              <GitHubSection />
            </div>

            <div hidden={section !== 'mcp'}>
              <McpSection navigate={setSection} />
            </div>

            <div hidden={section !== 'telegram'}>
              <TelegramConnect />
            </div>

            <div hidden={section !== 'desktop'}>
              <DesktopSection active={section === 'desktop'} />
            </div>

            <div hidden={section !== 'app'}>
              <AppSection active={section === 'app'} />
            </div>

            {isPhoneAgentAvailable() && (
              <div hidden={section !== 'phone'}>
                <PhoneSection />
              </div>
            )}
            </div>
          </div>
        </div>
      </div>

      {confirmDiscard && (
        <ConfirmDialog
          title={t('prefs.discardTitle')}
          message={t('prefs.discardMessage')}
          confirmLabel={t('prefs.discard')}
          danger
          onConfirm={() => {
            setConfirmDiscard(false);
            onClose();
          }}
          onCancel={() => setConfirmDiscard(false)}
        />
      )}
    </>
  );
}

// USAGE_LIMITS_SECTION: добавлено 2026-10-01
//
// Лимиты Flash и Pro уехали из кольца в настройки: там для них достаточно простой линии
// «израсходовано / дано» (как в Gemini), а кольцо теперь показывает только агентские пулы.
function formatLimitCount(n: number): string {
  if (n >= 1_000_000) return `${(n / 1_000_000).toFixed(1).replace(/\.0$/, '')}M`;
  if (n >= 1_000) return `${Math.round(n / 1000)}k`;
  return String(n);
}

// Бэкенд отдаёт админам лимит как long.MaxValue; такое число в JS теряет точность — всё выше 1e15
// показываем как «∞».
const INFINITE_LIMIT = 1e15;

function LimitsSection({ usage, onReset }: { usage: SubscriptionUsage | null; onReset?: () => Promise<void> | void }) {
  const { t, i18n } = useTranslation();
  // LIMIT_RESET: подтверждение и состояние запроса для кнопки сброса лимитов (акция Pro+).
  const [confirmReset, setConfirmReset] = useState(false);
  const [resetting, setResetting] = useState(false);

  if (!usage) {
    return (
      <div className="settings-panel">
        <div className="settings-modal__section">
          <div className="settings-modal__label">{t('limits.title')}</div>
          <p className="limits-intro">{t('limits.loading')}</p>
        </div>
      </div>
    );
  }

  const lang = i18n.resolvedLanguage ?? i18n.language;
  const formatDate = (iso: string) => {
    const d = new Date(iso);
    if (Number.isNaN(d.getTime())) return iso;
    return d.toLocaleDateString(lang === 'en' ? 'en-US' : 'ru-RU', { day: '2-digit', month: '2-digit', year: 'numeric' });
  };

  const rows = [
    { key: 'agent', label: t('limits.agent'), used: usage.agentUsed, limit: usage.agentLimit, resetsAt: usage.agentResetsAt },
    ...(usage.coworkLimit > 0
      ? [{ key: 'cowork', label: t('limits.cowork'), used: usage.coworkUsed, limit: usage.coworkLimit, resetsAt: usage.coworkResetsAt }]
      : []),
    { key: 'flash', label: t('limits.flash'), used: usage.flashUsed, limit: usage.flashLimit, resetsAt: usage.flashResetsAt },
    { key: 'pro', label: t('limits.pro'), used: usage.proUsed, limit: usage.proLimit, resetsAt: usage.proResetsAt },
  ];

  return (
    <div className="settings-panel">
      <div className="settings-modal__section">
        <div className="settings-modal__label">{t('limits.title')}</div>
        <p className="limits-intro">{t('limits.intro')}</p>
      </div>

      <div className="limits-cards">
        {rows.map((r) => {
          const infinite = r.limit >= INFINITE_LIMIT;
          const pct = infinite || r.limit <= 0 ? 0 : Math.min(100, (r.used / r.limit) * 100);
          return (
            <div key={r.key} className="limits-card">
              <div className="limits-card__head">
                <span className="limits-card__title">{r.label}</span>
                <span className="limits-card__pct">
                  {infinite ? t('limits.unlimited') : t('limits.used', { percent: Math.round(pct) })}
                </span>
              </div>
              <div className="limits-card__bar">
                <div className="limits-card__fill" style={{ width: `${pct}%` }} />
              </div>
              <div className="limits-card__meta">
                <span>{formatLimitCount(r.used)} / {infinite ? '∞' : formatLimitCount(r.limit)}</span>
                <span>{t('limits.resets', { date: formatDate(r.resetsAt) })}</span>
              </div>
            </div>
          );
        })}
      </div>

      {/* LIMIT_RESET: акция сброса доступна (Pro+) и ещё не израсходована. */}
      {usage.limitResetAvailable && onReset && (
        <div className="settings-modal__section limits-reset">
          <div className="settings-modal__label">{t('limits.resetTitle')}</div>
          <p className="limits-intro">{t('limits.resetHint')}</p>
          <button
            className="admin-btn limits-reset__btn"
            type="button"
            disabled={resetting}
            onClick={() => setConfirmReset(true)}
          >
            {t('limits.resetButton')}
          </button>
        </div>
      )}

      {confirmReset && (
        <ConfirmDialog
          title={t('limits.resetConfirmTitle')}
          message={t('limits.resetConfirm')}
          confirmLabel={t('limits.resetButton')}
          busy={resetting}
          onConfirm={() => {
            setConfirmReset(false);
            setResetting(true);
            void Promise.resolve(onReset?.()).finally(() => setResetting(false));
          }}
          onCancel={() => setConfirmReset(false)}
        />
      )}
    </div>
  );
}
