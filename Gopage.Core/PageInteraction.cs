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
              const out = [`Title: ${clean(document.title, 200)}`, `URL: ${clean(location.href, location.protocol === 'data:' ? 100 : 2000)}`, ''];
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

    /// <summary>
    /// Title and full address of the page, after redirects, so tool results show the user what is open. Never fails:
    /// both are empty when the page cannot answer, for example during a navigation.
    /// </summary>
    public static async Task<(string Title,string Url)> DescribePageAsync(CdpClient cdp,CancellationToken ct=default)
    {
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var json=await cdp.EvaluateAsync("JSON.stringify([document.title, location.href])",limit.Token);
            if(string.IsNullOrEmpty(json))return("","");
            using var doc=JsonDocument.Parse(json);
            string title=doc.RootElement[0].GetString()??"",url=doc.RootElement[1].GetString()??"";
            // A data: URL holds the whole page.
            if(url.StartsWith("data:",StringComparison.OrdinalIgnoreCase)&&url.Length>100)url=url[..100]+"...";
            return(title.ReplaceLineEndings(" ").Trim(),url);
        }
        catch(Exception ex)when(!ct.IsCancellationRequested&&ex is InvalidOperationException or OperationCanceledException or TimeoutException or JsonException or IOException or System.Net.WebSockets.WebSocketException){return("","");}
    }

    /// <summary>Brings the page's tab to the front, so the user sees it. A headless browser has no window to show.</summary>
    public static async Task<string> ShowAsync(CdpClient cdp,CancellationToken ct=default)
    {
        if(await cdp.EvaluateAsync("String(navigator.userAgent.includes('Headless'))",ct)=="true")
            return "This page is open in a headless browser without a window. The user can open its address in their own browser.";
        await cdp.SendAsync("Page.bringToFront","{}",ct);
        return "The tab is in front of its browser window.";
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
    /// <paramref name="at"/> (see <see cref="DragAsync"/>), after scrolling it into view. A plain left click falls back
    /// to a scripted click when another element covers the centre (for example a hidden input styled by a label).
    /// <paramref name="button"/> is left or right. With right the page's own context menu opens; the browser's
    /// menu, which cannot be used through the page, is kept closed. <paramref name="modifiers"/> are keys held during
    /// the click: ctrl, shift, alt or meta. Returns a short description of what was clicked.
    /// </summary>
    public static async Task<string> ClickAsync(CdpClient cdp,string target,int clickCount=1,string button="left",string? at=null,IReadOnlyCollection<string>? modifiers=null,CancellationToken ct=default)
    {
        if(button is not("left" or "right"))throw new ArgumentException($"Unknown button '{button}'. Use left or right.");
        var held=ParseModifiers(modifiers);
        clickCount=Math.Clamp(clickCount,1,3);
        var rightClick=button=="right";
        var selector=await ResolveAsync(cdp,target,ct);
        var info=await LocateAsync(cdp,selector,ct,at);
        var label=info.GetProperty("label").GetString();
        if(info.GetProperty("covered").GetBoolean())
        {
            if(button!="left"||held!=0||!IsCentre(at))throw new InvalidOperationException(CoveredMessage(info));
            await cdp.EvaluateAsync($$"""
                (() => {
                  const e = document.querySelector({{Quote(selector)}});
                  for (let i = 0; i < {{clickCount}}; i++) e.click();
                  if ({{clickCount}} > 1) e.dispatchEvent(new MouseEvent('dblclick', { bubbles: true, cancelable: true, composed: true, view: window, detail: 2 }));
                })()
                """,ct);
            return $"{Verb()} {label} (script; the point was covered by another element).";
        }
        double x=info.GetProperty("x").GetDouble(),y=info.GetProperty("y").GetDouble();
        if(rightClick)await cdp.EvaluateAsync(WatchContextMenuScript,ct);
        await MouseAsync(cdp,"mouseMoved",x,y,0,ct,modifiers:held);
        for(var i=1;i<=clickCount;i++)
        {
            await MouseAsync(cdp,"mousePressed",x,y,i,ct,button,held);
            await MouseAsync(cdp,"mouseReleased",x,y,i,ct,button,held);
        }
        if(!rightClick)return $"{Verb()} {label} (mouse).";
        string? menu=null;
        // The click may have started a navigation, which destroys the page's context.
        try{menu=await cdp.EvaluateAsync(ReadContextMenuScript,ct);}catch(InvalidOperationException){}
        return $"Right-clicked {label}."+(menu=="none"?" The page has no context menu of its own here.":" Take a browser_snapshot to see the menu.");

        string Verb()=>clickCount switch{2=>"Double-clicked",3=>"Triple-clicked",_=>"Clicked"};
    }

    /// <summary>
    /// Moves the mouse over <paramref name="target"/> and leaves it there, which opens hover menus and tooltips. The
    /// next mouse action moves it away.
    /// </summary>
    public static async Task<string> HoverAsync(CdpClient cdp,string target,string? at=null,CancellationToken ct=default)
    {
        var info=await LocateAsync(cdp,await ResolveAsync(cdp,target,ct),ct,at);
        if(info.GetProperty("covered").GetBoolean())throw new InvalidOperationException(CoveredMessage(info));
        double x=info.GetProperty("x").GetDouble(),y=info.GetProperty("y").GetDouble();
        // Some menus open only when the pointer moves inside the element, not when it appears there.
        await MouseAsync(cdp,"mouseMoved",x-1,y,0,ct);
        await MouseAsync(cdp,"mouseMoved",x,y,0,ct);
        await Task.Delay(300,ct);
        return $"The mouse is over {info.GetProperty("label").GetString()}. Take a browser_snapshot or screenshot to see what it opened.";
    }

    /// <summary>
    /// Turns the mouse wheel over <paramref name="target"/> (the middle of the window when null), so lists and tables
    /// with their own scroll bar move and load more rows. Positive values scroll <paramref name="down"/> and
    /// <paramref name="right"/>, in CSS pixels. A hidden page is scrolled through script. Returns what moved and how far
    /// it can still go.
    /// </summary>
    public static async Task<string> ScrollAsync(CdpClient cdp,string? target=null,double down=0,double right=0,CancellationToken ct=default)
    {
        if(!double.IsFinite(down)||!double.IsFinite(right)||down==0&&right==0)throw new ArgumentException("Give the distance to scroll in 'down' or 'right', in pixels; negative values scroll up or left.");
        double x,y;
        if(string.IsNullOrWhiteSpace(target))
        {
            using var size=JsonDocument.Parse(await cdp.EvaluateAsync("JSON.stringify([innerWidth / 2, innerHeight / 2])",ct)??"[0,0]");
            x=size.RootElement[0].GetDouble();y=size.RootElement[1].GetDouble();
        }
        else
        {
            var info=await LocateAsync(cdp,await ResolveAsync(cdp,target,ct),ct,onlyIfNeeded:true);
            if(info.GetProperty("covered").GetBoolean())throw new InvalidOperationException(CoveredMessage(info));
            x=info.GetProperty("x").GetDouble();y=info.GetProperty("y").GetDouble();
        }
        // A hidden page (its window is covered or minimized, or another tab is in front) answers a wheel event only when
        // it is shown again, and scrolls then, long after the call has failed. Scroll it through script instead.
        if(await cdp.EvaluateAsync("document.visibilityState",ct)=="hidden")return await ScrollHiddenAsync(cdp,x,y,down,right,ct);
        await cdp.EvaluateAsync("""
            (() => {
              const w = window.__gopageScroll = { moved: null };
              w.listener = (e) => { w.moved = e.target === document ? document.scrollingElement : e.target; };
              document.addEventListener('scroll', w.listener, true);
            })()
            """,ct);
        await MouseAsync(cdp,"mouseMoved",x,y,0,ct);
        await cdp.SendAsync("Input.dispatchMouseEvent",JsonSerializer.Serialize(new WheelEventParams("mouseWheel",x,y,right,down),InteractionJsonContext.Default.WheelEventParams),ct);
        var result=await cdp.EvaluateAsync("""
            (async () => {
              const w = window.__gopageScroll;
              if (!w) return '';
              const place = () => w.moved ? w.moved.scrollTop + ',' + w.moved.scrollLeft : '';
              // Pages can animate the scroll: wait until the position is the same twice. In a background tab the first
              // movement can take about a second.
              for (let i = 0, last = null; i < 15; i++) {
                await new Promise((r) => setTimeout(r, 100));
                if (i > 1 && w.moved && place() === last) break;
                last = place();
              }
              document.removeEventListener('scroll', w.listener, true);
              delete window.__gopageScroll;
              const m = w.moved;
              if (!m) return '';
              const name = m === document.scrollingElement ? 'the page' : `<${m.tagName.toLowerCase()}>`;
              return `Scrolled ${name}: top ${Math.round(m.scrollTop)} of ${m.scrollHeight - m.clientHeight}, left ${Math.round(m.scrollLeft)} of ${m.scrollWidth - m.clientWidth} px.`;
            })()
            """,ct);
        return string.IsNullOrEmpty(result)?"Turned the wheel, but nothing scrolled: the end may be reached, the page may handle the wheel itself, or another element scrolls.":result;
    }

    // Does what the wheel would do at the point: the page may handle the event itself, else the innermost element that
    // can still move that way scrolls. Hidden pages send no scroll events, so lists that load more rows get one here.
    private static async Task<string> ScrollHiddenAsync(CdpClient cdp,double x,double y,double down,double right,CancellationToken ct)
    {
        var result=await cdp.EvaluateAsync($$"""
            (() => {
              let x = {{Number(x)}}, y = {{Number(y)}};
              const right = {{Number(right)}}, down = {{Number(down)}};
              let doc = document, e = doc.elementFromPoint(x, y);
              while (e) {
                let inner = null;
                try { inner = e.shadowRoot ?? e.contentDocument; } catch { }
                if (!inner) break;
                if (inner.nodeType === 9) { const r = e.getBoundingClientRect(); x -= r.left + e.clientLeft; y -= r.top + e.clientTop; doc = inner; }
                const next = inner.elementFromPoint(x, y);
                if (!next || next === e) break;
                e = next;
              }
              e ??= doc.documentElement;
              const view = doc.defaultView;
              if (!e.dispatchEvent(new view.WheelEvent('wheel', { bubbles: true, cancelable: true, composed: true, view, clientX: x, clientY: y, deltaX: right, deltaY: down }))) return 'handled';
              const root = doc.scrollingElement;
              const allows = (n, axis) => {
                const o = view.getComputedStyle(n)[axis];
                if (n !== root) return o === 'auto' || o === 'scroll';
                return ![doc.documentElement, doc.body].some((r) => r && ['hidden', 'clip'].includes(view.getComputedStyle(r)[axis]));
              };
              for (let n = e; n; n = n === root ? null : n.assignedSlot ?? n.parentElement ?? n.getRootNode().host ?? root) {
                const top = n.scrollTop, left = n.scrollLeft;
                n.scrollBy({ top: allows(n, 'overflowY') ? down : 0, left: allows(n, 'overflowX') ? right : 0, behavior: 'instant' });
                if (n.scrollTop === top && n.scrollLeft === left) continue;
                (n === root ? doc : n).dispatchEvent(new view.Event('scroll', { bubbles: n === root }));
                const name = n === root ? 'the page' : `<${n.tagName.toLowerCase()}>`;
                return `Scrolled ${name}: top ${Math.round(n.scrollTop)} of ${n.scrollHeight - n.clientHeight}, left ${Math.round(n.scrollLeft)} of ${n.scrollWidth - n.clientWidth} px`;
              }
              return '';
            })()
            """,ct);
        const string note="(script; the page is hidden behind another window or tab, so it may load more content only when it is visible).";
        return result switch
        {
            "handled"=>$"Turned the wheel, and the page handled it itself {note}",
            null or ""=>$"Nothing scrolled: the end may be reached, or another element scrolls {note}",
            _=>$"{result} {note}"
        };

        static string Number(double value)=>value.ToString("R",CultureInfo.InvariantCulture);
    }

    private static int ParseModifiers(IReadOnlyCollection<string>? modifiers)
    {
        var bits=0;
        foreach(var m in modifiers??[])
            bits|=m.Trim().ToLowerInvariant() switch{"alt"=>1,"ctrl" or "control"=>2,"meta" or "cmd"=>4,"shift"=>8,_=>throw new ArgumentException($"Unknown modifier '{m}'. Use ctrl, shift, alt or meta.")};
        return bits;
    }

    /// <summary>
    /// Selector for a target. "text=..." finds the innermost visible element with exactly this text, or else containing
    /// it, for table rows and other elements without a snapshot reference. Several matches fail with a reference for
    /// each, so a click never lands on a guess.
    /// </summary>
    private static async Task<string> ResolveAsync(CdpClient cdp,string target,CancellationToken ct)
    {
        if(!target.TrimStart().StartsWith("text=",StringComparison.OrdinalIgnoreCase))return ToSelector(target);
        var text=string.Join(' ',target.TrimStart()[5..].Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries));
        if(text.Length==0)throw new ArgumentException("Give the text to find after text=, for example text=Save.");
        var json=await cdp.EvaluateAsync($$"""
            (() => {
              const wanted = {{Quote(text)}};
              const clean = (s) => (s ?? '').replace(/\s+/g, ' ').trim();
              const visible = (e) => { const r = e.getBoundingClientRect(); return r.width > 0 && r.height > 0 && getComputedStyle(e).visibility === 'visible'; };
              const find = (match) => {
                const all = [...document.body.querySelectorAll('*')].filter((e) => !['SCRIPT', 'STYLE', 'NOSCRIPT', 'TEMPLATE', 'OPTION'].includes(e.tagName) && match(clean(e.textContent)) && visible(e));
                const outer = new Set();
                for (const e of all) for (let p = e.parentElement; p; p = p.parentElement) outer.add(p);
                return all.filter((e) => !outer.has(e));
              };
              let found = find((t) => t === wanted);
              if (!found.length) found = find((t) => t.includes(wanted));
              let next = 1 + Math.max(0, ...[...document.querySelectorAll('[data-gopage-ref]')].map((e) => Number(e.dataset.gopageRef.slice(1)) || 0));
              return JSON.stringify({ count: found.length, items: found.slice(0, 10).map((e) => {
                if (!e.dataset.gopageRef) e.dataset.gopageRef = 'e' + next++;
                const row = e.closest('tr, [role=row], li') ?? e.parentElement ?? e;
                return { ref: e.dataset.gopageRef, line: `<${e.tagName.toLowerCase()}> "${clean(e.textContent).slice(0, 60)}" in "${clean(row.innerText).slice(0, 120)}"` };
              }) });
            })()
            """,ct);
        using var doc=JsonDocument.Parse(json??"{\"count\":0,\"items\":[]}");
        var count=doc.RootElement.GetProperty("count").GetInt32();
        if(count==0)throw new InvalidOperationException($"No visible element has the text \"{text}\". It may be further down in a list that loads while scrolling, or inside a frame.");
        var items=doc.RootElement.GetProperty("items").EnumerateArray().Select(i=>(Ref:i.GetProperty("ref").GetString()!,Line:i.GetProperty("line").GetString()!)).ToArray();
        if(count>1)throw new InvalidOperationException($"{count} elements have the text \"{text}\". Use the reference of the one you mean:\n"+string.Join('\n',items.Select(i=>$"[{i.Ref}] {i.Line}"))+(count>items.Length?"\n...":""));
        return ToSelector(items[0].Ref);
    }

    /// <summary>
    /// Presses the left mouse button on <paramref name="from"/>, moves to <paramref name="to"/> (the same element when
    /// null) and releases: selects text, moves sliders, draws, and drags and drops, including HTML draggable elements.
    /// <paramref name="fromAt"/> and <paramref name="toAt"/> choose the point in each element: "center" (default),
    /// "start" or "end" of its text, or "x,y" in CSS pixels from its top left corner. Returns what happened, with the
    /// selected text if there is any.
    /// </summary>
    public static async Task<string> DragAsync(CdpClient cdp,string from,string? to=null,string? fromAt=null,string? toAt=null,CancellationToken ct=default)
    {
        var fromSelector=await ResolveAsync(cdp,from,ct);
        var toSelector=string.IsNullOrWhiteSpace(to)?fromSelector:await ResolveAsync(cdp,to,ct);
        if(fromSelector==toSelector&&ParsePoint(fromAt)==ParsePoint(toAt))throw new ArgumentException("The drag starts and ends at the same point. Give another element in 'to', or different 'fromAt' and 'toAt' points.");
        // Check the destination first, so a wrong reference never leaves the button pressed.
        await LocateAsync(cdp,toSelector,ct,toAt);
        var source=await LocateAsync(cdp,fromSelector,ct,fromAt);
        if(source.GetProperty("covered").GetBoolean())throw new InvalidOperationException(CoveredMessage(source));
        double x=source.GetProperty("x").GetDouble(),y=source.GetProperty("y").GetDouble();
        var pressed=false;
        string outcome;
        JsonElement destination;
        // Without interception a draggable element starts a drag of the operating system, which follows the user's
        // real mouse. The page's drag events are sent from here instead.
        await cdp.SendAsync("Input.setInterceptDrags","{\"enabled\":true}",ct);
        try
        {
            await cdp.EvaluateAsync(WatchDragScript,ct);
            await MouseAsync(cdp,"mouseMoved",x,y,0,ct);
            pressed=true;
            await MouseAsync(cdp,"mousePressed",x,y,1,ct);
            destination=await LocateAsync(cdp,toSelector,ct,toAt,onlyIfNeeded:true);
            double toX=destination.GetProperty("x").GetDouble(),toY=destination.GetProperty("y").GetDouble();
            const int steps=12;
            DragData? data=null;
            for(var i=1;i<=steps&&data is null;i++)
            {
                await MouseAsync(cdp,"mouseMoved",x+(toX-x)*i/steps,y+(toY-y)*i/steps,0,ct,"left");
                await Task.Delay(15,ct);
                data=await ReadDragAsync(cdp,ct);
            }
            if(data is null)
            {
                await MouseAsync(cdp,"mouseReleased",toX,toY,1,ct);
                pressed=false;
                var selected=await cdp.EvaluateAsync(ReadSelectionScript,ct);
                outcome=string.IsNullOrEmpty(selected)?"":$" Selected text: \"{selected}\"";
            }
            else
            {
                await DragEventAsync(cdp,"dragEnter",toX,toY,data,ct);
                await DragEventAsync(cdp,"dragOver",toX,toY,data,ct);
                // Pages often move their placeholder on the first dragover; the second one lands on the result.
                await DragEventAsync(cdp,"dragOver",toX,toY,data,ct);
                var accepted=await cdp.EvaluateAsync("String(!!window.__gopageDrag?.over?.defaultPrevented)",ct)=="true";
                await DragEventAsync(cdp,accepted?"drop":"dragCancel",toX,toY,data,ct);
                await MouseAsync(cdp,"mouseReleased",toX,toY,1,ct);
                pressed=false;
                await cdp.EvaluateAsync(EndDragScript,ct);
                outcome=accepted?" The page accepted the drop.":" The page did not accept a drop there.";
            }
        }
        finally
        {
            try
            {
                if(pressed)await MouseAsync(cdp,"mouseReleased",x,y,1,CancellationToken.None);
                await cdp.SendAsync("Input.setInterceptDrags","{\"enabled\":false}",CancellationToken.None);
                await cdp.EvaluateAsync("window.__gopageDrag?.stop()",CancellationToken.None);
            }
            // Cleaning up must not hide the error that led here; a closed tab needs no cleanup.
            catch(Exception ex)when(ex is InvalidOperationException or TimeoutException or IOException or System.Net.WebSockets.WebSocketException){}
        }
        var where=fromSelector==toSelector?"":$" to {destination.GetProperty("label").GetString()}";
        return $"Dragged {source.GetProperty("label").GetString()}{where}.{outcome}";
    }

    // Runs last in the bubble phase: a page with its own menu has called preventDefault by then.
    private const string WatchContextMenuScript="""
        (() => {
          const w = window.__gopageMenu = { result: '' };
          w.listener = (e) => { w.result = e.defaultPrevented ? 'page' : 'none'; e.preventDefault(); };
          window.addEventListener('contextmenu', w.listener);
        })()
        """;

    private const string ReadContextMenuScript="""
        (async () => {
          const w = window.__gopageMenu;
          if (!w) return '';
          for (let i = 0; i < 10 && !w.result; i++) await new Promise((r) => setTimeout(r, 20));
          window.removeEventListener('contextmenu', w.listener);
          delete window.__gopageMenu;
          return w.result;
        })()
        """;

    // Clears the old selection (pressing on selected text would drag it) and records an HTML drag as it starts. The
    // data is readable only during dragstart, so values the page sets are copied as they are set.
    private const string WatchDragScript="""
        (() => {
          window.__gopageDrag?.stop();
          getSelection()?.removeAllRanges();
          const w = window.__gopageDrag = { data: {} };
          const on = {
            dragstart: (e) => {
              if (!e.isTrusted || !e.dataTransfer) return;
              w.start = e; w.target = e.composedPath()[0];
              const dt = e.dataTransfer, set = dt.setData.bind(dt);
              for (const t of dt.types) if (t !== 'Files') w.data[t] = dt.getData(t);
              dt.setData = (t, v) => { t = String(t).toLowerCase(); w.data[t === 'text' ? 'text/plain' : t === 'url' ? 'text/uri-list' : t] = String(v); set(t, v); };
            },
            dragover: (e) => { w.over = e; },
            dragend: () => { w.ended = true; },
          };
          for (const [type, f] of Object.entries(on)) window.addEventListener(type, f, true);
          w.stop = () => { for (const [type, f] of Object.entries(on)) window.removeEventListener(type, f, true); delete window.__gopageDrag; };
        })()
        """;

    // The page is told that the drag is over if the browser did not do it.
    private const string EndDragScript="""
        (async () => {
          await new Promise((r) => setTimeout(r, 50));
          const w = window.__gopageDrag;
          if (w && !w.ended) w.target?.dispatchEvent(new DragEvent('dragend', { bubbles: true, composed: true }));
        })()
        """;

    private const string ReadSelectionScript="""
        (() => {
          const a = document.activeElement;
          let t = getSelection()?.toString() ?? '';
          try { if (!t && a && a.type !== 'password' && typeof a.selectionStart === 'number') t = a.value.slice(a.selectionStart, a.selectionEnd); } catch {}
          return t.length > 2000 ? t.slice(0, 2000) + '... (' + t.length + ' characters)' : t;
        })()
        """;

    private static async Task<DragData?> ReadDragAsync(CdpClient cdp,CancellationToken ct)
    {
        var json=await cdp.EvaluateAsync("""
            (() => {
              const w = window.__gopageDrag;
              if (!w?.start || w.start.defaultPrevented) return '';
              return JSON.stringify({ allowed: w.start.dataTransfer?.effectAllowed ?? '', items: Object.entries(w.data).map(([mimeType, data]) => ({ mimeType, data })) });
            })()
            """,ct);
        if(string.IsNullOrEmpty(json))return null;
        using var doc=JsonDocument.Parse(json);
        // Bits of dragOperationsMask: copy 1, link 2, move 16.
        var mask=doc.RootElement.GetProperty("allowed").GetString() switch{"copy"=>1,"link"=>2,"move"=>16,"copyLink"=>3,"copyMove"=>17,"linkMove"=>18,_=>19};
        return new DragData([..doc.RootElement.GetProperty("items").EnumerateArray().Select(i=>new DragDataItem(i.GetProperty("mimeType").GetString()!,i.GetProperty("data").GetString()!))],mask);
    }

    private static Task DragEventAsync(CdpClient cdp,string type,double x,double y,DragData data,CancellationToken ct)
        =>cdp.SendAsync("Input.dispatchDragEvent",JsonSerializer.Serialize(new DragEventParams(type,x,y,data),InteractionJsonContext.Default.DragEventParams),ct);

    private static string CoveredMessage(JsonElement info)
        =>$"Another element, {info.GetProperty("cover").GetString()}, covers that point of {info.GetProperty("label").GetString()}. Close it, or choose another point or element.";

    private static bool IsCentre(string? at)=>ParsePoint(at)=="center";

    /// <summary>Checks a point given as "center", "start", "end" or "x,y" and returns it in one form.</summary>
    internal static string ParsePoint(string? at)
    {
        var value=at?.Trim().ToLowerInvariant();
        if(string.IsNullOrEmpty(value)||value=="centre")return "center";
        if(value is "center" or "start" or "end")return value;
        var parts=value.Split(',');
        if(parts.Length==2&&double.TryParse(parts[0],NumberStyles.Float,CultureInfo.InvariantCulture,out var x)&&double.TryParse(parts[1],NumberStyles.Float,CultureInfo.InvariantCulture,out var y)&&double.IsFinite(x)&&double.IsFinite(y))
            return string.Create(CultureInfo.InvariantCulture,$"{x},{y}");
        throw new ArgumentException($"Invalid point '{at}'. Use center, start, end, or x,y in pixels from the element's top left corner, e.g. 10,20.");
    }

    /// <summary>
    /// Focuses <paramref name="target"/> and types <paramref name="text"/> as keyboard input. With
    /// <paramref name="clear"/> the current content is replaced; with <paramref name="submit"/> Enter is pressed after.
    /// </summary>
    public static async Task<string> TypeAsync(CdpClient cdp,string target,string text,bool clear=true,bool submit=false,CancellationToken ct=default)
    {
        var selector=await ResolveAsync(cdp,target,ct);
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

    // Scrolls the element into view and reports a point of it (its centre by default) in CSS pixels and whether another
    // element covers it. With onlyIfNeeded nothing scrolls while the point is already in the window.
    private static async Task<JsonElement> LocateAsync(CdpClient cdp,string selector,CancellationToken ct,string? at=null,bool onlyIfNeeded=false)
    {
        var json=await cdp.EvaluateAsync($$"""
            (async () => {
              let e;
              try { e = document.querySelector({{Quote(selector)}}); } catch (err) { throw new Error('Invalid selector: ' + err.message); }
              if (!e) return 'null';
              const at = {{Quote(ParsePoint(at))}};
              const point = () => {
                const b = e.getBoundingClientRect();
                if (at === 'center') return [b.left + b.width / 2, b.top + b.height / 2];
                if (at.includes(',')) { const [dx, dy] = at.split(',').map(Number); return [b.left + dx, b.top + dy]; }
                const range = document.createRange();
                range.selectNodeContents(e);
                const lines = [...range.getClientRects()].filter((r) => r.width > 0 && r.height > 0);
                const r = (at === 'start' ? lines[0] : lines.at(-1)) ?? b;
                return [at === 'start' ? r.left + 0.5 : r.right - 0.5, r.top + r.height / 2];
              };
              const visible = ([x, y]) => x >= 0 && y >= 0 && x < innerWidth && y < innerHeight;
              const settle = () => new Promise((r) => { requestAnimationFrame(() => requestAnimationFrame(r)); setTimeout(r, 150); });
              if (!{{(onlyIfNeeded?"true":"false")}} || !visible(point())) {
                e.scrollIntoView({ block: 'center', inline: 'center' });
                await settle();
                // An edge of an element larger than the window can still be outside.
                const [px, py] = point();
                if (at !== 'center' && !visible([px, py])) {
                  scrollBy({ left: px < 0 || px >= innerWidth ? px - innerWidth / 2 : 0, top: py < 0 || py >= innerHeight ? py - innerHeight / 2 : 0, behavior: 'instant' });
                  await settle();
                }
              }
              const b = e.getBoundingClientRect();
              const [x, y] = point();
              const hit = document.elementFromPoint(x, y);
              const name = (n) => {
                const label = ((n.getAttribute('aria-label') || n.innerText || n.value || n.getAttribute('placeholder') || n.getAttribute('title') || '') + '').replace(/\s+/g, ' ').trim().slice(0, 60);
                return `<${n.tagName.toLowerCase()}>` + (label ? ` "${label}"` : '');
              };
              return JSON.stringify({ x, y, w: b.width, h: b.height, inWindow: visible([x, y]), covered: !hit || !(hit === e || e.contains(hit)), cover: hit ? name(hit) : 'nothing on the page', label: name(e) });
            })()
            """,ct);
        if(json is null or "null")throw new InvalidOperationException($"No element matches '{selector}'. Take a new browser_snapshot: references change when the page changes.");
        using var doc=JsonDocument.Parse(json);
        var info=doc.RootElement.Clone();
        if(info.GetProperty("w").GetDouble()<=0||info.GetProperty("h").GetDouble()<=0)
            throw new InvalidOperationException($"{info.GetProperty("label").GetString()} matching '{selector}' is not visible.");
        if(!IsCentre(at)&&!info.GetProperty("inWindow").GetBoolean())
            throw new InvalidOperationException($"Point '{at}' of {info.GetProperty("label").GetString()} is outside the window.");
        return info;
    }

    // x and y are CSS pixels at every browser zoom, unlike the clip of a screenshot (see PageCapture).
    // For a move, button is the button held during a drag; without one no button is down.
    private static Task MouseAsync(CdpClient cdp,string type,double x,double y,int clickCount,CancellationToken ct,string? button=null,int modifiers=0)
    {
        button??=type=="mouseMoved"?"none":"left";
        var held=type=="mouseReleased"?0:button switch{"left"=>1,"right"=>2,_=>0};
        return cdp.SendAsync("Input.dispatchMouseEvent",JsonSerializer.Serialize(new MouseEventParams(type,x,y,button,held,clickCount,modifiers),InteractionJsonContext.Default.MouseEventParams),ct);
    }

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

internal sealed record MouseEventParams(string type,double x,double y,string button,int buttons,int clickCount,int modifiers);
internal sealed record WheelEventParams(string type,double x,double y,double deltaX,double deltaY);
internal sealed record DragDataItem(string mimeType,string data);
internal sealed record DragData(DragDataItem[] items,int dragOperationsMask);
internal sealed record DragEventParams(string type,double x,double y,DragData data);
internal sealed record InsertTextParams(string text);
internal sealed record KeyEventParams(string type,string key,string code,int windowsVirtualKeyCode,[property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? text)
{
    public int nativeVirtualKeyCode=>windowsVirtualKeyCode;
}

[System.Text.Json.Serialization.JsonSerializable(typeof(MouseEventParams))]
[System.Text.Json.Serialization.JsonSerializable(typeof(WheelEventParams))]
[System.Text.Json.Serialization.JsonSerializable(typeof(DragEventParams))]
[System.Text.Json.Serialization.JsonSerializable(typeof(InsertTextParams))]
[System.Text.Json.Serialization.JsonSerializable(typeof(KeyEventParams))]
[System.Text.Json.Serialization.JsonSerializable(typeof(string))]
internal partial class InteractionJsonContext:System.Text.Json.Serialization.JsonSerializerContext{}
