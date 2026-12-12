(()=>{'use strict';
const root=document.body.dataset.depth==='1'?'../':'./';
for(const a of document.querySelectorAll('aside nav a'))if(new URL(a.href).pathname===location.pathname)a.setAttribute('aria-current','page');
const contents=document.querySelector('.contents');if(contents&&matchMedia('(max-width:760px)').matches)contents.open=false;
const input=document.querySelector('#search'),results=document.querySelector('#search-results');
input?.addEventListener('input',()=>{results.replaceChildren();const term=input.value.normalize('NFKC').trim().toLocaleLowerCase();if(!term)return;const found=(window.SEARCH_DATA||[]).filter(x=>(x.title+' '+x.text).normalize('NFKC').toLocaleLowerCase().includes(term));const status=document.createElement('p');status.textContent=found.length?`找到 ${found.length} 個章節`:'沒有符合的章節；請試「框選」「歷史」或「額度」。';results.append(status);for(const x of found){const a=document.createElement('a');a.href=root+x.url;a.textContent=x.title;results.append(a);}});
const dialog=document.querySelector('#image-dialog');let previous;
for(const a of document.querySelectorAll('.zoom-image'))a.addEventListener('click',e=>{if(!dialog?.showModal)return;e.preventDefault();previous=a;const source=a.querySelector('img');dialog.querySelector('img').src=a.href;dialog.querySelector('img').alt=source.alt;dialog.querySelector('#image-title').textContent=source.alt;dialog.showModal();});
dialog?.querySelector('button').addEventListener('click',()=>dialog.close());dialog?.addEventListener('close',()=>previous?.focus());
for(const b of document.querySelectorAll('[data-chapter]'))b.addEventListener('click',()=>{const v=document.querySelector('#tutorial-video'),time=Number(b.dataset.time);if(!v||!Number.isFinite(time)){return;}v.currentTime=time;v.play().catch(()=>{});v.focus();});
})();

(()=>{'use strict';
const video=document.querySelector('#tutorial-video[data-complete-source]');if(!video)return;
const chapters=[...document.querySelectorAll('[data-chapter]')];
for(const b of chapters)b.disabled=true;
const status=document.createElement('p');status.className='quiet';status.setAttribute('role','status');
status.textContent='影片載入中，約24MB。完成後即可播放、快轉及切換章節。';video.after(status);
// ponytail: one bounded 24MiB Blob per video page; remove when the host supports byte ranges.
video.addEventListener('loadedmetadata',()=>{for(const b of chapters)b.disabled=false;status.textContent='影片已載入，可播放或選擇章節。';},{once:true});
fetch(video.dataset.completeSource).then(response=>{if(!response.ok)throw Error('HTTP '+response.status);return response.blob();})
.then(blob=>{video.preload='metadata';video.src=URL.createObjectURL(blob);video.load();})
.catch(()=>{status.textContent='影片載入失敗。請重新整理，或使用下方的下載MP4連結。';});
})();
