import {useEffect,useRef,useState,type DragEvent} from 'react';
import {ArrowRightLeft,Check,ChevronDown,FolderOpen,ImagePlus,Info,Search,Trash2} from 'lucide-react';
import {api,message} from '../api/client';
import {moveStoreNumber,prepareMoveTasks,type MoveImage,type MoveStore} from '../move';
import {normalizeMoveImage} from '../moveImage';
import {moveStatus,type MoveBatch} from '../moveQueue';
import {discountPreview,validDiscountSettings,discountNeedsReview,pricingResultLabel,type DiscountSettings} from '../moveDiscount';
import '../move.css';

type LocalImage=MoveImage&{url:string;file:File;note?:string};
type Filter='all'|'ready'|'issues'|'running'|'done';
const filters:{id:Filter;label:string}[]=[{id:'all',label:'全部'},{id:'ready',label:'素材就绪'},{id:'issues',label:'需处理'},{id:'running',label:'处理中'},{id:'done',label:'已完成'}];
export default function UpSellerMove(){
 const [stores,setStores]=useState<MoveStore[]>([]),[loading,setLoading]=useState(true),[storeError,setStoreError]=useState('');
 const [targets,setTargets]=useState<string[]>([]),[source,setSource]=useState('');

 const [batch,setBatch]=useState<MoveBatch|null>(null),[independent,setIndependent]=useState(false),[dirty,setDirty]=useState(false);
 const results=Object.fromEntries((dirty?[]:batch?.tasks??[]).map(t=>[JSON.stringify([t.sku,t.target]),t]));
 const running=batch?.running??false;
 const [images,setImages]=useState<LocalImage[]>([]),[folder,setFolder]=useState(''),[busy,setBusy]=useState(false),[error,setError]=useState('');
 const locked=busy||running;
 const [discountSettings,setDiscountSettings]=useState<DiscountSettings>({preferential:false,mode:'Subtract',value:5});
 const discountValid=validDiscountSettings(discountSettings);
 const checked=true;
 const [changeImage,setChangeImage]=useState(true),[skuText,setSkuText]=useState('');
 const [dragging,setDragging]=useState(false);
 const importMode=useRef<'replace'|'append'>('replace');
 const [selected,setSelected]=useState(''),[filter,setFilter]=useState<Filter>('all'),[search,setSearch]=useState(''),[detail,setDetail]=useState<'content'|'logs'>('content');
 const lightbox=useRef<HTMLDialogElement>(null);
 const fileInput=useRef<HTMLInputElement>(null),urls=useRef<string[]>([]),mounted=useRef(true);
 useEffect(()=>{mounted.current=true;return()=>{mounted.current=false;urls.current.forEach(url=>URL.revokeObjectURL(url));};},[]);
 async function loadStores(){
  setLoading(true);setStoreError('');
  try{const data=await api<{id:string;idStr?:string;name:string}[]>('/move/stores');if(mounted.current)setStores(data.map(s=>({...s,id:s.idStr||String(s.id),number:moveStoreNumber(String(s.id),s.name)})));}
  catch(e){if(mounted.current)setStoreError(message(e));}
  finally{if(mounted.current)setLoading(false);}
 }
 async function refreshBatch(restore=false){const next=await api<MoveBatch>('/move/batch');if(!mounted.current)return;setBatch(next);if(restore&&next.id){setTargets([...new Set(next.tasks.map(t=>t.target))]);setChangeImage(next.tasks[0]?.changeImage!==false);setSource(next.source);setIndependent(next.independent);setDiscountSettings(next.discountSettings??{preferential:false,mode:'Subtract',value:5});setFolder('已恢复本机保存的素材');}}
 useEffect(()=>{void loadStores();void refreshBatch(true).catch(e=>setError(message(e)));const timer=setInterval(()=>void refreshBatch().catch(()=>{}),1500);return()=>clearInterval(timer);},[]);
 const destinations=stores.filter(s=>targets.includes(s.id));
 const localTasks=changeImage?prepareMoveTasks(images,destinations,stores):[...new Set(skuText.toUpperCase().split(/[\s,，;；]+/).filter(Boolean))].flatMap(sku=>destinations.map(store=>({id:JSON.stringify([sku,store.id]),sku,store,image:undefined,issues:/^[A-Z0-9_]{1,80}$/.test(sku)?[]:['SKU 格式无效']})));
 const tasks=(images.length||dirty||!changeImage&&skuText)?localTasks:(batch?.tasks??[]).map((t,index)=>({id:JSON.stringify([t.sku,t.target]),sku:t.sku,store:stores.find(s=>s.id===t.target)??{id:t.target,name:t.storeName,number:null},image:{index,name:t.imageName,size:0,width:0,height:0},issues:[]}));
 const restoredImages=(batch?.tasks??[]).map((t,index)=>({index,name:t.imageName,url:t.imageUrl,note:'已恢复本机缓存的处理后主图'}));
 const displayImages=images.length?images:restoredImages;
 const invalid=tasks.filter(t=>t.issues.length>0).length;
 const ready=checked?tasks.length-invalid:0;
 const shown=tasks.filter(t=>{const r=results[t.id];return (!search||t.sku.toLowerCase().includes(search.trim().toLowerCase()))&&(filter==='all'||filter==='ready'&&!t.issues.length&&(!r||['Pending','Paused'].includes(r.status))||filter==='issues'&&(t.issues.length>0||(r?.status==='Error'||discountNeedsReview(r?.discount)||r?.mainImage?.status==='NeedsReview'))||filter==='running'&&['Running','Publishing'].includes(r?.status)||filter==='done'&&r?.status==='Published');});
 const current=shown.find(t=>t.id===selected)??shown[0];
 const preview=current?.image?displayImages.find(i=>i.index===current.image?.index):undefined;
 const status=(issues:string[])=>!checked?'待检查':issues.length?'需处理':'素材就绪';
 function selectTargets(next:string[]){setDirty(true);setTargets(next);setFilter('all');setError('');}
 async function importImages(files:File[],mode:'replace'|'append'='replace'){
  if(!files.length)return;
  
  const pictures=files.filter(f=>/\.(png|jpe?g|webp|bmp)$/i.test(f.name));
  if(!pictures.length){setError('文件夹中没有 JPG、PNG、WebP 或 BMP 主图，请重新选择。');return;}
  if(pictures.reduce((n,f)=>n+f.size,mode==='append'?images.reduce((n,i)=>n+i.size,0):0)>85*1024*1024){setError('单批主图请控制在 85 MB 内，可分批导入。');return;}
  setBusy(true);setError('');const next:LocalImage[]=[];
  let previous=images;
  if(mode==='append'&&!previous.length&&batch?.id){try{const unique=new Map<string,LocalImage>();for(const task of batch.tasks){if(unique.has(task.imageName))continue;const response=await fetch(task.imageUrl);if(!response.ok)throw Error('缓存主图读取失败');const file=new File([await response.blob()],task.imageName,{type:'image/jpeg'});const bitmap=await createImageBitmap(file);const width=bitmap.width,height=bitmap.height;bitmap.close();const url=URL.createObjectURL(file);urls.current.push(url);unique.set(task.imageName,{index:unique.size,name:task.imageName,size:file.size,width,height,file,url,note:'已恢复缓存主图'});}previous=[...unique.values()];}catch(e){setError(message(e));setBusy(false);return;}}
  try{
   for(const [index,file] of pictures.entries()){
    const image:LocalImage={index:mode==='append'?Math.max(-1,...previous.map(i=>i.index))+1+index:index,name:file.name,size:file.size,width:0,height:0,url:'',file};
    if(file.size>20*1024*1024){image.error='图片超过 20 MB，请先缩小';next.push(image);continue;}
    try{const normalized=await normalizeMoveImage(file);image.file=normalized.file;image.width=normalized.width;image.height=normalized.height;image.size=normalized.file.size;image.note=normalized.note;image.url=URL.createObjectURL(normalized.file);}
    catch{image.error='图片无法读取，请重新导出为 JPG 或 PNG';}
    next.push(image);
   }
   if(!mounted.current){next.forEach(i=>i.url&&URL.revokeObjectURL(i.url));return;}
   if(mode==='replace'){urls.current.forEach(url=>URL.revokeObjectURL(url));setBatch(null);}
   urls.current=[...(mode==='append'?urls.current:[]),...next.map(i=>i.url).filter(Boolean)];
   setDirty(true);setImages(mode==='append'?[...previous,...next]:next);setFolder(mode==='append'?'多个主图文件夹':files[0].webkitRelativePath.split('/').slice(0,-1).join('/')||'所选主图');setFilter('all');setSelected('');setSearch('');
  }catch(e){next.forEach(i=>i.url&&URL.revokeObjectURL(i.url));setError(message(e));}
  finally{if(mounted.current)setBusy(false);}
 }
 function chooseImages(mode:'replace'|'append'){importMode.current=mode;fileInput.current?.click();}
 async function dropImages(event:DragEvent<HTMLElement>){
  event.preventDefault();setDragging(false);
  if(locked)return;
  if(!destinations.length){setError('请先选择目标店铺，再拖入主图文件夹。');return;}
  // Capture entries before awaiting: drag data is only available during the drop event.
  const entries=Array.from(event.dataTransfer.items).filter(i=>i.kind==='file').map(i=>i.webkitGetAsEntry());
  const fallback=Array.from(event.dataTransfer.files);
  async function read(entry:FileSystemEntry):Promise<File[]>{
   if(entry.isFile)return [await new Promise<File>((resolve,reject)=>(entry as FileSystemFileEntry).file(resolve,reject))];
   const reader=(entry as FileSystemDirectoryEntry).createReader();const files:File[]=[];
   while(true){const batch=await new Promise<FileSystemEntry[]>((resolve,reject)=>reader.readEntries(resolve,reject));if(!batch.length)break;for(const child of batch)files.push(...await read(child));}
   return files;
  }
  setBusy(true);setError('');
  try{const files:File[]=[];for(const entry of entries)if(entry)files.push(...await read(entry));await importImages(files.length?files:fallback,images.length?'append':'replace');}
  catch(e){setError(`无法读取拖入的文件夹：${message(e)}`);}
  finally{if(mounted.current)setBusy(false);}
 }
 async function command(action:'start'|'retry'|'pause'|'main-images'){
  setBusy(true);setError('');
  try{
   if(action==='start'&&(dirty||!batch?.id)){
    const form=new FormData(),files=new Map<number,string>();const entries=tasks.map((task,index)=>{if(!changeImage)return {sku:task.sku,target:task.store.id,storeName:task.store.name,imageName:'保留来源主图',fileKey:''};if(task.issues.length||!task.image)throw Error('请先处理素材问题。');const image=images.find(i=>i.index===task.image!.index);if(!image)throw Error('主图缺失，请重新选择。');let fileKey=files.get(image.index);if(!fileKey){fileKey=`image${index}`;files.set(image.index,fileKey);form.append(fileKey,image.file,image.file.name);}return {sku:task.sku,target:task.store.id,storeName:task.store.name,imageName:image.name,fileKey};});
    form.append('directPrice',String(!!discountSettings.directPrice));form.append('applyDiscount','true');form.append('preferential',String(discountSettings.preferential));form.append('preferentialMode',discountSettings.mode);form.append('preferentialValue',String(discountSettings.value));form.append('changeImage',String(changeImage));form.append('tasks',JSON.stringify(entries));form.append('source',source);form.append('independent',String(independent));
    setBatch(await api<MoveBatch>('/move/batch',{method:'POST',body:form}));setDirty(false);
   }
   setBatch(await api<MoveBatch>(`/move/batch/${action}`,{method:'POST'}));
  }catch(e){setError(message(e));}finally{setBusy(false);}
 }

 function clear(){setDirty(true);setBatch(null);urls.current.forEach(url=>URL.revokeObjectURL(url));urls.current=[];setImages([]);setFolder('');setSelected('');setFilter('all');setSearch('');setError('');}
 return <div className="upseller-move">
  <header className="page-header"><div><h1>UpSeller 搬运</h1><p>选择目标店铺，导入按 SKU 命名的主图，导入后即可开始搬运并发布。</p></div><span className="move-local-badge"><ArrowRightLeft size={15} aria-hidden="true"/>素材准备</span></header>
  <div className="move-connection-note" role="note"><Info size={18} aria-hidden="true"/><p>按精确 SKU 复制至目标店铺，生成 AI 标题、替换欢迎语和首图，设置优质刊登类型并保存草稿。保存核验后直接发布，并回查上架结果。</p></div>
  <section className="move-config" aria-labelledby="move-config-title">
   <h2 id="move-config-title">搬运配置</h2>
   {storeError&&<p className="warning-note" role="alert">{storeError} <button className="move-text-button" onClick={()=>void loadStores()}>重新读取店铺</button></p>}
   {!loading&&!storeError&&!stores.length&&<p className="warning-note" role="status">尚未配置 UpSeller 店铺，请先到「连接设置」配置数据源。</p>}
   <div className="move-fields">
    <div className="move-field"><span id="move-target-label">目标店铺</span><details className="move-store-select"><summary aria-labelledby="move-target-label move-target-value"><span id="move-target-value">{loading?'正在读取店铺…':destinations.length?`已选 ${destinations.length} 家店铺`:'请选择目标店铺'}</span><ChevronDown size={15} aria-hidden="true"/></summary><div className="move-store-menu"><div className="move-store-tools"><button onClick={()=>selectTargets(stores.map(s=>s.id))} disabled={locked||!stores.length}>全选</button><button onClick={()=>selectTargets([])} disabled={locked||!targets.length}>清空</button></div>{stores.map(s=><label key={s.id}><input type="checkbox" checked={targets.includes(s.id)} disabled={locked} onChange={e=>selectTargets(e.target.checked?[...targets,s.id]:targets.filter(id=>id!==s.id))}/>{s.name}</label>)}{!stores.length&&<p>{loading?'正在读取…':'暂无可选店铺'}</p>}</div></details></div>
    <label className="move-field">来源店铺<select aria-label="来源店铺" value={source} disabled={locked||loading||!stores.length} onChange={e=>{setSource(e.target.value);setDirty(true);}}><option value="">自动匹配其他店铺</option>{stores.map(s=><option key={s.id} value={s.id}>{s.name}</option>)}</select></label>

   </div>
   {destinations.length>0&&<p className="move-selected-stores">目标：{destinations.map(s=>s.name).join('、')}</p>}
   <div className="move-options"><label><input type="checkbox" checked={changeImage} disabled={locked} onChange={e=>{setChangeImage(e.target.checked);setDirty(true);}}/>更改主图</label>{!changeImage&&<label className="move-field">SKU（空格或换行分隔）<textarea aria-label="搬运 SKU" value={skuText} disabled={locked} onChange={e=>{setSkuText(e.target.value);setDirty(true);}}/></label>}<label><input type="checkbox" checked={independent} disabled={locked} onChange={e=>{setIndependent(e.target.checked);setDirty(true);}}/>拆为独立 SKU</label><details className="move-rules"><summary>命名与搬运规则</summary><p>通用图：NW260305NY.png。店铺专用图：NW260305NY1.png（店铺 1）。专用图优先；每个 SKU、每家店铺仅保留一张主图。图片自动转 JPEG、压缩；不足 800 × 800 时添加白边，不拉伸或裁切商品。含店铺编号的图片须对应所选目标店铺。</p><p>按来源中的精确 SKU 创建草稿。来源商品按精确 SKU 匹配；多变体按精确 SKU 分配各自主图，未提供新图的变体保留原图；按实际复制范围核验；勾选独立 SKU 时仅保留匹配的子商品。</p></details></div>
  </section>
  <section className="move-config move-discount-config" aria-labelledby="move-discount-title"><h2 id="move-discount-title">发布后价格</h2><p className="move-discount-help">{discountSettings.directPrice?'新店铺模式：发布后直接把原价设为来源折扣价或优惠计算结果，不创建折扣活动，无14天到期时间。':'普通店铺模式：发布后添加来源折扣价，有效期「未来14天」（今天起，共14天），标价不变。'} 来源无折扣价时跳过并提示。</p><label className="move-discount-toggle"><input type="checkbox" checked={!!discountSettings.directPrice} disabled={locked} onChange={e=>{setDiscountSettings(d=>({...d,directPrice:e.target.checked}));setDirty(true);}}/>新店铺：直接改原价</label><label className="move-discount-toggle"><input type="checkbox" checked={discountSettings.preferential} disabled={locked} onChange={e=>{setDiscountSettings(d=>({...d,preferential:e.target.checked,mode:d.mode==='None'?'Subtract':d.mode,value:d.value||5}));setDirty(true);}}/>优惠价格</label>{discountSettings.preferential&&<div className="move-discount-fields"><label className="move-field">优惠方式<select aria-label="优惠方式" value={discountSettings.mode} disabled={locked} onChange={e=>{setDiscountSettings(d=>({...d,mode:e.target.value as DiscountSettings['mode'],value:e.target.value==='Percent'?90:5}));setDirty(true);}}><option value="Subtract">来源折扣价 − 固定金额</option><option value="Percent">来源折扣价 × 百分比</option></select></label><label className="move-field">{discountSettings.mode==='Percent'?'百分比（%）':'减免金额（R$）'}<input type="number" aria-label="优惠数值" min="0.01" max={discountSettings.mode==='Percent'?100:undefined} step="0.01" disabled={locked} value={Number.isFinite(discountSettings.value)?discountSettings.value:''} onChange={e=>{setDiscountSettings(d=>({...d,value:e.target.value===''?NaN:Number(e.target.value)}));setDirty(true);}}/></label><p className="move-discount-example">示例：来源折扣价 R$40 → {discountPreview(40,discountSettings)==null?'无效优惠结果':`R$${discountPreview(40,discountSettings)!.toFixed(2)}`}；实际按每个 SKU 的来源折扣价计算。</p></div>}{!discountValid&&<p className="warning-note" role="alert">请输入有效优惠数值；百分比须大于0且不超过100。</p>}</section>
  <input ref={fileInput} type="file" multiple accept="image/png,image/jpeg" {...{webkitdirectory:''}} hidden aria-label="导入主图文件夹" onChange={e=>{const files=Array.from(e.target.files??[]);e.target.value='';void importImages(files,importMode.current);}}/>
  {error&&<p className="warning-note move-import-error" role="alert">{error}</p>}
  <div className="move-workspace">
   <section className={`move-queue${dragging?' move-dragging':''}`} aria-labelledby="move-queue-title" onDragOver={e=>{e.preventDefault();e.dataTransfer.dropEffect=locked?'none':'copy';if(!locked)setDragging(true);}} onDragLeave={e=>{if(!e.currentTarget.contains(e.relatedTarget as Node|null))setDragging(false);}} onDrop={e=>void dropImages(e)}><div className="move-section-heading"><div><h2 id="move-queue-title">商品队列</h2><p>{tasks.length?`${new Set(tasks.map(t=>t.sku)).size} 个 SKU · ${tasks.length} 个店铺任务`:'等待拖入主图文件夹'}</p>{folder&&<p title={folder}>{folder}</p>}</div><div className="button-row move-import-buttons"><button className="button" disabled={locked||!destinations.length} onClick={()=>chooseImages('replace')}><FolderOpen size={15} aria-hidden="true"/>{tasks.length?'重新选择':'选择文件夹'}</button>{tasks.length>0&&<button className="button" disabled={locked||!destinations.length} onClick={()=>chooseImages('append')}><ImagePlus size={15} aria-hidden="true"/>新增主图</button>}<button className="button" disabled={locked||!tasks.length} onClick={clear}><Trash2 size={15} aria-hidden="true"/>清空素材</button></div></div>
    <div className="move-queue-tools"><div className="move-filters" role="group" aria-label="筛选素材状态">{filters.map(f=><button key={f.id} aria-pressed={filter===f.id} onClick={()=>setFilter(f.id)}>{f.label}{f.id==='issues'&&(invalid+Object.values(results).filter(r=>(r.status==='Error'||discountNeedsReview(r.discount)||r.mainImage?.status==='NeedsReview')).length)>0?` ${invalid+Object.values(results).filter(r=>(r.status==='Error'||discountNeedsReview(r.discount)||r.mainImage?.status==='NeedsReview')).length}`:''}</button>)}</div><label className="move-search"><Search size={16} aria-hidden="true"/><input aria-label="搜索搬运 SKU" value={search} onChange={e=>setSearch(e.target.value)} placeholder="搜索 SKU"/></label></div>
    <div className="move-table-scroll" role="region" aria-label="商品素材清单" tabIndex={0}><table><thead><tr><th>主图</th><th>SKU / 目标店铺</th><th>来源</th><th>状态</th></tr></thead><tbody>{shown.map(t=>{const img=t.image?displayImages.find(i=>i.index===t.image?.index):null;return <tr key={t.id} className={current?.id===t.id?'move-row-selected':''}><td>{img?.url?<img className="move-thumbnail" src={img.url} alt={`${t.sku} 主图`} loading="lazy"/>:<span className="move-thumbnail move-thumbnail-empty"><ImagePlus size={20} aria-hidden="true"/></span>}</td><td><button className="move-task-button" onClick={()=>setSelected(t.id)} aria-pressed={current?.id===t.id}><strong>{t.sku}</strong><span>{t.store.name}</span></button></td><td>{results[t.id]?.source?.name||(source?stores.find(s=>s.id===source)?.name:'自动匹配')}<small className="move-source-pending">{results[t.id]?.step||'尚未匹配'}</small></td><td><span className={`move-task-status ${checked?(t.issues.length?'issue':'ready'):''}`}>{checked&&!t.issues.length&&<Check size={13} aria-hidden="true"/>}{results[t.id]?`${moveStatus[results[t.id].status]||results[t.id].status}${results[t.id].mainImage?.status==='NeedsReview'?' · 主图需处理':''}${results[t.id].discount?` · ${pricingResultLabel(results[t.id].discount!)}`:''}`:status(t.issues)}</span></td></tr>})}</tbody></table></div>
    {!shown.length&&<div className="move-empty"><ImagePlus size={30} strokeWidth={1.5} aria-hidden="true"/><h3>{tasks.length?'没有符合条件的素材':destinations.length?'拖入主图文件夹':'选择店铺，再拖入主图'}</h3><p>{tasks.length?'调整搜索内容或切换状态查看。':'将文件夹拖到此区域，或点击下方按钮选择。导入后自动按 SKU 匹配店铺。'}</p>{!tasks.length&&<button className="button" disabled={!destinations.length||busy} onClick={()=>chooseImages('replace')}>选择主图文件夹</button>}</div>}
    <p className="move-queue-note">{checked?`${ready} 项素材就绪${invalid?`，${invalid} 项需处理`:''}。执行前会核对目标在线商品和已有草稿。`:'专用主图优先于通用图；导入后即可开始搬运并发布。'}</p>
   </section>
   <aside className="move-detail" aria-labelledby="move-detail-title"><div className="move-section-heading"><div><h2 id="move-detail-title">商品详情</h2><p>{current?`${current.sku} · ${current.store.name}`:'选择队列中的商品查看'}</p></div></div>
    {!current?<div className="move-empty"><Info size={28} strokeWidth={1.5} aria-hidden="true"/><h3>逐条核对主图与配置</h3><p>导入后，在这里预览主图、检查结果及搬运设置。</p></div>:<>
     <div className="move-preview-card"><button className="move-preview" disabled={!preview?.url} onClick={()=>lightbox.current?.showModal()} aria-label="放大查看完整主图">{preview?.url?<img src={preview.url} alt={`${current.sku} 新主图预览`}/>:<span>暂无主图</span>}</button><div className="move-preview-meta"><strong>{current.image?.name??'未找到主图'}</strong><span>替换首图 · 点击图片放大</span><p>{preview?.note}</p></div></div><dialog ref={lightbox} className="move-lightbox"><div><strong>{current.sku} · 完整主图</strong><button className="button" onClick={()=>lightbox.current?.close()}>关闭预览</button></div>{preview?.url&&<img src={preview.url} alt="完整主图"/>}</dialog>
     <div className="move-detail-switch" role="group" aria-label="详情视图"><button aria-pressed={detail==='content'} onClick={()=>setDetail('content')}>内容预览</button><button aria-pressed={detail==='logs'} onClick={()=>setDetail('logs')}>处理记录</button></div>
     {detail==='logs'?<div className="move-local-log">{results[current.id]?.logs.length?results[current.id].logs.map((log,index)=><p key={index}><time>{new Date(log.time).toLocaleTimeString('zh-CN',{hour12:false})}</time> · {log.message}</p>):<p>主图已处理，尚未执行搬运。</p>}{results[current.id]?.error&&<p role="alert">{results[current.id].error}</p>}</div>:<>
      {checked&&current.issues.length>0&&<ul className="move-issues" aria-label="素材问题">{current.issues.map(issue=><li key={issue}>{issue}</li>)}</ul>}
      <dl className="move-detail-list"><div><dt>主图文件</dt><dd>{current.image?.name??'未找到匹配主图'}{current.image&&<small>{current.image.width} × {current.image.height} px · {(current.image.size/1024/1024).toFixed(2)} MB</small>}</dd></div><div><dt>标题与描述</dt><dd className="move-muted">{results[current.id]?.title||'保存时由 UpSeller AI 生成标题，描述仅替换欢迎语'}</dd></div><div><dt>首图替换</dt><dd>{changeImage?'替换第一张，其余图片保留':'保留来源全部图片'}{results[current.id]?.mainImage&&<p>{results[current.id].mainImage!.message}</p>}</dd></div><div><dt>变体处理</dt><dd>{independent?'仅保留精确匹配的子 SKU':'多变体按 SKU 绑定各自主图，逐项核验'}</dd></div><div><dt>商品类型</dt><dd className="move-muted">UP 商品；其他商品类型需核对后处理</dd></div><div><dt>发布后价格</dt><dd>{results[current.id]?.discount?<><strong>{pricingResultLabel(results[current.id].discount!)}</strong><p>{results[current.id].discount!.message}</p>{results[current.id].discount!.dealPrice!=null&&<p>来源 R${results[current.id].discount!.sourcePrice?.toFixed(2)} → R${results[current.id].discount!.dealPrice?.toFixed(2)}{results[current.id].discount!.mode!=='DirectPrice'&&<><br/>{results[current.id].discount!.startDate} 至 {results[current.id].discount!.endDate}</>}</p>}</>:batch?.id&&!dirty&&!batch.applyDiscount?'此历史批次未启用折扣':discountSettings.directPrice?'发布成功后直接设置原价，无活动到期时间':'发布成功后添加来源折扣价，未来14天'}</dd></div></dl>
      {results[current.id]?.error&&<p className="move-issues" role="alert">{results[current.id].error}</p>}
      {Object.entries(results[current.id]?.descriptions??{}).map(([sku,description])=><details className="move-actual-description" key={sku}><summary>{sku} · 完整描述与目标欢迎语</summary><pre>{description}</pre></details>)}
     </>}
    </>}
   </aside>
  </div>
  <footer className="move-action-bar"><div role="status"><strong>{running?(batch?.pauseRequested?'当前操作结束后暂停':'后台搬运中，可切换页面'):busy?'正在处理，请稍候…':invalid?'有素材需要处理':'素材已就绪'}</strong><p>{batch?.id&&!dirty?'队列与素材已保存，刷新可恢复。':'开始时将保存本批素材与任务。'} {batch?.syncStatus&&<span> · {batch.syncStatus}{batch.syncError?`：${batch.syncError}`:""}</span>} 已发布 {Object.values(results).filter(r=>r.status==='Published').length} / {tasks.length}{Object.values(results).some(r=>discountNeedsReview(r.discount))&&<span> · 折扣待处理 {Object.values(results).filter(r=>discountNeedsReview(r.discount)).length}</span>}</p></div><div className="button-row"><button className="button" disabled={locked||dirty||!batch?.tasks.some(t=>t.status==='Published'&&t.changeImage)} onClick={()=>void command('main-images')}>核验本批主图</button>{running?<button className="button" disabled={busy||batch?.pauseRequested} onClick={()=>void command('pause')}>暂停搬运</button>:<><button className="button" disabled={busy||dirty||!Object.values(results).some(r=>r.status==='Error'||r.status==='Publishing'||discountNeedsReview(r.discount)||r.mainImage?.status==='NeedsReview')} onClick={()=>void command('retry')}>重试失败项 / 回查发布</button><button className="button primary" disabled={busy||!discountValid||!tasks.length||invalid>0||(!dirty&&!!batch?.id&&!batch.tasks.some(t=>t.status==='Pending'||t.status==='Paused'))} onClick={()=>void command('start')} aria-describedby="move-publish-note">{busy?'正在处理…':!dirty&&batch?.tasks.some(t=>t.status==='Paused')?'继续搬运并发布':'开始搬运并发布'}</button></>}</div><progress className="move-progress" max={Math.max(1,tasks.length)} value={Object.values(results).filter(r=>r.status==='Published').length} aria-label="搬运发布进度"/><span id="move-publish-note" className="move-publish-note">会直接发布至所选店铺；结果不明时仅回查，避免重复提交</span></footer>
  {Object.values(results).some(r=>r.draftId)&&<section className="move-config"><h2>本批商品</h2>{Object.entries(results).filter(([,r])=>r.draftId).map(([key,r])=><p key={key}><a href={`https://app.upseller.com/products/mercado/up-edit/${encodeURIComponent(r.draftId)}?dataType=2`} target="_blank" rel="noreferrer">{r.title} · 查看商品</a></p>)}</section>}

 </div>;
}
