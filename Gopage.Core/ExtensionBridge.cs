using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace Gopage.Core;

/// <summary>An operation failed while the Gopage Bridge extension was connected (so falling back to a new browser would surprise the user).</summary>
public sealed class ExtensionBridgeException(string message,Exception? inner=null):Exception(message,inner);

/// <summary>A browser tab as reported by the Gopage Bridge extension (chrome.tabs).</summary>
public sealed record BridgeTab(int Id,int WindowId,bool Active,string Title,string Url,bool Incognito=false)
{
    internal static BridgeTab Parse(JsonElement e)=>new(
        e.GetProperty("id").GetInt32(),
        e.TryGetProperty("windowId",out var w)?w.GetInt32():0,
        e.TryGetProperty("active",out var a)&&a.ValueKind==JsonValueKind.True,
        e.TryGetProperty("title",out var t)?t.GetString()??"":"",
        e.TryGetProperty("url",out var u)?u.GetString()??"":"",
        e.TryGetProperty("incognito",out var i)&&i.ValueKind==JsonValueKind.True);
    public CdpTab ToCdpTab()=>new(Id.ToString(System.Globalization.CultureInfo.InvariantCulture),"page",Title,Url,"",Incognito);
}

/// <summary>
/// Client side of the Gopage Bridge: talks to the native messaging host (started by the browser extension) over a
/// named pipe that only the current OS user can open. No TCP port and no browser remote-debugging switch is involved.
/// </summary>
public sealed class ExtensionBridge:IAsyncDisposable
{
    public const string HostName="com.gopage.bridge";
    /// <summary>ID of the unpacked extension, fixed by the <c>key</c> in its manifest.</summary>
    public const string ExtensionId="bhmcogofifignjdkapbmhnkagbbebgkg";
    /// <summary>
    /// IDs the Chrome Web Store and Edge Add-ons assigned to the published extension. Stores do not accept the manifest
    /// <c>key</c>, so a published copy gets its own ID; add it here once the store listing exists.
    /// </summary>
    public static readonly IReadOnlyList<string> StoreExtensionIds=["pjebceokdbcfgbdpfpedpgjmhhlgdcbb"]; // Chrome Web Store
    /// <summary>Every extension ID the native host accepts: the unpacked ID, the store IDs and IDs added with <c>extension install --extension-id</c>.</summary>
    public static IReadOnlyList<string> AllowedExtensionIds=>[..new[]{ExtensionId}.Concat(StoreExtensionIds).Concat(ExtensionInstaller.ReadExtraExtensionIds()).Distinct(StringComparer.Ordinal)];
    public static bool IsAllowedOrigin(string origin)
    {
        const string prefix="chrome-extension://";
        var trimmed=origin.TrimEnd('/');
        return trimmed.StartsWith(prefix,StringComparison.Ordinal)&&AllowedExtensionIds.Contains(trimmed[prefix.Length..],StringComparer.Ordinal);
    }
    public static readonly Uri Address=new("gopage-extension://bridge/");
    public static string PipeName{get;}="gopage-bridge-"+new string(Environment.UserName.Select(c=>char.IsAsciiLetterOrDigit(c)?char.ToLowerInvariant(c):'_').ToArray());

    private readonly NamedPipeClientStream pipe;
    private readonly ConcurrentDictionary<long,TaskCompletionSource<JsonElement>> pending=new();
    private readonly SemaphoreSlim writeLock=new(1,1);
    private readonly CancellationTokenSource stop=new();
    private Task reader=Task.CompletedTask;
    private long nextId;
    private int disposed;

    /// <summary>Raised when the browser ends a debugger session, e.g. the user pressed Cancel on the debugging bar.</summary>
    public event Action<int,string>? TabDetached;

    private ExtensionBridge(NamedPipeClientStream pipe)=>this.pipe=pipe;

