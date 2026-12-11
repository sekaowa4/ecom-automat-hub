import {useEffect,useState} from 'react';
import {ArrowUpRight,CircleAlert,CircleCheck} from 'lucide-react';
import {api,message} from '../api/client';

export type SubsidyDetail={
  candidate:{sku:string;itemId:string;promotionId:string;activity:string;currentPrice:number;subsidyPrice:number;currentNet:number;subsidyNet:number};
  result:string;
  at?:string;
};
export type Batch={
  id:string;storeId:string;storeName:string;createdAt:string;status:string;finished:number|null;total:number|null;details:SubsidyDetail[];error?:string;current?:SubsidyDetail['candidate'];
};
const displayTime=(value:string)=>new Date(value).toLocaleString('zh-CN',{hour12:false});

export function SubsidyDetails({rows,history=false}:{rows:SubsidyDetail[];history?:boolean}){
  return <div className="table-scroll"><table><thead><tr>
    {(history?['时间']:[]).concat(['SKU','商品ID','活动','当前售价','补贴售价','当前净收','补贴净收','净收率提升率','结果']).map(title=><th key={title}>{title}</th>)}
  </tr></thead><tbody>{rows.map(({candidate:c,result,at},index)=>{
    const success=result==='报名已核验'||result==='报名成功';
    const pending=result==='待执行';
    const running=result==='执行中';
    const retrying=result.startsWith('待重试：');
    const Icon=success?CircleCheck:CircleAlert;
    const rate=c.currentNet>0&&c.subsidyPrice>0?(((c.subsidyNet/c.subsidyPrice)/(c.currentNet/c.currentPrice)-1)*100).toFixed(2)+'%':'—';
    const reason=result.replace(/^(?:待核对|待重试)[：:]\s*/,'');
    return <tr key={c.itemId+'|'+c.promotionId+'|'+index}>
      {history&&<td>{at&&displayTime(at)}</td>}<td>{c.sku}</td><td>{c.itemId}</td><td>{c.activity}</td>
      <td>{c.currentPrice.toFixed(2)}</td><td>{c.subsidyPrice.toFixed(2)}</td><td>{c.currentNet.toFixed(2)}</td><td>{c.subsidyNet.toFixed(2)}</td><td>{rate}</td>
      <td className="result-cell"><span className={`result-label ${pending?'muted':success||running?'success':'warning'}`}>{running?<span className="spinner" aria-hidden="true"/>:pending?null:<Icon size={15} aria-hidden="true"/>}{pending?'待执行':running?'执行中':success?'报名成功':retrying?'待重试':'待核对'}</span>
        {!pending&&!success&&!running&&reason!=='待核对'&&<small>{reason}</small>}
      </td>
    </tr>;
  })}</tbody></table></div>;
}

export function SubsidyHistory({revision,onOpen}:{revision:number;onOpen:(id:string)=>void}){
  const [batches,setBatches]=useState<Batch[]>([]);
  const [loading,setLoading]=useState(true);
  const [error,setError]=useState('');
  useEffect(()=>{
    let active=true;
    let timer:number|undefined;
    async function load(){
      try{
        const list=await api<Batch[]>('/subsidies/history');
        if(!active)return;
        setBatches(list);
        setError('');
        if(list.some(batch=>batch.status==='执行中'))timer=window.setTimeout(()=>void load(),2500);
      }catch(e){if(active)setError(message(e));}
      finally{if(active)setLoading(false);}
    }
    void load();
    return ()=>{active=false;window.clearTimeout(timer);};
  },[revision]);
  return <div className="subsidy-history">
    {error&&<p role="alert" className="error-banner">{error}</p>}
    <section className="table-panel">
      <div className="table-toolbar"><h2>全部批次 <span className="muted">{batches.length}</span></h2></div>
      {loading?<p className="empty-table">正在读取任务记录…</p>:!batches.length?<p className="empty-table">暂无补贴报名批次</p>:
      <div className="table-scroll"><table><thead><tr>
        {['批次','店铺','创建时间','状态','进度','操作'].map(title=><th key={title}>{title}</th>)}
      </tr></thead><tbody>{batches.map(batch=><tr key={batch.id}>
        <td><strong>{batch.status==='旧版记录'?'旧版补贴记录':'补贴活动报名'}</strong><small className="batch-id">{batch.id.startsWith('legacy-')?'按店铺汇总':batch.id.slice(0,8)}</small></td>
        <td>{batch.storeName}</td><td>{displayTime(batch.createdAt)}</td><td>{batch.status}</td>
        <td>{batch.total!=null?`${batch.finished} / ${batch.total}`:batch.status==='执行中'?'正在筛查':'—'}</td>
        <td><button className="text-link" onClick={()=>onOpen(batch.id)}>
          查看<ArrowUpRight size={14} aria-hidden="true"/>
        </button></td>
      </tr>)}</tbody></table></div>}
    </section>
  </div>;
}
