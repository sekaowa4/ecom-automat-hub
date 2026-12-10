using System.Text.Json;
using Repricing.Jobs;
namespace Repricing.Move;

public record MoveSource(string Id,string ShopId,string Name,string[] Skus,string FamilyId="");
public record MoveUpdate(string Step,string? Title=null,string? SourceName=null,Dictionary<string,string>? Descriptions=null,string? DraftId=null,string? ItemId=null);
public interface IMoveOperations {
 Task<MoveImageResult> EnsureMainImage(MoveQueueTask task,Action<MoveUpdate> progress,CancellationToken ct)=>Task.FromResult(new MoveImageResult("Verified","已核验主图"));
 Task<MoveDiscountResult> ApplyDiscount(MoveQueueTask task,MoveDiscountSettings settings,Action<MoveUpdate> progress,CancellationToken ct)=>Task.FromResult(new MoveDiscountResult("Skipped","未配置折扣操作"));
 Task SyncBatch(string[] ids,CancellationToken ct)=>Task.CompletedTask;
 Task<MoveSource> Resolve(string sku,string source,string target,CancellationToken ct);
 Task Prepare(MoveQueueTask task,IReadOnlyDictionary<string,string> images,bool independent,Action<MoveUpdate> progress,CancellationToken ct);
 Task<string> Release(MoveQueueTask task,Action<MoveUpdate> progress,CancellationToken ct);
}
public sealed class MovePauseRequested:Exception;
public sealed class MoveQueueTask {
 [System.Text.Json.Serialization.JsonIgnore] public bool ShouldPause{get;set;}
 [System.Text.Json.Serialization.JsonIgnore] public string? JournalSku{get;set;}
 public string Id{get;set;}=Guid.NewGuid().ToString("N"); public string Sku{get;set;}="";public string Target{get;set;}="";public string StoreName{get;set;}="";
 public bool ChangeImage{get;set;}=true;public string Image{get;set;}="";public string ImageName{get;set;}="";public string Status{get;set;}="Pending";public string Step{get;set;}="等待执行";public string Error{get;set;}="";
 public MoveImageResult? MainImage{get;set;}
 public MoveDiscountResult? Discount{get;set;}
 public MoveSource? Source{get;set;} public string PrimaryId{get;set;}="";public string Title{get;set;}="";public string DraftId{get;set;}="";public string ItemId{get;set;}="";
 public Dictionary<string,string> Descriptions{get;set;}=[]; public List<MoveQueueLog> Logs{get;set;}=[];
}
public record MoveQueueLog(DateTimeOffset Time,string Message);
public sealed class MoveBatch {
 public string ImageRepairTaskId{get;set;}="";public bool RepairImagesOnly{get;set;}public bool ApplyDiscount{get;set;}public MoveDiscountSettings DiscountSettings{get;set;}=new();
 public string Id{get;set;}=Guid.NewGuid().ToString("N");public string Source{get;set;}=""; public bool Independent{get;set;} public string SyncStatus{get;set;}="";public string SyncError{get;set;}=""; public bool Running{get;set;} public bool PauseRequested{get;set;}
 public List<MoveQueueTask> Tasks{get;set;}=[];
}
public sealed class MoveQueue : BackgroundService {
 readonly object sync=new();readonly IMoveOperations operations;readonly JobRunner? runner;readonly ILogger<MoveQueue> logger;readonly string root;readonly SemaphoreSlim signal=new(0,1);MoveBatch? batch;bool ownsMove;
 static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
 public MoveQueue(IMoveOperations operations,IConfiguration config,ILogger<MoveQueue> logger,JobRunner? runner=null){this.operations=operations;this.runner=runner;this.logger=logger;root=Path.Combine(config["DataDirectory"]??Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"MercadoRepricing"),"move-batches");Directory.CreateDirectory(root);var file=Path.Combine(root,"current.json");if(File.Exists(file)){batch=JsonSerializer.Deserialize<MoveBatch>(File.ReadAllText(file),Json);if(batch!=null){batch.Running=false;batch.RepairImagesOnly=false;batch.PauseRequested=false;foreach(var t in batch.Tasks.Where(t=>t.Status=="Running")){t.Status="Error";t.Error="服务中断；重试会复用原草稿并回查发布结果。";Log(t,t.Error);}Persist();}}}
 void Persist(){if(batch==null)return;var file=Path.Combine(root,"current.json");File.WriteAllText(file+".tmp",JsonSerializer.Serialize(batch,Json));File.Move(file+".tmp",file,true);var archive=Path.Combine(root,batch.Id+".json");File.Copy(file,archive+".tmp",true);File.Move(archive+".tmp",archive,true);}
 static bool DiscountNeedsWork(MoveQueueTask task)=>task.Status=="Published"&&task.Discount?.Status is not "Applied" and not "Skipped";
 static void Log(MoveQueueTask task,string message){task.Step=message;task.Logs.Add(new(DateTimeOffset.Now,message));}
 public object Snapshot(){lock(sync)return batch==null?new{ id="",source="",independent=false,running=false,pauseRequested=false,tasks=Array.Empty<object>()}:new{batch.Id,batch.Source,batch.Independent,batch.ApplyDiscount,batch.DiscountSettings,batch.SyncStatus,batch.SyncError,batch.Running,batch.PauseRequested,tasks=batch.Tasks.Select(t=>new{t.Id,t.Sku,t.Target,t.StoreName,t.ImageName,t.ChangeImage,t.Status,t.Step,t.Error,t.Source,t.PrimaryId,t.Title,t.DraftId,t.ItemId,t.MainImage,t.Discount,t.Descriptions,t.Logs,imageUrl=t.ChangeImage?$"/api/move/batch/image/{batch.Id}/{t.Id}":""}).ToArray()};}
 public byte[] Image(string batchId,string taskId){lock(sync){if(batch?.Id!=batchId)throw new AppException("素材批次已变更。",404);var task=batch.Tasks.SingleOrDefault(t=>t.Id==taskId)??throw new AppException("素材不存在。",404);return File.ReadAllBytes(task.Image);}}
 public async Task Replace(MoveBatch next,IReadOnlyDictionary<string,IFormFile> files,CancellationToken ct){
  MoveDiscountPolicy.Validate(next.DiscountSettings);
  if(next.Tasks.Count is 0 or >800)throw new AppException("单批须为 1–800 个店铺任务。",400);
  if(next.Tasks.GroupBy(t=>t.Target+"|"+t.Sku).Any(g=>g.Count()>1))throw new AppException("SKU 和目标店铺重复。",400);
  lock(sync)if(batch?.Running==true)throw new AppException("请先暂停当前搬运任务。",409);
  var folder=Path.Combine(root,next.Id);Directory.CreateDirectory(folder);long total=0;var cached=new Dictionary<IFormFile,string>();
  foreach(var task in next.Tasks){if(!System.Text.RegularExpressions.Regex.IsMatch(task.Sku,@"^[A-Z0-9_]{1,80}$")||string.IsNullOrWhiteSpace(task.Target)||task.Target==next.Source)throw new AppException("SKU、来源或目标店铺无效。",400);if(!task.ChangeImage){task.Status="Pending";Log(task,"保留来源主图，等待执行");continue;}if(!files.TryGetValue(task.Id,out var file)||file.Length<=0||file.Length>2*1024*1024||file.ContentType!="image/jpeg")throw new AppException("请提供处理后不超过 2 MB 的 JPEG 主图。",400);if(!cached.ContainsKey(file))total+=file.Length;if(total>85*1024*1024)throw new AppException("单批素材不能超过 85 MB。",400);if(cached.TryGetValue(file,out var saved))task.Image=saved;else{using var bytes=new MemoryStream();await file.CopyToAsync(bytes,ct);ValidateImage(bytes.ToArray());task.Image=Path.Combine(folder,task.Id+".jpg");await File.WriteAllBytesAsync(task.Image,bytes.ToArray(),ct);cached[file]=task.Image;}task.Status="Pending";Log(task,"素材已保存到本机，等待执行");}
  lock(sync){if(batch?.Running==true)throw new AppException("搬运任务已启动，请先暂停。",409);batch=next;Persist();}
 }
 public static void ValidateImage(byte[] data){
  if(data.Length<4||data[0]!=255||data[1]!=216)throw new AppException("上传素材必须为真实 JPEG 图片。",400);
  for(int p=2;p+3<data.Length;){if(data[p++]!=255)continue;while(p<data.Length&&data[p]==255)p++;if(p>=data.Length)break;var marker=data[p++];if(marker==0xD9||marker==0xDA)break;if(marker is 0xD8 or 0x01 or >=0xD0 and <=0xD7)continue;if(p+1>=data.Length)break;var length=(data[p]<<8)|data[p+1];if(length<2||p+length>data.Length)break;if(marker is >=0xC0 and <=0xC3 or >=0xC5 and <=0xC7 or >=0xC9 and <=0xCB or >=0xCD and <=0xCF){if(length<7)break;var height=(data[p+3]<<8)|data[p+4];var width=(data[p+5]<<8)|data[p+6];if(width>=800&&height>=800&&width<=1600&&height<=1600)return;break;}p+=length;}
  throw new AppException("主图尺寸或 JPEG 结构无效，请重新导入处理。",400);
 }
 public object[] History(){lock(sync){return Directory.GetFiles(root,"*.json").Where(f=>Path.GetFileName(f)!="current.json").Select(f=>JsonSerializer.Deserialize<MoveBatch>(File.ReadAllText(f),Json)).Where(b=>b!=null).SelectMany(b=>b!.Tasks.Select(t=>(object)new{id=b.Id+"-"+t.Id,sku=t.Sku,shopId=t.Target,draftId=t.DraftId,status=t.Status,error=t.Error,discount=t.Discount,mainImage=t.MainImage,title=t.Title,sourceName=t.Source?.Name??"",itemId=t.ItemId,updatedAt=t.Logs.LastOrDefault()?.Time.ToString("O")??"",logs=t.Logs})).ToArray();}}
 public void Start(bool retry){lock(sync){if(batch==null)throw new AppException("请先导入素材。",409);if(batch.Running)throw new AppException("搬运正在执行。",409);var eligible=batch.Tasks.Where(t=>retry?t.Status=="Error"||t.Status=="Publishing"||(batch.ApplyDiscount&&DiscountNeedsWork(t)||t.Status=="Published"&&t.ChangeImage&&t.MainImage?.Status=="NeedsReview"):t.Status is "Pending" or "Paused").ToArray();if(eligible.Length==0)throw new AppException("没有可执行的任务。",409);if(runner!=null&&!runner.TryBeginMove())throw new AppException("另一搬运任务正在执行。",409);ownsMove=true;foreach(var t in eligible){if(t.Status!="Published")t.Status="Pending";t.Error="";t.ShouldPause=false;}batch.RepairImagesOnly=false;batch.Running=true;batch.PauseRequested=false;Persist();signal.Release();}}
 public void StartMainImageRepair(string? taskId=null){lock(sync){if(batch==null||batch.Running)throw new AppException("请先暂停当前任务。",409);if(!batch.Tasks.Any(t=>t.Status=="Published"&&t.ChangeImage))throw new AppException("没有可核验的已发布主图任务。",409);if(taskId!=null&&!batch.Tasks.Any(t=>t.Id==taskId&&t.Status=="Published"&&t.ChangeImage))throw new AppException("主图任务不存在或尚未发布。",409);if(runner!=null&&!runner.TryBeginMove())throw new AppException("另一搬运任务正在执行。",409);ownsMove=true;batch.ImageRepairTaskId=taskId??"";batch.RepairImagesOnly=true;batch.Running=true;batch.PauseRequested=false;foreach(var t in batch.Tasks)t.ShouldPause=false;Persist();signal.Release();}}
 async Task VerifyTaskImage(MoveQueueTask task,CancellationToken ct){try{var result=await operations.EnsureMainImage(task,u=>Update(task,u),ct);lock(sync){task.MainImage=result;Log(task,result.Message);Persist();}}catch(MovePauseRequested){}catch(OperationCanceledException){throw;}catch(Exception e){lock(sync){task.MainImage=new("NeedsReview",SafeError(e));Log(task,"商品已发布，主图需处理："+task.MainImage.Message);Persist();}}}
 public async Task<object> ApplyDirectPriceTask(string taskId,CancellationToken ct){MoveQueueTask task;MoveDiscountSettings settings;
  lock(sync){if(batch==null||batch.Running||!batch.DiscountSettings.DirectPrice)throw new AppException("请先暂停并启用新店铺原价模式。",409);task=batch.Tasks.SingleOrDefault(t=>t.Id==taskId)??throw new AppException("任务不存在。",404);if(task.Status!="Published"||task.ItemId=="")throw new AppException("只可对已核验发布的任务设置原价。",409);if(runner!=null&&!runner.TryBeginMove())throw new AppException("另一搬运任务正在执行。",409);settings=batch.DiscountSettings;batch.Running=true;task.ShouldPause=false;Persist();}
  try{var result=await operations.ApplyDiscount(task,settings,u=>Update(task,u),ct);lock(sync){task.Discount=result;Log(task,result.Message);Persist();}return Snapshot();}catch(Exception e){lock(sync){task.Discount=new("NeedsReview",SafeError(e),Mode:"DirectPrice");Log(task,task.Discount.Message);Persist();}throw;}finally{lock(sync){batch!.Running=false;Persist();runner?.EndMove();}}
 }
 public void SetDirectPrice(bool enabled){lock(sync){if(batch==null||batch.Running)throw new AppException("请先暂停并等待本批任务结束。",409);if(enabled&&batch.Tasks.Any(t=>t.Discount?.Status=="Applied"&&t.Discount.Mode!="DirectPrice"))throw new AppException("本批已有活动折扣，请先核对，未改动原价。",409);batch.DiscountSettings=batch.DiscountSettings with{DirectPrice=enabled};batch.ApplyDiscount=true;foreach(var t in batch.Tasks.Where(t=>t.Status=="Published")){t.Discount=new("Pending",enabled?"等待按新店铺模式设置原价":"等待设置折扣",Mode:enabled?"DirectPrice":"Promotion");Log(t,enabled?"本批切换为新店铺直接原价模式":"本批切换为活动折扣模式");}Persist();}}
 public void Pause(){lock(sync){if(batch?.Running!=true)return;batch.PauseRequested=true;foreach(var t in batch.Tasks)t.ShouldPause=true;Persist();}}
 void Update(MoveQueueTask task,MoveUpdate update){lock(sync){if(update.Title!=null)task.Title=update.Title;if(update.SourceName!=null&&task.Source!=null)task.Source=task.Source with{Name=update.SourceName};if(update.Descriptions!=null)task.Descriptions=update.Descriptions;if(update.DraftId!=null)task.DraftId=update.DraftId;if(update.ItemId!=null)task.ItemId=update.ItemId;Log(task,update.Step);Persist();}}
 bool Pausing{get{lock(sync)return batch?.PauseRequested==true;}}
 protected override async Task ExecuteAsync(CancellationToken stoppingToken){while(!stoppingToken.IsCancellationRequested){try{await signal.WaitAsync(stoppingToken);await Run(stoppingToken);}catch(OperationCanceledException)when(stoppingToken.IsCancellationRequested){break;}catch(Exception e){logger.LogError(e,"搬运后台任务异常");}finally{lock(sync){if(batch?.Running==true){batch.Running=false;batch.RepairImagesOnly=false;foreach(var t in batch.Tasks.Where(t=>t.Status=="Running")){t.Status="Error";t.Error="服务中断，请重试恢复。";}Persist();}if(ownsMove){runner?.EndMove();ownsMove=false;}}}}}
 async Task Run(CancellationToken ct){
  MoveBatch current;lock(sync)current=batch!;
  if(current.RepairImagesOnly){foreach(var t in current.Tasks.Where(t=>t.Status=="Published"&&t.ChangeImage&&(current.ImageRepairTaskId==""||t.Id==current.ImageRepairTaskId))){if(Pausing)break;await VerifyTaskImage(t,ct);}if(!Pausing){var ids=current.Tasks.Where(t=>t.Status=="Published").Select(t=>t.DraftId).Distinct().ToArray();if(ids.Length>0){await operations.SyncBatch(ids,ct);lock(sync){current.SyncStatus="主图处理结束，整批目标商品同步完成";Persist();}}}return;}
  // Resolve source identities first; synchronization still runs once per batch.
  foreach(var task in current.Tasks.Where(t=>t.Status=="Pending")){if(Pausing)break;try{task.Source??=await operations.Resolve(task.Sku,current.Source,task.Target,ct);Update(task,new("已匹配来源："+task.Source.Name));}catch(OperationCanceledException){throw;}catch(Exception e){lock(sync){task.Status="Error";task.Error=SafeError(e);Log(task,task.Error);Persist();}}}
  if(!Pausing){var sources=current.Tasks.Where(t=>t.Status=="Pending"&&t.Source!=null).Select(t=>t.Source!.Id).Distinct().ToArray();if(sources.Length>0){lock(sync){current.SyncStatus="同步来源商品中";current.SyncError="";Persist();}await operations.SyncBatch(sources,ct);foreach(var t in current.Tasks.Where(t=>t.Status=="Pending"))Update(t,new("本批来源商品同步完成"));}}
  var imageProcessed=new HashSet<string>();
  var discountProcessed=new HashSet<string>();
  async Task Discount(MoveQueueTask task){discountProcessed.Add(task.Id);
   try{Update(task,new("商品已发布，正在处理折扣"));var discount=await operations.ApplyDiscount(task,current.DiscountSettings,u=>Update(task,u),ct);lock(sync){task.Discount=discount;Log(task,discount.Message);Persist();}}
   catch(MovePauseRequested){}catch(OperationCanceledException){throw;}catch(Exception e){lock(sync){task.Discount=new("NeedsReview",SafeError(e),Mode:current.DiscountSettings.DirectPrice?"DirectPrice":"Promotion");Log(task,"商品已发布，折扣需处理："+task.Discount.Message);Persist();}}
  }
  var groups=current.Tasks.Where(t=>t.Status=="Pending"&&t.Source!=null).GroupBy(t=>t.Id);
  foreach(var group in groups){if(Pausing)break;var tasks=group.ToArray();var primary=tasks[0];try{
    lock(sync){primary.ShouldPause=false;foreach(var t in tasks){t.Status="Running";t.PrimaryId=primary.Id;}Persist();}
    var members=current.Independent?tasks:current.Tasks.Where(t=>t.Target==primary.Target&&t.ChangeImage==primary.ChangeImage&&t.Source!=null&&t.Source.ShopId==primary.Source!.ShopId&&(primary.Source.FamilyId!=""?t.Source.FamilyId==primary.Source.FamilyId:t.Source.Id==primary.Source.Id)).ToArray();
    var images=members.ToDictionary(t=>t.Sku,t=>t.Image,StringComparer.OrdinalIgnoreCase);
    void Progress(MoveUpdate u){foreach(var t in tasks)Update(t,u);}
    await operations.Prepare(primary,images,current.Independent,Progress,ct);
    if(Pausing){lock(sync){foreach(var t in tasks){t.Status="Paused";Log(t,"草稿已保存，暂停在发布前");}Persist();}break;}
    var status=await operations.Release(primary,Progress,ct);
    lock(sync){foreach(var t in tasks){t.Status=status;if(status=="Published"&&current.ApplyDiscount&&t.Discount==null)t.Discount=new("Pending",current.DiscountSettings.DirectPrice?"商品已发布，等待设置新店铺原价":"商品已发布，等待设置折扣",Mode:current.DiscountSettings.DirectPrice?"DirectPrice":"Promotion");Log(t,status=="Published"?"发布成功并已回查商品号":"发布处理中，重试时仅回查");}Persist();}
    if(status=="Published"&&primary.ChangeImage&&!Pausing){imageProcessed.Add(primary.Id);await VerifyTaskImage(primary,ct);}
    if(status=="Published"&&current.ApplyDiscount&&!Pausing)await Discount(primary);
   }catch(MovePauseRequested){lock(sync){foreach(var t in tasks){t.Status="Paused";Log(t,"已在当前操作结束后暂停");}Persist();}break;}catch(OperationCanceledException){throw;}catch(Exception e){lock(sync){foreach(var t in tasks){t.Status="Error";t.Error=SafeError(e);Log(t,t.Error);}Persist();}}
  }
  foreach(var task in current.Tasks.Where(t=>t.Status=="Published"&&t.ChangeImage&&t.MainImage?.Status=="NeedsReview"&&!imageProcessed.Contains(t.Id))){if(Pausing)break;await VerifyTaskImage(task,ct);}
  if(current.ApplyDiscount){foreach(var task in current.Tasks.Where(t=>DiscountNeedsWork(t)&&!discountProcessed.Contains(t.Id))){if(Pausing)break;await Discount(task);}}
  if(!Pausing&&!current.Tasks.Any(t=>t.Status is "Pending" or "Paused" or "Running")){
   var targets=current.Tasks.Where(t=>t.Status=="Published"&&t.DraftId!="").Select(t=>t.DraftId).Distinct().ToArray();
   if(targets.Length>0){lock(sync){current.SyncStatus="整批搬运结束，正在同步目标商品";Persist();}try{await operations.SyncBatch(targets,ct);lock(sync){current.SyncStatus="整批目标商品同步完成";current.SyncError="";foreach(var t in current.Tasks.Where(t=>t.Status=="Published"))Log(t,"整批搬运结束，目标商品统一同步完成");Persist();}}catch(Exception e)when(e is not OperationCanceledException){lock(sync){current.SyncStatus="整批目标同步失败";current.SyncError=SafeError(e);foreach(var t in current.Tasks.Where(t=>t.Status=="Published"))Log(t,current.SyncStatus+"："+current.SyncError);Persist();}}}
  }
  lock(sync){foreach(var t in current.Tasks.Where(t=>t.Status=="Pending"))t.Status="Paused";current.PauseRequested=false;Persist();}
 }
 static string SafeError(Exception e)=>e is AppException?e.Message:"连接或处理异常；请重试恢复，提交结果不明时会先回查。";
}
