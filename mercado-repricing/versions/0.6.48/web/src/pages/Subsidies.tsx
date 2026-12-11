import {useEffect,useState} from 'react';
import {api,streamPost,message} from '../api/client';
import {SubsidyDetails,type Batch,type SubsidyDetail} from '../components/SubsidyHistory';

type Store={id:string;name:string;platform:string};

export default function Subsidies({batchId,active,onBatch}:{batchId:string;active:boolean;onBatch:(id:string)=>void}){
 const [stores,setStores]=useState<Store[]>([]),[storeId,setStoreId]=useState('');
 const [batch,setBatch]=useState<Batch|null>(null);
 useEffect(()=>{
  if(!active){setBatch(null);return;}
  let cancelled=false;
  async function load(){
   try{
    const list=await api<Batch[]>('/subsidies/history');
    if(!cancelled)setBatch(list.find(item=>batchId?item.id===batchId:item.status==='执行中')??null);
   }catch(e){if(!cancelled)setError(message(e));}
  }
  void load();
  const timer=window.setInterval(()=>void load(),3000);
  return ()=>{cancelled=true;window.clearInterval(timer);};
 },[batchId,active]);
 const [skuFilter,setSkuFilter]=useState(''),[resultFilter,setResultFilter]=useState('全部执行结果');
 useEffect(()=>{setSkuFilter('');setResultFilter('全部执行结果');},[batchId]);
 const [phase,setPhase]=useState('');
 const [details,setDetails]=useState<SubsidyDetail[]|null>(null),[busy,setBusy]=useState(false),[error,setError]=useState('');
 useEffect(()=>{void api<Store[]>('/subsidies/stores').then(list=>setStores(list.filter(s=>s.platform.includes('巴西')))).catch(e=>setError(message(e)));},[]);
 async function run(resume=false){
  setBusy(true);setError('');setDetails([]);setPhase('正在连接');
  try{await streamPost('/subsidies/run',resume&&batch?{storeId:batch.storeId,batchId:batch.id}:{storeId},record=>{if(record.batchId)onBatch(record.batchId);if(record.phase)setPhase(record.phase);if(record.detail)setDetails(rows=>[...(rows??[]),record.detail as SubsidyDetail]);});setPhase('任务已结束');}
  catch(e){setError(message(e));}
  finally{setBusy(false);}
 }
 const shown=batch&&(!batchId||batch.id===batchId)?batch:null;
 const current=shown?.status==='执行中'?shown.current:null;
 const finished=shown?.finished??0;
 const total=shown?.total;
 const percentage=total==null?undefined:total===0?100:Math.min(100,Math.round(finished/total*100));
 const prior=shown?.details??(!batchId?details:undefined)??[];
 const success=prior.filter(row=>row.result==='报名已核验'||row.result==='报名成功').length;
 const retryPending=prior.filter(row=>row.result.startsWith('待重试：')).length;
 const rows=current?[{candidate:current,result:'执行中'},...prior.filter(row=>row.candidate.itemId!==current.itemId||row.candidate.promotionId!==current.promotionId)]:prior;
 const filtered=rows.filter(row=>{
  const result=row.result==='待执行'?'待执行':row.result==='执行中'?'执行中':row.result.startsWith('待重试：')?'待重试':row.result==='报名已核验'||row.result==='报名成功'?'报名成功':'待核对';
  return row.candidate.sku.toLowerCase().includes(skuFilter.trim().toLowerCase())&&(resultFilter==='全部执行结果'||result===resultFilter);
 });
 return <><header className="page-header"><div><h1>补贴活动报名</h1><p>扫描指定店铺。补贴售价更低、每单净收最多少 R$3,00 时自动报名。</p></div></header>
 <section className="table-panel"><div className="table-toolbar">
  <label>店铺 <select value={storeId} disabled={busy} onChange={e=>setStoreId(e.target.value)}><option value="">请选择店铺</option>{stores.map(s=><option key={s.id} value={s.id}>{s.name}</option>)}</select></label>
  <button className="button primary" disabled={!storeId||busy||batch?.status==='执行中'} onClick={()=>void run()}>{busy?'正在扫描及报名…':'筛查并报名'}</button>
 </div>{phase&&<p role="status">{phase}</p>}{error&&<p role="alert" className="warning-note">{error}</p>}
 </section>
 {shown&&<section className="progress-panel" style={{marginTop:16}}>
  <div className="progress-heading"><div><span className={`task-status ${shown.status==='执行中'?'running':''}`}>{shown.status==='执行中'&&<span className="spinner"/>}{shown.status}</span>
   <h2>{shown.storeName} · {shown.id.slice(0,8)}</h2></div>
   {shown.status==='中断待核对'&&total!=null&&<button className="button primary" disabled={busy} onClick={()=>void run(true)}>继续报名</button>}
  </div>
  {shown.error&&<p className="warning-note" role="status">{shown.error}</p>}
  <div className="progress-text"><span>{total==null?(shown.status==='执行中'?`正在筛查 · 已发现 ${prior.length} 项候选`:'历史记录'):`已处理 ${finished} / ${total} 项`}</span>{percentage!=null&&<strong>{percentage}%</strong>}</div>
  {total!=null&&<div className="progress-track" role="progressbar" aria-label="补贴报名进度" aria-valuenow={percentage} aria-valuemin={0} aria-valuemax={100}><div style={{width:`${percentage}%`}}/></div>}
  {current&&<p role="status">正在执行 {current.sku} · 商品 {current.itemId} · {current.activity}</p>}
  <div className="result-counts"><span><i className="dot green"/>报名成功 <strong>{success}</strong></span><span><i className="dot orange"/>待重试 <strong>{retryPending}</strong></span><span><i className="dot orange"/>待核对 <strong>{Math.max(0,(shown.finished??prior.length-retryPending-prior.filter(row=>row.result==='待执行').length)-success)}</strong></span></div>
 </section>}
 {(shown||rows.length>0)&&<section className="table-panel">
  <div className="table-toolbar"><h2>执行明细</h2>
   <input value={skuFilter} onChange={e=>setSkuFilter(e.target.value)} placeholder="搜索 SKU" aria-label="搜索 SKU"/>
   <select aria-label="执行结果" value={resultFilter} onChange={e=>setResultFilter(e.target.value)}>
    {['全部执行结果','待执行','执行中','报名成功','待重试','待核对'].map(result=><option key={result}>{result}</option>)}
   </select>
  </div>
  {filtered.length?<SubsidyDetails rows={filtered} history={!!shown}/>:<p className="empty-table">暂无符合条件的执行明细。</p>}
 </section>}</>;
}
