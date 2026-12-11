using Repricing.Move;
namespace Repricing.Api;
public static class MoveEndpoints
{
 public sealed record PriceMode(bool DirectPrice);
 public sealed record InputTask(string Sku,string Target,string StoreName,string ImageName,string FileKey);
 public static void MapMove(this WebApplication app){
  app.MapGet("/api/move/batch",(MoveQueue queue)=>queue.Snapshot());
  app.MapGet("/api/move/batch/image/{batchId}/{taskId}",(string batchId,string taskId,MoveQueue queue)=>Results.File(queue.Image(batchId,taskId),"image/jpeg"));
  app.MapPost("/api/move/batch",async(HttpRequest request,MoveQueue queue,CancellationToken ct)=>{
   var form=await request.ReadFormAsync(ct);var inputs=System.Text.Json.JsonSerializer.Deserialize<InputTask[]>(form["tasks"].ToString(),new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))??throw new AppException("任务列表缺失。",400);
   var batch=new MoveBatch{Source=form["source"].ToString(),Independent=form["independent"]=="true",ApplyDiscount=form["applyDiscount"]=="true",DiscountSettings=new MoveDiscountSettings(form["preferential"]=="true",form["preferentialMode"].ToString() is {Length:>0} mode?mode:"None",decimal.TryParse(form["preferentialValue"],System.Globalization.NumberStyles.Number,System.Globalization.CultureInfo.InvariantCulture,out var value)?value:form["preferential"]=="true"?-1:0,form["directPrice"]=="true")};var files=new Dictionary<string,IFormFile>();var sharedFiles=form.Files.GroupBy(f=>f.Name).ToDictionary(g=>g.Key,g=>g.Single());
   foreach(var input in inputs){var task=new MoveQueueTask{Sku=input.Sku.Trim().ToUpperInvariant(),Target=input.Target,StoreName=input.StoreName,ImageName=Path.GetFileName(input.ImageName),ChangeImage=form["changeImage"]!="false"};batch.Tasks.Add(task);if(task.ChangeImage)files[task.Id]=sharedFiles.GetValueOrDefault(input.FileKey)??throw new AppException("主图文件缺失。",400);}
   await queue.Replace(batch,files,ct);return queue.Snapshot();
  });
  app.MapPost("/api/move/batch/main-images",(MoveQueue queue,string? taskId)=>{queue.StartMainImageRepair(taskId);return queue.Snapshot();});
  app.MapPost("/api/move/batch/start",(MoveQueue queue)=>{queue.Start(false);return queue.Snapshot();});
  app.MapPost("/api/move/batch/retry",(MoveQueue queue)=>{queue.Start(true);return queue.Snapshot();});
  app.MapPost("/api/move/batch/direct-price/{taskId}",async(string taskId,MoveQueue queue,CancellationToken ct)=>await queue.ApplyDirectPriceTask(taskId,ct));
  app.MapPost("/api/move/batch/price-mode",(PriceMode mode,MoveQueue queue)=>{queue.SetDirectPrice(mode.DirectPrice);return queue.Snapshot();});
  app.MapPost("/api/move/batch/pause",(MoveQueue queue)=>{queue.Pause();return queue.Snapshot();});
  app.MapPost("/api/move/run",async(HttpRequest request,UpSellerMove move,Repricing.Jobs.JobRunner runner,CancellationToken ct)=>{
   var form=await request.ReadFormAsync(ct);var image=form.Files.GetFile("image")??throw new AppException("请选择主图。",400);if(!runner.TryBeginMove())throw new AppException("另一搬运任务正在执行，请稍后再试。",409);
   try{await move.SaveDraft(form["sku"].ToString(),form["target"].ToString(),form["source"].ToString(),image,ct);return await move.Publish(form["sku"].ToString(),form["target"].ToString(),ct);}finally{runner.EndMove();}
  });
  app.MapGet("/api/move/stores",async(UpSellerMove move,CancellationToken ct)=>await move.Stores(ct));
  app.MapGet("/api/move/history",(UpSellerMove move,MoveQueue queue)=>{var recent=System.Text.Json.JsonSerializer.SerializeToNode(queue.History(),new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!.AsArray();var old=System.Text.Json.JsonSerializer.SerializeToNode(move.History())!.AsArray();return recent.Concat(old.Where(o=>!recent.Any(r=>UpSellerMove.Text(r,"sku")==UpSellerMove.Text(o,"sku")&&UpSellerMove.Text(r,"shopId")==UpSellerMove.Text(o,"shopId")))).OrderByDescending(n=>UpSellerMove.Text(n,"updatedAt")).Select(n=>n!.DeepClone()).ToArray();});
  app.MapPost("/api/move/draft",async(HttpRequest request,UpSellerMove move,Repricing.Jobs.JobRunner runner,CancellationToken ct)=>{
   var form=await request.ReadFormAsync(ct);var image=form.Files.GetFile("image")??throw new AppException("请选择主图。",400);
   if(!runner.TryBeginMove())throw new AppException("另一搬运任务正在执行，请等待当前步骤结束。",409);
   try{return await move.SaveDraft(form["sku"].ToString(),form["target"].ToString(),form["source"].ToString(),image,ct);}finally{runner.EndMove();}
  });
 }
}
