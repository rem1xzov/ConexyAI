# Мобильное приложение (Android)

APK — обёртка Capacitor вокруг веб-клиента. Логика, авторизация и SignalR остаются в вебе;
нативное здесь только окно, сплэш и стандартный Android-бэкстек.

## Первая версия грузит прод-сайт

В `capacitor.config.ts` стоит `server.url = 'https://conexyai.ru'`. Это сделано осознанно:
cookie сессии, `Authorization` и `/hubs/conexy` остаются same-origin, и сервер менять не нужно.
Именно поэтому в CORS сервера сейчас нет origin приложения — и не требуется.

Переход на локальные ассеты (старт без сети, никакой загрузки HTML при каждом запуске)
возможен позже и требует двух шагов:

1. в `Program.cs` добавить origin приложения (`https://localhost` для Capacitor) в политику
   `AllowFrontend` **с credentials**;
2. убрать `server.url` из `capacitor.config.ts` и пересобрать APK — тогда UI поедет из
   `dist`, а запросы пойдут на прод по абсолютному адресу. Для этого в `api/client.ts`
   нужно будет подставить base URL вместо относительного `/api`.

## Вписывание в экран

- `android.adjustMarginsForEdgeToEdge: 'force'` — Android 15 рисует приложение под статус-баром и
  полосой навигации; без этого низ с полем ввода и верх с шапкой уезжали за экран.

## Вход в аккаунт

Google запрещает OAuth внутри WebView («This browser or app may not be secure»), поэтому вход
через GitHub (и Google внутри него) в приложении шёл в системном браузере, а cookie оставалась
там. Теперь сессия возвращается приложению одноразовым кодом:

1. кнопка в приложении открывает `/api/auth/mobile?redirect=conexy.app://auth` в системном
   браузере (`@capacitor/browser`);
2. если в этом браузере уже есть сессия сайта, OAuth не запускается вообще — код выдаётся сразу;
   иначе идёт обычный GitHub OAuth;
3. после входа сервер отдаёт страницу, которая открывает `conexy.app://auth?code=…`;
4. приложение ловит ссылку (`appUrlOpen`), меняет код на JWT (`POST /api/auth/handoff`) и
   сохраняет сессию.

Код живёт 2 минуты и удаляется при первом использовании. `redirect` принимается только точным
значением `conexy.app://auth` — иначе это был бы открытый редирект с токеном.

## Голосовой ввод

В Android WebView нет Web Speech API: `window.SpeechRecognition` там отсутствует, поэтому кнопка
микрофона отвечала «не поддерживается» при любых разрешениях. Распознаёт нативный
`SpeechInputPlugin` (`android.speech.SpeechRecognizer`):

- `start({ lang })` запускает сессию, текст приходит событием `result` (`{ text, isFinal }`),
  конец сессии — `end`, ошибки — `error` с кодом в терминах Web Speech API;
- `stop()` даёт договорить последнюю фразу, `cancel()` рвёт сразу;
- прокрутка сессий (склейка по перекрытию, перенос текста в общий транскрипт, перезапуск после
  паузы) живёт в `InputBar` и общая для браузерного и нативного путей;
- `RECORD_AUDIO` запрашивается через Capacitor (`alias = "microphone"`).

На сайте всё работает через браузерный `SpeechRecognition`: `nativeSpeech()` в `utils/mobile.ts`
возвращает null, когда приложения нет.

### Повторы и запасное серверное распознавание

Раньше любой сбой распознавателя показывался фатальным баннером, и диктовка на этом заканчивалась:
в Edge/корпоративной сети — «не удалось связаться с сервисом, проверьте интернет», в приложении —
«не удалось запустить голосовой ввод», хотя текст уже был вставлен. Теперь ошибки разделены на
временные и терминальные.

