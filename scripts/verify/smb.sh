#!/usr/bin/env bash
# Isolated VM only. The application never receives mount privileges or credentials.
set -euo pipefail
[[ $GITHUB_ACTIONS == true && $QUALIFICATION_RUNNER == github-hosted ]]
export SMB_WORK
SMB_WORK=$(mktemp -d)
volume="$SMB_WORK/volume"
body="$SMB_WORK/work/body" # 作品在本机上，只有正文在共享里
mkdir -p "$volume" "$SMB_WORK/share" "$body" "$SMB_WORK/body"
chmod 777 "$SMB_WORK/share" "$SMB_WORK/body"
touch "$volume/README.txt"
echo 'not the song on the share' > "$volume/07.mp3" # 挂载之后就看不到了，卸载之后露出来

sudo apt-get update -qq
sudo apt-get install --no-install-recommends -y cifs-utils
sudo modprobe cifs
docker build -t ninekg-smb - <<'DOCKER'
FROM debian:bookworm-slim
RUN apt-get update && apt-get install -y --no-install-recommends samba
DOCKER
cat > "$SMB_WORK/smb.conf" <<'CONF'
[global]
server role = standalone server
map to guest = Bad User
server min protocol = SMB3
disable netbios = yes
smb ports = 445
load printers = no
[library]
path = /share
read only = no
guest ok = yes
guest only = yes
force user = nobody
directory mask = 0777
[body]
copy = library
path = /body
CONF
server=$(docker run -d -p 127.0.0.1:1445:445 -v "$SMB_WORK/share:/share" -v "$SMB_WORK/body:/body" \
    -v "$SMB_WORK/smb.conf:/etc/samba/smb.conf:ro" ninekg-smb smbd --foreground --no-process-group)
cleanup() {
    for mounted in "$volume" "$body"; do
        if mountpoint -q "$mounted"; then sudo umount "$mounted"; fi
    done
    docker rm -f "$server" >/dev/null
}
trap cleanup EXIT
mount_share() {
    local share=${1:-library} target=${2:-$volume}
    for attempt in {1..10}; do
        if sudo mount -t cifs "//127.0.0.1/$share" "$target" \
            -o "port=1445,username=guest,guest,vers=3.1.1,nosuid,nodev,noexec,uid=$(id -u),gid=$(id -g),cache=none,actimeo=0"; then
            findmnt -nr -o FSTYPE,SOURCE -T "$target"
            return
        fi
        sleep 1
    done
    docker logs "$server"
    exit 1
}
mount_share
dotnet test NineKgTools.Tests -c Release -p:DefineConstants=SMB_ACCEPTANCE \
    --filter FullyQualifiedName~SmbRemount --logger 'console;verbosity=normal' &
pid=$!
# 几个测试的先后不一定，要什么就做什么
taken() { [[ -f $SMB_WORK/$1 && ! -f $SMB_WORK/$1.done ]]; }
for attempt in {1..3000}; do
    if ! kill -0 "$pid" 2>/dev/null; then break; fi
    if taken detach; then
        sudo umount "$volume"
        [[ -f $volume/README.txt && ! -e $volume/A.mp3 && -f $SMB_WORK/share/A.mp3 ]]
        echo 'Detached share. Original still on server, only README visible on client.'
        touch "$SMB_WORK/detach.done"
    elif taken reconnect; then
        mount_share
        [[ -f $volume/A.mp3 && ! -e $volume/README.txt ]]
        touch "$SMB_WORK/reconnect.done"
    elif taken remount; then
        sudo umount "$volume"
        mount_share
        echo 'Unmounted and mounted again at once.'
        touch "$SMB_WORK/remount.done"
    fi
    if taken song-detach; then
        sudo umount "$volume"
        [[ -f $volume/07.mp3 && $(stat -c %s "$volume/07.mp3") -lt 100 && $(stat -c %s "$SMB_WORK/share/07.mp3") -eq 3000 ]]
        echo 'Detached the share a song is linked to. The link now opens the small file under the mount point.'
        touch "$SMB_WORK/song-detach.done"
    elif taken song-reattach; then
        mount_share
        touch "$SMB_WORK/song-reattach.done"
    fi
    for request in body-attach body-reattach; do
        if taken "$request"; then
            mount_share body "$body"
            touch "$SMB_WORK/$request.done"
        fi
    done
    if taken body-detach; then
        sudo umount "$body"
        [[ -z $(ls -A "$body") && -n $(ls -A "$SMB_WORK/body") ]]
        echo 'Detached the share inside the work. Its folder is still there, the mount point is empty.'
        touch "$SMB_WORK/body-detach.done"
    elif taken body-deny; then
        sudo chmod 000 "$SMB_WORK/body/pages"
        if ls "$body/pages"; then exit 1; fi
        echo 'The share is still mounted, the server refuses to list the folder in it.'
        touch "$SMB_WORK/body-deny.done"
    elif taken body-allow; then
        sudo chmod 777 "$SMB_WORK/body/pages"
        touch "$SMB_WORK/body-allow.done"
    fi
    for request in "$SMB_WORK"/put-*.mp3; do
        if [[ ! -f $request || -f $request.done ]]; then continue; fi
        file="$SMB_WORK/share/$(<"$request")"
        echo 'put in on the server' > "$file"
        chmod 666 "$file"
        echo "Put ${file##*/} in on the server. The client gets no notification."
        touch "$request.done"
    done
    sleep 0.2
done
wait "$pid"
