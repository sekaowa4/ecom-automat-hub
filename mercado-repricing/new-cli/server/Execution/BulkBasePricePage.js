async a => {
 const origin='https://vendedores.mercadolivre.com.br',text=e=>e?.innerText?.trim()??'';
 const shown=e=>!!e?.getClientRects().length&&getComputedStyle(e).visibility!=='hidden';
 const fail=message=>{throw Error('REPRICING_GUARD:'+message)};
 const pending=reason=>({ready:false,reason});
 const click=(element,count=1,ready=false)=>{
  if(a.domClick){
   if(!shown(element)||!element.isConnected||element.closest(':disabled,[aria-disabled="true"],[inert]'))return pending('批量编辑控件不可用');
   if(count===2)element.dispatchEvent(new MouseEvent('dblclick',{bubbles:true,detail:2}));else element.click();
   return {ready,clicked:true};
  }
  element.scrollIntoView({block:'nearest',inline:'nearest'});
  const box=element.getBoundingClientRect(),x=box.left+box.width/2,y=box.top+box.height/2;
  if(!element.contains(document.elementFromPoint(x,y)))return pending('批量编辑控件被遮挡');
  return {ready,click:{x,y,count}};
 };
 const money=value=>/^R\$\s*(\d{1,3}(?:\.\d{3})+|\d+)(?:,(\d{2}))?$/.test(value)?Number(value.replace(/^R\$\s*/,'').replaceAll('.','').replace(',','.')):null;
 const label=e=>e.getAttribute('aria-label')||(e.getAttribute('aria-labelledby')||'').split(/\s+/).map(id=>text(document.getElementById(id))).join(' ').trim()||text(e);
 const button=(root,re)=>[...root.querySelectorAll('button')].filter(e=>shown(e)&&re.test(label(e)));
 if(location.origin!==origin||document.readyState==='loading')return pending('等待页面');
 if(a.action==='enter'){
  if(/^\/anuncios\/editor-massivo\/[\w-]+$/.test(location.pathname))return {ready:true};
  if(!['/anuncios','/anuncios/lista'].includes(location.pathname)||new URL(location.href).searchParams.get('search')!==a.sku)return pending('等待商品管理搜索');
  const editor=/^(在批量编辑器中修改|Editar no editor em massa|Modificar no editor em massa)$/i;
  const tool=button(document,editor);
  if(tool.length!==1)return pending('等待批量编辑入口');
  const menus=[...document.querySelectorAll('[role="dialog"]')].filter(e=>shown(e)&&editor.test(e.getAttribute('aria-label')||''));
  if(!menus.length){if(tool[0].getAttribute('aria-expanded')==='false')tool[0].click();return pending('等待价格菜单');}
  if(menus.length!==1)fail('批量编辑菜单不唯一');
  const price=button(menus[0],/^(价格与自动化|Preços e automação|Preços e automatização)$/i);
  if(price.length!==1)return pending('等待价格与自动化入口');
  if(!document.documentElement.dataset.repricingBulkNavigation){const next=click(price[0]);if(next.click||next.clicked)document.documentElement.dataset.repricingBulkNavigation='1';return next;}
  return pending('等待批量编辑器跳转');
 }
 if(a.action==='settle'){
  if(!location.pathname.startsWith('/anuncios/editor-massivo/'))return location.pathname.startsWith('/anuncios')?{ready:true}:pending('等待保存后的商品页');
  const save=button(document,/^(保存|Salvar)$/i);
  const busy=document.querySelector('.sc-bulk-button[aria-busy="true"],.sc-bulk-button[data-andes-state="loading"]');
  if(save.length!==1||!save[0].disabled||busy)return pending('等待平台完成保存');
  const since=Number(document.documentElement.dataset.repricingBulkSettledAt);
  if(!Number.isFinite(since)){document.documentElement.dataset.repricingBulkSettledAt=String(performance.now());return pending('等待保存状态稳定');}
  return {ready:performance.now()-since>=750};
 }
 if(!/^\/anuncios\/editor-massivo\/[\w-]+$/.test(location.pathname)||!/^\d{1,30}$/.test(a.itemId))fail('批量编辑页或商品编号不符');
 const search=[...document.querySelectorAll('input[placeholder]')].filter(e=>shown(e)&&/SKU/i.test(e.placeholder)&&/通用编码|universal/i.test(e.placeholder));
 if(search.length!==1||search[0].value.trim().toUpperCase()!==a.sku.toUpperCase())return pending('批量编辑器未确认目标 SKU 搜索');
 const rows=[...document.querySelectorAll('.public_fixedDataTable_bodyRow .fixedDataTableRowLayout_body')];
 const visibleId=row=>[...row.querySelectorAll('.sc-copyable-element__text')].map(e=>e.textContent.trim());
 const matched=rows.filter(row=>visibleId(row).includes('#'+a.itemId));
 if(matched.length>1)fail('批量编辑器子商品编号不唯一');
 if(!matched.length){
  const closed=rows.flatMap(r=>[...r.querySelectorAll('.sc-bulk-cell__variation__chevron-container')]).filter(e=>shown(e)&&e.querySelector('.sc-chevron--down'));
  if(closed.length===1&&!closed[0].dataset.repricingBulkExpanded){const action=click(closed[0]);if(action.click||action.clicked)closed[0].dataset.repricingBulkExpanded='1';return action;}
  return pending('等待精确商品行展开');
 }
 const row=matched[0],cells=[...row.querySelectorAll('.sc-bulk-cell__number-unit')].filter(shown);
 const cell=cells[0];
 if(!cell||cell.classList.contains('sc-bulk-cell__number-unit__tiered'))fail('批量编辑器未确认主价格列');
 const current=money(text(cell));
 if(a.action==='verify')return current===null?pending('等待主价格读取'):{ready:true,reached:current===a.target};
 const save=button(document,/^(保存|Salvar)$/i);
 if(save.length!==1)fail('批量编辑器保存入口不唯一');
 if(a.action==='inspect'){
  if(current===null)return pending('等待主价格读取');
  if(current!==a.basePrice)fail('批量编辑器原价已变化');
  if(!save[0].disabled)fail('批量编辑器已有未保存的改动');
  return {ready:true,url:location.href};
 }
 if(a.action==='edit'){
  if(current!==a.basePrice||!save[0].disabled)fail('批量编辑前原价或保存状态已变化');
  const price=cell.querySelector('.sc-bulk-cell__readMode span');
  return price?click(price,2,true):pending('等待可编辑的主价格');
 }
 if(a.action==='draft'){
  const fields=cell.querySelectorAll('input');
  if(fields.length!==1)return pending('等待原价输入框');
  const input=fields[0];
  if(money('R$ '+input.value)!==a.basePrice)fail('批量编辑器输入框初始原价不符');
  if(document.activeElement!==input)input.focus();
  if(document.activeElement!==input)fail('批量编辑器价格输入框未聚焦');
  input.select();
  return {ready:true,insert:a.target.toFixed(2).replace('.',',')};
 }
 if(a.action==='check'||a.action==='save'){
  if(current!==a.target||save[0].disabled)return pending('等待目标价和保存按钮就绪');
  return a.action==='save'?click(save[0],1,true):{ready:true};
 }
 fail('未知批量编辑操作');
}
