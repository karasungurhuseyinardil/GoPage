using Gopage.Core;

namespace Gopage.Core.Tests;

public sealed class BrowserAttacherTests
{
    private const string TargetList="""
    [
      {"id":"first","type":"page","title":"News Home","url":"https://example.com/news","webSocketDebuggerUrl":"ws://127.0.0.1:9222/devtools/page/first"},
      {"id":"worker","type":"service_worker","title":"worker","url":"https://example.com/sw.js","webSocketDebuggerUrl":"ws://127.0.0.1:9222/devtools/page/worker"},
      {"id":"second","type":"page","title":"Gopage Docs","url":"https://docs.example.org/guide","webSocketDebuggerUrl":"ws://127.0.0.1:9222/devtools/page/second"}
    ]
    """;

    [Fact]
    public void JsonListParsingMapsTargetsAndFiltersToPageTabs()
    {
        var tabs=BrowserAttacher.ParseTabs(TargetList);
        Assert.Equal(2,tabs.Length);
        Assert.Equal("second",tabs[1].Id);
        Assert.Equal("Gopage Docs",tabs[1].Title);
        Assert.Equal("https://docs.example.org/guide",tabs[1].Url);
        Assert.Equal("ws://127.0.0.1:9222/devtools/page/second",tabs[1].WebSocketDebuggerUrl);
    }

    [Fact]
    public void TabUrlFilterUsesCaseInsensitiveSubstring()
    {
        var tabs=BrowserAttacher.ParseTabs(TargetList);
        Assert.Equal("first",BrowserAttacher.SelectTab(tabs,tabUrl:"EXAMPLE.COM/NEW")?.Id);
    }

    [Fact]
    public void TabTitleFilterUsesCaseInsensitiveSubstring()
    {
        var tabs=BrowserAttacher.ParseTabs(TargetList);
        Assert.Equal("second",BrowserAttacher.SelectTab(tabs,tabTitle:"gopage")?.Id);
    }

    [Fact]
    public void ReuseWithoutFilterSelectsLastListedPage()
    {
        var tabs=BrowserAttacher.ParseTabs(TargetList);
        Assert.Null(BrowserAttacher.SelectTab(tabs));
        Assert.Equal("second",BrowserAttacher.SelectTab(tabs,reuseTab:true)?.Id);
    }

    [Fact]
    public void ActivePortFileWithBrowserPathIsParsed()
    {
        var port=BrowserAttacher.ParseActivePort("9222\r\n/devtools/browser/708910ec-436d\r\n");
        Assert.Equal(new DevToolsActivePort(9222,"/devtools/browser/708910ec-436d"),port);
    }

    [Fact]
    public void ActivePortFileWithOnlyPortIsParsed()
    {
        Assert.Equal(new DevToolsActivePort(51234,null),BrowserAttacher.ParseActivePort("51234"));
        Assert.Null(BrowserAttacher.ParseActivePort(""));
        Assert.Null(BrowserAttacher.ParseActivePort("not-a-port\n/devtools/browser/x"));
        Assert.Null(BrowserAttacher.ParseActivePort("70000"));
    }

    [Fact]
    public void TargetInfosAreFilteredToUserPagesWithWebSocketUrls()
    {
        using var doc=System.Text.Json.JsonDocument.Parse("""
        {"targetInfos":[
          {"targetId":"A","type":"page","title":"Home","url":"https://example.com/","attached":false},
          {"targetId":"B","type":"page","title":"DevTools","url":"devtools://devtools/bundled/inspector.html","attached":false},
          {"targetId":"C","type":"service_worker","title":"sw","url":"https://example.com/sw.js","attached":false},
          {"targetId":"D","type":"page","title":"New Tab","url":"chrome://newtab/","attached":false}
        ]}
        """);
        var tabs=BrowserAttacher.ParseTargetInfos(doc.RootElement,new Uri("http://127.0.0.1:9222/")).ToArray();
        Assert.Equal(["A","D"],tabs.Select(t=>t.Id));
        Assert.Equal("ws://127.0.0.1:9222/devtools/page/A",tabs[0].WebSocketDebuggerUrl);
    }

    [Fact]
    public void TargetIdFilterMatchesExactId()
    {
        var tabs=BrowserAttacher.ParseTabs(TargetList);
        Assert.Equal("first",BrowserAttacher.SelectTab(tabs,tabId:"first")?.Id);
        Assert.Null(BrowserAttacher.SelectTab(tabs,tabId:"First"));
    }
}
