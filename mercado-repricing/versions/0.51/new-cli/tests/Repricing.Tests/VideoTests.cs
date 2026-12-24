using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Repricing.Execution;
using Repricing.Jobs;
using Repricing.Storage;
using Repricing.Video;
namespace Repricing.Tests;

public class VideoTests
{
    [Fact]
    public async Task MultiLinkChecksEachListingAndSkipsExisting()
    {
        using var fixture=new Fixture();
        var op=fixture.Operations;
        op.SplitLinks=true;op.UploadSucceeds=true;op.ReturnNewClip=true;
        using var q=fixture.Queue();await q.StartAsync(default);
        var batch=await q.StartAsync(new StartVideoRequest("123","SKU-A"),default);
        await fixture.Wait(q,batch.Id);
        var rows=q.History().Single().Rows;
        Assert.Equal(3,rows.Length);Assert.Equal(2,op.Uploads);
        Assert.Equal("Skipped",rows[1].Status);Assert.False(rows[1].Submitted);
        Assert.Equal(2,rows.Count(r=>r.Status=="Published"));
        await q.StopAsync(default);
    }
    [Fact]
    public async Task MissingTabRebindsOnlyReads()
    {
        int calls=0,releases=0;
        Task Release(){releases++;return Task.CompletedTask;}
        Task<int> Missing()=>throw new AppException("ZClaw [TARGET_NOT_FOUND]",409);
        Assert.Equal(42,await VideoOperations.WithFreshTarget(()=>++calls==1?Missing():Task.FromResult(42),Release,default));
        Assert.Equal(1,releases);
        await Assert.ThrowsAsync<AppException>(()=>VideoOperations.WithFreshTarget(Missing,Release,default));
        Assert.Equal(4,releases);
        await Assert.ThrowsAsync<AppException>(()=>VideoOperations.WithFreshTarget<int>(()=>throw new AppException("auth"),Release,default));
        Assert.Equal(4,releases);
    }
    [Fact]
    public void CliSelectionMustShowDelivery()
    {
        JsonElement Reply(object value)=>JsonSerializer.SerializeToElement(value);
        ZiniaoBridge.RequireAttachment(Reply(new{data=new{attached=true,stage="input_consumed"}}));
        ZiniaoBridge.RequireAttachment(Reply(new{attached=true,stage="input_attached"}));
        Assert.Throws<AppException>(()=>ZiniaoBridge.RequireAttachment(Reply(new{ok=true})));
        Assert.Throws<AppException>(()=>ZiniaoBridge.RequireAttachment(Reply(new{data=new{confirmationRequired=true}})));
        Assert.Throws<AppException>(()=>ZiniaoBridge.RequireAttachment(Reply(new{attached=false,stage="input_unverified"})));
        Assert.Equal("folder",ZiniaoBridge.DownloadFolder(Reply(new{data=new{downloadFolderPath="folder"}})));
    }
    [Fact]
    public async Task ConfirmedEmptySkipsBeforeFileSelection()
    {
        using var fixture=new Fixture();
        fixture.Operations.BeforePrepare=(_,_)=>throw new VideoEmptyException("SKU-A");
        var queue=fixture.Queue();await queue.StartAsync(default);
        var batch=await queue.StartAsync(new StartVideoRequest("123","SKU-A"),default);
        await fixture.Wait(queue,batch.Id);
        var row=queue.History().Single().Rows.Single();
        Assert.Equal("Skipped",row.Status);Assert.False(row.Submitted);Assert.Null(row.Asset);
        await queue.StopAsync(default);
    }
    [Fact]
    public void VideoRedirectRequiresMatchingProduct()
    {
        const string a="https://www.mercadolivre.com.br/video/creator/upload?item_id=MLB123&user_product_id=MLBU4";
        var b=a.Replace("www.","vendedores.")+"&origin=test";
        Assert.True(ZiniaoBridge.SameDestination(a,b));
        Assert.False(ZiniaoBridge.SameDestination(a,b.Replace("123","124")));
        Assert.False(ZiniaoBridge.SameDestination(a,b.Replace("MLBU4","MLBU9")));
        Assert.False(ZiniaoBridge.SameDestination(a,b.Replace("vendedores.","invalid.")));
    }
    [Theory]
    [InlineData("EM REVISÃO",true)]
    [InlineData("PUBLICADO",true)]
    [InlineData("RECUSADO",true)]
    [InlineData("PROCESSANDO",false)]
    [InlineData("",false)]
    public void ClipWaitsForDecision(string state,bool expected)=>Assert.Equal(expected,new VideoClip("clip",state).HasDecision);
    [Fact] public void RetryOnlyAfterVerifiedEmptyWithSafeCheckpoint()
    {
        var now=DateTimeOffset.UtcNow;
        var row=new VideoRow("A",Submitted:true,Plan:new VideoPlan("MLB1","",[],AllVariants:true),Asset:new VideoAsset("id","A.mp4","path",10),Sha256:"hash",EmptySince:now);
        Assert.False(row.CanRetryEmpty(now));
        Assert.True(row.CanRetryEmpty(now.AddSeconds(45)));
        Assert.True((row with{UploadError=true}).CanRetryEmpty(now));
        Assert.False((row with{Plan=row.Plan! with{BeforeIds=["old"]}}).CanRetryEmpty(now.AddMinutes(3)));
        Assert.False((row with{Asset=null}).CanRetryEmpty(now.AddMinutes(3)));
    }
    [Fact] public void JoinedSkuIsRejectedBeforeLookup()
    {
        Assert.Throws<AppException>(()=>VideoSource.ParseSkus("NW250924EAVNEGSANW260718NY"));
        Assert.Equal(2,VideoSource.ParseSkus("NW250924EAVNEGSA\nNW260718NY").Length);
    }
    [Fact] public void ZeroCountTailPreservesShopVideo()
    {
        var files=new List<VideoAsset>();
        var first=JsonSerializer.SerializeToElement(new{has_more=true,next_cursor="next",files=new[]{new{type="file",id="1",file_name="ABC.mp4",path="A06 店铺刊登/产品视频/视频 已完成/Meli店铺8/ABC.mp4",file_size=10}}});
        Assert.Equal("next",VideoSource.ReadPage(first,files));
        Assert.Null(VideoSource.ReadPage(JsonSerializer.SerializeToElement(new{files_count=0}),files));
        Assert.Equal("1",VideoSource.Match("ABC",files,8).Id);
    }
    [Theory]
    [InlineData("{}")]
    [InlineData("""{"files_count":0,"has_more":true}""")]
    [InlineData("""{"files":[{"type":"file"}]}""")]
    [InlineData("""{"files":[],"has_more":true}""")]
    [InlineData("""{"error":{},"files_count":0}""")]
    public void BrokenSearchIsNotMissingMaterial(string json)
    {
        using var page=JsonDocument.Parse(json);
        Assert.Contains("字段不完整",Assert.Throws<AppException>(()=>VideoSource.ReadPage(page.RootElement,[])).Message);
    }
    [Fact] public void NativeCliBypassesScriptPolicyAndPreservesJsonArguments()
    {
        var directory=Path.Combine(Path.GetTempPath(),"wecom-command-"+Guid.NewGuid());
        try
        {
            var bin=Path.Combine(directory,"npm","node_modules","@wecom","cli-win32-x64","bin");Directory.CreateDirectory(bin);
            var executable=Path.Combine(bin,"wecom-cli.exe");File.WriteAllText(executable,"");
            File.WriteAllText(Path.Combine(directory,"npm","wecom-cli.ps1"),"throw 'script execution disabled'");
            var args=new[]{"disk","files","search","--json",JsonSerializer.Serialize(new{keywords=new[]{"SKU-A","中文 SKU"},limit=100})};
            var command=VideoSource.Command(args,"",directory);
            Assert.Equal(executable,command.FileName);Assert.Equal(args,command.ArgumentList);Assert.False(command.UseShellExecute);Assert.True(command.CreateNoWindow);
            File.Delete(executable);
            Assert.Throws<AppException>(()=>VideoSource.Command(args,"",directory));
        }
        finally{Directory.Delete(directory,true);}
    }
    static VideoAsset Asset(string name="SKU-A.mp4",string? folder=null,string id="file-one")=>new(id,name,"公司/"+(folder??VideoSource.Folder)+"/"+name,4);
    [Fact] public void ProductNameBeforeCompleteSkuIsAcceptedWithoutMatchingSimilarCodes()
    {
        Assert.Equal("钥匙扣 中文说明 NW260773SA.mp4",VideoSource.Match("NW260773SA",[Asset("钥匙扣 中文说明 NW260773SA.mp4"),Asset("NW260773SA1.mp4"),Asset("ANW260773SA.mp4")]).Name);
        Assert.Throws<AppException>(()=>VideoSource.Match("NW260773SA",[Asset("NW260773SA1.mp4")]));
        Assert.Throws<AppException>(()=>VideoSource.Match("NW260773SA",[Asset("中文 NW260773SA.mp4"),Asset("其他 NW260773SA.mp4",id:"second")]));
    }
    [Fact] public void ExactSkuAndFolderAreRequired()
    {
        Assert.Equal("SKU-A.mp4",VideoSource.Match("SKU-A",[Asset(),Asset("SKU-AA.mp4"),Asset(folder:VideoSource.Folder+"-other")]).Name);
        Assert.Throws<AppException>(()=>VideoSource.Match("sku-a",[Asset()]));
        Assert.Throws<AppException>(()=>VideoSource.Match("SKU-A",[Asset(folder:"产品视频/视频 待P")]));
        Assert.Throws<AppException>(()=>VideoSource.Match("SKU-A",[Asset(),Asset(id:"file-two")]));
        Assert.Throws<AppException>(()=>VideoSource.Match("SKU-A",[Asset("SKU-A.exe")]));
        Assert.Throws<AppException>(()=>VideoSource.Match("SKU-A",[Asset() with{Size=0}]));
    }
    [Fact] public void SkuPasteDeduplicatesWithoutChangingCase()
    {
        Assert.Equal(new[]{"SKU-A","SKU-B","sku-a"},VideoSource.ParseSkus(" SKU-A\r\nSKU-B，SKU-A\tsku-a "));
        Assert.Throws<AppException>(()=>VideoSource.ParseSkus("../SKU"));
        Assert.Throws<AppException>(()=>VideoSource.ParseSkus(""));
        Assert.Throws<AppException>(()=>VideoSource.ParseSkus(string.Join('\n',Enumerable.Range(0,501).Select(i=>"S"+i))));
    }
    [Fact] public void ShopFallbackOnlyMatchesTheSelectedShop()
    {
        const string completed="A06 店铺刊登/产品视频/视频 已完成/";
        var other=Asset("SKU-A-店1.mp4",completed+"Meli店铺1");
        var similar=Asset("SKU-A-店80.mp4",completed+"Meli店铺80","shop80");
        var own=Asset("SKU-A-店8.mp4",completed+"Meli店铺8","shop8");
        Assert.Throws<AppException>(()=>VideoSource.Match("SKU-A",[other,similar,own]));
        Assert.Throws<AppException>(()=>VideoSource.Match("SKU-A",[other,similar],8));
        Assert.Equal(own,VideoSource.Match("SKU-A",[other,similar,own],8));
    }
    [Theory]
    [InlineData("https://www.mercadolivre.com.br/video/creator/upload?item_id=MLB123",true)]
    [InlineData("https://vendedores.mercadolivre.com.br/video/creator/upload?item_id=MLB123",true)]
    [InlineData("https://www.mercadolivre.com.br.attacker.test/video/creator/upload?item_id=MLB123",false)]
    [InlineData("https://www.mercadolivre.com.br/video/creator/upload?item_id=MLB1234",false)]
    [InlineData("http://www.mercadolivre.com.br/video/creator/upload?item_id=MLB123",false)]
    public void UploadUrlBindsExactItem(string url,bool valid)=>Assert.Equal(valid,VideoPlan.ValidUrl(url,"MLB123"));

