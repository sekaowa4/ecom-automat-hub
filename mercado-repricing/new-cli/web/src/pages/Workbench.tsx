import { useEffect,useState,useRef } from 'react';
import { Info,FileSpreadsheet,SlidersHorizontal,Play,CheckCheck,ArrowLeft,Download,RefreshCw,Store,X } from 'lucide-react';
import { modeLabels } from '../api/types';
import { api,post,message } from '../api/client';
import type { ColumnMapping,ImportInfo,ValidationResult,JobDetail,JobSummary,JobEvent,ZiniaoStore } from '../api/types';
import { invalidateValidationOnChange, type ImportSelection } from '../validation';
import UploadPanel from '../components/UploadPanel';
import ColumnMapper from '../components/ColumnMapper';
import RowTable from '../components/RowTable';
import JobProgress from '../components/JobProgress';

export default function Workbench(props:{jobId:string|null;onJob:(id:string|null)=>void;weekend?:boolean;active?:boolean}){
 const [stores,setStores]=useState<ZiniaoStore[]>([]);
 const [selected,setSelected]=useState<string[]>([]);
 const [batchId,setBatchId]=useState(()=>crypto.randomUUID());
 const [current,setCurrent]=useState('');
 const [jobs,setJobs]=useState<Record<string,string|null>>({});
 const [error,setError]=useState('');
 async function refreshStores(signal?:AbortSignal){
   setError('');
   try{
     const list=await api<ZiniaoStore[]>('/ziniao/stores',{signal});
     if(!signal?.aborted)setStores(list.filter(s=>s.platform.toLowerCase().includes('mercadolibre')&&s.platform.includes('巴西')));
   }catch(e){if(!signal?.aborted)setError(message(e));}
 }
 useEffect(()=>{
   if(props.weekend)return;
   const controller=new AbortController();
   void refreshStores(controller.signal);
   return ()=>controller.abort();
 },[props.weekend]);
 if(props.weekend||props.jobId)return <StoreWorkbench {...props}/>;
 const shown=selected.includes(current)?current:selected[0];
 return <>
   <div className="import-controls store-controls">
     <details className="store-picker"><summary>选择店铺（已选 {selected.length}/3）</summary>
       <fieldset aria-label="选择店铺">{stores.map(store=>{
         const checked=selected.includes(store.id);
         return <label key={store.id}><input type="checkbox" checked={checked}
           disabled={checked?!!jobs[store.id]:selected.length>=3}
           onChange={e=>{
             if(!selected.length)setBatchId(crypto.randomUUID());
             setSelected(ids=>e.target.checked?[...ids,store.id]:ids.filter(id=>id!==store.id));
             if(e.target.checked)setCurrent(store.id);
           }}/>{store.name}</label>;
       })}</fieldset>
     </details>
     <button className="text-link" onClick={()=>void refreshStores()}>刷新店铺</button>
     {error&&<span role="alert">{error}</span>}
   </div>
   {selected.length>1&&<nav className="dashboard-quick-nav" aria-label="切换调价店铺">
     {selected.map(id=><button type="button" key={id} aria-current={shown===id?'location':undefined}
       onClick={()=>setCurrent(id)}>{stores.find(store=>store.id===id)?.name??id}</button>)}
   </nav>}
   {selected.length===0&&<StoreWorkbench active={props.active} jobId={null} onJob={props.onJob} noStoreSelected/>}
   {selected.map(id=><div key={id} hidden={shown!==id}><StoreWorkbench
     fixedStore={stores.find(store=>store.id===id)??{id,name:id,platform:'MercadoLibre 巴西'}}
     batchId={batchId} active={props.active&&shown===id} jobId={jobs[id]??null}
     onJob={job=>setJobs(previous=>({...previous,[id]:job}))}/></div>)}
 </>;
}

