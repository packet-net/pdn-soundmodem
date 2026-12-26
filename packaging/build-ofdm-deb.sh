#!/usr/bin/env bash
# Builds the pdn-ofdm .deb for one architecture.
#
#   packaging/build-ofdm-deb.sh <version> [amd64|arm64] [outdir]
#
# Produces <outdir>/pdn-ofdm_<version>_<arch>.deb containing a self-contained
# single-file build (no .NET runtime dependency on the target) of the bench and
# field tool, installed under /usr/lib/pdn-ofdm with /usr/bin/pdn-ofdm a symlink
# into it, and a udev rule for CM108 and AIOC PTT. There is no service, no config
# file and no system user: the tool is run by hand.
#
# The binary and the package description both name the M0LTE.OfdmFm version it
# was built with, and /usr/lib/pdn-ofdm/BUILD.txt adds the source commit and
# the publish command. The tool's own --version line prints the tool and library
# versions together.
set -euo pipefail

VERSION="${1:?usage: build-ofdm-deb.sh <version> [arch] [outdir]}"
ARCH="${2:-amd64}"

case "$ARCH" in
  amd64) RID=linux-x64;   TRIPLET=x86_64-linux-gnu ;;
  arm64) RID=linux-arm64; TRIPLET=aarch64-linux-gnu ;;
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

PKGDIR=/usr/lib/pdn-ofdm
DOCDIR=/usr/share/doc/pdn-ofdm
UDEVDIR=/usr/lib/udev/rules.d

