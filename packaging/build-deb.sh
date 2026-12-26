#!/usr/bin/env bash
# Builds the pdn-soundmodem .deb for one architecture.
#
#   packaging/build-deb.sh <version> [amd64|arm64|armhf] [outdir]
#
# Produces <outdir>/pdn-soundmodem_<version>_<arch>.deb containing a self-contained
# single-file build (no .NET runtime dependency on the target), a systemd unit, a template
# unit for running more than one modem (pdn-soundmodem@NAME reads NAME.json) and an example
# config. Default outdir is <repo>/artifacts.
#
# Layout note: PublishSingleFile bundles the managed assemblies and the runtime, but
# leaves per-package native shims (libSystem.IO.Ports.Native.so) loose beside the
# executable, and .NET resolves those relative to the real path of the running binary.
# So the payload goes in /usr/lib/pdn-soundmodem/ and /usr/bin/pdn-soundmodem is a
# symlink into it. Installing only the bare executable to /usr/bin drops the shim and
# serial PTT dies with DllNotFoundException at the first key-down.
set -euo pipefail

VERSION="${1:?usage: build-deb.sh <version> [arch] [outdir]}"
ARCH="${2:-amd64}"

case "$ARCH" in
  amd64) RID=linux-x64;   TRIPLET=x86_64-linux-gnu ;;
  arm64) RID=linux-arm64; TRIPLET=aarch64-linux-gnu ;;
  armhf) RID=linux-arm;   TRIPLET=arm-linux-gnueabihf ;;
  *) echo "unsupported arch $ARCH" >&2; exit 2 ;;
esac

# dpkg-deb ships in the Essential `dpkg` package, so this only trips on a non-Debian host.
command -v dpkg-deb >/dev/null || { echo "dpkg-deb not found - this needs a Debian-family host" >&2; exit 3; }
# readelf reads the library-version floors out of the published binary (see the Depends
# section below). Refuse to build rather than fall back to an unversioned Depends: a
# package that understates what it needs installs onto machines it cannot run on.
command -v readelf >/dev/null || { echo "readelf not found - install binutils" >&2; exit 3; }

HERE="$(cd "$(dirname "$0")" && pwd)"
ROOT="$(dirname "$HERE")"
OUTDIR="${3:-$ROOT/artifacts}"
STAGE="$(mktemp -d)"
trap 'rm -rf "$STAGE"' EXIT

PKGDIR=/usr/lib/pdn-soundmodem
DOCDIR=/usr/share/doc/pdn-soundmodem
DATADIR=/usr/share/pdn-soundmodem
UNITDIR=/usr/lib/systemd/system
UDEVDIR=/usr/lib/udev/rules.d

# ReadyToRun: the daemon's own code is compiled ahead of time as well as the runtime's. Without
# it every code path is compiled the first time it runs, and a modem's decode path first runs
# when the first frame arrives: measured on a Raspberry Pi 4 (2026-11-18, OFDM-FM, a 20-frame
# transmission starting 14 s after the daemon did), the second frame was logged 1.5 s after the
# first where the frames were 0.57 s apart on the air, the 500 ms capture buffer overran, and 2 to
# 6 of the 20 frames were lost - in 6 starts of 6. Built this way: none lost in 6 of 6. It costs
# about 5 MB of package.
dotnet publish "$ROOT/src/Packet.SoundModem.Daemon/Packet.SoundModem.Daemon.csproj" \
  --configuration Release \
  --runtime "$RID" \
  --self-contained true \
  -p:PublishSingleFile=true \
  -p:PublishReadyToRun=true \
  -p:Version="$VERSION" \
  -p:DebugType=none \
  -p:GenerateDocumentationFile=false \
  --output "$STAGE/publish"

mkdir -p "$STAGE/root$PKGDIR" \
         "$STAGE/root/usr/bin" \
         "$STAGE/root$UNITDIR"          "$STAGE/root$UDEVDIR" \
         "$STAGE/root/etc/pdn-soundmodem" \
         "$STAGE/root$DATADIR" \
         "$STAGE/root$DOCDIR" \
         "$STAGE/root/var/lib/pdn-levels" \
         "$STAGE/root/DEBIAN"

