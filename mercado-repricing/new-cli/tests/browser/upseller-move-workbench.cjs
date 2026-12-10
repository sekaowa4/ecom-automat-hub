// Browser plugin not available. Playwright serves built local assets and synthetic stores only.
const fs=require('fs'),path=require('path'),os=require('os'),assert=require('assert/strict');
const {chromium}=require('../../web/node_modules/playwright');
(async()=>{
 const browser=await chromium.launch({executablePath:'C:/Program Files/Google/Chrome/Application/chrome.exe',headless:true});
 const directory=fs.mkdtempSync(path.join(os.tmpdir(),'mercado-move-ui-'));
 const evidence=process.env.MOVE_QA_DIR||path.join(os.tmpdir(),'mercado-move-ui-qa');fs.mkdirSync(evidence,{recursive:true});
 try{
  const p=await browser.newPage({viewport:{width:1512,height:1040}}),errors=[],writes=[];
  let batch={id:'',source:'',independent:false,running:false,pauseRequested:false,tasks:[]},starts=0;
  p.on('pageerror',e=>errors.push(e.message));p.on('console',m=>{if(m.type()==='error')errors.push(m.text());});
  await p.route('**/*',async route=>{
   const request=route.request(),u=new URL(request.url());
   if(u.protocol==='blob:')return route.continue();
   assert.equal(u.origin,'http://fixture.local','No external traffic');
   if(u.pathname.startsWith('/api/')){
    if(u.pathname.startsWith('/api/move/batch/image/'))return route.fulfill({contentType:'image/png',body:fs.readFileSync(path.join(directory,'NW260305NY.png'))});
    if(request.method()!=='GET'){
     writes.push(u.pathname);assert.ok(['/api/move/batch','/api/move/batch/start','/api/move/batch/retry','/api/move/batch/pause'].includes(u.pathname));
     if(u.pathname==='/api/move/batch'){
      const body=request.postDataBuffer().toString('utf8');const tasks=JSON.parse(/name="tasks"\r\n\r\n([\s\S]*?)\r\n--/.exec(body)[1]);
      assert.match(body,/name="applyDiscount"\r\n\r\ntrue/);assert.match(body,/name="preferential"\r\n\r\ntrue/);assert.match(body,/name="preferentialMode"\r\n\r\nPercent/);assert.match(body,/name="preferentialValue"\r\n\r\n90/);
      batch={id:'fixture-batch',source:'',independent:false,applyDiscount:true,discountSettings:{preferential:true,mode:'Percent',value:90},running:false,pauseRequested:false,tasks:tasks.map((t,index)=>({...t,id:'task'+index,status:'Pending',step:'等待执行',error:'',title:'',draftId:'',itemId:'',primaryId:'',descriptions:{},logs:[],imageUrl:'/api/move/batch/image/fixture-batch/task'+index}))};
     }else if(u.pathname.endsWith('/pause')){batch.running=false;batch.tasks.forEach(t=>{t.status='Paused';t.step='草稿已保存，暂停在发布前';});}
     else if(u.pathname.endsWith('/start')){starts++;batch.running=starts===1;batch.tasks.forEach((t,index)=>{t.status=starts===1?'Running':index===0?'Published':'Error';t.error=t.status==='Error'?'模拟失败，可恢复':'';t.title='AI synthetic title';t.draftId='synthetic-draft';t.source={id:'family',name:'实际来源店铺',skus:[t.sku]};t.descriptions={[t.sku]:'Bem-vindo à Planetechnology!\nProduct body preserved'};t.logs=[{time:'2026-12-02T00:00:00Z',message:'草稿保存核验通过'}];t.step='草稿保存核验通过';});}
     else{batch.running=false;batch.tasks.forEach(t=>{t.status='Published';t.error='';t.itemId='MLB_TEST';t.discount={status:'Applied',message:'折扣价及日期已核验',sourcePrice:39.9,dealPrice:35.91,startDate:'2026-12-03',endDate:'2026-12-16'};});}
     return route.fulfill({contentType:'application/json',body:JSON.stringify(batch)});
    }
    const data=u.pathname==='/api/move/batch'?batch:u.pathname==='/api/move/history'?[{id:'history-1',sku:'HISTORY_SKU',shopId:'Meli2',draftId:'synthetic-draft',status:'Published',title:'History fixture',updatedAt:'2026-12-02T00:00:00Z',error:''}]:u.pathname==='/api/move/stores'?[{id:'Meli1',name:'Meli 测试店铺1',targetCny:0},{id:'Meli2',name:'Meli 测试店铺2',targetCny:0}]:u.pathname==='/api/jobs/move-ui'?{summary:{id:'move-ui',fileName:'fixture',mode:'Simulation',status:'Ready',createdAt:new Date().toISOString(),total:0,finished:0},rows:[]}:u.pathname==='/api/environment'?{service:'测试',liveEnabled:false,priceCutEnabled:false,readOnlyEnabled:false,cli:{available:false,message:'fixture'}}:[];
    return route.fulfill({contentType:'application/json',body:JSON.stringify(data)});
   }
   const file=path.join(process.cwd(),'server/wwwroot',u.pathname==='/'?'index.html':u.pathname);
   return route.fulfill({contentType:file.endsWith('.js')?'text/javascript':file.endsWith('.css')?'text/css':file.endsWith('.svg')?'image/svg+xml':'text/html',body:fs.readFileSync(file),headers:{'Content-Security-Policy':"default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; connect-src 'self'; frame-src 'self' blob:"}});
  });
  await p.goto('http://fixture.local/?job=move-ui');
  await p.getByRole('button',{name:'UpSeller 搬运',exact:true}).click();
  const module=p.locator('.upseller-move');
  await module.getByRole('heading',{name:'UpSeller 搬运',exact:true}).waitFor();
  assert.match(await p.title(),/美客多/);assert.equal(new URL(p.url()).origin,'http://fixture.local');
  assert.ok(await module.getByRole('button',{name:'开始搬运并发布'}).isDisabled());
  assert.ok(await module.getByRole('button',{name:'选择文件夹',exact:true}).isDisabled());
  assert.ok(await module.getByRole('heading',{name:'选择店铺，再拖入主图'}).isVisible());
  await p.screenshot({path:path.join(evidence,'move-empty-desktop.png'),fullPage:true});
  await module.locator('.move-store-select summary').click();
  await module.getByRole('checkbox',{name:'Meli 测试店铺1',exact:true}).check();
  await module.getByRole('checkbox',{name:'Meli 测试店铺2',exact:true}).check();
  await module.locator('.move-store-select summary').click();
  await module.getByLabel('来源店铺',{exact:true}).selectOption('Meli2');
  await module.getByRole('checkbox',{name:'更改主图',exact:true}).uncheck();await module.getByLabel('搬运 SKU',{exact:true}).fill('SKU_A,SKU_B\nSKU_A；SKU_C SKU_D');assert.equal(await module.locator('tbody tr').count(),8,'Bulk SKUs deduplicated across stores');assert.ok(await module.getByRole('button',{name:'开始搬运并发布',exact:true}).isEnabled());await module.getByRole('checkbox',{name:'更改主图',exact:true}).check();
  const makeImage=async(size,label)=>Buffer.from(await p.evaluate(({size,label})=>{const canvas=document.createElement('canvas');canvas.width=canvas.height=size;const ctx=canvas.getContext('2d');ctx.fillStyle='#eef3f1';ctx.fillRect(0,0,size,size);ctx.fillStyle='#2f6654';ctx.font=`${size/18}px sans-serif`;ctx.textAlign='center';ctx.fillText(label,size/2,size/2);return canvas.toDataURL('image/png').split(',')[1];},{size,label}),'base64');
  fs.writeFileSync(path.join(directory,'NW260305NY.png'),await makeImage(900,'Shared test image'));
  fs.writeFileSync(path.join(directory,'NW260305NY1.png'),await makeImage(900,'Store 1 test image'));
  fs.writeFileSync(path.join(directory,'SMALL_SKU.png'),await makeImage(200,'Small'));
  await p.evaluate(({files})=>{
   const entries=files.map(({name,data})=>({isFile:true,isDirectory:false,file:resolve=>resolve(new File([Uint8Array.from(atob(data),c=>c.charCodeAt(0))],name,{type:'image/png'}))}));
   const directoryEntry={isFile:false,isDirectory:true,createReader:()=>{let batch=0;return {readEntries:resolve=>resolve(batch++===0?entries.slice(0,1):batch===2?entries.slice(1):[])};}};
   const event=new Event('drop',{bubbles:true,cancelable:true});Object.defineProperty(event,'dataTransfer',{value:{items:[{kind:'file',webkitGetAsEntry:()=>directoryEntry}],files:[]}});document.querySelector('.move-queue').dispatchEvent(event);
  },{files:fs.readdirSync(directory).map(name=>({name,data:fs.readFileSync(path.join(directory,name)).toString('base64')}))});
  await module.getByText('2 个 SKU · 4 个店铺任务',{exact:true}).waitFor();
  assert.equal(await module.locator('tbody tr').count(),4);
  assert.equal(await module.getByRole('button',{name:'检查素材',exact:true}).count(),0);
  await module.getByRole('button',{name:/SMALL_SKU Meli 测试店铺1/}).click();assert.match(await module.locator('.move-preview-meta').innerText(),/白边补足/);const size=await module.locator('.move-preview img').evaluate(img=>({w:img.naturalWidth,h:img.naturalHeight}));assert.deepEqual(size,{w:800,h:800});await module.getByRole('button',{name:/NW260305NY Meli 测试店铺1/}).click();
  await module.getByRole('button',{name:'素材就绪',exact:true}).click();assert.equal(await module.locator('tbody tr').count(),4);
  assert.match(await module.locator('.move-detail-list').innerText(),/NW260305NY1.png/);
  await module.getByRole('button',{name:/NW260305NY Meli 测试店铺2/}).click();
  assert.match(await module.locator('.move-detail-list').innerText(),/NW260305NY.png/);
  assert.ok(await module.locator('.move-preview img').evaluate(img=>{const r=img.getBoundingClientRect(),p=img.parentElement.getBoundingClientRect();return r.width<=128&&r.height<=128&&r.bottom<=p.bottom&&r.right<=p.right&&getComputedStyle(img).objectFit==='contain';}));await module.getByRole('button',{name:'放大查看完整主图'}).click();await module.getByRole('dialog').waitFor();await module.getByRole('button',{name:'关闭预览'}).click();
  assert.equal(await module.getByText('上传视频',{exact:true}).count(),0);
  await module.getByRole('button',{name:'处理记录',exact:true}).click();assert.match(await module.locator('.move-local-log').innerText(),/尚未执行搬运/);
  await module.getByRole('button',{name:'内容预览',exact:true}).click();
  await module.getByRole('button',{name:'全部',exact:true}).click();
  await module.getByLabel('搜索搬运 SKU').fill('NW260305NY');assert.equal(await module.locator('tbody tr').count(),2);
  await p.getByRole('button',{name:'日常调价',exact:true}).click();await p.getByRole('button',{name:'UpSeller 搬运',exact:true}).click();
  assert.equal(await module.locator('tbody tr').count(),2,'Navigation preserves queue');

  assert.ok(await p.evaluate(()=>document.documentElement.scrollWidth<=innerWidth));
  await module.getByRole('checkbox',{name:'新店铺：直接改原价',exact:true}).check();assert.match(await module.locator('.move-discount-help').innerText(),/无14天到期/);await module.getByRole('checkbox',{name:'新店铺：直接改原价',exact:true}).uncheck();assert.match(await module.locator('.move-discount-help').innerText(),/未来14天/);
  await module.getByRole('checkbox',{name:'优惠价格',exact:true}).check();await module.getByLabel('优惠数值',{exact:true}).fill('5');assert.match(await module.locator('.move-discount-example').innerText(),/R\$35.00/);await module.getByLabel('优惠方式',{exact:true}).selectOption('Percent');await module.getByLabel('优惠数值',{exact:true}).fill('101');assert.ok(await module.getByRole('button',{name:'开始搬运并发布',exact:true}).isDisabled());await module.getByLabel('优惠数值',{exact:true}).fill('90');assert.match(await module.locator('.move-discount-example').innerText(),/R\$36.00/);
  await p.screenshot({path:path.join(evidence,'move-ready-desktop.png'),fullPage:true});
  await p.getByRole('button',{name:'皮肤中心',exact:true}).click();await p.getByRole('button',{name:/经典蓝白/}).click();await p.getByRole('button',{name:'关闭皮肤中心'}).click();
  await p.screenshot({path:path.join(evidence,'move-ready-light.png'),fullPage:true});
  await p.setViewportSize({width:390,height:844});
  const navRects=await p.locator('.sidebar nav button:visible').evaluateAll(items=>items.map(el=>{const r=el.getBoundingClientRect();return {x:r.x,y:r.y,right:r.right,bottom:r.bottom};}));
  for(let i=0;i<navRects.length;i++)for(let j=i+1;j<navRects.length;j++){const a=navRects[i],b=navRects[j];assert.ok(a.right<=b.x||b.right<=a.x||a.bottom<=b.y||b.bottom<=a.y,'Mobile navigation buttons do not overlap');}
  assert.ok(await p.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),'No document overflow on mobile');
  await p.screenshot({path:path.join(evidence,'move-ready-mobile.png'),fullPage:true});
  await module.getByLabel('搜索搬运 SKU').fill('not-found');await module.getByRole('heading',{name:'没有符合条件的素材'}).waitFor();
  await module.getByRole('button',{name:'清空素材',exact:true}).click();await module.getByRole('heading',{name:'拖入主图文件夹',exact:true}).waitFor();
  assert.equal(await module.locator('tbody tr').count(),0);
  fs.unlinkSync(path.join(directory,'SMALL_SKU.png'));await module.getByLabel('来源店铺',{exact:true}).selectOption('');await module.getByLabel('导入主图文件夹').setInputFiles(directory);await module.getByText('1 个 SKU · 2 个店铺任务',{exact:true}).waitFor();await module.getByRole('button',{name:'新增主图',exact:true}).click({noWaitAfter:true});await module.getByLabel('导入主图文件夹').setInputFiles(directory);await module.getByRole('button',{name:'需处理 2',exact:true}).waitFor();assert.ok(await module.getByRole('button',{name:'开始搬运并发布',exact:true}).isDisabled());await module.getByRole('button',{name:'重新选择',exact:true}).click({noWaitAfter:true});await module.getByLabel('导入主图文件夹').setInputFiles(directory);await module.getByRole('button',{name:'需处理 2',exact:true}).waitFor({state:'detached'});assert.equal(await module.getByRole('button',{name:'检查素材',exact:true}).count(),0);await module.getByRole('button',{name:'开始搬运并发布',exact:true}).click();await module.getByRole('heading',{name:'本批商品'}).waitFor();await module.getByRole('button',{name:'暂停搬运',exact:true}).waitFor();
  await p.reload();await p.getByRole('button',{name:'UpSeller 搬运',exact:true}).click();await module.getByRole('button',{name:'暂停搬运',exact:true}).waitFor();assert.equal(await module.locator('tbody tr').count(),2,'Refresh restores persisted queue');assert.ok(await module.getByRole('checkbox',{name:'优惠价格',exact:true}).isChecked());assert.equal(await module.getByLabel('优惠数值',{exact:true}).inputValue(),'90');assert.match(await module.locator('.move-detail-list').innerText(),/AI synthetic title/);await module.locator('.move-actual-description summary').click();assert.match(await module.locator('.move-actual-description').innerText(),/Product body preserved/);await module.getByRole('button',{name:'处理记录',exact:true}).click();assert.match(await module.locator('.move-local-log').innerText(),/草稿保存核验通过/);
  await module.getByRole('button',{name:'暂停搬运',exact:true}).click();await module.getByRole('button',{name:'继续搬运并发布',exact:true}).click();await module.getByRole('button',{name:'重试失败项 / 回查发布',exact:true}).click();await module.getByRole('button',{name:'已完成',exact:true}).click();assert.equal(await module.locator('tbody tr').count(),2);assert.match(await module.locator('tbody').innerText(),/折扣已设置/);assert.deepEqual(writes,['/api/move/batch','/api/move/batch/start','/api/move/batch/pause','/api/move/batch/start','/api/move/batch/retry']);await p.getByRole('button',{name:'任务记录',exact:true}).click();await p.getByRole('button',{name:'UpSeller 搬运',exact:true}).last().click();await p.getByText('HISTORY_SKU',{exact:true}).waitFor();assert.equal(await p.getByRole('cell',{name:'已发布',exact:true}).count(),1);assert.equal(await p.getByRole('link',{name:'查看商品',exact:true}).count(),1);assert.deepEqual(errors,[]);
  console.log('PASS: page identity, empty state, no overlay/errors, real directory import, dedicated/shared images, small-image normalization, durable queue refresh, pause/resume/retry, filters/search, detail/record views, options, navigation retention, clear, desktop/mobile, dark/light; no remote mutations. Evidence: '+evidence);
 }finally{await browser.close();fs.rmSync(directory,{recursive:true,force:true});}
})().catch(error=>{console.error(error);process.exitCode=1;});
