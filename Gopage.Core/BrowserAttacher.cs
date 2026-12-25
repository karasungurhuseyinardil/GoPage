using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Gopage.Core;

public sealed record BrowserVersion(
    [property:JsonPropertyName("Browser")] string Browser,
    [property:JsonPropertyName("Protocol-Version")] string ProtocolVersion,
    [property:JsonPropertyName("webSocketDebuggerUrl")] string WebSocketDebuggerUrl);
public sealed record CdpTab(
    [property:JsonPropertyName("id")] string Id,
    [property:JsonPropertyName("type")] string Type,
    [property:JsonPropertyName("title")] string Title,
    [property:JsonPropertyName("url")] string Url,
    [property:JsonPropertyName("webSocketDebuggerUrl")] string WebSocketDebuggerUrl,
    [property:JsonPropertyName("incognito"),JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] bool Incognito=false);

/// <summary>
/// Options for attaching to a running Chromium browser.
/// ReuseTab picks the tab the user is looking at (focused, then visible, then most recent page).
/// Incognito considers only incognito tabs and needs the Gopage Bridge extension.
/// Browser restricts DevToolsActivePort discovery to one browser; null checks Chrome, Edge and Brave.
/// </summary>
public sealed record BrowserAttachOptions(Uri? CdpUrl=null,int? CdpPort=null,string? TabUrl=null,string? TabTitle=null,string? TabId=null,bool ReuseTab=false,BrowserKind? Browser=null,TimeSpan? ConnectTimeout=null,bool Incognito=false);

/// <summary>Contents of a Chromium DevToolsActivePort file: the port and, when present, the browser WebSocket path.</summary>
public sealed record DevToolsActivePort(int Port,string? BrowserPath);

/// <summary>How <see cref="BrowserSessionManager.OpenAsync"/> treats an already running browser.</summary>
public enum AttachMode{Auto,Never,Always}

[JsonSerializable(typeof(BrowserVersion))]
[JsonSerializable(typeof(CdpTab[]))]
internal partial class BrowserAttachJsonContext:JsonSerializerContext{}

public sealed class BrowserAttacher
{
    private static readonly HttpClient SharedHttp=new(){Timeout=TimeSpan.FromSeconds(3)};
    private static readonly TimeSpan DefaultConnectTimeout=TimeSpan.FromSeconds(60);
    private readonly HttpClient http;
    public BrowserAttacher(HttpClient? httpClient=null)=>http=httpClient??SharedHttp;

    public async Task<BrowserVersion> GetVersionAsync(Uri? cdpUrl=null,int? cdpPort=null,CancellationToken ct=default)
    {
        var endpoint=ResolveEndpoint(cdpUrl,cdpPort);
        using var stream=await http.GetStreamAsync(new Uri(endpoint,"json/version"),ct);
        return await JsonSerializer.DeserializeAsync(stream,BrowserAttachJsonContext.Default.BrowserVersion,ct)
            ??throw new InvalidDataException("Chromium /json/version returned an empty response.");
    }

    /// <summary>Lists page tabs over the browser WebSocket, so it also works when Chromium serves no /json HTTP endpoints.</summary>
    public async Task<IReadOnlyList<CdpTab>> ListTabsAsync(Uri? cdpUrl=null,int? cdpPort=null,CancellationToken ct=default)
    {
        var (browser,_endpoint)=await ConnectBrowserAsync(new BrowserAttachOptions(cdpUrl,cdpPort),ct);
        await using(browser)return await GetPageTabsAsync(browser,ct,_endpoint);
    }

