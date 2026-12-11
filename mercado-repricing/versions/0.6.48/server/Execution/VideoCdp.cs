using System.Text.Json;
using Repricing.Video;
namespace Repricing.Execution;

public sealed partial class ReadOnlyCdp
{
    public sealed partial class Session
    {
        public async Task<VideoPlan> PrepareVideoAsync(ZiniaoStore store,string sku,CancellationToken ct)
        {
            var input=new PriceInput(store.Id,"MLB","BRL",sku,null,null,null,0,null,false,false,null);
            var products=await ReadManagerAsync(input,ct);
            if(products.Length!=1||products[0].Sku!=sku)throw new AppException("SKU 未匹配唯一商品链接，请核对店铺与商品。",409);
            var id="MLB"+products[0].ItemId.Replace("MLB","",StringComparison.OrdinalIgnoreCase);
            var link=await Evaluate("""
                (()=>{const row=document.getElementById(__ID__);if(!row||!row.matches('.sll-list-grid-row--item'))return null;
                const owned=e=>e.closest('.sll-list-grid-row--item')===row&&!e.closest('.sll-list-grid-row-lite');
                const sku=[...row.querySelectorAll('.sc-copyable-element__text')].filter(owned).map(e=>e.innerText.trim()).find(t=>/^SKU\s+/.test(t))?.replace(/^SKU\s+/,'');
                if(sku!==__SKU__)return null;
                const links=[...new Set([...row.querySelectorAll('a[href]')].filter(owned).map(e=>e.href).filter(h=>{const u=new URL(h);return ['www.mercadolivre.com.br','vendedores.mercadolivre.com.br'].includes(u.hostname)&&u.pathname==='/video/creator/upload'&&u.searchParams.get('item_id')===__ID__}))];
                return links.length===1?links[0]:null;})()
                """.Replace("__ID__",JsonSerializer.Serialize(id)).Replace("__SKU__",JsonSerializer.Serialize(sku)),ct);
            if(link.ValueKind!=JsonValueKind.String)throw new AppException("未找到精确绑定该 SKU 的视频上传入口，未继续操作。",409);
            var url=link.GetString()!;
            var snapshot=await OpenVideoAsync(url,id,ct);
            var independent=await OpenVideoAsync(url,id,ct);
            if(!snapshot.Select(c=>c.Id).Order().SequenceEqual(independent.Select(c=>c.Id).Order()))throw new AppException("视频列表尚未稳定，未开始上传。",409);
            return new(id,url,snapshot.Select(c=>c.Id).ToArray());
        }
        async Task<VideoClip[]> OpenVideoAsync(string url,string itemId,CancellationToken ct)
        {
            if(!VideoPlan.ValidUrl(url,itemId))throw new AppException("视频上传链接与商品身份不一致。",409);
            await PageCommand("Page.navigate",new{url},ct);
            string? previous=null;var stable=0;
            for(var i=0;i<90;i++)
            {
                await Task.Delay(500,ct);
                var state=await VideoStateAsync(itemId,ct);
                var signature=JsonSerializer.Serialize(state.Clips.OrderBy(c=>c.Id));
                stable=state.Ready&&signature==previous?stable+1:0;previous=state.Ready?signature:null;
                if(stable>=6)return state.Clips;
            }
            throw new AppException("视频上传页面未就绪，请检查登录或店铺权限。",409);
        }
        async Task<(bool Ready,VideoClip[] Clips)> VideoStateAsync(string itemId,CancellationToken ct)
        {
            var result=await Evaluate("""
                (()=>{const u=new URL(location.href);const root=document.querySelector('.upload-creator-view');const ready=document.readyState==='complete'&&['www.mercadolivre.com.br','vendedores.mercadolivre.com.br'].includes(u.hostname)&&u.pathname==='/video/creator/upload'&&u.searchParams.get('item_id')===ITEM&&!!root?.querySelector('input[type=file]')&&!root.querySelector('[aria-busy="true"],.andes-spinner,.andes-progress-indicator');
                return {ready,clips:ready?[...document.querySelectorAll('.clip-preview[data-id]')].map(e=>({id:e.getAttribute('data-id'),state:e.querySelector('.andes-badge__content')?.textContent.trim()||''})):[]};})()
                """.Replace("ITEM",JsonSerializer.Serialize(itemId)),ct);
            return (result.GetProperty("ready").GetBoolean(),JsonSerializer.Deserialize<VideoClip[]>(result.GetProperty("clips"),Json)!);
        }
        public async Task<VideoClip[]> CheckVideoAsync(VideoPlan plan,CancellationToken ct)=>await OpenVideoAsync(plan.Url,plan.ItemId,ct);
        public async Task<VideoClip[]> UploadVideoAsync(VideoPlan plan,string file,Func<Task> beforeSubmission,CancellationToken ct)
        {
            var before=await OpenVideoAsync(plan.Url,plan.ItemId,ct);
            if(!before.Select(c=>c.Id).Order().SequenceEqual(plan.BeforeIds.Order()))throw new AppException("商品视频列表已变化，请先回查。",409);
            // The platform defaults to all variants; never widen a pasted SKU to its sibling variants.
            var ready=await Evaluate("""
                (async()=>{const box=document.querySelector('#CHECKBOX_SHOW_VIDEO_IN_ALL_VARIANTS');if(!box)return false;const key=Object.keys(box).find(k=>k.startsWith('__reactProps$'));if(!key||typeof box[key]?.onChange!=='function')return false;if(box.checked){box.click();await new Promise(r=>setTimeout(r,300));}if(box.checked||box[key]?.checked!==false)return false;return document.querySelectorAll('.upload-creator-view input[type=file]').length===1;})()
                """,ct);
            if(!ready.GetBoolean())throw new AppException("无法关闭全部变体上传范围，未提交。",409);
            var doc=await PageCommand("DOM.getDocument",new{},ct);
            var node=await PageCommand("DOM.querySelector",new{nodeId=doc.GetProperty("root").GetProperty("nodeId").GetInt32(),selector=".upload-creator-view input[type=file]"},ct);
            var nodeId=node.GetProperty("nodeId").GetInt32();if(nodeId==0)throw new AppException("上传控件已变化。",409);
            await beforeSubmission(); // File selection can immediately create a remote upload.
            await PageCommand("DOM.setFileInputFiles",new{nodeId,files=new[]{file}},ct);
            var clicked=false;
            for(var i=0;i<180;i++)
            {
                await Task.Delay(1000,ct);
                var state=await VideoStateAsync(plan.ItemId,ct);
                var added=state.Clips.Where(c=>!plan.BeforeIds.Contains(c.Id,StringComparer.Ordinal)).ToArray();
                if(added.Length>0)return added;
                if(!clicked)
                {
                    clicked=(await Evaluate("""
                        (()=>{const scope=document.querySelector('#CHECKBOX_SHOW_VIDEO_IN_ALL_VARIANTS');if(!scope||scope.checked)throw Error('视频范围变更');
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