    /// <summary>Connects to the bridge host. Throws <see cref="TimeoutException"/> when the extension is not running.</summary>
    public static async Task<ExtensionBridge> ConnectAsync(TimeSpan? timeout=null,CancellationToken ct=default,string? pipeName=null)
    {
        var pipe=new NamedPipeClientStream(".",pipeName??PipeName,PipeDirection.InOut,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
        try{await pipe.ConnectAsync((int)(timeout??TimeSpan.FromMilliseconds(800)).TotalMilliseconds,ct);}
        catch{await pipe.DisposeAsync();throw;}
        var bridge=new ExtensionBridge(pipe);
        bridge.reader=bridge.ReadLoopAsync();
        return bridge;
    }

    /// <summary>Connects when the bridge is available, otherwise returns null without throwing.</summary>
    public static async Task<ExtensionBridge?> TryConnectAsync(TimeSpan? timeout=null,CancellationToken ct=default)
    {
        try{return await ConnectAsync(timeout,ct);}
        catch(Exception ex) when(ex is TimeoutException or IOException or UnauthorizedAccessException&&!ct.IsCancellationRequested){return null;}
    }

    public async Task<JsonElement> RequestAsync(string method,string parametersJson="{}",CancellationToken ct=default)
    {
        var id=Interlocked.Increment(ref nextId);
        var tcs=new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id]=tcs;
        try
        {
            if(reader.IsCompleted)throw new IOException("The Gopage bridge connection is closed.");
            var buffer=new ArrayBufferWriter<byte>();
            using(var w=new Utf8JsonWriter(buffer))
            {
                w.WriteStartObject();w.WriteNumber("id",id);w.WriteString("method",method);w.WritePropertyName("params");w.WriteRawValue(parametersJson);w.WriteEndObject();
            }
            await writeLock.WaitAsync(ct);
            try{await pipe.WriteAsync(buffer.WrittenMemory,ct);pipe.WriteByte((byte)'\n');await pipe.FlushAsync(ct);}
            finally{writeLock.Release();}
            return await tcs.Task.WaitAsync(ct);
        }
        finally{pending.TryRemove(id,out _);}
    }

    private async Task ReadLoopAsync()
    {
        Exception closed=new IOException("The Gopage bridge connection closed.");
        try
        {
            using var lines=new StreamReader(pipe,new UTF8Encoding(false),false,64*1024,leaveOpen:true);
            string? line;
            while((line=await lines.ReadLineAsync(stop.Token)) is not null)
            {
                if(line.Length==0)continue;
                using var doc=JsonDocument.Parse(line);var root=doc.RootElement;
                if(root.TryGetProperty("id",out var idProp)&&idProp.TryGetInt64(out var id))
                {
                    if(!pending.TryGetValue(id,out var tcs))continue;
                    if(root.TryGetProperty("error",out var err))tcs.TrySetException(new InvalidOperationException(err.ValueKind==JsonValueKind.String?err.GetString():err.GetRawText()));
                    else tcs.TrySetResult(root.TryGetProperty("result",out var r)?r.Clone():default);
                }
                else if(root.TryGetProperty("event",out var ev)&&ev.GetString()=="detached"&&root.TryGetProperty("tabId",out var tab))
                    TabDetached?.Invoke(tab.GetInt32(),root.TryGetProperty("reason",out var reason)?reason.GetString()??"":"");
            }
        }
        catch(Exception ex){closed=ex;}
        finally{foreach(var t in pending.Values)t.TrySetException(closed);}
    }

    public async Task<JsonElement> PingAsync(CancellationToken ct=default)=>await RequestAsync("ping","{}",ct);

    public async Task<IReadOnlyList<BridgeTab>> ListTabsAsync(CancellationToken ct=default)
    {
        var r=await RequestAsync("tabs.list","{}",ct);
        return r.GetProperty("tabs").EnumerateArray().Select(BridgeTab.Parse).ToArray();
    }

    /// <summary>
    /// Fails unless the extension can work in incognito windows. Extensions before 0.2.0 ignore the incognito flag and
    /// would open the page in a regular tab, so they are refused here.
    /// </summary>
    public async Task RequireIncognitoAsync(CancellationToken ct=default)
    {
        var ping=await PingAsync(ct);
        if(!ping.TryGetProperty("incognitoAccess",out var access))
            throw new InvalidOperationException("The connected Gopage Bridge extension is too old for incognito tabs. Run 'gopage extension install' to update it.");
        if(access.ValueKind!=JsonValueKind.True)throw new InvalidOperationException(IncognitoOff);
    }
    internal const string IncognitoOff="Gopage Bridge may not use incognito windows yet. The user must turn it on once: open chrome://extensions, choose Details on Gopage Bridge and turn on 'Allow in Incognito' (edge://extensions, 'Allow in InPrivate' in Edge).";

