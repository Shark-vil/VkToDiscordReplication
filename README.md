# Репликация постов из VK и Telegram в Discord

## Демонстрация

### Пост в VK

<img src="https://i.imgur.com/10sNlzb.png" width="300" alt="VK">

### Репликация в Discord

<img src="https://i.imgur.com/Uxenbuf.png" width="300" alt="Discord">

## Для работы требуется NET 8

Пример установки на Debian 12

```bash
wget https://packages.microsoft.com/config/debian/12/packages-microsoft-prod.deb -O packages-microsoft-prod.deb
sudo dpkg -i packages-microsoft-prod.deb
rm packages-microsoft-prod.deb
```

```bash
sudo apt update
sudo apt install -y aspnetcore-runtime-8.0
```

## Как использовать?

1. Загрузите файл "**VkToDiscordReplication**" на сервер
2. Выдайте разрешение на запуск "**chmod +x VkToDiscordReplication**"
3. Запустите один раз "**./VkToDiscordReplication**"
4. После первого запуска выдаст ошибку, это нормально. Рядом с исполняемым файлом появится файл конфигурации "**config.json**", откройте его и отредактируйте.
5. После изменения файла "**config.json**" вы можете повторно запустить программу

## Как запускать в фоне?

Вы можете использовать "**tmux**":

```bash
apt update
apt install -y tmux
```

Создайте скрипт с примерно таким содержимым

*start.sh*
```bash
tmux new-session -d -s vktodiscord ./VkToDiscordReplication
```

## Структура конфига

```json
{
    // Список сообществ
    "vk": [
        {
            // Токен доступа к сообществу с доступом "управление сообществом" и "стена сообщества"
            "access_token": "vk1.a.SFZNCNA...",
            // Версия LongPoll. Рекомендуется 5.150 и выше
            "longpoll_version": "5.150",
            // Идентификатор сообщества
            "group_id": "000000000",
            // Просто не трогайте
            "lp_version": "3",
            // Просто не трогайте
            "need_pts": "0",
            // Сссылка на вебхук чата на вашем канале в Discord
            "discord_webhook": "https://discord.com/api/webhooks/1351754328577496/SHHVBAS...",
            // Цвет подсветки Embed. Можно оставить пустым, если хотите использовать стандратный
            "embed_color": "#29a349",
            // Произвольное имя сообщества
            "custom_name": "",
            // Произвольный аватар сообщества
            "custom_avatar": "",
            // Текст который бот пишет перед embed
            "alert_text": "@everyone 📢 Новый пост в группе!",
            // Лимит загрузки вашего канала Discord, в МиБ
            "discord_upload_limit_mib": 20,
            // Максимальная длительность загружаемого видео, в секундах
            "max_video_duration_seconds": 180,
            // Прокси для yt-dlp, например socks5://proxy.example:1080
            "yt_dlp_proxy": ""
        }
    ]
}
```

При запуске программа добавляет недостающие поля в существующий конфиг и сохраняет установленные значения. Чтобы указать другой путь к файлу, задайте переменную `VKTODISCORD_CONFIG_PATH`.

В старых конфигах поддерживается ключ `groups`. Если указаны оба ключа, приложение использует `vk`, даже если этот массив пуст.

