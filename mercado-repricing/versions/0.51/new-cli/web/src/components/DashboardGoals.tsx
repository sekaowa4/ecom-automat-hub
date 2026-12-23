import {createPortal} from 'react-dom';
import {useDashboardCurrency} from './DashboardCurrency';
import {useEffect,useRef,useState,type ReactNode} from 'react';
import {api,message,post} from '../api/client';
import {Pencil,X,Target,ChartNoAxesColumnIncreasing} from 'lucide-react';
import {money as baseMoney,percent,type DashboardData,type DashboardShop} from '../api/dashboard';
import {AnimatedNumber} from './AnimatedNumber';

function GoalProgress({value,label}:{value:number|null|undefined;label:string}){
 const clamped=Math.min(100,Math.max(0,(value??0)*100));
 return <div className="goal-progress" role="progressbar" aria-label={label} aria-valuenow={value==null?undefined:clamped} aria-valuemin={0} aria-valuemax={100}><span style={{width:`${clamped}%`}}/></div>;
}
const count=(value:number|null|undefined)=>value==null?'—':Math.round(value).toLocaleString();
export function DashboardGoals({data,target,monthLabel,active,editor}:{editor?:ReactNode;data:DashboardData;target?:DashboardShop;monthLabel:string;active:boolean}){
 const {currency,symbol,money}=useDashboardCurrency();
 const goals=data.goals;
 const ordersTarget=target?.targetOrders??goals?.ordersTarget;
 const marginTarget=target?.targetMargin??goals?.marginTarget;
 const gmvCny=target?.targetCny??data.targetCny;
 const gmvBrl=target?.targetBrl??(data.rate>0?gmvCny/data.rate:data.targetBrl);
 const profitTarget=marginTarget!=null&&gmvBrl!=null?gmvBrl*marginTarget:goals?.profitTarget;
 const ordersCompletion=ordersTarget?data.monthOrders/ordersTarget:null;
 const ordersGap=ordersTarget!=null?Math.max(0,ordersTarget-data.monthOrders):null;
 const profitCompletion=profitTarget&&goals?.profit!=null?goals.profit/profitTarget:null;
 const gmvCompletion=gmvBrl?data.monthSales/gmvBrl:null;
 return <section className="glass-card target-card business-goals"><h2>{monthLabel}经营目标{editor}</h2>
  <div className="goal-item"><div className="goal-line"><b>GMV目标</b><span><AnimatedNumber value={gmvCompletion} formatter={percent} active={active} delay={460}/></span></div><strong className="goal-amount">{symbol} <AnimatedNumber value={currency==='CNY'&&target?.targetBrl==null?gmvCny:gmvBrl} formatter={currency==='CNY'&&target?.targetBrl==null?baseMoney:money} active={active} delay={420}/></strong>{target?.targetBrl!=null?<small>月目标 R$ {baseMoney(target.targetBrl)}{target.dailyTargetBrl!=null&&` · 日均目标 R$ ${baseMoney(target.dailyTargetBrl)}`}</small>:<small>¥{baseMoney(gmvCny)} · 1 BRL = ¥{data.rate.toFixed(2)}</small>}<GoalProgress value={gmvCompletion} label="GMV目标完成率"/></div>
  <div className="goal-item"><div className="goal-line"><b>订单目标</b><span><AnimatedNumber value={ordersCompletion} formatter={percent} active={active} delay={620}/></span></div><strong className="goal-amount"><AnimatedNumber value={ordersTarget} formatter={count} active={active} delay={580}/> <em>单</em></strong><small>本月已完成 {data.monthOrders.toLocaleString()} 单{ordersGap!=null?` · 差 ${ordersGap.toLocaleString()} 单`:''}</small><GoalProgress value={ordersCompletion} label="订单目标完成率"/></div>
  <div className="goal-item"><div className="goal-line"><b>利润目标</b><span><AnimatedNumber value={profitCompletion} formatter={percent} active={active} delay={780}/></span></div><strong className="goal-amount">{symbol} <AnimatedNumber value={profitTarget} formatter={money} active={active} delay={740}/></strong><small>本月预估利润 {symbol} <AnimatedNumber value={goals?.profit} formatter={money} active={active} delay={860}/></small><small>本月利润率 {percent(goals?.margin)} / 目标 {percent(marginTarget)}</small><GoalProgress value={profitCompletion} label="利润目标完成率"/></div>
 </section>;
}
export function DashboardPace({data,target,active}:{data:DashboardData;target?:DashboardShop;active:boolean}){
 const {symbol,money}=useDashboardCurrency();
 const gap=target?.targetBrl!=null?Math.max(0,target.targetBrl-data.monthSales):data.gapBrl;
 const ordersDaily=target?.targetOrders!=null&&data.remainingDays>0?Math.max(0,target.targetOrders-data.monthOrders)/data.remainingDays:data.goals?.ordersRequiredDaily;
 const required=target?.targetBrl!=null?(gap!=null&&data.remainingDays>0?gap/data.remainingDays:null):data.requiredDaily;
 return <section className="glass-card pace-card"><div><h2><Target size={18} color="#ff596f"/>GMV差额</h2><strong>{symbol} <AnimatedNumber value={gap} formatter={money} active={active} delay={520}/></strong></div><div><h2><ChartNoAxesColumnIncreasing size={18} color="#b69aff"/>剩余日均</h2><strong>{symbol} <AnimatedNumber value={required} formatter={money} active={active} delay={640}/></strong></div><small>{data.remainingDays>0?`剩余${data.remainingDays}天 · 含当日后`:'统计月已结束'}{ordersDaily!=null?` · 日均需 ${Math.ceil(ordersDaily)} 单`:''}</small></section>;
}

