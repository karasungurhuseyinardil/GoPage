using System.Globalization;
using System.Text.Json;

namespace Gopage.Core;

/// <summary>
/// Reading and driving a page the way an agent needs it: a compact text snapshot whose interactive elements carry
/// short references (e1, e2...), and real mouse and keyboard input through the CDP Input domain, so pages see trusted
/// events exactly as from a person. Works over the Gopage Bridge extension and over a direct CDP connection.
/// </summary>
public static class PageInteraction
{
    /// <summary>Keys <see cref="PressKeyAsync"/> understands besides single characters.</summary>
    public static readonly IReadOnlyDictionary<string,(string Code,int KeyCode,string? Text)> NamedKeys=new Dictionary<string,(string,int,string?)>(StringComparer.OrdinalIgnoreCase)
    {
        ["Enter"]=("Enter",13,"\r"),["Tab"]=("Tab",9,null),["Escape"]=("Escape",27,null),["Backspace"]=("Backspace",8,null),
        ["Delete"]=("Delete",46,null),["Space"]=("Space",32," "),["ArrowUp"]=("ArrowUp",38,null),["ArrowDown"]=("ArrowDown",40,null),
        ["ArrowLeft"]=("ArrowLeft",37,null),["ArrowRight"]=("ArrowRight",39,null),["Home"]=("Home",36,null),["End"]=("End",35,null),
        ["PageUp"]=("PageUp",33,null),["PageDown"]=("PageDown",34,null),
    };

