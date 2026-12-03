#!/usr/bin/env bash
set -euo pipefail

MODE="SelfContained"   # SelfContained | FrameworkDependent
EXCLUDE_FFMPEG_CLI="false"
SKIP_ARCHIVE="false"
PACKAGE_FORMAT="all"   # all | tar | deb | rpm

while [[ $# -gt 0 ]]; do
  case "$1" in
    --mode)
      MODE="$2"
      shift 2
      ;;
    --exclude-ffmpeg-cli)
      EXCLUDE_FFMPEG_CLI="true"
      shift
      ;;
    --skip-archive)
      SKIP_ARCHIVE="true"
      shift
      ;;
    --format)
      PACKAGE_FORMAT="$2"
      shift 2
      ;;
    *)
      echo "Unknown argument: $1" >&2
      exit 1
      ;;
  esac
done

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
cd "$REPO_ROOT"

VERSION="$(sed -n 's:.*<VersionPrefix>\(.*\)</VersionPrefix>.*:\1:p' Directory.Build.props | head -n 1 | tr -d '[:space:]')"
VERSION="${VERSION:-0.0.0}"

if [[ "$MODE" == "SelfContained" ]]; then
  PROFILE="linux-x64-selfcontained"
  SUFFIX="linux-x64"
elif [[ "$MODE" == "FrameworkDependent" ]]; then
  PROFILE="linux-x64-framework-dependent"
  SUFFIX="linux-x64-fd"
else
  echo "Invalid --mode '$MODE'. Use SelfContained or FrameworkDependent." >&2
  exit 1
fi

BUNDLE_CLI="true"
if [[ "$EXCLUDE_FFMPEG_CLI" == "true" ]]; then
  BUNDLE_CLI="false"
  SUFFIX="${SUFFIX}-slim"
fi

# 1. Build native miniaudio shared library on Linux if missing
AUDIO_SO="$REPO_ROOT/tools/miniaudio/linux64/libninjavideo_audio.so"
if [[ "$(uname -s)" == "Linux" && ! -f "$AUDIO_SO" ]]; then
  echo "Building libninjavideo_audio.so..."
  bash "$REPO_ROOT/tools/miniaudio/build-posix.sh"
fi
if [[ ! -f "$AUDIO_SO" ]]; then
  echo "WARNING: $AUDIO_SO not found; run tools/miniaudio/build-posix.sh on Linux before distributing." >&2
fi

PUBLISH_DIR="$REPO_ROOT/publish/$SUFFIX"
rm -rf "$PUBLISH_DIR"
mkdir -p "$PUBLISH_DIR"

echo "Publishing NinjaVideo v$VERSION ($MODE, BundleFfmpegCli=$BUNDLE_CLI) -> $PUBLISH_DIR"
PROJ="$REPO_ROOT/src/NinjaVideo.App/NinjaVideo.App.csproj"

dotnet restore "$PROJ" -r linux-x64 -p:PublishProfile="$PROFILE" -p:UseSharedCompilation=false -m:1
dotnet publish "$PROJ" -c Release -r linux-x64 -p:PublishProfile="$PROFILE" -p:PublishDir="$PUBLISH_DIR/" -p:BundleFfmpegCli="$BUNDLE_CLI" --no-restore -p:UseSharedCompilation=false -m:1

find "$PUBLISH_DIR" -name "*.pdb" -type f -delete || true
rm -rf "$PUBLISH_DIR/tools/miniaudio/win64" "$PUBLISH_DIR/tools/ffmpeg/win64" || true
chmod +x "$PUBLISH_DIR/NinjaVideo.App" || true
if [[ -f "$PUBLISH_DIR/tools/ffmpeg/linux64/ffmpeg" ]]; then
  chmod +x "$PUBLISH_DIR/tools/ffmpeg/linux64/ffmpeg" "$PUBLISH_DIR/tools/ffmpeg/linux64/ffprobe" || true
fi

if [[ "$(uname -s)" == "Linux" && ( -n "${DISPLAY:-}" || -n "${WAYLAND_DISPLAY:-}" ) ]]; then
  echo "Running --smoke-startup check..."
  "$PUBLISH_DIR/NinjaVideo.App" --smoke-startup
elif [[ "$(uname -s)" == "Linux" ]] && command -v xvfb-run >/dev/null 2>&1; then
  echo "Running --smoke-startup check under xvfb-run..."
  xvfb-run -a "$PUBLISH_DIR/NinjaVideo.App" --smoke-startup
fi

FILE_COUNT="$(find "$PUBLISH_DIR" -type f | wc -l | tr -d '[:space:]')"
TOTAL_SIZE="$(du -sh "$PUBLISH_DIR" | awk '{print $1}')"
echo "Published folder: $TOTAL_SIZE ($FILE_COUNT files)"

if [[ "$SKIP_ARCHIVE" == "true" ]]; then
  exit 0
fi

DIST_DIR="$REPO_ROOT/dist"
mkdir -p "$DIST_DIR"

if [[ "$PACKAGE_FORMAT" == "all" || "$PACKAGE_FORMAT" == "tar" ]]; then
  TAR_PATH="$DIST_DIR/NinjaVideo-v${VERSION}-${SUFFIX}.tar.gz"
  rm -f "$TAR_PATH"
  tar -C "$PUBLISH_DIR" -czf "$TAR_PATH" .
  echo "Created tarball: $TAR_PATH ($(du -sh "$TAR_PATH" | awk '{print $1}'))"
fi

if [[ "$PACKAGE_FORMAT" == "all" || "$PACKAGE_FORMAT" == "deb" || "$PACKAGE_FORMAT" == "rpm" ]]; then
  if command -v nfpm >/dev/null 2>&1; then
    TMP_NFPM="$(mktemp /tmp/ninjavideo-nfpm-XXXXXX.yaml)"
    sed -e "s|\${NINJAVIDEO_VERSION}|$VERSION|g" -e "s|\${NINJAVIDEO_PUBLISH_DIR}|$PUBLISH_DIR|g" \
      "$REPO_ROOT/packaging/linux/nfpm.yaml" > "$TMP_NFPM"
    if [[ "$PACKAGE_FORMAT" == "all" || "$PACKAGE_FORMAT" == "deb" ]]; then
      DEB_PATH="$DIST_DIR/ninjavideo_${VERSION}_amd64.deb"
      nfpm package -f "$TMP_NFPM" -p deb -t "$DEB_PATH"
      echo "Created .deb: $DEB_PATH"
    fi
    if [[ "$PACKAGE_FORMAT" == "all" || "$PACKAGE_FORMAT" == "rpm" ]]; then
      RPM_PATH="$DIST_DIR/ninjavideo-${VERSION}-1.x86_64.rpm"
      nfpm package -f "$TMP_NFPM" -p rpm -t "$RPM_PATH"
      echo "Created .rpm: $RPM_PATH"
    fi
    rm -f "$TMP_NFPM"
  else
    echo "nfpm not found in PATH — skipped .deb / .rpm generation (tar.gz created). Install nfpm to build .deb and .rpm."
  fi
fi
