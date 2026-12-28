using Gopage.Core;

namespace Gopage.Core.Tests;

public sealed class BrowserSmokeTests
{
    [Fact]
    [Trait("Category", "Integration")]
    public async Task HeadlessBrowserNavigatesEvaluatesAndExitsCleanly()
    {
        var browser=await GopageBrowser.OpenAsync(new LaunchOptions(
            Browser:BrowserKind.Chrome,
            Headless:true,
            InitialUrl:"data:text/html,<h1>Hello Gopage</h1>"));
        try
        {
            var text=await browser.Cdp.EvaluateAsync("document.querySelector('h1').textContent");
            Assert.Equal("Hello Gopage",text);
        }
        finally
        {
            await browser.DisposeAsync();
        }
        Assert.True(browser.BrowserProcessExited,"The Chromium process did not exit during session cleanup.");
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DescribesTheOpenPage()
    {
        await using var browser=await GopageBrowser.OpenAsync(new LaunchOptions(Browser:BrowserKind.Chrome,Headless:true,InitialUrl:"data:text/html;charset=utf-8,<title>Satış</title>"+new string('x',500)));
        var (title,url)=await PageInteraction.DescribePageAsync(browser.Cdp);
        Assert.Equal("Satış",title);
        Assert.StartsWith("data:text/html",url);Assert.EndsWith("...",url);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ClosesOnlyTheGivenTabs()
    {
        await using var browser=await GopageBrowser.OpenAsync(new LaunchOptions(Browser:BrowserKind.Chrome,Headless:true));
        var close=(await browser.BrowserCdp.CreateTargetAsync("data:text/html,<title>Close me</title>")).GetProperty("targetId").GetString()!;
        var keep=(await browser.BrowserCdp.CreateTargetAsync("data:text/html,<title>Keep me</title>")).GetProperty("targetId").GetString()!;
        Assert.StartsWith("Closed",await BrowserSessionManager.CloseTabsAsync([close],browser.DebuggerAddress));
        var left=(await BrowserSessionManager.ListRunningTabsAsync(browser.DebuggerAddress)).Select(t=>t.Id).ToArray();
        Assert.Contains(keep,left);Assert.DoesNotContain(close,left);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CapturesVisualElementsSkippingTinyAndNestedOnes()
    {
        const string svg="data:image/svg+xml;utf8,<svg xmlns='http://www.w3.org/2000/svg' width='160' height='120'><rect width='160' height='120' fill='blue'/></svg>";
        var html=$"""
            <title>capture</title>
            <img alt="Blue" width="160" height="120" src="{svg}">
            <img alt="icon" width="16" height="16" src="{svg}">
            <table><caption>Sales</caption><tr><th>Q</th><th>Revenue</th></tr><tr><td>Q1</td><td>120</td></tr></table>
            <div style="height:1500px"></div>
            <figure><img alt="inner" width="200" height="100" src="{svg}"><figcaption>Below the fold</figcaption></figure>
            """;
        var browser=await GopageBrowser.OpenAsync(new LaunchOptions(Browser:BrowserKind.Chrome,Headless:true,InitialUrl:"data:text/html;charset=utf-8,"+Uri.EscapeDataString(html)));
        try
        {
            await browser.Cdp.WaitForLoadAsync();
            await browser.Cdp.EvaluateAsync("scrollTo(0, 120)");
            var found=await PageCapture.ElementsAsync(browser.Cdp);
            Assert.Equal("120",await browser.Cdp.EvaluateAsync("String(scrollY)"));
            Assert.Equal("0",await browser.Cdp.EvaluateAsync("String(document.querySelectorAll('[data-gopage-lazy]').length)"));
            Assert.Equal(["img","table","figure"],found.Select(e=>e.Tag).ToArray());
            Assert.Equal("Blue",found[0].Label);
            Assert.Equal("Sales",found[1].Label);
            Assert.Equal("Below the fold",found[2].Label);
            foreach(var e in found)Assert.Equal([0x89,(byte)'P',(byte)'N',(byte)'G'],e.Png[..4]);

            var table=await PageCapture.ElementAsync(browser.Cdp,"table");
            Assert.Equal("table",table.Tag);
            await Assert.ThrowsAsync<InvalidOperationException>(()=>PageCapture.ElementAsync(browser.Cdp,".missing"));

            var full=await PageCapture.FullPageShotAsync(browser.Cdp);
            Assert.False(full.Truncated);
            var image=PngImage.Decode(full.Png);
            Assert.Equal(full.PageHeight,image.Height,0); // headless runs at device pixel ratio 1
            Assert.True(image.Height>1500);
        }
        finally { await browser.DisposeAsync(); }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AttachingAndDetachingLeavesExistingBrowserRunning()
    {
        var existing=await GopageBrowser.OpenAsync(new LaunchOptions(
            Browser:BrowserKind.Chrome,
            Headless:true,
            InitialUrl:"data:text/html,<h1>Existing Gopage</h1>"));
        try
        {
            var attached=await new BrowserAttacher().AttachAsync(new BrowserAttachOptions(
                CdpUrl:existing.DebuggerAddress,
                ReuseTab:true));
            try
            {
                var text=await attached.Cdp.EvaluateAsync("document.querySelector('h1').textContent");
                Assert.Equal("Existing Gopage",text);
            }
            finally { await attached.DisposeAsync(); }
            Assert.False(existing.BrowserProcessExited,"Detaching from an existing session must not stop the user's browser.");
            Assert.Equal("Existing Gopage",await existing.Cdp.EvaluateAsync("document.querySelector('h1').textContent"));
        }
        finally { await existing.DisposeAsync(); }
        Assert.True(existing.BrowserProcessExited,"The test-owned browser should exit when its owning session is disposed.");
    }
}