    [Fact] public async Task UnknownSubmissionSurvivesRestartAndOnlyChecksOnResume()
    {
        using var fixture=new Fixture();
        var queue=fixture.Queue();await queue.StartAsync(default);
        var batch=await queue.StartAsync(new StartVideoRequest("123","SKU-A"),default);
        await fixture.Wait(queue,batch.Id);
        Assert.True(Assert.Single(queue.History()[0].Rows).Submitted);
        Assert.Equal("NeedsReview",queue.History()[0].Rows[0].Status);
        Assert.Equal(1,fixture.Operations.Uploads);
        await queue.StopAsync(default);queue.Dispose();
        var resumed=fixture.Queue();await resumed.StartAsync(default);
        await Assert.ThrowsAsync<AppException>(()=>resumed.StartAsync(new StartVideoRequest("123","SKU-A"),default));
        fixture.Operations.ReturnNewClip=true;
        resumed.Resume(batch.Id);await fixture.Wait(resumed,batch.Id);
        Assert.Equal("Published",resumed.History()[0].Rows[0].Status);
        Assert.Equal(1,fixture.Operations.Uploads);
        Assert.Equal(1,fixture.Operations.Checks);
        await resumed.StopAsync(default);resumed.Dispose();
    }
    [Fact] public void VideoGateBlocksMoveAndSubsidiesUntilAllVideoSlotsAreReleased()
    {
        using var fixture=new Fixture();var runner=fixture.Runner;
        Assert.True(runner.TryBeginVideo());Assert.True(runner.TryBeginVideo());Assert.True(runner.TryBeginVideo());
        Assert.False(runner.TryBeginMove());Assert.False(runner.TryBeginSubsidies());Assert.False(runner.TryBeginVideo());
        runner.EndVideo();runner.EndVideo();
        Assert.True(runner.VideoRunning);Assert.False(runner.TryBeginMove());Assert.False(runner.TryBeginSubsidies());
        runner.EndVideo();Assert.True(runner.TryBeginMove());Assert.False(runner.TryBeginVideo());runner.EndMove();
        Assert.True(runner.TryBeginSubsidies());Assert.False(runner.TryBeginVideo());runner.EndSubsidies();Assert.True(runner.TryBeginVideo());runner.EndVideo();
    }
    [Fact] public async Task DifferentSkusInSameFamilyShareOneUploadAndOneMaterial()
    {
        using var fixture=new Fixture();fixture.Operations.UploadSucceeds=true;fixture.Operations.ReturnNewClip=true;
        var queue=fixture.Queue();await queue.StartAsync(default);
        var batch=await queue.StartAsync(new StartVideoRequest("123","SKU-A\nSKU-B"),default);await fixture.Wait(queue,batch.Id);
        var rows=queue.History()[0].Rows;
        Assert.Equal(1,fixture.Operations.Uploads);Assert.Equal(1,fixture.Source.Finds);
        Assert.Equal("Published",rows[0].Status);Assert.Equal("Shared",rows[1].Status);
        Assert.Equal("SKU-A",rows[1].SharedSku);Assert.False(rows[1].Submitted);Assert.True(rows[0].Plan!.AllVariants);
        await queue.StopAsync(default);queue.Dispose();
    }
    [Fact] public async Task UnknownFamilySubmissionNeverUploadsSiblingEvenAfterRestart()
    {
        using var fixture=new Fixture();var queue=fixture.Queue();await queue.StartAsync(default);
        var batch=await queue.StartAsync(new StartVideoRequest("123","SKU-A\nSKU-B"),default);await fixture.Wait(queue,batch.Id);
        Assert.Equal(1,fixture.Operations.Uploads);Assert.All(queue.History()[0].Rows,r=>Assert.Equal("NeedsReview",r.Status));
        Assert.Equal("SKU-A",queue.History()[0].Rows[1].SharedSku);
        await queue.StopAsync(default);queue.Dispose();
        fixture.Operations.ReturnNewClip=true;var resumed=fixture.Queue();await resumed.StartAsync(default);resumed.Resume(batch.Id);await fixture.Wait(resumed,batch.Id);
        Assert.Equal(1,fixture.Operations.Uploads);Assert.Equal("Shared",resumed.History()[0].Rows[1].Status);
        await resumed.StopAsync(default);resumed.Dispose();
    }
    [Fact] public async Task SameFamilyAcrossBatchesIsStillUploadedOnlyOnce()
    {
        using var fixture=new Fixture();fixture.Operations.UploadSucceeds=true;fixture.Operations.ReturnNewClip=true;
        var queue=fixture.Queue();await queue.StartAsync(default);
        var first=await queue.StartAsync(new StartVideoRequest("123","SKU-A"),default);await fixture.Wait(queue,first.Id);
        var second=await queue.StartAsync(new StartVideoRequest("123","SKU-B"),default);await fixture.Wait(queue,second.Id);
        Assert.Equal(1,fixture.Operations.Uploads);Assert.Equal("Shared",queue.History()[0].Rows[0].Status);
        await queue.StopAsync(default);queue.Dispose();
    }
    [Theory]
    [InlineData(false,0)]
    [InlineData(true,1)]
    public async Task StoreUploadDoesNotDependOnShopee(bool productOnly,int expectedQueries)
    {
        using var fixture=new Fixture();
        var ops=fixture.Operations;
        ops.ShopeeGroup=productOnly;
        ops.ShopeeFails=ops.UploadSucceeds=ops.ReturnNewClip=true;
        var queue=fixture.Queue();await queue.StartAsync(default);
        var batch=await queue.StartAsync(new StartVideoRequest("123","SKU-A"),default);
        await fixture.Wait(queue,batch.Id);
        Assert.Equal(expectedQueries,ops.ShopeeCalls);
        Assert.Equal(1,ops.Uploads);
        Assert.Equal("Published",queue.History()[0].Rows[0].Status);
        await queue.StopAsync(default);queue.Dispose();
    }
    [Fact] public async Task UnrelatedFamiliesDoNotShareVideos()
    {
        using var fixture=new Fixture();fixture.Operations.UploadSucceeds=true;fixture.Operations.ReturnNewClip=true;fixture.Operations.SeparateFamilies=true;
        var queue=fixture.Queue();await queue.StartAsync(default);
        var batch=await queue.StartAsync(new StartVideoRequest("123","SKU-A\nSKU-B"),default);await fixture.Wait(queue,batch.Id);
        Assert.Equal(2,fixture.Operations.Uploads);Assert.All(queue.History()[0].Rows,r=>Assert.Equal("Published",r.Status));
        await queue.StopAsync(default);queue.Dispose();
    }
    [Fact] public async Task OldSingleVariantUnknownSubmissionBlocksNewSiblingUpload()
    {
        using var fixture=new Fixture();fixture.SeedLegacyUnknown();
        var queue=fixture.Queue();await queue.StartAsync(default);
        var batch=await queue.StartAsync(new StartVideoRequest("123","SKU-B"),default);await fixture.Wait(queue,batch.Id);
        Assert.Equal(0,fixture.Operations.Uploads);Assert.Equal(0,fixture.Source.Finds);
        Assert.Equal("Failed",queue.History()[0].Rows[0].Status);Assert.Contains("旧版",queue.History()[0].Rows[0].Message);
        Assert.False(queue.History()[1].Rows[0].Plan!.AllVariants);
        await queue.StopAsync(default);queue.Dispose();
    }
    [Fact] public async Task OneSiblingWithMaterialAlsoCoversEarlierSiblingWithoutMaterial()
    {
        using var fixture=new Fixture();fixture.Source.MissingSku="SKU-A";fixture.Operations.UploadSucceeds=true;fixture.Operations.ReturnNewClip=true;
        var queue=fixture.Queue();await queue.StartAsync(default);
        var batch=await queue.StartAsync(new StartVideoRequest("123","SKU-A\nSKU-B"),default);await fixture.Wait(queue,batch.Id);
        Assert.Equal(1,fixture.Operations.Uploads);Assert.Equal("Shared",queue.History()[0].Rows[0].Status);Assert.Equal("SKU-B",queue.History()[0].Rows[0].SharedSku);
        await queue.StopAsync(default);queue.Dispose();
    }
    [Fact] public async Task ExistingSharedClipSkipsMaterialAndUpload()
    {
        using var fixture=new Fixture();
        fixture.Operations.ExistingSharedClip=true;
        var queue=fixture.Queue();await queue.StartAsync(default);
        var batch=await queue.StartAsync(new StartVideoRequest("123","SKU-A\nSKU-B"),default);
        await fixture.Wait(queue,batch.Id);
        Assert.All(queue.History()[0].Rows,row=>
        {
            Assert.Equal("Shared",row.Status);
            Assert.Equal("existing-clip",Assert.Single(row.Clips!).Id);
            Assert.False(row.Submitted);
        });
        Assert.Equal(0,fixture.Operations.Uploads);Assert.Equal(0,fixture.Source.Finds);
        await queue.StopAsync(default);queue.Dispose();
    }
    [Fact] public async Task OldVariantOnlyReadbackDoesNotMarkFamilyRowsShared()
    {
        using var fixture=new Fixture();var id=fixture.SeedVariantOnlyOwnerWithPreparedSibling();fixture.Operations.ReturnNewClip=true;
        var queue=fixture.Queue();await queue.StartAsync(default);queue.Resume(id);await fixture.Wait(queue,id);
        Assert.Equal("Published",queue.History().Single(b=>b.Id==id).Rows[0].Status);
        Assert.Equal("Failed",queue.History().Single(b=>b.Id!=id).Rows[0].Status);
        Assert.Equal(0,fixture.Operations.Uploads);await queue.StopAsync(default);queue.Dispose();
    }
    [Fact] public async Task ClosedConnectionWaitsThenStopsAfterSevenRetries()
    {
        using var fixture=new Fixture(retrySeconds:1);
        int attempts=0;
        fixture.Operations.BeforePrepare=(_,_)=>{Interlocked.Increment(ref attempts);throw new AppException("平台页面导航失败（ERR_CONNECTION_CLOSED）",409);};
        var queue=fixture.Queue();await queue.StartAsync(default);
        var batch=await queue.StartAsync(new StartVideoRequest("123","SKU-A"),default);
        for(int i=0;i<100&&queue.History()[0].Rows[0].Status!="WaitingRetry";i++)await Task.Delay(20);
        Assert.Equal("WaitingRetry",queue.History()[0].Rows[0].Status);
        for(int i=0;i<150&&queue.History()[0].Status=="Running";i++)await Task.Delay(100);
        var row=queue.History()[0].Rows[0];
        Assert.Equal(8,attempts);Assert.Equal(7,row.NetworkRetries);Assert.Equal("Failed",row.Status);
        await queue.StopAsync(default);queue.Dispose();
    }
    [Fact] public async Task UnknownSubmissionAutomaticallyChecksWithoutUploadingAgain()
    {
        using var fixture=new Fixture(retrySeconds:1);
        var queue=fixture.Queue();await queue.StartAsync(default);
        var batch=await queue.StartAsync(new StartVideoRequest("123","SKU-A"),default);
        for(var i=0;i<100&&fixture.Operations.Uploads==0;i++)await Task.Delay(20);
        Assert.Equal(1,fixture.Operations.Uploads);
        fixture.Operations.ReturnNewClip=true;
        await fixture.Wait(queue,batch.Id);
        Assert.Equal("Published",queue.History()[0].Rows[0].Status);
        Assert.Equal(1,fixture.Operations.Uploads);
        await queue.StopAsync(default);queue.Dispose();
    }
    [Fact] public async Task ShopeeSiblingsUseOneUploadEvenWhenTargetProductsDiffer()
    {
        using var fixture=new Fixture();
        fixture.Operations.ShopeeGroup=true;
        fixture.Operations.SeparateFamilies=true;
        fixture.Operations.UploadSucceeds=true;
        fixture.Operations.ReturnNewClip=true;
        fixture.Source.ExactMissingSku="SKU-A";
        var queue=fixture.Queue();await queue.StartAsync(default);
        var batch=await queue.StartAsync(new StartVideoRequest("123","SKU-A\nSKU-B"),default);
        await fixture.Wait(queue,batch.Id);
        var rows=queue.History()[0].Rows;
        Assert.Equal("Published",rows[0].Status);
        Assert.Equal("Shared",rows[1].Status);
        Assert.Equal(2,fixture.Source.Finds);
        Assert.Equal(1,fixture.Operations.Uploads);
        await queue.StopAsync(default);queue.Dispose();
    }
    [Fact] public async Task BrowserRejectedFileSelectionRetriesUpload()
    {
        using var fixture=new Fixture(retrySeconds:1);
        fixture.Operations.RejectFirstSelection=true;
        fixture.Operations.UploadSucceeds=true;
        fixture.Operations.ReturnNewClip=true;
        var queue=fixture.Queue();await queue.StartAsync(default);
        var batch=await queue.StartAsync(new StartVideoRequest("123","SKU-A"),default);
        await fixture.Wait(queue,batch.Id);
        Assert.Equal(2,fixture.Operations.Uploads);
        Assert.Equal("Published",queue.History()[0].Rows[0].Status);
        await queue.StopAsync(default);
    }
    [Fact] public async Task ThreeStoresRunIndependentlyAndReleaseOnlyTheirOwnSlots()
    {
        using var fixture=new Fixture();
        var entered=new System.Collections.Concurrent.ConcurrentDictionary<string,TaskCompletionSource>();
        var release=new System.Collections.Concurrent.ConcurrentDictionary<string,TaskCompletionSource>();
        foreach(var id in new[]{"123","124","125","126"})
        {
            entered[id]=new(TaskCreationOptions.RunContinuationsAsynchronously);
            release[id]=new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        using var queue=fixture.Queue(()=>new FakeOperations{BeforePrepare=async (store,ct)=>
        {
            entered[store.Id].TrySetResult();
            await release[store.Id].Task.WaitAsync(ct);
        }});
        await queue.StartAsync(default);
        try
        {
            await Assert.ThrowsAsync<AppException>(()=>queue.StartManyAsync([new("123","SKU-A"),new("124","")],default));
            Assert.Empty(queue.History());
            var started=await queue.StartManyAsync([new("123","SKU-A"),new("124","SKU-B"),new("125","SKU-C")],default);
            var first=started[0];
            Assert.Equal(new[]{"SKU-A","SKU-B","SKU-C"},started.Select(batch=>batch.Rows[0].Sku));
            await Task.WhenAll(entered["123"].Task,entered["124"].Task,entered["125"].Task).WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAsync<AppException>(()=>queue.StartAsync(new("124","SKU-B"),default));
            await Assert.ThrowsAsync<AppException>(()=>queue.StartAsync(new("126","SKU-A"),default));
            queue.Pause(first.Id);
            release["123"].TrySetResult();
            await fixture.Wait(queue,first.Id);
            Assert.Equal("Paused",queue.History().Single(b=>b.Id==first.Id).Status);
            Assert.True(fixture.Runner.VideoRunning);
            Assert.Equal(2,queue.History().Count(b=>b.Status=="Running"));
            await Assert.ThrowsAsync<AppException>(()=>queue.StartManyAsync([new("126","SKU-A"),new("123","SKU-C")],default));
            Assert.DoesNotContain(queue.History(),batch=>batch.Store.Id=="126");
            await queue.StartAsync(new("126","SKU-A"),default);
            await entered["126"].Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            foreach(var check in release.Values)check.TrySetResult();
            await queue.StopAsync(default);
        }
        Assert.False(fixture.Runner.VideoRunning);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExistingVideoSkipsEvenIfShopeeLookupFails(bool shopeeFails)
    {
        using var fixture=new Fixture();
        fixture.Operations.ExistingVideo=true;
        fixture.Operations.ShopeeFails=shopeeFails;
        using var queue=fixture.Queue();
        await queue.StartAsync(default);
        var batch=await queue.StartAsync(new("123","SKU-A"),default);
        await fixture.Wait(queue,batch.Id);
        Assert.Equal("Skipped",queue.History()[0].Rows[0].Status);
        Assert.Equal(0,fixture.Source.Finds);
        Assert.Equal(0,fixture.Operations.Uploads);
        await queue.StopAsync(default);
    }
    [Fact] public async Task ParallelStoresDownloadOncePerMatchedFileId()
    {
        using var fixture=new Fixture();
        fixture.Source.Match=(sku,shop)=>shop==null?null:Asset(id:shop==125?"other-file":"shared-file");
        var operations=new System.Collections.Concurrent.ConcurrentBag<FakeOperations>();
        using var queue=fixture.Queue(()=>
        {
            var instance=new FakeOperations{UploadSucceeds=true,ReturnNewClip=true};
            operations.Add(instance);
            return instance;
        });
        await queue.StartAsync(default);
        try
        {
            var batches=await queue.StartManyAsync([new("123","SKU-A"),new("124","SKU-A"),new("125","SKU-A")],default);
            await Task.WhenAll(batches.Select(batch=>fixture.Wait(queue,batch.Id)));
            Assert.Equal(2,fixture.Source.Downloads);
            Assert.Equal(3,operations.Sum(instance=>instance.Uploads));
            Assert.All(queue.History(),batch=>Assert.Equal("Published",batch.Rows[0].Status));
        }
        finally{await queue.StopAsync(default);}
    }
    [Fact] public async Task QuotaWaitPreservesCachedUploadsAndResumesUncachedRows()
    {
        using var fixture=new Fixture();
        fixture.Operations.UploadSucceeds=true;
        fixture.Operations.ReturnNewClip=true;
        using var queue=fixture.Queue();
        await queue.StartAsync(default);
        try
        {
            var warm=await queue.StartAsync(new("123","SKU-A"),default);
            await fixture.Wait(queue,warm.Id);
            fixture.Source.Match=(sku,_)=>Asset(id:sku=="SKU-A"?"file-one":"other-file");
            fixture.SetDownloadQuota(DateTimeOffset.UtcNow.AddSeconds(4));
            var next=await queue.StartManyAsync([new("124","SKU-A"),new("125","SKU-B")],default);
            await Task.WhenAll(next.Select(batch=>fixture.Wait(queue,batch.Id)));
            Assert.Equal(1,fixture.Source.Downloads);
            Assert.Equal("Published",queue.History().Single(b=>b.Id==next[0].Id).Rows[0].Status);
            Assert.Equal("WaitingQuota",queue.History().Single(b=>b.Id==next[1].Id).Status);
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(12));
            while(queue.History().Single(b=>b.Id==next[1].Id).Rows[0].Status!="Published")
                await Task.Delay(50,timeout.Token);
            Assert.Equal(2,fixture.Source.Downloads);
        }
        finally{await queue.StopAsync(default);}
    }
    [Fact] public async Task MissingMaterialIsSkippedAndCannotResume()
    {
        using var fixture=new Fixture();
        fixture.Source.ExactMissingSku="SKU-A";
        using var queue=fixture.Queue();
        await queue.StartAsync(default);
        try
        {
            var batch=await queue.StartAsync(new("123","SKU-A"),default);
            await fixture.Wait(queue,batch.Id);
            var row=queue.History().Single().Rows[0];
            Assert.Equal("Skipped",row.Status);
            Assert.False(row.CanResume);
            var searched=fixture.Source.Finds;
            Assert.Throws<AppException>(()=>queue.Resume(batch.Id));
            Assert.Equal(searched,fixture.Source.Finds);
        }
        finally{await queue.StopAsync(default);}
    }
    sealed class Fixture:IDisposable
    {
        readonly string directory=Path.Combine(Path.GetTempPath(),"video-test-"+Guid.NewGuid());
        readonly IConfiguration config;
        public JobRunner Runner {get;}
        public FakeOperations Operations {get;}=new();
        readonly FakeClient client=new();public FakeSource Source {get;}
        readonly JobStore store;
        public Fixture(int retrySeconds=0)
        {
            Directory.CreateDirectory(directory);var file=Path.Combine(directory,"SKU-A.mp4");File.WriteAllBytes(file,[1,2,3,4]);Source=new(file);
            config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{{"DataDirectory",directory},{"Video:RetrySeconds",retrySeconds.ToString()}}).Build();
            store=new JobStore(directory);Runner=new(store,new SimulationExecutor(0),new ZiniaoReadOnlyExecutor(client),new ZiniaoPriceCutExecutor(client),client,NullLogger<JobRunner>.Instance,config);
        }
        public VideoQueue Queue(Func<IVideoOperations>? createOperations=null)=>new(Source,createOperations??(()=>Operations),client,Runner,config,NullLogger<VideoQueue>.Instance);
        public void SetDownloadQuota(DateTimeOffset until)=>File.WriteAllText(Path.Combine(directory,"video-download-quota.json"),JsonSerializer.Serialize(until));
        public void SeedLegacyUnknown()=>File.WriteAllText(Path.Combine(directory,"video-batches.json"),JsonSerializer.Serialize(new[]{new{
            id=Guid.NewGuid(),store=new ZiniaoStore("123","测试店铺","MercadoLibre-巴西-本土"),createdAt=DateTimeOffset.UtcNow,status="Completed",
            rows=new[]{new{sku="SKU-OLD",status="NeedsReview",message="unknown",submitted=true,plan=new{itemId="MLB456",url="https://www.mercadolivre.com.br/video/creator/upload?item_id=MLB456",beforeIds=Array.Empty<string>()}}}
        }},new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        public Guid SeedVariantOnlyOwnerWithPreparedSibling()
        {
            var id=Guid.NewGuid();var shop=new ZiniaoStore("123","测试店铺","MercadoLibre-巴西-本土");
            var plan=new VideoPlan("MLB456","https://www.mercadolivre.com.br/video/creator/upload?item_id=MLB456",[],"family-one",false);
            var batches=new[]{new VideoBatch(id,shop,DateTimeOffset.UtcNow,"Completed",[new VideoRow("SKU-OLD","NeedsReview",Plan:plan,Submitted:true)]),new VideoBatch(Guid.NewGuid(),shop,DateTimeOffset.UtcNow,"Completed",[new VideoRow("SKU-B","Failed",Plan:plan with{AllVariants=true})])};
            File.WriteAllText(Path.Combine(directory,"video-batches.json"),JsonSerializer.Serialize(batches,new JsonSerializerOptions(JsonSerializerDefaults.Web)));return id;
        }
        public async Task Wait(VideoQueue queue,Guid id){for(var i=0;i<150;i++){if(queue.History().Single(b=>b.Id==id).Status is not ("Running" or "Pausing"))return;await Task.Delay(20);}Assert.Fail("视频任务未结束");}
        public void Dispose(){Runner.Dispose();Directory.Delete(directory,true);}
    }
    sealed class FakeSource(string file):IVideoSource
    {
        public int Finds,Downloads;public string? MissingSku,ExactMissingSku;
        public Func<string,int?,VideoAsset?>? Match;
        public Task<VideoAsset> FindAsync(string sku,CancellationToken ct,int? shopNumber=null){Interlocked.Increment(ref Finds);if(Match!=null)return Task.FromResult(Match(sku,shopNumber)??throw new AppException("指定微盘目录中未找到同名 SKU 视频。",409));if(sku==ExactMissingSku)return Task.FromException<VideoAsset>(new AppException("指定微盘目录中未找到同名 SKU 视频。",409));return sku==MissingSku?Task.FromException<VideoAsset>(new AppException("没有视频",409)):Task.FromResult(Asset());}
        public Task<string> DownloadAsync(VideoAsset asset,CancellationToken ct){Interlocked.Increment(ref Downloads);return Task.FromResult(file);}
    }
    sealed class FakeOperations:IVideoOperations
    {
        public int Uploads,Checks,ShopeeCalls;public bool ReturnNewClip,UploadSucceeds,SeparateFamilies,ExistingSharedClip,ShopeeGroup,ExistingVideo,ShopeeFails;
        public Task<string[]> FindShopeeSkusAsync(string sku,CancellationToken ct){ShopeeCalls++;return ShopeeFails?Task.FromException<string[]>(new AppException("UpSeller：Error.Error_failed",409)):Task.FromResult(ShopeeGroup?new[]{"SKU-A","SKU-B"}:Array.Empty<string>());}
        public Func<ZiniaoStore,CancellationToken,Task>? BeforePrepare;
        public bool SplitLinks;
        public Task<VideoPlan> PrepareLinkAsync(ZiniaoStore store,string sku,string link,CancellationToken ct)=>
            Task.FromResult(new VideoPlan("MLB"+link,"https://www.mercadolivre.com.br/video/creator/upload?item_id=MLB"+link,link=="222"?["existing"]:[],"family:"+link,true));
        public async Task<VideoPlan> PrepareAsync(ZiniaoStore store,string sku,CancellationToken ct){if(SplitLinks)throw new MultipleVideoLinks(["111","222","333"]);if(BeforePrepare!=null)await BeforePrepare(store,ct);var id=sku=="SKU-B"?"MLB456":"MLB123";return new VideoPlan(id,"https://www.mercadolivre.com.br/video/creator/upload?item_id="+id,ExistingVideo?["existing-clip"]:[],ShopeeGroup?"product:"+sku:SeparateFamilies?"family:"+sku:"family:one",true,ExistingSharedClips:ExistingSharedClip?[new("existing-clip","EM REVISÃO")]:null);}
        public bool RejectFirstSelection;
        public async Task<VideoClip[]> UploadAsync(VideoPlan plan,string file,Func<Task> checkpoint,CancellationToken ct){await checkpoint();Uploads++;if(RejectFirstSelection&&Uploads==1)throw new AppException("浏览器确认未选中文件。",422);if(!UploadSucceeds)throw new IOException("unknown save");return [new("new-clip","PUBLICADO")];}
        public Task<VideoClip[]> CheckAsync(ZiniaoStore store,VideoPlan plan,CancellationToken ct){Checks++;return Task.FromResult(ReturnNewClip?new[]{new VideoClip("new-clip","PUBLICADO")}:Array.Empty<VideoClip>());}
        public ValueTask DisposeAsync()=>ValueTask.CompletedTask;
    }
    sealed class FakeClient:IZiniaoPriceCutClient
    {
        public Task<ZiniaoStore[]> StoresAsync(CancellationToken ct)=>Task.FromResult(new[]{"123","124","125","126"}.Select(id=>new ZiniaoStore(id,"测试店铺 "+id,"MercadoLibre-巴西-本土")).ToArray());
        public Task<ZiniaoProduct[]> ReadAsync(ZiniaoStore store,PriceInput input,CancellationToken ct)=>throw new NotSupportedException();
        public Task PrepareAsync(PriceCutPlan plan,CancellationToken ct)=>throw new NotSupportedException();
        public Task SubmitAsync(PriceCutPlan plan,CancellationToken ct)=>throw new NotSupportedException();
        public Task<ZiniaoProduct> VerifyAsync(PriceCutPlan plan,CancellationToken ct)=>throw new NotSupportedException();
    }
}