    /// <summary>The active tab of the last used regular window, or of the last used incognito window.</summary>
    public async Task<BridgeTab?> GetActiveTabAsync(bool incognito=false,CancellationToken ct=default)
    {
        var r=await RequestAsync("tabs.active",Json(w=>w.WriteBoolean("incognito",incognito)),ct);
        return r.TryGetProperty("tab",out var t)&&t.ValueKind==JsonValueKind.Object?BridgeTab.Parse(t):null;
    }

    public async Task<BridgeTab> CreateTabAsync(string url,bool incognito=false,CancellationToken ct=default)
        =>BridgeTab.Parse((await RequestAsync("tabs.create",Json(w=>{w.WriteString("url",url);w.WriteBoolean("incognito",incognito);}),ct)).GetProperty("tab"));

    /// <summary>Navigates with chrome.tabs (works on any tab, including chrome:// pages) and waits for the load to complete.</summary>
    public async Task<BridgeTab> NavigateTabAsync(int tabId,string url,CancellationToken ct=default)
        =>BridgeTab.Parse((await RequestAsync("tabs.navigate",Json(w=>{w.WriteNumber("tabId",tabId);w.WriteString("url",url);}),ct)).GetProperty("tab"));

    public Task ActivateTabAsync(int tabId,CancellationToken ct=default)=>RequestAsync("tabs.activate",Json(w=>w.WriteNumber("tabId",tabId)),ct);

