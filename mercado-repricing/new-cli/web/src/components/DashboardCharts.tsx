import {useDashboardCurrency} from './DashboardCurrency';
import {memo,useState} from 'react';
import {categoryColors,percent,type DashboardData} from '../api/dashboard';
function SalesTrendChart({data}:{data:DashboardData}){
 const {currency,symbol,money,tick}=useDashboardCurrency();
 const [active,setActive]=useState<number|null>(null);const days=data.history;
 const numeric=(v:number|null|undefined):v is number=>typeof v==='number'&&Number.isFinite(v);
 const amounts=days.flatMap(d=>[d.sales,...(numeric(d.profitBrl)?[d.profitBrl]:[])]);
 const maximum=Math.max(1,...amounts),step=10**Math.floor(Math.log10(Math.max(maximum,...amounts.map(Math.abs))))/2;
 const top=Math.ceil(maximum*1.18/step)*step,bottom=Math.min(0,Math.floor(Math.min(...amounts)/step)*step);
 const rates=days.map(d=>d.margin).filter(numeric),rateBottom=Math.min(0,Math.floor(Math.min(0,...rates)/.05)*.05),rateTop=Math.max(.2,Math.ceil(Math.max(0,...rates)*1.15/.05)*.05);
 const x=(i:number)=>60+i*390/Math.max(days.length-1,1),y=(n:number)=>218-(n-bottom)/(top-bottom)*178,rateY=(n:number)=>218-(n-rateBottom)/(rateTop-rateBottom)*178;
 const salesPath=days.map((d,i)=>`${i?'L':'M'}${x(i)},${y(d.sales)}`).join(' ');
 function series(field:'profitBrl'|'margin',scale:(n:number)=>number){const segments:string[]=[];let current='';days.forEach((d,i)=>{const n=d[field];if(!numeric(n)){if(current)segments.push(current);current='';}else current+=`${current?' L':'M'}${x(i)},${scale(n)}`;});if(current)segments.push(current);return segments;}
 const index=Math.min(active??days.length-1,days.length-1),selected=days[index],missing=days.filter(d=>!numeric(d.profitBrl)||!numeric(d.margin));
 return <section className="glass-card trend-card"><h2>近七日销售与毛利趋势</h2><p className="chart-subtitle">完整自然日 · 左轴 {currency} / 右轴毛利率</p>
  <div className="trend-tooltip" aria-live="polite"><span>{selected?.date.slice(5).replace('-','.')}</span><strong className="trend-sales-value">销售额 {symbol} {money(selected?.sales)}</strong><strong className="trend-profit-value">预估毛利 {symbol} {money(selected?.profitBrl)}</strong><strong className="trend-margin-value">毛利率 {percent(selected?.margin)}</strong>{selected&&(!numeric(selected.profitBrl)||!numeric(selected.margin))&&<small title={selected.profitIssues?.join('；')}>利润数据缺失{selected.profitIssues?.length?`：${selected.profitIssues.join('；')}`:''}</small>}</div>
  <div className="trend-wrap"><svg viewBox="0 0 520 260" role="img" aria-label="近七日销售额、预估毛利和毛利率双轴折线图"><defs><linearGradient id="sales-fill" x1="0" y1="0" x2="0" y2="1"><stop stopColor="#48efbc" stopOpacity=".23"/><stop offset="1" stopColor="#48efbc" stopOpacity="0"/></linearGradient></defs>
   {[0,1,2,3,4].map(i=><g key={i}><line x1="60" x2="450" y1={40+i*44.5} y2={40+i*44.5} className="chart-grid"/><text x="49" y={44+i*44.5} textAnchor="end" className="axis-label">{tick(top-(top-bottom)*i/4)}</text><text x="462" y={44+i*44.5} className="axis-label margin-axis">{((rateTop-(rateTop-rateBottom)*i/4)*100).toFixed(0)}%</text></g>)}
   <path d={`${salesPath} L${x(days.length-1)},${y(0)} L60,${y(0)} Z`} fill="url(#sales-fill)"/><path d={salesPath} className="trend-line" pathLength="1"/>
   {series('profitBrl',y).map((d,i)=><path key={i} d={d} data-series="profit" pathLength="1" className="profit-trend-line"/>)}{series('margin',rateY).map((d,i)=><path key={i} d={d} data-series="margin" className="margin-trend-line"/>)}
   {days.map((d,i)=><g key={d.date} className="trend-day" style={{animationDelay:`${850+i*80}ms`}}><line x1={x(i)} x2={x(i)} y1="40" y2="218" className="chart-grid"/><text x={x(i)} y="246" textAnchor="middle" className="axis-label">{d.date.slice(5).replace('-','.')}</text><text x={x(i)} y={y(d.sales)-12} textAnchor={i===0?'start':i===days.length-1?'end':'middle'} className="point-value">{money(d.sales)}</text><circle cx={x(i)} cy={y(d.sales)} r={index===i?4.5:3.5} className="trend-point"/>{numeric(d.profitBrl)&&<circle cx={x(i)} cy={y(d.profitBrl)} r="3" className="profit-trend-point"/>}{numeric(d.margin)&&<circle cx={x(i)} cy={rateY(d.margin)} r="3" className="margin-trend-point"/>}</g>)}
   {days.map((d,i)=><rect key={d.date} x={x(i)-25} y="22" width="50" height="203" fill="transparent" tabIndex={0} role="button" aria-label={`${d.date} 销售额 ${symbol} ${money(d.sales)}，预估毛利 ${symbol} ${money(d.profitBrl)}，毛利率 ${percent(d.margin)}`} onMouseEnter={()=>setActive(i)} onMouseLeave={()=>setActive(null)} onFocus={()=>setActive(i)} onBlur={()=>setActive(null)} onClick={()=>setActive(i)}/>)}
  </svg></div><div className="trend-legend"><span><i/>销售额</span><span><i/>预估毛利</span><span><i/>预估毛利率</span></div>{missing.length>0&&<p className="chart-footnote">{missing.map(d=>d.date.slice(5).replace('-','.')).join('、')} 利润数据缺失，折线保留断点。</p>}
 </section>;
}
function CategoryDonutChart({data}:{data:DashboardData}){
 const {symbol,money}=useDashboardCurrency();
 const [selected,setSelected]=useState<string|null>(null);const total=data.categories.reduce((s,c)=>s+Math.max(c.sales,0),0);let offset=0;
 const current=data.categories.find(c=>c.name===selected);
 return <section className="glass-card category-card"><h2>SKU类目销售额占比</h2><p className="chart-subtitle">{Number(data.monthThrough.slice(5,7))}月 · 按SKU报表口径</p><div className="category-layout"><div className="donut"><svg viewBox="0 0 220 220" role="img" aria-label="SKU类目销售额占比环形图"><circle cx="110" cy="110" r="88" className="donut-track"/>{data.categories.filter(c=>c.sales>0).map((c,i)=>{const length=total>0?c.sales/total*100:0;const start=offset;offset+=length;
 return <circle key={c.name} cx="110" cy="110" r="88" pathLength="100" stroke={categoryColors[c.name]??categoryColors['未分类']} strokeDasharray={`${length} ${100-length}`} strokeDashoffset={-start} style={{animationDelay:`${i*90}ms`}} className={`donut-segment ${selected&&selected!==c.name?'dim':''}`} onMouseEnter={()=>setSelected(c.name)} onMouseLeave={()=>setSelected(null)}><title>{c.name}类：{symbol} {money(c.sales)} · {percent(c.share)}</title></circle>;})}</svg><div className="donut-center"><span>{current?`${current.name}类销售额`:'SKU销售额'}</span><strong>{symbol} {money(current?.sales??data.categoryTotal)}</strong></div></div><div className="category-legend">{data.categories.map(c=><button key={c.name} className="category-legend-row" onMouseEnter={()=>setSelected(c.name)} onMouseLeave={()=>setSelected(null)} onFocus={()=>setSelected(c.name)} onBlur={()=>setSelected(null)} onClick={()=>setSelected(selected===c.name?null:c.name)}><i style={{background:categoryColors[c.name]??categoryColors['未分类']}}/><span><b>{c.name==='未分类'?c.name:`${c.name}类`}</b><small>{symbol} {money(c.sales)}</small></span><strong>{percent(c.share)}</strong></button>)}</div></div><p className="chart-footnote">店铺与SKU统计口径分别展示。{data.categories.some(c=>c.sales<0)?'含负销售额；环图仅展示正销售额。':''}</p></section>;
}
export const SalesTrend=memo(SalesTrendChart);
export const CategoryDonut=memo(CategoryDonutChart);