**Браузер (сайт и мобильный веб).** Стриминговый `SpeechRecognition` остаётся основным путём.
`network`, `audio-capture`, `aborted`, пустые сессии и неудачный `start` — временные: сессия тихо
перезапускается с паузой 400–800 мс (счётчик сбрасывается на первом результате). У браузера одна
тихая попытка: второй сбой подряд (или отсутствие `SpeechRecognition`) сразу включает запасной
путь — каждая попытка стриминга занимает секунды, и пользователь уже говорит. Запасной путь
(общий для браузера и Android):
`getUserMedia` + `MediaRecorder` пишут микрофон, VAD (AnalyserNode) останавливает запись после
~1,6 с тишины (жёсткий предел — 45 с), аудио конвертируется в 16 кГц mono PCM16 LE и уходит в
`POST /api/speech/recognize`. Пока сервер думает, кнопка показывает «Распознаю…». Распознанный
текст вливается в композер той же склейкой по перекрытию (`mergeTranscript`), поэтому повторные
слова не дублируются. Если диктовка уже принесла текст, временный сбой вообще не показывает
баннер — пользователь просто продолжает работу.

**Android-приложение.** Нативное распознавание сохраняется (оно стримит и работает). Если сессия
уже дала текст, ошибка `permission`/`busy`/`network`/`server` больше не показывается: текст
переносится в композер, сессия закрывается тихо. Если текста нет, на ошибках `server`/`network`
(а также после трёх подряд пустых сессий) один раз пробуется тот же запасной путь — запись через
`getUserMedia` (в WebView уже есть `RECORD_AUDIO`) и распознавание на сервере. Только если и это
не вышло, показывается честное «распознавание недоступно на сервере».

Серверный эндпоинт не требует внешних ключей: распознаёт локальный Whisper на сервере. Если он
выключен или не отвечает, клиент честно сообщает, что распознавание недоступно, и не выдаёт это
за проблему с интернетом пользователя. Запасной путь медленнее стриминга: запись заканчивается
после паузы, плюс время на распознавание на сервере (заметно дольше на CPU).

## Артефакты и мост: почему на Android нет скриптов

Превью HTML/SVG-артефакта показывает код модели в `<iframe sandbox srcdoc>` (`ArtifactPanel`).
На сайте и в десктопе sandbox = `allow-scripts`: интерактивные превью работают, а без
`allow-same-origin` документ получает «opaque» origin и не видит ни токен, ни localStorage, ни
DOM приложения.

На нативном Android скрипты артефакта **выключены** (`sandbox=""`): статический HTML/SVG
рисуется, JS не выполняется. Решение принимает `utils/artifactSandbox.ts`. Причина — мост
Capacitor доступен не только главному фрейму:

- Capacitor 7 регистрирует `androidBridge` через `WebMessageListener` и сам отбрасывает сообщения
  не из главного фрейма (`isMainFrame`);
- если `WebViewFeature.WEB_MESSAGE_LISTENER` недоступен (старый WebView) или
  `addWebMessageListener` бросил исключение, `MessageHandler` откатывается на
  `addJavascriptInterface("androidBridge")` — этот интерфейс видит **любой** фрейм WebView;
- `OriginGuard` проверяет только URL верхнего документа (`WebView.getUrl()`), а он в этом случае
  как раз `https://conexyai.ru`, то есть доверенный.

Итог: JS артефакта мог бы звать привилегированные плагины (`PhoneAgent` — инструменты телефона,
`ApkUpdater` — установка APK, `SpeechInput` — микрофон, `FileOpener` — файлы) без обычного
подтверждения. Поэтому защита двухслойная:

1. фронт на нативном Android не даёт артефакту исполняться вообще — это основная защита;
2. `MainActivity.isSecureBridgeAvailable()` регистрирует привилегированные локальные плагины
   только если мост реально использует `WebMessageListener` (поддержка фичи И выключенный
   `android.useLegacyBridge`; загруженный `CapConfig` передаётся Bridge, чтобы проверка и реальный
   режим не разошлись). В режиме legacy-моста плагины не регистрируются, и на телефоне остаются
   веб-функции — это осознанный fail-closed, а не регрессия;
3. `OriginGuard` по-прежнему отсекает вызовы со страниц чужого сайта, но фрейм он различить не
   может: callback'и Capacitor не передают в плагин ни origin, ни признак главного фрейма. Поэтому
   проверка фрейма живёт на уровне регистрации плагинов, а не в нём.

