using System.Globalization;
using System.Text.Json;

namespace Gopage.Core;

/// <summary>One visual element of a page and its PNG screenshot.</summary>
public sealed record CapturedElement(int Index,string Tag,string Label,string Source,double X,double Y,double Width,double Height,byte[] Png);

/// <summary>A full-page screenshot. Pages taller or wider than one image can hold are cut; <see cref="Truncated"/> tells.</summary>
public sealed record FullPageShot(byte[] Png,double PageWidth,double PageHeight,double CapturedWidth,double CapturedHeight)
{
    public bool Truncated=>CapturedHeight<PageHeight-1||CapturedWidth<PageWidth-1;
}

/// <summary>
/// Screenshots of a whole page or of single elements (images, tables, charts, videos...). Uses only
/// Runtime.evaluate and Page.captureScreenshot with a clip, so it works over the Gopage Bridge extension as well as
/// over a direct CDP connection.
/// </summary>
public static class PageCapture
{
    /// <summary>Elements <see cref="ElementsAsync"/> captures when no selector is given.</summary>
    public const string VisualSelector="img, picture, svg, canvas, video, table, figure, iframe, [role=img], [role=table], [role=figure]";

    // Largest edge of one capture, in CSS pixels; Chromium refuses or truncates bigger bitmaps.
    private const double MaxEdge=16000;

    /// <summary>Screenshot of the visible part of the page.</summary>
    public static async Task<byte[]> ViewportAsync(CdpClient cdp,CancellationToken ct=default)
    {
        var r=await cdp.SendAsync("Page.captureScreenshot","{\"format\":\"png\"}",ct);
        return Convert.FromBase64String(r.GetProperty("data").GetString()!);
    }

    /// <summary>Screenshot of the whole scrollable page.</summary>
    public static async Task<byte[]> FullPageAsync(CdpClient cdp,CancellationToken ct=default)=>(await FullPageShotAsync(cdp,ct)).Png;

    /// <summary>Screenshot of the whole scrollable page, with the page size and the part that fit in the image.</summary>
    public static async Task<FullPageShot> FullPageShotAsync(CdpClient cdp,CancellationToken ct=default)
    {
        var state=await SavePageStateAsync(cdp,ct);
        try
        {
            await EagerLoadImagesAsync(cdp,ct);
            var size=await EvaluateJsonAsync(cdp,"JSON.stringify({w:Math.max(document.documentElement.scrollWidth,document.body?.scrollWidth??0),h:Math.max(document.documentElement.scrollHeight,document.body?.scrollHeight??0),r:devicePixelRatio||1})",ct);
            double w=size.GetProperty("w").GetDouble(),h=size.GetProperty("h").GetDouble(),limit=MaxEdge/Math.Max(1,size.GetProperty("r").GetDouble());
            var png=await CaptureClipAsync(cdp,0,0,w,h,ct);
            return new FullPageShot(png,w,h,Math.Min(w,limit),Math.Min(h,limit));
        }
        finally{await RestorePageStateAsync(cdp,state);}
    }

    /// <summary>Screenshot of the first element that matches <paramref name="selector"/>.</summary>
    public static async Task<CapturedElement> ElementAsync(CdpClient cdp,string selector,CancellationToken ct=default)
    {
        var found=await ElementsAsync(cdp,selector,max:1,minSize:1,ct:ct);
        return found.Count>0?found[0]:throw new InvalidOperationException($"No visible element matches '{selector}'.");
    }

