import {AnimatedNumber} from './AnimatedNumber';
import {useState,type ReactNode} from 'react';
import {ArrowUpRight,CalendarDays,Filter,Flame,Search,Sparkles,Trophy,Zap} from 'lucide-react';
import {categoryColors,percent,type BatchMapping,type DashboardData,type RankedSku} from '../api/dashboard';
import {useDashboardCurrency} from './DashboardCurrency';
import '../dashboard-ranking.css';

const modes=[['all','所选日期 SKU 排行',Trophy],['full','Full 订单排行',Zap],['overlap','双榜重合爆款',Flame]] as const;
const skuKey=(sku:string)=>sku.trim().toUpperCase();
const palette=(category:string)=>categoryColors[category]??categoryColors['未分类'];
const pageSize=15;

export function DashboardRanking({data,batches,batchError,navigation,animate}:{data:DashboardData;batches:BatchMapping|null;batchError:string;navigation:ReactNode;animate:boolean}){
 const {amount,currency}=useDashboardCurrency();
 const [mode,setMode]=useState<(typeof modes)[number][0]>('all');
 const [category,setCategory]=useState(''),[query,setQuery]=useState(''),[selected,setSelected]=useState(''),[limit,setLimit]=useState(pageSize);
 const ranked=(rows:RankedSku[])=>rows.map((row,index)=>({...row,rank:index+1,key:skuKey(row.sku)}));
 const all=ranked(data.ranking),full=ranked(data.fullRanking);
 const allBySku=new Map(all.map(row=>[row.key,row])),fullBySku=new Map(full.map(row=>[row.key,row]));
 const boards={all,full,overlap:all.filter(row=>fullBySku.has(row.key))};
 const source=boards[mode],needle=query.trim().toLowerCase();
 const batch=(sku:string)=>batches?.values[sku]??'未匹配';
 const rows=source.filter(row=>(!category||row.category===category)&&`${row.sku} ${row.name} ${batch(row.key)}`.toLowerCase().includes(needle));
 const focused=allBySku.get(selected)||fullBySku.get(selected)||rows[0];
 const shopRow=focused?allBySku.get(focused.key):undefined,fullRow=focused?fullBySku.get(focused.key):undefined;
 const share=shopRow&&shopRow.sales>0&&(fullRow?.sales??0)>=0&&(fullRow?.sales??0)<=shopRow.sales?(fullRow?.sales??0)/shopRow.sales:null;
 const average=shopRow??fullRow;
 const counterpartMode=mode==='full'?'all':'full';
 const counterpart=boards[counterpartMode].slice(0,5);
 const categories=[...new Set(['KA','A','P','B',...source.map(row=>row.category)])];
 const bar=(row:RankedSku,max:number)=><span className="dr-track" aria-hidden="true"><i style={{width:`${Math.max(0,row.sales)/max*100}%`,background:`linear-gradient(90deg,${palette(row.category)},color-mix(in srgb,${palette(row.category)},white 55%))`}}/></span>;
 const selectMode=(next:typeof mode,clear=false)=>{setMode(next);setLimit(pageSize);if(clear){setCategory('');setQuery('');}};
 const max=Math.max(1,...source.map(row=>row.sales)),counterpartMax=Math.max(1,...counterpart.map(row=>row.sales));
 return <section className={`dr-page ${animate?'dashboard-motion-on':''}`} id="dashboard-ranking">
  <header className="dr-toolbar">{navigation}<span className="dr-context"><CalendarDays size={14}/> {data.reportDate.slice(5).replace('-','月')}日 · Full {data.fullOrders} 单 / {data.fullSkuCount} SKU · <b>{amount(data.fullSales)}</b> · {currency}</span></header>
  <div className="dr-layout">
   <article className="dr-panel">
    <header className="dr-line dr-controls"><div className="dr-tabs" role="group" aria-label="销售榜单">{modes.map(([id,label,Icon])=><button key={id} aria-pressed={mode===id} onClick={()=>selectMode(id)}><Icon size={14}/>{label} ({boards[id].length})</button>)}</div>
     <label className="dr-search"><Search size={15}/><input value={query} onChange={event=>{setQuery(event.target.value);setLimit(pageSize);}} aria-label="搜索排行 SKU、产品或批次" placeholder="搜索 SKU / 产品 / 批次…"/></label>
    </header>
    <div className="dr-line dr-categories"><div role="group" aria-label="类目筛选"><span><Filter size={13}/> 类目筛选</span>{['',...categories].map(c=><button key={c} aria-pressed={category===c} onClick={()=>{setCategory(c);setLimit(pageSize);}}>{c&&<i style={{background:palette(c)}}/>}{c?['KA','A','P','B'].includes(c)?c+'类':c:'全部类目'}</button>)}</div><small>显示 {Math.min(limit,rows.length)} / {rows.length} 条</small></div>
    {batchError&&<p className="warning-note" role="alert">批次映射读取失败：{batchError}</p>}
    <div className="dr-row dr-head" aria-hidden="true"><span>排名 / 产品名称 / SKU</span><span>批次与仓配</span><span>订单量</span><span>销售额分布与金额</span></div>
    {rows.slice(0,limit).map(row=><button className="dr-row dr-entry" key={row.key} aria-pressed={focused?.key===row.key} onClick={()=>setSelected(row.key)}>
     <span className="dr-product"><span className={`dr-rank rank-${row.rank}`}>{row.rank}</span><span><b title={row.name}><i style={{background:palette(row.category)}}/>{row.name}</b><small>{row.sku} · 毛利率 {percent(row.margin)}</small></span></span>
     <span className="dr-batch"><span>{batch(row.key)}</span>{fullBySku.has(row.key)&&<small className="dr-chip"><Zap size={11}/> Full</small>}</span>
     <span><b>{row.orders}</b> 单</span><span className="dr-revenue">{bar(row,max)}<b><AnimatedNumber value={row.sales} formatter={amount} active={animate}/></b></span>
    </button>)}
    {!rows.length&&<p className="dr-empty">当前榜单没有符合条件的 SKU</p>}
    {rows.length>limit&&<button className="ranking-more" onClick={()=>setLimit(n=>n+pageSize)}>查看更多（共 {rows.length} 条）</button>}
   </article>
   <aside className="dr-side">
    <article className="dr-panel dr-profile"><header className="dr-line"><h2><Sparkles size={16}/> 单品双榜与仓配透视</h2>{focused&&<code>{focused.sku}</code>}</header>
     {focused?<><div className="dr-badges"><span style={{color:palette(focused.category)}}>{focused.category}{['KA','A','P','B'].includes(focused.category)?'类':''}</span><span>{share===1?'Full 销售额占比 100%':share!=null&&share>0?'全店与 Full 均有销售':fullRow?'Full 有销售':'Full 榜暂无记录'}</span></div>
      <h3>{focused.name}</h3><small>所属批次：{batch(focused.key)} · 预估毛利率 <b>{percent(focused.margin)}</b></small>
      <div className="dr-metrics" key={focused.key}><div><small>全店排位</small><strong>{shopRow?'#'+shopRow.rank:'—'}</strong><small>{shopRow?`${shopRow.orders} 单`:'暂无排行数据'}</small></div><div><small>Full 排位</small><strong>{fullRow?'#'+fullRow.rank:'—'}</strong><small>{fullRow?`${fullRow.orders} 单 Full`:'暂无排行数据'}</small></div><div><small>单均销售额</small><strong><AnimatedNumber value={average&&average.orders>0?average.sales/average.orders:null} formatter={amount} active={animate}/></strong><small>{shopRow?'全店订单':'Full 订单'}</small></div></div>
      <div className="dr-share" key={focused.key}><div className="dr-line"><small>Full 销售额占比</small><b>{percent(share)}</b></div><span className="dr-track"><i style={{width:`${(share??0)*100}%`}}/></span><div className="dr-line"><small>Full：{amount(fullRow?.sales??(shopRow?0:null))}</small><small>非 Full 估算：{amount(share!=null&&shopRow?shopRow.sales-(fullRow?.sales??0):null)}</small></div></div>
      <p className="dr-advice"><b>仓配与排位参考</b><span>{share==null?'全店与 Full 的统计来源不同，当前金额无法直接计算占比。':share===1?'当前销售额集中在 Full，建议关注 Full 库存与补货节奏。':share>0?'可结合 Full 库存、履约成本与利润，评估两种仓配的销售表现。':'可结合体积重量、库存和毛利，评估是否适合 Full。'}</span></p>
     </>:<p className="dr-empty">暂无可分析的 SKU</p>}
    </article>
    <article className="dr-panel"><header className="dr-line"><h2><Zap size={16}/> {counterpartMode==='full'?'Full 订单':'全店销售'} TOP 5 速览</h2><button className="dr-link" onClick={()=>selectMode(counterpartMode,true)}>展开完整榜 <ArrowUpRight size={13}/></button></header>
     {counterpart.map(row=><button className="dr-preview" key={row.key} aria-pressed={focused?.key===row.key} onClick={()=>setSelected(row.key)}><span><b>{String(row.rank).padStart(2,'0')} · {row.name}</b><small>{row.sku} · {row.orders} 单</small></span><span><b><AnimatedNumber value={row.sales} formatter={amount} active={animate}/></b>{bar(row,counterpartMax)}</span></button>)}
     {!counterpart.length&&<p className="dr-empty">暂无排行数据</p>}
    </article>
   </aside>
  </div>
 </section>;
}
