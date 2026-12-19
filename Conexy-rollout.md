# Conexy.ru · переход и откат

База main — f1e21e27dbb8a1af2cd19f92659fad1742c71e65. В отдельной чистой ветке выполните `git apply --check Conexy.patch && git apply Conexy.patch`. Сборка фронтенда и конфиги должны попасть в один релиз. Только после этого заработают новые ссылки #/login и #/plans. Гость сначала входит, выбор тарифа сам по себе не создаёт платёж.

## До переключения

Если какой-либо пункт не подтверждён, оставьте прежний образ и общий vhost на обоих доменах. Новый образ можно проверить на изолированном стенде с тестовыми ключами.

1. Сохраните вывод nginx -T в защищённом месте, старые файлы, образ и его digest. Проверьте DNS A/AAAA четырёх имён, SAN сертификата /etc/letsencrypt/live/conexyai.ru, цепочку, монтирование ключей, реальный webroot ACME и процедуру продления. Для обоих вариантов проверьте доступ nginx к backend:8080 через существующий resolver. На хосте вне сети Docker требуется действующий адрес upstream и DNS для всех proxy_pass. Проверьте также маршрут preview и доверенный IP прокси.
2. В ЮKassa сверьте точные схему, домен, путь и регистр уведомлений. Канонический адрес — https://conexyai.ru/api/payments/webhook. Прежний HTTPS /api/payments/webhook на обоих коротких именах сохраняет Host и тело без редиректа. При другом пути, завершающем слеше или HTTP сначала согласуйте адрес и проверьте доставку в тестовом магазине. Не дублируйте уведомления вручную. Не снимайте мост до завершения повторных доставок и сверки открытых платежей.
3. Проверьте старый /?payment=return&pid=<GUID> через тестовый магазин, включая пользователя только с прежней cookie. Статус проверяет приложение под учётной записью владельца. Разные аккаунты, заблокированная cookie, уже предпринятая попытка SSO в этой вкладке или сессия только на www.conexy.ru могут потребовать ручного входа. Приложение запрашивает перенос только с conexy.ru. Локальные данные браузера и незавершённые черновики между origin не копируются.
4. Переведите OAuth callback и внешние интеграции на conexyai.ru заранее. Дождитесь окончания старых OAuth, handoff и активных сеансов SPA на коротком домене. Проверьте по обезличенным журналам, что старые клиенты не зависят от его API, /hubs и загруженных ранее JS. Сохраняются только /api/auth/domain/start, /api/auth/domain/consume и webhook. Остальные /api/ и /hubs/ вернут 404. При необходимости сохраните прежний vhost до миграции клиентов. Не расширяйте CORS.
5. Корень с любыми параметрами, включая UTM, временно переходит на приложение, как и старые пути. Для ссылок #/ нужен JS. Не направляйте кампании с query на витрину в этот период. Статика не получает запросов к API, nginx как прежний TLS-терминатор всё ещё видит cookie. Исключите запись query и cookie на внешних прокси. Когда старые ссылки перестанут использоваться, отдельно пересмотрите эти правила. SSO start нужен, пока его вызывает приложение.

## Выпуск

Для Docker из корня проекта с рабочим .env и уже запущенным backend выполните в согласованное окно (при пересоздании edge возможен короткий перерыв).

```sh
docker image tag "$(docker inspect -f '{{.Image}}' conexy_frontend)" conexy-frontend:before-showcase
docker compose -f docker-compose.prod.yml --env-file .env build frontend
docker compose -f docker-compose.prod.yml --env-file .env run --rm --no-deps frontend nginx -t
docker compose -f docker-compose.prod.yml --env-file .env up -d --wait --no-deps frontend
```

Альтернативный хостовый nginx требует содержимое frontend/dist/ в /usr/share/nginx/html/ с сохранением downloads и ACME, frontend/showcase/ в /usr/share/nginx/showcase/, frontend/conexy-showcase.inc в /etc/nginx/conexy-showcase.inc и frontend/nginx.host.conf в sites-available/conexyai.conf. Сохраните действующие локальные настройки upstream. После nginx -t выполните nginx -s reload. Не активируйте одновременно два edge на одних портах.

Проверьте четыре имени через HTTP и HTTPS с проверкой сертификата. На HTTP ожидаются 308 для витрины и 301 для приложения, тестовый ACME-файл отдаётся без редиректа. На HTTPS проверьте главные страницы, старые #/shared/ и #/privacy, вход, тарифы, документы, загрузки, сессию, WebSocket, отсутствие циклов SSO и ошибки доставки ЮKassa.

## Откат

При ошибках верните прежний образ и повторите запуск без сборки.

```sh
docker image tag conexy-frontend:before-showcase conexy-frontend:latest
docker compose -f docker-compose.prod.yml --env-file .env up -d --wait --no-deps --no-build --force-recreate frontend
```

На хосте восстановите старый конфиг и dist вместе, проверьте nginx -t и перезагрузите. Повторите проверки платежей и сессий. Схема БД не меняется.
