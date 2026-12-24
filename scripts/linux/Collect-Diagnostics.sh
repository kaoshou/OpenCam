#!/usr/bin/env bash
# SPDX-License-Identifier: AGPL-3.0-or-later
set -euo pipefail
umask 077
unset LD_PRELOAD LD_AUDIT LD_LIBRARY_PATH
app_directory=$(cd -- "$(dirname -- "$0")" && pwd -P)
diagnostics_directory=$(mktemp -d "${TMPDIR:-/tmp}/OpenCam-Linux-Diagnostics.XXXXXX")
printf '%s\n' 'Collects event timestamps, levels and OS/package versions only. No automatic upload.'
cp -- "$app_directory/LINUX-TEST-INFO.json" "$diagnostics_directory/"
uname -srm > "$diagnostics_directory/uname.txt"
if [[ -r /etc/os-release ]]; then grep -E '^(ID|VERSION_ID)=' /etc/os-release > "$diagnostics_directory/os-release"; fi
case "${XDG_SESSION_TYPE:-}" in x11|wayland) session=$XDG_SESSION_TYPE ;; *) session=unknown ;; esac
printf 'Session: %s\n' "$session" > "$diagnostics_directory/session.txt"
log_directory="${XDG_DATA_HOME:-$HOME/.local/share}/ScreenRecorder/Logs"
if [[ -d "$log_directory" && ! -L "$log_directory" ]]; then
  mkdir "$diagnostics_directory/logs"
  for day in 0 1 2 3; do
    leaf="app-$(date -d "$day days ago" +%Y%m%d).log"
    path="$log_directory/$leaf"
    [[ -f "$path" && ! -L "$path" && -r "$path" ]] || continue
    [[ $(stat -c %h -- "$path") == 1 && $(stat -c %s -- "$path") -le 2097152 ]] || continue
    head -c 2097152 -- "$path" | LC_ALL=C grep -aEo '^[0-9]{4}-[0-9]{2}-[0-9]{2} [0-9]{2}:[0-9]{2}:[0-9]{2}\.[0-9]{3} [+-][0-9]{2}:[0-9]{2} \[(VRB|DBG|INF|WRN|ERR|FTL)\]' > "$diagnostics_directory/logs/$leaf" || [[ $? == 1 ]]
  done
fi
"$app_directory/ffmpeg" -version | awk 'NR==1 && $3 ~ /^[0-9.]+$/ { print "FFmpeg", $3 }' > "$diagnostics_directory/ffmpeg-version.txt"
tar -czf "$diagnostics_directory.tar.gz" -C "$diagnostics_directory" .
printf 'Review before sharing.\nDiagnostics: %s.tar.gz\n' "$diagnostics_directory"
