Roy — сервер (Synology / Linux)
====================================

САМЫЙ ПРОСТОЙ СПОСОБ — готовый образ (x64 и arm64), архив не нужен:
  Portainer → Stacks → Add stack → вставить содержимое docker-compose.image.yml
  (или Container Manager → Проект → создать с этим файлом).
  Рядом нужна папка config с config.json (как в архиве). Образ: ghcr.io/misha070997/roy:latest

Что в архиве:
  app/                 — готовая программа агента (Linux x64)
  Dockerfile           — лёгкий образ на её основе
  docker-compose.yml   — запуск; здесь указывается папка синхронизации
  config/config.json   — настройки узла

1. Распаковать
   Скопируйте архив на сервер, например в /volume1/docker/roy, и распакуйте.

2. Настроить
   - config/config.json: вставьте networkKey (одинаковый на всех узлах), имя узла.
   - docker-compose.yml:
       /volume1/Sync      → ваша папка синхронизации (любая, не обязательно в папке контейнера)
       user: "1026:100"   → uid:gid владельца этой папки
       /volume1/Taildrop  → только если используете Taildrop

3. Запустить
   Synology: Container Manager → Проект → Создать → путь /volume1/docker/roy
             → «Использовать существующий docker-compose.yml» → Далее → Готово.
             (Или Portainer → Stacks, или по SSH: docker compose up -d --build)
   Linux:    cd папка && docker compose up -d --build

Проверка: логи в config/logs/agent-ГГГГММДД.log, должна быть строка «Roy запущен».

Tailscale
   Synology: Центр пакетов → Tailscale (из контейнера поставить нельзя).
             Для Taildrop: в настройках пакета Tailscale включить приём файлов в /volume1/Taildrop.
   Linux:    curl -fsSL https://tailscale.com/install.sh | sh && sudo tailscale up
