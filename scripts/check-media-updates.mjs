// SPDX-License-Identifier: AGPL-3.0-or-later
import { readFileSync } from 'node:fs';
import { pathToFileURL } from 'node:url';

const read = file => readFileSync(file, 'utf8');
export function mediaVersions() {
  const windows = JSON.parse(read('scripts/windows-media-sources.lock.json')).sources.find(x => x.id === 'ffmpeg');
  const versions = {
    windows: windows.url.match(/\/ffmpeg-(\d+\.\d+\.\d+)\.tar\.xz$/)?.[1],
    macos: read('scripts/build-ffmpeg-macos-arm64.sh').match(/^ffmpeg_version="(\d+\.\d+\.\d+)"$/m)?.[1],
    linux: read('scripts/linux/obs-source-inputs.mjs').match(/ffmpegVersion: 'n(\d+\.\d+\.\d+)'/)?.[1],
  };
  if (Object.values(versions).includes(undefined)) throw Error('Unrecognized media pin');
  return versions;
}

export function latestPatch(current, index) {
  const [major, minor] = current.split('.');
  const releases = [...index.matchAll(/href="ffmpeg-(\d+)\.(\d+)\.(\d+)\.tar\.xz"/g)]
    .filter(([, a, b]) => a === major && b === minor).map(m => Number(m[3]));
  if (!releases.includes(Number(current.split('.')[2]))) throw Error('Missing release data for ' + current);
  return [major, minor, Math.max(...releases)].join('.');
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const response = await fetch('https://ffmpeg.org/releases/', {signal: AbortSignal.timeout(30000)});
  if (!response.ok) throw Error('FFmpeg release index HTTP ' + response.status);
  const index = await response.text();
  for (const [platform, current] of Object.entries(mediaVersions())) {
    const latest = latestPatch(current, index);
    console.log(platform + ' FFmpeg ' + current + ' (latest patch ' + latest + ')');
    if (current !== latest) {
      console.error('::error::Review ' + platform + ' FFmpeg patch ' + latest);
      process.exitCode = 1;
    }
  }
}
