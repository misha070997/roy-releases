#!/usr/bin/env bash
# Roy — быстрый запуск сервера на Ubuntu / Debian:
#   curl -fsSL https://raw.githubusercontent.com/misha070997/roy-releases/main/install.sh | sudo bash
#
# Повторный запуск обновляет Roy; настройки и файлы сохраняются.
# Без вопросов (для автоматизации): ROY_USER, ROY_PASSWORD, ROY_KEY, ROY_DATA, ROY_YES=1.
set -euo pipefail

IMAGE="${ROY_IMAGE:-ghcr.io/misha070997/roy:latest}"
DIR=/opt/roy
PORT=47800
NAME=roy

say()  { printf '%s\n' "$*"; }
head1() { printf '\n\033[1;33m%s\033[0m\n' "$*"; }
die()  { printf '\033[1;31mОшибка:\033[0m %s\n' "$*" >&2; exit 1; }

# При запуске через «curl | bash» stdin занят самим скриптом — ответы читаем с терминала
has_tty() { { : </dev/tty; } 2>/dev/null; }
ask() { # ask "вопрос" "по умолчанию" → REPLY
  REPLY=""
  has_tty || die "нет терминала для вопросов. Задайте ROY_USER и ROY_PASSWORD."
  printf '%s%s: ' "$1" "${2:+ [$2]}" >/dev/tty
  IFS= read -r REPLY </dev/tty || die "ввод прерван"
  REPLY="${REPLY:-$2}"
}
ask_hidden() {
  REPLY=""
  has_tty || die "нет терминала для вопросов. Задайте ROY_USER и ROY_PASSWORD."
  printf '%s: ' "$1" >/dev/tty
  IFS= read -rs REPLY </dev/tty || die "ввод прерван"
  printf '\n' >/dev/tty
}
yes_no() { # yes_no "вопрос" y|n
  [ "${ROY_YES:-}" = 1 ] && return 0
  ask "$1 (y/n)" "$2"
  case "$REPLY" in [yYдД]*) return 0 ;; *) return 1 ;; esac
}

check_system() {
  [ "$(id -u)" = 0 ] || die "нужны права администратора: запустите команду с sudo."
  [ -r /etc/os-release ] || die "не удалось определить систему. Нужна Ubuntu или Debian."
  local id like
  id="$(. /etc/os-release; echo "${ID:-}")"; like="$(. /etc/os-release; echo "${ID_LIKE:-}")"
  case " $id $like " in *" debian "*|*" ubuntu "*) ;; *) die "система «$id» не поддерживается. Нужна Ubuntu или Debian." ;; esac
  case "$(uname -m)" in x86_64|aarch64) ;; *) die "процессор $(uname -m) не поддерживается (нужен x64 или arm64)." ;; esac
}

ensure_docker() {
  if ! command -v docker >/dev/null; then
    yes_no "Docker не установлен. Установить его из репозитория системы?" y || die "без Docker Roy не запустится."
    head1 "Устанавливаю Docker"
    apt-get update -qq
    DEBIAN_FRONTEND=noninteractive apt-get install -y -qq docker.io ca-certificates </dev/null >/dev/null
  fi
  docker info >/dev/null 2>&1 && return
  if [ -d /run/systemd/system ]; then systemctl enable --now docker >/dev/null 2>&1 || true
  else service docker start >/dev/null 2>&1 || true; fi
  for _ in $(seq 30); do docker info >/dev/null 2>&1 && return; sleep 1; done
  die "Docker не отвечает. Проверьте: systemctl status docker"
}

label() { docker inspect -f "{{ index .Config.Labels \"$1\" }}" "$NAME" 2>/dev/null || true; }
exists() { docker container inspect "$1" >/dev/null 2>&1; }

