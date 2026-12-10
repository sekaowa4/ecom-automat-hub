// Browser plugin not available. All app/API requests are local fixtures; no seller operations are sent.
const fs=require('fs'),path=require('path'),assert=require('assert/strict'),{chromium}=require('../../web/node_modules/playwright');
(async()=>{const browser=await chromium.launch({executablePath:'C:/Program Files/Google/Chrome/Application/chrome.exe',headless:true});try{
 const p=await browser.newPage({viewport:{width:1440,height:1050}}),errors=[];p.on('pageerror',e=>errors.push(e.message));let created=0,started=0;
 const expandScript=fs.readFileSync(path.join(process.cwd(),'server/Execution/WeekendPromotionExpandPage.js'),'utf8');
 await p.setContent(`<div class="sc-list-row" id="target"><span class="sc-list-description__sku">SKU SKU-WEEKEND</span><span class="sc-list-description__id">#456</span><button class="more">查看更多促销</button><button class="join">立即参与</button><div class="hidden" hidden>10.23-10.25</div></div><div class="sc-list-row" id="sibling"><span class="sc-list-description__sku">SKU SKU-OTHER</span><span class="sc-list-description__id">#789</span><button class="more">查看更多促销</button></div>`);
 await p.evaluate(source=>{window.expandWeekendPromotions=Function('return ('+source+')')();window.targetExpandClicks=0;window.siblingExpandClicks=0;document.querySelector('#target .more').onclick=()=>{window.targetExpandClicks++;document.querySelector('#target .hidden').hidden=false;const box=document.createElement('div');box.className='sc-list-collapsible-row__promotion-box';document.querySelector('#target').append(box)};document.querySelectorAll('.more')[1].onclick=()=>window.siblingExpandClicks++;document.querySelector('.join').onclick=()=>{throw Error('Enrollment action must not be clicked while expanding promotions')}} ,expandScript);
	 assert.equal(await p.evaluate(()=>window.expandWeekendPromotions({sku:'SKU-WEEKEND',itemId:'456'})),1);assert.equal(await p.locator('#target .hidden').isVisible(),true);assert.deepEqual(await p.evaluate(()=>[window.targetExpandClicks,window.siblingExpandClicks]),[1,0]);
	 await p.setContent(`<div class="sc-list-row-group" id="target-group"><div class="sc-list-row" id="target"><span class="sc-list-description__sku">SKU SKU-WEEKEND</span><span class="sc-list-description__id">#456</span><button class="join">立即参与</button></div><div class="sc-list-row" id="sibling-row"><span class="sc-list-description__sku">SKU SKU-OTHER</span><span class="sc-list-description__id">#457</span><button class="more">查看更多促销</button></div><div class="group-footer"><button class="more" id="target-more">查看更多促销</button></div><div class="hidden" hidden>10.23-10.25</div></div><div class="sc-list-row-group" id="sibling-group"><div class="sc-list-row"><span class="sc-list-description__sku">SKU SKU-OTHER-GROUP</span><span class="sc-list-description__id">#789</span></div><div class="group-footer"><button class="more">查看更多促销</button></div></div>`);
	 await p.evaluate(source=>{window.expandWeekendPromotions=Function('return ('+source+')')();window.targetExpandClicks=0;window.siblingRowClicks=0;window.siblingGroupClicks=0;document.querySelector('#target-more').onclick=()=>{window.targetExpandClicks++;document.querySelector('#target-group .hidden').hidden=false;const box=document.createElement('div');box.className='sc-list-collapsible-row__promotion-box';document.querySelector('#target-group').append(box)};document.querySelector('#sibling-row .more').onclick=()=>window.siblingRowClicks++;document.querySelector('#sibling-group .more').onclick=()=>window.siblingGroupClicks++;document.querySelector('.join').onclick=()=>{throw Error('Enrollment action must not be clicked while expanding promotions')}},expandScript);
	 assert.equal(await p.evaluate(()=>window.expandWeekendPromotions({sku:'SKU-WEEKEND',itemId:'456'})),1,'find the more-promotions control attached to the exact SKU group footer');assert.equal(await p.locator('#target-group .hidden').isVisible(),true);assert.deepEqual(await p.evaluate(()=>[window.targetExpandClicks,window.siblingRowClicks,window.siblingGroupClicks]),[1,0,0]);
	 await p.clock.install();await p.setContent(`<div class="sc-list-row-group" id="delayed-group"><div class="sc-list-row" id="delayed"><span class="sc-list-description__sku">SKU SKU-WEEKEND</span><span class="sc-list-description__id">#456</span><div class="sc-list-collapsible-row__promotion-box">已有活动</div></div><div class="sc-list-row" id="delayed-sibling"><span class="sc-list-description__sku">SKU SKU-OTHER</span><span class="sc-list-description__id">#789</span></div><div class="group-footer"><button class="more">查看更多促销</button></div></div>`);
	 await p.evaluate(source=>{window.expandWeekendPromotions=Function('return ('+source+')')();document.querySelector('.more').onclick=()=>{setTimeout(()=>{const box=document.createElement('div');box.className='sc-list-collapsible-row__promotion-box';box.textContent='其他活动';document.querySelector('#delayed-sibling').append(box)},700);setTimeout(()=>{const box=document.createElement('div');box.className='sc-list-collapsible-row__promotion-box';box.textContent='1023-1025';document.querySelector('#delayed').append(box)},1800)};window.expandDone=false;window.expandPromise=window.expandWeekendPromotions({sku:'SKU-WEEKEND',itemId:'456'}).then(count=>{window.expandDone=true;return count})},expandScript);
	 await p.clock.fastForward(900);assert.equal(await p.evaluate(()=>window.expandDone),false,'do not conclude when only a sibling activity has appeared');
	 await p.clock.fastForward(1500);assert.equal(await p.evaluate(()=>window.expandDone),false,'wait for the exact SKU activity after an earlier sibling update');
	 await p.clock.fastForward(2200);await p.waitForFunction(()=>window.expandDone);assert.equal(await p.evaluate(()=>window.expandPromise),1);assert.equal(await p.locator('#delayed .sc-list-collapsible-row__promotion-box').count(),2);assert.equal(await p.locator('#delayed-sibling .sc-list-collapsible-row__promotion-box').count(),1);
 const period={start:'2026-10-23',end:'2026-10-25',label:'10.23-10.25'},input={store:'123',storeName:'测试店铺',site:'MLB',currency:'BRL',sku:'SKU-WEEKEND',targetPrice:75,action:null};
 const row={sourceRow:2,sheet:'报名',original:{SKU:'SKU-WEEKEND',报名价格:'75'},input,errors:[]};
 const job={summary:{id:'weekend-fixture',fileName:'weekend.csv',mode:'WeekendEnrollment',status:'Ready',createdAt:new Date().toISOString(),total:1,finished:0,weekend:period,storeNames:['测试店铺'],hasSourceFile:true},rows:[{id:'r1',source:row,status:'Pending',checkpoint:'created',message:''}]};
 await p.route('**/*',async r=>{const url=new URL(r.request().url());assert.equal(url.origin,'http://fixture.local');let data;
 if(url.pathname.startsWith('/api/')){
  if(url.pathname==='/api/session')data={token:'fixture-token'};
  else if(url.pathname==='/api/weekend')data=period;
  else if(url.pathname==='/api/ziniao/stores')data=[{id:'123',name:'测试店铺',platform:'MercadoLibre-巴西'}];
  else if(url.pathname==='/api/imports')data={importId:'import-weekend',fileName:'weekend.csv',sheets:[{name:'报名',headers:['产品','SKU','报名价格'],rowCount:1,suggestedMapping:{store:'',sku:'SKU',targetPrice:'报名价格'}}]};
  else if(url.pathname.endsWith('/validate')){const body=r.request().postDataJSON();assert.equal(body.selectedStoreId,'123');assert.equal(body.mapping.action,null);data={validationId:'validation-weekend',importId:'import-weekend',rows:[row],stores:[{id:'123',name:'测试店铺'}]};}
  else if(url.pathname==='/api/jobs'&&r.request().method()==='POST'){const body=r.request().postDataJSON();assert.equal(body.mode,'WeekendEnrollment');assert.equal(body.confirmPriceCuts,true);assert.equal(body.confirmBasePrices,false);assert.equal(body.confirmSubsidyExits,false);assert.equal(body.expectedWeekendStart,period.start);created++;data=job;}
  else if(url.pathname.endsWith('/start')){started++;job.summary.status='Verifying';job.rows[0].status='Running';data={};}
  else if(url.pathname==='/api/subsidies/history'){
   const at=new Date().toISOString(),candidate={sku:'SKU-SUBSIDY',itemId:'456',promotionId:'P-1',activity:'Black Friday',currentPrice:80,subsidyPrice:75,currentNet:60,subsidyNet:61};
   data=[{id:'batch-one',storeName:'补贴测试店铺',createdAt:at,storeId:'123',status:'中断待核对',finished:2,total:2,details:[
    {at,candidate,result:'报名已核验'},
    {at,candidate:{...candidate,sku:'SKU-REVIEW',itemId:'789'},result:'待核对：报价已变化'}, {at,candidate:{...candidate,sku:'SKU-RETRY',itemId:'890'},result:'待重试：连接失败'}, {candidate:{...candidate,sku:'SKU-PENDING',itemId:'891'},result:'待执行'}]},
    {id:'batch-running',storeName:'运行中店铺',storeId:'123',createdAt:at,status:'执行中',finished:1,total:4,details:[],current:{...candidate,sku:'SKU-RUNNING'}}];
  }
  else if(url.pathname==='/api/subsidies/stores')data=[];
  else if(url.pathname==='/api/jobs')data=[job.summary];
  else if(url.pathname.endsWith('/events'))data=[{id:1,jobId:job.summary.id,at:new Date().toISOString(),message:'SKU-WEEKEND · 验证进入 · 节点 活动 submit · 已停止改价，等待自动验证'}];
  else if(url.pathname==='/api/jobs/weekend-fixture')data=job;
  else if(url.pathname==='/api/dashboard/exchange-rate')data={cnyToBrl:.81,brlToCny:1/.81,quotedAt:new Date().toISOString(),retrievedAt:new Date().toISOString(),stale:false,error:null,source:'fixture'};else if(url.pathname==='/api/dashboard/batches')data={fileName:'',importedAt:null,unmatched:0,values:{}};else if(url.pathname==='/api/dashboard/stores')data=[];else throw Error('Unexpected API '+url.pathname);
  return r.fulfill({json:data});
 }
 const file=path.join(process.cwd(),'server/wwwroot',url.pathname==='/'?'index.html':url.pathname);return r.fulfill({contentType:file.endsWith('.js')?'text/javascript':file.endsWith('.css')?'text/css':'text/html',body:fs.readFileSync(file)});
 });
 await p.goto('http://fixture.local/');await p.getByRole('button',{name:'周末活动报名',exact:true}).click();await p.getByRole('heading',{name:'周末活动报名',exact:true}).waitFor();await p.getByText('本批周末活动：10.23-10.25').waitFor();assert.equal(await p.getByRole('link',{name:'下载标准模板'}).getAttribute('href'),'/api/template/weekend');
 await p.getByRole('combobox',{name:'选择店铺'}).selectOption('123');await p.screenshot({path:'artifacts/audit/0.5.18-周末活动首页.png',fullPage:true});await p.locator('input[type=file]').first().setInputFiles({name:'weekend.csv',mimeType:'text/csv',buffer:Buffer.from('产品,SKU,报名价格\n测试产品,SKU-WEEKEND,75')});await p.getByRole('button',{name:'检查数据',exact:true}).click();await p.getByRole('cell',{name:'SKU-WEEKEND',exact:true}).waitFor();assert.equal(await p.getByRole('columnheader',{name:'表内动作',exact:true}).count(),0);await p.getByRole('checkbox').check();period.start='2026-10-30';period.end='2026-11-01';period.label='10.30-11.1';await p.clock.fastForward(60000);await p.getByText('本批周末活动：10.30-11.1').waitFor();assert.equal(await p.getByRole('checkbox').isChecked(),false);assert.equal(await p.getByRole('button',{name:/开始周末活动报名/}).isEnabled(),false);period.start='2026-10-23';period.end='2026-10-25';period.label='10.23-10.25';await p.clock.fastForward(60000);await p.getByText('本批周末活动：10.23-10.25').waitFor();await p.getByRole('checkbox').check();await p.getByRole('button',{name:/开始周末活动报名/}).click();await p.getByText('等待自动验证，已停止当前改价').waitFor();assert.equal(created,1);assert.equal(started,1);
 await p.screenshot({path:'artifacts/audit/0.5.18-周末报名与验证等待.png',fullPage:true});await p.getByRole('button',{name:'任务记录',exact:true}).click();await p.getByRole('main').getByRole('button',{name:'周末活动报名',exact:true}).click();await p.getByText('周末活动 10.23-10.25').waitFor();await p.getByRole('main').getByRole('button',{name:'补贴活动报名',exact:true}).click();await p.getByRole('cell',{name:'补贴测试店铺',exact:true}).waitFor();
 await p.getByRole('cell',{name:'2 / 2',exact:true}).waitFor();
 await p.getByRole('row').filter({hasText:'补贴测试店铺'}).getByRole('button',{name:'查看',exact:true}).click();
 await p.getByRole('cell',{name:'SKU-SUBSIDY',exact:true}).waitFor();
 assert.equal(await p.locator('div:not([hidden]) > .table-panel .result-label.success').innerText(),'报名成功');
 assert.equal(await p.locator('div:not([hidden]) > .table-panel .result-label.warning').filter({hasText:/^待核对$/}).innerText(),'待核对');
 
 await p.getByRole('heading',{name:'补贴活动报名',exact:true}).waitFor();await p.getByRole('button',{name:'继续报名',exact:true}).waitFor();
 assert.equal(await p.getByRole('heading',{name:/全部批次/}).count(),0);await p.getByRole('combobox',{name:'执行结果'}).selectOption('待核对');
 await p.getByRole('cell',{name:'SKU-REVIEW',exact:true}).waitFor();
 assert.equal(await p.getByRole('cell',{name:'SKU-SUBSIDY',exact:true}).count(),0);
 await p.getByRole('combobox',{name:'执行结果'}).selectOption('待重试'); await p.getByRole('cell',{name:'SKU-RETRY',exact:true}).waitFor(); await p.getByRole('combobox',{name:'执行结果'}).selectOption('待执行'); await p.getByRole('cell',{name:'SKU-PENDING',exact:true}).waitFor(); await p.getByRole('textbox',{name:'搜索 SKU'}).fill('missing');
 await p.getByText('暂无符合条件的执行明细。').waitFor();
 await p.getByRole('navigation').getByRole('button',{name:'补贴活动报名',exact:true}).click();
 await p.getByRole('progressbar',{name:'补贴报名进度'}).waitFor();
 assert.equal(await p.getByRole('progressbar',{name:'补贴报名进度'}).getAttribute('aria-valuenow'),'25');
 await p.getByRole('cell',{name:'SKU-RUNNING',exact:true}).waitFor();
 assert.deepEqual(errors,[]);console.log('PASS: weekend navigation, automatic dates, no action mapping, scoped enrollment confirmation, automatic-verification waiting and history');
}finally{await browser.close();}})().catch(e=>{console.error(e);process.exitCode=1});




