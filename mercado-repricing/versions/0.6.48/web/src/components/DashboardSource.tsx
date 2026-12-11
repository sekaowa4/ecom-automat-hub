import {useEffect,useState} from 'react';
import {Database,Save} from 'lucide-react';
import {api,post,message} from '../api/client';
import type {BatchMapping} from '../api/dashboard';
export default function DashboardSource(){
 const [notice,setNotice]=useState(''),[error,setError]=useState('');
 const [cookie,setCookie]=useState(''),[savingCookie,setSavingCookie]=useState(false);
 async function saveCookie(event:React.FormEvent){
  event.preventDefault();
  setSavingCookie(true);setNotice('');setError('');
  try{
   await post('/dashboard/cookie',{cookie});
   setCookie('');
   window.dispatchEvent(new Event('dashboard-source-changed'));
   setNotice('Cookie 已加密保存，可返回数据看板重新读取。');
  }catch(e){setError(message(e));}
  finally{setSavingCookie(false);}
 }
 const [mapping,setMapping]=useState<BatchMapping|null>(null);
 useEffect(()=>{void api<BatchMapping>('/dashboard/batches').then(setMapping).catch(e=>setError(message(e)));},[]);
 const [updating,setUpdating]=useState(false);
 const [updatedAt,setUpdatedAt]=useState<string|null>();
 useEffect(()=>{
  const controller=new AbortController();
  void api<{updatedAt:string|null}>('/dashboard/stock/status',{signal:controller.signal})
   .then(({updatedAt})=>setUpdatedAt(current=>current??updatedAt))
   .catch(()=>{if(!controller.signal.aborted)setUpdatedAt(current=>current??null);});
  return()=>controller.abort();
 },[]);
 async function updateStock(){
  setUpdating(true);setError('');setNotice('');
  try{const snapshot=await post<{updatedAt:string}>('/dashboard/stock/update');setUpdatedAt(snapshot.updatedAt);window.dispatchEvent(new Event('dashboard-source-changed'));setNotice('企微快照已更新。');}
  catch(e){setError(message(e));}
  finally{setUpdating(false);}
 }
 const count=mapping?Object.keys(mapping.values).length:0;
 const mappingStatus=mapping?.fileName==='批次对应表.xlsx'&&mapping.importedAt===null?`内置映射 · ${count} 个 SKU`:count?`本机现存映射 · ${count} 个 SKU`:'未找到内置批次对应表';
 return <section className="settings-panel dashboard-source"><div className="setting-row"><span className="setting-icon"><Database size={22}/></span><div><h2>UpSeller 数据看板</h2><p>优先使用随本地压缩包附带的 UpSeller 只读配置。压缩包中的登录凭据只由本地服务读取，请仅发给有权限的同事。</p><form onSubmit={saveCookie}><label htmlFor="dashboard-cookie">更新 UpSeller Cookie</label><div className="dashboard-source-input"><input id="dashboard-cookie" type="password" value={cookie} onChange={e=>setCookie(e.target.value)} autoComplete="new-password" spellCheck={false} maxLength={8197} placeholder="粘贴 us_u Cookie 值"/><button className="button primary" disabled={savingCookie||!cookie.trim()} type="submit"><Save size={15}/>{savingCookie?'保存中…':'加密保存'}</button></div><p>保存后输入框自动清空，Cookie 加密保存在本机。</p></form><label>企微在线表快照</label><p>日常刷新使用本机快照。在线表有改动时，点击下方按钮更新。</p><button type="button" className="button" disabled={updating} onClick={()=>void updateStock()}>{updating?"正在更新企微快照…":"更新利润/产品定义/销售性质"}</button><p role="status">最近更新时间　{updatedAt?<time dateTime={updatedAt}>{new Date(updatedAt).toLocaleString('zh-CN',{hour12:false,timeZone:'Asia/Shanghai'})}</time>:updatedAt===null?'暂无记录':'读取中…'}</p><label>SKU 批次对应表</label><p role="status">{mapping?mappingStatus:'正在读取内置批次映射…'}</p>{mapping?.unmatched? <p>{mapping.unmatched} 个 SKU 无有效批次，排行中显示“未匹配”。</p>:null}<p>批次表随本机压缩包内置，无需上传；缺失或 #N/A 显示未匹配，冲突会报告表格问题。</p>{error&&<p className="warning-note" role="alert">{error}</p>}{notice&&<p role="status">{notice}</p>}</div></div></section>;
}
