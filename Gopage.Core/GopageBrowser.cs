using System.Collections.Concurrent;
using System.Text.Json;

namespace Gopage.Core;

public sealed class GopageBrowser : IAsyncDisposable
{
    private readonly BrowserSession? process;
    private readonly Uri debuggerAddress;
    private readonly string id;
    public CdpClient Cdp { get; }
    public CdpClient BrowserCdp { get; }
    public bool OwnsProcess=>process is not null;
    internal GopageBrowser(BrowserSession? process,Uri debuggerAddress,CdpClient cdp,CdpClient browserCdp,string? id=null){this.process=process;this.debuggerAddress=debuggerAddress;this.id=id??process?.Id??Guid.NewGuid().ToString("N");Cdp=cdp;BrowserCdp=browserCdp;}
    public static async Task<GopageBrowser> OpenAsync(LaunchOptions options,CancellationToken ct=default)
    {
        var session=await new BrowserLauncher().LaunchAsync(options with { InitialUrl="about:blank" },ct);
        try
        {
            using var http=new HttpClient();
            using var list=await JsonDocument.ParseAsync(await http.GetStreamAsync(new Uri(session.DebuggerAddress,"json/list"),ct),cancellationToken:ct);
            var target=list.RootElement.EnumerateArray().FirstOrDefault(e=>e.TryGetProperty("type",out var t)&&t.GetString()=="page");
            if(target.ValueKind==JsonValueKind.Undefined) throw new InvalidOperationException("Chromium did not expose a page target.");
            var ws=target.GetProperty("webSocketDebuggerUrl").GetString()!;
            var cdp=await CdpClient.ConnectAsync(new Uri(ws),ct);
            if(!string.IsNullOrWhiteSpace(options.InitialUrl)&&options.InitialUrl!="about:blank")
            { await cdp.NavigateAsync(options.InitialUrl,ct); await cdp.WaitForLoadAsync(ct:ct); }
            var browserCdp=await CdpClient.ConnectAsync(session.BrowserWebSocket,ct);
            return new GopageBrowser(session,session.DebuggerAddress,cdp,browserCdp);
        }
        catch{await session.DisposeAsync();throw;}
    }
    /// <summary>
    /// Opens <paramref name="url"/> in the user's running browser: first through the Gopage Bridge extension
    /// (no remote debugging needed), then through a remote-debugging endpoint if one is enabled.
    /// </summary>
    public static async Task<GopageBrowser> OpenInRunningBrowserAsync(string url,BrowserKind? browser=null,bool newTab=false,bool incognito=false,CancellationToken ct=default)
    {
        var bridge=await ExtensionBridge.TryConnectAsync(ct:ct);
        if(bridge is not null)
        {
            try{return await bridge.OpenAsync(url,newTab,incognito,ct);}
            catch(Exception ex) when(ex is not OperationCanceledException)
            {await bridge.DisposeAsync();throw new ExtensionBridgeException($"Gopage Bridge could not open the page: {ex.Message}",ex);}
            catch{await bridge.DisposeAsync();throw;}
        }
        // Falling back would open the page outside the user's incognito window.
        if(incognito)throw new ExtensionBridgeException(IncognitoNeedsBridge);
        GopageBrowser s;
        try{s=await new BrowserAttacher().AttachAsync(new BrowserAttachOptions(ReuseTab:!newTab,Browser:browser),ct);}
        catch(InvalidOperationException ex){throw new InvalidOperationException("The Gopage Bridge extension is not connected (run 'gopage extension install') and no browser with remote debugging was found.",ex);}
        try
        {
            if(!string.IsNullOrWhiteSpace(url)&&url!="about:blank"){await s.Cdp.NavigateAsync(url,ct);await s.Cdp.WaitForLoadAsync(ct:ct);}
            return s;
        }
        catch{await s.DisposeAsync();throw;}
    }
    public const string IncognitoNeedsBridge="Incognito tabs need the Gopage Bridge extension, and it is not connected. Open the browser, or run 'gopage extension install'.";
    public string Id=>id;
    public Uri DebuggerAddress=>debuggerAddress;
    public bool BrowserProcessExited=>process?.ProcessExited??false;
    public Task WaitForExitAsync(CancellationToken ct=default)=>process?.WaitForExitAsync(ct)??Task.CompletedTask;
    public async ValueTask DisposeAsync(){await Cdp.DisposeAsync();await BrowserCdp.DisposeAsync();if(process is not null)await process.DisposeAsync();}
}

