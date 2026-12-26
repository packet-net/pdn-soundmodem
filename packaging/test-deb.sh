#!/usr/bin/env bash
# Acceptance test for the pdn-soundmodem .deb, run in throwaway containers.
#
#   packaging/build-deb.sh 0.0.0-test amd64
#   packaging/test-deb.sh [version] [debdir] [arch]
#
# arch defaults to amd64 and must be the host's own (the containers run natively); the
# release workflow runs it on an arm64 runner for the arm64 package.
#
# Exercises install / seed / enable / remove / purge on Debian and Ubuntu, plus a real
# systemd instance (a plain image cannot catch a unit that systemd refuses to load, and
# deb-systemd-helper behaves differently when systemd is actually running).
#
# Needs Docker. Nothing is installed on the host.
set -uo pipefail

VERSION="${1:-0.0.0-test}"
HERE="$(cd "$(dirname "$0")" && pwd)"
DEBDIR="$(cd "${2:-$(dirname "$HERE")/artifacts}" && pwd)"
ARCH="${3:-amd64}"
DEB="pdn-soundmodem_${VERSION}_${ARCH}.deb"

[ -f "$DEBDIR/$DEB" ] || { echo "no $DEBDIR/$DEB - run packaging/build-deb.sh $VERSION $ARCH first" >&2; exit 2; }
command -v docker >/dev/null || { echo "docker is required" >&2; exit 2; }

WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"; docker rm -f pdnsm-systemd-test >/dev/null 2>&1' EXIT

# ---------------------------------------------------------------- plain container test
cat > "$WORK/plain.sh" <<PLAIN
#!/bin/bash
set -uo pipefail
DEB="$DEB"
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
check "package is installed"            "dpkg -l pdn-soundmodem | grep -q '^ii'"
check "saved levels directory"          "[ \"\$(stat -c '%U:%G %a' /var/lib/pdn-levels)\" = 'root:audio 2775' ]"
check "/usr/bin/pdn-soundmodem symlink" "[ -L /usr/bin/pdn-soundmodem ]"
check "payload in /usr/lib"             "[ -x /usr/lib/pdn-soundmodem/pdn-soundmodem ]"
check "native shim shipped"             "[ -f /usr/lib/pdn-soundmodem/libSystem.IO.Ports.Native.so ]"
# The frame log runs on the distribution's SQLite: the bundled one needs a newer glibc than
# Debian 11 has. A dangling link here is a wrong multiarch triplet in build-deb.sh.
check "sqlite is a link to the distro's" "[ -L /usr/lib/pdn-soundmodem/libe_sqlite3.so ]"
check "sqlite link resolves"            "[ -e /usr/lib/pdn-soundmodem/libe_sqlite3.so ]"
check "systemd unit installed"          "[ -f /usr/lib/systemd/system/pdn-soundmodem.service ]"
check "template unit installed"         "[ -f /usr/lib/systemd/system/pdn-soundmodem@.service ]"
check "hidraw udev rule installed"      "[ -f /usr/lib/udev/rules.d/70-pdn-soundmodem.rules ]"
# Must not live under /usr/share/doc: postinst reads it, and Debian permits doc to be
# stripped (the official Ubuntu images ship a dpkg path-exclude for exactly that).
check "example config outside doc"      "[ -f /usr/share/pdn-soundmodem/soundmodem.example.json ]"
check "config seeded"                   "[ -f /etc/pdn-soundmodem/soundmodem.json ]"
check "system user created"             "getent passwd pdn-soundmodem >/dev/null"
check "unit enabled on install"         "[ -L /etc/systemd/system/multi-user.target.wants/pdn-soundmodem.service ]"

echo
echo "== the binary runs from the packaged layout =="
out=$(timeout 25 /usr/bin/pdn-soundmodem --device null --ptt serial:/dev/ttyNOPE0:rts --kiss 18201 2>&1)
echo "$out" | grep -q 'DllNotFoundException' \
  && bad "native lib resolves (got DllNotFoundException)" \
  || ok  "native lib resolves - no DllNotFoundException"
echo "$out" | grep -q 'kiss tcp' && ok "modem starts and binds KISS" || bad "modem did not bind KISS"

