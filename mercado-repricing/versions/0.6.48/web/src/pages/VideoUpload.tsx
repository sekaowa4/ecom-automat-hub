import {useEffect,useState} from 'react';
import {Video,Play,Pause,RefreshCw} from 'lucide-react';
import {api,post,message} from '../api/client';
import type {ZiniaoStore} from '../api/types';
import '../video.css';

type Row={sku:string;status:string;message:string;asset?:{name:string;path:string};plan?:{itemId:string};submitted:boolean};
type Batch={id:string;store:ZiniaoStore;createdAt:string;status:string;rows:Row[]};
const labels:Record<string,string>={Pending:'待处理',Running:'处理中',Failed:'处理失败',NeedsReview:'待核对',Published:'已发布',Uploaded:'已上传',Rejected:'被拒绝',Paused:'已暂停',Completed:'已结束'};
const sourceFolder='A06 店铺刊登 / 产品视频 / 视频 已完成 / Meli1-4(十三批之后）';
export default function VideoUpload(){
 const [stores,setStores]=useState<ZiniaoStore[]>([]),[storeId,setStoreId]=useState(''),[skus,setSkus]=useState('');
 const [batches,setBatches]=useState<Batch[]>([]),[selected,setSelected]=useState(''),[busy,setBusy]=useState(false),[error,setError]=useState(''),[connectionError,setConnectionError]=useState(''),[storeError,setStoreError]=useState('');
 const batch=batches.find(b=>b.id===selected)??batches[0],running=batches.some(b=>b.status==='Running');
 const count=new Set(skus.trim().split(/[\s,，;；]+/).filter(Boolean)).size;
 async function loadStores(){setStoreError('');try{setStores((await api<ZiniaoStore[]>('/ziniao/stores')).filter(s=>s.platform.includes('MercadoLibre')&&s.platform.includes('巴西')));}catch(e){setStoreError(message(e));}}
 useEffect(()=>{let disposed=false;void loadStores();
  async function refresh(){try{const result=await api<{batches:Batch[]}>('/videos');if(!disposed){setBatches(result.batches);setConnectionError('');}}catch(e){if(!disposed)setConnectionError(message(e));}}
  void refresh();const timer=setInterval(()=>void refresh(),1500);return()=>{disposed=true;clearInterval(timer);};
 },[]);
 async function action(path:string,body:unknown={}){setBusy(true);setError('');try{const result=await post<Batch>(path,body);if(result?.id){setSelected(result.id);setBatches(old=>[result,...old.filter(b=>b.id!==result.id)]);}}catch(e){setError(message(e));}finally{setBusy(false);}}
 return <section className="video-page">
  <header className="page-header"><div><h1><Video size={28} aria-hidden="true"/> 视频上传</h1><p>按 SKU 从微盘匹配视频，上传到所选美客多店铺。</p></div></header>
  <div className="video-source"><strong>统一视频目录</strong><p>{sourceFolder}</p><small>视频文件名（不含扩展名）须与 SKU 完全一致；支持 MP4、MPEG、AVI、MOV，单个不超过 500 MB。</small></div>
  <form className="video-form" onSubmit={e=>{e.preventDefault();void action('/videos',{storeId,skus});}}>
   <div className="video-store-field"><label htmlFor="video-store">选择店铺</label><select id="video-store" required value={storeId} disabled={busy||running} onChange={e=>setStoreId(e.target.value)}><option value="">请选择美客多巴西店铺</option>{stores.map(s=><option key={s.id} value={s.id}>{s.name}</option>)}</select>
    {storeError&&<p className="warning-note" role="alert">{storeError} <button className="button" type="button" onClick={()=>void loadStores()}>重新读取店铺</button></p>}
    <p className="muted">视频仅绑定精确匹配的商品。多链接、重名素材及身份不明的项目会提示核对。</p>
   </div>
   <div><label htmlFor="video-skus">批量粘贴 SKU <span className="muted">每行一个，最多 500 个</span></label><textarea id="video-skus" required rows={7} placeholder={'例如：\nDEMO-SKU-001\nDEMO-SKU-002'} value={skus} disabled={busy||running} onChange={e=>setSkus(e.target.value)}/>
    <div className="video-submit"><span className="muted">{count} 个 SKU · 重复行自动合并</span><button className="button primary" type="submit" disabled={busy||running||!storeId||!count||count>500}><Play size={17} aria-hidden="true"/>{busy?'正在处理…':running?'任务执行中':'开始上传'}</button></div>
   </div>
  </form>
  {(error||connectionError)&&<p className="warning-note" role="alert">{error||connectionError}</p>}
  <div className="video-results-header"><h2>上传任务</h2>{batches.length>0&&<label>查看批次 <select aria-label="查看上传批次" value={batch?.id??''} onChange={e=>setSelected(e.target.value)}>{batches.map(b=><option value={b.id} key={b.id}>{b.store.name} · {new Date(b.createdAt).toLocaleString('zh-CN')} · {labels[b.status]??b.status}</option>)}</select></label>}</div>
  {!batch?<div className="video-empty"><Video size={32} aria-hidden="true"/><h3>还没有上传任务</h3><p>选择店铺并粘贴 SKU 后，点击「开始上传」。每条视频的匹配与上传结果会显示在这里。</p></div>:<>
   <div className="video-batch"><div><strong>{batch.store.name}</strong><span role="status">{labels[batch.status]??batch.status} · {batch.rows.filter(r=>!['Pending','Running'].includes(r.status)).length} / {batch.rows.length} 条</span></div>
    <div className="button-row">{batch.status==='Running'?<button className="button" disabled={busy} onClick={()=>void action(`/videos/${batch.id}/pause`)}><Pause size={16}/>暂停</button>:batch.rows.some(r=>['Pending','Failed','NeedsReview'].includes(r.status))&&<button className="button" disabled={busy||running} onClick={()=>void action(`/videos/${batch.id}/resume`)}><RefreshCw size={16}/>继续 / 回查结果</button>}</div></div>
   <p className="muted">暂停会等待当前操作结束。已经提交的项目仅回查；平台审核状态单独展示。</p>
   <div className="video-table-scroll"><table className="video-table"><thead><tr><th scope="col">SKU</th><th scope="col">视频素材</th><th scope="col">状态</th><th scope="col">处理结果</th></tr></thead><tbody>{batch.rows.map(r=><tr key={r.sku}><th scope="row">{r.sku}{r.plan&&<small>{r.plan.itemId}</small>}</th><td>{r.asset?<span title={r.asset.path}>{r.asset.name}</span>:'等待匹配'}</td><td><span className={`video-status video-status-${r.status}`}>{labels[r.status]??r.status}</span></td><td>{r.message}</td></tr>)}</tbody></table></div>
  </>}
 </section>;
}
