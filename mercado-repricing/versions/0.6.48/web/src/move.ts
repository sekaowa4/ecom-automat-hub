export interface MoveStore {id:string;name:string;number:string|null}
export interface MoveImage {index:number;name:string;size:number;width:number;height:number;error?:string}
export interface MoveTask {id:string;sku:string;store:MoveStore;image?:MoveImage;issues:string[]}
export function moveStoreNumber(id:string,name:string):string|null {
 return /(?:店铺?|meli)\s*([1-9]\d*)$/i.exec(name)?.[1]??/^meli\s*([1-9]\d*)$/i.exec(id)?.[1]??null;
}
export function prepareMoveTasks(images:MoveImage[],stores:MoveStore[],knownStores:MoveStore[]=stores):MoveTask[]{
 if(!stores.length)return [];
 const grouped=new Map<string,Map<string,MoveImage[]>>();
 const malformed:MoveTask[]=[];
 for(const image of images){
  const name=/^([A-Z0-9_]+)\.(png|jpe?g|webp|bmp)$/i.exec(image.name);
  const stem=name?.[1].toUpperCase();
  const suffix=stem?/^(NW\d+[A-Z]+)(\d+)$/.exec(stem):null;
  if(!stem||(suffix&&!knownStores.some(s=>s.number===suffix[2]))){
   for(const store of stores)malformed.push({id:JSON.stringify(['invalid',image.index,store.id]),sku:stem??image.name,store,image,issues:[!stem?'文件名须为精确 SKU，仅含字母、数字或下划线':'图片店铺编号不在所选目标中，请核对文件名或目标店铺']});
   continue;
  }
  if(suffix&&!stores.some(s=>s.number===suffix[2]))continue;
  const sku=suffix?.[1]??stem,number=suffix?.[2]??'';
  const variants=grouped.get(sku)??new Map<string,MoveImage[]>();
  variants.set(number,[...(variants.get(number)??[]),image]);grouped.set(sku,variants);
 }
 const tasks:MoveTask[]=[];
 for(const [sku,variants] of grouped){
  for(const store of stores){
   const specific=store.number?variants.get(store.number):undefined;
   const candidates=specific??variants.get('')??[];
   const image=candidates[0],issues:string[]=[];
   if(!image)issues.push('缺少此店铺主图，请补充通用图或店铺专用图');
   if(candidates.length>1)issues.push('同一 SKU 和店铺的主图重复，请只保留一张');
   if(image){
    if(image.error)issues.push(image.error);
    if(!image.size)issues.push('图片为空文件');
    if(image.size>20*1024*1024)issues.push('图片超过 20 MB，请先缩小');
    if(!image.error&&(image.width<800||image.height<800))issues.push('图片须至少为 800 × 800 像素');
   }
   tasks.push({id:JSON.stringify([sku,store.id]),sku,store,image,issues});
  }
 }
 return [...tasks,...malformed];
}
