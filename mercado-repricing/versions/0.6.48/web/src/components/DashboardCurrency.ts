import {createContext,useContext} from 'react';
import {money as format} from '../api/dashboard';

export const DashboardCurrency=createContext({currency:'BRL',rate:1});

export function useDashboardCurrency(){
 const {currency,rate}=useContext(DashboardCurrency);
 const symbol=currency==='CNY'?'¥':'R$';
 const money=(value:number|null|undefined)=>format(value==null?value:value*rate);
 const amount=(value:number|null|undefined)=>value==null?'—':`${symbol} ${money(value)}`;
 const tick=(value:number)=>Math.round(value*rate).toLocaleString('en-US');
 return {currency,symbol,money,amount,tick};
}
