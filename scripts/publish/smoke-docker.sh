#!/usr/bin/env bash
# 只使用临时挂载目录和本地镜像。compose run 默认不发布端口。
set -euo pipefail
image=${1:?请指定已加载的本地镜像}
root=$(cd "$(dirname "$0")/../.." && pwd)
project=$(mktemp -d)
name=ninekg-smoke-${project##*.}
name=${name,,}
container=
cleanup() {
    if [[ -n $container ]]; then
        docker logs --tail 45 "$container" >&2 || true
        docker rm -f "$container" >/dev/null || true
    fi
    docker compose -p "$name" -f "$project/docker-compose.yml" down >/dev/null || true
    rm -rf -- "$project"
}
trap cleanup EXIT

cp "$root/docker-compose.yml" "$project/"
mkdir "$project"/{config,data,logs,cache,media}
chmod 711 "$project"
export NINEKG_UID=$(id -u) NINEKG_GID=$(id -g)
if [[ $NINEKG_UID == 0 ]]; then
    export NINEKG_UID=1001 NINEKG_GID=1001
    chown 1001:1001 "$project"/{config,data,logs,cache,media}
fi
printf 'NT_USER=smoke\nNT_PASSWORD=%s\n' "$(openssl rand -hex 20)" > "$project/.env"
printf 'services:\n  web:\n    image: "%s"\n' "$image" > "$project/local.yml"
compose=(docker compose -p "$name" -f "$project/docker-compose.yml" -f "$project/local.yml")
start() {
    container=$("${compose[@]}" run -d --no-deps --pull never -T web)
}
stop() {
    docker stop -t 12 "$container" >/dev/null
    docker rm "$container" >/dev/null
    container=
}
healthy() {
    start
    for _ in {1..90}; do
        if [[ $(docker exec "$container" curl -fsS http://127.0.0.1:23333/healthz 2>/dev/null) == Healthy ]]; then
            [[ $(docker exec "$container" id -u) != 0 ]]
            [[ -s $project/data/database.db ]]
            return
        fi
        [[ $(docker inspect -f '{{.State.Running}}' "$container") == true ]] || break
        sleep 1
    done
    echo '容器未通过 /healthz 检查' >&2
    exit 1
}

config="$project/config/config.yaml"
tags="$project/config/tags.yaml"
echo '空挂载首次启动'
healthy
# 真实调用编解码器，避免仅在首次上传时才发现镜像缺少原生库。
base64 -d <<< 'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=' |
    docker exec -i "$container" sh -ec '
        base=http://127.0.0.1:23333/api
        curl -fsS -c /tmp/smoke.cookie -d "username=$NT_USER&password=$NT_PASSWORD" "$base/auth/login" >/dev/null
        curl -fsS -b /tmp/smoke.cookie -F "file=@-;filename=cover.png" "$base/image" >/dev/null
    '
stop
python3 - "$project/data/database.db" <<'PYSQL'
import sqlite3, sys
with sqlite3.connect(f"file:{sys.argv[1]}?mode=ro", uri=True) as db:
    size = db.execute("SELECT Width, Height FROM Images WHERE Name LIKE '%.png'").fetchone()
    if size != (1, 1):
        raise SystemExit(f"PNG 尺寸错误 {size}")
PYSQL
[[ -s $config && -s $tags ]]
printf '\n# custom config\n' >> "$config"
printf '\n# custom tags\n' >> "$tags"
sha256sum "$config" "$tags" > "$project/before"
echo '重建容器并校验用户文件'
healthy
stop
sha256sum -c "$project/before"
echo '单独补齐 tags.yaml'
mv "$tags" "$project/custom-tags"
healthy
stop
[[ -s $tags ]]
head -1 "$project/before" | sha256sum -c -
echo '单独补齐 config.yaml'
mv "$config" "$project/custom-config"
mv "$project/custom-tags" "$tags"
healthy
stop
[[ -s $config ]]
tail -1 "$project/before" | sha256sum -c -
echo '只读空挂载应报错退出'
mkdir "$project/readonly"
printf '    volumes:\n      - ./readonly:/app/Config:ro\n' >> "$project/local.yml"
start
code=$(timeout 30 docker wait "$container")
[[ $code != 0 ]]
docker logs "$container" 2>&1 | grep -F '读写权限'
stop
echo 'Docker 启动与挂载检查通过'