    /// <summary>
    /// Text outline of the visible page: title and URL, headings, text blocks, and every link, button and form field
    /// tagged with a reference such as [e7] that <see cref="ClickAsync"/> and <see cref="TypeAsync"/> accept.
    /// References stay valid until the next snapshot of the same page.
    /// </summary>
    public static async Task<string> SnapshotAsync(CdpClient cdp,int maxChars=20000,CancellationToken ct=default)
    {
        maxChars=Math.Clamp(maxChars,1000,200000);
        var script=$$"""
            (() => {
              const max = {{maxChars.ToString(CultureInfo.InvariantCulture)}};
              for (const e of document.querySelectorAll('[data-gopage-ref]')) e.removeAttribute('data-gopage-ref');
              const clean = (s, n = 200) => { s = (s ?? '').replace(/\s+/g, ' ').trim(); return s.length > n ? s.slice(0, n - 1) + '…' : s; };
              const out = [`Title: ${clean(document.title, 200)}`, `URL: ${clean(location.href, 300)}`, ''];
              let size = out.join('\n').length, next = 1, cut = false;
              const visible = (e) => {
                const s = getComputedStyle(e);
                if (s.display === 'none' || s.visibility === 'hidden' || s.visibility === 'collapse') return false;
                const r = e.getBoundingClientRect();
                return r.width > 0 && r.height > 0;
              };
              const interactive = 'a[href], button, input:not([type=hidden]), select, textarea, summary, [contenteditable=""], [contenteditable=true], [role=button], [role=link], [role=checkbox], [role=radio], [role=tab], [role=menuitem], [role=option], [role=switch], [role=combobox], [role=textbox], [role=searchbox]';
              const labelOf = (e) => {
                const by = e.getAttribute('aria-labelledby');
                const t = e.getAttribute('aria-label')
                  || (by && by.split(/\s+/).map((id) => document.getElementById(id)?.textContent ?? '').join(' '))
                  || (e.id && document.querySelector(`label[for="${CSS.escape(e.id)}"]`)?.textContent)
                  || e.closest('label')?.textContent
                  || e.getAttribute('placeholder') || e.getAttribute('title') || e.getAttribute('alt')
                  || (e.tagName === 'INPUT' && ['submit', 'button', 'reset'].includes(e.type) ? e.value : '')
                  || e.innerText || e.querySelector('img[alt]')?.alt || '';
                return clean(t, 120);
              };
              const describe = (e) => {
                const tag = e.tagName.toLowerCase(), role = e.getAttribute('role');
                let kind = role || ({ a: 'link', button: 'button', select: 'combobox', textarea: 'textbox', summary: 'button' })[tag] || tag;
                if (tag === 'input') kind = ({ checkbox: 'checkbox', radio: 'radio', submit: 'button', button: 'button', reset: 'button', range: 'slider', file: 'file' })[e.type] || (e.type === 'search' ? 'searchbox' : 'textbox');
                if (e.isContentEditable && !role) kind = 'textbox';
                let line = `${kind} "${labelOf(e)}"`;
                if (tag === 'a') line += ` -> ${clean(e.getAttribute('href'), 150)}`;
                if (kind === 'textbox' || kind === 'searchbox' || tag === 'textarea') { const v = e.isContentEditable ? e.innerText : e.value; if (v) line += ` value="${clean(v, 80)}"`; }
                if (tag === 'select') line += ` selected="${clean(e.selectedOptions[0]?.text, 60)}" options=[${[...e.options].slice(0, 15).map((o) => clean(o.text, 30)).join(' | ')}${e.options.length > 15 ? ' | …' : ''}]`;
                if (e.type === 'checkbox' || e.type === 'radio') line += e.checked ? ' checked' : ' unchecked';
                if (e.getAttribute('aria-checked')) line += ` checked=${e.getAttribute('aria-checked')}`;
                if (e.getAttribute('aria-expanded')) line += ` expanded=${e.getAttribute('aria-expanded')}`;
                if (e.disabled || e.getAttribute('aria-disabled') === 'true') line += ' disabled';
                return line;
              };
              const emit = (text) => {
                if (cut) return;
                if (size + text.length + 1 > max) { out.push('… (snapshot cut; pass a larger maxChars to see more)'); cut = true; return; }
                out.push(text); size += text.length + 1;
              };
              const blocks = new Set(['P', 'LI', 'TD', 'TH', 'DT', 'DD', 'BLOCKQUOTE', 'PRE', 'FIGCAPTION', 'CAPTION', 'LABEL', 'LEGEND']);
              const walk = (node, depth) => {
                if (cut) return;
                for (const e of node.children) {
                  if (cut) return;
                  if (['SCRIPT', 'STYLE', 'NOSCRIPT', 'TEMPLATE', 'SVG', 'svg', 'HEAD'].includes(e.tagName) || !visible(e) && getComputedStyle(e).display !== 'contents') continue;
                  if (e.matches(interactive)) {
                    const ref = 'e' + next++;
                    e.setAttribute('data-gopage-ref', ref);
                    emit(`${'  '.repeat(Math.min(depth, 6))}[${ref}] ${describe(e)}`);
                    if (e.tagName === 'A' || e.tagName === 'BUTTON' || e.tagName === 'SELECT' || e.tagName === 'SUMMARY') continue;
                  } else if (/^H[1-6]$/.test(e.tagName)) {
                    emit(`${'#'.repeat(Number(e.tagName[1]))} ${clean(e.innerText, 200)}`);
                    continue;
                  } else if (e.tagName === 'IMG' && e.alt) {
                    emit(`${'  '.repeat(Math.min(depth, 6))}image "${clean(e.alt, 120)}"`);
                  } else if (blocks.has(e.tagName) && !e.querySelector(interactive)) {
                    const t = clean(e.innerText, 300);
                    if (t) emit(`${'  '.repeat(Math.min(depth, 6))}${e.tagName === 'LI' ? '- ' : ''}${t}`);
                    continue;
                  } else if (e.children.length === 0) {
                    const t = clean(e.innerText, 300);
                    if (t) emit(`${'  '.repeat(Math.min(depth, 6))}${t}`);
                    continue;
                  } else {
                    // Text directly inside a container (beside child elements), e.g. <div>Total: <b>5</b></div>.
                    const own = clean([...e.childNodes].filter((n) => n.nodeType === 3).map((n) => n.textContent).join(' '), 300);
                    if (own) emit(`${'  '.repeat(Math.min(depth, 6))}${own}`);
                  }
                  walk(e, ['UL', 'OL', 'FORM', 'NAV', 'TABLE', 'DIALOG', 'FIELDSET'].includes(e.tagName) || e.getAttribute('role') === 'dialog' ? depth + 1 : depth);
                }
              };
              if (document.body) walk(document.body, 0);
              return out.join('\n');
            })()
            """;
        return await cdp.EvaluateAsync(script,ct)??"";
    }