    /// <summary>
    /// Finds the visible elements matching <paramref name="selector"/> (by default images, tables, charts, videos and
    /// figures), skips ones nested in another match and ones smaller than <paramref name="minSize"/> CSS pixels, and
    /// screenshots each, scrolling it into view first so lazy content renders.
    /// </summary>
    public static async Task<IReadOnlyList<CapturedElement>> ElementsAsync(CdpClient cdp,string? selector=null,int max=10,int minSize=40,CancellationToken ct=default)
    {
        selector=string.IsNullOrWhiteSpace(selector)?VisualSelector:selector;
        max=Math.Clamp(max,1,50);
        var state=await SavePageStateAsync(cdp,ct);
        try
        {
        await EagerLoadImagesAsync(cdp,ct);
        var script=$$"""
            (() => {
              let all;
              try { all = [...document.querySelectorAll({{Quote(selector)}})]; } catch (e) { throw new Error('Invalid selector: ' + e.message); }
              const min = {{minSize.ToString(CultureInfo.InvariantCulture)}};
              const shown = all.filter(e => {
                const r = e.getBoundingClientRect(), s = getComputedStyle(e);
                return r.width >= min && r.height >= min && s.display !== 'none' && s.visibility !== 'hidden' && Number(s.opacity) !== 0;
              });
              const outer = shown.filter(e => !shown.some(o => o !== e && o.contains(e))).slice(0, {{max.ToString(CultureInfo.InvariantCulture)}});
              window.__gopageCapture = outer;
              const text = (v) => (v ?? '').replace(/\s+/g, ' ').trim().slice(0, 160);
              return JSON.stringify(outer.map((e) => ({
                tag: e.tagName.toLowerCase(),
                label: text(e.getAttribute('alt') || e.getAttribute('aria-label') || e.querySelector?.(':scope > caption, :scope > figcaption')?.textContent || e.getAttribute('title')),
                src: (() => { const s = e.currentSrc || e.getAttribute('src') || ''; return s.startsWith('data:') ? s.slice(0, s.search(/[;,]/)) + ' (inline)' : s.slice(0, 500); })()
              })));
            })()
            """;
        using var listDoc=JsonDocument.Parse(await cdp.EvaluateAsync(script,ct)??"[]");
        var items=listDoc.RootElement.EnumerateArray().Select(e=>(Tag:e.GetProperty("tag").GetString()!,Label:e.GetProperty("label").GetString()!,Src:e.GetProperty("src").GetString()!)).ToList();
        var result=new List<CapturedElement>();
        for(var i=0;i<items.Count;i++)
        {
            var box=await EvaluateJsonAsync(cdp,$$"""
                (async () => {
                  const e = window.__gopageCapture?.[{{i.ToString(CultureInfo.InvariantCulture)}}];
                  if (!e || !e.isConnected) return 'null';
                  e.scrollIntoView({ block: 'center', inline: 'center' });
                  if (e.tagName === 'IMG' && !e.complete)
                    await new Promise((r) => { e.addEventListener('load', r, { once: true }); e.addEventListener('error', r, { once: true }); setTimeout(r, 3000); });
                  // A hidden or covered window never runs animation frames, so do not wait on them forever.
                  await new Promise((r) => { requestAnimationFrame(() => requestAnimationFrame(r)); setTimeout(r, 150); });
                  const b = e.getBoundingClientRect();
                  return JSON.stringify({ x: b.left + scrollX, y: b.top + scrollY, w: b.width, h: b.height });
                })()
                """,ct);
            if(box.ValueKind!=JsonValueKind.Object)continue;
            double x=box.GetProperty("x").GetDouble(),y=box.GetProperty("y").GetDouble(),w=box.GetProperty("w").GetDouble(),h=box.GetProperty("h").GetDouble();
            if(w<1||h<1)continue;
            var png=await CaptureClipAsync(cdp,x,y,w,h,ct);
            result.Add(new CapturedElement(result.Count,items[i].Tag,items[i].Label,items[i].Src,x,y,w,h,png));
        }
        return result;
        }
        finally{await RestorePageStateAsync(cdp,state);}
    }

    // Capturing scrolls the page and switches lazy images to eager; put the user's page back the way it was.
    private static async Task<(double X,double Y)> SavePageStateAsync(CdpClient cdp,CancellationToken ct)
    {
        var at=await EvaluateJsonAsync(cdp,"JSON.stringify({x:scrollX,y:scrollY})",ct);
        return (at.GetProperty("x").GetDouble(),at.GetProperty("y").GetDouble());
    }

    private static async Task RestorePageStateAsync(CdpClient cdp,(double X,double Y) state)
    {
        try
        {
            await cdp.EvaluateAsync($$"""
                (() => {
                  for (const i of document.querySelectorAll('img[data-gopage-lazy]')) { i.loading = 'lazy'; i.removeAttribute('data-gopage-lazy'); }
                  delete window.__gopageCapture;
                  scrollTo({{state.X.ToString(CultureInfo.InvariantCulture)}}, {{state.Y.ToString(CultureInfo.InvariantCulture)}});
                })()
                """,CancellationToken.None);
        }
        catch{}
    }

