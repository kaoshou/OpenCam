// SPDX-License-Identifier: AGPL-3.0-or-later
import test from 'node:test';
import assert from 'node:assert/strict';
import { copyFileSync, mkdtempSync, mkdirSync, readFileSync, writeFileSync, rmSync, linkSync } from 'node:fs';
import { join } from 'node:path';
import { tmpdir } from 'node:os';
import { execFileSync } from 'node:child_process';

test('Linux diagnostics only retain event headers and omit linked files', { skip: process.platform !== 'linux' }, () => {
  const dir = mkdtempSync(join(tmpdir(), 'oc-diag-'));
  try {
    const logs = join(dir, 'ScreenRecorder/Logs');
    mkdirSync(logs, { recursive: true });
    copyFileSync('scripts/linux/Collect-Diagnostics.sh', join(dir, 'collect.sh'));
    writeFileSync(join(dir, 'LINUX-TEST-INFO.json'), '{}');
    writeFileSync(join(dir, 'ffmpeg'), '#!/bin/sh\necho "ffmpeg version 8.1.4"\n', {mode: 0o755});
    const log = day => join(logs, 'app-' + execFileSync('date', ['-d',day,'+%Y%m%d']).toString().trim() + '.log');
    const line = '2026-12-01 12:30:20.001 +08:00 [WRN] /home/PRIVATE\n';
    writeFileSync(log('today'), line);
    writeFileSync(join(dir, 'private'), line.replace('WRN','ERR'));
    linkSync(join(dir, 'private'), log('yesterday'));
    const result = execFileSync('bash', [join(dir, 'collect.sh')], {encoding:'utf8', env:{
      ...process.env, XDG_DATA_HOME: dir, TMPDIR: dir, XDG_SESSION_TYPE:'PRIVATE', XDG_CURRENT_DESKTOP:'PRIVATE'
    }});
    const data = execFileSync('tar', ['-xOzf',result.match(/Diagnostics: (.*\.tar\.gz)/)[1]], {encoding:'utf8'});
    assert.match(data, /\[WRN\]/);
    assert.doesNotMatch(data, /PRIVATE|\[ERR\]/);
    assert.equal(readFileSync(log('today'), 'utf8'), line);
  } finally { rmSync(dir, {recursive:true,force:true}); }
});
