import {useEffect,useState} from 'react';
import {Video,Play,Pause,RefreshCw,Store,Search,Copy,FileVideo,CheckCircle2,AlertCircle} from 'lucide-react';
import {api,post,message} from '../api/client';
import type {ZiniaoStore} from '../api/types';
import {videoRobotText,type VideoRobotActivity} from '../components/VideoWecomSettings';
import '../video.css';

type Row={sku:string;linkId?:string;status:string;message:string;asset?:{name:string;path:string};plan?:{itemId:string};submitted:boolean;canResume:boolean;sharedSku?:string;sharedBatchId?:string;clips?:{state:string}[]};
type Batch={id:string;store:ZiniaoStore;createdAt:string;status:string;rows:Row[]};
const labels:Record<string,string>={WaitingRetry:'等待重试',Pending:'待处理',Running:'处理中',Failed:'处理失败',NeedsReview:'待核对',Published:'已发布',Uploaded:'已上传',Shared:'已跳过',Skipped:'已跳过',Rejected:'被拒绝',Paused:'已暂停',Pausing:'正在暂停',WaitingQuota:'等待下载额度',DownloadDeferred:'下载额度已用完',Completed:'已结束'};
const sourceFolder='A06 店铺刊登 / 产品视频 / 视频 已完成 / Meli1-4(十三批之后）';
const filters=[
 {id:'all',label:'全部'},
 {id:'uploaded',label:'已上传'},
 {id:'skipped',label:'已跳过'},
 {id:'failed',label:'处理失败'},
 {id:'retry',label:'等待重试'},
 {id:'review',label:'待核对'},
 {id:'quota',label:'等待下载额度'},
 {id:'active',label:'处理中'}
] as const;
type Filter=(typeof filters)[number]['id'];
function category(status:string):Exclude<Filter,'all'> {
 if(status==='Uploaded'||status==='Published')return 'uploaded';
 if(status==='Skipped'||status==='Shared')return 'skipped';
 if(status==='Failed'||status==='Rejected')return 'failed';
 if(status==='DownloadDeferred')return 'quota';
 if(status==='WaitingRetry')return 'retry';
 if(status==='NeedsReview')return 'review';
 return 'active';
}
const statusIcons={uploaded:CheckCircle2,skipped:CheckCircle2,failed:AlertCircle,retry:RefreshCw,review:AlertCircle,quota:Pause,active:RefreshCw};
export default function VideoUpload({history=false,revision=0}:{history?:boolean;revision?:number}){
 const [stores,setStores]=useState<ZiniaoStore[]>([]),[storeIds,setStoreIds]=useState<string[]>([]),[drafts,setDrafts]=useState<Record<string,string>>({});
 const [batches,setBatches]=useState<Batch[]>([]),[selected,setSelected]=useState(''),[busy,setBusy]=useState(false),[error,setError]=useState(''),[connectionError,setConnectionError]=useState(''),[storeError,setStoreError]=useState('');
 const [maxStores,setMaxStores]=useState(3);
 const [robot,setRobot]=useState<VideoRobotActivity>();
 const [targetStore,setTargetStore]=useState('');
 const targets=Array.from(new Map(batches.map(item=>[item.store.id,item.store])).values());
 const currentStore=targets.find(store=>store.id===targetStore)??targets[0];
 const storeBatches=batches.filter(item=>item.store.id===currentStore?.id);
 const batch=history?batches.find(b=>b.id===selected)??batches[0]:storeBatches.find(item=>['Running','Pausing'].includes(item.status))??storeBatches[0];
 const runningStores=new Set(batches.filter(b=>['Running','Pausing'].includes(b.status)).map(b=>b.store.id));
 const slotsFull=runningStores.size>=maxStores;
 const chosen=storeIds.map(id=>stores.find(store=>store.id===id)).filter((store):store is ZiniaoStore=>!!store);
 const requests=chosen.map(store=>({storeId:store.id,skus:drafts[store.id]??''}));
 const counts=requests.map(({skus})=>new Set(skus.trim().split(/[\s,，;；]+/).filter(Boolean)).size);
 const availableSlots=Math.max(0,maxStores-runningStores.size);
 const selectionBlocked=chosen.length>availableSlots||chosen.some(store=>runningStores.has(store.id));
 async function loadStores(){setStoreError('');try{setStores((await api<ZiniaoStore[]>('/ziniao/stores')).filter(s=>s.platform.includes('MercadoLibre')&&s.platform.includes('巴西')));}catch(e){setStoreError(message(e));}}
 useEffect(()=>{let disposed=false;if(!history)void loadStores();
  async function refresh(){try{const result=await api<{batches:Batch[];maxParallelStores:number;robot:VideoRobotActivity}>('/videos');if(!disposed){setBatches(result.batches);setMaxStores(result.maxParallelStores);setRobot(result.robot);setConnectionError('');}}catch(e){if(!disposed)setConnectionError(message(e));}}
  void refresh();const timer=setInterval(()=>void refresh(),1500);return()=>{disposed=true;clearInterval(timer);};
 },[history,revision]);
 async function action(path:string,body:unknown={}){setBusy(true);setError('');try{const result=await post<Batch|Batch[]>(path,body);const updated=Array.isArray(result)?result:result?.id?[result]:[];if(updated.length){if(history)setSelected(updated[0].id);setTargetStore(updated[0].store.id);setBatches(old=>[...updated,...old.filter(b=>!updated.some(item=>item.id===b.id))]);}if(Array.isArray(result)){setStoreIds([]);resetFilters();}}catch(e){setError(message(e));}finally{setBusy(false);}}

 const [filter,setFilter]=useState<Filter>('all'),[query,setQuery]=useState(''),[copyFeedback,setCopyFeedback]=useState('');
 function resetFilters(){setFilter('all');setQuery('');setCopyFeedback('');}
 const rows=batch?.rows??[];
 function productId(row:Row){
  if(row.linkId)return row.plan?.itemId??"MLB"+row.linkId;
  if(!row.sharedSku||!row.sharedBatchId)return row.plan?.itemId;
  const owner=batches.find(item=>item.id===row.sharedBatchId&&item.store.id===batch?.store.id);
  return owner?.rows.find(item=>item.sku===row.sharedSku)?.plan?.itemId??row.plan?.itemId;
 }
 const totals={all:rows.length,uploaded:0,skipped:0,failed:0,retry:0,review:0,quota:0,active:0};
 for(const row of rows)totals[category(row.status)]++;
 const success=totals.uploaded;
 const term=query.trim().toLocaleLowerCase();
 const visibleRows=rows.filter(row=>(filter==='all'||category(row.status)===filter)&&
  (!term||[row.sku,productId(row),row.asset?.name,row.sharedSku].some(value=>value?.toLocaleLowerCase().includes(term))));
 const ready=chosen.length>0&&!selectionBlocked&&counts.every(count=>count>0&&count<=500);

 async function copyFailed(){
  const failed=rows.filter(row=>category(row.status)==='failed').map(row=>row.sku);
  try{
   await navigator.clipboard.writeText(failed.join('\n'));
   setCopyFeedback('已复制 '+failed.length+' 条');
  }catch{setCopyFeedback('复制失败，请重试');}
 }

 return <section className={history?'video-page video-history':'video-page'} aria-label={history?'上传视频历史':'视频上传'}>
  {!history&&<form className="video-panel video-create" onSubmit={e=>{e.preventDefault();if(!busy&&ready)void action('/videos/start-many',requests);}}>
   <header className="video-panel-header">
    <h1>新建上传批次</h1>
    <small>每店上限 500 SKU</small>
   </header>
   <p className="video-robot-activity" role="status">{videoRobotText(robot)}</p>

   <fieldset className="video-store-field">
    <legend><span><Store size={15} aria-hidden="true"/>目标店铺</span><small>已选 {chosen.length} / {maxStores} 家</small></legend>
    <div className="video-store-options">{stores.map(store=>{
     const checked=storeIds.includes(store.id),running=runningStores.has(store.id);
     return <label key={store.id}>
      <span>{store.name}{running?'（执行中）':''}</span>
      <input type="checkbox" checked={checked} disabled={busy||(!checked&&(running||storeIds.length>=maxStores))}
       onChange={e=>setStoreIds(e.target.checked?[...storeIds,store.id]:storeIds.filter(id=>id!==store.id))}/>
     </label>;
    })}</div>
    {storeError&&<p className="warning-note" role="alert">{storeError} <button className="button" type="button" onClick={()=>void loadStores()}>重新读取店铺</button></p>}
   </fieldset>

   {chosen.length===0&&<div className="video-store-draft">
    <label htmlFor="video-skus-empty">批量粘贴 SKU</label>
    <textarea id="video-skus-empty" rows={7} placeholder="选择目标店铺后，每行粘贴一个 SKU" disabled/>
   </div>}
   {chosen.map((store,index)=><div className="video-store-draft" key={store.id}>
    <div className="video-draft-header">
     <label htmlFor={`video-skus-${store.id}`}>{chosen.length===1?'批量粘贴 SKU':store.name}</label>
     <small>{counts[index]} 个 SKU</small>
    </div>
    <textarea id={`video-skus-${store.id}`} required rows={chosen.length===1?7:4} placeholder={'每行粘贴一个 SKU\n例如 DEMO-SKU-001'}
     value={drafts[store.id]??''} disabled={busy} onChange={e=>setDrafts({...drafts,[store.id]:e.target.value})}/>
   </div>)}

   <div className="video-create-summary">
    <span>已识别 <strong>{counts.reduce((sum,count)=>sum+count,0)}</strong> 个 SKU</span>
    <span>{runningStores.size}/{maxStores} 家店铺执行中</span>
   </div>
   <button className="button primary video-start" type="submit" disabled={busy||!ready}>
    <Play size={15} aria-hidden="true"/>{busy?'正在处理…':!chosen.length?'请至少选择 1 家店铺':selectionBlocked?'等待可用名额':'开始上传'}
   </button>
   {(error||connectionError)&&<p className="warning-note" role="alert">{error||connectionError}</p>}
   <details className="video-source"><summary>微盘素材目录</summary>
    <p>{sourceFolder}</p><small>公共目录优先。其次查所选店铺的专属目录。两处都没有时，素材留空。</small>
   </details>
  </form>}

  <section className="video-panel video-results" aria-label="上传任务">
   <header className="video-panel-header">
    <div className="video-results-title">
     <h2>{history?'上传视频记录':'上传任务'}</h2>
     {batch&&<span className="video-batch-status" role="status">{labels[batch.status]??batch.status} · {rows.length-totals.retry-totals.active-totals.quota}/{rows.length} 条</span>}
    </div>
    {batch&&<div className="video-batch-controls">
     {history?<select aria-label="查看上传批次" value={batch.id} onChange={e=>{setSelected(e.target.value);resetFilters();}}>
      {batches.map(item=><option value={item.id} key={item.id}>{item.store.name} · {new Date(item.createdAt).toLocaleString('zh-CN')} · {labels[item.status]??item.status}</option>)}
     </select>:<div className="video-target-switch" role="group" aria-label="切换目标店铺">
      {targets.map(store=><button className="button" type="button" key={store.id}
       aria-pressed={store.id===currentStore?.id} onClick={()=>{setTargetStore(store.id);resetFilters();}}>
       {store.name}
      </button>)}
     </div>}
     {['Running','Pausing','WaitingQuota'].includes(batch.status)?<button className="button" disabled={busy||batch.status==="Pausing"} onClick={()=>void action(`/videos/${batch.id}/pause`)}><Pause size={15}/>{batch.status==="Pausing"?"正在暂停…":"暂停"}</button>:
      rows.some(row=>row.canResume)&&
      <button className="button" disabled={busy||slotsFull||runningStores.has(batch.store.id)} onClick={()=>void action(`/videos/${batch.id}/resume`)}><RefreshCw size={15}/>继续 / 回查结果</button>}
    </div>}
   </header>

   {history&&(error||connectionError)&&<p className="warning-note" role="alert">{error||connectionError}</p>}
   {!batch?<div className="video-empty"><Video size={32} aria-hidden="true"/><h3>还没有上传任务</h3>{!history&&<p>选择店铺并粘贴 SKU 后，点击「开始上传」。</p>}</div>:<>
    <div className="video-progress-summary">
     <strong>{batch.store.name}</strong>
     <span><b className="video-success">成功 {success}</b> · <b className="video-failed">失败 {totals.failed}</b>{totals.skipped>0&&` · 跳过 ${totals.skipped}`}{totals.retry>0&&` · 等待重试 ${totals.retry}`}{totals.review>0&&` · 待核对 ${totals.review}`}</span>
    </div>
    <div className="video-progress" role="img" aria-label={`成功 ${success}，失败 ${totals.failed}，跳过 ${totals.skipped}，等待重试 ${totals.retry}，待核对 ${totals.review}，等待额度 ${totals.quota}，未完成 ${totals.active}`}>
     {success>0&&<span className="video-progress-success" style={{flexGrow:success}}/>}
     {totals.failed>0&&<span className="video-progress-failed" style={{flexGrow:totals.failed}}/>}
     {totals.skipped>0&&<span className="video-progress-skipped" style={{flexGrow:totals.skipped}}/>}
     {totals.review>0&&<span className="video-progress-review" style={{flexGrow:totals.review}}/>}
     {(totals.active+totals.retry+totals.quota)>0&&<span className="video-progress-active" style={{flexGrow:totals.active+totals.retry+totals.quota}}/>}
    </div>

    <div className="video-results-tools">
     <div className="video-filters" role="group" aria-label="筛选上传状态">
      {filters.filter(item=>item.id==='all'||totals[item.id]>0||item.id===filter).map(item=>
       <button type="button" key={item.id} aria-pressed={filter===item.id} onClick={()=>setFilter(item.id)}>{item.label} ({totals[item.id]})</button>)}
     </div>
     <div className="video-search-tools">
      <button className="video-copy" type="button" disabled={!totals.failed} onClick={()=>void copyFailed()}><Copy size={14}/>复制失败 SKU</button>
      <label className="video-search"><Search size={15} aria-hidden="true"/><input aria-label="搜索 SKU 或文件名" type="search" placeholder="搜索 SKU / 文件名…" value={query} onChange={e=>setQuery(e.target.value)}/></label>
     </div>
    </div>
    {copyFeedback&&<p className="video-copy-feedback" role="status">{copyFeedback}</p>}

    <div className="video-table-scroll">
     <table className="video-table">
      <colgroup><col className="video-col-sku"/><col className="video-col-file"/><col className="video-col-status"/><col className="video-col-result"/></colgroup>
      <thead><tr><th scope="col">SKU / 商品编号</th><th scope="col">视频素材</th><th scope="col">状态</th><th scope="col">处理结果</th></tr></thead>
      <tbody>{visibleRows.map(row=>{
       const group=category(row.status),Icon=statusIcons[group],platform=[...new Set(row.clips?.map(clip=>clip.state).filter(Boolean))].join(" / ");
       return <tr key={row.sku+"-"+(row.linkId??"")} className={`video-task-${group}`}>
        <th scope="row"><strong>{row.sku}</strong><small>{productId(row)??'未关联商品 ID'}</small></th>
        <td>{row.asset?<span className="video-file" title={row.asset.path}><FileVideo size={15} aria-hidden="true"/><span>{row.asset.name}</span></span>:
         row.status==='Skipped'?<span className="video-file-empty">使用店铺已有视频</span>:
         row.status==='Failed'&&!row.canResume?null:row.status==='Failed'?<span className="video-file-empty">未匹配到视频文件</span>:<span className="video-file-empty">等待匹配</span>}</td>
        <td><span className={`video-status video-badge-${group}`}><Icon size={14} aria-hidden="true"/>{row.status==='Running'&&row.submitted&&row.message.startsWith('上传中')?'上传中':labels[row.status]??row.status}</span></td>
        <td>{platform&&<span className="video-platform-status">{platform}</span>}<div className="video-result-message">{row.message}</div></td>
       </tr>;
      })}</tbody>
     </table>
    </div>
    {!visibleRows.length&&<p className="video-empty">当前筛选条件下暂无任务记录。</p>}
   </>}
  </section>
 </section>;
}
