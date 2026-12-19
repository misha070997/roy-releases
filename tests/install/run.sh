#!/usr/bin/env bash
# Проверка install.sh в чистой системе: запускается внутри привилегированного контейнера Ubuntu/Debian (см. build.yml).
set -euo pipefail
B=http://127.0.0.1:47800; J=/tmp/jar; H='X-Roy-Local: 1'
KEY=$(printf 'ab%.0s' $(seq 32)); PASS='Пароль "x" \ $1 тест'
fail() { echo "ПРОВАЛ: $*"; docker logs --tail 50 roy 2>&1 || true; exit 1; }
code() { curl -s -o /dev/null -w '%{http_code}' "$@"; }
login() { jq -n --arg u "$1" --arg p "$2" '{user:$u,password:$p}' | curl -s -c $J -H "$H" -H 'Content-Type: application/json' --data-binary @- ${3:-$B}/api/web/login; }
ready() { for _ in $(seq 40); do [ "$(code $B/)" = 200 ] && return; sleep 1; done; fail "не отвечает"; }

apt-get update -qq; DEBIAN_FRONTEND=noninteractive apt-get install -y -qq curl jq expect >/dev/null
export LANG=C.UTF-8
# В контейнере нет systemd. У Debian есть и сценарий init.d, а в Ubuntu его нет — там службу Docker запускаем сами
(until [ -x /usr/bin/dockerd ] && command -v docker >/dev/null; do sleep 1; done; sleep 12
 [ -e /etc/init.d/docker ] || dockerd >/tmp/dockerd.log 2>&1) &
# Как у пользователя: скрипт приходит по каналу, ответы вводятся с терминала
cat > /tmp/first.exp <<'X'
set timeout 400
proc want {p a} {
  expect {
    -re $p { send -- "$a\r" }
    timeout { puts "нет вопроса: $p"; exit 9 }
    eof { puts "скрипт завершился раньше: $p"; exit 9 }
  }
}
spawn bash -c "cat /src/install.sh | bash"
want "Установить его" "y"
want "Папка для файлов" "/srv/roy-test"
want "Логин" "misha"
want "Пароль \\(не короче" "short"
want "Пароль \\(не короче" $env(PASS)
want "ещё раз" $env(PASS)
want "Ключ сети \\(" "это не ключ"
want "Ключ сети \\(" $env(KEY)
expect eof
lassign [wait] a b c rc
exit $rc
X
PASS="$PASS" KEY="$KEY" expect /tmp/first.exp || fail "первая установка"

echo "== настройки закрыты, секретов в контейнере нет"
[ "$(stat -c %a /opt/roy/config/config.json)" = 600 ] || fail "права config.json"
[ "$(stat -c %a /opt/roy/config)" = 700 ] || fail "права config"
jq -e --arg k "$KEY" '.networkKey==$k and .nodeRole=="archive"' /opt/roy/config/config.json >/dev/null || fail "ключ или роль"
! grep -qF "$PASS" /opt/roy/config/config.json || fail "пароль открытым текстом"
! docker inspect roy | grep -q "$KEY" || fail "ключ виден в docker inspect"
[ "$(docker inspect -f '{{.Config.User}}' roy)" != 0:0 ] || fail "работает от root"

