using System.Text.Json;
using Repricing.Video;
namespace Repricing.Execution;

public sealed partial class ReadOnlyCdp
{
    public sealed partial class Session
    {
        internal static bool SoldOut(ZiniaoProduct p)=>System.Text.RegularExpressions.Regex.IsMatch(p.ListingStatus??"",
            "售罄|已卖完|库存耗尽|sem estoque|estoque esgotado|esgotad[oa]|acabou o estoque",System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        internal static ZiniaoProduct VideoProduct(ZiniaoProduct[] rows,string sku)
        {
            var exact=rows.Where(p=>p.Sku==sku).ToArray();
            if(exact.Length==0)throw new AppException($"商品管理未返回 {sku} 的精确匹配，未选择视频。",409);
            if(exact.All(ZiniaoReadOnlyExecutor.Paused))throw new VideoPausedException(sku);
            var eligible=exact.Where(p=>!ZiniaoReadOnlyExecutor.Paused(p)&&!ZiniaoReadOnlyExecutor.UnderReview(p)).ToArray();
            if(eligible.Any(p=>!SoldOut(p)))eligible=eligible.Where(p=>!SoldOut(p)).ToArray();
            if(eligible.Length==0)throw new AppException($"匹配 {exact.Length} 条，均暂停或审核受限，未上传。",409);
            if(eligible.Length>1)throw new AppException($"排除暂停和审核受限后仍匹配 {eligible.Length} 条，未上传。商品 ID "+string.Join("、",eligible.Take(5).Select(p=>p.ItemId)),409);
            return eligible[0];
        }
        internal async Task<VideoPlan> PrepareVideoAsync(ZiniaoStore store,string sku,CancellationToken ct,string? link=null)
        {
            var input=new PriceInput(store.Id,"MLB","BRL",sku,null,null,null,0,null,false,false,null);
            var products=await ReadManagerAsync(input,ct,pageBudget:TimeSpan.FromMinutes(4),videoSearch:true);
            if(link!=null)products=products.Where(p=>p.ItemId==link).ToArray();
            else
            {
                var ids=products.Where(p=>p.Sku==sku&&!ZiniaoReadOnlyExecutor.Paused(p)&&!ZiniaoReadOnlyExecutor.UnderReview(p))
                    .Select(p=>p.ItemId).Distinct().ToArray();
                if(ids.Length>1)throw new MultipleVideoLinks(ids);
            }
            products=[VideoProduct(products,sku)];
            var legacy=products[0].SharedSkus?.Contains(sku,StringComparer.Ordinal)==true;
            if(legacy)await ReadManagerAsync(input,ct,reuseDocument:true,pageBudget:TimeSpan.FromMinutes(4));
            var id="MLB"+products[0].ItemId.Replace("MLB","",StringComparison.OrdinalIgnoreCase);
            var entryScript="""
                (()=>{const row=document.getElementById(__ID__);if(!row||!row.matches('.sll-list-grid-row--item'))return null;
                const owned=e=>e.closest('.sll-list-grid-row--item')===row&&!e.closest('.sll-list-grid-row-lite');
                const entries=__MENU__?[...document.querySelectorAll('li.sll-list-row-secondary-action a[href]')].filter(e=>e.getClientRects().length>0):[...row.querySelectorAll('a[href]')].filter(owned);
                const links=[...new Set(entries.map(e=>e.href).filter(h=>{const u=new URL(h);return u.protocol==='https:'&&['www.mercadolivre.com.br','vendedores.mercadolivre.com.br'].includes(u.hostname)&&u.pathname==='/video/creator/upload'&&u.searchParams.get('item_id')===__ID__}))];
                if(!links.length)return null;
                const products=new Set(links.map(h=>new URL(h).searchParams.get('user_product_id')).filter(Boolean));
                if(products.size>1||[...products].some(p=>!/^MLBU\d+$/.test(p)))return null;
                const families=new Set();
                const add=value=>{if(/^\d{10,30}$/.test(value||''))families.add(value);};
                for(const link of links)add(new URL(link).searchParams.get('family_id'));
                for(let element=row;element&&element.tagName!=='MAIN';element=element.parentElement){
                  add(element.getAttribute('data-family-id'));
                  if(element.id!==__ID__&&/^(?:MLB|UP)?\d{14,30}$/.test(element.id))add(element.id.replace(/^(?:MLB|UP)/,''));
                }
                const groupId=families.size===1?'family:'+Array.from(families)[0]:families.size===0&&__LEGACY__?'item:'+__ID__:families.size===0&&products.size===1?'product:'+Array.from(products)[0]:null;
                return {url:links[0],groupId};})()
                """.Replace("__ID__",JsonSerializer.Serialize(id)).Replace("__LEGACY__",legacy?"true":"false");
            var selection=await Evaluate(entryScript.Replace("__MENU__","false"),ct);
            if(selection.ValueKind!=JsonValueKind.Object)
            {
                var openMenu="""
                    (()=>{const row=document.getElementById(__ID__);
                    if(!row?.matches('.sll-list-grid-row--item'))return false;
                    const buttons=[...row.querySelectorAll('button.sll-list-row-secondary-actions-trigger')].filter(b=>b.closest('.sll-list-grid-row--item')===row&&!b.closest('.sll-list-grid-row-lite')&&!b.disabled);
                    if(buttons.length!==1)return false;
                    if(buttons[0].getAttribute('aria-expanded')!=='true'){
                        buttons[0].scrollIntoView({block:'center'});
                        buttons[0].click();
                    }
                    return true;})()
                    """.Replace("__ID__",JsonSerializer.Serialize(id));
                var scanMenu=entryScript.Replace("__MENU__","true");
                var deadline=DateTimeOffset.UtcNow.AddSeconds(40);
                var nextOpen=DateTimeOffset.MinValue;
                while(DateTimeOffset.UtcNow<deadline)
                {
                    selection=await Evaluate(scanMenu,ct);
                    if(selection.ValueKind==JsonValueKind.Object)break;
                    if(DateTimeOffset.UtcNow>=nextOpen)
                    {
                        await Evaluate(openMenu,ct);
                        nextOpen=DateTimeOffset.UtcNow.AddSeconds(3);
                    }
                    await Task.Delay(500,ct);
                }
            }
            if(selection.ValueKind!=JsonValueKind.Object)throw new AppException($"已匹配商品 {id}，未找到与其绑定的视频上传入口。",409);
            var storeGroup=selection.GetProperty("groupId").GetString();
            var url=selection.GetProperty("url").GetString()!;
            var snapshot=await OpenVideoAsync(url,id,ct);
            var independent=await OpenVideoAsync(url,id,ct);
            if(!snapshot.Select(c=>c.Id).Order().SequenceEqual(independent.Select(c=>c.Id).Order()))throw new AppException("视频列表尚未稳定，未开始上传。",409);

            return new(id,url,snapshot.Select(c=>c.Id).ToArray(),storeGroup,true,
                legacy?products[0].SharedSkus:null,StoreGroup:storeGroup,ExistingClips:independent,SoldOut:SoldOut(products[0]));
        }
        async Task<VideoClip[]> OpenVideoAsync(string url,string itemId,CancellationToken ct)
        {
            if(!VideoPlan.ValidUrl(url,itemId))throw new AppException("视频上传链接与商品身份不一致。",409);
            await PageCommand("Page.navigate",new{url},ct);
            string? previous=null;var stable=0;
            var deadline=DateTimeOffset.UtcNow.AddMinutes(4);
            while(DateTimeOffset.UtcNow<deadline)
            {
                await Task.Delay(500,ct);
                var state=await VideoStateAsync(itemId,ct);
                var signature=JsonSerializer.Serialize(state.Clips.OrderBy(c=>c.Id));
                stable=state.Ready&&!state.Failed&&signature==previous?stable+1:0;previous=state.Ready?signature:null;
                if(stable>=6)return state.Clips;
            }
            throw new AppException("视频上传页面未就绪，请检查登录或店铺权限。",409);
        }
        async Task<(bool Ready,bool Busy,bool Failed,VideoClip[] Clips)> VideoStateAsync(string itemId,CancellationToken ct)
        {
            var result=await Evaluate("""
                (()=>{const u=new URL(location.href);const root=document.querySelector('.upload-creator-view');const bound=document.readyState==='complete'&&['www.mercadolivre.com.br','vendedores.mercadolivre.com.br'].includes(u.hostname)&&u.pathname==='/video/creator/upload'&&u.searchParams.get('item_id')===ITEM&&!!root;
                const busy=bound&&[...root.querySelectorAll('[aria-busy="true"],.andes-spinner,.andes-progress-indicator,[role="progressbar"],.clip-preview[data-id^="optimistic-"]')].some(e=>e.getClientRects().length&&getComputedStyle(e).visibility!=='hidden');
                const ready=bound&&!busy&&!!root.querySelector('input[type=file]');
                const failed=bound&&!!root.querySelector('.upload-error-card.andes-message--negative')?.getClientRects().length;
                return {ready,busy,failed,clips:ready?[...root.querySelectorAll('.clip-preview[data-id]')].map(e=>({id:e.getAttribute('data-id'),state:e.querySelector('.andes-badge__content')?.textContent.trim()||''})):[]};})()
                """.Replace("ITEM",JsonSerializer.Serialize(itemId)),ct);
            var clips=JsonSerializer.Deserialize<VideoClip[]>(result.GetProperty("clips"),Json)!;
            // The upload page renders a provisional card before the platform creates the clip.
            var confirmed=clips.Where(c=>!c.Id.StartsWith("optimistic-",StringComparison.OrdinalIgnoreCase)).ToArray();
            return (result.GetProperty("ready").GetBoolean()&&confirmed.Length==clips.Length,result.GetProperty("busy").GetBoolean()||confirmed.Length!=clips.Length,result.GetProperty("failed").GetBoolean(),confirmed);
        }
        public async Task<VideoClip[]> CheckVideoAsync(VideoPlan plan,CancellationToken ct)=>await OpenVideoAsync(plan.Url,plan.ItemId,ct);
        public async Task<VideoClip[]> UploadVideoAsync(VideoPlan plan,string file,Func<Task> beforeSubmission,CancellationToken ct)
        {
            if(!plan.AllVariants)throw new AppException("旧任务范围仅允许回查，不能扩大后重新提交。",409);
            var before=await OpenVideoAsync(plan.Url,plan.ItemId,ct);
            if(!before.Select(c=>c.Id).Order().SequenceEqual(plan.BeforeIds.Order()))throw new AppException("商品视频列表已变化，请先回查。",409);
            // The user requests one video for the verified family, shared by all its variants.
            var scopeDeadline=DateTimeOffset.UtcNow.AddMinutes(3);
            while(true)
            {
                var ready=await Evaluate("""
                    (async()=>{let box=document.querySelector('#CHECKBOX_SHOW_VIDEO_IN_ALL_VARIANTS');if(!box||box.type!=='checkbox'||box.disabled)return false;if(!box.checked){box.click();await new Promise(r=>setTimeout(r,500));}box=document.querySelector('#CHECKBOX_SHOW_VIDEO_IN_ALL_VARIANTS');return !!box&&box.type==='checkbox'&&!box.disabled&&box.checked&&document.querySelectorAll('.upload-creator-view input[type=file]').length===1;})()
                    """,ct);
                if(ready.GetBoolean())break;
                if(DateTimeOffset.UtcNow>=scopeDeadline)throw new AppException("等待所有变种的视频上传控件超时，未提交。",409);
                await Task.Delay(1000,ct);
            }
            if(UsesBridge)
            {
                var command=ZiniaoBridge.VideoSelection(plan.Url,plan.ItemId,file);
                await beforeSubmission();
                await PageCommand("Video.selectFile",command,ct);
            }
            else
            {
            var doc=await PageCommand("DOM.getDocument",new{},ct);
            var node=await PageCommand("DOM.querySelector",new{nodeId=doc.GetProperty("root").GetProperty("nodeId").GetInt32(),selector=".upload-creator-view input[type=file]"},ct);
            var nodeId=node.GetProperty("nodeId").GetInt32();if(nodeId==0)throw new AppException("上传控件已变化。",409);
            if(!Path.IsPathFullyQualified(file)||!File.Exists(file)||new FileInfo(file).Length==0)
                throw new AppException("上传前未找到可读取的本地视频。",409);
            await beforeSubmission(); // File selection can immediately create a remote upload.
            await PageCommand("DOM.setFileInputFiles",new{nodeId,files=new[]{file}},ct);
            }
            var clicked=false;
            var deadline=DateTimeOffset.UtcNow.AddMinutes(20);
            while(DateTimeOffset.UtcNow<deadline)
            {
                await Task.Delay(1000,ct);
                var state=await VideoStateAsync(plan.ItemId,ct);
                if(state.Busy)
                {
                    // Keep the original tab untouched while Mercado Livre creates the clip.
                    var grace=DateTimeOffset.UtcNow.AddMinutes(2);
                    if(grace>deadline)deadline=grace;
                    continue;
                }
                if(state.Failed&&state.Clips.Length==0)throw new AppException(VideoQueue.UploadFailed,502);
                if(!state.Ready)continue;
                var added=state.Clips.Where(c=>!plan.BeforeIds.Contains(c.Id,StringComparer.Ordinal)).ToArray();
                if(added.Length>0){if(added.All(c=>c.HasDecision||plan.SoldOut&&!string.IsNullOrWhiteSpace(c.Id)))return added;continue;}
                if(!clicked)
                {
                    clicked=(await Evaluate("""
                        (()=>{const scope=document.querySelector('#CHECKBOX_SHOW_VIDEO_IN_ALL_VARIANTS');if(!scope||scope.type!=='checkbox'||scope.disabled||!scope.checked)throw Error('视频范围变更');
                        const main=document.querySelector('.upload-creator-view');if(!main)return false;
                        const buttons=[...main.querySelectorAll('button')].filter(b=>!b.disabled&&/^(Publicar|Publicar vídeo|Enviar vídeo|发布|发布视频|上传视频)$/.test(b.textContent.trim()));
                        if(buttons.length!==1)return false;buttons[0].click();return true;})()
                        """,ct)).GetBoolean();
                }
            }
            throw new AppException("上传结果尚未确认，仅允许回查，不会重复提交。",409);
        }
    }
}
