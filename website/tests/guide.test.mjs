// SPDX-License-Identifier: AGPL-3.0-or-later
import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, readFile, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { renderGuide, rewriteGuideHref } from '../src/guide.mjs';
import { buildSite } from '../build.mjs';
import { downloadVersion, productVersion } from '../src/content.mjs';

const repositoryRoot = resolve(import.meta.dirname, '../..');

test('guide screenshot links resolve to the same published assets as home', () => {
  for (const kind of ['main', 'settings', 'editor', 'subtitles', 'audio', 'live_audio']) {
    for (const language of ['zhtw', 'enus']) {
      assert.equal(rewriteGuideHref(`images/preview_${kind}_${language}.png`, 'zh-TW'),
        `/OpenCam/assets/preview_${kind}_${language}.png`);
    }
  }
  assert.throws(() => rewriteGuideHref('images/../../private.png', 'zh-TW'), /Unresolved/);
  for (const [locale, width, height] of [['zhtw', 439, 335], ['enus', 486, 331]]) {
    const shot = renderGuide(`![Audio](images/preview_live_audio_${locale}.png)`, 'en-US').html;
    assert.ok(shot.includes(`width="${width}" height="${height}"`));
  }
  const { html } = renderGuide('![Editor](images/preview_editor_enus.png)', 'en-US');
  assert.match(html, /src="\/OpenCam\/assets\/preview_editor_enus.png"/);
  const subtitles = renderGuide('[![Subtitles](images/preview_subtitles_zhtw.png)](images/preview_subtitles_zhtw.png)', 'zh-TW').html;
  assert.match(subtitles, /src="\/OpenCam\/assets\/preview_subtitles_zhtw.png"/);
  assert.match(subtitles, /href="\/OpenCam\/assets\/preview_subtitles_zhtw.png"/);
  assert.throws(() => renderGuide('![Unexpected](private.png)', 'en-US'), /Unexpected/);
});

test('project documentation reports only current, evidence-backed behavior', async () => {
  // Public documentation describes the verified release, even while the
  // application VERSION has advanced for unreleased development builds.
  const version = downloadVersion;
  const files = [
    'ARCHITECTURE.md',
    'ROADMAP.md',
    'TESTING.md',
    'RELIABILITY.md',
    'ACCEPTANCE_REPORT.md',
    'MANUAL_TEST_CHECKLIST.md',
    'README.md',
    'docs/USER_GUIDE.zh-TW.md',
    'docs/USER_GUIDE.en-US.md',
  ];
  const entries = await Promise.all(files.map(async file => [file, await readFile(join(repositoryRoot, file), 'utf8')]));
  const documents = Object.fromEntries(entries);
  const allDocumentation = entries.map(([, content]) => content).join('\n');

  assert.match(documents['ARCHITECTURE.md'], /UI.*(?:意外|異常).*(?:安全停止|safe stop)/is);
  assert.doesNotMatch(documents['ARCHITECTURE.md'], /Recorder continues recording after the UI disappears|UI 意外消失[^\n]*持續錄製/i);
  assert.match(documents['ARCHITECTURE.md'], /畫面擷取[^\n]*AVFoundation[^\n]*FFmpeg/i);
  assert.match(documents['MANUAL_TEST_CHECKLIST.md'], /實體硬體.*人工驗證|人工驗證.*實體硬體/s);
  assert.match(documents['MANUAL_TEST_CHECKLIST.md'], /OpenCam 版本[\s\S]*Commit[\s\S]*OS[^\n]*Build[\s\S]*PASS[\s\S]*FAIL[\s\S]*BLOCKED[\s\S]*(?:產出物|Artifact)[\s\S]*Log/i);
  assert.match(documents['README.md'], new RegExp(`v${version.replaceAll('.', '\\.')} 更新重點`));
  assert.match(documents['README.md'], new RegExp(`What's new in v${version.replaceAll('.', '\\.')}`, 'i'));
  // Release-preparation guides describe this source build; download links still
  // follow the separately verified published manifest (covered by home tests).
  const guideVersion=productVersion.replaceAll('.', '\\.');
  assert.match(documents['docs/USER_GUIDE.zh-TW.md'], new RegExp(`本說明適用於 OpenCam v${guideVersion}`));
  assert.match(documents['docs/USER_GUIDE.en-US.md'], new RegExp(`guide covers OpenCam v${guideVersion}`, 'i'));
  assert.match(documents['ACCEPTANCE_REPORT.md'], /tests\/native\/OpenCamSystemAudioTests\.sh/);
  assert.match(documents['ACCEPTANCE_REPORT.md'], /scripts\/build-macos-icon\.sh/);
  assert.doesNotMatch(documents['ACCEPTANCE_REPORT.md'], /scripts\/test-macos-(?:native-audio-helper|icon-build)\.sh|--locked-mode/);

  for (const stale of ['45 項全數 PASS', '0 warnings', '0 警告']) {
    assert.ok(!allDocumentation.includes(stale), `stale claim remains: ${stale}`);
  }
});

test('canonical links and duplicate headings resolve safely', () => {
  const markdown = '## Recording\n## Recording\n[README](../README.md) [License](../LICENSE) [中文](USER_GUIDE.zh-TW.md) [External](https://example.com)\n\n```html\n<script>bad</script>\n```';
  const { html, toc } = renderGuide(markdown, 'en-US');
  assert.match(html, /id="recording"/);
  assert.match(html, /id="recording-2"/);
  assert.match(html, /https:\/\/github\.com\/kaoshou\/OpenCam#readme/);
  assert.match(html, /https:\/\/github\.com\/kaoshou\/OpenCam\/blob\/master\/LICENSE/);
  assert.match(html, /href="\/OpenCam\/zh-TW\/guide\/"/);
  assert.match(html, /href="https:\/\/example\.com"/);
  assert.match(html, /&lt;script&gt;bad&lt;\/script&gt;/);
  assert.equal(toc.length, 2);
  assert.throws(() => renderGuide('[bad](missing.md)', 'en-US'), /Unresolved guide link/);
});

test('full guides retain modes, settings, locations, and recovery', async () => {
  const out = await mkdtemp(join(tmpdir(), 'opencam-guides-'));
  try {
    await buildSite({ repositoryRoot, outputRoot: out });
    for (const [lang, headings] of [['zh-TW', ['錄影模式', '偏好設定', '修復救援']], ['en-US', ['Recording Modes', 'Preferences', 'Crash Recovery']]]) {
      const html = await readFile(join(out, lang, 'guide', 'index.html'), 'utf8');
      for (const heading of headings) assert.ok(html.includes(heading), `${lang}: ${heading}`);
      assert.match(html, /class="guide-toc"/);
      assert.doesNotMatch(html, /實機驗收|驗收仍待完成|不表示全部驗收通過|acceptance.*pending|physical-device validation remains required|require manual validation/i);
      assert.doesNotMatch(html, /href="[^"]*USER_GUIDE\..*\.md"/);
    }
  } finally { await rm(out, { recursive: true, force: true }); }
});