echo
echo "== the frame log opens (SQLite loads) =="
# The frame log is where SQLite is first loaded, so a station without one never finds out its
# SQLite cannot load. Opening it runs the schema, so a database with a frames table proves the
# library resolved and works.
# The tests below use ALSA's null PCM (the shipped starter does not: it uses a pipe). Its
# definition is in libasound2-data's alsa.conf, which a minimal image may not have pulled in.
apt-get install -y -qq libasound2-data >/dev/null 2>&1 || true
printf '{ "device": "null", "kissPort": 18203, "frameLog": { "path": "/tmp/frames.db" } }\n' > /tmp/framelog.json
/usr/bin/pdn-soundmodem --config /tmp/framelog.json > /tmp/framelog.out 2>&1 &
pid=$!
sleep 6
check "still running with a frame log"  "kill -0 $pid 2>/dev/null"
check "frame log file created"          "[ -s /tmp/frames.db ]"
check "journal names the frame log"     "grep -q 'frame log: /tmp/frames.db' /tmp/framelog.out"
grep -q 'DllNotFoundException\|GLIBC_' /tmp/framelog.out \
  && { bad "SQLite failed to load"; tail -20 /tmp/framelog.out; } \
  || ok  "no DllNotFoundException or glibc error"
kill $pid 2>/dev/null; wait $pid 2>/dev/null

echo
echo "== remove =="
apt-get remove -y -qq pdn-soundmodem >/dev/null 2>&1
check "binary gone after remove"        "[ ! -e /usr/lib/pdn-soundmodem/pdn-soundmodem ]"
check "config survives remove"          "[ -f /etc/pdn-soundmodem/soundmodem.json ]"
check "user survives remove"            "getent passwd pdn-soundmodem >/dev/null"

echo
echo "== an upgrade replaces an unedited old example, and leaves an edited file alone =="
systemctl stop pdn-soundmodem.service >/dev/null 2>&1
cp /w/old-example.json /etc/pdn-soundmodem/soundmodem.json
chown root:root /etc/pdn-soundmodem/soundmodem.json; chmod 0644 /etc/pdn-soundmodem/soundmodem.json
apt-get install -y -qq --reinstall "/debs/$DEB" >/dev/null 2>&1
check "the unedited old example became the starter" "cmp -s /etc/pdn-soundmodem/soundmodem.json /usr/share/pdn-soundmodem/soundmodem.example.json"
check "and is group-writable by the service"        "[ \"\$(stat -c '%U:%G %a' /etc/pdn-soundmodem/soundmodem.json)\" = 'root:pdn-soundmodem 660' ]"
sed 's#/dev/hidraw0#/dev/hidraw1#' /w/old-example.json > /etc/pdn-soundmodem/soundmodem.json
chown root:root /etc/pdn-soundmodem/soundmodem.json; chmod 0644 /etc/pdn-soundmodem/soundmodem.json
cp /etc/pdn-soundmodem/soundmodem.json /tmp/edited.json
apt-get install -y -qq --reinstall "/debs/$DEB" >/dev/null 2>&1
check "an edited file is left alone"                "cmp -s /etc/pdn-soundmodem/soundmodem.json /tmp/edited.json"
check "but still made group-writable"               "[ \"\$(stat -c '%U:%G %a' /etc/pdn-soundmodem/soundmodem.json)\" = 'root:pdn-soundmodem 660' ]"
systemctl stop pdn-soundmodem.service >/dev/null 2>&1

echo
echo "== purge =="
apt-get purge -y -qq pdn-soundmodem >/dev/null 2>&1
check "config removed on purge"         "[ ! -e /etc/pdn-soundmodem/soundmodem.json ]"
check "config dir removed on purge"     "[ ! -d /etc/pdn-soundmodem ]"
check "user removed on purge"           "! getent passwd pdn-soundmodem >/dev/null"
check "no enable symlink left"          "[ ! -e /etc/systemd/system/multi-user.target.wants/pdn-soundmodem.service ]"

echo
[ "$FAIL" = 0 ] && echo "ALL CHECKS PASSED" || echo "SOME CHECKS FAILED"
exit $FAIL
PLAIN