    public async Task<GopageBrowser> AttachAsync(BrowserAttachOptions? options=null,CancellationToken ct=default)
    {
        options??=new BrowserAttachOptions();
        var (browserCdp,endpoint)=await ConnectBrowserAsync(options,ct);
        CdpClient? page=null;
        try
        {
            var tabs=await GetPageTabsAsync(browserCdp,ct,endpoint);
            string targetId;
            var hasFilter=!string.IsNullOrWhiteSpace(options.TabId)||!string.IsNullOrWhiteSpace(options.TabUrl)||!string.IsNullOrWhiteSpace(options.TabTitle);
            if(hasFilter)
                targetId=(SelectTab(tabs,options.TabUrl,options.TabTitle,options.TabId)
                    ??throw new KeyNotFoundException("No open page tab matched the requested tab ID, URL, or title.")).Id;
            else if(options.ReuseTab)
                targetId=(await SelectActiveTabAsync(browserCdp,tabs,ct)
                    ??throw new InvalidOperationException("There are no open page tabs to reuse.")).Id;
            else
            {
                var created=await browserCdp.CreateTargetAsync("about:blank",ct);
                targetId=created.GetProperty("targetId").GetString()!;
            }
            page=await browserCdp.AttachToTargetAsync(targetId,ct);
            try{await browserCdp.SendAsync("Target.activateTarget",JsonSerializer.Serialize(new TargetIdParams(targetId),CdpDomainJsonContext.Default.TargetIdParams),ct);}catch(InvalidOperationException){}
            await page.SendAsync("Page.bringToFront","{}",ct);
            return new GopageBrowser(null,endpoint,page,browserCdp);
        }
        catch
        {
            if(page is not null)await page.DisposeAsync();
            await browserCdp.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Connects to the browser-level CDP socket. Candidates are tried in order: explicit URL or port, then each
    /// DevToolsActivePort file, then port 9222. For each, /json/version is asked first; when Chromium serves no HTTP
    /// endpoints (chrome://inspect remote debugging), the WebSocket path from DevToolsActivePort is used instead.
    /// </summary>
    public async Task<(CdpClient Browser,Uri Endpoint)> ConnectBrowserAsync(BrowserAttachOptions options,CancellationToken ct=default)
    {
        var errors=new List<string>();
        foreach(var (endpoint,fallbackWs) in GetCandidates(options))
        {
            ct.ThrowIfCancellationRequested();
            Uri? ws=null;
            if(endpoint.Scheme is "ws" or "wss")ws=endpoint;
            else
            {
                try
                {
                    using var stream=await http.GetStreamAsync(new Uri(endpoint,"json/version"),ct);
                    var version=await JsonSerializer.DeserializeAsync(stream,BrowserAttachJsonContext.Default.BrowserVersion,ct);
                    if(version is not null&&Uri.TryCreate(version.WebSocketDebuggerUrl,UriKind.Absolute,out var fromHttp))ws=fromHttp;
                }
                catch(Exception ex) when(ex is HttpRequestException or TaskCanceledException or JsonException&&!ct.IsCancellationRequested)
                {
                    if(fallbackWs is null){errors.Add($"{endpoint}: {ex.Message}");continue;}
                }
                ws??=fallbackWs;
            }
            if(ws is null){errors.Add($"{endpoint}: no browser WebSocket URL");continue;}
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(options.ConnectTimeout??DefaultConnectTimeout);
            try{return(await CdpClient.ConnectAsync(ws,timeout.Token),ToHttpEndpoint(ws));}
            catch(Exception ex) when(ex is WebSocketException or OperationCanceledException or HttpRequestException&&!ct.IsCancellationRequested)
            {errors.Add($"{ws}: {ex.Message}");}
        }
        throw new InvalidOperationException("No running Chromium browser with remote debugging was found. Enable it at chrome://inspect/#remote-debugging or start the browser with --remote-debugging-port. Tried: "+string.Join("; ",errors));
    }

    private static IEnumerable<(Uri Endpoint,Uri? FallbackWs)> GetCandidates(BrowserAttachOptions options)
    {
        if(options.CdpUrl is not null)
        {
            var url=options.CdpUrl;
            if(url.Scheme is not ("http" or "https" or "ws" or "wss"))throw new ArgumentException("CDP URL must use http, https, ws, or wss.",nameof(options));
            if(url.Scheme is "ws" or "wss"&&url.AbsolutePath.StartsWith("/devtools/browser/",StringComparison.Ordinal))yield return(url,null);
            else yield return(ToHttpEndpoint(url),null);
            yield break;
        }
        var discovered=DiscoverActivePorts(options.Browser).ToList();
        if(options.CdpPort is >0 and <=65535)
        {
            var match=discovered.FirstOrDefault(d=>d.Port==options.CdpPort);
            yield return(new Uri($"http://127.0.0.1:{options.CdpPort}/"),match is null?null:BrowserWebSocket(match));
            yield break;
        }
        var seen=new HashSet<int>();
        foreach(var d in discovered)
            if(seen.Add(d.Port))yield return(new Uri($"http://127.0.0.1:{d.Port}/"),BrowserWebSocket(d));
        if(seen.Add(9222))yield return(new Uri("http://127.0.0.1:9222/"),null);
    }

    private static Uri? BrowserWebSocket(DevToolsActivePort port)=>
        string.IsNullOrWhiteSpace(port.BrowserPath)?null:new Uri($"ws://127.0.0.1:{port.Port}{port.BrowserPath}");

    /// <summary>Reads page targets through Target.getTargets on the browser socket.</summary>
    public static async Task<IReadOnlyList<CdpTab>> GetPageTabsAsync(CdpClient browser,CancellationToken ct=default,Uri? endpoint=null)
    {
        var r=await browser.ListTargetsAsync(ct);
        return ParseTargetInfos(r,endpoint).ToArray();
    }

    public static IEnumerable<CdpTab> ParseTargetInfos(JsonElement getTargetsResult,Uri? endpoint=null)
    {
        var wsBase=endpoint is null?null:$"{(endpoint.Scheme=="https"?"wss":"ws")}://{endpoint.Authority}/devtools/page/";
        if(!getTargetsResult.TryGetProperty("targetInfos",out var infos))yield break;
        foreach(var t in infos.EnumerateArray())
        {
            var type=t.TryGetProperty("type",out var ty)?ty.GetString()??"":"";
            var url=t.TryGetProperty("url",out var u)?u.GetString()??"":"";
            if(!IsUserPage(type,url))continue;
            var id=t.GetProperty("targetId").GetString()!;
            yield return new CdpTab(id,type,t.TryGetProperty("title",out var ti)?ti.GetString()??"":"",url,wsBase is null?"":wsBase+id);
        }
    }

    private static bool IsUserPage(string type,string url)=>
        string.Equals(type,"page",StringComparison.OrdinalIgnoreCase)&&!url.StartsWith("devtools://",StringComparison.OrdinalIgnoreCase);

    /// <summary>Probes each tab for focus and visibility and returns the one the user is most likely looking at.</summary>
    public static async Task<CdpTab?> SelectActiveTabAsync(CdpClient browser,IReadOnlyList<CdpTab> tabs,CancellationToken ct=default)
    {
        if(tabs.Count<=1)return tabs.FirstOrDefault();
        CdpTab? visible=null;
        foreach(var tab in tabs)
        {
            using var probe=CancellationTokenSource.CreateLinkedTokenSource(ct);
            probe.CancelAfter(TimeSpan.FromSeconds(2));
            CdpClient? session=null;
            try
            {
                session=await browser.AttachToTargetAsync(tab.Id,probe.Token);
                var state=await session.EvaluateAsync("document.visibilityState+'|'+document.hasFocus()",probe.Token);
                if(state=="visible|true")return tab;
                if(visible is null&&state?.StartsWith("visible",StringComparison.Ordinal)==true)visible=tab;
            }
            catch(Exception) when(!ct.IsCancellationRequested){}
            finally{if(session is not null)await session.DisposeAsync();}
        }
        return visible??SelectTab(tabs,reuseTab:true);
    }

    public static CdpTab? SelectTab(IEnumerable<CdpTab> tabs,string? tabUrl=null,string? tabTitle=null,string? tabId=null,bool reuseTab=false)
    {
        var pages=tabs.Where(t=>string.Equals(t.Type,"page",StringComparison.OrdinalIgnoreCase));
        if(!string.IsNullOrWhiteSpace(tabId))return pages.FirstOrDefault(t=>string.Equals(t.Id,tabId,StringComparison.Ordinal));
        if(!string.IsNullOrWhiteSpace(tabUrl))return pages.FirstOrDefault(t=>t.Url.Contains(tabUrl,StringComparison.OrdinalIgnoreCase));
        if(!string.IsNullOrWhiteSpace(tabTitle))return pages.FirstOrDefault(t=>t.Title.Contains(tabTitle,StringComparison.OrdinalIgnoreCase));
        return reuseTab?pages.LastOrDefault():null;
    }

    public static CdpTab[] ParseTabs(string json)
    {
        var all=JsonSerializer.Deserialize(json,BrowserAttachJsonContext.Default.CdpTabArray)
            ??throw new InvalidDataException("Chromium /json/list returned an empty response.");
        return all.Where(t=>string.Equals(t.Type,"page",StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    public static Uri ResolveEndpoint(Uri? cdpUrl=null,int? cdpPort=null)
    {
        if(cdpUrl is not null)return ToHttpEndpoint(cdpUrl);
        if(cdpPort is >0 and <=65535)return new Uri($"http://127.0.0.1:{cdpPort.Value}/");
        var discovered=DiscoverActivePort();
        return new Uri($"http://127.0.0.1:{discovered??9222}/");
    }

    public static Uri ToHttpEndpoint(Uri url)
    {
        if(url.Scheme is not ("http" or "https" or "ws" or "wss"))throw new ArgumentException("CDP URL must use http, https, ws, or wss.",nameof(url));
        var builder=new UriBuilder(url){Path="/",Query="",Fragment=""};
        if(builder.Scheme=="ws")builder.Scheme="http";
        if(builder.Scheme=="wss")builder.Scheme="https";
        return builder.Uri;
    }

    public static int? DiscoverActivePort()=>DiscoverActivePorts().FirstOrDefault()?.Port;

    public static IEnumerable<DevToolsActivePort> DiscoverActivePorts(BrowserKind? browser=null)
    {
        foreach(var path in GetActivePortPaths(browser))
        {
            DevToolsActivePort? port=null;
            try{if(File.Exists(path))port=ParseActivePort(File.ReadAllText(path));}
            catch(IOException){}catch(UnauthorizedAccessException){}
            if(port is not null)yield return port;
        }
    }

    /// <summary>Parses DevToolsActivePort: line 1 is the port, line 2 (optional) the browser WebSocket path.</summary>
    public static DevToolsActivePort? ParseActivePort(string content)
    {
        var lines=content.Split('\n',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries);
        if(lines.Length==0||!int.TryParse(lines[0],out var port)||port is <=0 or >65535)return null;
        var path=lines.Length>1&&lines[1].StartsWith("/devtools/browser/",StringComparison.Ordinal)?lines[1]:null;
        return new DevToolsActivePort(port,path);
    }

    public static IEnumerable<string> GetActivePortPaths()=>GetActivePortPaths(null);

    public static IEnumerable<string> GetActivePortPaths(BrowserKind? browser)
    {
        var home=Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var local=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        (BrowserKind Kind,string Root)[] roots=OperatingSystem.IsWindows()
            ?[(BrowserKind.Chrome,Path.Combine(local,"Google","Chrome","User Data")),(BrowserKind.Edge,Path.Combine(local,"Microsoft","Edge","User Data")),(BrowserKind.Brave,Path.Combine(local,"BraveSoftware","Brave-Browser","User Data"))]
            :OperatingSystem.IsMacOS()
                ?[(BrowserKind.Chrome,Path.Combine(home,"Library","Application Support","Google","Chrome")),(BrowserKind.Edge,Path.Combine(home,"Library","Application Support","Microsoft Edge")),(BrowserKind.Brave,Path.Combine(home,"Library","Application Support","BraveSoftware","Brave-Browser"))]
                :[(BrowserKind.Chrome,Path.Combine(home,".config","google-chrome")),(BrowserKind.Edge,Path.Combine(home,".config","microsoft-edge")),(BrowserKind.Brave,Path.Combine(home,".config","BraveSoftware","Brave-Browser"))];
        return roots.Where(r=>browser is null||r.Kind==browser).Select(r=>Path.Combine(r.Root,"DevToolsActivePort"));
    }
}
