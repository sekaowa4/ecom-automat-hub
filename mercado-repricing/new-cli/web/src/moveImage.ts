export async function normalizeMoveImage(file:File):Promise<{file:File;width:number;height:number;note:string}>{
 const bitmap=await createImageBitmap(file);
 try{
  const originalWidth=bitmap.width,originalHeight=bitmap.height;
  if(!originalWidth||!originalHeight)throw Error('图片尺寸无效');
  const scale=Math.min(1,1600/Math.max(originalWidth,originalHeight));
  const width=Math.max(800,Math.round(originalWidth*scale)),height=Math.max(800,Math.round(originalHeight*scale));
  const canvas=document.createElement('canvas');canvas.width=width;canvas.height=height;
  const ctx=canvas.getContext('2d');if(!ctx)throw Error('图片处理不可用');
  ctx.fillStyle='#fff';ctx.fillRect(0,0,width,height);
  const drawWidth=Math.round(originalWidth*scale),drawHeight=Math.round(originalHeight*scale);
  ctx.drawImage(bitmap,Math.floor((width-drawWidth)/2),Math.floor((height-drawHeight)/2),drawWidth,drawHeight);
  let blob:Blob|null=null;
  for(const quality of [.95,.88,.8,.7,.6,.45,.3]){blob=await new Promise<Blob|null>(resolve=>canvas.toBlob(resolve,'image/jpeg',quality));if(blob&&blob.size<=2*1024*1024)break;}
  if(!blob||blob.size>2*1024*1024)throw Error('图片压缩后仍超过 2 MB');
  return {file:new File([blob],file.name.replace(/\.[^.]+$/,'.jpg'),{type:'image/jpeg'}),width,height,note:`原图 ${originalWidth} × ${originalHeight}；${originalWidth<800||originalHeight<800?'白边补足尺寸，未拉伸或裁切商品；':''}转 JPEG 并压缩至 ${(blob.size/1024/1024).toFixed(2)} MB`};
 }finally{bitmap.close();}
}
