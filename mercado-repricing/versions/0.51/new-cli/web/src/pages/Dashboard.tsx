import {clearSkuSnapshots,clearSnapshots,fetchSnapshot,readSnapshot,loadSku,skuPeriods} from '../api/dashboardSnapshot';
import {DashboardRanking} from '../components/DashboardRanking';
import {DashboardSkuChanges} from '../components/DashboardSkuChanges';
import {DashboardCurrency,useDashboardCurrency} from '../components/DashboardCurrency';
import {useEffect,useRef,useState} from 'react';
import {CalendarDays,RefreshCw,ChartPie,Info,ShoppingCart} from 'lucide-react';
import {api,message} from '../api/client';
import {dashboardDataUrl,defaultReportDate,money as formatMoney,percent,type BatchMapping,type DashboardData,type DashboardShop} from '../api/dashboard';
import {SalesTrend,CategoryDonut} from '../components/DashboardCharts';
import {DashboardGoals,DashboardPace,GoalEditor} from '../components/DashboardGoals';
import {FullComparison,SkuScatter} from '../components/DashboardAnalysis';
import {ExchangeRate} from '../components/ExchangeRate';
import {AnimatedNumber} from '../components/AnimatedNumber';
import '../dashboard-motion.css';

const count=(value:number|null|undefined)=>value==null?'—':Math.round(value).toLocaleString();
const growth=(value:number|null|undefined)=>value==null?'—':`${value>=0?'▲ +':'▼ '}${percent(value)}`;

