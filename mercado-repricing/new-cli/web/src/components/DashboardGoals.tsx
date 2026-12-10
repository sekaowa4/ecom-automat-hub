import {useDashboardCurrency} from './DashboardCurrency';
import {Target,ChartNoAxesColumnIncreasing} from 'lucide-react';
import {money as baseMoney,percent,type DashboardData} from '../api/dashboard';
import {AnimatedNumber} from './AnimatedNumber';

function GoalProgress({value,label}:{value:number|null|undefined;label:string}){
 const clamped=Math.min(100,Math.max(0,(value??0)*100));
 return <div className="goal-progress" role="progressbar" aria-label={label} aria-valuenow={value==null?undefined:clamped} aria-valuemin={0} aria-valuemax={100}><span style={{width:`${clamped}%`}}/></div>;
}
const count=(value:number|null|undefined)=>value==null?'—':Math.round(value).toLocaleString();
export function DashboardGoals({data,monthLabel,active}:{data:DashboardData;monthLabel:string;active:boolean}){
 const {currency,symbol,money}=useDashboardCurrency();
 const goals=data.goals;
 return <section className="glass-card target-card business-goals"><h2>{monthLabel}经营目标</h2>
  <div className="goal-item"><div className="goal-line"><b>GMV目标</b><span><AnimatedNumber value={data.completion} formatter={percent} active={active} delay={460}/></span></div><strong className="goal-amount">{symbol} <AnimatedNumber value={currency==='CNY'?data.targetCny:data.targetBrl} formatter={currency==='CNY'?baseMoney:money} active={active} delay={420}/></strong><small>¥{baseMoney(data.targetCny)} · 1 BRL = ¥{data.rate.toFixed(2)}</small><GoalProgress value={data.completion} label="GMV目标完成率"/></div>
  <div className="goal-item"><div className="goal-line"><b>订单目标</b><span><AnimatedNumber value={goals?.ordersCompletion} formatter={percent} active={active} delay={620}/></span></div><strong className="goal-amount"><AnimatedNumber value={goals?.ordersTarget} formatter={count} active={active} delay={580}/> <em>单</em></strong><small>本月已完成 {data.monthOrders.toLocaleString()} 单{goals?.ordersGap!=null?` · 差 ${goals.ordersGap.toLocaleString()} 单`:''}</small><GoalProgress value={goals?.ordersCompletion} label="订单目标完成率"/></div>
  <div className="goal-item"><div className="goal-line"><b>利润目标</b><span><AnimatedNumber value={goals?.profitCompletion} formatter={percent} active={active} delay={780}/></span></div><strong className="goal-amount">{symbol} <AnimatedNumber value={goals?.profitTarget} formatter={money} active={active} delay={740}/></strong><small>本月预估利润 {symbol} <AnimatedNumber value={goals?.profit} formatter={money} active={active} delay={860}/></small><small>本月利润率 {percent(goals?.margin)} / 目标 {percent(goals?.marginTarget)}</small><GoalProgress value={goals?.profitCompletion} label="利润目标完成率"/></div>
 </section>;
}
export function DashboardPace({data,active}:{data:DashboardData;active:boolean}){
 const {symbol,money}=useDashboardCurrency();
 return <section className="glass-card pace-card"><div><h2><Target size={18} color="#ff596f"/>GMV差额</h2><strong>{symbol} <AnimatedNumber value={data.gapBrl} formatter={money} active={active} delay={520}/></strong></div><div><h2><ChartNoAxesColumnIncreasing size={18} color="#b69aff"/>剩余日均</h2><strong>{symbol} <AnimatedNumber value={data.requiredDaily} formatter={money} active={active} delay={640}/></strong></div><small>{data.remainingDays>0?`剩余${data.remainingDays}天 · 含当日后`:'统计月已结束'}{data.goals?.ordersRequiredDaily!=null?` · 日均需 ${Math.ceil(data.goals.ordersRequiredDaily)} 单`:''}</small></section>;
}
