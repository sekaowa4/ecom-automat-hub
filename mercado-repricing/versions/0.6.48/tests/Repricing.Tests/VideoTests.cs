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
    static VideoAsset Asset(string name="SKU-A.mp4",string? folder=null,string id="file-one")=>new(id,name,"公司/"+(folder??VideoSource.Folder)+"/"+name,4);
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
    [Fact] public async Task VideoGateBlocksMoveSubsidiesAndOtherVideoStarts()
    {
        using var fixture=new Fixture();var runner=fixture.Runner;
        Assert.True(runner.TryBeginVideo());Assert.False(runner.TryBeginMove());Assert.False(runner.TryBeginSubsidies());Assert.False(runner.TryBeginVideo());
        runner.EndVideo();Assert.True(runner.TryBeginMove());Assert.False(runner.TryBeginVideo());runner.EndMove();
        Assert.True(runner.TryBeginSubsidies());Assert.False(runner.TryBeginVideo());runner.EndSubsidies();Assert.True(runner.TryBeginVideo());runner.EndVideo();
        await Task.CompletedTask;
    }
    sealed class Fixture:IDisposable
    {
        readonly string directory=Path.Combine(Path.GetTempPath(),"video-test-"+Guid.NewGuid());
        readonly IConfiguration config;
        public JobRunner Runner {get;}
        public FakeOperations Operations {get;}=new();
        readonly FakeClient client=new();readonly FakeSource source;
        readonly JobStore store;
        public Fixture()
        {
            Directory.CreateDirectory(directory);var file=Path.Combine(directory,"SKU-A.mp4");File.WriteAllBytes(file,[1,2,3,4]);source=new(file);
            config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{{"DataDirectory",directory}}).Build();
            store=new JobStore(directory);Runner=new(store,new SimulationExecutor(0),new ZiniaoReadOnlyExecutor(client),new ZiniaoPriceCutExecutor(client),client,NullLogger<JobRunner>.Instance,config);
        }
        public VideoQueue Queue()=>new(source,Operations,client,Runner,config,NullLogger<VideoQueue>.Instance);
        public async Task Wait(VideoQueue queue,Guid id){for(var i=0;i<150;i++){if(queue.History().Single(b=>b.Id==id).Status!="Running")return;await Task.Delay(20);}Assert.Fail("视频任务未结束");}
        public void Dispose(){Runner.Dispose();Directory.Delete(directory,true);}
    }
    sealed class FakeSource(string file):IVideoSource
    {
        public Task<VideoAsset> FindAsync(string sku,CancellationToken ct)=>Task.FromResult(Asset());
        public Task<string> DownloadAsync(VideoAsset asset,CancellationToken ct)=>Task.FromResult(file);
    }
    sealed class FakeOperations:IVideoOperations
    {
        public int Uploads,Checks;public bool ReturnNewClip;
        public Task<VideoPlan> PrepareAsync(ZiniaoStore store,string sku,CancellationToken ct)=>Task.FromResult(new VideoPlan("MLB123","https://www.mercadolivre.com.br/video/creator/upload?item_id=MLB123",[]));
        public async Task<VideoClip[]> UploadAsync(VideoPlan plan,string file,Func<Task> checkpoint,CancellationToken ct){await checkpoint();Uploads++;throw new IOException("unknown save");}
        public Task<VideoClip[]> CheckAsync(ZiniaoStore store,VideoPlan plan,CancellationToken ct){Checks++;return Task.FromResult(ReturnNewClip?new[]{new VideoClip("new-clip","PUBLICADO")}:Array.Empty<VideoClip>());}
        public ValueTask DisposeAsync()=>ValueTask.CompletedTask;
    }
    sealed class FakeClient:IZiniaoPriceCutClient
    {
        public Task<ZiniaoStore[]> StoresAsync(CancellationToken ct)=>Task.FromResult(new[]{new ZiniaoStore("123","测试店铺","MercadoLibre-巴西-本土")});
        public Task<ZiniaoProduct[]> ReadAsync(ZiniaoStore store,PriceInput input,CancellationToken ct)=>throw new NotSupportedException();
        public Task PrepareAsync(PriceCutPlan plan,CancellationToken ct)=>throw new NotSupportedException();
        public Task SubmitAsync(PriceCutPlan plan,CancellationToken ct)=>throw new NotSupportedException();
        public Task<ZiniaoProduct> VerifyAsync(PriceCutPlan plan,CancellationToken ct)=>throw new NotSupportedException();
    }
}
