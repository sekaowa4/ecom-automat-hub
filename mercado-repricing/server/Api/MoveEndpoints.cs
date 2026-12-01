using Repricing.Move;
namespace Repricing.Api;
public static class MoveEndpoints
{
 public static void MapMove(this WebApplication app){
  app.MapGet("/api/move/stores",async(UpSellerMove move,CancellationToken ct)=>await move.Stores(ct));
  app.MapGet("/api/move/history",(UpSellerMove move)=>move.History());
  app.MapPost("/api/move/draft",async(HttpRequest request,UpSellerMove move,Repricing.Jobs.JobRunner runner,CancellationToken ct)=>{
   var form=await request.ReadFormAsync(ct);var image=form.Files.GetFile("image")??throw new AppException("请选择主图。",400);
   if(!runner.TryBeginMove())throw new AppException("另有调价、报名或搬运任务运行中，请稍后再试。",409);
   try{return await move.SaveDraft(form["sku"].ToString(),form["target"].ToString(),form["source"].ToString(),image,ct);}finally{runner.EndMove();}
  });
 }
}
