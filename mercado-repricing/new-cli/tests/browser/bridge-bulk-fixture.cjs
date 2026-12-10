const fs=require('fs'),assert=require('assert/strict');
const {chromium}=require(process.env.PLAYWRIGHT_MODULE||'../../web/node_modules/playwright');
const source=fs.readFileSync('server/Execution/BulkBasePricePage.js','utf8');
(async()=>{const b=await chromium.launch({executablePath:'C:/Program Files/Google/Chrome/Application/chrome.exe',headless:true});try{
 const p=await b.newPage();await p.route('**/*',r=>r.fulfill({contentType:'text/html; charset=utf-8',body:`<input placeholder="按标题、通用编码、SKU或#搜索" value="ABC"><button id="save" disabled onclick="window.saved=(window.saved||0)+1;this.disabled=true">保存</button><div class="public_fixedDataTable_bodyRow"><div class="fixedDataTableRowLayout_body"><span class="sc-copyable-element__text">#222</span><div class="sc-bulk-cell__number-unit"><div class="sc-bulk-cell__readMode"><span ondblclick="window.edited=true">R$ 78,98</span></div></div></div></div><div style="position:fixed;inset:0;background:transparent"></div>`}));await p.goto('https://vendedores.mercadolivre.com.br/anuncios/editor-massivo/fixture');
 const run=action=>p.evaluate('('+source+')('+JSON.stringify({action,domClick:true,sku:'ABC',itemId:'222',basePrice:78.98,target:78.99})+')');
 assert.equal((await run('inspect')).ready,true);await run('edit');assert.equal(await p.evaluate(()=>window.edited),true,'DOM double click reaches exact cell despite coordinate overlay');
 await p.evaluate(()=>{document.querySelector('.sc-bulk-cell__readMode span').innerText='R$ 78,99';document.querySelector('#save').disabled=false});
 await run('save');assert.equal(await p.evaluate(()=>window.saved),1);assert.equal((await run('save')).ready,false);assert.equal(await p.evaluate(()=>window.saved),1);
 console.log('PASS: Bridge bulk edit and single save with identity and disabled guards');
}finally{await b.close()}})().catch(e=>{console.error(e);process.exitCode=1});