LIBRARY_VERSION="$(grep 'Include="M0LTE.OfdmFm"' "$ROOT/Directory.Packages.props" \
  | grep -o 'Version="[^"]*"' | head -1 | cut -d'"' -f2)"
[ -n "$LIBRARY_VERSION" ] \
  || { echo "could not read the M0LTE.OfdmFm version from Directory.Packages.props" >&2; exit 4; }
COMMIT="$(git -C "$ROOT" rev-parse --short=8 HEAD 2>/dev/null || echo unknown)"
SDK_VERSION="$(dotnet --version)"

# ReadyToRun, as the daemon's package is built: the tool's decode path first runs when the
# first burst arrives, not at start-up, and a Raspberry Pi 4 has a 500 ms capture buffer to
# keep up with. It costs a few MB and removes the first-use compile from that path.
dotnet publish "$ROOT/tools/Packet.SoundModem.OfdmFmTool/Packet.SoundModem.OfdmFmTool.csproj" \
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
         "$STAGE/root$DOCDIR" \
         "$STAGE/root$UDEVDIR" \
         "$STAGE/root/var/lib/pdn-levels" \
         "$STAGE/root/DEBIAN"

install -m 0755 "$STAGE/publish/pdn-ofdm" "$STAGE/root$PKGDIR/pdn-ofdm"
# Native shims published alongside the bundle (System.IO.Ports and friends).
for so in "$STAGE"/publish/*.so; do
  [ -e "$so" ] || continue
  install -m 0644 "$so" "$STAGE/root$PKGDIR/$(basename "$so")"
done
ln -s "..${PKGDIR#/usr}/pdn-ofdm" "$STAGE/root/usr/bin/pdn-ofdm"

# The SQLite shim that the referenced daemon project brings along. pdn-ofdm has no frame log,
# but the daemon's assembly is linked in and the native library would otherwise put the
# package's glibc floor at 2.34 (Debian 12), where the modem itself needs 2.27. Point it at
# the distribution's libsqlite3, exactly as the pdn-soundmodem package does, and let
# libsqlite3-0 below pull it in. A relative link, as Debian policy wants within /usr.
if [ -e "$STAGE/root$PKGDIR/libe_sqlite3.so" ]; then
  rm -f "$STAGE/root$PKGDIR/libe_sqlite3.so"
  ln -s "../$TRIPLET/libsqlite3.so.0" "$STAGE/root$PKGDIR/libe_sqlite3.so"
fi

# CM108 and AIOC hidraw nodes to the audio group, so a user in it can key the radio: the same
# rule as pdn-soundmodem's, under a name of its own because dpkg refuses two packages one path.
install -m 0644 "$HERE/70-pdn-soundmodem.rules" "$STAGE/root$UDEVDIR/70-pdn-ofdm.rules"
install -m 0644 "$HERE/copyright" "$STAGE/root$DOCDIR/copyright"
install -m 0644 "$ROOT/tools/Packet.SoundModem.OfdmFmTool/README.md" "$STAGE/root$DOCDIR/README.md"

# Debian changelog. A numeric SOURCE_DATE_EPOCH keeps rebuilds of a tag byte-identical;
# anything else (an ISO string from a CI event payload, say) falls back to now rather
# than failing the build on `date -R`.
case "${SOURCE_DATE_EPOCH:-}" in
  ''|*[!0-9]*) CHANGELOG_DATE="$(date -R)" ;;
  *)           CHANGELOG_DATE="$(date -R --date="@$SOURCE_DATE_EPOCH")" ;;
esac
cat > "$STAGE/changelog.Debian" <<EOF
pdn-ofdm ($VERSION) unstable; urgency=medium

  * Release $VERSION. See https://github.com/packet-net/pdn-soundmodem/releases/tag/v$VERSION

 -- Tom Fanning M0LTE <tom@m0lte.uk>  $CHANGELOG_DATE
EOF
gzip -9n -c "$STAGE/changelog.Debian" > "$STAGE/root$DOCDIR/changelog.Debian.gz"
chmod 0644 "$STAGE/root$DOCDIR/changelog.Debian.gz"

cat > "$STAGE/root$PKGDIR/BUILD.txt" <<EOF
pdn-ofdm $VERSION
M0LTE.OfdmFm $LIBRARY_VERSION
commit $COMMIT
architecture $ARCH ($RID)
source date $CHANGELOG_DATE
dotnet SDK $SDK_VERSION
publish command: dotnet publish tools/Packet.SoundModem.OfdmFmTool/Packet.SoundModem.OfdmFmTool.csproj -c Release -r $RID --self-contained true -p:PublishSingleFile=true -p:PublishReadyToRun=true -p:Version=$VERSION
EOF
chmod 0644 "$STAGE/root$PKGDIR/BUILD.txt"

chmod 2775 "$STAGE/root/var/lib/pdn-levels"

INSTALLED_SIZE="$(du -k -s --apparent-size --exclude=DEBIAN "$STAGE/root" | cut -f1)"

# --- library version floors, read from the binary we just published -----------
# The executable is Microsoft's `singlefilehost` with our payload bundled into it, so its
# symbol-version floor is whatever .NET's runtime pack for this RID was built against, not
# anything this repo controls, and it moves without warning. Derive the floor from the ELF
# rather than asserting one here, and let apt refuse the install with a clear reason.
#
# Every ELF the package ships, not just the executable. PublishSingleFile leaves the native
# shims loose beside the binary and they are linked separately, so they do not share its
# floor. Detect ELF by its magic bytes rather than shelling out to `file`, which is not
# Essential and need not be on a build host.
#
# Regular files only (`find -type f` does not follow links). That matters: libe_sqlite3.so is
# a symlink to the distribution's libsqlite3, and readelf would follow it to the BUILD host's
# copy and read that host's floor into our Depends.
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
# ships the loader crash this whole block exists to prevent.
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

# The distribution SQLite the linked daemon assembly names (see the libe_sqlite3.so symlink
# above). 3.34 is Debian 11's, the oldest it has been run on.
SQLITE_MIN=3.34

# libgcc-s1 is deliberately left unversioned: the binary asks it only for GCC_3.0 and
# GCC_3.5, which every distribution in scope has carried for twenty years.
echo "floors for $ARCH: libc6 >= $GLIBC_MIN, libstdc++6 >= $STDCXX_MIN (GLIBCXX_$GLIBCXX_MIN), libsqlite3-0 >= $SQLITE_MIN"

cat > "$STAGE/root/DEBIAN/control" <<EOF
Package: pdn-ofdm
Version: $VERSION
Architecture: $ARCH
Maintainer: Tom Fanning M0LTE <tom@m0lte.uk>
Installed-Size: $INSTALLED_SIZE
Depends: libc6 (>= $GLIBC_MIN), libgcc-s1, libstdc++6 (>= $STDCXX_MIN), libasound2t64 | libasound2, libsqlite3-0 (>= $SQLITE_MIN)
Recommends: alsa-utils
Section: hamradio
Priority: optional
Homepage: https://github.com/packet-net/pdn-soundmodem
Description: Adaptive OFDM-FM packet-radio tool for bench and field work
 A small command-line tool that drives the adaptive OFDM-FM modem directly:
 one sound device, one PTT, one channel. It listens, sends datagrams, times
 pings and runs AX.25 connections without a KISS server or a config file.
 .
 This build was made with M0LTE.OfdmFm $LIBRARY_VERSION, which does the
 waveform. pdn-ofdm --version prints the tool and library versions together,
 and /usr/lib/pdn-ofdm/BUILD.txt names the source commit.
 .
 Self-contained: it carries its own .NET runtime. The package installs no
 service, no config file and no system user; run it by hand.
EOF

cat > "$STAGE/root/DEBIAN/postinst" <<'EOF'
#!/bin/sh
set -e
if [ "$1" = configure ]; then
    # The level pdn-ofdm tone saves, one file a sound card, read by the service and by every user of the card: the audio
    # group, which is who may use one. Setgid, so the files are that group's whoever writes them. Never fatal.
    if ! { mkdir -p /var/lib/pdn-levels && chgrp audio /var/lib/pdn-levels && chmod 2775 /var/lib/pdn-levels; }; then
        echo "pdn-ofdm: could not set up /var/lib/pdn-levels; saved levels stay with each user"
    fi
    # Apply the hidraw rule to interfaces already plugged in. Skipped where udev is not running
    # (a container, a chroot).
    if [ -d /run/udev ] && command -v udevadm >/dev/null; then
        udevadm control --reload-rules >/dev/null 2>&1 || true
        udevadm trigger --subsystem-match=hidraw --action=change >/dev/null 2>&1 || true
    fi
fi
EOF
chmod 0755 "$STAGE/root/DEBIAN/postinst"
sh -n "$STAGE/root/DEBIAN/postinst"

mkdir -p "$OUTDIR"
DEB="$OUTDIR/pdn-ofdm_${VERSION}_${ARCH}.deb"
# -Zxz: pin xz - dpkg-deb's zstd default (dpkg >= 1.21.18) can't be unpacked by
# Debian Bullseye's dpkg, so a zstd .deb refuses to install there.
dpkg-deb --build --root-owner-group -Zxz "$STAGE/root" "$DEB"
echo "built: $DEB"
