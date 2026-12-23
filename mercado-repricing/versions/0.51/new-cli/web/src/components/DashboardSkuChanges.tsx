import {api} from '../api/client';
import {fetchSnapshot,readSnapshot,skuPeriods,skuSnapshotKey,skuSnapshotUrl} from '../api/dashboardSnapshot';
import {AnimatedNumber} from './AnimatedNumber';
import {useEffect,useState,type ReactNode} from 'react';
import {Activity,CalendarDays,Flame,Search,ShieldAlert,Sparkles,TrendingDown,Zap} from 'lucide-react';
import '../sku-anomaly.css';
import {percent} from '../api/dashboard';
import {useDashboardCurrency} from './DashboardCurrency';

type Sale={sku:string;name:string;sales:number;units:number};
type Comparison={start:string;end:string;previousStart:string;previousEnd:string;current:Sale[];previous:Sale[];historicalPrices?:Record<string,{date:string;price:number}>;missingOnline?:number;onlinePrices?:Record<string,number|null>;marginChanges?:Record<string,{previous:number|null;current:number|null}>;warnings?:string[]};
const range=(start:string,end:string)=>start===end?end:`${start} 至 ${end}`;
const signed=(n:number)=>n>0?`+${n}`:String(n);

export function DashboardSkuChanges({shop,date,navigation,animate}:{shop:string;date:string;navigation:ReactNode;animate:boolean}){
 const units=(value:number|null|undefined)=>String(Math.round(value??0));
 const rise=(value:number|null|undefined)=>signed(Math.round(value??0));
 const {amount}=useDashboardCurrency();
 const [days,setDays]=useState(1),[tab,setTab]=useState('all'),[query,setQuery]=useState(''),[retry,setRetry]=useState(0),[limit,setLimit]=useState(15);
 const [selection,setSelection]=useState<{key:string;sku:string}>();
 const [results,setResults]=useState<Record<number,{data?:Comparison;error?:string;loadingReferences?:boolean}>>({});
 const snapshotKey=skuSnapshotKey(shop,date,days);
 const key=snapshotKey;
 useEffect(()=>{
  const controller=new AbortController();
  const saved=readSnapshot<Comparison>(snapshotKey);
  if(saved)return;
  setResults(previous=>({...previous,[days]:{}}));
  void api<Comparison>(skuSnapshotUrl(shop,date,days)+'&summary=true',{signal:controller.signal})
   .then(data=>{if(!controller.signal.aborted)setResults(previous=>({...previous,[days]:{data,loadingReferences:true}}));})
   .catch(()=>{})
   .then(()=>{if(controller.signal.aborted)return;return fetchSnapshot<Comparison>(snapshotKey,skuSnapshotUrl(shop,date,days),controller.signal)
   .then(data=>{if(!controller.signal.aborted)setResults(previous=>({...previous,[days]:{data}}));})
   .catch(e=>{if(!controller.signal.aborted)setResults(previous=>({...previous,[days]:{data:previous[days]?.data,error:e instanceof Error?e.message:'读取失败'}}));});});
  return()=>controller.abort();
 },[shop,date,days,snapshotKey,retry]);
 const comparison=results[days]?.data??readSnapshot<Comparison>(snapshotKey);
 const error=comparison?undefined:results[days]?.error;
 const group=(sales:Sale[])=>{
  const map=new Map<string,Sale>();
  for(const row of sales){const sku=row.sku.trim().toUpperCase();if(!sku)continue;const old=map.get(sku);map.set(sku,{...row,sku,units:row.units+(old?.units??0),sales:row.sales+(old?.sales??0)});}
  return map;
 };
 const current=group(comparison?.current??[]),previous=group(comparison?.previous??[]);
 const rows=[...new Set([...current.keys(),...previous.keys()])].map(sku=>{
  const a=previous.get(sku),b=current.get(sku),before=a?.units??0,after=b?.units??0,delta=after-before;
  const history=comparison?.historicalPrices?.[sku];
  const reference=after===0?comparison?.onlinePrices?.[sku]:null;
  const oldPrice=a&&before>0?a.sales/before:history?.price??null,newPrice=b&&after>0?b.sales/after:reference??null;
  const margins=comparison?.marginChanges?.[sku];
  const marginDelta=margins?.previous!=null&&margins.current!=null?(margins.current-margins.previous)*100:null;
  return {sku,name:b?.name||a?.name||sku,before,after,delta,change:before>0?delta/before:null,oldPrice,newPrice,history:before===0?history:undefined,reference,margins,marginDelta,oldSales:a?.sales??0,newSales:b?.sales??0};
 }).filter(row=>row.delta!==0).sort((a,b)=>Math.abs(b.delta)-Math.abs(a.delta)||a.sku.localeCompare(b.sku));
 const up=rows.filter(r=>r.delta>0),down=rows.filter(r=>r.delta<0),transitions=rows.filter(r=>r.before===0||r.after===0);
 const filters=[{id:'all',label:'全部变化',rows},{id:'up',label:'销量上涨',rows:up},{id:'down',label:'销量下跌',rows:down},{id:'zero',label:'断流/破零',rows:transitions}];
 const visible=(filters.find(f=>f.id===tab)?.rows??rows).filter(r=>`${r.sku} ${r.name}`.toLowerCase().includes(query.trim().toLowerCase()));
 const top=down[0],star=up[0],risk=rows.filter(r=>(r.margins?.current??0)<0).sort((a,b)=>a.margins!.current!-b.margins!.current!)[0];
 const selected=selection?.key===key?rows.find(r=>r.sku===selection.sku):undefined;
 const select=(sku:string)=>setSelection({key,sku});
 const activeRow=selected??top??star;
 const gained=up.reduce((sum,r)=>sum+r.delta,0),lost=down.reduce((sum,r)=>sum+r.delta,0),share=gained-lost?gained/(gained-lost):0;
 const net=rows.reduce((sum,r)=>sum+r.newSales-r.oldSales,0);
 const changeLabel=(change:number|null)=>change==null?'新增':`${change>0?'+':''}${percent(change)}`;
 const marginValue=activeRow?.margins?.current;
 const marginTone=marginValue==null?'':marginValue<0?'loss':marginValue>=.15?'gain':'caution';
 const diagnosis=activeRow?.after===0?'销量已归零，建议核查商品库存、链接状态和曝光变化。':activeRow?.before===0?'本期恢复成交，建议跟踪后续销量和毛利率。':activeRow&&activeRow.delta<0?'销量较对比期下跌，建议结合成交价、库存和曝光排查。':'销量较对比期上涨，建议结合成交价和毛利率观察是否持续。';
 return <section id="dashboard-sku-changes" className={`sku-p2 ${animate?'dashboard-motion-on':''}`}>
  <header className="sku-p2-toolbar">{navigation}<div className="sku-p2-dates">
   <span className="sku-p2-date"><CalendarDays size={14}/> 对比窗口： <strong>{comparison?range(comparison.previousStart,comparison.previousEnd):'—'} <i>→</i> {comparison?range(comparison.start,comparison.end):date}</strong></span>
   <select aria-label="SKU 异动对比周期" value={days} onChange={e=>{setDays(Number(e.target.value));setLimit(15);}}>{skuPeriods.map(n=><option key={n} value={n}>{n===1?'所选日期对前一天':`近 ${n} 天对前 ${n} 天`}</option>)}</select>
  </div></header>
  {comparison&&results[days]?.loadingReferences&&<p role="status">正在同步归零商品的 UpSeller 在线价并补查历史成交价…</p>}
  {!!comparison?.missingOnline&&<p role="alert">{comparison.missingOnline} 个归零商品未确认价格 <button className="button" onClick={()=>setRetry(n=>n+1)}>重新同步</button></p>}
  {comparison&&results[days]?.error&&<p role="alert">参考价补查失败。 <button className="button" onClick={()=>setRetry(n=>n+1)}>重试</button></p>}
  {error?<div className="sku-p2-card ranking-empty" role="alert">{error} <button className="button" onClick={()=>setRetry(n=>n+1)}>重试</button></div>:!comparison?<div className="sku-p2-card ranking-empty" role="status">正在读取 SKU 销量对比…</div>:<>
   <div className="sku-p2-summary">
    <article className="sku-p2-hero">
     <div className="sku-p2-line"><h3><TrendingDown size={15}/> 最大销量跳水警示 · TOP DROP</h3><small>{days===1?`${Number(date.slice(5,7))}月${Number(date.slice(8))}日异动`:`近 ${days} 天异动`}</small></div>
     {top?<button className="sku-p2-hero-product" onClick={()=>select(top.sku)}>
      <div className="sku-p2-hero-count"><strong><AnimatedNumber value={top.before} formatter={units} active={animate}/> → <AnimatedNumber value={top.after} formatter={units} active={animate} delay={75}/> 件</strong><span>▼ {signed(top.delta)} 件 · {changeLabel(top.change)}</span></div>
      <b>{top.name}</b><small>SKU: {top.sku} · 销售额变动 {amount(top.newSales-top.oldSales)} · 毛利率 {percent(top.margins?.current)}</small>
     </button>:<p>本期暂无销量下跌</p>}
     <div className="sku-p2-hero-footer"><div><strong><AnimatedNumber value={down.filter(r=>r.after===0).length} formatter={units} active={animate} delay={120}/> 款归零</strong><small>销量下跌至 0 件的商品</small></div><div><strong><AnimatedNumber value={lost} formatter={rise} active={animate} delay={180}/> 件</strong><small>下跌单品合计流失销量</small></div></div>
    </article>
    <article className="sku-p2-card sku-p2-growth">
     <div className="sku-p2-line"><h3><Flame size={16}/> 破零与爆单增长星</h3><span className="sku-p2-chip gain">{up.length} 款上涨 ({signed(gained)} 件)</span></div>
     {star?<button className="sku-p2-star" aria-pressed={selected?.sku===star.sku} onClick={()=>select(star.sku)}><div className="sku-p2-line gain"><b>{star.sku}{star.before===0?' · 破零新增':''}</b><b>{star.before} → {star.after} 件 ({signed(star.delta)})</b></div><strong>{star.name}</strong><div className="sku-p2-line"><small>成交均价 {amount(star.newPrice)}</small><small className="gain">毛利 {percent(star.margins?.current)}</small></div></button>:<p>本期暂无销量上涨</p>}
     {up.slice(1,3).map(r=><button key={r.sku} className="sku-p2-runner sku-p2-line" aria-pressed={selected?.sku===r.sku} onClick={()=>select(r.sku)}><span>{r.name} ({r.sku})</span><b className="gain">{signed(r.delta)} 件 · {changeLabel(r.change)}</b></button>)}
    </article>
    <article className="sku-p2-card sku-p2-risk">
     <div className="sku-p2-line"><h3>异动结构与风控雷达</h3><Activity size={15}/></div>
     <div className="sku-p2-line sku-p2-split"><b className="gain">上涨 {signed(gained)} 件 ({Math.round(share*100)}%)</b><b className="loss">下跌 {signed(lost)} 件 ({gained-lost?100-Math.round(share*100):0}%)</b></div>
     <div className="sku-p2-track sku-p2-split-bar" aria-hidden="true"><i className="gain-bar" style={{width:`${share*100}%`}}/><i className="loss-bar" style={{width:`${lost?(1-share)*100:0}%`}}/></div>
     <div className="sku-p2-line"><small>净销量差：{signed(gained+lost)} 件</small><small>GMV净变动：<b className={net<0?'loss':'gain'}>{amount(net)}</b></small></div>
     {risk?<button className="sku-p2-alert" onClick={()=>select(risk.sku)}><div className="sku-p2-line loss"><b><ShieldAlert size={14}/> 负毛利黑洞预警</b><b>{percent(risk.margins?.current)}</b></div><strong>{risk.name} ({risk.sku})</strong><small>参考价 {amount(risk.newPrice)} · {risk.before} → {risk.after} 件</small></button>:<p className="sku-p2-risk-empty">异动商品中暂无已识别的负毛利</p>}
    </article>
   </div>
   <div className="sku-p2-workspace">
    <div className="sku-p2-card sku-p2-list">
     <header className="sku-p2-list-header"><div><h2>SKU 销量异动榜 <span className="sku-p2-chip">共 {visible.length} 款异动单品</span></h2><p>点击任意单品行，查看销量、价格与毛利变化</p></div>
      <div className="sku-p2-controls"><div className="sku-p2-filters" role="group" aria-label="异动方向">{filters.map(f=><button key={f.id} aria-pressed={tab===f.id} onClick={()=>{setTab(f.id);setLimit(15);}}>{f.label} ({f.rows.length})</button>)}</div><label className="sku-p2-search"><Search size={14}/><input aria-label="搜索异动 SKU 或产品" placeholder="搜索 SKU / 产品…" value={query} onChange={e=>{setQuery(e.target.value);setLimit(15);}}/></label></div>
     </header>
     <div className="sku-p2-table"><div className="sku-p2-columns sku-p2-column-head" aria-hidden="true"><span>产品名称 / SKU 编码</span><span>销量跃迁与幅度</span><span>成交均价 / 参考价</span><span>预估毛利率</span></div>
     {visible.slice(0,limit).map(r=>{
      const priceChange=r.oldPrice!=null&&r.oldPrice>0&&r.newPrice!=null?r.newPrice/r.oldPrice-1:null;
      const tone=r.delta<0?'loss':'gain';
      return <button key={r.sku} className={`sku-p2-columns sku-p2-row ${tone}`} aria-pressed={selected?.sku===r.sku} onClick={()=>select(r.sku)}>
       <span className="sku-p2-product"><strong title={r.name}>{r.name}</strong><span><code>{r.sku}</code>{(r.after===0||r.before===0)&&<small className="sku-p2-chip">{r.after===0?'本期归零':'破零新增'}</small>}</span></span>
       <span className="sku-p2-volume"><span><b>{r.before} <i>→</i> <strong>{r.after} 件</strong></b> <small className="sku-p2-chip">{signed(r.delta)} 件 · {changeLabel(r.change)}</small></span><span className="sku-p2-track" aria-hidden="true"><i className={r.delta<0?'loss-bar':'gain-bar'} style={{width:`${Math.abs(r.delta)/Math.abs(rows[0].delta)*100}%`}}/></span></span>
       <span>{amount(r.oldPrice)} → <strong>{r.after===0&&r.newPrice==null?(results[days]?.loadingReferences?'同步中…':'未确认'):amount(r.newPrice)}</strong><small>{[priceChange!=null?percent(Math.abs(priceChange)<.00005?0:priceChange):null,r.history?`上次成交 ${r.history.date}`:r.reference!=null?'UpSeller 在线售价':null].filter(Boolean).join(' · ')||'—'}</small></span>
       <span>{percent(r.margins?.previous)} → <strong className={(r.margins?.current??0)<0?'loss':''}>{percent(r.margins?.current)}</strong><small>{r.marginDelta==null?'—':`${signed(Number(r.marginDelta.toFixed(2)))==='0'?'0.00':`${r.marginDelta>0?'+':''}${r.marginDelta.toFixed(2)}`} 个百分点`}</small></span>
      </button>;
     })}</div>
     {visible.length===0&&<p className="ranking-empty">当前条件下暂无销量异动</p>}
     {visible.length>limit&&<button type="button" className="ranking-more" onClick={()=>setLimit(n=>n+20)}>查看更多（共 {visible.length} 个 SKU）</button>}
    </div>
    <aside className="sku-p2-card sku-p2-detail" aria-label="单品异动归因透视">
     <header className="sku-p2-line"><h3><Sparkles size={16}/> 单品异动归因透视</h3>{activeRow&&<code className="sku-p2-chip gain">{activeRow.sku}</code>}</header>
     {activeRow?<><div className="sku-p2-inset"><strong>{activeRow.name}</strong><div className="sku-p2-tag gain"><Zap size={12}/> {activeRow.after===0?'突发断流 · 排查库存与排名':activeRow.before===0?'破零新增 · 跟踪成交':'销量异动 · 核对售价与曝光'}</div>
      <div className="sku-p2-detail-metrics"><div><small>本期销售额贡献</small><strong><AnimatedNumber value={activeRow.newSales} formatter={amount} active={animate}/></strong><small>上期 {amount(activeRow.oldSales)}</small></div><div><small>销售额净差</small><strong className={activeRow.newSales<activeRow.oldSales?'loss':'gain'}><AnimatedNumber value={activeRow.newSales-activeRow.oldSales} formatter={amount} active={animate} delay={80}/></strong><small>销量 {activeRow.before} → {activeRow.after} 件</small></div></div>
     </div><div className="sku-p2-inset"><div className="sku-p2-line"><small>当前预估毛利率健康度</small><b className={marginTone}>{percent(marginValue)}</b></div><div key={activeRow.sku} className="sku-p2-track sku-p2-health" aria-hidden="true"><i className={marginTone} style={{width:`${marginValue==null?0:marginValue<0?100:Math.min(marginValue/.3*100,100)}%`}}/></div><div className="sku-p2-line"><small>亏损红线 0%</small><small>健康及格线 15%</small><small>高利 30%+</small></div></div>
     <div className="sku-p2-inset sku-p2-diagnosis"><b className="gain">运营行动诊断建议</b><p>{diagnosis}</p></div></>:<p className="ranking-empty">暂无单品可分析</p>}
    </aside>
   </div>
   {comparison.warnings?.map(w=><p className="sku-p2-warning" key={w}>{w}</p>)}
  </>}
 </section>;
}