    /// <summary>Asks the tab to close. It can stay open when its page asks the user about unsaved changes.</summary>
    public async Task RequestCloseAsync(BridgeTab tab,CancellationToken ct=default)
    {
        await using var page=await AttachCheckedAsync(tab,ct);
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(3));
        // The tab can be gone before it answers; the caller checks the tab list.
        try{await page.SendAsync("Page.close","{}",limit.Token);}
        catch(Exception ex)when(ex is InvalidOperationException or OperationCanceledException&&!ct.IsCancellationRequested){}
    }

    /// <summary>Attaches chrome.debugger to the tab and returns a CDP client for it; disposing the client detaches.</summary>
    public async Task<CdpClient> AttachDebuggerAsync(int tabId,CancellationToken ct=default)
    {
        await RequestAsync("debugger.attach",Json(w=>w.WriteNumber("tabId",tabId)),ct);
        Task<JsonElement> Cdp(string method,string parameters,CancellationToken c)=>
            RequestAsync("cdp",Json(w=>{w.WriteNumber("tabId",tabId);w.WriteString("method",method);w.WritePropertyName("params");w.WriteRawValue(parameters);}),c);
        async Task<JsonElement> Send(string method,string parameters,CancellationToken c)
        {
            // Chromium silently ignores extension-initiated navigations to data: URLs, so render them into about:blank instead.
            if(method=="Page.navigate")
            {
                string? url;
                using(var d=JsonDocument.Parse(parameters))url=d.RootElement.TryGetProperty("url",out var u)?u.GetString():null;
                if(url is not null&&url.StartsWith("data:",StringComparison.OrdinalIgnoreCase))
                {
                    var html=DataUrl.ToHtml(url)??throw new NotSupportedException("This data: URL type cannot be opened through the Gopage Bridge extension.");
                    await NavigateTabAsync(tabId,"about:blank",c);
                    var tree=await Cdp("Page.getFrameTree","{}",c);
                    var frameId=tree.GetProperty("frameTree").GetProperty("frame").GetProperty("id").GetString()!;
                    await Cdp("Page.setDocumentContent",Json(w=>{w.WriteString("frameId",frameId);w.WriteString("html",html);}),c);
                    using var result=JsonDocument.Parse(Json(w=>w.WriteString("frameId",frameId)));
                    return result.RootElement.Clone();
                }
            }
            return await Cdp(method,parameters,c);
        }
        return CdpClient.FromTransport(
            Send,
            async()=>
            {
                if(Volatile.Read(ref disposed)==1)return;
                try{using var cts=new CancellationTokenSource(TimeSpan.FromSeconds(2));await RequestAsync("debugger.detach",Json(w=>w.WriteNumber("tabId",tabId)),cts.Token);}catch{}
            });
    }

    /// <summary>Opens <paramref name="url"/> in the focused tab (or a new tab) and returns a session that owns this bridge connection.</summary>
    public async Task<GopageBrowser> OpenAsync(string url,bool newTab=false,bool incognito=false,CancellationToken ct=default)
    {
        var (_,page)=await OpenTabAsync(url,newTab,keepDebugger:true,incognito,ct);
        return Session(page!);
    }

    /// <summary>
    /// Opens <paramref name="url"/> in the focused tab (or a new tab). http(s) pages load through chrome.tabs, which
    /// also works on chrome:// tabs; data: URLs are rendered through the debugger. With <paramref name="keepDebugger"/> the debugger stays attached and is returned.
    /// <paramref name="incognito"/> always opens a new tab, in the open incognito window if there is one.
    /// </summary>
    public async Task<(BridgeTab Tab,CdpClient? Debugger)> OpenTabAsync(string url,bool newTab,bool keepDebugger,bool incognito=false,CancellationToken ct=default)
    {
        if(incognito)await RequireIncognitoAsync(ct);
        var hasUrl=!string.IsNullOrWhiteSpace(url)&&url!="about:blank";
        var viaTabs=!hasUrl||ExtensionCanNavigate(url);
        BridgeTab tab;
        if(newTab||incognito)tab=await CreateTabAsync(hasUrl&&viaTabs?url:"about:blank",incognito,ct);
        else
        {
            tab=await GetActiveTabAsync(ct:ct)??await CreateTabAsync("about:blank",ct:ct);
            if(hasUrl&&viaTabs)tab=await NavigateTabAsync(tab.Id,url,ct);
            else if(hasUrl&&IsRestrictedUrl(tab.Url))tab=await NavigateTabAsync(tab.Id,"about:blank",ct);
        }
        await ActivateTabAsync(tab.Id,ct);
        if(!keepDebugger&&viaTabs)return(tab,null);
        var page=await AttachCheckedAsync(tab,ct);
        try
        {
            if(hasUrl&&!viaTabs){await page.NavigateAsync(url,ct);await page.WaitForLoadAsync(ct:ct);}
            if(keepDebugger)return(tab,page);
            await page.DisposeAsync();
            return(tab,null);
        }
        catch{await page.DisposeAsync();throw;}
    }

    /// <summary>URLs that chrome.tabs.update silently refuses to open for an extension (file: works once file access is allowed).</summary>
    public static bool ExtensionCanNavigate(string url)=>
        !url.StartsWith("data:",StringComparison.OrdinalIgnoreCase)&&!url.StartsWith("javascript:",StringComparison.OrdinalIgnoreCase);

    /// <summary>Browser-internal pages where chrome.debugger cannot attach.</summary>
    public static bool IsRestrictedUrl(string url)=>
        url.Length==0
        ||(url.StartsWith("about:",StringComparison.OrdinalIgnoreCase)&&!url.Equals("about:blank",StringComparison.OrdinalIgnoreCase))
        ||new[]{"chrome:","chrome-extension:","chrome-search:","chrome-untrusted:","devtools:","edge:","brave:","view-source:","https://chromewebstore.google.com","https://chrome.google.com/webstore","https://microsoftedge.microsoft.com/addons"}
            .Any(p=>url.StartsWith(p,StringComparison.OrdinalIgnoreCase));

    /// <summary>Attaches to a tab chosen by the options (ID, URL or title filter, the focused tab, or a new tab).</summary>
    public async Task<GopageBrowser> AttachAsync(BrowserAttachOptions options,CancellationToken ct=default)
    {
        BridgeTab? tab;
        if(options.Incognito)await RequireIncognitoAsync(ct);
        // Regular tabs come first, so a page open in both kinds of window resolves to the regular one unless asked otherwise.
        var tabs=(await ListTabsAsync(ct)).Where(t=>t.Incognito||!options.Incognito).OrderBy(t=>t.Incognito).ToArray();
        if(!string.IsNullOrWhiteSpace(options.TabId))tab=tabs.FirstOrDefault(t=>t.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)==options.TabId)??throw new KeyNotFoundException("No open tab matched the requested tab ID.");
        else if(!string.IsNullOrWhiteSpace(options.TabUrl))tab=tabs.FirstOrDefault(t=>t.Url.Contains(options.TabUrl,StringComparison.OrdinalIgnoreCase))??throw new KeyNotFoundException("No open tab matched the requested URL.");
        else if(!string.IsNullOrWhiteSpace(options.TabTitle))tab=tabs.FirstOrDefault(t=>t.Title.Contains(options.TabTitle,StringComparison.OrdinalIgnoreCase))??throw new KeyNotFoundException("No open tab matched the requested title.");
        else if(options.ReuseTab)tab=await GetActiveTabAsync(options.Incognito,ct)??throw new InvalidOperationException($"There are no open {(options.Incognito?"incognito ":"")}tabs to reuse.");
        else tab=await CreateTabAsync("about:blank",options.Incognito,ct);
        return await SessionForTabAsync(tab,ct);
    }

    private async Task<GopageBrowser> SessionForTabAsync(BridgeTab tab,CancellationToken ct)
    {
        await ActivateTabAsync(tab.Id,ct);
        return Session(await AttachCheckedAsync(tab,ct));
    }

    private async Task<CdpClient> AttachCheckedAsync(BridgeTab tab,CancellationToken ct)
    {
        try{return await AttachDebuggerAsync(tab.Id,ct);}
        catch(InvalidOperationException ex){throw new InvalidOperationException($"Could not attach to tab '{tab.Url}': {ex.Message} (browser pages such as chrome:// cannot be automated).",ex);}
    }

    private GopageBrowser Session(CdpClient page)
    {
        var owner=CdpClient.FromTransport((_,_,_)=>throw new NotSupportedException("Browser-level CDP commands are not available through the Gopage Bridge extension."),DisposeAsync);
        return new GopageBrowser(null,Address,page,owner);
    }

    private static string Json(Action<Utf8JsonWriter> write)
    {
        var buffer=new ArrayBufferWriter<byte>();
        using(var w=new Utf8JsonWriter(buffer)){w.WriteStartObject();write(w);w.WriteEndObject();}
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public async ValueTask DisposeAsync()
    {
        if(Interlocked.Exchange(ref disposed,1)==1)return;
        stop.Cancel();
        await pipe.DisposeAsync();
        try{await reader;}catch{}
        stop.Dispose();writeLock.Dispose();
    }
}

