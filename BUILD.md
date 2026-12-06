# Сборка Roy (этап 0 — каркас)

Собирать на мощном ПК. На слабом ПК и на серверах ничего компилировать не нужно.

## 1. Что поставить на ПК для сборки (один раз)
1. **.NET SDK 10** — https://dotnet.microsoft.com/download (или `winget install Microsoft.DotNet.SDK.10`).
2. **Visual Studio 2026 / Build Tools** с нагрузкой **«Разработка классических приложений на C++»** — нужна для Native AOT (exe агента).
   Для WinUI-приложения удобнее полная Visual Studio с нагрузкой **«Разработка приложений WinUI»**.
3. Docker **не нужен**.

## 2. Сборка
Скопировать папку `Roy` на мощный ПК, открыть PowerShell в ней:

```powershell
.\scripts\build-windows.ps1
```
→ `out\roy-windows.zip` (агент-служба + приложение в трее + скрипты установки).

```powershell
.\scripts\build-server.ps1            # Synology/Linux x64
.\scripts\build-server.ps1 -Arch arm64  # для ARM-серверов
```
→ `out\roy-server-x64.zip` (готов к распаковке на сервере, см. `deploy\server\README.txt`).

## 3. Установка на ПК
1. Распаковать `roy-windows.zip`.
2. PowerShell **от администратора** в папке `agent`:
   ```powershell
   .\install-service.ps1 -Folders "%USERPROFILE%\Documents\Sync"
   ```
   или без служебной учётки (режим сопоставления):
   ```powershell
   .\install-service.ps1 -AccountMode Mapping
   ```
3. Запустить `app\Roy.exe` — появится иконка «TS» в трее.
4. Ключ сети — в `C:\ProgramData\Roy\config.json` (создаётся при первом запуске). Скопировать его на остальные узлы.

## 4. Как проверить этап 0
- Служба `Roy` запущена (`Get-Service Roy`).
- В `C:\ProgramData\Roy\logs\agent-ГГГГММДД.log` есть «Roy запущен».
- Окно в трее показывает имя узла, состояние Tailscale, режимы передачи и учёток.
- Если Tailscale не установлен — в окне карточка с описанием и кнопкой «Установить».
- На Synology: контейнер запущен, в `config/logs` есть «Roy запущен».
- С другого узла: `curl -H "X-Roy-Key: <ключ>" http://<адрес узла>:47800/api/status` возвращает JSON.

## 4а. Как проверить этап 1 (два ПК)

1. На обоих ПК установить службу, в `C:\ProgramData\Roy\config.json`:
   - одинаковый `networkKey` (скопировать с первого ПК);
   - одинаковая папка: `"folders": [{ "id": "sync", "path": "%USERPROFILE%\\RoySync" }]`;
   - друг на друга: на ПК-1 `"peers": ["pc2:47800"]`, на ПК-2 `"peers": ["pc1:47800"]` (имена из Tailscale).
2. Перезапустить службу: `Restart-Service Roy`.
3. Создать файл на ПК-1 → через 2–15 с он появится на ПК-2. Изменить, удалить — то же самое.
4. Состояние: `http://127.0.0.1:47800/api/status/sync` (с этого ПК, без ключа).
5. Заменённые и удалённые файлы лежат в `<папка>\.roy\versions\<время>\`.

Ограничения этапа 1: пустые папки не переносятся; при одновременной правке побеждает более новая версия, проигравшая уходит в `.roy\versions` (выбор в окне — этап 3).

## 4б. Как проверить этап 2 (поиск узлов)

1. На обоих ПК одинаковые `networkKey` и папка; `peers` можно оставить пустым `[]`.
   Брандмауэр: install-service.ps1 открывает TCP 47800 и UDP 47801 (сеть должна быть «Частная»).
2. `Restart-Service Roy`. Через 10–20 с: `http://127.0.0.1:47800/api/status/peers` — второй ПК `online: true`,
   путь `via`: `lan` или `tailscale`, и задержка в мс.
3. Выключить Tailscale на обоих ПК → узел остаётся на связи через `lan`, файлы продолжают синхронизироваться.
4. В логе видно «Узел … на связи», «путь сменён на …», «пропал из сети».

Важно: у каждого узла должно быть своё `nodeName`, и `port` — одинаковый на всех узлах (для поиска через Tailscale).
На Synology поиск работает через локальную сеть (нужен `network_mode: host`) и `peers`.

## 5. Если сборка ругается
- **Версии пакетов** в `src/Roy.App/Roy.App.csproj` (WindowsAppSDK, SDK.BuildTools, H.NotifyIcon.WinUI) — можно поднять до свежих через NuGet в Visual Studio.
- **H.NotifyIcon** — если не находится `GeneratedIconSource`, заменить на `IconSource = new BitmapImage(new Uri("ms-appx:///Assets/tray.ico"))` и положить иконку в `Assets`.
- **AOT-предупреждения** (IL2026/IL3050) не критичны на этапе 0 — пришлите текст, поправим.
- Код ни разу не компилировался (собирать на этом ПК нельзя), поэтому первые ошибки ожидаемы — присылайте вывод целиком.

## Структура
```
Roy.slnx
src/Roy.Core    — конфиг, статус, проверка Tailscale, лог (общий для всех)
src/Roy.Agent   — служба / контейнер: HTTP-агент, /api/status
src/Roy.App     — WinUI: трей + окно
deploy/windows       — install-service.ps1, uninstall-service.ps1
deploy/server        — Dockerfile, docker-compose.yml, config, README
scripts              — build-windows.ps1, build-server.ps1
```