    /// <summary>CSS selector for a snapshot reference (e12) or the selector itself.</summary>
    public static string ToSelector(string target)
    {
        target=target.Trim();
        if(target.Length>1&&(target[0]=='e'||target[0]=='E')&&target[1..].All(char.IsAsciiDigit))return $"[data-gopage-ref=\"e{target[1..]}\"]";
        if(target.Length>2&&target[0]=='['&&target[^1]==']'&&target[1]=='e'&&target[2..^1].All(char.IsAsciiDigit))return $"[data-gopage-ref=\"{target[1..^1]}\"]";
        return target;
    }

    /// <summary>
    /// Clicks <paramref name="target"/> (a snapshot reference or CSS selector) with a real mouse press and release at
    /// its centre, after scrolling it into view. Falls back to a scripted click when another element covers that
    /// point (for example a hidden input styled by a label). Returns a short description of what was clicked.
    /// </summary>
    public static async Task<string> ClickAsync(CdpClient cdp,string target,int clickCount=1,CancellationToken ct=default)
    {
        var selector=ToSelector(target);
        var info=await LocateAsync(cdp,selector,ct);
        var how="mouse";
        if(info.GetProperty("covered").GetBoolean())
        {
            await cdp.EvaluateAsync($"document.querySelector({Quote(selector)}).click()",ct);
            how="script (the point was covered by another element)";
        }
        else
        {
            var zoom=await ZoomAsync(cdp,ct);
            double x=info.GetProperty("x").GetDouble()*zoom,y=info.GetProperty("y").GetDouble()*zoom;
            await MouseAsync(cdp,"mouseMoved",x,y,0,ct);
            for(var i=1;i<=Math.Clamp(clickCount,1,3);i++)
            {
                await MouseAsync(cdp,"mousePressed",x,y,i,ct);
                await MouseAsync(cdp,"mouseReleased",x,y,i,ct);
            }
        }
        return $"Clicked {info.GetProperty("label").GetString()} ({how}).";
    }

    /// <summary>
    /// Focuses <paramref name="target"/> and types <paramref name="text"/> as keyboard input. With
    /// <paramref name="clear"/> the current content is replaced; with <paramref name="submit"/> Enter is pressed after.
    /// </summary>
    public static async Task<string> TypeAsync(CdpClient cdp,string target,string text,bool clear=true,bool submit=false,CancellationToken ct=default)
    {
        var selector=ToSelector(target);
        var info=await LocateAsync(cdp,selector,ct);
        var focused=await cdp.EvaluateAsync($$"""
            (() => {
              const e = document.querySelector({{Quote(selector)}});
              e.focus();
              if ({{(clear?"true":"false")}}) {
                if ('select' in e && typeof e.select === 'function') e.select();
                else if (e.isContentEditable) { const r = document.createRange(); r.selectNodeContents(e); const s = getSelection(); s.removeAllRanges(); s.addRange(r); }
              } else if ('setSelectionRange' in e && typeof e.value === 'string') {
                try { e.setSelectionRange(e.value.length, e.value.length); } catch {}
              }
              return String(document.activeElement === e || e.contains(document.activeElement));
            })()
            """,ct);
        if(focused!="true")throw new InvalidOperationException($"{info.GetProperty("label").GetString()} cannot take keyboard focus.");
        if(clear&&text.Length==0)await KeyAsync(cdp,"Delete",ct);
        else if(text.Length>0)await cdp.SendAsync("Input.insertText",JsonSerializer.Serialize(new InsertTextParams(text),InteractionJsonContext.Default.InsertTextParams),ct);
        if(submit)await KeyAsync(cdp,"Enter",ct);
        return $"Typed {text.Length} character(s) into {info.GetProperty("label").GetString()}{(submit?" and pressed Enter":"")}.";
    }

