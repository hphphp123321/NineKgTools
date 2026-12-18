#!/usr/bin/env bash
# Linux CI 在 Release 构建后执行。临时目录内运行发布版，完全隔离数据库、用户和媒体。
set -euo pipefail
cd "$(dirname "$0")/../.."
desktop=NineKgTools.Desktop/bin/Release/net10.0/NineKgTools.Desktop.runtimeconfig.json
jq -e '.runtimeOptions | .framework.name == "Microsoft.NETCore.App" and (.frameworks == null)' "$desktop" >/dev/null

work=$(mktemp -d)
pid=
cleanup() {
    status=$?
    if [[ -n $pid ]]; then
        kill "$pid" 2>/dev/null || true
        wait "$pid" || true
    fi
    if [[ $status != 0 && -f $work/log ]]; then tail -40 "$work/log" >&2; fi
    rm -rf -- "$work"
}
trap cleanup EXIT
dotnet publish NineKgTools.Web -c Release --no-build -o "$work/web"
mkdir -p "$work/web/Config" "$work/web/media"
port=$(python3 -c 'import socket; s=socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1])')
sed -e 's/web_host: 0.0.0.0/web_host: 127.0.0.1/' -e "s/web_port: 23333/web_port: $port/" \
    Config/config.example.yaml > "$work/web/Config/config.yaml"
cd "$work/web"
base="http://127.0.0.1:$port"
export NT_USER=smoke HOME="$work" NINEKG_RESET_DB=false
NT_PASSWORD=$(openssl rand -hex 24)
export NT_PASSWORD
dotnet NineKgTools.Web.dll > "$work/log" 2>&1 &
pid=$!
for _ in {1..90}; do
    kill -0 "$pid"
    if curl -fsS "$base/healthz" 2>/dev/null | grep -q Healthy; then break; fi
    sleep 1
done
curl -fsS "$base/healthz" | grep -q Healthy
[[ -s Config/tags.yaml && -s Database/database.db ]]
api="$base/api/auth"
cookie="$work/cookie"
unauthorized() {
    [[ $(curl -sS -o /dev/null -w '%{http_code}' "$@") == 401 ]]
}
unauthorized "$api/current-user"
unauthorized -d "username=$NT_USER&password=incorrect" "$api/login"
unauthorized "$base/api/image/cover.png"
curl -fsS -c "$cookie" -d "username=$NT_USER&password=$NT_PASSWORD" "$api/login" >/dev/null
curl -fsS -b "$cookie" "$api/current-user" | jq -e '.username == "smoke"' >/dev/null
for page in / /settings /sources /website /tasks/scheduled; do
    [[ $(curl -sS -b "$cookie" -o /dev/null -w '%{http_code}' "$base$page") == 200 ]]
done
# 同一张 PNG 经上传和读取后字节一致。
base64 -d > "$work/cover.png" <<< 'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII='
unauthorized -F "file=@$work/cover.png" "$base/api/image"
image=$(curl -fsS -b "$cookie" -F "file=@$work/cover.png" "$base/api/image" | jq -er '.imageUrl')
[[ $image == api/image/* ]]
curl -fsS -b "$cookie" "$base/$image" | cmp - "$work/cover.png"
# 修改凭据会注销会话。新密码生效，旧密码失效。
new_password=$(openssl rand -hex 24)
curl -fsS -b "$cookie" -c "$cookie" -d "currentPassword=$NT_PASSWORD&newPassword=$new_password" \
    "$api/change-password" | jq -e '.requireRelogin' >/dev/null
unauthorized -b "$cookie" "$api/current-user"
unauthorized -d "username=$NT_USER&password=$NT_PASSWORD" "$api/login"
curl -fsS -c "$cookie" -d "username=$NT_USER&password=$new_password" "$api/login" >/dev/null
curl -fsS -b "$cookie" -c "$cookie" -d "currentPassword=$new_password&newUsername=renamed" \
    "$api/change-username" | jq -e '.requireRelogin' >/dev/null
unauthorized -b "$cookie" "$api/current-user"
curl -fsS -c "$cookie" -d "username=renamed&password=$new_password" "$api/login" >/dev/null
curl -fsS -b "$cookie" "$api/current-user" | jq -e '.username == "renamed"' >/dev/null
curl -fsS -b "$cookie" -c "$cookie" -X POST "$api/logout" >/dev/null
unauthorized -b "$cookie" "$api/current-user"
echo "桌面运行时、Web 登录、页面、图片和退出检查通过"