echo "== вход"
[ "$(code $B/)" = 200 ] || fail "страница"
for p in /api/local/config /api/local/key /api/local/dirs /api/status; do [ "$(code -H "$H" $B$p)" = 401 ] || fail "$p без входа"; done
[ "$(login misha wrong-password | jq .ok)" = false ] || fail "пустил с неверным паролем"
[ "$(login misha "$PASS" | jq .ok)" = true ] || fail "не пустил с верным паролем"
[ "$(code -b $J $B/api/local/key)" = 401 ] || fail "без заголовка X-Roy-Local"
ip=$(hostname -I | awk '{print $1}')
[ "$(login misha "$PASS" "http://$ip:47800" | jq .ok)" = true ] || fail "вход по IP сервера"
login misha "$PASS" >/dev/null
[ "$(curl -s -b $J -H "$H" $B/api/local/web | jq .server)" = true ] || fail "режим сервера"
curl -s -b $J -H "$H" $B/api/local/config | jq -e '.networkKey=="" and .webPasswordHash==""' >/dev/null || fail "секреты отдаются окну"

echo "== папки"
curl -s -b $J -H "$H" -X POST "$B/api/local/dirs?parent=/data&name=Docs" | jq -e '.ok' >/dev/null || fail "создать папку"
[ -d /srv/roy-test/Docs ] || fail "папки нет на диске"
[ "$(code -b $J -H "$H" "$B/api/local/dirs?path=/config")" = 404 ] || fail "видно папку вне /data"
[ "$(code -b $J -H "$H" "$B/api/local/dirs?path=/data/../config")" = 404 ] || fail "выход через .."
save() { curl -s -b $J -H "$H" $B/api/local/config | jq -c --arg p "$1" '.folders=[{id:"docs",path:$p,historyLimitGb:7}]' |
  curl -s -b $J -H "$H" -H 'Content-Type: application/json' --data-binary @- $B/api/local/config; }
[ "$(save /etc | jq .ok)" = false ] || fail "принял папку вне /data"
[ "$(curl -s -b $J -H "$H" $B/api/local/config | jq -c '.folders=[{id:"docs",path:"/data/Docs",historyLimitGb:-1}]' |
  curl -s -b $J -H "$H" -H 'Content-Type: application/json' --data-binary @- $B/api/local/config | jq .ok)" = false ] || fail "принял неверный лимит"
save /data/Docs | jq -e '.ok' >/dev/null || fail "не сохранил папку"
sleep 6; ready
[ "$(curl -s -b $J -H "$H" $B/api/local/config | jq -r '.folders[0].path')" = /data/Docs ] || fail "папка или вход не пережили перезапуск"

[ "$(curl -s -b $J -H "$H" $B/api/local/config | jq '.folders[0].historyLimitGb')" = 7 ] || fail "лимит истории не сохранился"

echo "== повторный запуск сохраняет настройки"
before=$(jq -S . /opt/roy/config/config.json)
ROY_YES=1 bash /src/install.sh </dev/null || fail "повторный запуск"
[ "$before" = "$(jq -S . /opt/roy/config/config.json)" ] || fail "настройки изменились"
[ "$(docker ps -a --format '{{.Names}}' | sort | xargs)" = roy ] || fail "лишние контейнеры"

echo "== неудачное обновление возвращает прежний контейнер"
printf 'FROM %s\nENTRYPOINT ["/bin/false"]\n' "$ROY_IMAGE" | docker build -q -t localhost:5000/roy:bad - >/dev/null
docker push -q localhost:5000/roy:bad >/dev/null
! ROY_IMAGE=localhost:5000/roy:bad ROY_YES=1 bash /src/install.sh </dev/null || fail "плохой образ принят"
ready
[ "$(docker inspect -f '{{.Config.Image}}' roy)" = "$ROY_IMAGE" ] || fail "прежний контейнер не вернулся"

echo "== подбор пароля останавливается"
for _ in 1 2 3 4 5; do login misha bad-password >/dev/null; done
login misha "$PASS" | jq -r .message | grep -q 'Слишком много' || fail "нет паузы после ошибок"

echo "== смена пароля закрывает старые сессии"
ROY_USER=misha ROY_PASSWORD=new-password-1 ROY_YES=1 bash /src/install.sh </dev/null || fail "смена пароля"
[ "$(code -b $J -H "$H" $B/api/local/config)" = 401 ] || fail "старая сессия жива"
[ "$(login misha new-password-1 | jq .ok)" = true ] || fail "новый пароль"
jq -e --arg k "$KEY" '.networkKey==$k and .folders[0].id=="docs"' /opt/roy/config/config.json >/dev/null || fail "ключ или папки потеряны"

echo "== чужой контейнер roy не трогаем"
docker rm -f roy >/dev/null; docker create --name roy "$ROY_IMAGE" >/dev/null; id=$(docker inspect -f '{{.Id}}' roy)
! ROY_YES=1 bash /src/install.sh </dev/null || fail "заменил чужой контейнер"
[ "$(docker inspect -f '{{.Id}}' roy)" = "$id" ] || fail "чужой контейнер изменён"
echo "ВСЁ ХОРОШО"