/// <summary>
/// Native messaging host started by the browser for the Gopage Bridge extension. It relays newline-delimited JSON
/// between Gopage clients on the per-user named pipe and the extension's length-prefixed native messaging channel,
/// and detaches the debugger from tabs whose clients disconnect.
/// </summary>
public sealed class ExtensionBridgeHost
{
    private const int MaxMessageBytes=64*1024*1024;
    private sealed record PendingCall(Client? Owner,JsonElement OriginalId,string Method,int? TabId);
    private sealed class Client(NamedPipeServerStream pipe)
    {
        public NamedPipeServerStream Pipe{get;}=pipe;
        public SemaphoreSlim WriteLock{get;}=new(1,1);
        public HashSet<int> Tabs{get;}=[];
        public async Task SendAsync(ReadOnlyMemory<byte> json)
        {
            await WriteLock.WaitAsync();
            try{await Pipe.WriteAsync(json);Pipe.WriteByte((byte)'\n');await Pipe.FlushAsync();}
            catch(Exception ex) when(ex is IOException or ObjectDisposedException){}
            finally{WriteLock.Release();}
        }
    }

    private readonly Stream fromBrowser;
    private readonly Stream toBrowser;
    private readonly SemaphoreSlim browserWrite=new(1,1);
    private readonly ConcurrentDictionary<long,PendingCall> pending=new();
    private readonly ConcurrentDictionary<Client,byte> clients=new();
    private readonly Dictionary<int,int> tabRefs=[];
    private readonly Lock gate=new();
    private readonly string pipeName;
    private long nextId;

    public ExtensionBridgeHost(Stream fromBrowser,Stream toBrowser,string? pipeName=null)
    {this.fromBrowser=fromBrowser;this.toBrowser=toBrowser;this.pipeName=pipeName??ExtensionBridge.PipeName;}

