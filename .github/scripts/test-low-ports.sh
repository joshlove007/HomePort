#!/usr/bin/env bash
# Ports 443 and 80 without root (docs/https.md), tried on the image as a server pulls it from a registry.
# Usage: test-low-ports.sh <image in a registry, amd64 and arm64>
set -euo pipefail
image=$1
second=(--entrypoint /usr/share/dotnet-ports/dotnet)
# As in a careful Compose file. New Docker versions allow low ports by themselves, so the sysctl takes that away again.
strict=(--read-only --tmpfs /tmp --cap-drop ALL --security-opt no-new-privileges:true --sysctl net.ipv4.ip_unprivileged_port_start=1024
  -e HomePort__PublicUrl=https://homepage.example.com -v lowports:/config)
fail() { echo "::error::$*"; docker logs low 2>&1 | tail -40 || true; exit 1; }
address() { docker inspect -f '{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}' low; }
start() { # the options, then -- and what to run
  local options=(); while [ "$1" != -- ]; do options+=("$1"); shift; done; shift
  docker rm -f low >/dev/null 2>&1 || true
  docker run -d --name low "${strict[@]}" "${options[@]}" "$image" "$@" >/dev/null
  for _ in $(seq 30); do curl -fsS -m 2 "http://$(address):8080/healthz" >/dev/null 2>&1 && return; sleep 1; done
  fail "HomePort didn't start: ${options[*]}"
}

for arch in amd64 arm64; do
  docker image rm -f "$image" >/dev/null 2>&1 || true
  docker pull -q --platform "linux/$arch" "$image" >/dev/null
  id=$(docker create --platform "linux/$arch" "$image")
  docker export "$id" -o image.tar
  docker rm "$id" >/dev/null
  # "p" for only this one right: version 2, not effective by itself, bit 10. And nothing on the usual starter.
  python3 - "$arch" <<'P'
import struct, sys, tarfile
right = "SCHILY.xattr.security.capability"
with tarfile.open("image.tar", errors="surrogateescape") as tar:
    second, usual = tar.getmember("usr/share/dotnet-ports/dotnet"), tar.getmember("usr/share/dotnet/dotnet")
value = second.pax_headers.get(right, "").encode("utf-8", "surrogateescape")
assert struct.unpack("<5I", value[:20]) == (0x02000000, 0x400, 0, 0, 0), f"{sys.argv[1]}: the right is {value!r}"
assert right not in usual.pax_headers, f"{sys.argv[1]}: the usual starter has a right too"
print(f"{sys.argv[1]}: the right is there, on a file of {second.size} bytes")
P
  rm image.tar
done
docker image rm -f "$image" >/dev/null
docker pull -q --platform linux/amd64 "$image" >/dev/null

docker volume rm lowports >/dev/null 2>&1 || true
start --
echo "The usual start works without any right."

# HomePort's own https in Testing, on 443 and 80. Nobody gave it a certificate, so it makes one up.
docker stop low >/dev/null
sudo python3 - "$(docker volume inspect -f '{{.Mountpoint}}' lowports)/homeport.db" <<'P'
import sqlite3, sys
db = sqlite3.connect(sys.argv[1])
db.execute("insert into Settings(Name, Json, Updated) values('https', ?, '2026-01-01 00:00:00')", ('{"state":"Testing","port":443,"redirectPort":80}',))
db.commit()
db.close()
P

start --cap-add NET_BIND_SERVICE "${second[@]}" -- HomePort.Web.dll
for _ in $(seq 30); do docker logs low 2>&1 | grep -q "port 80 is open" && break; sleep 1; done
curl -fsS -m 5 -k --resolve "homepage.example.com:443:$(address)" https://homepage.example.com/healthz || fail "Nothing answers on 443"
echo
curl -sS -m 5 -o /dev/null -w 'port 80: %{http_code}\n' --resolve "homepage.example.com:80:$(address)" http://homepage.example.com/ || fail "Nothing answers on 80"
rights=$(sudo cat "/proc/$(docker inspect -f '{{.State.Pid}}' low)/status" | grep -E '^(Uid|NoNewPrivs|CapPrm|CapEff|CapBnd):' | tr -s '\t ' ' ')
echo "$rights"
grep -q "^Uid: 1654 1654" <<< "$rights" && grep -q "^NoNewPrivs: 1" <<< "$rights" || fail "Not our user, or without no-new-privileges"
grep -q "^CapPrm: 0000000000000400" <<< "$rights" && grep -q "^CapEff: 0000000000000000" <<< "$rights" || fail "Other rights than expected"
docker exec low dotnet HomePort.Web.dll --healthcheck || fail "The health check fails"
echo "443 and 80 work with the second starter, and the right is off again."

start "${second[@]}" -- HomePort.Web.dll
for _ in $(seq 40); do docker logs low 2>&1 | grep -q "isn't allowed to open port 443" && break; sleep 1; done
docker logs low 2>&1 | grep "isn't allowed to open port 443" || fail "It doesn't say what's missing"
echo "Without cap_add HomePort still starts, and says what's missing."
docker rm -f low >/dev/null
docker volume rm lowports >/dev/null

# The same for ports from ASPNETCORE_URLS, without a network or a volume: a way to try a server without touching anything on it.
docker run -d --name low --network none --no-healthcheck --memory 512m --user 1654:1654 --read-only --tmpfs /tmp \
  --tmpfs /config:uid=1654,gid=1654,mode=0700 --cap-drop ALL --cap-add NET_BIND_SERVICE --security-opt no-new-privileges:true \
  --sysctl net.ipv4.ip_unprivileged_port_start=1024 -e "ASPNETCORE_URLS=http://127.0.0.1:8080;http://127.0.0.1:443;http://127.0.0.1:80" \
  "${second[@]}" "$image" HomePort.Web.dll >/dev/null
for _ in $(seq 45); do docker logs low 2>&1 | grep -q "Application started" && break; sleep 1; done
docker logs low 2>&1 | grep -E "listening on: http://127.0.0.1:(443|80)$" | tee ports.txt
[ "$(wc -l < ports.txt)" = 2 ] || fail "443 and 80 from ASPNETCORE_URLS don't open"
docker rm -f low >/dev/null