# -------------------------------------------------------------- systemd container test
cat > "$WORK/systemd.sh" <<SYSD
#!/bin/bash
set -uo pipefail
DEB="$DEB"
SYSD
cat >> "$WORK/systemd.sh" <<'SYSD'
FAIL=0
ok(){ echo "  PASS  $1"; }
bad(){ echo "  FAIL  $1"; FAIL=1; }
check(){ if eval "$2"; then ok "$1"; else bad "$1"; fi; }

export DEBIAN_FRONTEND=noninteractive
apt-get update -qq >/dev/null 2>&1
# Docker images ship a policy-rc.d that makes every maintainer-script service start a
# no-op. Leave it in place and postinst's `start` is silently skipped, which would make
# any assertion about auto-start vacuous. Remove it so the real thing runs.
rm -f /usr/sbin/policy-rc.d
apt-get install -y -qq "/debs/$DEB" >/dev/null 2>&1

echo "== install under real systemd =="
check "package installed"     "dpkg -l pdn-soundmodem | grep -q '^ii'"
check "systemd sees the unit" "systemctl cat pdn-soundmodem.service >/dev/null 2>&1"
verify=$(systemd-analyze verify /usr/lib/systemd/system/pdn-soundmodem.service 2>&1)
[ -z "$verify" ] && ok "systemd-analyze verify is clean" || bad "systemd-analyze verify: $verify"
# A template is verified through an instance name, so %i has something to expand to.
verify=$(systemd-analyze verify pdn-soundmodem@second.service 2>&1)
[ -z "$verify" ] && ok "template verifies as an instance" || bad "template verify: $verify"
state=$(systemctl is-enabled pdn-soundmodem.service 2>&1)
[ "$state" = "enabled" ] && ok "enabled on install" || bad "expected enabled on install, got '$state'"
# postinst starts it too. The seeded starter config uses a private pipe device, so it must
# stay up with no sound card or radio; systemd must have actually executed it - assert on a timestamp systemd only sets once
# the main process has run. (`journalctl | grep -q .` is NOT a valid check here: it
# matches the literal "-- No entries --" line and so passes when nothing ever started.)
started=$(systemctl show pdn-soundmodem.service -p ExecMainStartTimestamp --value 2>/dev/null)
[ -n "$started" ] && ok "postinst started it ($started)" \
                  || bad "postinst did not start the unit - ExecMainStartTimestamp empty"
sleep 3
check "the seeded starter config keeps the service running" "systemctl is-active --quiet pdn-soundmodem.service"
# The setup page saves to the config file as the service user, so the file is root:pdn-soundmodem
# 0660, and a save from loopback (no key is set on the starter) must work on a fresh install.
check "config is root:pdn-soundmodem 0660" "[ \"\$(stat -c '%U:%G %a' /etc/pdn-soundmodem/soundmodem.json)\" = 'root:pdn-soundmodem 660' ]"
check "starter pipe lives in the state dir"  "[ -p /var/lib/pdn-soundmodem/starter-air ]"
apt-get install -y -qq curl >/dev/null 2>&1 || true
before=$(sha256sum /etc/pdn-soundmodem/soundmodem.json)
started_before_save=$(systemctl show pdn-soundmodem.service -p ExecMainStartTimestampMonotonic --value 2>/dev/null)
code=$(curl -s -o /tmp/persist.out -w '%{http_code}' -X POST --data-binary @/etc/pdn-soundmodem/soundmodem.json \
       'http://127.0.0.1:8107/api/config?persist=true' 2>/dev/null)
[ "$code" = "200" ] && ok "a persist POST from loopback succeeds on a fresh install" \
                    || { bad "persist POST answered '$code': $(cat /tmp/persist.out 2>/dev/null)"; }
[ "$before" = "$(sha256sum /etc/pdn-soundmodem/soundmodem.json)" ] && ok "the saved file is the document posted" \
                    || bad "the saved file differs from the document posted"
back=no
for _ in $(seq 1 20); do
  after=$(systemctl show pdn-soundmodem.service -p ExecMainStartTimestampMonotonic --value 2>/dev/null)
  if [ -n "$after" ] && [ "$after" != "$started_before_save" ] && systemctl is-active --quiet pdn-soundmodem.service; then
    back=yes; break
  fi
  sleep 1
done
[ "$back" = yes ] && ok "the service restarted and is back up after the save" \
                  || bad "the service did not restart and come back within 20 s of the save"

