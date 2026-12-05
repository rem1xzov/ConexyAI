// ARTIFACT_SANDBOX: добавлено 2026-12-05 по находке аудита (Android-мост).
//
// Превью HTML/SVG-артефакта — недоверенный код (его пишет модель/пользователь) и живёт в
// <iframe sandbox srcdoc>. В браузере и десктопе фрейму нужен allow-scripts: иначе перестанут
// работать интерактивные превью (калькулятор, демо). На нативном Android скрипты опасны:
//
//  - Capacitor 7 регистрирует мост через WebMessageListener и сам отбрасывает сообщения не из
//    главного фрейма (isMainFrame). Но на legacy-WebView / при неудачной регистрации слушателя
//    библиотека откатывается на addJavascriptInterface("androidBridge"), а этот интерфейс виден
//    ЛЮБОМУ фрейму WebView, без проверки isMainFrame;
//  - OriginGuard нативной стороны проверяет только URL верхнего документа (webView.getUrl()),
//    а он в этом случае как раз https://conexyai.ru — то есть доверенный.
//
// Итог: JS артефакта в таком фрейме мог бы звать привилегированные инструменты телефона
// (PhoneAgentPlugin и т. п.) без обычного подтверждения. Поэтому на нативном Android артефакт
// рендерится вообще без скриптов, а статический HTML/SVG остаётся видимым.

import { isNativeAndroid } from './mobile';

/**
 * Значение атрибута `sandbox` для iframe с недоверенным HTML/SVG-артефактом.
 *
 * `''` — самый строгий sandbox: нет скриптов, форм, same-origin, навигации и попапов.
 * `'allow-scripts'` — прежнее поведение веба/десктопа.
 */
export function artifactSandbox(): string {
  return isNativeAndroid() ? '' : 'allow-scripts';
}
