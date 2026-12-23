import {api} from './client';

const pending=new Map<string,Promise<unknown>>();
const memory=new Map<string,unknown>();

export function fetchSnapshot<T>(key:string,url:string,signal:AbortSignal,refresh=false):Promise<T>{
 const existing=pending.get(key);
 if(existing&&!refresh)return existing as Promise<T>;
 const request=api<T>(url,{signal}).then(value=>{
  if(!signal.aborted&&pending.get(key)===request)saveSnapshot(key,value);
  return value;
 }).finally(()=>{if(pending.get(key)===request)pending.delete(key);});
 pending.set(key,request);
 signal.addEventListener('abort',()=>{if(pending.get(key)===request)pending.delete(key);},{once:true});
 return request;
}
export const skuPeriods=[1,3,7] as const;
export const skuSnapshotKey=(shop:string,date:string,days=1)=>'sku:online-price:v7:'+JSON.stringify([shop,date,days]);
export const skuSnapshotUrl=(shop:string,date:string,days=1)=>'/dashboard/sku-changes?'+new URLSearchParams({shop,reportDate:date,days:String(days)});

export function readSnapshot<T>(key:string):T|null{
 if(memory.has(key))return memory.get(key) as T;
 try{return JSON.parse(localStorage.getItem('meli.snapshot.v1:'+key)??'null') as T|null;}catch{return null;}
}
export function saveSnapshot<T>(key:string,value:T){
 memory.delete(key);
 memory.set(key,value);
 if(memory.size>45)memory.delete(memory.keys().next().value!);
 try{
  const prefix='meli.snapshot.v1:';
  const index='meli.snapshot.order.v1';
  let order:string[]=[];
  try{const parsed=JSON.parse(localStorage.getItem(index)??'[]');if(Array.isArray(parsed))order=parsed;}catch{}
  const existing=Object.keys(localStorage).filter(k=>k.startsWith(prefix)&&k!==prefix+key);
  const evict=[...existing.filter(k=>!order.includes(k)),...order.filter(k=>existing.includes(k))];
  while(evict.length>=45)localStorage.removeItem(evict.shift()!);
  const json=JSON.stringify(value);

  for(;;){
   try{localStorage.setItem(prefix+key,json);break;}
   catch(e){const oldest=evict.shift();if(!oldest)throw e;localStorage.removeItem(oldest);}
  }
  localStorage.setItem(index,JSON.stringify([...evict,prefix+key]));
 }catch{/* The current session still has its in-memory data. */}
}
export function clearSnapshots(){
 cancelSku("");
 memory.clear();
 try{for(const key of Object.keys(localStorage))if(key.startsWith('meli.snapshot.v1:'))localStorage.removeItem(key);}catch{}
}

export function clearSkuSnapshots(shop:string,date:string,days?:number){
 const scope=days?skuSnapshotKey(shop,date,days):'sku:online-price:v7:'+JSON.stringify([shop,date]).slice(0,-1)+',';
 cancelSku(scope);
 for(const key of memory.keys())if(key.startsWith(scope))memory.delete(key);
 const prefix='meli.snapshot.v1:'+scope;
 try{for(const key of Object.keys(localStorage))if(key.startsWith(prefix))localStorage.removeItem(key);}catch{}
}

// A view subscribes to a shared request. Navigation must not abort the sync.
const skuTasks=new Map<string,{controller:AbortController;summary:Promise<unknown>;full:Promise<unknown>}>();
function cancelSku(scope:string){
 for(const [key,task] of skuTasks)if(key.startsWith(scope)){
  task.controller.abort();
  skuTasks.delete(key);
 }
}
export function loadSku<T>(shop:string,date:string,days:number){
 const key=skuSnapshotKey(shop,date,days);
 const saved=readSnapshot<T>(key);
 if(saved)return {summary:Promise.resolve(undefined),full:Promise.resolve(saved)};
 let task=skuTasks.get(key);
 if(!task){
  const controller=new AbortController();
  const signal=controller.signal,url=skuSnapshotUrl(shop,date,days);
  const summary=api<T>(url+'&summary=true',{signal}).catch(()=>undefined);
  const full=summary.then(()=>{
   signal.throwIfAborted();
   return fetchSnapshot<T>(key,url,signal);
  }).finally(()=>{if(skuTasks.get(key)?.controller===controller)skuTasks.delete(key);});
  task={controller,summary,full};
  skuTasks.set(key,task);
 }
 return task as {summary:Promise<T|undefined>;full:Promise<T>};
}