В настройках сообщества VK включите Long Poll API и событие «Новая запись на стене» (`wall_post_new`). При получении записи приложение пишет `Received VK post`, после подтверждения от Discord — `Replicated VK post`. [Настройки событий Long Poll](https://github.com/VKCOM/vk-php-sdk#61-long-poll)

Для условного упоминания добавьте в настройку сообщества VK или канала Telegram поля:

```json
"alert_text": "{everyone} 📢 Новый пост!",
"alert_tags": {
    "e": { "placeholder": "everyone", "text": "@everyone" }
}
```

При наличии хештега `#e` в тексте поста или подписи Telegram вместо `{everyone}` появится `@everyone`. Без хештега плейсхолдер удаляется. Также поддерживается запись с двойными скобками `{{everyone}}`. Можно указать несколько тегов и плейсхолдеров. Пробелы в начале и конце сообщения удаляются.

## Проверка стены VK без Long Poll

В настройках нужного сообщества задайте:

```json
"receive_mode": "poll",
"wall_access_token": "СЕРВИСНЫЙ_КЛЮЧ_ПРИЛОЖЕНИЯ"
```

Для Long Poll используется `"receive_mode": "longpoll"` по умолчанию. Режим `poll` читает стену через `wall.get` каждые 30 секунд и доставляет публикации с момента первого запуска этого режима. Старые записи пропускаются. Состояние хранится рядом с конфигом в `wall-poll-*.json`, его нужно сохранять при обновлении контейнера. После перезапуска бот продолжит доставку. Проверка историй в режиме `poll` не выполняется.

При обрыве связи после принятия сообщения Discord или сбое записи состояния возможна повторная доставка. Для чтения закрытой стены могут потребоваться права пользовательского токена. Идентификатор приложения указывать не требуется.

## Репосты из Telegram

1. Создайте бота через [@BotFather](https://t.me/BotFather) и добавьте его в исходный Telegram-канал. Публиковать сообщения в Telegram бот не будет.
2. Создайте вебхук в нужном канале Discord.
3. Заполните секцию `telegram` в том же `config.json` и перезапустите приложение. Каждая запись связывает отдельного Telegram-бота, один Telegram-канал и один Discord-вебхук. Для этого бота должен работать один экземпляр приложения без входящего вебхука Telegram. [Telegram Bot API](https://core.telegram.org/bots/api#getupdates)

Пример конфигурации для Telegram.

```json
{
    "vk": [],
    "telegram": [
        {
            "bot_token": "123456789:BOT_TOKEN",
            "channel": "@my_channel",
            "discord_webhook": "https://discord.com/api/webhooks/WEBHOOK_ID/WEBHOOK_TOKEN",
            "discord_upload_limit_mib": 20
        }
    ]
}
```

Для закрытого канала укажите числовой ID строкой, например `"-1001234567890"` для ссылки на пост `https://t.me/c/1234567890/42`. Для одновременной работы с VK сохраните сообщества в секции `vk`. Настройки оформления `custom_name`, `custom_avatar`, `embed_color` и `alert_text` можно задать отдельно для каждой связи.

Пересылаются новые посты с текстом, ссылками, подписями, фото, видео, GIF, файлами, аудио, голосовыми, кружками и стикерами. Фото отображается в карточке с подписью. Альбомы собираются в одно сообщение, опросы передаются текстом с вариантами ответа. При превышении лимита загрузки остаётся ссылка на оригинал. Посты до первого запуска связи, правки и публикации с включённой защитой от пересылки пропускаются.

Очередь Telegram хранится в файле `telegram-*.json` рядом с конфигом. Telegram хранит непрочитанные обновления до 24 часов и ограничивает скачивание через облачный Bot API размером 20 МБ на файл. [Telegram Bot API](https://core.telegram.org/bots/api#getting-updates) · [Скачивание файлов](https://core.telegram.org/bots/api#getfile)

## Docker Compose

Workflow `Publish Docker image` публикует образ для Linux x64 в GitHub Packages. Ветка `master` обновляет тег `latest`, а Git-теги вида `v1.2.3` публикуются как одноимённые теги образа.

Сохраните этот пример в файл `docker-compose.yml`.

```yaml
services:
  vk-to-ds:
    image: ghcr.io/shark-vil/vk-telegram-repost-to-discord:latest
    environment:
      VKTODISCORD_CONFIG_PATH: /config/config.json
    volumes:
      - ./config:/config
    restart: unless-stopped
```

На Linux один раз создайте каталог `config` и передайте его пользователю образа с UID `1654`. Если уже работаете от `root`, выполните `chown` напрямую.

```sh
mkdir -p config
sudo chown -R 1654 ./config
docker compose pull
docker compose run --rm vk-to-ds
```

Отредактируйте `config/config.json` на хосте от `root` или через `sudoedit config/config.json` и запустите `docker compose up -d`. После следующих правок снова назначьте владельца файла командой `sudo chown 1654 ./config/config.json`, если редактор сменил его, и выполните `docker compose restart vk-to-ds`. В этом же каталоге приложение хранит очередь Telegram и данные о доставленных постах и обработанных историях VK.

Если пакет закрыт, перед скачиванием выполните `docker login ghcr.io` под аккаунтом с доступом к нему. Для обновления образа выполните `docker compose pull && docker compose up -d`.

В образ включены `yt-dlp`, `ffmpeg` и `ffprobe`. При запуске без Docker их можно установить в `PATH`. Поддержанные вложения и ограничения токена описаны в [MEDIA_SUPPORT.md](MEDIA_SUPPORT.md).