export default function Dashboard({active,onSettings}:{active:boolean;onSettings:()=>void}){
 const [dashboardSection,setDashboardSection]=useState("dashboard-overview");
 const [currency,setCurrency]=useState<'BRL'|'CNY'>('BRL'),[rate,setRate]=useState<number|null>(null);
 const display={currency,rate:currency==='CNY'?(rate??1):1};
 const money=(value:number|null|undefined)=>formatMoney(value==null?value:value*display.rate);
 const symbol=currency==='CNY'?'¥':'R$';
 const [stores,setStores]=useState<DashboardShop[]>([]),[shop,setShop]=useState(''),[selectedDate,setSelectedDate]=useState(defaultReportDate),[data,setData]=useState<DashboardData|null>(null),[error,setError]=useState(''),[busy,setBusy]=useState(true);
 const [skuGeneration,setSkuGeneration]=useState(0);
 const skuKey=JSON.stringify([shop,selectedDate,skuGeneration]);
 const [batches,setBatches]=useState<BatchMapping|null>(null),[batchError,setBatchError]=useState('');
 const preload=useRef<{shop:string;date:string;controller:AbortController}|null>(null);
 const attempted=useRef(new Set<string>()),[preloadRevision,nextPreload]=useState(0);
 const request=useRef<AbortController|null>(null),version=useRef(0),cache=useRef(new Map<string,DashboardData>());
 useEffect(()=>{
  let controller:AbortController;
  function readStores(){preload.current?.controller.abort();preload.current=null;attempted.current.clear();controller?.abort();request.current?.abort();version.current++;cache.current.clear();setShop('');setData(null);setStores([]);setError('');setBusy(true);controller=new AbortController();const signal=controller.signal;
   api<DashboardShop[]>('/dashboard/stores',{signal}).then(s=>{if(signal.aborted)return;setStores(s);let saved='';try{saved=localStorage.getItem('dashboard.shop')??'';}catch{}setShop(s.find(x=>x.id===saved)?.id??s.find(x=>/店2$/.test(x.id))?.id??s[0]?.id??'');if(s.length===0){setError('每日推送配置中没有 Meli 店铺。');setBusy(false);}}).catch(e=>{if(!signal.aborted){setError(message(e));setBusy(false);}});
  }
  function sourceChanged(){clearSnapshots();setSkuGeneration(n=>n+1);readStores();}
  readStores();window.addEventListener('dashboard-source-changed',sourceChanged);return()=>{preload.current?.controller.abort();controller.abort();request.current?.abort();window.removeEventListener('dashboard-source-changed',sourceChanged);};
 },[]);
 useEffect(()=>{const controller=new AbortController();api<BatchMapping>('/dashboard/batches',{signal:controller.signal}).then(setBatches).catch(e=>{if(!controller.signal.aborted)setBatchError(message(e));});function imported(event:Event){controller.abort();setBatches((event as CustomEvent<BatchMapping>).detail);setBatchError('');}window.addEventListener('dashboard-batches-changed',imported);return()=>{controller.abort();window.removeEventListener('dashboard-batches-changed',imported);};},[]);
 async function load(id:string,date:string,refresh=false){request.current?.abort();const controller=new AbortController();request.current=controller;const current=++version.current;const key=`${id}|${date}`;setBusy(true);setError('');try{const result=await fetchSnapshot<DashboardData>("overview:"+key,dashboardDataUrl(id,date,refresh),controller.signal,refresh);if(current===version.current){if(cache.current.size>=32)cache.current.clear();cache.current.set(key,result);setData(result);}}catch(e){if(!controller.signal.aborted&&current===version.current){const saved=cache.current.get(key)??readSnapshot<DashboardData>("overview:"+key);setData(saved);setError(message(e));}}finally{if(current===version.current&&!controller.signal.aborted)setBusy(false);}}
 useEffect(()=>{if(!shop)return;setError('');try{localStorage.setItem('dashboard.shop',shop);}catch{}const key=`${shop}|${selectedDate}`;const saved=cache.current.get(key)??readSnapshot<DashboardData>("overview:"+key);setData(saved??null);void load(shop,selectedDate);return()=>{request.current?.abort();version.current++;};},[shop,selectedDate]);
 function refreshBoth(){
  clearSkuSnapshots(shop,selectedDate);
  setSkuGeneration(n=>n+1);
  void load(shop,selectedDate,true);
 }
 const [monthTarget,setMonthTarget]=useState<{date:string;shops:DashboardShop[]}|null>(null);
 useEffect(()=>{
  if(!shop||!selectedDate)return;
  const controller=new AbortController();
  api<DashboardShop[]>(`/dashboard/stores?reportDate=${selectedDate}`,{signal:controller.signal})
   .then(shops=>{if(!controller.signal.aborted)setMonthTarget({date:selectedDate,shops});})
   .catch(()=>{});
  return()=>controller.abort();
 },[shop,selectedDate]);
 const goal=monthTarget?.date===selectedDate?monthTarget.shops.find(store=>store.id===shop):undefined;
 const editor=goal&&<GoalEditor key={JSON.stringify([shop,selectedDate])} shop={goal} date={selectedDate} onSave={(month,value)=>{
  if(month===selectedDate.slice(0,7))setMonthTarget(old=>old&&{...old,shops:old.shops.map(s=>s.id===value.id?value:s)});
 }}/>;
 const updating=busy;
 useEffect(()=>{
  const running=preload.current;
  if(running&&(running.date!==selectedDate||(!active&&running.shop!==shop)||(updating&&running.shop!==shop))){
   running.controller.abort();
   preload.current=null;
   attempted.current.delete(JSON.stringify([running.shop,running.date]));
  }
  if(!active||!shop||updating||error||preload.current)return;
  const needsPreload=(store:DashboardShop)=>{
   const key=JSON.stringify([store.id,selectedDate]);
   return store.id!==shop&&!attempted.current.has(key)&&
    !readSnapshot(`overview:${store.id}|${selectedDate}`);
  };
  const next=stores.find(store=>/店(?:铺)?\s*1$/.test(store.id)&&needsPreload(store))??stores.find(needsPreload);
  if(!next)return;
  const controller=new AbortController();
  const task={shop:next.id,date:selectedDate,controller};
  preload.current=task;
  attempted.current.add(JSON.stringify([next.id,selectedDate]));
  const overviewKey=`overview:${next.id}|${selectedDate}`;
  void fetchSnapshot<DashboardData>(overviewKey,dashboardDataUrl(next.id,selectedDate),controller.signal).catch(()=>{}).finally(()=>{
   if(preload.current!==task)return;
   preload.current=null;
   nextPreload(n=>n+1);
  });
 },[active,shop,selectedDate,stores,updating,error,preloadRevision]);
 useEffect(()=>{
  if(!active||!shop||!selectedDate)return;
  let stopped=false;
  async function preloadSku(){
   const ids=[shop,...stores.map(store=>store.id).filter(id=>id!==shop)];
   for(const id of ids)for(const days of skuPeriods){
    if(stopped)return;
    try{await loadSku(id,selectedDate,days).full;}catch{/* Retry on demand. */}
   }
  }
  void preloadSku();
  return()=>{stopped=true;};
 },[active,shop,selectedDate,stores,skuGeneration]);
 const rankingView=dashboardSection==='dashboard-ranking';
 const marginView=dashboardSection==='dashboard-scatter';
 const overviewView=dashboardSection==='dashboard-overview';
 const contributionView=dashboardSection==='dashboard-contribution';
 const skuView=dashboardSection==='dashboard-sku-changes';
 const navigation=<nav className="dashboard-quick-nav" aria-label="数据看板快速导航">{[['dashboard-overview','经营概览'],['dashboard-sku-changes','SKU 异动'],['dashboard-contribution','策略贡献'],['dashboard-scatter','毛利分布'],['dashboard-ranking','销售排行']].map(([id,label])=><button type="button" key={id} aria-current={dashboardSection===id?'location':undefined} onClick={()=>setDashboardSection(id)}>{label}</button>)}</nav>;
 const monthLabel=data&&data.monthThrough.slice(0,7)!==new Date().toLocaleDateString('sv-SE',{timeZone:'Asia/Shanghai'}).slice(0,7)?`${Number(data.monthThrough.slice(5,7))}月`:'本月';
 return <DashboardCurrency.Provider value={display}><div className={`dashboard-page ${active?'is-active':''}`}><header className="dashboard-header"><h1>数据看板</h1><label className="dashboard-store"><span className="sr-only">选择数据店铺</span><span aria-hidden="true" className="store-mark">M</span><select value={shop} onChange={e=>{setBusy(true);setShop(e.target.value);}} disabled={!stores.length}>{stores.length?stores.map(s=><option key={s.id} value={s.id}>{s.name} · Mercado Livre</option>):<option>尚未连接数据源</option>}</select></label><ExchangeRate active={active} onRate={setRate}/><div className="dashboard-currency" role="group" aria-label="显示币种"><button type="button" aria-pressed={currency==='BRL'} onClick={()=>setCurrency('BRL')}>BRL R$</button><button type="button" aria-pressed={currency==='CNY'} disabled={rate===null} title={rate===null?'等待汇率报价':undefined} onClick={()=>setCurrency('CNY')}>CNY ¥</button></div><label className="dashboard-time" title="选择完整统计日期"><CalendarDays size={19}/><span>{selectedDate.slice(0,4)}年{Number(selectedDate.slice(5,7))}月{Number(selectedDate.slice(8,10))}日</span><input lang="zh-CN" type="date" aria-label="数据统计日期" value={selectedDate} max={defaultReportDate()} onChange={e=>{setBusy(true);setSelectedDate(e.target.value);}}/></label><button className="dashboard-refresh" title="读取本地快照" aria-label="读取本地快照" onClick={()=>{if(!shop){onSettings();return;}const saved=cache.current.get(`${shop}|${selectedDate}`)??readSnapshot<DashboardData>(`overview:${shop}|${selectedDate}`);if(saved){setError('');setData(saved);}else void load(shop,selectedDate);}} disabled={updating}><RefreshCw size={16} className={updating?'spin':''}/><span>UpSeller · {updating?'读取中…':data?`更新于 ${new Date(data.retrievedAt).toLocaleTimeString('zh-CN',{hour:'2-digit',minute:'2-digit'})}`:'连接设置'}</span></button>{data&&<button className="button" disabled={updating} onClick={refreshBoth}>重新取数</button>}</header>
 {shop&&skuView&&<DashboardSkuChanges key={skuKey} shop={shop} date={selectedDate} navigation={navigation} animate={active}/>}
 {error&&<section className="glass-card dashboard-error" role="alert"><Info/><div><h2>暂时无法读取数据</h2><p>{error}</p><button className="button primary" onClick={onSettings}>连接设置</button><button className="button" disabled={updating||!shop} onClick={refreshBoth}>重新读取</button></div></section>}
 {!skuView&&updating&&!data&&!error&&<section className="glass-card dashboard-loading" role="status"><RefreshCw className="spin"/><h2>正在读取所选店铺的数据</h2><p>经营概览与 SKU 异动正在同步读取。</p><div className="skeleton-grid">{[0,1,2,3,4,5].map(i=><div key={i}/>)}</div></section>}
 {!data&&goal&&<section className="glass-card target-card business-goals">
  <h2>{monthLabel}经营目标{editor}</h2>
  <p>GMV 目标 {goal.targetBrl!=null?`R$ ${goal.targetBrl.toLocaleString()}`:`¥${goal.targetCny.toLocaleString()}`}</p>
  <p>订单目标 {goal.targetOrders?.toLocaleString()??'—'} 单</p>
  <p>毛利率目标 {percent(goal.targetMargin)}</p>
 </section>}
 <div>
 {(!skuView&&(!data||overviewView)||!shop)&&navigation}
 {data&&contributionView&&<div className="dashboard-contribution-view" id="dashboard-contribution">{navigation}<FullComparison data={data} active={active}/></div>}
 {data&&overviewView&&<div className={`dashboard-grid ${busy?'refreshing':''}`} aria-busy={busy}>
  <section id="dashboard-overview" className="sales-card"><div className="sales-card-heading"><h2>所选日期销售额</h2><span>{data.reportDate.slice(5).replace('-','月')}日</span></div><div className="sales-amount">{symbol} <AnimatedNumber value={data.yesterdaySales} formatter={money} active={active}/></div><div className="sales-growth"><strong><AnimatedNumber value={data.growth} formatter={growth} active={active} delay={90}/></strong><span>较前一日</span></div><div className="sales-counts"><div><strong><AnimatedNumber value={data.yesterdayOrders} formatter={count} active={active} delay={170}/></strong><span>有效订单</span></div><div><strong><AnimatedNumber value={data.yesterdayUnits} formatter={count} active={active} delay={240}/></strong><span>件销量</span></div></div></section>
  <section className="glass-card gmv-card"><h2>{monthLabel}平台 GMV</h2><div className="gmv-amount">{symbol} <AnimatedNumber value={data.monthSales} formatter={money} active={active} delay={300}/></div><p>有效销售额 · 截至{data.monthThrough.slice(5).replace('-','月')}日</p><div className="orders-badge"><ShoppingCart size={27}/><div><strong><AnimatedNumber value={data.monthOrders} formatter={count} active={active} delay={390}/></strong><span>有效订单</span></div></div><svg className="gmv-wave" viewBox="0 0 300 120" aria-hidden="true"><path d="M0 114 Q50 108 85 72 T140 70 T205 54 T300 12" fill="none" stroke="#829bbf" strokeWidth="1"/><path d="M0 114 Q50 108 85 72 T140 70 T205 54 T300 12 V120 H0Z" fill="#7295ba12"/></svg></section>
  <aside className="dashboard-rail"><DashboardGoals editor={editor} data={data} target={goal} monthLabel={monthLabel} active={active}/><DashboardPace data={data} target={goal} active={active}/><section className="glass-card rail-metric margin-card"><h2><ChartPie color="#9ab9ff"/>所选日期预估毛利率</h2><strong><AnimatedNumber value={data.margin} formatter={percent} active={active} delay={500}/></strong><p>预估毛利 <b>{symbol} <AnimatedNumber value={data.profitBrl} formatter={money} active={active} delay={560}/></b></p><small>按成交均价、利润表成本及费用规则估算</small>{data.profitIssues.length>0&&<details><summary>查看数据提示（{data.profitIssues.length}）</summary><ul>{data.profitIssues.map((x,i)=><li key={i}>{x}</li>)}</ul></details>}</section></aside>
  <SalesTrend data={data}/><CategoryDonut data={data}/>

 </div>}
 {data&&marginView&&<div id="dashboard-scatter" className="dashboard-margin-view">{navigation}<SkuScatter data={data} batches={batches} animate={active}/></div>}
 {data&&rankingView&&<DashboardRanking data={data} batches={batches} batchError={batchError} navigation={navigation} animate={active}/>}</div></div></DashboardCurrency.Provider>;
}
