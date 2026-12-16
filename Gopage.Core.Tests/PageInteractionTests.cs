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
}
