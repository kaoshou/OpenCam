// SPDX-License-Identifier: AGPL-3.0-or-later
import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync, readdirSync } from 'node:fs';

const read = file => readFileSync(file, 'utf8');
test('all external workflows and composite actions use full commits', () => {
  for (const file of readdirSync('.github', {recursive:true}).filter(f => /\.ya?ml$/.test(f))) {
    for (const [, ref] of read('.github/' + file).matchAll(/^\s*(?:-\s*)?uses:\s*([^\s#]+)/gm)) {
      if (!ref.startsWith('./')) assert.match(ref, /^[\w./-]+@[a-f0-9]{40}$/, file + ' ' + ref);
    }
  }
});
test('dependency audit runs weekly, with read-only access and both npm locks', () => {
  const job = read('.github/workflows/dependency-audit.yml');
  for (const token of ['schedule:', 'cron:', 'contents: read', 'check-nuget-vulnerabilities.mjs', 'website', 'tests/browser', 'npm audit', 'check-media-updates.mjs'])
    assert.ok(job.includes(token), token);
  assert.doesNotMatch(job, /: write|continue-on-error: true/);
});
test('published assets cannot be replaced by the upload job', () => {
  const release = read('.github/workflows/build-and-release.yml');
  assert.match(release, /--json isDraft[\s\S]*?gh release edit/);
});

import { mediaVersions, latestPatch } from '../../scripts/check-media-updates.mjs';
test('media checks ignore other branches, compare patch numbers numerically and fail on missing data', () => {
  const index = ['8.1.9','8.1.10','8.2.2','8.1.11-rc1'].map(v => 'href="ffmpeg-' + v + '.tar.xz"').join(' ');
  assert.equal(latestPatch('8.1.9', index), '8.1.10');
  assert.throws(() => latestPatch('7.1.6', index));
  assert.throws(() => latestPatch('8.1.9', ''));
  const { linux } = mediaVersions();
  const inputs = read('scripts/linux/obs-source-inputs.mjs');
  const revision = inputs.match(/const revision = '([a-f0-9]{40})'/)[1];
  for (const name of ['linux-app-test', 'linux-core-feasibility']) {
    const workflow = read('.github/workflows/' + name + '.yml');
    assert.ok(workflow.includes('ref: ' + revision));
    assert.ok(workflow.includes('origin tag n' + linux));
  }
  assert.match(read('.github/workflows/linux-app-test.yml'), /key: .*hashFiles\(.*obs-source-inputs\.mjs/);
  assert.ok(read('scripts/linux/package-verified-app.sh').includes(revision));
});

test('GNOME acceptance restores the exact same FFmpeg cache as Linux packaging', () => {
  const key = name => read('.github/workflows/' + name + '.yml')
    .match(/key: opencam-ubuntu24-x64-media-.*$/m)?.[0];
  assert.ok(key('linux-app-test'));
  assert.equal(key('linux-gnome-portal'), key('linux-app-test'));
});
