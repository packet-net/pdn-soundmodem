#!/usr/bin/env bash
# Acceptance test for the pdn-ofdm .deb, run in throwaway containers.
#
#   packaging/build-ofdm-deb.sh 0.0.0-test amd64
#   packaging/test-ofdm-deb.sh [version] [debdir] [arch]
#
# arch defaults to amd64 and must be the host's own (the containers run natively); the
# release workflow runs it on an arm64 runner for the arm64 package.
#
# Exercises install, the packaged layout, --version, formats and a receive-only listen on
# ALSA's null device, then remove and purge, on Debian 11, Debian 12 and Ubuntu 24.04.
#
# Needs Docker. Nothing is installed on the host.
set -uo pipefail

VERSION="${1:-0.0.0-test}"
HERE="$(cd "$(dirname "$0")" && pwd)"
DEBDIR="$(cd "${2:-$(dirname "$HERE")/artifacts}" && pwd)"
ARCH="${3:-amd64}"
DEB="pdn-ofdm_${VERSION}_${ARCH}.deb"

[ -f "$DEBDIR/$DEB" ] || { echo "no $DEBDIR/$DEB - run packaging/build-ofdm-deb.sh $VERSION $ARCH first" >&2; exit 2; }
command -v docker >/dev/null || { echo "docker is required" >&2; exit 2; }

WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

cat > "$WORK/plain.sh" <<PLAIN
#!/bin/bash
set -uo pipefail
DEB="$DEB"
VERSION="$VERSION"
PLAIN
cat >> "$WORK/plain.sh" <<'PLAIN'
FAIL=0
ok(){ echo "  PASS  $1"; }
bad(){ echo "  FAIL  $1"; FAIL=1; }
check(){ if eval "$2"; then ok "$1"; else bad "$1"; fi; }

export DEBIAN_FRONTEND=noninteractive
# Debian 11 is past its LTS and deb.debian.org is retiring it: on 2026-10-31 the security
# suite there listed packages whose files 404. archive.debian.org still has the lot.
if grep -q '^VERSION_CODENAME=bullseye' /etc/os-release; then
  sed -i 's|http://deb.debian.org|http://archive.debian.org|' /etc/apt/sources.list
fi
apt-get update -qq >/dev/null 2>&1
apt-get install -y -qq "/debs/$DEB" >/dev/null 2>&1 || apt-get install -y "/debs/$DEB" 2>&1 | tail -15

echo "== install =="
check "package is installed"            "dpkg -l pdn-ofdm | grep -q '^ii'"
check "saved levels directory"          "[ \"\$(stat -c '%U:%G %a' /var/lib/pdn-levels)\" = 'root:audio 2775' ]"
check "/usr/bin/pdn-ofdm symlink"       "[ -L /usr/bin/pdn-ofdm ]"
check "payload in /usr/lib"             "[ -x /usr/lib/pdn-ofdm/pdn-ofdm ]"
check "native shim shipped"             "[ -f /usr/lib/pdn-ofdm/libSystem.IO.Ports.Native.so ]"
# The SQLite shim the linked daemon brings along points at the distribution's library, so
# the package's glibc floor stays at the modem's rather than the bundled library's 2.34.
check "sqlite is a link to the distro's" "[ -L /usr/lib/pdn-ofdm/libe_sqlite3.so ]"
check "sqlite link resolves"             "[ -e /usr/lib/pdn-ofdm/libe_sqlite3.so ]"
check "BUILD.txt names the library"      "grep -q '^M0LTE.OfdmFm [0-9]' /usr/lib/pdn-ofdm/BUILD.txt"
check "udev rule shipped"               "grep -q 0d8c /usr/lib/udev/rules.d/70-pdn-ofdm.rules"
check "copyright is shipped"              "[ -f /usr/share/doc/pdn-ofdm/copyright ]"
check "description names the library"    "dpkg-query -W -f='\${Description}' pdn-ofdm | grep -q 'M0LTE.OfdmFm [0-9]'"
# No service, no config and no user: this package is a tool, not a daemon.
check "no service installed"             "[ ! -e /usr/lib/systemd/system/pdn-ofdm.service ]"
check "no config file"                   "[ ! -e /etc/pdn-ofdm ]"

