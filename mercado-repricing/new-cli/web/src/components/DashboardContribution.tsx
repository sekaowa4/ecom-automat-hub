import {AnimatedNumber} from './AnimatedNumber';
import {useState} from 'react';
import {BarChart3,CalendarDays,Layers,RotateCcw,Sparkles,Zap} from 'lucide-react';
import {percent,type DashboardData,type OrderContribution,type StrategyContribution} from '../api/dashboard';
import {useDashboardCurrency} from './DashboardCurrency';
import '../dashboard-contribution.css';

export const strategyColors:Record<string,string>={'强制起量':'#79a7ff','清仓':'#f5d36c','其他':'#51e7bf'};
const metrics=[['sales','销售额占比'],['profit','预估毛利占比'],['orders','订单占比']] as const;
const share=(value:number|null,total:number|null)=>value==null||total==null||total<=0?null:value/total;
const width=(value:number)=>Math.min(Math.max(value,0),100);
const label=(name:string)=>name==='其他'?'其他（常规在售）':name;

export function FullComparison({data,active}:{data:DashboardData;active:boolean}){
 const {amount,currency}=useDashboardCurrency();
 const [metric,setMetric]=useState<(typeof metrics)[number][0]>('sales');
 const [clearance,setClearance]=useState<Record<string,boolean>>({});
 const [selection,setSelection]=useState<{name:string;group:string}|null>(null);
 const full=data.comparison?.groups.find(g=>g.name==='Full'),other=data.comparison?.groups.find(g=>g.name==='非Full');
 const day=data.reportDate.slice(5).replace('-','月')+'日';
 const dateLabel=`${day} · 同一订单明细口径${data.comparison?` · 剔除${data.comparison.excludedOrders}笔取消/无有效商品订单`:''}`;
 if(!full||!other)return <section className="comparison-card fc"><article className="fc-panel"><h2><Zap/> Full 与非 Full 经营贡献</h2><p className="analysis-warning" role="status">{data.comparisonError??'暂未读取订单对比数据，请刷新。'}</p></article></section>;

 const sales=full.sales+other.sales,orders=full.orders+other.orders;
 const profit=full.profit==null||other.profit==null?null:full.profit+other.profit;
 const overallMargin=share(profit,sales),total={sales,profit,orders}[metric];
 const metricLabel=metrics.find(([key])=>key===metric)![1];
 const metricValue=(value:number|null)=>metric==='orders'?`${value} 单`:amount(value);
 const money=(value:number|null|undefined)=>value!=null&&value!==0?`${value<0?'−':'+'}${amount(Math.abs(value))}`:amount(value);
 const selectedGroup=selection?.group==='Full'?full:other;
 const selected=selectedGroup.strategies.find(row=>row.name===selection?.name);
 const contributions=[full,other].flatMap(group=>group.strategies.map(row=>({row,group:group.name})));
 const regular=contributions.filter(({row})=>row.name==='其他');
 const baseline=regular.some(({row})=>row.profit==null)?null:regular.reduce((sum,{row})=>sum+(row.profit??0),0);
 let running=baseline??0;
 const bridge=contributions.filter(({row})=>row.name!=='其他'&&row.profit!==0).map(({row,group})=>{
  const start=running;running+=row.profit??0;
  return {name:`${group} · ${row.name}`,note:`${row.skuCount} SKU · ${percent(row.margin)}`,value:row.profit,start,end:running,focus:{name:row.name,group}};
 });
 const steps=[{name:'常规在售总毛利',note:'Full + 非 Full',value:baseline,start:0,end:baseline??0,focus:null},...bridge,
  {name:'最终实得净毛利',note:`综合毛利率 ${percent(overallMargin)}`,value:profit,start:0,end:profit??0,focus:null}];
 const min=Math.min(0,...steps.map(step=>Math.min(step.start,step.end))),max=Math.max(1,...steps.map(step=>Math.max(step.start,step.end)));
 const scale=(value:number)=>100*(value-min)/(max-min);
 const profitScale=Math.max(1,...contributions.map(({row})=>Math.abs(row.profit??0)));
 const losses=contributions.filter(({row})=>(row.profit??0)<0&&row.name==='清仓').reduce((sum,{row})=>sum+row.profit!,0);
 const channel=(group:OrderContribution)=><div className={`fc-channel ${group===full?'full':'nonfull'}`}><div className="fc-line"><b>{group.name} 仓</b><span>占比 {percent(share(group[metric],total))}</span></div><strong><AnimatedNumber value={group.sales} formatter={amount} active={active} delay={group===full?60:150}/></strong><div className="fc-line"><small>{group.orders} 单 · {group.skuCount} SKU</small><b>毛利率 {percent(group.margin)}</b></div></div>;
 const marginTone=(row:StrategyContribution)=>row.margin!=null&&row.margin<0?'fc-loss':'fc-gain';

 const strategyBreakdown=(group:OrderContribution)=>{
  const strategies=[...group.strategies].sort((a,b)=>b.sales-a.sales);
  const onlyClearance=clearance[group.name]??false;
  const visible=strategies.filter(row=>!onlyClearance||row.name==='清仓');
  return <article className="fc-panel" aria-label={group.name+" 策略拆解"}><header className="fc-heading"><div><h3><Layers/> {group.name} 仓 · 多策略经营拆解</h3><small>点击策略行，查看右侧经营透视</small></div><div className="fc-toggle" role="group" aria-label={group.name+" 筛选销售性质"}><button aria-pressed={!onlyClearance} onClick={()=>setClearance(old=>({...old,[group.name]:false}))}>全部策略 ({strategies.length})</button><button aria-pressed={onlyClearance} onClick={()=>setClearance(old=>({...old,[group.name]:true}))}>仅看清仓 ({strategies.filter(row=>row.name==='清仓').length})</button></div></header>
     <div className="fc-row fc-row-head" aria-hidden="true"><span>策略与动销占比</span><span>销售额</span><span>毛利贡献（负 ← 0 → 正）</span><span>毛利率</span></div>
     {visible.map(row=><button className="fc-row fc-strategy" key={row.name} aria-pressed={selected===row} onClick={()=>setSelection({name:row.name,group:group.name})}>
      <span><b><i className="fc-dot" style={{background:strategyColors[row.name]}}/>{label(row.name)}</b><small>{row.skuCount} SKU · 占本仓销售额 {percent(share(row.sales,group.sales))}</small></span>
      <span><b><AnimatedNumber value={row.sales} formatter={amount} active={active} delay={140}/></b><small>全站 {percent(share(row.sales,sales))}</small></span>
      <span><b className={marginTone(row)}><AnimatedNumber value={row.profit} formatter={money} active={active} delay={190}/></b><span className="fc-diverge"><i style={{width:`${(row.profit??0)<0?Math.sqrt(-row.profit!/profitScale)*50:0}%`}}/><i style={{width:`${(row.profit??0)>0?Math.sqrt(row.profit!/profitScale)*50:0}%`}}/></span></span>
      <span className={`fc-chip ${marginTone(row)}`}>{percent(row.margin)}</span>
     </button>)}
    </article>;
 };

 return <section className={`comparison-card fc ${active?'dashboard-motion-on':''}`} aria-label="Full 与非 Full 经营贡献">
  <div className="fc-context"><CalendarDays size={14}/>{dateLabel}<span>{currency}</span></div>
  <article className="fc-panel fc-duel">
   <header className="fc-heading"><h2><Zap/> Full 与非 Full 经营贡献 · 双仓结构</h2><small>全站合计 <b><AnimatedNumber value={sales} formatter={amount} active={active}/></b> · {orders} 单 · 综合毛利率 <b className="fc-gain">{percent(overallMargin)}</b></small></header>
   <div className="fc-duel-grid">{channel(full)}<div className="fc-split">
    <div className="fc-toggle" role="group" aria-label="双仓对比指标">{metrics.map(([key,text])=><button type="button" key={key} aria-pressed={metric===key} onClick={()=>setMetric(key)}>{text}</button>)}</div>
    <div className="fc-line fc-split-label"><span><b className="fc-gain">{percent(share(full[metric],total))}</b> {metricValue(full[metric])}</span><small>{metricLabel}</small><span>{metricValue(other[metric])} <b className="fc-violet">{percent(share(other[metric],total))}</b></span></div>
    <div key={metric} className="fc-split-track" aria-hidden="true">{[full,other].map(group=><i key={group.name} style={{width:`${width((share(group[metric],total)??0)*100)}%`}}/>)}</div>
    <small>全站{metricLabel.replace('占比','')} {metricValue(total)} · 综合毛利率 {percent(overallMargin)}</small>
   </div>{channel(other)}</div>
  </article>
  {data.strategyError?<p className="analysis-warning" role="status">{data.strategyError}</p>:<div className="fc-workspace">
   <div className="fc-stack">
    {strategyBreakdown(full)}
    {strategyBreakdown(other)}
   </div>
   <div className="fc-stack">
    <article className="fc-panel"><header className="fc-heading"><h3><BarChart3/> 全站毛利桥接瀑布图</h3><small>点击步骤联动下方透视</small></header>
     {profit==null?<p className="analysis-warning">部分订单商品缺少毛利，暂无法计算完整桥接。</p>:<div className="fc-waterfall">{steps.map((step,i)=><button key={step.name} type="button" aria-pressed={step.focus!=null&&selection?.name===step.focus.name&&selection.group===step.focus.group} onClick={()=>setSelection(step.focus)}><span><b>{step.name}</b><small>{step.note}</small></span><span className="fc-water-track"><i className={step.value!=null&&step.value<0?'loss':i===steps.length-1?'final':''} style={{left:`${scale(Math.min(step.start,step.end))}%`,width:`${Math.abs(scale(step.end)-scale(step.start))}%`}}/></span><b className={(step.value??0)<0?'fc-loss':'fc-gain'}><AnimatedNumber value={step.value} formatter={money} active={active} delay={100+i*70}/></b></button>)}</div>}
     <footer className="fc-line"><small>亏损清仓合计</small><b className="fc-loss">{profit==null?'—':money(losses)}</b></footer>
    </article>
    <article className="fc-panel fc-insight" aria-live="polite"><header className="fc-heading"><h3><Sparkles/> {selected?`${selectedGroup.name} · ${label(selected.name)}`:'全局经营透视'}</h3>{selected&&<button className="fc-chip" onClick={()=>setSelection(null)}><RotateCcw size={12}/> 返回全局洞察</button>}</header>
     {selected?<><div className="fc-metrics fc-insight-metrics"><div><small>均 SKU 产出</small><b>{amount(selected.skuCount?selected.sales/selected.skuCount:null)}</b></div><div><small>全站毛利贡献率</small><b>{percent(share(selected.profit,profit))}</b></div><div><small>策略毛利率</small><b className={marginTone(selected)}>{percent(selected.margin)}</b></div></div>
      <div className="fc-inset"><b>{selected.skuCount} 款动销 SKU</b> · 销售额 {amount(selected.sales)} · 预估毛利 {money(selected.profit)}</div>
      <div className="fc-inset"><div className="fc-line"><small>策略毛利率健康度</small><b className={marginTone(selected)}>{percent(selected.margin)}</b></div><div key={selectedGroup.name+selected.name} className="fc-composition"><i className={selected.margin!=null&&selected.margin<0?'loss':''} style={{width:`${width(Math.abs(selected.margin??0)/.3*100)}%`}}/></div></div>
      <div className="fc-inset"><b className="fc-gain">建议执行动作</b><p>{selected.margin==null?'补齐利润表数据后再判断经营表现。':selected.margin<0?'优先复核成交价、成本和履约费用，再评估当前策略。':'结合销量和毛利变化，持续跟踪这组商品的经营表现。'}</p></div></>:<div className="fc-inset">点击拆解行或毛利桥接步骤，查看该销售性质的产出与毛利表现。</div>}
    </article>
   </div>
  </div>}
  {!!data.comparison?.issues.length&&<details className="analysis-issues"><summary>部分预估毛利缺失（{data.comparison.issues.length}）</summary><ul>{data.comparison.issues.map(issue=><li key={issue}>{issue}</li>)}</ul></details>}
  <p className="fc-note">销售性质来源为 Meli 跟踪表。订单商品销售额按单价 × 件数汇总。</p>
 </section>;
}
