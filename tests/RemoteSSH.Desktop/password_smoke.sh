#!/usr/bin/env bash
# Run from the repository root after building Smoke.Desktop and its matching native server.
set -euo pipefail
server=$(realpath "$1")
client=$(realpath tests/RemoteSSH.Desktop/bin/Debug/net10.0)
sdk=$(dirname "$(readlink -f "$(command -v dotnet)")")
test -x "$client/Smoke.Desktop"
test -f "$server"
test "$(id -u)" != 0

# Only the throwaway container has a password-enabled sshd. No ports or host credentials are shared.
docker build -t sourcegit-ssh-password-test - <<'DOCKER'
FROM ubuntu:20.04
RUN apt-get update && DEBIAN_FRONTEND=noninteractive apt-get -o Acquire::Retries=3 install -y --no-install-recommends \
    git libicu66 python3 openssh-server openssh-client openssl gnome-keyring libsecret-tools dbus-x11 libfontconfig1 fonts-dejavu-core
DOCKER
docker run --rm --network none -i -e LANG=C.UTF-8 -e TEST_UID="$(id -u)" \
    -v "$sdk:/sdk:ro" -v "$client:/client:ro" -v "$server:/server:ro" sourcegit-ssh-password-test bash -se <<'CONTAINER'
set -euo pipefail
useradd -m -u "$TEST_UID" -s /bin/bash testuser
mkdir -p /run/sshd
password="$(openssl rand -hex 18) 汉字 "'$!"'
printf 'testuser:%s\n' "$password" | chpasswd
cat > /tmp/ssh_config_test <<EOF
Port 2222
ListenAddress 127.0.0.1
HostKey /etc/ssh/ssh_host_ed25519_key
PermitRootLogin no
AllowUsers testuser
UsePAM no
PasswordAuthentication yes
PubkeyAuthentication no
AuthenticationMethods password
PermitTTY no
DisableForwarding yes
EOF
/usr/sbin/sshd -f /tmp/ssh_config_test -E /tmp/sshlog
cat >/tmp/check.sh <<'CHECK'
set -euo pipefail
read -r password
cd "$HOME"
export LANG=C.UTF-8 DOTNET_ROOT=/sdk PATH=/sdk:$PATH XDG_RUNTIME_DIR="$HOME/runtime"
mkdir -m 700 -p "$XDG_RUNTIME_DIR" "$HOME/.ssh"
# Run without the optional IPC_LOCK capability in an unprivileged container.
cp /usr/bin/gnome-keyring-daemon "$HOME/gnome-keyring-daemon"
eval "$(printf 'temporary' | "$HOME/gnome-keyring-daemon" --unlock --components=secrets)"
export GNOME_KEYRING_CONTROL
printf 'Host test-profile\n  HostName 127.0.0.1\n  User testuser\n  Port 2299\n' > "$HOME/.ssh/config"
printf '[127.0.0.1]:2222 ' > "$HOME/.ssh/known_hosts"
cat /etc/ssh/ssh_host_ed25519_key.pub >> "$HOME/.ssh/known_hosts"
git init -q repo
git -C repo -c user.name=developer -c user.email=test@example.com commit --allow-empty -qm init
dotnet --version
printf '%s\n' "$password" | /client/Smoke.Desktop test-profile "$HOME/repo" /tmp save-password /server
ref=$(python3 -c 'import json; print(json.load(open("/home/testuser/.config/SourceGit/preference.json"))["SSHConnections"][0]["CredentialId"])')
test "$(secret-tool lookup service sourcegit host 'SourceGit Remote SSH' account "$ref")" = "$password"
echo 'Stored credential read back in Secret Service.'
/client/Smoke.Desktop test-profile "$HOME/repo" /tmp reuse-password
if secret-tool lookup service sourcegit host 'SourceGit Remote SSH' account "$ref" >/dev/null; then exit 1; fi
echo 'Secret Service verified deletion.'
CHECK
printf '%s\n' "$password" | runuser -u testuser -- dbus-run-session -- bash /tmp/check.sh
CONTAINER