install -m 0755 "$STAGE/publish/pdn-soundmodem" "$STAGE/root$PKGDIR/pdn-soundmodem"
# Native shims published alongside the bundle (System.IO.Ports and friends).
for so in "$STAGE"/publish/*.so; do
  [ -e "$so" ] || continue
  install -m 0644 "$so" "$STAGE/root$PKGDIR/$(basename "$so")"
done
ln -s "..${PKGDIR#/usr}/pdn-soundmodem" "$STAGE/root/usr/bin/pdn-soundmodem"

# The frame log's SQLite comes from the distribution, not from the bundle. The libe_sqlite3.so
# that SQLitePCLRaw publishes needs glibc 2.33 or later (2.34 on amd64), well above the 2.27
# the modem itself needs on amd64 and arm64, and so alone it put Debian 11 out of reach: apt refused
# the package, and a forced install died with DllNotFoundException the moment a frame log was
# configured. The provider binds the standard sqlite3_* API by name, so the distribution's
# libsqlite3.so.0 answers it unchanged; ship the name .NET loads as a symlink to that, and let
# libsqlite3-0 below pull it in. A side benefit: SQLite security fixes now arrive with the
# distribution's own updates. Windows and the NuGet packages keep the bundled copy; only the
# .deb does this. Relative, as Debian policy wants for a link within /usr.
[ -e "$STAGE/root$PKGDIR/libe_sqlite3.so" ] \
  || { echo "libe_sqlite3.so was not published - did the SQLite packaging change?" >&2; exit 4; }
rm -f "$STAGE/root$PKGDIR/libe_sqlite3.so"
ln -s "../$TRIPLET/libsqlite3.so.0" "$STAGE/root$PKGDIR/libe_sqlite3.so"

install -m 0644 "$HERE/pdn-soundmodem.service" "$STAGE/root$UNITDIR/pdn-soundmodem.service"
install -m 0644 "$HERE/pdn-soundmodem@.service" "$STAGE/root$UNITDIR/pdn-soundmodem@.service"
# CM108 and AIOC hidraw nodes to the audio group, which the service runs in: without it every
# CM108 station began with a udev rule written by hand.
install -m 0644 "$HERE/70-pdn-soundmodem.rules" "$STAGE/root$UDEVDIR/70-pdn-soundmodem.rules"
install -m 0644 "$HERE/copyright" "$STAGE/root$DOCDIR/copyright"
# The seed config lives under /usr/share/pdn-soundmodem, NOT /usr/share/doc: Debian
# permits /usr/share/doc to be stripped (the official Ubuntu images ship a dpkg
# path-exclude for it), and postinst reads this file - a maintainer script that
# depends on a doc path fails to configure on those systems.
install -m 0644 "$ROOT/soundmodem.example.json" "$STAGE/root$DATADIR/soundmodem.example.json"

# Debian changelog. A numeric SOURCE_DATE_EPOCH keeps rebuilds of a tag byte-identical;
# anything else (an ISO string from a CI event payload, say) falls back to now rather
# than failing the build on `date -R`.
case "${SOURCE_DATE_EPOCH:-}" in
  ''|*[!0-9]*) CHANGELOG_DATE="$(date -R)" ;;
  *)           CHANGELOG_DATE="$(date -R --date="@$SOURCE_DATE_EPOCH")" ;;
esac
cat > "$STAGE/changelog.Debian" <<EOF
pdn-soundmodem ($VERSION) unstable; urgency=medium

  * Release $VERSION. See https://github.com/packet-net/pdn-soundmodem/releases/tag/v$VERSION

 -- Tom Fanning M0LTE <tom@m0lte.uk>  $CHANGELOG_DATE
EOF
gzip -9n -c "$STAGE/changelog.Debian" > "$STAGE/root$DOCDIR/changelog.Debian.gz"
chmod 0644 "$STAGE/root$DOCDIR/changelog.Debian.gz"

chmod 2775 "$STAGE/root/var/lib/pdn-levels"

INSTALLED_SIZE="$(du -k -s --exclude=DEBIAN "$STAGE/root" | cut -f1)"

# --- library version floors, read from the binary we just published -----------
# The executable is Microsoft's `singlefilehost` with our payload bundled into it, so its
# symbol-version floor is whatever .NET's runtime pack for this RID was built against, not
# anything this repo controls, and it moves without warning: .NET 10 raised linux-arm from
# glibc 2.16 to 2.34, which is above Debian 11's 2.31. While Depends: said a bare `libc6`,
# apt installed that armhf package onto bullseye quite happily and the binary then died in
# the dynamic loader with "version `GLIBC_2.33' not found". So derive the floor from the
# ELF rather than asserting one here, and let apt refuse the install with a clear reason.
#
# Every ELF the package ships, not just the executable. PublishSingleFile leaves the native
# shims loose beside the binary and they are linked separately, so they do not share its
# floor: the bundled libe_sqlite3.so needed glibc 2.34 on amd64 while the executable next to
# it needs only 2.27. Reading the executable alone understated the package by seven glibc
# releases and reintroduced this very bug, just deferred - the package installed, started,
# printed its version, and would then have failed at the first frame written to the log,
# because that is when .NET dlopens the shim. Detect ELF by its magic bytes rather than
# shelling out to `file`, which is not Essential and need not be on a build host.
#
# Regular files only (`find -type f` does not follow links). That matters: libe_sqlite3.so is
# now a symlink to the distribution's libsqlite3, and readelf would follow it to the BUILD
# host's copy and read that host's floor into our Depends. The target machine's libsqlite3 is
# covered by its own package's dependencies, not by ours.
elf_files() {
  find "$STAGE/root" -type f -print | while IFS= read -r f; do
    [ "$(od -An -tx1 -N4 "$f" 2>/dev/null | tr -d ' \n')" = "7f454c46" ] && printf '%s\n' "$f"
  done
}

# .gnu.version_r is the authoritative record of which symbol versions of which libraries
# the loader must satisfy. Take the highest of one family (GLIBC, GLIBCXX) across the lot.
# "GLIBC_" cannot match inside "GLIBCXX_", so the two families do not overlap.
max_needed() {
  local family="$1" max="" v f
  while IFS= read -r f; do
    [ -n "$f" ] || continue
    v="$(readelf --version-info "$f" 2>/dev/null \
      | awk '/Version needs section/,0' \
      | grep -oE "${family}_[0-9][0-9.]*" \
      | sed "s/^${family}_//" \
      | sort -uV \
      | tail -1)"
    [ -n "$v" ] && max="$(printf '%s\n%s\n' "$max" "$v" | sort -uV | tail -1)"
  done <<EOF
$(elf_files)
EOF
  printf '%s' "$max"
}

# A glibc symbol version is the glibc release that introduced it, and libc6's package
# version is that same release, so this maps straight onto a Debian version constraint.
GLIBC_MIN="$(max_needed GLIBC)"
GLIBCXX_MIN="$(max_needed GLIBCXX)"
[ -n "$GLIBC_MIN" ] || { echo "could not read a GLIBC floor from the staged package" >&2; exit 4; }
[ -n "$GLIBCXX_MIN" ] || { echo "could not read a GLIBCXX floor from the staged package" >&2; exit 4; }

# libstdc++ versions its symbols by C++ ABI, not by package version, so this needs a table.
# Anchors measured against the distributions themselves: Debian 10 ships GCC 8 and tops out
# at 3.4.25, Debian 11 / GCC 10 at 3.4.28, Debian 12 / GCC 12 at 3.4.30, Debian 13 / GCC 14
# at 3.4.33. Unmeasured points round up to the next anchor, because the failure modes are
# not symmetric: too high refuses an install that would have worked and says why, too low
# ships the loader crash this whole block exists to prevent. An unknown value is a new GCC
# ABI nobody has checked, so stop and make someone extend the table.
case "$GLIBCXX_MIN" in
  3.4|3.4.[0-9]|3.4.1[0-9]|3.4.2[01]) STDCXX_MIN=5 ;;
  3.4.22)     STDCXX_MIN=6 ;;
  3.4.23|3.4.24) STDCXX_MIN=7 ;;
  3.4.25)     STDCXX_MIN=8 ;;
  3.4.26)     STDCXX_MIN=9 ;;
  3.4.27|3.4.28) STDCXX_MIN=10 ;;
  3.4.29)     STDCXX_MIN=11 ;;
  3.4.30)     STDCXX_MIN=12 ;;
  3.4.31|3.4.32) STDCXX_MIN=13 ;;
  3.4.33)     STDCXX_MIN=14 ;;
  3.4.34)     STDCXX_MIN=15 ;;
  *) echo "unknown GLIBCXX_$GLIBCXX_MIN - extend the table in $0" >&2; exit 4 ;;
esac

# The distribution SQLite the frame log runs on (see the libe_sqlite3.so symlink above). 3.34 is
# Debian 11's, the oldest it has been run on. The frame log's SQL needs nothing newer: WAL,
# ALTER TABLE ADD COLUMN and pragma_table_info, all far older; no RETURNING (3.35) or STRICT
# tables (3.37). Raise this if the frame log starts to need a newer feature.
SQLITE_MIN=3.34

# libgcc-s1 is deliberately left unversioned: the binary asks it only for GCC_3.0 and
# GCC_3.5, which every distribution in scope has carried for twenty years.
echo "floors for $ARCH: libc6 >= $GLIBC_MIN, libstdc++6 >= $STDCXX_MIN (GLIBCXX_$GLIBCXX_MIN), libsqlite3-0 >= $SQLITE_MIN"

cat > "$STAGE/root/DEBIAN/control" <<EOF
Package: pdn-soundmodem
Version: $VERSION
Architecture: $ARCH
Maintainer: Tom Fanning M0LTE <tom@m0lte.uk>
Installed-Size: $INSTALLED_SIZE
Depends: libc6 (>= $GLIBC_MIN), libgcc-s1, libstdc++6 (>= $STDCXX_MIN), libasound2 | libasound2t64, libsqlite3-0 (>= $SQLITE_MIN), adduser
Section: hamradio
Priority: optional
Homepage: https://github.com/packet-net/pdn-soundmodem
Description: Headless soundcard packet-radio modem (KISS TCP)
 AFSK 1200, BPSK 300 / QPSK 2400 / QPSK 3600 (IL2P+CRC), 9600 baseband
 (classic G3RUH and IL2P) and FX.25, with native DCD, p-persistent CSMA,
 serial/CM108 PTT and a multi-client KISS-over-TCP server.
 .
 Ships a systemd unit, enabled and started on install with a starter config that
 listens to nothing. Open http://THIS-MACHINE:8107/config in a browser to set the
 station up, or edit /etc/pdn-soundmodem/soundmodem.json for your sound device and
 PTT and then "systemctl restart pdn-soundmodem".
 .
 A second modem on the same machine is a second config file and a template
 instance: /etc/pdn-soundmodem/NAME.json and "systemctl enable --now
 pdn-soundmodem@NAME". Instances are never enabled by the package.
 .
 AGPL-3.0-or-later, with some parts GPL-3.0-or-later; see
 /usr/share/doc/pdn-soundmodem/copyright.
EOF

# --- maintainer scripts -------------------------------------------------------
# The systemd stanzas follow dh_installsystemd's default output: enable the unit and
# start it on install, restart it on upgrade. The template's instances are the operator's:
# never enabled or started by the package, but a running one is restarted on upgrade
# (it is running the old binary), stopped on remove and un-enabled on purge, the same as
# the plain unit. The seeded config is a starter on a private pipe device, so the first
# start after a fresh install succeeds on any machine and serves the setup page on port 8107.
# packaging/old-example.json is the starter's predecessor, byte for byte (it named a sound card
# and a PTT device most machines lack): an install still holding exactly that has never been
# edited, so postinst swaps it for the new one. Its checksum is put into postinst below.
OLD_EXAMPLE_SHA256="$(sha256sum "$HERE/old-example.json" | awk '{print $1}')"

cat > "$STAGE/root/DEBIAN/postinst" <<'EOF'
#!/bin/sh
set -e

EXAMPLE=/usr/share/pdn-soundmodem/soundmodem.example.json
CONFIG=/etc/pdn-soundmodem/soundmodem.json
OLD_EXAMPLE_SHA256=@OLD_EXAMPLE_SHA256@

case "$1" in
  configure)
    if ! getent passwd pdn-soundmodem >/dev/null; then
        adduser --system --no-create-home --group pdn-soundmodem
    fi
    if [ ! -e "$CONFIG" ] && [ -f "$EXAMPLE" ]; then
        cp "$EXAMPLE" "$CONFIG"
        # Seeded in the state the loop below acts on, whatever the umask.
        chown root:root "$CONFIG" 2>/dev/null || true
        chmod 0644 "$CONFIG" 2>/dev/null || true
        echo "pdn-soundmodem: seeded $CONFIG from the example."
    elif [ -f "$CONFIG" ] && [ -f "$EXAMPLE" ] && command -v sha256sum >/dev/null \
         && [ "$(sha256sum "$CONFIG" | awk '{print $1}')" = "$OLD_EXAMPLE_SHA256" ]; then
        # Never edited: the previous starter, which could not start on most machines.
        cp "$EXAMPLE" "$CONFIG"
        echo "pdn-soundmodem: replaced the unedited old example in $CONFIG with the new starter."
    fi
    # The config pages save to these files as the service user, so the service's group may
    # write them (and, at 0660, nobody else may read an api.key out of them). Only files the old
    # postinst left (regular, root:root, 0644) are touched; anything an admin set up otherwise
    # stays as it is. Never fatal: a failure here must not half-configure the package.
    if getent group pdn-soundmodem >/dev/null 2>&1; then
        for _f in /etc/pdn-soundmodem/*.json; do
            if [ -f "$_f" ] && [ ! -L "$_f" ] \
               && [ "$(stat -c '%U:%G %a' "$_f" 2>/dev/null)" = "root:root 644" ]; then
                chown root:pdn-soundmodem "$_f" 2>/dev/null && chmod 0660 "$_f" 2>/dev/null \
                    || echo "pdn-soundmodem: could not make $_f writable by the service; leaving it"
            fi
        done
    else
        echo "pdn-soundmodem: no pdn-soundmodem group; leaving the config files' permissions alone"
    fi
    # The level pdn-ofdm tone saves, one file a sound card, read by the service and by every user of the card: the audio
    # group, which is who may use one. Setgid, so the files are that group's whoever writes them. Never fatal.
    if ! { mkdir -p /var/lib/pdn-levels && chgrp audio /var/lib/pdn-levels && chmod 2775 /var/lib/pdn-levels; }; then
        echo "pdn-soundmodem: could not set up /var/lib/pdn-levels; saved levels stay with each user"
    fi
    # Apply the hidraw rule to interfaces already plugged in, so CM108 PTT works without a
    # re-plug. Skipped where udev is not running (a container, a chroot).
    if [ -d /run/udev ] && command -v udevadm >/dev/null; then
        udevadm control --reload-rules >/dev/null 2>&1 || true
        udevadm trigger --subsystem-match=hidraw --action=change >/dev/null 2>&1 || true
    fi
    echo "pdn-soundmodem: it runs a starter config that listens to nothing. Open"
    echo "                http://THIS-MACHINE:8107/config to set the station up, or edit"
    echo "                $CONFIG and systemctl restart pdn-soundmodem."
    echo "                A second modem is /etc/pdn-soundmodem/NAME.json and"
    echo "                systemctl enable --now pdn-soundmodem@NAME."
    ;;
esac

# Template instances currently running, one unit name per line; empty when systemd is not
# running. list-units only lists loaded units, which is what a running instance is.
running_instances() {
    if [ -d /run/systemd/system ] && command -v systemctl >/dev/null; then
        systemctl list-units --plain --no-legend --state=active,activating 'pdn-soundmodem@*.service' 2>/dev/null \
            | awk '{print $1}'
    fi
}

if [ "$1" = "configure" ] || [ "$1" = "abort-upgrade" ] || [ "$1" = "abort-deconfigure" ] || [ "$1" = "abort-remove" ]; then
    if command -v deb-systemd-helper >/dev/null; then
        # Undo the mask that postrm sets on remove.
        deb-systemd-helper unmask 'pdn-soundmodem.service' >/dev/null || true
        # was-enabled reports true for a unit the helper has never seen, so this enables on
        # first install and re-creates symlinks on upgrade if [Install] changed. The else
        # branch records current symlinks so purge cleans up after an admin who disabled it.
        if deb-systemd-helper --quiet was-enabled 'pdn-soundmodem.service'; then
            deb-systemd-helper enable 'pdn-soundmodem.service' >/dev/null || true
        else
            deb-systemd-helper update-state 'pdn-soundmodem.service' >/dev/null || true
        fi
    fi
    if [ -d /run/systemd/system ] && command -v systemctl >/dev/null; then
        systemctl --system daemon-reload >/dev/null || true
        # $2 is the previously-configured version: set on upgrade, empty on first install.
        if [ -n "${2:-}" ]; then _action=restart; else _action=start; fi
        if command -v deb-systemd-invoke >/dev/null; then
            deb-systemd-invoke "$_action" 'pdn-soundmodem.service' >/dev/null || true
            # An upgrade replaced the binary under every running instance too.
            if [ -n "${2:-}" ]; then
                for _unit in $(running_instances); do
                    deb-systemd-invoke restart "$_unit" >/dev/null || true
                done
            fi
        fi
    fi
fi

exit 0
EOF
sed -i "s/@OLD_EXAMPLE_SHA256@/$OLD_EXAMPLE_SHA256/" "$STAGE/root/DEBIAN/postinst"

cat > "$STAGE/root/DEBIAN/prerm" <<'EOF'
#!/bin/sh
set -e

running_instances() {
    systemctl list-units --plain --no-legend --state=active,activating 'pdn-soundmodem@*.service' 2>/dev/null \
        | awk '{print $1}'
}

if [ -d /run/systemd/system ] && [ "$1" = "remove" ] && command -v deb-systemd-invoke >/dev/null; then
    deb-systemd-invoke stop 'pdn-soundmodem.service' >/dev/null || true
    for _unit in $(running_instances); do
        deb-systemd-invoke stop "$_unit" >/dev/null || true
    done
fi

exit 0
EOF

cat > "$STAGE/root/DEBIAN/postrm" <<'EOF'
#!/bin/sh
set -e

if [ -d /run/systemd/system ] && command -v systemctl >/dev/null; then
    systemctl --system daemon-reload >/dev/null || true
fi

if [ "$1" = "remove" ] && command -v deb-systemd-helper >/dev/null; then
    deb-systemd-helper mask 'pdn-soundmodem.service' >/dev/null || true
fi

if [ "$1" = "purge" ]; then
    if command -v deb-systemd-helper >/dev/null; then
        deb-systemd-helper purge 'pdn-soundmodem.service' >/dev/null || true
        deb-systemd-helper unmask 'pdn-soundmodem.service' >/dev/null || true
    fi
    # Template instances are enabled by the operator, not the package, so deb-systemd-helper
    # knows nothing of them: remove their enable symlinks by hand, or a purged machine keeps
    # wants links to a unit that no longer exists. The instances' own config files
    # (/etc/pdn-soundmodem/NAME.json) are the operator's and are kept, like any other
    # file an admin put in /etc; so is everything under /var/lib/pdn-soundmodem.
    rm -f /etc/systemd/system/*.wants/pdn-soundmodem@*.service
    # soundmodem.json is seeded by postinst, not shipped by dpkg, so dpkg will not
    # remove it on purge - do it here.
    rm -f /etc/pdn-soundmodem/soundmodem.json
    rmdir --ignore-fail-on-non-empty /etc/pdn-soundmodem 2>/dev/null || true
    if getent passwd pdn-soundmodem >/dev/null; then
        deluser --system --quiet pdn-soundmodem >/dev/null 2>&1 || true
    fi
fi

exit 0
EOF

chmod 0755 "$STAGE/root/DEBIAN/postinst" "$STAGE/root/DEBIAN/prerm" "$STAGE/root/DEBIAN/postrm"
for s in postinst prerm postrm; do sh -n "$STAGE/root/DEBIAN/$s"; done

mkdir -p "$OUTDIR"
DEB="$OUTDIR/pdn-soundmodem_${VERSION}_${ARCH}.deb"
# -Zxz: pin xz - dpkg-deb's zstd default (dpkg >= 1.21.18) can't be unpacked by
# Debian Bullseye's dpkg, so a zstd .deb refuses to install there.
dpkg-deb --build --root-owner-group -Zxz "$STAGE/root" "$DEB"
echo "built: $DEB"
