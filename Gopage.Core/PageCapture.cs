using System.Globalization;
using System.Text.Json;

namespace Gopage.Core;

/// <summary>One visual element of a page and its PNG screenshot.</summary>
public sealed record CapturedElement(int Index,string Tag,string Label,string Source,double X,double Y,double Width,double Height,byte[] Png);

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
    public static async Task<byte[]> FullPageAsync(CdpClient cdp,CancellationToken ct=default)
    {
        await EagerLoadImagesAsync(cdp,ct);
        var size=await EvaluateJsonAsync(cdp,"JSON.stringify({w:Math.max(document.documentElement.scrollWidth,document.body?.scrollWidth??0),h:Math.max(document.documentElement.scrollHeight,document.body?.scrollHeight??0)})",ct);
        return await CaptureClipAsync(cdp,0,0,size.GetProperty("w").GetDouble(),size.GetProperty("h").GetDouble(),ct);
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
                  await new Promise((r) => requestAnimationFrame(() => requestAnimationFrame(r)));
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

    private static async Task<byte[]> CaptureClipAsync(CdpClient cdp,double x,double y,double width,double height,CancellationToken ct)
    {
        x=Math.Max(0,Math.Floor(x));y=Math.Max(0,Math.Floor(y));
        width=Math.Min(Math.Ceiling(width),MaxEdge);height=Math.Min(Math.Ceiling(height),MaxEdge);
        using var stream=new MemoryStream();
        using(var w=new Utf8JsonWriter(stream))
        {
            w.WriteStartObject();
            w.WriteString("format","png");
            w.WriteBoolean("captureBeyondViewport",true);
            w.WriteStartObject("clip");
            w.WriteNumber("x",x);w.WriteNumber("y",y);w.WriteNumber("width",width);w.WriteNumber("height",height);w.WriteNumber("scale",1);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        var r=await cdp.SendAsync("Page.captureScreenshot",System.Text.Encoding.UTF8.GetString(stream.ToArray()),ct);
        return Convert.FromBase64String(r.GetProperty("data").GetString()!);
    }

    // Lazy images below the fold have no size until loaded; switch them to eager and give them a moment.
    private static Task EagerLoadImagesAsync(CdpClient cdp,CancellationToken ct)=>cdp.EvaluateAsync("""
        (async () => {
          const lazy = [...document.querySelectorAll('img[loading="lazy"]')];
          lazy.forEach((i) => { i.loading = 'eager'; });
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
