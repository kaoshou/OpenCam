// SPDX-License-Identifier: AGPL-3.0-or-later
import test from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { resolve } from 'node:path';

test('Pages workflow builds site separately from desktop releases', async () => {
  const path = resolve(import.meta.dirname, '../../.github/workflows/deploy-pages.yml');
  const yaml = await readFile(path, 'utf8');
  for (const expected of ['branches: [master]', "'website/**'", "'docs/USER_GUIDE.*.md'", "'docs/images/**'", "'src/ScreenRecorder.UI/Assets/app_icon.png'", "'.github/workflows/deploy-pages.yml'", 'workflow_dispatch:', 'npm ci --prefix website', 'npm test --prefix website', 'npm run build --prefix website', 'path: website/dist', 'name: github-pages', 'pages: write', 'id-token: write', "github.ref == 'refs/heads/master'"]) {
    assert.ok(yaml.includes(expected), `Missing ${expected}`);
  }
  assert.doesNotMatch(yaml, /gh release|tags:/);
  assert.match(yaml, /deploy:\s*\n\s*if: github\.ref/);
});

test('desktop releases are gated by tests and reproducible FFmpeg inputs', async () => {
  const path = resolve(import.meta.dirname, '../../.github/workflows/build-and-release.yml');
  const yaml = await readFile(path, 'utf8');
  const windowsInstaller = await readFile(
    resolve(import.meta.dirname, '../../scripts/install-windows-ffmpeg.ps1'),
    'utf8');
  const pinnedUrl = 'https://github.com/BtbN/FFmpeg-Builds/releases/download/autobuild-2026-09-30-13-08/ffmpeg-n8.1.3-9-g29e619e767-win64-gpl-8.1.zip';
  const sha256 = '7b801cdd3a1a0bb54ae6f572187e68b4ed54f52086cfee133fab2180bfb429fa';

  assert.match(yaml, /permissions:\s*\n\s*contents: read/);
  assert.equal((yaml.match(/contents: write/g) ?? []).length, 1);
  assert.match(yaml, /publish-release:[\s\S]*?permissions:\s*\n\s*contents: write/);
  assert.match(yaml, /dotnet test ScreenRecorder\.sln/);
  assert.match(yaml, /verify-portable:[\s\S]*?runs-on: ubuntu-latest[\s\S]*?npm test --prefix website/);
  assert.match(yaml, /verify-portable:[\s\S]*?apt-get[^\n]*install -y --no-install-recommends ffmpeg[\s\S]*?dotnet test ScreenRecorder\.sln/);
  assert.match(yaml, /verify-windows:[\s\S]*?install-windows-ffmpeg\.ps1[\s\S]*?GITHUB_PATH[\s\S]*?dotnet test ScreenRecorder\.sln/);
  assert.match(yaml, /verify-macos:[\s\S]*?runs-on: macos-15[\s\S]*?npm test --prefix website/);
  assert.match(yaml, /verify-macos:[\s\S]*?uses: \.\/\.github\/actions\/macos-test-media[\s\S]*?dotnet test ScreenRecorder\.sln/);
  assert.match(yaml, /verify-macos:[\s\S]*?tests\/native\/OpenCamSystemAudioTests\.sh/);
  assert.ok(yaml.includes('scripts/check-nuget-vulnerabilities.mjs'));
  assert.match(yaml, /build-obs:[\s\S]*?needs: \[verify-portable, verify-windows, verify-macos\]/);
  assert.match(yaml, /uses: \.\/.github\/workflows\/verify-obs-core.yml/);
  assert.doesNotMatch(windowsInstaller, /BtbN\/FFmpeg-Builds\/releases\/download\/latest\//);
  assert.ok(windowsInstaller.includes(pinnedUrl));
  assert.ok(windowsInstaller.includes(sha256));
  assert.match(windowsInstaller,/\$ProgressPreference\s*=\s*"SilentlyContinue"/);

  const hashCheck = windowsInstaller.indexOf('Get-FileHash -Algorithm SHA256');
  const extraction = windowsInstaller.indexOf('Expand-Archive');
  assert.ok(hashCheck >= 0 && extraction > hashCheck, 'checksum must be verified before extraction');
  assert.match(windowsInstaller, /Test-Path[^\n]*ffmpeg-n8\.1\.3-9-g29e619e767-win64-gpl-8\.1\\bin\\ffmpeg\.exe/);
  assert.match(windowsInstaller, /Test-Path[^\n]*ffmpeg-n8\.1\.3-9-g29e619e767-win64-gpl-8\.1\\bin\\ffprobe\.exe/);
});
