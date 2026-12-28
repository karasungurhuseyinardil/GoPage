using Gopage.Core;

namespace Gopage.Core.Tests;

public sealed class PageInteractionTests
{
    [Theory]
    [InlineData("e12","[data-gopage-ref=\"e12\"]")]
    [InlineData("[e3]","[data-gopage-ref=\"e3\"]")]
    [InlineData(" e7 ","[data-gopage-ref=\"e7\"]")]
    [InlineData("#email","#email")]
    [InlineData("em","em")]
    [InlineData("button.e1","button.e1")]
    public void ReferencesBecomeSelectors(string target,string expected)=>Assert.Equal(expected,PageInteraction.ToSelector(target));

    [Fact]
    [Trait("Category", "Integration")]
    public async Task SnapshotClickTypeKeysAndWait()
    {
        const string html="""
            <title>Form</title>
            <h1>Sign up</h1>
            <p>Fill in the form.</p>
            <label for="name">Your name</label><input id="name" value="old">
            <label><input type="checkbox" id="agree" style="opacity:0;position:absolute"> <span>I agree</span></label>
            <button id="go" onclick="document.getElementById('out').textContent='clicked:'+event.isTrusted+':'+document.getElementById('name').value">Send</button>
            <a href="#more">More info</a>
            <form onsubmit="event.preventDefault();document.getElementById('sub').textContent='submitted:'+this.q.value"><input name="q" placeholder="Search"></form>
            <p id="out"></p><p id="sub"></p>
            <button hidden>Secret</button>
            <script>setTimeout(()=>{const d=document.createElement('div');d.id='late';d.textContent='Loaded later';document.body.append(d)},400)</script>
            """;
        var browser=await GopageBrowser.OpenAsync(new LaunchOptions(Browser:BrowserKind.Chrome,Headless:true,InitialUrl:"data:text/html;charset=utf-8,"+Uri.EscapeDataString(html)));
        try
        {
            await browser.Cdp.WaitForLoadAsync();
            var snap=await PageInteraction.SnapshotAsync(browser.Cdp);
            Assert.Contains("Title: Form",snap);
            Assert.Contains("# Sign up",snap);
            Assert.Contains("Fill in the form.",snap);
            Assert.Contains("textbox \"Your name\" value=\"old\"",snap);
            Assert.Contains("checkbox \"I agree\" unchecked",snap);
            Assert.Contains("button \"Send\"",snap);
            Assert.Contains("link \"More info\" -> #more",snap);
            Assert.Contains("textbox \"Search\"",snap);
            Assert.DoesNotContain("Secret",snap);

            string Ref(string marker)=>snap.Split('\n').First(l=>l.TrimStart().StartsWith('[')&&l.Contains(marker)).Trim().Split(']')[0].TrimStart('[');

            await PageInteraction.TypeAsync(browser.Cdp,Ref("Your name"),"Ada");
            await PageInteraction.ClickAsync(browser.Cdp,Ref("button \"Send\""));
            Assert.Equal("clicked:true:Ada",await browser.Cdp.EvaluateAsync("document.getElementById('out').textContent"));

            // The checkbox is invisible under its label text: the click falls back to a scripted click.
            var how=await PageInteraction.ClickAsync(browser.Cdp,Ref("I agree"));
            Assert.Equal("true",await browser.Cdp.EvaluateAsync("String(document.getElementById('agree').checked)"));
            Assert.Contains("I agree",await PageInteraction.SnapshotAsync(browser.Cdp));
            Assert.NotNull(how);

            await PageInteraction.TypeAsync(browser.Cdp,"input[name=q]","gopage",submit:true);
            Assert.Equal("submitted:gopage",await browser.Cdp.EvaluateAsync("document.getElementById('sub').textContent"));

            await PageInteraction.TypeAsync(browser.Cdp,"#name","!",clear:false);
            await PageInteraction.PressKeyAsync(browser.Cdp,"Backspace");
            await PageInteraction.PressKeyAsync(browser.Cdp,"x");
            Assert.Equal("Adax",await browser.Cdp.EvaluateAsync("document.getElementById('name').value"));

            await PageInteraction.WaitForAsync(browser.Cdp,selector:"#late",text:"Loaded later");
            await Assert.ThrowsAsync<TimeoutException>(()=>PageInteraction.WaitForAsync(browser.Cdp,text:"never there",timeout:TimeSpan.FromMilliseconds(300)));
            await Assert.ThrowsAsync<InvalidOperationException>(()=>PageInteraction.ClickAsync(browser.Cdp,"e999"));
            await Assert.ThrowsAsync<ArgumentException>(()=>PageInteraction.PressKeyAsync(browser.Cdp,"NoSuchKey"));
        }
        finally { await browser.DisposeAsync(); }
    }