    /// <summary>Entry point when the browser starts Gopage as a native messaging host.</summary>
    public static async Task<int> RunAsync(string origin,CancellationToken ct=default)
    {
        if(!ExtensionBridge.IsAllowedOrigin(origin))
        {Console.Error.WriteLine($"gopage: refusing native messaging connection from unknown origin '{origin}'.");return 1;}
        var host=new ExtensionBridgeHost(Console.OpenStandardInput(),Console.OpenStandardOutput());
        await host.RunAsync(ct);
        return 0;
    }

    public async Task RunAsync(CancellationToken ct=default)
    {
        using var cts=CancellationTokenSource.CreateLinkedTokenSource(ct);
        var accept=AcceptLoopAsync(cts.Token);
        try
        {
            while(!cts.IsCancellationRequested)
            {
                var message=await ReadNativeAsync(fromBrowser,cts.Token);
                if(message is null)break;
                await HandleBrowserMessageAsync(message);
            }
        }
        finally
        {
            cts.Cancel();
            foreach(var c in clients.Keys)await c.Pipe.DisposeAsync();
            try{await accept;}catch{}
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while(!ct.IsCancellationRequested)
        {
            var server=new NamedPipeServerStream(pipeName,PipeDirection.InOut,NamedPipeServerStream.MaxAllowedServerInstances,PipeTransmissionMode.Byte,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
            try{await server.WaitForConnectionAsync(ct);}
            catch{await server.DisposeAsync();if(ct.IsCancellationRequested)return;throw;}
            var client=new Client(server);
            clients[client]=0;
            _=ServeClientAsync(client,ct);
        }
    }

    private async Task ServeClientAsync(Client client,CancellationToken ct)
    {
        try
        {
            using var lines=new StreamReader(client.Pipe,new UTF8Encoding(false),false,64*1024,leaveOpen:true);
            string? line;
            while((line=await lines.ReadLineAsync(ct)) is not null)
            {
                if(line.Length==0)continue;
                JsonDocument doc;
                try{doc=JsonDocument.Parse(line);}catch(JsonException){continue;}
                using(doc)await HandleClientMessageAsync(client,doc.RootElement);
            }
        }
        catch(Exception ex) when(ex is IOException or OperationCanceledException or ObjectDisposedException){}
        finally
        {
            clients.TryRemove(client,out _);
            var release=new List<int>();
            lock(gate)
            {
                foreach(var tab in client.Tabs)
                    if(tabRefs.TryGetValue(tab,out var n)){if(n<=1){tabRefs.Remove(tab);release.Add(tab);}else tabRefs[tab]=n-1;}
                client.Tabs.Clear();
            }
            foreach(var tab in release)
                try{await ForwardAsync(null,default,"debugger.detach",TabParams(tab),tab);}catch{}
            await client.Pipe.DisposeAsync();
        }
    }

    private async Task HandleClientMessageAsync(Client client,JsonElement root)
    {
        if(!root.TryGetProperty("method",out var m)||m.GetString() is not { } method)return;
        var id=root.TryGetProperty("id",out var i)?i.Clone():default;
        var parameters=root.TryGetProperty("params",out var p)?p:default;
        int? tab=parameters.ValueKind==JsonValueKind.Object&&parameters.TryGetProperty("tabId",out var t)&&t.TryGetInt32(out var tv)?tv:null;
        if(method=="debugger.attach"&&tab is int at)
        {
            lock(gate)
            {
                if(client.Tabs.Contains(at)){_=ReplyOkAsync(client,id);return;}
                if(tabRefs.TryGetValue(at,out var n)&&n>0){tabRefs[at]=n+1;client.Tabs.Add(at);_=ReplyOkAsync(client,id);return;}
            }
        }
        else if(method=="debugger.detach"&&tab is int dt)
        {
            lock(gate)
            {
                if(!client.Tabs.Remove(dt)){_=ReplyOkAsync(client,id);return;}
                var n=tabRefs.GetValueOrDefault(dt);
                if(n>1){tabRefs[dt]=n-1;_=ReplyOkAsync(client,id);return;}
                tabRefs.Remove(dt);
            }
        }
        await ForwardAsync(client,id,method,parameters.ValueKind==JsonValueKind.Undefined?"{}":parameters.GetRawText(),tab);
    }

    private async Task ForwardAsync(Client? owner,JsonElement originalId,string method,string parametersJson,int? tab)
    {
        var id=Interlocked.Increment(ref nextId);
        pending[id]=new PendingCall(owner,originalId,method,tab);
        var buffer=new ArrayBufferWriter<byte>();
        using(var w=new Utf8JsonWriter(buffer)){w.WriteStartObject();w.WriteNumber("id",id);w.WriteString("method",method);w.WritePropertyName("params");w.WriteRawValue(parametersJson);w.WriteEndObject();}
        await WriteNativeAsync(buffer.WrittenMemory);
    }

    private async Task HandleBrowserMessageAsync(byte[] message)
    {
        using var doc=JsonDocument.Parse(message);var root=doc.RootElement;
        if(root.TryGetProperty("id",out var idProp)&&idProp.TryGetInt64(out var id))
        {
            if(!pending.TryRemove(id,out var call)||call.Owner is null)return;
            var ok=!root.TryGetProperty("error",out _);
            if(ok&&call.Method=="debugger.attach"&&call.TabId is int tab)
                lock(gate){if(call.Owner.Tabs.Add(tab))tabRefs[tab]=tabRefs.GetValueOrDefault(tab)+1;}
            if(call.OriginalId.ValueKind==JsonValueKind.Undefined)return;
            var buffer=new ArrayBufferWriter<byte>();
            using(var w=new Utf8JsonWriter(buffer))
            {
                w.WriteStartObject();w.WritePropertyName("id");call.OriginalId.WriteTo(w);
                foreach(var prop in root.EnumerateObject())if(prop.Name!="id")prop.WriteTo(w);
                w.WriteEndObject();
            }
            await call.Owner.SendAsync(buffer.WrittenMemory);
        }
        else if(root.TryGetProperty("event",out _))
        {
            if(root.TryGetProperty("tabId",out var t)&&t.TryGetInt32(out var tab)&&root.GetProperty("event").GetString()=="detached")
                lock(gate){tabRefs.Remove(tab);foreach(var c in clients.Keys)c.Tabs.Remove(tab);}
            foreach(var c in clients.Keys)await c.SendAsync(message);
        }
    }

    private Task ReplyOkAsync(Client client,JsonElement id)
    {
        if(id.ValueKind==JsonValueKind.Undefined)return Task.CompletedTask;
        var buffer=new ArrayBufferWriter<byte>();
        using(var w=new Utf8JsonWriter(buffer)){w.WriteStartObject();w.WritePropertyName("id");id.WriteTo(w);w.WritePropertyName("result");w.WriteStartObject();w.WriteEndObject();w.WriteEndObject();}
        return client.SendAsync(buffer.WrittenMemory);
    }

    private static string TabParams(int tab)=>$"{{\"tabId\":{tab}}}";

    private async Task WriteNativeAsync(ReadOnlyMemory<byte> json)
    {
        var length=new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(length,json.Length);
        await browserWrite.WaitAsync();
        try{await toBrowser.WriteAsync(length);await toBrowser.WriteAsync(json);await toBrowser.FlushAsync();}
        finally{browserWrite.Release();}
    }

    /// <summary>Reads one native messaging frame (32-bit little-endian length, then UTF-8 JSON). Null at end of stream.</summary>
    public static async Task<byte[]?> ReadNativeAsync(Stream stream,CancellationToken ct)
    {
        var header=new byte[4];
        if(!await ReadExactAsync(stream,header,ct))return null;
        var length=System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(header);
        if(length is <0 or >MaxMessageBytes)throw new InvalidDataException($"Native message length {length} is out of range.");
        var body=new byte[length];
        return await ReadExactAsync(stream,body,ct)?body:null;
    }

    private static async Task<bool> ReadExactAsync(Stream stream,byte[] buffer,CancellationToken ct)
    {
        var read=0;
        while(read<buffer.Length)
        {
            var n=await stream.ReadAsync(buffer.AsMemory(read),ct);
            if(n==0)return false;
            read+=n;
        }
        return true;
    }
}