choose_data() {
  if [ -f "$DIR/data-path" ]; then DATA="$(cat "$DIR/data-path")"
  elif [ -n "${ROY_DATA:-}" ]; then DATA="$ROY_DATA"
  elif has_tty; then
    say "Папка на сервере, где будут лежать синхронизируемые файлы. Roy видит только её."
    ask "Папка для файлов" /srv/roy; DATA="$REPLY"
  else DATA=/srv/roy; fi
  case "$DATA" in /*) ;; *) die "нужен полный путь, например /srv/roy" ;; esac
  case "$DATA" in *:*|*,*|*$'\n'*) die "в пути нельзя использовать двоеточие и запятую" ;; esac
  DATA="$(realpath -m -- "$DATA")"
  case "$DATA" in
    /|/bin|/boot|/dev|/etc|/home|/lib|/opt|/proc|/root|/run|/sbin|/srv|/sys|/tmp|/usr|/var|/etc/*|/usr/*|/proc/*|/sys/*|/dev/*|/run/*|/boot/*|"$DIR"|"$DIR"/*)
      die "системную папку $DATA подключать нельзя. Укажите отдельную, например /srv/roy" ;;
  esac
}

# Файлы пишутся от имени владельца папки. Новую папку отдаём тому, кто запустил sudo, иначе — служебной учётке roy.
prepare_data() {
  if [ ! -d "$DATA" ]; then
    local u="${SUDO_UID:-0}" g="${SUDO_GID:-0}"
    if [ "$u" = 0 ]; then
      id roy >/dev/null 2>&1 || useradd --system --user-group --no-create-home --shell /usr/sbin/nologin roy
      u="$(id -u roy)"; g="$(id -g roy)"
    fi
    mkdir -p -- "$DATA"; chown "$u:$g" -- "$DATA"; chmod 750 -- "$DATA"
  fi
  OWNER="$(stat -c '%u:%g' -- "$DATA")"
}

choose_login() {
  LOGIN="${ROY_USER:-}"; PASS="${ROY_PASSWORD:-}"; KEY="${ROY_KEY:-}"
  if [ -z "$LOGIN" ]; then ask "Логин для веб-окна" admin; LOGIN="$REPLY"; fi
  if [ -z "$PASS" ]; then
    while :; do
      ask_hidden "Пароль (не короче 8 символов, при вводе не виден)"; PASS="$REPLY"
      [ "${#PASS}" -ge 8 ] || { say "Слишком короткий."; continue; }
      ask_hidden "Пароль ещё раз"
      [ "$PASS" = "$REPLY" ] && break
      say "Пароли не совпали, введите заново."
    done
  fi
  if [ -z "$KEY" ] && has_tty && [ "${ROY_YES:-}" != 1 ]; then
    say "Ключ сети: на другом устройстве откройте Roy → Настройки → Ключ сети."
    [ -f "$DIR/config/config.json" ] && say "Пусто — оставить нынешний ключ." || say "Пусто — создать новую сеть (если это первое устройство)."
    while :; do
      ask_hidden "Ключ сети (при вводе не виден)"; KEY="$(printf '%s' "$REPLY" | tr -d '[:space:]')"
      [ -z "$KEY" ] && break
      [[ "$KEY" =~ ^[0-9a-fA-F]{32,}$ ]] && { say "Ключ принят."; break; }
      say "Это не похоже на ключ: нужны только цифры и буквы a–f, обычно 64 символа."
    done
  fi
}

# Логин, пароль и ключ передаются через stdin: в списке процессов и в настройках контейнера их нет
write_config() {
  printf '%s\n%s\n%s\n%s\n' "$LOGIN" "$PASS" "$KEY" "$(hostname -s 2>/dev/null || hostname)" |
    docker run -i --rm --network none --user "$OWNER" -v "$DIR/config:/config" "$IMAGE" setup ||
    die "настройки не записаны."
}

run_container() {
  local opts=()
  [ -e /etc/localtime ] && opts+=(-v "$(realpath /etc/localtime):/etc/localtime:ro")
  docker run -d --name "$NAME" --label roy.install=1 --restart unless-stopped \
    --network host --user "$OWNER" --security-opt no-new-privileges \
    --log-driver json-file --log-opt max-size=10m --log-opt max-file=3 \
    -e ROY_DATA=/data -v "$DIR/config:/config" -v "$DATA:/data" \
    -v /run/tailscale:/var/run/tailscale:ro \
    "${opts[@]}" "$IMAGE" >/dev/null
}

wait_ready() {
  for _ in $(seq 40); do
    if curl -fsS -o /dev/null --max-time 2 "http://127.0.0.1:$PORT/" 2>/dev/null; then return 0; fi
    sleep 1
  done
  return 1
}

# Прежний контейнер удаляется, только когда новый ответил; иначе возвращаем его на место
start() {
  local old="" ok=""
  if exists "$NAME"; then
    old="$NAME-old"
    exists "$old" && docker rm -f "$old" >/dev/null
    docker stop "$NAME" >/dev/null; docker rename "$NAME" "$old"
  elif command -v ss >/dev/null && ss -ltnH "sport = :$PORT" | grep -q .; then
    die "порт $PORT уже занят другой программой."
  fi
  if run_container && wait_ready; then ok=1; fi
  if [ -z "$ok" ]; then
    docker logs --tail 30 "$NAME" >&2 2>/dev/null || true
    if [ -n "$old" ]; then
      docker rm -f "$NAME" >/dev/null 2>&1 || true
      docker rename "$old" "$NAME"; docker start "$NAME" >/dev/null
      die "новая версия не запустилась, вернул прежнюю."
    fi
    die "Roy не запустился. Журнал выше."
  fi
  [ -z "$old" ] || docker rm "$old" >/dev/null
}

show_result() {
  local ts="" ip public=""
  command -v tailscale >/dev/null && ts="$(tailscale ip -4 2>/dev/null | head -n1 || true)"
  head1 "Roy запущен. Откройте в браузере:"
  [ -z "$ts" ] || say "  http://$ts:$PORT   — через Tailscale (соединение зашифровано)"
  for ip in $(hostname -I 2>/dev/null); do
    case "$ip" in
      10.*|192.168.*|172.1[6-9].*|172.2[0-9].*|172.3[01].*) case "$ip" in 172.17.*) ;; *) say "  http://$ip:$PORT   — из локальной сети" ;; esac ;;
      *:*|100.*|127.*|169.254.*) ;;
      *) public="$ip" ;;
    esac
  done
  if [ -n "$public" ]; then
    say ""
    say "У сервера адрес в интернете ($public). Оттуда веб-окно не открывается: пароль шёл бы без шифрования."
    [ -n "$ts" ] || say "Поставьте Tailscale (https://tailscale.com/download) либо откройте туннель с вашего компьютера:
  ssh -L $PORT:127.0.0.1:$PORT ${SUDO_USER:-root}@$public    и затем http://127.0.0.1:$PORT"
  fi
  if command -v ufw >/dev/null && ufw status 2>/dev/null | grep -q '^Status: active'; then
    say ""; say "Включён брандмауэр ufw. Если страница не открывается, разрешите порт для своей сети, например:
  sudo ufw allow from 192.168.0.0/16 to any port $PORT proto tcp"
  fi
  say ""
  say "Файлы:      $DATA (в окне Roy это /data)"
  say "Настройки:  $DIR/config"
  say "Журнал:     sudo docker logs $NAME"
  say "Обновить или сменить пароль: запустите эту же команду ещё раз."
}

main() {
  head1 "Roy — установка сервера"
  check_system
  ensure_docker
  if exists "$NAME" && [ "$(label roy.install)" != 1 ]; then
    die "контейнер «$NAME» уже есть, и создан он не этой командой. Я его не трогаю: переименуйте или удалите его сами."
  fi
  choose_data

  local setup=1
  if [ -f "$DIR/config/config.json" ]; then
    say "Roy здесь уже настроен: обновляю, файлы и настройки сохраняются."
    if [ -z "${ROY_PASSWORD:-}" ]; then
      setup=""
      if has_tty && [ "${ROY_YES:-}" != 1 ] && yes_no "Сменить логин, пароль или ключ?" n; then setup=1; fi
    fi
  fi
  [ -z "$setup" ] || choose_login

  head1 "Скачиваю Roy"
  docker pull -q "$IMAGE" >/dev/null || die "не удалось скачать $IMAGE. Проверьте интернет."
  prepare_data
  mkdir -p "$DIR/config"; chmod 755 "$DIR"
  chown "$OWNER" "$DIR/config"; chmod 700 "$DIR/config"
  printf '%s\n' "$DATA" > "$DIR/data-path"
  [ -z "$setup" ] || write_config
  start
  show_result
}

# Вызов в последней строке: оборванная загрузка ничего не выполнит
main "$@"