    // Page.captureScreenshot with captureBeyondViewport hangs while the browser window is not focused or is covered
    // (Chromium waits for a resized frame that never comes). So capture only what is on screen: scroll each
    // viewport-sized tile of the area into view, screenshot it, and stitch the tiles together.
    private static async Task<byte[]> CaptureClipAsync(CdpClient cdp,double x,double y,double width,double height,CancellationToken ct)
    {
        var left=Math.Max(0,x);
        var top=Math.Max(0,y);
        var w=Math.Min(x<0?width+x:width,MaxEdge);
        var h=Math.Min(y<0?height+y:height,MaxEdge);
        if(w<=0||h<=0)return new PngImage(1,1).Encode();

        var view=await EvaluateJsonAsync(cdp,"JSON.stringify({x:scrollX,y:scrollY,w:document.documentElement.clientWidth||innerWidth,h:document.documentElement.clientHeight||innerHeight,r:devicePixelRatio||1})",ct);
        var metrics=await GetViewportMetricsAsync(cdp,ct);
        var zoom=metrics.Zoom;
        var startX=view.GetProperty("x").GetDouble();
        var startY=view.GetProperty("y").GetDouble();
        var tileW=Math.Max(1,metrics.CssWidth>0?Math.Min(view.GetProperty("w").GetDouble(),metrics.CssWidth):view.GetProperty("w").GetDouble());
        var tileH=Math.Max(1,metrics.CssHeight>0?Math.Min(view.GetProperty("h").GetDouble(),metrics.CssHeight):view.GetProperty("h").GetDouble());

        if(left>=startX&&top>=startY&&left+w<=startX+tileW&&top+h<=startY+tileH)
            return await CaptureVisibleAsync(cdp,left,top,w,h,zoom,ct);

        // Screenshots come in device pixels, so with display scaling and browser zoom a tile differs from its CSS size.
        var ratio=Math.Max(0.1,view.GetProperty("r").GetDouble());
        if(h*ratio>MaxEdge)h=MaxEdge/ratio;
        if(w*ratio>MaxEdge)w=MaxEdge/ratio;
        // Tiles are placed where the previous one really ended, not at a rounded position: at fractional ratios a tile
        // can be a pixel shorter or longer than its CSS size times the ratio, which would leave an empty line between.
        var canvas=new PngImage((int)Math.Ceiling(w*ratio)+8,(int)Math.Ceiling(h*ratio)+8);
        int filledWidth=0,rowTop=0;
        try
        {
            for(var ty=top;ty<top+h-0.01;)
            {
                int rowLeft=0,rowHeight=0;
                double rowAdvance=0;
                for(var tx=left;tx<left+w-0.01;)
                {
                    // Under browser zoom scrollTo snaps to device pixels and can land slightly past the target; aim 1 CSS px
                    // earlier (except at 0) so tx/ty stays inside the visible viewport.
                    var scrollTargetX=tx<=0?0:Math.Max(0,Math.Floor(tx)-1);
                    var scrollTargetY=ty<=0?0:Math.Max(0,Math.Floor(ty)-1);
                    var at=await EvaluateJsonAsync(cdp,$$"""
                        (async () => {
                          const frame = () => new Promise((r) => { requestAnimationFrame(() => requestAnimationFrame(r)); setTimeout(r, 150); });
                          scrollTo({{scrollTargetX.ToString(CultureInfo.InvariantCulture)}}, {{scrollTargetY.ToString(CultureInfo.InvariantCulture)}});
                          await frame();
                          // Fixed and sticky parts (site headers, cookie bars) would repeat over every later tile; hide them
                          // there, remembering the inline style to restore. The first tile keeps them where they belong.
                          if ({{(tx==left&&ty==top?"false":"true")}}) {
                            let hid = 0;
                            for (const e of document.querySelectorAll('body *')) {
                              if (e.hasAttribute('data-gopage-hidden')) continue;
                              const p = getComputedStyle(e).position;
                              if (p !== 'fixed' && p !== 'sticky') continue;
                              e.setAttribute('data-gopage-hidden', e.style.getPropertyValue('visibility') + '|' + e.style.getPropertyPriority('visibility'));
                              e.style.setProperty('visibility', 'hidden', 'important');
                              hid++;
                            }
                            if (hid) await frame();
                          }
                          return JSON.stringify({ x: scrollX, y: scrollY });
                        })()
                        """,ct);
                    // Near the end of the page the browser cannot scroll as far as asked; the tile is then lower on screen.
                    var sx=at.GetProperty("x").GetDouble();
                    var sy=at.GetProperty("y").GetDouble();
                    var cw=Math.Min(tileW-(tx-sx),left+w-tx);
                    var ch=Math.Min(tileH-(ty-sy),top+h-ty);
                    if(cw<0.5||ch<0.5||tx<sx||ty<sy)
                    {
                        tx+=Math.Max(1,cw>0?cw:tileW);
                        rowAdvance=Math.Max(rowAdvance,ch>0?ch:tileH);
                        continue;
                    }
                    var tile=PngImage.Decode(await CaptureVisibleAsync(cdp,tx,ty,cw,ch,zoom,ct));
                    canvas.Draw(tile,rowLeft,rowTop);
                    rowLeft+=tile.Width;
                    rowHeight=Math.Max(rowHeight,tile.Height);
                    tx+=cw;
                    rowAdvance=Math.Max(rowAdvance,ch);
                }
                filledWidth=Math.Max(filledWidth,rowLeft);
                rowTop+=rowHeight;
                ty+=rowAdvance>0?rowAdvance:tileH;
            }
        }
        finally
        {
            await cdp.EvaluateAsync($$"""
                (() => {
                  for (const e of document.querySelectorAll('[data-gopage-hidden]')) {
                    const [value, priority] = e.getAttribute('data-gopage-hidden').split('|');
                    if (value) e.style.setProperty('visibility', value, priority); else e.style.removeProperty('visibility');
                    e.removeAttribute('data-gopage-hidden');
                  }
                  scrollTo({{startX.ToString(CultureInfo.InvariantCulture)}}, {{startY.ToString(CultureInfo.InvariantCulture)}});
                })()
                """,CancellationToken.None);
        }
        return canvas.Crop(Math.Min(filledWidth,(int)MaxEdge),Math.Min(rowTop,(int)MaxEdge)).Encode();
    }

