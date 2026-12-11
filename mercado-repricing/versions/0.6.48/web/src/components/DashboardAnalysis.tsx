import {AnimatedNumber} from './AnimatedNumber';
import {CalendarDays,Crosshair,Sparkles} from 'lucide-react';
import '../dashboard-margin.css';
import {useDashboardCurrency} from './DashboardCurrency';
import {useEffect,useRef} from 'react';
import {memo,useId,useMemo,useState} from 'react';
import {percent,type BatchMapping,type DashboardData,type RankedSku} from '../api/dashboard';

import {strategyColors} from './DashboardContribution';
function strategy(sku:string,data:DashboardData){const label=data.strategies?.[sku.trim().toUpperCase()];return label && Object.prototype.hasOwnProperty.call(strategyColors,label)?label:'其他';}
function SkuScatterCard({data,batches,animate}:{data:DashboardData;batches:BatchMapping|null;animate:boolean}){
 const {currency,symbol,money,tick,amount}=useDashboardCurrency();
 const [active,setActive]=useState<string|null>(null),tooltipId=useId();
 const [filter,setFilter]=useState(""),[view,setView]=useState({scale:1,left:0,top:0});
 const [focus,setFocus]=useState<string|null>(null),[axis,setAxis]=useState('core'),[scale,setScale]=useState('log'),[quick,setQuick]=useState('loss'),[band,setBand]=useState('');
 const reset=()=>setView({scale:1,left:0,top:0});
 const drag=useRef<{id:number;x:number;y:number;left:number;top:number}|null>(null);
 const svg=useRef<SVGSVGElement>(null);
 useEffect(()=>{setView({scale:1,left:0,top:0});setActive(null);setFocus(null);},[data.ranking]);
 const hasRows=data.ranking.some(r=>r.margin!=null&&Number.isFinite(r.margin)&&Number.isFinite(r.sales));
 useEffect(()=>{
  const element=svg.current;if(!element)return;
  const wheel=(event:WheelEvent)=>{
   const matrix=element.getScreenCTM();if(!matrix)return;
   const point=new DOMPoint(event.clientX,event.clientY).matrixTransform(matrix.inverse());
   const x=(point.x-65)/820,y=(point.y-44)/304;
   if(x<0||x>1||y<0||y>1)return;
   event.preventDefault();setActive(null);
   setView(old=>{
    const scale=Math.min(10,Math.max(1,old.scale*Math.exp(-event.deltaY*(event.deltaMode===1?.05:.002))));
    const limit=1-1/scale, offset=1/old.scale-1/scale;
    const clamp=(v:number)=>Math.min(limit,Math.max(0,v));
    return {scale,left:clamp(old.left+x*offset),top:clamp(old.top+y*offset)};
   });
  };
  element.addEventListener("wheel",wheel,{passive:false});
  return ()=>element.removeEventListener("wheel",wheel);
 },[hasRows]);
 const rows=useMemo(()=>data.ranking.filter(r=>r.margin!=null&&Number.isFinite(r.margin)&&Number.isFinite(r.sales)).sort((a,b)=>b.orders-a.orders),[data.ranking]);
 const missing=data.ranking.length-rows.length,counts=Object.keys(strategyColors).map(name=>({name,count:rows.filter(r=>strategy(r.sku,data)===name).length}));
 const zones=[
  {id:'healthy',label:'达标高毛利区（≥15%）',color:'#51e7bf',rows:rows.filter(r=>r.margin!>=.15)},
  {id:'watch',label:'低利观察区（0%–15%）',color:'#b89aff',rows:rows.filter(r=>r.margin!>=0&&r.margin!<.15)},
  {id:'loss',label:'亏损失血区（<0%）',color:'#fb7185',rows:rows.filter(r=>r.margin!<0)},
 ];
 const worst=[...zones[2].rows].sort((a,b)=>a.margin!-b.margin!);
 const best=[...zones[0].rows].sort((a,b)=>b.margin!-a.margin!);
 const focused=rows.find(r=>r.sku===focus)??worst[0]??best[0]??rows[0];
 const plotRows=(zones.find(z=>z.id===band)?.rows??rows).filter(r=>!filter||data.strategyError||strategy(r.sku,data)===filter);
 const encode=(v:number)=>scale==='log'?Math.sign(v)*Math.log1p(Math.abs(v)/10):v;
 const decode=(v:number)=>scale==='log'?Math.sign(v)*Math.expm1(Math.abs(v))*10:v;
 const baseX=Math.min(0,...rows.map(r=>encode(r.sales))),baseRight=Math.max(1,...rows.map(r=>encode(r.sales)));
 const width=baseRight-baseX,xMin=baseX+width*view.left,xMax=xMin+width/view.scale;
 const minMargin=Math.min(-.3,...rows.map(r=>r.margin!));
 const fold=(v:number)=>axis==='core'&&v<-.3?-.3+.16*(v+.3)/Math.max(.16,-.3-minMargin):v;
 const baseY=axis==='core'?fold(minMargin):Math.floor(minMargin*10)/10,baseTop=Math.max(.5,Math.ceil(Math.max(0,...rows.map(r=>r.margin!))/.1)*.1);
 const height=baseTop-baseY,yMax=baseTop-height*view.top,yMin=yMax-height/view.scale;
 const visible=plotRows.filter(r=>encode(r.sales)>=xMin-1e-8&&encode(r.sales)<=xMax+1e-8&&fold(r.margin!)>=yMin-1e-8&&fold(r.margin!)<=yMax+1e-8);
 const x=(v:number)=>65+(encode(v)-xMin)/(xMax-xMin)*820,y=(v:number)=>348-(v-yMin)/(yMax-yMin)*304;
 const selected=visible.find(r=>r.sku===active),pointColor=(r:RankedSku)=>r.margin!<0?'#fb7185':r.margin!>=.15?'#51e7bf':'#b89aff';
 const choose=(sku:string)=>{setFocus(sku);setActive(null);setFilter('');setBand('');reset();};
 const zoneTotal=rows.reduce((sum,r)=>sum+Math.max(0,r.sales),0);
 function mark(kind:string,cx:number,cy:number,r:number,color:string){const shared={fill:color,stroke:color,fillOpacity:.6,strokeWidth:1.2};return kind==='强制起量'?<polygon points={`${cx},${cy-r} ${cx+r*.95},${cy+r*.75} ${cx-r*.95},${cy+r*.75}`} {...shared}/>:kind==='清仓'?<rect x={cx-r*.75} y={cy-r*.75} width={r*1.5} height={r*1.5} {...shared}/>:<circle cx={cx} cy={cy} r={r} {...shared}/>;}
 return <section className={`margin-dashboard ${animate?'dashboard-motion-on':''}`}>
 <div className="margin-context"><CalendarDays size={14}/> {data.reportDate.slice(5).replace('-','月')}日 · {rows.length} SKU · 销售日报口径 · {currency}</div>
 <div className="margin-zones">{zones.map(z=>{
  const sales=z.rows.reduce((sum,r)=>sum+r.sales,0),profit=z.rows.reduce((sum,r)=>sum+r.sales*r.margin!,0);
  const ratio=zoneTotal>0?z.rows.reduce((sum,r)=>sum+Math.max(0,r.sales),0)/zoneTotal:0;
  return <button key={z.id} className={`margin-panel margin-zone ${z.id}`} style={{'--zone-accent':z.color} as React.CSSProperties} aria-pressed={band===z.id} onClick={()=>{setBand(band===z.id?'':z.id);reset();}}>
   <span className="margin-line"><b style={{color:z.color}}><i style={{background:z.color}}/>{z.label}</b><small>{z.rows.length} SKU · {percent(rows.length?z.rows.length/rows.length:0)}</small></span>
   <span className="margin-line"><strong><AnimatedNumber value={sales} formatter={amount} active={animate}/></strong><b style={{color:z.color}}>{profit<0?'亏损':'毛利'} <AnimatedNumber value={profit} formatter={amount} active={animate} delay={100}/></b></span>
   <span className="margin-track"><i style={{width:`${ratio*100}%`}}/></span>
  </button>;
 })}</div>
 <div className="margin-workspace"><article className="margin-panel sku-scatter-card"><div className="analysis-heading"><h2>SKU销售额 × 预估毛利率</h2><span>{data.reportDate.slice(5).replace('-','月')}日 · 显示 {visible.length} / {rows.length} SKU</span></div>
  <div className="scatter-description"><p>颜色表示毛利率 · 形状表示策略 · 气泡大小表示订单量</p>{!data.strategyError&&<div className="scatter-strategies">{[{name:"",count:rows.length},...counts].map(c=><button type="button" key={c.name} aria-pressed={filter===c.name} onClick={()=>{setFilter(c.name);setActive(null);}}><svg viewBox="0 0 20 20" aria-hidden="true">{c.name&&mark(c.name,10,10,6,strategyColors[c.name])}</svg>{c.name||'全部'} ({c.count})</button>)}</div>}</div>
  {data.strategyError&&<p className="analysis-warning">{data.strategyError}</p>}
  <div className="margin-controls">
   <span>纵轴视角</span><div className="margin-toggle" role="group" aria-label="纵轴视角">{[['core','聚焦核心区'],['full','全局']].map(([key,label])=><button key={key} aria-pressed={axis===key} onClick={()=>{setAxis(key);reset();}}>{label}</button>)}</div>
   <span>横轴刻度</span><div className="margin-toggle" role="group" aria-label="横轴刻度">{[['log','对数拉开密集区'],['linear','线性比例']].map(([key,label])=><button key={key} aria-pressed={scale===key} onClick={()=>{setScale(key);reset();}}>{label}</button>)}</div>
   <button className="margin-reset" disabled={view.scale===1} onClick={()=>{reset();setActive(null);}}>重置缩放 · {view.scale.toFixed(1)}×</button>
  </div>
  {rows.length===0?<p className="scatter-empty">所选日期没有可绘制的SKU毛利率数据。</p>:<div className="scatter-plot" onMouseLeave={()=>setActive(null)}>
   <svg ref={svg} style={{cursor:view.scale>1?'grab':undefined}}
    onPointerDown={event=>{
     if(view.scale<=1||event.button!==0)return;
     const matrix=event.currentTarget.getScreenCTM();if(!matrix)return;
     const point=new DOMPoint(event.clientX,event.clientY).matrixTransform(matrix.inverse());
     if(point.x<65||point.x>885||point.y<44||point.y>348)return;
     drag.current={id:event.pointerId,x:point.x,y:point.y,left:view.left,top:view.top};
     event.currentTarget.setPointerCapture(event.pointerId);
    }}
    onPointerMove={event=>{
     const start=drag.current,matrix=event.currentTarget.getScreenCTM();
     if(!start||start.id!==event.pointerId||!matrix)return;
     const point=new DOMPoint(event.clientX,event.clientY).matrixTransform(matrix.inverse());
     setActive(null);
     setView(old=>{
      const clamp=(value:number)=>Math.min(1-1/old.scale,Math.max(0,value));
      return {...old,left:clamp(start.left-(point.x-start.x)/(820*old.scale)),top:clamp(start.top-(point.y-start.y)/(304*old.scale))};
     });
    }}
    onLostPointerCapture={()=>{drag.current=null;}} viewBox="0 0 960 404" role="img" aria-label="SKU销售额与毛利率散点图"><rect x="65" y="44" width="820" height={Math.max(0,Math.min(348,y(.15))-44)} fill="#51e7bf" fillOpacity=".04"/><rect x="65" y={Math.min(348,Math.max(44,y(0)))} width="820" height={348-Math.min(348,Math.max(44,y(0)))} fill="#ffb184" fillOpacity=".03"/>
    {axis==='core'&&minMargin<-.3&&yMin<-.3&&<g><rect x="65" y={Math.max(44,y(-.3))} width="820" height={348-Math.max(44,y(-.3))} rx="8" fill="#fb7185" fillOpacity=".08" stroke="#fb7185" strokeOpacity=".35" strokeDasharray="4 4"/><text x="875" y={Math.max(44,y(-.3))+15} textAnchor="end" className="axis-label">极端负毛利折叠带 · {worst.filter(r=>r.margin!<-.3).length} 款</text></g>}
    {(axis==='core'&&view.scale===1?[.5,.3,.15,0,-.15,-.3].filter(v=>v>=yMin&&v<=yMax):[0,1,2,3,4,5].map(i=>yMax-(yMax-yMin)*i/5)).map(value=>{const i=value;return <g key={i}><line x1="65" x2="885" y1={y(value)} y2={y(value)} className="chart-grid"/><text x="54" y={y(value)+4} textAnchor="end" className="axis-label">{(value*100).toFixed(0)}%</text></g>;})}
    {[0,1,2,3,4].map(i=>{const value=decode(xMin+(xMax-xMin)*i/4);return <g key={i}><line x1={x(value)} x2={x(value)} y1="44" y2="348" className="chart-grid"/><text x={x(value)} y="372" textAnchor="middle" className="axis-label">{tick(value)}</text></g>;})}
    {yMin<=.15&&yMax>=.15&&<><line x1="65" x2="885" y1={y(.15)} y2={y(.15)} className="scatter-target"/><text x="896" y={y(.15)+4} className="scatter-target-label">15%</text></>}{yMin<=0&&yMax>=0&&<line x1="65" x2="885" y1={y(0)} y2={y(0)} className="scatter-zero"/>}<text x="65" y="25" className="axis-label">预估毛利率</text><text x="885" y="396" textAnchor="end" className="axis-label">销售额（{currency}）</text>
    {visible.map(r=><g key={r.sku} data-sku={r.sku} className={`scatter-bubble ${focused?.sku===r.sku?'selected':''}`} tabIndex={0} role="button" aria-label={`SKU ${r.sku} 销售额 ${symbol} ${money(r.sales)} 毛利率 ${percent(r.margin)}`} aria-describedby={active===r.sku?tooltipId:undefined} onMouseEnter={()=>setActive(r.sku)} onMouseLeave={()=>setActive(null)} onFocus={()=>setActive(r.sku)} onBlur={()=>setActive(null)} onClick={()=>{setFocus(r.sku);setActive(r.sku);}} onKeyDown={e=>{if(e.key==='Escape')setActive(null);if(e.key==='Enter'||e.key===' '){e.preventDefault();setFocus(r.sku);setActive(r.sku);}}}>{mark(data.strategyError?'其他':strategy(r.sku,data),x(r.sales),y(fold(r.margin!)),5+Math.sqrt(Math.max(0,r.orders))*2.7,pointColor(r))}</g>)}
   </svg>
   {selected&&<div id={tooltipId} role="tooltip" className="scatter-tooltip" style={{left:`clamp(8px,${x(selected.sales)/960*100}%,calc(100% - 268px))`,top:`clamp(8px,calc(${y(fold(selected.margin!))/404*100}% - 114px),calc(100% - 130px))`}}><strong>{selected.sku}</strong><span title={selected.name}>{selected.name}</span><span>{data.strategyError?'策略未加载':strategy(selected.sku,data)} · {selected.orders} 单</span><b>{symbol} {money(selected.sales)} · {percent(selected.margin)}</b></div>}
  </div>}
  <div className="scatter-profit-legend"><span><i style={{background:'#51e7bf'}}/>≥15%</span><span><i style={{background:'#b89aff'}}/>0—15%</span><span><i style={{background:'#fb7185'}}/>＜0%</span></div>
  <p className="analysis-note">气泡大小表示订单量。聚焦模式将低于 −30% 的 SKU 收入底部折叠带。{missing>0?` ${missing} 个 SKU 缺少毛利率，未绘制。`:''}</p>
 </article><aside className="margin-sidebar">
 <article className="margin-panel"><header className="margin-line"><h3><Sparkles size={16}/> 选定 SKU 毛利透视</h3>{focused&&<code>{focused.sku}</code>}</header>
 {focused?<><p className="margin-product-meta">{data.strategyError?'销售性质待加载':strategy(focused.sku,data)} · {batches?.values[focused.sku.trim().toUpperCase()]??'批次未匹配'}</p><strong>{focused.name}</strong>
 <div className="margin-metrics" key={focused.sku}><div><small>销售额</small><b><AnimatedNumber value={focused.sales} formatter={amount} active={animate}/></b><small>{focused.orders} 单</small></div><div><small>预估毛利</small><b style={{color:pointColor(focused)}}><AnimatedNumber value={focused.sales*focused.margin!} formatter={amount} active={animate} delay={70}/></b></div><div><small>预估毛利率</small><b style={{color:pointColor(focused)}}><AnimatedNumber value={focused.margin} formatter={percent} active={animate} delay={120}/></b></div></div>
 <div className="margin-benchmark" key={focused.sku}><span className="margin-line"><small>相对 15% 基准</small><b style={{color:pointColor(focused)}}>{((focused.margin!-.15)*100).toFixed(2)} 个百分点</b></span><span className={`margin-track ${focused.margin!<0?'loss':''}`}><i style={{width:`${Math.min(100,Math.abs(focused.margin!-.15)/.3*100)}%`}}/></span></div>
 <p className="margin-guidance"><b>调价与运营参考</b><span>{focused.margin!<0?'优先核对成交价、成本与履约费用，再评估降价或促销策略。':focused.margin!<.15?'毛利低于基准，结合订单量和成本变化复核。':'毛利达到基准，可结合销量趋势观察表现。'}</span></p>
 </>:<p className="scatter-empty">暂无可分析的 SKU</p>}
 </article>
 <article className="margin-panel"><header className="margin-line"><h3><Crosshair size={16}/> 离群单品速查定位</h3><div className="margin-toggle" role="group" aria-label="离群排行"><button aria-pressed={quick==='loss'} onClick={()=>setQuick('loss')}>严重亏损 TOP5</button><button aria-pressed={quick==='best'} onClick={()=>setQuick('best')}>高利明星 TOP5</button></div></header>
 {(quick==='loss'?worst:best).slice(0,5).map(r=><button className="margin-outlier" key={r.sku} aria-pressed={focused?.sku===r.sku} onClick={()=>choose(r.sku)}><span><b>{r.name}</b><small>{r.sku} · {data.strategyError?'销售性质待加载':strategy(r.sku,data)}</small></span><span><b style={{color:pointColor(r)}}>{percent(r.margin)}</b><small>{amount(r.sales)}（{r.orders} 单）</small></span></button>)}
 {!(quick==='loss'?worst:best).length&&<p className="scatter-empty">暂无符合条件的 SKU</p>}
 </article></aside></div>
 </section>;
}
export {FullComparison} from "./DashboardContribution";
export const SkuScatter=memo(SkuScatterCard);