    /// <summary>Presses a key in the focused element: a name from <see cref="NamedKeys"/> or one character.</summary>
    public static async Task PressKeyAsync(CdpClient cdp,string key,CancellationToken ct=default)=>await KeyAsync(cdp,key,ct);

    /// <summary>
    /// Waits until an element matching <paramref name="selector"/> is visible, or <paramref name="text"/> appears in
    /// the page (or disappears, with <paramref name="gone"/>). Throws <see cref="TimeoutException"/> after
    /// <paramref name="timeout"/>.
    /// </summary>
    public static async Task WaitForAsync(CdpClient cdp,string? selector=null,string? text=null,bool gone=false,TimeSpan? timeout=null,CancellationToken ct=default)
    {
        if(string.IsNullOrEmpty(selector)&&string.IsNullOrEmpty(text))throw new ArgumentException("Give a selector or a text to wait for.");
        var limit=timeout??TimeSpan.FromSeconds(10);
        var check=$$"""
            (() => {
              const sel = {{Quote(selector is null?"":ToSelector(selector))}}, text = {{Quote(text??"")}};
              let found = true;
              if (sel) {
                const e = document.querySelector(sel);
                found = !!e && (() => { const r = e.getBoundingClientRect(), s = getComputedStyle(e); return r.width > 0 && r.height > 0 && s.visibility !== 'hidden'; })();
              }
              if (found && text) found = (document.body?.innerText ?? '').includes(text);
              return String(found);
            })()
            """;
        var until=DateTime.UtcNow+limit;
        while(true)
        {
            string? result=null;
            // A navigation in progress destroys the page's context; just try again.
            try{result=await cdp.EvaluateAsync(check,ct);}catch(InvalidOperationException){}
            if(result is not null&&(result=="true")!=gone)return;
            if(DateTime.UtcNow>=until)
            {
                var what=string.Join(" and ",new[]{selector is {Length:>0}?$"element '{selector}'":null,text is {Length:>0}?$"text \"{text}\"":null}.Where(s=>s is not null));
                throw new TimeoutException($"{what} {(gone?"still present":"did not appear")} after {limit.TotalSeconds:0.#} s.");
            }
            await Task.Delay(200,ct);
        }
    }

    // Scrolls the element into view and reports its centre in CSS pixels and whether another element covers it.
    private static async Task<JsonElement> LocateAsync(CdpClient cdp,string selector,CancellationToken ct)
    {
        var json=await cdp.EvaluateAsync($$"""
            (async () => {
              let e;
              try { e = document.querySelector({{Quote(selector)}}); } catch (err) { throw new Error('Invalid selector: ' + err.message); }
              if (!e) return 'null';
              e.scrollIntoView({ block: 'center', inline: 'center' });
              await new Promise((r) => { requestAnimationFrame(() => requestAnimationFrame(r)); setTimeout(r, 150); });
              const b = e.getBoundingClientRect();
              const x = b.left + b.width / 2, y = b.top + b.height / 2;
              const hit = document.elementFromPoint(x, y);
              const label = ((e.getAttribute('aria-label') || e.innerText || e.value || e.getAttribute('placeholder') || e.getAttribute('title') || '') + '').replace(/\s+/g, ' ').trim().slice(0, 60);
              return JSON.stringify({ x, y, w: b.width, h: b.height, covered: !hit || !(hit === e || e.contains(hit)),
                label: `<${e.tagName.toLowerCase()}>` + (label ? ` "${label}"` : '') });
            })()
            """,ct);
        if(json is null or "null")throw new InvalidOperationException($"No element matches '{selector}'. Take a new browser_snapshot: references change when the page changes.");
        using var doc=JsonDocument.Parse(json);
        var info=doc.RootElement.Clone();
        if(info.GetProperty("w").GetDouble()<=0||info.GetProperty("h").GetDouble()<=0)
            throw new InvalidOperationException($"{info.GetProperty("label").GetString()} matching '{selector}' is not visible.");
        return info;
    }