function StoreWorkbench({jobId,onJob,weekend=false,active=true,fixedStore,noStoreSelected=false,batchId}:{jobId:string|null;onJob:(id:string|null)=>void;weekend?:boolean;active?:boolean;fixedStore?:ZiniaoStore;noStoreSelected?:boolean;batchId?:string}){
 const [info,setInfo]=useState<ImportInfo|null>(null);const [sheet,setSheet]=useState('');const [mapping,setMapping]=useState<ColumnMapping>({store:'',sku:'',targetPrice:''});const [site,setSite]=useState('');const [validation,setValidation]=useState<ValidationResult|null>(null);const [showMapping,setShowMapping]=useState(false);const [busy,setBusy]=useState(false);const [error,setError]=useState('');const [job,setJob]=useState<JobDetail|null>(null);const [events,setEvents]=useState<JobEvent[]>([]);const [refresh,setRefresh]=useState(0);
 const [storeJobs,setStoreJobs]=useState<JobSummary[]>([]);
 const [batchIds,setBatchIds]=useState<string[]>([]);
 useEffect(()=>{
   if(!active||weekend||fixedStore||noStoreSelected)return;
   const controller=new AbortController();
   const load=()=>void Promise.all([api<JobSummary[]>('/jobs/active',{signal:controller.signal}),...batchIds.map(id=>api<JobDetail>(`/jobs/${id}`,{signal:controller.signal}).then(item=>[item.summary]))]).then(groups=>[...new Map(groups.flat().map(item=>[item.id,item])).values()])
     .then(jobs=>{if(!controller.signal.aborted)setStoreJobs(jobs);}).catch(()=>{});
   load();
   const timer=setInterval(load,1500);
   return ()=>{controller.abort();clearInterval(timer);};
 },[active,weekend,jobId,batchIds]);
 const switchable=storeJobs.filter(item=>item.mode==='PriceCut'&&(batchIds.includes(item.id)||['Running','Pausing','Verifying','AwaitingVerification'].includes(item.status)));
 const parallelCount=new Set(validation?.rows.flatMap(row=>row.input?[row.input.store]:[])??[]).size;
 const [mode,setMode]=useState<'Simulation'|'ReadOnly'|'PriceCut'|'WeekendEnrollment'>(weekend?'WeekendEnrollment':'Simulation');
 const [confirmedValidation,setConfirmedValidation]=useState<string|null>(null);
 const [weekendPeriod,setWeekendPeriod]=useState<{start:string;end:string;label:string}|null>(null);
 useEffect(()=>{if(!weekend||!active)return;let disposed=false;const load=()=>api<{start:string;end:string;label:string}>('/weekend').then(p=>{if(!disposed)setWeekendPeriod(p);}).catch(e=>{if(!disposed)setError(message(e));});void load();const timer=setInterval(load,60000);return()=>{disposed=true;clearInterval(timer);};},[weekend,active]);
 useEffect(()=>{setConfirmedValidation(null);},[weekendPeriod?.start]);
 function mappingForMode(value:ColumnMapping):ColumnMapping{return weekend?{...value,action:null,promotionId:null,allowExit:null,allowBaseChange:null,basePrice:null}:value;}
 const templateUrl=weekend?'/api/template/weekend':'/api/template';
 const actual=mode==='PriceCut'||mode==='WeekendEnrollment';
 const allStores=!mapping.store;
 const [stores,setStores]=useState<ZiniaoStore[]>(fixedStore?[fixedStore]:[]);const [selectedStore,setSelectedStore]=useState(fixedStore?.id??'');const [storesLoading,setStoresLoading]=useState(!fixedStore);const [storeError,setStoreError]=useState('');
 async function loadStores(signal?:AbortSignal){
  setStoresLoading(true);setStoreError('');setValidation(null);setConfirmedValidation(null);
  try{const list=(await api<ZiniaoStore[]>('/ziniao/stores',{signal})).filter(s=>s.platform.toLowerCase().includes('mercadolibre')&&s.platform.includes('巴西'));if(signal?.aborted)return;setStores(list);setSelectedStore(old=>old==='all'?old:old.split(',').filter(id=>list.some(s=>s.id===id)).join(','));if(!list.length)setStoreError('未找到支持的美客多巴西店铺，请检查紫鸟连接。');}
  catch(e){if(!signal?.aborted){setStores([]);setSelectedStore('');setStoreError(message(e));}}finally{if(!signal?.aborted)setStoresLoading(false);}
 }
 useEffect(()=>{if(fixedStore||noStoreSelected)return;const controller=new AbortController();void loadStores(controller.signal);return()=>controller.abort();},[]);
 const selectedIds=selectedStore.split(',').filter(Boolean);
 function selectStores(value:string){
   setSelectedStore(value);
   setValidation(null);
   setConfirmedValidation(null);
 }
 const selectionRef=useRef<ImportSelection>({importId:'',sheet:'',mapping:{},defaultSite:''});selectionRef.current={importId:info?.importId??'',sheet,mapping:{...mapping},defaultSite:site,selectedStoreId:selectedStore};
 const logCursor=useRef(0);
 useEffect(()=>{setJob(null);setEvents([]);logCursor.current=0;},[jobId]);
 useEffect(()=>{
  if(!jobId||!active)return;
  const controller=new AbortController();let timeout:ReturnType<typeof setTimeout>;setError('');
  async function poll(){try{const [detail,logs]=await Promise.all([api<JobDetail>(`/jobs/${jobId}`,{signal:controller.signal}),api<JobEvent[]>(`/jobs/${jobId}/events?after=${logCursor.current}`,{signal:controller.signal})]);if(controller.signal.aborted)return;setJob(detail);if(logs.length){logCursor.current=logs[logs.length-1].id;setEvents(old=>[...old,...logs].slice(-300));}if((['Running','Pausing','AwaitingVerification','Verifying'].includes(detail.summary.status)||!!detail.summary.verification)||logs.length===500)timeout=setTimeout(poll,logs.length===500?100:850);}catch(e){if(!controller.signal.aborted)setError(message(e));}}
  void poll();return()=>{controller.abort();clearTimeout(timeout);};
 },[jobId,refresh,active]);
 async function upload(file:File){setError('');setBusy(true);setValidation(null);try{if(!/\.(csv|xlsx)$/i.test(file.name))throw Error('请选择 .xlsx 或 UTF-8 CSV 文件。');if(file.size>10*1024*1024)throw Error('文件不能超过 10 MB。');const form=new FormData();form.append('file',file);const result=await api<ImportInfo>('/imports',{method:'POST',body:form});setInfo(result);setSheet(result.sheets[0].name);setMapping(mappingForMode(result.sheets[0].suggestedMapping));setSite('');setShowMapping(!result.sheets[0].suggestedMapping.sku||!result.sheets[0].suggestedMapping.targetPrice);if(!weekend&&!result.sheets[0].suggestedMapping.store)setMode('ReadOnly');}catch(e){setError(message(e));}finally{setBusy(false);}}
 async function check(){if(!info)return;if(noStoreSelected){setError("请先选择店铺。");return;}if(fixedStore&&!allStores){setError('请使用四列调价模板，店铺由当前标签指定。');return;}setBusy(true);setError('');try{const selection=selectionRef.current;const result=await post<ValidationResult>(`/imports/${info.importId}/validate`,{sheet,mapping,defaultSite:site||null,allStores,selectedStoreId:weekend&&allStores&&selectedStore!=='all'?selectedStore:null,selectedStoreIds:!weekend&&allStores&&selectedStore!=='all'?selectedStore.split(','):null});if(!invalidateValidationOnChange(selection,selectionRef.current))setValidation(result);}catch(e){setError(message(e));}finally{setBusy(false);}}
 async function start(parallel=false){if(!validation)return;setBusy(true);setError('');try{const payload={batchId,validationId:validation.validationId,mode,expectedWeekendStart:weekend?weekendPeriod?.start:null,confirmPriceCuts:actual&&confirmedValidation===validation.validationId,confirmMixedPrices:mode==='PriceCut'&&confirmedValidation===validation.validationId,confirmBasePrices:mode==='PriceCut'&&confirmedValidation===validation.validationId,confirmSubsidyExits:mode==='PriceCut'&&confirmedValidation===validation.validationId};const batch=parallel?await post<JobDetail[]>('/jobs/parallel-stores',payload):[await post<JobDetail>('/jobs',payload)];const created=batch[0];setBatchIds(parallel?batch.map(item=>item.summary.id):[]);setJob(created);onJob(created.summary.id);if(!parallel)await post(`/jobs/${created.summary.id}/start`);setRefresh(v=>v+1);}catch(e){setError(message(e));}finally{setBusy(false);}}
 async function action(action:'start'|'pause'|'stop'|'verification/continue'){if(!jobId)return;setBusy(true);setError('');try{await post(`/jobs/${jobId}/${action}`,action==='verification/continue'?{requestId:job?.summary.verification?.requestId}:undefined);setRefresh(v=>v+1);}catch(e){setError(message(e));}finally{setBusy(false);}}
 function reset(){onJob(null);setInfo(null);setValidation(null);setError('');}
 const step=jobId?3:info?2:1;const valid=validation?.rows.filter(r=>r.input).length??0;
 const currentSheet=info?.sheets.find(s=>s.name===sheet);
 return <><header className="page-header workbench-header"><div><h1>{weekend?'周末活动报名':'日常调价'}</h1><p>{weekend?'上传 SKU 与报名价格，自动匹配本周末普通活动。':'上传今日价格表，自动判断降价、提价或修改商品原价。'}</p></div>{jobId||weekend?<span className="mode-badge">{job?modeLabels[job.summary.mode]:weekend?'周末活动报名':'读取任务…'}</span>:<label className="execution-mode">执行方式 <select className="button" aria-label="执行方式" value={mode} disabled={busy} onChange={e=>{setMode(e.target.value as 'Simulation'|'ReadOnly'|'PriceCut'|'WeekendEnrollment');setConfirmedValidation(null);}}><option value="Simulation">模拟流程</option><option value="ReadOnly">读取真实店铺（不改价）</option><option value="PriceCut">实际调价（会保存价格）</option></select></label>}</header>{!fixedStore&&!weekend&&switchable.length>0?<nav className="dashboard-quick-nav" aria-label="切换调价店铺">{switchable.map(item=><button key={item.id} type="button" aria-current={item.id===jobId?"location":undefined} disabled={busy} onClick={()=>onJob(item.id)}>{item.storeNames?.join("、")||item.fileName} · {item.finished}/{item.total}{item.status==="Completed"?" · 已结束":item.status==="Paused"?" · 已暂停":""}</button>)}</nav>:null}{!noStoreSelected&&!fixedStore&&!jobId&&(!info||allStores)&&<div className="import-controls store-controls">{weekend?<label><Store size={18} aria-hidden="true"/>选择店铺<select aria-label="选择店铺" value={selectedStore} disabled={busy||storesLoading} onChange={e=>selectStores(e.target.value)}><option value="">请选择店铺</option>{stores.length>0&&<option value="all">全部支持店铺（{stores.length} 家）</option>}{stores.map(s=><option key={s.id} value={s.id}>{s.name}</option>)}</select></label>:<details className="store-picker"><summary>选择店铺（已选 {selectedIds.length}/3）</summary><fieldset disabled={busy||storesLoading} aria-label="选择店铺">{stores.map(store=>{
 const checked=selectedIds.includes(store.id);
 return <label key={store.id} ><input type="checkbox" checked={checked} disabled={!checked&&selectedIds.length>=3} onChange={e=>selectStores((e.target.checked?[...selectedIds,store.id]:selectedIds.filter(id=>id!==store.id)).join(','))}/>{store.name}</label>;
})}</fieldset></details>}<button className="text-link" disabled={busy||storesLoading} onClick={()=>void loadStores()}><RefreshCw size={17} className={storesLoading?'spin':''} aria-hidden="true"/>{storesLoading?'读取中…':'刷新店铺'}</button>{storeError&&<span role="alert" className="orange-text">{storeError}</span>}</div>}<ol className="steps" aria-label="调价步骤">{[weekend?'上传报名表':'上传价格表','检查数据','执行结果'].map((label,i)=><li key={label} className={i+1===step?'current':i+1<step?'done':''}><span>{i+1<step?<CheckCheck size={18}/>:i+1}</span><strong>{label}</strong></li>)}</ol><div className="notice"><Info size={19}/><div><strong>{(job?.summary.mode??mode)==='WeekendEnrollment'?'实际周末活动报名：只保存本周末活动的报名价格。':(job?.summary.mode??mode)==='PriceCut'?'实际调价：会修改真实店铺的价格和活动。':(job?.summary.mode??mode)==='ReadOnly'?'只读取真实价格，不修改店铺。':'模拟执行不会操作真实店铺。'}</strong><span>{(job?.summary.mode??mode)==='WeekendEnrollment'?' 上传产品、SKU、报名价格，无需调价动作和活动选择。':(job?.summary.mode??mode)==='PriceCut'?' 按各店实时活动价判断升降，无需拆表；提价退出后重报原活动，降价直接修改，无活动时可报名普通活动。折扣不足5%或目标高于原价时，退出活动后将原价改为目标价；折扣超过80%时，降低原价至目标价的4倍，再设置目标活动价，最终折扣75%；身份不明确、审核或平台限制仍待核对；临时失败先处理后重试；网络或页面卡顿重试（30秒至5分钟间隔）；状态待确认先回读再安全续跑；每项最多6次尝试（含首次），达到上限转待核对；保存结果未知时先核验，禁止盲目重复保存。':(job?.summary.mode??mode)==='ReadOnly'?' 读数来自所选紫鸟配置，平台卖家账号未独立核验。缺少商品 ID 时列为待核对；不保存价格、不退出或报名活动。':' 当前模拟商品基础价 100，促销价 80，活动范围 20–95。'}</span></div></div>{weekend&&<div className="notice"><Info size={19}/><div><strong>本批周末活动：{job?.summary.weekend?.label??weekendPeriod?.label??'正在识别日期…'}</strong><p>按北京时间本周五至周日识别；仅报名日期一致的唯一普通活动，不选择补贴或新提案，不改原价、不退出其他活动。激活或预约价格核验后即完成报名。</p></div></div>}{job?.summary.mode==='PriceCut'&&!job.summary.basePrices&&<div className="notice">这是升级前创建的任务，保留原操作范围，不自动改原价；如需三种调价，请重新上传新建任务。</div>}{error&&<div className="error-banner" role="alert">{error}<button onClick={()=>setError('')} aria-label="关闭错误"><X size={18} aria-hidden="true"/></button></div>}
 {jobId?<>{job?<><JobProgress job={job} events={events} busy={busy} onAction={action} onRefresh={()=>setRefresh(v=>v+1)}/><RowTable weekend={weekend} rows={[]} jobRows={job.rows}/><div className="action-bar"><button className="button" onClick={reset}><ArrowLeft size={16}/>上传新批次</button><small>关闭网页后，本地服务仍会继续处理当前任务。</small></div></>:<div className="loading-block">正在读取任务…<button className="text-link" onClick={()=>setRefresh(v=>v+1)}>重试</button></div>}</>:!info?<UploadPanel weekend={weekend} busy={busy} onFile={upload} onSample={()=>{setMode('Simulation');void upload(new File(['\ufeff店铺,站点,SKU,目标售价,目标基础售价,是否允许退出活动,是否允许修改基础售价,备注\r\n示例店铺A,BR,DEMO-001,75,,否,否,活动内降价\r\n示例店铺A,BR,DEMO-002,90,,是,否,提价重新报名\r\n示例店铺A,BR,DEMO-003,110,120,否,是,修改基础售价\r\n示例店铺A,BR,DEMO-004,80,,否,否,无需调整\r\n示例店铺A,BR,DEMO-005,90,,否,否,权限缺失需核对\r\n示例店铺A,BR,DEMO-006,0,,否,否,无效价格\r\n示例店铺A,BR,DEMO-007,75,,否,否,重复商品\r\n示例店铺A,BR,DEMO-007,76,,否,否,重复商品\r\n'],'模拟调价样例.csv',{type:'text/csv'}));}}/>:<><div className="file-summary"><div className="file-identity"><span className="file-icon"><FileSpreadsheet size={24}/></span><div><strong>{info.fileName}</strong><small>{currentSheet?.rowCount} 条数据 · {sheet}</small></div><button className="text-link" disabled={busy} onClick={reset}>更换文件</button></div>{validation?<div className="validation-count"><span>有效 {valid} {allStores?'项':'行'}</span><b>/</b><span className="orange-text">异常 {validation.rows.length-valid} {allStores?'项':'行'}</span></div>:<span className="muted">等待数据检查</span>}</div>{allStores&&<div className="notice"><Info size={19}/><div><strong>{selectedStore==='all'?'全部支持的美客多店铺':stores.filter(s=>selectedStore.split(',').includes(s.id)).map(s=>s.name).join('、')||'请先选择店铺'}</strong><span> 表格中的 SKU 将应用到所选店铺，无需填写店铺和站点；找不到 SKU 时跳过该项。</span>{validation?.stores&&<p>本批 {validation.stores.length} 家店铺，共 {validation.rows.length} 项：{validation.stores.map(s=>s.name).join('、')}</p>}{validation?.warnings?.map(w=><p key={w}>{w}</p>)}</div></div>}<div className="import-controls">{info.sheets.length>1&&<label>工作表<select value={sheet} onChange={e=>{const s=info.sheets.find(s=>s.name===e.target.value)!;setSheet(s.name);setMapping(mappingForMode(s.suggestedMapping));setValidation(null);}}>{info.sheets.map(s=><option key={s.name}>{s.name}</option>)}</select></label>}{!allStores&&!mapping.site&&<label>本批次站点<select value={site} onChange={e=>{setSite(e.target.value);setValidation(null);}}><option value="">请选择站点</option>{[['BR','巴西'],['MX','墨西哥'],['CL','智利'],['CO','哥伦比亚'],['AR','阿根廷'],['UY','乌拉圭'],['PE','秘鲁']].map(([code,label])=><option value={code} key={code}>{label} · {code}</option>)}</select></label>}<button className="text-link" onClick={()=>setShowMapping(!showMapping)}><SlidersHorizontal size={16}/>{showMapping?'收起字段映射':'查看字段映射'}</button></div>{showMapping&&<section className="mapping-panel"><h2>字段映射</h2><p>将表格中的列对应到程序字段，带 * 为必填。</p><ColumnMapper weekend={weekend} allStores={allStores} headers={currentSheet?.headers??[]} mapping={mapping} onChange={value=>{setMapping(value);setValidation(null);}}/></section>}{validation?<RowTable weekend={weekend} rows={validation.rows}/>:<section className="validation-empty"><CheckCheck size={28}/><h2>表格已读取，检查后即可执行</h2><p>检查重复商品、价格格式与必填信息，异常行会单独列出。</p><button className="button primary" disabled={busy||(allStores&&(!selectedStore||storesLoading))||(!allStores&&!mapping.store)||!mapping.sku||!mapping.targetPrice||(!allStores&&!mapping.site&&!site)} onClick={check}>{busy?'正在检查…':'检查数据'}</button></section>}{validation&&actual&&<div className="notice"><Info size={19}/><label><input type="checkbox" checked={confirmedValidation===validation.validationId} onChange={e=>setConfirmedValidation(e.target.checked?validation.validationId:null)}/> {weekend?`我已核对所选店铺，确认按表格 SKU 与报名价格报名 ${weekendPeriod?.label??'本周末'} 的唯一普通活动，不改原价、不退出其他活动。`:'我已核对本批全部店铺范围'}{!weekend&&<>及各紫鸟配置中的实际卖家，确认按预览表执行真实调价。只按精确 SKU 或已确认商品 ID 操作；同一精确 SKU 的不同商品会全部按目标价处理并分别核验；商品、SKU、原价、活动及价格相同的重复展示只处理一次。旧式无 SKU 标签商品会到详情页确认身份与规格；旧式链接原价由多个 SKU 共用时，本次确认允许按已识别商品的目标价统一修改父链接价格，未在表格中单列的关联规格也会同步变价；同一链接在表中出现不同目标价时仍列待核对，等待指定统一价。按实时价格自动判断提价或降价，不受表内旧动作标签限制；提价会停止参与并重报普通活动；补贴或秒杀活动先比较净收款额：当前收益更高或相同则保留并单独标记，无法准确试算则待核对；仅目标普通活动收益更高且校验通过时允许退出转报，已预约活动不当作已生效，无活动时可报名唯一普通活动。第三种分两类：折扣不足5%或目标高于原价时，允许退出活动并将商品原价改为表格目标价，不再报名；折扣超过80%时，允许退出活动、将原价降至目标价的4倍，再报名普通活动并设置表格目标价，最终折扣75%。原价与活动价分阶段记录并分别核验；原价已达目标时只退出仍生效的活动。不参与新提案、不勾选额外折扣或广告。</>}</label></div>}<div className="action-bar"><a href={templateUrl} className="button"><Download size={16}/>下载模板</a><div className="button-row">{validation&&<button className="button" disabled={busy} onClick={check}>重新检查</button>}{mode==='PriceCut'&&validation&&parallelCount>=2&&parallelCount<=3&&<button className="button" disabled={busy||confirmedValidation!==validation.validationId} onClick={()=>void start(true)}>{parallelCount} 家店并行调价</button>}<button className="button primary" disabled={!validation||!valid||busy||(actual&&confirmedValidation!==validation.validationId)||(weekend&&!weekendPeriod)} onClick={()=>void start()}><Play size={17}/>{busy?'处理中…':`${mode==='WeekendEnrollment'?'开始周末活动报名':mode==='PriceCut'?'开始实际调价':mode==='ReadOnly'?'开始只读核对':'开始模拟'}${validation?`（${valid} ${allStores?'项':'行'}）`:''}`}</button></div></div></>}
 </>;
}
