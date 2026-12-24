import {useEffect,useState} from 'react';
import {Bot} from 'lucide-react';
import {api,message,post} from '../api/client';

type Robot={id:string;name:string;status:string;qrReady:boolean;quotaUntil?:string;authError?:string};
export type VideoRobotActivity={active?:string|null;action?:string|null;next?:string|null};
export function videoRobotText(robot?:VideoRobotActivity){
 if(!robot)return '正在读取企微机器人';
 if(robot.active)return `当前企微机器人：${robot.active}（${robot.action??'处理中'}）`;
 return robot.next?`当前企微机器人：${robot.next}`:'当前企微机器人：暂无可用额度';
}
const labels:Record<string,string>={
 Ready:'已授权',Quota:'下载额度已用完',Authorizing:'等待扫码',Unauthorized:'未授权',Failed:'授权未完成'
};
const endpoint='/video-wecom/robots';

function RobotQr({id,name}:{id:string;name:string}){
 const [image,setImage]=useState('');
 const [failed,setFailed]=useState(false);
 useEffect(()=>{
  const controller=new AbortController();
  let timer:number|undefined,url='';
  async function load(){
   try{
    const response=await fetch('/api'+endpoint+'/'+id+'/qr',{cache:'no-store',signal:controller.signal});
    if(!response.ok)throw new Error('QR unavailable');
    url=URL.createObjectURL(await response.blob());
    const probe=new Image();
    probe.src=url;
    await probe.decode();
    if(!controller.signal.aborted)setImage(url);
    else URL.revokeObjectURL(url);
   }catch{
    if(url)URL.revokeObjectURL(url);
    if(!controller.signal.aborted){setFailed(true);timer=window.setTimeout(()=>void load(),1500);}
   }
  }
  void load();
  return()=>{controller.abort();window.clearTimeout(timer);if(url)URL.revokeObjectURL(url);};
 },[id]);
 return image?<img width={160} height={160} src={image} alt={'用企业微信扫描授权 '+name}/>:
  <small role="status">{failed?'二维码暂未加载，正在重试…':'正在加载二维码…'}</small>;
}

export default function VideoWecomSettings(){
 const [robots,setRobots]=useState<Robot[]>([]);
 const [current,setCurrent]=useState<VideoRobotActivity>();
 const [name,setName]=useState('');
 const [error,setError]=useState('');
 const [busy,setBusy]=useState(false);
 async function refresh(){setRobots(await api<Robot[]>(endpoint));}
 useEffect(()=>{
  let alive=true;
  async function poll(){
   try{const [list,robot]=await Promise.all([api<Robot[]>(endpoint),api<VideoRobotActivity>('/video-wecom/current')]);if(alive){setRobots(list);setCurrent(robot);}}
   catch(e){if(alive)setError(message(e));}
  }
  void poll();
  const timer=setInterval(()=>void poll(),2000);
  return()=>{alive=false;clearInterval(timer);};
 },[]);
 async function configure(id?:string){
  setBusy(true);setError('');
  try{
   if(!id){id=(await post<{id:string}>(endpoint,{name})).id;setName('');}
   await post(endpoint+'/'+id+'/authorize',{});
   await refresh();
  }catch(e){setError(message(e));}
  finally{setBusy(false);}
 }
 async function changeRobot(id:string,action:'select'|'remove'){
  setBusy(true);setError('');
  try{
   await post(endpoint+'/'+id+'/'+action,{});
   await refresh();
   setCurrent(await api<VideoRobotActivity>('/video-wecom/current'));
  }catch(e){setError(message(e));}
  finally{setBusy(false);}
 }
 return <section className="settings-panel" aria-label="视频上传企微机器人">
  <div className="setting-row">
   <span className="setting-icon"><Bot size={22} aria-hidden="true"/></span>
   <div><h2>视频上传企微机器人</h2><p>每个机器人单独扫码授权。可手动选择优先使用的机器人，授权过期或下载额度用完会自动切换。</p>
    <p><strong>{videoRobotText(current)}</strong></p>
    <p>还没有独立授权时，使用本机原有的企微 CLI。</p>
   </div>
  </div>
  {robots.map(robot=><div className="setting-row" key={robot.id}>
   <span className="setting-icon"><Bot size={19} aria-hidden="true"/></span>
   <div><h2>{robot.name}</h2><p>{labels[robot.status]??robot.status}</p>
    {robot.authError&&<small>{robot.authError}</small>}
    {robot.qrReady&&<RobotQr id={robot.id} name={robot.name}/>}
    {robot.status==='Quota'&&robot.quotaUntil&&<small>下次尝试 {new Date(robot.quotaUntil).toLocaleString('zh-CN',{timeZone:'Asia/Shanghai'})}（北京时间）</small>}
   </div>
   <button type="button" className="button" disabled={busy||robot.status==='Authorizing'} onClick={()=>void configure(robot.id)}>
    {robot.status==='Authorizing'?'正在授权…':robot.status==='Ready'||robot.status==='Quota'?'重新授权':'扫码授权'}
   </button>
   <button type="button" className="button" disabled={busy||robot.status!=='Ready'||current?.next===robot.name} onClick={()=>void changeRobot(robot.id,'select')}>切换到此机器人</button>
   <button type="button" className="button" disabled={busy||robot.status==='Authorizing'} onClick={()=>{
    if(window.confirm(`移除「${robot.name}」？`))void changeRobot(robot.id,'remove');
   }}>移除</button>
  </div>)}
  <form className="setting-row" onSubmit={event=>{event.preventDefault();if(!busy&&name.trim())void configure();}}>
   <span className="setting-icon"><Bot size={19} aria-hidden="true"/></span>
   <div><label htmlFor="video-wecom-name">机器人名称</label><input id="video-wecom-name" value={name} maxLength={40} onChange={event=>setName(event.target.value)} placeholder="例如：素材下载备用"/></div>
   <button className="button" type="submit" disabled={busy||!name.trim()}>添加并扫码</button>
  </form>
  {error&&<p className="warning-note" role="alert">{error}</p>}
 </section>;
}