    /// <summary>
    /// Shrinks <paramref name="png"/> by the smallest integer factor that makes both edges at most
    /// <paramref name="maxEdge"/> pixels and the file at most <paramref name="maxBytes"/>, the limits models accept for
    /// one image. Returns the PNG unchanged (factor 1) when it already fits.
    /// </summary>
    public static (byte[] Png,int Factor,int Width,int Height) FitForModel(byte[] png,int maxEdge=8000,int maxBytes=3_500_000)
    {
        var image=PngImage.Decode(png);
        var factor=Math.Max(1,(int)Math.Ceiling(Math.Max(image.Width,image.Height)/(double)maxEdge));
        if(factor==1&&png.Length<=maxBytes)return (png,1,image.Width,image.Height);
        while(true)
        {
            var small=image.Downscale(factor);
            var bytes=small.Encode();
            if(bytes.Length<=maxBytes||small.Width<=64||small.Height<=64)return (bytes,factor,small.Width,small.Height);
            factor++;
        }
    }

    private static async Task<byte[]> CaptureVisibleAsync(CdpClient cdp,double x,double y,double width,double height,double zoom,CancellationToken ct)
    {
        // Page.captureScreenshot clip expects device-independent pixels (CSS pixels multiplied by browser zoom),
        // while DOM coordinates and scroll offsets are in CSS pixels.
        var json=string.Create(CultureInfo.InvariantCulture,$"{{\"format\":\"png\",\"clip\":{{\"x\":{x*zoom},\"y\":{y*zoom},\"width\":{width*zoom},\"height\":{height*zoom},\"scale\":1}}}}");
        var r=await cdp.SendAsync("Page.captureScreenshot",json,ct);
        return Convert.FromBase64String(r.GetProperty("data").GetString()!);
    }

    private static async Task<(double Zoom,double CssWidth,double CssHeight)> GetViewportMetricsAsync(CdpClient cdp,CancellationToken ct)
    {
        try
        {
            var metrics=await cdp.SendAsync("Page.getLayoutMetrics","{}",ct);
            if(metrics.TryGetProperty("cssVisualViewport",out var cvv))
            {
                var zoom=cvv.TryGetProperty("zoom",out var z)&&z.TryGetDouble(out var zv)&&zv>0?zv:1;
                var w=cvv.TryGetProperty("clientWidth",out var cw)&&cw.TryGetDouble(out var cwv)&&cwv>0?cwv:0;
                var h=cvv.TryGetProperty("clientHeight",out var ch)&&ch.TryGetDouble(out var chv)&&chv>0?chv:0;
                return (zoom,w,h);
            }
        }
        catch{}
        return (1,0,0);
    }

    // Lazy images below the fold have no size until loaded; switch them to eager and give them a moment.
    private static Task EagerLoadImagesAsync(CdpClient cdp,CancellationToken ct)=>cdp.EvaluateAsync("""
        (async () => {
          const lazy = [...document.querySelectorAll('img[loading="lazy"]')];
          lazy.forEach((i) => { i.setAttribute('data-gopage-lazy', ''); i.loading = 'eager'; });
          await Promise.race([Promise.all(lazy.filter((i) => !i.complete).map((i) => new Promise((r) => { i.addEventListener('load', r, { once: true }); i.addEventListener('error', r, { once: true }); }))), new Promise((r) => setTimeout(r, 2500))]);
          return lazy.length;
        })()
        """,ct);

    private static async Task<JsonElement> EvaluateJsonAsync(CdpClient cdp,string script,CancellationToken ct)
    {
        using var doc=JsonDocument.Parse(await cdp.EvaluateAsync(script,ct)??"null");
        return doc.RootElement.Clone();
    }

    private static string Quote(string value)=>JsonSerializer.Serialize(value,CdpDomainJsonContext.Default.String);
}
