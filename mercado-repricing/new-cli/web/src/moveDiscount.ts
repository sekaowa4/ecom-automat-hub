export type DiscountSettings={preferential:boolean;mode:'None'|'Subtract'|'Percent';value:number;directPrice?:boolean};
export type DiscountResult={status:string;message:string;sourcePrice?:number;dealPrice?:number;startDate?:string;endDate?:string;mode?:'Promotion'|'DirectPrice'};
export function validDiscountSettings(settings:DiscountSettings):boolean{return !settings.preferential||(Number.isFinite(settings.value)&&settings.value>0&&(settings.mode==='Subtract'||settings.mode==='Percent'&&settings.value<=100));}
export function discountPreview(sourcePrice:number,settings:DiscountSettings):number|null{if(!validDiscountSettings(settings))return null;const result=!settings.preferential?sourcePrice:settings.mode==='Subtract'?sourcePrice-settings.value:sourcePrice*settings.value/100;return result>0?Math.round((result+Number.EPSILON)*100)/100:null;}
export function discountNeedsReview(result?:DiscountResult):boolean{return !!result&&['NeedsReview','Pending'].includes(result.status);}
export const discountLabels:Record<string,string>={Pending:'折扣待设置',Applied:'折扣已设置',Skipped:'折扣已跳过',NeedsReview:'折扣需处理'};

export function pricingResultLabel(result:DiscountResult):string {return result.mode==='DirectPrice'?({Applied:'原价已设置',Skipped:'原价已跳过',NeedsReview:'原价需处理',Pending:'原价待设置'}[result.status]||result.status):(discountLabels[result.status]||result.status);}