export function GoalEditor({shop,date,onSave}:{shop:DashboardShop;date:string;onSave:(month:string,value:DashboardShop)=>void}){
 const ref=useRef<HTMLDialogElement>(null);
 const [open,setOpen]=useState(false),[month,setMonth]=useState(date.slice(0,7));
 const [values,setValues]=useState({gmv:'',daily:'',orders:'',margin:''});
 const [ready,setReady]=useState(false),[saving,setSaving]=useState(false),[error,setError]=useState('');
 const [notice,setNotice]=useState('');
 useEffect(()=>{
  if(!notice)return;
  const timer=setTimeout(()=>setNotice(''),3500);
  return()=>clearTimeout(timer);
 },[notice]);
 useEffect(()=>{
  if(!open||!month)return;
  const controller=new AbortController();
  setReady(false);setError('');
  api<DashboardShop[]>('/dashboard/stores?reportDate='+month+'-01',{signal:controller.signal}).then(rows=>{
   if(controller.signal.aborted)return;
   const row=rows.find(x=>x.id===shop.id);
   if(!row)throw Error('店铺未找到');
   setValues({gmv:String(row.targetBrl??''),daily:String(row.dailyTargetBrl??''),orders:String(row.targetOrders??''),margin:row.targetMargin==null?'':String(Math.round(row.targetMargin*10000)/100)});
   setReady(true);
  }).catch(e=>{if(!controller.signal.aborted)setError(message(e));});
  return()=>controller.abort();
 },[open,month,shop.id]);
 const days=new Date(Number(month.slice(0,4)),Number(month.slice(5)),0).getDate();
 const daily=values.daily||(Number(values.gmv)>0?(Number(values.gmv)/days).toFixed(2):'');
 function close(){ref.current?.close();setOpen(false);}
 return <>
  <button type="button" className="goal-edit" onClick={()=>{setNotice('');setReady(false);setMonth(date.slice(0,7));setOpen(true);ref.current?.showModal();}}><Pencil size={14}/>更新目标</button>
  {notice&&<span role="status" className="goal-notice">{notice}</span>}
  {createPortal(<dialog className="goal-dialog" ref={ref} aria-label="更新月目标" onCancel={e=>{if(saving)e.preventDefault();else setOpen(false);}}>
   <form onSubmit={async e=>{
    e.preventDefault();if(!ready||saving||!month)return;
    setSaving(true);setError('');
    try{
     const saved=await post<DashboardShop>('/dashboard/targets',{shop:shop.id,month:month+'-01',gmv:Number(values.gmv),daily:Number(daily),orders:Number(values.orders),marginPercent:Number(values.margin)});
     onSave(month,saved);close();setNotice(month+' 目标已保存');
    }catch(e){setError(message(e));}finally{setSaving(false);}
   }}>
    <div className="goal-dialog-head"><strong>更新月目标</strong><button type="button" aria-label="关闭编辑" disabled={saving} onClick={close}><X size={19}/></button></div>
    <div className="goal-scope"><b>{shop.name}</b><input type="month" aria-label="目标月份" min="2000-01" max="2100-12" required value={month} disabled={saving} onChange={e=>{setReady(false);setMonth(e.target.value);}}/></div>
    {ready?<><div className="goal-fields">
     {(['gmv','daily','orders','margin'] as const).map((field,i)=><label key={field}>{['月 GMV 目标','日均 GMV 目标','订单目标','利润率目标'][i]}
      <span>{i<2&&'R$'}<input type="number" required={i!==1} disabled={saving} min={i===2?1:0.01} max={i===3?100:i===2?2147483647:999999999999} step={i===2?1:0.01} placeholder={i===1?daily:'请输入'} value={values[field]} onChange={e=>setValues({...values,[field]:e.target.value})}/>{i===2?'单':i===3?'%':''}</span>
     </label>)}
    </div>
    <div className="goal-profit">预计利润目标<b>R$ {baseMoney(Number(values.gmv)*Number(values.margin)/100)}</b></div>
    <p>日均目标留空时按当月天数计算。仅保存在本机。</p></>:!error&&<p>{month?'正在读取目标…':'请选择月份'}</p>}
    {error&&<p role="alert">{error}</p>}
    <footer><button type="button" className="button" disabled={saving} onClick={close}>取消</button><button className="button primary" disabled={!ready||saving}>{saving?'保存中…':'保存目标'}</button></footer>
   </form>
  </dialog>,document.body)}
 </>;
}