    [Theory]
    [InlineData(null,"center")]
    [InlineData(" Start ","start")]
    [InlineData("10, 20.5","10,20.5")]
    [InlineData("-3,4","-3,4")]
    public void PointsAreRead(string? at,string expected)=>Assert.Equal(expected,PageInteraction.ParsePoint(at));

    [Theory]
    [InlineData("left")]
    [InlineData("10")]
    [InlineData("1,2,3")]
    [InlineData("NaN,1")]
    public void InvalidPointsAreRejected(string at)=>Assert.Throws<ArgumentException>(()=>PageInteraction.ParsePoint(at));

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RightClickAndDrag()
    {
        const string html="""
            <title>Drag</title>
            <style>body{margin:20px;font:16px sans-serif} #menu{display:none} .box{width:120px;height:50px;border:1px solid;margin:8px}</style>
            <div id="msg" class="box">Message</div><div id="menu"><button>Reply</button></div>
            <div id="plain" class="box">Plain</div>
            <p id="text">Select all of this text</p><p id="next">and this too</p>
            <input id="field" value="field text"><br>
            <input id="range" type="range" min="0" max="100" value="0" style="width:200px;margin:0">
            <div id="item" class="box" draggable="true">Item</div>
            <div id="drop" class="box">Drop here</div><div id="refuse" class="box">Refuse</div>
            <div style="position:relative" class="box"><div id="under" style="height:50px">Under</div><div id="over" style="position:absolute;inset:0">Over</div></div>
            <div style="height:2500px"></div><p id="far">far away</p>
            <script>
              const log=[];
              msg.addEventListener('contextmenu',e=>{e.preventDefault();menu.style.display='block';log.push('menu:'+e.isTrusted+':'+e.button)});
              msg.addEventListener('click',()=>log.push('click'));
              item.addEventListener('dragstart',e=>{e.stopPropagation();e.dataTransfer.setData('text/plain','item-1');e.dataTransfer.setData('application/x-kind','card');e.dataTransfer.effectAllowed='move';log.push('start')});
              item.addEventListener('dragend',()=>log.push('end'));
              drop.addEventListener('dragover',e=>{e.preventDefault();e.dataTransfer.dropEffect='move'});
              drop.addEventListener('drop',e=>{e.preventDefault();log.push('drop:'+e.isTrusted+':'+e.dataTransfer.getData('text/plain')+':'+e.dataTransfer.getData('application/x-kind'))});
              refuse.addEventListener('drop',()=>log.push('wrong'));
              const take=()=>log.splice(0).join(' ');
            </script>
            """;
        var browser=await GopageBrowser.OpenAsync(new LaunchOptions(Browser:BrowserKind.Chrome,Headless:true,InitialUrl:"data:text/html;charset=utf-8,"+Uri.EscapeDataString(html)));
        try
        {
            var cdp=browser.Cdp;
            await cdp.WaitForLoadAsync();

            var menu=await PageInteraction.ClickAsync(cdp,"#msg",button:"right");
            Assert.DoesNotContain("no context menu",menu);
            Assert.Equal("menu:true:2",await cdp.EvaluateAsync("take()"));
            Assert.Contains("button \"Reply\"",await PageInteraction.SnapshotAsync(cdp));
            Assert.Contains("no context menu",await PageInteraction.ClickAsync(cdp,"#plain",button:"right"));

            Assert.Contains("Selected text: \"Select all of this text\"",await PageInteraction.DragAsync(cdp,"#text",fromAt:"start",toAt:"end"));
            // Starting on text that is already selected selects again instead of dragging the old selection.
            var two=await PageInteraction.DragAsync(cdp,"#text","#next","start","end");
            Assert.Contains("Select all of this text",two);
            Assert.Contains("and this too\"",two);
            // The end is far outside the window when the button goes down.
            Assert.Contains("far away\"",await PageInteraction.DragAsync(cdp,"#text","#far","start","end"));
            Assert.Contains("Selected text: \"field text\"",await PageInteraction.DragAsync(cdp,"#field",fromAt:"3,10",toAt:"150,10"));

            await PageInteraction.DragAsync(cdp,"#range",fromAt:"8,8",toAt:"192,8");
            Assert.Equal("100",await cdp.EvaluateAsync("range.value"));

            Assert.Contains("accepted the drop",await PageInteraction.DragAsync(cdp,"#item","#drop"));
            Assert.Equal("start drop:true:item-1:card end",await cdp.EvaluateAsync("take()"));
            Assert.Contains("did not accept",await PageInteraction.DragAsync(cdp,"#item","#refuse"));
            Assert.Equal("start end",await cdp.EvaluateAsync("take()"));

            // Nothing is left behind: ordinary clicks still work and no helper stays in the page.
            await PageInteraction.ClickAsync(cdp,"#msg",at:"10,10");
            Assert.Equal("click",await cdp.EvaluateAsync("take()"));
            Assert.Equal("undefined undefined",await cdp.EvaluateAsync("typeof window.__gopageDrag+' '+typeof window.__gopageMenu"));

            Assert.Contains("Over",(await Assert.ThrowsAsync<InvalidOperationException>(()=>PageInteraction.ClickAsync(cdp,"#under",button:"right"))).Message);
            await Assert.ThrowsAsync<InvalidOperationException>(()=>PageInteraction.DragAsync(cdp,"#text","#missing"));
            await Assert.ThrowsAsync<ArgumentException>(()=>PageInteraction.DragAsync(cdp,"#text"));
        }
        finally { await browser.DisposeAsync(); }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ClicksLandOnTheTargetUnderBrowserZoom()
    {
        var profile="zoom-test-"+Guid.NewGuid().ToString("N");
        var options=new LaunchOptions(Browser:BrowserKind.Chrome,Headless:true,Profile:profile,InitialUrl:"data:text/html;charset=utf-8,"+Uri.EscapeDataString("""
            <style>body{margin:0} button{display:block;width:90px;height:40px}</style>
            <button></button><button></button><button></button><button></button><button></button>
            <button id="b" onclick="hits.push(event.isTrusted)">Go</button><script>const hits=[]</script>
            """));
        var root=Environment.GetFolderPath(OperatingSystem.IsWindows()?Environment.SpecialFolder.LocalApplicationData:Environment.SpecialFolder.UserProfile);
        var directory=Path.Combine(root,".gopage","profiles",profile);
        Directory.CreateDirectory(Path.Combine(directory,"Default"));
        try
        {
            // Chrome stores zoom as a power of 1.2; "x" is the key of the default storage partition.
            var level=(Math.Log(1.5)/Math.Log(1.2)).ToString(System.Globalization.CultureInfo.InvariantCulture);
            await File.WriteAllTextAsync(Path.Combine(directory,"Default","Preferences"),$"{{\"partition\":{{\"default_zoom_level\":{{\"x\":{level}}}}}}}");

            await using var browser=await GopageBrowser.OpenAsync(options);
            await browser.Cdp.WaitForLoadAsync();
            Assert.Equal("1.5",await browser.Cdp.EvaluateAsync("(outerWidth/innerWidth).toFixed(1)"));
            Assert.Contains("(mouse)",await PageInteraction.ClickAsync(browser.Cdp,"#b"));
            Assert.Equal("true",await browser.Cdp.EvaluateAsync("hits.join()"));
        }
        finally { try{Directory.Delete(directory,true);}catch(IOException){}catch(UnauthorizedAccessException){} }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DoubleClickHoverScrollAndTextTargets()
    {
        const string html="""
            <title>Tasks</title>
            <style>body{margin:10px} #list{height:120px;width:300px;overflow:auto} .row{height:40px} #tip{display:none} #hover:hover+#tip{display:block}</style>
            <table><tr id="r1"><td>Reload</td><td>17:00</td></tr><tr id="r2"><td>Reload</td><td>22:00</td></tr><tr><td>Other</td><td>Next run 08:30</td></tr></table>
            <button id="hover">Menu</button><div id="tip">Tooltip text</div>
            <div id="list"></div>
            <div style="position:relative;width:100px;height:30px"><div id="under" style="height:30px">Under</div><div style="position:absolute;inset:0"></div></div>
            <div style="height:3000px"></div>
            <script>
              const log=[],take=()=>log.splice(0).join(' ');
              for(const r of document.querySelectorAll('tr')){r.addEventListener('dblclick',e=>log.push('dbl:'+r.id+':'+e.isTrusted));r.addEventListener('click',e=>log.push('click'+e.detail+(e.ctrlKey?'+ctrl':'')+(e.shiftKey?'+shift':'')))}
              under.addEventListener('dblclick',()=>log.push('dbl:under'));
              const add=()=>{for(let i=0;i<10;i++){const d=document.createElement('div');d.className='row';d.textContent='Row '+list.children.length;list.append(d)}};add();
              list.addEventListener('scroll',()=>{if(list.scrollTop+list.clientHeight>list.scrollHeight-50&&list.children.length<30)add()});
            </script>
            """;
        var browser=await GopageBrowser.OpenAsync(new LaunchOptions(Browser:BrowserKind.Chrome,Headless:true,InitialUrl:"data:text/html;charset=utf-8,"+Uri.EscapeDataString(html)));
        try
        {
            var cdp=browser.Cdp;
            await cdp.WaitForLoadAsync();

            Assert.StartsWith("Double-clicked",await PageInteraction.ClickAsync(cdp,"text=17:00",clickCount:2));
            Assert.Equal("click1 click2 dbl:r1:true",await cdp.EvaluateAsync("take()"));
            await PageInteraction.ClickAsync(cdp,"text=22:00",modifiers:["ctrl","shift"]);
            Assert.Equal("click1+ctrl+shift",await cdp.EvaluateAsync("take()"));
            // Without an exact match, the text may be part of the element's text.
            Assert.Contains("Next run 08:30",await PageInteraction.ClickAsync(cdp,"text=08:30"));
            Assert.Equal("click1",await cdp.EvaluateAsync("take()"));
            // A covered element still gets the whole double click.
            await PageInteraction.ClickAsync(cdp,"#under",clickCount:2);
            Assert.Equal("dbl:under",await cdp.EvaluateAsync("take()"));

            // Two rows are called Reload: nothing is clicked, and the listed reference works.
            var several=(await Assert.ThrowsAsync<InvalidOperationException>(()=>PageInteraction.ClickAsync(cdp,"text=Reload",clickCount:2))).Message;
            Assert.Equal("",await cdp.EvaluateAsync("take()"));
            var second=several.Split('\n').Single(l=>l.Contains("22:00"));
            await PageInteraction.ClickAsync(cdp,second.Split(']')[0].TrimStart('['),clickCount:2);
            Assert.Contains("dbl:r2:true",await cdp.EvaluateAsync("take()"));
            await Assert.ThrowsAsync<InvalidOperationException>(()=>PageInteraction.ClickAsync(cdp,"text=not there"));

            Assert.DoesNotContain("Tooltip text",await PageInteraction.SnapshotAsync(cdp));
            await PageInteraction.HoverAsync(cdp,"#hover");
            Assert.Contains("Tooltip text",await PageInteraction.SnapshotAsync(cdp));

            Assert.Contains("<div>: top 280",await PageInteraction.ScrollAsync(cdp,"#list",down:1000));
            Assert.Equal("20",await cdp.EvaluateAsync("list.children.length"));
            Assert.Contains("the page",await PageInteraction.ScrollAsync(cdp,down:300));
            Assert.Contains("nothing scrolled",await PageInteraction.ScrollAsync(cdp,right:300));
            Assert.Equal("undefined",await cdp.EvaluateAsync("typeof window.__gopageScroll"));

            // A hidden page never answers a wheel event in time; it is scrolled through script at once.
            await cdp.EvaluateAsync("Object.defineProperty(document,'visibilityState',{get:()=>'hidden',configurable:true});list.scrollTop=0;scrollTo(0,0);window.wheels=[];addEventListener('wheel',e=>wheels.push(e.isTrusted+':'+e.deltaY));0");
            var rows=int.Parse((await cdp.EvaluateAsync("String(list.children.length)"))!);
            Assert.Contains("<div>: top 150",await PageInteraction.ScrollAsync(cdp,"#list",down:150));
            Assert.Contains("<div>: top 100",await PageInteraction.ScrollAsync(cdp,"#list",down:-50));
            await PageInteraction.ScrollAsync(cdp,"#list",down:5000);
            Assert.Equal((rows+10).ToString(),await cdp.EvaluateAsync("String(list.children.length)"));
            Assert.Contains("the page: top 300",await PageInteraction.ScrollAsync(cdp,down:300));
            Assert.Contains("Nothing scrolled",await PageInteraction.ScrollAsync(cdp,right:300));
            Assert.Equal("false:150 false:-50 false:5000 false:300 false:0",await cdp.EvaluateAsync("wheels.join(' ')"));
            await cdp.EvaluateAsync("addEventListener('wheel',e=>e.preventDefault(),{passive:false});0");
            Assert.Contains("handled it itself",await PageInteraction.ScrollAsync(cdp,down:300));
            Assert.Equal("300",await cdp.EvaluateAsync("String(scrollY)"));
            await cdp.EvaluateAsync("delete document.visibilityState;0");

            await Assert.ThrowsAsync<ArgumentException>(()=>PageInteraction.ScrollAsync(cdp));
            await Assert.ThrowsAsync<ArgumentException>(()=>PageInteraction.ClickAsync(cdp,"#hover",modifiers:["hyper"]));
            await Assert.ThrowsAsync<ArgumentException>(()=>PageInteraction.ClickAsync(cdp,"#hover",button:"side"));
        }
        finally { await browser.DisposeAsync(); }
    }
}
