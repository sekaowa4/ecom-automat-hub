// Synthetic fixtures only; no store or microdisk writes.
const fs=require('fs'),path=require('path'),assert=require('assert/strict');
const {chromium}=require('../../web/node_modules/playwright');
(async()=>{
 const browser=await chromium.launch({executablePath:'C:/Program Files/Google/Chrome/Application/chrome.exe',headless:true});
 try{
  const page=await browser.newPage({viewport:{width:1440,height:1000}}),errors=[];let batch=null,starts=0;
  page.on('pageerror',e=>errors.push(e.message));
  await page.route('**/*',route=>{
   const request=route.request(),url=new URL(request.url());assert.equal(url.origin,'http://fixture.local');
   if(url.pathname.startsWith('/api/')){
    let data=[];
    if(url.pathname==='/api/session')data={token:'fixture-token'};
    if(url.pathname==='/api/jobs/fixture')data={summary:{id:'fixture',fileName:'fixture',mode:'Simulation',status:'Ready',createdAt:'2026-12-11T00:00:00Z',total:0,finished:0},rows:[]};
    if(url.pathname==='/api/environment')data={service:'fixture',liveEnabled:false,priceCutEnabled:false,readOnlyEnabled:false,cli:{available:false,message:'fixture'}};
    if(url.pathname==='/api/ziniao/stores')data=[{id:'123',name:'测试店铺',platform:'MercadoLibre-巴西-本土'}];
    if(url.pathname==='/api/videos'){
     if(request.method()==='POST'){starts++;assert.deepEqual(request.postDataJSON(),{storeId:'123',skus:'SKU-A\nSKU-B\nSKU-A'});batch={id:'batch-one',store:{id:'123',name:'测试店铺'},createdAt:'2026-12-11T00:00:00Z',status:'Running',rows:[{sku:'SKU-A',status:'Running',message:'下载微盘视频'},{sku:'SKU-B',status:'Pending',message:'等待处理'}]};data=batch;}
     else data={batches:batch?[batch]:[]};
    }
    if(url.pathname.endsWith('/pause')){batch.status='Paused';batch.rows[0]={sku:'SKU-A',status:'NeedsReview',submitted:true,message:'上传结果未知；仅回查，不重复提交。'};data={};}
    if(url.pathname.endsWith('/resume')){batch.status='Completed';batch.rows.forEach(r=>{r.status='Published';r.message='视频已发布并回读核验';});data=batch;}
    return route.fulfill({contentType:'application/json',body:JSON.stringify(data)});
   }
   const file=path.join(process.cwd(),'server/wwwroot',url.pathname==='/'?'index.html':url.pathname);
   return route.fulfill({contentType:file.endsWith('.js')?'text/javascript':file.endsWith('.css')?'text/css':'text/html',body:fs.readFileSync(file)});
  });
  await page.goto('http://fixture.local/?job=fixture');await page.getByRole('button',{name:'视频上传',exact:true}).click();
  const module=page.locator('.video-page');await module.getByText('还没有上传任务').waitFor();
  await module.getByLabel('选择店铺',{exact:true}).selectOption('123');await module.getByLabel('批量粘贴 SKU',{exact:false}).fill('SKU-A\nSKU-B\nSKU-A');
  await module.getByText('2 个 SKU · 重复行自动合并').waitFor();await module.getByRole('button',{name:'开始上传',exact:true}).click();
  await module.getByRole('button',{name:'任务执行中',exact:true}).waitFor();assert.equal(starts,1);assert.ok(await module.getByLabel('选择店铺',{exact:true}).isDisabled());
  await module.getByRole('button',{name:'暂停',exact:true}).click();await module.getByRole('button',{name:'继续 / 回查结果',exact:true}).waitFor();
  await module.getByText('上传结果未知；仅回查，不重复提交。').waitFor();await module.getByRole('button',{name:'继续 / 回查结果',exact:true}).click();
  await module.getByText('视频已发布并回读核验').first().waitFor();assert.equal(starts,1);
  const evidence=path.join(process.cwd(),'artifacts/video-ui');fs.mkdirSync(evidence,{recursive:true});
  await page.screenshot({path:path.join(evidence,'desktop.png'),fullPage:true});
  await page.setViewportSize({width:800,height:1000});await page.screenshot({path:path.join(evidence,'compact.png'),fullPage:true});
  assert.equal(await page.evaluate(()=>document.documentElement.scrollWidth>innerWidth),false);assert.deepEqual(errors,[]);
  console.log('Video UI: paste, start, lock, pause, check-only resume and compact layout passed.');
 }finally{await browser.close();}
})().catch(e=>{console.error(e);process.exitCode=1;});
