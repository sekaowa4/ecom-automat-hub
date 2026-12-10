import {useLayoutEffect,useState} from 'react';

type Formatter=(value:number|null|undefined)=>string;

export function AnimatedNumber({value,formatter,active,delay=0}:{value:number|null|undefined;formatter:Formatter;active:boolean;delay?:number}){
 const [current,setCurrent]=useState<number|null|undefined>(active&&value!=null?0:value);
 useLayoutEffect(()=>{
  if(value==null||!active||window.matchMedia('(prefers-reduced-motion: reduce)').matches){setCurrent(value);return;}
  setCurrent(0);
  let frame=0;
  const timer=window.setTimeout(()=>{
   let start=0;
   const tick=(now:number)=>{
    if(!start)start=now;
    const progress=Math.min(1,(now-start)/1050);
    setCurrent(value*(1-Math.pow(1-progress,3)));
    if(progress<1)frame=window.requestAnimationFrame(tick);
    else setCurrent(value);
   };
   frame=window.requestAnimationFrame(tick);
  },delay);
  return()=>{window.clearTimeout(timer);window.cancelAnimationFrame(frame);};
 },[active,delay,value]);
 return <>{formatter(current)}</>;
}
