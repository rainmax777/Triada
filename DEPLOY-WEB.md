# Веб-версия Триады на хостинге

Обе версии — локальная для Windows и веб — собираются из **одного проекта** `Triada.Server`. Различается только окружение: локально база лежит в `db\` и порт 5080, в интернете база — на постоянном диске (`TRIADA_DATA_DIR`), а порт задаёт хостинг (`PORT`). Правки в коде и в `wwwroot` попадают в обе версии без «второй кодовой базы».

## Что нужно от хостинга

| Требование | Почему |
|---|---|
| .NET 9 (ASP.NET Core Runtime) **или** Docker | приложение на ASP.NET Core 9 |
| Постоянный диск под базу | SQLite-файл нельзя хранить в эфемерной файловой системе |
| Ровно **один** экземпляр приложения | SQLite работает с файлом на диске, горизонтальное масштабирование не поддерживается |
| HTTPS | без него не устанавливается PWA и не работают `Secure`-cookie |
| 256–512 МБ RAM, ~100 МБ диска + база | реальное потребление демо-нагрузки |

## Вариант 1. VPS + Docker (рекомендуется)

На сервере (Ubuntu 22.04/24.04):

```bash
# Docker
curl -fsSL https://get.docker.com | sh

# код на сервер (git clone ... либо scp всей папки проекта)
cd /opt/triada

# сборка и запуск
docker compose up -d --build

# проверка
curl -s http://127.0.0.1:8080/api/health
```

База сразу создаётся в томе `triada-data` (папка `/data` внутри контейнера) и переживает пересборки.

**Домен и HTTPS через Caddy** (автоматический сертификат Let's Encrypt):

```bash
sudo apt install -y caddy
sudo tee /etc/caddy/Caddyfile >/dev/null <<'EOF'
triada.example.ru {
    reverse_proxy 127.0.0.1:8080
}
EOF
sudo systemctl reload caddy
```

В DNS у домена должна быть A-запись на IP сервера. `TRIADA_TRUST_PROXY=1` уже задан в `Dockerfile`/`docker-compose.yml`, поэтому приложение корректно видит HTTPS и ставит `Secure`-cookie.

**Резервная копия:**

```bash
docker run --rm -v triada_triada-data:/data -v "$PWD":/backup alpine \
  tar czf /backup/triada-$(date +%F).tgz -C /data .
```

Либо просто скачать копию из интерфейса: «Школа» → «Скачать резервную копию базы».

**Обновление версии:**

```bash
cd /opt/triada
git pull            # или заменить файлы проекта
docker compose up -d --build
```

Том с базой не затрагивается. Схема обновляется автоматически при старте.

## Вариант 2. Облачная платформа (Render, Railway, Fly.io, Timeweb Cloud Apps)

Подходит любой сервис, который умеет собирать `Dockerfile` и подключать постоянный диск:

1. Залейте проект в Git-репозиторий и подключите его к платформе — она соберёт образ по `Dockerfile`.
2. **Persistent disk / volume**: смонтируйте в `/data` (иначе база пропадёт при пересборке; на бесплатных тарифах диска обычно нет — берите тариф с диском).
3. Переменные окружения:
   - `TRIADA_DATA_DIR=/data`
   - `TRIADA_TRUST_PROXY=1`
   - `TRIADA_SEED=none` — для чистой базы без демо-данных
   - порт не задавайте: платформа сама передаёт `PORT`, приложение его слушает.
4. Health check path: `/api/health`.
5. Количество инстансов — **1**.

## Вариант 3. Обычный .NET-хостинг (Plesk, IIS, Linux + systemd)

1. Соберите архив: `Собрать для веб.cmd` → `dist\web` и `dist\Triada-web.zip` (нужен .NET 9 Runtime на сервере).
2. Загрузите содержимое `dist\web` в папку приложения (не в корень сайта, если там есть другие сайты).
3. Переменные окружения: `ASPNETCORE_ENVIRONMENT=Production`, `TRIADA_DATA_DIR=<путь вне папки сайта>`, `TRIADA_TRUST_PROXY=1`.
4. Запуск:
   - **IIS**: пул приложений → «Без управляемого кода»; `web.config` уже в архиве.
   - **Linux (systemd)**:

```ini
[Unit]
Description=Triada
After=network.target

[Service]
WorkingDirectory=/opt/triada
ExecStart=/usr/bin/dotnet /opt/triada/Triada.dll
Environment=ASPNETCORE_ENVIRONMENT=Production
Environment=TRIADA_DATA_DIR=/var/lib/triada
Environment=TRIADA_TRUST_PROXY=1
Environment=TRIADA_URLS=http://127.0.0.1:5080
Restart=always

[Install]
WantedBy=multi-user.target
```

   - **nginx** перед приложением:

```nginx
location / {
    proxy_pass http://127.0.0.1:5080;
    proxy_set_header Host $host;
    proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
    proxy_set_header X-Forwarded-Proto $scheme;
}
```

## Переменные окружения

| Переменная | По умолчанию | Назначение |
|---|---|---|
| `PORT` | — | порт от облачной платформы (приоритет выше остальных) |
| `TRIADA_PORT` | `5080` | порт, если `PORT` не задан |
| `TRIADA_URLS` / `ASPNETCORE_URLS` | `http://0.0.0.0:<порт>` | явные адреса прослушивания |
| `TRIADA_DATA_DIR` | `<папка приложения>/db` | где хранить `triada.db` |
| `TRIADA_TRUST_PROXY` | выкл. | `1` — доверять `X-Forwarded-For/Proto` от reverse-proxy (нужно для HTTPS) |
| `TRIADA_SEED` | `demo` | `none` — не создавать демо-данные в пустой базе |
| `TRIADA_OWNER_LOGIN` | `owner` | логин владельца, создаётся в пустой базе |
| `TRIADA_OWNER_PASSWORD` | `triada2026` | пароль этого владельца — задайте свой до первого запуска |
| `TRIADA_OWNER_NAME` | «Владелец школы» | имя владельца |

## Первый запуск в интернете

1. В пустой базе автоматически создаётся владелец. Задайте его логин и пароль **до первого запуска**: `TRIADA_OWNER_LOGIN`, `TRIADA_OWNER_PASSWORD` (по умолчанию `owner` / `triada2026`).
2. Войдите и смените пароль, если использовали значение по умолчанию; удалите демо-учётки, если включали `TRIADA_SEED=demo`.
3. Если демо-данные не нужны: остановите приложение, удалите файл базы, запустите с `TRIADA_SEED=none`.
4. Проверьте установку PWA с телефона по HTTPS-адресу («На экран Домой»).
5. Настройте резервные копии: кнопка в интерфейсе + автоматическая копия файла базы на другой диск/в облако (cron).

## Одна кодовая база: как вносить изменения

- Все правки — только в `Triada.Server` (C# в `Api/`, `Auth/`, `Storage/`, интерфейс в `wwwroot/`).
- `Собрать всё.cmd` собирает обе версии: `dist\Triada` (Windows) и `dist\web` (хостинг).
- Локальную версию достаточно перезапустить; на сервер — `docker compose up -d --build` или заменить файлы из `dist\web`.
- Фронтенд общий, поэтому изменения интерфейса появляются в обеих версиях автоматически; после обновления service worker подхватит новую версию при следующем открытии.
- Текущую версию и доступность базы показывает `/api/health`.

## Ограничения

- Один экземпляр приложения (SQLite). Для нескольких школ — отдельные контейнеры/базы.
- Нет онлайн-эквайринга: оплата подтверждается владельцем.
- Пуш-уведомлений нет; объявления видны при входе.