    // Input events take device-independent pixels, which under browser zoom differ from CSS pixels.
    private static async Task<double> ZoomAsync(CdpClient cdp,CancellationToken ct)
    {
        try
        {
            var metrics=await cdp.SendAsync("Page.getLayoutMetrics","{}",ct);
            if(metrics.TryGetProperty("cssVisualViewport",out var v)&&v.TryGetProperty("zoom",out var z)&&z.TryGetDouble(out var zoom)&&zoom>0)return zoom;
        }
        catch(InvalidOperationException){}
        return 1;
    }

    private static Task MouseAsync(CdpClient cdp,string type,double x,double y,int clickCount,CancellationToken ct)
        =>cdp.SendAsync("Input.dispatchMouseEvent",JsonSerializer.Serialize(new MouseEventParams(type,x,y,type=="mouseMoved"?"none":"left",type=="mousePressed"?1:0,clickCount),InteractionJsonContext.Default.MouseEventParams),ct);

    private static async Task KeyAsync(CdpClient cdp,string key,CancellationToken ct)
    {
        KeyEventParams down,up;
        if(NamedKeys.TryGetValue(key,out var k))
        {
            var name=NamedKeys.Keys.First(n=>n.Equals(key,StringComparison.OrdinalIgnoreCase));
            down=new KeyEventParams(k.Text is null?"rawKeyDown":"keyDown",name,k.Code,k.KeyCode,k.Text);
            up=new KeyEventParams("keyUp",down.key,k.Code,k.KeyCode,null);
        }
        else if(key.Length==1)
        {
            var c=key[0];
            var code=char.IsAsciiLetter(c)?$"Key{char.ToUpperInvariant(c)}":char.IsAsciiDigit(c)?$"Digit{c}":"";
            var vk=char.IsAsciiLetterOrDigit(c)?char.ToUpperInvariant(c):0;
            down=new KeyEventParams("keyDown",key,code,vk,key);
            up=new KeyEventParams("keyUp",key,code,vk,null);
        }
        else throw new ArgumentException($"Unknown key '{key}'. Use one character or one of: {string.Join(", ",NamedKeys.Keys)}.");
        await cdp.SendAsync("Input.dispatchKeyEvent",JsonSerializer.Serialize(down,InteractionJsonContext.Default.KeyEventParams),ct);
        await cdp.SendAsync("Input.dispatchKeyEvent",JsonSerializer.Serialize(up,InteractionJsonContext.Default.KeyEventParams),ct);
    }

    private static string Quote(string value)=>JsonSerializer.Serialize(value,InteractionJsonContext.Default.String);
}

internal sealed record MouseEventParams(string type,double x,double y,string button,int buttons,int clickCount);
internal sealed record InsertTextParams(string text);
internal sealed record KeyEventParams(string type,string key,string code,int windowsVirtualKeyCode,[property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? text)
{
    public int nativeVirtualKeyCode=>windowsVirtualKeyCode;
}

[System.Text.Json.Serialization.JsonSerializable(typeof(MouseEventParams))]
[System.Text.Json.Serialization.JsonSerializable(typeof(InsertTextParams))]
[System.Text.Json.Serialization.JsonSerializable(typeof(KeyEventParams))]
[System.Text.Json.Serialization.JsonSerializable(typeof(string))]
internal partial class InteractionJsonContext:System.Text.Json.Serialization.JsonSerializerContext{}
