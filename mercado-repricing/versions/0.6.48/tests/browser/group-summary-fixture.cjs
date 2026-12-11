const fs=require('fs'),assert=require('assert/strict'),{chromium}=require('../../web/node_modules/playwright');
(async()=>{const browser=await chromium.launch({executablePath:'C:/Program Files/Google/Chrome/Application/chrome.exe',headless:true});try{
 const page=await browser.newPage();const cs=fs.readFileSync('server/Execution/ReadOnlyCdp.cs','utf8'),snapshot=cs.match(/public const string SnapshotScript="""\r?\n([\s\S]*?)\r?\n\s*""";/)[1];
 const row=(id,sku)=>`<div class="sc-list-row"><span class="sc-list-description__id">#${id}</span><span class="sc-list-description__sku">${sku?'SKU '+sku:''}</span><span class="sc-list-description__price-text">R$ 100</span><button data-testid="cdp--promotion-box-button--C-1-${id}">修改</button></div>`;
 await page.setContent(`<div class="sc-list-navbar-right__results-quantity">4</div><div class="sc-list-row-group"><div class="sc-list-row-group__aside"><div role="button" class="sc-ui-chevron--up"></div></div>${row('9999999999999999','')}<div class="sc-list-family-row">${row('101','SKU')}${row('102','SKU')}${row('103','SKU')}</div></div>${row('104','')}`);
 const result=await page.evaluate(snapshot);assert.equal(result.ready,true);assert.equal(result.products.length,4);assert.deepEqual(result.products.filter(x=>x.sku==='SKU').map(x=>x.itemId),['101','102','103']);assert.equal(result.products.find(x=>x.sku==='').itemId,'104');assert.equal(result.products.some(x=>x.itemId==='9999999999999999'),false);
 const parent='6025732429020943',boxClass='sc-list-collapsible-row__promotion-box';
 const activity=(key,price,button)=>`<div class="${boxClass}"><span class="andes-badge--green">激活</span><div class="${boxClass}__column__3"><div><div><span>${price}</span></div></div></div><button data-testid="cdp--promotion-box-button--${key}">${button}</button></div>`;
 const html=children=>`<div class="sc-list-navbar-right__results-quantity">1</div><div class="sc-list-row-group"><div class="sc-list-row-group__aside"><div role="button" class="sc-ui-chevron--up"></div></div>${row(parent,'').replace(/<button.*?<\/button>/,'').replace('</div>',activity('-'+parent,'R$ 57,90 至 R$ 76,87','停止参与')+'</div>')}<div class="sc-list-family-row">${children}</div></div>`;
 const sibling=row('102','SIBLING').replace('</button></div>','</button>'+activity('C-2-102','R$ 76,87','修改')+'</div>');
 await page.route('http://fixture.local/**',r=>r.fulfill({contentType:'text/html; charset=utf-8',body:html(row('101','TARGET')+(r.request().url().endsWith(parent)?sibling:''))}));
 await page.goto('http://fixture.local/?search=TARGET');
 assert.equal((await page.evaluate(snapshot)).products[0].promotions.length,0);
 await page.goto('http://fixture.local/?search='+parent);
 const full=await page.evaluate(snapshot);
 assert.equal(full.products.find(p=>p.sku==='TARGET').promotions.length,0);
 assert.equal(full.products.find(p=>p.sku==='SIBLING').promotions[0].id,'C-2');
 assert.equal((await page.evaluate(snapshot)).products.find(p=>p.sku==='TARGET').promotions.length,0);
 assert.match(cs,/parentLookup==null[\s\S]{0,430}Regex\.IsMatch\(inherited.Id,[^\n]+\)\)\s*\{/,
  'a single-price parent summary must also trigger the independent parent lookup');
 console.log('PASS: expanded group summaries do not trigger legacy identity lookup; all three exact links and standalone unidentified legacy listing remain');
}finally{await browser.close();}})().catch(e=>{console.error(e);process.exitCode=1});



