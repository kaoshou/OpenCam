// SPDX-License-Identifier: AGPL-3.0-or-later
// Real browser integration checks and synthetic-only screenshots; never captures the desktop.
import assert from 'node:assert/strict';
import {createRequire} from 'node:module';
import {readFile,writeFile,mkdir,mkdtemp,stat} from 'node:fs/promises';
import {execFileSync} from 'node:child_process';
import {createServer} from 'node:http';
import {resolve,join,extname,sep} from 'node:path';
import {tmpdir} from 'node:os';
import {pathToFileURL} from 'node:url';
import {buildSite} from '../../website/build.mjs';
const require=createRequire(process.env.OPENCAM_BROWSER_PACKAGE||import.meta.url);
const {chromium}=require('playwright');
const axePath=require.resolve('axe-core/axe.min.js');
const repo=resolve(import.meta.dirname,'../..');
const out=process.env.OPENCAM_A11Y_OUTPUT||await mkdtemp(join(tmpdir(),'opencam-reading-'));
await mkdir(out,{recursive:true});await mkdir(join(out,'player'),{recursive:true});await mkdir(join(out,'screens'),{recursive:true});
await buildSite({repositoryRoot:repo,outputRoot:join(out,'OpenCam')});
const lesson={format:'opencam.web-player',schemaVersion:1,title:'讓每一位學習者，都能自在閱讀',
 chapters:[{title:'從聲音到理解',start:0,end:4},{title:'選擇適合自己的閱讀方式',start:4,end:8},{title:'帶走完整的學習內容',start:8,end:12}],
 subtitles:{defaultTrackId:'tw',tracks:[
 {id:'tw',language:'zh-TW',label:'繁體中文',cues:[
 {start:0,end:4,text:'每個人，都有適合自己的學習節奏。'},
 {start:4,end:8,text:'調整字級、行距與背景，讓閱讀更輕鬆。'},
 {start:8,end:12,text:'下載完整逐字稿，離線閱讀也很方便。'}]},
 {id:'en',language:'en',label:'English',cues:[{start:0,end:4,text:'Everyone learns at their own pace.'},{start:4,end:8,text:'Choose text, spacing and contrast that work for you.'},{start:8,end:12,text:'Take the full transcript with you.'}]}]}};
const template=await readFile(join(repo,'src/ScreenRecorder.Recorder/WebPlayer/player.html'),'utf8');
const safeData=data=>'window.OpenCamPlayerData = '+JSON.stringify(data).replaceAll('<','\\u003c')+';';
await writeFile(join(out,'player/index.html'),template.replaceAll('%%TITLE%%',lesson.title));
await writeFile(join(out,'player/opencam-player.js'),safeData(lesson));
const ffmpeg=process.env.FFMPEG_PATH||'ffmpeg';
const browser=await chromium.launch({headless:true,channel:process.env.OPENCAM_BROWSER_CHANNEL});
const poster=await browser.newPage({viewport:{width:1280,height:720}});
await poster.setContent('<body style="margin:0;padding:64px 70px;box-sizing:border-box;width:1280px;height:720px;background:#14253f;color:white;font-family:system-ui"><article style="height:100%;box-sizing:border-box;padding:46px 38px;background:#1e3554;border-radius:16px"><div style="color:#93c5fd;letter-spacing:3px;border-left:4px solid #7dd3fc;padding-left:20px">OPENCAM / LEARNING FOR EVERYONE</div><h1 style="margin:90px 0 30px;font-size:60px;letter-spacing:-2px">Read at your own pace.</h1><p style="font-size:30px;color:#cbd5e1">Listen. Read. Explore.</p><hr style="margin:62px 0 30px;border:0;background:#60a5fa;width:400px;height:3px"><p style="color:#93c5fd">01 / A more comfortable learning experience · Synthetic demo</p></article>');
await poster.screenshot({path:join(out,'poster.png')});await poster.close();
execFileSync(ffmpeg,['-hide_banner','-loglevel','error','-y','-loop','1','-i',join(out,'poster.png'),'-t','12','-r','10',
 '-an','-c:v','libx264','-preset','ultrafast','-pix_fmt','yuv420p','-movflags','+faststart',join(out,'player/media.mp4')]);