Остаточный риск: если `addWebMessageListener` бросит исключение уже после успешной проверки
(сейчас правила origin'ов валидны, так что этого не происходит), Capacitor уйдёт в fallback уже
с зарегистрированными плагинами — эту дыру закрывает пункт 1.

## Обновления

При старте приложение сверяет `versionName` сборки с манифестом зеркала
`https://conexyai.ru/downloads/mobile.json`:
`{ "version": "1.0.9", "url": "https://conexyai.ru/downloads/conexy-1.0.9.apk", "updateUrl": "https://github.com/rem1xzov/ConexyAI/releases/download/v1.0.9/conexy-android.apk" }`.
`url` — ссылка для скачивания браузером (зеркало), `updateUrl` — ассет GitHub-релиза для нативного
`ApkUpdater` (он разрешает только хосты GitHub и `conexyai.ru`). Если `updateUrl` не задан — берётся
`url`. Если манифеста нет или он не новее, запасной путь — список релизов на GitHub (`releases`):
берётся первый по времени релиз с ассетом `conexy-android.apk`. Если версия новее установленной,
показывается ненавязчивая полоса «Доступно обновление», а в настройках → «Приложение» появляется
кнопка «Обновить приложение». Без манифеста и без GitHub-релиза с APK обновление не предлагается —
поэтому при публикации APK обязательно обновляйте `mobile.json` (и создавайте релиз `v<версия>` с
ассетом `conexy-android.apk`).

Кнопка обновления в сборках **1.0.9+** не открывает браузер: локальный плагин `ApkUpdaterPlugin`:

1. при необходимости открывает системный экран «Установка неизвестных приложений»
   (`REQUEST_INSTALL_PACKAGES`), а после возврата продолжает сам;
2. скачивает APK через `DownloadManager` — прогресс виден в шторке, загрузка переживает
   сворачивание приложения;
3. копирует APK во внутреннее хранилище (`files/apk-updates`) и отдаёт копию системному
   установщику через `FileProvider`.

Почему копия: Android 11+ (FUSE) не даёт системному установщику читать файлы из
`/Android/data/<pkg>` — без копии установщик показывает «Возникла проблема с файлом приложения».
Сборки **до 1.0.9** (1.0.7, 1.0.8) уже не исправить: для них JS определяет старую версию
(`usesBrowserUpdateFallback`) и открывает ссылку на APK в системном браузере (Chrome скачивает в
«Загрузки» и ставит файл). Это одноразовый шаг: после установки 1.0.9 обновления снова в одно касание.

Номер скачанного обновления хранится в `SharedPreferences`: если систему убьёт приложение посреди
загрузки, установка догонится при следующем запуске.

Сервер (`GET /api/device/client`) по той же логике отдаёт для ПК последний релиз с exe, а для
телефона — последний с APK.

Версия сборки задаётся в `android/app/build.gradle` (`versionName`/`versionCode`) и должна
совпадать с тегом релиза, куда вы кладёте APK. Десктопная версия живёт в
`ConexyAI.Desktop/ConexyAI.Desktop.csproj` и поднимается отдельно.

## Безопасные зоны

Android 15 рисует WebView во весь экран (edge-to-edge), и `env(safe-area-inset-*)` внутри WebView
остаётся нулевым: шапка уезжала под статус-бар, композер — под полосу жестов.

Поэтому `MainActivity` отдаёт отступы системных панелей (`systemBars() | displayCutout()`) и высоту
клавиатуры (`ime()`) в CSS переменными `--safe-top`, `--safe-bottom`, `--safe-left`,
`--safe-right`, `--kb-native` и `--window-height` — инлайном на `<html>`, после каждой загрузки
страницы и при каждом изменении insets. В браузере те же переменные определены в `:root` через
`env()`, так что одна и та же вёрстка работает и на сайте.

`viewport-fit=cover` в `index.html` намеренно НЕ включён: с ним WebView перестаёт сжиматься под
клавиатурой, и композер прячется за ней. Высота `.app` — минимум из видимой области
(`--app-height` из `visualViewport`) и `--window-height - --kb-native`, поэтому работает и когда
клавиатуру сжимает сам WebView, и когда она приходит только инсетами.

## Иконки

`make-icons.ps1` растеризует `frontend/public/conexyai.svg` через headless Chrome и
раскладывает `ic_launcher` / `ic_launcher_round` / `ic_launcher_foreground` по всем плотностям,
а также ставит фирменный фон адаптивной иконки (`#0A0A0A`). Запуск:

```
powershell -ExecutionPolicy Bypass -File android/make-icons.ps1
```

Скрипт держим без кириллицы: PowerShell читает `.ps1` без BOM как ANSI и ломается на ней.

## Требования к машине сборки

- **JDK 21** (Capacitor 7 не собирается на 17: `error: invalid source release: 21`).
- **Android SDK** с платформой `android-36` и `build-tools;36.1.0`.
- `android/local.properties` (в git не попадает):

  ```
  sdk.dir=C:/Users/<user>/AppData/Local/Android/Sdk
  ```

  Путь только с прямыми слэшами — обратные в `.properties` ломают разбор.

Если JDK 21 не прописан в `JAVA_HOME`, сборка запускается так:

```
gradlew.bat assembleDebug -Dorg.gradle.java.home=C:/Users/<user>/jdk21/jdk-21.0.12.1+1
```

## Сборка

```
npm run build          # web-ассеты в dist (нужны для cap sync)
npm run mobile:sync    # cap sync android
npm run mobile:apk     # gradlew assembleDebug
```

APK: `android/app/build/outputs/apk/debug/app-debug.apk`.

Если `vite build` падает с `[vite:esbuild-transpile] remove ...\Temp\esbuild-...: Access is denied`,
переопределите TEMP внутрь репозитория (песочница/антивирус не дают удалять файлы в системном Temp):

```powershell
$env:TEMP = "$PWD\..\.tmp-build\temp"; $env:TMP = $env:TEMP
```

## Подпись release-APK

Release-ключ уже сгенерирован (RSA 4096, PKCS12, alias `conexy`, действует до 2056 года):

| Что | Где лежит |
| --- | --- |
| keystore | `.secrets/android-signing/conexy-release.jks` (корень репозитория, вне `android/`; каталог в `.gitignore`) |
| пароли и alias | `frontend/android/keystore.properties` (в `.gitignore`) |
| шаблон | `frontend/android/keystore.properties.example` |

Отпечаток сертификата (нужен для `assetlinks.json`, RuStore, Play):

```
SHA-256 60:AB:35:DC:23:8F:9A:31:A6:39:03:44:2F:0D:AA:5F:8F:E4:F3:53:EC:3E:BA:7A:E9:5A:84:BD:E6:C4:D0:A0
SHA-1   B8:76:4B:B3:25:F8:73:61:6D:AF:11:5C:8F:D2:90:16:8D:B8:EB:B6
```

Сборка подписанного APK:

```
npm run build
npm run mobile:sync
npm run mobile:apk:release   # gradlew assembleRelease -> app/build/outputs/apk/release/app-release.apk
```

`app/build.gradle` берёт подпись из первого доступного источника:

1. env `CONEXY_ANDROID_KEYSTORE`, `CONEXY_ANDROID_KEYSTORE_PASSWORD`, `CONEXY_ANDROID_KEY_ALIAS`,
   `CONEXY_ANDROID_KEY_PASSWORD` — для CI и сборки на сервере;
2. `android/keystore.properties` — для локальной машины.

Если нет ни того, ни другого, release собирается неподписанным (debug-сборка не затрагивается).

Правила обращения с ключом:

- Ключ **не** кладётся в git, в Docker-образ и в веб-корень сайта. Прод-сервер, который просто
  раздаёт готовый APK, ключ не использует вообще.
- Если APK собирается на сервере: файл в `/srv/conexyai/secrets/android/conexy-release.jks`,
  владелец — пользователь сборки, `chmod 600`, пароли — только в env/`keystore.properties`,
  каталог не монтируется в контейнеры фронтенда.
- GitHub Actions: `ANDROID_KEYSTORE_BASE64` (base64 от .jks) + `ANDROID_KEYSTORE_PASSWORD`,
  `ANDROID_KEY_ALIAS`, `ANDROID_KEY_PASSWORD`; на раннере файл распаковывается в `$RUNNER_TEMP`
  и путь отдаётся в `CONEXY_ANDROID_KEYSTORE`.
- Потеря ключа = невозможность обновить уже установленное приложение (`conexy.app`) — храните
  минимум две офлайн-копии. Смена ключа требует нового `applicationId`.

## Публикация APK для пользователей

Юзеру уходит **готовый подписанный файл**, ключ при этом остаётся на машине сборки. На сервере
каталог раздачи уже есть: хостовый `${DOWNLOADS_DIR:-/root/conexyai/downloads}` смонтирован в
контейнер nginx как `/usr/share/nginx/html/downloads` (тот же, куда `publish.ps1` кладёт exe и
`latest.json`). Пересобирать контейнер после заливки не нужно — это bind mount.

```powershell
# 1. собрать подписанный APK (ключ подхватится из android/keystore.properties)
npm run build; npm run mobile:sync; npm run mobile:apk:release

# 2. положить на сервер: стабильное имя для постоянной ссылки + версия для истории
scp android/app/build/outputs/apk/release/app-release.apk root@<host>:/root/conexyai/downloads/conexy.apk
scp android/app/build/outputs/apk/release/app-release.apk root@<host>:/root/conexyai/downloads/conexy-1.0.9.apk

# 3. обновить манифест обновлений (его читают приложение и сервер);
#    url — зеркало для браузера, updateUrl — ассет GitHub-релиза для нативного ApkUpdater
'{"version":"1.0.9","url":"https://conexyai.ru/downloads/conexy-1.0.9.apk","updateUrl":"https://github.com/rem1xzov/ConexyAI/releases/download/v1.0.9/conexy-android.apk"}' |
  Set-Content -Encoding ascii mobile.json
scp mobile.json root@<host>:/root/conexyai/downloads/mobile.json

# 4. GitHub-релиз с ассетом conexy-android.apk; имя ассета = имя файла, поэтому копируем файл
#    (суффикс # в gh задаёт только label, а не имя ассета). --latest=false — чтобы не перебить
#    «latest» у десктопного релиза (v1.0.7.0)
Copy-Item android/app/build/outputs/apk/release/app-release.apk conexy-android.apk
gh release create v1.0.9 conexy-android.apk --title "ConexyAI Android 1.0.9" --notes "Android 1.0.9" --latest=false
```

Ссылка: `https://conexyai.ru/downloads/conexy.apk` (отдаётся статикой nginx, Content-Type
`application/vnd.android.package-archive`). Проверка после заливки:

```powershell
(Invoke-WebRequest https://conexyai.ru/downloads/conexy.apk -Method Head).Headers['Content-Length']
```

В этот каталог кладётся **только APK**. Ни `.jks`, ни `keystore.properties` там быть не должно:
каталог читается снаружи как обычная статика.

## Скачивание файлов в приложении

Веб-страница в Android WebView не умеет скачивать blob-ссылки (`<a download>` молча ничего не делает).
Поэтому кнопки «Скачать» (артефакты, файлы рабочей области, вложения, экспорт чата/документа, патч)
идут через `saveBlobFile()` (`frontend/src/utils/download.ts`): в нативном приложении — в плагин
`FileOpener.save` (Android 10+ пишет в общую папку «Загрузки» через MediaStore, Android 6–9 — с
разрешением `WRITE_EXTERNAL_STORAGE`) и показывают Toast; старые APK без `save` откатываются на
`FileOpener.open` (системный выбор приложения). В обычном браузере и на десктопе остаётся
`triggerDownload`; для встроенных WebView (Telegram/VK/…), если доступен Web Share с файлами,
показывается системная шторка «Поделиться». Ограничение нативного моста — 40 МБ на файл.

## Установка на телефон

Debug-APK подписан debug-ключом — ставится на устройство вручную (разрешить установку из
неизвестных источников). Для Google Play нужен release-keystore и `bundleRelease`/`assembleRelease`,
плюс прохождение модерации (политика про AI-контент и «не медицинская рекомендация»).

Альтернатива для Play без Capacitor — TWA: тот же сайт в системном Chrome, но тогда обязателен
`https://conexyai.ru/.well-known/assetlinks.json` с отпечатком подписи APK.