public sealed class BrowserSessionManager : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string,GopageBrowser> sessions=new();
    /// <summary>
    /// Opens <paramref name="url"/>. In Auto mode the user's running browser is used when it exposes remote debugging
    /// (the focused tab, or a new tab when <paramref name="newTab"/> is set); otherwise a new browser is launched.
    /// Headless requests always launch. The GOPAGE_ATTACH variable (auto, never, always) sets the default mode.
    /// </summary>
    public async Task<GopageBrowser> OpenAsync(string url,BrowserKind browser=BrowserKind.Chrome,bool headless=false,CancellationToken ct=default,AttachMode? attach=null,bool newTab=false,bool incognito=false)
    {
        if(incognito&&(headless||attach==AttachMode.Never))throw new ArgumentException("incognito opens a tab in the running browser; it cannot be combined with headless or attach: never. A launched browser already starts with a clean temporary profile.");
        var mode=attach??DefaultAttachMode();
        if(incognito||mode!=AttachMode.Never&&!headless)
        {
            try
            {
                var attached=await GopageBrowser.OpenInRunningBrowserAsync(url,browser,newTab,incognito,ct);
                sessions[attached.Id]=attached;
                return attached;
            }
            catch(Exception ex) when(mode==AttachMode.Auto&&!ct.IsCancellationRequested&&ex is not ExtensionBridgeException)
            {
                Console.Error.WriteLine($"gopage: no running browser to attach to, launching a new one ({ex.Message})");
            }
        }
        var s=await GopageBrowser.OpenAsync(new LaunchOptions(browser,headless,InitialUrl:url),ct);sessions[s.Id]=s;
        if(url!="about:blank")await s.Cdp.WaitForLoadAsync(ct:ct);
        return s;
    }
    public static AttachMode DefaultAttachMode()=>Environment.GetEnvironmentVariable("GOPAGE_ATTACH")?.Trim().ToLowerInvariant() switch
    {
        "never" or "0" or "false" or "launch"=>AttachMode.Never,
        "always" or "attach"=>AttachMode.Always,
        _=>AttachMode.Auto
    };
    /// <summary>Attaches to a running browser. Without an explicit CDP URL or port the Gopage Bridge extension is tried first.</summary>
    public async Task<GopageBrowser> AttachAsync(BrowserAttachOptions options,CancellationToken ct=default)
    {
        GopageBrowser? s=null;
        if(options.CdpUrl is null&&options.CdpPort is null&&await ExtensionBridge.TryConnectAsync(ct:ct) is { } bridge)
        {
            try{s=await bridge.AttachAsync(options,ct);}
            catch{await bridge.DisposeAsync();throw;}
        }
        if(s is null&&options.Incognito)throw new ExtensionBridgeException(GopageBrowser.IncognitoNeedsBridge);
        s??=await new BrowserAttacher().AttachAsync(options,ct);
        sessions[s.Id]=s;return s;
    }
    public Task<IReadOnlyList<CdpTab>> ListTabsAsync(int? cdpPort=null,CancellationToken ct=default)=>ListRunningTabsAsync(null,cdpPort,ct);
    /// <summary>Lists tabs of the running browser, through the Gopage Bridge extension when no CDP URL or port is given and it is connected.</summary>
    public static async Task<IReadOnlyList<CdpTab>> ListRunningTabsAsync(Uri? cdpUrl=null,int? cdpPort=null,CancellationToken ct=default)
    {
        if(cdpUrl is null&&cdpPort is null&&await ExtensionBridge.TryConnectAsync(ct:ct) is { } bridge)
            await using(bridge)return (await bridge.ListTabsAsync(ct)).Select(t=>t.ToCdpTab()).ToArray();
        return await new BrowserAttacher().ListTabsAsync(cdpUrl,cdpPort,ct);
    }
    public GopageBrowser Get(string id)=>sessions.TryGetValue(id,out var s)?s:throw new KeyNotFoundException($"Unknown browser session '{id}'.");
    public async Task CloseAsync(string id){if(sessions.TryRemove(id,out var s))await s.DisposeAsync();}
    public async ValueTask DisposeAsync(){foreach(var id in sessions.Keys)await CloseAsync(id);}
}