const baseline=execFileSync('git',['show','018aee5:src/ScreenRecorder.Recorder/WebPlayer/player.html'],{cwd:repo,encoding:'utf8'});
await writeFile(join(out,'player/before.html'),baseline.replaceAll('%%TITLE%%',lesson.title));
const server=createServer(async(req,res)=>{
 try{const url=new URL(req.url,'http://localhost');let path=resolve(out,'.'+decodeURIComponent(url.pathname));
 if(!path.startsWith(out+sep))throw Error('outside');if((await stat(path)).isDirectory())path=join(path,'index.html');
 res.setHeader('Content-Type',({'.html':'text/html; charset=utf-8','.js':'text/javascript; charset=utf-8','.css':'text/css','.mp4':'video/mp4','.png':'image/png','.txt':'text/plain; charset=utf-8'})[extname(path)]||'application/octet-stream');
 const body=await readFile(path);
 // Serve actual media byte ranges: ignoring Range makes Chromium seek back to 0.
 if(extname(path)==='.mp4'){
  res.setHeader('Accept-Ranges','bytes');const range=/^bytes=(\d+)-(\d*)$/.exec(req.headers.range||'');
  if(range){const start=Number(range[1]),end=range[2]?Math.min(Number(range[2]),body.length-1):body.length-1;
   if(start>end||start>=body.length){res.writeHead(416,{'Content-Range':'bytes */'+body.length});res.end();return;}
   res.writeHead(206,{'Content-Range':`bytes ${start}-${end}/${body.length}`,'Content-Length':end-start+1});res.end(body.subarray(start,end+1));return;
  }
 }
 res.setHeader('Content-Length',body.length);res.end(body);}catch{res.writeHead(404);res.end();}
});
await new Promise(r=>server.listen(0,'127.0.0.1',r));const base='http://127.0.0.1:'+server.address().port;
const checks=[];
async function check(name,fn){try{await fn();checks.push({name,result:'PASS'});console.log('PASS '+name);}catch(e){checks.push({name,result:'FAIL',error:e.stack});console.error('FAIL '+name+'\n'+e.stack);}finally{await page.unroute('**/opencam-player.js');}}
const context=await browser.newContext({viewport:{width:1440,height:1000},acceptDownloads:true});
const page=await context.newPage();const errors=[];page.on('pageerror',e=>errors.push(e.message));
async function goto(path){await page.goto(base+path);await page.waitForTimeout(150);}
async function axe(){await page.addScriptTag({path:axePath});return page.evaluate(async()=>{const r=await axe.run(document,{runOnly:{type:'tag',values:['wcag2a','wcag2aa','wcag21a','wcag21aa','wcag22aa']}});return r.violations.map(v=>({id:v.id,impact:v.impact,nodes:v.nodes.map(n=>n.target)}));});}
async function noOverflow(){assert.equal(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth+1),true);}
try{
 await check('four interface languages preserve playback and content and translate all controls',async()=>{
  await goto('/player/');await page.waitForFunction(()=>document.querySelector('#video').readyState>=1);
  await page.locator('#transcript-tab').click();await page.locator('#transcript-search').fill('學習');
  await page.waitForTimeout(150);
  await page.evaluate(()=>{const video=document.querySelector('#video');video.currentTime=2;});
  for(const [language,chapterLabel,playLabel] of [['zh-TW','章節','播放'],['zh-CN','章节','播放'],['en','Chapters','Play'],['ja','チャプター','再生']]){
   await page.locator('#ui-language').selectOption(language);
   assert.equal(await page.locator('html').getAttribute('lang'),language);
   assert.equal(await page.locator('#chapter-tab').innerText(),chapterLabel);
   assert.equal(await page.locator('#play').getAttribute('aria-label'),playLabel);
   assert.equal(await page.locator('footer a:visible').count(),language==='en'?1:2);
   assert((await page.locator('footer').innerText()).includes('Created with OpenCam'));
   if(language==='zh-TW')assert.equal((await page.locator('footer').innerText()).trim(),'以 OpenCam 製作 ‧ Created with OpenCam');
   for(const link of await page.locator('footer a').all())assert.equal(await link.getAttribute('href'),'https://github.com/kaoshou/OpenCam');
   assert.equal(await page.locator('#transcript-search').inputValue(),'學習');
   assert.equal(await page.locator('#transcript-language').inputValue(),'tw');
   assert.equal(await page.locator('#caption-language').inputValue(),'tw');
   assert.equal(await page.locator('#video').evaluate(v=>v.currentTime),2);
   const untranslated=await page.locator('[data-i18n]').evaluateAll(nodes=>nodes.filter(n=>n.textContent===n.dataset.i18n).map(n=>n.dataset.i18n));
   assert.deepEqual(untranslated,[]);
   await page.locator('.keyboard-help summary').evaluate(el=>el.parentElement.open=true);
   for(const width of [1280,768,390]){
    await page.setViewportSize({width,height:1000});await noOverflow();
    await page.evaluate(()=>{document.activeElement.blur();scrollTo(0,0)});
    await page.screenshot({path:join(out,'screens/player-language-'+language+'-'+width+'.png'),fullPage:true});
   }
   assert.deepEqual(await axe(),[]);
  }
  await page.reload();assert.equal(await page.locator('#ui-language').inputValue(),'ja');
  await page.locator('#transcript-tab').click();await page.locator('#reading-button').click();
  const downloadPromise=page.waitForEvent('download');await page.locator('#download-html').click();
  const download=await downloadPromise;const contents=await readFile(await download.path(),'utf8');
  assert(contents.includes('lang="zh-TW"'));assert(contents.includes('lang="ja"'));
  assert(contents.includes('每個人，都有適合自己的學習節奏。'));
  await page.evaluate(()=>localStorage.removeItem('opencam.uiLanguage'));
  await page.setViewportSize({width:1440,height:1000});
 });
 await check('restricted languages override remembered choices and hide a single-language menu',async()=>{
  const data=structuredClone(lesson);data.uiLanguages={enabledLanguages:['ja'],defaultLanguage:'auto'};
  await page.route('**/opencam-player.js',r=>r.fulfill({body:safeData(data),contentType:'text/javascript'}));
  await goto('/player/');assert.equal(await page.locator('#ui-language-control').isVisible(),false);
  assert.equal(await page.locator('html').getAttribute('lang'),'ja');
  assert.equal(await page.locator('#ui-language option').count(),1);
 });
 await check('browser Chinese variants and denied storage resolve without network translations',async()=>{
  for(const [locale,want] of [['zh-CN','zh-CN'],['zh-SG','zh-CN'],['zh-Hans','zh-CN'],['zh-Hant','zh-TW'],['zh-HK','zh-TW'],['ja-JP','ja'],['fr-FR','en']]){
   const c=await browser.newContext({locale});const p=await c.newPage();
   try{
    await p.addInitScript(()=>{Object.defineProperty(window,'localStorage',{get(){throw new Error('denied')}});Intl.DisplayNames=undefined;});
    await p.goto(base+'/player/');await p.waitForFunction(()=>document.querySelector('#stage').classList.contains('enhanced'));
    assert.equal(await p.locator('html').getAttribute('lang'),want);
    await p.locator('#ui-language').selectOption('ja');assert.equal(await p.locator('#play').getAttribute('aria-label'),'再生');
   }finally{await c.close();}
  }
 });
 await check('keyboard destinations restore panels and preserve native control keys',async()=>{
  await goto('/player/');
  assert.equal(await page.locator('#skip-player').count(),1,'a keyboard entrance to the video is available');
  assert.equal(await page.locator('#skip-chapters').count(),1,'a keyboard entrance to chapters is available');
  for(const [link,target] of [['skip-player','stage'],['skip-chapters','chapter-tab'],['skip-transcript','transcript-tab']]){
   await page.locator('#wide').click();await page.locator('#'+link).focus();await page.keyboard.press('Enter');
   assert.equal(await page.evaluate(()=>document.activeElement.id),target);
   if(target!=='stage')assert.equal(await page.locator('#sidebar').isVisible(),true);
   if(await page.locator('#wide').getAttribute('aria-pressed')==='true')await page.locator('#wide').click();
  }
  await page.locator('#stage').focus();await page.keyboard.press('Control+f');
  assert.equal(await page.locator('#fullscreen').getAttribute('aria-pressed'),'false','browser modifiers must not trigger player shortcuts');
  await page.waitForFunction(()=>document.querySelector('#video').readyState>=1);
  await page.locator('#stage').press('ArrowRight');await page.waitForFunction(()=>document.querySelector('#video').currentTime===5);
  await page.locator('#volume').focus();await page.keyboard.press('ArrowLeft');
  assert.equal(await page.locator('#video').evaluate(v=>v.currentTime),5,'volume keys do not seek');
  await page.locator('#transcript-search').fill('f');await page.locator('#transcript-search').press('Space');
  assert.equal(await page.locator('#transcript-search').inputValue(),'f ');
  assert.equal(await page.locator('#video').evaluate(v=>v.paused),true);
  await page.locator('.keyboard-help summary').click();
  assert.equal(await page.locator('.keyboard-help a').count(),0,'help describes accesskeys without repeating links');
  assert.equal(await page.locator('#skip-player').getAttribute('accesskey'),'c');
  assert.equal(await page.locator('#skip-chapters').getAttribute('accesskey'),'l');
  assert.equal(await page.locator('#skip-transcript').getAttribute('accesskey'),'t');
  const data=structuredClone(lesson);data.subtitles.tracks=[];
  await page.route('**/opencam-player.js',r=>r.fulfill({body:safeData(data),contentType:'text/javascript'}));
  await goto('/player/');
  assert.equal(await page.locator('#transcript-tab').isVisible(),false);
  assert.equal(await page.locator('#skip-transcript').isVisible(),false);
  assert.equal(await page.locator('#transcript-key-help').isVisible(),false);
  await page.locator('#chapter-tab').focus();await page.keyboard.press('End');
  assert.equal(await page.evaluate(()=>document.activeElement.id),'chapter-tab');
  assert.equal(await page.locator('#transcript-panel').isVisible(),false);
  assert.deepEqual(await axe(),[]);
 });
 if(process.platform==='darwin'){
  // CDP key events do not reproduce macOS native accesskey dispatch. Do not fake a pass:
  // verify these separately with native desktop input (recorded in the verification report).
  checks.push({name:'native accesskey activation via browser automation',result:'SKIP',reason:'macOS requires native desktop input; manual verification is separate'});
 }else await check('native accesskey activation via browser automation',async()=>{
  await goto('/player/');await page.locator('#transcript-tab').click();
  for(const [key,target] of [['c','stage'],['l','chapter-tab'],['t','transcript-tab']]){
   await page.locator('#play').focus();await page.keyboard.press('Alt+'+key);
   if((await page.evaluate(()=>document.activeElement.id)).startsWith('skip-'))await page.keyboard.press('Enter');
   assert.equal(await page.evaluate(()=>document.activeElement.id),target);
  }
 });
 await check('accesskey platform instructions fill available width and reflow',async()=>{
  for(const width of [1440,768,390,320]){
   await page.setViewportSize({width,height:1000});await goto('/player/');
   await page.locator('#ui-language').selectOption('zh-TW');
   await page.locator('.keyboard-help summary').click();
   const cards=page.locator('.access-platform');assert.equal(await cards.count(),3);
   const boxes=await cards.evaluateAll(els=>els.map(e=>e.getBoundingClientRect().toJSON()));
   if(width===1440){assert.equal(boxes[0].y,boxes[2].y);assert(boxes[2].right>width*.8);}
   if(width<=390)assert(boxes[1].y>=boxes[0].bottom);
   await noOverflow();assert.deepEqual(await axe(),[]);
   await page.screenshot({path:join(out,'screens/accesskey-platforms-'+width+'.png'),fullPage:true});
  }
  await page.setViewportSize({width:1440,height:1000});
 });
 await check('compact reading disclosure and grouped keyboard help reflow',async()=>{
  for(const width of [1440,768,390,320]){
   await page.setViewportSize({width,height:900});await goto('/player/');await page.locator('#transcript-tab').click();
   const metrics=await page.locator('#reading-button').evaluate(b=>({height:b.getBoundingClientRect().height,background:getComputedStyle(b).backgroundColor}));
   assert(metrics.height>=24&&metrics.height<=32,'reading text button remains compact with a usable target');
   assert.equal(metrics.background,'rgba(0, 0, 0, 0)');
   assert(await page.locator('#transcript-search').evaluate(el=>{const r=el.getBoundingClientRect(),parent=el.closest('.transcript-tools').getBoundingClientRect();return r.top>=parent.top&&r.bottom<=parent.bottom+1;}),'language and search are visible without scrolling the compact toolbar');
   await page.locator('.keyboard-help summary').click();
   assert(await page.locator('.keyboard-help h3').count()>=3,'help is grouped by focus context');
   await noOverflow();await page.evaluate(()=>scrollTo(0,0));await page.screenshot({path:join(out,'screens/keyboard-reading-'+width+'.png'),fullPage:true});
  }
  await page.setViewportSize({width:1440,height:1000});
 });
 await check('reading overlay is dismissible and usable on phones tablets and desktop',async()=>{
  for(const [width,height] of [[1440,1000],[768,1024],[1024,768],[390,844],[844,390],[320,568],[320,225]]){
   await page.setViewportSize({width,height});await goto('/player/');await page.locator('#transcript-tab').click();
   await page.locator('#ui-language').selectOption('zh-TW');
   const button=page.getByRole('button',{name:'閱讀設定',exact:true}),dialog=page.getByRole('dialog',{name:'閱讀設定',exact:true});
   assert(await page.locator('#reading-menu').isHidden());
   const before=await page.locator('#transcript-list').boundingBox();
   await button.click();await dialog.waitFor({state:'visible'});
   assert.equal(await button.getAttribute('aria-expanded'),'true');
   assert.equal(await page.locator('#transcript-list').evaluate(el=>el.getBoundingClientRect().height),before.height);
   assert(await page.locator('#reading-spacing').isVisible());assert(await page.locator('#reading-theme').isVisible());
   const box=await dialog.boundingBox();assert(box.x>=0&&box.y>=0&&box.x+box.width<=width+1&&box.y+box.height<=height+1,JSON.stringify({width,height,box}));
   await page.locator('#download-txt').scrollIntoViewIfNeeded();
   const d=page.waitForEvent('download');await page.locator('#download-txt').click();assert((await d).suggestedFilename().endsWith('.txt'));
   assert(await dialog.isVisible(),'downloading does not dismiss reading settings');
   await page.keyboard.press('Escape');assert(await page.locator('#reading-menu').isHidden());assert(await button.evaluate(el=>el===document.activeElement));
   await button.click();await page.locator('#reading-close').click();assert(await button.evaluate(el=>el===document.activeElement));
   await button.click();await page.mouse.click(2,2);assert(await page.locator('#reading-menu').isHidden());
   await noOverflow();
   if(width===390||width===768||width===1440){await button.click();await page.locator('#reading-close').focus();await page.screenshot({path:join(out,'screens/reading-overlay-'+width+'.png'),fullPage:true});await page.keyboard.press('Escape');}
  }
  await page.setViewportSize({width:1440,height:1000});
 });
 await check('touch phones and tablets can change settings and download in both orientations',async()=>{
  for(const [width,height] of [[390,844],[844,390],[768,1024],[1024,768]]){
   const touch=await browser.newContext({viewport:{width,height},isMobile:true,hasTouch:true,acceptDownloads:true});
   try{
    const p=await touch.newPage();await p.goto(base+'/player/');await p.locator('#transcript-tab').tap();await p.locator('#reading-button').tap();
    await p.locator('#reading-theme').selectOption('warm');assert.equal(await p.locator('#transcript-list').getAttribute('data-theme'),'warm');
    await p.setViewportSize({width:height,height:width});
    await p.waitForFunction(()=>{const r=document.querySelector('#reading-menu').getBoundingClientRect();return r.left>=0&&r.top>=0&&r.right<=innerWidth+1&&r.bottom<=innerHeight+1});
    await p.locator('#download-html').scrollIntoViewIfNeeded();const d=p.waitForEvent('download');await p.locator('#download-html').tap();assert((await d).suggestedFilename().endsWith('.html'));
    await p.locator('#reading-close').tap();assert(await p.locator('#reading-menu').isHidden());
    assert(await p.evaluate(()=>document.documentElement.scrollWidth<=innerWidth+1));
   }finally{await touch.close();}
  }
 });
 await check('reading settings start closed and remain keyboard optional',async()=>{
  await goto('/player/');await page.locator('#transcript-tab').click();
  assert(await page.locator('#reading-menu').isHidden());
  assert(await page.locator('#transcript-language').isVisible());assert(await page.locator('#transcript-search').isVisible());
  for(const id of ['transcript-follow','reading-size','download-html','download-txt'])assert(await page.locator('#'+id).isHidden(),id+' stays hidden until More settings is opened');
  await page.screenshot({path:join(out,'screens/player-minimal-transcript.png')});
  await page.locator('#reading-button').click();
  assert(await page.locator('#transcript-follow').isVisible());
  assert(await page.locator('#download-html').isVisible());assert(await page.locator('#reading-size').isVisible());
  assert(await page.locator('#reading-spacing').isVisible());
  assert(await page.locator('#reading-spacing').isVisible());await page.locator('#reading-theme').selectOption('warm');
  await page.keyboard.press('Escape');assert(await page.locator('#reading-menu').isHidden());
  await page.locator('#reading-button').focus();await page.keyboard.press('Enter');assert(await page.locator('#reading-spacing').isVisible());
  await page.locator('#download-txt').focus();await page.keyboard.press('Tab');assert(await page.locator('#reading-menu').isHidden());
  await page.reload();await page.locator('#transcript-tab').click();assert(await page.locator('#reading-menu').isHidden());await page.locator('#reading-button').click();
  assert.equal(await page.locator('#reading-theme').inputValue(),'warm');
  await page.screenshot({path:join(out,'screens/player-compact-settings.png')});
  await page.locator('#reading-reset').click();
 });
 await check('default player preserves original layout',async()=>{
  await goto('/player/before.html');const before=await page.locator('#player').boundingBox();await page.screenshot({path:join(out,'screens/player-before.png')});
  await goto('/player/');assert.deepEqual(await page.locator('#player').boundingBox(),before);
  await page.screenshot({path:join(out,'screens/player-default.png')});
 });
 await check('player reading, safe full-track downloads, language and storage',async()=>{
  await page.locator('#transcript-tab').click();await page.locator('#reading-button').click();
  await page.locator('#reading-size').fill('150');await page.locator('#reading-spacing').selectOption('1.8');await page.locator('#reading-theme').selectOption('dark');
  assert.equal(await page.locator('#transcript-list').evaluate(el=>getComputedStyle(el).fontSize),'24px');
  await page.screenshot({path:join(out,'screens/player-reading.png')});
  await page.locator('#download-html').scrollIntoViewIfNeeded();await page.screenshot({path:join(out,'screens/player-downloads.png')});
  await page.reload();await page.locator('#transcript-tab').click();assert.equal(await page.locator('#reading-size').inputValue(),'150');
  const data=structuredClone(lesson);data.title='安全 </title><script>bad()</script>';
  data.subtitles.tracks[0].cues=Array.from({length:1005},(_,i)=>({start:i,end:i+1,text:i===0?'講者：<img src=x onerror=bad()>':'完整段落 '+i}));
  await page.route('**/opencam-player.js',route=>route.fulfill({body:safeData(data),contentType:'text/javascript'}));
  await page.reload();await page.locator('#transcript-tab').click();await page.locator('#transcript-search').fill('完整段落 999');await page.waitForTimeout(200);
  assert.equal(await page.locator('.transcript-row').count(),1);await page.locator('#reading-button').click();
  const promise=page.waitForEvent('download');await page.locator('#download-html').click();const download=await promise;
  await download.saveAs(join(out,'reading.html'));const html=await readFile(join(out,'reading.html'),'utf8');
  assert(html.includes('完整段落 1004'));assert(html.includes('&lt;img src=x onerror=bad()&gt;'));assert(!html.includes('<script>'));
  await page.keyboard.press('Escape');await page.locator('#transcript-language').selectOption('en');await page.locator('#reading-button').click();
  const next=page.waitForEvent('download');await page.locator('#download-txt').click();const txtDownload=await next;
  const txt=await readFile(await txtDownload.path(),'utf8');assert(txt.includes('Everyone learns'));assert(!txt.includes('完整段落'));
  await page.unroute('**/opencam-player.js');
 });
 await check('keyboard menus, tabs and focused transcript follow',async()=>{
  await goto('/player/');await page.locator('#caption-button').focus();await page.keyboard.press('Enter');assert(await page.locator('#caption-language').evaluate(el=>el===document.activeElement));
  await page.keyboard.press('Escape');assert(await page.locator('#caption-menu').isHidden());assert(await page.locator('#caption-button').evaluate(el=>el===document.activeElement));
  await page.locator('#chapter-tab').focus();await page.keyboard.press('End');assert(await page.locator('#transcript-tab').evaluate(el=>el===document.activeElement));
  await page.keyboard.press('Home');assert(await page.locator('#chapter-tab').evaluate(el=>el===document.activeElement));
  await page.locator('#transcript-tab').click();await page.locator('.transcript-row').first().focus();
  await page.evaluate(()=>{document.querySelector('#video').currentTime=8;});assert(await page.locator('.transcript-row').first().evaluate(el=>el===document.activeElement));
  await page.locator('#transcript-search').focus();await page.keyboard.type('f');assert.equal(await page.locator('#fullscreen').getAttribute('aria-pressed'),'false');
  await goto('/player/');await page.locator('#wide').click();await page.locator('#skip-transcript').focus();await page.keyboard.press('Enter');
  assert(await page.locator('#transcript-panel').isVisible());assert(await page.locator('#transcript-tab').evaluate(el=>el===document.activeElement));
 });
 await check('caption settings keyboard, contrast and fullscreen',async()=>{
  await goto('/player/');await page.locator('#caption-button').click();await page.locator('#caption-size').fill('200');await page.locator('#caption-opacity').fill('1');
  assert.deepEqual(await axe(),[]);await page.screenshot({path:join(out,'screens/caption-settings.png')});
  await page.locator('#caption-close').click();await page.locator('#fullscreen').click();await page.locator('#caption-button').click();
  assert(await page.locator('#caption-menu').isVisible());await page.keyboard.press('Escape');assert(await page.locator('#caption-menu').isHidden());
  await page.locator('#fullscreen').click();
 });
 await check('player storage denial and absent captions remain usable',async()=>{
  const denied=await browser.newContext();await denied.addInitScript(()=>{Object.defineProperty(window,'localStorage',{get(){throw Error('blocked')}})});
  const p=await denied.newPage();await p.goto(base+'/player/');await p.locator('#transcript-tab').click();await p.locator('#reading-button').click();await p.locator('#reading-size').fill('200');
  assert.equal(await p.locator('#reading-size').inputValue(),'200');
  await p.route('**/opencam-player.js',r=>r.fulfill({body:safeData({...lesson,subtitles:null})}));await p.reload();
  assert(await p.locator('#transcript-tab').isHidden());assert(await p.locator('#skip-transcript').isHidden());
  assert(await p.locator('#download-html').isDisabled());await p.locator('#play').click();await p.waitForFunction(()=>!document.querySelector('#video').paused);await denied.close();
 });
 await check('player axe and narrow reading layout',async()=>{
  await goto('/player/');await page.locator('#transcript-tab').click();await page.locator('#reading-button').click();
  assert.deepEqual(await axe(),[]);
  const long=structuredClone(lesson);long.subtitles.tracks[0].cues=Array.from({length:1005},(_,i)=>({start:i,end:i+1,text:'教材閱讀 '+i}));
  await page.route('**/opencam-player.js',r=>r.fulfill({body:safeData(long),contentType:'text/javascript'}));await page.reload();
  await page.locator('#transcript-tab').click();await page.locator('#reading-button').click();
  for(const [width,height] of [[720,900],[360,900],[320,900],[320,225]]){
   await page.setViewportSize({width,height});await page.locator('#reading-size').fill('200');await noOverflow();
   // Viewport resize and ResizeObserver delivery are asynchronous. Wait for
   // the actual required geometry, not an arbitrary delay or relaxed bounds.
   await page.waitForFunction(()=>{const more=document.querySelector('#transcript-more').getBoundingClientRect(),panel=document.querySelector('#transcript-panel').getBoundingClientRect();return more.height>=32&&more.top>=panel.top&&more.bottom<=panel.bottom+1;},{},{timeout:2000});
   assert((await page.locator('#transcript-list').boundingBox()).height>=80);
   const {more,panel}=await page.evaluate(()=>({more:document.querySelector('#transcript-more').getBoundingClientRect().toJSON(),panel:document.querySelector('#transcript-panel').getBoundingClientRect().toJSON()}));
   assert(more.height>=32&&more.y>=panel.y&&more.y+more.height<=panel.y+panel.height+1,'Load more is fully visible with expanded reading controls: '+JSON.stringify({width,height,more,panel,tools:await page.locator('.transcript-tools').boundingBox()}));
  }
  await page.setViewportSize({width:320,height:900});await page.keyboard.press('Escape');await page.locator('#transcript-more').click();assert.equal(await page.locator('.transcript-row').count(),200);
  await page.unroute('**/opencam-player.js');
  await page.screenshot({path:join(out,'screens/player-mobile.png'),fullPage:true});
  await page.emulateMedia({forcedColors:'active',reducedMotion:'reduce'});await noOverflow();await page.emulateMedia({forcedColors:'none'});
 });
 await check('transcript owns at least half the sidebar in every settings state',async()=>{
  const long=structuredClone(lesson);long.subtitles.tracks[0].cues=Array.from({length:1005},(_,i)=>({start:i,end:i+1,text:'閱讀內容 '+i}));
  await page.route('**/opencam-player.js',r=>r.fulfill({body:safeData(long),contentType:'text/javascript'}));
  await goto('/player/');await page.locator('#transcript-tab').click();
  for(const [width,height] of [[1440,1000],[720,900],[320,900],[320,225]]){
   await page.setViewportSize({width,height});
   for(const state of ['closed','open']){
    await page.keyboard.press('Escape');if(state==='open')await page.locator('#reading-button').click();
    await page.waitForFunction(()=>{
     const list=document.querySelector('#transcript-list').getBoundingClientRect(),side=document.querySelector('#sidebar').getBoundingClientRect(),more=document.querySelector('#transcript-more').getBoundingClientRect(),panel=document.querySelector('#transcript-panel').getBoundingClientRect();
     return list.height>=side.height/2&&more.height>=32&&more.top>=panel.top&&more.bottom<=panel.bottom+1;
    },{},{timeout:2000});await noOverflow();
   }
  }
  await page.setViewportSize({width:1440,height:1000});await page.locator('#reading-button').click();
  await page.screenshot({path:join(out,'screens/player-half-height.png')});
 });
 await check('reading document is offline, safe and printable',async()=>{
  await page.setViewportSize({width:1100,height:900});await goto('/reading.html');assert.equal(await page.locator('script').count(),0);assert.equal(await page.locator('img').count(),0);
  assert.equal(await page.locator('p').count(),1007);assert.deepEqual(await axe(),[]);await page.setViewportSize({width:320,height:900});await noOverflow();
  // Save a readable normal lesson, not the security stress fixture, for the visual handoff.
  await page.setViewportSize({width:1440,height:1000});await goto('/player/');await page.locator('#transcript-tab').click();await page.locator('#reading-button').click();
  const d=page.waitForEvent('download');await page.locator('#download-html').click();await (await d).saveAs(join(out,'reading-preview.html'));
  await goto('/reading-preview.html');await page.screenshot({path:join(out,'screens/reading-document.png'),fullPage:true});await page.emulateMedia({media:'print'});await noOverflow();await page.emulateMedia({media:'screen'});
 });
 await check('exported player and downloaded reading document work from local files',async()=>{
  await page.goto(pathToFileURL(join(out,'player/index.html')).href);await page.locator('#transcript-tab').click();
  assert.equal(await page.locator('.transcript-row').count(),3);await page.locator('#reading-button').click();
  const ready=page.waitForEvent('download');await page.locator('#download-html').click();assert((await ready).suggestedFilename().endsWith('.html'));
  await page.goto(pathToFileURL(join(out,'reading-preview.html')).href);assert.equal(await page.locator('h2').count(),3);
 });
 await check('dual subtitles remain readable, keyboard accessible and independent of the transcript',async()=>{
  await page.setViewportSize({width:1440,height:1000});await goto('/player/');
  await page.evaluate(()=>localStorage.clear());await goto('/player/');
  const cc=page.locator('#caption-button'),primary=page.locator('#caption-language'),secondary=page.locator('#secondary-language');
  const verify=async()=>{
   await page.waitForTimeout(120);await noOverflow();
   const a=await page.locator('#caption-text').boundingBox(),b=await page.locator('#secondary-text').boundingBox();
   const stage=await page.locator('#stage').boundingBox(),controls=await page.locator('#controls').boundingBox();
   assert(a&&b&&a.y+a.height<=b.y&&a.y>=stage.y&&b.y+b.height<=stage.y+stage.height+1,JSON.stringify({a,b,stage}));
   assert(b.y+b.height<=controls.y+1||a.y>=controls.y+controls.height-1,JSON.stringify({a,b,controls}));
   const sizes=await page.locator('.caption-text').evaluateAll(nodes=>nodes.map(n=>parseFloat(getComputedStyle(n).fontSize)));
   assert(sizes[0]>sizes[1]);
  };
  await page.locator('#ui-language').selectOption('en');
  await cc.focus();await page.keyboard.press('Enter');assert.equal(await secondary.inputValue(),'off');
  await page.keyboard.press('Tab');assert(await secondary.evaluate(el=>el===document.activeElement));
  await page.keyboard.press('e');assert.equal(await secondary.inputValue(),'en');
  await page.keyboard.press('Escape');assert(await cc.evaluate(el=>el===document.activeElement));
  assert.equal(await page.locator('#caption-text').getAttribute('lang'),'zh-TW');
  assert.equal(await page.locator('#secondary-text').getAttribute('lang'),'en');
  await page.locator('#ui-language').selectOption('zh-TW');
  await verify();assert.deepEqual(await axe(),[]);
  await page.locator('#play').click();
  await page.waitForFunction(()=>document.querySelector('#video').currentTime>0.2);
  await page.locator('#play').click();
  assert.equal(await page.locator('#secondary-text').innerText(),lesson.subtitles.tracks[1].cues[0].text);
  await page.mouse.move(0,0);await page.screenshot({path:join(out,'screens/dual.png')});
  await cc.click();await page.screenshot({path:join(out,'screens/dual-menu.png')});
  await page.keyboard.press('Escape');await page.reload();await page.locator('#secondary-text').waitFor();
  await page.evaluate(()=>document.querySelector('#video').currentTime=5);
  await page.waitForFunction(()=>document.querySelector('#secondary-text').textContent.startsWith('Choose'));
  for(const [width,lang,label] of [[1024,'en','Secondary subtitles'],[768,'ja','副字幕'],[320,'zh-TW','副字幕']]){
   await page.setViewportSize({width,height:850});await page.locator('#ui-language').selectOption(lang);
   await cc.click();assert.equal(await page.locator('label[for=secondary-language]').innerText(),label);
   assert.equal(await primary.inputValue(),'tw');assert.equal(await secondary.inputValue(),'en');
   assert.equal(await page.locator('#transcript-language').inputValue(),'tw');
   const menu=await page.locator('#caption-menu').boundingBox();
   assert(menu.y>=0&&menu.x>=0&&menu.x+menu.width<=width&&menu.y+menu.height<=850,JSON.stringify(menu));
   await page.locator('#caption-size').fill('200');await page.keyboard.press('Escape');await verify();
  }
  await page.screenshot({path:join(out,'screens/dual-mobile.png')});
  await cc.click();
  for(const id of ['secondary-language','caption-size','caption-theme','caption-opacity','caption-position','caption-reset','caption-close']){
   await page.keyboard.press('Tab');
   assert(await page.locator('#'+id).evaluate(el=>{
    const box=el.getBoundingClientRect();
    return el===document.activeElement&&el.contains(document.elementFromPoint(box.x+box.width/2,box.y+box.height/2));
   }),id);
  }
  await page.keyboard.press('Enter');assert(await cc.evaluate(el=>el===document.activeElement));
  await page.emulateMedia({forcedColors:'active',reducedMotion:'reduce'});await verify();
  await page.emulateMedia({forcedColors:'none',reducedMotion:'no-preference'});
  await page.setViewportSize({width:1440,height:1000});await page.locator('#fullscreen').click();await verify();
  await page.locator('#fullscreen').click();await cc.click();await primary.selectOption('off');
  assert(await secondary.isDisabled());assert(await page.locator('#caption-overlay').isHidden());
  await page.keyboard.press('Escape');await page.evaluate(()=>localStorage.clear());
 });
 await check('portrait phones keep subtitles between the picture and a single row of playback buttons',async()=>{
  const phone=await browser.newContext({isMobile:true,hasTouch:true,locale:'zh-TW',viewport:{width:390,height:844}});
  const p=await phone.newPage();p.on('pageerror',e=>errors.push(e.message));
  try{
   const fixture=structuredClone(lesson);
   fixture.subtitles.tracks.forEach(track=>track.cues[1].end=7);
   await p.route('**/opencam-player.js',r=>r.fulfill({body:safeData(fixture),contentType:'text/javascript'}));
   await p.goto(base+'/player/');await p.waitForFunction(()=>document.querySelector('#video').readyState>=1);
   const config=async(id,value)=>{
    await p.locator('#caption-button').tap();
    if(id==='caption-size')await p.locator('#'+id).fill(value);
    else await p.locator('#'+id).selectOption(value);
    await p.locator('#caption-close').tap();
   };
   const move=async time=>{
    await p.evaluate(t=>{document.querySelector('#video').currentTime=t},time);
    await p.waitForFunction(()=>!document.querySelector('#video').seeking);
   };
   const checkGeometry=async tracks=>{
    await p.evaluate(()=>new Promise(done=>requestAnimationFrame(()=>requestAnimationFrame(()=>done()))));
    const box=await p.evaluate(()=>{
     const el=id=>document.getElementById(id),rect=id=>el(id).getBoundingClientRect().toJSON();
     const buttons=['play','mute','volume','speed','caption-button','wide','fullscreen'].map(rect);
     return {video:rect('video'),main:rect('caption-text'),sub:rect('secondary-text'),controls:rect('controls'),buttons,
      overflow:document.documentElement.scrollWidth>innerWidth,clipped:el('controls').scrollWidth>el('controls').clientWidth};
    });
    const {video,main,sub,controls,buttons}=box;
    assert(!box.overflow&&!box.clipped&&video.bottom<=controls.top+1);
    assert(buttons.every(b=>b.width>=24&&b.height>=24&&Math.abs(b.y+b.height/2-buttons[0].y-buttons[0].height/2)<2));
    if(tracks>0)assert(main.height>0&&main.top>=video.bottom-1&&main.bottom<=controls.top+1);
    if(tracks===2)assert(sub.height>0&&sub.top>=main.bottom&&sub.bottom<=controls.top+1);
    return controls.top;
   };
   await checkGeometry(1);await config('secondary-language','en');
   for(const width of [320,360,375,390,430,600]){
    await p.setViewportSize({width,height:844});
    await move(1);const initial=await checkGeometry(2);
    await move(5);assert(Math.abs(await checkGeometry(2)-initial)<=1,'controls moved on a cue change at '+width);
    if(width===390||width===320){
     await p.evaluate(()=>{document.activeElement.blur();window.scrollTo(0,0)});
     await p.screenshot({path:join(out,'screens/portrait-'+width+'.png')});
    }
    await move(7.5);assert(await p.locator('#caption-overlay').isHidden());
    assert(Math.abs(await checkGeometry(0)-initial)<=1,'controls moved during a subtitle gap at '+width);
   }
   await move(5);await p.setViewportSize({width:320,height:844});await config('caption-size','200');await checkGeometry(2);
   await config('caption-size','100');await p.setViewportSize({width:844,height:390});
   await p.waitForFunction(()=>getComputedStyle(document.querySelector('#controls')).position==='absolute');
   await p.setViewportSize({width:390,height:844});await checkGeometry(2);
   await p.locator('#fullscreen').tap();await p.waitForFunction(()=>document.fullscreenElement||document.querySelector('.frame-fullscreen'));
   await checkGeometry(2);await p.locator('#fullscreen').tap();
   await config('caption-language','off');await checkGeometry(0);
  }finally{await phone.close()}
 });
 await check('subtitle placement remains selectable on phones, in fullscreen and on desktop',async()=>{
  await page.setViewportSize({width:390,height:844});await goto('/player/');
  await page.evaluate(()=>localStorage.clear());await goto('/player/');
  const cc=page.locator('#caption-button'),position=page.locator('#caption-position');
  const choose=async value=>{
   await cc.click();await position.selectOption(value);await page.keyboard.press('Escape');
   assert.equal(await position.inputValue(),value);
  };
  const geometry=async expected=>{
   await page.waitForFunction(panel=>document.querySelector('#stage').classList.contains('docked')===panel,expected==='below',{timeout:3000});
   await page.evaluate(()=>new Promise(done=>requestAnimationFrame(()=>requestAnimationFrame(()=>done()))));
   const box=await page.evaluate(()=>{
    const rect=id=>document.getElementById(id).getBoundingClientRect().toJSON();
    return {video:rect('video'),a:rect('caption-text'),b:rect('secondary-text'),controls:rect('controls')};
   });
   const {video,a,b,controls}=box;
   assert(a.height&&b.height&&b.top>=a.bottom&&a.top>=video.top-1,JSON.stringify(box));
   assert(b.bottom<=controls.top+1||a.top>=controls.bottom-1,JSON.stringify(box));
   if(expected==='below')assert(a.top>=video.bottom-1);
   else{
    assert(b.bottom<=video.bottom+1);
    const center=(a.top+b.bottom)/2-video.top;
    if(expected==='top')assert(center<video.height/2);
    if(expected==='middle')assert(Math.abs(center-video.height/2)<2);
    if(expected==='bottom')assert(center>video.height/2);
   }
  };
  await cc.click();await page.locator('#secondary-language').selectOption('en');await page.keyboard.press('Escape');
  assert.equal(await position.inputValue(),'auto');await geometry('below');
  for(const choice of ['top','middle','bottom']){await choose(choice);await geometry(choice)}
  await page.reload();await page.locator('#secondary-text').waitFor();await geometry('bottom');
  assert.equal(await position.inputValue(),'bottom');
  await page.locator('#ui-language').selectOption('zh-CN');
  assert.equal(await page.locator('label[for=caption-position]').innerText(),'字幕位置');
  assert.equal(await position.locator('option[value=below]').innerText(),'视频下方（独立字幕区）');
  await choose('below');await geometry('below');
  await page.setViewportSize({width:844,height:390});await geometry('below');
  await page.setViewportSize({width:1440,height:1000});await geometry('below');
  await page.locator('#fullscreen').click();await geometry('below');
  await choose('bottom');await geometry('bottom');
  await page.locator('#fullscreen').click();
  await page.setViewportSize({width:320,height:800});
  await page.evaluate(()=>document.querySelector('#video').currentTime=5);
  await page.waitForFunction(()=>document.querySelector('#secondary-text').textContent.startsWith('Choose'));
  await cc.click();await page.locator('#caption-size').fill('200');await page.keyboard.press('Escape');
  await geometry('below');assert.equal(await position.inputValue(),'bottom');
  await cc.click();await page.locator('#caption-size').fill('100');await page.keyboard.press('Escape');await geometry('bottom');
  await cc.click();await page.locator('#caption-reset').click();await page.keyboard.press('Escape');await geometry('below');
  assert.equal(await position.inputValue(),'auto');
  await page.evaluate(()=>localStorage.clear());
 });
 await check('localized download buttons reflow with keyboard and touch-size targets',async()=>{
  for(const language of ['zh-TW','en-US']){
   await goto('/OpenCam/'+language+'/');
   const buttons=page.locator('.hero-actions a');assert.equal(await buttons.count(),4);
   for(const width of [1440,1024,768,390,320]){
    await page.setViewportSize({width,height:1000});await noOverflow();
    const boxes=await buttons.evaluateAll(els=>els.map(el=>el.getBoundingClientRect().toJSON()));
    for(const b of boxes)assert(b.width>=44&&b.height>=52);
    assert(Math.abs(boxes[0].width-boxes[1].width)<1);assert(Math.abs(boxes[0].width-boxes[2].width)<1);
    if(width>650){assert(Math.abs(boxes[0].y-boxes[1].y)<1);assert(boxes[2].y>=boxes[0].bottom);assert.equal(boxes[2].x,boxes[0].x)}
    else{assert(boxes[1].y>=boxes[0].bottom&&boxes[2].y>=boxes[1].bottom);assert.equal(boxes[1].x,boxes[0].x)}
    assert(Math.abs(boxes[0].width-boxes[3].width)<1);
    if(width>650){assert.equal(boxes[3].y,boxes[2].y);assert.equal(boxes[3].x,boxes[1].x)}
    else{assert(boxes[3].y>=boxes[2].bottom);assert.equal(boxes[3].x,boxes[0].x)}
    await buttons.first().focus();await page.keyboard.press('Tab');assert(await buttons.nth(1).evaluate(el=>el===document.activeElement));
    await page.keyboard.press('Tab');assert(await buttons.nth(2).evaluate(el=>el===document.activeElement));
    await page.keyboard.press('Tab');assert(await buttons.nth(3).evaluate(el=>el===document.activeElement));
    if(width===1440||width===768||width===390){await page.evaluate(()=>{document.activeElement.blur();window.scrollTo(0,0)});await page.screenshot({path:join(out,'screens/downloads-'+language+'-'+width+'.png'),fullPage:false});}
   }
   await page.evaluate(()=>document.documentElement.style.fontSize='200%');await noOverflow();
   await page.evaluate(()=>document.documentElement.style.fontSize='');
  }
 });
 await check('quick-start heading uses desktop space and reflows on smaller screens',async()=>{
  for(const language of ['zh-TW','en-US'])for(const width of [1440,1024,768,390,320]){
   await page.setViewportSize({width,height:1000});await goto('/OpenCam/'+language+'/');
   const heading=page.locator('#quick-start h2');
   const metrics=await heading.evaluate(el=>({height:el.getBoundingClientRect().height,line:parseFloat(getComputedStyle(el).lineHeight)}));
   if(width>=1024)assert(metrics.height<=metrics.line+1,`${language} ${width}: heading wraps despite available desktop space`);
   await noOverflow();
   if([1440,768,390].includes(width)){
    await page.locator('#quick-start').scrollIntoViewIfNeeded();
    await page.screenshot({path:join(out,'screens/quick-start-'+language+'-'+width+'.png')});
   }
  }
 });
 for(const language of ['zh-TW','en-US'])for(const suffix of ['','guide/'])await check('website '+language+'/'+suffix+' keyboard, axe, reflow',async()=>{
  await page.setViewportSize({width:1440,height:1000});await goto('/OpenCam/'+language+'/'+suffix);
  await page.keyboard.press('Tab');await page.keyboard.press('Enter');assert.equal(await page.evaluate(()=>document.activeElement.id),'main');
  const other=page.locator('.language-switch');assert.equal(await other.getAttribute('lang'),language==='zh-TW'?'en-US':'zh-TW');
  assert.deepEqual(await axe(),[]);
  if(!suffix&&language==='zh-TW'){await page.evaluate(()=>{document.activeElement.blur();window.scrollTo(0,0)});await page.screenshot({path:join(out,'screens/website-desktop.png')});}
  for(const width of [720,360,320]){await page.setViewportSize({width,height:900});await noOverflow();}
  await page.evaluate(()=>document.documentElement.style.fontSize='200%');await noOverflow();
  if(language==='zh-TW'&&!suffix)await page.screenshot({path:join(out,'screens/website-zoom.png'),fullPage:true});
 });
 assert.deepEqual(errors,[]);
}finally{await writeFile(join(out,'results.json'),JSON.stringify(checks,null,2));await browser.close();server.close();console.log('Evidence: '+out);}
if(checks.some(c=>c.result==='FAIL'))process.exitCode=1;
