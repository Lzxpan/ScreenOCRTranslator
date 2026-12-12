const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const path = require('node:path');
const code = fs.readFileSync(process.argv[2] || path.join(__dirname, '../dist/screenocrtranslator/js/download-counter.js'), 'utf8');
const prefix = 'https://github.com/Lzxpan/ScreenOCRTranslator/releases/download/';
const urls = [prefix+'v3.3.4/ScreenOCRTranslator-V3.3.4.exe', prefix+'v3.3.4/ScreenOCRTranslator-V3.3.4-source.zip'];
const assets = (p=17,s=9) => urls.map((url,i)=>({browser_download_url:url,state:'uploaded',download_count:i?s:p}));
async function run(options={}) {
  const nodes = [{textContent:'—'},{textContent:'—'}];
  const group = {dataset:{},querySelector:q=>nodes[q.includes('program')?0:1],setAttribute(){}};
  const cache = new Map(options.cache ? [['screenocr-download-counts',options.cache]] : []);
  const calls = [];
  const context = {URL,AbortController,setTimeout:()=>1,clearTimeout(){},document:{querySelectorAll:()=>[group],querySelector:q=>({href:(options.urls||urls)[q.includes('exe')?0:1]})},
    sessionStorage:{getItem:k=>{if(options.storageBlocked)throw Error();return cache.get(k)||null;},setItem:(k,v)=>{if(options.storageBlocked)throw Error();cache.set(k,v);}},
    fetch:async(url,init)=>{calls.push({url,init});if(options.failure)throw Error('network');return {ok:options.status!==429,json:async()=>options.metadata||{assets:options.assets||assets()}};}};
  await vm.runInNewContext(code, context);
  return {text:nodes.map(n=>n.textContent),state:group.dataset.state,calls,cache};
}
(async()=>{
  let r=await run();assert.deepEqual(r.text,['17 次','9 次']);assert.equal(r.calls.length,1);
  assert.equal(r.calls[0].init.credentials,'omit');assert.equal(r.calls[0].init.referrerPolicy,'no-referrer');
  assert.ok(r.calls.every(c=>c.url.startsWith('https://api.github.com/')&&!c.url.includes('/releases/download/')));
  const cached=r.cache.get('screenocr-download-counts');r=await run({cache:cached});assert.equal(r.calls.length,0);assert.deepEqual(r.text,['17 次','9 次']);
  r=await run({assets:assets(0,0)});assert.deepEqual(r.text,['0 次','0 次']);
  r=await run({assets:assets(18,9)});assert.deepEqual(r.text,['18 次','9 次']);
  r=await run({assets:[...assets(),{browser_download_url:prefix+'v3.3.4/SHA256SUMS.txt',state:'uploaded',download_count:999}]});assert.deepEqual(r.text,['17 次','9 次']);
  r=await run({failure:true});assert.deepEqual(r.text,['暫時無法讀取','暫時無法讀取']);
  r=await run({status:429});assert.equal(r.state,'unavailable');assert.ok(!r.text.includes('0 次'));
  r=await run({assets:assets().slice(0,1)});assert.deepEqual(r.text,['17 次','暫時無法讀取']);
  r=await run({assets:assets(-1,1.5)});assert.deepEqual(r.text,['暫時無法讀取','暫時無法讀取']);
  r=await run({metadata:{assets:'invalid'}});assert.equal(r.state,'unavailable');
  r=await run({cache:JSON.stringify({at:Date.now()-360000,urls,counts:[900,800]})});assert.equal(r.calls.length,1);assert.deepEqual(r.text,['17 次','9 次']);
  r=await run({cache:'invalid json'});assert.equal(r.state,'ready');
  r=await run({storageBlocked:true});assert.deepEqual(r.text,['17 次','9 次']);
  r=await run({urls:['https://example.com/program.exe',urls[1]]});assert.equal(r.calls.length,0);assert.equal(r.state,'unavailable');
  r=await run({cache:JSON.stringify({at:Date.now(),urls:['wrong',urls[1]],counts:[999,999]})});assert.equal(r.calls.length,1);assert.deepEqual(r.text,['17 次','9 次']);
  console.log('PASS: 15 focused cases; program and source remain independent, reads never download assets or increment counts.');
})().catch(e=>{console.error(e);process.exitCode=1;});
