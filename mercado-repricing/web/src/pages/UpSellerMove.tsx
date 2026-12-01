import {useEffect,useRef,useState,type ChangeEvent} from 'react';
import {ArrowRightLeft,Check,ChevronDown,FolderOpen,ImagePlus,Info,RotateCw,Search,Trash2} from 'lucide-react';
import {api,message} from '../api/client';
import {moveStoreNumber,prepareMoveTasks,type MoveImage,type MoveStore} from '../move';
import '../move.css';

type LocalImage=MoveImage&{url:string};
type Filter='all'|'pending'|'ready'|'issues';
const filters:{id:Filter;label:string}[]=[{id:'all',label:'全部'},{id:'pending',label:'待检查'},{id:'ready',label:'素材就绪'},{id:'issues',label:'需处理'}];
export default function UpSellerMove(){
 const [stores,setStores]=useState<MoveStore[]>([]),[loading,setLoading]=useState(true),[storeError,setStoreError]=useState('');
 const [targets,setTargets]=useState<string[]>([]),[source,setSource]=useState('');

 const [results,setResults]=useState<Record<string,{draftId:string;title:string;status:string;error?:string}>>({});
 const [remoteHistory,setRemoteHistory]=useState<{sku:string;draftId:string;status:string;error:string;shopId:string}[]>([]);
 const [images,setImages]=useState<LocalImage[]>([]),[folder,setFolder]=useState(''),[busy,setBusy]=useState(false),[error,setError]=useState('');
 const [checked,setChecked]=useState(false),[selected,setSelected]=useState(''),[filter,setFilter]=useState<Filter>('all'),[search,setSearch]=useState(''),[detail,setDetail]=useState<'content'|'logs'>('content');
 const fileInput=useRef<HTMLInputElement>(null),urls=useRef<string[]>([]),mounted=useRef(true);
 useEffect(()=>{mounted.current=true;return()=>{mounted.current=false;urls.current.forEach(url=>URL.revokeObjectURL(url));};},[]);
 async function loadStores(){
  setLoading(true);setStoreError('');
  try{const data=await api<{id:string;idStr?:string;name:string}[]>('/move/stores');if(mounted.current)setStores(data.map(s=>({...s,id:s.idStr||String(s.id),number:moveStoreNumber(String(s.id),s.name)})));}
  catch(e){if(mounted.current)setStoreError(message(e));}
  finally{if(mounted.current)setLoading(false);}
 }
 useEffect(()=>{void loadStores();void api<typeof remoteHistory>('/move/history').then(setRemoteHistory).catch(()=>{});},[]);
 const destinations=stores.filter(s=>targets.includes(s.id));
 const tasks=prepareMoveTasks(images,destinations,stores);
 const invalid=tasks.filter(t=>t.issues.length>0).length;
 const ready=checked?tasks.length-invalid:0;
 const shown=tasks.filter(t=>(!search||t.sku.toLowerCase().includes(search.trim().toLowerCase()))&&(filter==='all'||filter==='pending'&&!checked||filter==='ready'&&checked&&!t.issues.length||filter==='issues'&&checked&&t.issues.length>0));
 const current=shown.find(t=>t.id===selected)??shown[0];
 const preview=current?.image?images.find(i=>i.index===current.image?.index):undefined;
 const status=(issues:string[])=>!checked?'待检查':issues.length?'需处理':'素材就绪';
 function selectTargets(next:string[]){setTargets(next);setChecked(false);setFilter('all');setError('');}
 async function importImages(event:ChangeEvent<HTMLInputElement>){
  const files=Array.from(event.target.files??[]);event.target.value='';if(!files.length)return;
  const pictures=files.filter(f=>/\.(png|jpe?g)$/i.test(f.name));
  if(!pictures.length){setError('文件夹中没有 JPG 或 PNG 主图，请重新选择。');return;}
  if(pictures.reduce((n,f)=>n+f.size,0)>85*1024*1024){setError('单批主图请控制在 85 MB 内，可分批导入。');return;}
  setBusy(true);setError('');const next:LocalImage[]=[];
  try{
   for(const [index,file] of pictures.entries()){
    const image:LocalImage={index,name:file.name,size:file.size,width:0,height:0,url:''};
    if(file.size>20*1024*1024){image.error='图片超过 20 MB，请先缩小';next.push(image);continue;}
    try{const bitmap=await createImageBitmap(file);image.width=bitmap.width;image.height=bitmap.height;bitmap.close();image.url=URL.createObjectURL(file);}
    catch{image.error='图片无法读取，请重新导出为 JPG 或 PNG';}
    next.push(image);
   }
   if(!mounted.current){next.forEach(i=>i.url&&URL.revokeObjectURL(i.url));return;}
   urls.current.forEach(url=>URL.revokeObjectURL(url));urls.current=next.map(i=>i.url).filter(Boolean);
   setImages(next);setFolder(files[0].webkitRelativePath.split('/').slice(0,-1).join('/')||'所选主图');setChecked(false);setFilter('all');setSelected('');setSearch('');
  }catch(e){next.forEach(i=>i.url&&URL.revokeObjectURL(i.url));setError(message(e));}
  finally{if(mounted.current)setBusy(false);}
 }
 async function saveDrafts(){
  setBusy(true);setError('');
  try{for(const task of tasks){
   if(task.issues.length||!task.image)throw Error('请先处理素材问题。');
   const image=images.find(i=>i.index===task.image!.index);if(!image?.url)throw Error('主图无法读取，请重新导入。');
   let blob=await fetch(image.url).then(r=>r.blob());
   if(blob.size>2*1024*1024){const bitmap=await createImageBitmap(blob);try{const canvas=document.createElement('canvas'),scale=Math.min(1,1600/Math.max(bitmap.width,bitmap.height));canvas.width=Math.round(bitmap.width*scale);canvas.height=Math.round(bitmap.height*scale);const ctx=canvas.getContext('2d');if(!ctx)throw Error('无法压缩主图。');ctx.fillStyle='#fff';ctx.fillRect(0,0,canvas.width,canvas.height);ctx.drawImage(bitmap,0,0,canvas.width,canvas.height);for(const quality of [.9,.8,.7,.6]){blob=await new Promise<Blob>((resolve,reject)=>canvas.toBlob(b=>b?resolve(b):reject(Error('主图压缩失败。')),'image/jpeg',quality));if(blob.size<=2*1024*1024)break;}if(blob.size>2*1024*1024)throw Error('主图压缩后仍超过 2 MB，请缩小图片。');}finally{bitmap.close();}}
   const form=new FormData();form.append('sku',task.sku);form.append('target',task.store.id);form.append('source',source);form.append('image',blob,blob.type==='image/jpeg'?image.name.replace(/\.[^.]+$/,'.jpg'):image.name);
   try{const result=await api<{draftId:string;title:string;status:string}>('/move/draft',{method:'POST',body:form});setResults(r=>({...r,[task.id]:result}));}
   catch(e){setResults(r=>({...r,[task.id]:{draftId:'',title:'',status:'NeedsReview',error:message(e)}}));throw e;}
  }}catch(e){setError(message(e));}finally{setBusy(false);void api<typeof remoteHistory>('/move/history').then(setRemoteHistory).catch(()=>{});}
 }
 function clear(){urls.current.forEach(url=>URL.revokeObjectURL(url));urls.current=[];setImages([]);setFolder('');setChecked(false);setSelected('');setFilter('all');setSearch('');setError('');}
 return <div className="upseller-move">
  <header className="page-header"><div><h1>UpSeller 搬运</h1><p>选择目标店铺，导入按 SKU 命名的主图，逐条检查搬运素材。</p></div><span className="move-local-badge"><ArrowRightLeft size={15} aria-hidden="true"/>素材准备</span></header>
  <div className="move-connection-note" role="note"><Info size={18} aria-hidden="true"/><p>按精确 SKU 复制至目标店铺，生成 AI 标题、替换欢迎语和首图，设置优质刊登类型并保存草稿。此操作不发布。</p></div>
  <section className="move-config" aria-labelledby="move-config-title">
   <h2 id="move-config-title">搬运配置</h2>
   {storeError&&<p className="warning-note" role="alert">{storeError} <button className="move-text-button" onClick={()=>void loadStores()}>重新读取店铺</button></p>}
   {!loading&&!storeError&&!stores.length&&<p className="warning-note" role="status">尚未配置 UpSeller 店铺，请先到「连接设置」配置数据源。</p>}
   <div className="move-fields">
    <div className="move-field"><span id="move-target-label">目标店铺</span><details className="move-store-select"><summary aria-labelledby="move-target-label move-target-value"><span id="move-target-value">{loading?'正在读取店铺…':destinations.length?`已选 ${destinations.length} 家店铺`:'请选择目标店铺'}</span><ChevronDown size={15} aria-hidden="true"/></summary><div className="move-store-menu"><div className="move-store-tools"><button onClick={()=>selectTargets(stores.map(s=>s.id))} disabled={busy||!stores.length}>全选</button><button onClick={()=>selectTargets([])} disabled={busy||!targets.length}>清空</button></div>{stores.map(s=><label key={s.id}><input type="checkbox" checked={targets.includes(s.id)} disabled={busy} onChange={e=>selectTargets(e.target.checked?[...targets,s.id]:targets.filter(id=>id!==s.id))}/>{s.name}</label>)}{!stores.length&&<p>{loading?'正在读取…':'暂无可选店铺'}</p>}</div></details></div>
    <label className="move-field">来源店铺<select aria-label="来源店铺" value={source} disabled={busy||loading||!stores.length} onChange={e=>setSource(e.target.value)}><option value="">自动匹配其他店铺</option>{stores.map(s=><option key={s.id} value={s.id}>{s.name}</option>)}</select></label>
    <div className="move-field move-folder-field"><span>主图文件夹</span><div className="move-folder-control"><span title={folder}>{folder||'选择按 SKU 命名的 JPG / PNG 主图'}</span><button className="button" disabled={busy||!destinations.length} onClick={()=>fileInput.current?.click()}><FolderOpen size={16} aria-hidden="true"/>{busy?'正在读取…':'选择文件夹'}</button></div><input ref={fileInput} type="file" multiple accept="image/png,image/jpeg" {...{webkitdirectory:''}} hidden aria-label="导入主图文件夹" onChange={e=>void importImages(e)}/></div>
   </div>
   {destinations.length>0&&<p className="move-selected-stores">目标：{destinations.map(s=>s.name).join('、')}</p>}
   <div className="move-options"><details className="move-rules"><summary>命名与搬运规则</summary><p>通用图：NW260305NY.png。店铺专用图：NW260305NY1.png（店铺 1）。专用图优先；每个 SKU、每家店铺仅保留一张主图。图片至少 800 × 800 像素。含店铺编号的图片须对应所选目标店铺。</p><p>按来源中的精确 SKU 创建草稿。来源商品按精确 SKU 匹配；遇到其他变体或身份不明时停止并提示核对。</p></details></div>
  </section>
  {error&&<p className="warning-note move-import-error" role="alert">{error}</p>}
  <div className="move-workspace">
   <section className="move-queue" aria-labelledby="move-queue-title"><div className="move-section-heading"><div><h2 id="move-queue-title">商品队列</h2><p>{tasks.length?`${new Set(tasks.map(t=>t.sku)).size} 个 SKU · ${tasks.length} 个店铺任务`:'等待导入主图'}</p></div><button className="button" disabled={busy||!images.length} onClick={clear}><Trash2 size={15} aria-hidden="true"/>清空素材</button></div>
    <div className="move-queue-tools"><div className="move-filters" role="group" aria-label="筛选素材状态">{filters.map(f=><button key={f.id} aria-pressed={filter===f.id} onClick={()=>setFilter(f.id)}>{f.label}{f.id==='issues'&&checked&&invalid>0?` ${invalid}`:''}</button>)}</div><label className="move-search"><Search size={16} aria-hidden="true"/><input aria-label="搜索搬运 SKU" value={search} onChange={e=>setSearch(e.target.value)} placeholder="搜索 SKU"/></label></div>
    <div className="move-table-scroll" role="region" aria-label="商品素材清单" tabIndex={0}><table><thead><tr><th>主图</th><th>SKU / 目标店铺</th><th>来源</th><th>状态</th></tr></thead><tbody>{shown.map(t=>{const img=t.image?images.find(i=>i.index===t.image?.index):null;return <tr key={t.id} className={current?.id===t.id?'move-row-selected':''}><td>{img?.url?<img className="move-thumbnail" src={img.url} alt={`${t.sku} 主图`} loading="lazy"/>:<span className="move-thumbnail move-thumbnail-empty"><ImagePlus size={20} aria-hidden="true"/></span>}</td><td><button className="move-task-button" onClick={()=>setSelected(t.id)} aria-pressed={current?.id===t.id}><strong>{t.sku}</strong><span>{t.store.name}</span></button></td><td>{source?stores.find(s=>s.id===source)?.name:'自动匹配'}<small className="move-source-pending">尚未匹配</small></td><td><span className={`move-task-status ${checked?(t.issues.length?'issue':'ready'):''}`}>{checked&&!t.issues.length&&<Check size={13} aria-hidden="true"/>}{results[t.id]?.error?'待核对':results[t.id]?.status==='Saved'?'草稿已保存':status(t.issues)}</span></td></tr>})}</tbody></table></div>
    {!shown.length&&<div className="move-empty"><ImagePlus size={30} strokeWidth={1.5} aria-hidden="true"/><h3>{tasks.length?'没有符合条件的素材':'选择店铺，再导入主图'}</h3><p>{tasks.length?'调整搜索内容或切换状态查看。':'导入后会按 SKU 和目标店铺生成素材清单。'}</p>{!tasks.length&&<button className="button" disabled={!destinations.length||busy} onClick={()=>fileInput.current?.click()}>选择主图文件夹</button>}</div>}
    <p className="move-queue-note">{checked?`${ready} 项素材就绪${invalid?`，${invalid} 项需处理`:''}。执行前会核对目标在线商品和已有草稿。`:'专用主图优先于通用图；检查后可搬运并保存草稿。'}</p>
   </section>
   <aside className="move-detail" aria-labelledby="move-detail-title"><div className="move-section-heading"><div><h2 id="move-detail-title">商品详情</h2><p>{current?`${current.sku} · ${current.store.name}`:'选择队列中的商品查看'}</p></div></div>
    {!current?<div className="move-empty"><Info size={28} strokeWidth={1.5} aria-hidden="true"/><h3>逐条核对主图与配置</h3><p>导入后，在这里预览主图、检查结果及搬运设置。</p></div>:<>
     <div className="move-preview">{preview?.url?<img src={preview.url} alt={`${current.sku} 新主图预览`}/>:<p>暂无可用主图</p>}</div>
     <div className="move-detail-switch" role="group" aria-label="详情视图"><button aria-pressed={detail==='content'} onClick={()=>setDetail('content')}>内容预览</button><button aria-pressed={detail==='logs'} onClick={()=>setDetail('logs')}>处理记录</button></div>
     {detail==='logs'?<div className="move-local-log"><p>已导入本机主图，尚未上传。</p><p>{checked?current.issues.length?`素材检查：${current.issues.join('；')}`:'本机文件名、尺寸与重复检查通过。':'等待检查素材。'}</p><p>{results[current.id]?.error||results[current.id]?.status||'尚未执行搬运'}</p></div>:<>
      {checked&&current.issues.length>0&&<ul className="move-issues" aria-label="素材问题">{current.issues.map(issue=><li key={issue}>{issue}</li>)}</ul>}
      <dl className="move-detail-list"><div><dt>主图文件</dt><dd>{current.image?.name??'未找到匹配主图'}{current.image&&<small>{current.image.width} × {current.image.height} px · {(current.image.size/1024/1024).toFixed(2)} MB</small>}</dd></div><div><dt>标题与描述</dt><dd className="move-muted">{results[current.id]?.title||'保存时由 UpSeller AI 生成标题，描述仅替换欢迎语'}</dd></div><div><dt>首图替换</dt><dd>替换第一张，其余图片保留</dd></div><div><dt>变体处理</dt><dd>精确 SKU；多 SKU 来源需人工核对</dd></div><div><dt>商品类型</dt><dd className="move-muted">UP 商品；其他商品类型需核对后处理</dd></div></dl>
     </>}
    </>}
   </aside>
  </div>
  <footer className="move-action-bar"><div role="status"><strong>{busy?'正在读取主图…':!tasks.length?'等待选择素材':checked?invalid?'有素材需要处理':'本机素材检查完成':'主图已导入，等待检查'}</strong><p>素材刷新后需重新导入；草稿任务保存在本机，提交不明时先回查。</p></div><div className="button-row"><button className="button" disabled={busy||!tasks.length} onClick={()=>{setChecked(true);setError('');}}><RotateCw size={16} aria-hidden="true"/>检查素材</button><button className="button primary" disabled={busy||!checked||!tasks.length||invalid>0} onClick={()=>void saveDrafts()} aria-describedby="move-publish-note">{busy?'正在处理…':'搬运并保存草稿'}</button></div><span id="move-publish-note" className="move-publish-note">只保存草稿，不发布商品</span></footer>
  {Object.values(results).some(r=>r.draftId)&&<section className="move-config"><h2>本批草稿</h2>{Object.entries(results).filter(([,r])=>r.draftId).map(([key,r])=><p key={key}><a href={`https://app.upseller.com/products/mercado/up-edit/${encodeURIComponent(r.draftId)}?dataType=2`} target="_blank" rel="noreferrer">{r.title} · 查看草稿</a></p>)}</section>}
  {remoteHistory.length>0&&<section className="move-config"><h2>搬运任务记录</h2>{remoteHistory.map((r,i)=><p key={i}>{r.sku} · {r.status} {r.error} {r.draftId&&<a target="_blank" rel="noreferrer" href={`https://app.upseller.com/products/mercado/up-edit/${encodeURIComponent(r.draftId)}?dataType=2`}>查看草稿</a>}</p>)}</section>}
 </div>;
}
