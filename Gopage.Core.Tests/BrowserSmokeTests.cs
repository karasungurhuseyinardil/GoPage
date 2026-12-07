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
