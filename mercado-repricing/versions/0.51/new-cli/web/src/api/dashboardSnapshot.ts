import {api} from './client';

const pending=new Map<string,Promise<unknown>>();
const memory=new Map<string,unknown>();

export function fetchSnapshot<T>(key:string,url:string,signal:AbortSignal,refresh=false):Promise<T>{
 const existing=pending.get(key);
 if(existing&&!refresh)return existing as Promise<T>;
 const request=api<T>(url,{signal}).then(value=>{
  if(!signal.aborted&&!(key.startsWith("sku:")&&(value as {missingOnline?:number})?.missingOnline))saveSnapshot(key,value);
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
  localStorage.removeItem(prefix+key);
  localStorage.setItem(prefix+key,JSON.stringify(value));
  const keys=Object.keys(localStorage).filter(name=>name.startsWith(prefix));
  for(const name of keys.slice(0,Math.max(0,keys.length-45)))localStorage.removeItem(name);
 }catch{/* The current session still has its in-memory data. */}
}
export function clearSnapshots(){
 memory.clear();
 try{for(const key of Object.keys(localStorage))if(key.startsWith('meli.snapshot.v1:'))localStorage.removeItem(key);}catch{}
}

export function clearSkuSnapshots(shop:string,date:string){
 const scope='sku:online-price:v7:'+JSON.stringify([shop,date]).slice(0,-1)+',';
 for(const key of memory.keys())if(key.startsWith(scope))memory.delete(key);
 const prefix='meli.snapshot.v1:'+scope;
 try{for(const key of Object.keys(localStorage))if(key.startsWith(prefix))localStorage.removeItem(key);}catch{}
}
