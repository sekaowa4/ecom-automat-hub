const fs=require('fs'),assert=require('assert/strict');
const {chromium}=require(process.env.PLAYWRIGHT_MODULE||'../../web/node_modules/playwright');
const source=fs.readFileSync('server/Execution/BulkBasePricePage.js','utf8');
(async()=>{const browser=await chromium.launch({executablePath:'C:/Program Files/Google/Chrome/Application/chrome.exe',headless:true});try{
 const p=await browser.newPage();let status='ACTIVE',failed=false,total=1;
 await p.route('**/*',r=>{const path=new URL(r.request().url()).pathname;if(path.endsWith('/api/save-session'))return r.fulfill({json:{response:{batchId:'current-batch'}}});if(path.endsWith('/api/update-notification'))return r.fulfill({json:{response:{data:{processes:[{batchId:'old-batch',status:'DONE',metrics:{count_total:1,count_success:1}},{batchId:'current-batch',status,metrics:{count_total:total,count_success:failed?0:1,count_fail:failed?1:0,count_system_fail:0,count_validation_fail:0,count_warning:0},results:failed?[{status:'ERROR',text:'price rejected'}]:[{status:'SUCCESS',text:'saved'}]}]}}}});return r.fulfill({contentType:'text/html; charset=utf-8',body:'<input placeholder="按标题、通用编码、SKU或#搜索" value="ABC"><button id="save" disabled>保存</button><div class="public_fixedDataTable_bodyRow"><div class="fixedDataTableRowLayout_body"><span class="sc-copyable-element__text">#222</span><div class="sc-bulk-cell__number-unit">R$ 78,99</div></div></div>'})});
 await p.goto('https://vendedores.mercadolivre.com.br/anuncios/editor-massivo/fixture');
 const run=action=>p.evaluate('('+source+')('+JSON.stringify({action,domClick:true,sku:'ABC',itemId:'222',basePrice:78.99,target:78.98})+')');
 await run('inspect');assert.equal((await run('settle')).ready,false,'disabled button and old success are insufficient');
 await p.evaluate(async()=>{await fetch('/anuncios/editor-massivo/api/save-session',{method:'POST'});await fetch('/anuncios/editor-massivo/api/update-notification')});
 await p.waitForFunction(()=>window.__repricingSaveState.batchId==='current-batch');
 let state=await run('settle');assert.equal(state.batchId,'current-batch');assert.equal(state.ready,false,'ACTIVE must not be mistaken for completed save');
 status='DONE';failed=true;await p.evaluate(()=>window.__repricingSaveState.lastPoll=0);state=await run('settle');assert.equal(state.failed,true);
 failed=false;total=2;await p.evaluate(()=>window.__repricingSaveState.lastPoll=0);assert.equal((await run('settle')).failed,true,'unexpected multi-item scope is rejected');
 total=1;await p.evaluate(()=>window.__repricingSaveState.lastPoll=0);state=await run('settle');assert.equal(state.ready,true);assert.equal(state.failed,false);
 console.log('PASS: exact batch acknowledgement, ACTIVE waits, old successes ignored, failure/scope rejection, DONE with one success');
}finally{await browser.close()}})().catch(e=>{console.error(e);process.exitCode=1});
