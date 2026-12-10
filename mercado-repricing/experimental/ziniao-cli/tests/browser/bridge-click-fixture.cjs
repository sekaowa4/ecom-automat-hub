const fs=require('fs'),assert=require('assert/strict');
const {chromium}=require(process.env.PLAYWRIGHT_MODULE||'../../web/node_modules/playwright');
const source=fs.readFileSync('server/Execution/ZiniaoBridge.cs','utf8');
const template=source.match(/var click=await Evaluate\(store,tab,\$\$"""([\s\S]*?)""",ct\);/)[1];
(async()=>{
 const browser=await chromium.launch({executablePath:'C:/Program Files/Google/Chrome/Application/chrome.exe',headless:true});
 try{
  const page=await browser.newPage();
  await page.setContent('<button id="action" onclick="window.calls++"><span>Open</span></button>');
  await page.evaluate(()=>window.calls=0);
  const click=async(count=1)=>{
   const box=await page.locator('#action span').boundingBox();
   return page.evaluate(template.replaceAll('{{x}}',String(box.x+box.width/2)).replaceAll('{{y}}',String(box.y+box.height/2)).replaceAll('{{count}}',String(count)).replaceAll('{{mark}}','fixture'));
  };
  assert.equal(await click(),true);
  assert.equal(await page.evaluate(()=>window.calls),1,'single click must reach the page without page click');
  await page.locator('#action').evaluate(e=>e.disabled=true);
  assert.equal(await click(),false,'disabled parent must block the click');
  await page.locator('#action').evaluate(e=>{e.disabled=false;e.setAttribute('aria-disabled','true')});
  assert.equal(await click(),false,'aria-disabled must block the click');
  await page.locator('#action').evaluate(e=>{e.removeAttribute('aria-disabled');e.ondblclick=()=>window.doubles=(window.doubles||0)+1});
  assert.equal(await click(2),true);
  assert.equal(await page.evaluate(()=>window.doubles),1);
  assert.equal(await page.evaluate(()=>window.calls),1,'double click must not repeat a single submit');
  console.log('Bridge click fixture passed: single click, disabled, aria-disabled, double click');
 }finally{await browser.close()}
})().catch(e=>{console.error(e);process.exit(1)});