echo
echo "== the binary runs from the packaged layout =="
version_out=$(pdn-ofdm --version 2>&1)
echo "$version_out"
library="$(sed -n 's/^M0LTE.OfdmFm //p' /usr/lib/pdn-ofdm/BUILD.txt)"
case "$version_out" in
  "pdn-ofdm $VERSION, M0LTE.OfdmFm $library")
    ok "the version line names the tool and the library BUILD.txt names" ;;
  *)
    bad "unexpected --version output: $version_out (BUILD.txt says library $library)" ;;
esac
# Opens no device and keys nothing; the first and last rungs prove the ladder is there.
formats_out=$(pdn-ofdm formats --size 32 2>&1)
# A here-string, not a pipe from echo: grep -q stops at the first match, and under pipefail the echo it cuts short would fail the check.
grep -qE '^ *480 +0\.211 +1 ' <<<"$formats_out" && ok "formats lists the ladder" || bad "formats did not list format 480"
grep -qE '^ *31 +0\.211 +8 ' <<<"$formats_out" && ok "formats lists the top rung" || bad "formats did not list format 31"

echo
echo "== a receive-only listen opens ALSA and starts =="
# ALSA's null PCM is defined in alsa.conf; a minimal image may keep it in libasound2-data.
apt-get install -y -qq libasound2-data >/dev/null 2>&1 || true
listen_rc=0
listen_out=$(timeout -s TERM 6 /usr/bin/pdn-ofdm listen --device null --call M0LTE-1 2>&1) || listen_rc=$?
echo "$listen_out" | grep -q 'DllNotFoundException\|GLIBC_' \
  && { bad "ALSA or glibc failed to load"; echo "$listen_out" | tail -10; } \
  || ok "ALSA loads - no DllNotFoundException or glibc error"
# timeout(1) returns 124 when it had to stop a run that was still going. A tool that
# exited earlier failed, even if its version line came out first.
[ "$listen_rc" = 124 ] \
  && ok "it ran until stopped after 6 s" \
  || { bad "it exited on its own after 6 s or less (status $listen_rc)"; echo "$listen_out" | tail -10; }
echo "$listen_out" | grep -q 'Listening as M0LTE-1, receive only' \
  && ok "it is listening, receive only" \
  || bad "it did not reach its listening line"
echo "$listen_out" | grep -q "pdn-ofdm $VERSION, M0LTE.OfdmFm " \
  && ok "the run names the tool and the library" \
  || bad "the listen run did not print the tool and library versions"

echo
echo "== remove =="
apt-get remove -y -qq pdn-ofdm >/dev/null 2>&1
check "binary gone after remove"        "[ ! -e /usr/lib/pdn-ofdm/pdn-ofdm ]"
check "symlink gone after remove"       "[ ! -e /usr/bin/pdn-ofdm ]"

echo
echo "== purge =="
apt-get purge -y -qq pdn-ofdm >/dev/null 2>&1
check "doc directory gone on purge"     "[ ! -d /usr/share/doc/pdn-ofdm ]"
check "no config left on purge"         "[ ! -e /etc/pdn-ofdm ]"

echo
[ "$FAIL" = 0 ] && echo "ALL CHECKS PASSED" || echo "SOME CHECKS FAILED"
exit $FAIL
PLAIN

chmod +x "$WORK"/*.sh
RC=0

for img in debian:bullseye debian:bookworm ubuntu:24.04; do
  echo "################ $img ################"
  docker run --rm -v "$DEBDIR:/debs:ro" -v "$WORK:/w:ro" "$img" bash /w/plain.sh || RC=1
  echo
done

echo
[ "$RC" = 0 ] && echo "=== pdn-ofdm deb acceptance: PASS ===" || echo "=== pdn-ofdm deb acceptance: FAIL ==="
exit $RC
