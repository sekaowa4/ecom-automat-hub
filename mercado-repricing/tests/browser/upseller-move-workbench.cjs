// Browser plugin not available. Playwright serves built local assets and synthetic stores only.
const fs=require('fs'),path=require('path'),os=require('os'),assert=require('assert/strict');
const {chromium}=require('../../web/node_modules/playwright');
(async()=>{
 const browser=await chromium.launch({executablePath:'C:/Program Files/Google/Chrome/Application/chrome.exe',headless:true});
 const directory=fs.mkdtempSync(path.join(os.tmpdir(),'mercado-move-ui-'));
 const evidence=process.env.MOVE_QA_DIR||path.join(os.tmpdir(),'mercado-move-ui-qa');fs.mkdirSync(evidence,{recursive:true});
 try{
  const p=await browser.newPage({viewport:{width:1512,height:1040}}),errors=[],writes=[];
  p.on('pageerror',e=>errors.push(e.message));p.on('console',m=>{if(m.type()==='error')errors.push(m.text());});
  await p.route('**/*',async route=>{
   const request=route.request(),u=new URL(request.url());
   if(u.protocol==='blob:')return route.continue();
   assert.equal(u.origin,'http://fixture.local','No external traffic');
   if(u.pathname.startsWith('/api/')){
    if(request.method()!=='GET'){writes.push(u.pathname);assert.equal(u.pathname,'/api/move/draft');return route.fulfill({contentType:'application/json',body:JSON.stringify({draftId:'synthetic-draft',title:'AI synthetic title',status:'Saved'})});}
    const data=u.pathname==='/api/move/stores'?[{id:'Meli1',name:'Meli 测试店铺1',targetCny:0},{id:'Meli2',name:'Meli 测试店铺2',targetCny:0}]:u.pathname==='/api/jobs/move-ui'?{summary:{id:'move-ui',fileName:'fixture',mode:'Simulation',status:'Ready',createdAt:new Date().toISOString(),total:0,finished:0},rows:[]}:u.pathname==='/api/environment'?{service:'测试',liveEnabled:false,priceCutEnabled:false,readOnlyEnabled:false,cli:{available:false,message:'fixture'}}:[];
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
  assert.ok(await module.getByRole('button',{name:'搬运并保存草稿'}).isDisabled());
  assert.ok(await module.getByRole('button',{name:'选择文件夹',exact:true}).isDisabled());
  assert.ok(await module.getByRole('heading',{name:'选择店铺，再导入主图'}).isVisible());
  await p.screenshot({path:path.join(evidence,'move-empty-desktop.png'),fullPage:true});
  await module.locator('.move-store-select summary').click();
  await module.getByRole('checkbox',{name:'Meli 测试店铺1',exact:true}).check();
  await module.getByRole('checkbox',{name:'Meli 测试店铺2',exact:true}).check();
  await module.locator('.move-store-select summary').click();
  await module.getByLabel('来源店铺',{exact:true}).selectOption('Meli2');
  const makeImage=async(size,label)=>Buffer.from(await p.evaluate(({size,label})=>{const canvas=document.createElement('canvas');canvas.width=canvas.height=size;const ctx=canvas.getContext('2d');ctx.fillStyle='#eef3f1';ctx.fillRect(0,0,size,size);ctx.fillStyle='#2f6654';ctx.font=`${size/18}px sans-serif`;ctx.textAlign='center';ctx.fillText(label,size/2,size/2);return canvas.toDataURL('image/png').split(',')[1];},{size,label}),'base64');
  fs.writeFileSync(path.join(directory,'NW260305NY.png'),await makeImage(900,'Shared test image'));
  fs.writeFileSync(path.join(directory,'NW260305NY1.png'),await makeImage(900,'Store 1 test image'));
  fs.writeFileSync(path.join(directory,'SMALL_SKU.png'),await makeImage(200,'Small'));
  await module.getByLabel('导入主图文件夹').setInputFiles(directory);
  await module.getByText('2 个 SKU · 4 个店铺任务',{exact:true}).waitFor();
  assert.equal(await module.locator('tbody tr').count(),4);
  await module.getByRole('button',{name:'检查素材',exact:true}).click();
  await module.getByRole('button',{name:'需处理 2',exact:true}).click();assert.equal(await module.locator('tbody tr').count(),2);
  assert.match(await module.locator('.move-issues').innerText(),/800/);
  await module.getByRole('button',{name:'素材就绪',exact:true}).click();assert.equal(await module.locator('tbody tr').count(),2);
  assert.match(await module.locator('.move-detail-list').innerText(),/NW260305NY1.png/);
  await module.getByRole('button',{name:/NW260305NY Meli 测试店铺2/}).click();
  assert.match(await module.locator('.move-detail-list').innerText(),/NW260305NY.png/);
  assert.equal(await module.getByText('上传视频',{exact:true}).count(),0);
  await module.getByRole('button',{name:'处理记录',exact:true}).click();assert.match(await module.locator('.move-local-log').innerText(),/尚未执行搬运/);
  await module.getByRole('button',{name:'内容预览',exact:true}).click();
  await module.getByRole('button',{name:'全部',exact:true}).click();
  await module.getByLabel('搜索搬运 SKU').fill('NW260305NY');assert.equal(await module.locator('tbody tr').count(),2);
  await p.getByRole('button',{name:'日常调价',exact:true}).click();await p.getByRole('button',{name:'UpSeller 搬运',exact:true}).click();
  assert.equal(await module.locator('tbody tr').count(),2,'Navigation preserves queue');

  assert.ok(await p.evaluate(()=>document.documentElement.scrollWidth<=innerWidth));
  await p.screenshot({path:path.join(evidence,'move-ready-desktop.png'),fullPage:true});
  await p.getByRole('button',{name:'皮肤中心',exact:true}).click();await p.getByRole('button',{name:/经典蓝白/}).click();await p.getByRole('button',{name:'关闭皮肤中心'}).click();
  await p.screenshot({path:path.join(evidence,'move-ready-light.png'),fullPage:true});
  await p.setViewportSize({width:390,height:844});
  const navRects=await p.locator('.sidebar nav button:visible').evaluateAll(items=>items.map(el=>{const r=el.getBoundingClientRect();return {x:r.x,y:r.y,right:r.right,bottom:r.bottom};}));
  for(let i=0;i<navRects.length;i++)for(let j=i+1;j<navRects.length;j++){const a=navRects[i],b=navRects[j];assert.ok(a.right<=b.x||b.right<=a.x||a.bottom<=b.y||b.bottom<=a.y,'Mobile navigation buttons do not overlap');}
  assert.ok(await p.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),'No document overflow on mobile');
  await p.screenshot({path:path.join(evidence,'move-ready-mobile.png'),fullPage:true});
  await module.getByLabel('搜索搬运 SKU').fill('not-found');await module.getByRole('heading',{name:'没有符合条件的素材'}).waitFor();
  await module.getByRole('button',{name:'清空素材',exact:true}).click();await module.getByRole('heading',{name:'选择店铺，再导入主图'}).waitFor();
  assert.equal(await module.locator('tbody tr').count(),0);
  fs.unlinkSync(path.join(directory,'SMALL_SKU.png'));await module.getByLabel('来源店铺',{exact:true}).selectOption('');await module.getByLabel('导入主图文件夹').setInputFiles(directory);await module.getByText('1 个 SKU · 2 个店铺任务',{exact:true}).waitFor();await module.getByRole('button',{name:'检查素材',exact:true}).click();await module.getByRole('button',{name:'搬运并保存草稿',exact:true}).click();await module.getByRole('heading',{name:'本批草稿'}).waitFor();assert.equal(writes.length,2);assert.ok(writes.every(x=>x==='/api/move/draft'));assert.deepEqual(errors,[]);
  console.log('PASS: page identity, empty state, no overlay/errors, real directory import, dedicated/shared images, small-image errors, filters/search, detail/record views, options, navigation retention, clear, desktop/mobile, dark/light; no remote mutations. Evidence: '+evidence);
 }finally{await browser.close();fs.rmSync(directory,{recursive:true,force:true});}
})().catch(error=>{console.error(error);process.exitCode=1;});