echo
echo "== start =="
systemctl start pdn-soundmodem.service >/dev/null 2>&1
sleep 3
if journalctl -u pdn-soundmodem.service --no-pager 2>/dev/null | grep -q 'DllNotFoundException\|203/EXEC'; then
  bad "unit failed for a packaging reason"
  journalctl -u pdn-soundmodem.service --no-pager -n 20 2>/dev/null
else
  ok "unit ran the binary (no exec/lib failure)"
fi
systemctl stop pdn-soundmodem.service >/dev/null 2>&1

echo
echo "== a template instance runs beside the plain unit =="
# Two null-device stations on two KISS ports, one per config file. The plain unit keeps its
# seeded file's name; the instance is whatever NAME.json the operator writes.
cp /etc/pdn-soundmodem/soundmodem.json /tmp/seeded.json
printf '{ "device": "null", "kissPort": 18201, "frameLog": {} }\n' > /etc/pdn-soundmodem/soundmodem.json
printf '{ "device": "null", "kissPort": 18202, "frameLog": {} }\n' > /etc/pdn-soundmodem/second.json
systemctl reset-failed pdn-soundmodem >/dev/null 2>&1 || true
systemctl enable --now pdn-soundmodem@second.service >/dev/null 2>&1
systemctl start pdn-soundmodem.service >/dev/null 2>&1
sleep 4
check "instance enabled"                "[ \"\$(systemctl is-enabled pdn-soundmodem@second.service)\" = enabled ]"
check "instance active"                 "systemctl is-active --quiet pdn-soundmodem@second.service"
check "plain unit active beside it"     "systemctl is-active --quiet pdn-soundmodem.service"
check "instance state dir created"      "[ -d /var/lib/pdn-soundmodem/second ]"
check "instance state dir is the service user's" \
      "[ \"\$(stat -c %U /var/lib/pdn-soundmodem/second)\" = pdn-soundmodem ]"
# The default frame log follows $STATE_DIRECTORY, so the two are two files, not one.
check "instance frame log under its own dir" "[ -f /var/lib/pdn-soundmodem/second/frames.db ]"
check "plain unit frame log where it was"    "[ -f /var/lib/pdn-soundmodem/frames.db ]"
journalctl -u pdn-soundmodem@second.service --no-pager 2>/dev/null \
  | grep -q 'frame log: /var/lib/pdn-soundmodem/second/frames.db' \
  && ok "instance journal names its own frame log" || bad "instance journal does not name /var/lib/pdn-soundmodem/second/frames.db"
instance_started=$(systemctl show pdn-soundmodem@second.service -p ExecMainStartTimestampMonotonic --value 2>/dev/null)
systemctl stop pdn-soundmodem.service >/dev/null 2>&1
cp /tmp/seeded.json /etc/pdn-soundmodem/soundmodem.json

echo
echo "== a bad config stops, and says why, instead of crash-looping =="
cp /etc/pdn-soundmodem/soundmodem.json /tmp/good.json
printf '{ "device": "null", "modems": [ { "subChannel": 0, "mode": } ] }' > /etc/pdn-soundmodem/soundmodem.json
systemctl reset-failed pdn-soundmodem >/dev/null 2>&1 || true
journalctl --rotate >/dev/null 2>&1; journalctl --vacuum-time=1s >/dev/null 2>&1
systemctl restart pdn-soundmodem >/dev/null 2>&1 || true
# Longer than RestartSec=5, so a unit that was going to crash-loop has had its chance.
sleep 9
restarts=$(systemctl show pdn-soundmodem.service -p NRestarts --value 2>/dev/null)
[ "$restarts" = "0" ] && ok "no restarts after a bad config (RestartPreventExitStatus=2)" \
                      || bad "expected 0 restarts, got '$restarts' - a bad config is crash-looping"
code=$(systemctl show pdn-soundmodem.service -p ExecMainStatus --value 2>/dev/null)
[ "$code" = "2" ] && ok "exited 2 (the code the unit refuses to retry)" \
                  || bad "expected exit 2 for a bad config, got '$code'"
log=$(journalctl -u pdn-soundmodem.service --no-pager 2>/dev/null)
echo "$log" | grep -q 'configuration error in /etc/pdn-soundmodem/soundmodem.json' \
  && ok "journal names the file" || bad "journal does not name the offending file"
echo "$log" | grep -q 'not valid JSON' && ok "journal says what is wrong" || bad "journal does not say what is wrong"
echo "$log" | grep -q 'docs/reference/config.md' && ok "journal points at the reference" || bad "journal has no pointer to docs"
echo "$log" | grep -q 'Unhandled exception' && bad "journal contains a stack trace" \
                                            || ok "no stack trace in the journal"
cp /tmp/good.json /etc/pdn-soundmodem/soundmodem.json
systemctl reset-failed pdn-soundmodem >/dev/null 2>&1 || true

echo
echo "== reinstall keeps enablement =="
apt-get install -y -qq --reinstall "/debs/$DEB" >/dev/null 2>&1
check "still enabled after reinstall" "[ \"\$(systemctl is-enabled pdn-soundmodem.service)\" = enabled ]"
# The running instance was on the old binary, so postinst restarts it as it does the plain unit.
sleep 2
check "instance still active after reinstall" "systemctl is-active --quiet pdn-soundmodem@second.service"
restarted=$(systemctl show pdn-soundmodem@second.service -p ExecMainStartTimestampMonotonic --value 2>/dev/null)
[ -n "$restarted" ] && [ "$restarted" != "$instance_started" ] \
  && ok "instance restarted on reinstall" || bad "instance not restarted on reinstall ($instance_started -> $restarted)"

echo
echo "== purge =="
apt-get purge -y -qq pdn-soundmodem >/dev/null 2>&1
check "unit gone"             "! systemctl cat pdn-soundmodem.service >/dev/null 2>&1"
check "no wants symlink left" "[ ! -e /etc/systemd/system/multi-user.target.wants/pdn-soundmodem.service ]"
check "template unit gone"    "! systemctl cat pdn-soundmodem@.service >/dev/null 2>&1"
check "instance not running"  "! systemctl is-active --quiet pdn-soundmodem@second.service"
check "instance wants symlink removed" "[ ! -e /etc/systemd/system/multi-user.target.wants/pdn-soundmodem@second.service ]"
check "instance config kept"  "[ -f /etc/pdn-soundmodem/second.json ]"
check "config removed"        "[ ! -e /etc/pdn-soundmodem/soundmodem.json ]"
check "user removed"          "! getent passwd pdn-soundmodem >/dev/null"

echo
[ "$FAIL" = 0 ] && echo "ALL CHECKS PASSED" || echo "SOME CHECKS FAILED"
exit $FAIL
SYSD

cp "$HERE/old-example.json" "$WORK/old-example.json"
chmod +x "$WORK"/*.sh
RC=0

# bullseye is the oldest Debian the amd64 and arm64 packages install on (glibc 2.31).
for img in debian:bullseye debian:bookworm ubuntu:24.04; do
  echo "################ $img ################"
  docker run --rm -v "$DEBDIR:/debs:ro" -v "$WORK:/w:ro" "$img" bash /w/plain.sh || RC=1
  echo
done

echo "################ debian:bookworm + systemd ################"
cat > "$WORK/Dockerfile" <<'EOF'
FROM debian:bookworm
RUN apt-get update && apt-get install -y --no-install-recommends systemd systemd-sysv dbus && apt-get clean
CMD ["/sbin/init"]
EOF
if docker build -q -t pdnsm-systemd "$WORK" >/dev/null 2>&1; then
  docker rm -f pdnsm-systemd-test >/dev/null 2>&1
  docker run -d --name pdnsm-systemd-test --privileged --cgroupns=host \
    -v /sys/fs/cgroup:/sys/fs/cgroup:rw --tmpfs /run --tmpfs /run/lock \
    -v "$DEBDIR:/debs:ro" -v "$WORK:/w:ro" pdnsm-systemd >/dev/null
  for _ in $(seq 1 20); do
    docker exec pdnsm-systemd-test systemctl is-system-running 2>/dev/null | grep -qE 'running|degraded' && break
    sleep 1
  done
  docker exec pdnsm-systemd-test bash /w/systemd.sh || RC=1
else
  echo "  SKIP  could not build the systemd image"
fi

echo
[ "$RC" = 0 ] && echo "=== deb acceptance: PASS ===" || echo "=== deb acceptance: FAIL ==="
exit $RC
